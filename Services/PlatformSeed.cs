using NerdHub.Models;

namespace NerdHub.Services;

/// <summary>One-time migration data. Never consulted when resolving names or reading a saved configuration.</summary>
internal static class PlatformSeed
{
    internal static PlatformEntry[] Create()
    {
        const string pc = "First-Party PC";
        const string console = "First-Party Console";
        const string third = "Third-Party PC";

        PlatformEntry Store(string id, string name, int order, string group, string[] domains, string[] aliases) =>
            new(id, name)
            {
                Source = true, Store = true, Order = order, Group = group, Aliases = aliases, Domains = domains,
                PriceLookup = group == pc, PriceOffers = group != console
            };
        PlatformEntry Console(string id, string name, int order, string[] aliases, string[] suffixes) =>
            new(id, name) { Platform = true, Source = true, Order = order, Aliases = aliases, MergeSuffixes = suffixes };

        return
        [
            Store("steam", "Steam", 0, pc, ["steampowered.com"], ["Steam Store"]) with { ShowOnProfile = true },
            Store("epic", "Epic Games Store", 1, pc, ["epicgames.com"], ["Epic", "Epic Games", "Epic Game Store", "EGS"])
                with { ShowOnProfile = true, ProfileLabel = "Epic Games", Hint = "Epic display name" },
            Store("gog", "GOG", 2, pc, ["gog.com"], ["GOG.com", "Good Old Games"]) with { ShowOnProfile = true },
            Store("microsoft", "Microsoft Store", 3, pc, ["microsoft.com"], ["Windows Store", "Microsoft"]) with
            {
                Rules = [new("store", "Xbox", "windows"), new("store", "Xbox Store", "windows")]
            },
            Store("itch", "itch.io", 4, pc, ["itch.io"], ["itch"]),
            Store("ea", "EA app", 5, pc, [], []),
            Store("ubisoft", "Ubisoft Connect", 6, pc, [], []),
            new("battlenet", "Battle.net")
            {
                Source = true, ShowOnProfile = true, Hint = "BattleTag including the # suffix", Order = 7
            },
            new("windows", "Windows")
            {
                Platform = true, System = true, CardLabel = "PC", Order = 10,
                Aliases = ["PC", "PC (Windows)", "PC (Microsoft Windows)", "Windows PC"],
                PricePlatforms = ["Windows", "PC"], MergeSuffixes = ["Windows PC", "Windows", "PC"]
            },
            new("mac", "Mac")
            {
                Platform = true, System = true, Order = 11, Aliases = ["macOS"],
                PricePlatforms = ["Mac", "macOS"], MergeSuffixes = ["macOS"]
            },
            new("linux", "Linux")
            {
                Platform = true, System = true, Order = 12, PricePlatforms = ["Linux"], MergeSuffixes = ["Linux"]
            },
            Store("playstation", "PlayStation", 100, console, ["store.playstation.com"],
                ["PS", "PSN", "PS Store", "PlayStation Store", "PlayStation Network"]) with
            {
                Platform = true, ShowOnProfile = true,
                Rules = new[] { "PlayStation 3", "PlayStation 4", "PlayStation 5", "PS3", "PS4", "PS5" }
                    .Select(alias => new PlatformRule("store", alias)).ToArray()
            },
            Store("xbox", "Xbox", 101, console, ["xbox.com"], ["Xbox Store"]) with
            {
                Platform = true, ShowOnProfile = true,
                Rules = new[] { "xbox", "xbox-one", "xbox-360", "xbox-series" }
                    .SelectMany(id => new[] { "Microsoft", "Microsoft Store", "Windows Store" }
                        .Select(alias => new PlatformRule("store", alias, id))).ToArray()
            },
            Store("nintendo", "Nintendo", 102, console, ["nintendo.com"], []) with
            {
                ShowOnProfile = true, Hint = "Friend code or handle",
                Rules = [new("store", "Nintendo Switch"), new("store", "Nintendo Switch 2")]
            },
            Store("meta", "Meta Quest", 103, console, [], ["Oculus"]) with
            {
                Platform = true, ShowOnProfile = true, ProfileLabel = "Meta", Hint = "Meta Horizon username"
            },
            Console("ps3", "PlayStation 3", 110, ["PS3", "Sony PlayStation 3"], ["PlayStation 3", "PS3"]) with { Group = "PlayStation" },
            Console("ps4", "PlayStation 4", 111, ["PS4", "Sony PlayStation 4"], ["PlayStation 4", "PS4"]) with { Group = "PlayStation" },
            Console("ps5", "PlayStation 5", 112, ["PS5", "Sony PlayStation 5"], ["PlayStation 5", "PS5"]) with { Group = "PlayStation" },
            Console("switch", "Nintendo Switch", 113, ["Switch"], ["Nintendo Switch"]),
            Console("switch-2", "Nintendo Switch 2", 114, [], ["Nintendo Switch 2"]),
            Console("xbox-one", "Xbox One", 115, ["Microsoft Xbox One"], ["Xbox One"]),
            Console("xbox-360", "Xbox 360", 116, ["Microsoft Xbox 360"], ["Xbox 360"]),
            Console("xbox-series", "Xbox Series X/S", 117, ["Xbox Series X", "Xbox Series S", "Xbox Series X|S", "Microsoft Xbox Series"],
                ["Xbox Series X S", "Xbox Series X", "Xbox Series S"]),
            Store("humble", "Humble Bundle", 200, third, ["humblebundle.com"], ["Humble", "Humble Store"]),
            Store("gmg", "Green Man Gaming", 201, third, ["greenmangaming.com"], ["GMG"]),
            new("retailers", "Other retailers") { OtherRetailers = true, Group = third, Order = 202, Hidden = true },
            Store("googleplay", "Google Play", 300, "Mobile", [], ["Google Play Store"]) with { PriceOffers = false },
            Store("appstore", "App Store", 301, "Mobile", [], ["Apple App Store", "iOS App Store"]) with { PriceOffers = false },
            new("discord", "Discord") { Order = 400, ShowOnProfile = true },
            new("plex", "Plex") { Order = 401, ShowOnProfile = true }
        ];
    }
}
