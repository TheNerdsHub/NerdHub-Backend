using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Moq;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests.Endpoints;

public sealed class GameMetadataTests
{
    [Theory]
    [InlineData("AppId", "appid")]
    [InlineData("IgdbId", "igdbId")]
    public async Task AddingAProviderIdImportsMetadataWithoutRequiringManualFields(string input, string identity)
    {
        using var igdb = new FixtureIgdb();
        using var host = new EndpointHost(igdb: igdb);
        using var admin = await host.ClientAsync(Actor.Admin);
        host.SteamResponse = _ => new(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"42":{"success":true,"data":{"type":"game","name":"Offline Racer"}}}""")
        };
        host.Games.Setup(collection => collection.FindOneAndUpdateAsync(
                It.IsAny<FilterDefinition<GameDetails>>(), It.IsAny<UpdateDefinition<GameDetails>>(),
                It.IsAny<FindOneAndUpdateOptions<GameDetails, GameDetails>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GameDetails { Name = "Offline Racer" });
        using var form = new MultipartFormDataContent { { new StringContent("42"), input } };

        using var response = await admin.PostAsync("/api/Games/manual", form);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var write = Assert.Single(host.Games.Invocations, call => call.Method.Name == "FindOneAndUpdateAsync");
        var render = EndpointHost.RenderArgs(host.Games);
        Assert.Equal(42, ((FilterDefinition<GameDetails>)write.Arguments[0]).Render(render)[identity].ToInt64());
        var stages = ((UpdateDefinition<GameDetails>)write.Arguments[1]).Render(render).AsBsonArray;
        Assert.Contains(stages, stage => stage["$set"].AsBsonDocument.TryGetValue(identity, out var value) && value.ToInt64() == 42);
        Assert.Contains("Offline Racer", stages.ToString());
        Assert.DoesNotContain(stages, stage => stage["$set"].AsBsonDocument.Contains("manualFields"));
        Assert.True(((FindOneAndUpdateOptions<GameDetails, GameDetails>)write.Arguments[2]).IsUpsert);
    }

    [Fact]
    public void NamedOwnerWritesPreserveOmittedTimesAndReplaceExplicitTotals()
    {
        var result = NerdHub.Controllers.ManualGamesController.AddOwners(
            [new("Åsa", 50), new("Alice", 20)], [new("åSA", null), new("alice", 0), new("$Bob", 12)]);
        Assert.Equal(new ManualGameOwner[] { new("Åsa", 50), new("Alice", 0), new("$Bob", 12) }, result);
    }

    [Fact]
    public async Task EditingNotesStoresLiteralTextWithoutOverridingProviderFields()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        host.Games.Setup(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<GameDetails>>(),
                It.IsAny<UpdateDefinition<GameDetails>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));
        var game = new GameDetails();
        const string instructions = "$HOME/mods\nUse the high resolution texture pack.";
        var path = $"/api/Games/by-id/{game.Id}/details";
        using var saved = await admin.PostAsJsonAsync(path, new { expectedRevision = 0, notes = instructions });
        using var cleared = await admin.PostAsJsonAsync(path, new { expectedRevision = 1, notes = "" });
        Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, cleared.StatusCode);

        var render = EndpointHost.RenderArgs(host.Games);
        var updates = host.Games.Invocations.Where(call => call.Method.Name == "UpdateOneAsync")
            .Select(call => ((UpdateDefinition<GameDetails>)call.Arguments[1]).Render(render).AsBsonArray[0]["$set"])
            .ToArray();
        Assert.Equal(instructions, updates[0]["notes"]["$literal"].AsString);
        Assert.Equal("$$REMOVE", updates[1]["notes"].AsString);
        Assert.All(updates, update => Assert.Equal(3, update.AsBsonDocument.ElementCount));
    }

    [Theory]
    [InlineData("librarySource")]
    [InlineData("platformName")]
    public async Task LabelEditsAndRestoresSnapshotImplicitCopiesInTheSameWrite(string label)
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        host.Games.Setup(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<GameDetails>>(),
                It.IsAny<UpdateDefinition<GameDetails>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));
        var path = $"/api/Games/by-id/{new GameDetails().Id}/details";
        using var edit = await admin.PostAsJsonAsync(path, new Dictionary<string, object>
            { ["expectedRevision"] = 0, [label] = "Xbox" });
        using var restore = await admin.PostAsJsonAsync(path, new { expectedRevision = 1, restoreFields = new[] { label } });
        Assert.Equal(HttpStatusCode.NoContent, edit.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, restore.StatusCode);

        var writes = host.Games.Invocations.Where(call => call.Method.Name == "UpdateOneAsync").ToArray();
        Assert.Equal(2, writes.Length);
        foreach (var write in writes)
        {
            var update = ((UpdateDefinition<GameDetails>)write.Arguments[1]).Render(EndpointHost.RenderArgs(host.Games));
            var fields = Assert.Single(update.AsBsonArray)["$set"].AsBsonDocument;
            Assert.True(fields.Contains(label));
            Assert.False(fields.Contains("ownerLinks"));
            Assert.False(fields.Contains("PlaytimeByUser"));
            var copies = fields["ownedBy"].ToString();
            foreach (var original in new[] { "$ownedBy.libraryOwners", "$ownedBy.steamId", "$$this.platform",
                         "$librarySource", "$appid", "$platformName" })
                Assert.Contains(original, copies);
        }
    }

    [Fact]
    public async Task EditorLinksRequireAnExistingAccountAndADistinctNonemptyPlatform()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        var path = $"/api/Games/by-id/{new GameDetails().Id}/details";
        const string id = "76561198000000001";
        async Task<HttpStatusCode> Edit(params OwnerLink?[] links)
        {
            using var reply = await admin.PostAsJsonAsync(path, new { expectedRevision = 0, ownerLinks = links });
            return reply.StatusCode;
        }
        Assert.Equal(HttpStatusCode.BadRequest, await Edit(new OwnerLink(id, "Epic")));
        EndpointHost.Find(host.Mappings, new UserMapping { SteamId = id, Username = "Alice" });
        Assert.Equal(HttpStatusCode.BadRequest, await Edit(new OwnerLink("invalid", "GOG")));
        Assert.Equal(HttpStatusCode.BadRequest, await Edit(new OwnerLink(id, null)));
        Assert.Equal(HttpStatusCode.BadRequest, await Edit(new OwnerLink(id, "  ")));
        Assert.Equal(HttpStatusCode.BadRequest, await Edit(new OwnerLink(id, new string('x', 81))));
        Assert.Equal(HttpStatusCode.BadRequest, await Edit(new(id, "Epic"), new(id, " epic ")));
        Assert.Equal(HttpStatusCode.BadRequest, await Edit([null]));
        Assert.Equal(HttpStatusCode.BadRequest, await Edit(Enumerable.Range(0, 101)
            .Select(i => new OwnerLink(id, $"Store {i}")).ToArray()));
        Assert.DoesNotContain(host.Games.Invocations, call => call.Method.Name == "UpdateOneAsync");

        host.Games.Setup(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<GameDetails>>(),
                It.IsAny<UpdateDefinition<GameDetails>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));
        Assert.Equal(HttpStatusCode.NoContent, await Edit(new(id, " Epic "), new(id, "$custom")));
        var write = Assert.Single(host.Games.Invocations, call => call.Method.Name == "UpdateOneAsync");
        var update = ((UpdateDefinition<GameDetails>)write.Arguments[1]).Render(EndpointHost.RenderArgs(host.Games));
        var fields = update.AsBsonArray[0]["$set"].AsBsonDocument;
        Assert.Equal("Epic", fields["ownerLinks"]["$literal"][0]["platform"].AsString);
        Assert.Equal("$custom", fields["ownerLinks"]["$literal"][1]["platform"].AsString);
        Assert.False(fields.Contains("PlaytimeByUser"));
        Assert.False(fields.Contains("manualOwners"));
    }

    [Fact]
    public async Task PendingSteamJobOnlyQueuesSelectedPendingApps()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        EndpointHost.Find<GameDetails, int?>(host.Games, 201, 200);
        using var response = await admin.PostAsJsonAsync("/api/Games/metadata/pending-steam", new[] { 201, 200, 200, 202 });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var queued = (UpdateJob)Assert.Single(host.Jobs.Invocations, call => call.Method.Name == "InsertOneAsync").Arguments[0];
        Assert.Equal(UpdateJobKind.PendingMetadata, queued.Kind);
        Assert.Equal(new[] { 200, 201 }, queued.AppIds);
        var read = Assert.Single(host.Games.Invocations, call => call.Method.Name == "FindAsync");
        var filter = ((FilterDefinition<GameDetails>)read.Arguments[0]).Render(EndpointHost.RenderArgs(host.Games));
        Assert.True(filter["needsSteamMetadata"].AsBoolean);
        Assert.Contains("202", filter.ToString());
    }

    [Fact]
    public async Task DeletionStoresThePlayniteIdentityBeforeRemovingTheGame()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        var entry = new GameDetails { Name = "Unmatchable Title", LibrarySource = "GOG", LibraryGameKey = LibraryGame.From("GOG", "1234").Key };
        EndpointHost.Find(host.Games, entry);
        EndpointHost.Delete(host.Games, 1);
        host.ManualBlacklist.Setup(collection => collection.UpdateOneAsync(
                It.IsAny<FilterDefinition<ManualGameBlacklist.Entry>>(), It.IsAny<UpdateDefinition<ManualGameBlacklist.Entry>>(),
                It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(0, 0, "library:3:GOG:1234"));

        using var response = await admin.PostAsync($"/api/Games/metadata/by-id/{entry.Id}/blacklist-and-delete", null);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var blocked = Assert.Single(host.ManualBlacklist.Invocations, call => call.Method.Name == "UpdateOneAsync");
        var filter = ((FilterDefinition<ManualGameBlacklist.Entry>)blocked.Arguments[0]).Render(EndpointHost.RenderArgs(host.ManualBlacklist));
        Assert.Equal("library:3:GOG:1234", filter["_id"].AsString);
        var deleted = Assert.Single(host.Games.Invocations, call => call.Method.Name == "DeleteOneAsync");
        var deleteFilter = ((FilterDefinition<GameDetails>)deleted.Arguments[0]).Render(EndpointHost.RenderArgs(host.Games));
        Assert.Equal(entry.Id, deleteFilter["_id"].AsObjectId);
        Assert.True(deleteFilter["igdbId"].IsBsonNull);
    }

    [Fact]
    public async Task SteamSuggestionsRankExactAndSimilarTitlesAheadOfSequels()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        var game = new GameDetails { Name = "Offline Racer", IgdbId = 42 };
        EndpointHost.Find(host.Games, game);
        host.SteamResponse = _ => new(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"items":[{"id":83,"name":"Offline Racer 2","type":"app"},{"id":82,"name":"Offline Rcaer","type":"app"},
                {"id":81,"name":"Offline Racer™","type":"app"},{"id":80,"name":"Offline Racer","type":"package"}]}
                """)
        };
        var matches = await admin.GetFromJsonAsync<JsonElement>($"/api/Games/metadata/by-id/{game.Id}/steam");
        Assert.Equal(new[] { 81, 82, 83 }, matches.EnumerateArray().Select(item => item.GetProperty("appId").GetInt32()));
        Assert.Equal(new[] { 2, 1, 0 }, matches.EnumerateArray().Select(item => item.GetProperty("similarity").GetInt32()));
        var results = await admin.GetFromJsonAsync<JsonElement>("/api/Games/metadata/steam?title=Offline%20Racer");
        Assert.Equal(new[] { 83, 82, 81 }, results.EnumerateArray().Select(item => item.GetProperty("id").GetInt32()));
    }

    [Fact]
    public async Task IgnoringSteamMatchingOnlyChangesTheSteamReviewQueue()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        var game = new GameDetails { Name = "Offline Racer", IgdbId = 42 };
        host.Games.Setup(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<GameDetails>>(),
            It.IsAny<UpdateDefinition<GameDetails>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));

        using var response = await admin.PostAsync($"/api/Games/metadata/by-id/{game.Id}/ignore-steam-match", null);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        var render = EndpointHost.RenderArgs(host.Games);
        var write = Assert.Single(host.Games.Invocations, call => call.Method.Name == "UpdateOneAsync");
        Assert.Equal(game.Id, ((FilterDefinition<GameDetails>)write.Arguments[0]).Render(render)["_id"].AsObjectId);
        var update = ((UpdateDefinition<GameDetails>)write.Arguments[1]).Render(render);
        Assert.True(update["$set"]["ignoreSteamMatch"].AsBoolean);
        Assert.True(update["$set"]["steamMatchIgnoredAt"].IsBsonDateTime);

        foreach (var queue in new[] { "igdb", "match", "all" })
        {
            using var list = await admin.GetAsync($"/api/Games/metadata/unlinked?queue={queue}");
            list.EnsureSuccessStatusCode();
        }
        var filters = host.Games.Invocations.Where(call => call.Method.Name == "FindAsync")
            .Select(call => ((FilterDefinition<GameDetails>)call.Arguments[0]).Render(render)).ToArray();
        Assert.Equal(3, filters.Length);
        Assert.True(filters[0]["ignoreSteamMatch"]["$ne"].AsBoolean);
        Assert.All(filters.Skip(1), filter => Assert.False(filter.Contains("ignoreSteamMatch")));

        using var restore = await admin.DeleteAsync($"/api/Games/metadata/by-id/{game.Id}/ignore-steam-match");
        Assert.Equal(HttpStatusCode.NoContent, restore.StatusCode);
        var restored = host.Games.Invocations.Last(call => call.Method.Name == "UpdateOneAsync");
        var restoreFields = ((UpdateDefinition<GameDetails>)restored.Arguments[1]).Render(render);
        Assert.False(restoreFields["$set"]["ignoreSteamMatch"].AsBoolean);
        Assert.True(restoreFields["$unset"].AsBsonDocument.Contains("steamMatchIgnoredAt"));
    }

    [Fact]
    public async Task SteamScanOnlyIgnoresConfirmedEmptySearches()
    {
        using var host = new EndpointHost();
        var empty = new GameDetails { Name = "Empty" };
        var matches = new GameDetails { Name = "Matches" };
        var unknown = new GameDetails { Name = "Unknown" };
        EndpointHost.Find(host.Games, empty, matches, unknown);
        host.SteamResponse = uri => new(HttpStatusCode.OK)
        {
            Content = new StringContent(uri.Query switch
            {
                var query when query.Contains("term=Empty", StringComparison.Ordinal) => """{"total":0}""",
                var query when query.Contains("term=Matches", StringComparison.Ordinal) => """{"total":1,"items":[]}""",
                _ => "{}"
            })
        };
        host.Games.Setup(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<GameDetails>>(),
            It.IsAny<UpdateDefinition<GameDetails>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));

        using var scope = host.Services.CreateScope();
        var review = scope.ServiceProvider.GetRequiredService<SteamMatchReview>();
        var reviewResult = await review.Scan("scan", CancellationToken.None);
        Assert.Equal(new SteamMatchReviewResult(3, 1, 1, 1), reviewResult with { FailedGameIds = null });
        Assert.Single(reviewResult.FailedGameIds!);
        var write = Assert.Single(host.Games.Invocations, call => call.Method.Name == "UpdateOneAsync");
        var filter = ((FilterDefinition<GameDetails>)write.Arguments[0]).Render(EndpointHost.RenderArgs(host.Games));
        Assert.Equal(empty.Id, filter["_id"].AsObjectId);
        Assert.True(filter["ignoreSteamMatch"].IsBsonNull);
    }

    [Fact]
    public async Task LinkingSteamUpdatesMetadataOnTheSameGameAndKeepsItsIgdbAndLibraryIdentities()
    {
        using var host = new EndpointHost();
        using var admin = await host.ClientAsync(Actor.Admin);
        var game = new GameDetails { Name = "Offline Racer", IgdbId = 42, LibraryGameKey = "3:GOG:offline-racer" };
        host.Games.Setup(collection => collection.FindAsync(
                It.IsAny<FilterDefinition<GameDetails>>(), It.IsAny<FindOptions<GameDetails, GameDetails>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((FilterDefinition<GameDetails> filter, FindOptions<GameDetails, GameDetails> _, CancellationToken _) =>
                EndpointHost.Cursor(filter.Render(EndpointHost.RenderArgs(host.Games)).Contains("_id") ? [game] : Array.Empty<GameDetails>()));
        host.Games.Setup(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<GameDetails>>(),
            It.IsAny<UpdateDefinition<GameDetails>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));
        host.SteamResponse = _ => new(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"81":{"success":true,"data":{"type":"game","name":"Offline Racer","short_description":"Steam description"}}}""")
        };
        using var response = await admin.PostAsJsonAsync($"/api/Games/metadata/by-id/{game.Id}/steam", new { appId = 81 });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        var write = Assert.Single(host.Games.Invocations, call => call.Method.Name == "UpdateOneAsync");
        var filter = ((FilterDefinition<GameDetails>)write.Arguments[0]).Render(EndpointHost.RenderArgs(host.Games));
        Assert.Equal(game.Id, filter["_id"].AsObjectId);
        Assert.Equal(42, filter["igdbId"].ToInt64());
        var fields = ((UpdateDefinition<GameDetails>)write.Arguments[1]).Render(EndpointHost.RenderArgs(host.Games))
            .AsBsonArray[0]["$set"].AsBsonDocument;
        Assert.Equal(81, fields["appid"].AsInt32);
        Assert.Equal("$$REMOVE", fields["itadId"].AsString);
        Assert.Equal("$$REMOVE", fields["usPrices"].AsString);
        Assert.Equal("Steam description", fields["shortDescription"]["$cond"][1]["$literal"].AsString);
        Assert.Contains("$ownedBy.libraryOwners", fields["ownedBy"].ToString());
        Assert.Contains("$platformName", fields["ownedBy"].ToString());
        Assert.False(fields.Contains("ownerLinks"));
        Assert.False(fields.Contains("igdbId"));
        Assert.False(fields.Contains("libraryGameKey"));
        Assert.False(fields.Contains("PlaytimeByUser"));
        Assert.False((write.Arguments[2] as UpdateOptions)?.IsUpsert ?? false);
    }

    [Fact]
    public async Task AnAdminCanReviewAndLinkMetadataForAnExistingPlayniteGame()
    {
        using var igdb = new FixtureIgdb();
        using var host = new EndpointHost(igdb: igdb);
        using var admin = await host.ClientAsync(Actor.Admin);
        var game = new GameDetails { Name = "Offline Racer", LibrarySource = "GOG", IsPlayniteImport = true };
        EndpointHost.Find(host.Games, game);
        host.Games.Setup(collection => collection.CountDocumentsAsync(It.IsAny<FilterDefinition<GameDetails>>(),
            It.IsAny<CountOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var queue = await admin.GetFromJsonAsync<JsonElement>("/api/Games/metadata/unlinked");
        Assert.True(queue.GetProperty("igdbEnabled").GetBoolean());
        Assert.Equal(game.Id.ToString(), queue.GetProperty("items")[0].GetProperty("id").GetString());
        var list = Assert.Single(host.Games.Invocations, call => call.Method.Name == "FindAsync");
        var unlinked = ((FilterDefinition<GameDetails>)list.Arguments[0]).Render(EndpointHost.RenderArgs(host.Games));
        Assert.Contains(unlinked["$or"].AsBsonArray, clause =>
            clause.AsBsonDocument.TryGetValue("igdbId", out var value) && value.IsBsonNull);
        Assert.Contains("needsSteamMetadata", unlinked.ToString());

        var matches = await admin.GetFromJsonAsync<JsonElement>("/api/Games/metadata/igdb?title=Offline%20Racer");
        Assert.Equal(new long[] { 42, 43, 44, 45, 46, 47 }, matches.EnumerateArray().Select(game => game.GetProperty("id").GetInt64()));
        Assert.Equal(42, matches[0].GetProperty("id").GetInt64());
        Assert.Equal("PC", matches[0].GetProperty("platforms")[0].GetString());
        Assert.Equal(2000, matches[0].GetProperty("year").GetInt32());

        var exact = await admin.GetFromJsonAsync<JsonElement>("/api/Games/metadata/igdb?id=42");
        Assert.Equal(42, Assert.Single(exact.EnumerateArray()).GetProperty("id").GetInt64());
        var missing = await admin.GetFromJsonAsync<JsonElement>("/api/Games/metadata/igdb?id=123456");
        Assert.Empty(missing.EnumerateArray());

        host.Games.Setup(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<GameDetails>>(),
            It.IsAny<UpdateDefinition<GameDetails>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));

        using var response = await admin.PostAsJsonAsync($"/api/Games/metadata/by-id/{game.Id}/igdb", new { igdbId = 42 });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(1, igdb.TokenRequests);
        Assert.Equal(4, igdb.GameRequests.Count);
        Assert.Contains("search \"Offline Racer\";", igdb.GameRequests[0]);
        Assert.Contains("where game_type = 0 & version_parent = null;", igdb.GameRequests[0]);
        Assert.Contains("where id = 42;", igdb.GameRequests[1]);
        Assert.DoesNotContain("search", igdb.GameRequests[1]);
        Assert.Contains("where id = 123456;", igdb.GameRequests[2]);
        Assert.Contains("summary", igdb.GameRequests[3]);

        var write = Assert.Single(host.Games.Invocations, call => call.Method.Name == "UpdateOneAsync");
        var filter = ((FilterDefinition<GameDetails>)write.Arguments[0]).Render(EndpointHost.RenderArgs(host.Games));
        Assert.Equal(game.Id, filter["_id"].AsObjectId);
        Assert.True(filter["igdbId"].IsBsonNull);
        var update = ((UpdateDefinition<GameDetails>)write.Arguments[1]).Render(EndpointHost.RenderArgs(host.Games));
        var fields = update.AsBsonArray[0]["$set"].AsBsonDocument;
        Assert.Equal(42, fields["igdbId"].ToInt64());
        Assert.Equal("$shortDescription", fields["shortDescription"]["$cond"][2].AsString);
        Assert.Equal("$headerImage", fields["headerImage"]["$cond"][2].AsString);
        Assert.Equal("2000-01-01", fields["releaseDate"]["$cond"][1]["$literal"]["date"].AsString);
        Assert.Equal("$name", fields["name"]["$cond"][2].AsString);
        foreach (var listField in new[] { "genres", "developers", "publishers" })
        {
            var conditions = fields[listField]["$cond"][0]["$and"];
            Assert.Contains("$manualFields", conditions[1].ToString());
            var empty = conditions[2]["$in"];
            Assert.Equal("$" + listField, empty[0]["$ifNull"][0].AsString);
            Assert.Empty(empty[1][1].AsBsonArray);
        }
        Assert.False(fields.Contains("ownedBy"));
    }

    [Theory]
    [InlineData("123", false)]
    [InlineData("456", true)]
    public async Task RefreshingTheSameIgdbIdDropsPricesOnlyForAReplacedProduct(string product, bool replaced)
    {
        using var igdb = new FixtureIgdb();
        using var host = new EndpointHost(igdb: igdb);
        using var admin = await host.ClientAsync(Actor.Admin);
        var game = new GameDetails
        {
            IgdbId = 42, EditRevision = 1, ItadId = "old-price-id",
            Storefronts = [new("GOG", product, null, 2) { StoreId = "gog", ProviderSource = "GOG" }],
            StorefrontsCheckedAt = DateTime.UnixEpoch, UsPrices = new(DateTime.UnixEpoch, false, [])
        };
        EndpointHost.Find(host.Games, game);
        host.Games.Setup(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<GameDetails>>(),
                It.IsAny<UpdateDefinition<GameDetails>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));
        var target = $"/api/Games/metadata/by-id/{game.Id}/igdb";
        using var response = await admin.PostAsJsonAsync(target + "-preview",
            new { igdbId = 42, expectedRevision = 1, expectedRootId = game.Id.ToString() });
        response.EnsureSuccessStatusCode();
        var preview = await response.Content.ReadFromJsonAsync<JsonElement>();
        using var saved = await admin.PostAsJsonAsync(target,
            new { igdbId = 42, previewToken = preview.GetProperty("previewToken").GetString() });
        Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        var write = Assert.Single(host.Games.Invocations, call => call.Method.Name == "UpdateOneAsync");
        var args = EndpointHost.RenderArgs(host.Games);
        var filter = ((FilterDefinition<GameDetails>)write.Arguments[0]).Render(args);
        Assert.Equal(game.ItadId, filter["itadId"].AsString);
        Assert.Equal(DateTime.UnixEpoch, filter["storefrontsCheckedAt"].ToUniversalTime());
        Assert.Equal(DateTime.UnixEpoch, filter["usPrices.checkedAt"].ToUniversalTime());
        var fields = ((UpdateDefinition<GameDetails>)write.Arguments[1]).Render(args).AsBsonArray[0]["$set"].AsBsonDocument;
        Assert.Equal(replaced, fields.Contains("itadId"));
        Assert.Equal(replaced, fields.Contains("usPrices"));
    }

    [Fact]
    public async Task ReplacingIgdbRequiresPreviewForThisEditionAndUsesTheReviewedResultExactlyOnce()
    {
        using var igdb = new FixtureIgdb();
        using var host = new EndpointHost(igdb: igdb);
        using var admin = await host.ClientAsync(Actor.Admin);
        var game = new GameDetails { IgdbId = 41, EditRevision = 3, ManualFields = ["shortDescription", "headerImage"] };
        EndpointHost.Find(host.Games, game);
        host.Games.Setup(collection => collection.UpdateOneAsync(It.IsAny<FilterDefinition<GameDetails>>(),
                It.IsAny<UpdateDefinition<GameDetails>>(), It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));
        var target = $"/api/Games/metadata/by-id/{game.Id}/igdb";
        var preview = target + "-preview";
        var input = new { igdbId = 42, expectedRevision = 3, expectedRootId = game.Id.ToString() };
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(target, input)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(preview, input with { expectedRevision = 2 })).StatusCode);
        using var response = await admin.PostAsJsonAsync(preview, input);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(41, body.GetProperty("previousId").GetInt64());
        Assert.Equal("Offline Racer", body.GetProperty("name").GetString());
        Assert.Equal(2, body.GetProperty("manualFields").GetArrayLength());
        var previewToken = body.GetProperty("previewToken").GetString();
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(target, new { igdbId = 43, previewToken })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync(target, new { igdbId = 42, previewToken })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(target, new { igdbId = 42, previewToken })).StatusCode);
        Assert.Single(igdb.GameRequests);
        var write = Assert.Single(host.Games.Invocations, call => call.Method.Name == "UpdateOneAsync");
        var args = EndpointHost.RenderArgs(host.Games);
        var filter = ((FilterDefinition<GameDetails>)write.Arguments[0]).Render(args);
        Assert.Equal(3, filter["editRevision"].ToInt64());
        Assert.Equal(41, filter["igdbId"].ToInt64());
        var fields = ((UpdateDefinition<GameDetails>)write.Arguments[1]).Render(args).AsBsonArray[0]["$set"];
        Assert.Equal("$$REMOVE", fields["itadId"].AsString);
        Assert.Equal("$$REMOVE", fields["usPrices"].AsString);
        Assert.Equal("$shortDescription", fields["shortDescription"]["$cond"][2].AsString);
        Assert.Equal("A racing game.", fields["providerDefaults.shortDescription"]["$cond"][1]["$literal"].AsString);
        Assert.Equal("$headerImage", fields["headerImage"]["$cond"][2].AsString);
    }

    private sealed class FixtureIgdb : HttpMessageHandler
    {
        public int TokenRequests { get; private set; }
        public List<string> GameRequests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            if (request.RequestUri?.Host == "id.twitch.tv")
            {
                TokenRequests++;
                var credentials = await request.Content!.ReadAsStringAsync(token);
                Assert.Contains("grant_type=client_credentials", credentials);
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"access_token":"fixture","expires_in":3600}""") };
            }

            Assert.Equal("api.igdb.com", request.RequestUri?.Host);
            Assert.Equal("fixture-igdb", Assert.Single(request.Headers.GetValues("Client-ID")));
            Assert.Equal("Bearer fixture", request.Headers.Authorization?.ToString());
            GameRequests.Add(await request.Content!.ReadAsStringAsync(token));
            if (request.RequestUri?.AbsolutePath == "/v4/multiquery")
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        [
                          {"name":"updates","result":[{"id":47,"name":"Offline Racer Update"}]},
                          {"name":"variants","result":[{"id":44,"name":"Offline Racer Remake"}]},
                          {"name":"other","result":[{"id":46,"name":"Offline Racer DLC"}]},
                          {"name":"main","result":[
                            {"id":43,"name":"Offline Racer 2"},
                            {"id":42,"name":"Offline Racer","first_release_date":946684800,"platforms":[{"id":6,"name":"PC"}]}
                          ]},
                          {"name":"editions","result":[{"id":45,"name":"Offline Racer Gold"}]}
                        ]
                        """)
                };

            Assert.Equal("/v4/games", request.RequestUri?.AbsolutePath);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    [{"id":42,"name":"Offline Racer","slug":"offline-racer","summary":"A racing game.",
                      "first_release_date":946684800,"cover":{"image_id":"co123"},
                      "external_games":[{"external_game_source":{"id":5,"name":"GOG"},"uid":"123"}],
                      "involved_companies":[{"company":{"id":1,"name":"Studio"},"developer":true,"publisher":true}],
                      "genres":[{"id":10,"name":"Racing"}],"platforms":[{"id":6,"name":"PC"}]}]
                    """)
            };
        }
    }
}
