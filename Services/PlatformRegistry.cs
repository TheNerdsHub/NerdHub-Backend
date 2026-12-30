using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

/// <summary>Publish one complete, validated registry at a time. The revision guard works across API replicas.</summary>
public sealed class PlatformRegistry(IMongoClient mongo, CatalogChanges changes, PlatformUsage usage,
    ILogger<PlatformRegistry> logger) : BackgroundService
{
    private const string Key = "registry";
    private IMongoCollection<PlatformDocument> Documents =>
        mongo.GetDatabase("NH-Games").GetCollection<PlatformDocument>("platforms");

    private PlatformMap? _current;
    internal PlatformMap Current => Volatile.Read(ref _current) ??
        throw new InvalidOperationException("Platforms and stores are not loaded.");

    internal void Publish(PlatformDocument document)
    {
        var snapshot = new PlatformMap(document.Entries, document.Revision);
        while (true)
        {
            var previous = Volatile.Read(ref _current);
            if (previous != null && previous.Revision >= document.Revision) return;
            if (Interlocked.CompareExchange(ref _current, snapshot, previous) == previous)
            {
                changes.Publish();
                return;
            }
        }
    }

    public override async Task StartAsync(CancellationToken token)
    {
        var document = await Find(token);
        if (document == null)
        {
            // Only the absence of the entire document denotes an unmigrated installation.
            // An empty entries array, missing alias or database error must never seed defaults.
            document = new PlatformDocument(Key, 1, PlatformSeed.Create(), AvailabilityConfigured: true,
                ProfileFieldsConfigured: true);
            try { await Documents.InsertOneAsync(document, cancellationToken: token); }
            catch (MongoWriteException error) when (error.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                document = await Read(token);
            }
        }
        while (await Upgrade(document, token) is { } upgraded)
        {
            // A second API replica may already have installed the new defaults or accepted an admin save.
            var revision = document.Revision;
            var result = await Documents.ReplaceOneAsync(d => d.Id == Key && d.Revision == revision,
                upgraded, cancellationToken: token);
            if (result.MatchedCount == 1)
            {
                document = upgraded;
                break;
            }
            document = await Read(token);
        }
        if (!document.Collected)
        {
            await usage.Capture(await usage.Current(token), token);
            await Documents.UpdateOneAsync(d => d.Id == Key,
                Builders<PlatformDocument>.Update.Set(d => d.Collected, true), cancellationToken: token);
        }
        Publish(document);
        await base.StartAsync(token);
    }

    private async Task<PlatformDocument?> Upgrade(PlatformDocument document, CancellationToken token)
    {
        // A site could have enabled Ubisoft manually, then disabled it. Never republish those handles.
        var hasUbisoftHandles = !document.ProfileFieldsConfigured &&
            document.Entries.Any(e => e is { Id: "ubisoft", Store: true, Retired: false, ShowOnProfile: false }) &&
            await mongo.GetDatabase("NH-Games").GetCollection<MemberProfile>("memberProfiles")
                .Find(Builders<MemberProfile>.Filter.Exists("platforms.ubisoft")).AnyAsync(token);
        return PlatformSeed.Upgrade(document, hasUbisoftHandles);
    }

    private Task<PlatformDocument?> Find(CancellationToken token) =>
        Documents.Find(d => d.Id == Key).FirstOrDefaultAsync(token)!;

    internal async Task<PlatformDocument> Read(CancellationToken token)
    {
        var document = await Find(token) ?? throw new InvalidOperationException("Platform configuration is missing.");
        if (_current?.Revision != document.Revision) Publish(document);
        return document;
    }

    internal async Task<bool> Save(PlatformDocument previous, PlatformMap proposed, CancellationToken token)
    {
        var next = new PlatformDocument(Key, checked(previous.Revision + 1), proposed.Entries, previous.Entries,
            Collected: true, AvailabilityConfigured: true, ProfileFieldsConfigured: true);
        var result = await Documents.ReplaceOneAsync(d => d.Id == Key && d.Revision == previous.Revision, next,
            cancellationToken: token);
        if (result.MatchedCount != 1) return false;
        Publish(next);
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await Read(stoppingToken); }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(error, "Platform configuration refresh failed. Retaining the last verified revision.");
            }
        }
    }
}
