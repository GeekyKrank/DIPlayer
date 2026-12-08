using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DIPlayer.Core;

namespace DIPlayer;

// SoundCloud "Stream" (tracks from followed artists) and "Likes" pages for the signed-in account.
// Both are infinite lists of track rows backed by ISoundCloudAccount.Feed / Likes.
public partial class MainWindow
{
    sealed class ScTrackList(string name, string queueTitle, Func<ISoundCloudAccount, string?, CancellationToken, Task<TrackPage>> fetch,
        StackPanel rows, TextBlock status, TextBlock footer, ScrollViewer scroll, FrameworkElement actions)
    {
        public string Name { get; } = name;                 // view name: "feed" or "likes"
        public string QueueTitle { get; } = queueTitle;
        public Func<ISoundCloudAccount, string?, CancellationToken, Task<TrackPage>> Fetch { get; } = fetch;
        public StackPanel Rows { get; } = rows;
        public TextBlock Status { get; } = status;
        public TextBlock Footer { get; } = footer;
        public ScrollViewer Scroll { get; } = scroll;
        public FrameworkElement Actions { get; } = actions;
        public List<Track> Tracks { get; } = [];             // Rows.Children[i] is the row of Tracks[i] whenever Tracks is not empty
        public List<(string Id, Button Heart)> Hearts { get; } = [];
        public string? Next;
        public string? LoadedFor;                            // account user id the list was loaded for; null = signed out
        public bool Loading, Loaded, Ended, Failed, Stale;
        public DateTimeOffset LoadedAt;
        public int Generation;
        public CancellationTokenSource? Cancel;
        public bool IsFeed => Name == "feed";
    }

    ScTrackList? scFeedList, scLikesList;
    ISoundCloudAccount? scFeedLikesAccount;

    static readonly SolidColorBrush ScRowMuted = ScFrozenBrush(0xAA, 0xAA, 0xAA);
    static readonly SolidColorBrush ScRowCover = ScFrozenBrush(0x25, 0x25, 0x25);
    static readonly SolidColorBrush ScLikedBrush = ScFrozenBrush(0xFF, 0x55, 0x00);
    static readonly SolidColorBrush ScUnlikedBrush = ScFrozenBrush(0x6A, 0x6A, 0x6A);

    static SolidColorBrush ScFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    partial void InitScFeed()
    {
        scFeedList = new ScTrackList("feed", "Stream", (account, cursor, ct) => account.Feed(cursor, ct), ScFeedRows, ScFeedStatus, ScFeedFooter, ScFeedScroll, ScFeedActions);
        scPanels["feed"] = ScFeedPanel;
        AttachScTrackList(scFeedList);
        HookScFeedLikesAccount();
    }

    partial void InitScLikes()
    {
        scLikesList = new ScTrackList("likes", "Likes", (account, cursor, ct) => account.Likes(cursor, ct), ScLikesRows, ScLikesStatus, ScLikesFooter, ScLikesScroll, ScLikesActions);
        scPanels["likes"] = ScLikesPanel;
        AttachScTrackList(scLikesList);
        HookScFeedLikesAccount();
    }

    IEnumerable<ScTrackList> ScTrackLists()
    {
        if (scFeedList != null) yield return scFeedList;
        if (scLikesList != null) yield return scLikesList;
    }

    void AttachScTrackList(ScTrackList list)
    {
        list.Scroll.ScrollChanged += (_, _) => CheckScTrackListScroll(list);
        list.Actions.Visibility = Visibility.Collapsed;
    }

    /// <summary>The account may be created after our Init runs, so hook lazily and idempotently.</summary>
    void HookScFeedLikesAccount()
    {
        var account = ScAccount();
        if (account == null || ReferenceEquals(account, scFeedLikesAccount)) return;
        if (scFeedLikesAccount != null) scFeedLikesAccount.Changed -= OnScFeedLikesAccountChanged;
        scFeedLikesAccount = account;
        account.Changed += OnScFeedLikesAccountChanged;
    }

