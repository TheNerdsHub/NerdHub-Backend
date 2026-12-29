using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AutoFixture.Xunit2;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Connections;
using Moq;
using NerdHub.Models;
using SkiaSharp;

namespace NerdHub.Tests.Endpoints;

public sealed class EndpointPersistenceTests : IDisposable
{
    private const string SteamId = "76561198000000001";
    private readonly EndpointHost _host = new();

    [Fact]
    public async Task DeletingABracketOnlyRemovesItsOwnPickSheets()
    {
        const string id = "0123456789abcdef01234567";
        EndpointHost.Delete(_host.Brackets, 1);
        EndpointHost.Delete(_host.Picks, 2);
        using var admin = await _host.ClientAsync(Actor.Admin);
        using var response = await admin.DeleteAsync("/api/brackets/" + id);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var filter = (FilterDefinition<BracketPicks>)_host.Picks.Invocations
            .Single(call => call.Method.Name == "DeleteManyAsync").Arguments[0];
        var prefix = filter.Render(EndpointHost.RenderArgs(_host.Picks))["_id"].AsBsonRegularExpression;
        Assert.StartsWith("^" + id + ":", prefix.Pattern);
    }

    [Fact]
    public async Task ManualGamePersistsOwnersAndServesAResizedCoverByObjectId()
    {
        EndpointHost.Find(_host.Mappings, new UserMapping { SteamId = SteamId, Username = "Linked player" });
        using var admin = await _host.ClientAsync(Actor.Admin);
        using var bitmap = new SKBitmap(1600, 800);
        bitmap.Erase(SKColors.CadetBlue);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        using var form = new MultipartFormDataContent
        {
            { new StringContent("  Emulated game  "), "Name" },
            { new StringContent("Nintendo 64"), "Platform" },
            { new StringContent("Plain text <example>"), "Description" },
            { new StringContent(SteamId), "Owners[0].SteamId" },
            { new StringContent("120"), "Owners[0].PlaytimeMinutes" },
            { new StringContent("Local player"), "Owners[1].Name" },
            { new StringContent("35"), "Owners[1].PlaytimeMinutes" },
            { new StringContent("Other owner"), "Owners[2].Name" },
            { new ByteArrayContent(png.ToArray()), "Cover", "cover.png" }
        };
        using var response = await admin.PostAsync("/api/Games/manual", form);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        var saved = (GameDetails)Assert.Single(_host.Games.Invocations, call => call.Method.Name == "InsertOneAsync").Arguments[0];
        Assert.Equal(saved.Id.ToString(), payload.GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, payload.GetProperty("appid").ValueKind);
        Assert.False(payload.TryGetProperty("manualCover", out _));
        Assert.False(saved.ToBsonDocument().Contains("appid"));
        Assert.Equal("Emulated game", saved.Name);
        Assert.Equal("Nintendo 64", saved.PlatformName);
        Assert.Equal("Plain text <example>", saved.ShortDescription);
        Assert.Equal(SteamId, Assert.Single(saved.OwnedBy!.SteamId!));
        Assert.Equal(155, saved.TotalPlaytimeMinutes);
        Assert.Null(saved.ManualOwners!.Single(owner => owner.Name == "Other owner").PlaytimeMinutes);

        EndpointHost.Find(_host.Games, saved);
        EndpointHost.Find<GameDetails, byte[]?>(_host.Games, saved.ManualCover);
        using var guest = await _host.ClientAsync(Actor.Anonymous);
        using var detail = await guest.GetAsync(response.Headers.Location);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        using var image = await guest.GetAsync(saved.HeaderImage);
        Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        Assert.Equal("image/webp", image.Content.Headers.ContentType!.MediaType);
        Assert.True(image.Headers.CacheControl!.Public);
        using var codec = SKCodec.Create(new MemoryStream(await image.Content.ReadAsByteArrayAsync()));
        Assert.Equal(SKEncodedImageFormat.Webp, codec.EncodedFormat);
        Assert.Equal(1280, codec.Info.Width);
        Assert.Equal(640, codec.Info.Height);
    }

