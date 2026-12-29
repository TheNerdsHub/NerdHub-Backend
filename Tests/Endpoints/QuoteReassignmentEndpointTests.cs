using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;

namespace NerdHub.Tests.Endpoints;

public class QuoteReassignmentEndpointTests
{
    [Theory]
    [InlineData(false, 0, 1)]
    [InlineData(true, 2, 1)]
    [InlineData(false, 1, 0)]
    public async Task ConfirmationIsBoundToOneQuoteAndWritesBothFieldsAndHistoryTogether(
        bool archived, long revision, long modified)
    {
        using var host = new EndpointHost();
        var quote = new Quote
        {
            Id = ObjectId.GenerateNewId().ToString(), QuotedPersons = ["Alex", "Jo"],
            QuoteText = "Alex: \"Ready?\"\nJo: \"Yes, Alex!\"", Submitter = "Logger",
            Archived = archived, SpeakerRevision = revision
        };
        EndpointHost.Find(host.Quotes, quote);
        host.Quotes.Setup(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<Quote>>(),
            It.IsAny<UpdateDefinition<Quote>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(modified, modified, null));
        using var admin = await host.ClientAsync(Actor.Admin);
        var path = $"/api/Quotes/{quote.Id}/speakers";
        var read = await admin.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(revision, read.GetProperty("revision").GetInt64());
        Assert.Equal(archived, read.GetProperty("archived").GetBoolean());
        Assert.Equal("Alex", read.GetProperty("resolvedPersons")[0].GetString());
        var speakers = new[] { new { sourceIndex = 0, name = "Sam" }, new { sourceIndex = 1, name = "Jo" } };
        using var stale = await admin.PostAsJsonAsync(path + "/preview", new { revision, aliasRevision = 99, speakers });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var preview = await admin.PostAsJsonAsync(path + "/preview",
            new { revision, aliasRevision = 0, speakers, updateDialogue = true });
        preview.EnsureSuccessStatusCode();
        var plan = await preview.Content.ReadFromJsonAsync<JsonElement>();
        var token = plan.GetProperty("token").GetString();
        const string expected = "Sam: \"Ready?\"\nJo: \"Yes, Alex!\"";
        Assert.Equal(expected, plan.GetProperty("after").GetProperty("quoteText").GetString());

        using var other = await host.ClientAsync(Actor.Member, group: "nerdhub-admins");
        using var wrongActor = await other.PatchAsJsonAsync(path, new { revision, token });
        using var wrongQuote = await admin.PatchAsJsonAsync($"/api/Quotes/{ObjectId.GenerateNewId()}/speakers", new { revision, token });
        using var wrongRevision = await admin.PatchAsJsonAsync(path, new { revision = revision + 1, token });
        foreach (var denied in new[] { wrongActor, wrongQuote, wrongRevision })
            Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        Assert.DoesNotContain(host.Quotes.Invocations, call => call.Method.Name == "UpdateOneAsync");

        using var saved = await admin.PatchAsJsonAsync(path, new { revision, token, quoteText = "Do not write arbitrary text" });
        Assert.Equal(modified == 1 ? HttpStatusCode.OK : HttpStatusCode.Conflict, saved.StatusCode);
        using var repeat = await admin.PatchAsJsonAsync(path, new { revision, token });
        Assert.Equal(HttpStatusCode.Conflict, repeat.StatusCode);
        var write = Assert.Single(host.Quotes.Invocations, call => call.Method.Name == "UpdateOneAsync");
        var args = EndpointHost.RenderArgs(host.Quotes);
        var filter = ((FilterDefinition<Quote>)write.Arguments[0]).Render(args);
        Assert.Equal(quote.Id, filter["_id"].AsObjectId.ToString());
        Assert.Equal(quote.QuoteText, filter["quoteText"].AsString);
        Assert.Equal(new BsonArray(quote.QuotedPersons), filter["quotedPersons"].AsBsonArray);
        if (revision == 0) Assert.False(filter["$or"][1]["speakerRevision"]["$exists"].AsBoolean);
        else Assert.Equal(revision, filter["speakerRevision"].AsInt64);
        var update = ((UpdateDefinition<Quote>)write.Arguments[1]).Render(args);
        Assert.Equal(2, update["$set"].AsBsonDocument.ElementCount);
        Assert.Equal(expected, update["$set"]["quoteText"].AsString);
        Assert.Equal(new BsonArray { "Sam", "Jo" }, update["$set"]["quotedPersons"].AsBsonArray);
        Assert.Equal(1, update["$inc"]["speakerRevision"].ToInt64());
        var history = update["$push"]["speakerHistory"];
        Assert.Equal("endpoint-test-admin", history["actor"].AsString);
        Assert.True(history["at"].IsBsonDateTime);
        Assert.Equal(revision, history["revision"].AsInt64);
        Assert.Equal(quote.QuoteText, history["previousText"].AsString);
        Assert.Equal(quote.QuotedPersons, history["previousPersons"].AsBsonArray.Select(value => value.AsString));
    }
}
