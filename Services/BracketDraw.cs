using System.Numerics;
using NerdHub.Models;

namespace NerdHub.Services;

public static class BracketDraw
{
    public static int RoundCount(int size) => BitOperations.Log2((uint)(size - 1)) + 1;

    // Number only playable matches. A bye sends an entrant directly to round two.
    public static List<BracketMatch> Matches(Bracket bracket, string?[] winners)
    {
        var matches = new List<BracketMatch>();
        if (bracket.Teams.Length == 0) return matches;

        var entrants = new Queue<string>(bracket.Teams);
        var slots = 1 << (bracket.Rounds.Length - 1);
        var playIns = bracket.Size - slots;
        var feeds = new Queue<(string? Team, int? From)>();
        for (var position = 0; position < slots; position++)
        {
            var first = entrants.Dequeue();
            // Distribute the opening games evenly across the draw.
            if (position * playIns / slots == (position + 1) * playIns / slots)
                feeds.Enqueue((first, null));
            else
                AddMatch(0, position, (first, null), (entrants.Dequeue(), null));
        }

        for (var round = 1; round < bracket.Rounds.Length; round++)
        {
            slots /= 2;
            for (var position = 0; position < slots; position++)
                AddMatch(round, position, feeds.Dequeue(), feeds.Dequeue());
        }
        return matches;

        void AddMatch(int round, int position, (string? Team, int? From) first, (string? Team, int? From) second)
        {
            var winner = winners[matches.Count];
            var number = matches.Count + 1;
            matches.Add(new(number, round, position, first.Team, second.Team, first.From, second.From, winner));
            feeds.Enqueue((winner, number));
        }
    }

    public static BracketStanding[] Score(Bracket bracket, IEnumerable<BracketPicks> sheets, string mine)
    {
        var entries = sheets.Where(sheet => sheet.Winners.Any(pick => pick != null))
            .Select(sheet => new BracketStanding(0, sheet.DisplayName ?? "Player",
                sheet.Winners.Zip(bracket.Winners).Count(pair => pair.First != null && pair.First == pair.Second),
                sheet.Winners.Count(pick => pick != null), sheet.Id == mine))
            .OrderByDescending(row => row.Points).ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        for (var i = 0; i < entries.Length; i++)
        {
            var rank = i > 0 && entries[i - 1].Points == entries[i].Points ? entries[i - 1].Rank : i + 1;
            entries[i] = entries[i] with { Rank = rank };
        }
        return entries;
    }

    public static bool TryChoose(Bracket bracket, string?[] winners, ChooseWinner choice, bool prediction,
        out string?[] updated, out int cleared)
    {
        var matches = Matches(bracket, winners);
        updated = (string?[])winners.Clone();
        cleared = 0;
        if (choice.Match < 1 || choice.Match > matches.Count) return false;
        var match = matches[choice.Match - 1];
        if (match.First is null || match.Second is null ||
            choice.Winner != null && choice.Winner != match.First && choice.Winner != match.Second)
            return false;
        if (choice.Winner == match.Winner) return true;

        updated[choice.Match - 1] = choice.Winner;
        // A corrected result changes the matchup even if the other side won.
        // A prediction for the unaffected side can still stand.
        var changed = match;
        foreach (var next in matches.Skip(choice.Match))
        {
            if (next.FirstFrom != changed.Number && next.SecondFrom != changed.Number) continue;
            if (next.Winner is null || prediction && next.Winner != changed.Winner) break;
            updated[next.Number - 1] = null;
            cleared++;
            changed = next;
        }
        return true;
    }
}
