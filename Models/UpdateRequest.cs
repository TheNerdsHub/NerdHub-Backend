namespace NerdHub.Models;

public sealed class UpdateRequest
{
    public string Kind { get; set; } = "";
    public string[] SteamIds { get; set; } = [];
    public int[] AppIds { get; set; } = [];
    public bool OverrideExisting { get; set; }
    public int BatchSize { get; set; } = 400;
}
