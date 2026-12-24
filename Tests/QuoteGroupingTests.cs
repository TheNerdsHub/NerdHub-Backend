using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests;

public class QuoteGroupingTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void QuoteCountSortUsesWholeGroupsAndStableTies(bool descending)
    {
        var headers = Enumerable.Range(0, 50).Select(index => new QuoteHeader(
            index.ToString(), DateTime.UnixEpoch.AddSeconds(index), ["Alex"], "", "", "")).ToList();
        headers.Add(new("shared", DateTime.UnixEpoch.AddDays(1), ["Alex", "Alexander", "Bob"], "", "", ""));
        headers.Add(new("carol", DateTime.UnixEpoch.AddDays(2), ["Carol"], "", "", ""));
        var labels = new QuoteLabels(new QuoteAliases { Rules = [new("Alex", "Alexander")] }, []);
        var options = new QuoteQuery
        {
            GroupBy = "quotedPersons", Sort = QuoteQuery.SortByQuoteCount, Descending = descending
        };

        var placements = QuoteGrouping.Order(headers, options, labels);
        var groups = placements.Select(item => item.Group).Distinct().ToArray();
        var alexander = new QuoteGroup("Alexander", 51);
        var bob = new QuoteGroup("Bob", 1);
        var carol = new QuoteGroup("Carol", 1);
        Assert.Equal(descending ? [alexander, bob, carol] : new[] { bob, carol, alexander }, groups);
        Assert.Equal(51, placements.Count(item => item.Group == alexander));
        Assert.Single(placements, item => item.Group == alexander && item.Id == "shared");
    }

    [Fact]
    public void SpeakerAliasChainsDoNotChangeTheOriginalQuoteOrTheByline()
    {
        var book = new QuoteAliases { Rules = [new("Lex", "Alex"), new("Alex", "Alexander")] };
        var labels = new QuoteLabels(book, [new() { SteamId = "123", DiscordId = "42", Username = "Account", Nickname = "Logger" }]);
        var original = new Quote
        {
            QuoteText = "Alex and Lex", QuotedPersons = ["Lex", "ALEX", "Sam"], Submitter = "Historical name",
            DiscordUserId = "42", Id = "1"
        };
        var shown = labels.Display(original);
        Assert.Equal(["Alexander", "Sam"], shown.QuotedPersons);
        Assert.Equal("Logger", shown.Submitter);
        Assert.Equal(original.QuoteText, shown.QuoteText);
        Assert.Equal(original.Id, shown.Id);
        Assert.Equal(["Lex", "ALEX", "Sam"], original.QuotedPersons);
        Assert.Equal("Historical name", original.Submitter);
        Assert.Equal(["Alex", "Alexander", "Lex"], labels.Originals(["lEx"]).Order().ToArray());
        Assert.Contains("Alexander", labels.MatchingAliases("Lex"));
        book.Rules.RemoveAt(1);
        Assert.Equal(["Alex", "Sam"], new QuoteLabels(book, []).Display(original).QuotedPersons);
    }

    [Fact]
    public void LoggersRequireOneExactDiscordIdAndPreferNicknameOverUsername()
    {
        var names = new QuoteLabels(new(), [
            new() { SteamId = "1", DiscordId = "42", Username = "Account", Nickname = "Logger" },
            new() { SteamId = "2", DiscordId = "420", Username = "Fallback", Nickname = " " },
            new() { SteamId = "3", DiscordId = "77", Username = "First" },
            new() { SteamId = "4", DiscordId = "77", Username = "Second" },
        ]);
        Assert.Equal("Logger", names.Logger("42", "Old name"));
        Assert.Equal("Fallback", names.Logger("420", "Old name"));
        foreach (var id in new string?[] { null, "", "4", "77", "777" })
            Assert.Equal("Old name", names.Logger(id, "Old name"));
    }

    [Fact]
    public void FullGroupsPrecedePaginationEvenForInterleavedQuotesAndMultipleSpeakers()
    {
        var headers = Enumerable.Range(0, 150).Select(index => new QuoteHeader(
            index.ToString(), DateTime.UnixEpoch.AddSeconds(index),
            index == 0 ? ["Bob", "Alice"] : index % 2 == 0 ? ["Alice"] : ["Bob"], "Logger", "", "general")).ToList();
        var options = new QuoteQuery { GroupBy = "quotedPersons" };
        var names = new QuoteLabels(new(), []);
        var result = QuoteGrouping.Order(headers, options, names);
        Assert.Equal(151, result.Count);
        Assert.All(result.Take(76), entry => Assert.Equal(new QuoteGroup("Bob", 76), entry.Group));
        Assert.All(result.Skip(76), entry => Assert.Equal(new QuoteGroup("Alice", 75), entry.Group));
        Assert.Equal("149", result[0].Id);
        Assert.Equal("0", result[75].Id);
        Assert.Equal("148", result[76].Id);
        options.Persons = ["aLiCe"];
        var alice = QuoteGrouping.Order(headers.Where(q => q.Persons.Contains("Alice")), options, names);
        Assert.Equal(75, alice.Count);
        Assert.DoesNotContain(alice, entry => entry.Group!.Label == "Bob");
    }
}
