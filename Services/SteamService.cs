using System.Text.Json;
using MongoDB.Bson;
using NerdHub.Models;
using NerdHub.Models.Steam;
using MongoDB.Driver;
using NerdHub.Services.Interfaces;

namespace NerdHub.Services
{
    public class SteamService
    {
        private readonly IMongoCollection<GameDetails> _games;
        private readonly IMongoCollection<BlacklistedAppId> _blacklistedAppIdsCollection;
        private readonly ILogger<SteamService> _logger;
        private readonly SteamHttp _http;
        private readonly IProgressTracker _progressTracker;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly SteamStoreRegion _region;
        private readonly GameMerges _merges;
        private readonly PlatformRegistry _platforms;
        private readonly SteamIgdbQueue _igdbQueue;
        private readonly SemaphoreSlim _mutations;
        private static readonly JsonSerializerOptions SteamJsonOptions = SteamJson.Options;

        public SteamService(IMongoClient client, ILogger<SteamService> logger,
            IProgressTracker progressTracker, IHttpClientFactory httpClientFactory, SteamHttp http,
            SteamStoreRegion region, GameMerges merges, PlatformRegistry platforms, SteamIgdbQueue igdbQueue,
            ManualGameBlacklist blacklist)
        {
            _logger = logger;
            _progressTracker = progressTracker;
            _httpClientFactory = httpClientFactory;
            _http = http;
            _region = region;
            _merges = merges;
            _platforms = platforms;
            _igdbQueue = igdbQueue;
            _mutations = blacklist.Mutations;
            var database = client.GetDatabase("NH-Games");
            _games = database.GetCollection<GameDetails>("games");
            _blacklistedAppIdsCollection = database.GetCollection<BlacklistedAppId>("appBlacklist");
        }

        public async Task<int> BlacklistAppsAsync(int[] appIds, CancellationToken token)
        {
            var now = DateTime.UtcNow.ToString("o");
            var writes = appIds.Select(id => new UpdateOneModel<BlacklistedAppId>(
                Builders<BlacklistedAppId>.Filter.Eq(entry => entry.AppId, id),
                Builders<BlacklistedAppId>.Update.SetOnInsert(entry => entry.LastModifiedTime, now))
                { IsUpsert = true });
            // Keep a blacklist change from landing between a provider match's
            // final eligibility check and its write in this process.
            await _mutations.WaitAsync(token);
            try
            {
                var result = await _blacklistedAppIdsCollection.BulkWriteAsync(writes,
                    new BulkWriteOptions { IsOrdered = false }, token);
                return result.Upserts.Count;
            }
            finally { _mutations.Release(); }
        }

        public async Task RemoveFromBlacklistAsync(int appId, CancellationToken token)
        {
            await _mutations.WaitAsync(token);
            try { await _blacklistedAppIdsCollection.DeleteOneAsync(entry => entry.AppId == appId, token); }
            finally { _mutations.Release(); }
        }

        // The matcher and editor already hold this semaphore when rechecking.
        public async Task<HashSet<int>> GetBlacklistAsync(CancellationToken token) =>
            (await _blacklistedAppIdsCollection.Find(_ => true).Project(entry => entry.AppId).ToListAsync(token)).ToHashSet();

        internal async Task<(GameDetails? Game, bool StoreLookupFailed)> FetchGameDetailsAsync(HttpClient client, int appId, string operationId,
            CancellationToken token)
        {
            var url = $"https://store.steampowered.com/api/appdetails?appids={appId}&l=english&cc={_region.Country}";
            var response = await _http.GetAsync(client, url, operationId, token);
            using var json = JsonDocument.Parse(response);
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty(appId.ToString(System.Globalization.CultureInfo.InvariantCulture), out var raw))
                return (null, false);
            if (SteamPrices.StoreLookupFailed(json.RootElement, appId)) return (null, true);
            if (raw.ValueKind != JsonValueKind.Object || !raw.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Object) return (null, false);
            var envelope = raw.Deserialize<SteamAppDetailsEnvelope>(SteamJsonOptions);
            if (envelope?.Success != true || envelope.Data is not { } details || string.IsNullOrWhiteSpace(details.Name))
                return (null, false);
            var suppliedId = details.SteamAppId.HasValue || data.TryGetProperty("steam_appid", out _);
            if (suppliedId && details.SteamAppId != appId) return (null, false);

