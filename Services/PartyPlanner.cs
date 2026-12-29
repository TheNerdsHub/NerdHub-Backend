using System.Text.Json.Serialization;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

public sealed record PlayMode(int? MinPlayers, int? MaxPlayers, bool SingleCopy, string Connection,
    string[] Stores, string[] EditionIds, PartyPlayMod? Mod)
{
    public bool Unverified { get; init; }
    public string? Edition { get; init; }
    [JsonIgnore] internal PartyFreeVersion[]? FreeVersions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PartyFreeVersion? FreeVersion { get; init; }
}

public sealed record PartyCandidate(ObjectId Id, ObjectId EditionId, int? Appid, string? Name, Metacritic? Metacritic,
    PartyPlay? PartyPlay, PlayMode Mode, bool CompatibilityUnknown, bool FreeToClaim, string? HostSteamId,
    string[] OwnerSteamIds, int BuyersNeeded, string[] MissingSteamIds, GameOffer? BestOffer, GameOffer? SteamOffer)
{
    // Compatibility fields for clients on the previous release.
    public PriceOverview? PriceOverview => BestOffer?.Price;
    public PriceObservation? PriceObservation => BestOffer is { } offer
        ? new(offer.Status, offer.Country, offer.ObservedAt ?? DateTime.UnixEpoch, offer.ObservedAt) : null;
    public bool IsFree => FreeToClaim;
}

public sealed record PartyRequest(string[] Accounts, int PartySize, int TargetSize, int MaxBuyers,
    string Mods = "include", bool AllowUnknown = false, string? Store = null, bool InPerson = false, string[]? Systems = null, bool IncludeUnverified = false);

public sealed class PartyPlanner(IMongoClient client, GameMerges merges, SteamStoreRegion region, TimeProvider clock, PlatformRegistry registry)
{
    private static readonly FilterDefinitionBuilder<GameDetails> Filter = Builders<GameDetails>.Filter;
    private readonly IMongoCollection<GameDetails> _games = client.GetDatabase("NH-Games").GetCollection<GameDetails>("games");
    private static readonly ProjectionDefinition<GameDetails> Fields = Builders<GameDetails>.Projection
        .Include(game => game.Name).Include(game => game.Appid).Include(game => game.Metacritic)
        .Include(game => game.PriceOverview).Include(game => game.PriceObservation).Include(game => game.UsPrices)
        .Include(game => game.ManualFields).Include(game => game.Storefronts)
        .Include(game => game.ExcludedStoreIds)
        .Include(game => game.IsFree).Include(game => game.PartyPlay).Include(game => game.OwnedBy)
        .Include(game => game.OwnerLinks).Include(game => game.Platforms).Include(game => game.PlatformName).Include(game => game.LibrarySource);

    internal async Task<PartyCandidate[]> Find(PartyRequest request, SteamAccountIdentities identities, CancellationToken token)
    {
        var state = await merges.Read(token);
        var accountGroups = request.Accounts.Select(identities.AccountsFor).ToArray();
        var accountIds = accountGroups.SelectMany(group => group).ToArray();
        var size = request.TargetSize;
        var capacity = (Filter.Lte("partyPlay.minPlayers", size) & Filter.Gte("partyPlay.maxPlayers", size)) |
            Filter.Gte("partyPlay.mod.maxPlayers", size) |
            new BsonDocument("partyPlay.additionalModes", new BsonDocument("$elemMatch", new BsonDocument
            {
                { "minPlayers", new BsonDocument("$lte", size) },
                { "maxPlayers", new BsonDocument("$gte", size) }
            }));
        var possible = Filter.Gt(game => game.Appid, 0) &
            (Filter.Eq("priceObservation.status", PriceObservation.Free) |
                (Filter.Eq(game => game.PriceObservation, null) & Filter.Eq(game => game.IsFree, true)));
        possible |= Filter.Exists("partyPlay.freeVersions.0") | Filter.Exists("partyPlay.mod.freeVersions.0") |
            Filter.Exists("partyPlay.additionalModes.freeVersions.0");
        if (accountIds.Length > 0) possible |= Filter.AnyIn("ownedBy.steamId", accountIds);
        var eligible = capacity & possible;
        if (request.IncludeUnverified && request.Mods == "include" && request.Accounts.Length >= size)
        {
            var owned = request.Accounts.Length == size
                ? Filter.And(accountGroups.Select(group => Filter.AnyIn("ownedBy.steamId", group)))
                : Filter.AnyIn("ownedBy.steamId", accountIds);
            eligible |= Filter.Eq(game => game.PartyPlay, null) & owned;
        }
        if (state.Parents.Count > 0)
        {
            // Only explicitly compatible editions may pool copies. Preserve the inputs until
            // after the roster has been checked, including those with no profile of their own.
            eligible |= Filter.In(game => game.Id, state.Parents.Keys.Select(ObjectId.Parse).Concat(state.Parents.Values));
        }
        var games = await _games.Find(eligible).Project<GameDetails>(Fields).ToListAsync(token);
        return Rank(games, state, request, region, clock.GetUtcNow().UtcDateTime, registry.Current, identities);
    }

