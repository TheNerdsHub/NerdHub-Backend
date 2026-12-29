namespace NerdHub.Models;

// One document per website or guild. Changing the pick and advancing the cycle
// must be a single write, including when today's quote is removed.
public sealed record DailyRotation(string Id, DateTime Day, string Current, long Revision)
{
    public string[] Served { get; init; } = [];
}
