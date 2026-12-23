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
        private readonly IConfiguration _configuration;
        private readonly IMongoCollection<GameDetails> _games;
        private readonly IMongoCollection<BlacklistedAppId> _blacklistedAppIdsCollection;
        private readonly ILogger<SteamService> _logger;
        private readonly ISteamRateLimiter _rateLimiter;
        private readonly IProgressTracker _progressTracker;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly SteamStoreRegion _region;
        private readonly GameMerges _merges;
        private static readonly JsonSerializerOptions SteamJsonOptions = SteamJson.Options;

        public SteamService(IConfiguration configuration, IMongoClient client, ILogger<SteamService> logger,
            IProgressTracker progressTracker, IHttpClientFactory httpClientFactory, ISteamRateLimiter rateLimiter,
            SteamStoreRegion region, GameMerges merges)
        {
            _configuration = configuration;
            _logger = logger;
            _progressTracker = progressTracker;
            _httpClientFactory = httpClientFactory;
            _rateLimiter = rateLimiter;
            _region = region;
            _merges = merges;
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
            var result = await _blacklistedAppIdsCollection.BulkWriteAsync(writes,
                new BulkWriteOptions { IsOrdered = false }, token);
            return result.Upserts.Count;
        }

        public Task RemoveFromBlacklistAsync(int appId, CancellationToken token) =>
            _blacklistedAppIdsCollection.DeleteOneAsync(entry => entry.AppId == appId, token);

        public async Task<HashSet<int>> GetBlacklistAsync(CancellationToken token) =>
            (await _blacklistedAppIdsCollection.Find(_ => true).Project(entry => entry.AppId).ToListAsync(token)).ToHashSet();

        internal async Task<string> FetchWithRetryAndRateLimitAsync(HttpClient client, string url,
            string? operationId, CancellationToken token)
        {
            const int maxAttempts = 4;
            for (var attempt = 1; ; attempt++)
            {
                TimeSpan backoff;
                try
                {
                    using var lease = await _rateLimiter.AcquireAsync(token);
                    using var response = await client.GetAsync(url, token);
                    if (response.IsSuccessStatusCode)
                        return await response.Content.ReadAsStringAsync(token);

                    var status = (int)response.StatusCode;
                    var transient = status is 429 or 500 or 502 or 503 or 504;
                    if (!transient || attempt == maxAttempts)
                        throw new HttpRequestException($"Steam returned HTTP {status}.", null, response.StatusCode);

                    var hint = response.Headers.RetryAfter?.Delta ??
                        (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
                    backoff = status == 429 ? RetryBackoff.Calculate(attempt, hint) : TimeSpan.FromSeconds(attempt * 2);
                    if (status == 429 && operationId is not null)
                        _progressTracker.ReportRateLimited(operationId, "Steam rate limit. Waiting to retry.", backoff.TotalSeconds);
                }
                catch (HttpRequestException ex) when (ex.StatusCode is null && attempt < maxAttempts)
                {
                    backoff = TimeSpan.FromSeconds(attempt);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && attempt < maxAttempts)
                {
                    backoff = TimeSpan.FromSeconds(attempt);
                }

                await Task.Delay(backoff, token);
            }
        }

        private async Task<(GameDetails? Game, bool StoreLookupFailed)> FetchGameDetailsAsync(HttpClient client, int appId, string operationId,
            CancellationToken token)
        {
            var url = $"https://store.steampowered.com/api/appdetails?appids={appId}&l=english&cc={_region.Country}";
            var response = await FetchWithRetryAndRateLimitAsync(client, url, operationId, token);
            using var json = JsonDocument.Parse(response);
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty(appId.ToString(System.Globalization.CultureInfo.InvariantCulture), out var raw))
                return (null, false);
            if (SteamPrices.StoreLookupFailed(json.RootElement, appId)) return (null, true);
            var envelope = raw.Deserialize<SteamAppDetailsEnvelope>(SteamJsonOptions);
            if (envelope?.Success != true || envelope.Data is null) return (null, false);

            var game = envelope.Data.ToGameDetails();
            game.Appid = appId;
            var (price, status) = SteamPrices.Read(json.RootElement, appId, game.IsFree == true, _region.Currency);
            game.PriceOverview = price;
            var observed = DateTime.UtcNow;
            game.PriceObservation = new PriceObservation(status, status == PriceObservation.Failed ? null : _region.Country,
                observed, status == PriceObservation.Failed ? null : observed);
            return (game, false);
        }

        public async Task<UpdateOwnedGamesResult> UpdateOwnedGamesAsync(string steamIds, bool overrideExisting,
            List<int>? appIdsToUpdate, string operationId, CancellationToken token = default)
        {
            var accounts = ParseSteamIds(steamIds);
            var selected = appIdsToUpdate?.ToHashSet();
            var result = new UpdateOwnedGamesResult();
            var client = _httpClientFactory.CreateClient("steam");
            var apiKey = _configuration["Steam:ApiKey"];
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new InvalidOperationException("A Steam Web API key is required to import libraries.");

            var owners = new Dictionary<int, Dictionary<string, UserPlaytimeData?>>();
            for (var index = 0; index < accounts.Length; index++)
            {
                var account = accounts[index];
                try
                {
                    var input = new Dictionary<string, object>
                    {
                        ["steamid"] = ulong.Parse(account, System.Globalization.CultureInfo.InvariantCulture),
                        ["include_played_free_games"] = true
                    };
                    if (selected is { Count: > 0 }) input["appids_filter"] = selected.Order().ToArray();
                    var query = Uri.EscapeDataString(JsonSerializer.Serialize(input));
                    var url = $"https://api.steampowered.com/IPlayerService/GetOwnedGames/v1/?key={Uri.EscapeDataString(apiKey)}&input_json={query}";
                    var body = await FetchWithRetryAndRateLimitAsync(client, url, operationId, token);
                    var library = JsonSerializer.Deserialize<SteamOwnedGamesResponse>(body, SteamJsonOptions)?.Response;
                    if (library?.GameCount is null && (library?.Games?.Count ?? 0) == 0)
                        result.InaccessibleLibraries.Add(account);
                    else if (library?.Games is null || library.Games.Count == 0)
                        result.EmptyLibraries.Add(account);
                    else
                    {
                        foreach (var entry in library.Games)
                        {
                            if (entry.AppId is not (> 0) || selected is not null && !selected.Contains(entry.AppId.Value))
                                continue;
                            if (!owners.TryGetValue(entry.AppId.Value, out var accountsForGame))
                                owners[entry.AppId.Value] = accountsForGame = [];
                            accountsForGame[account] = entry.PlaytimeForever is not null ? entry.ToPlaytimeData() : null;
                        }
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Could not import the Steam library for {SteamId}.", account);
                    result.FailedLibraries.Add(account);
                }

                _progressTracker.SetProgress(operationId, 10 * (index + 1) / accounts.Length, "Fetching Owned Games",
                    $"Checked {index + 1} of {accounts.Length} Steam libraries.");
            }

            var blacklist = await GetBlacklistAsync(token);
            result.TotalGamesCount = owners.Count;
            var processed = 0;
            var filter = Builders<GameDetails>.Filter;
            foreach (var batch in owners.Chunk(100))
            {
                var ids = batch.Select(entry => (int?)entry.Key);
                var existing = (await _games.Find(filter.In(game => game.Appid, ids))
                    .Project<GameDetails>(Builders<GameDetails>.Projection.Include(game => game.Appid)
                        .Include(game => game.OwnedBy).Include(game => game.PlaytimeByUser)
                        .Include(game => game.NeedsSteamMetadata).Include(game => game.ManualPlaytimeMinutes))
                    .ToListAsync(token)).ToDictionary(game => game.Appid!.Value);
                var writes = new List<WriteModel<GameDetails>>();
                foreach (var (appId, playtime) in batch)
                {
                    if (blacklist.Contains(appId))
                    {
                        result.SkippedDueToBlacklist.Add(appId);
                        result.SkippedGamesCount++;
                        continue;
                    }

                    var hasGame = existing.TryGetValue(appId, out var current);
                    GameDetails? metadata = null;
                    if (!hasGame || overrideExisting || current?.NeedsSteamMetadata == true)
                    {
                        try { (metadata, _) = await FetchGameDetailsAsync(client, appId, operationId, token); }
                        catch (Exception ex) when (!token.IsCancellationRequested)
                        { _logger.LogWarning(ex, "Could not retrieve Store metadata for {AppId}.", appId); }
                        if (metadata is null)
                        {
                            result.FailedToFetchGameDetails.Add(appId);
                            result.FailedGamesCount++;
                            if (!hasGame) continue;
                        }
                    }

                    if (metadata is null && current is not null && playtime.All(entry =>
                            current.OwnedBy?.SteamId?.Contains(entry.Key) == true &&
                            (entry.Value is null || current.PlaytimeByUser?.TryGetValue(entry.Key, out var prior) == true &&
                            prior.IsPlaynite != true && prior.Equals(entry.Value with
                            {
                                PlaytimeForever = current.ManualPlaytimeMinutes?.GetValueOrDefault(
                                    entry.Key, entry.Value.PlaytimeForever) ?? entry.Value.PlaytimeForever
                            }))))
                    {
                        result.SkippedGamesCount++;
                        continue;
                    }

                    var fields = metadata is null ? new BsonDocument() : MetadataFields(metadata);
                    fields["LastModifiedTime"] = new BsonDocument("$literal", DateTime.UtcNow.ToString("o"));
                    fields["ownedBy"] = LibraryGame.WithOwners(playtime.Keys);
                    var reportedPlaytime = playtime.Where(entry => entry.Value is not null)
                        .Select(entry => new KeyValuePair<string, UserPlaytimeData>(entry.Key, entry.Value!)).ToList();
                    if (reportedPlaytime.Count > 0)
                        fields["PlaytimeByUser"] = MergeSteamPlaytime(reportedPlaytime);
                    writes.Add(new UpdateOneModel<GameDetails>(filter.Eq(game => game.Appid, appId),
                        new PipelineUpdateDefinition<GameDetails>(new[] { new BsonDocument("$set", fields) }))
                    { IsUpsert = metadata is not null });
                }

                if (writes.Count > 0)
                {
                    var saved = await _games.BulkWriteAsync(writes, new BulkWriteOptions { IsOrdered = false }, token);
                    result.UpdatedGamesCount += checked((int)saved.ModifiedCount + saved.Upserts.Count);
                }
                processed += batch.Length;
                _progressTracker.SetProgress(operationId, 10 + 89 * processed / owners.Count, "Processing Games",
                    $"Processed {processed} of {owners.Count} distinct games.");
            }

            return result;
        }

        internal static string[] ParseSteamIds(string value)
        {
            var accounts = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.Ordinal).ToArray();
            if (accounts.Length == 0 || accounts.Any(id => id.Length != 17 || !id.All(char.IsAsciiDigit)))
                throw new ArgumentException("Enter one or more valid 17-digit Steam IDs.");
            return accounts;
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

        private async Task<UpdateGamePricesResult> UpdateGameInfoBatchAsync(string operationId, IReadOnlyList<int> ids,
            bool pendingOnly, CancellationToken token)
        {
            var blacklist = await GetBlacklistAsync(token);
            var result = new UpdateGamePricesResult { TotalGamesCount = ids.Count };
            var client = _httpClientFactory.CreateClient("steam");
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
                        if (game is not null) result.UpdatedGamesCount++;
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
                var processed = result.UpdatedGamesCount + result.FailedGamesCount + result.SkippedGamesCount;
                _progressTracker.SetProgress(operationId, 99 * processed / ids.Count, "Updating game metadata",
                    $"Processed {processed} of {ids.Count} Steam games.");
            }
            return result;
        }

        public async Task<GameDetails?> UpdateGameInfoAsync(int appId, CancellationToken token = default) =>
            (await UpdateGameInfoAsync(appId, Guid.NewGuid().ToString(), await GetBlacklistAsync(token),
                _httpClientFactory.CreateClient("steam"), token)).Game;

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
            var body = await FetchWithRetryAndRateLimitAsync(client, url, operationId, token);
            return JsonSerializer.Deserialize<SteamTitleSearch>(body, JsonDefaults.CreateResponseOptions());
        }

        internal async Task<GameDetails?> LookupTitleAsync(int appId, CancellationToken token) =>
            (await FetchGameDetailsAsync(_httpClientFactory.CreateClient("steam"), appId, Guid.NewGuid().ToString(), token)).Game;

        internal sealed record SteamTitle(int Id, string Name, string Type);
        private sealed record SteamTitleSearch(int? Total, SteamTitle[]? Items);

        internal static BsonDocument MetadataFields(GameDetails game)
        {
            var document = game.ToBsonDocument();
            document.Remove("_id");
            document.Remove("appid");
            document.Remove("ownedBy");
            document.Remove("PlaytimeByUser");
            document.Remove("partyPlay");
            if (game.PriceObservation?.Status == PriceObservation.Failed)
            {
                document.Remove("priceOverview");
                document.Remove("priceObservation");
            }

            var fields = new BsonDocument(document.Elements.Select(element =>
                new BsonElement(element.Name, LibraryGame.Literal(element.Value))));
            foreach (var field in new[] { "name", "shortDescription", "headerImage" })
            {
                fields[field] = new BsonDocument("$cond", new BsonArray
                    { LibraryGame.IsManual(field), "$" + field, fields[field] });
            }
            fields["isPlayniteImport"] = "$$REMOVE";
            fields["needsSteamMetadata"] = "$$REMOVE";
            return fields;
        }

        private static BsonDocument MergeSteamPlaytime(IEnumerable<KeyValuePair<string, UserPlaytimeData>> playtime) =>
            new("$mergeObjects", new BsonArray
            {
                "$PlaytimeByUser",
                new BsonDocument(playtime.Select(entry => new BsonElement(entry.Key,
                    new BsonDocument("$mergeObjects", new BsonArray
                    {
                        LibraryGame.Literal(entry.Value.ToBsonDocument()),
                        new BsonDocument("playtime_forever", LibraryGame.IfMissing(
                            "manualPlaytimeMinutes." + entry.Key, entry.Value.PlaytimeForever))
                    }))))
            });

        internal static readonly ProjectionDefinition<GameDetails> ListProjection =
            Builders<GameDetails>.Projection
                .Include(g => g.Appid)
                .Include(g => g.Type)
                .Include(g => g.Name)
                .Include(g => g.ShortDescription)
                .Include(g => g.HeaderImage)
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
                .Include(g => g.ManualOwners)
                .Include(g => g.PlaytimeByUser)
                .Include(g => g.LastModifiedTime)
                .Include(g => g.PriceObservation);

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
                var filter = BuildListFilter(query);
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
                if (query.Take is > 0) find = find.Limit(query.Take);

                var games = await find.ToListAsync(cancellationToken);
                if (state.Parents.Count > 0)
                    foreach (var game in games.Where(game => state.Contains(game.Id)))
                        await _merges.Combine(game, state, cancellationToken);

                // Only worth a separate count when the caller is paging; otherwise the
                // result *is* the whole set, and counting would add a second scan to the
                // most frequently requested endpoint.
                var totalCount = paging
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

        internal static FilterDefinition<GameDetails> BuildListFilter(GameListQuery query)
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

            // The Discord bot has always sent these; they were silently ignored.
            var platformFilter = query.Platform?.ToLowerInvariant() switch
            {
                "windows" => builder.Eq(g => g.Platforms!.Windows, true),
                "mac" => builder.Eq(g => g.Platforms!.Mac, true),
                "linux" => builder.Eq(g => g.Platforms!.Linux, true),
                _ => null
            };

            if (platformFilter is not null) filters.Add(platformFilter);

            return filters.Count == 0 ? builder.Empty : builder.And(filters);
        }
        public async Task<GameDetails?> GetGameByIdAsync(int appId, CancellationToken token = default)
        {
            var game = await _games.Find(item => item.Appid == appId)
                .Project<GameDetails>(Builders<GameDetails>.Projection.Exclude(item => item.ManualCover))
                .FirstOrDefaultAsync(token);
            return game is null ? null : await _merges.Combine(game, await _merges.Read(token), token);
        }

        public Task<GameDetails?> GetPlaytimeAsync(int appId, CancellationToken token) => GetGameByIdAsync(appId, token);

        public async Task<UpdateGamePricesResult> UpdateAllGamePricesAsync(string operationId, int batchSize = 400,
            CancellationToken token = default)
        {
            var query = Builders<GameDetails>.Filter;
            var client = _httpClientFactory.CreateClient("steam");
            var games = await _games.Find(game => game.Appid > 0).SortBy(game => game.Appid)
                .Project<GameDetails>(Builders<GameDetails>.Projection.Include(game => game.Appid)
                    .Include(game => game.IsFree).Include(game => game.PriceOverview).Include(game => game.PriceObservation))
                .ToListAsync(token);
            var result = new UpdateGamePricesResult { TotalGamesCount = games.Count };
            var blacklist = await GetBlacklistAsync(token);
            result.SkippedDueToBlacklist = games.Select(game => game.Appid!.Value).Where(blacklist.Contains).ToList();
            result.SkippedAppIds.AddRange(result.SkippedDueToBlacklist);
            var processed = result.SkippedAppIds.Count;

            foreach (var batch in games.Where(game => !blacklist.Contains(game.Appid!.Value)).Chunk(batchSize))
            {
                var ids = string.Join(",", batch.Select(game => game.Appid));
                JsonDocument? document = null;
                try
                {
                    var url = $"https://store.steampowered.com/api/appdetails?appids={ids}&filters=price_overview&cc={_region.Country}";
                    document = JsonDocument.Parse(await FetchWithRetryAndRateLimitAsync(client, url, operationId, token));
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Could not retrieve a Steam price batch of {Count} games.", batch.Length);
                }

                using (document)
                {
                    if (document?.RootElement.ValueKind != JsonValueKind.Object) result.FailedBatchCount++;
                    var writes = new List<WriteModel<GameDetails>>();
                    foreach (var existing in batch)
                    {
                        var id = existing.Appid!.Value;
                        var (price, status) = document is null ? (null, PriceObservation.Failed) :
                            SteamPrices.Read(document.RootElement, id, existing.IsFree == true, _region.Currency);
                        var failed = status == PriceObservation.Failed;
                        if (failed)
                        {
                            result.FailedGamesCount++;
                            result.FailedAppIds.Add(id);
                            if (document is not null && SteamPrices.StoreLookupFailed(document.RootElement, id))
                                result.StoreLookupFailures.Add(id);
                            if (existing.PriceOverview is not null) status = PriceObservation.Stale;
                        }
                        else if (status == PriceObservation.Free) result.FreeGamesCount++;
                        else if (status == PriceObservation.Unavailable) result.UnavailableGamesCount++;

                        var checkedAt = DateTime.UtcNow;
                        var observation = new PriceObservation(status,
                            failed ? existing.PriceObservation?.Country : _region.Country, checkedAt,
                            failed ? existing.PriceObservation?.ObservedAt : checkedAt);
                        var wasChanged = existing.PriceObservation?.Status != status ||
                            existing.PriceObservation?.Country != observation.Country || (!failed && !SamePrice(existing.PriceOverview, price));
                        var update = Builders<GameDetails>.Update.Set(game => game.PriceObservation, observation);
                        if (!failed) update = update.Set(game => game.PriceOverview, price);
                        if (wasChanged) update = update.Set(game => game.LastModifiedTime, DateTime.UtcNow.ToString("o"));
                        // Compare the observation version to avoid overwriting a newer metadata refresh.
                        var filter = query.Eq(game => game.Appid, id) &
                            (existing.PriceObservation is null
                                ? query.Eq(game => game.PriceObservation, null)
                                : query.Eq("priceObservation.checkedAt", existing.PriceObservation.CheckedAt));
                        writes.Add(new UpdateOneModel<GameDetails>(filter, update));
                        if (!failed)
                        {
                            if (wasChanged) result.UpdatedAppIds.Add(id);
                            else result.SkippedAppIds.Add(id);
                        }
                    }

                    await _games.BulkWriteAsync(writes, new BulkWriteOptions { IsOrdered = false }, token);
                }

                processed += batch.Length;
                _progressTracker.SetProgress(operationId, 99 * processed / games.Count, "Updating Prices",
                    $"Processed {processed} of {games.Count} Steam games.");
            }

            result.UpdatedGamesCount = result.UpdatedAppIds.Count;
            result.SkippedGamesCount = result.SkippedAppIds.Count;
            return result;
        }

        private static bool SamePrice(PriceOverview? first, PriceOverview? second) =>
            first is null ? second is null : second is not null && first.Currency == second.Currency &&
            first.Initial == second.Initial && first.Final == second.Final &&
            first.DiscountPercent == second.DiscountPercent &&
            first.InitialFormatted == second.InitialFormatted && first.FinalFormatted == second.FinalFormatted;
    }
}