            var game = details.ToGameDetails(data);
            game.Appid = appId;
            // A title-only response says nothing about pricing. An explicit
            // is_free flag distinguishes free from unavailable when no price is listed.
            if (!game.IsFree.HasValue && !data.TryGetProperty("price_overview", out _)) return (game, false);
            var (price, status) = SteamPrices.Read(json.RootElement, appId, game.IsFree == true, _region.Currency);
            game.PriceOverview = price;
            if (status == PriceObservation.Priced) game.IsFree ??= false;
            var observed = DateTime.UtcNow;
            game.PriceObservation = new PriceObservation(status, status == PriceObservation.Failed ? null : _region.Country,
                observed, status == PriceObservation.Failed ? null : observed);
            return (game, false);
        }

        public async Task<UpdateGamePricesResult> UpdateAllGameInfoAsync(string operationId, int? appId = null,
            CancellationToken token = default)
        {
            var ids = appId.HasValue ? [appId] : await _games.Find(game => game.Appid > 0)
                .Project(game => game.Appid).ToListAsync(token);
            return await UpdateGameInfoBatchAsync(operationId, ids.OfType<int>().ToArray(), false, token);
        }

        internal Task<UpdateGamePricesResult> UpdatePendingGameInfoAsync(string operationId, List<int> ids, CancellationToken token) =>
            UpdateGameInfoBatchAsync(operationId, ids, true, token);

