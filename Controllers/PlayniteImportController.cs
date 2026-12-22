using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.VisualBasic.FileIO;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController]
[Route("api/Games/playnite")]
[Authorize(Policy = Access.Admin)]
public sealed class PlayniteImportController(
    IMongoClient mongo, UserMappingService users, SteamService steam, IMemoryCache cache) : ControllerBase
{
    private const int MaxFileBytes = 4 * 1024 * 1024;
    private const int MaxRequestBytes = MaxFileBytes + 64 * 1024;
    private const int MaxRows = 20_000;

    [HttpPost]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(MaxRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxRequestBytes)]
    public async Task<IActionResult> Import([FromForm] IFormFile file, [FromForm] string steamId, CancellationToken token)
    {
        steamId = steamId.Trim();
        if (steamId.Length != 17 || !steamId.All(char.IsAsciiDigit) ||
            (await users.GetUserMappingsAsync([steamId], token)).Count != 1)
            return BadRequest("Choose a linked account for this library.");
        if (file.Length is 0 or > MaxFileBytes)
            return BadRequest("Choose a CSV file up to 4 MB.");

        List<PlayniteGame> entries;
        int skipped;
        try
        {
            using var stream = file.OpenReadStream();
            (entries, skipped) = ReadCsv(stream, token);
        }
        catch (InvalidDataException ex) { return BadRequest(ex.Message); }
        catch (MalformedLineException ex) { return BadRequest($"Invalid CSV at line {ex.LineNumber}."); }
        catch (DecoderFallbackException) { return BadRequest("Save the CSV as UTF-8."); }

        var blacklist = entries.Any(game => game.Identity.AppId is not null)
            ? await steam.GetBlacklistAsync(token) : [];
        var games = mongo.GetDatabase("NH-Games").GetCollection<GameDetails>("games");
        var now = DateTime.UtcNow.ToString("o");
        var writes = new List<WriteModel<GameDetails>>();
        foreach (var game in entries)
        {
            if (game.Identity.AppId is int id && blacklist.Contains(id)) { skipped++; continue; }
            writes.Add(CreateWrite(game, steamId, now));
        }

        if (writes.Count > 0)
        {
            try { await games.BulkWriteAsync(writes, new BulkWriteOptions { IsOrdered = false }, token); }
            catch (MongoBulkWriteException<GameDetails> ex) when (
                ex.WriteConcernError is null && ex.WriteErrors.Count > 0 &&
                ex.WriteErrors.All(error => error.Category == ServerErrorCategory.DuplicateKey))
            {
                // A concurrent import can win an upsert. Reapplying the same rows adds the
                // account to the existing documents and keeps their higher-priority fields.
                await games.BulkWriteAsync(writes, new BulkWriteOptions { IsOrdered = false }, token);
            }
            finally { cache.Remove(CatalogController.FiltersCacheKey); }
        }

        return Ok(new { imported = writes.Count, skipped });
    }

    internal static (List<PlayniteGame> Games, int Skipped) ReadCsv(Stream stream, CancellationToken token = default)
    {
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        using var csv = new TextFieldParser(reader) { HasFieldsEnclosedInQuotes = true };
        csv.SetDelimiters(",");
        var header = csv.ReadFields() ?? [];
        var name = Column(header, "Name");
        var source = Column(header, "Sources", "Source", "Library");
        var id = Column(header, "Game Id", "GameId");
        var platform = Column(header, "Platforms", "Platform");
        if (name < 0 || source < 0 || id < 0)
            throw new InvalidDataException("Export an English CSV with Name, Sources and Game Id columns.");

        var rows = 0;
        var skipped = 0;
        var entries = new List<PlayniteGame>();
        var identities = new HashSet<(int?, string?)>();
        while (!csv.EndOfData)
        {
            token.ThrowIfCancellationRequested();
            if (++rows > MaxRows) throw new InvalidDataException($"Export up to {MaxRows:N0} games at a time.");
            var line = csv.LineNumber;
            var fields = csv.ReadFields();
            if (fields is null) break;
            if (fields.Length != header.Length)
                throw new InvalidDataException($"Line {line} has a different number of columns than the header.");
            var title = fields[name].Trim();
            var platformName = platform < 0 ? null : fields[platform].Trim();
            if (title.Length is < 1 or > 200 || platformName?.Length > 250)
                throw new InvalidDataException($"Line {line} has an invalid title or platform.");
            if (string.IsNullOrWhiteSpace(fields[source]) || string.IsNullOrWhiteSpace(fields[id]))
            {
                skipped++;
                continue;
            }

            LibraryGame identity;
            try { identity = LibraryGame.From(fields[source], fields[id]); }
            catch (ArgumentException ex) { throw new InvalidDataException($"Line {line}. {ex.Message}", ex); }
            if (!identities.Add((identity.AppId, identity.Key)))
            {
                skipped++;
                continue;
            }
            entries.Add(new PlayniteGame(identity, title, platformName));
        }
        return (entries, skipped);
    }

    internal static UpdateOneModel<GameDetails> CreateWrite(PlayniteGame game, string owner, string now)
    {
        var newGame = new BsonDocument("$eq", new BsonArray { new BsonDocument("$type", "$_id"), "missing" });
        var canRefresh = new BsonDocument("$or", new BsonArray { newGame, "$isPlayniteImport" });
        BsonDocument Refresh(string field, string value) => new("$cond", new BsonArray
        {
            new BsonDocument("$and", new BsonArray { canRefresh, new BsonDocument("$not", new BsonArray { LibraryGame.IsManual(field) }) }),
            LibraryGame.Literal(value), LibraryGame.IfMissing(field, "$$REMOVE")
        });

        var fields = new BsonDocument
        {
            { "name", Refresh("name", game.Name) },
            { "type", LibraryGame.IfMissing("type", "game") },
            { "isPlayniteImport", LibraryGame.IfMissing("isPlayniteImport", newGame) },
            { "ownedBy", LibraryGame.WithOwners([owner]) },
            { "LastModifiedTime", LibraryGame.Literal(now) }
        };
        if (game.Identity.AppId is not null)
            fields["needsSteamMetadata"] = LibraryGame.IfMissing("needsSteamMetadata", newGame);
        else
        {
            fields["librarySource"] = LibraryGame.IfMissing("librarySource", LibraryGame.Literal(game.Identity.Source));
            if (!string.IsNullOrWhiteSpace(game.Platform))
                fields["platformName"] = Refresh("platformName", game.Platform);
        }

        return new UpdateOneModel<GameDetails>(game.Identity.Filter,
            new PipelineUpdateDefinition<GameDetails>(new[] { new BsonDocument("$set", fields) })) { IsUpsert = true };
    }

    private static int Column(string[] header, params string[] names)
    {
        foreach (var name in names)
        {
            var index = Array.FindIndex(header, field => field.Trim().Equals(name, StringComparison.OrdinalIgnoreCase));
            if (index >= 0) return index;
        }
        return -1;
    }

    internal sealed record PlayniteGame(LibraryGame Identity, string Name, string? Platform);
}
