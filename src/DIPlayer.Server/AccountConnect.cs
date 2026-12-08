using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DIPlayer.Core;

namespace DIPlayer.Server;

// SoundCloud account sessions.
// - Importer sessions (Start(false)) live only in bounded, expiring RAM sessions (~55 min after sign-in).
// - Durable sessions (Start(true)) slide for 30 days after the last use and are persisted to disk
//   AES-GCM encrypted (key from DIPLAYER_SESSION_KEY or a generated 0600 key file), so restarts don't sign users out.
// Clients authenticate with "Authorization: Bearer <secret>"; only a SHA-256 hash of the secret is kept.
public sealed class AccountConnect : IDisposable
{
    static readonly TimeSpan Sliding = TimeSpan.FromDays(30);
    const int MaxPending = 32, MaxDurable = 20000, MaxPerUser = 5, MaxPlaylistTracks = 500;
    static readonly byte[] StoreContext = Encoding.UTF8.GetBytes("diplayer-account-sessions-v1");
    static readonly Uri Api = new("https://api.soundcloud.com");
    static readonly string[] FeedPaths = ["/me/feed/tracks", "/me/activities/tracks"];

    sealed class Session
    {
        public required string Id;
        public required byte[] SecretHash;
        public string Verifier = "";
        public bool Durable, CallbackUsed;
        public DateTimeOffset Expires = DateTimeOffset.UtcNow.AddMinutes(10), TokenExpires, Created = DateTimeOffset.UtcNow;
        public string? Token, Refresh, UserId, Name, Avatar, Error;
        public readonly SemaphoreSlim Gate = new(1);
    }
    sealed record StoredSession(string Id, string SecretHash, string Token, string? Refresh, DateTimeOffset TokenExpires, DateTimeOffset Expires, DateTimeOffset Created, string UserId, string? Name, string? Avatar);

    readonly string clientId, clientSecret, redirectUri;
    readonly HttpClient http;
    readonly string? storeFile;
    readonly byte[]? storeKey;
    readonly ConcurrentDictionary<string, Session> sessions = new();
    readonly object admission = new(), saveLock = new();
    int dirty;
    readonly System.Threading.Timer cleanup;

