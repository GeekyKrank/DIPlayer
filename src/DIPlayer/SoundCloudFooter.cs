using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DIPlayer.Core;

namespace DIPlayer;

// SoundCloud footer player: progress surface, like / share buttons and track statistics.
public partial class MainWindow
{
    const string ScFooterTitleTip = "Open track and lyrics";
    readonly Dictionary<string, TrackStats> scFooterStatsCache = [];
    readonly DispatcherTimer scFooterStatusTimer = new() { Interval = TimeSpan.FromSeconds(2.5) };
    readonly ScaleTransform scLikeScale = new(1, 1);
    ISoundCloudAccount? scFooterAccount;
    CancellationTokenSource? scFooterStatsCancel;
    string? scFooterTrackId, scFooterStatusMessage, scLikePendingId;
    bool scLikePendingValue;

    partial void InitScFooter()
    {
        ScLikeButton.RenderTransform = scLikeScale;
        ScShareButton.ContextMenu = BuildScShareMenu();
        scFooterStatusTimer.Tick += (_, _) =>
        {
            scFooterStatusTimer.Stop();
            if (scFooterStatusMessage != null && latestStatus == scFooterStatusMessage) SetStatus("");
            scFooterStatusMessage = null;
        };
        ScTrackStarted += track =>
        {
            scFooterTrackId = track.Id;
            ResetScFooterStats();
            SyncScFooter();
            _ = LoadScFooterStats(track);
        };
        timer.Tick += (_, _) => SyncScFooter();
        // RefreshCurrent rewrites the title as soon as a new track is chosen; follow it without waiting for the timer.
        System.ComponentModel.DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock))?.AddValueChanged(NowTitle, (_, _) => SyncScFooter());
        HookScFooterAccount();
        SyncScFooter();
    }

    /// <summary>Keeps the footer additions in step with the current track and playback state.</summary>
    void SyncScFooter()
    {
        var track = current;
        if (track?.Id != scFooterTrackId)
        {
            scFooterTrackId = track?.Id;
            ResetScFooterStats();
        }
        bool soundCloud = !browserMode && track != null;
        NativeProgressFill.Visibility = soundCloud && player.Duration > 0 ? Visibility.Visible : Visibility.Collapsed;
        ScFooterActions.Visibility = soundCloud ? Visibility.Visible : Visibility.Collapsed;
        if (!soundCloud) ScFooterStats.Visibility = Visibility.Collapsed;
        ScShareButton.IsEnabled = track != null && ScPermalink(track) != null;
        RefreshScFooterLike();
    }

    // ---------- Like ----------

    void HookScFooterAccount()
    {
        var account = ScAccount();
        if (ReferenceEquals(account, scFooterAccount)) return;
        if (scFooterAccount != null) scFooterAccount.Changed -= ScFooterAccountChanged;
        scFooterAccount = account;
        if (account != null) account.Changed += ScFooterAccountChanged;
    }

    void ScFooterAccountChanged()
    {
        if (Dispatcher.CheckAccess()) RefreshScFooterLike();
        else Dispatcher.BeginInvoke(RefreshScFooterLike);
    }

    void RefreshScFooterLike()
    {
        HookScFooterAccount();
        var track = current;
        var account = ScAccount();
        bool signedIn = account is { SignedIn: true };
        bool liked = false;
        if (track != null && signedIn)
        {
            if (scLikePendingId == track.Id) liked = scLikePendingValue;
            else try { liked = account!.IsLiked(track.Id); } catch (Exception) { liked = false; }
        }
        ScLikeButton.Foreground = liked ? Brushes.White : Brushes.Gray;
        string tip = !signedIn ? "Like (sign in to SoundCloud)" : liked ? "Remove from Likes" : "Like";
        ScLikeButton.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetName(ScLikeButton, liked ? "Unlike" : "Like");
    }

    async void ToggleScFooterLike(object sender, RoutedEventArgs e)
    {
        var track = current;
        if (track == null || browserMode) return;
        HookScFooterAccount();
        var account = ScAccount();
        if (account is not { SignedIn: true })
        {
            SetStatus("Sign in to SoundCloud to like tracks");
            return;
        }
        if (scLikePendingId != null) return; // a like request is already in flight
        bool liked;
        try { liked = account.IsLiked(track.Id); } catch (Exception) { liked = false; }
        bool target = !liked;
        scLikePendingId = track.Id; scLikePendingValue = target;
        RefreshScFooterLike();
        PopScLike();
        try
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await account.SetLike(track.Id, target, cancel.Token);
            ShowScFooterStatus(target ? "Added to your Likes" : "Removed from your Likes");
        }
        catch (Exception error)
        {
            SetStatus(error is CatalogException ? error.Message : target ? "Could not like this track. Please try again." : "Could not remove this like. Please try again.");
        }
        finally
        {
            scLikePendingId = null;
            RefreshScFooterLike();
        }
    }

    void PopScLike()
    {
        if (!settings.MotionEnabled) return;
        var pop = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(340) };
        pop.KeyFrames.Add(new EasingDoubleKeyFrame(1.38, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120)), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
        pop.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(340)), new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = .5 }));
        scLikeScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
        scLikeScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
    }

    // ---------- Share ----------

    static Uri? ScPermalink(Track track) =>
        Uri.TryCreate(track.Permalink, UriKind.Absolute, out var uri) && uri.Scheme == "https"
        && (uri.Host == "soundcloud.com" || uri.Host.EndsWith(".soundcloud.com", StringComparison.OrdinalIgnoreCase)) ? uri : null;

    ContextMenu BuildScShareMenu()
    {
        var menu = new ContextMenu { Style = (Style)FindResource("TrackContextMenu"), FontFamily = FontFamily, FontWeight = FontWeight, FontSize = FontSize };
        void Add(string header, Action action)
        {
            var item = new MenuItem { Header = header, Style = (Style)FindResource("TrackContextMenuItem") };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add("Copy link", () => CopyScLink(false));
        Add("Copy link at current time", () => CopyScLink(true));
        Add("Open on SoundCloud", () =>
        {
            if (current is { } track && ScPermalink(track) is { } uri)
                try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
                catch (Exception) { SetStatus("Could not open the browser."); }
        });
        return menu;
    }

    void ScFooterShareClick(object sender, RoutedEventArgs e) => CopyScLink(false);

    void CopyScLink(bool atCurrentTime)
    {
        if (current is not { } track || ScPermalink(track) is not { } uri)
        {
            SetStatus("This track has no SoundCloud link.");
            return;
        }
        string link = uri.GetLeftPart(UriPartial.Query);
        if (atCurrentTime) link += "#t=" + Format(Math.Floor(player.Position));
        try
        {
            Clipboard.SetText(link);
            ShowScFooterStatus(atCurrentTime ? "Link copied at " + Format(Math.Floor(player.Position)) : "Link copied");
        }
        catch (Exception) { SetStatus("Could not access the clipboard. Please try again."); }
    }

    void ShowScFooterStatus(string message)
    {
        SetStatus(message);
        scFooterStatusMessage = latestStatus;
        scFooterStatusTimer.Stop();
        scFooterStatusTimer.Start();
    }

    // ---------- Statistics ----------

    void ResetScFooterStats()
    {
        scFooterStatsCancel?.Cancel();
        scFooterStatsCancel = null;
        ScFooterStats.Visibility = Visibility.Collapsed;
        ScFooterStats.Text = "";
        ScFooterStats.ToolTip = null;
        NowTitle.ToolTip = ScFooterTitleTip;
    }

    async Task LoadScFooterStats(Track track)
    {
        if (browserMode) return;
        if (!scFooterStatsCache.TryGetValue(track.Id, out var stats))
        {
            var extras = ScExtras();
            if (extras == null) return;
            var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            scFooterStatsCancel = cancel;
            try { stats = await extras.Stats(track.Id, cancel.Token); }
            catch (Exception) { return; }
            finally { if (ReferenceEquals(scFooterStatsCancel, cancel)) scFooterStatsCancel = null; cancel.Dispose(); }
            if (stats == null) return;
            if (scFooterStatsCache.Count >= 64) scFooterStatsCache.Clear();
            scFooterStatsCache[track.Id] = stats;
        }
        if (current?.Id != track.Id || browserMode) return;
        ShowScFooterStats(stats);
    }

    void ShowScFooterStats(TrackStats stats)
    {
        if (stats.Plays <= 0 && stats.Likes <= 0 && stats.Reposts <= 0)
        {
            ScFooterStats.Visibility = Visibility.Collapsed;
            return;
        }
        ScFooterStats.Text = "  ·  ▶ " + CompactCount(stats.Plays) + "  ·  ♥ " + CompactCount(stats.Likes) + "  ·  ↻ " + CompactCount(stats.Reposts);
        var culture = CultureInfo.CurrentCulture;
        string detail = stats.Plays.ToString("N0", culture) + " plays  ·  " + stats.Likes.ToString("N0", culture) + " likes  ·  "
            + stats.Reposts.ToString("N0", culture) + " reposts  ·  " + stats.Comments.ToString("N0", culture) + " comments"
            + (string.IsNullOrWhiteSpace(stats.Genre) ? "" : "\nGenre: " + stats.Genre);
        ScFooterStats.ToolTip = detail;
        NowTitle.ToolTip = ScFooterTitleTip + "\n" + detail;
        ScFooterStats.Visibility = Visibility.Visible;
    }

    static string CompactCount(long value)
    {
        if (value < 1000) return Math.Max(0, value).ToString(CultureInfo.InvariantCulture);
        (double scaled, string suffix) = value switch
        {
            >= 1_000_000_000 => (value / 1e9, "B"),
            >= 1_000_000 => (value / 1e6, "M"),
            _ => (value / 1e3, "K"),
        };
        string number = scaled >= 100 ? Math.Floor(scaled).ToString("0", CultureInfo.InvariantCulture)
            : (Math.Floor(scaled * 10) / 10).ToString("0.#", CultureInfo.InvariantCulture);
        return number + suffix;
    }
}
