using System.Windows;
using DIPlayer.Core;

namespace DIPlayer;

// Shared wiring for the SoundCloud features in docs/PLAN.md.
// Each feature lives in its own file and implements ONE of the partial Init methods below.
public partial class MainWindow
{
    ISoundCloudAccount? scAccount;                       // assigned by the account feature (InitScAccount)
    ISoundCloudAccount? ScAccount() => scAccount;
    ISoundCloudExtras? ScExtras() => catalog as ISoundCloudExtras;

    /// <summary>Raised on the UI thread when a SoundCloud track actually starts playing.</summary>
    event Action<Track>? ScTrackStarted;

    /// <summary>Full-page panels keyed by view name; SetView shows the matching one and hides the rest.</summary>
    readonly Dictionary<string, FrameworkElement> scPanels = [];
    readonly Stack<string> scBackStack = new();

    partial void InitScAccount();
    partial void InitScHistory();
    partial void InitScArtistPage();
    partial void InitScAlbumPage();
    partial void InitScFeed();
    partial void InitScFooter();
    partial void InitScComments();
    partial void InitScAudio();
    partial void InitScLikes();
    partial void InitScPlaylistSync();

    void InitializeSoundCloudFeatures()
    {
        InitScAccount(); InitScHistory(); InitScArtistPage(); InitScAlbumPage(); InitScFeed();
        InitScFooter(); InitScComments(); InitScAudio(); InitScLikes(); InitScPlaylistSync();
    }

    void SyncScPanels(string value)
    {
        foreach (var (name, panel) in scPanels)
            panel.Visibility = name == value ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Navigate to a SoundCloud page, remembering where we came from.</summary>
    void ScNavigate(string value)
    {
        if (view != value) scBackStack.Push(view);
        SetView(value);
    }
    void ScBack() => SetView(scBackStack.Count > 0 ? scBackStack.Pop() : "discover");
}
