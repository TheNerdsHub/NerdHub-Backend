using NerdHub.Authentication;

namespace NerdHub.Tests;

public class SessionReturnTests
{
    [Theory]
    [InlineData("/quotes?quote=123#card")]
    [InlineData("/games?owners=123&genres=Space%20Wars")]
    [InlineData("/games/550#achievements")]
    [InlineData("/games/add")]
    [InlineData("/games/2147483647?tab=details#content")]
    [InlineData("/games/abcdefABCDEF012345678912")]
    [InlineData("/admin?section=games")]
    [InlineData("/brackets/0123456789abcdef01234567#content")]
    [InlineData("/game-night")]
    public void RetainsApplicationLocations(string path) => Assert.Equal(path, Access.ReturnPath(path));

    [Theory]
    [InlineData(null)]
    [InlineData("https://example.org")]
    [InlineData("//example.org")]
    [InlineData("/\\example.org")]
    [InlineData("/%2fexample.org")]
    [InlineData("/games/..//example.org")]
    [InlineData("~/games/550")]
    [InlineData("/games/0")]
    [InlineData("/games/2147483648")]
    [InlineData("/games/not-a-game?tab=details")]
    [InlineData("/games/xxxxxxxxxxxxxxxxxxxxxxxx")]
    [InlineData("/brackets/550")]
    [InlineData("/brackets/aa-142")]
    [InlineData("/api/session/login")]
    [InlineData("/unknown")]
    [InlineData("/games?query=\r\n")]
    public void InvalidLocationsReturnHome(string? path) => Assert.Equal("/", Access.ReturnPath(path));
}