        internal async Task<UpdateGamePricesResult> UpdateGameInfoBatchAsync(string operationId, IReadOnlyList<int> ids,
            bool pendingOnly, CancellationToken token)
        {
            var blacklist = await GetBlacklistAsync(token);
            var result = new UpdateGamePricesResult { TotalGamesCount = ids.Count };
            var saved = new List<int>();
            using var client = _httpClientFactory.CreateClient("steam");
            foreach (var id in ids)
            {
                try
                {
                    if (blacklist.Contains(id))
                    {
                        result.SkippedGamesCount++;
                        result.SkippedAppIds.Add(id);
                        result.SkippedDueToBlacklist.Add(id);
                    }
                    else if (pendingOnly && !await _games.Find(game => game.Appid == id && game.NeedsSteamMetadata == true).AnyAsync(token))
                    {
                        result.SkippedGamesCount++;
                        result.SkippedAppIds.Add(id);
                    }
                    else
                    {
                        var (game, storeLookupFailed) = await UpdateGameInfoAsync(id, operationId, blacklist, client, token, pendingOnly);
                        if (game is not null)
                        {
                            result.UpdatedGamesCount++;
                            saved.Add(id);
                        }
                        else
                        {
                            result.FailedGamesCount++;
                            result.FailedAppIds.Add(id);
                            if (pendingOnly && storeLookupFailed) result.StoreLookupFailures.Add(id);
                        }
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Could not refresh metadata for {AppId}.", id);
                    result.FailedGamesCount++;
                    result.FailedAppIds.Add(id);
                }
                if (saved.Count == SteamIgdbQueue.BatchSize)
                {
                    await _igdbQueue.AfterCommit(saved, token, blacklist);
                    saved.Clear();
                }
                var processed = result.UpdatedGamesCount + result.FailedGamesCount + result.SkippedGamesCount;
                _progressTracker.SetProgress(operationId, 99 * processed / ids.Count, "Updating game metadata",
                    $"Processed {processed} of {ids.Count} Steam games.");
            }
            if (saved.Count > 0) await _igdbQueue.AfterCommit(saved, token, blacklist);
            return result;
        }

        public async Task<GameDetails?> UpdateGameInfoAsync(int appId, CancellationToken token = default)
        {
            var blacklist = await GetBlacklistAsync(token);
            using var client = _httpClientFactory.CreateClient("steam");
            var (game, _) = await UpdateGameInfoAsync(appId, Guid.NewGuid().ToString(), blacklist, client, token);
            if (game is not null) await _igdbQueue.AfterCommit([appId], token, blacklist);
            return game;
        }

        private async Task<(GameDetails? Game, bool StoreLookupFailed)> UpdateGameInfoAsync(int appId, string operationId, HashSet<int> blacklist,
            HttpClient client, CancellationToken token, bool pendingOnly = false)
        {
            if (blacklist.Contains(appId)) throw new BlacklistedAppIdException(appId);
            var (game, storeLookupFailed) = await FetchGameDetailsAsync(client, appId, operationId, token);
            if (game is null) return (null, storeLookupFailed);

            var filter = Builders<GameDetails>.Filter.Eq(item => item.Appid, appId);
            if (pendingOnly) filter &= Builders<GameDetails>.Filter.Eq(item => item.NeedsSteamMetadata, true);
            var update = new PipelineUpdateDefinition<GameDetails>(new[] { new BsonDocument("$set", MetadataFields(game)) });
            var result = await _games.UpdateOneAsync(filter, update, new UpdateOptions { IsUpsert = !pendingOnly }, token);
            return (pendingOnly && result.MatchedCount == 0 ? null : game, false);
        }

        internal async Task<SteamTitle[]> SearchTitlesAsync(string title, CancellationToken token)
        {
            var result = await FetchTitleSearch(title, null, token);
            return result?.Items?.Where(item => item.Type == "app" && item.Id > 0 && !string.IsNullOrWhiteSpace(item.Name))
                .DistinctBy(item => item.Id).ToArray() ?? [];
        }

        internal async Task<bool> HasTitleResults(string title, string operationId, CancellationToken token)
        {
            var result = await FetchTitleSearch(title, operationId, token);
            if (result?.Total > 0 || result?.Items is { Length: > 0 }) return true;
            if (result?.Total == 0 || result?.Items is { Length: 0 }) return false;
            throw new JsonException("Steam search did not report a result count or items.");
        }

        private async Task<SteamTitleSearch?> FetchTitleSearch(string title, string? operationId, CancellationToken token)
        {
            var url = $"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(title)}&l=english&cc={_region.Country}";
            using var client = _httpClientFactory.CreateClient("steam");
            var body = await _http.GetAsync(client, url, operationId, token);
            return JsonSerializer.Deserialize<SteamTitleSearch>(body, JsonDefaults.CreateResponseOptions());
        }

        internal async Task<GameDetails?> LookupTitleAsync(int appId, CancellationToken token) =>
            (await FetchGameDetailsAsync(_httpClientFactory.CreateClient("steam"), appId, Guid.NewGuid().ToString(), token)).Game;

        internal sealed record SteamTitle(int Id, string Name, string Type);
        private sealed record SteamTitleSearch(int? Total, SteamTitle[]? Items);

        internal static BsonDocument MetadataFields(GameDetails game)
        {
            var document = game.ToBsonDocument();
            var supplied = game.SuppliedMetadataFields ?? SteamMapping.MetadataFields;
            var fields = new BsonDocument(document.Elements
                .Where(element => supplied.Contains(element.Name) && element.Name is not ("priceOverview" or "isFree"))
                .Select(element => new BsonElement(element.Name, LibraryGame.Literal(element.Value))));
            fields["LastModifiedTime"] = LibraryGame.Literal(game.LastModifiedTime);

            // Ownership sync can buffer metadata while later price requests commit.
            // Compare on the server so all three price fields move together.
            if (game.PriceObservation is { Status: PriceObservation.Priced or PriceObservation.Free or
                    PriceObservation.Unavailable } observation)
            {
                var newer = new BsonDocument("$gt", new BsonArray
                    { "$priceObservation.checkedAt", new BsonDateTime(observation.CheckedAt) });
                foreach (var key in new[] { "priceObservation", "priceOverview", "isFree" })
                    fields[key] = GameFieldSync.When(newer, "$" + key, LibraryGame.Literal(document[key]));
            }

            // A missing header in a partial response must never erase working artwork.
            if (string.IsNullOrWhiteSpace(game.HeaderImage)) fields.Remove("headerImage");
            if (string.IsNullOrWhiteSpace(game.Name)) fields.Remove("name");
            if (string.IsNullOrWhiteSpace(game.Type)) fields.Remove("type");
            foreach (var field in GameFieldSync.Editable)
                if (fields.TryGetValue(field, out var value))
                    GameFieldSync.Provider(fields, field, value, "Steam");
            if (fields.Contains("headerImage"))
                GameFieldSync.Provider(fields, "headerArt", LibraryGame.Literal(
                    new ImageCredit("Steam", game.Appid?.ToString(), 0, 0).ToBsonDocument()), "Steam", slot: "headerImage");
            fields["isPlayniteImport"] = "$$REMOVE";
            fields["needsSteamMetadata"] = "$$REMOVE";
            return fields;
        }

        internal static readonly ProjectionDefinition<GameDetails> ListProjection =
            Builders<GameDetails>.Projection.Combine(new BsonDocument("headerImage", GameFieldSync.HeaderUrl),
            Builders<GameDetails>.Projection
                .Include(g => g.Appid)
                .Include(g => g.Type)
                .Include(g => g.Name)
                .Include(g => g.ShortDescription)
                .Include(g => g.PlatformName)
                .Include(g => g.LibrarySource)
                .Include(g => g.CapsuleImage)
                .Include(g => g.IsFree)
                .Include(g => g.PriceOverview)
                .Include(g => g.Platforms)
                .Include(g => g.Genres)
                .Include(g => g.Categories)
                .Include(g => g.Developers)
                .Include(g => g.Publishers)
                .Include(g => g.Metacritic)
                .Include(g => g.ReleaseDate)
                .Include(g => g.OwnedBy)
                .Include(g => g.OwnerLinks)
                .Include(g => g.ManualOwners)
                .Include(g => g.PlaytimeByUser)
                .Include(g => g.LastModifiedTime)
                .Include(g => g.PriceObservation));

        /// <summary>
        /// Returns the game list, optionally filtered and paged. Always an array, so the
        /// existing frontend and Discord bot contracts are unaffected.
        /// </summary>
        public async Task<(List<GameDetails> Games, long TotalCount)> GetAllGamesAsync(
            GameListQuery query,
            CancellationToken cancellationToken = default)
        {
            _logger.LogTrace("Received request to GetAllGames.");
            try
            {
                var state = await _merges.Read(cancellationToken);
                var filter = await BuildListFilter(query, _games, _platforms.Current, state, cancellationToken);
                if (state.Parents.Count > 0) filter &= state.Roots;

                // Sorted by _id rather than appid. _id is always indexed, whereas an
                // unfiltered sort on appid cannot use the sparse index and becomes an
                // in-memory sort that fails once the collection outgrows the 100MB limit.
                // Clients sort for display themselves; this only needs to be deterministic
                // so paging is stable.
                IFindFluent<GameDetails, GameDetails> find = _games.Find(filter)
                    .Project<GameDetails>(ListProjection)
                    .SortBy(g => g.Id);

                var paging = query.Skip is > 0 || query.Take is > 0;
                if (query.Skip is > 0) find = find.Skip(query.Skip);
                find = find.Limit(query.PageSize);

                var games = await find.ToListAsync(cancellationToken);
                if (state.Parents.Count > 0) await _merges.CombinePage(games, state, cancellationToken);

                // The first partial page already contains every match.
                var totalCount = paging || games.Count == query.PageSize
                    ? await _games.CountDocumentsAsync(filter, cancellationToken: cancellationToken)
                    : games.Count;

                return (games, totalCount);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An error occurred while retrieving all games from the database.");
                throw;
            }
        }

        internal static async Task<FilterDefinition<GameDetails>> BuildListFilter(GameListQuery query,
            IMongoCollection<GameDetails> games, PlatformMap map, GameMergeState state, CancellationToken token)
        {
            var builder = Builders<GameDetails>.Filter;
            var filters = new List<FilterDefinition<GameDetails>>();

            if (!string.IsNullOrWhiteSpace(query.Genre))
            {
                filters.Add(builder.ElemMatch(
                    g => g.Genres,
                    Builders<Genre>.Filter.Regex(
                        x => x.Description,
                        new MongoDB.Bson.BsonRegularExpression($"^{System.Text.RegularExpressions.Regex.Escape(query.Genre)}$", "i"))));
            }

            if (!string.IsNullOrWhiteSpace(query.Platform))
            {
                var entry = map.Resolve(query.Platform, "platform") ?? map.Resolve(query.Platform, "system");
                // Resolve the spellings actually in the library (including punctuation variants).
                // A free-text unknown can match only the same raw label, never the entire library.
                using var cursor = await games.DistinctAsync<string>("platformName",
                    builder.Type("platformName", BsonType.String), cancellationToken: token);
                var names = (await cursor.ToListAsync(token)).Where(name => entry != null
                    ? map.Resolve(name, "platform")?.Id == entry.Id
                    : string.Equals(name, query.Platform.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
                var filter = builder.In(game => game.PlatformName, names);
                if (entry?.System == true)
                {
                    // Only validated registry IDs may form a Steam system field path.
                    var system = builder.Eq("platforms." + entry.Id, true);
                    filter = names.Length > 0 ? filter | system : system;
                }
                if (state.Parents.Count > 0)
                {
                    var alias = builder.In(game => game.Id, state.Parents.Keys.Select(ObjectId.Parse));
                    var matches = await games.Find(alias & filter).Project(game => game.Id).ToListAsync(token);
                    if (matches.Count > 0) filter |= builder.In(game => game.Id, matches.Select(state.Root).Distinct());
                }
                filters.Add(filter);
            }

            return filters.Count == 0 ? builder.Empty : builder.And(filters);
        }
        public async Task<GameDetails?> GetGameByIdAsync(int appId, CancellationToken token = default)
        {
            var game = await _games.Find(item => item.Appid == appId)
                .Project<GameDetails>(GameFieldSync.PublicFields)
                .FirstOrDefaultAsync(token);
            return game is null ? null : await _merges.Combine(game, await _merges.Read(token), token);
        }

        public Task<GameDetails?> GetPlaytimeAsync(int appId, CancellationToken token) => GetGameByIdAsync(appId, token);
    }
}
