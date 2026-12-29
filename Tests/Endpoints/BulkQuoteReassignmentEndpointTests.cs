using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;

namespace NerdHub.Tests.Endpoints;

public class BulkQuoteReassignmentEndpointTests
{
    private const string Path = "/api/Quotes/selection/speakers";

    private static Quote Example(int i) => new()
    {
        Id = ObjectId.GenerateNewId().ToString(), QuotedPersons = ["Me", "Charlie"],
        QuoteText = $"Me: “Line {i}”\nCharlie: “Not Me!”", Submitter = "Me",
        IngestedAt = DateTime.UtcNow
    };

    private static async Task<JsonElement> Post(HttpClient client, string path, object body)
    {
        using var result = await client.PostAsJsonAsync(Path + path, body);
        result.EnsureSuccessStatusCode();
        return await result.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task LargeSelectionsUseBoundedPagesAndAreBoundToThePreviewingAdmin()
    {
        using var host = new EndpointHost();
        var quotes = Enumerable.Range(1, 3301).Select(Example).ToArray();
        EndpointHost.Find(host.Quotes, quotes);
        using var admin = await host.ClientAsync(Actor.Admin);
        using var other = await host.ClientAsync(Actor.Member, group: "nerdhub-admins");
        var picked = await Post(admin, "", new { ids = quotes.Select(q => q.Id), archived = false });
        var selection = picked.GetProperty("selection").GetString();
        var body = new { selection, source = "Me", target = "Bailey", updateDialogue = true };
        using var denied = await other.PostAsJsonAsync(Path + "/preview", body);
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        var plan = await Post(admin, "/preview", body);
        Assert.Equal(3301, plan.GetProperty("changed").GetInt32());
        Assert.Equal(331, plan.GetProperty("pages").GetInt32());
        Assert.Equal(10, plan.GetProperty("items").GetArrayLength());
        var token = plan.GetProperty("token").GetString();
        using var wrongPage = await admin.PostAsJsonAsync(Path + "/page", new { token, page = 332 });
        Assert.Equal(HttpStatusCode.BadRequest, wrongPage.StatusCode);
        using var wrongActor = await other.PostAsJsonAsync(Path + "/page", new { token, page = 331 });
        using var wrongSave = await other.PatchAsJsonAsync(Path, new { token });
        Assert.Equal(HttpStatusCode.Conflict, wrongActor.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, wrongSave.StatusCode);
        EndpointHost.Find(host.Quotes, quotes[^1]);
        var last = await Post(admin, "/page", new { token, page = 331 });
        var row = Assert.Single(last.GetProperty("items").EnumerateArray());
        Assert.Equal(quotes[^1].Id, row.GetProperty("id").GetString());
        Assert.Equal("Bailey: “Line 3301”\nCharlie: “Not Me!”", row.GetProperty("after").GetProperty("quoteText").GetString());
        Assert.DoesNotContain(host.Quotes.Invocations, call => call.Method.Name == "BulkWriteAsync");
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("archived")]
    [InlineData("speaker")]
    [InlineData("text")]
    [InlineData("revision")]
    [InlineData("reimported")]
    public async Task StaleSelectionPreventsAllWritesEvenIfANonMatchChanged(string change)
    {
        using var host = new EndpointHost();
        var first = Example(1);
        var second = Example(2);
        second.QuotedPersons = ["Charlie"];
        EndpointHost.Find(host.Quotes, first, second);
        using var admin = await host.ClientAsync(Actor.Admin);
        var picked = await Post(admin, "", new { ids = new[] { first.Id, second.Id }, archived = false });
        var selection = picked.GetProperty("selection").GetString();
        var body = new { selection, source = "Me", target = "Bailey", updateDialogue = true };
        var plan = await Post(admin, "/preview", body);
        Assert.Equal(1, plan.GetProperty("changed").GetInt32());
        switch (change)
        {
            case "missing": EndpointHost.Find(host.Quotes, first); break;
            case "archived": second.Archived = true; break;
            case "speaker": second.QuotedPersons.Add("Me"); break;
            case "text": second.QuoteText += "!"; break;
            case "revision": second.SpeakerRevision++; break;
            case "reimported": second.IngestedAt = second.IngestedAt!.Value.AddDays(1); break;
        }
        using var stalePreview = await admin.PostAsJsonAsync(Path + "/preview", body);
        using var staleSave = await admin.PatchAsJsonAsync(Path, new { token = plan.GetProperty("token").GetString() });
        Assert.Equal(HttpStatusCode.Conflict, stalePreview.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, staleSave.StatusCode);
        Assert.DoesNotContain(host.Quotes.Invocations, call => call.Method.Name == "BulkWriteAsync");
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task ConfirmationWritesEachMatchingQuoteOnceWithItsOwnAtomicAuditAndCountsRaces(bool archived, long changed)
    {
        using var host = new EndpointHost();
        Quote[] quotes = [Example(1), Example(2), Example(3)];
        foreach (var quote in quotes) quote.Archived = archived;
        quotes[1].QuotedPersons.Add("Bailey");
        quotes[2].QuotedPersons = ["me", "Charlie"];
        EndpointHost.Find(host.Quotes, quotes);
        host.Quotes.Setup(c => c.BulkWriteAsync(It.IsAny<IEnumerable<WriteModel<Quote>>>(),
            It.IsAny<BulkWriteOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkWriteResult<Quote>.Acknowledged(2, changed, 0, 0, changed, [], []));
        using var admin = await host.ClientAsync(Actor.Admin);
        var ids = quotes.Select(q => q.Id).Append(quotes[0].Id!.ToUpperInvariant());
        var picked = await Post(admin, "", new { ids, archived });
        Assert.Equal(3, picked.GetProperty("selected").GetInt32());
        Assert.Equal(4, picked.GetProperty("speakers").GetArrayLength());
        var selection = picked.GetProperty("selection").GetString();
        var plan = await Post(admin, "/preview", new { selection, source = "Me", target = " Bailey ", updateDialogue = true });
        Assert.Equal(2, plan.GetProperty("changed").GetInt32());
        Assert.Equal(1, plan.GetProperty("combined").GetInt32());
        Assert.Equal(2, plan.GetProperty("changedLines").GetInt32());
        var token = plan.GetProperty("token").GetString();
        using var saved = await admin.PatchAsJsonAsync(Path, new { token, source = "Charlie", target = "forged" });
        saved.EnsureSuccessStatusCode();
        var result = await saved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(changed, result.GetProperty("changed").GetInt64());
        Assert.Equal(2 - changed, result.GetProperty("conflicts").GetInt64());
        using var replay = await admin.PatchAsJsonAsync(Path, new { token });
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);

        var call = Assert.Single(host.Quotes.Invocations, call => call.Method.Name == "BulkWriteAsync");
        var writes = ((IEnumerable<WriteModel<Quote>>)call.Arguments[0]).Cast<UpdateOneModel<Quote>>().ToArray();
        Assert.Equal(2, writes.Length);
        var args = EndpointHost.RenderArgs(host.Quotes);
        for (var i = 0; i < writes.Length; i++)
        {
            var filter = writes[i].Filter.Render(args);
            Assert.Equal(quotes[i].Id, filter["_id"].AsObjectId.ToString());
            Assert.Equal(quotes[i].QuoteText, filter["quoteText"].AsString);
            Assert.Equal(new BsonArray(quotes[i].QuotedPersons), filter["quotedPersons"].AsBsonArray);
            if (archived) Assert.True(filter["archived"].AsBoolean);
            else Assert.True(filter["archived"]["$ne"].AsBoolean);
            var update = writes[i].Update.Render(args);
            Assert.Equal(2, update["$set"].AsBsonDocument.ElementCount);
            Assert.Equal(i == 0 ? new BsonArray { "Bailey", "Charlie" } : new BsonArray { "Charlie", "Bailey" },
                update["$set"]["quotedPersons"].AsBsonArray);
            Assert.Equal($"Bailey: “Line {i + 1}”\nCharlie: “Not Me!”", update["$set"]["quoteText"].AsString);
            Assert.Equal(1, update["$inc"]["speakerRevision"].ToInt64());
            var history = update["$push"]["speakerHistory"];
            Assert.Equal("endpoint-test-admin", history["actor"].AsString);
            Assert.Equal(quotes[i].QuoteText, history["previousText"].AsString);
            Assert.Equal(new BsonArray(quotes[i].QuotedPersons), history["previousPersons"].AsBsonArray);
        }
    }
}
