using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Caching.Memory;

namespace NerdHub.Services;

public sealed record ComponentRelease(string? DeployedVersion, string? LatestVersion);
public sealed record DeploymentReleases(ComponentRelease App, ComponentRelease Discord);

public sealed class ReleaseStatus(IHttpClientFactory clients, IConfiguration configuration, IMemoryCache cache)
{
    private const string CacheKey = "published-container-versions";
    private readonly SemaphoreSlim _refresh = new(1);
    private static readonly string[] ManifestTypes =
    [
        "application/vnd.oci.image.manifest.v1+json",
        "application/vnd.oci.image.index.v1+json",
        "application/vnd.docker.distribution.manifest.v2+json",
        "application/vnd.docker.distribution.manifest.list.v2+json"
    ];

    public async Task<DeploymentReleases> Get(CancellationToken cancellationToken)
    {
        var published = GetPublishedVersions(cancellationToken);
        var discord = GetDeployedDiscordVersion(cancellationToken);
        await Task.WhenAll(published, discord);
        var versions = await published;
        return new(new(configuration["Version"], versions.AppVersion), new(await discord, versions.DiscordVersion));
    }

    private async Task<PublishedVersions> GetPublishedVersions(CancellationToken cancellationToken)
    {
        if (cache.TryGetValue<PublishedVersions>(CacheKey, out var cached) && cached is not null) return cached;
        await _refresh.WaitAsync(cancellationToken);
        try
        {
            if (cache.TryGetValue<PublishedVersions>(CacheKey, out cached) && cached is not null) return cached;
            var app = ReadLatestVersion("nerdhub-app", cancellationToken);
            var discord = ReadLatestVersion("nerdhub-discord", cancellationToken);
            await Task.WhenAll(app, discord);
            var versions = new PublishedVersions(await app, await discord);
            return cache.Set(CacheKey, versions, versions.AppVersion is null || versions.DiscordVersion is null
                ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(5));
        }
        finally { _refresh.Release(); }
    }

    private async Task<string?> ReadLatestVersion(string image, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        try
        {
            using var client = clients.CreateClient("release-registry");
            var repository = $"thenerdshub/{image}";
            var scope = Uri.EscapeDataString($"repository:{repository}:pull");
            var credential = await client.GetFromJsonAsync<RegistryCredential>($"/token?service=ghcr.io&scope={scope}", token);
            if (string.IsNullOrWhiteSpace(credential?.Token)) return null;

            var path = $"/v2/{repository}";
            var manifest = await ReadRegistry<Manifest>(client, $"{path}/manifests/latest", credential.Token, token);
            if (manifest?.Manifests is { } index)
            {
                var architecture = RuntimeInformation.ProcessArchitecture switch
                {
                    Architecture.X64 => "amd64",
                    Architecture.Arm64 => "arm64",
                    _ => null
                };
                var platform = index.FirstOrDefault(item => item.Platform is { Os: "linux" } &&
                    item.Platform.Architecture == architecture);
                if (Digest(platform?.Digest) is not { } platformDigest) return null;
                manifest = await ReadRegistry<Manifest>(client, $"{path}/manifests/{platformDigest}", credential.Token, token);
            }
            if (Digest(manifest?.Config?.Digest) is not { } configDigest) return null;

            var config = await ReadRegistry<ImageConfiguration>(client, $"{path}/blobs/{configDigest}", credential.Token, token);
            const string versionPrefix = "VERSION=";
            var version = config?.Config?.Env?.FirstOrDefault(item => item.StartsWith(versionPrefix, StringComparison.Ordinal));
            return version?[versionPrefix.Length..];
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
            error is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private async Task<string?> GetDeployedDiscordVersion(CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(configuration["ReleaseStatus:DiscordVersionUrl"], UriKind.Absolute, out var url)) return null;
        try
        {
            using var client = clients.CreateClient("discord-version");
            return (await client.GetFromJsonAsync<DiscordVersion>(url, cancellationToken))?.Version;
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
            error is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static async Task<T?> ReadRegistry<T>(HttpClient client, string path, string bearer, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        foreach (var type in ManifestTypes) request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(type));
        using var response = await client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token);
    }

    private static string? Digest(string? value) =>
        value is { Length: 71 } && value.StartsWith("sha256:", StringComparison.Ordinal) &&
        value.Skip(7).All(char.IsAsciiHexDigit) ? value : null;

    private sealed record PublishedVersions(string? AppVersion, string? DiscordVersion);
    private sealed record RegistryCredential(string? Token);
    private sealed record Manifest(Descriptor? Config, Descriptor[]? Manifests);
    private sealed record Descriptor(string? Digest, Platform? Platform);
    private sealed record Platform(string Architecture, string Os);
    private sealed record ImageConfiguration(ContainerConfig? Config);
    private sealed record ContainerConfig(string[]? Env);
    private sealed record DiscordVersion(string? Version);
}
