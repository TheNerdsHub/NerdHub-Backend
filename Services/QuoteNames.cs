using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

// Merges resolve names on read across the whole library. A one-quote correction
// changes the stored speakers without touching these rules or the submitter.
public sealed class QuoteNames(IMongoClient client, UserMappingService mappings)
{
    private readonly IMongoCollection<QuoteAliases> _aliases =
        client.GetDatabase("NH-Quotes").GetCollection<QuoteAliases>("speaker-aliases");

    public async Task<QuoteAliases> Aliases(CancellationToken token) =>
        await _aliases.Find(book => book.Id == "speakers").FirstOrDefaultAsync(token) ?? new();

    public async Task<QuoteLabels> Load(CancellationToken token) =>
        new(await Aliases(token), await mappings.GetAllUserMappingsAsync(token));

    public async Task<bool> Save(QuoteAliases previous, List<SpeakerAlias> rules, CancellationToken token)
    {
        var next = new QuoteAliases { Revision = previous.Revision + 1, Rules = rules };
        try
        {
            var result = await _aliases.ReplaceOneAsync(
                a => a.Id == previous.Id && a.Revision == previous.Revision, next,
                new ReplaceOptions { IsUpsert = previous.Revision == 0 }, token);
            return result.ModifiedCount == 1 || result.UpsertedId != null;
        }
        catch (MongoWriteException error) when (error.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            // Another admin saved the first rule between reading and inserting.
            return false;
        }
    }
}

public sealed class QuoteLabels
{
    private readonly Dictionary<string, string> _speakers;
    internal long AliasRevision { get; }
    public IReadOnlyDictionary<string, string> Loggers { get; }
    public bool HasAliases => _speakers.Count != 0;

    public QuoteLabels(QuoteAliases aliases, IEnumerable<UserMapping> accounts)
    {
        AliasRevision = aliases.Revision;
        // Keep the original edges for Undo, but resolve chains just once per request.
        var edges = aliases.Rules.ToDictionary(rule => rule.Source, rule => rule.Target, StringComparer.OrdinalIgnoreCase);
        _speakers = new(StringComparer.OrdinalIgnoreCase);
        foreach (var source in edges.Keys)
        {
            var target = source;
            for (var i = 0; i < edges.Count && edges.TryGetValue(target, out var next); i++)
                target = next;
            _speakers[source] = target;
        }

        Loggers = accounts.Where(account => !string.IsNullOrWhiteSpace(account.DiscordId))
            .GroupBy(account => account.DiscordId!, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .Select(group => group.Single())
            .ToDictionary(account => account.DiscordId!, account =>
                string.IsNullOrWhiteSpace(account.Nickname) ? account.Username : account.Nickname, StringComparer.Ordinal);
    }

    public string Speaker(string name) => _speakers.GetValueOrDefault(name, name);
    public List<string> Speakers(IEnumerable<string> names) =>
        names.Select(Speaker).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public IEnumerable<string> Originals(IEnumerable<string> names)
    {
        var requested = names.Select(name => Speaker(name.Trim())).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return requested.Concat(_speakers.Where(pair => requested.Contains(pair.Value)).Select(pair => pair.Key));
    }

    public IEnumerable<string> MatchingAliases(string search) =>
        Originals(_speakers.Where(pair => pair.Key.Contains(search, StringComparison.OrdinalIgnoreCase)
            || pair.Value.Contains(search, StringComparison.OrdinalIgnoreCase)).Select(pair => pair.Value));

    public string Logger(string? discordId, string original) =>
        discordId != null && Loggers.TryGetValue(discordId, out var name) && !string.IsNullOrWhiteSpace(name)
            ? name : original;

    public Quote Display(Quote quote, QuoteGroup? group = null) =>
        quote.ForDisplay(Logger(quote.DiscordUserId, quote.Submitter), Speakers(quote.QuotedPersons), group);
}
