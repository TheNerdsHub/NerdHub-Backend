using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json.Serialization;
using MongoDB.Bson;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class GameDetailsEdit : VersionedEdit
{
    private const int MaxStoreLinks = 40;

    public List<string?>? SearchAliases { get; set; }
    public List<string>? RemoveNamedOwners { get; set; }
    [StringLength(200)] public string? Name { get; set; }
    [StringLength(80)] public string? PlatformName { get; set; }
    [StringLength(4000)] public string? ShortDescription { get; set; }
    [StringLength(12000)] public string? Notes { get; set; }
    public List<OwnerLink>? OwnerLinks { get; set; }
    [StringLength(24)] public string? ExpectedRootId { get; set; }
    [StringLength(80)] public string? LibrarySource { get; set; }
    [StringLength(50000)] public string? DetailedDescription { get; set; }
    [StringLength(50000)] public string? AboutTheGame { get; set; }
    [StringLength(12000)] public string? SupportedLanguages { get; set; }
    [StringLength(32)] public string? ControllerSupport { get; set; }
    [StringLength(2048)] public string? Website { get; set; }
    public string[]? Developers { get; set; }
    public string[]? Publishers { get; set; }
    public string[]? Genres { get; set; }
    public string[]? Categories { get; set; }
    public string[]? Systems { get; set; }
    public ReleaseDate? ReleaseDate { get; set; }
    public Requirements? PcRequirements { get; set; }
    public Requirements? MacRequirements { get; set; }
    public Requirements? LinuxRequirements { get; set; }
    public StoreLinkEdit[]? Storefronts { get; set; }
    public string[]? ExcludedStoreIds { get; set; }
    public ImageEdit? Header { get; set; }
    public ImageEdit? Portrait { get; set; }
    public string[]? RestoreFields { get; set; }

    internal bool HasRetiredLinks(PlatformMap map) => Storefronts is { Length: > 0 and <= MaxStoreLinks } &&
        Storefronts.Any(row => row?.Name is { Length: > 0 and <= 80 } name && map.Resolve(name, "store")?.Retired == true);

    internal bool HasNonIsoDate => ReleaseDate?.Date?.Trim() is { Length: > 0 } value &&
        !DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    internal void Metadata(BsonDocument fields, List<string> manual, PlatformMap map, GameDetails? saved = null)
    {
        void Set(string field, BsonValue? value)
        {
            manual.Add(field);
            fields[field] = value == null ? new BsonString("$$REMOVE") : LibraryGame.Literal(value);
        }
        void Text(string field, string? value, bool single = false)
        {
            if (value == null) return;
            if (single && value.Any(char.IsControl))
                throw new InvalidDataException("Use a single line without control characters.");
            Set(field, string.IsNullOrWhiteSpace(value) ? null : new BsonString(value.Trim()));
        }
        if (Name?.Trim() == "") throw new InvalidDataException("Enter a game title.");
        Text("name", Name, true);
        Text("platformName", PlatformName, true);
        Text("librarySource", LibrarySource, true);
        Text("shortDescription", ShortDescription);
        Text("detailedDescription", DetailedDescription);
        Text("aboutTheGame", AboutTheGame);
        Text("supportedLanguages", SupportedLanguages);
        if (ControllerSupport?.Trim() is not (null or "" or "full" or "partial"))
            throw new InvalidDataException("Choose full, partial or no controller support.");
        Text("controllerSupport", ControllerSupport, true);
        if (!string.IsNullOrWhiteSpace(Website) && !SafeLink(Website.Trim()))
            throw new InvalidDataException("Enter a full HTTPS website address without credentials.");
        Text("website", Website, true);
        if (Notes != null)
            fields["notes"] = string.IsNullOrWhiteSpace(Notes) ? new BsonString("$$REMOVE") : LibraryGame.Literal(Notes.Trim());

        void Names(string field, string[]? names, bool tags = false)
        {
            if (names == null) return;
            if (names.Length > 64 || names.Any(value => string.IsNullOrWhiteSpace(value)
                || value.Length > 160 || value.Any(char.IsControl)))
                throw new InvalidDataException("Use up to 64 nonblank names of up to 160 characters each, one per line.");
            var distinct = names.Select(value => value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase);
            Set(field, tags ? new BsonArray(distinct.Select(name => new BsonDocument("description", name)))
                : new BsonArray(distinct));
        }
        Names("developers", Developers);
        Names("publishers", Publishers);
        Names("genres", Genres, true);
        Names("categories", Categories, true);
        if (Systems != null)
        {
            if (Systems.Length > map.Entries.Length ||
                Systems.Any(id => map.ById(id) is not { System: true }))
                throw new InvalidDataException("Choose configured supported systems.");
            var values = new BsonDocument();
            foreach (var system in Systems.Distinct()) values[system] = true;
            Set("platforms", values);
        }
        if (ReleaseDate != null)
        {
            var value = ReleaseDate.Date?.Trim();
            if (HasNonIsoDate)
            {
                // Steam can supply a localized date or a release window. Keep its
                // original text only when the administrator toggles Coming Soon.
                if (saved?.ReleaseDate is not { Date: { } original } previous ||
                    original.Trim() != value || previous.ComingSoon == ReleaseDate.ComingSoon)
                    throw new InvalidDataException("Use a valid release date in YYYY-MM-DD format.");
                value = original;
            }
            ReleaseDate.Date = string.IsNullOrEmpty(value) ? null : value;
            Set("releaseDate", ReleaseDate.Date == null && !ReleaseDate.ComingSoon ? null : ReleaseDate.ToBsonDocument());
        }

        void RequirementsFor(string field, Requirements? requirements)
        {
            if (requirements == null) return;
            if (requirements.Minimum?.Length > 12000 || requirements.Recommended?.Length > 12000)
                throw new InvalidDataException("Use up to 12,000 characters for each requirement.");
            requirements.Minimum = requirements.Minimum?.Trim();
            requirements.Recommended = requirements.Recommended?.Trim();
            Set(field, string.IsNullOrEmpty(requirements.Minimum) && string.IsNullOrEmpty(requirements.Recommended)
                ? null : requirements.ToBsonDocument());
        }
        RequirementsFor("pcRequirements", PcRequirements);
        RequirementsFor("macRequirements", MacRequirements);
        RequirementsFor("linuxRequirements", LinuxRequirements);
        if (ExcludedStoreIds != null && Storefronts == null)
            throw new InvalidDataException("Save excluded stores together with the manual store links.");
        if (Storefronts != null)
        {
            if (Storefronts.Length > MaxStoreLinks) throw new InvalidDataException($"Enter up to {MaxStoreLinks} store links.");
            var seen = new HashSet<string>();
            var links = new BsonArray();
            foreach (var link in Storefronts)
            {
                var name = link?.Name?.Trim();
                var url = link?.Url?.Trim();
                if (name is not { Length: > 0 and <= 80 } || map.Resolve(name, "store") is not { } store)
                    throw new InvalidDataException("Choose a configured store or resolve its label in Platforms & Stores.");
                if (!seen.Add(store.Id)) throw new InvalidDataException("Add each store only once.");
                if (url is not { Length: > 0 and <= 2048 } || !SafeLink(url))
                    throw new InvalidDataException("Enter a full HTTPS product link without credentials for each store.");
                if (store.Retired)
                {
                    // Editing a different seller resubmits every manual link.
                    // Retired links can be retained as saved, never added or changed.
                    var existing = saved?.ManualFields?.Contains("storefronts") == true
                        ? saved.Storefronts?.FirstOrDefault(row => row.Source != "IGDB" && row.Url == url &&
                            (row.StoreId ?? map.Resolve(row.Name, "store")?.Id) == store.Id)
                        : null;
                    if (existing == null) throw new InvalidDataException("Restore the retired store before adding or changing its link.");
                    links.Add(existing.ToBsonDocument());
                }
                else
                {
                    var row = Storefront.Create(map, name, null, null, url)
                        ?? throw new InvalidDataException("Choose a configured store and enter a valid product link.");
                    links.Add(row.ToBsonDocument());
                }
            }
            Set("storefronts", links);
            // Store IDs are stable through renames and alias changes. Explicit
            // removals apply to one store, including future IGDB products.
            if (ExcludedStoreIds != null)
            {
                if (ExcludedStoreIds.Length > map.Entries.Length ||
                    ExcludedStoreIds.Any(id => map.ById(id) is not { Store: true } || !seen.Add(id)))
                    throw new InvalidDataException("Choose each configured store once, either as a link or as an exclusion.");
                fields["excludedStoreIds"] = LibraryGame.Literal(new BsonArray(ExcludedStoreIds));
            }
            else if (Storefronts.Length == 0)
                fields["excludedStoreIds"] = "$$REMOVE"; // A legacy request to clear all store links.
            else
                fields["excludedStoreIds"] = new BsonDocument("$setDifference", new BsonArray
                    { LibraryGame.IfMissing("excludedStoreIds", new BsonArray()), LibraryGame.Literal(new BsonArray(seen)) });
        }
    }

    private static bool SafeLink(string link) => Uri.TryCreate(link, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.IsWellFormedOriginalString()
        && !link.Any(char.IsControl);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StoreLinkEdit(string? Name, string? Url);
public sealed record ImageEdit(string Action, byte[]? Upload = null, long? IgdbId = null, string? ImageId = null);
