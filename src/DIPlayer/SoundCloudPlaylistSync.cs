using System.Windows;
using System.Windows.Threading;
using DIPlayer.Core;

namespace DIPlayer;

// Pushes local playlists to the signed-in user's SoundCloud account.
// "Sync to SoundCloud" creates the SoundCloud playlist on first use (the link is kept in LibraryStore) and updates it afterwards;
// linked playlists are also pushed automatically a few seconds after their tracks change locally.
// Playlists imported from the account count as linked only when the signed-in user owns them, so other people's lists are never modified.
public partial class MainWindow
{
    const int ScPlaylistTrackLimit = 500;                  // SoundCloud's per-playlist track limit
    const string ScAccountSourcePrefix = "soundcloud-account:";
    readonly DispatcherTimer scSyncTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    readonly HashSet<string> scSyncPending = [];
    readonly SemaphoreSlim scSyncGate = new(1, 1);
    readonly Dictionary<string, bool> scPlaylistOwned = []; // "user|playlist" -> owned by that user (definitive answers only)

    partial void InitScPlaylistSync()
    {
        scSyncTimer.Tick += ScSyncTimerTick;
        store.PlaylistChanged += id => Dispatcher.BeginInvoke(() => QueueScPlaylistSync(id));
    }

    async void SyncPlaylistToSoundCloud(object s, RoutedEventArgs e)
    {
        if (playlistId is not { } id) { SetStatus("Choose a playlist."); return; }
        if (ScSyncAccount() is not { } signedIn) { SetStatus("Sign in to SoundCloud to sync playlists"); return; }
        scSyncPending.Remove(id);
        SyncPlaylistButton.IsEnabled = false;
        try { await ScSyncPlaylist(id, signedIn.Account, signedIn.User, manual: true); }
        finally { SyncPlaylistButton.IsEnabled = true; }
    }

    void QueueScPlaylistSync(string localId)
    {
        if (quitting) return;
        // Only playlists that may be linked are worth a round trip; staging imports and plain local lists are skipped here.
        if (store.SoundCloudLink(localId) == null && ScImportedPlaylist(store.PlaylistSource(localId)) == null) return;
        scSyncPending.Add(localId);
        scSyncTimer.Stop();
        scSyncTimer.Start();
    }

    async void ScSyncTimerTick(object? s, EventArgs e)
    {
        scSyncTimer.Stop();
        if (scSyncPending.Count == 0) return;
        if (quitting || ScSyncAccount() is not { } signedIn) { scSyncPending.Clear(); return; }
        var ids = scSyncPending.ToArray();
        scSyncPending.Clear();
        foreach (string id in ids)
            await ScSyncPlaylist(id, signedIn.Account, signedIn.User, manual: false);
    }

    (ISoundCloudAccount Account, string User)? ScSyncAccount() =>
        ScAccount() is { SignedIn: true, UserId: { Length: > 0 } user } account ? (account, user) : null;

    async Task ScSyncPlaylist(string localId, ISoundCloudAccount account, string user, bool manual)
    {
        await scSyncGate.WaitAsync();
        string name = "playlist";
        try
        {
            var header = store.Playlists().FirstOrDefault(p => p.Id == localId);
            if (header == null) return;
            name = header.Name;
            string? source = store.PlaylistSource(localId);
            if (source != null && source.StartsWith(ScAccountSourcePrefix, StringComparison.Ordinal) && source.EndsWith(":likes", StringComparison.Ordinal))
            {
                if (manual) SetStatus("Likes are kept in sync with the like button and can't be uploaded as a playlist.");
                return;
            }
            if (!header.Complete)
            {
                // Pushing a partial import would delete the missing tracks on SoundCloud.
                if (manual) SetStatus("Finish importing “" + name + "” before syncing it to SoundCloud.");
                return;
            }
            string? remote = await ScSyncTarget(localId, source, user, quiet: !manual);
            if (remote == null && !manual) return;

            var all = store.TrackIds(localId);
            var ids = all.Select(id => ScNumericId(id, "tracks")).OfType<string>().Distinct().ToList();
            int skipped = all.Count(id => ScNumericId(id, "tracks") == null);
            if (ids.Count > ScPlaylistTrackLimit)
                throw new CatalogException($"SoundCloud playlists hold up to {ScPlaylistTrackLimit} tracks; “{name}” has {ids.Count}.");

            if (remote != null)
            {
                if (manual) SetStatus("Syncing “" + name + "” to SoundCloud…");
                try { await account.UpdatePlaylist(remote, ids, CancellationToken.None); }
                catch (CatalogException error) when (error.Status == 404)
                {
                    if (!manual) { SetStatus("“" + name + "” was not found on SoundCloud. Use Sync to SoundCloud to create it again."); return; }
                    remote = null; // removed on SoundCloud: create it again below
                }
            }
            if (remote == null)
            {
                if (ids.Count == 0) { SetStatus("“" + name + "” has no SoundCloud tracks to sync."); return; }
                SetStatus("Creating “" + name + "” on SoundCloud…");
                remote = await account.CreatePlaylist(name, ids, CancellationToken.None);
                if (string.IsNullOrWhiteSpace(remote)) throw new CatalogException("SoundCloud did not return the new playlist.");
                store.SetSoundCloudLink(localId, remote, user);
            }
            SetStatus("Synced to SoundCloud: “" + name + "” · " + ids.Count + (ids.Count == 1 ? " track" : " tracks")
                + (skipped > 0 ? $" ({skipped} non-SoundCloud skipped)" : ""));
        }
        catch (OperationCanceledException error) when (error.InnerException is TimeoutException) { SetStatus("SoundCloud sync of “" + name + "” timed out. Try again."); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            SetStatus("SoundCloud sync of “" + name + "” failed: " + error switch
            {
                CatalogException => error.Message,
                HttpRequestException => "no connection. Check your network.",
                _ => "please try again."
            });
        }
        finally { scSyncGate.Release(); }
    }

