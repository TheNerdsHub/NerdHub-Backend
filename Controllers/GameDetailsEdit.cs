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
    public ImageEdit? Header { get; set; }
    public ImageEdit? Portrait { get; set; }
    public string[]? RestoreFields { get; set; }

    internal void Metadata(BsonDocument fields, List<string> manual, PlatformMap map)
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
            if (!string.IsNullOrEmpty(value) && !DateOnly.TryParseExact(value, "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                throw new InvalidDataException("Use a valid release date in YYYY-MM-DD format.");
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
        if (Storefronts != null)
        {
            if (Storefronts.Length > 40) throw new InvalidDataException("Enter up to 40 store links.");
            var seen = new HashSet<string>();
            var links = new BsonArray();
            foreach (var link in Storefronts)
            {
                var name = link?.Name?.Trim();
                var url = link?.Url?.Trim();
                if (name is not { Length: > 0 and <= 80 } || map.Resolve(name, "store") is not { Retired: false } store)
                    throw new InvalidDataException("Choose a configured store or resolve its label in Platforms & Stores.");
                if (!seen.Add(store.Id)) throw new InvalidDataException("Add each store only once.");
                if (url is not { Length: > 0 and <= 2048 } || !SafeLink(url) ||
                    Storefront.Create(map, name, null, null, url) is not { } row)
                    throw new InvalidDataException("Enter a full HTTPS product link without credentials for each store.");
                links.Add(row.ToBsonDocument());
            }
            Set("storefronts", links);
        }
    }

    private static bool SafeLink(string link) => Uri.TryCreate(link, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.IsWellFormedOriginalString()
        && !link.Any(char.IsControl);
}

public sealed record StoreLinkEdit(string? Name, string? Url);
public sealed record ImageEdit(string Action, byte[]? Upload = null, long? IgdbId = null, string? ImageId = null);
