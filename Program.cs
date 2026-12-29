using System.Net;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using NerdHub.Authentication;
using DotNetEnv;
using MongoDB.Driver;
using NerdHub.Models;
using NerdHub.Services;
using NerdHub.Services.Interfaces;
using Scalar.AspNetCore;

// Use the installed runtime as the container probe. This path never starts
// the web host, background jobs or database client.
if (args is ["--readiness-probe"])
{
    using var probe = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(5)
    };
    try
    {
        var origin = Environment.GetEnvironmentVariable("NERDHUB_PROBE_ORIGIN") ?? "http://127.0.0.1:8080";
        using var response = await probe.GetAsync(new Uri(new Uri(origin), "/api/Version/ready"));
        Environment.ExitCode = response.IsSuccessStatusCode ? 0 : 1;
    }
    catch (Exception error) when (error is HttpRequestException or OperationCanceledException or UriFormatException)
    {
        Environment.ExitCode = 1;
    }
    return;
}

// Must run before the first document is serialized — see MongoMapping.
MongoMapping.Register();

// Load local configuration before the environment provider takes its snapshot.
Env.NoClobber().Load();
var builder = WebApplication.CreateBuilder(args);

// Override configuration with .env values
builder.Configuration["MongoDB:ConnectionString"] = Environment.GetEnvironmentVariable("BACKEND_MONGO_URI");
builder.Configuration["Steam:ApiKey"] = Environment.GetEnvironmentVariable("BACKEND_STEAM_API_KEY");
builder.Configuration["Version"] = Environment.GetEnvironmentVariable("VERSION");
builder.Configuration["Cors:Origins"] = Environment.GetEnvironmentVariable("BACKEND_CORS_ORIGINS");

// Add services to the container.
builder.Services
    .AddControllers()
    .AddJsonOptions(options => JsonDefaults.Apply(options.JsonSerializerOptions));
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<CatalogChanges>();
builder.Services.AddSingleton<PlatformUsage>();
builder.Services.AddSingleton<PlatformRegistry>();
builder.Services.AddHostedService(services => services.GetRequiredService<PlatformRegistry>());
builder.Services.AddSingleton<CatalogReview>();
builder.Services.AddSingleton<GameMerges>();
builder.Services.AddSingleton<PartyPlanner>();
builder.Services.AddSingleton<ManualGameBlacklist>();
builder.Services.AddSingleton<IgdbClient>();
builder.Services.AddScoped<SteamIgdbQueue>();
builder.Services.AddScoped<SteamIgdbMatcher>();
builder.Services.AddSingleton<SteamGridArtwork>();
builder.Services.AddScoped<StorePrices>();
builder.Services.AddHttpClient("itad", client =>
{
    client.BaseAddress = new Uri("https://api.isthereanydeal.com/");
    client.Timeout = TimeSpan.FromSeconds(20);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddResponseCompression(options => options.EnableForHttps = true);
var oidcEnabled = builder.AddNerdHubAccess();
var keyDirectory = builder.Configuration["Auth:DataProtectionPath"];
if (!string.IsNullOrWhiteSpace(keyDirectory))
    builder.Services.AddDataProtection().SetApplicationName("NerdHub")
        .PersistKeysToFileSystem(new DirectoryInfo(keyDirectory));

if (IPAddress.TryParse(builder.Configuration["Auth:TrustedProxy"], out var trustedProxy))
{
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.KnownProxies.Add(trustedProxy);
    });
}


// Steam's store and web APIs. Pooled: the service used to new up an HttpClient per
// operation and never dispose it, which exhausts sockets under repeated updates.
builder.Services.AddHttpClient("steam", client =>
{
    client.Timeout = TimeSpan.FromSeconds(30);
}).RemoveAllLoggers();
builder.Services.AddHttpClient("igdb", client => client.Timeout = TimeSpan.FromSeconds(10))
    .RemoveAllLoggers();
