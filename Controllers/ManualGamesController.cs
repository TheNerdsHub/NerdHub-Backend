using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController]
[Route("api/Games")]
public sealed class ManualGamesController(IMongoClient client, UserMappingService users, IMemoryCache cache, GameMerges merges,
    ManualGameBlacklist manualBlacklist, SteamService steam) : ControllerBase
{
    private const int MaxOwners = 100;
    private const int MaxPlaytimeMinutes = 10_000_000;
    private const int MaxRequestBytes = GameCover.MaxUploadBytes + 128 * 1024;
    private readonly IMongoCollection<GameDetails> _games =
        client.GetDatabase("NH-Games").GetCollection<GameDetails>("games");

    [HttpPost("manual")]
    [Authorize(Policy = Access.Admin)]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(MaxRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxRequestBytes)]
    public async Task<IActionResult> Create([FromForm] ManualGameForm form, CancellationToken token)
    {
        var name = form.Name?.Trim();
        var platform = form.Platform?.Trim();
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(platform))
            return BadRequest("Enter a game title and platform.");

        ObjectId? existingId = null;
        if (!string.IsNullOrWhiteSpace(form.ExistingGameId))
        {
            if (!ObjectId.TryParse(form.ExistingGameId.Trim(), out var parsed))
                return BadRequest("Enter a valid NerdHub game ID.");
            existingId = parsed;
        }

        LibraryGame? library = null;
        if (!string.IsNullOrWhiteSpace(form.LibrarySource) || !string.IsNullOrWhiteSpace(form.LibraryGameId))
        {
            try { library = LibraryGame.From(form.LibrarySource ?? "", form.LibraryGameId ?? ""); }
            catch (ArgumentException ex) { return BadRequest(ex.Message); }
        }

        if (form.Owners.Count > MaxOwners) return BadRequest($"Add up to {MaxOwners} owners.");

        var steamIds = new HashSet<string>(StringComparer.Ordinal);
        var manualNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var manualOwners = new List<ManualGameOwner>();
        var playtime = new Dictionary<string, UserPlaytimeData>(StringComparer.Ordinal);
        foreach (var owner in form.Owners)
        {
            var steamId = owner.SteamId?.Trim();
            var ownerName = owner.Name?.Trim();
            if (owner.PlaytimeMinutes is < 0 or > MaxPlaytimeMinutes)
                return BadRequest($"Playtime must be between 0 and {MaxPlaytimeMinutes:N0} minutes.");

            if (!string.IsNullOrEmpty(steamId))
            {
                if (!string.IsNullOrEmpty(ownerName) || steamId.Length != 17 || !steamId.All(char.IsAsciiDigit))
                    return BadRequest("Choose a linked owner or enter a name for an unlinked owner.");
                if (!steamIds.Add(steamId)) return BadRequest("Each owner can only be added once.");
                if (owner.PlaytimeMinutes is int minutes)
                    playtime.Add(steamId, new UserPlaytimeData { PlaytimeForever = minutes });
            }
            else
            {
                if (string.IsNullOrEmpty(ownerName)) return BadRequest("Enter a name for each unlinked owner.");
                if (!manualNames.Add(ownerName)) return BadRequest("Each owner can only be added once.");
                manualOwners.Add(new ManualGameOwner(ownerName, owner.PlaytimeMinutes));
            }
        }

        if (steamIds.Count > 0 && (await users.GetUserMappingsAsync(steamIds, token)).Count != steamIds.Count)
            return BadRequest("One or more linked owners no longer exist. Refresh the admin page and try again.");

        var game = new GameDetails
        {
            Name = name,
            Type = "game",
            PlatformName = platform,
            ShortDescription = form.Description?.Trim(),
            OwnedBy = new OwnedBy { SteamId = steamIds.Count > 0 ? steamIds.ToList() : null },
            PlaytimeByUser = playtime.Count > 0 ? playtime : null,
            ManualOwners = manualOwners.Count > 0 ? manualOwners : null
        };

        if (form.Cover is not null)
        {
            try
            {
                game.ManualCover = GameCover.Encode(form.Cover, token);
                game.HeaderImage = Url.Action(nameof(GetCover), new { id = game.Id.ToString() });
            }
            catch (InvalidDataException exception)
            {
                return BadRequest(exception.Message);
            }
        }

        await manualBlacklist.Mutations.WaitAsync(token);
        try
        {
            if (library?.AppId is int appId && (await steam.GetBlacklistAsync(token)).Contains(appId) ||
                ((library?.Key is not null || library is null && existingId is null) &&
                    await manualBlacklist.Contains(ManualGameBlacklist.Key(library?.Key, name, platform), token)))
                return Conflict("This game is blacklisted. Remove it from the blacklist before adding it.");

            return await Save(game, library, existingId, token);
        }
        finally { manualBlacklist.Mutations.Release(); }
    }

    private async Task<IActionResult> Save(GameDetails game, LibraryGame? library, ObjectId? existingId, CancellationToken token)
    {
        if (library is not null || existingId is not null)
        {
            try
            {
                var saved = await SaveLinked(game, library, existingId, token);
                if (saved is null)
                    return Conflict("The NerdHub game is missing or already has a different ID for this library.");
                cache.Remove(CatalogController.FiltersCacheKey);
                return Ok(saved);
            }
            catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                return Conflict("This library ID already belongs to a game. Try saving against that library ID.");
            }
            catch (MongoCommandException ex) when (ex.Code == 11000)
            {
                return Conflict("This library ID already belongs to a game. Try saving against that library ID.");
            }
        }

        await _games.InsertOneAsync(game, cancellationToken: token);
        cache.Remove(CatalogController.FiltersCacheKey);
        return CreatedAtAction(nameof(Get), new { id = game.Id.ToString() }, game);
    }

    private Task<GameDetails> SaveLinked(GameDetails game, LibraryGame? library, ObjectId? existingId,
        CancellationToken token)
    {
        var filters = Builders<GameDetails>.Filter;
        var filter = existingId is ObjectId id ? filters.Eq(item => item.Id, id) : library!.Filter;
        var fields = new BsonDocument
        {
            { "name", LibraryGame.Literal(game.Name!) },
            { "platformName", LibraryGame.Literal(game.PlatformName!) },
            { "type", LibraryGame.IfMissing("type", "game") },
            { "LastModifiedTime", LibraryGame.Literal(game.LastModifiedTime) }
        };
        if (library?.AppId is int appId)
        {
            if (existingId is not null) filter &= library.Filter | filters.Eq(item => item.Appid, null);
            var newSteamLink = existingId is null
                ? new BsonDocument("$eq", new BsonArray { "$_id", game.Id })
                : new BsonDocument("$eq", new BsonArray { LibraryGame.IfMissing("appid", 0), 0 });
            fields["needsSteamMetadata"] = new BsonDocument("$cond", new BsonArray
            {
                newSteamLink, true, LibraryGame.IfMissing("needsSteamMetadata", "$$REMOVE")
            });
            fields["appid"] = appId;
        }
        else if (library?.Key is string key)
        {
            if (existingId is not null) filter &= library.Filter | filters.Eq(item => item.LibraryGameKey, null);
            fields["libraryGameKey"] = LibraryGame.Literal(key);
            fields["librarySource"] = LibraryGame.Literal(library.Source);
        }

        var manualFields = new BsonArray { "name", "platformName" };
        if (!string.IsNullOrWhiteSpace(game.ShortDescription))
        {
            fields["shortDescription"] = LibraryGame.Literal(game.ShortDescription);
            manualFields.Add("shortDescription");
        }
        if (game.ManualCover is not null)
        {
            var coverUrl = Url.Action(nameof(GetCover), new { id = "GAME_ID" })!;
            var urlParts = coverUrl.Split("GAME_ID", StringSplitOptions.None);
            fields["headerImage"] = new BsonDocument("$concat", new BsonArray
                { urlParts[0], new BsonDocument("$toString", "$_id"), urlParts[1] + "?v=" + game.Id });
            fields["manualCover"] = LibraryGame.Literal(new BsonBinaryData(game.ManualCover));
            manualFields.Add("headerImage");
        }
        fields["manualFields"] = new BsonDocument("$setUnion", new BsonArray
            { LibraryGame.IfMissing("manualFields", new BsonArray()), manualFields });

        if (game.OwnedBy?.SteamId is { Count: > 0 } steamIds)
            fields["ownedBy"] = LibraryGame.WithOwners(steamIds);

        if (game.ManualOwners is { Count: > 0 } namedOwners)
            fields["manualOwners"] = LibraryGame.Literal(new BsonArray(namedOwners.Select(owner => owner.ToBsonDocument())));

        if (game.PlaytimeByUser is { Count: > 0 } playtime)
        {
            fields["manualPlaytimeMinutes"] = new BsonDocument("$mergeObjects", new BsonArray
            {
                "$manualPlaytimeMinutes",
                new BsonDocument(playtime.Select(entry => new BsonElement(entry.Key, entry.Value.PlaytimeForever)))
            });
            fields["PlaytimeByUser"] = new BsonDocument("$mergeObjects", new BsonArray
            {
                "$PlaytimeByUser",
                new BsonDocument(playtime.Select(entry => new BsonElement(entry.Key,
                    new BsonDocument("$mergeObjects", new BsonArray
                    {
                        "$PlaytimeByUser." + entry.Key,
                        new BsonDocument("playtime_forever", entry.Value.PlaytimeForever)
                    }))))
            });
        }

        var update = new PipelineUpdateDefinition<GameDetails>(new[]
        {
            new BsonDocument("$set", new BsonDocument("_id", LibraryGame.IfMissing("_id", game.Id))),
            new BsonDocument("$set", fields)
        });
        return _games.FindOneAndUpdateAsync(filter, update, new FindOneAndUpdateOptions<GameDetails>
        {
            IsUpsert = existingId is null,
            ReturnDocument = ReturnDocument.After,
            Projection = Builders<GameDetails>.Projection.Exclude(item => item.ManualCover)
        }, token);
    }

    [HttpGet("by-id/{id}")]
    public async Task<IActionResult> Get(string id, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out var gameId)) return NotFound();
        var game = await _games.Find(item => item.Id == gameId)
            .Project<GameDetails>(Builders<GameDetails>.Projection.Exclude(item => item.ManualCover))
            .FirstOrDefaultAsync(token);
        return game is null ? NotFound() : Ok(await merges.Combine(game, await merges.Read(token), token));
    }

    [HttpPost("merge")]
    [Authorize(Policy = Access.Admin)]
    public async Task<IActionResult> Merge([FromBody] GameMergeRequest request, CancellationToken token)
    {
        if (!ObjectId.TryParse(request.SourceId, out var source) || !ObjectId.TryParse(request.TargetId, out var target) ||
            source == target)
            return BadRequest("Choose two different games.");

        switch (await merges.Merge(source, target, token))
        {
            case GameMerges.MergeResult.Missing: return NotFound("One of the games is no longer in the catalog.");
            case GameMerges.MergeResult.Stale: return Conflict("The games changed. Search the catalog again before merging.");
            default:
                cache.Remove(CatalogController.FiltersCacheKey);
                return NoContent();
        }
    }

    [HttpGet("by-id/{id}/cover")]
    public async Task<IActionResult> GetCover(string id, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out var gameId)) return NotFound();
        var cover = await _games.Find(item => item.Id == gameId)
            .Project(item => item.ManualCover).FirstOrDefaultAsync(token);
        if (cover is not { Length: > 0 }) return NotFound();

        Response.Headers.CacheControl = "public, max-age=86400";
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(cover, "image/webp");
    }

    [HttpPost("by-id/{id}/title")]
    [Authorize(Policy = Access.Admin)]
    public async Task<IActionResult> Rename(string id, [FromBody] GameTitleEdit edit, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out var gameId)) return NotFound();
        var title = edit.Name?.Trim();
        if (string.IsNullOrEmpty(title)) return BadRequest("Enter a game title.");

        var fields = new BsonDocument
        {
            { "name", LibraryGame.Literal(title) },
            { "manualFields", new BsonDocument("$setUnion", new BsonArray
                { LibraryGame.IfMissing("manualFields", new BsonArray()), new BsonArray { "name" } }) },
            { "LastModifiedTime", DateTime.UtcNow.ToString("o") }
        };
        var update = new PipelineUpdateDefinition<GameDetails>(new[] { new BsonDocument("$set", fields) });
        var result = await _games.UpdateOneAsync(game => game.Id == gameId, update, cancellationToken: token);
        if (result.MatchedCount == 0) return NotFound("This game is no longer in the catalog.");
        cache.Remove(CatalogController.FiltersCacheKey);
        return NoContent();
    }

    [HttpPost("by-id/{id}/party-play")]
    [Authorize(Policy = Access.Admin)]
    public async Task<IActionResult> SetPartyPlay(string id, [FromBody] PartyPlayEdit edit, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out var gameId)) return NotFound();
        var updates = Builders<GameDetails>.Update;
        var profile = edit.PartyPlay;
        var update = profile is null
            ? updates.Unset(game => game.PartyPlay)
            : updates.Set(game => game.PartyPlay, profile);
        var result = await _games.UpdateOneAsync(game => game.Id == gameId, update, cancellationToken: token);
        return result.MatchedCount == 0 ? NotFound() : NoContent();
    }

    [HttpDelete("by-id/{id}")]
    [Authorize(Policy = Access.Admin)]
    public async Task<IActionResult> Delete(string id, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out var gameId)) return NotFound();
        var result = await merges.Delete(Builders<GameDetails>.Filter.Where(item => item.Id == gameId && item.Appid == null), token);
        if (result == GameMerges.MergeResult.Missing) return NotFound();
        if (result == GameMerges.MergeResult.Stale) return Conflict("This game is part of a merged title.");

        cache.Remove(CatalogController.FiltersCacheKey);
        return NoContent();
    }
}

public sealed record GameMergeRequest(string? SourceId, string? TargetId);

public sealed class GameTitleEdit
{
    [StringLength(200)] public string? Name { get; set; }
}

public sealed class PartyPlayEdit
{
    [JsonRequired] public PartyPlay? PartyPlay { get; set; }
}

public sealed class ManualGameForm
{
    [StringLength(200)] public string? Name { get; set; }
    [StringLength(80)] public string? Platform { get; set; }
    [StringLength(4000)] public string? Description { get; set; }
    [StringLength(24)] public string? ExistingGameId { get; set; }
    [StringLength(80)] public string? LibrarySource { get; set; }
    [StringLength(250)] public string? LibraryGameId { get; set; }
    public List<ManualOwnerForm> Owners { get; set; } = [];
    public IFormFile? Cover { get; set; }
}

public sealed class ManualOwnerForm
{
    [StringLength(17)] public string? SteamId { get; set; }
    [StringLength(80)] public string? Name { get; set; }
    public int? PlaytimeMinutes { get; set; }
}