    [Fact]
    public async Task AFileWithAnImageExtensionMustDecodeBeforeTheGameIsSaved()
    {
        using var admin = await _host.ClientAsync(Actor.Admin);
        using var form = new MultipartFormDataContent
        {
            { new StringContent("Game"), "Name" },
            { new StringContent("Arcade"), "Platform" },
            { new StringContent("Not a picture"), "Cover", "cover.png" }
        };
        using var response = await admin.PostAsync("/api/Games/manual", form);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        _host.Games.Verify(collection => collection.InsertOneAsync(It.IsAny<GameDetails>(),
            It.IsAny<InsertOneOptions>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineAutoData(-1, 0)]
    [InlineAutoData(0, 0)]
    [InlineAutoData(2, 48)]
    [InlineAutoData(int.MaxValue, int.MaxValue)]
    public async Task QuotePagePreservesRepeatedFiltersAndConvertsDateOffsets(int page, int skip, Guid tag)
    {
        using var client = await _host.ClientAsync(Actor.Bot);
        var path = $"/api/Quotes/page?guildId=71&page={page}&sort=submitter&descending=false&search={tag}" +
            "&persons=Alice&persons=Bob&submitters=Carol&channels=lounge" +
            "&from=2024-02-29T02%3A00%3A00%2B02%3A00&before=2024-02-29T15%3A00%3A00-05%3A00";
        var response = await client.GetFromJsonAsync<PageResult<Quote>>(path);
        Assert.Equal(0, response!.Total);
        Assert.False(response.HasMore);
        var find = Assert.Single(_host.Quotes.Invocations, call => call.Method.Name == "FindAsync");
        var rendered = ((FilterDefinition<Quote>)find.Arguments[0]).Render(EndpointHost.RenderArgs(_host.Quotes));
        Assert.True(rendered["archived"]["$ne"].AsBoolean);
        Assert.Equal(new BsonArray(new[] { new BsonRegularExpression(@"\AAlice\z", "i"),
            new BsonRegularExpression(@"\ABob\z", "i") }), rendered["quotedPersons"]["$in"]);
        Assert.Equal("Carol", rendered["submitter"]["$in"].AsBsonArray[0].AsString);
        Assert.Equal("lounge", rendered["channelName"]["$in"].AsBsonArray[0].AsString);
        Assert.Equal(new DateTime(2024, 2, 29, 0, 0, 0, DateTimeKind.Utc), rendered["timestamp"]["$gte"].ToUniversalTime());
        Assert.Equal(new DateTime(2024, 2, 29, 20, 0, 0, DateTimeKind.Utc), rendered["timestamp"]["$lt"].ToUniversalTime());
        var options = (FindOptions<Quote, Quote>)find.Arguments[1];
        Assert.Equal(skip, options.Skip);
        Assert.Equal(QuoteQuery.PageSize + 1, options.Limit);
        Assert.Equal(new BsonDocument { { "submitter", 1 }, { "_id", 1 } },
            options.Sort.Render(EndpointHost.RenderArgs(_host.Quotes)));
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task QuotePersonSortUsesProjectionWithoutExposingInternalFields(bool includeTotal, Guid tag)
    {
        var quotes = Enumerable.Range(0, QuoteQuery.PageSize + 1)
            .Select(index => new Quote { QuoteText = $"{tag} no. {index}", QuotedPersons = ["Alice", "Bob"] }).ToArray();
        EndpointHost.Aggregate(_host.Quotes, quotes);
        using var client = await _host.ClientAsync(Actor.Bot);
        var response = await client.GetFromJsonAsync<JsonElement>($"/api/Quotes/page?guildId=71&sort=quotedPersons&includeTotal={includeTotal}");
        Assert.Equal(QuoteQuery.PageSize, response.GetProperty("items").GetArrayLength());
        Assert.True(response.GetProperty("hasMore").GetBoolean());
        Assert.Equal(includeTotal ? JsonValueKind.Number : JsonValueKind.Null, response.GetProperty("total").ValueKind);
        Assert.False(response.GetProperty("items")[0].TryGetProperty("firstPerson", out _));
        var aggregate = Assert.Single(_host.Quotes.Invocations, call => call.Method.Name == "AggregateAsync");
        var pipeline = ((PipelineDefinition<Quote, Quote>)aggregate.Arguments[0])
            .Render(EndpointHost.RenderArgs(_host.Quotes)).Documents;
        Assert.Equal(-1, pipeline.Single(stage => stage.Contains("$sort"))["$sort"]["firstPerson"].AsInt32);
        Assert.Equal("firstPerson", pipeline[^1]["$unset"].AsString);
    }

    [Theory]
    [InlineAutoData(true, false)]
    [InlineAutoData(true, true)]
    [InlineAutoData(false, false)]
    public async Task QuoteCreationKeepsOnlyTrustedPastTimestampsAndDeduplicates(bool bot, bool future, Guid messageId)
    {
        using var client = await _host.ClientAsync(bot ? Actor.Bot : Actor.Admin);
        var requestedTime = future ? DateTime.UtcNow.AddDays(1) : new DateTime(2004, 2, 29, 12, 0, 0, DateTimeKind.Utc);
        var payload = new Quote
        {
            Id = "unused-client-id", QuoteText = $" \"{messageId}\" — 测试 📝 ", QuotedPersons = ["A", "B"],
            GuildId = bot ? "71" : null, MessageId = messageId.ToString(), Timestamp = requestedTime,
        };
        var before = DateTime.UtcNow;
        using var created = await client.PostAsJsonAsync("/api/Quotes", payload);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var saved = (await created.Content.ReadFromJsonAsync<Quote>())!;
        Assert.True(ObjectId.TryParse(saved.Id, out _));
        Assert.Equal(payload.QuoteText, saved.QuoteText);
        Assert.Equal(payload.QuotedPersons, saved.QuotedPersons);
        Assert.InRange(saved.IngestedAt!.Value, before, DateTime.UtcNow);
        if (bot && !future) Assert.Equal(requestedTime, saved.Timestamp);
        else Assert.Equal(saved.IngestedAt, saved.Timestamp);

        EndpointHost.Find(_host.Quotes, saved);
        payload.QuoteText = "Different text with the same message ID";
        using var repeated = await client.PostAsJsonAsync("/api/Quotes", payload);
        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        Assert.Equal(saved.Id, (await repeated.Content.ReadFromJsonAsync<Quote>())!.Id);
        _host.Quotes.Verify(collection => collection.InsertOneAsync(It.IsAny<Quote>(), It.IsAny<InsertOneOptions>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RetryingArchivedMessageDoesNotReturnItsContentOrRecreateIt()
    {
        var hidden = new Quote { Archived = true, GuildId = "71", MessageId = "713", QuoteText = "Hidden" };
        EndpointHost.Find(_host.Quotes, hidden);
        using var bot = await _host.ClientAsync(Actor.Bot);
        using var retry = await bot.PostAsJsonAsync("/api/Quotes", hidden);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Empty(await retry.Content.ReadAsByteArrayAsync());
        _host.Quotes.Verify(collection => collection.InsertOneAsync(It.IsAny<Quote>(), It.IsAny<InsertOneOptions>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task VisibleSelectionUsesThePageFiltersWithoutGroupingOrPaging()
    {
        var ids = Enumerable.Range(0, 133).Select(_ => ObjectId.GenerateNewId().ToString()).ToArray();
        EndpointHost.Find<Quote, string?>(_host.Quotes, ids);
        using var admin = await _host.ClientAsync(Actor.Admin);
        const string query = "?guildId=71&page=2&search=fixture&persons=Alice&persons=Bob&submitters=Carol" +
            "&submitters=Dan&channels=lounge&from=2024-02-29T00:00:00Z&before=2024-03-01T00:00:00Z";
        using var page = await admin.GetAsync("/api/Quotes/page" + query);
        page.EnsureSuccessStatusCode();
        var result = await admin.GetFromJsonAsync<string[]>("/api/Quotes/selection/visible" + query + "&groupBy=quotedPersons");
        Assert.Equal(ids, result);

        var reads = _host.Quotes.Invocations.Where(call => call.Method.Name == "FindAsync").ToArray();
        Assert.Equal(2, reads.Length);
        var args = EndpointHost.RenderArgs(_host.Quotes);
        Assert.Equal(((FilterDefinition<Quote>)reads[0].Arguments[0]).Render(args),
            ((FilterDefinition<Quote>)reads[1].Arguments[0]).Render(args));
        var options = (FindOptions<Quote, string?>)reads[1].Arguments[1];
        Assert.Null(options.Skip);
        Assert.Null(options.Limit);
        Assert.NotNull(options.Projection);
    }

    [Theory]
    [InlineData("quote=invalid")]
    [InlineData("guildId=invalid")]
    [InlineData("groupBy=invalid")]
    public async Task InvalidVisibleSelectionNeverFallsBackToTheWholeLibrary(string query)
    {
        using var admin = await _host.ClientAsync(Actor.Admin);
        using var result = await admin.GetAsync("/api/Quotes/selection/visible?" + query);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Empty(_host.Quotes.Invocations);
    }

    [Fact]
    public async Task SelectingASpeakerReturnsAllMatchingIdsAndTreatsNamesLiterally()
    {
        string[] ids = Enumerable.Range(0, QuoteQuery.PageSize + 3).Select(_ => ObjectId.GenerateNewId().ToString()).ToArray();
        EndpointHost.Find<Quote, string?>(_host.Quotes, ids);
        using var admin = await _host.ClientAsync(Actor.Admin);
        var result = await admin.GetFromJsonAsync<string[]>("/api/Quotes/selection?person=paRker.*&archived=true&guildId=71");
        Assert.Equal(ids, result);
        var find = Assert.Single(_host.Quotes.Invocations, call => call.Method.Name == "FindAsync");
        var filter = ((FilterDefinition<Quote>)find.Arguments[0]).Render(EndpointHost.RenderArgs(_host.Quotes));
        Assert.True(filter["archived"].AsBoolean);
        Assert.Equal("71", filter["guildId"].AsString);
        Assert.Equal(new BsonRegularExpression(@"\ApaRker\.\*\z", "i"), filter["quotedPersons"]["$in"][0]);
        Assert.Null(((FindOptions<Quote, string?>)find.Arguments[1]).Limit);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ArchiveOnlyChangesSelectedIdsInTheRequestedScope(bool archived)
    {
        var id = ObjectId.GenerateNewId();
        using var admin = await _host.ClientAsync(Actor.Admin);
        using var result = await admin.PutAsJsonAsync("/api/Quotes/archive?guildId=71",
            new { ids = new[] { id.ToString(), id.ToString() }, archived });
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal(1, (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("changed").GetInt32());
        var edit = Assert.Single(_host.Quotes.Invocations, call => call.Method.Name == "UpdateManyAsync");
        var args = EndpointHost.RenderArgs(_host.Quotes);
        var filter = ((FilterDefinition<Quote>)edit.Arguments[0]).Render(args);
        Assert.Equal(id, Assert.Single(filter["_id"]["$in"].AsBsonArray).AsObjectId);
        Assert.Equal("71", filter["guildId"].AsString);
        Assert.True(archived ? filter["archived"]["$ne"].AsBoolean : filter["archived"].AsBoolean);
        var update = ((UpdateDefinition<Quote>)edit.Arguments[1]).Render(args);
        Assert.True(update[archived ? "$set" : "$unset"].AsBsonDocument.Contains("archived"));
    }

    [Theory]
    [InlineData("""{"archived":true,"ids":[]}""")]
    [InlineData("""{"archived":true,"ids":["0123456789abcdef01234567","bad"]}""")]
    [InlineData("""{"ids":["0123456789abcdef01234567"]}""")]
    public async Task IncompleteArchiveRequestNeverWrites(string body)
    {
        using var admin = await _host.ClientAsync(Actor.Admin);
        using var result = await EndpointContractTests.Send(admin, "PUT", "/api/Quotes/archive", body);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Empty(_host.Quotes.Invocations);
    }

    [Theory]
    [InlineAutoData("")]
    [InlineAutoData(" \t\r\n")]
    [InlineAutoData("\u00a0\u2003")]
    public async Task BlankQuotesAndInvalidIdsNeverReachMongo(string quoteText, Guid invalidId)
    {
        using var client = await _host.ClientAsync(Actor.Admin);
        using var create = await client.PostAsJsonAsync("/api/Quotes", new { quoteText });
        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);
        using var delete = await client.DeleteAsync($"/api/Quotes/{invalidId}");
        Assert.Equal(HttpStatusCode.BadRequest, delete.StatusCode);
        Assert.Empty(_host.Quotes.Invocations);
    }

    [Theory, AutoData]
    public async Task QuoteSelectionAndDeleteReturnTheExpectedWireShape(Guid value)
    {
        var quote = new Quote { Id = ObjectId.GenerateNewId().ToString(), QuoteText = value.ToString() };
        EndpointHost.Find(_host.Quotes, quote);
        EndpointHost.Find<Quote, string?>(_host.Quotes, quote.Id);
        EndpointHost.Aggregate(_host.Quotes, quote);
        _host.Quotes.Setup(collection => collection.FindOneAndDeleteAsync(
            It.IsAny<FilterDefinition<Quote>>(), It.IsAny<FindOneAndDeleteOptions<Quote, Quote>>(),
            It.IsAny<CancellationToken>())).ReturnsAsync((Quote)quote);
        using var client = await _host.ClientAsync(Actor.Admin);
        var all = await client.GetFromJsonAsync<Quote[]>("/api/Quotes");
        Assert.Equal(quote.Id, Assert.Single(all!).Id);
        foreach (var path in new[] { "/api/Quotes/random", "/api/Quotes/daily" })
            Assert.Equal(quote.Id, (await client.GetFromJsonAsync<Quote>(path))!.Id);
        using var deleted = await client.DeleteAsync($"/api/Quotes/{quote.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Empty(await deleted.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineAutoData(null)]
    [InlineAutoData("single")]
    [InlineAutoData("category")]
    public async Task QuoteCategoryUpsertAndDeletePreserveUnicodeAndLargeSnowflakes(string? channelType, Guid label)
    {
        var category = new QuoteCategory
        {
            Id = ObjectId.GenerateNewId().ToString(), GuildId = "18446744073709551615", CategoryId = "9007199254740993",
            CategoryName = $"archivé-{label}", ChannelType = channelType
        };
        EndpointHost.Find(_host.Categories, category);
        EndpointHost.Delete(_host.Categories, 2);
        _host.Categories.Setup(collection => collection.FindOneAndUpdateAsync(
            It.IsAny<FilterDefinition<QuoteCategory>>(), It.IsAny<UpdateDefinition<QuoteCategory>>(),
            It.IsAny<FindOneAndUpdateOptions<QuoteCategory, QuoteCategory>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(category);

        using var client = await _host.ClientAsync(Actor.Bot);
        using var saved = await client.PostAsJsonAsync("/api/QuoteCategories", category);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var current = await saved.Content.ReadFromJsonAsync<QuoteCategory>();
        Assert.Equal(category.CategoryId, current!.CategoryId);
        Assert.Equal(channelType, current.ChannelType);
        Assert.Equal(category.CategoryName,
            (await client.GetFromJsonAsync<QuoteCategory>($"/api/QuoteCategories/guild/{category.GuildId}"))!.CategoryName);
        using var deletion = await client.DeleteAsync($"/api/QuoteCategories/guild/{category.GuildId}");
        Assert.Equal(HttpStatusCode.NoContent, deletion.StatusCode);
        _host.Categories.Verify(collection => collection.InsertOneAsync(It.IsAny<QuoteCategory>(),
            It.IsAny<InsertOneOptions>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(11000, true, HttpStatusCode.OK)]
    [InlineData(11000, false, HttpStatusCode.InternalServerError)]
    [InlineData(13, true, HttpStatusCode.InternalServerError)]
    public async Task QuoteCategoryRetriesOnlyDuplicateKeysAndRequiresTheSameGuild(
        int code, bool matchingGuild, HttpStatusCode expected)
    {
        var winner = new QuoteCategory
        {
            GuildId = "71", Id = "71".PadLeft(24, '0'), CategoryId = "72", CreatedAt = DateTime.UnixEpoch
        };
        var connection = new ConnectionId(new(new(), new DnsEndPoint("localhost", 27017)));
        var error = new MongoCommandException(connection, "findAndModify failed",
            new BsonDocument("findAndModify", "quote-categories"), new BsonDocument("code", code));
        _host.Categories.SetupSequence(collection => collection.FindOneAndUpdateAsync(
            It.IsAny<FilterDefinition<QuoteCategory>>(), It.IsAny<UpdateDefinition<QuoteCategory>>(),
            It.IsAny<FindOneAndUpdateOptions<QuoteCategory, QuoteCategory>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(error).ReturnsAsync(matchingGuild ? winner : null!);

        using var client = await _host.ClientAsync(Actor.Bot);
        using var response = await client.PostAsJsonAsync("/api/QuoteCategories", new { guildId = "71", categoryId = "73" });
        Assert.Equal(expected, response.StatusCode);
        var writes = _host.Categories.Invocations.Where(call => call.Method.Name == "FindOneAndUpdateAsync").ToArray();
        Assert.Equal(code == 11000 ? 2 : 1, writes.Length);
        Assert.True(((FindOneAndUpdateOptions<QuoteCategory, QuoteCategory>)writes[0].Arguments[2]).IsUpsert);
        if (writes.Length == 1) return;
        var retry = writes[1].Arguments;
        Assert.False((retry[2] as FindOneAndUpdateOptions<QuoteCategory, QuoteCategory>)?.IsUpsert ?? false);
        var filter = ((FilterDefinition<QuoteCategory>)retry[0]).Render(EndpointHost.RenderArgs(_host.Categories));
        Assert.Equal(winner.Id, filter["_id"].AsObjectId.ToString());
        Assert.Equal(winner.GuildId, filter["guildId"].AsString);
        Assert.Same(writes[0].Arguments[1], retry[1]);
        if (!matchingGuild) return;
        var saved = await response.Content.ReadFromJsonAsync<QuoteCategory>();
        Assert.Equal(winner.CreatedAt, saved!.CreatedAt);
        Assert.Equal("73", saved.CategoryId);
    }

    [Theory]
    [InlineAutoData("", "37", "single")]
    [InlineAutoData("12", "", "category")]
    [InlineAutoData("12", "37", "CATEGORY")]
    [InlineAutoData("12", "37", "")]
    public async Task InvalidCategoryDoesNotWrite(string guildId, string categoryId, string channelType, Guid label)
    {
        using var client = await _host.ClientAsync(Actor.Admin);
        using var response = await client.PostAsJsonAsync("/api/QuoteCategories",
            new QuoteCategory { GuildId = guildId, CategoryId = categoryId, ChannelType = channelType, CategoryName = label.ToString() });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_host.Categories.Invocations);
    }

    [Theory]
    [InlineAutoData("LiNuX", "linux", -1, 0)]
    [InlineAutoData("windows", "windows", 11, 1)]
    [InlineAutoData("MAC", "mac", 0, 500)]
    [InlineAutoData("custom", null, 2, -1)]
    public async Task ListAndDetailKeepFiltersAndPlaytimeDistinct(string platform, string? field, int skip, int take, Guid seed)
    {
        var game = new GameDetails
        {
            Appid = 42, Name = seed.ToString(), ShortDescription = "Fixture",
            PlaytimeByUser = new() { [SteamId] = new() { PlaytimeForever = 125 } }
        };
        await ExerciseGameList(game, platform, field, skip, take, seed);
        using var client = await _host.ClientAsync(Actor.Member);
        var detail = await client.GetFromJsonAsync<JsonElement>("/api/Games/42");
        Assert.Equal(game.Name, detail.GetProperty("name").GetString());
        var playtime = await client.GetFromJsonAsync<JsonElement>("/api/Games/42/playtime");
        Assert.Equal(125, playtime.GetProperty("total_playtime_minutes").GetInt32());
        Assert.Equal(JsonValueKind.Null, playtime.GetProperty("last_played_date").ValueKind);
    }

    private async Task ExerciseGameList(GameDetails game, string platform, string? platformField, int skip, int take, Guid seed)
    {
        EndpointHost.Find(_host.Games, game);
        _host.Games.Setup(collection => collection.CountDocumentsAsync(It.IsAny<FilterDefinition<GameDetails>>(),
            It.IsAny<CountOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(19);
        using var client = await _host.ClientAsync(Actor.Admin);
        var genre = $"{seed} (Action) .+";
        using var response = await client.GetAsync(
            $"/api/Games?genre={Uri.EscapeDataString(genre)}&platform={platform}&skip={skip}&take={take}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(skip > 0 || take > 0 ? "19" : "1", response.Headers.GetValues("X-Total-Count").Single());
        var found = await response.Content.ReadFromJsonAsync<JsonElement[]>();
        Assert.Equal(42, Assert.Single(found!).GetProperty("appid").GetInt32());
        var find = Assert.Single(_host.Games.Invocations, call => call.Method.Name == "FindAsync");
        var options = (FindOptions<GameDetails, GameDetails>)find.Arguments[1];
        Assert.Equal(skip > 0 ? skip : null, options.Skip);
        Assert.Equal(take > 0 ? Math.Min(take, 200) : 100, options.Limit);
        var filter = ((FilterDefinition<GameDetails>)find.Arguments[0]).Render(EndpointHost.RenderArgs(_host.Games));
        Assert.Equal("^" + System.Text.RegularExpressions.Regex.Escape(genre) + "$",
            filter["genres"]["$elemMatch"]["description"].AsBsonRegularExpression.Pattern);
        if (platformField is not null) Assert.True(filter[$"platforms.{platformField}"].AsBoolean);
        // An unknown platform cannot silently drop the filter and match the entire library.
        else Assert.Empty(filter["platformName"]["$in"].AsBsonArray);
    }

    [Theory]
    [InlineAutoData(200, 200)]
    [InlineAutoData(403, 502)]
    [InlineAutoData(0, 409)]
    public async Task MetadataRefreshDistinguishesSteamRejectionFromBlocklistAndSavesValidGames(int steamStatus, int expected, int appId)
    {
        if (steamStatus == 0) EndpointHost.Find<BlacklistedAppId, int>(_host.Blacklist, appId);
        _host.SteamResponse = _ => new HttpResponseMessage((HttpStatusCode)steamStatus)
        {
            Content = JsonContent.Create(new Dictionary<int, object>
            {
                [appId] = new { success = true, data = new { name = "Generated game", is_free = true } }
            })
        };
        _host.Games.Setup(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<GameDetails>>(),
            It.IsAny<UpdateDefinition<GameDetails>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));
        using var client = await _host.ClientAsync(Actor.Admin);
        using var response = await client.PostAsync($"/api/Games/update-game-info/{appId}", null);
        Assert.Equal(expected, (int)response.StatusCode);
        if (steamStatus == 0) Assert.Empty(_host.SteamRequests);
        else Assert.Contains($"appids={appId}&l=english&cc=us", Assert.Single(_host.SteamRequests));
        _host.Games.Verify(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<GameDetails>>(),
            It.IsAny<UpdateDefinition<GameDetails>>(), It.Is<UpdateOptions>(options => options.IsUpsert),
            It.IsAny<CancellationToken>()), expected == 200 ? Times.Once() : Times.Never());
    }

    public void Dispose() => _host.Dispose();
}
