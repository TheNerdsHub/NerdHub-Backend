using NerdHub.Models;

namespace NerdHub.Services;

/// <summary>Immutable lookup tables for one configuration revision. Raw import identifiers never pass through this map.</summary>
public sealed class PlatformMap
{
    private static readonly string[] Roles = ["source", "platform", "store", "system"];
    private readonly Dictionary<(string Role, string Key, string? Platform), PlatformEntry> _aliases = [];
    private readonly HashSet<(string Role, string Key)> _needsPlatform = [];
    private readonly Dictionary<string, PlatformEntry> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PlatformEntry> _domains = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PlatformEntry> _pricePlatforms = new(StringComparer.OrdinalIgnoreCase);

    internal long Revision { get; }
    internal PlatformEntry[] Entries { get; }
    internal IEnumerable<((string Role, string Key, string? Platform) Alias, string Id)> Aliases =>
        _aliases.Select(item => (item.Key, item.Value.Id));
    internal PlatformEntry? Retailers { get; }
    internal string[] MergeSuffixes { get; }

    internal PlatformMap(PlatformEntry[] entries, long revision = 0)
    {
        Revision = revision;
        if (entries.Length > 1000) throw new ArgumentException("Add up to 1,000 platform entries.");
        var groupIcons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (entry is null || entry.Id is not { Length: >= 1 and <= 48 } || !char.IsAsciiLetterLower(entry.Id[0])
                || entry.Id.Any(c => !(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'))
                || entry.Id == "constructor" || !_byId.TryAdd(entry.Id, entry))
                throw new ArgumentException("Use a unique lowercase ID beginning with a letter. Only letters, numbers and hyphens are allowed.");
            CheckLabel(entry.Name, 80);
            foreach (var label in new[] { entry.CardLabel, entry.SystemLabel, entry.StoreLabel, entry.ProfileLabel,
                entry.Group, entry.AvailabilityGroup })
                if (label != null) CheckLabel(label, 80);
            if (entry.Icon is not (null or "pc" or "windows" or "mac" or "linux" or "playstation" or "xbox" or
                "nintendo" or "android" or "ios" or "vr" or "mobile" or "handheld" or "console" or "browser" or
                "cloud" or "arcade" or "gamepad"))
                throw new ArgumentException($"Choose a supported platform icon for {entry.Name}.");
            if (!entry.Retired && entry.Icon != null && entry.AvailabilityLabel is { } family &&
                !groupIcons.TryAdd(family, entry.Icon) && groupIcons[family] != entry.Icon)
                throw new ArgumentException($"Choose one icon for the {family} availability group.");
            if (entry.Hint != null) CheckLabel(entry.Hint, 160);
            if ((entry.Store || entry.OtherRetailers) && string.IsNullOrWhiteSpace(entry.Group))
                throw new ArgumentException($"Choose a storefront group for {entry.Name}.");
            if (entry.OtherRetailers)
            {
                if (Retailers != null) throw new ArgumentException("Choose only one group for unlisted retailers.");
                Retailers = entry;
            }
            if (entry.Aliases is not { Length: <= 250 } || entry.Rules is not { Length: <= 250 }
                || entry.Domains is not { Length: <= 50 } || entry.MergeSuffixes is not { Length: <= 100 }
                || entry.PricePlatforms is not { Length: <= 100 })
                throw new ArgumentException($"Check the alias and provider lists for {entry.Name}.");
            foreach (var alias in entry.Aliases) CheckLabel(alias, 250);
            foreach (var suffix in entry.MergeSuffixes) CheckLabel(suffix, 80);
            foreach (var value in entry.PricePlatforms)
            {
                CheckLabel(value, 80);
                if (!entry.Retired && !_pricePlatforms.TryAdd(Key(value), entry))
                    throw new ArgumentException($"Duplicate price platform “{value}”.");
            }
            foreach (var domain in entry.Domains)
            {
                if (!entry.Store || string.IsNullOrWhiteSpace(domain) || domain.Length > 253 || !domain.Contains('.')
                    || domain.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-'))
                    || Uri.CheckHostName(domain) != UriHostNameType.Dns || !_domains.TryAdd(domain, entry))
                    throw new ArgumentException($"Use a unique storefront host such as shop.example.com for {entry.Name}.");
            }
        }

        Entries = entries.OrderBy(e => e.Order).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        MergeSuffixes = Entries.Where(e => !e.Retired).SelectMany(e => e.MergeSuffixes)
            .Select(GameMergeSuggestions.Normalize).Where(value => value.Length > 0)
            .Distinct().OrderByDescending(value => value.Length).ToArray();
        foreach (var entry in Entries)
        {
            foreach (var role in Roles.Where(entry.HasRole))
            {
                foreach (var alias in entry.Aliases.Prepend(entry.Name))
                    Add(role, alias, null, entry);
                if (role == "store" && entry.StoreLabel != null) Add(role, entry.StoreLabel, null, entry);
                if (role == "system" && entry.SystemLabel != null) Add(role, entry.SystemLabel, null, entry);
            }
            foreach (var rule in entry.Rules)
            {
                if (rule == null || !Roles.Contains(rule.Role) || !entry.HasRole(rule.Role) ||
                    rule.PlatformId != null && (rule.Role is not ("source" or "store")
                        || ById(rule.PlatformId)?.Platform != true))
                    throw new ArgumentException($"Check the role and platform for each mapping on {entry.Name}.");
                CheckLabel(rule.Alias, 250);
                Add(rule.Role, rule.Alias, rule.PlatformId, entry);
            }
        }
        foreach (var ((role, key, platform), entry) in _aliases)
            if (platform != null && _aliases.GetValueOrDefault((role, key, null))?.Id != entry.Id)
                _needsPlatform.Add((role, key));
    }

    private static void CheckLabel(string? value, int length)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > length || value.Trim() != value
            || value.Any(char.IsControl) || Key(value).Length == 0)
            throw new ArgumentException($"Use a nonblank label up to {length} characters without surrounding spaces.");
    }

    private void Add(string role, string value, string? platform, PlatformEntry entry)
    {
        var key = (role, Key(value), platform);
        if (_aliases.TryGetValue(key, out var other) && other.Id != entry.Id)
            throw new ArgumentException($"“{value}” already maps to {other.Name} as a {role}. Remove the other mapping first.");
        _aliases[key] = entry;
    }

    internal static string Key(string? value) => string.Concat((value ?? "")
        .Where(c => !char.IsWhiteSpace(c) && c is not ('.' or '-' or '_'))).ToLowerInvariant();

    internal PlatformEntry? ById(string? id) => id == null ? null : _byId.GetValueOrDefault(id);

    internal bool RemovesEntryOrStore(PlatformEntry previous) =>
        ById(previous.Id) is not { } next || previous.Store && !next.Store;

    internal bool NeedsPlatform(string role, string label, string? platform) =>
        _needsPlatform.Contains((role, Key(label))) && Resolve(platform, "platform") == null;

    internal PlatformEntry? Resolve(string? value, string role = "copy", string? platform = null)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var key = Key(value);
        var scope = platform is null ? null : Resolve(platform, "platform")?.Id;
        PlatformEntry? Match(string kind) =>
            (scope is null ? null : _aliases.GetValueOrDefault((kind, key, scope)))
            ?? _aliases.GetValueOrDefault((kind, key, null));
        // A retailer can sell copies for more than one generation. The source or platform
        // identifies the copy; its storefront group is never a cross-play declaration.
        return role == "copy" ? Match("source") ?? Match("platform") ?? Match("store") : Match(role);
    }

    // Keep unreviewed spellings separate, using only the legacy exact, case-insensitive comparison.
    internal string Id(string? name, string? platform = null) => Resolve(name, "copy", platform) is { } entry
        ? "id:" + entry.Id : string.IsNullOrWhiteSpace(name) ? "" : "raw:" + name.Trim();

    internal string StoreKey(string? value, string? id = null)
    {
        var store = ById(id) ?? Resolve(value, "store");
        return store != null ? "id:" + store.Id : Id(value);
    }

    internal string StoreName(string? value, string? id = null)
    {
        var store = ById(id) ?? Resolve(value, "store");
        return store?.StoreLabel ?? store?.Name ?? value?.Trim() ?? "";
    }

    internal string FromId(string key) => key.StartsWith("id:", StringComparison.Ordinal)
        ? ById(key[3..])?.Name ?? key[3..] : key.StartsWith("raw:", StringComparison.Ordinal) ? key[4..] : key;

    internal string Label(string? name, string? platform = null) =>
        Resolve(name, "copy", platform)?.Name ?? name?.Trim() ?? "";

    internal string[]? Distinct(string[]? names) => names?.DistinctBy(name => Id(name), StringComparer.OrdinalIgnoreCase)
        .Select(name => Label(name)).ToArray();

    internal bool AllowsPrice(string? value) => _pricePlatforms.ContainsKey(Key(value));
    internal PlatformEntry? PricePlatform(string? value) => _pricePlatforms.GetValueOrDefault(Key(value));

    internal PlatformEntry? ByHost(string? host)
    {
        while (!string.IsNullOrWhiteSpace(host))
        {
            if (_domains.TryGetValue(host, out var entry)) return entry;
            var index = host.IndexOf('.');
            if (index < 0) break;
            host = host[(index + 1)..];
        }
        return null;
    }
}
