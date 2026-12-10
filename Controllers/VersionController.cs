using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;
using NerdHub.Services;

namespace NerdHub.Controllers;

[ApiController]
[Route("api/[controller]")]
public class VersionController(IConfiguration configuration, IMongoClient client, ILogger<VersionController> logger) : ControllerBase
{
    [HttpGet]
    public IActionResult GetVersion()
    {
        var version = configuration["Version"];
        return Ok(new
        {
            appVersion = version,
            backendVersion = version,
            latestBackendGitTag = (string?)null,
            latestFrontendGitTag = (string?)null,
            latestDiscordGitTag = (string?)null
        });
    }

    [HttpGet("health")]
    public IActionResult GetHealth() => Ok(Health("Healthy"));

    [HttpGet("releases")]
    public Task<DeploymentReleases> GetReleases([FromServices] ReleaseStatus status, CancellationToken cancellationToken) =>
        status.Get(cancellationToken);

    [HttpGet("ready")]
    public async Task<IActionResult> GetReadiness(CancellationToken requestAborted)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await client.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1),
                cancellationToken: deadline.Token);
            return Ok(Health("Ready"));
        }
        catch (Exception ex) when (!requestAborted.IsCancellationRequested && ex is MongoException or OperationCanceledException)
        {
            logger.LogWarning(ex, "MongoDB readiness check failed.");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, Health("Database unavailable"));
        }
    }

    private object Health(string status) => new
    {
        status,
        timestamp = DateTime.UtcNow,
        service = "NerdHub-Backend",
        version = configuration["Version"]
    };
}