    public AccountConnect(string clientId, string clientSecret, string redirectUri, HttpClient http, string? storeFile = null, string? storeKey = null)
    {
        this.clientId = clientId; this.clientSecret = clientSecret; this.redirectUri = redirectUri; this.http = http;
        if (!string.IsNullOrWhiteSpace(storeFile))
        {
            this.storeFile = Path.GetFullPath(storeFile);
            this.storeKey = LoadKey(storeKey);
            Load();
        }
        cleanup = new System.Threading.Timer(_ => Maintain(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    static string Random() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    static byte[] Hash(string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(secret));
    static string? Text(JsonElement r, string name) => r.ValueKind == JsonValueKind.Object && r.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    static int Number(JsonElement r, string name) => r.ValueKind == JsonValueKind.Object && r.TryGetProperty(name, out var p) && p.TryGetInt32(out int n) ? n : 0;
    static string IdOf(JsonElement r) => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("id", out var id) && id.ValueKind is JsonValueKind.Number or JsonValueKind.String ? id.ToString() : Text(r, "urn") ?? "";
    static JsonElement Collection(JsonElement root) => root.ValueKind == JsonValueKind.Array ? root : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("collection", out var c) && c.ValueKind == JsonValueKind.Array ? c : default;
    static IEnumerable<JsonElement> Items(JsonElement root) { var c = Collection(root); return c.ValueKind == JsonValueKind.Array ? c.EnumerateArray() : Enumerable.Empty<JsonElement>(); }
    static string? NextHref(JsonElement root) => root.ValueKind == JsonValueKind.Object ? Text(root, "next_href") : null;
    static CatalogException Expired() => new("SoundCloud sign-in expired. Sign in again.", 401);

    // ---------- storage ----------

    byte[] LoadKey(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            byte[] key = Convert.FromBase64String(configured.Trim());
            if (key.Length != 32) throw new InvalidOperationException("DIPLAYER_SESSION_KEY must be 32 bytes, base64 encoded.");
            return key;
        }
        string keyFile = storeFile + ".key";
        if (File.Exists(keyFile))
        {
            byte[] key = File.ReadAllBytes(keyFile);
            if (key.Length != 32) throw new InvalidOperationException("The account session key file is invalid.");
            return key;
        }
        byte[] created = RandomNumberGenerator.GetBytes(32);
        WritePrivate(keyFile, created);
        return created;
    }
    static void WritePrivate(string file, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string tmp = file + ".tmp";
        File.WriteAllBytes(tmp, []);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllBytes(tmp, data);
        File.Move(tmp, file, true);
    }
    void Load()
    {
        if (storeFile == null || storeKey == null || !File.Exists(storeFile)) return;
        try
        {
            byte[] sealedData = File.ReadAllBytes(storeFile);
            if (sealedData.Length < 28) return;
            byte[] plain = new byte[sealedData.Length - 28];
            using (var aes = new AesGcm(storeKey, 16))
                aes.Decrypt(sealedData.AsSpan(0, 12), sealedData.AsSpan(28), sealedData.AsSpan(12, 16), plain, StoreContext);
            var stored = JsonSerializer.Deserialize<List<StoredSession>>(plain) ?? [];
            var now = DateTimeOffset.UtcNow;
            foreach (var item in stored)
                if (item.Expires > now && item.Id.Length > 0 && item.Token.Length > 0)
                    sessions[item.Id] = new Session
                    {
                        Id = item.Id, SecretHash = Convert.FromBase64String(item.SecretHash), Durable = true, CallbackUsed = true,
                        Token = item.Token, Refresh = item.Refresh, TokenExpires = item.TokenExpires, Expires = item.Expires,
                        Created = item.Created, UserId = item.UserId, Name = item.Name, Avatar = item.Avatar
                    };
        }
        catch (Exception e) when (e is CryptographicException or JsonException or IOException or FormatException or NotSupportedException)
        {
            Console.Error.WriteLine("Account session store could not be read; starting without saved sessions.");
        }
    }
    void Save()
    {
        if (storeFile == null || storeKey == null) return;
        lock (saveLock)
        {
            Interlocked.Exchange(ref dirty, 0);
            var now = DateTimeOffset.UtcNow;
            var list = new List<StoredSession>();
            foreach (var s in sessions.Values)
                lock (s)
                    if (s.Durable && s.Token != null && s.UserId != null && s.Expires > now)
                        list.Add(new StoredSession(s.Id, Convert.ToBase64String(s.SecretHash), s.Token, s.Refresh, s.TokenExpires, s.Expires, s.Created, s.UserId, s.Name, s.Avatar));
            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(list);
            byte[] nonce = RandomNumberGenerator.GetBytes(12), tag = new byte[16], cipher = new byte[plain.Length];
            using (var aes = new AesGcm(storeKey, 16)) aes.Encrypt(nonce, plain, cipher, tag, StoreContext);
            CryptographicOperations.ZeroMemory(plain);
            byte[] output = new byte[28 + cipher.Length];
            nonce.CopyTo(output, 0); tag.CopyTo(output, 12); cipher.CopyTo(output, 28);
            WritePrivate(storeFile, output);
        }
    }
    void SaveSafe()
    {
        try { Save(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            Interlocked.Exchange(ref dirty, 1);
            Console.Error.WriteLine("Account session store could not be written; retrying later.");
        }
    }
    void MarkDirty() => Interlocked.Exchange(ref dirty, 1);
    /// <summary>Writes pending session changes (sliding expiry) to disk. Call on shutdown.</summary>
    public void Flush() { if (Volatile.Read(ref dirty) != 0) SaveSafe(); }
    void Maintain() { Prune(); Flush(); }
    void Prune()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in sessions)
            if (pair.Value.Expires < now && sessions.TryRemove(pair.Key, out var removed) && removed.Durable && removed.Token != null) MarkDirty();
    }
    void Remove(Session s)
    {
        if (sessions.TryRemove(s.Id, out _) && s.Durable) SaveSafe();
    }

    // ---------- sign-in ----------

    public object Start(bool persist = false)
    {
        lock (admission)
        {
            Prune();
            if (sessions.Values.Count(x => x.Token == null) >= MaxPending || sessions.Count >= MaxDurable + MaxPending)
                throw new CatalogException("Account sign-in is busy. Please try again later.", 429);
            string id = Random(), secret = Random();
            var session = new Session { Id = id, SecretHash = Hash(secret), Verifier = Random(), Durable = persist };
            sessions[id] = session;
            string challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(session.Verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            string url = "https://secure.soundcloud.com/authorize?response_type=code&client_id=" + Uri.EscapeDataString(clientId) + "&redirect_uri=" + Uri.EscapeDataString(redirectUri) + "&state=" + id + "&code_challenge_method=S256&code_challenge=" + challenge;
            return new { id, secret, url, expiresIn = 600, durable = persist };
        }
    }
    Session Authorized(string id, string? header)
    {
        var now = DateTimeOffset.UtcNow;
        if (header == null || !header.StartsWith("Bearer ", StringComparison.Ordinal) || !sessions.TryGetValue(id, out var session) || session.Expires < now ||
            !CryptographicOperations.FixedTimeEquals(Hash(header[7..]), session.SecretHash))
            throw new CatalogException("This sign-in session has expired. Sign in again.", 401);
        if (session.Durable && session.Token != null)
            lock (session)
            {
                var renewed = now + Sliding;
                if (renewed - session.Expires > TimeSpan.FromHours(1)) { session.Expires = renewed; MarkDirty(); }
            }
        return session;
    }
    public object Status(string id, string? header)
    {
        var s = Authorized(id, header);
        return new { status = s.Error != null ? "error" : s.Token != null && s.UserId != null ? "ready" : "waiting", userId = s.UserId, name = s.Name, avatar = s.Avatar, durable = s.Durable, message = s.Error };
    }
    async Task SetToken(Session session, Dictionary<string, string> form, CancellationToken ct)
    {
        form["client_id"] = clientId; form["client_secret"] = clientSecret;
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://secure.soundcloud.com/oauth/token") { Content = new FormUrlEncodedContent(form) };
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new CatalogException("SoundCloud could not complete sign-in. Check the registered callback URL and try again.", 401);
        using var json = JsonDocument.Parse(await SoundCloudCatalog.ReadLimited(response.Content, 64 * 1024, ct));
        ApplyToken(session, json.RootElement);
    }
    static void ApplyToken(Session session, JsonElement root)
    {
        string token = Text(root, "access_token") ?? throw new CatalogException("SoundCloud returned an invalid token response.");
        lock (session)
        {
            session.Token = token;
            session.Refresh = Text(root, "refresh_token") ?? session.Refresh;
            session.TokenExpires = DateTimeOffset.UtcNow.AddSeconds(root.TryGetProperty("expires_in", out var n) && n.TryGetInt32(out int seconds) ? seconds : 3600);
        }
    }
    /// <summary>Exchanges the refresh token. Caller holds session.Gate.</summary>
    async Task RefreshToken(Session s, CancellationToken ct)
    {
        if (s.Refresh == null) { Remove(s); throw Expired(); }
        var form = new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = s.Refresh, ["client_id"] = clientId, ["client_secret"] = clientSecret };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://secure.soundcloud.com/oauth/token") { Content = new FormUrlEncodedContent(form) };
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            // The refresh token was revoked or already used: this session can never work again.
            lock (s) { s.Token = null; s.Refresh = null; }
            Remove(s);
            throw Expired();
        }
        if (!response.IsSuccessStatusCode) throw new CatalogException("SoundCloud is temporarily unavailable. Please try again.", 503);
        using var json = JsonDocument.Parse(await SoundCloudCatalog.ReadLimited(response.Content, 64 * 1024, ct));
        ApplyToken(s, json.RootElement);
        if (s.Durable) SaveSafe(); // refresh tokens rotate; persist immediately
    }
    /// <summary>Returns a valid access token, refreshing it when it is about to expire or when <paramref name="stale"/> was rejected.</summary>
    async Task<string> AccessToken(Session s, string? stale, CancellationToken ct)
    {
        await s.Gate.WaitAsync(ct);
        try
        {
            if (s.Token == null || s.UserId == null) throw new CatalogException("Finish signing in first.", 401);
            if (stale != null ? s.Token == stale : s.TokenExpires < DateTimeOffset.UtcNow.AddSeconds(30) && s.Refresh != null)
                await RefreshToken(s, ct);
            return s.Token ?? throw Expired();
        }
        finally { s.Gate.Release(); }
    }
    async Task<JsonDocument> Read(string token, string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Api, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("OAuth", token);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw Failure(response.StatusCode);
        return JsonDocument.Parse(await SoundCloudCatalog.ReadLimited(response.Content, 2 * 1024 * 1024, ct));
    }
    static CatalogException Failure(HttpStatusCode status) => new(status switch
    {
        HttpStatusCode.Unauthorized => "SoundCloud sign-in expired. Sign in again.",
        HttpStatusCode.Forbidden => "SoundCloud did not allow this action.",
        HttpStatusCode.NotFound => "SoundCloud could not find this item.",
        HttpStatusCode.TooManyRequests => "SoundCloud request limit reached. Please try again later.",
        HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict => "SoundCloud rejected the request.",
        _ => "SoundCloud could not complete the request. Please try again."
    }, (int)status >= 500 ? 502 : (int)status is >= 400 and < 500 ? (int)status : 502);
    /// <summary>Calls the official API with the session's OAuth token; retries once with a refreshed token on 401.</summary>
    async Task<JsonDocument?> Send(Session s, HttpMethod method, string pathAndQuery, object? body, int maxBytes, CancellationToken ct)
    {
        var uri = new Uri(Api, pathAndQuery);
        if (uri.Scheme != "https" || uri.Host != Api.Host || !uri.IsDefaultPort) throw new CatalogException("Invalid SoundCloud request.");
        string token = await AccessToken(s, null, ct);
        for (int attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("OAuth", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0 && s.Refresh != null)
            {
                token = await AccessToken(s, token, ct);
                continue;
            }
            if (!response.IsSuccessStatusCode) throw Failure(response.StatusCode);
            if (response.StatusCode == HttpStatusCode.NoContent) return null;
            byte[] bytes = await SoundCloudCatalog.ReadLimited(response.Content, maxBytes, ct);
            if (bytes.Length == 0) return null;
            try { return JsonDocument.Parse(bytes); }
            catch (JsonException) { if (method == HttpMethod.Get) throw new CatalogException("SoundCloud returned an invalid response.", 502); return null; }
        }
    }
    public async Task<string> Callback(string? state, string? code, string? error, CancellationToken ct)
    {
        Prune();
        if (state == null || !sessions.TryGetValue(state, out var s)) return "Sign-in expired. Return to DIPlayer and try again.";
        await s.Gate.WaitAsync(ct);
        try
        {
            if (s.CallbackUsed) return "This sign-in has already been handled. Return to DIPlayer.";
            s.CallbackUsed = true;
            if (error != null || string.IsNullOrEmpty(code)) { s.Error = "Sign-in was canceled or denied."; return s.Error; }
            try
            {
                await SetToken(s, new() { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = s.Verifier, ["redirect_uri"] = redirectUri }, ct);
                using var me = await Read(s.Token!, "/me", ct);
                lock (s)
                {
                    s.UserId = IdOf(me.RootElement); s.Name = Text(me.RootElement, "username") ?? "SoundCloud"; s.Avatar = Text(me.RootElement, "avatar_url");
                    s.Expires = s.Durable ? DateTimeOffset.UtcNow + Sliding : DateTimeOffset.UtcNow.AddMinutes(55);
                }
                if (s.UserId.Length == 0) throw new CatalogException("SoundCloud returned an invalid profile.");
                if (s.Durable)
                {
                    // Keep only the most recent sessions of one account (e.g. repeated sign-ins on one PC).
                    foreach (var old in sessions.Values.Where(x => x != s && x.Durable && x.UserId == s.UserId).OrderByDescending(x => x.Expires).Skip(MaxPerUser - 1).ToList())
                        sessions.TryRemove(old.Id, out _);
                    SaveSafe();
                    return "Signed in. Return to DIPlayer — you will stay signed in. You may close this tab.";
                }
                return "Signed in. Return to DIPlayer to import your playlists and Likes. You may close this tab.";
            }
            catch (Exception e) when (e is CatalogException or HttpRequestException or JsonException or OperationCanceledException or InvalidOperationException)
            {
                s.Token = null; s.Refresh = null; s.UserId = null; s.Error = e is CatalogException ? e.Message : "Could not finish sign-in. Return to DIPlayer and try again.";
                return s.Error;
            }
        }
        finally { s.Gate.Release(); }
    }

