using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AutoFixture.Xunit2;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests.Endpoints;

public sealed class EndpointBehaviorTests : IDisposable
{
    private const string SteamId = "76561198000000001";
    private const string SecondSteamId = "76561198000000002";
    private readonly EndpointHost _host = new();

    [Fact]
    public async Task MergeReviewCanPageThroughAll797Suggestions()
    {
        const int total = 797;
        const int pageSize = 50;
        var titles = Enumerable.Range(1, total).Select(index => $"Fixture Game {index:D4}").ToArray();
        var records = titles.SelectMany((title, index) => new[]
        {
            new GameDetails { Name = title, Appid = index + 1 },
            new GameDetails { Name = title, LibrarySource = "Xbox", IsPlayniteImport = true }
        }).ToArray();
        EndpointHost.Find(_host.Games, records);
        using var client = await _host.ClientAsync(Actor.Admin);
        const string route = "/api/Games/merge-suggestions";
        var seen = new List<string?>();

        var defaultPage = await client.GetFromJsonAsync<JsonElement>(route);
        Assert.Equal(20, defaultPage.GetProperty("items").GetArrayLength());
        Assert.Equal(total, defaultPage.GetProperty("total").GetInt32());

        const int lastPage = 16;
        for (var page = 1; page <= lastPage; page++)
        {
            var response = await client.GetFromJsonAsync<JsonElement>($"{route}?page={page}&pageSize={pageSize}");
            Assert.Equal(total, response.GetProperty("total").GetInt32());
            Assert.Equal(page, response.GetProperty("page").GetInt32());
            Assert.Equal(lastPage, response.GetProperty("lastPage").GetInt32());
            Assert.Equal(pageSize, response.GetProperty("pageSize").GetInt32());
            seen.AddRange(response.GetProperty("items").EnumerateArray()
                .Select(item => item.GetProperty("source").GetProperty("name").GetString()));
        }
        Assert.Equal(titles, seen);

        var largePage = await client.GetFromJsonAsync<JsonElement>($"{route}?page=999&pageSize=1000");
        Assert.Equal(total, largePage.GetProperty("total").GetInt32());
        Assert.Equal(100, largePage.GetProperty("pageSize").GetInt32());
        Assert.Equal(8, largePage.GetProperty("page").GetInt32());
        Assert.Equal(97, largePage.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task DeleteGameTargetsOnlyTheRequestedCatalogEntry()
    {
        EndpointHost.Delete(_host.Games, 1);
        using var client = await _host.ClientAsync(Actor.Admin);
        using var invalid = await client.DeleteAsync("/api/Games/0");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var response = await client.DeleteAsync("/api/Games/834450");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var deletion = Assert.Single(_host.Games.Invocations, call => call.Method.Name == "DeleteOneAsync");
        var filter = (FilterDefinition<GameDetails>)deletion.Arguments[0];
        Assert.Equal(new BsonDocument("appid", 834450), filter.Render(EndpointHost.RenderArgs(_host.Games)));
        _host.Blacklist.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(UpdateJobKind.Prices, 100, 400)]
    [InlineData(UpdateJobKind.Metadata, 100, 409)]
    [InlineData(UpdateJobKind.Libraries, 50, 409)]
    [InlineData(UpdateJobKind.Libraries, 100, 400)]
    public async Task RejectsInvalidBlacklistRequests(UpdateJobKind kind, int progress, int expected)
    {
        var job = new UpdateJob
        {
            Kind = kind, Progress = new() { Progress = progress },
            ResultJson = """{"failedToFetchGameDetails":[123],"failedAppIds":[456]}"""
        };
        EndpointHost.Find(_host.Jobs, job);
        using var client = await _host.ClientAsync(Actor.Admin);
        var id = kind == UpdateJobKind.Libraries ? 123 : 456;
        using var response = await client.PostAsJsonAsync($"/api/update-jobs/{job.Id}/blacklist", new[] { id });
        Assert.Equal(expected, (int)response.StatusCode);
        _host.Blacklist.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task LibraryRetryIncludesAllFailuresButOnlyExplicitStoreNegativesCanBeBlacklisted()
    {
        _host.SteamResponse = uri => new HttpResponseMessage
        {
            Content = new StringContent(System.Web.HttpUtility.ParseQueryString(uri.Query)["appids"] switch
            {
                null => """{"response":{"game_count":4,"games":[{"appid":101},{"appid":102},{"appid":103},{"appid":104}]}}""",
                "101" => throw new TimeoutException(),
                "102" => "{",
                "103" => """{"999":{"success":false}}""",
                "104" => """{"104":{"success":false}}""",
                _ => throw new InvalidOperationException()
            })
        };
        using var client = await _host.ClientAsync(Actor.Admin);
        using var response = await client.PostAsJsonAsync("/api/Games/update-owned-games", SteamId);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<UpdateOwnedGamesResult>();
        Assert.NotNull(result);
        Assert.Equal(4, result.FailedGamesCount);
        Assert.Equal([101, 102, 103, 104], result.FailedToFetchGameDetails);
        Assert.Equal([104], result.StoreLookupFailures);

        var job = new UpdateJob
        {
            Kind = UpdateJobKind.Libraries, SteamIds = SteamId, Progress = new() { Progress = 100, Phase = "Failed" },
            ResultJson = await response.Content.ReadAsStringAsync()
        };
        Assert.Equal(result.FailedToFetchGameDetails, Assert.Single(UpdateRecovery.Plan(job)).AppIds);
        EndpointHost.Find(_host.Jobs, job);
        var route = $"/api/update-jobs/{job.Id}/blacklist";
        using var invalid = await client.PostAsJsonAsync(route, new[] { 101, 104 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        _host.Blacklist.Setup(collection => collection.BulkWriteAsync(It.IsAny<IEnumerable<WriteModel<BlacklistedAppId>>>(),
            It.IsAny<BulkWriteOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkWriteResult<BlacklistedAppId>.Acknowledged(1, 1, 0, 0, 0, [], []));
        using var valid = await client.PostAsJsonAsync(route, new[] { 104 });
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
    }

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public async Task HealthAndServiceMetadataReflectDatabaseState(bool ready, Guid trace)
    {
        _host.SetPingResult(ready);
        using var client = await _host.ClientAsync(Actor.Anonymous);
        var info = await client.GetFromJsonAsync<JsonElement>($"/api/info?trace={trace}");
        Assert.Equal("NerdHub API", info.GetProperty("service").GetString());
        Assert.Equal("/api/Version/health", info.GetProperty("endpoints").GetProperty("health").GetString());
        var version = await client.GetFromJsonAsync<JsonElement>("/api/Version");
        Assert.Equal(info.GetProperty("version").GetString(), version.GetProperty("appVersion").GetString());
        Assert.Equal(JsonValueKind.Null, version.GetProperty("latestBackendGitTag").ValueKind);
        var health = await client.GetFromJsonAsync<JsonElement>("/api/Version/health");
        Assert.Equal("Healthy", health.GetProperty("status").GetString());
        using var response = await client.GetAsync("/api/Version/ready");
        Assert.Equal(ready ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var readiness = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(ready ? "Ready" : "Database unavailable", readiness.GetProperty("status").GetString());
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task SessionExposesIdentityAndLogoutClearsTheCookie(bool isAdmin, Guid invalidToken)
    {
        using var client = await _host.ClientAsync(isAdmin ? Actor.Admin : Actor.Member);
        using var response = await client.GetAsync("/api/session");
        Assert.True(response.Headers.CacheControl?.NoStore);
        var session = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(session.GetProperty("loginEnabled").GetBoolean());
        Assert.Equal(isAdmin, session.GetProperty("user").GetProperty("isAdmin").GetBoolean());
        Assert.Equal(JsonValueKind.String, session.GetProperty("csrfToken").ValueKind);
        using var logout = await client.PostAsync("/api/session/logout", null);
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        Assert.Contains(logout.Headers.GetValues("Set-Cookie"), cookie => cookie.StartsWith("NerdHub.Session=;"));

        using var invalid = await _host.ClientAsync(Actor.Bot, botToken: invalidToken.ToString());
        using var denied = await invalid.GetAsync("/api/Quotes");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
    }

    [Fact]
    public async Task ReleaseRegistryOutageKeepsDeployedAppVersion()
    {
        using var client = await _host.ClientAsync(Actor.Anonymous);
        var releases = await client.GetFromJsonAsync<JsonElement>("/api/Version/releases");
        var app = releases.GetProperty("app");
        Assert.Equal("endpoint-tests", app.GetProperty("deployedVersion").GetString());
        Assert.Equal(JsonValueKind.Null, app.GetProperty("latestVersion").ValueKind);
        var discord = releases.GetProperty("discord");
        Assert.Equal(JsonValueKind.Null, discord.GetProperty("deployedVersion").ValueKind);
        Assert.Equal(JsonValueKind.Null, discord.GetProperty("latestVersion").ValueKind);
    }

    [Theory]
    [InlineAutoData("name", "name", true)]
    [InlineAutoData("appid", "appid", false)]
    [InlineAutoData("playtime", "totalPlaytimeMinutes", true)]
    [InlineAutoData("price", "priceMissing", true)]
    [InlineAutoData("discount", "comparableDiscount", false)]
    [InlineAutoData("lastModified", "LastModifiedTime", true)]
    [InlineAutoData("unknown", "ownerCount", false)]
    public async Task CatalogUsesStableSortAndBoundedPaging(string sort, string sortField, bool descending, Guid name)
    {
        var game = new CatalogCard { Appid = 42, Name = name.ToString() };
        EndpointHost.Aggregate(_host.Games, Enumerable.Repeat(game, CatalogQuery.PageSize + 1).ToArray());
        using var client = await _host.ClientAsync(Actor.Anonymous);
        var response = await client.GetFromJsonAsync<JsonElement>(
            $"/api/catalog?sort={sort}&descending={descending}&page={int.MaxValue}&includeTotal=false");
        Assert.Equal(CatalogQuery.PageSize, response.GetProperty("items").GetArrayLength());
        Assert.True(response.GetProperty("hasMore").GetBoolean());
        Assert.Equal(JsonValueKind.Null, response.GetProperty("total").ValueKind);
        var pipeline = Pipeline(_host.Games);
        Assert.Equal(int.MaxValue, pipeline.Single(stage => stage.Contains("$skip"))["$skip"].ToInt64());
        Assert.Equal(CatalogQuery.PageSize + 1, pipeline.Single(stage => stage.Contains("$limit"))["$limit"].ToInt64());
        var sortStage = pipeline.Single(stage => stage.Contains("$sort"))["$sort"].AsBsonDocument;
        Assert.Equal(sortField, sortStage.GetElement(0).Name);
        Assert.Equal(sortField == "priceMissing" ? 1 : descending ? -1 : 1, sortStage[sortField].AsInt32);
        Assert.Equal(1, sortStage["_id"].AsInt32);
        // Price-based ordering needs all offers. Every other sort should price
        // just the bounded page and never pay for a catalog-wide comparison.
        var beforeWindow = pipeline.TakeWhile(stage => !stage.Contains("$limit")).ToArray();
        var offers = Assert.Single(pipeline, stage => stage.GetValue("$set", BsonNull.Value)
            is BsonDocument fields && fields.Contains("offer"));
        Assert.Equal(sort is "price" or "discount" or "lastModified", beforeWindow.Contains(offers));
        _host.Games.Verify(collection => collection.CountDocumentsAsync(It.IsAny<FilterDefinition<GameDetails>>(),
            It.IsAny<CountOptions>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task CatalogKeepsRepeatedFiltersAndEscapesLiteralSearch(bool onlyOnSale, Guid seed)
    {
        using var client = await _host.ClientAsync(Actor.Member);
        var literal = $"[.*] 名 + {seed}";
        var page = await client.GetFromJsonAsync<JsonElement>(
            $"/api/catalog?search={Uri.EscapeDataString($" {literal} ")}&genres=Action&genres=Puzzle" +
            $"&categories=Multiplayer&owners={SteamId}&owners={SecondSteamId}&hideNoPrice=true&multiOwner=true&onlyOnSale={onlyOnSale}");
        Assert.Equal(0, page.GetProperty("total").GetInt32());
        var count = _host.Games.Invocations.Where(call => call.Method.Name == "AggregateAsync")
            .Select(call => call.Arguments[0]).OfType<PipelineDefinition<GameDetails, AggregateCountResult>>()
            .Single().Render(EndpointHost.RenderArgs(_host.Games)).Documents;
        var pipeline = Pipeline(_host.Games);
        var throughFilter = count.TakeWhile(stage => !stage.Contains("$count")).ToArray();
        Assert.True(throughFilter.Last().Contains("$match"));
        Assert.Equal(throughFilter, pipeline.Take(throughFilter.Length));
        Assert.True(pipeline[throughFilter.Length]["$set"].AsBsonDocument.Contains("ownerCount"));
        Assert.Single(pipeline, stage => stage.Contains("$match"));
        var rendered = throughFilter.Last()["$match"].AsBsonDocument;
        var clauses = Conjuncts(rendered).ToLookup(element => element.Name, element => element.Value);
        Assert.Equal(new BsonArray(new[] { "Action", "Puzzle" }), Assert.Single(clauses["genres.description"])["$in"]);
        Assert.Equal("Multiplayer", Assert.Single(clauses["categories.description"])["$in"].AsBsonArray[0].AsString);
        Assert.Equal(new BsonArray(new[] { SteamId, SecondSteamId }), Assert.Single(clauses["ownedBy.steamId"])["$all"]);
        var multiOwner = Assert.Single(clauses["$expr"])["$gte"].AsBsonArray;
        Assert.Contains("$manualOwners", multiOwner[0].ToString());
        Assert.Equal(2, multiOwner[1].AsInt32);
        Assert.Contains(clauses["$or"].SelectMany(group => group.AsBsonArray),
            alternative => alternative.AsBsonDocument.TryGetValue("appid", out var match) && match.IsBsonNull);
        Assert.DoesNotContain("$toString", rendered.ToString());
        var pattern = new BsonRegularExpression(System.Text.RegularExpressions.Regex.Escape(literal), "i");
        var alternatives = clauses["$or"].SelectMany(group => group.AsBsonArray).ToArray();
        foreach (var field in new[] { "name", "searchAliases" })
            Assert.Contains(alternatives, alternative =>
                alternative.AsBsonDocument.TryGetValue(field, out var match) && pattern.Equals(match));
        Assert.Equal(onlyOnSale, clauses.Contains("priceOverview.discountPercent"));
    }

    [Theory, AutoData]
    public async Task FeaturedCatalogRequiresImagesAndOrdersByScore(Guid tag)
    {
        var game = new CatalogCard { Id = ObjectId.GenerateNewId(), Appid = 42, Name = tag.ToString(), HeaderImage = "/hero.png" };
        EndpointHost.Aggregate(_host.Games, game);
        using var client = await _host.ClientAsync(Actor.Anonymous);
        var featured = await client.GetFromJsonAsync<JsonElement[]>("/api/catalog/featured");
        Assert.Equal(game.Name, Assert.Single(featured!).GetProperty("name").GetString());
        var pipeline = Pipeline(_host.Games);
        Assert.True(pipeline.Single(stage => stage.Contains("$match"))["$match"]["headerImage"]["$exists"].AsBoolean);
        Assert.Equal(-1, pipeline.Single(stage => stage.Contains("$sort"))["$sort"]["featuredScore"].AsInt32);
        Assert.Equal(4, pipeline.Single(stage => stage.Contains("$limit"))["$limit"].ToInt64());
    }

    [Theory, AutoData]
    public async Task FilterEndpointsSortAndCacheTheirDistinctValues(Guid seed)
    {
        var label = $"Zulu {seed}";
        _host.Games.Setup(collection => collection.DistinctAsync(It.IsAny<FieldDefinition<GameDetails, BsonValue>>(),
            It.IsAny<FilterDefinition<GameDetails>>(), It.IsAny<DistinctOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => EndpointHost.Cursor<BsonValue>([label, "", "alpha", BsonNull.Value, BsonUndefined.Value]));
        EndpointHost.Find<Quote, QuoteHeader>(_host.Quotes, new[] { label, "", "alpha", "alpha" }
            .Select(value => new QuoteHeader("id", DateTime.UtcNow, [value], value, "", value)).ToArray());
        using var client = await _host.ClientAsync(Actor.Member);
        foreach (var (path, keys) in new[]
        {
            ("/api/catalog/filters", new[] { "genres", "categories", "owners" }),
            ("/api/Quotes/filters?guildId=71", new[] { "persons", "submitters", "channels" })
        })
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var result = await client.GetFromJsonAsync<Dictionary<string, string[]>>(path);
                foreach (var key in keys) Assert.Equal(new[] { "alpha", label }, result![key]);
            }
        }
        Assert.Equal(3, _host.Games.Invocations.Count(call => call.Method.Name == "DistinctAsync"));
        Assert.Single(_host.Quotes.Invocations, call => call.Method.Name == "FindAsync");
    }

    [Theory, AutoData]
    public async Task ExactAndRandomGameLookupsIncludeGeneratedOwnerLabels(Guid seed, int appId)
    {
        var game = new GameDetails
        {
            Appid = appId, Name = $"Game {seed}", OwnedBy = new() { SteamId = [SteamId] },
            Platforms = new() { Linux = true }
        };
        EndpointHost.Find(_host.Games, game);
        EndpointHost.Aggregate(_host.Games, game);
        EndpointHost.Find(_host.Mappings, new UserMapping { SteamId = SteamId, Username = "Public user", Nickname = seed.ToString() });
        using var client = await _host.ClientAsync(Actor.Bot);
        foreach (var path in new[]
        {
            $"/api/game-lookup?appId={appId}",
            $"/api/game-lookup?name={Uri.EscapeDataString(game.Name)}",
            "/api/game-lookup/random?genre=Action&platform=linux",
        })
        {
            var result = await client.GetFromJsonAsync<JsonElement>(path);
            Assert.Equal(appId, result.GetProperty("game").GetProperty("appid").GetInt32());
            Assert.Equal(seed.ToString(), result.GetProperty("ownerLabels").GetProperty(SteamId).GetString());
        }
        var random = Assert.Single(_host.Games.Invocations, call => call.Method.Name == "AggregateAsync");
        var pipeline = ((PipelineDefinition<GameDetails, GameDetails>)random.Arguments[0])
            .Render(EndpointHost.RenderArgs(_host.Games)).Documents;
        Assert.Equal(game.Id, Assert.Single(pipeline.Single(stage => stage.Contains("$match"))["$match"]["_id"]["$in"].AsBsonArray).AsObjectId);
        Assert.Equal(1, pipeline.Single(stage => stage.Contains("$sample"))["$sample"]["size"].ToInt32());
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task SharedGamesIncludeVerifiedDiscountsWithinTheBuyerLimit(int maxBuyers, bool twoPlayers)
    {
        var participants = twoPlayers ? new[] { SteamId, SecondSteamId } :
            new[] { SteamId, SecondSteamId, "76561198000000003" };
        var ownerIds = maxBuyers == 0 ? participants : [SteamId, "76561198000000004"];
        EndpointHost.Find(_host.Mappings, participants.Select(id => new UserMapping { SteamId = id, Username = id }).ToArray());
        EndpointHost.Find(_host.Games, new GameDetails
        {
            Appid = 42, OwnedBy = new() { SteamId = [.. ownerIds] }, PartyPlay = new(2, 4, false),
            PriceObservation = new(PriceObservation.Priced, "us", DateTime.UtcNow),
            PriceOverview = new() { Currency = "USD", DiscountPercent = 20, Final = 1500 }
        });

        using var client = await _host.ClientAsync(Actor.Bot);
        using var response = await client.PostAsJsonAsync("/api/game-lookup/shared", new { participants, maxBuyers });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        var game = Assert.Single(result.GetProperty("games").EnumerateArray());
        Assert.Equal(participants.Except(ownerIds), game.GetProperty("missingSteamIds").EnumerateArray().Select(id => id.GetString()));

        var lookup = Assert.Single(_host.Games.Invocations, call => call.Method.Name == "FindAsync");
        var filter = ((FilterDefinition<GameDetails>)lookup.Arguments[0]).Render(EndpointHost.RenderArgs(_host.Games));
        Assert.Contains("partyPlay.mod.maxPlayers", filter.ToString());
        Assert.Contains("partyPlay.minPlayers", filter.ToString());
        Assert.Null(((FindOptions<GameDetails, GameDetails>)lookup.Arguments[1]).Limit);
    }

    [Fact]
    public async Task SharedGamesCountUnlinkedPlayersAndCanUseOneCopy()
    {
        var participants = Enumerable.Range(1, 9).Select(value => value.ToString()).ToArray();
        EndpointHost.Find(_host.Mappings, new UserMapping { SteamId = SteamId, Username = "Host", DiscordId = "1" });
        EndpointHost.Find(_host.Games, new GameDetails
        {
            Name = "Party Game", OwnedBy = new() { SteamId = [SteamId] }, PartyPlay = new(3, 10, true)
        });

        using var client = await _host.ClientAsync(Actor.Bot);
        using var response = await client.PostAsJsonAsync("/api/game-lookup/shared", new { participants, discordIds = true });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(9, result.GetProperty("partySize").GetInt32());
        Assert.Equal(8, result.GetProperty("unresolved").GetArrayLength());
        var game = Assert.Single(result.GetProperty("games").EnumerateArray());
        Assert.Equal(SteamId, game.GetProperty("hostSteamId").GetString());
        Assert.Equal(0, game.GetProperty("missingSteamIds").GetArrayLength());

        var lookup = Assert.Single(_host.Games.Invocations, call => call.Method.Name == "FindAsync");
        var filter = ((FilterDefinition<GameDetails>)lookup.Arguments[0]).Render(EndpointHost.RenderArgs(_host.Games));
        Assert.Contains("partyPlay.mod.maxPlayers", filter.ToString());
        Assert.Contains("partyPlay.minPlayers", filter.ToString());
        Assert.Null(((FindOptions<GameDetails, GameDetails>)lookup.Arguments[1]).Limit);
    }

    [Theory]
    [InlineData(0, 4)]
    [InlineData(2, 2)]
    public async Task SharedGamesCanFindEnoughOwnersForASubgroup(int maxBuyers, int expectedOwners)
    {
        var participants = Enumerable.Range(1, 9).Select(index => (76561198000000000L + index).ToString()).ToArray();
        EndpointHost.Find(_host.Mappings, participants.Take(7).Select(id => new UserMapping { SteamId = id, Username = id }).ToArray());
        EndpointHost.Find(_host.Games, new GameDetails
        {
            Appid = 42, OwnedBy = new() { SteamId = [.. participants.Take(expectedOwners)] }, PartyPlay = new(2, 4, false),
            PriceObservation = new(PriceObservation.Priced, "us", DateTime.UtcNow),
            PriceOverview = new() { Currency = "USD", DiscountPercent = 20, Final = 1500 }
        });
        using var client = await _host.ClientAsync(Actor.Bot);
        using var invalid = await client.PostAsJsonAsync("/api/game-lookup/shared", new { participants, partySize = 10 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var response = await client.PostAsJsonAsync("/api/game-lookup/shared", new { participants, partySize = 4, maxBuyers });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(9, result.GetProperty("partySize").GetInt32());
        Assert.Equal(4, result.GetProperty("targetSize").GetInt32());
        var game = Assert.Single(result.GetProperty("games").EnumerateArray());
        Assert.Equal(expectedOwners, game.GetProperty("ownerSteamIds").GetArrayLength());
        Assert.Equal(4 - expectedOwners, game.GetProperty("buyersNeeded").GetInt32());
        Assert.Equal(0, game.GetProperty("missingSteamIds").GetArrayLength());

        var lookup = Assert.Single(_host.Games.Invocations, call => call.Method.Name == "FindAsync");
        var filter = ((FilterDefinition<GameDetails>)lookup.Arguments[0]).Render(EndpointHost.RenderArgs(_host.Games));
        Assert.Contains("partyPlay.mod.maxPlayers", filter.ToString());
        Assert.Contains("partyPlay.minPlayers", filter.ToString());
        Assert.Null(((FindOptions<GameDetails, GameDetails>)lookup.Arguments[1]).Limit);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedGamesIncludeFreeSteamGamesWithoutOwnersOrLinkedAccounts(bool verified)
    {
        var participants = new[] { "1", "2", "3", "4", "5" };
        EndpointHost.Find(_host.Games, new GameDetails
        {
            Appid = 730, PartyPlay = new(2, 5, false), IsFree = !verified,
            PriceObservation = verified ? new PriceObservation(PriceObservation.Free, "us", DateTime.UtcNow) : null
        });
        using var client = await _host.ClientAsync(Actor.Bot);
        using var response = await client.PostAsJsonAsync("/api/game-lookup/shared", new { participants, discordIds = true, maxBuyers = 0 });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, result.GetProperty("users").GetArrayLength());
        var game = Assert.Single(result.GetProperty("games").EnumerateArray());
        Assert.True(game.GetProperty("freeToClaim").GetBoolean());
        Assert.Equal(0, game.GetProperty("buyersNeeded").GetInt32());
        Assert.Equal(0, game.GetProperty("missingSteamIds").GetArrayLength());

        var lookup = Assert.Single(_host.Games.Invocations, call => call.Method.Name == "FindAsync");
        var filter = ((FilterDefinition<GameDetails>)lookup.Arguments[0]).Render(EndpointHost.RenderArgs(_host.Games));
        Assert.Contains("partyPlay.mod.maxPlayers", filter.ToString());
        Assert.Contains("partyPlay.minPlayers", filter.ToString());
        Assert.Null(((FindOptions<GameDetails, GameDetails>)lookup.Arguments[1]).Limit);
    }

    [Fact]
    public async Task AdminCanSetAndClearValidatedPartySettings()
    {
        _host.Games.Setup(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<GameDetails>>(),
            It.IsAny<UpdateDefinition<GameDetails>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));
        using var client = await _host.ClientAsync(Actor.Admin);
        var id = ObjectId.GenerateNewId();
        var path = $"/api/Games/by-id/{id}/party-play";
        using var invalid = await client.PostAsJsonAsync(path, new { expectedRevision = 0, partyPlay = new PartyPlay(9, 4, false) });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var invalidMod = await client.PostAsJsonAsync(path, new { expectedRevision = 0, partyPlay = new PartyPlay(3, 4, true, new(4, true)) });
        Assert.Equal(HttpStatusCode.BadRequest, invalidMod.StatusCode);
        foreach (var versions in new PartyFreeVersion[][]
        {
            [new("itch.io"), new("ITCH")], [new(" ")], [new("PS")],
            [new("itch", AdFreePrice: "1.99 USD")], [new("itch", Systems: ["Unknown"])], [null!]
        })
        {
            using var badVersion = await client.PostAsJsonAsync(path, new { expectedRevision = 0,
                partyPlay = new PartyPlay(3, 4, false) { Stores = ["Steam", "itch"], FreeVersions = versions } });
            Assert.Equal(HttpStatusCode.BadRequest, badVersion.StatusCode);
        }
        using var saved = await client.PostAsJsonAsync(path, new { expectedRevision = 0,
            partyPlay = new PartyPlay(3, 4, true, new(10, false))
            {
                Stores = ["Steam", "itch", "ITCH.IO"], FreeVersions = [new("Itch", true, " 1.99 USD ")]
            }
        });
        Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        using var cleared = await client.PostAsJsonAsync(path, new { expectedRevision = 1, partyPlay = (PartyPlay?)null });
        Assert.Equal(HttpStatusCode.NoContent, cleared.StatusCode);

        var renderArgs = EndpointHost.RenderArgs(_host.Games);
        var writes = _host.Games.Invocations.Where(call => call.Method.Name == "UpdateOneAsync").ToArray();
        Assert.Equal(2, writes.Length);
        Assert.All(writes, call => Assert.Equal(id,
            ((FilterDefinition<GameDetails>)call.Arguments[0]).Render(renderArgs)["_id"]));
        Assert.Equal(1L, ((FilterDefinition<GameDetails>)writes[1].Arguments[0]).Render(renderArgs)["editRevision"]);
        var set = ((UpdateDefinition<GameDetails>)writes[0].Arguments[1]).Render(renderArgs);
        var settings = set["$set"]["partyPlay"];
        Assert.Equal(4, settings["maxPlayers"]);
        Assert.Equal(new BsonArray { "Steam", "itch.io" }, settings["stores"]);
        Assert.Equal("itch.io", settings["freeVersions"][0]["store"]);
        Assert.Equal("1.99 USD", settings["freeVersions"][0]["adFreePrice"]);
        Assert.Equal(new BsonDocument { { "maxPlayers", 10 }, { "allPlayers", false } }, settings["mod"]);
        var unset = ((UpdateDefinition<GameDetails>)writes[1].Arguments[1]).Render(renderArgs);
        Assert.True(unset["$unset"].AsBsonDocument.Contains("partyPlay"));
    }

    [Theory]
    [InlineAutoData("name")]
    [InlineAutoData("discord")]
    public async Task OwnerEndpointsOmitOrIncludeDiscordIdentityByAudience(string label, Guid seed)
    {
        var mapping = new UserMapping { SteamId = SteamId, Username = $"{label} {seed} [名]", DiscordId = "123456" };
        EndpointHost.Find(_host.Mappings, mapping);
        using var anon = await _host.ClientAsync(Actor.Anonymous);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/catalog/owners")).StatusCode);
        using var member = await _host.ClientAsync(Actor.Member);
        var publicOwners = await member.GetFromJsonAsync<JsonElement[]>("/api/catalog/owners");
        Assert.False(Assert.Single(publicOwners!).TryGetProperty("discordId", out _));
        using var bot = await _host.ClientAsync(Actor.Bot);
        var accounts = await bot.GetFromJsonAsync<JsonElement[]>("/api/Games/get-all-usernames");
        Assert.Equal(mapping.DiscordId, Assert.Single(accounts!).GetProperty("discordId").GetString());
        using var names = await bot.PostAsJsonAsync("/api/Games/get-usernames", new[] { SteamId, SteamId, SecondSteamId });
        Assert.Equal(HttpStatusCode.OK, names.StatusCode);
        var lookup = await names.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, lookup.EnumerateObject().Count());
        Assert.Equal(mapping.Username, lookup.GetProperty(SteamId).GetProperty("username").GetString());
        Assert.Equal("Unknown User", lookup.GetProperty(SecondSteamId).GetProperty("username").GetString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(500)]
    [InlineData(501)]
    public async Task UsernameBatchEnforcesLimitBeforeDeduplicating(int count)
    {
        using var client = await _host.ClientAsync(Actor.Admin);
        using var response = await client.PostAsJsonAsync("/api/Games/get-usernames", Enumerable.Repeat(SteamId, count));
        Assert.Equal(count <= 500 ? HttpStatusCode.OK : HttpStatusCode.BadRequest, response.StatusCode);
        if (count > 500) Assert.Empty(_host.Mappings.Invocations);
    }

    [Theory]
    [InlineAutoData("")]
    [InlineAutoData(" ")]
    [InlineAutoData("7656119800000000")]
    [InlineAutoData("７6561198000000001")]
    [InlineAutoData("76561198000000001,invalid")]
    public async Task BothLibraryRoutesRejectInvalidSteamIdsWithoutExternalWork(string steamIds, Guid correlation)
    {
        using var client = await _host.ClientAsync(Actor.Admin);
        foreach (var route in new[] { "start-update", "update-owned-games" })
        {
            using var response = await client.PostAsJsonAsync($"/api/Games/{route}?trace={correlation}", steamIds);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest,
                $"{route} returned {response.StatusCode} for {JsonSerializer.Serialize(steamIds)}");
        }
        Assert.Empty(_host.SteamRequests);
        Assert.Empty(_host.Jobs.Invocations);
    }

    [Fact]
    public async Task UsernameBatchRejectsNullEntries()
    {
        using var client = await _host.ClientAsync(Actor.Admin);
        using var response = await client.PostAsJsonAsync("/api/Games/get-usernames", new[] { SteamId, null });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_host.Mappings.Invocations);
    }

    [Theory]
    [InlineAutoData(0)]
    [InlineAutoData(-1)]
    [InlineAutoData(int.MinValue)]
    public async Task BothLibraryRoutesRejectNonPositiveAppIds(int appId, int validAppId)
    {
        using var client = await _host.ClientAsync(Actor.Admin);
        foreach (var route in new[] { "start-update", "update-owned-games" })
        {
            using var response = await client.PostAsJsonAsync(
                $"/api/Games/{route}?appIdsToUpdate={validAppId}&appIdsToUpdate={appId}", SteamId);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.Empty(_host.SteamRequests);
        Assert.Empty(_host.Jobs.Invocations);
    }

    [Theory]
    [InlineAutoData(1, true)]
    [InlineAutoData(500, false)]
    [InlineAutoData(0, false)]
    [InlineAutoData(501, false)]
    [InlineAutoData(int.MinValue, false)]
    [InlineAutoData(int.MaxValue, false)]
    public async Task BothPriceRoutesEnforceBatchBounds(int batch, bool useString, Guid correlation)
    {
        using var client = await _host.ClientAsync(Actor.Admin);
        using var legacy = await client.PostAsync($"/api/Games/start-price-update?batchSize={batch}", null);
        using var modern = await client.PostAsJsonAsync("/api/update-jobs", new
        {
            kind = "prices", batchSize = useString ? (object)batch.ToString() : batch, trace = correlation
        });
        if (batch is < 1 or > 500)
        {
            Assert.Equal(HttpStatusCode.BadRequest, legacy.StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, modern.StatusCode);
            Assert.Empty(_host.Jobs.Invocations);
            return;
        }
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, modern.StatusCode);
        _host.Jobs.Verify(collection => collection.InsertOneAsync(
            It.Is<UpdateJob>(job => job.Kind == UpdateJobKind.Prices && job.BatchSize == batch && job.ActiveKey != null),
            It.IsAny<InsertOneOptions>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public async Task ModernAndLegacyLibraryRequestsQueueEquivalentCanonicalJobs(bool overrideExisting, int appId)
    {
        using var client = await _host.ClientAsync(Actor.Admin);
        var ids = new[] { $" {SecondSteamId} ", SteamId, SteamId };
        using var modern = await client.PostAsJsonAsync("/api/update-jobs", new
        {
            kind = "libraries", steamIds = ids, appIds = new[] { appId + 1, appId, appId }, overrideExisting
        });
        using var legacy = await client.PostAsJsonAsync(
            $"/api/Games/start-update?appIdsToUpdate={appId + 1}&appIdsToUpdate={appId}&overrideExisting={overrideExisting}",
            string.Join(',', ids));
        Assert.Equal(HttpStatusCode.Accepted, modern.StatusCode);
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
        var queued = _host.Jobs.Invocations.Where(call => call.Method.Name == "InsertOneAsync")
            .Select(call => (UpdateJob)call.Arguments[0]).ToArray();
        Assert.Equal(2, queued.Length);
        Assert.Equal(queued[0].ActiveKey, queued[1].ActiveKey);
        Assert.All(queued, job =>
        {
            Assert.Equal(UpdateJobKind.Libraries, job.Kind);
            Assert.Equal($"{SteamId},{SecondSteamId}", job.SteamIds);
            Assert.Equal(new[] { appId, appId + 1 }, job.AppIds);
            Assert.Equal(overrideExisting, job.OverrideExisting);
        });
        Assert.EndsWith($"/api/update-jobs/{queued[0].Id}", modern.Headers.Location?.ToString());
    }

    [Theory]
    [InlineAutoData("""{"kind":"metadata","appIds":[0]}""")]
    [InlineAutoData("""{"kind":"metadata","appIds":[1,2]}""")]
    [InlineAutoData("""{"kind":"libraries","steamIds":[]}""")]
    [InlineAutoData("""{"kind":"libraries","steamIds":["76561198000000001"],"appIds":[-1]}""")]
    [InlineAutoData("""{"kind":"Prices","batchSize":12}""")]
    [InlineAutoData("{}")]
    public async Task InvalidJobsAreNeverQueued(string body, Guid trace)
    {
        using var client = await _host.ClientAsync(Actor.Admin);
        using var response = await EndpointContractTests.Send(client, "POST", $"/api/update-jobs?trace={trace}", body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_host.Jobs.Invocations);
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task BothJobStatusContractsHandlePendingAndCompletedResults(bool finished, Guid id)
    {
        EndpointHost.Find(_host.Jobs, new UpdateJob
        {
            Id = id.ToString(), Progress = new() { Phase = finished ? "Completed" : "Queued", Progress = finished ? 100 : 0 },
            ResultJson = finished ? """{"updatedGamesCount":5}""" : null
        });
        using var client = await _host.ClientAsync(Actor.Admin);
        using var status = await client.GetAsync($"/api/update-jobs/{id}");
        Assert.True(status.Headers.CacheControl?.NoStore);
        var modern = await status.Content.ReadFromJsonAsync<JsonElement>();
        var legacy = await client.GetFromJsonAsync<JsonElement>($"/api/Games/update-progress/{id}");
        Assert.Equal(finished ? 100 : 0, modern.GetProperty("progress").GetInt32());
        Assert.Equal(modern.GetProperty("phase").GetString(), legacy.GetProperty("phase").GetString());
        using var result = await client.GetAsync($"/api/Games/update-result/{id}");
        Assert.Equal(finished ? HttpStatusCode.OK : HttpStatusCode.NotFound, result.StatusCode);
        if (finished) Assert.Equal(5, modern.GetProperty("result").GetProperty("updatedGamesCount").GetInt32());
        else Assert.Equal(JsonValueKind.Null, modern.GetProperty("result").ValueKind);
    }

    [Theory]
    [InlineAutoData(80, 100, 200)]
    [InlineAutoData(81, 1, 400)]
    [InlineAutoData(8, 101, 400)]
    public async Task SharedLookupChecksLengthAfterTrimmingAndDeduplicating(int length, int count, int expected, Guid suffix)
    {
        var participants = Enumerable.Range(0, count)
            .Select(index => (string?)(" " + (index.ToString("D3") + suffix.ToString("N"))
                .PadRight(length, 'X')[..length] + " "))
            .ToList();
        participants.AddRange([participants[0]!.ToLowerInvariant(), null, " "]);
        using var client = await _host.ClientAsync(Actor.Bot);
        using var response = await client.PostAsJsonAsync("/api/game-lookup/shared",
            new { participants, limit = int.MinValue, discordIds = false });
        Assert.Equal(expected, (int)response.StatusCode);
        if (expected == 200)
        {
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(count, result.GetProperty("unresolved").GetArrayLength());
            Assert.Equal(0, result.GetProperty("total").GetInt32());
        }
    }

    [Theory]
    [InlineAutoData(200, 404)]
    [InlineAutoData(201, 400)]
    public async Task NameLookupChecksBoundaryAndEscapesSearch(int length, int expected, Guid suffix)
    {
        var search = ($"[.]+{suffix}").PadRight(length, 'a');
        using var client = await _host.ClientAsync(Actor.Bot);
        using var response = await client.GetAsync($"/api/game-lookup?name={Uri.EscapeDataString(search)}");
        Assert.Equal(expected, (int)response.StatusCode);
        if (expected == 400) Assert.Empty(_host.Games.Invocations);
        else
        {
            var finds = _host.Games.Invocations.Where(call => call.Method.Name == "FindAsync").ToArray();
            Assert.Equal(2, finds.Length);
            Assert.Single(_host.Games.Invocations, call => call.Method.Name == "AggregateAsync");
            foreach (var (find, field) in finds.Zip(new[] { "name", "searchAliases" }))
            {
                var filter = (FilterDefinition<GameDetails>)find.Arguments[0];
                Assert.Equal("^" + System.Text.RegularExpressions.Regex.Escape(search) + "$",
                    filter.Render(EndpointHost.RenderArgs(_host.Games))[field].AsBsonRegularExpression.Pattern);
            }
        }
    }

    public void Dispose() => _host.Dispose();

    private static IEnumerable<BsonElement> Conjuncts(BsonDocument filter) =>
        filter.Elements.SelectMany(element => element.Name == "$and"
            ? element.Value.AsBsonArray.SelectMany(clause => Conjuncts(clause.AsBsonDocument))
            : [element]);

    private static IReadOnlyList<BsonDocument> Pipeline(Mock<IMongoCollection<GameDetails>> collection) =>
        collection.Invocations.Where(call => call.Method.Name == "AggregateAsync")
            .Select(call => call.Arguments[0]).OfType<PipelineDefinition<GameDetails, CatalogCard>>()
            .Select(pipeline => pipeline.Render(EndpointHost.RenderArgs(collection)).Documents)
            .Single().ToList();
}
