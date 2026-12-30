using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests;

public class SpeakerGroupTests
{
    private static QuoteAliases Book() => new()
    {
        Revision = 5,
        Rules = [new("AJ", "Alex"), new("Alex", "Alexander")],
        Groups = [new("a", "Professors", ["Alex", "Jo"]), new("b", "Miscellaneous", ["Sam"])]
    };

    [Fact]
    public void GroupAfterAliasesButKeepEveryCreditAndOnePlacementPerSection()
    {
        var book = Book();
        var names = new QuoteLabels(book, []);
        var quote = new Quote
        {
            Id = "1", QuoteText = "Conversation", QuotedPersons = ["AJ", "Alexander", "Jo", "Sam", "Taylor", "Professors"]
        };
        var options = new QuoteQuery { GroupBy = "quotedPersons" };
        var library = QuoteGrouping.Library([quote], options, names, 1);
        var card = Assert.Single(library.Items);
        Assert.Equal(["Alexander", "Jo", "Sam", "Taylor", "Professors"], card.QuotedPersons);
        Assert.Equal(["Professors", "Miscellaneous", "Taylor", "Professors"], library.Groups.Select(g => g.Label));
        Assert.Equal(["a", "b", null, null], library.Groups.Select(g => g.SpeakerGroupId));
        Assert.All(library.Groups, group => Assert.Equal([0], group.Indexes));
        Assert.Equal("AJ", quote.QuotedPersons[0]);

        options.Persons = ["aj"];
        var filtered = QuoteGrouping.Library([quote], options, names, 1);
        Assert.Equal("a", Assert.Single(filtered.Groups).SpeakerGroupId);
        Assert.Equal(card.QuotedPersons, Assert.Single(filtered.Items).QuotedPersons);
        options.SpeakerGroups = ["b"];
        Assert.Equal(["a", "b"], QuoteGrouping.Library([quote], options, names, 1).Groups.Select(g => g.SpeakerGroupId));
        options.Persons = [];
        options.SpeakerGroups = ["a"];
        Assert.Equal(["AJ", "Alex", "Alexander", "Jo"], names.Originals(names.SelectedSpeakers(options)!).Order());
        options.SpeakerGroups = ["deleted"];
        Assert.Empty(names.SelectedSpeakers(options)!);
        Assert.Empty(QuoteGrouping.Library([quote], options, names, 1).Groups);
    }

    [Fact]
    public void QuoteCountAndPageOrderUseDistinctConversationsAcrossMembers()
    {
        var names = new QuoteLabels(Book(), []);
        var rows = Enumerable.Range(0, 60).Select(i => new QuoteHeader(i.ToString(),
            DateTime.UnixEpoch.AddSeconds(i), i % 2 == 0 ? ["Alexander", "Jo"] : ["AJ", "Sam"], "Logger", "", "talk"));
        var query = new QuoteQuery { GroupBy = "quotedPersons", Sort = QuoteQuery.SortByQuoteCount };
        var order = QuoteGrouping.Order(rows, query, names);
        Assert.Equal(90, order.Count);
        Assert.All(order.Take(60), entry => Assert.Equal(new QuoteGroup("Professors", 60, "a"), entry.Group));
        Assert.Equal(60, order.Take(60).Select(entry => entry.Id).Distinct().Count());
        Assert.All(order.Skip(60), entry => Assert.Equal(new QuoteGroup("Miscellaneous", 30, "b"), entry.Group));
        query.Descending = false;
        Assert.Equal("Miscellaneous", QuoteGrouping.Order(rows, query, names).First().Group!.Label);
    }

    [Fact]
    public void RenamesKeepOriginalMembershipAndUndoRestoresTheSeparateSpeakers()
    {
        var book = Book();
        var directory = new SpeakerDirectory(book, [["AJ", "Jo", "Alexander"], ["Sam"], ["Jo"], ["Pat"]]);
        var professors = directory.Groups.Single(group => group.Id == "a");
        Assert.Equal(["Alexander", "Jo"], professors.Members);
        Assert.Equal(2, directory.Count(professors));
        Assert.Null(directory.Edit(new("a", " Faculty ", ["Alexander", "Pat", "pat"], 5), book.Groups, out var saved));
        Assert.Equal("Faculty", saved!.Name);
        Assert.Equal(["Alex", "Pat"], saved.Members);
        book.Rules.RemoveAt(1);
        var labels = new QuoteLabels(book, []);
        Assert.Equal("a", labels.GroupFor(labels.Speaker("AJ"))!.Id);
        Assert.Null(labels.GroupFor("Alexander"));
        Assert.Null(labels.GroupFor("Jo"));
        Assert.Equal("b", labels.GroupFor("Sam")!.Id);
    }

    [Fact]
    public void RejectInvalidGroupsAndConflictingMergesBeforeWriting()
    {
        var book = Book();
        var directory = new SpeakerDirectory(book, [["AJ", "Jo", "Sam", "Pat"]]);
        foreach (var edit in new SpeakerGroupEdit[]
        {
            new(null, "  ", [], 5), new(null, new string('a', 81), [], 5), new(null, "bad\nname", [], 5),
            new(null, " PROFESSORS ", [], 5), new("deleted", "Team", [], 5), new("b", "Team", ["jo"], 5),
            new(null, "Team", ["Missing"], 5), new(null, "Team", ["AJ"], 5)
        })
            Assert.NotNull(directory.Edit(edit, book.Groups, out _));
        Assert.Equal(2, book.Groups.Count);
        Assert.NotNull(directory.ValidateMerge("Alexander", "Sam"));
        Assert.Null(directory.ValidateMerge("Jo", "Alexander"));
        Assert.Null(directory.ValidateMerge("Alexander", "Pat"));
    }
}
