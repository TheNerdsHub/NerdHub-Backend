using System.Net.Http.Json;
using System.Text.Json;
using AutoFixture.Xunit2;
using Moq;
using NerdHub.Models;

namespace NerdHub.Tests.Endpoints;

public sealed class EndpointBindingTests : IDisposable
{
    private readonly EndpointHost _host = new();

    [Theory]
    [InlineData("/api/catalog", "page", "")]
    [InlineData("/api/catalog", "page", "2147483648")]
    [InlineData("/api/catalog", "descending", "1")]
    [InlineData("/api/catalog", "includeTotal", "maybe")]
    [InlineData("/api/catalog", "hideNoPrice", "yes")]
    [InlineData("/api/catalog", "onlyOnSale", "no")]
    [InlineData("/api/catalog", "multiOwner", "on")]
    [InlineData("/api/Games", "skip", "-2147483649")]
    [InlineData("/api/Games", "take", "1.5")]
    [InlineData("/api/game-lookup", "appId", "not-a-number")]
    [InlineData("/api/Quotes/page", "page", "9223372036854775807")]
    [InlineData("/api/Quotes/page", "descending", "1")]
    [InlineData("/api/Quotes/page", "includeTotal", "none")]
    [InlineData("/api/Quotes/page", "from", "2031-02-29")]
    [InlineData("/api/Quotes/page", "before", "not-a-date")]
    public async Task InvalidQueryValueReturnsValidationProblem(string path, string field, string value)
    {
        using var client = await _host.ClientAsync(Actor.Admin);
        using var response = await client.GetAsync($"{path}?{field}={Uri.EscapeDataString(value)}");
        await AssertValidationProblem(response, field);
    }

    [Theory]
    [InlineAutoData("GET", "/api/Games/{id}", "appid")]
    [InlineAutoData("GET", "/api/Games/{id}/playtime", "appId")]
    [InlineAutoData("POST", "/api/Games/update-game-info/{id}", "appid")]
    public async Task RouteIdsRejectGeneratedTextAndIntegerOverflow(string method, string path, string field, Guid value)
    {
        using var client = await _host.ClientAsync(Actor.Admin);
        foreach (var invalid in new[] { value.ToString(), "2147483648", "-2147483649", "1.5" })
        {
            using var response = await EndpointContractTests.Send(client, method, path.Replace("{id}", invalid));
            await AssertValidationProblem(response, field);
        }
    }

    [Theory]
    [InlineData("/api/Games/{id}")]
    [InlineData("/api/Games/{id}/playtime")]
    public async Task RepresentableIntegersBindEvenWhenNoGameExists(string path)
    {
        using var client = await _host.ClientAsync(Actor.Anonymous);
        foreach (var value in new[] { int.MinValue, -1, 0, 1, int.MaxValue })
        {
            using var response = await client.GetAsync(path.Replace("{id}", value.ToString()));
            Assert.Equal(404, (int)response.StatusCode);
        }
    }

    [Theory]
    [InlineData("/api/Games/get-usernames", "{}")]
    [InlineData("/api/Games/get-usernames", "[123]")]
    [InlineData("/api/Games/start-update", "[]")]
    [InlineData("/api/Games/update-owned-games", "123")]
    [InlineData("/api/Games/add-or-update-user-mapping", "{}")]
    [InlineData("/api/Games/add-or-update-user-mapping", """{"steamId":123,"username":"test"}""")]
    [InlineData("/api/Games/add-or-update-user-mapping", """{"steamId":null,"username":"test"}""")]
    [InlineData("/api/game-lookup/shared", "[]")]
    [InlineData("/api/game-lookup/shared", """{"participants":null}""")]
    [InlineData("/api/game-lookup/shared", """{"participants":[123]}""")]
    [InlineData("/api/game-lookup/shared", """{"participants":"123"}""")]
    [InlineData("/api/game-lookup/shared", """{"discordIds":"true"}""")]
    [InlineData("/api/game-lookup/shared", """{"limit":2147483648}""")]
    [InlineData("/api/update-jobs", """{"kind":null}""")]
    [InlineData("/api/update-jobs", """{"kind":"libraries","steamIds":null}""")]
    [InlineData("/api/update-jobs", """{"kind":"metadata","appIds":null}""")]
    [InlineData("/api/update-jobs", """{"kind":"metadata","appIds":[null]}""")]
    [InlineData("/api/update-jobs", """{"kind":"metadata","appIds":[1.5]}""")]
    [InlineData("/api/update-jobs", """{"kind":"prices","batchSize":false}""")]
    [InlineData("/api/Quotes", "[]")]
    [InlineData("/api/Quotes", """{"quoteText":null}""")]
    [InlineData("/api/Quotes", """{"quoteText":false}""")]
    [InlineData("/api/Quotes", """{"quoteText":"valid","quotedPersons":[42]}""")]
    [InlineData("/api/Quotes", """{"quoteText":"valid","quotedPersons":null}""")]
    [InlineData("/api/Quotes", """{"quoteText":"valid","timestamp":"2031-02-29"}""")]
    [InlineData("/api/QuoteCategories", "[]")]
    [InlineData("/api/QuoteCategories", """{"guildId":1,"categoryId":"2"}""")]
    [InlineData("/api/QuoteCategories", """{"guildId":"1","categoryId":null}""")]
    [InlineData("/api/QuoteCategories", """{"guildId":"1","categoryId":"2","channelType":true}""")]
    public async Task WrongJsonTypeReturnsValidationProblem(string path, string json)
    {
        using var client = await _host.ClientAsync(Actor.Admin);
        using var response = await EndpointContractTests.Send(client, "POST", path, json);
        await AssertValidationProblem(response);
    }