    /// <summary>
    /// The SoundCloud playlist a local playlist pushes to, or null when it is not linked to a playlist of <paramref name="user"/>.
    /// Explicit links come from an earlier sync; account imports are linked once SoundCloud confirms the user owns them.
    /// </summary>
    async Task<string?> ScSyncTarget(string localId, string? source, string user, bool quiet)
    {
        if (store.SoundCloudLink(localId) is { } link)
            return ScSameUser(link.Owner, user) ? link.Remote : null;
        if (ScImportedPlaylist(source) is not { } imported || !ScSameUser(imported.User, user)) return null;
        string key = (ScNumericId(user, "users") ?? user) + "|" + imported.Remote;
        if (!scPlaylistOwned.TryGetValue(key, out bool owned))
        {
            // Account imports include liked playlists of other people: check the owner before ever writing.
            try
            {
                var extras = ScExtras() ?? throw new CatalogException("could not check who owns this SoundCloud playlist.");
                var details = await extras.Playlist(imported.Remote, CancellationToken.None);
                owned = ScSameUser(details.ArtistId, user);
                scPlaylistOwned[key] = owned;
            }
            catch (Exception error) when (quiet && error is CatalogException or HttpRequestException or OperationCanceledException) { return null; }
            catch (CatalogException error) when (error.Status is 403 or 404)
            {
                throw new CatalogException("could not confirm that this SoundCloud playlist is yours (it may be private or removed), so it was not changed.");
            }
        }
        if (!owned) return null;
        store.SetSoundCloudLink(localId, imported.Remote, user);
        return imported.Remote;
    }

    /// <summary>Parses "soundcloud-account:{user}:playlist:{id}" sources written by AccountLibraryImporter.</summary>
    static (string User, string Remote)? ScImportedPlaylist(string? source)
    {
        const string marker = ":playlist:";
        if (source == null || !source.StartsWith(ScAccountSourcePrefix, StringComparison.Ordinal)) return null;
        int at = source.IndexOf(marker, ScAccountSourcePrefix.Length, StringComparison.Ordinal);
        if (at <= ScAccountSourcePrefix.Length) return null;
        string remote = source[(at + marker.Length)..];
        if (remote.Length == 0) return null;
        return (source[ScAccountSourcePrefix.Length..at], ScNumericId(remote, "playlists") ?? remote);
    }

    /// <summary>Numeric SoundCloud id from "123" or "soundcloud:{kind}:123"; null for anything else (e.g. YouTube ids).</summary>
    static string? ScNumericId(string? id, string kind)
    {
        if (id == null) return null;
        string prefix = "soundcloud:" + kind + ":";
        string tail = id.StartsWith(prefix, StringComparison.Ordinal) ? id[prefix.Length..] : id;
        return tail.Length is > 0 and <= 20 && tail.All(char.IsAsciiDigit) ? tail : null;
    }

    static bool ScSameUser(string? a, string? b) =>
        !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) && (ScNumericId(a, "users") ?? a) == (ScNumericId(b, "users") ?? b);
}
