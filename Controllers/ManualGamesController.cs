using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController]
[Route("api/Games")]
public sealed partial class ManualGamesController(IMongoClient client, UserMappingService users, CatalogChanges changes, GameMerges merges,
    AccountConnections connections, IConfiguration settings,
    ManualGameBlacklist manualBlacklist, SteamService steam, IgdbClient igdb, TimeProvider clock, PlatformRegistry platforms,
    SteamGridArtwork steamGrid, SteamIgdbQueue igdbQueue) : ControllerBase
{
    [Authorize(Policy = Access.Admin)]
    [HttpGet("providers")]
    public ProviderAvailability Providers([FromServices] SteamSocialService social, [FromServices] IConfiguration config) =>
        new(igdb.Enabled, social.IsConfigured, !string.IsNullOrWhiteSpace(config["Itad:ApiKey"]));

    public sealed record ProviderAvailability(bool Igdb, bool SteamLibraries, bool ItadPrices);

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
    public Task<IActionResult> Create([FromForm] ManualGameForm form, CancellationToken token) => CreateGame(form, token);

    private async Task<IActionResult> CreateGame(NewGameForm form, CancellationToken token)
    {
        // Only the admin action binds import identities and other owners.
        var admin = form as ManualGameForm;
        var createOnly = admin is null;
        var name = form.Name?.Trim();
        var platform = form.Platform?.Trim();
        var hasProvider = form.AppId.HasValue || form.IgdbId.HasValue;
        if (form.AppId is <= 0 || form.IgdbId is <= 0 || form.AppId.HasValue && form.IgdbId.HasValue)
            return BadRequest("Enter one positive Steam app ID or IGDB ID.");
        if (!hasProvider && (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(platform)))
            return BadRequest("Enter a game title and platform.");
        if (hasProvider && new[] { admin?.ExistingGameId, admin?.LibrarySource, admin?.LibraryGameId }
            .Any(value => !string.IsNullOrWhiteSpace(value)))
            return BadRequest("Choose a metadata provider or an imported game identity.");

        ObjectId? existingId = null;
        if (!string.IsNullOrWhiteSpace(admin?.ExistingGameId))
        {
            if (!ObjectId.TryParse(admin.ExistingGameId.Trim(), out var parsed))
                return BadRequest("Enter a valid NerdHub game ID.");
            existingId = parsed;
        }

        LibraryGame? library = null;
        if (admin != null && (!string.IsNullOrWhiteSpace(admin.LibrarySource) || !string.IsNullOrWhiteSpace(admin.LibraryGameId)))
        {
            try { library = LibraryGame.From(admin.LibrarySource ?? "", admin.LibraryGameId ?? ""); }
            catch (ArgumentException ex) { return BadRequest(ex.Message); }
        }

        if (admin?.Owners.Count > MaxOwners) return BadRequest($"Add up to {MaxOwners} owners.");

        var steamIds = new HashSet<string>(StringComparer.Ordinal);
        var manualNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var manualOwners = new List<ManualGameOwner>();
        var playtime = new Dictionary<string, UserPlaytimeData>(StringComparer.Ordinal);
        foreach (var owner in admin?.Owners ?? [])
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

        if (steamIds.Count > 0 && (await users.GetSteamMappingsAsync(token, steamIds)).Count != steamIds.Count)
            return BadRequest("One or more linked owners no longer exist. Refresh the admin page and try again.");

        var game = new GameDetails
        {
            Name = name,
            Type = "game",
            PlatformName = platform,
            ShortDescription = form.Description?.Trim(),
            PlaytimeByUser = playtime.Count > 0 ? playtime : null
        };

        if (form.Cover is not null)
        {
            try
            {
                using var input = form.Cover.OpenReadStream();
                var image = GameCover.Encode(input, form.Cover.Length, token);
                game.ManualCover = image.Bytes;
                game.HeaderArt = new("Upload", null, image.Width, image.Height);
                game.HeaderImage = Url.Action(nameof(GetCover), new { id = game.Id.ToString() });
            }
            catch (InvalidDataException exception)
            {
                return BadRequest(exception.Message);
            }
        }

        const string duplicate = "This game is already in the library. Open the existing entry instead.";
        if (createOnly && hasProvider && await SubmissionExists(form, token)) return Conflict(duplicate);

        BsonDocument? steamFields = null;
        IgdbGame? igdbMatch = null;
        if (form.AppId is int steamIdInput)
        {
            if ((await steam.GetBlacklistAsync(token)).Contains(steamIdInput))
                return Conflict("This Steam app is blacklisted.");
            GameDetails? details;
            try { details = await steam.LookupTitleAsync(steamIdInput, token); }
            catch (Exception error) when (SteamMatchReview.LookupFailed(error, token))
            { return Problem("Steam details are temporarily unavailable.", statusCode: StatusCodes.Status502BadGateway); }
            if (details?.Type != "game" || string.IsNullOrWhiteSpace(details.Name))
                return BadRequest("Steam did not return a game for this app ID.");
            library = new LibraryGame("Steam", steamIdInput, null);
            steamFields = SteamService.MetadataFields(details);
        }
        else if (form.IgdbId is long igdbId)
        {
            if (!igdb.Enabled) return Problem("IGDB is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
            try { igdbMatch = await igdb.Get(igdbId, token); }
            catch (IgdbUnavailableException error)
            { return Problem(error.Message, statusCode: StatusCodes.Status502BadGateway); }
            if (igdbMatch is null) return NotFound("This IGDB game could not be found.");
        }

        IActionResult result;
        await manualBlacklist.Mutations.WaitAsync(token);
        try
        {
            if (library?.AppId is int appId && (await steam.GetBlacklistAsync(token)).Contains(appId) ||
                (!hasProvider && (library?.Key is not null || library is null && existingId is null) &&
                    await manualBlacklist.Contains(ManualGameBlacklist.Key(library?.Key, name!, platform), token)))
                return Conflict("This game is blacklisted. Remove it from the blacklist before adding it.");

            // Recheck after any provider lookup, serialized with competing
            // submissions and manual imports. Never turn a duplicate into an edit.
            if (createOnly && await SubmissionExists(form, token)) return Conflict(duplicate);
            if (form.AddMe ?? (createOnly && User.Identity?.IsAuthenticated == true))
            {
                var owner = await ResolveSubmitter(token);
                if (owner == null) return BadRequest("Sign in to add yourself as an owner.");
                if (form.ExpectedOwner != null && form.ExpectedOwner != owner.Revision)
                    return Conflict("Your account changed. Check the owner shown below the checkbox before saving again.");
                if (owner.SteamId is { } id)
                {
                    // An explicit admin import row keeps its own playtime and provenance.
                    // The checkbox alone only creates a removable editor link.
                    if (!steamIds.Contains(id))
                    {
                        var store = library?.Source ?? (string.IsNullOrWhiteSpace(platform) ? "Unspecified" : platform);
                        if (store.Any(char.IsControl)) return BadRequest("Enter a valid ownership platform.");
                        game.OwnerLinks = [new(id, store)];
                    }
                }
                else if (manualNames.Add(owner.Name)) manualOwners.Add(new(owner.Name, null));
                if (steamIds.Count + manualOwners.Count + (game.OwnerLinks?.Count ?? 0) > MaxOwners)
                    return BadRequest($"Add up to {MaxOwners} owners.");
            }
            game.OwnedBy = new OwnedBy { SteamId = steamIds.Count > 0 ? steamIds.ToList() : null };
            game.ManualOwners = manualOwners.Count > 0 ? manualOwners : null;
            result = await Save(game, library, existingId, steamFields, igdbMatch, createOnly, token);
        }
        finally { manualBlacklist.Mutations.Release(); }
        if (library?.AppId is int savedApp && result is ObjectResult { Value: GameDetails })
            await igdbQueue.AfterCommit([savedApp], token);
        return result;
    }

    private async Task<IActionResult> Save(GameDetails game, LibraryGame? library, ObjectId? existingId,
        BsonDocument? steamFields, IgdbGame? igdbMatch, bool createOnly, CancellationToken token)
    {
        if (library is not null || existingId is not null || igdbMatch is not null)
        {
            try
            {
                GameDetails? target = null;
                if (!createOnly && igdbMatch != null)
                {
                    // An IGDB match is supplemental on Steam editions. Multiple editions can
                    // share that ID, so never let an upsert pick one of them arbitrarily.
                    var matches = await _games.Find(item => item.IgdbId == igdbMatch.Id)
                        .Project<GameDetails>(StorePrices.ProductFields)
                        .Limit(2).ToListAsync(token);
                    if (matches.Any(item => item.Appid > 0))
                        return Conflict("This IGDB match is already linked to a Steam game. Open that game to edit it.");
                    if (matches.Count > 1)
                        return Conflict("Several editions use this IGDB match. Open the edition you want to edit.");
                    target = matches.SingleOrDefault();
                }
                else if (existingId is ObjectId id && library?.AppId is int appId)
                {
                    target = await _games.Find(item => item.Id == id).Project<GameDetails>(StorePrices.ProductFields)
                        .FirstOrDefaultAsync(token);
                    if (target == null) return Conflict("This edition no longer exists. Refresh the list.");
                    if (SteamIgdbMatcher.ConflictingProduct(target, appId))
                        return Conflict("IGDB lists a different Steam product for this edition. Check Provider Match before linking.");
                }
                var saved = await SaveLinked(game, library, existingId, steamFields, igdbMatch, createOnly, target, token);
                if (saved is null)
                    return Conflict("The game changed, is missing or has a different library ID. Refresh and try again.");
                changes.Publish();
                return createOnly ? CreatedAtAction(nameof(Get), new { id = saved.Id.ToString() }, saved) : Ok(saved);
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

        game.ManualFields = ["name", "platformName"];
        game.ManualPlaytimeMinutes = game.PlaytimeByUser?.ToDictionary(entry => entry.Key, entry => entry.Value.PlaytimeForever);
        if (game.OwnerLinks is { Count: > 0 } links)
        {
            // The search index contains both kinds of ownership. Freeze the
            // imported subset first, even if empty, to avoid the legacy fallback.
            game.OwnedBy!.LibraryOwners = GameOwnershipMerge.LibraryLinks(game).ToList();
            game.OwnedBy.SteamId = [.. game.OwnedBy.SteamId ?? [], .. links.Select(link => link.SteamId)];
        }
        if (!string.IsNullOrWhiteSpace(game.ShortDescription)) game.ManualFields.Add("shortDescription");
        if (game.ManualCover != null) game.ManualFields.Add("headerImage");
        await _games.InsertOneAsync(game, cancellationToken: token);
        changes.Publish();
        return CreatedAtAction(nameof(Get), new { id = game.Id.ToString() }, game);
    }

    private async Task<GameDetails?> SaveLinked(GameDetails game, LibraryGame? library, ObjectId? existingId,
        BsonDocument? steamFields, IgdbGame? igdbMatch, bool createOnly, GameDetails? target, CancellationToken token)
    {
        var filters = Builders<GameDetails>.Filter;
        // A persisted document always has an _id. Neither a submission nor a
        // fresh IGDB add may overwrite an edition linked during this request.
        FilterDefinition<GameDetails> filter;
        if (createOnly) filter = filters.Exists(item => item.Id, false);
        else if (igdbMatch != null)
        {
            filter = filters.Eq(item => item.IgdbId, igdbMatch.Id);
            filter &= target == null ? filters.Exists(item => item.Id, false)
                : filters.Eq(item => item.Id, target.Id) & !filters.Gt(item => item.Appid, 0);
        }
        else filter = existingId is ObjectId id ? filters.Eq(item => item.Id, id) : library!.Filter;
        if (target != null) filter &= GameFieldSync.Revision(target.EditRevision) & StorePrices.ProductGuard(target);
        var allowInsert = existingId is null && target == null;
        var fields = new BsonDocument
        {
            { "editRevision", GameFieldSync.NextRevision() },
            { "type", LibraryGame.IfMissing("type", "game") },
            { "LastModifiedTime", LibraryGame.Literal(game.LastModifiedTime) }
        };
        var manualFields = new BsonArray();
        if (!string.IsNullOrWhiteSpace(game.Name))
        {
            fields["name"] = LibraryGame.Literal(game.Name);
            manualFields.Add("name");
        }
        else if (igdbMatch is not null)
            GameFieldSync.Provider(fields, "name", LibraryGame.Literal(igdbMatch.Name), "IGDB",
                replace: GameFieldSync.Empty("name"));
        if (!string.IsNullOrWhiteSpace(game.PlatformName))
        {
            fields["platformName"] = LibraryGame.Literal(game.PlatformName);
            manualFields.Add("platformName");
        }
        if (library?.AppId is int appId)
        {
            if (existingId is not null) filter &= library.Filter | filters.Eq(item => item.Appid, null);
            if (steamFields is null)
            {
                var newSteamLink = existingId is null
                    ? new BsonDocument("$eq", new BsonArray { "$_id", game.Id })
                    : new BsonDocument("$eq", new BsonArray { LibraryGame.IfMissing("appid", 0), 0 });
                fields["needsSteamMetadata"] = GameFieldSync.When(newSteamLink, true,
                    LibraryGame.IfMissing("needsSteamMetadata", "$$REMOVE"));
                // Switching an existing edition to Steam changes its ITAD lookup key.
                // Re-saving the same Steam identity must preserve current prices.
                if (existingId.HasValue) PriceProductState.Clear(fields, newSteamLink);
            }
            fields["appid"] = appId;
        }
        else if (library?.Key is string key)
        {
            if (existingId is not null) filter &= library.Filter | filters.Eq(item => item.LibraryGameKey, null);
            fields["libraryGameKey"] = LibraryGame.Literal(key);
            GameFieldSync.Provider(fields, "librarySource", LibraryGame.Literal(library.Source), "Library");
        }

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
            fields["headerArt"] = LibraryGame.Literal(game.HeaderArt!.ToBsonDocument());
            manualFields.Add("headerImage");
        }
        GameFieldSync.Overrides(fields, manualFields.Select(name => name.AsString));

        if (game.OwnedBy?.SteamId is { Count: > 0 } steamIds)
            fields["ownedBy"] = LibraryGame.WithOwners(steamIds, library?.Source);
        LibraryGame.PreserveCopies(fields);

        List<OwnerLink>? editorLinks = null;
        if (game.ManualOwners != null || game.OwnerLinks != null)
        {
            // Compare using the same Unicode rules as the form and combined detail.
            // A concurrent edit must never be silently overwritten by this addition.
            var stored = createOnly ? null : await _games.Find(filter).Project<GameDetails>(Builders<GameDetails>.Projection
                .Include(item => item.ManualOwners).Include(item => item.OwnerLinks)
                .Include(item => item.EditRevision)).FirstOrDefaultAsync(token);
            if (stored is null)
            {
                if (!allowInsert) return null;
                filter &= GameFieldSync.Revision(0);
                if (game.ManualOwners != null) filter &= filters.Exists(item => item.ManualOwners, false);
                if (game.OwnerLinks != null) filter &= filters.Exists(item => item.OwnerLinks, false);
            }
            else
            {
                allowInsert = false;
                filter &= filters.Eq(item => item.Id, stored.Id) & GameFieldSync.Revision(stored.EditRevision);
            }
            if (game.ManualOwners is { } namedOwners)
            {
                var owners = AddOwners(stored?.ManualOwners ?? [], namedOwners);
                fields["manualOwners"] = LibraryGame.Literal(new BsonArray(owners.Select(owner => owner.ToBsonDocument())));
            }
            if (game.OwnerLinks is { } additions)
            {
                var map = platforms.Current;
                editorLinks = [.. stored?.OwnerLinks ?? []];
                foreach (var link in additions)
                    if (!editorLinks.Any(existing => existing.SteamId == link.SteamId &&
                        map.Id(existing.Platform).Equals(map.Id(link.Platform), StringComparison.OrdinalIgnoreCase)))
                        editorLinks.Add(link);
                if (editorLinks.Count > MaxOwners) return null;
            }
        }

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

        var stages = new List<BsonDocument>
        {
            new("$set", new BsonDocument("_id", LibraryGame.IfMissing("_id", game.Id)))
        };
        if (steamFields is not null) stages.Add(new("$set", steamFields));
        stages.Add(new("$set", fields));
        if (igdbMatch is not null)
        {
            var map = platforms.Current;
            var metadata = GameMetadataController.MetadataFields(igdbMatch, clock.GetUtcNow(), map);
            if (target?.ItadId != null) PriceProductState.Compare(target, igdbMatch.Listings(map), map).Apply(metadata);
            stages.Add(new("$set", metadata));
        }
        // Apply self-ownership after any admin-supplied imports so the editor
        // can remove this link without dropping imported copies.
        if (editorLinks != null) stages.Add(new("$set", new BsonDocument
        {
            { "ownerLinks", LibraryGame.LinkDocuments(editorLinks) },
            { "ownedBy", LibraryGame.WithEditorLinks(editorLinks) }
        }));
        var update = new PipelineUpdateDefinition<GameDetails>(stages.ToArray());
        return await _games.FindOneAndUpdateAsync(filter, update, new FindOneAndUpdateOptions<GameDetails>
        {
            IsUpsert = allowInsert,
            ReturnDocument = ReturnDocument.After,
            Projection = GameFieldSync.PublicFields
        }, token);
    }

    internal static List<ManualGameOwner> AddOwners(IEnumerable<ManualGameOwner> existing,
        IEnumerable<ManualGameOwner> additions)
    {
        var owners = new Dictionary<string, ManualGameOwner>(StringComparer.OrdinalIgnoreCase);
        foreach (var owner in existing.Concat(additions))
        {
            if (!owners.TryGetValue(owner.Name, out var saved)) owners.Add(owner.Name, owner);
            else if (owner.PlaytimeMinutes.HasValue)
                owners[owner.Name] = saved with { PlaytimeMinutes = owner.PlaytimeMinutes };
        }
        return owners.Values.ToList();
    }

    private async Task<IActionResult> Commit(ObjectId id, long revision, UpdateDefinition<GameDetails> update,
        CancellationToken token, ObjectId? expectedRoot = null, IEnumerable<string>? compatibleEditions = null,
        FilterDefinition<GameDetails>? expected = null)
    {
        var filter = GameFieldSync.Revision(revision);
        if (expected != null) filter &= expected;
        switch (await merges.Edit(id, filter, update, token, expectedRoot, compatibleEditions))
        {
            case GameMerges.MergeResult.Missing: return NotFound("This game is no longer in the catalog.");
            case GameMerges.MergeResult.Stale: return Conflict("This game changed or was merged. Reload before saving again.");
            default:
                changes.Publish();
                return NoContent();
        }
    }

    [HttpGet("by-id/{id}")]
    [ProducesResponseType<GameDetailResponse>(200)]
    public async Task<IActionResult> Get(string id, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out var gameId)) return NotFound();
        var game = await _games.Find(item => item.Id == gameId)
            .Project<GameDetails>(GameFieldSync.PublicFields)
            .FirstOrDefaultAsync(token);
        if (game is null) return NotFound();
        var combined = await merges.Combine(game, await merges.Read(token), token);
        (await users.ReadIdentitiesAsync(token)).Collapse(combined);
        return Ok(new GameDetailResponse(combined, await HttpContext.CanReadOwners()));
    }

    [HttpPost("merge")]
    [Authorize(Policy = Access.Admin)]
    public async Task<IActionResult> Merge([FromBody] GameMergeRequest request, CancellationToken token)
    {
        if (!ObjectId.TryParse(request.SourceId, out var source) || !ObjectId.TryParse(request.TargetId, out var target) ||
            source == target)
            return BadRequest("Choose two different games.");

        switch (await merges.Merge(source, target, token, User.Identity?.Name ?? "Admin", request.ExpectedRevision))
        {
            case GameMerges.MergeResult.Missing: return NotFound("One of the games is no longer in the catalog.");
            case GameMerges.MergeResult.Stale: return Conflict("The games changed. Search the catalog again before merging.");
            default:
                changes.Publish();
                return NoContent();
        }
    }

    [HttpGet("by-id/{id}/cover")]
    public async Task<IActionResult> GetCover(string id, [FromQuery] string? slot, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out var gameId) || slot is not (null or "header" or "portrait")) return NotFound();
        var game = _games.Find(item => item.Id == gameId);
        var cover = slot == "portrait" ? await game.Project(item => item.ManualPortrait).FirstOrDefaultAsync(token)
            : await game.Project(item => item.ManualCover).FirstOrDefaultAsync(token);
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
            { "editRevision", GameFieldSync.NextRevision() },
            { "name", LibraryGame.Literal(title) },
            { "LastModifiedTime", DateTime.UtcNow.ToString("o") }
        };
        GameFieldSync.Overrides(fields, ["name"]);
        var update = new PipelineUpdateDefinition<GameDetails>(new[] { new BsonDocument("$set", fields) });
        return await Commit(gameId, edit.ExpectedRevision, update, token);
    }

    [HttpPost("by-id/{id}/details")]
    [Authorize(Policy = Access.Admin)]
    [RequestSizeLimit(24 * 1024 * 1024)]
    public async Task<IActionResult> EditDetails(string id, [FromBody] GameDetailsEdit edit, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out var gameId)) return NotFound();
        var root = gameId;
        if (edit.ExpectedRootId != null && !ObjectId.TryParse(edit.ExpectedRootId, out root))
            return BadRequest("Invalid title ID.");
        var fields = new BsonDocument();
        var manualFields = new List<string>();
        FilterDefinition<GameDetails>? expected;
        try
        {
            var map = platforms.Current;
            GameDetails? saved = null;
            var preserveDate = edit.HasNonIsoDate;
            if (preserveDate || edit.HasRetiredLinks(map))
            {
                // Validate retained provider date text and retired manual links
                // against this edition. Commit checks the same revision again.
                saved = await _games.Find(game => game.Id == gameId)
                    .Project<GameDetails>(Builders<GameDetails>.Projection.Include(game => game.EditRevision)
                        .Include(game => game.ReleaseDate)
                        .Include(game => game.ManualFields).Include(game => game.Storefronts))
                    .FirstOrDefaultAsync(token);
                if (saved == null) return NotFound("This game is no longer in the catalog.");
                if (saved.EditRevision != edit.ExpectedRevision) return Conflict("This game changed. Reload before saving again.");
            }
            edit.Metadata(fields, manualFields, map, saved);
            expected = await PrepareImages(gameId, edit, fields, manualFields, token);
            // A provider refresh can replace the date without advancing EditRevision.
            if (preserveDate)
                expected &= Builders<GameDetails>.Filter.Eq(game => game.ReleaseDate!.Date, edit.ReleaseDate!.Date);
            if (edit.RestoreFields is { Length: > 0 } restore)
            {
                if (restore.Length > GameFieldSync.Editable.Length || restore.Distinct().Count() != restore.Length ||
                    restore.Any(key => !GameFieldSync.Editable.Contains(key) || manualFields.Contains(key)))
                    return BadRequest("Choose a saved override to restore and leave that field unchanged.");
                expected &= GameFieldSync.CanRestore(restore);
            }
            GameFieldSync.Overrides(fields, manualFields, edit.RestoreFields);
        }
        catch (InvalidDataException error) { return BadRequest(error.Message); }
        catch (IgdbUnavailableException error) { return Problem(error.Message, statusCode: StatusCodes.Status502BadGateway); }
        if (edit.SearchAliases is { } aliases)
        {
            var distinct = aliases.Select(alias => alias?.Trim()).OfType<string>()
                .Where(alias => alias.Length != 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (distinct.Length > 32 || distinct.Any(alias => alias.Length > 200 || alias.Any(char.IsControl)))
                return BadRequest("Enter up to 32 search aliases of up to 200 characters each, one per line.");
            fields["searchAliases"] = LibraryGame.Literal(new BsonArray(distinct));
        }
        if (edit.OwnerLinks is { } links)
        {
            if (links.Count > MaxOwners) return BadRequest($"Add up to {MaxOwners} owner links.");
            var normalized = new List<OwnerLink>();
            var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var link in links)
            {
                var steamId = link?.SteamId?.Trim();
                var platform = link?.Platform?.Trim();
                if (steamId is not { Length: 17 } || !steamId.All(char.IsAsciiDigit))
                    return BadRequest("Choose a linked account for each owner.");
                if (platform is not { Length: > 0 and <= 80 } || platform.Any(char.IsControl))
                    return BadRequest("Enter an ownership platform of up to 80 characters.");
                if (!unique.Add(steamId + ":" + platforms.Current.Id(platform)))
                    return BadRequest("Each owner and platform combination can only be added once.");
                normalized.Add(new OwnerLink(steamId, platform));
            }
            var ids = normalized.Select(link => link.SteamId).Distinct().ToArray();
            if (ids.Length > 0 && (await users.GetSteamMappingsAsync(token, ids)).Count != ids.Length)
                return BadRequest("One or more linked owners no longer exist. Refresh the page and try again.");

            fields["ownerLinks"] = LibraryGame.LinkDocuments(normalized);
            fields["ownedBy"] = LibraryGame.WithEditorLinks(normalized);
        }
        LibraryGame.PreserveCopies(fields);
        if (edit.RemoveNamedOwners is { Count: > 0 } remove)
        {
            if (remove.Count > MaxOwners || remove.Any(name => string.IsNullOrWhiteSpace(name) || name.Length > 80))
                return BadRequest("Choose valid named owners to remove.");
            fields["manualOwners"] = new BsonDocument("$filter", new BsonDocument
            {
                { "input", LibraryGame.IfMissing("manualOwners", new BsonArray()) },
                { "cond", new BsonDocument("$not", new BsonArray
                    { new BsonDocument("$in", new BsonArray { "$$this.name", LibraryGame.Literal(new BsonArray(remove)) }) }) }
            });
        }
        if (fields.ElementCount == 0) return BadRequest("Enter a change to save.");
        fields["LastModifiedTime"] = clock.GetUtcNow().UtcDateTime.ToString("o");
        fields["editRevision"] = GameFieldSync.NextRevision();
        var update = new PipelineUpdateDefinition<GameDetails>(new[] { new BsonDocument("$set", fields) });
        return await Commit(gameId, edit.ExpectedRevision, update, token, root, expected: expected);
    }

    [HttpPost("by-id/{id}/party-play")]
    [Authorize(Policy = Access.Admin)]
    public async Task<IActionResult> SetPartyPlay(string id, [FromBody] PartyPlayEdit edit, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out var gameId)) return NotFound();
        var updates = Builders<GameDetails>.Update;
        var profile = edit.PartyPlay?.Normalized(platforms.Current);
        var root = gameId;
        if (edit.ExpectedRootId != null && !ObjectId.TryParse(edit.ExpectedRootId, out root))
            return BadRequest("Invalid title ID.");
        var editions = (profile?.EditionIds ?? []).Concat(profile?.Mod?.EditionIds ?? [])
            .Concat((profile?.AdditionalModes ?? []).SelectMany(mode => mode.EditionIds ?? []));
        var update = profile is null
            ? updates.Unset(game => game.PartyPlay)
            : updates.Set(game => game.PartyPlay, profile);
        return await Commit(gameId, edit.ExpectedRevision, update.Inc(game => game.EditRevision, 1L), token, root, editions);
    }

    [HttpDelete("by-id/{id}")]
    [Authorize(Policy = Access.Admin)]
    public async Task<IActionResult> Delete(string id, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out var gameId)) return NotFound();
        var result = await merges.Delete(Builders<GameDetails>.Filter.Where(item => item.Id == gameId && item.Appid == null), token);
        if (result == GameMerges.MergeResult.Missing) return NotFound();
        if (result == GameMerges.MergeResult.Stale) return Conflict("This game is part of a merged title.");

        changes.Publish();
        return NoContent();
    }
}

