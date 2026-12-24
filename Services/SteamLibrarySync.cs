using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Models;
using NerdHub.Models.Steam;
using NerdHub.Services.Interfaces;

namespace NerdHub.Services;

public sealed class SteamLibrarySync(IMongoClient mongo, IConfiguration config, SteamService steam, SteamHttp http,
    IHttpClientFactory factory, IProgressTracker progress, LibraryReconciliation reconciliation,
    TimeProvider clock, ILogger<SteamLibrarySync> logger)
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
        var complete = new HashSet<string>();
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
                var body = await http.GetAsync(client, url, operationId, token);
                var library = JsonSerializer.Deserialize<SteamOwnedGamesResponse>(body, SteamJson.Options)?.Response;
                if (library?.GameCount is null && (library?.Games?.Count ?? 0) == 0)
                    result.InaccessibleLibraries.Add(account);
                else if (library?.Games is null || library.Games.Count == 0)
                    result.EmptyLibraries.Add(account);
                else
                {
                    if (LibraryReconciliation.Complete(library, selected is { Count: > 0 })) complete.Add(account);
                    else if (selected is not { Count: > 0 }) result.PartialLibraries.Add(account);
                    foreach (var entry in library.Games)
                    {
                        if (entry?.AppId is not (> 0) || selected is not null && !selected.Contains(entry.AppId.Value))
                            continue;
                        if (!owners.TryGetValue(entry.AppId.Value, out var accountsForGame))
                            owners[entry.AppId.Value] = accountsForGame = [];
                        accountsForGame[account] = entry.PlaytimeForever is not null ? entry.ToPlaytimeData() : null;
                    }
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not import the Steam library for {SteamId}.", account);
                result.FailedLibraries.Add(account);
            }

            progress.SetProgress(operationId, 10 * (index + 1) / accounts.Length, "Fetching Owned Games",
                $"Checked {index + 1} of {accounts.Length} Steam libraries.");
        }

        var blacklist = await steam.GetBlacklistAsync(token);
        var eligible = owners.Values.SelectMany(entry => entry.Keys).Distinct().ToArray();
        var before = await reconciliation.Owned(eligible, token, selected);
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
                    try { (metadata, _) = await steam.FetchGameDetailsAsync(client, appId, operationId, token); }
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
            }

            if (writes.Count > 0)
            {
                var saved = await _games.BulkWriteAsync(writes, new BulkWriteOptions { IsOrdered = false }, token);
                result.UpdatedGamesCount += checked((int)saved.ModifiedCount + saved.Upserts.Count);
            }
            processed += batch.Length;
            progress.SetProgress(operationId, 10 + 89 * processed / owners.Count, "Processing Games",
                $"Processed {processed} of {owners.Count} distinct games.");
        }

        var after = await reconciliation.Owned(eligible, token, selected);
        foreach (var account in accounts)
        {
            var seen = owners.Where(entry => entry.Value.ContainsKey(account)).Select(entry => entry.Key).ToHashSet();
            var previous = before.Where(game => LibraryReconciliation.SteamCopy(game, account)).ToArray();
            var known = previous.Select(game => game.Id).ToHashSet();
            var saved = after.Where(game => LibraryReconciliation.SteamCopy(game, account) &&
                seen.Contains(game.Appid!.Value) && !blacklist.Contains(game.Appid.Value)).ToArray();
            var added = saved.Where(game => !known.Contains(game.Id)).Select(game => game.Id).ToArray();
            var status = result.FailedLibraries.Contains(account) ? "Failed"
                : result.InaccessibleLibraries.Contains(account) ? "Private"
                : result.EmptyLibraries.Contains(account) ? "Empty"
                : result.FailedToFetchGameDetails.Any(seen.Contains) || saved.Length != seen.Count(id => !blacklist.Contains(id)) ? "Partial"
                : complete.Contains(account) ? "Complete"
                : selected is { Count: > 0 } ? "Filtered" : "Partial";
            var absent = status != "Complete" ? [] : previous.Where(game =>
                !seen.Contains(game.Appid!.Value) && !blacklist.Contains(game.Appid.Value)).Select(game => game.Id).ToArray();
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
