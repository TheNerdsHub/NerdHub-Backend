using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

/// <summary>One small, stable projection for duplicate review and CSV previews.
/// Only the import's overlay is mutable. The catalog index is shared read-only.</summary>
public sealed class CatalogReview(IMongoClient client, CatalogChanges changes, GameMerges merges, PlatformRegistry platforms)
{
    private readonly IMongoDatabase _database = client.GetDatabase("NH-Games");

    private Task<List<GameDetails>> Candidates(CancellationToken token) =>
        changes.Read("review-candidates", () => _database.GetCollection<GameDetails>("games")
            .Find(Builders<GameDetails>.Filter.Empty).SortBy(game => game.Id)
            .Project<GameDetails>(Builders<GameDetails>.Projection.Include(game => game.Name)
                .Include(game => game.Appid).Include(game => game.PlatformName).Include(game => game.LibrarySource)
                .Include(game => game.Type).Include(game => game.FullGame).Include(game => game.IgdbId)
                .Include(game => game.IgdbType).Include(game => game.IgdbParentId).Include(game => game.PartyPlay!.Mod!.Name)
                .Include(game => game.LibraryGameKey).Include(game => game.ManualFields)
                .Include(game => game.IsPlayniteImport).Include(game => game.NeedsSteamMetadata))
            .ToListAsync(token));

    internal Task<PlayniteDuplicateIndex> ImportIndex(CancellationToken token) =>
        changes.Read("review-import", async () =>
        {
            var index = new PlayniteDuplicateIndex();
            foreach (var game in await Candidates(token))
                index.Add(game.Name ?? "", game.LibrarySource, game.PlatformName, game.Appid, game.LibraryGameKey, game.Id);
            return index;
        });

    internal Task<IReadOnlyList<GameMergeSuggestion>> Matches(CancellationToken token) =>
        changes.Read("review-suggestions", async () =>
        {
            var state = await merges.Read(token);
            var dismissed = await _database.GetCollection<GameMergeDismissal>("gameMergeDismissals")
                .Find(Builders<GameMergeDismissal>.Filter.Empty).ToListAsync(token);
            return GameMergeSuggestions.Find(await Candidates(token), state, dismissed, platforms.Current);
        });
}