public sealed record GameMergeRequest(string? SourceId, string? TargetId, long? ExpectedRevision = null);

public abstract class VersionedEdit
{
    [JsonRequired, Range(0, long.MaxValue)] public long ExpectedRevision { get; set; }
}

public sealed class GameTitleEdit : VersionedEdit
{
    [StringLength(200)] public string? Name { get; set; }
}

public sealed class PartyPlayEdit : VersionedEdit
{
    public string? ExpectedRootId { get; set; }
    [JsonRequired] public PartyPlay? PartyPlay { get; set; }
}

public class NewGameForm
{
    public int? AppId { get; set; }
    public long? IgdbId { get; set; }
    [StringLength(200)] public string? Name { get; set; }
    [StringLength(80)] public string? Platform { get; set; }
    [StringLength(4000)] public string? Description { get; set; }
    public IFormFile? Cover { get; set; }
    public bool? AddMe { get; set; }
    [StringLength(64)] public string? ExpectedOwner { get; set; }
}

public sealed class ManualGameForm : NewGameForm
{
    [StringLength(24)] public string? ExistingGameId { get; set; }
    [StringLength(80)] public string? LibrarySource { get; set; }
    [StringLength(250)] public string? LibraryGameId { get; set; }
    public List<ManualOwnerForm> Owners { get; set; } = [];
}

public sealed class ManualOwnerForm
{
    [StringLength(17)] public string? SteamId { get; set; }
    [StringLength(80)] public string? Name { get; set; }
    public int? PlaytimeMinutes { get; set; }
}
