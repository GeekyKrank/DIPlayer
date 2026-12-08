using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace DIPlayer.Core;

// Only this trusted adapter needs application credentials. Never embed these in a distributed binary.
public sealed class SoundCloudCatalog(string clientId, string clientSecret, string? tokenFile = null) : ICatalog, IDiscoveryCatalog, ISoundCloudExtras, IDisposable
{
    readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
    readonly SemaphoreSlim tokenLock = new(1, 1);
    string? token, refresh;
    DateTimeOffset expires;
    bool tokenLoaded;
    sealed record TokenState(string Token,string? Refresh,DateTimeOffset Expires);
    static readonly Uri Api = new("https://api.soundcloud.com");
    public void Dispose() { http.Dispose(); tokenLock.Dispose(); }
    async Task<string> Token(CancellationToken ct)
    {
        await tokenLock.WaitAsync(ct);
        try
        {
            if (!tokenLoaded)
            {
                tokenLoaded=true;
                if(tokenFile!=null && File.Exists(tokenFile))
                {
                    var saved=JsonSerializer.Deserialize<TokenState>(await File.ReadAllTextAsync(tokenFile,ct));
                    if(saved!=null){token=saved.Token;refresh=saved.Refresh;expires=saved.Expires;}
                }
            }
            if (token != null && DateTimeOffset.UtcNow < expires) return token;
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://secure.soundcloud.com/oauth/token");
            if (refresh == null)
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(clientId + ":" + clientSecret)));
                req.Content = new FormUrlEncodedContent(new Dictionary<string,string> { ["grant_type"] = "client_credentials" });
            }
            else req.Content = new FormUrlEncodedContent(new Dictionary<string,string> { ["grant_type"] = "refresh_token", ["client_id"] = clientId, ["client_secret"] = clientSecret, ["refresh_token"] = refresh });
            using var res = await http.SendAsync(req, ct);
            await EnsureResponse(res,ct);
            using var json = JsonDocument.Parse(await ReadLimited(res.Content, 1024 * 1024, ct));
            token = json.RootElement.GetProperty("access_token").GetString()!;
            refresh = Text(json.RootElement, "refresh_token");
            expires = DateTimeOffset.UtcNow.AddSeconds(json.RootElement.GetProperty("expires_in").GetDouble() - 120);
            if(tokenFile!=null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(tokenFile))!);
                var tmp=tokenFile+".tmp";
                await File.WriteAllTextAsync(tmp,JsonSerializer.Serialize(new TokenState(token,refresh,expires)),ct);
                if(!OperatingSystem.IsWindows())File.SetUnixFileMode(tmp,UnixFileMode.UserRead|UnixFileMode.UserWrite);
                File.Move(tmp,tokenFile,true);
            }
            return token;
        }
        finally { tokenLock.Release(); }
    }
    public static async Task<byte[]> ReadLimited(HttpContent content, int max, CancellationToken ct)
    {
        if (content.Headers.ContentLength > max) throw new CatalogException("The response exceeds the size limit.");
        await using var input = await content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        byte[] buffer = new byte[16384];
        int n;
        while ((n = await input.ReadAsync(buffer, ct)) != 0)
        {
            if (output.Length + n > max) throw new CatalogException("The response exceeds the size limit.");
            output.Write(buffer, 0, n);
        }
        return output.ToArray();
    }
    internal static void Ensure(HttpStatusCode status)
    {
        if ((int)status < 400) return;
        throw new CatalogException((int)status switch {
            401 => "App authorization expired or credentials are invalid.",
            403 => "SoundCloud denied access; no specific reason was provided.",
            404 => "Track or playlist not found. It may have been removed or made private.",
            410 => "The resource was removed (HTTP 410 Gone).",
            429 => "SoundCloud rate limit reached. Wait before retrying.",
            >=500 => "SoundCloud is temporarily unavailable.",
            _ => $"SoundCloud rejected the request (HTTP {(int)status})."
        }, (int)status);
    }
    public static string? ExplicitRestriction(string? reason)=>reason?.ToLowerInvariant() switch
    {
        "geo_blocked" or "geoblocked" or "region_restricted" or "not_available_in_region"=>"This track is unavailable in your region.",
        "subscription_required" or "payment_required" or "paywall"=>"This track requires a paid SoundCloud subscription.",
        "track_deleted" or "deleted"=>"This track has been removed.",
        _=>null
    };
    static async Task EnsureResponse(HttpResponseMessage response,CancellationToken ct)
    {
        if((int)response.StatusCode<400)return;
        try
        {
            using var body=JsonDocument.Parse(await ReadLimited(response.Content,65536,ct));
            foreach(string key in new[]{"error_code","reason","error"})
                if(body.RootElement.TryGetProperty(key,out var value)&&value.ValueKind==JsonValueKind.String&&ExplicitRestriction(value.GetString()) is {} message)
                    throw new CatalogException(message,(int)response.StatusCode);
        }
        catch(JsonException){}
        Ensure(response.StatusCode);
    }
    static Uri SafeApi(string path)
    {
        var uri = new Uri(Api, path);
        if (uri.Scheme != "https" || uri.Host != Api.Host || !uri.IsDefaultPort) throw new CatalogException("Unsafe API page URL.");
        return uri;
    }
    async Task<JsonDocument> Json(string path, CancellationToken ct)
    {
        Uri uri=SafeApi(path);
        for(int redirects=0;redirects<5;redirects++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.Authorization = new AuthenticationHeaderValue("OAuth", await Token(ct));
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            await EnsureResponse(res,ct);
            if((int)res.StatusCode is >=300 and <400 && res.Headers.Location!=null)
            {uri=SafeApi(new Uri(uri,res.Headers.Location).AbsoluteUri);continue;}
            return JsonDocument.Parse(await ReadLimited(res.Content, 2 * 1024 * 1024, ct));
        }
        throw new CatalogException("Too many catalog redirects.");
    }
    public async Task<TrackPage> Search(string query, string? next, CancellationToken ct)
    {
        if(next!=null && SafeApi(next).AbsolutePath!="/tracks")throw new CatalogException("Invalid search cursor.");
        using var json = await Json(next ?? $"/tracks?q={Uri.EscapeDataString(query)}&limit=25&linked_partitioning=true", ct);
        return Page(json.RootElement);
    }
    public static string PublicPlaylistUrl(string text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var u) || u.Scheme != "https" || u.Host is not ("soundcloud.com" or "www.soundcloud.com") || !u.IsDefaultPort || u.UserInfo.Length != 0)
            throw new CatalogException("Enter https://soundcloud.com/artist/sets/playlist.");
        var parts = u.AbsolutePath.Trim('/').Split('/');
        if (parts.Length != 3 || parts[1] != "sets" || u.Query.Contains("secret", StringComparison.OrdinalIgnoreCase)) throw new CatalogException("Only public /artist/sets/playlist URLs are supported.");
        return "https://soundcloud.com" + u.AbsolutePath;
    }
    public async Task<PlaylistInfo> ResolvePlaylist(string url, CancellationToken ct)
    {
        using var json = await Json("/resolve?url=" + Uri.EscapeDataString(PublicPlaylistUrl(url)), ct);
        var r = json.RootElement;
        if (Text(r,"kind") != "playlist" || Text(r,"sharing") != "public") throw new CatalogException("The URL does not point to a public playlist.");
        return new PlaylistInfo(Id(r), Text(r,"title") ?? "Import", Number(r,"track_count"), true, Text(r,"artwork_url"), Text(r,"created_at"));
    }
    public async Task<TrackPage> PlaylistTracks(string id, string? next, CancellationToken ct)
    {
        if(next!=null && SafeApi(next).AbsolutePath!=$"/playlists/{Uri.EscapeDataString(id)}/tracks")throw new CatalogException("Invalid playlist cursor.");
        using var json = await Json(next ?? $"/playlists/{Uri.EscapeDataString(id)}/tracks?limit=25&linked_partitioning=true", ct);
        return Page(json.RootElement);
    }
    public async Task<Track> GetTrack(string id, CancellationToken ct)
    {
        using var json = await Json($"/tracks/{Uri.EscapeDataString(id)}", ct);
        return ParseTrack(json.RootElement);
    }
    public async Task<List<Track>> GetTracks(IReadOnlyList<string> ids,CancellationToken ct)
    {
        if(ids.Count is <1 or >25)throw new CatalogException("A page must contain between 1 and 25 tracks.");
        using var json=await Json("/tracks?ids="+Uri.EscapeDataString(string.Join(",",ids))+"&limit=25&linked_partitioning=true",ct);
        return Page(json.RootElement).Tracks;
    }
    public static string SafeId(string id)
    {
        if (id.Length is < 1 or > 100 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is ':' or '-' or '_')) throw new CatalogException("Invalid identifier.");
        return Uri.EscapeDataString(id);
    }
    public static readonly string[] Genres = ["Electronic", "Hip-hop & Rap", "Phonk", "House", "Techno", "Drum & Bass", "Pop", "Lo-fi", "Rock", "Ambient"];
    public async Task<TrackPage> Related(string id, CancellationToken ct)
    {
        using var json = await Json($"/tracks/{SafeId(id)}/related?limit=25&linked_partitioning=true&access=playable", ct);
        return Page(json.RootElement);
    }
    public async Task<TrackPage> Genre(string genre, string? next, CancellationToken ct)
    {
        if (genre.Length is < 1 or > 40) throw new CatalogException("Invalid genre.");
        if (next != null && SafeApi(next).AbsolutePath != "/tracks") throw new CatalogException("Invalid genre cursor.");
        using var json = await Json(next ?? $"/tracks?genres={Uri.EscapeDataString(genre)}&limit=25&linked_partitioning=true&access=playable", ct);
        return Page(json.RootElement);
    }
    public async Task<TrackPage> UserTracks(string userId, string? next, CancellationToken ct)
    {
        string path = $"/users/{SafeId(userId)}/tracks";
        if (next != null && SafeApi(next).AbsolutePath != path) throw new CatalogException("Invalid artist cursor.");
        using var json = await Json(next ?? path + "?limit=25&linked_partitioning=true&access=playable", ct);
        return Page(json.RootElement);
    }
    public async Task<List<ArtistInfo>> SearchArtists(string query, CancellationToken ct)
    {
        if (query.Length is < 1 or > 200) throw new CatalogException("Search: enter between 1 and 200 characters.");
        using var json = await Json($"/users?q={Uri.EscapeDataString(query)}&limit=10", ct);
        var list = json.RootElement.ValueKind == JsonValueKind.Array ? json.RootElement : json.RootElement.GetProperty("collection");
        return list.EnumerateArray().Select(u => new ArtistInfo(Id(u), Text(u,"username") ?? "Artist", Text(u,"avatar_url"), Number(u,"followers_count"), Number(u,"track_count")))
            .Where(a => a.Id.Length > 0 && a.TrackCount > 0).OrderByDescending(a => a.Followers).ToList();
    }
    public async Task<List<PlaylistInfo>> SearchPlaylists(string query, CancellationToken ct)
    {
        if (query.Length is < 1 or > 200) throw new CatalogException("Search: enter between 1 and 200 characters.");
        using var json = await Json($"/playlists?q={Uri.EscapeDataString(query)}&limit=10&show_tracks=false", ct);
        var list = json.RootElement.ValueKind == JsonValueKind.Array ? json.RootElement : json.RootElement.GetProperty("collection");
        return list.EnumerateArray().Where(p => Text(p,"sharing") != "private" && Number(p,"track_count") > 0)
            .Select(p => new PlaylistInfo(Id(p), Text(p,"title") ?? "Playlist", Number(p,"track_count"), true, Text(p,"artwork_url"), Text(p,"created_at"))).ToList();
    }
    // ISoundCloudExtras: artist pages, albums/playlists, timed comments and statistics.
    static JsonElement Collection(JsonElement root) => root.ValueKind == JsonValueKind.Array ? root : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("collection",out var c) && c.ValueKind == JsonValueKind.Array ? c : default;
    static IEnumerable<JsonElement> Items(JsonElement root) { var list = Collection(root); return list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : Enumerable.Empty<JsonElement>(); }
    static string? LargeImage(string? url) => url?.Replace("-large.", "-t500x500.");
    static string? Banner(JsonElement u)
    {
        if (!u.TryGetProperty("visuals",out var v)) return null;
        if (v.ValueKind == JsonValueKind.Object && v.TryGetProperty("visuals",out var inner)) v = inner;
        if (v.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in v.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Object && Text(item,"visual_url") is { Length: > 0 } url) return url;
        return null;
    }
    public async Task<ArtistProfile> Artist(string userId, CancellationToken ct)
    {
        using var json = await Json($"/users/{SafeId(userId)}", ct);
        var u = json.RootElement;
        if (u.ValueKind != JsonValueKind.Object) throw new CatalogException("Artist not found.", 404);
        string id = Id(u);
        return new ArtistProfile(id.Length > 0 ? id : userId, Text(u,"username") ?? Text(u,"full_name") ?? "Artist", LargeImage(Text(u,"avatar_url")), Banner(u),
            Text(u,"description"), Text(u,"city"), Number(u,"followers_count"), Number(u,"followings_count"), Number(u,"track_count"),
            Number(u,"playlist_count"), Text(u,"permalink_url") ?? "");
    }
    static bool IsAlbumKind(string? kind) => kind?.ToLowerInvariant() is "album" or "ep" or "single" or "compilation";
    static string? ReleaseDate(JsonElement p)
    {
        if (Text(p,"release_date") is { Length: > 0 } date) return date;
        int year = Number(p,"release_year");
        if (year <= 0) return null;
        int month = Number(p,"release_month"), day = Number(p,"release_day");
        return month is >= 1 and <= 12 ? day is >= 1 and <= 31 ? $"{year:D4}-{month:D2}-{day:D2}" : $"{year:D4}-{month:D2}" : $"{year:D4}";
    }
    static PlaylistDetails ParsePlaylist(JsonElement p)
    {
        bool hasUser = p.TryGetProperty("user",out var user) && user.ValueKind == JsonValueKind.Object;
        string? artistId = hasUser ? Id(user) : null;
        bool isAlbum = IsAlbumKind(Text(p,"playlist_type")) || IsAlbumKind(Text(p,"set_type"))
            || (p.TryGetProperty("is_album",out var flag) && flag.ValueKind == JsonValueKind.True);
        var info = new PlaylistInfo(Id(p), Text(p,"title") ?? "Playlist", Number(p,"track_count"), Text(p,"sharing") != "private",
            Text(p,"artwork_url") ?? (hasUser ? Text(user,"avatar_url") : null), Text(p,"created_at"));
        return new PlaylistDetails(info, Text(p,"metadata_artist") is { Length: > 0 } meta ? meta : hasUser ? Text(user,"username") ?? "Unknown artist" : "Unknown artist",
            string.IsNullOrEmpty(artistId) ? null : artistId, Text(p,"description"), Text(p,"genre"), ReleaseDate(p), isAlbum, Long(p,"duration"), Text(p,"permalink_url") ?? "");
    }
    public async Task<List<PlaylistDetails>> ArtistPlaylists(string userId, CancellationToken ct)
    {
        string path = $"/users/{SafeId(userId)}/playlists";
        var result = new List<PlaylistDetails>();
        string? next = path + "?show_tracks=false&limit=50&linked_partitioning=true";
        for (int page = 0; page < 4 && next != null; page++)
        {
            if (page > 0 && SafeApi(next).AbsolutePath != path) break;
            using var json = await Json(next, ct);
            result.AddRange(Items(json.RootElement).Where(p => p.ValueKind == JsonValueKind.Object).Select(ParsePlaylist)
                .Where(p => p.Info.Id.Length > 0 && p.Info.Public && p.Info.Count > 0));
            next = json.RootElement.ValueKind == JsonValueKind.Object ? Text(json.RootElement,"next_href") : null;
        }
        return result.DistinctBy(p => p.Info.Id).ToList();
    }
    public async Task<PlaylistDetails> Playlist(string playlistId, CancellationToken ct)
    {
        using var json = await Json($"/playlists/{SafeId(playlistId)}?show_tracks=false", ct);
        var r = json.RootElement;
        if (r.ValueKind != JsonValueKind.Object) throw new CatalogException("Track or playlist not found. It may have been removed or made private.", 404);
        var details = ParsePlaylist(r);
        if (!details.Info.Public) throw new CatalogException("This playlist is private.", 403);
        return details;
    }
    public async Task<List<TrackComment>> Comments(string trackId, CancellationToken ct)
    {
        using var json = await Json($"/tracks/{SafeId(trackId)}/comments?limit=200&linked_partitioning=true", ct);
        return Items(json.RootElement).Where(c => c.ValueKind == JsonValueKind.Object).Select(c =>
        {
            bool hasUser = c.TryGetProperty("user",out var user) && user.ValueKind == JsonValueKind.Object;
            return new TrackComment(Id(c), Text(c,"body") ?? "", Math.Max(0, Long(c,"timestamp")),
                hasUser ? Text(user,"username") ?? "SoundCloud user" : "SoundCloud user", hasUser ? Text(user,"avatar_url") : null);
        }).Where(c => !string.IsNullOrWhiteSpace(c.Body)).Take(200).OrderBy(c => c.TimestampMs).ToList();
    }
    public async Task<TrackStats> Stats(string trackId, CancellationToken ct)
    {
        using var json = await Json($"/tracks/{SafeId(trackId)}", ct);
        var r = json.RootElement;
        if (r.ValueKind != JsonValueKind.Object) throw new CatalogException("Track or playlist not found. It may have been removed or made private.", 404);
        long likes = Long(r,"likes_count");
        if (likes == 0) likes = Long(r,"favoritings_count");
        string id = Id(r);
        return new TrackStats(id.Length > 0 ? id : trackId, Long(r,"playback_count"), likes, Long(r,"reposts_count"), Long(r,"comment_count"),
            Text(r,"genre") is { Length: > 0 } genre ? genre : null, Text(r,"created_at"), Text(r,"waveform_url"));
    }
    public async Task<string> Stream(string id, CancellationToken ct)
    {
        var track = await GetTrack(id, ct);
        if (track.Access != "playable") throw new CatalogException(track.Issue ?? (track.Access == "preview" ? "Only a preview is available; full playback is unavailable." : "This track is unavailable outside SoundCloud; no reason was provided."));
        using var json = await Json($"/tracks/{Uri.EscapeDataString(id)}/streams", ct);
        var source = Text(json.RootElement,"hls_mp3_128_url");
        if (source == null) throw new CatalogException("This track has no supported MP3 HLS stream. AAC is not supported yet.");
        var uri = new Uri(source);
        // Stream endpoints are authenticated API redirects. OAuth is NEVER forwarded to a CDN.
        for (int redirect = 0; redirect < 5; redirect++)
        {
            if (uri.Host != Api.Host) { ValidateCdn(uri); return uri.AbsoluteUri; }
            using var req = new HttpRequestMessage(HttpMethod.Get, SafeApi(uri.AbsoluteUri));
            req.Headers.Authorization = new AuthenticationHeaderValue("OAuth", await Token(ct));
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            await EnsureResponse(res,ct);
            if ((int)res.StatusCode is >=300 and <400 && res.Headers.Location != null) { uri = new Uri(uri, res.Headers.Location); continue; }
            throw new CatalogException("Unexpected response while resolving the audio stream.");
        }
        throw new CatalogException("Too many audio redirects.");
    }
    public static void ValidateCdn(Uri uri)
    {
        if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || !(uri.Host.EndsWith(".sndcdn.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".soundcloud.com", StringComparison.OrdinalIgnoreCase)))
            throw new CatalogException("Invalid audio CDN URL.");
    }
    static string? Text(JsonElement r, string name) => r.TryGetProperty(name,out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    static int Number(JsonElement r, string name) => r.TryGetProperty(name,out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int n) ? n : 0;
    static long Long(JsonElement r, string name) => r.TryGetProperty(name,out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out long n) ? n : 0;
    static string Id(JsonElement r) => r.TryGetProperty("id",out var id) ? id.ToString() : Text(r,"urn") ?? "";
    public static Track ParseTrack(JsonElement r)
    {
        string id = Id(r);
        bool missing = !r.TryGetProperty("title",out _);
        bool hasUser = r.TryGetProperty("user",out var user) && user.ValueKind == JsonValueKind.Object;
        string artist = hasUser ? Text(user,"username") ?? "Unknown artist" : "Unknown artist";
        string? artistId = hasUser ? Id(user) : null;
        return new Track(id, Text(r,"title") ?? $"Unavailable track {id}", Text(r,"metadata_artist") ?? artist, Number(r,"duration"), Text(r,"artwork_url") ?? (hasUser ? Text(user,"avatar_url") : null), Text(r,"permalink_url") ?? "", Text(r,"access") ?? "unknown", missing ? "Track details unavailable" : ExplicitRestriction(Text(r,"access_reason")), string.IsNullOrEmpty(artistId) ? null : artistId);
    }
    static TrackPage Page(JsonElement root)
    {
        var list = root.ValueKind == JsonValueKind.Array ? root : root.GetProperty("collection");
        return new TrackPage(list.EnumerateArray().Select(ParseTrack).ToList(), root.ValueKind == JsonValueKind.Array ? null : Text(root,"next_href"));
    }
}
