using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

/// <summary>
/// Ensures the indexes the data model depends on exist at startup.
/// <para>
/// The uniqueness of <see cref="GameDetails.Appid"/> used to be a side effect of it being
/// <c>_id</c>. Now that a game's identity is independent of any storefront, that guarantee
/// is carried by the index created here. It is not optional: without it, two documents can
/// claim the same Steam app id.
/// </para>
/// </summary>
public class MongoIndexInitializer : IHostedService
{
    private readonly IMongoClient _client;
    private readonly ILogger<MongoIndexInitializer> _logger;

    public MongoIndexInitializer(IMongoClient client, ILogger<MongoIndexInitializer> logger)
    {
        _client = client;
        _logger = logger;
    }

    /// <summary>
    /// Compose waits for MongoDB readiness. Also tolerate a brief outage or
    /// a cold start when the API runs independently of Compose.
    /// </summary>
    private const int MaxAttempts = 4;

    private static readonly TimeSpan DelayBetweenAttempts = TimeSpan.FromSeconds(5);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var games = _client.GetDatabase("NH-Games").GetCollection<GameDetails>("games");

        // Sparse, not partial. A partial index is only consulted when the query predicate
        // contains its filter expression, and every lookup here is a bare equality
        // ({appid: 220}) — verified with explain(): a $type-partial index produced a
        // COLLSCAN, while this one produces an EXPRESS_IXSCAN.
        //
        // Sparse is safe here only because GameDetails.Appid is [BsonIgnoreIfNull]: the
        // field is absent rather than null for non-Steam games, and a sparse index skips
        // absent fields while still indexing explicit nulls.
        var appIdIndex = new CreateIndexModel<GameDetails>(
            Builders<GameDetails>.IndexKeys.Ascending(g => g.Appid),
            new CreateIndexOptions
            {
                Name = "ux_appid",
                Unique = true,
                Sparse = true
            });

        var quotes = _client.GetDatabase("NH-Quotes").GetCollection<Quote>("quotes");
        var newestQuoteIndex = new CreateIndexModel<Quote>(
            Builders<Quote>.IndexKeys.Descending(quote => quote.Timestamp).Descending(quote => quote.Id),
            new CreateIndexOptions { Name = "quotes_by_timestamp" });