    internal static PartyCandidate[] Rank(IEnumerable<GameDetails> editions, GameMergeState state,
        PartyRequest request, SteamStoreRegion region, DateTime now, PlatformMap map, SteamAccountIdentities? identities = null)
    {
        request = request with { Store = map.Id(request.Store) };
        var candidates = new List<PartyCandidate>();
        foreach (var group in editions.GroupBy(game => state.Root(game.Id)))
        {
            var title = group.FirstOrDefault(game => game.Id == group.Key);
            if (title is null) continue;
            var merged = group.Skip(1).Any();
            // An explicit solo decision or an incompatible reviewed mode must never
            // be bypassed through another edition of the same title.
            var discover = request.IncludeUnverified && request.Mods == "include" && group.All(item => item.PartyPlay == null);
            foreach (var game in group)
            {
                if (discover)
                {
                    if (request.Systems?.All(system => Supports(game, system, map)) == false) continue;
                    var unknown = new PlayMode(null, null, false, "unknown", [], [], null)
                        { Unverified = true, Edition = merged ? EditionLabel(game, map) : null };
                    candidates.AddRange(Evaluate(title, game, [game], null, unknown, request, region, now, map, identities));
                    continue;
                }
                if (game.PartyPlay is not { Solo: false } profile) continue;
                var settings = profile.Normalized(map);
                foreach (var mode in Modes(settings, request))
                {
                    var compatible = group.Where(item => item.Id == game.Id ||
                        mode.EditionIds.Contains(item.Id.ToString(), StringComparer.OrdinalIgnoreCase))
                        .Where(item => request.Systems?.All(system => Supports(item, system, map)) != false).ToArray();
                    var selected = merged ? mode with { Edition = EditionLabel(game, map) } : mode;
                    candidates.AddRange(Evaluate(title, game, compatible, settings, selected, request, region, now, map, identities));
                }
            }
        }

        return candidates.OrderBy(candidate => candidate.Mode.Unverified).ThenBy(candidate => candidate.CompatibilityUnknown)
            .ThenBy(candidate => candidate.BuyersNeeded).ThenBy(candidate => candidate.Mode.Mod is not null)
            .ThenByDescending(candidate => candidate.Metacritic?.Score).ThenBy(candidate => candidate.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.Id).ThenBy(candidate => candidate.EditionId != candidate.Id)
            .ThenBy(candidate => candidate.EditionId).DistinctBy(candidate => candidate.Id).ToArray();
    }

    private static string EditionLabel(GameDetails game, PlatformMap map)
    {
        var source = game.Appid > 0 ? $"{map.ById("steam")?.Name} {game.Appid}"
            : map.Resolve(game.PlatformName, "platform")?.CardLabel ?? game.PlatformName ?? map.Label(game.LibrarySource);
        return string.IsNullOrWhiteSpace(source) ? game.Name ?? "Other edition" : $"{game.Name} ({source})";
    }

    private static bool Supports(GameDetails game, string system, PlatformMap map)
    {
        var id = map.Resolve(system, "system")?.Id;
        // These are provider fields, never editable display names.
        if (id != null && game.Platforms?.Extra?.GetValueOrDefault(id) is true ||
            id is "windows" && game.Platforms?.Windows == true ||
            id is "linux" && game.Platforms?.Linux == true ||
            id is "mac" && game.Platforms?.Mac == true) return true;
        return id != null ? map.Resolve(game.PlatformName, "platform")?.Id == id
            : string.Equals(game.PlatformName, system, StringComparison.OrdinalIgnoreCase);
    }

    internal static IEnumerable<PlayMode> Modes(PartyPlay profile, PartyRequest request) =>
        Modes(profile).Where(mode => request.TargetSize >= mode.MinPlayers && request.TargetSize <= mode.MaxPlayers &&
            (request.InPerson || mode.Connection is "online" or "remote") &&
            (request.Mods switch { "only" => mode.Mod != null, "off" => mode.Mod == null, _ => true }));

    internal static IEnumerable<PlayMode> Modes(PartyPlay profile)
    {
        if (profile.Solo) yield break;
        var connection = PartyPlay.NormalizeConnection(profile.Connection) ?? "online";
        if (profile.MinPlayers is int low && profile.MaxPlayers is int high && low <= high)
            yield return new(low, high, profile.SingleCopy, connection, profile.Stores ?? [], profile.EditionIds ?? [], null)
                { FreeVersions = profile.FreeVersions };
        foreach (var mode in profile.AdditionalModes ?? [])
            yield return new(mode.MinPlayers, mode.MaxPlayers, mode.SingleCopy, PartyPlay.NormalizeConnection(mode.Connection)!,
                mode.Stores ?? [], mode.EditionIds ?? [], null) { FreeVersions = mode.FreeVersions };
        if (profile.Mod is not { } mod) yield break;
        var min = mod.MinPlayers ?? ((long?)profile.MaxPlayers + 1);
        if (min.HasValue && min.Value <= mod.MaxPlayers)
            yield return new((int)min.Value, mod.MaxPlayers, mod.SingleCopy ?? profile.SingleCopy,
                PartyPlay.NormalizeConnection(mod.Connection) ?? connection,
                mod.Stores ?? profile.Stores ?? [], mod.EditionIds ?? profile.EditionIds ?? [], mod) { FreeVersions = mod.FreeVersions };
    }