builder.Services.AddHttpClient("steamgriddb", client =>
{
    client.Timeout = TimeSpan.FromSeconds(12);
    client.MaxResponseContentBufferSize = GameCover.MaxUploadBytes;
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    .RemoveAllLoggers();
builder.Services.AddHttpClient("release-registry", client =>
{
    client.BaseAddress = new Uri(builder.Configuration["ReleaseStatus:RegistryOrigin"] ?? "https://ghcr.io");
}).RemoveAllLoggers();
builder.Services.AddHttpClient("discord-version", client => client.Timeout = TimeSpan.FromSeconds(2));
builder.Services.AddHttpClient("imgproxy", client =>
{
    client.BaseAddress = new Uri("http://imgproxy:8080");
    client.Timeout = TimeSpan.FromSeconds(15);
    client.MaxResponseContentBufferSize = 8 * 1024 * 1024;
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddSingleton<ReleaseStatus>();

builder.Services.AddOpenApi(options =>
{
    options.AddDocumentTransformer((document, context, cancellationToken) =>
    {
        document.Info.Title = "NerdHub API";
        document.Info.Version = "v1";
        document.Info.Description = "The NerdHub backend API for games, users, and quotes";
        return Task.CompletedTask;
    });
});

// Register MongoDB client
builder.Services.AddSingleton<IMongoClient, MongoClient>(sp =>
{
    var connectionString = sp.GetRequiredService<IConfiguration>()["MongoDB:ConnectionString"];
    return new MongoClient(connectionString);
});

// Singleton: Steam rate-limits per client, so the budget must be process-wide. As a field
// on the scoped SteamService it gave each operation a private limiter, which throttled
// nothing across concurrent updates.
builder.Services.AddSingleton<ISteamRateLimiter>(_ => new SteamRateLimiter());

// Register SteamService
builder.Services.AddSingleton<SteamStoreRegion>();
builder.Services.AddScoped<SteamHttp>();
builder.Services.AddScoped<SteamPriceRefresh>();
builder.Services.AddScoped<SteamService>();
builder.Services.AddScoped<SteamLibrarySync>();
builder.Services.AddScoped<LibraryReconciliation>();
builder.Services.AddScoped<SteamMatchReview>();
builder.Services.AddScoped<SteamSocialService>();
builder.Services.AddScoped<WishlistDeals>();
builder.Services.AddScoped<PriceAlerts>();
builder.Services.AddHostedService<PriceAlertWorker>();
// Register UserMappingService
builder.Services.AddScoped<UserMappingService>();
builder.Services.AddScoped<AccountConnections>();
builder.Services.AddScoped<ProfileAssignments>();
builder.Services.AddScoped<MemberDirectory>();
builder.Services.AddScoped<AuthentikDirectory>();
builder.Services.AddScoped<AuthentikAvatar>();
builder.Services.AddHttpClient("authentik", client => client.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    .RemoveAllLoggers();
builder.Services.AddScoped<QuoteNames>();
builder.Services.AddSingleton<QuoteOrderCache>();
builder.Services.AddScoped<DailySelection>();
// Registered explicitly rather than relying on the container honouring an optional
// constructor parameter — the singleton is created lazily, so a resolution failure would
// only surface as a 500 on the first update request.
builder.Services.AddSingleton(TimeProvider.System);

// Register ProgressTracker
builder.Services.AddSingleton<IProgressTracker, ProgressTracker>();

// Creates the sparse unique index that enforces Steam app id uniqueness now that it is
// no longer the primary key. Startup fails loudly if this cannot be established.
builder.Services.AddHostedService<MongoIndexInitializer>();

builder.Services.AddSingleton<UpdateJobs>();
builder.Services.AddHostedService(services => services.GetRequiredService<UpdateJobs>());
builder.Services.AddSingleton<ScheduledTasks>();
builder.Services.AddHostedService(services => services.GetRequiredService<ScheduledTasks>());

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
    {
        // The local SvelteKit server uses Vite's default port.
        var corsOrigins = builder.Configuration["Cors:Origins"];
        string[] allowedOrigins = !string.IsNullOrWhiteSpace(corsOrigins)
            ? corsOrigins.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : ["http://localhost:5173"];
            
        policy.WithOrigins(allowedOrigins)
              .AllowAnyHeader()
              .AllowAnyMethod()
              // AllowAnyHeader covers *request* headers only. Response headers are hidden
              // from cross-origin JS unless named here, so without this the game list's
              // total count is unreadable by the frontend.
              .WithExposedHeaders("X-Total-Count", "X-Catalog-Revision")
              .AllowCredentials(); // Allow credentials for authentication
    });
});

var app = builder.Build();

// Advertise documentation only when the corresponding routes are mounted.
var infoEndpoints = new Dictionary<string, string>
{
    ["games"] = "/api/catalog",
    ["quotes"] = "/api/Quotes/page",
    ["health"] = "/api/Version/health",
    ["readiness"] = "/api/Version/ready"
};
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
    infoEndpoints["openapi"] = "/openapi/v1.json";
    infoEndpoints["reference"] = "/scalar";
}

app.UseForwardedHeaders();
app.UseResponseCompression();
app.UseCors("AllowFrontend");
app.UseAuthentication();

// No UseHttpsRedirection: the container listens on plain HTTP behind a reverse proxy,
// so it only ever logged "failed to determine the https port" and redirected nothing.
app.UseAuthorization();
app.Use(async (context, next) =>
{
    if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) &&
        !Access.IsBot(context.User) && (context.User.Identity?.IsAuthenticated is true ||
            (!oidcEnabled && context.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAuthorizeData>() is not null)))
    {
        var antiforgery = context.RequestServices.GetRequiredService<IAntiforgery>();
        if (!await antiforgery.IsRequestValidAsync(context))
        {
            context.Response.Headers["X-NerdHub-CSRF"] = "refresh";
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
    }

    if (HttpMethods.IsGet(context.Request.Method) &&
        (context.Request.Path.StartsWithSegments("/api/catalog") || context.Request.Path.StartsWithSegments("/api/Games")
            || context.Request.Path == "/api/wishlist-deals"))
    {
        context.Response.Headers.CacheControl = "private, no-store";
        context.Response.Headers["X-Catalog-Revision"] = context.RequestServices.GetRequiredService<CatalogChanges>().Revision;
    }

    await next(context);
});

