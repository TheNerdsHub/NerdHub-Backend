using System.Net;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;
using NerdHub.Services.Interfaces;
using NerdHub.Tests.Endpoints;

namespace NerdHub.Tests;

[Collection("mongo-mapping")]
public sealed class SteamIgdbMatcherTests
{
    private static readonly IgdbGame Game = new(121, "PEAK", null, null, null, null,
        [new(1, "PC (Microsoft Windows)"), new(2, "Xbox Series X|S")], null, new("Main Game"), null);
    private static readonly IgdbListing Product = new(new(1, "Steam"), "42", null, null, null, 121);

    [Fact]
    public void AWebsiteAloneCannotVerifyTheProductAndConflictingDestinationsRequireReview()
    {
        string Evidence(params IgdbListing[] links) =>
            SteamIgdbMatcher.Evidence(Game with { ExternalGames = links }, 42);
        Assert.Equal("exact", Evidence(Product, Product));
        Assert.Equal("unverified", Evidence(Product with { Game = 999 }));
        Assert.Equal("unverified", Evidence(Product with { Source = new(2, "GOG") }));
        Assert.Equal("conflict", Evidence(Product with { Uid = "43" }));
        Assert.Equal("unverified", Evidence(Product, Product with { Uid = "43" }));
        Assert.Equal("unverified", Evidence(Product with { Url = "https://store.steampowered.com/app/43/Other" }));
        Assert.Equal("unverified", SteamIgdbMatcher.Evidence(Game with
            { Websites = [new("https://store.steampowered.com/app/42/PEAK")] }, 42));
        Assert.Equal("conflict", SteamIgdbMatcher.Evidence(Game with
            { Websites = [new("https://store.steampowered.com/app/43")] }, 42));
    }

    [Fact]
    public void RefreshesRespectTheEvidenceBehindEachLink()
    {
        var edition = new GameDetails { Appid = 42, IgdbId = Game.Id, SteamIgdbStatus = "automatic" };
        var exact = Game with { ExternalGames = [Product] };
        var other = Game with { ExternalGames = [Product with { Uid = "43" }] };
        Assert.False(SteamIgdbMatcher.RequiresReview(edition, exact));
        Assert.True(SteamIgdbMatcher.RequiresReview(edition, exact with { GameType = new("Bundle") }));
        Assert.True(SteamIgdbMatcher.RequiresReview(edition, Game));
        Assert.True(SteamIgdbMatcher.RequiresReview(edition, other));
        edition.SteamIgdbStatus = "manual";
        Assert.False(SteamIgdbMatcher.RequiresReview(edition, Game));
        Assert.True(SteamIgdbMatcher.RequiresReview(edition, other));
        edition.SteamIgdbConflictAt = DateTime.UnixEpoch;
        Assert.Equal("conflict", edition.SteamIgdbReviewStatus);
        Assert.True(SteamIgdbMatcher.RequiresReview(edition, Game));
        Assert.False(SteamIgdbMatcher.RequiresReview(edition, exact));
        edition.Appid = null;
        Assert.False(SteamIgdbMatcher.RequiresReview(edition, other));
    }

