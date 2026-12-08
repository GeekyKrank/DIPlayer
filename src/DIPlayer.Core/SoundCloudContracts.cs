namespace DIPlayer.Core;

// Shared contracts for the SoundCloud features in docs/PLAN.md. Implementations live in
// SoundCloudCatalog / RemoteCatalog (public catalog) and DIPlayer/Account/SoundCloudAccount.cs (signed-in user).

public sealed record TrackStats(string TrackId, long Plays, long Likes, long Reposts, long Comments, string? Genre, string? CreatedAt, string? WaveformUrl);
public sealed record TrackComment(string Id, string Body, long TimestampMs, string User, string? Avatar);
public sealed record ArtistProfile(string Id, string Name, string? Avatar, string? Banner, string? Description, string? City, int Followers, int Followings, int TrackCount, int PlaylistCount, string Permalink);
public sealed record PlaylistDetails(PlaylistInfo Info, string Artist, string? ArtistId, string? Description, string? Genre, string? ReleaseDate, bool IsAlbum, long DurationMs, string Permalink);

/// <summary>Extra public catalog data: artist pages, albums, comments, statistics.</summary>
public interface ISoundCloudExtras
{
    Task<ArtistProfile> Artist(string userId, CancellationToken ct);
    Task<List<PlaylistDetails>> ArtistPlaylists(string userId, CancellationToken ct); // albums + playlists
    Task<PlaylistDetails> Playlist(string playlistId, CancellationToken ct);
    Task<List<TrackComment>> Comments(string trackId, CancellationToken ct);            // timed comments
    Task<TrackStats> Stats(string trackId, CancellationToken ct);
}

/// <summary>Signed-in SoundCloud user. Sign-in persists across restarts (encrypted on disk).</summary>
public interface ISoundCloudAccount
{
    bool SignedIn { get; }
    string? UserId { get; }
    string? UserName { get; }
    string? Avatar { get; }
    event Action? Changed;
    Task SignIn(IProgress<string> progress, CancellationToken ct);
    Task SignOut(CancellationToken ct);
    Task<TrackPage> Feed(string? next, CancellationToken ct);           // tracks from followed artists
    Task<TrackPage> Likes(string? next, CancellationToken ct);
    bool IsLiked(string trackId);                                       // from a local cache, refreshed on sign-in
    Task SetLike(string trackId, bool liked, CancellationToken ct);
    Task<List<ArtistInfo>> Followings(CancellationToken ct);
    bool IsFollowing(string userId);
    Task SetFollow(string userId, bool follow, CancellationToken ct);
    Task<string> CreatePlaylist(string title, IReadOnlyList<string> trackIds, CancellationToken ct); // returns SoundCloud playlist id
    Task UpdatePlaylist(string playlistId, IReadOnlyList<string> trackIds, CancellationToken ct);
}
