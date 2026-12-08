using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DIPlayer.Core;
using DIPlayer.Storage;

namespace DIPlayer.Account;

/// <summary>
/// Signed-in SoundCloud user, backed by a durable session on the DIPlayer server.
/// The session id/secret are stored with Windows DPAPI (CurrentUser) in the app data folder.
/// <see cref="Changed"/> is raised on arbitrary threads; UI callers must marshal.
/// </summary>
public sealed class SoundCloudAccount : ISoundCloudAccount, IDisposable
{
    sealed record SavedSession(string Server, string Id, string Secret, string? UserId, string? Name, string? Avatar);

    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DIPlayer.SoundCloudAccount.v1");
    const int MaxCachePages = 25;   // up to 5000 likes / followings in the local cache

    readonly HttpClient http;
    readonly string server, file;
    readonly object sync = new();
    readonly SemaphoreSlim signInGate = new(1, 1);
    HashSet<string> liked = [], following = [];
    readonly Dictionary<string, bool> likeEdits = [], followEdits = [];
    string? session, secret, userId, userName, avatar;
    int generation;
    bool disposed;

    public SoundCloudAccount(string server, string? dataDirectory = null)
    {
        var endpoint = new Uri(server.TrimEnd('/') + "/");
        if (endpoint.Scheme != "https" && !(endpoint.IsLoopback && endpoint.Scheme == "http")) throw new CatalogException("Account sign-in requires HTTPS.");
        this.server = endpoint.AbsoluteUri;
        http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = endpoint, Timeout = TimeSpan.FromSeconds(25) };
        file = Path.Combine(dataDirectory ?? LibraryStore.DataDirectory, "soundcloud-account.dat");
    }

    public bool SignedIn { get { lock (sync) return session != null && userId != null; } }
    public string? UserId { get { lock (sync) return userId; } }
    public string? UserName { get { lock (sync) return userName; } }
    public string? Avatar { get { lock (sync) return avatar; } }
    /// <summary>True while a browser sign-in is waiting for the user.</summary>
    public bool SigningIn => signInGate.CurrentCount == 0;
    public event Action? Changed;

    void RaiseChanged()
    {
        try { Changed?.Invoke(); }
        catch (Exception e) { Debug.WriteLine("SoundCloud account Changed handler failed: " + e.Message); }
    }
    /// <summary>"soundcloud:tracks:123" and "123" refer to the same item.</summary>
    static string Key(string id)
    {
        string text = id.Trim();
        int colon = text.LastIndexOf(':');
        return colon >= 0 ? text[(colon + 1)..] : text;
    }
    static string E(string value) => Uri.EscapeDataString(value);
    static string? Text(JsonElement root, string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    static int Number(JsonElement root, string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var p) && p.TryGetInt32(out int n) ? n : 0;

    // ---------- local storage (DPAPI) ----------

    SavedSession? LoadSaved()
    {
        try
        {
            if (!File.Exists(file)) return null;
            byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(file), Entropy, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<SavedSession>(plain);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or JsonException or NotSupportedException) { return null; }
    }
    void Save()
    {
        SavedSession? state;
        lock (sync) state = session != null && secret != null ? new SavedSession(server, session, secret, userId, userName, avatar) : null;
        if (state == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            byte[] data = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(state), Entropy, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(file + ".tmp", data);
            File.Move(file + ".tmp", file, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException) { Debug.WriteLine("Could not save the SoundCloud session: " + e.Message); }
    }
    void DeleteSaved()
    {
        try { if (File.Exists(file)) File.Delete(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
    /// <summary>Drops the local session if it is still <paramref name="id"/> (e.g. the server reported it invalid).</summary>
    void Forget(string id)
    {
        lock (sync)
        {
            if (session != id) return;
            session = secret = userId = userName = avatar = null;
            liked = []; following = []; likeEdits.Clear(); followEdits.Clear();
            generation++;
        }
        DeleteSaved();
        RaiseChanged();
    }

    // ---------- HTTP ----------

    static string ErrorMessage(byte[] bytes, string fallback)
    {
        try
        {
            using var error = JsonDocument.Parse(bytes);
            return Text(error.RootElement, "message") ?? fallback;
        }
        catch (JsonException) { return fallback; }
    }
    async Task<byte[]> Raw(HttpMethod method, string path, string? bearer, string? json, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (json != null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        byte[] bytes = await SoundCloudCatalog.ReadLimited(response.Content, 4 * 1024 * 1024, ct);
        if (!response.IsSuccessStatusCode)
            throw new CatalogException(ErrorMessage(bytes, response.StatusCode == HttpStatusCode.TooManyRequests
                ? "The server is busy. Please try again in a minute." : "SoundCloud account service is unavailable. Please try again later."), (int)response.StatusCode);
        return bytes;
    }
    /// <summary>Authenticated call to /auth/session/{id}{relative}. A 401 signs the account out locally.</summary>
    async Task<byte[]> Call(HttpMethod method, string relative, string? json, CancellationToken ct)
    {
        string id, key;
        lock (sync)
        {
            if (session == null || secret == null || userId == null) throw new CatalogException("Sign in to SoundCloud first.", 401);
            id = session; key = secret;
        }
        try { return await Raw(method, "auth/session/" + E(id) + relative, key, json, ct); }
        catch (CatalogException e) when (e.Status == 401)
        {
            Forget(id);
            throw new CatalogException("Your SoundCloud sign-in has expired. Sign in again.", 401);
        }
    }
    async Task<TrackPage> Page(string relative, CancellationToken ct)
    {
        byte[] bytes = await Call(HttpMethod.Get, relative, null, ct);
        var page = JsonSerializer.Deserialize(bytes, CatalogJsonContext.Default.TrackPage) ?? new TrackPage([], null);
        return page with { Tracks = page.Tracks ?? [] };
    }
    async Task DeleteRemote(string id, string key)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await Raw(HttpMethod.Delete, "auth/session/" + E(id), key, null, timeout.Token);
        }
        catch (Exception e) when (e is CatalogException or HttpRequestException or OperationCanceledException) { }
    }

    // ---------- session lifecycle ----------

    /// <summary>Restores the saved session (if any), validates it with the server and loads the like/follow caches.</summary>
    public async Task Restore(CancellationToken ct)
    {
        var saved = LoadSaved();
        if (saved == null || saved.Id.Length == 0 || saved.Secret.Length == 0) return;
        if (!string.Equals(saved.Server, server, StringComparison.OrdinalIgnoreCase)) return; // session belongs to another server
        lock (sync)
        {
            if (session != null) return; // a sign-in already happened
            session = saved.Id; secret = saved.Secret; userId = saved.UserId; userName = saved.Name; avatar = saved.Avatar;
            generation++;
        }
        RaiseChanged();
        // Validate; on network errors keep the cached identity and retry a few times.
        int[] delays = [0, 5, 30, 120];
        foreach (int delay in delays)
        {
            if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay), ct);
            if (!SignedIn) return;
            try
            {
                await RefreshProfile(ct);
                await LoadCaches(ct);
                return;
            }
            catch (CatalogException e) when (e.Status == 401) { return; } // Call() already signed out locally
            catch (CatalogException e) when (e.Status is 400 or 403 or 404) { return; }
            catch (Exception e) when (e is CatalogException or HttpRequestException or JsonException || (e is OperationCanceledException && !ct.IsCancellationRequested)) { }
        }
    }
    /// <summary>Reloads username and avatar from SoundCloud (also validates the session).</summary>
    public async Task RefreshProfile(CancellationToken ct)
    {
        int gen;
        lock (sync) gen = generation;
        byte[] bytes = await Call(HttpMethod.Get, "/me", null, ct);
        using var me = JsonDocument.Parse(bytes);
        string? id = Text(me.RootElement, "userId"), name = Text(me.RootElement, "name"), picture = Text(me.RootElement, "avatar");
        lock (sync)
        {
            if (gen != generation || session == null) return;
            if (!string.IsNullOrEmpty(id)) userId = id;
            userName = name ?? userName; avatar = picture;
        }
        Save();
        RaiseChanged();
    }
    public async Task SignIn(IProgress<string> progress, CancellationToken ct)
    {
        if (!await signInGate.WaitAsync(0, ct)) throw new CatalogException("SoundCloud sign-in is already in progress. Finish it in your browser.");
        string? pendingId = null, pendingSecret = null;
        bool adopted = false;
        RaiseChanged();
        try
        {
            progress.Report("Opening secure SoundCloud sign-in…");
            using (var start = JsonDocument.Parse(await Raw(HttpMethod.Post, "auth/start?persist=true", null, null, ct)))
            {
                pendingId = Text(start.RootElement, "id") ?? throw new CatalogException("Invalid sign-in session.");
                pendingSecret = Text(start.RootElement, "secret") ?? throw new CatalogException("Invalid sign-in session.");
                string url = Text(start.RootElement, "url") ?? "";
                if (!Uri.TryCreate(url, UriKind.Absolute, out var authorize) || authorize.Scheme != "https" || authorize.Host != "secure.soundcloud.com" || authorize.AbsolutePath != "/authorize")
                    throw new CatalogException("Invalid SoundCloud sign-in URL.");
                try { Process.Start(new ProcessStartInfo(authorize.AbsoluteUri) { UseShellExecute = true }); }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { throw new CatalogException("Could not open the browser for SoundCloud sign-in."); }
            }
            progress.Report("Finish signing in on the SoundCloud page in your browser. Waiting for permission…");
            string? user = null, name = null, picture = null;
            var deadline = DateTimeOffset.UtcNow.AddMinutes(10);
            while (user == null && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(4000, ct);
                byte[] bytes;
                try { bytes = await Raw(HttpMethod.Get, "auth/session/" + E(pendingId), pendingSecret, null, ct); }
                catch (CatalogException e) when (e.Status is 429 or 502 or 503 or 504) { continue; }
                catch (HttpRequestException) { continue; }
                using var status = JsonDocument.Parse(bytes);
                string? state = Text(status.RootElement, "status");
                if (state == "error") throw new CatalogException(Text(status.RootElement, "message") ?? "SoundCloud sign-in failed.");
                if (state == "ready")
                {
                    user = Text(status.RootElement, "userId");
                    name = Text(status.RootElement, "name");
                    picture = Text(status.RootElement, "avatar");
                }
            }
            if (string.IsNullOrEmpty(user)) throw new CatalogException("Sign-in timed out. Please try again.");
            string? oldId, oldSecret;
            lock (sync)
            {
                oldId = session; oldSecret = secret;
                session = pendingId; secret = pendingSecret; userId = user; userName = name ?? "SoundCloud"; avatar = picture;
                liked = []; following = []; likeEdits.Clear(); followEdits.Clear();
                generation++;
            }
            adopted = true;
            Save();
            RaiseChanged();
            if (oldId != null && oldSecret != null && oldId != pendingId) _ = DeleteRemote(oldId, oldSecret);
            progress.Report("Signed in to SoundCloud as " + (name ?? "SoundCloud") + ".");
            _ = Task.Run(async () =>
            {
                try { await RefreshProfile(CancellationToken.None); } catch (Exception e) when (e is CatalogException or HttpRequestException or JsonException or OperationCanceledException) { }
                try { await LoadCaches(CancellationToken.None); } catch (Exception e) when (e is CatalogException or HttpRequestException or JsonException or OperationCanceledException) { }
            });
        }
        finally
        {
            if (!adopted && pendingId != null && pendingSecret != null) await DeleteRemote(pendingId, pendingSecret);
            signInGate.Release();
            RaiseChanged();
        }
    }
    public async Task SignOut(CancellationToken ct)
    {
        string? id, key;
        lock (sync)
        {
            id = session; key = secret;
            session = secret = userId = userName = avatar = null;
            liked = []; following = []; likeEdits.Clear(); followEdits.Clear();
            generation++;
        }
        DeleteSaved();
        RaiseChanged();
        if (id == null || key == null) return;
        try { await Raw(HttpMethod.Delete, "auth/session/" + E(id), key, null, ct); }
        catch (Exception e) when (e is CatalogException or HttpRequestException) { } // the local sign-out already happened
    }

    // ---------- caches ----------

    /// <summary>Loads all liked track ids and followed user ids (bounded) and replaces the local caches.</summary>
    public async Task LoadCaches(CancellationToken ct)
    {
        int gen;
        lock (sync) { gen = generation; likeEdits.Clear(); followEdits.Clear(); }
        var likes = new HashSet<string>();
        string? next = null;
        for (int pages = 0; pages < MaxCachePages; pages++)
        {
            var page = await Page("/likes?limit=200&next=" + E(next ?? ""), ct);
            foreach (var track in page.Tracks) likes.Add(Key(track.Id));
            next = page.Next;
            if (next == null) break;
            await Task.Delay(1500, ct); // stay well inside the server's per-client rate limit
        }
        lock (sync)
        {
            if (gen != generation) return;
            foreach (var (id, value) in likeEdits) { if (value) likes.Add(id); else likes.Remove(id); }
            liked = likes;
        }
        RaiseChanged();
        await Task.Delay(1500, ct);
        await Followings(ct); // replaces the following cache and raises Changed
    }

    // ---------- ISoundCloudAccount ----------

    public Task<TrackPage> Feed(string? next, CancellationToken ct) => Page("/feed?next=" + E(next ?? ""), ct);

    public async Task<TrackPage> Likes(string? next, CancellationToken ct)
    {
        int gen;
        lock (sync) gen = generation;
        var page = await Page("/likes?limit=50&next=" + E(next ?? ""), ct);
        bool added = false;
        lock (sync)
            if (gen == generation)
                foreach (var track in page.Tracks)
                {
                    string key = Key(track.Id);
                    if (!likeEdits.TryGetValue(key, out bool edit) || edit) added |= liked.Add(key);
                }
        if (added) RaiseChanged();
        return page;
    }

    public bool IsLiked(string trackId)
    {
        if (string.IsNullOrEmpty(trackId)) return false;
        lock (sync) return liked.Contains(Key(trackId));
    }

    public async Task SetLike(string trackId, bool like, CancellationToken ct)
    {
        string key = Key(trackId);
        if (key.Length == 0) throw new CatalogException("Invalid track.");
        int gen; bool before;
        lock (sync)
        {
            if (session == null || userId == null) throw new CatalogException("Sign in to SoundCloud to like tracks.", 401);
            gen = generation;
            before = liked.Contains(key);
            if (like) liked.Add(key); else liked.Remove(key);
            likeEdits[key] = like;
        }
        RaiseChanged();
        try { await Call(like ? HttpMethod.Post : HttpMethod.Delete, "/likes/" + E(key), null, ct); }
        catch
        {
            bool reverted = false;
            lock (sync)
                if (gen == generation)
                {
                    if (before) liked.Add(key); else liked.Remove(key);
                    likeEdits[key] = before;
                    reverted = true;
                }
            if (reverted) RaiseChanged();
            throw;
        }
    }

    public async Task<List<ArtistInfo>> Followings(CancellationToken ct)
    {
        int gen;
        lock (sync) gen = generation;
        var result = new List<ArtistInfo>();
        var ids = new HashSet<string>();
        string? next = null;
        for (int pages = 0; pages < MaxCachePages; pages++)
        {
            if (pages > 0) await Task.Delay(1000, ct);
            using var page = JsonDocument.Parse(await Call(HttpMethod.Get, "/followings?next=" + E(next ?? ""), null, ct));
            if (page.RootElement.TryGetProperty("artists", out var artists) && artists.ValueKind == JsonValueKind.Array)
                foreach (var a in artists.EnumerateArray())
                {
                    string id = Text(a, "id") ?? (a.TryGetProperty("id", out var raw) && raw.ValueKind == JsonValueKind.Number ? raw.ToString() : "");
                    if (id.Length == 0 || !ids.Add(Key(id))) continue;
                    result.Add(new ArtistInfo(id, Text(a, "name") ?? "Artist", Text(a, "avatar"), Number(a, "followers"), Number(a, "trackCount")));
                }
            next = Text(page.RootElement, "next");
            if (string.IsNullOrEmpty(next)) break;
        }
        bool changed;
        lock (sync)
        {
            if (gen != generation) return result;
            foreach (var (id, value) in followEdits) { if (value) ids.Add(id); else ids.Remove(id); }
            changed = !ids.SetEquals(following);
            following = ids;
        }
        if (changed) RaiseChanged();
        return result;
    }

    public bool IsFollowing(string userId)
    {
        if (string.IsNullOrEmpty(userId)) return false;
        lock (sync) return following.Contains(Key(userId));
    }

    public async Task SetFollow(string userId, bool follow, CancellationToken ct)
    {
        string key = Key(userId);
        if (key.Length == 0) throw new CatalogException("Invalid artist.");
        int gen; bool before;
        lock (sync)
        {
            if (session == null || this.userId == null) throw new CatalogException("Sign in to SoundCloud to follow artists.", 401);
            if (Key(this.userId) == key) throw new CatalogException("You cannot follow yourself.");
            gen = generation;
            before = following.Contains(key);
            if (follow) following.Add(key); else following.Remove(key);
            followEdits[key] = follow;
        }
        RaiseChanged();
        try { await Call(follow ? HttpMethod.Put : HttpMethod.Delete, "/followings/" + E(key), null, ct); }
        catch
        {
            bool reverted = false;
            lock (sync)
                if (gen == generation)
                {
                    if (before) following.Add(key); else following.Remove(key);
                    followEdits[key] = before;
                    reverted = true;
                }
            if (reverted) RaiseChanged();
            throw;
        }
    }

    static string[] PlaylistTracks(IReadOnlyList<string> trackIds)
    {
        var ids = trackIds.Select(Key).Where(id => id.Length > 0).Distinct().ToArray();
        if (ids.Length > 500) throw new CatalogException("SoundCloud playlists can hold up to 500 tracks.");
        return ids;
    }

    public async Task<string> CreatePlaylist(string title, IReadOnlyList<string> trackIds, CancellationToken ct)
    {
        string name = title.Trim();
        if (name.Length > 100) name = name[..100];
        if (name.Length == 0) throw new CatalogException("Enter a playlist title.");
        string json = JsonSerializer.Serialize(new Dictionary<string, object> { ["title"] = name, ["sharing"] = "private", ["trackIds"] = PlaylistTracks(trackIds) });
        using var created = JsonDocument.Parse(await Call(HttpMethod.Post, "/playlists", json, ct));
        return Text(created.RootElement, "id") ?? throw new CatalogException("SoundCloud did not return the new playlist.");
    }

    public async Task UpdatePlaylist(string playlistId, IReadOnlyList<string> trackIds, CancellationToken ct)
    {
        string key = Key(playlistId);
        if (key.Length == 0) throw new CatalogException("Invalid playlist.");
        string json = JsonSerializer.Serialize(new Dictionary<string, object> { ["trackIds"] = PlaylistTracks(trackIds) });
        await Call(HttpMethod.Put, "/playlists/" + E(key), json, ct);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        http.Dispose();
    }
}
