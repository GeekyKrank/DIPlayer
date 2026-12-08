using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
namespace DIPlayer.Core;
public sealed class RemoteCatalog : ICatalog, IDiscoveryCatalog, ISoundCloudExtras, IDisposable
{
    readonly HttpClient http;
    // Small client-side response cache (raw JSON bytes, so callers never share mutable lists). Stream URLs are never cached.
    readonly ConcurrentDictionary<string, (DateTimeOffset Expires, byte[] Body)> cache = new();
    const int CacheLimit = 300;
    static readonly TimeSpan SearchTtl = TimeSpan.FromMinutes(3), StatsTtl = TimeSpan.FromMinutes(2), PageTtl = TimeSpan.FromMinutes(10);
    public RemoteCatalog(string endpoint)
    {
        var uri = new Uri(endpoint.TrimEnd('/') + "/");
        if (uri.Scheme != "https" && !(uri.IsLoopback && uri.Scheme == "http")) throw new CatalogException("The server requires HTTPS.");
        http = new HttpClient { BaseAddress = uri, Timeout = TimeSpan.FromSeconds(25) };
    }
    public void ClearCache() => cache.Clear();
    void Remember(string key, byte[] body, TimeSpan ttl)
    {
        var now = DateTimeOffset.UtcNow;
        if (cache.Count >= CacheLimit)
        {
            foreach (var entry in cache) if (entry.Value.Expires <= now) cache.TryRemove(entry.Key, out _);
            if (cache.Count >= CacheLimit)
                foreach (string old in cache.ToArray().OrderBy(e => e.Value.Expires).Take(cache.Count - CacheLimit + CacheLimit / 10 + 1).Select(e => e.Key))
                    cache.TryRemove(old, out _);
        }
        cache[key] = (now + ttl, body);
    }
    async Task<T> Get<T>(string path, CancellationToken ct, TimeSpan ttl = default)
    {
        byte[] bytes;
        if (ttl > TimeSpan.Zero && cache.TryGetValue(path, out var hit) && hit.Expires > DateTimeOffset.UtcNow) bytes = hit.Body;
        else
        {
            using var response = await http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, ct);
            bytes = await SoundCloudCatalog.ReadLimited(response.Content, 2*1024*1024, ct);
            if (!response.IsSuccessStatusCode)
            {
                string message = "The catalog server is unavailable.";
                try { using var doc = JsonDocument.Parse(bytes); message = doc.RootElement.GetProperty("message").GetString() ?? message; } catch (JsonException) { }
                throw new CatalogException(LegacyCatalogText.Translate(message),(int)response.StatusCode);
            }
            if (ttl > TimeSpan.Zero) Remember(path, bytes, ttl);
        }
        object result = JsonSerializer.Deserialize(bytes,typeof(T),CatalogJsonContext.Default)!;
        result = result switch
        {
            Track track => EnglishIssue(track),
            TrackPage page => page with { Tracks = page.Tracks.Select(EnglishIssue).ToList() },
            List<Track> tracks => tracks.Select(EnglishIssue).ToList(),
            _ => result
        };
        return (T)result;
    }
    static Track EnglishIssue(Track track) => track.Issue == null ? track : track with { Issue = LegacyCatalogText.Translate(track.Issue) };
    static string E(string? s) => Uri.EscapeDataString(s ?? "");
    public Task<TrackPage> Search(string q,string? next,CancellationToken ct) => Get<TrackPage>($"search?q={E(q)}&next={E(next)}",ct,SearchTtl);
    public Task<PlaylistInfo> ResolvePlaylist(string url,CancellationToken ct) => Get<PlaylistInfo>($"resolve?url={E(url)}",ct);
    public Task<TrackPage> PlaylistTracks(string id,string? next,CancellationToken ct) => Get<TrackPage>($"playlists/{E(id)}/tracks?next={E(next)}",ct,PageTtl);
    public Task<Track> GetTrack(string id,CancellationToken ct) => Get<Track>($"tracks/{E(id)}",ct);
    public Task<List<Track>> GetTracks(IReadOnlyList<string> ids,CancellationToken ct)=>Get<List<Track>>($"tracks?ids={E(string.Join(",",ids))}",ct);
    public Task<string> Stream(string id,CancellationToken ct) => Get<string>($"tracks/{E(id)}/stream",ct);
    public Task<TrackPage> Related(string id,CancellationToken ct) => Get<TrackPage>($"tracks/{E(id)}/related",ct,PageTtl);
    public Task<TrackPage> Genre(string genre,string? next,CancellationToken ct) => Get<TrackPage>($"genres/tracks?genre={E(genre)}&next={E(next)}",ct,PageTtl);
    public Task<TrackPage> UserTracks(string userId,string? next,CancellationToken ct) => Get<TrackPage>($"users/{E(userId)}/tracks?next={E(next)}",ct,PageTtl);
    public Task<List<ArtistInfo>> SearchArtists(string q,CancellationToken ct) => Get<List<ArtistInfo>>($"search/users?q={E(q)}",ct,SearchTtl);
    public Task<List<PlaylistInfo>> SearchPlaylists(string q,CancellationToken ct) => Get<List<PlaylistInfo>>($"search/playlists?q={E(q)}",ct,SearchTtl);
    public Task<ArtistProfile> Artist(string userId,CancellationToken ct) => Get<ArtistProfile>($"users/{E(userId)}",ct,PageTtl);
    public Task<List<PlaylistDetails>> ArtistPlaylists(string userId,CancellationToken ct) => Get<List<PlaylistDetails>>($"users/{E(userId)}/playlists",ct,PageTtl);
    public Task<PlaylistDetails> Playlist(string playlistId,CancellationToken ct) => Get<PlaylistDetails>($"playlists/{E(playlistId)}",ct,PageTtl);
    public Task<List<TrackComment>> Comments(string trackId,CancellationToken ct) => Get<List<TrackComment>>($"tracks/{E(trackId)}/comments",ct,PageTtl);
    public Task<TrackStats> Stats(string trackId,CancellationToken ct) => Get<TrackStats>($"tracks/{E(trackId)}/stats",ct,StatsTtl);
    public void Dispose() => http.Dispose();
}