    // ---------- one-time library import ----------

    public async Task<JsonElement> Data(string id, string? header, string kind, string? playlist, string? next, CancellationToken ct)
    {
        var s = Authorized(id, header);
        if (s.Token == null || s.UserId == null) throw new CatalogException("Finish signing in before importing.", 401);
        string path = kind switch { "playlists" => "/me/playlists", "liked-playlists" => "/me/likes/playlists", "likes" => "/me/likes/tracks", "tracks" when playlist != null && playlist.Length <= 100 && playlist.All(c => char.IsAsciiLetterOrDigit(c) || c is ':' or '-' or '_') => "/playlists/" + Uri.EscapeDataString(playlist) + "/tracks", _ => throw new CatalogException("Invalid library request.") };
        string target = path + "?limit=200&linked_partitioning=true" + (kind is "playlists" or "liked-playlists" ? "&show_tracks=false" : "&access=playable,preview,blocked");
        if (!string.IsNullOrEmpty(next)) target = Cursor(next, path);
        using var json = await Send(s, HttpMethod.Get, target, null, 2 * 1024 * 1024, ct) ?? throw new CatalogException("SoundCloud returned an empty response.", 502);
        return json.RootElement.Clone();
    }
    static string Cursor(string next, params string[] paths)
    {
        if (!Uri.TryCreate(next, UriKind.Absolute, out var cursor) || cursor.Scheme != "https" || cursor.Host != "api.soundcloud.com" || !cursor.IsDefaultPort || cursor.UserInfo.Length != 0 || !paths.Contains(cursor.AbsolutePath) || cursor.Query.Length > 4096)
            throw new CatalogException("Invalid account-library page.");
        return cursor.PathAndQuery;
    }

