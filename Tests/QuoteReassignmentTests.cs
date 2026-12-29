using System.Text.Json;
using MongoDB.Bson;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests;

[Collection("mongo-mapping")]
public class QuoteReassignmentTests
{
    private readonly QuoteLabels _labels = new(new QuoteAliases
    {
        Rules = [new("Alex", "Alexander"), new("Sam", "Samantha")]
    }, []);
    private static readonly Quote Original = new()
    {
        QuotedPersons = ["Alex", "Jo"],
        QuoteText = "Alex: \"Jo said Alex: \\\"Ready?\\\"\"\r\nJo: “Alex!”\r\nAlex:\t\"Hello 🌙\"  \r\n",
        Submitter = "Alex"
    };

    [Fact]
    public void PreviewReplacesExactPrefixesAndDeduplicatesWithoutChangingSpokenWordsOrAliases()
    {
        var result = QuoteReassignment.Preview(Original, _labels,
            new(0, 0, [new(0, " Sam  "), new(1, "Jo"), new(null, "sam"), new(null, "李")], true));
        Assert.Equal(["Sam", "Jo", "李"], result.QuotedPersons);
        Assert.Equal(["Samantha", "Jo", "李"], result.ResolvedPersons);
        Assert.Equal("Sam: \"Jo said Alex: \\\"Ready?\\\"\"\r\nJo: “Alex!”\r\nSam:\t\"Hello 🌙\"  \r\n", result.QuoteText);
        Assert.Equal([1, 3], result.ChangedLines);
        Assert.Empty(result.ReviewLines);
        Assert.Equal(["Alex", "Jo"], Original.QuotedPersons);
        Assert.Equal("Alexander", _labels.Speaker("Alex"));
        Assert.StartsWith("Alex:", Original.QuoteText);
    }

    [Fact]
    public void SelectedReplacementIsCaseSensitiveAndOnlyChangesMatchingStoredSpeakersAndPrefixes()
    {
        var quote = new Quote
        {
            QuotedPersons = ["Me", "Charlie", "me", "Me"],
            QuoteText = "Me: \"Charlie, that's Me!\"\r\nCharlie: “Me!”\r\nme: \"Me\"\r\nMe: notes\r\n Me: \"Me\"\r\n"
        };
        var result = QuoteReassignment.Replace(quote, _labels, "Me", "Bailey", true)!;
        Assert.Equal(["Bailey", "Charlie", "me"], result.QuotedPersons);
        Assert.Equal("Bailey: \"Charlie, that's Me!\"\r\nCharlie: “Me!”\r\nme: \"Me\"\r\nMe: notes\r\n Me: \"Me\"\r\n",
            result.QuoteText);
        Assert.Equal([1], result.ChangedLines);
        Assert.Equal([4, 5], result.ReviewLines);
        Assert.Null(QuoteReassignment.Replace(quote, _labels, "ME", "Bailey", true));
        Assert.Null(QuoteReassignment.Replace(Original, _labels, "Alexander", "Bailey", true));
        var preserved = QuoteReassignment.Replace(quote, _labels, "Me", "Sam", false)!;
        Assert.Equal(quote.QuoteText, preserved.QuoteText);
        Assert.Equal(["Samantha", "Charlie", "me"], preserved.ResolvedPersons);
        Assert.Equal(["Me", "Charlie", "me", "Me"], quote.QuotedPersons);
    }

    [Fact]
    public void SelectedReplacementKeepsAnExistingDestinationInItsOriginalPosition()
    {
        var quote = new Quote
        {
            QuotedPersons = ["Me", "Charlie", "Bailey", "Bailey"],
            QuoteText = "Me: “Hello”\nCharlie: “Hey”\nBailey: “Hi”"
        };
        var result = QuoteReassignment.Replace(quote, _labels, "Me", "bailey", true)!;
        Assert.Equal(["Charlie", "Bailey"], result.QuotedPersons);
        Assert.Equal("Bailey: “Hello”\nCharlie: “Hey”\nBailey: “Hi”", result.QuoteText);
        Assert.Equal([1], result.ChangedLines);
        Assert.Empty(result.ReviewLines);
    }