        var mappings = _client.GetDatabase("NH-Games").GetCollection<UserMapping>("UserMappings");
        var blacklist = _client.GetDatabase("NH-Games").GetCollection<BlacklistedAppId>("appBlacklist");
        var jobs = _client.GetDatabase("NH-Games").GetCollection<UpdateJob>("updateJobs");
        var scheduledTasks = _client.GetDatabase("NH-Games").GetCollection<ScheduledTask>("scheduledTasks");
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                await games.Indexes.CreateManyAsync([
                    appIdIndex,
                    // One IGDB release may be referenced by several distinct editions.
                    new CreateIndexModel<GameDetails>(Builders<GameDetails>.IndexKeys.Ascending(g => g.IgdbId),
                        new CreateIndexOptions { Name = "games_by_igdb", Sparse = true }),
                    new CreateIndexModel<GameDetails>(Builders<GameDetails>.IndexKeys.Ascending(g => g.LibraryGameKey),
                        new CreateIndexOptions { Name = "ux_library_game_key", Unique = true, Sparse = true }),
                    new CreateIndexModel<GameDetails>(Builders<GameDetails>.IndexKeys.Ascending("ownedBy.steamId"),
                        new CreateIndexOptions { Name = "games_by_steam_owner" })
                ], cancellationToken: cancellationToken);
                await quotes.Indexes.CreateManyAsync([
                    newestQuoteIndex,
                    new CreateIndexModel<Quote>(Builders<Quote>.IndexKeys.Ascending(q => q.GuildId)
                        .Descending(q => q.Timestamp).Descending(q => q.Id), new CreateIndexOptions { Name = "quotes_by_archive" }),
                    new CreateIndexModel<Quote>(Builders<Quote>.IndexKeys.Ascending(quote => quote.MessageId),
                        new CreateIndexOptions { Name = "quotes_by_message_id" })
                ], cancellationToken: cancellationToken);
                await EnsureAccountMappings(mappings, cancellationToken);
                // Each verified document reserves every ID in its mapping group.
                // Pending and revoked links omit ownershipKeys and cannot block the owner.
                await _client.GetDatabase("NH-Games").GetCollection<MemberConnections>("memberConnections").Indexes
                    .CreateOneAsync(new CreateIndexModel<MemberConnections>(
                        Builders<MemberConnections>.IndexKeys.Ascending(row => row.OwnershipKeys),
                        new CreateIndexOptions { Name = "unique_verified_owner", Unique = true, Sparse = true }),
                        cancellationToken: cancellationToken);
                await _client.GetDatabase("NH-Games").GetCollection<PriceWatch>("priceWatches").Indexes
                    .CreateManyAsync([
                        new CreateIndexModel<PriceWatch>(Builders<PriceWatch>.IndexKeys.Ascending(watch => watch.Discord!.DueAt),
                            new CreateIndexOptions { Name = "discord_alerts_due", Sparse = true }),
                        new CreateIndexModel<PriceWatch>(Builders<PriceWatch>.IndexKeys.Ascending(watch => watch.Discord!.Digest!.Token),
                            new CreateIndexOptions { Name = "discord_alert_receipt", Unique = true, Sparse = true })
                    ], cancellationToken);
                await blacklist.Indexes.CreateOneAsync(new CreateIndexModel<BlacklistedAppId>(
                    Builders<BlacklistedAppId>.IndexKeys.Ascending(entry => entry.AppId),
                    new CreateIndexOptions { Name = "unique_blacklisted_app", Unique = true, Sparse = true }),
                    cancellationToken: cancellationToken);
                await _client.GetDatabase("NH-Games").GetCollection<GameNightList>("gameNightLists").Indexes
                    .CreateOneAsync(new CreateIndexModel<GameNightList>(Builders<GameNightList>.IndexKeys.Ascending(row => row.ExpiresAt),
                        new CreateIndexOptions { Name = "expire_shared_lists", ExpireAfter = TimeSpan.Zero }),
                        cancellationToken: cancellationToken);
                await jobs.Indexes.CreateManyAsync([
                    new CreateIndexModel<UpdateJob>(Builders<UpdateJob>.IndexKeys.Descending(job => job.QueuedAt)
                        .Descending(job => job.Id), new CreateIndexOptions { Name = "recent_updates" }),
                    new CreateIndexModel<UpdateJob>(Builders<UpdateJob>.IndexKeys.Ascending(job => job.ExpiresAt),
                        new CreateIndexOptions { Name = "expire_completed_jobs", ExpireAfter = TimeSpan.Zero }),
                    new CreateIndexModel<UpdateJob>(Builders<UpdateJob>.IndexKeys.Ascending(job => job.ActiveKey),
                        new CreateIndexOptions { Name = "unique_active_update", Unique = true, Sparse = true })
                ], cancellationToken: cancellationToken);
                await scheduledTasks.Indexes.CreateOneAsync(new CreateIndexModel<ScheduledTask>(
                    Builders<ScheduledTask>.IndexKeys.Ascending(task => task.Enabled).Ascending(task => task.NextRunAt),
                    new CreateIndexOptions { Name = "scheduled_tasks_due" }), cancellationToken: cancellationToken);
                _logger.LogInformation("Mongo indexes ensured for games, quotes, mappings, update jobs and scheduled tasks.");
                return;
            }
            catch (Exception ex) when (attempt < MaxAttempts)
            {
                _logger.LogWarning(ex,
                    "Could not reach MongoDB to ensure indexes (attempt {Attempt} of {MaxAttempts}); retrying.",
                    attempt, MaxAttempts);

                await Task.Delay(DelayBetweenAttempts, cancellationToken);
            }
            catch (Exception ex)
            {
                // Starting without the unique index would let duplicate app ids in, which
                // is far harder to clean up than a failed boot.
                _logger.LogCritical(ex,
                    "Failed to ensure Mongo indexes after {MaxAttempts} attempts; refusing to start.",
                    MaxAttempts);
                throw;
            }
        }
    }

    private static async Task EnsureAccountMappings(IMongoCollection<UserMapping> mappings, CancellationToken token)
    {
        var fields = Builders<UserMapping>.IndexKeys;
        await mappings.Indexes.CreateManyAsync([
            new CreateIndexModel<UserMapping>(fields.Ascending(mapping => mapping.DiscordId),
                new CreateIndexOptions<UserMapping>
                {
                    Name = "unique_linked_discord_account", Unique = true,
                    PartialFilterExpression = UserMappingService.LinkedDiscordAccounts
                }),
            new CreateIndexModel<UserMapping>(fields.Ascending(mapping => mapping.SteamId),
                new CreateIndexOptions { Name = "unique_linked_steam_account", Unique = true, Sparse = true })
        ], cancellationToken: token);

        // Older rows stored the Steam ID only in _id. Copy it once, keeping every
        // existing key and alt link. New mappings use Mongo's generated ObjectId.
        var filter = Builders<UserMapping>.Filter;
        var legacy = filter.Exists(mapping => mapping.SteamId, false) &
            filter.Regex("_id", new BsonRegularExpression("^[0-9]{17}$"));
        var backfill = Builders<UserMapping>.Update.Pipeline(new[]
        {
            new BsonDocument("$set", new BsonDocument("steamId", "$_id"))
        });
        await mappings.UpdateManyAsync(legacy, backfill, cancellationToken: token);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