    // ---------- durable account API ----------

    /// <summary>Accepts "123" or "soundcloud:tracks:123"; returns the numeric id.</summary>
    static long NumericId(string? value)
    {
        string text = value?.Trim() ?? "";
        int colon = text.LastIndexOf(':');
        if (colon >= 0) text = text[(colon + 1)..];
        if (text.Length is < 1 or > 19 || !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0)
            throw new CatalogException("Invalid identifier.");
        return id;
    }
    static Track? FeedTrack(JsonElement item)
    {
        var entry = item;
        if (item.ValueKind == JsonValueKind.Object)
            foreach (string key in new[] { "origin", "track" })
                if (item.TryGetProperty(key, out var nested) && nested.ValueKind == JsonValueKind.Object) { entry = nested; break; }
        if (entry.ValueKind != JsonValueKind.Object) return null;
        string? kind = Text(entry, "kind");
        if (kind != null && kind != "track") return null;
        var track = SoundCloudCatalog.ParseTrack(entry);
        return track.Id.Length > 0 ? track : null;
    }
    static TrackPage TrackList(JsonDocument? json)
    {
        if (json == null) return new TrackPage([], null);
        var seen = new HashSet<string>();
        var tracks = Items(json.RootElement).Select(FeedTrack).OfType<Track>().Where(t => seen.Add(t.Id)).ToList();
        return new TrackPage(tracks, NextHref(json.RootElement));
    }

