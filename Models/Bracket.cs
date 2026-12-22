using MongoDB.Bson;

namespace NerdHub.Models;

public sealed class Bracket
{
    public string Id { get; set; } = ObjectId.GenerateNewId().ToString();
    public string Name { get; set; } = "";
    public int Size { get; set; }
    public string[] Rounds { get; set; } = [];
    // Templates have no entrants. Each master owns a snapshot of its layout.
    public string[] Teams { get; set; } = [];
    public string? GuildId { get; set; }
    public int Revision { get; set; }
    public string?[] Winners { get; set; } = [];
}

public sealed class BracketPicks
{
    public required string Id { get; set; }
    public int Revision { get; set; }
    public required string?[] Winners { get; set; }
}

public sealed record CreateBracket(string Name, int Size, string[] Rounds, string[] Teams, string? GuildId);
public sealed record ChooseWinner(int Match, string? Winner, int Revision, bool Confirm = false);
public sealed record BracketMatch(int Number, int Round, int Position, string? First, string? Second,
    int? FirstFrom, int? SecondFrom, string? Winner);
