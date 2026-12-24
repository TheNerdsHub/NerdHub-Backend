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
    public bool DiscordEnabled { get; set; }
    public string? GuildId { get; set; }
    public DateTime? PickDeadline { get; set; }
    public BracketCorrection[] Corrections { get; set; } = [];
    public int Revision { get; set; }
    public string?[] Winners { get; set; } = [];
}

public sealed class BracketPicks
{
    public required string Id { get; set; }
    public int Revision { get; set; }
    public required string?[] Winners { get; set; }
    public string? DisplayName { get; set; }
}

public sealed record CreateBracket(string Name, int Size, string[] Rounds, string[] Teams, string? GuildId,
    DateTimeOffset? PickDeadline = null, bool DiscordEnabled = false);
public sealed record ClearedMatch(int Match, string Winner);
public sealed record BracketCorrection(int Revision, int Match, string Previous, string? Winner,
    DateTime At, ClearedMatch[] Cleared);
public sealed record BracketStanding(int Rank, string Name, int Points, int Picked, bool Mine);
public sealed record ChooseWinner(int Match, string? Winner, int Revision, bool Confirm = false);
public sealed record BracketMatch(int Number, int Round, int Position, string? First, string? Second,
    int? FirstFrom, int? SecondFrom, string? Winner);