    private static IEnumerable<PartyCandidate> Evaluate(GameDetails title, GameDetails game, GameDetails[] editions,
        PartyPlay? settings, PlayMode mode, PartyRequest request, SteamStoreRegion region, DateTime now,
        PlatformMap map, SteamAccountIdentities? identities)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var copies = editions.SelectMany(item => GameOwnershipMerge.LibraryLinks(item)
                .Select(copy => (copy.SteamId, Platform: map.Id(copy.Platform, item.PlatformName)))
                .Concat((item.OwnerLinks ?? []).Select(copy => (copy.SteamId, Platform: map.Id(copy.Platform)))))
            .Select(copy => (SteamId: identities?.PrimaryId(copy.SteamId) ?? copy.SteamId, copy.Platform))
            .Where(copy => request.Accounts.Contains(copy.SteamId)).ToArray();
        var offers = mode.Unverified ? Array.Empty<GameOffer>() : editions.SelectMany(item => GameOffers.Current(item, region, now, map))
            .OrderByDescending(item => item.Status == PriceObservation.Free).ThenBy(item => item.Price?.Final ?? 0).ToArray();
        // A mobile option must not inherit the desktop support of a paid PC edition.
        var freeVersions = (mode.FreeVersions ?? [])
            .Where(version => request.Systems?.All(system => version.Systems?.Any(s => map.Resolve(s, "system")?.Id is { } id && id == map.Resolve(system, "system")?.Id) == true) != false)
            .OrderBy(version => version.WithAds).ToArray();
        // With no cross-play declaration, test each storefront independently. A manually
        // confirmed list allows pooling. Unverified combinations require explicit opt-in.
        var platforms = copies.Select(copy => copy.Platform).Concat(offers.Select(item => map.StoreKey(item.Store, item.StoreId)))
            .Concat(freeVersions.Select(item => map.Id(item.Store))).Distinct(comparer).ToArray();
        var pools = mode.Stores.Length > 0 ? new[] { mode.Stores.Select(name => map.Id(name)).ToArray() } : platforms.Select(store => new[] { store }).ToArray();
        if (request.AllowUnknown && mode.Stores.Length == 0 && pools.Length > 1)
            pools = [.. pools, platforms];
        foreach (var available in pools)
        {
            if (request.Store is { Length: > 0 } && !available.Contains(request.Store, comparer)) continue;
            var pool = request.Store is { Length: > 0 } ? [request.Store] : available;
            var owners = copies.Where(copy => pool.Contains(copy.Platform, comparer))
                .Select(copy => copy.SteamId).Distinct().Order().ToArray();
            var prices = offers.Where(offer => pool.Contains(map.StoreKey(offer.Store, offer.StoreId), comparer)).ToArray();
            if (mode.Unverified && owners.Length < request.TargetSize) continue;
            var storeFree = prices.FirstOrDefault()?.Status == PriceObservation.Free;
            var version = storeFree ? null : freeVersions.FirstOrDefault(item => pool.Contains(map.Id(item.Store), comparer));
            var free = storeFree || version is not null;
            if (!free && owners.Length == 0) continue;
            var unknown = !free && !mode.SingleCopy && mode.Stores.Length == 0 &&
                (pool.Length > 1 || pool.Contains(""));
            if (unknown && !request.AllowUnknown) continue;
            var buyers = mode.SingleCopy || free ? 0 : Math.Max(0, request.TargetSize - owners.Length);
            if (buyers > request.MaxBuyers || buyers > 0 && request.Accounts.Length < request.TargetSize) continue;
            var price = version != null ? null : buyers > 0
                ? prices.FirstOrDefault(item => item.Price?.DiscountPercent > 0) : prices.FirstOrDefault();
            if (buyers > 0 && price is null) continue;
            yield return new(title.Id, game.Id, game.Appid, title.Name, title.Metacritic ?? game.Metacritic,
                settings, mode with { Stores = pool.Where(store => store.Length > 0).Select(map.FromId).ToArray(), FreeVersion = version }, unknown, free,
                mode.SingleCopy && !free ? owners[0] : null, owners, buyers,
                buyers > 0 && request.TargetSize == request.PartySize ? request.Accounts.Except(owners).ToArray() : [],
                price, mode.Unverified ? null : GameOffers.Steam(game, region, map));
        }
    }
}