    [Theory]
    [InlineAutoData("/api/Games/get-usernames")]
    [InlineAutoData("/api/Games/start-update")]
    [InlineAutoData("/api/Games/update-owned-games")]
    [InlineAutoData("/api/Games/add-or-update-user-mapping")]
    [InlineAutoData("/api/game-lookup/shared")]
    [InlineAutoData("/api/update-jobs")]
    [InlineAutoData("/api/Quotes")]
    [InlineAutoData("/api/QuoteCategories")]
    public async Task BodyEndpointsRejectAbsentMalformedAndUnsupportedBodies(string path, Guid value)
    {
        using var client = await _host.ClientAsync(Actor.Admin);
        foreach (var body in new[] { "", "null", $"{{\"{value}\":" })
        {
            using var response = await EndpointContractTests.Send(client, "POST", path, body);
            await AssertValidationProblem(response);
        }
        using var absent = await EndpointContractTests.Send(client, "POST", path);
        Assert.Equal(415, (int)absent.StatusCode);
        using var text = await EndpointContractTests.Send(client, "POST", path, value.ToString(), "text/plain");
        Assert.Equal(415, (int)text.StatusCode);
    }

    [Theory]
    [InlineData("/api/Games/update-owned-games")]
    [InlineData("/api/Games/start-update")]
    public async Task LegacyLibraryRoutesRejectInvalidListAndFlagTypes(string path)
    {
        const string body = "\"76561198000000001\"";
        using var client = await _host.ClientAsync(Actor.Admin);
        using var ids = await EndpointContractTests.Send(client, "POST", $"{path}?appIdsToUpdate=1&appIdsToUpdate=no", body);
        await AssertValidationProblem(ids, "appIdsToUpdate");
        using var flag = await EndpointContractTests.Send(client, "POST", $"{path}?overrideExisting=1", body);
        await AssertValidationProblem(flag, "overrideExisting");
    }

    [Theory]
    [InlineAutoData("extra")]
    [InlineAutoData("unsupported")]
    public async Task BodyModelIgnoresUnknownFieldsAndAcceptsCaseInsensitiveNames(string suffix, Guid value)
    {
        using var client = await _host.ClientAsync(Actor.Bot);
        using var response = await client.PostAsJsonAsync("/api/Quotes", new Dictionary<string, object>
        {
            ["GUILDID"] = "71",
            ["QUOTETEXT"] = $"{value} Café 🌙",
            ["MESSAGEID"] = value.ToString(),
            [suffix] = new { nested = new[] { 1, 2 } },
        });
        Assert.Equal(201, (int)response.StatusCode);
        var quote = await response.Content.ReadFromJsonAsync<Quote>();
        Assert.Equal($"{value} Café 🌙", quote!.QuoteText);
        _host.Quotes.Verify(collection => collection.InsertOneAsync(
            It.Is<Quote>(saved => saved.MessageId == value.ToString()), It.IsAny<MongoDB.Driver.InsertOneOptions>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    public void Dispose() => _host.Dispose();

    private static async Task AssertValidationProblem(HttpResponseMessage response, string? field = null)
    {
        Assert.Equal(400, (int)response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        var errors = problem.GetProperty("errors").EnumerateObject().ToArray();
        Assert.NotEmpty(errors);
        if (field is not null)
            Assert.Contains(errors, item => item.Name.Equals(field, StringComparison.OrdinalIgnoreCase) ||
                item.Name.StartsWith(field + "[", StringComparison.OrdinalIgnoreCase));
    }
}