    void OnScFeedLikesAccountChanged() => Dispatcher.BeginInvoke(new Action(ScFeedLikesAccountChanged));

    string? ScFeedLikesKey() => ScAccount() is { SignedIn: true } account ? account.UserId ?? "" : null;

    void ScFeedLikesAccountChanged()
    {
        string? key = ScFeedLikesKey();
        foreach (var list in ScTrackLists())
        {
            if (key == list.LoadedFor)
            {
                // Same user: likes may have changed elsewhere. Do not yank the visible list; reload on next open.
                if (key != null && !list.IsFeed && list.Loaded && !list.Loading) list.Stale = true;
                SyncScHearts(list);
                continue;
            }
            if (view == list.Name) _ = Guard(() => ReloadScTrackList(list));
            else ResetScTrackList(list);
        }
    }

    void ScFeedClick(object sender, RoutedEventArgs e) => OpenScTrackList(scFeedList);
    void ScLikesClick(object sender, RoutedEventArgs e) => OpenScTrackList(scLikesList);
    async void ScFeedRefreshClick(object sender, RoutedEventArgs e) { if (scFeedList != null) await Guard(() => ReloadScTrackList(scFeedList)); }
    async void ScLikesRefreshClick(object sender, RoutedEventArgs e) { if (scLikesList != null) await Guard(() => ReloadScTrackList(scLikesList)); }
    async void ScLikesPlayAllClick(object sender, RoutedEventArgs e) => await Guard(() => PlayScLikes(false));
    async void ScLikesShuffleClick(object sender, RoutedEventArgs e) => await Guard(() => PlayScLikes(true));

    void OpenScTrackList(ScTrackList? list)
    {
        if (browserMode || list == null) return;
        HookScFeedLikesAccount();
        ScNavigate(list.Name);
        string? key = ScFeedLikesKey();
        if (key == null)
        {
            ResetScTrackList(list);
            ShowScSignIn(list);
            return;
        }
        bool reload = list.LoadedFor != key || list.Stale || list.Failed && list.Tracks.Count == 0 || !list.Loaded && !list.Loading
            || list.IsFeed && list.Loaded && DateTimeOffset.UtcNow - list.LoadedAt > TimeSpan.FromMinutes(15);
        if (reload) _ = Guard(() => ReloadScTrackList(list));
        else
        {
            SyncScHearts(list);
            CheckScTrackListScroll(list);
        }
    }

    void ResetScTrackList(ScTrackList list)
    {
        list.Cancel?.Cancel();
        list.Cancel = null;
        list.Generation++;
        list.Tracks.Clear();
        list.Hearts.Clear();
        list.Rows.Children.Clear();
        list.Next = null;
        list.LoadedFor = null;
        list.Loading = list.Loaded = list.Ended = list.Failed = list.Stale = false;
        list.Footer.Text = "";
        list.Actions.Visibility = Visibility.Collapsed;
    }

    async Task ReloadScTrackList(ScTrackList list)
    {
        ResetScTrackList(list);
        string? key = ScFeedLikesKey();
        if (key == null) { ShowScSignIn(list); return; }
        list.LoadedFor = key;
        list.Cancel = new CancellationTokenSource();
        list.Actions.Visibility = Visibility.Visible;
        list.Scroll.ScrollToTop();
        await LoadScTrackListPage(list);
    }

