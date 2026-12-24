using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Models;
using NerdHub.Services.Interfaces;

namespace NerdHub.Services;

public sealed class SteamMatchReview(IMongoClient client, GameMerges merges, SteamService steam,
    TimeProvider clock, IProgressTracker progress)
{
    private readonly IMongoCollection<GameDetails> _games =
        client.GetDatabase("NH-Games").GetCollection<GameDetails>("games");
    private static readonly FilterDefinitionBuilder<GameDetails> Games = Builders<GameDetails>.Filter;
    private static readonly FilterDefinition<GameDetails> HasSteamId = Games.Gt(game => game.Appid, 0);
    internal static readonly FilterDefinition<GameDetails> Candidate = !HasSteamId & Games.Ne(game => game.IgdbId, null);
    internal static readonly FilterDefinition<GameDetails> Ignored = Games.Eq(game => game.IgnoreSteamMatch, true);

    internal async Task<FilterDefinition<GameDetails>> Candidates(GameMergeState state, CancellationToken token)
    {
        var filter = state.Roots & Candidate;
        if (state.Parents.Count == 0) return filter;

        var aliasIds = state.Parents.Keys.Select(ObjectId.Parse);
        var steamAliases = await _games.Find(HasSteamId & Games.In(game => game.Id, aliasIds))
            .Project(game => game.Id).ToListAsync(token);
        return filter & Games.Nin(game => game.Id, steamAliases.Select(state.Root).Distinct());
    }

    internal static UpdateDefinition<GameDetails> MarkIgnored(DateTime now) =>
        Builders<GameDetails>.Update.Set(game => game.IgnoreSteamMatch, true)
            .Set(game => game.SteamMatchIgnoredAt, now);

    internal async Task<SteamMatchReviewResult> Scan(string operationId, CancellationToken token, string[]? selected = null)
    {
        // A restored title has an explicit false value and stays available for human review.
        var candidates = await Candidates(await merges.Read(token), token) & Games.Eq(game => game.IgnoreSteamMatch, null);
        if (selected != null) candidates &= Games.In(game => game.Id, selected.Select(ObjectId.Parse));
        var failedIds = new List<string>();
        var games = await _games.Find(candidates & Games.Nin(game => game.Name, [null, ""]))
            .SortBy(game => game.Name).ThenBy(game => game.Id)
            .Project<GameDetails>(Builders<GameDetails>.Projection.Include(game => game.Name)).ToListAsync(token);
        var checkedCount = 0;
        var ignored = 0;
        var matches = 0;
        var failed = 0;
        foreach (var game in games)
        {
            if (string.IsNullOrWhiteSpace(game.Name)) continue;
            checkedCount++;
            progress.SetProgress(operationId, 99 * (checkedCount - 1) / games.Count, "Checking Steam matches",
                $"Checking {game.Name} ({checkedCount} of {games.Count}).");
            bool hasResults;
            try { hasResults = await steam.HasTitleResults(game.Name.Trim(), operationId, token); }
            catch (Exception error) when (LookupFailed(error, token))
            {
                failedIds.Add(game.Id.ToString());
                failed++;
                continue;
            }
            if (hasResults)
            {
                matches++;
                continue;
            }

            var filter = candidates & Games.Eq(item => item.Id, game.Id) & Games.Eq(item => item.Name, game.Name);
            var result = await _games.UpdateOneAsync(filter, MarkIgnored(clock.GetUtcNow().UtcDateTime), cancellationToken: token);
            if (result.ModifiedCount > 0) ignored++;
        }

        return new SteamMatchReviewResult(checkedCount, ignored, matches, failed, failed > 0 ? [.. failedIds] : null);
    }

    internal static bool LookupFailed(Exception error, CancellationToken token) =>
        !token.IsCancellationRequested && error is HttpRequestException or JsonException or OperationCanceledException;
}

internal sealed record SteamMatchReviewResult(int Checked, int Ignored, int Matches, int Failed, string[]? FailedGameIds = null);
