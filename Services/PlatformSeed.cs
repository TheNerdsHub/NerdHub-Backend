using NerdHub.Models;

namespace NerdHub.Services;

/// <summary>Install and one-time upgrade defaults. Live lookups always use the saved registry.</summary>
internal static class PlatformSeed
{
    private static PlatformEntry Riot() => new("riot", "Riot")
    {
        ShowOnProfile = true, Hint = "Riot ID (Name#Tag)", Order = 8
    };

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

        return WithAvailability(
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
            Store("ubisoft", "Ubisoft Connect", 6, pc, [], []) with { ShowOnProfile = true },
            new("battlenet", "Battle.net")
            {
                Source = true, ShowOnProfile = true, Hint = "BattleTag including the # suffix", Order = 7
            },
            Riot(),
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
        ]);
    }

    // Apply each set of defaults once to both the active registry and its undo snapshot.
    internal static PlatformDocument? Upgrade(PlatformDocument saved, bool hasUbisoftHandles = false)
    {
        if (saved.AvailabilityConfigured && saved.ProfileFieldsConfigured) return null;

        // A service added, removed or enabled by an admin in either revision is already configured.
        var history = saved.Entries.Concat(saved.Previous ?? []);
        var addRiot = !history.Any(e => e.Id == "riot" || PlatformMap.Key(e.ProfileLabel ?? e.Name) is "riot" or "riotgames");
        var enableUbisoft = !hasUbisoftHandles && !history.Any(e => e.ShowOnProfile &&
            (e.Id == "ubisoft" || PlatformMap.Key(e.ProfileLabel ?? e.Name) == "ubisoftconnect"));

        PlatformEntry[] Configure(PlatformEntry[] entries)
        {
            if (!saved.AvailabilityConfigured) entries = WithAvailability(entries);
            if (saved.ProfileFieldsConfigured || !entries.Any(e => e.HasRole("profile"))) return entries;

            if (enableUbisoft)
                entries = entries.Select(e => e is { Id: "ubisoft", Store: true, Retired: false }
                    ? e with { ShowOnProfile = true } : e).ToArray();
            if (addRiot && entries.Length < 1000) entries = [.. entries, Riot()];
            return entries;
        }
        var entries = Configure(saved.Entries);
        var previous = saved.Previous == null ? null : Configure(saved.Previous);
        if (entries.SequenceEqual(saved.Entries) && (previous == null || previous.SequenceEqual(saved.Previous!)))
            return null;
        return saved with
        {
            Revision = checked(saved.Revision + 1), Entries = entries, Previous = previous,
            AvailabilityConfigured = true, ProfileFieldsConfigured = true
        };
    }

    private static PlatformEntry[] WithAvailability(PlatformEntry[] entries)
    {
        if (entries.Length == 0) return entries;
        var map = new PlatformMap(entries);
        string[] xboxMarkets = ["Xbox Marketplace", "Xbox Live Marketplace"];
        PlatformEntry Configure(PlatformEntry entry)
        {
            if (entry.Retired || entry.Icon != null || entry.AvailabilityGroup != null) return entry;
            var (group, icon) = entry.Id switch
            {
                "windows" or "steam" or "epic" or "gog" or "microsoft" or "itch" or "ea" or "ubisoft" or
                    "battlenet" or "humble" or "gmg" => ("PC", "pc"),
                "mac" => ("Mac", "mac"),
                "linux" => ("Linux", "linux"),
                "playstation" or "ps3" or "ps4" or "ps5" => ("PlayStation", "playstation"),
                "xbox" or "xbox-one" or "xbox-360" or "xbox-series" => ("Xbox", "xbox"),
                "nintendo" or "switch" or "switch-2" => ("Nintendo", "nintendo"),
                "meta" => ("Meta Quest", "vr"),
                "googleplay" => ("Android", "android"),
                "appstore" => ("iOS", "ios"),
                _ => (null, null)
            };
            if (group == null) return entry;
            // An existing custom card label can continue to identify a separate platform.
            if (entry.CardLabel == null || entry.CardLabel == group)
                entry = entry with { AvailabilityGroup = group, Icon = icon };
            if (!entry.Store) return entry;

            // Provider-specific spellings should never turn a store alias into a new copy source.
            (string[] Aliases, string[] Hosts) extra = entry.Id switch
            {
                "googleplay" => (["Android"], ["play.google.com"]),
                "appstore" => (["Apple", "iTunes"], ["apps.apple.com", "itunes.apple.com"]),
                "nintendo" => (["Nintendo eShop"], []),
                "xbox" => (["XBLA", .. xboxMarkets], []),
                // Extend an existing Windows-specific Xbox mapping only when it is still enabled.
                "microsoft" when map.ById("xbox") is { Store: true, Retired: false } &&
                    map.ById("windows") is { Platform: true, Retired: false } windows &&
                    map.Resolve("Xbox", "store", windows.Name)?.Id == entry.Id => (xboxMarkets, []),
                "playstation" => (["PlayStation Store US", "PlayStation Store (US)"], []),
                "meta" => (["Oculus Store", "Meta Quest Store"], ["www.meta.com", "oculus.com"]),
                "ubisoft" => (["Ubisoft Store"], ["store.ubisoft.com"]),
                "ea" => ([], ["www.ea.com"]),
                _ => ([], [])
            };
            var rules = extra.Aliases.Where(name => map.Resolve(name, "store") == null && !map.NeedsPlatform("store", name, null))
                .Take(250 - entry.Rules.Length)
                .Select(name => new PlatformRule("store", name, entry.Id == "microsoft" ? "windows" : null)).ToArray();
            var domains = extra.Hosts.Where(name => map.ByHost(name) == null).Take(50 - entry.Domains.Length).ToArray();
            if (rules.Length > 0) entry = entry with { Rules = [.. entry.Rules, .. rules] };
            if (domains.Length > 0) entry = entry with { Domains = [.. entry.Domains, .. domains] };
            return entry;
        }

        var configured = entries.Select(Configure).ToList();
        void AddMobile(string store, string id, string name, int order)
        {
            if (configured.Count >= 1000 || map.ById(store) is not { Store: true, Retired: false } ||
                map.ById(id) != null || map.Resolve(name, "platform") != null) return;
            configured.Add(new(id, name) { Platform = true, Order = order, AvailabilityGroup = name, Icon = id });
        }
        AddMobile("googleplay", "android", "Android", 310);
        AddMobile("appstore", "ios", "iOS", 311);
        return [.. configured];
    }
}
