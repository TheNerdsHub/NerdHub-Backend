using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Security.Claims;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController]
[Authorize(Policy = Access.Admin)]
[Route("api/Games/metadata")]
public sealed class GameMetadataController(IMongoClient client, GameMerges merges, IgdbClient igdb,
    CatalogChanges changes, TimeProvider clock, UpdateJobs jobs, SteamService steam, ManualGameBlacklist blacklist,
    SteamMatchReview steamReview, PlatformRegistry platforms, IMemoryCache cache, IConfiguration settings) : ControllerBase
{
    private const int PageSize = 20;
    private readonly IMongoCollection<GameDetails> _games =
        client.GetDatabase("NH-Games").GetCollection<GameDetails>("games");
    private static readonly FilterDefinitionBuilder<GameDetails> Games = Builders<GameDetails>.Filter;
    private static readonly FilterDefinition<GameDetails> HasSteamId = Games.Gt(game => game.Appid, 0);
    private static readonly FilterDefinition<GameDetails> PendingSteam = HasSteamId & Games.Eq(game => game.NeedsSteamMetadata, true);
    private static readonly FilterDefinition<GameDetails> WithoutIgdb = Games.Eq(game => game.IgdbId, null);
    private static readonly ProjectionDefinitionBuilder<GameDetails> Fields = Builders<GameDetails>.Projection;

    [HttpGet("unlinked")]
    public async Task<object> Unlinked([FromQuery] int page, [FromQuery] string? queue, [FromQuery] string? sort,
        CancellationToken token)
    {
        var state = await merges.Read(token);
        var filter = queue switch
        {
            "steam-igdb" => SteamIgdbMatcher.Candidates(await steam.GetBlacklistAsync(token), includeConflicts: true),
            "igdb" => await steamReview.Candidates(state, token) & !SteamMatchReview.Ignored,
            "ignored" => state.Roots & SteamMatchReview.Ignored,
            "match" => state.Roots & !HasSteamId & WithoutIgdb,
            _ => (state.Roots & !HasSteamId & WithoutIgdb) | await RefreshableSteam(token)
        };
        var total = await _games.CountDocumentsAsync(filter, cancellationToken: token);
        var lastPage = (int)Math.Clamp((total + PageSize - 1) / PageSize, 1, int.MaxValue / PageSize);
        page = Math.Clamp(page, 1, lastPage);
        var order = Builders<GameDetails>.Sort;
        var byName = order.Ascending(game => game.Name).Ascending(game => game.Id);
        var ordered = queue == "ignored" ? sort switch
        {
            "name" => byName,
            "name-desc" => order.Descending(game => game.Name).Ascending(game => game.Id),
            "oldest" => order.Ascending(game => game.SteamMatchIgnoredAt).Ascending(game => game.Name).Ascending(game => game.Id),
            _ => order.Descending(game => game.SteamMatchIgnoredAt).Ascending(game => game.Name).Ascending(game => game.Id)
        } : byName;
        var skip = (page - 1) * PageSize;
        var fields = Fields.Include(game => game.Name).Include(game => game.Appid)
            .Include(game => game.LibrarySource).Include(game => game.PlatformName).Include(game => game.IsPlayniteImport)
            .Include(game => game.SteamMatchIgnoredAt);
        // Supplemental matches belong to individual editions, including merged children.
        // Put decisions with known candidates before unchecked and unmatched games across all pages.
        var games = queue == "steam-igdb"
            ? await _games.Aggregate().Match(filter)
                .Project<GameDetails>(fields.Include(game => game.SteamIgdbStatus).Include(game => game.SteamIgdbCandidates)
                    .Include(game => game.SteamIgdbConflictAt).Include(game => game.IgdbId))
                .AppendStage<GameDetails>(new BsonDocument("$set", new BsonDocument("needsReview",
                    new BsonDocument("$or", new BsonArray
                    {
                        new BsonDocument("$in", new BsonArray { "$steamIgdbStatus", new BsonArray { "ambiguous", "duplicate" } }),
                        new BsonDocument("$gt", new BsonArray { "$steamIgdbConflictAt", BsonNull.Value })
                    }))))
                .Sort(order.Descending("needsReview").Ascending(game => game.Name).Ascending(game => game.Id))
                .Skip(skip).Limit(PageSize).ToListAsync(token)
            : await _games.Find(filter).Sort(ordered).Skip(skip).Limit(PageSize)
                .Project<GameDetails>(fields).ToListAsync(token);
        var items = games.Select(game => new
        {
            game.Id, game.Name, game.Appid, game.LibrarySource, game.PlatformName, game.IsPlayniteImport,
            game.SteamMatchIgnoredAt, steamIgdbStatus = game.SteamIgdbReviewStatus,
            steamIgdbCandidates = game.SteamIgdbConflictAt.HasValue && game.IgdbId.HasValue
                ? [game.IgdbId.Value] : game.SteamIgdbCandidates,
            canBlacklist = game.Appid is not > 0 && queue is not ("igdb" or "ignored" or "steam-igdb") && !state.Contains(game.Id)
        });
        return new { items, total, page, lastPage, igdbEnabled = igdb.Enabled };
    }

    [HttpGet("pending-steam")]
    public async Task<int[]> PendingSteamIds(CancellationToken token)
    {
        var pending = await RefreshableSteam(token);
        return (await _games.Find(pending).Project(game => game.Appid).ToListAsync(token))
            .OfType<int>().Distinct().Order().ToArray();
    }

    [HttpPost("pending-steam")]
    public async Task<IActionResult> RefreshSteam([FromBody] int[] appIds, CancellationToken token)
    {
        if (appIds.Length == 0 || appIds.Any(id => id <= 0))
            return BadRequest("Select at least one pending Steam app.");
        var refreshable = await RefreshableSteam(token);
        var pending = await _games.Find(refreshable &
                Games.In(game => game.Appid, appIds.Distinct().Select(id => (int?)id)))
            .Project(game => game.Appid).ToListAsync(token);
        if (pending.Count == 0) return Conflict("These apps are no longer pending. Refresh the list.");
        var operationId = await jobs.EnqueueAsync(new UpdateJob
        {
            Kind = UpdateJobKind.PendingMetadata,
            AppIds = pending.OfType<int>().Distinct().Order().ToList()
        }, token);
        return Accepted(new { operationId });
    }

    private async Task<FilterDefinition<GameDetails>> RefreshableSteam(CancellationToken token)
    {
        var blocked = await steam.GetBlacklistAsync(token);
        return blocked.Count == 0 ? PendingSteam : PendingSteam & Games.Nin(game => game.Appid, blocked.Select(id => (int?)id));
    }

    [HttpGet("manual-blacklist")]
    public async Task<object> ManualBlacklist(CancellationToken token) =>
        (await blacklist.List(token)).Select(entry => new { id = entry.GameId, entry.Name, entry.Platform, entry.Source });

    [HttpDelete("manual-blacklist/{id}")]
    public async Task<IActionResult> Unblock(string id, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out var gameId)) return BadRequest("Choose a valid blacklist entry.");
        await blacklist.Mutations.WaitAsync(token);
        try { await blacklist.Remove(gameId, token); }
        finally { blacklist.Mutations.Release(); }
        return NoContent();
    }

    [HttpPost("by-id/{id}/blacklist-and-delete")]
    public async Task<IActionResult> Exclude(string id, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out var gameId)) return BadRequest("Choose a valid NerdHub game.");
        await blacklist.Mutations.WaitAsync(token);
        try
        {
            var identity = Games.Eq(game => game.Id, gameId);
            var game = await _games.Find(identity).Project<GameDetails>(Fields.Include(item => item.Appid)
                .Include(item => item.IgdbId).Include(item => item.Name).Include(item => item.LibraryGameKey)
                .Include(item => item.LibrarySource).Include(item => item.PlatformName)).FirstOrDefaultAsync(token);
            if (game is null)
                return await blacklist.WasRemoved(gameId, token) ? NoContent() : NotFound("This game has already been removed.");
            var state = await merges.Read(token);
            if (game.Appid is > 0 || game.IgdbId is not null || state.Contains(gameId))
                return Conflict("Only unlinked games outside a merged title can be blacklisted and deleted here.");

            var key = ManualGameBlacklist.Key(game.LibraryGameKey, game.Name, game.PlatformName);
            var added = await blacklist.Add(new(key, game.Id, game.Name, game.PlatformName, game.LibrarySource), token);
            var deleted = await merges.Delete(identity & !HasSteamId & WithoutIgdb, token);
            if (deleted != GameMerges.MergeResult.Saved && await _games.Find(identity).AnyAsync(token))
            {
                if (added) await blacklist.Remove(gameId, token);
                return Conflict("This game changed. Refresh the list and try again.");
            }
            changes.Publish();
            return NoContent();
        }
        finally { blacklist.Mutations.Release(); }
    }

    [HttpPost("by-id/{id}/ignore-steam-match")]
    public async Task<IActionResult> IgnoreSteamMatch(string id, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out var gameId)) return BadRequest("Choose a valid NerdHub game.");
        var state = await merges.Read(token);
        var filter = Games.Eq(game => game.Id, gameId) & state.Roots & SteamMatchReview.Candidate;
        var result = await _games.UpdateOneAsync(filter & !SteamMatchReview.Ignored,
            SteamMatchReview.MarkIgnored(clock.GetUtcNow().UtcDateTime), cancellationToken: token);
        return result.MatchedCount > 0 || await _games.Find(filter & SteamMatchReview.Ignored).AnyAsync(token)
            ? NoContent() : NotFound("This game is no longer waiting for a Steam match.");
    }

    [HttpDelete("by-id/{id}/ignore-steam-match")]
    public async Task<IActionResult> RestoreSteamMatch(string id, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out var gameId)) return BadRequest("Choose a valid NerdHub game.");
        var filter = Games.Eq(game => game.Id, gameId) & Games.Ne(game => game.IgnoreSteamMatch, null);
        var update = Builders<GameDetails>.Update.Set(game => game.IgnoreSteamMatch, false)
            .Unset(game => game.SteamMatchIgnoredAt);
        var result = await _games.UpdateOneAsync(filter, update, cancellationToken: token);
        return result.MatchedCount == 0 ? NotFound("This game is no longer on the Steam ignore list.") : NoContent();
    }

    [HttpGet("by-id/{id}/steam")]
    public async Task<IActionResult> SearchSteam(string id, [FromQuery, StringLength(200)] string? title, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out var gameId)) return BadRequest("Choose a valid NerdHub game.");
        var state = await merges.Read(token);
        var game = await _games.Find(Games.Eq(item => item.Id, gameId) & state.Roots & SteamMatchReview.Candidate)
            .Project<GameDetails>(Fields.Include(item => item.Name)).FirstOrDefaultAsync(token);
        if (game is null) return NotFound("This game is no longer waiting for a Steam match.");
        var query = string.IsNullOrWhiteSpace(title) ? game.Name?.Trim() : title.Trim();
        if (string.IsNullOrEmpty(query)) return Ok(Array.Empty<object>());
        SteamService.SteamTitle[] results;
        try { results = await steam.SearchTitlesAsync(query, token); }
        catch (Exception error) when (SteamMatchReview.LookupFailed(error, token))
        { return Problem("Steam search is temporarily unavailable.", statusCode: StatusCodes.Status502BadGateway); }

        var blocked = await steam.GetBlacklistAsync(token);
        var ids = results.Select(item => (int?)item.Id);
        var catalog = (await _games.Find(Games.In(item => item.Appid, ids)).Project(item => item.Appid)
            .ToListAsync(token)).ToHashSet();
        return Ok(results.Where(item => !blocked.Contains(item.Id)).Select(item => new
        {
            appId = item.Id, item.Name, inCatalog = catalog.Contains(item.Id),
            similarity = PlayniteDuplicateIndex.TitleMatch(game.Name ?? query, item.Name)
        }).OrderByDescending(item => item.similarity));
    }

    [HttpGet("steam")]
    public async Task<IActionResult> SearchSteamCatalog([FromQuery, StringLength(200)] string? title, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(title)) return BadRequest("Enter a Steam game title.");
        try
        {
            var results = await steam.SearchTitlesAsync(title.Trim(), token);
            var blocked = await steam.GetBlacklistAsync(token);
            return Ok(results.Where(item => !blocked.Contains(item.Id)).Select(item => new { item.Id, item.Name }));
        }
        catch (Exception error) when (SteamMatchReview.LookupFailed(error, token))
        { return Problem("Steam search is temporarily unavailable.", statusCode: StatusCodes.Status502BadGateway); }
    }

    [HttpPost("by-id/{id}/steam")]
    public async Task<IActionResult> LinkSteam(string id, [FromBody] SteamLink request, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out var gameId) || request.AppId <= 0)
            return BadRequest("Choose a NerdHub game and a Steam app.");
        var identity = Games.Eq(game => game.Id, gameId);
        var game = await _games.Find(identity).Project<GameDetails>(StorePrices.ProductFields).FirstOrDefaultAsync(token);
        if (game is null) return NotFound("This game is no longer in the catalog.");
        if (game.Appid == request.AppId && game.IgdbId is not null) return NoContent();
        if (game.Appid is > 0 || game.IgdbId is null) return Conflict("Choose an IGDB-linked game without a Steam app.");

        GameDetails? details = null;
        if (!request.MergeExisting)
        {
            if (SteamIgdbMatcher.ConflictingProduct(game, request.AppId))
                return Conflict("IGDB lists a different Steam product for this edition. Check Provider Match before linking.");
            try { details = await steam.LookupTitleAsync(request.AppId, token); }
            catch (Exception error) when (SteamMatchReview.LookupFailed(error, token))
            { return Problem("Steam details are temporarily unavailable.", statusCode: StatusCodes.Status502BadGateway); }
            if (details?.Type != "game") return BadRequest("Steam did not return a game for this app ID.");
        }

        await blacklist.Mutations.WaitAsync(token);
        try
        {
            var state = await merges.Read(token);
            if ((await steam.GetBlacklistAsync(token)).Contains(request.AppId)) return Conflict("This Steam app is blacklisted.");

            var existing = await _games.Find(Games.Eq(item => item.Appid, request.AppId))
                .Project<GameDetails>(Fields.Include(item => item.Id).Include(item => item.Type)).FirstOrDefaultAsync(token);
            if (existing is not null)
            {
                if (existing.Type is not (null or "game")) return Conflict("Choose a Steam game.");
                if (existing.Id == gameId) return NoContent();
                var target = state.Root(existing.Id);
                if (state.Root(gameId) == target) return NoContent();
                if (!request.MergeExisting) return Conflict("This Steam app already exists in NerdHub. Confirm the merge to link it.");
                if (!await _games.Find(identity & !HasSteamId & Games.Eq(item => item.IgdbId, game.IgdbId)).AnyAsync(token))
                    return Conflict("The catalog changed. Refresh the list and try again.");
                if (await merges.Merge(gameId, target, token, User.Identity?.Name ?? "Admin") != GameMerges.MergeResult.Saved)
                    return Conflict("The catalog changed. Refresh the list and try again.");
            }
            else
            {
                if (details is null) return Conflict("The Steam entry was removed. Search again to review the match.");
                if (state.Root(gameId) != gameId) return Conflict("This game was merged. Refresh the list.");
                var fields = SteamService.MetadataFields(details);
                fields["appid"] = request.AppId;
                // Future price lookups use the Steam app exclusively.
                PriceProductState.Clear(fields);
                LibraryGame.PreserveCopies(fields);
                fields["editRevision"] = GameFieldSync.NextRevision();
                var filter = identity & state.Roots & !HasSteamId & Games.Eq(item => item.IgdbId, game.IgdbId)
                    & GameFieldSync.Revision(game.EditRevision) & StorePrices.ProductGuard(game);
                try
                {
                    var update = new PipelineUpdateDefinition<GameDetails>(new[] { new BsonDocument("$set", fields) });
                    if ((await _games.UpdateOneAsync(filter, update, cancellationToken: token)).MatchedCount == 0)
                        return Conflict("The catalog changed. Refresh the list and try again.");
                }
                catch (MongoWriteException error) when (error.WriteError.Category == ServerErrorCategory.DuplicateKey)
                { return Conflict("This Steam app was just added to NerdHub. Search again to review the merge."); }
                catch (MongoCommandException error) when (error.Code == 11000)
                { return Conflict("This Steam app was just added to NerdHub. Search again to review the merge."); }
            }

            changes.Publish();
            return NoContent();
        }
        finally { blacklist.Mutations.Release(); }
    }

    [HttpGet("artwork")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Artwork([FromQuery] string? after, [FromQuery(Name = "id")] string[] ids,
        CancellationToken token)
    {
        if (!igdb.Enabled) return Problem("IGDB is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
        var filter = Games.Gt(item => item.IgdbId, 0L);
        if (ids.Length > 0)
        {
            if (after != null || ids.Length > PageSize)
                return BadRequest("Choose up to 20 editions or a page cursor.");
            var selected = new HashSet<ObjectId>();
            foreach (var value in ids)
                if (!ObjectId.TryParse(value, out var key) || !selected.Add(key))
                    return BadRequest("Supply distinct NerdHub edition IDs.");
            filter &= Games.In(item => item.Id, selected);
        }
        if (after != null)
        {
            if (!ObjectId.TryParse(after, out var cursor)) return BadRequest("Invalid artwork page.");
            filter &= Games.Gt(item => item.Id, cursor);
        }
        // Treat legacy binary uploads as manual even when they have no URL or override marker.
        // Only send the marker across the wire, never the potentially multi-megabyte image.
        var projection = new BsonDocument
        {
            { "igdbId", 1 }, { "appid", 1 }, { "name", 1 }, { "platformName", 1 }, { "headerImage", GameFieldSync.HeaderUrl },
            { "manualFields", GameFieldSync.ManualNames }
        };
        var rows = await _games.Find(filter).SortBy(item => item.Id).Limit(PageSize + 1)
            .Project<GameDetails>(projection).ToListAsync(token);
        // A saved comparison must not silently shrink when a game is unlinked or removed.
        if (ids.Length > 1 && rows.Count != ids.Length)
            return Conflict("An edition is no longer linked to IGDB. Review the selected editions.");
        var batch = rows.Take(PageSize).ToArray();
        try
        {
            var matches = ids.Length != 1 ? await igdb.ArtBatch(batch.Select(row => row.IgdbId!.Value), token)
                : batch.FirstOrDefault()?.IgdbId is long gameId && await igdb.Art(gameId, token) is { } match
                    ? [match] : Array.Empty<IgdbGame>();
            return Ok(new
            {
                items = batch.Select(row => GameArtwork.Preview(row, matches.FirstOrDefault(m => m.Id == row.IgdbId))),
                next = rows.Count > batch.Length ? batch[^1].Id.ToString() : null
            });
        }
        catch (IgdbUnavailableException error) { return Problem(error.Message, statusCode: StatusCodes.Status502BadGateway); }
    }

    [HttpGet("igdb")]
    public async Task<IActionResult> Search([FromQuery, StringLength(200)] string? title, [FromQuery] long? id,
        CancellationToken token)
    {
        var query = title?.Trim();
        var hasTitle = !string.IsNullOrEmpty(query);
        if (id.HasValue == hasTitle || id is <= 0)
            return BadRequest("Enter either a title or a positive IGDB ID.");
        if (!igdb.Enabled) return Problem("IGDB is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
        try
        {
            IgdbGame[] games;
            if (id is long gameId)
            {
                var match = await igdb.SearchById(gameId, token);
                games = match is null ? [] : [match];
            }
            else games = await igdb.Search(query!, token);
            return Ok(games.Select(game => new
            {
                game.Id, game.Name, game.Slug, year = game.ReleasedAt?.Year, type = game.GameType?.Type,
                platforms = game.Platforms?.Select(platform => platform.Name), cover = game.CoverUrl("cover_small")
            }));
        }
        catch (IgdbUnavailableException error)
        {
            return Problem(error.Message, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private string Actor => User.FindFirstValue("sub") == null ? "local" : MemberKey.For(User, settings);
    private sealed record PendingLink(string Actor, ObjectId Edition, ObjectId Root, long Revision,
        long? Before, IgdbGame Match, long PlatformRevision, int? SteamAppId, ObjectId? Duplicate,
        FilterDefinition<GameDetails>? DiscoveryGuard, PriceProductState? Prices);

    private Task<ObjectId?> OtherEdition(ObjectId edition, long igdbId, CancellationToken token) =>
        _games.Find(row => row.Id != edition && row.IgdbId == igdbId).SortBy(row => row.Id)
            .Project(row => (ObjectId?)row.Id).FirstOrDefaultAsync(token);

    [HttpPost("by-id/{id}/igdb-preview")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Preview(string id, [FromBody] IgdbPreview request, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out var gameId) || request.IgdbId <= 0)
            return BadRequest("Choose an edition and a positive IGDB result.");
        if (!igdb.Enabled) return Problem("IGDB is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
        var game = await _games.Find(row => row.Id == gameId).Project<GameDetails>(new BsonDocument
        {
            { "appid", 1 }, { "igdbId", 1 }, { "type", 1 }, { "editRevision", 1 }, { "name", 1 },
            { "manualFields", GameFieldSync.ManualNames }, { "storefronts", 1 }, { "providerDefaults.storefronts", 1 },
            { "storefrontsCheckedAt", 1 }, { "steamIgdbConflictAt", 1 }, { "itadId", 1 }, { "itadProducts", 1 },
            { "usPrices.checkedAt", 1 }
        }).FirstOrDefaultAsync(token);
        if (game == null) return NotFound("This game is no longer in the catalog.");
        var steamAppId = game.Appid is > 0 ? game.Appid : null;
        if (steamAppId is int appId)
        {
            if (game.Type is not (null or "game")) return Conflict("Choose a Steam game.");
            if ((await steam.GetBlacklistAsync(token)).Contains(appId)) return Conflict("This Steam app is blacklisted.");
        }
        var root = (await merges.Read(token)).Root(gameId);
        if (root.ToString() != request.ExpectedRootId || game.EditRevision != request.ExpectedRevision)
            return Conflict("The edition changed. Reload it before reviewing the match.");
        IgdbGame? match;
        try { match = await igdb.Get(request.IgdbId, token); }
        catch (IgdbUnavailableException error) { return Problem(error.Message, statusCode: StatusCodes.Status502BadGateway); }
        if (match == null) return NotFound("This IGDB game could not be found.");
        var steamEvidence = steamAppId.HasValue ? SteamIgdbMatcher.Evidence(match, steamAppId.Value) : null;
        if (steamEvidence == "conflict")
            return Conflict("This IGDB game refers to another Steam app. Choose a matching edition.");
        var duplicate = steamAppId.HasValue ? await OtherEdition(gameId, match.Id, token) : null;
        var key = Guid.NewGuid().ToString("N");
        var map = platforms.Current;
        var discovery = match.Discover(map);
        // A refresh of the same IGDB record can still change a store product.
        // Reject stale previews if another discovery or price job won the race.
        FilterDefinition<GameDetails>? guard = null;
        var prices = !steamAppId.HasValue && game.IgdbId.HasValue && game.IgdbId != match.Id
            ? PriceProductState.Reset : null;
        if (game.IgdbId == match.Id)
        {
            guard = steamAppId.HasValue ? StorePrices.DiscoveryGuard(game) : StorePrices.ProductGuard(game);
            if (!steamAppId.HasValue && game.ItadId != null)
                prices = PriceProductState.Compare(game, discovery.Listings, map);
        }
        cache.Set("game-link:" + key, new PendingLink(Actor, gameId, root, game.EditRevision, game.IgdbId,
            match, map.Revision, steamAppId, duplicate, guard, prices), TimeSpan.FromMinutes(10));
        var images = steamAppId.HasValue ? [] : GameArtwork.Candidates(match);
        bool Proposed(Storefront item) => item.Url != null && !(steamAppId.HasValue && item.StoreId == "steam");
        return Ok(new
        {
            previewToken = key, previousId = game.IgdbId, currentName = game.Name, manualFields = game.ManualFields ?? [],
            steamAppId, steamEvidence, duplicateGameId = duplicate?.ToString(),
            match.Id, match.Name, match.Summary, match.ReleaseDate, genres = match.Genres?.Select(item => item.Name),
            systems = match.PlatformNames(),
            developers = match.InvolvedCompanies?.Where(item => item.Developer).Select(item => item.Company?.Name),
            publishers = match.InvolvedCompanies?.Where(item => item.Publisher).Select(item => item.Company?.Name),
            stores = discovery.Listings.Where(Proposed).Select(item => item.Name).Distinct(),
            ambiguousStores = discovery.Ambiguous.Where(Proposed).Select(item => item.Name).Distinct(),
            header = GameArtwork.Header(images), portrait = images.FirstOrDefault(item => item.Source == GameArtwork.Cover)
        });
    }

    private async Task<IActionResult> Confirm(ObjectId id, IgdbLink request, CancellationToken token)
    {
        var key = "game-link:" + request.PreviewToken;
        if (!cache.TryGetValue<PendingLink>(key, out var preview) || preview == null || preview.Actor != Actor ||
            preview.Edition != id || preview.Match.Id != request.IgdbId || preview.PlatformRevision != platforms.Current.Revision)
            return Conflict("Preview this match again before saving.");
        await blacklist.Mutations.WaitAsync(token);
        try
        {
            var filter = GameFieldSync.Revision(preview.Revision) & Games.Eq(game => game.IgdbId, preview.Before);
            if (preview.DiscoveryGuard != null) filter &= preview.DiscoveryGuard;
            if (preview.SteamAppId is int appId)
            {
                if ((await steam.GetBlacklistAsync(token)).Contains(appId)) return Conflict("This Steam app is blacklisted.");
                if (await OtherEdition(id, preview.Match.Id, token) != preview.Duplicate)
                    return Conflict("Another edition's IGDB match changed. Preview the match again.");
                filter &= Games.Eq(game => game.Appid, appId) & Games.In(game => game.Type, [null, "game"]);
            }
            else filter &= !HasSteamId;
            var map = platforms.Current;
            if (map.Revision != preview.PlatformRevision) return Conflict("Preview this match again before saving.");
            // A supplemental IGDB link never owns the Steam title, artwork, prices or other metadata.
            var fields = preview.SteamAppId.HasValue
                ? SteamIgdbMatcher.SupplementFields(preview.Match, clock.GetUtcNow(), map, "manual")
                : MetadataFields(preview.Match, clock.GetUtcNow(), map, preview.Before.HasValue);
            fields["editRevision"] = GameFieldSync.NextRevision();
            preview.Prices?.Apply(fields);
            var update = new PipelineUpdateDefinition<GameDetails>(new[] { new BsonDocument("$set", fields) });
            if (await merges.Edit(id, filter, update, token, preview.Root) != GameMerges.MergeResult.Saved)
                return Conflict("The edition changed. Reload and review the match again.");
            cache.Remove(key);
            changes.Publish();
            return NoContent();
        }
        finally { blacklist.Mutations.Release(); }
    }

    [HttpPost("by-id/{id}/igdb")]
    public async Task<IActionResult> Link(string id, [FromBody] IgdbLink request, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out var gameId) || request.IgdbId <= 0)
            return BadRequest("Choose a NerdHub game and an IGDB result.");
        if (!igdb.Enabled) return Problem("IGDB is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);

        if (request.PreviewToken != null) return await Confirm(gameId, request, token);
        var identity = Games.Eq(game => game.Id, gameId);
        var state = await merges.Read(token);
        var game = await _games.Find(identity & state.Roots)
            .Project<GameDetails>(Fields.Include(game => game.Appid).Include(game => game.IgdbId)).FirstOrDefaultAsync(token);
        if (game is null) return NotFound("This game is no longer a catalog entry.");
        if (game.Appid is > 0) return Conflict("Preview the IGDB match for this Steam edition before saving.");
        if (game.IgdbId == request.IgdbId) return NoContent();
        if (game.IgdbId is not null) return Conflict("This game already has an IGDB match.");

        IgdbGame? match;
        try { match = await igdb.Get(request.IgdbId, token); }
        catch (IgdbUnavailableException error)
        {
            return Problem(error.Message, statusCode: StatusCodes.Status502BadGateway);
        }
        if (match is null) return NotFound("This IGDB game could not be found.");

        await blacklist.Mutations.WaitAsync(token);
        try
        {
            state = await merges.Read(token);
            var filter = identity & state.Roots & !HasSteamId & WithoutIgdb;
            var fields = MetadataFields(match, clock.GetUtcNow(), platforms.Current);
            fields["editRevision"] = GameFieldSync.NextRevision();
            var update = new PipelineUpdateDefinition<GameDetails>(new[] { new BsonDocument("$set", fields) });
            var result = await _games.UpdateOneAsync(filter, update, cancellationToken: token);
            if (result.MatchedCount == 0)
            {
                if (await _games.Find(identity & Games.Eq(game => game.IgdbId, request.IgdbId)).AnyAsync(token))
                    return NoContent();
                return Conflict("This game changed. Refresh the list and try again.");
            }

            changes.Publish();
            return NoContent();
        }
        finally { blacklist.Mutations.Release(); }
    }

    internal static BsonDocument MetadataFields(IgdbGame match, DateTimeOffset now, PlatformMap map, bool relink = false)
    {
        var fields = IgdbDiscovery.Fields(match, now, map);
        fields["LastModifiedTime"] = now.UtcDateTime.ToString("o");
        BsonValue Fill(string field, bool list = false)
        {
            if (relink) return BsonBoolean.True;
            if (!list) return GameFieldSync.Empty(field);
            // An import can explicitly store [] for unknown companies or genres.
            return new BsonDocument("$in", new BsonArray
                { LibraryGame.IfMissing(field, ""), new BsonArray { "", new BsonArray() } });
        }
        void Set(string field, BsonValue value) =>
            GameFieldSync.Provider(fields, field, LibraryGame.Literal(value), "IGDB", Fill(field, value is BsonArray));

        if (!string.IsNullOrWhiteSpace(match.Name)) Set("name", match.Name);
        if (!string.IsNullOrWhiteSpace(match.Summary) || relink) Set("shortDescription", (BsonValue?)match.Summary ?? BsonNull.Value);
        if (match.ReleaseDate is string releaseDate)
            Set("releaseDate", new BsonDocument
            {
                { "date", releaseDate }, { "comingSoon", match.ReleasedAt > now }
            });
        else if (relink) Set("releaseDate", BsonNull.Value);

        if (match.Genres is { Length: > 0 } || relink)
            Set("genres", new BsonArray((match.Genres ?? []).Select(genre => new BsonDocument
            {
                { "genreId", genre.Id.ToString(CultureInfo.InvariantCulture) }, { "description", genre.Name }
            })));
        void Companies(string field, IEnumerable<IgdbCompany> companies)
        {
            var names = companies.Select(company => company.Company?.Name).OfType<string>()
                .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct().ToArray();
            if (names.Length > 0 || relink) Set(field, new BsonArray(names));
        }
        var involved = match.InvolvedCompanies ?? [];
        Companies("developers", involved.Where(company => company.Developer));
        Companies("publishers", involved.Where(company => company.Publisher));

        void Art(string field, string credit, ArtCandidate? item)
        {
            if (item == null) return;
            Set(field, item.Url);
            var origin = new ImageCredit(item.Source, item.ImageId, item.Width, item.Height) { IgdbId = match.Id };
            GameFieldSync.Provider(fields, credit, LibraryGame.Literal(origin.ToBsonDocument()), "IGDB", Fill(field), slot: field);
        }
        var candidates = GameArtwork.Candidates(match);
        Art("headerImage", "headerArt", GameArtwork.Header(candidates));
        Art("portraitImage", "portraitArt", candidates.FirstOrDefault(item => item.Source == GameArtwork.Cover));
        return fields;
    }
}

public sealed record IgdbPreview(long IgdbId, long ExpectedRevision, string ExpectedRootId);
public sealed record IgdbLink(long IgdbId, [StringLength(32)] string? PreviewToken = null);
public sealed record SteamLink(int AppId, bool MergeExisting);
