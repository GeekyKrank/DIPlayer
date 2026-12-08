using DIPlayer.Core;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using System.Net;
using DIPlayer.Server;

var builder = WebApplication.CreateBuilder(args);
// Do not log query strings, signed audio URLs, Authorization, or application keys.
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole();
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(o => { o.Limits.MaxRequestBodySize = 0; o.Limits.MaxRequestLineSize = 8192; o.Limits.MaxConcurrentConnections = 32; });
string clientId = Environment.GetEnvironmentVariable("SOUNDCLOUD_CLIENT_ID") ?? throw new InvalidOperationException("Set SOUNDCLOUD_CLIENT_ID");
string clientSecret = Environment.GetEnvironmentVariable("SOUNDCLOUD_CLIENT_SECRET") ?? throw new InvalidOperationException("Set SOUNDCLOUD_CLIENT_SECRET");
builder.Services.AddSingleton(new AccountConnect(clientId, clientSecret,
    Environment.GetEnvironmentVariable("DIPLAYER_REDIRECT_URI") ?? "https://158-180-35-133.sslip.io/diplayer/auth/callback",
    new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(18) },
    Environment.GetEnvironmentVariable("DIPLAYER_SESSION_FILE") ?? "private/sessions.bin", Environment.GetEnvironmentVariable("DIPLAYER_SESSION_KEY")));