app.MapGet("/api/info", (IConfiguration configuration) => new
{
    service = "NerdHub API",
    version = configuration["Version"] ?? "unknown",
    status = "running",
    timestamp = DateTime.UtcNow,
    endpoints = infoEndpoints
}).WithName("GetApiInfo");

app.MapControllers();
app.MapNerdHubSession(oidcEnabled);
app.MapImageProxy(builder.Configuration["ImageProxy:Url"]);
app.MapFallback("/api/{**path}", () => Results.NotFound());
var webRoot = app.Environment.WebRootPath ?? "wwwroot";
if (File.Exists(Path.Combine(webRoot, "200.html")))
{
    // Serve the build's precompressed JS and CSS. Only SvelteKit's content-hashed
    // paths are immutable. The shell and runtime settings must revalidate.
    app.MapStaticAssets();
    app.Use(async (context, next) =>
    {
        if (context.Request.Path.StartsWithSegments("/_app/immutable"))
            context.Response.OnStarting(() =>
            {
                if (context.Response.StatusCode is 200 or 206 or 304)
                    context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
                return Task.CompletedTask;
            });
        await next(context);
    });
    var staticFiles = new StaticFileOptions
    {
        OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-cache"
    };
    app.UseStaticFiles(staticFiles);
    app.MapFallbackToFile("/", "index.html", staticFiles);
    app.MapFallbackToFile("/games", "games.html", staticFiles);
    app.MapFallbackToFile("200.html", staticFiles);
}
else
{
    app.MapGet("/", () => Results.Redirect("/api/info"));
}

app.Run();
