using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using DIPlayer.Core;

namespace DIPlayer.Server;

// Durable SoundCloud account API for the desktop client (Bearer session secret, see AccountConnect).
static class AccountEndpoints
{
    const int MaxBody = 64 * 1024;
    static string? Auth(HttpContext ctx) => ctx.Request.Headers.Authorization;

    /// <summary>Kestrel rejects request bodies globally; allow a small JSON body for this request only.</summary>
    static async Task<JsonElement> Body(HttpContext ctx, CancellationToken ct)
    {
        if (ctx.Request.ContentLength > MaxBody) throw new CatalogException("The request is too large.", 413);
        var limit = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = MaxBody;
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, default, ct);
            return doc.RootElement.Clone();
        }
        catch (JsonException) { throw new CatalogException("Invalid request body."); }
        catch (BadHttpRequestException e) { throw new CatalogException("Invalid request body.", e.StatusCode); }
    }

    public static void MapAccountSessions(this WebApplication app)
    {
        var connect = app.Services.GetRequiredService<AccountConnect>();
        app.Lifetime.ApplicationStopping.Register(connect.Flush);
        app.MapGet("/auth/session/{id}/me", async (string id, HttpContext ctx, AccountConnect c, CancellationToken ct) => await c.Me(id, Auth(ctx), ct));
        app.MapGet("/auth/session/{id}/feed", async (string id, string? next, HttpContext ctx, AccountConnect c, CancellationToken ct) => await c.Feed(id, Auth(ctx), next, ct));
        app.MapGet("/auth/session/{id}/likes", async (string id, string? next, int? limit, HttpContext ctx, AccountConnect c, CancellationToken ct) => await c.Likes(id, Auth(ctx), next, limit, ct));
        app.MapPost("/auth/session/{id}/likes/{trackId}", async (string id, string trackId, HttpContext ctx, AccountConnect c, CancellationToken ct) => { await c.SetLike(id, Auth(ctx), trackId, true, ct); return Results.NoContent(); });
        app.MapDelete("/auth/session/{id}/likes/{trackId}", async (string id, string trackId, HttpContext ctx, AccountConnect c, CancellationToken ct) => { await c.SetLike(id, Auth(ctx), trackId, false, ct); return Results.NoContent(); });
        app.MapGet("/auth/session/{id}/followings", async (string id, string? next, HttpContext ctx, AccountConnect c, CancellationToken ct) => await c.Followings(id, Auth(ctx), next, ct));
        app.MapPut("/auth/session/{id}/followings/{userId}", async (string id, string userId, HttpContext ctx, AccountConnect c, CancellationToken ct) => { await c.SetFollow(id, Auth(ctx), userId, true, ct); return Results.NoContent(); });
        app.MapDelete("/auth/session/{id}/followings/{userId}", async (string id, string userId, HttpContext ctx, AccountConnect c, CancellationToken ct) => { await c.SetFollow(id, Auth(ctx), userId, false, ct); return Results.NoContent(); });
        app.MapPost("/auth/session/{id}/playlists", async (string id, HttpContext ctx, AccountConnect c, CancellationToken ct) => await c.CreatePlaylist(id, Auth(ctx), await Body(ctx, ct), ct));
        app.MapPut("/auth/session/{id}/playlists/{playlistId}", async (string id, string playlistId, HttpContext ctx, AccountConnect c, CancellationToken ct) => { await c.UpdatePlaylist(id, Auth(ctx), playlistId, await Body(ctx, ct), ct); return Results.NoContent(); });
    }
}