builder.Services.AddSingleton(new SoundCloudCatalog(clientId, clientSecret, Environment.GetEnvironmentVariable("DIPLAYER_TOKEN_FILE") ?? "private/token.json"));
// Public catalog responses only; stream URLs and /auth are never cached.
builder.Services.AddSingleton(new ResponseCache());
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, CatalogJsonContext.Default));
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.ForwardLimit = 1;
    o.KnownProxies.Clear();
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Add(IPAddress.Loopback);
});
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.GlobalLimiter = PartitionedRateLimiter.CreateChained(
        PartitionedRateLimiter.Create<HttpContext, string>(_ => RateLimitPartition.GetConcurrencyLimiter("global", _ => new ConcurrencyLimiterOptions { PermitLimit = 4, QueueLimit = 0 })),
        PartitionedRateLimiter.Create<HttpContext, string>(_ => RateLimitPartition.GetTokenBucketLimiter("budget", _ => new TokenBucketRateLimiterOptions { TokenLimit = 6, TokensPerPeriod = 2, ReplenishmentPeriod = TimeSpan.FromSeconds(1), AutoReplenishment = true, QueueLimit = 0 })),
        PartitionedRateLimiter.Create<HttpContext, string>(_ => RateLimitPartition.GetFixedWindowLimiter("daily", _ => new FixedWindowRateLimiterOptions { PermitLimit = 3000, Window = TimeSpan.FromDays(1), QueueLimit = 0, AutoReplenishment = true })),
        PartitionedRateLimiter.Create<HttpContext, string>(ctx => RateLimitPartition.GetFixedWindowLimiter(ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true })));
    o.OnRejected = async (ctx, ct) => { ctx.HttpContext.Response.Headers.RetryAfter = "60"; await ctx.HttpContext.Response.WriteAsJsonAsync(new { message = "Catalog server rate limit reached. Retry in a minute." }, ct); };
});
var app = builder.Build();
app.UseForwardedHeaders();
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers.CacheControl = "no-store";
    if (ctx.Request.Query.Any(q => q.Value.ToString().Length > 4096))
    {
        ctx.Response.StatusCode = 400;
        await ctx.Response.WriteAsJsonAsync(new
        {
            message = "Parameter is too long."
        });
        return;
    }
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
    timeout.CancelAfter(TimeSpan.FromSeconds(20));
    ctx.RequestAborted = timeout.Token;
    try
    {
        await next();
    }
    catch (CatalogException e) { ctx.Response.StatusCode = e.Status is >= 400 and <= 599 ? e.Status.Value : 400; await ctx.Response.WriteAsJsonAsync(new { message = e.Message }); }
    catch (OperationCanceledException) { if (!ctx.Response.HasStarted) { ctx.Response.StatusCode = 504; await ctx.Response.WriteAsJsonAsync(new { message = "The server timed out." }, CancellationToken.None); } }
    catch (HttpRequestException) { ctx.Response.StatusCode = 502; await ctx.Response.WriteAsJsonAsync(new { message = "The catalog server cannot reach SoundCloud." }); }
});
app.UseRateLimiter();
static string? Next(string? next) => string.IsNullOrEmpty(next) ? null : next;
app.MapGet("/health", () => new { service = "DIPlayer catalogue", status = "ok" });
app.MapPost("/auth/start", (bool? persist, AccountConnect connect) => connect.Start(persist == true));
app.MapGet("/auth/callback", async (HttpContext ctx, AccountConnect connect, CancellationToken ct) =>
{
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    ctx.Response.Headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";
    return Results.Text(await connect.Callback(ctx.Request.Query["state"], ctx.Request.Query["code"], ctx.Request.Query["error"], ct), "text/plain; charset=utf-8");
});
app.MapGet("/auth/session/{id}", (string id, HttpContext ctx, AccountConnect connect) => connect.Status(id, ctx.Request.Headers.Authorization));
app.MapGet("/auth/session/{id}/data", async (string id, string kind, string? playlist, string? next, HttpContext ctx, AccountConnect connect, CancellationToken ct) => await connect.Data(id, ctx.Request.Headers.Authorization, kind, playlist, next, ct));
app.MapDelete("/auth/session/{id}", async (string id, HttpContext ctx, AccountConnect connect, CancellationToken ct) => { await connect.Disconnect(id, ctx.Request.Headers.Authorization, ct); return Results.NoContent(); });
app.MapAccountSessions();
app.MapGet("/search", async (string q, string? next, SoundCloudCatalog api, ResponseCache cache, CancellationToken ct) =>
{
    if (q.Length is < 1 or > 200)
        throw new CatalogException("Search: enter between 1 and 200 characters.");
    return await cache.Get($"search\n{q}\n{next}", ResponseCache.Search, () => api.Search(q, Next(next), ct));
});
app.MapGet("/resolve", async (string url, SoundCloudCatalog api, CancellationToken ct) => await api.ResolvePlaylist(url, ct));
app.MapGet("/playlists/{id}/tracks", async (string id, string? next, SoundCloudCatalog api, ResponseCache cache, CancellationToken ct) => await cache.Get($"playlist-tracks\n{id}\n{next}", ResponseCache.Pages, () => api.PlaylistTracks(id, Next(next), ct)));
app.MapGet("/playlists/{id}", async (string id, SoundCloudCatalog api, ResponseCache cache, CancellationToken ct) => await cache.Get($"playlist\n{id}", ResponseCache.Pages, () => api.Playlist(id, ct)));
app.MapGet("/tracks/{id}", async (string id, SoundCloudCatalog api, CancellationToken ct) => await api.GetTrack(id, ct));
app.MapGet("/tracks", async (string ids, SoundCloudCatalog api, CancellationToken ct) => await api.GetTracks(ids.Split(',', StringSplitOptions.RemoveEmptyEntries), ct));
// Never cached: signed stream URLs are short-lived and per-request.
app.MapGet("/tracks/{id}/stream", async (string id, SoundCloudCatalog api, CancellationToken ct) => Results.Json(await api.Stream(id, ct)));
app.MapGet("/tracks/{id}/related", async (string id, SoundCloudCatalog api, ResponseCache cache, CancellationToken ct) => await cache.Get($"related\n{id}", ResponseCache.Discovery, () => api.Related(id, ct)));
app.MapGet("/tracks/{id}/comments", async (string id, SoundCloudCatalog api, ResponseCache cache, CancellationToken ct) => await cache.Get($"comments\n{id}", ResponseCache.Pages, () => api.Comments(id, ct)));
app.MapGet("/tracks/{id}/stats", async (string id, SoundCloudCatalog api, ResponseCache cache, CancellationToken ct) => await cache.Get($"stats\n{id}", ResponseCache.Stats, () => api.Stats(id, ct)));
app.MapGet("/genres/tracks", async (string genre, string? next, SoundCloudCatalog api, ResponseCache cache, CancellationToken ct) => await cache.Get($"genre\n{genre}\n{next}", ResponseCache.Discovery, () => api.Genre(genre, Next(next), ct)));
app.MapGet("/users/{id}", async (string id, SoundCloudCatalog api, ResponseCache cache, CancellationToken ct) => await cache.Get($"user\n{id}", ResponseCache.Pages, () => api.Artist(id, ct)));
app.MapGet("/users/{id}/tracks", async (string id, string? next, SoundCloudCatalog api, ResponseCache cache, CancellationToken ct) => await cache.Get($"user-tracks\n{id}\n{next}", ResponseCache.Pages, () => api.UserTracks(id, Next(next), ct)));
app.MapGet("/users/{id}/playlists", async (string id, SoundCloudCatalog api, ResponseCache cache, CancellationToken ct) => await cache.Get($"user-playlists\n{id}", ResponseCache.Pages, () => api.ArtistPlaylists(id, ct)));
app.MapGet("/search/users", async (string q, SoundCloudCatalog api, ResponseCache cache, CancellationToken ct) => await cache.Get($"search-users\n{q}", ResponseCache.Search, () => api.SearchArtists(q, ct)));
app.MapGet("/search/playlists", async (string q, SoundCloudCatalog api, ResponseCache cache, CancellationToken ct) => await cache.Get($"search-playlists\n{q}", ResponseCache.Search, () => api.SearchPlaylists(q, ct)));
app.Run();
