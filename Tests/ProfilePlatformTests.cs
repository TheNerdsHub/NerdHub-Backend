using System.Net;
using System.Net.Http.Json;
using NerdHub.Controllers;
using NerdHub.Models;
using NerdHub.Services;
using NerdHub.Tests.Endpoints;

namespace NerdHub.Tests;

public class ProfilePlatformTests
{
    [Theory]
    [InlineData("nintendo", "0000-0123-4567")]
    [InlineData("epic", "🌟.player.2")]
    [InlineData("meta", "some_player")]
    [InlineData("battlenet", "Name#0003")]
    [InlineData("riot", "Player One#NA1")]
    [InlineData("ubisoft", "Some.Player-3")]
    public async Task OptionalHandlesAndUrlsRoundTripWithoutChangingIdentity(string key, string code)
    {
        using var host = new EndpointHost();
        using var member = await host.ClientAsync(Actor.Member);
        foreach (var expected in new PlatformHandle[] { new(code, null), new(null, "https://example.com/test"), new(code, "https://example.com/test") })
        {
            var change = new ProfileEdit(0, "Player", new() { [key] = expected });
            using var saved = await member.PutAsJsonAsync("/api/profile", change);
            saved.EnsureSuccessStatusCode();
            var profile = await saved.Content.ReadFromJsonAsync<MemberProfile>();
            Assert.Equal(expected, profile!.Platforms[key]);
            Assert.Null(profile.Accounts);
        }
        using var invalid = await member.PutAsJsonAsync("/api/profile",
            new ProfileEdit(0, "Player", new() { [key] = new(code, "javascript:alert(1)") }));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public void DisabledHandlesSurviveAnUnrelatedEditAndNewlyVisibleFieldsSurviveStaleForms()
    {
        var prior = new MemberProfile("member", 1, "Player", new()
        {
            ["nintendo"] = new("0010", null), ["battlenet"] = new("Player#0001", null),
            ["steam"] = new(null, "https://example.com/steam")
        });
        var changed = new PlatformMap(PlatformSeed.Create().Select(entry =>
            entry.Id == "nintendo" ? entry with { ShowOnProfile = false } : entry).ToArray(), 2);
        var edit = new ProfileEdit(1, "Updated", new() { ["steam"] = new(null, null), ["nintendo"] = new(null, null) });
        var preserved = ProfileController.PreservedHandles(prior, edit with { PlatformRevision = 1 }, changed);
        Assert.Equal("0010", preserved["nintendo"].Username);
        Assert.Equal("Player#0001", preserved["battlenet"].Username);
        Assert.False(preserved.ContainsKey("steam"));
        Assert.Equal("nintendo", Assert.Single(ProfileController.PreservedHandles(prior, edit, changed)).Key);
    }
}
