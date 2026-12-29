using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using NerdHub.Controllers;
using NerdHub.Models;
using NerdHub.Services;
using NerdHub.Tests.Endpoints;

namespace NerdHub.Tests;

public class ProfilePrivacyTests
{
    private static readonly PlatformMap Map = new(PlatformSeed.Create());

    [Fact]
    public void LegacyDocumentsStayPrivateAndCanBeRestoredByRemovingVisibilityFlags()
    {
        var old = new MemberProfile("subject-hash", 3, "Player", new()
        {
            ["steam"] = new("123", null),
            ["discord"] = new("don't share", null)
        }).ToBsonDocument();
        var member = BsonSerializer.Deserialize<MemberProfile>(old);
        Assert.Null(ProfileController.SharedCard(member, Map));
        member.Platforms["steam"] = member.Platforms["steam"] with { Shared = true };
        var upgraded = member.ToBsonDocument();
        Assert.NotNull(ProfileController.SharedCard(BsonSerializer.Deserialize<MemberProfile>(upgraded), Map));
        foreach (var field in upgraded["platforms"].AsBsonDocument.Values)
            field.AsBsonDocument.Remove("shared");
        Assert.Equal(old, upgraded);
    }

    [Fact]
    public void DirectoryOnlyReturnsExplicitlySharedEnabledDisplayValues()
    {
        var member = new MemberProfile("subject-hash", 42, "Player", new()
        {
            ["steam"] = new("123", "https://example.org") { Shared = true },
            ["discord"] = new("private", null),
            ["retired"] = new("secret", null) { Shared = true }
        }) { Accounts = new("internal", "login", "discordId") };
        Assert.Equal("""{"displayName":"Player","platforms":{"steam":{"username":"123","url":"https://example.org"}}}""",
            JsonSerializer.Serialize(ProfileController.SharedCard(member, Map), JsonSerializerOptions.Web));
        var disabled = new PlatformMap(Map.Entries.Select(entry =>
            entry.Id == "steam" ? entry with { ShowOnProfile = false } : entry).ToArray());
        Assert.Null(ProfileController.SharedCard(member, disabled));
    }

    [Fact]
    public void SelectingOnePlatformAfterMakingEverythingPrivatePreservesOnlyHiddenValues()
    {
        var member = new MemberProfile("member", 1, "Player", new()
        {
            ["steam"] = new("123", null) { Shared = true },
            ["discord"] = new("private", null) { Shared = true }
        });
        var map = new PlatformMap(Map.Entries.Select(entry =>
            entry.Id == "discord" ? entry with { ShowOnProfile = false } : entry).ToArray());
        var change = new ProfileEdit(1, "Player", new() { ["steam"] = member.Platforms["steam"] });
        Assert.True(ProfileController.PreservedHandles(member, change, map)["discord"].Shared);
        var hidden = ProfileController.PreservedHandles(member, change with { ClearHiddenShares = true }, map);
        Assert.Equal(new PlatformHandle("private", null), Assert.Single(hidden).Value);
        Assert.True(change.Platforms["steam"].Shared);
    }

    [Fact]
    public async Task OptInSurvivesSaveUntilWithdrawnOrCleared()
    {
        using var host = new EndpointHost();
        using var member = await host.ClientAsync(Actor.Member);
        var edit = new ProfileEdit(0, "Player", new()
        {
            ["steam"] = new("123", null) { Shared = true },
            ["discord"] = new(null, "") { Shared = true }
        });
        using var response = await member.PutAsJsonAsync("/api/profile", edit);
        var profile = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<MemberProfile>();
        Assert.True(Assert.Single(profile!.Platforms).Value.Shared);
        using var hidden = await member.PutAsJsonAsync("/api/profile", edit with { MakeAllPrivate = true });
        profile = await hidden.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<MemberProfile>();
        Assert.Null(ProfileController.SharedCard(profile!, Map));
        using var invalid = await member.GetAsync("/api/profile/members?page=-1");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Theory]
    [InlineData("Player", "https://example.org", true, true)]
    [InlineData("Player", "https://example.org", false, false)]
    [InlineData("Player", null, true, false)]
    [InlineData("Other", "https://example.org", true, false)]
    [InlineData(null, null, true, false)]
    public void DisablingDuringAnEditPreservesTheHandleAndHonorsWithdrawals(
        string? username, string? url, bool share, bool stillShared)
    {
        var saved = new PlatformHandle("Player", "https://example.org") { Shared = true };
        var member = new MemberProfile("member", 1, "Player", new() { ["discord"] = saved });
        var disabled = new PlatformMap(Map.Entries.Select(entry =>
            entry.Id == "discord" ? entry with { ShowOnProfile = false } : entry).ToArray(), 2);
        var change = new ProfileEdit(1, "Player", new()
        {
            ["discord"] = new(username, url) { Shared = share }
        }) { PlatformRevision = 1 };
        var kept = ProfileController.PreservedHandles(member, change, disabled);
        Assert.Equal(saved with { Shared = stillShared }, kept["discord"]);
        Assert.Equal(stillShared, ProfileController.SharedCard(member with { Platforms = kept }, Map) != null);
        var alreadyPrivate = member with { Platforms = new() { ["discord"] = saved with { Shared = false } } };
        Assert.False(ProfileController.PreservedHandles(alreadyPrivate, change, disabled)["discord"].Shared);
    }
}
