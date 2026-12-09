using System.Text.Json.Serialization;

namespace NerdHub.Models.Steam;

/// <summary>
/// Wire format of IPlayerService/GetOwnedGames. Without <c>include_appinfo=1</c> this
/// returns only an app id and playtime counters — which is why these fields have no
/// business living on <see cref="GameDetails"/>.
/// </summary>
public sealed class SteamOwnedGamesResponse
{
    [JsonPropertyName("response")] public SteamOwnedGamesPayload? Response { get; set; }
}

public sealed class SteamOwnedGamesPayload
{
    [JsonPropertyName("game_count")] public int? GameCount { get; set; }
    [JsonPropertyName("games")] public List<SteamOwnedGame> Games { get; set; } = [];
}

public sealed class SteamOwnedGame
{
    [JsonPropertyName("appid")] public int? AppId { get; set; }
    [JsonPropertyName("playtime_forever")] public int? PlaytimeForever { get; set; }
    [JsonPropertyName("playtime_windows_forever")] public int? PlaytimeWindowsForever { get; set; }
    [JsonPropertyName("playtime_mac_forever")] public int? PlaytimeMacForever { get; set; }
    [JsonPropertyName("playtime_linux_forever")] public int? PlaytimeLinuxForever { get; set; }
    [JsonPropertyName("playtime_deck_forever")] public int? PlaytimeDeckForever { get; set; }
    [JsonPropertyName("rtime_last_played")] public long? RtimeLastPlayed { get; set; }
    [JsonPropertyName("playtime_disconnected")] public int? PlaytimeDisconnected { get; set; }

    public UserPlaytimeData ToPlaytimeData() => new()
    {
        PlaytimeForever = PlaytimeForever ?? 0,
        PlaytimeWindowsForever = PlaytimeWindowsForever ?? 0,
        PlaytimeMacForever = PlaytimeMacForever ?? 0,
        PlaytimeLinuxForever = PlaytimeLinuxForever ?? 0,
        PlaytimeDeckForever = PlaytimeDeckForever ?? 0,
        RtimeLastPlayed = RtimeLastPlayed ?? 0,
        PlaytimeDisconnected = PlaytimeDisconnected ?? 0
    };
}
