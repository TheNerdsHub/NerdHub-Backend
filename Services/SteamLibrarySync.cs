using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Models;
using NerdHub.Models.Steam;
using NerdHub.Services.Interfaces;

namespace NerdHub.Services;

public sealed class SteamLibrarySync(IMongoClient mongo, IConfiguration config, SteamService steam, SteamHttp http,
    IHttpClientFactory factory, IProgressTracker progress, LibraryReconciliation reconciliation,
    TimeProvider clock, ILogger<SteamLibrarySync> logger, SteamIgdbQueue igdbQueue)
{
    private readonly IMongoCollection<GameDetails> _games = mongo.GetDatabase("NH-Games").GetCollection<GameDetails>("games");

    public async Task<UpdateOwnedGamesResult> UpdateOwnedGamesAsync(string steamIds, bool overrideExisting,
        List<int>? appIdsToUpdate, string operationId, CancellationToken token = default)
    {
        var accounts = ParseSteamIds(steamIds);
        var selected = appIdsToUpdate is { Count: > 0 } ? appIdsToUpdate.ToHashSet() : null;
        var result = new UpdateOwnedGamesResult();
        using var client = factory.CreateClient("steam");
        var apiKey = config["Steam:ApiKey"];
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("A Steam Web API key is required to import libraries.");

        var started = clock.GetUtcNow().UtcDateTime;
        var seen = accounts.ToDictionary(account => account, _ => new HashSet<int>());
        var statuses = new Dictionary<string, string>();
        var owners = new Dictionary<int, Dictionary<string, UserPlaytimeData?>>();
        var selectedIds = selected?.Order().ToArray();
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
                if (selectedIds is not null) input["appids_filter"] = selectedIds;
                var query = Uri.EscapeDataString(JsonSerializer.Serialize(input));
                var url = $"https://api.steampowered.com/IPlayerService/GetOwnedGames/v1/?key={Uri.EscapeDataString(apiKey)}&input_json={query}";
                var body = await http.GetAsync(client, url, operationId, token);
                var library = JsonSerializer.Deserialize<SteamOwnedGamesResponse>(body, SteamJson.Options)?.Response;
                if (library?.GameCount is null && (library?.Games?.Count ?? 0) == 0)
                    statuses[account] = "Private";
                else if (library?.Games is null || library.Games.Count == 0)
                    statuses[account] = "Empty";
                else
                {
                    statuses[account] = LibraryReconciliation.Complete(library, selected is not null) ? "Complete"
                        : selected is not null ? "Filtered" : "Partial";
                    var accountGames = seen[account];
                    foreach (var entry in library.Games)
                    {
                        if (entry?.AppId is not (> 0) || selected is not null && !selected.Contains(entry.AppId.Value))
                            continue;
                        if (!owners.TryGetValue(entry.AppId.Value, out var accountsForGame))
                            owners[entry.AppId.Value] = accountsForGame = [];
                        accountsForGame[account] = entry.PlaytimeForever is not null ? entry.ToPlaytimeData() : null;
                        accountGames.Add(entry.AppId.Value);
                    }
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not import the Steam library for {SteamId}.", account);
                statuses[account] = "Failed";
            }

            switch (statuses[account])
            {
                case "Failed": result.FailedLibraries.Add(account); break;
                case "Private": result.InaccessibleLibraries.Add(account); break;
                case "Empty": result.EmptyLibraries.Add(account); break;
                case "Partial": result.PartialLibraries.Add(account); break;
            }
            progress.SetProgress(operationId, 10 * (index + 1) / accounts.Length, "Fetching Owned Games",
                $"Checked {index + 1} of {accounts.Length} Steam libraries.");
        }

        var blacklist = await steam.GetBlacklistAsync(token);
        var eligible = accounts.Where(account => seen[account].Count > 0).ToArray();
        var before = LibraryReconciliation.SteamCopies(await reconciliation.Owned(eligible, token, selected), accounts);
        result.TotalGamesCount = owners.Count;
        var processed = 0;
        var filter = Builders<GameDetails>.Filter;
        foreach (var batch in owners.Chunk(100))
        {
            var ids = batch.Select(entry => (int?)entry.Key);
            var existing = (await _games.Find(filter.In(game => game.Appid, ids))
                .Project<GameDetails>(Builders<GameDetails>.Projection.Include(game => game.Appid)
                    .Include(game => game.OwnedBy).Include(game => game.LibrarySource).Include(game => game.PlaytimeByUser)
                    .Include(game => game.NeedsSteamMetadata).Include(game => game.ManualPlaytimeMinutes))
                .ToListAsync(token)).ToDictionary(game => game.Appid!.Value);
            var writes = new List<WriteModel<GameDetails>>();
            var importedApps = new List<int>();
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
                var refreshMetadata = !hasGame || overrideExisting || current?.NeedsSteamMetadata == true;
                if (refreshMetadata)
                {
                    try
                    {
                        var lookup = await steam.FetchGameDetailsAsync(client, appId, operationId, token);
                        metadata = lookup.Game;
                        if (lookup.StoreLookupFailed) result.StoreLookupFailures.Add(appId);
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    { logger.LogWarning(ex, "Could not retrieve Store metadata for {AppId}.", appId); }
                    if (metadata is null)
                    {
                        result.FailedToFetchGameDetails.Add(appId);
                        result.FailedGamesCount++;
                        if (!hasGame) continue;
                    }
                }

                if (metadata is null && current is not null && playtime.All(entry =>
                        GameOwnershipMerge.LibraryLinks(current).Any(link =>
                            link.SteamId == entry.Key && GameOwnershipMerge.IsSteam(link)) &&
                        (entry.Value is null || current.PlaytimeByUser?.TryGetValue(entry.Key, out var prior) == true &&
                        prior.IsPlaynite != true && prior.Equals(entry.Value with
                        {
                            PlaytimeForever = current.ManualPlaytimeMinutes?.GetValueOrDefault(
                                entry.Key, entry.Value.PlaytimeForever) ?? entry.Value.PlaytimeForever
                        }))))
                {
                    // An unchanged library copy can still need its first IGDB
                    // check or a retry after the cooldown. Exclude failed reads.
                    if (!refreshMetadata) importedApps.Add(appId);
                    result.SkippedGamesCount++;
                    continue;
                }

                var fields = metadata is null ? new BsonDocument() : SteamService.MetadataFields(metadata);
                fields["LastModifiedTime"] = new BsonDocument("$literal", DateTime.UtcNow.ToString("o"));
                fields["ownedBy"] = LibraryGame.WithOwners(playtime.Keys, "Steam");
                var reportedPlaytime = playtime.Where(entry => entry.Value is not null)
                    .Select(entry => new KeyValuePair<string, UserPlaytimeData>(entry.Key, entry.Value!)).ToList();
                if (reportedPlaytime.Count > 0)
                    fields["PlaytimeByUser"] = MergeSteamPlaytime(reportedPlaytime);
                writes.Add(new UpdateOneModel<GameDetails>(filter.Eq(game => game.Appid, appId),
                    new PipelineUpdateDefinition<GameDetails>(new[] { new BsonDocument("$set", fields) }))
                { IsUpsert = metadata is not null });
                importedApps.Add(appId);
            }

            if (writes.Count > 0)
            {
                var saved = await _games.BulkWriteAsync(writes, new BulkWriteOptions { IsOrdered = false }, token);
                result.UpdatedGamesCount += checked((int)saved.ModifiedCount + saved.Upserts.Count);
            }
            if (importedApps.Count > 0) await igdbQueue.AfterCommit(importedApps, token, blacklist);
            processed += batch.Length;
            progress.SetProgress(operationId, 10 + 89 * processed / owners.Count, "Processing Games",
                $"Processed {processed} of {owners.Count} distinct games.");
        }

        var after = LibraryReconciliation.SteamCopies(await reconciliation.Owned(eligible, token, selected), accounts);
        var failed = result.FailedToFetchGameDetails.ToHashSet();
        foreach (var account in accounts)
        {
            var (status, added, absent) = LibraryReconciliation.SteamChanges(
                statuses[account], seen[account], before[account], after[account], blacklist, failed);
            await reconciliation.Record(account, "Steam", started, status, added, absent, token);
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
}
