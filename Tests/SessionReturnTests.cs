using NerdHub.Authentication;

namespace NerdHub.Tests;

public class SessionReturnTests
{
    [Theory]
    [InlineData("/quotes?quote=123#card")]
    [InlineData("/games?owners=123&genres=Space%20Wars")]
    [InlineData("/games/550#achievements")]
    [InlineData("/admin?section=games")]
    [InlineData("/brackets/aa-142")]
    [InlineData("/game-night")]
    public void RetainsApplicationLocations(string path) => Assert.Equal(path, Access.ReturnPath(path));

    [Theory]
    [InlineData(null)]
    [InlineData("https://example.org")]
    [InlineData("//example.org")]
    [InlineData("/\\example.org")]
    [InlineData("/%2fexample.org")]
    [InlineData("/games/..//example.org")]
    [InlineData("/api/session/login")]
    [InlineData("/unknown")]
    [InlineData("/games?query=\r\n")]
    public void InvalidLocationsReturnHome(string? path) => Assert.Equal("/", Access.ReturnPath(path));
}
