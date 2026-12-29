using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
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
    IMongoClient mongo, UserMappingService users, SteamService steam, CatalogChanges changes,
    ManualGameBlacklist manualBlacklist, CatalogReview review, LibraryReconciliation reconciliation, TimeProvider clock,
    PlatformUsage usage, SteamIgdbQueue igdbQueue) : ControllerBase
{
    private const int MaxFileBytes = 4 * 1024 * 1024;
    private const int MaxRequestBytes = MaxFileBytes + 64 * 1024;
    private const int MaxRows = 20_000;
    private const int MaxDuplicatePreviews = 100;
    private const int MaxPlaytimeMinutes = 10_000_000;

    [HttpPost]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(MaxRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxRequestBytes)]
    public async Task<IActionResult> Import([FromForm] IFormFile file, [FromForm] string? steamId,
        [FromForm] string? keepSeparate, [FromForm] bool scanOnly, CancellationToken token)
    {
        steamId = steamId?.Trim() ?? "";
        if (!scanOnly && (steamId.Length != 17 || !steamId.All(char.IsAsciiDigit) ||
            (await users.GetSteamMappingsAsync(token, [steamId])).Count != 1))
            return BadRequest("Choose a linked account for this library.");
        if (file.Length is 0 or > MaxFileBytes)
            return BadRequest("Choose a CSV file up to 4 MB.");

        PlayniteCsv parsed;
        try
        {
            using var stream = file.OpenReadStream();
            parsed = ReadCsv(stream, token, scanOnly);
        }
        catch (InvalidDataException ex) { return BadRequest(ex.Message); }
        catch (MalformedLineException ex) { return BadRequest($"Invalid CSV at line {ex.LineNumber}."); }
        catch (DecoderFallbackException) { return BadRequest("Save the CSV as UTF-8."); }

        var approvedRows = new HashSet<int>();
        foreach (var value in (keepSeparate ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var row) ||
                row is < 1 or > MaxRows)
                return BadRequest("Choose rows from this import to keep separate.");
            approvedRows.Add(row);
        }

        // Capture only after validating the whole file, including labels on rows without a usable game ID.
        await usage.Capture(parsed.Observations, token);
        if (scanOnly) return Ok(new
        {
            parsed.Rows,
            platforms = parsed.Observations.Where(o => o.Role == "platform").DistinctBy(o => o.Label).Count(),
            sources = parsed.Observations.Where(o => o.Role == "source").DistinctBy(o => o.Label).Count()
        });

        // Build without blocking administrative writes. Recheck the revision in
        // the gate and use exact identity upserts for concurrent imports.
        if (parsed.Games.Count > 0) await review.ImportIndex(token);
        ImportResult result;
        List<LibraryGame> imported;
        await manualBlacklist.Mutations.WaitAsync(token);
        try { (result, imported) = await SaveImport(parsed, steamId, approvedRows, token); }
        finally { manualBlacklist.Mutations.Release(); }
        await igdbQueue.AfterCommit(imported.Select(game => game.AppId).OfType<int>(), token);
        return Ok(result);
    }

    private async Task<(ImportResult, List<LibraryGame>)> SaveImport(PlayniteCsv parsed, string steamId,
        HashSet<int> approvedRows, CancellationToken token)
    {
        var entries = parsed.Games;
        var blacklist = entries.Any(game => game.Identity.AppId is not null)
            ? await steam.GetBlacklistAsync(token) : [];
        var blockedLibraryKeys = await manualBlacklist.LibraryKeys(entries.Select(game => game.Identity.Key).OfType<string>(), token);
        var games = mongo.GetDatabase("NH-Games").GetCollection<GameDetails>("games");
        var catalog = entries.Count > 0 ? await review.ImportIndex(token) : new PlayniteDuplicateIndex();
        var additions = new PlayniteDuplicateIndex();
        var started = clock.GetUtcNow().UtcDateTime;
        var now = started.ToString("o");
        var imported = new List<LibraryGame>();
        var writes = new List<WriteModel<GameDetails>>();
        var duplicates = new List<DuplicateReview>();
        var reviewCount = 0;
        var blockedSteamRows = 0;
        var blockedManualRows = 0;
        // Prefer the Steam row when two new rows in the same file may represent the same game.
        foreach (var game in entries.OrderBy(game => game.Identity.AppId is null))
        {
            token.ThrowIfCancellationRequested();
            if (game.Identity.AppId is int id && blacklist.Contains(id)) { blockedSteamRows++; continue; }
            if (game.Identity.Key is string key && blockedLibraryKeys.Contains(ManualGameBlacklist.Key(key)))
            {
                blockedManualRows++;
                continue;
            }
            if (!catalog.ContainsIdentity(game.Identity) && !additions.ContainsIdentity(game.Identity))
            {
                var candidates = approvedRows.Contains(game.Row) ? [] : catalog.Find(game.Name)
                    .Concat(additions.Find(game.Name)).Distinct().Take(3).ToArray();
                if (candidates.Length > 0)
                {
                    reviewCount++;
                    if (duplicates.Count < MaxDuplicatePreviews)
                        duplicates.Add(new DuplicateReview(game.Row, game.Name, game.Identity.Source,
                            game.Platform, candidates));
                    continue;
                }
                additions.Add(game.Name, game.Identity.Source, game.Platform, game.Identity.AppId, game.Identity.Key);
            }
            imported.Add(game.Identity);
            writes.Add(CreateWrite(game, steamId, now));
        }

        if (writes.Count > 0)
        {
            var before = await reconciliation.Owned([steamId], token, imported: imported);
            try { await games.BulkWriteAsync(writes, new BulkWriteOptions { IsOrdered = false }, token); }
            catch (MongoBulkWriteException<GameDetails> ex) when (
                ex.WriteConcernError is null && ex.WriteErrors.Count > 0 &&
                ex.WriteErrors.All(error => error.Category == ServerErrorCategory.DuplicateKey))
            {
                // A concurrent import can win an upsert. Reapplying the same rows adds the
                // account to the existing documents and keeps their higher-priority fields.
                await games.BulkWriteAsync(writes, new BulkWriteOptions { IsOrdered = false }, token);
            }
            finally { changes.Publish(); }
            await reconciliation.Playnite(steamId, started, before, imported, token);
        }

        var skipped = parsed.DuplicateRows + parsed.MissingIdentityRows + blockedSteamRows + blockedManualRows + reviewCount;
        return (new ImportResult(writes.Count, skipped, reviewCount, duplicates,
            parsed.DuplicateRows, parsed.MissingIdentityRows, blockedSteamRows, blockedManualRows), imported);
    }

    internal static PlayniteCsv ReadCsv(Stream stream, CancellationToken token = default, bool scanOnly = false)
    {
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        using var csv = new TextFieldParser(reader) { HasFieldsEnclosedInQuotes = true };
        csv.SetDelimiters(",");
        var header = csv.ReadFields() ?? [];
        var name = Column(header, "Name");
        var source = Column(header, "Sources", "Source", "Library");
        var id = Column(header, "Game Id", "GameId");
        var platform = Column(header, "Platforms", "Platform");
        var playtime = Column(header, "Time Played", "Playtime");
        if (scanOnly && (name < 0 || source < 0 && platform < 0))
            throw new InvalidDataException("Choose a CSV with Name and either Platforms or Sources.");
        if (!scanOnly && (name < 0 || source < 0 || id < 0))
            throw new InvalidDataException("Export an English CSV with Name, Sources and Game Id columns.");

        var rows = 0;
        var missingIdentityRows = 0;
        var duplicateRows = 0;
        var entries = new List<PlayniteGame>();
        var observations = new List<PlatformObservation>();
        var identities = new Dictionary<(int?, string?), int>();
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
            var platformName = platform < 0 || string.IsNullOrWhiteSpace(fields[platform]) ? null : fields[platform].Trim();
            var sourceName = source < 0 ? "" : fields[source].Trim();
            if (title.Length is < 1 or > 200 || platformName?.Length > 250 || sourceName.Length > 250)
                throw new InvalidDataException($"Line {line} has an invalid title, platform or source.");
            LibraryGame? identity = null;
            if (sourceName != "" && id >= 0 && !string.IsNullOrWhiteSpace(fields[id]))
            {
                try { identity = LibraryGame.From(sourceName, fields[id]); }
                catch (ArgumentException) when (scanOnly) { /* Older exports may contain nonnumeric Steam IDs. */ }
                catch (ArgumentException ex) { throw new InvalidDataException($"Line {line}. {ex.Message}", ex); }
            }
            var gameKey = PlatformUsage.GameKey(identity?.AppId, identity?.Key, $"csv:{sourceName}:{title}");
            if (platformName != null) observations.Add(PlatformUsage.Observe("platform", platformName, null, gameKey, title));
            if (sourceName != "") observations.Add(PlatformUsage.Observe("source", sourceName, platformName, gameKey, title));
            if (scanOnly) continue;
            if (identity == null)
            {
                missingIdentityRows++;
                continue;
            }

            int? minutes = null;
            if (playtime >= 0 && !string.IsNullOrWhiteSpace(fields[playtime]))
            {
                if (!long.TryParse(fields[playtime].Trim(), NumberStyles.None, CultureInfo.InvariantCulture,
                        out var seconds) || seconds / 60 > MaxPlaytimeMinutes)
                    throw new InvalidDataException($"Line {line} has an invalid Time Played value. Export total seconds.");
                minutes = (int)(seconds / 60);
            }

            if (identities.TryGetValue((identity.AppId, identity.Key), out var previous))
            {
                // Duplicate records describe the same playtime total, so keep the largest value.
                var earlier = entries[previous];
                if (Nullable.Compare(minutes, earlier.PlaytimeMinutes) > 0)
                    entries[previous] = earlier with { PlaytimeMinutes = minutes };
                duplicateRows++;
                continue;
            }
            identities.Add((identity.AppId, identity.Key), entries.Count);
            entries.Add(new PlayniteGame(identity, title, platformName, rows, minutes));
        }
        return new PlayniteCsv(entries, duplicateRows, missingIdentityRows, rows, observations);
    }

    internal static UpdateOneModel<GameDetails> CreateWrite(PlayniteGame game, string owner, string now)
    {
        var newGame = new BsonDocument("$eq", new BsonArray { new BsonDocument("$type", "$_id"), "missing" });
        var canRefresh = new BsonDocument("$or", new BsonArray { newGame, "$isPlayniteImport" });
        var fields = new BsonDocument
        {
            { "type", LibraryGame.IfMissing("type", "game") },
            { "isPlayniteImport", LibraryGame.IfMissing("isPlayniteImport", newGame) },
            { "ownedBy", LibraryGame.WithOwners([owner], game.Identity.Source) },
            { "LastModifiedTime", LibraryGame.Literal(now) }
        };
        // A reviewed IGDB title owns both the visible name and the restore
        // value under a manual override. Other CSV fields still sync normally.
        var canRefreshName = new BsonDocument("$and", new BsonArray
        {
            canRefresh,
            new BsonDocument("$ne", new BsonArray { LibraryGame.IfMissing("fieldSources.name", ""), "IGDB" })
        });
        GameFieldSync.Provider(fields, "name", LibraryGame.Literal(game.Name), "Playnite", eligible: canRefreshName);
        if (game.Identity.AppId is not null)
            fields["needsSteamMetadata"] = LibraryGame.IfMissing("needsSteamMetadata", newGame);
        else
            GameFieldSync.Provider(fields, "librarySource", LibraryGame.Literal(game.Identity.Source), "Playnite",
                replace: GameFieldSync.Empty("librarySource"));
        if (!string.IsNullOrWhiteSpace(game.Platform))
            GameFieldSync.Provider(fields, "platformName", LibraryGame.Literal(game.Platform), "Playnite",
                replace: game.Identity.AppId != null ? GameFieldSync.Empty("platformName") : canRefresh);

        if (game.PlaytimeMinutes is int minutes)
        {
            var current = "$PlaytimeByUser." + owner;
            var canReplace = new BsonDocument("$and", new BsonArray
            {
                new BsonDocument("$eq", new BsonArray { new BsonDocument("$type", "$manualPlaytimeMinutes." + owner), "missing" }),
                new BsonDocument("$or", new BsonArray
                {
                    new BsonDocument("$eq", new BsonArray { LibraryGame.IfMissing("PlaytimeByUser." + owner, BsonNull.Value), BsonNull.Value }),
                    new BsonDocument("$eq", new BsonArray { current + ".isPlaynite", true })
                })
            });
            fields["PlaytimeByUser"] = new BsonDocument("$cond", new BsonArray
            {
                canReplace,
                new BsonDocument("$mergeObjects", new BsonArray
                {
                    "$PlaytimeByUser", new BsonDocument(owner,
                        LibraryGame.Literal(new UserPlaytimeData { PlaytimeForever = minutes, IsPlaynite = true }.ToBsonDocument()))
                }),
                LibraryGame.IfMissing("PlaytimeByUser", "$$REMOVE")
            });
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

    internal sealed record PlayniteGame(LibraryGame Identity, string Name, string? Platform, int Row, int? PlaytimeMinutes);
    private sealed record DuplicateReview(int Row, string Name, string Source, string? Platform,
        PlayniteDuplicateIndex.Candidate[] Matches);
    private sealed record ImportResult(int Imported, int Skipped, int ReviewCount, List<DuplicateReview> PotentialDuplicates,
        int DuplicateRows, int MissingIdentityRows, int BlockedSteamRows, int BlockedManualRows);
    internal sealed record PlayniteCsv(List<PlayniteGame> Games, int DuplicateRows, int MissingIdentityRows,
        int Rows, List<PlatformObservation> Observations);
}