    async Task LoadScTrackListPage(ScTrackList list)
    {
        if (list.Loading || list.Ended || list.Cancel == null || ScAccount() is not { SignedIn: true } account) return;
        var ct = list.Cancel.Token;
        int generation = list.Generation;
        bool first = list.Tracks.Count == 0;
        list.Loading = true;
        list.Failed = false;
        if (first) list.Status.Text = "Loading…";
        else list.Footer.Text = "Loading more…";
        try
        {
            string? cursor = list.Next;
            var page = await list.Fetch(account, cursor, ct);
            if (generation != list.Generation) return;
            var known = list.Tracks.Select(t => t.Id).ToHashSet();
            var fresh = page.Tracks.Where(t => known.Add(t.Id)).ToList();
            if (list.Tracks.Count == 0 && fresh.Count > 0) list.Rows.Children.Clear();
            foreach (var track in fresh)
            {
                list.Tracks.Add(track);
                list.Rows.Children.Add(BuildScTrackRow(list, track));
            }
            list.Next = page.Next;
            list.Ended = string.IsNullOrEmpty(page.Next) || page.Next == cursor;
            if (!list.Loaded) list.LoadedAt = DateTimeOffset.UtcNow;
            list.Loaded = true;
            list.Footer.Text = "";
            if (list.Tracks.Count == 0 && list.Ended) ShowScEmpty(list);
            SyncScTrackListStatus(list);
        }
        catch (Exception e) when (e is not OperationCanceledException && generation == list.Generation)
        {
            list.Failed = true;
            string message = e switch
            {
                CatalogException => e.Message,
                HttpRequestException => "No connection. Check your network.",
                _ => list.IsFeed ? "Could not load your stream. Try Refresh." : "Could not load your likes. Try Refresh.",
            };
            if (list.Tracks.Count == 0) list.Status.Text = message;
            else list.Footer.Text = message;
        }
        finally
        {
            if (generation == list.Generation) list.Loading = false;
        }
        // Keep loading while the content does not fill the viewport yet.
        if (generation == list.Generation)
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => CheckScTrackListScroll(list)));
    }

    void CheckScTrackListScroll(ScTrackList list)
    {
        if (view != list.Name || !list.Loaded || list.Loading || list.Ended || list.Failed || list.Cancel == null) return;
        var scroll = list.Scroll;
        if (scroll.ViewportHeight <= 0) return;
        if (scroll.VerticalOffset + scroll.ViewportHeight >= scroll.ExtentHeight - 600)
            _ = Guard(() => LoadScTrackListPage(list));
    }

    void SyncScTrackListStatus(ScTrackList list)
    {
        if (list.IsFeed)
        {
            list.Status.Text = list.Tracks.Count == 0 ? "Nothing new from the artists you follow yet." : "New tracks from the artists you follow.";
            return;
        }
        int count = list.Tracks.Count;
        string more = list.Ended ? "" : "+";
        list.Status.Text = count == 0 ? "No liked tracks yet." : $"{count}{more} liked {(count == 1 && list.Ended ? "track" : "tracks")}";
    }

    void ShowScEmpty(ScTrackList list)
    {
        list.Rows.Children.Clear();
        list.Rows.Children.Add(new TextBlock
        {
            Text = list.IsFeed
                ? "Your stream is empty. Follow artists on SoundCloud and their new tracks will show up here."
                : "You have not liked any tracks yet. Use the heart on any track to save it here.",
            Foreground = ScRowMuted, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 420, Margin = new Thickness(0, 48, 0, 0),
        });
    }

    void ShowScSignIn(ScTrackList list)
    {
        list.Rows.Children.Clear();
        list.Footer.Text = "";
        list.Actions.Visibility = Visibility.Collapsed;
        list.Status.Text = list.IsFeed ? "New tracks from the artists you follow." : "Tracks you liked on SoundCloud.";
        var box = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 440, Margin = new Thickness(0, 56, 0, 0) };
        box.Children.Add(new TextBlock
        {
            Text = list.IsFeed ? UI.Symbols.List : UI.Symbols.Heart, FontFamily = UI.Symbols.Font, FontWeight = FontWeights.Normal,
            FontSize = 36, Foreground = ScRowMuted, HorizontalAlignment = HorizontalAlignment.Center,
        });
        box.Children.Add(new TextBlock
        {
            Text = $"Sign in to SoundCloud to see your {(list.IsFeed ? "stream" : "likes")}",
            FontSize = 20, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 16, 0, 8),
        });
        box.Children.Add(new TextBlock
        {
            Text = list.IsFeed ? "New uploads and reposts from the artists you follow will appear here." : "Every track you like on SoundCloud, ready to play.",
            Foreground = ScRowMuted, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
        });
        var progress = new TextBlock { Foreground = ScRowMuted, FontSize = 12, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 10, 0, 0) };
        var signIn = new Button { Content = "Sign in", Background = Brushes.WhiteSmoke, Foreground = Brushes.Black, Padding = new Thickness(20, 9, 20, 9), Margin = new Thickness(0, 18, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
        signIn.Click += async (_, _) => await ScFeedLikesSignIn(signIn, progress);
        box.Children.Add(signIn);
        box.Children.Add(progress);
        list.Rows.Children.Add(box);
    }

    async Task ScFeedLikesSignIn(Button button, TextBlock progress)
    {
        var account = ScAccount();
        if (account == null) { progress.Text = "SoundCloud sign-in is not available right now."; return; }
        HookScFeedLikesAccount();
        button.IsEnabled = false;
        progress.Text = "Opening SoundCloud sign-in…";
        try
        {
            await Guard(() => account.SignIn(new InlineProgress(message => Dispatcher.BeginInvoke(new Action(() => progress.Text = message))), CancellationToken.None));
        }
        finally { button.IsEnabled = true; }
        if (!account.SignedIn) { progress.Text = "Sign-in was not completed. Try again."; return; }
        ScFeedLikesAccountChanged(); // In case the account did not raise Changed; a no-op if it already did.
    }

    UIElement BuildScTrackRow(ScTrackList list, Track track)
    {
        bool playable = track.Access == "playable";
        var cover = new Grid { Width = 44, Height = 44, Background = ScRowCover, Margin = new Thickness(0, 0, 12, 0) };
        UI.RoundedClip.SetRadius(cover, 6);
        cover.Children.Add(new TextBlock { Text = UI.Symbols.Music, FontFamily = UI.Symbols.Font, FontWeight = FontWeights.Normal, FontSize = 16, Foreground = Brushes.Gray, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        cover.Children.Add(new UI.Artwork { DecodeWidth = 88, Stretch = Stretch.UniformToFill, Url = track.Artwork });

        var duration = new TextBlock { Text = track.Duration, Foreground = ScRowMuted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 4, 0) };
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = track.Title, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        string subtitle = playable || string.IsNullOrEmpty(track.Availability) ? track.Artist : $"{track.Artist}  ·  {track.Availability}";
        text.Children.Add(new TextBlock { Text = subtitle, Foreground = ScRowMuted, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) });

        var body = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(cover, Dock.Left);
        DockPanel.SetDock(duration, Dock.Right);
        body.Children.Add(cover);
        body.Children.Add(duration);
        body.Children.Add(text);

        var row = new Button
        {
            Content = body, Background = Brushes.Transparent, Padding = new Thickness(6), Margin = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Cursor = Cursors.Hand, Opacity = playable ? 1 : 0.55,
            ToolTip = $"{track.Title}\n{track.Artist}",
        };
        System.Windows.Automation.AutomationProperties.SetName(row, $"{track.Title} by {track.Artist}");
        row.Click += async (_, _) => await Guard(() => PlayScTrackList(list, track));

        var heart = new Button
        {
            Content = UI.Symbols.Heart, FontFamily = UI.Symbols.Font, FontWeight = FontWeights.Normal, FontSize = 15,
            Width = 36, Height = 36, Padding = new Thickness(0), Margin = new Thickness(4, 0, 0, 0),
            Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center,
        };
        heart.Click += async (_, _) => await Guard(() => ToggleScLike(track));
        list.Hearts.Add((track.Id, heart));
        SyncScHeart(heart, track.Id);

        var menu = new ContextMenu();
        menu.Items.Add(CreateMenuItem("Play", async () => await Guard(() => PlayScTrackList(list, track))));
        menu.Items.Add(CreateMenuItem("Add to queue", () => { queue.Tracks.Add(track); store.SaveQueue(queue.Tracks); SyncMiniPlayer(); SetStatus("Added to queue"); }));
        menu.Items.Add(CreateMenuItem("Start radio", async () => await Guard(() => StartRadio(track))));
        if (track.ArtistId != null) menu.Items.Add(CreateMenuItem($"Go to {track.Artist}", async () => await Guard(() => OpenArtistShelf(track))));
        var likeItem = CreateMenuItem("Like", async () => await Guard(() => ToggleScLike(track)));
        menu.Items.Add(likeItem);
        menu.Items.Add(CreateMenuItem("Open on SoundCloud", () => { if (Uri.TryCreate(track.Permalink, UriKind.Absolute, out var u) && u.Scheme == "https") System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); }));
        menu.Opened += (_, _) =>
        {
            var account = ScAccount();
            likeItem.Visibility = account is { SignedIn: true } ? Visibility.Visible : Visibility.Collapsed;
            likeItem.Header = account is { SignedIn: true } && account.IsLiked(track.Id) ? "Unlike" : "Like";
        };
        row.ContextMenu = menu;

        var grid = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(heart, 1);
        grid.Children.Add(row);
        grid.Children.Add(heart);
        return grid;
    }

    void SyncScHeart(Button heart, string trackId)
    {
        var account = ScAccount();
        bool signedIn = account is { SignedIn: true };
        bool liked = signedIn && account!.IsLiked(trackId);
        heart.Visibility = signedIn ? Visibility.Visible : Visibility.Hidden;
        heart.Foreground = liked ? ScLikedBrush : ScUnlikedBrush;
        heart.ToolTip = liked ? "Unlike" : "Like";
        System.Windows.Automation.AutomationProperties.SetName(heart, liked ? "Unlike" : "Like");
    }

    void SyncScHearts(ScTrackList list)
    {
        foreach (var (id, heart) in list.Hearts) SyncScHeart(heart, id);
    }

    async Task ToggleScLike(Track track)
    {
        if (ScAccount() is not { SignedIn: true } account) { SetStatus("Sign in to SoundCloud to like tracks."); return; }
        bool like = !account.IsLiked(track.Id);
        await account.SetLike(track.Id, like, CancellationToken.None);
        SetStatus(like ? $"Added {track.Title} to your likes" : $"Removed {track.Title} from your likes");
        if (scLikesList is { } likes && likes.Loaded && likes.LoadedFor == ScFeedLikesKey())
        {
            int index = likes.Tracks.FindIndex(t => t.Id == track.Id);
            if (!like && index >= 0)
            {
                likes.Tracks.RemoveAt(index);
                likes.Rows.Children.RemoveAt(index);
                likes.Hearts.RemoveAll(h => h.Id == track.Id);
                if (likes.Tracks.Count == 0 && likes.Ended) ShowScEmpty(likes);
                SyncScTrackListStatus(likes);
            }
            else if (like && index < 0)
            {
                if (likes.Tracks.Count == 0) likes.Rows.Children.Clear();
                likes.Tracks.Insert(0, track);
                likes.Rows.Children.Insert(0, BuildScTrackRow(likes, track));
                SyncScTrackListStatus(likes);
            }
        }
        foreach (var list in ScTrackLists()) SyncScHearts(list);
    }

    async Task PlayScTrackList(ScTrackList list, Track track)
    {
        var playable = list.Tracks.Where(t => t.Access == "playable").ToList();
        int index = playable.FindIndex(t => t.Id == track.Id);
        if (index < 0) { SetStatus(string.IsNullOrEmpty(track.Availability) ? "This track cannot be played in DIPlayer." : track.Availability); return; }
        await PlayShelf(new DiscoverShelf(list.QueueTitle, playable), index);
    }

    async Task PlayScLikes(bool shuffle)
    {
        if (scLikesList == null) return;
        var playable = scLikesList.Tracks.Where(t => t.Access == "playable").ToList();
        if (playable.Count == 0) { SetStatus("No playable liked tracks yet."); return; }
        if (shuffle) playable = playable.OrderBy(_ => Random.Shared.Next()).ToList();
        await PlayShelf(new DiscoverShelf(shuffle ? "Likes (shuffled)" : "Likes", playable), 0);
    }
}
