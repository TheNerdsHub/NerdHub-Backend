using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests.Endpoints;

[Collection("mongo-mapping")]
public sealed class CatalogPartyTests
{
    [Fact]
    public async Task OnlyOneModeOnOneEditionMaySatisfyTheQuery()
    {
        using var host = new EndpointHost();
        var primary = new GameDetails
        {
            PartyPlay = new(2, 4, false)
            {
                Stores = ["Steam", "Steam Store"],
                AdditionalModes = [new(2, 6, true, "wireless") { Stores = ["Steam", "GOG"] }]
            }
        };
        var alternate = new GameDetails { PartyPlay = new(2, 4, true, new(8, false)) };
        var solo = new GameDetails { PartyPlay = new(null, null, false) { Solo = true } };
        EndpointHost.Find(host.Games, primary, alternate, solo);
        var index = await CatalogPartyIndex.Load(host.Games.Object, new PlatformMap(PlatformSeed.Create()), default);
        var state = new GameMergeState();
        state.Join(alternate.Id, primary.Id, "Test", DateTime.UtcNow);

        Assert.True(index.Reviewed(state).SetEquals([primary.Id, solo.Id]));
        Assert.Equal(primary.Id, Assert.Single(index.Matching(new() { PartyMode = "native" }, state)));
        Assert.Equal(primary.Id, Assert.Single(index.Matching(new()
        {
            PartyPlayers = 6, PartyMode = "native", PartyConnection = "lan", PartySingleCopy = true, PartyCrossplay = true
        }, state)));
        Assert.Empty(index.Matching(new() { PartyConnection = "online", PartyCrossplay = true }, state));
        Assert.Empty(index.Matching(new() { PartyPlayers = 7, PartySingleCopy = true, PartyCrossplay = true }, state));
        Assert.Empty(index.Matching(new() { PartyPlayers = 4, PartyMode = "modded" }, state));
        var mod = new CatalogQuery { PartyPlayers = 5, PartyMode = "modded", PartySingleCopy = true };
        Assert.Equal(primary.Id, Assert.Single(index.Matching(mod, state)));
        Assert.True(state.Undo(1, "Test", DateTime.UtcNow));
        Assert.Equal(alternate.Id, Assert.Single(index.Matching(mod, state)));
    }

    private static async Task<BsonDocument> Filter(EndpointHost host, HttpClient client, string query)
    {
        using var response = await client.GetAsync("/api/catalog?includeTotal=false&" + query);
        response.EnsureSuccessStatusCode();
        var aggregate = host.Games.Invocations.Last(call => call.Method.Name == "AggregateAsync");
        var pipeline = (PipelineDefinition<GameDetails, CatalogCard>)aggregate.Arguments[0];
        return pipeline.Render(EndpointHost.RenderArgs(host.Games)).Documents
            .Last(stage => stage.Contains("$match"))["$match"]["_id"].AsBsonDocument;
    }

    [Fact]
    public async Task ChangingAnAliasRechecksCrossplayForInheritedModStores()
    {
        using var host = new EndpointHost();
        using var client = await host.ClientAsync(Actor.Anonymous);
        var game = new GameDetails
        {
            PartyPlay = new(null, null, true, new(4, false) { MinPlayers = 2 }) { Stores = ["Steam", "New Store Alias"] }
        };
        EndpointHost.Find(host.Games, game);
        const string query = "partyMode=modded&partyCrossplay=true&partyPlayers=4&partySingleCopy=true";
        Assert.Equal(new BsonArray(new[] { game.Id }), (await Filter(host, client, query))["$in"]);
        var platforms = host.Services.GetRequiredService<PlatformRegistry>();
        var entries = platforms.Current.Entries.Select(entry => entry.Id == "steam"
            ? entry with { Aliases = [.. entry.Aliases, "New Store Alias"] } : entry).ToArray();
        platforms.Publish(new PlatformDocument("registry", platforms.Current.Revision + 1, entries));
        Assert.Empty((await Filter(host, client, query))["$in"].AsBsonArray);
    }

    [Fact]
    public async Task FiltersShareOneProjectionUntilAnEditionIsEdited()
    {
        using var host = new EndpointHost();
        using var client = await host.ClientAsync(Actor.Admin);
        var game = new GameDetails { PartyPlay = new(2, 4, false) };
        EndpointHost.Find(host.Games, game);

        var ids = new BsonArray(new[] { game.Id });
        Assert.Equal(ids, (await Filter(host, client, "partyPlayers=4"))["$in"]);
        Assert.Equal(ids, (await Filter(host, client, "partyMode=unverified"))["$nin"]);
        Assert.Empty((await Filter(host, client, "partyMode=modded"))["$in"].AsBsonArray);
        var read = Assert.Single(host.Games.Invocations, call => call.Method.Name == "FindAsync");
        var options = (FindOptions<GameDetails, GameDetails>)read.Arguments[1];
        var fields = options.Projection.Render(EndpointHost.RenderArgs(host.Games)).Document;
        Assert.True(fields.Contains("partyPlay.solo"));
        Assert.True(fields.Contains("partyPlay.additionalModes.stores"));
        Assert.True(fields.Contains("partyPlay.mod.minPlayers"));
        Assert.False(fields.Contains("partyPlay"));

        host.Games.Setup(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<GameDetails>>(),
            It.IsAny<UpdateDefinition<GameDetails>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));
        using var save = await client.PostAsJsonAsync($"/api/Games/by-id/{game.Id}/party-play",
            new { expectedRevision = 0, partyPlay = (PartyPlay?)null });
        save.EnsureSuccessStatusCode();
        EndpointHost.Find<GameDetails, GameDetails>(host.Games);
        Assert.Empty((await Filter(host, client, "partyPlayers=4"))["$in"].AsBsonArray);
        Assert.Empty((await Filter(host, client, "partyMode=unverified"))["$nin"].AsBsonArray);
        Assert.Equal(2, host.Games.Invocations.Count(call => call.Method.Name == "FindAsync"));
    }
}
