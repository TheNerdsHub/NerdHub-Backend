using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;
using MongoDB.Driver;
using NerdHub.Models;
using NerdHub.Models.Steam;
using NerdHub.Services.Interfaces;

namespace NerdHub.Services;

public sealed class SteamSocialService(
    IMongoClient mongo, SteamHttp steam, UserMappingService users, IConfiguration configuration,
    IHttpClientFactory clients, SteamStoreRegion region, IMemoryCache cache, IProgressTracker progress,
    PlatformRegistry platforms, ILogger<SteamSocialService> logger)
{
    private static readonly SemaphoreSlim[] CacheLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();
    private static readonly TimeSpan SchemaLifetime = TimeSpan.FromDays(1);
    private static readonly TimeSpan ProgressLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan UnavailableLifetime = TimeSpan.FromMinutes(1);
    private readonly IMongoCollection<SteamWishlist> _wishlists = mongo.GetDatabase("NH-Games")
        .GetCollection<SteamWishlist>("steamWishlists");
    private readonly IMongoCollection<GameDetails> _games = mongo.GetDatabase("NH-Games").GetCollection<GameDetails>("games");
    private string? ApiKey => configuration["Steam:ApiKey"]?.Trim();
    public bool IsConfigured => !string.IsNullOrEmpty(ApiKey);

    public async Task<bool> IsCatalogGameAsync(int appId, CancellationToken token) =>
        await _games.Find(game => game.Appid == appId).Project(game => game.Appid).FirstOrDefaultAsync(token) is > 0;

    public async Task<WishlistSyncResult> SyncWishlistsAsync(string operationId, CancellationToken token, string[]? selected = null)
    {
        if (!IsConfigured) throw new InvalidOperationException("Configure the Steam Web API key before syncing wishlists.");
        var accounts = await users.GetSteamMappingsAsync(token, selected);
        var failedAccounts = new List<string>();
        var titles = new Dictionary<int, string?>();
        int synced = 0, unavailable = 0, failed = 0, itemCount = 0;
        foreach (var account in accounts)
        {
            progress.SetProgress(operationId, 100 * (synced + unavailable + failed) / accounts.Count,
                "Syncing wishlists", $"Reading {synced + unavailable + failed + 1} of {accounts.Count} linked Steam wishlists.");

            WishlistEntry[]? entries;
            string status;
            try
            {
                var response = await GetAsync<WishlistResponse>("IWishlistService/GetWishlist/v1/",
                    new() { ["steamid"] = account.SteamId }, token, operationId);
                entries = response?.Response?.Items;
                status = entries is not null && entries.All(entry => entry.AppId > 0) ? "synced" : "unavailable";
            }
            catch (HttpRequestException exception) when (IsAccessDenied(exception))
            {
                entries = null;
                status = "unavailable";
            }
            catch (Exception exception) when (IsSteamFailure(exception, token))
            {
                entries = null;
                status = "failed";
                logger.LogWarning("Could not read wishlist for Steam account {SteamId}.", account.SteamId);
            }

            var update = Builders<SteamWishlist>.Update.Set(list => list.Status, status);
            if (status == "synced")
            {
                var unique = entries!.OrderBy(entry => entry.Priority).DistinctBy(entry => entry.AppId).ToArray();
                await FetchTitlesAsync(unique.Select(entry => entry.AppId), titles, operationId, token);
                var items = unique.Select(entry => new SteamWishlistItem(entry.AppId, titles.GetValueOrDefault(entry.AppId),
                    entry.Priority, FromUnixSeconds(entry.DateAdded))).ToArray();
                update = update.Set(list => list.Items, items).Set(list => list.SyncedAt, DateTime.UtcNow);
                synced++;
                itemCount += items.Length;
            }
            else if (status == "unavailable") unavailable++;
            else failed++;
            if (status != "synced") failedAccounts.Add(account.SteamId);
            await _wishlists.UpdateOneAsync(list => list.SteamId == account.SteamId, update, new UpdateOptions { IsUpsert = true }, token);
        }
        return new(synced, unavailable, failed, itemCount, failedAccounts.Count > 0 ? [.. failedAccounts] : null);
    }

    public async Task<object> ReadWishlistsAsync(string? steamId, CancellationToken token)
    {
        var accounts = (await users.GetSteamMappingsAsync(token)).OrderBy(DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
        var selected = accounts.FirstOrDefault(account => account.SteamId == steamId) ?? accounts.FirstOrDefault();
        var list = selected is null ? null : await _wishlists.Find(row => row.SteamId == selected.SteamId).FirstOrDefaultAsync(token);
        // Legacy lists can repeat an app. Keep its highest rank (lowest
        // priority number) without rewriting the user's synced document.
        var items = list?.Status == "synced"
            ? list.Items.OrderBy(item => item.Priority).DistinctBy(item => item.AppId).ToArray()
            : [];
        var appIds = items.Select(item => (int?)item.AppId).ToArray();
        var catalog = appIds.Length == 0 ? [] : await _games.Find(Builders<GameDetails>.Filter.In(game => game.Appid, appIds))
            .Project(game => new WishlistCatalogGame(game.Appid, game.Name)).ToListAsync(token);
        var names = catalog.ToDictionary(game => game.AppId!.Value, game => game.Name);
        return new
        {
            accounts = accounts.Select(account => new { account.SteamId, Name = DisplayName(account) }),
            steamId = selected?.SteamId,
            status = list?.Status ?? "pending",
            syncedAt = list?.Status == "synced" ? list.SyncedAt : null,
            items = items.Select(item => new
            {
                item.AppId, Name = names.GetValueOrDefault(item.AppId) ?? item.Name,
                item.Priority, item.AddedAt, InCatalog = names.ContainsKey(item.AppId)
            })
        };
    }

    public Task<SteamAchievement[]> GetAchievementsAsync(int appId, CancellationToken token) =>
        ReadCachedAsync($"steam-schema:{appId}", async () =>
        {
            var response = await GetAsync<AchievementSchemaResponse>("ISteamUserStats/GetSchemaForGame/v2/",
                new() { ["appid"] = appId.ToString(), ["l"] = "english" }, token);
            if (string.IsNullOrWhiteSpace(response?.Game?.GameName) && response?.Game?.AvailableGameStats is null)
                throw new JsonException("Steam did not return the achievement schema.");
            return (response.Game.AvailableGameStats?.Achievements ?? [])
                .Where(entry => !string.IsNullOrWhiteSpace(entry.Name))
                .DistinctBy(entry => entry.Name)
                .Select(entry => new SteamAchievement(entry.Name!, entry.DisplayName ?? entry.Name!, entry.Description,
                    HttpsUrl(entry.Icon), HttpsUrl(entry.IconGray), entry.Hidden != 0)).ToArray();
        }, _ => SchemaLifetime, token);

    public async Task<string[]?> GetSteamOwnersAsync(int appId, CancellationToken token)
    {
        // Only this app's owners can have progress here. Other merged editions
        // and non-Steam links still count as owners throughout the catalog.
        var game = await _games.Find(game => game.Appid == appId)
            .Project<GameDetails>(Builders<GameDetails>.Projection.Include(game => game.Appid)
                .Include(game => game.LibrarySource).Include(game => game.OwnedBy).Include(game => game.OwnerLinks))
            .FirstOrDefaultAsync(token);
        if (game is null) return null;
        // Editor links retain the spelling entered by the editor. Imported
        // copies identify their actual provider even if an alias is reassigned.
        var map = platforms.Current;
        bool IsSteamEditorLink(OwnerLink link) => map.Resolve(link.Platform) is { } entry
            ? entry.Id == "steam" : GameOwnershipMerge.IsSteam(link);
        return GameOwnershipMerge.LibraryLinks(game).Where(GameOwnershipMerge.IsSteam)
            .Concat((game.OwnerLinks ?? []).Where(IsSteamEditorLink))
            .Select(link => link.SteamId).Distinct().ToArray();
    }

    public async Task<SteamAchievementProgress[]> GetProgressAsync(int appId, string[] owners, CancellationToken token)
    {
        var accounts = (await users.GetSteamMappingsAsync(token, owners)).OrderBy(DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
        var result = new SteamAchievementProgress[accounts.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, accounts.Length), new ParallelOptions
        {
            MaxDegreeOfParallelism = 3, CancellationToken = token
        }, async (index, cancellation) =>
        {
            var account = accounts[index];
            var state = await ReadCachedAsync($"steam-progress:{appId}:{account.SteamId}",
                () => LoadProgressAsync(appId, account.SteamId, cancellation),
                value => value.Status == "synced" ? ProgressLifetime : UnavailableLifetime, cancellation);
            result[index] = new(account.SteamId, DisplayName(account), state.Status, state.Unlocks);
        });
        return result;
    }

    private async Task<PlayerState> LoadProgressAsync(int appId, string steamId, CancellationToken token)
    {
        try
        {
            var data = await GetAsync<PlayerAchievementsResponse>("ISteamUserStats/GetPlayerAchievements/v1/",
                new() { ["appid"] = appId.ToString(), ["steamid"] = steamId }, token);
            var stats = data?.PlayerStats;
            if (stats?.Success != true || stats.Achievements is null) return new("unavailable", []);
            return new("synced", stats.Achievements.Where(entry => entry.Achieved == 1 && !string.IsNullOrWhiteSpace(entry.ApiName))
                .DistinctBy(entry => entry.ApiName).Select(entry => new SteamUnlock(entry.ApiName!, FromUnixSeconds(entry.UnlockTime))).ToArray());
        }
        catch (HttpRequestException exception) when (IsAccessDenied(exception) || exception.StatusCode == HttpStatusCode.BadRequest)
        {
            return new("unavailable", []);
        }
        catch (Exception exception) when (IsSteamFailure(exception, token))
        {
            logger.LogWarning("Could not read Steam achievement progress for app {AppId} and account {SteamId}.", appId, steamId);
            return new("failed", []);
        }
    }

    private async Task FetchTitlesAsync(IEnumerable<int> appIds, Dictionary<int, string?> titles,
        string operationId, CancellationToken token)
    {
        foreach (var batch in appIds.Where(appId => !titles.ContainsKey(appId)).Chunk(50))
        {
            var input = JsonSerializer.Serialize(new
            {
                ids = batch.Select(appId => new { appid = appId }),
                context = new { language = "english", country_code = region.Country.ToUpperInvariant(), steam_realm = 1 }
            });
            try
            {
                var data = await GetAsync<StoreItemsResponse>("IStoreBrowseService/GetItems/v1/",
                    new() { ["input_json"] = input }, token, operationId, keyed: false);
                foreach (var item in data?.Response?.StoreItems ?? [])
                    titles[item.AppId] = item.Name;
            }
            catch (Exception exception) when (IsSteamFailure(exception, token))
            {
                logger.LogWarning("Could not load Steam store names for {AppCount} wishlisted apps.", batch.Length);
                if (exception is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }) return;
            }
            foreach (var appId in batch) titles.TryAdd(appId, null);
        }
    }

    private async Task<T?> GetAsync<T>(string method, Dictionary<string, string?> query, CancellationToken token,
        string? operationId = null, bool keyed = true)
    {
        if (keyed) query["key"] = ApiKey;
        var url = QueryHelpers.AddQueryString("https://api.steampowered.com/" + method, query);
        using var client = clients.CreateClient("steam");
        var json = await steam.GetAsync(client, url, operationId, token);
        return JsonSerializer.Deserialize<T>(json, SteamJson.Options);
    }

    private async Task<T> ReadCachedAsync<T>(string key, Func<Task<T>> read, Func<T, TimeSpan> lifetime, CancellationToken token)
        where T : class
    {
        if (cache.TryGetValue<T>(key, out var value) && value is not null) return value;
        var gate = CacheLocks[(uint)key.GetHashCode() % CacheLocks.Length];
        await gate.WaitAsync(token);
        try
        {
            if (cache.TryGetValue<T>(key, out value) && value is not null) return value;
            value = await read();
            return cache.Set(key, value, lifetime(value));
        }
        finally { gate.Release(); }
    }

    private static string DisplayName(SteamAccount account) =>
        string.IsNullOrWhiteSpace(account.Nickname) ? account.Username : account.Nickname;

    private static string? HttpsUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var parsed) && parsed.Scheme == Uri.UriSchemeHttps ? url : null;

    private static DateTime? FromUnixSeconds(long seconds) =>
        seconds is > 0 and <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime : null;

    internal static bool IsSteamFailure(Exception exception, CancellationToken token) =>
        !token.IsCancellationRequested && exception is HttpRequestException or JsonException or OperationCanceledException;

    private static bool IsAccessDenied(HttpRequestException exception) =>
        exception.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound;

    private sealed record PlayerState(string Status, SteamUnlock[] Unlocks);
    private sealed record WishlistCatalogGame(int? AppId, string? Name);
}