    [Fact]
    public void SupplementOnlyChangesTheReviewedAvailabilityAndItsProvenance()
    {
        using var host = new EndpointHost();
        var fields = SteamIgdbMatcher.SupplementFields(Game with { ExternalGames = [Product] },
            DateTimeOffset.UnixEpoch, new PlatformMap(PlatformSeed.Create()), "manual");
        Assert.Equal(new[] { "fieldSources.storefronts", "igdbId", "igdbParentId", "igdbPlatforms", "igdbType",
            "providerDefaults.storefronts", "steamIgdbCandidates", "steamIgdbCheckedAt", "steamIgdbConflictAt", "steamIgdbStatus",
            "storefronts", "storefrontsCheckedAt" }, fields.Names.Order(StringComparer.Ordinal));
        Assert.Equal("manual", fields["steamIgdbStatus"].AsString);
        Assert.Equal("$$REMOVE", fields["steamIgdbCandidates"].AsString);
        Assert.Equal(2, fields["igdbPlatforms"]["$literal"].AsBsonArray.Count);
        Assert.Contains("$manualFields", fields["storefronts"].ToString());
        Assert.Contains("$manualFields", fields["providerDefaults.storefronts"].ToString());
        var projection = GameFieldSync.PublicFields.Render(EndpointHost.RenderArgs(host.Games));
        Assert.DoesNotContain(projection.Names, field => field.StartsWith("steamIgdb", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeOnlyListingsRemainMissingAndAPriceRefreshKeepsTheLastGoodSteamLink(bool lostProduct)
    {
        using var provider = new Provider(lostProduct ? "ambiguous" : "linked");
        using var host = new EndpointHost(igdb: provider);
        using var scope = host.Services.CreateScope();
        var game = new GameDetails
        {
            Appid = 42, IgdbId = 121, Name = "PEAK", SteamIgdbStatus = "automatic",
            ItadId = Guid.NewGuid().ToString(), StorefrontsCheckedAt = DateTime.UnixEpoch,
            Storefronts = [new("Steam", "42", "https://store.steampowered.com/app/42", 0) { StoreId = "steam" }]
        };
        EndpointHost.Find(host.Games, game);
        host.Games.Setup(games => games.BulkWriteAsync(It.IsAny<IEnumerable<WriteModel<GameDetails>>>(),
            It.IsAny<BulkWriteOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkWriteResult<GameDetails>.Acknowledged(1, 1, 0, 0, 1, [], []));
        var stores = scope.ServiceProvider.GetRequiredService<StorePrices>();
        if (lostProduct)
        {
            await stores.Refresh(new() { Kind = UpdateJobKind.Prices }, new(), [], Mock.Of<IProgressTracker>(), default);
        }
        else
        {
            var report = await stores.RefreshAvailability(new() { Kind = UpdateJobKind.Availability, MissingOnly = true },
                [], Mock.Of<IProgressTracker>(), default);
            Assert.Equal(1, report.Checked);
            Assert.Equal(1, report.Unmatched);
            Assert.Equal(0, report.NewStores);
            Assert.Contains("additional", Assert.Single(report.Changes).Issue);
        }
        var bulk = Assert.Single(host.Games.Invocations, call => call.Method.Name == "BulkWriteAsync");
        var model = Assert.IsType<UpdateOneModel<GameDetails>>(Assert.Single((IEnumerable<WriteModel<GameDetails>>)bulk.Arguments[0]));
        var fields = model.Update.Render(EndpointHost.RenderArgs(host.Games))["$set"].AsBsonDocument;
        Assert.Equal(lostProduct, fields.Contains("steamIgdbConflictAt"));
        Assert.Equal(!lostProduct, fields.Contains("storefrontsCheckedAt"));
        Assert.Equal(!lostProduct, fields.Contains("igdbPlatforms"));
        Assert.Equal(!lostProduct, fields.Contains("storefronts"));
        Assert.False(fields.Contains("itadId"));
    }

    [Theory]
    [InlineData("linked")]
    [InlineData("duplicate")]
    [InlineData("ambiguous")]
    [InlineData("blocked")]
    [InlineData("raced")]
    [InlineData("missing")]
    [InlineData("outage")]
    public async Task OnlyConfirmedWritesAreReportedAndOnlyTransientFailuresAreRetried(string scenario)
    {
        using var handler = new Provider(scenario);
        using var host = new EndpointHost(igdb: handler);
        using var scope = host.Services.CreateScope();
        var game = new GameDetails { Appid = 42, Name = "PEAK", EditRevision = 7 };
        EndpointHost.Find(host.Games, game);
        EndpointHost.Find<GameDetails, long?>(host.Games, scenario == "duplicate" ? [121L] : []);
        EndpointHost.Find<BlacklistedAppId, int>(host.Blacklist, scenario == "blocked" ? [42] : []);
        EndpointHost.Find<GameDetails, ObjectId>(host.Games);
        var matched = scenario == "raced" ? 0 : 1;
        host.Games.Setup(games => games.BulkWriteAsync(It.IsAny<IEnumerable<WriteModel<GameDetails>>>(),
            It.IsAny<BulkWriteOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkWriteResult<GameDetails>.Acknowledged(1, matched, 0, 0, matched, [], []));
        var matcher = scope.ServiceProvider.GetRequiredService<SteamIgdbMatcher>();
        var result = await matcher.Run(new UpdateJob { Kind = UpdateJobKind.SteamIgdb, AppIds = [42] }, [77],
            Mock.Of<IProgressTracker>(), default);
        Assert.Equal(scenario == "linked" ? 1 : 0, result.Linked);
        Assert.Equal(scenario == "blocked" ? 0 : 1, result.Checked);
        Assert.Equal(scenario == "ambiguous" ? 1 : 0, result.Ambiguous);
        Assert.Equal(scenario == "duplicate" ? 1 : 0, result.Duplicates);
        var failed = scenario is "outage" or "missing" or "raced";
        Assert.Equal(failed ? 1 : 0, result.Failed);
        if (failed) Assert.Equal(game.Id.ToString(), Assert.Single(result.FailedGameIds));
        else Assert.Empty(result.FailedGameIds);
        var writes = host.Games.Invocations.Where(call => call.Method.Name == "BulkWriteAsync");
        if (scenario is "outage" or "missing" or "blocked") { Assert.Empty(writes); return; }
        var rows = (IEnumerable<WriteModel<GameDetails>>)Assert.Single(writes).Arguments[0];
        var write = Assert.IsType<UpdateOneModel<GameDetails>>(Assert.Single(rows));
        var args = EndpointHost.RenderArgs(host.Games);
        var filter = write.Filter.Render(args);
        Assert.Equal(42, filter["appid"].ToInt32());
        Assert.True(filter["igdbId"].IsBsonNull);
        Assert.True(filter["steamIgdbCheckedAt"].IsBsonNull);
        var fields = write.Update.Render(args).AsBsonArray[0]["$set"].AsBsonDocument;
        if (scenario is "duplicate" or "ambiguous")
        {
            Assert.False(fields.Contains("igdbId"));
            Assert.Equal(scenario, fields["steamIgdbStatus"].AsString);
        }
        else
        {
            Assert.Equal(7, filter["editRevision"].ToInt64());
            Assert.Equal(121, fields["igdbId"].ToInt64());
            Assert.Equal("automatic", fields["steamIgdbStatus"].AsString);
        }
    }

    private sealed class Provider(string scenario) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var route = request.RequestUri!.AbsolutePath;
            if (scenario == "outage" && route == "/v4/games")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            var response = route switch
            {
                "/oauth2/token" => """{"access_token":"test","expires_in":300}""",
                "/v4/external_games" => """[{"id":1,"uid":"42","game":121,"external_game_source":{"name":"Steam"}}]""",
                "/v4/games" when scenario == "missing" => "[]",
                "/v4/games" when scenario == "ambiguous" => """[{"id":121,"game_type":{"type":"Main Game"}}]""",
                "/v4/games" => """[{"id":121,"game_type":{"type":"Main Game"},"external_games":[{"uid":"42","game":121,"external_game_source":{"name":"Steam"}}]}]""",
                _ => throw new InvalidOperationException(route)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response) });
        }
    }
}
