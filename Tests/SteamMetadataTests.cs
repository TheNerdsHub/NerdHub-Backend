using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using NerdHub.Models;
using NerdHub.Services;
using NerdHub.Tests.Endpoints;

namespace NerdHub.Tests;

[Collection("mongo-mapping")]
public class SteamMetadataTests
{
    private static async Task<(GameDetails? Game, bool StoreLookupFailed)> Fetch(string data)
    {
        using var host = new EndpointHost
        {
            SteamResponse = _ => new HttpResponseMessage
            {
                Content = new StringContent("{\"220\":{\"success\":true,\"data\":" + data + "}}")
            }
        };
        await using var scope = host.Services.CreateAsyncScope();
        var steam = scope.ServiceProvider.GetRequiredService<SteamService>();
        using var client = scope.ServiceProvider.GetRequiredService<IHttpClientFactory>().CreateClient("steam");
        return await steam.FetchGameDetailsAsync(client, 220, "test", default);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"steam_appid":220,"name":" "}""")]
    [InlineData("""{"steam_appid":null,"name":"Unverified game"}""")]
    [InlineData("""{"steam_appid":"221","name":"Other game"}""")]
    public async Task UnusableMetadataCannotCompleteAnImportOrTriggerStoreFailureReview(string data)
    {
        var (game, lookupFailed) = await Fetch(data);
        Assert.Null(game);
        Assert.False(lookupFailed);
    }

    [Fact]
    public async Task SparseRefreshUpdatesOnlyReportedSlotsIncludingTheirRestoreDefaults()
    {
        var (game, _) = await Fetch("""
            {"name":"$Updated","steam_appid":220,"header_image":" ","genres":[],"platforms":{},"release_date":{},
             "mac_requirements":[],"website":null,"capsule_imagev5":"test.jpg",
             "manualFields":["name"],"igdbId":123,"notes":"ignore"}
            """);
        Assert.NotNull(game);
        Assert.Null(game.PriceObservation);
        var fields = SteamService.MetadataFields(game);
        Assert.Equal("$Updated", fields["name"]["$cond"][1]["$literal"].AsString);
        Assert.Equal("test.jpg", fields["capsuleImagev5"]["$literal"].AsString);
        Assert.Empty(fields["genres"]["$cond"][1]["$literal"].AsBsonArray);
        Assert.True(fields["macRequirements"]["$cond"][1]["$literal"].IsBsonNull);
        Assert.True(fields["website"]["$cond"][1]["$literal"].IsBsonNull);
        foreach (var slot in new[] { "name", "genres", "macRequirements", "website" })
        {
            Assert.Equal("$" + slot, fields[slot]["$cond"][2].AsString);
            Assert.Equal(fields[slot]["$cond"][1], fields["providerDefaults." + slot]["$cond"][1]);
            Assert.Equal("Steam", fields["fieldSources." + slot]["$cond"][1].AsString);
        }
        foreach (var key in new[] { "type", "shortDescription", "platforms", "releaseDate", "achievements", "developers",
            "headerImage", "headerArt", "priceObservation", "priceOverview", "isFree", "manualFields", "igdbId", "notes" })
        {
            Assert.False(fields.Contains(key));
            Assert.False(fields.Contains("providerDefaults." + key));
            Assert.False(fields.Contains("fieldSources." + key));
        }
    }

    [Fact]
    public async Task MalformedPricePreservesTheEntireSavedPriceAndStillRefreshesTheTitle()
    {
        var (game, _) = await Fetch("""{"name":"Title","is_free":false,"price_overview":{"initial":123}}""");
        Assert.Equal(PriceObservation.Failed, game!.PriceObservation!.Status);
        var fields = SteamService.MetadataFields(game);
        Assert.True(fields.Contains("name"));
        Assert.False(fields.Contains("priceObservation"));
        Assert.False(fields.Contains("priceOverview"));
        Assert.False(fields.Contains("isFree"));
    }

    [Theory]
    [InlineData("""{"name":"Title","is_free":true}""", PriceObservation.Free, true)]
    [InlineData("""{"name":"Title","is_free":false}""", PriceObservation.Unavailable, false)]
    [InlineData("""{"name":"Title","price_overview":{"currency":"USD","initial":200,"final":100}}""",
        PriceObservation.Priced, false)]
    public async Task PriceChangesAreAtomicAndCannotOverwriteANewerObservation(string data, string status, bool free)
    {
        var (game, _) = await Fetch(data);
        Assert.Equal(220, game!.Appid);
        Assert.Equal(status, game.PriceObservation!.Status);
        var fields = SteamService.MetadataFields(game);
        foreach (var key in new[] { "priceOverview", "priceObservation", "isFree" })
        {
            var condition = fields[key]["$cond"];
            Assert.Equal("$priceObservation.checkedAt", condition[0]["$gt"][0].AsString);
            Assert.Equal(new BsonDateTime(game.PriceObservation.CheckedAt), condition[0]["$gt"][1]);
            Assert.Equal("$" + key, condition[1].AsString);
        }
        Assert.Equal(status, fields["priceObservation"]["$cond"][2]["$literal"]["status"].AsString);
        Assert.Equal(free, fields["isFree"]["$cond"][2]["$literal"].AsBoolean);
        Assert.Equal(status == PriceObservation.Priced, fields["priceOverview"]["$cond"][2]["$literal"].IsBsonDocument);
    }
}
