using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

// Cache only edition facts. Each request resolves them against the same merge
// state it uses for search, paging and totals.
internal sealed class CatalogPartyIndex
{
    private readonly record struct Mode(ObjectId Edition, int? MinPlayers, int? MaxPlayers,
        string Connection, string Kind, bool SingleCopy, bool Crossplay);

    private readonly List<ObjectId> _reviewed = [];
    private readonly List<Mode> _modes = [];

    private CatalogPartyIndex() { }

    internal static async Task<CatalogPartyIndex> Load(IMongoCollection<GameDetails> games, PlatformMap platforms,
        CancellationToken token)
    {
        // No edition lists, free-version details or mod instructions are needed to filter cards.
        var fields = Builders<GameDetails>.Projection.Include(game => game.Id).Include(game => game.PartyPlay!.Solo);
        foreach (var path in new[] { "partyPlay", "partyPlay.additionalModes", "partyPlay.mod" })
            fields = fields.Include(path + ".minPlayers").Include(path + ".maxPlayers")
                .Include(path + ".connection").Include(path + ".singleCopy").Include(path + ".stores");

        var index = new CatalogPartyIndex();
        await games.Find(game => game.PartyPlay != null).Project<GameDetails>(fields).ForEachAsync(game =>
        {
            if (game.PartyPlay is not { } profile) return;
            index._reviewed.Add(game.Id);
            foreach (var mode in PartyPlanner.Modes(profile))
                index._modes.Add(new(game.Id, mode.MinPlayers, mode.MaxPlayers, mode.Connection,
                    mode.Mod == null ? "native" : "modded", mode.SingleCopy,
                    mode.Stores.Length > 1 && platforms.Distinct(mode.Stores) is { Length: > 1 }));
        }, token);
        return index;
    }

    internal HashSet<ObjectId> Reviewed(GameMergeState state) => Roots(_reviewed, state);

    internal HashSet<ObjectId> Matching(CatalogQuery query, GameMergeState state)
    {
        var connection = PartyPlay.NormalizeConnection(query.PartyConnection);
        // Every criterion must match a single mode before editions are grouped.
        var matches = _modes.Where(mode =>
            (query.PartyPlayers is not int players || (players >= mode.MinPlayers && players <= mode.MaxPlayers)) &&
            (connection == null || mode.Connection == connection) &&
            (query.PartyMode == null || mode.Kind == query.PartyMode) &&
            (!query.PartySingleCopy || mode.SingleCopy) &&
            (!query.PartyCrossplay || mode.Crossplay));
        return Roots(matches.Select(mode => mode.Edition), state);
    }

    private static HashSet<ObjectId> Roots(IEnumerable<ObjectId> editions, GameMergeState state) =>
        (state.Parents.Count == 0 ? editions : editions.Select(state.Root)).ToHashSet();
}