    [Fact]
    public void MultipleReplacementsNeverCascadeAndUncertainLinesAreMarked()
    {
        var original = new Quote
        {
            QuotedPersons = ["Alex", "Jo", "Lee"],
            QuoteText = "Alex: “a”\nJo: \"b\"\nLee: \"c\"\nALEX: \"d\"\n Alex: \"e\"\nAlex: unquoted\nOther: “test”\nA plain line."
        };
        var result = QuoteReassignment.Preview(original, _labels,
            new(0, 0, [new(0, "Jo"), new(1, "Sam")], true));
        Assert.Equal(["Jo", "Sam"], result.QuotedPersons);
        Assert.Equal("Jo: “a”\nSam: \"b\"\nLee: \"c\"\nALEX: \"d\"\n Alex: \"e\"\nAlex: unquoted\nOther: “test”\nA plain line.",
            result.QuoteText);
        Assert.Equal([1, 2], result.ChangedLines);
        Assert.Equal([3, 4, 5, 6, 7], result.ReviewLines);
    }

    [Fact]
    public void RemovedAndAmbiguousLabelsStayIntact()
    {
        var result = QuoteReassignment.Preview(Original, _labels, new(0, 0, [new(1, "Jo"), new(null, "Sam")], true));
        Assert.Equal(Original.QuoteText, result.QuoteText);
        Assert.Equal([1, 3], result.ReviewLines);
        var preserved = QuoteReassignment.Preview(Original, _labels, new(0, 0, [new(0, "Sam"), new(1, "Jo")], false));
        Assert.Equal(Original.QuoteText, preserved.QuoteText);
        Assert.Empty(preserved.ChangedLines);
        var ambiguous = new Quote { QuotedPersons = ["Alex", "Alex"], QuoteText = "Alex: \"Yes\"" };
        var preview = QuoteReassignment.Preview(ambiguous, _labels, new(0, 0, [new(0, "Sam"), new(1, "Bob")], true));
        Assert.Equal(ambiguous.QuoteText, preview.QuoteText);
        Assert.Equal([1], preview.ReviewLines);
    }

    [Fact]
    public void ClearingTheLastAttributionPreservesAllDialogueAndFlagsItsLabels()
    {
        var result = QuoteReassignment.Preview(Original, _labels, new(0, 0, [], true));
        Assert.Empty(result.QuotedPersons);
        Assert.Empty(result.ResolvedPersons);
        Assert.Empty(result.ChangedLines);
        Assert.Equal([1, 2, 3], result.ReviewLines);
        Assert.Equal(Original.QuoteText, result.QuoteText);
        Assert.Throws<ArgumentException>(() =>
            QuoteReassignment.Preview(new Quote { QuoteText = "No speaker" }, _labels, new(0, 0, [], true)));
    }

    [Fact]
    public void BadNamesIndexesAndUnchangedAssignmentsAreRejected()
    {
        AssignedSpeaker[][] invalid =
        [
            null!, [null!], [new(null, null!)], [new(0, "")], [new(0, "  ")], [new(0, "Sam\nJo")],
            [new(0, "Sam\u2028Jo")], [new(0, new string('X', 129))], [new(-1, "Sam")], [new(2, "Sam")],
            [new(0, "Sam"), new(0, "Chris")], [new(0, "Alex"), new(1, "Jo")]
        ];
        foreach (var names in invalid)
            Assert.Throws<ArgumentException>(() => QuoteReassignment.Preview(Original, _labels, new(0, 0, names, true)));
    }

    [Fact]
    public void HistoryAndRevisionAreStorageOnlyAndCannotBeForgedDuringQuoteCapture()
    {
        var options = JsonDefaults.CreateResponseOptions();
        var quote = JsonSerializer.Deserialize<Quote>("""{"speakerRevision":19,"speakerHistory":[{"actor":"fake"}]}""", options)!;
        Assert.Equal(0, quote.SpeakerRevision);
        Assert.Null(quote.SpeakerHistory);
        Assert.False(quote.ToBsonDocument().Contains("speakerHistory"));
        quote.SpeakerRevision = 1;
        quote.SpeakerHistory = [new("admin", "fixture", DateTime.UtcNow, 0, ["Alex"], "Previous")];
        var json = JsonSerializer.SerializeToElement(_labels.Display(quote), options);
        Assert.False(json.TryGetProperty("speakerRevision", out _));
        Assert.False(json.TryGetProperty("speakerHistory", out _));
        var raw = quote.ToBsonDocument();
        Assert.Equal(1, raw["speakerRevision"].AsInt64);
        Assert.Equal("admin", raw["speakerHistory"][0]["actor"].AsString);
    }
}