    public async Task<object> Me(string id, string? header, CancellationToken ct)
    {
        var s = Authorized(id, header);
        using var me = await Send(s, HttpMethod.Get, "/me", null, 256 * 1024, ct) ?? throw new CatalogException("SoundCloud returned an empty profile.", 502);
        string user = IdOf(me.RootElement);
        if (user.Length == 0) throw new CatalogException("SoundCloud returned an invalid profile.", 502);
        bool changed;
        lock (s)
        {
            string? name = Text(me.RootElement, "username") ?? s.Name, avatar = Text(me.RootElement, "avatar_url");
            changed = name != s.Name || avatar != s.Avatar;
            s.Name = name; s.Avatar = avatar;
        }
        if (changed && s.Durable) MarkDirty();
        return new
        {
            userId = s.UserId, name = s.Name, avatar = s.Avatar, permalink = Text(me.RootElement, "permalink_url"),
            followers = Number(me.RootElement, "followers_count"), followings = Number(me.RootElement, "followings_count"),
            likes = Number(me.RootElement, "public_favorites_count"), tracks = Number(me.RootElement, "track_count")
        };
    }
    public async Task<TrackPage> Feed(string id, string? header, string? next, CancellationToken ct)
    {
        var s = Authorized(id, header);
        if (!string.IsNullOrEmpty(next))
        {
            using var page = await Send(s, HttpMethod.Get, Cursor(next, FeedPaths), null, 4 * 1024 * 1024, ct);
            return TrackList(page);
        }
        try
        {
            using var page = await Send(s, HttpMethod.Get, FeedPaths[0] + "?limit=50&linked_partitioning=true&access=playable,preview,blocked", null, 4 * 1024 * 1024, ct);
            return TrackList(page);
        }
        catch (CatalogException e) when (e.Status is 404 or 400)
        {
            using var page = await Send(s, HttpMethod.Get, FeedPaths[1] + "?limit=50&linked_partitioning=true", null, 4 * 1024 * 1024, ct);
            return TrackList(page);
        }
    }
    public async Task<TrackPage> Likes(string id, string? header, string? next, int? limit, CancellationToken ct)
    {
        var s = Authorized(id, header);
        const string path = "/me/likes/tracks";
        string target = !string.IsNullOrEmpty(next) ? Cursor(next, path)
            : path + "?limit=" + Math.Clamp(limit ?? 50, 1, 200).ToString(CultureInfo.InvariantCulture) + "&linked_partitioning=true&access=playable,preview,blocked";
        using var page = await Send(s, HttpMethod.Get, target, null, 6 * 1024 * 1024, ct);
        return TrackList(page);
    }
    public async Task SetLike(string id, string? header, string trackId, bool like, CancellationToken ct)
    {
        var s = Authorized(id, header);
        string target = "/likes/tracks/" + NumericId(trackId).ToString(CultureInfo.InvariantCulture);
        try { using var result = await Send(s, like ? HttpMethod.Post : HttpMethod.Delete, target, null, 256 * 1024, ct); }
        catch (CatalogException e) when (!like && e.Status == 404) { } // already not liked
    }
    public async Task<object> Followings(string id, string? header, string? next, CancellationToken ct)
    {
        var s = Authorized(id, header);
        const string path = "/me/followings";
        string target = !string.IsNullOrEmpty(next) ? Cursor(next, path) : path + "?limit=200&linked_partitioning=true";
        using var page = await Send(s, HttpMethod.Get, target, null, 4 * 1024 * 1024, ct);
        if (page == null) return new { artists = new List<ArtistInfo>(), next = (string?)null };
        var artists = Items(page.RootElement)
            .Select(u => u.ValueKind == JsonValueKind.Object && u.TryGetProperty("user", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : u)
            .Where(u => u.ValueKind == JsonValueKind.Object)
            .Select(u => new ArtistInfo(IdOf(u), Text(u, "username") ?? "Artist", Text(u, "avatar_url"), Number(u, "followers_count"), Number(u, "track_count")))
            .Where(a => a.Id.Length > 0).ToList();
        return new { artists, next = NextHref(page.RootElement) };
    }
    public async Task SetFollow(string id, string? header, string userId, bool follow, CancellationToken ct)
    {
        var s = Authorized(id, header);
        string target = "/me/followings/" + NumericId(userId).ToString(CultureInfo.InvariantCulture);
        try { using var result = await Send(s, follow ? HttpMethod.Put : HttpMethod.Delete, target, null, 256 * 1024, ct); }
        catch (CatalogException e) when (!follow && e.Status == 404) { } // already not followed
    }
    static (string? Title, string Sharing, List<long> Tracks) PlaylistBody(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) throw new CatalogException("Invalid playlist request.");
        string? title = Text(body, "title")?.Trim();
        if (title != null && title.Length is < 1 or > 100) throw new CatalogException("Playlist titles must be 1–100 characters.");
        string sharing = Text(body, "sharing") ?? "private";
        if (sharing is not ("private" or "public")) throw new CatalogException("Invalid playlist visibility.");
        var tracks = new List<long>();
        if ((body.TryGetProperty("trackIds", out var list) || body.TryGetProperty("tracks", out list)) && list.ValueKind == JsonValueKind.Array)
            foreach (var item in list.EnumerateArray())
            {
                long trackId = NumericId(item.ValueKind == JsonValueKind.Object ? IdOf(item) : item.ValueKind is JsonValueKind.String or JsonValueKind.Number ? item.ToString() : null);
                if (!tracks.Contains(trackId)) tracks.Add(trackId);
                if (tracks.Count > MaxPlaylistTracks) throw new CatalogException("SoundCloud playlists can hold up to 500 tracks.");
            }
        return (title, sharing, tracks);
    }
    public async Task<object> CreatePlaylist(string id, string? header, JsonElement body, CancellationToken ct)
    {
        var s = Authorized(id, header);
        var (title, sharing, tracks) = PlaylistBody(body);
        if (title == null) throw new CatalogException("Enter a playlist title.");
        var payload = new { playlist = new { title, sharing, tracks = tracks.Select(t => new { id = t }).ToArray() } };
        using var created = await Send(s, HttpMethod.Post, "/playlists", payload, 4 * 1024 * 1024, ct) ?? throw new CatalogException("SoundCloud did not return the new playlist.", 502);
        string playlistId = IdOf(created.RootElement);
        if (playlistId.Length == 0) throw new CatalogException("SoundCloud did not return the new playlist.", 502);
        return new { id = playlistId, permalink = Text(created.RootElement, "permalink_url") };
    }
    public async Task UpdatePlaylist(string id, string? header, string playlistId, JsonElement body, CancellationToken ct)
    {
        var s = Authorized(id, header);
        long playlist = NumericId(playlistId);
        var (title, _, tracks) = PlaylistBody(body);
        object payload = title == null
            ? (object)new { playlist = new { tracks = tracks.Select(t => new { id = t }).ToArray() } }
            : new { playlist = new { title, tracks = tracks.Select(t => new { id = t }).ToArray() } };
        using var updated = await Send(s, HttpMethod.Put, "/playlists/" + playlist.ToString(CultureInfo.InvariantCulture), payload, 4 * 1024 * 1024, ct);
    }

    // ---------- sign-out ----------

    public async Task Disconnect(string id, string? header, CancellationToken ct)
    {
        var s = Authorized(id, header);
        sessions.TryRemove(id, out _);
        if (s.Durable) SaveSafe();
        await s.Gate.WaitAsync(ct);
        try
        {
            if (s.Token != null)
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, "https://secure.soundcloud.com/sign-out") { Content = JsonContent.Create(new { access_token = s.Token }) };
                    using var response = await http.SendAsync(request, ct);
                }
                catch (HttpRequestException) { }
                catch (OperationCanceledException) { }
            }
            lock (s) { s.Token = null; s.Refresh = null; }
        }
        finally { s.Gate.Release(); }
    }
    public void Dispose() { cleanup.Dispose(); Flush(); sessions.Clear(); http.Dispose(); }
}
