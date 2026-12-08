using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DIPlayer.Core;

namespace DIPlayer;

// Native SoundCloud home: related tracks, artist shelf and genre charts. No browser involved.
public partial class MainWindow
{
    // Kind: null for plain shelves, "history" (Recently played), "mix" (Your Mix) or "genre" (genre picker shelves).
    sealed record DiscoverShelf(string Title, List<Track> Tracks, string? ArtistId = null, string? Kind = null);
    readonly List<DiscoverShelf> discoverShelves = [];
    DateTimeOffset discoverLoaded;
    string? discoverSeed;
    CancellationTokenSource? discoverCancel;
    readonly HashSet<string> radioSeeds = [];

    IDiscoveryCatalog? Discovery() => catalog as IDiscoveryCatalog;

    async void SoundCloudDiscoverView(object sender, RoutedEventArgs e)
    {
        if (browserMode) return;
        SetView("discover");
        CloseHistoryPage();
        string? seed = current?.Id ?? queue.Tracks.LastOrDefault()?.Id;
        if (discoverShelves.Count == 0 || DateTimeOffset.UtcNow - discoverLoaded > TimeSpan.FromMinutes(30) || seed != discoverSeed)
            await Guard(LoadDiscover);
        else RenderDiscover();
    }

    // Refresh also builds a fresh "Your Mix" instead of today's cached one.
    async void RefreshSoundCloudDiscover(object sender, RoutedEventArgs e) => await Guard(() => LoadDiscover(true));

    Task LoadDiscover() => LoadDiscover(false);
    async Task LoadDiscover(bool regenerateMix)
    {
        discoverCancel?.Cancel();
        genreCancel?.Cancel();
        CloseHistoryPage();
        discoverCancel = new();
        var ct = discoverCancel.Token;
        var api = Discovery();
        if (api == null) { DiscoverStatus.Text = "Discover needs the DIPlayer catalog server."; return; }
        discoverShelves.Clear();
        DiscoverShelves.Children.Clear();
        DiscoverStatus.Text = "Loading…";
        var seedTrack = current ?? queue.Tracks.LastOrDefault();
        discoverSeed = seedTrack?.Id;
        await AddRecentlyPlayedShelf(ct);
        await AddYourMixShelf(api, regenerateMix, ct);
        if (seedTrack != null)
        {
            await AddShelf($"Because you listened to {seedTrack.Title}", () => api.Related(seedTrack.Id, ct), ct);
            if (seedTrack.ArtistId != null)
                await AddShelf($"More from {seedTrack.Artist}", () => api.UserTracks(seedTrack.ArtistId, null, ct), ct, seedTrack.ArtistId);
        }
        // Genres picked in the genre bar; with none picked, a shuffled handful (respecting rate limits).
        try { await LoadGenreShelves(seedTrack == null ? 6 : 4); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { } // the genre picker restarted only the genre shelves
        discoverLoaded = DateTimeOffset.UtcNow;
        DiscoverStatus.Text = discoverShelves.Count == 0 ? "SoundCloud returned nothing. Try Refresh." : "Fresh tracks from SoundCloud.";
    }

    async Task AddShelf(string title, Func<Task<TrackPage>> load, CancellationToken ct, string? artistId = null, string? kind = null)
    {
        try
        {
            var page = await load();
            ct.ThrowIfCancellationRequested();
            var tracks = page.Tracks.Where(t => t.Access == "playable").DistinctBy(t => t.Id).Take(20).ToList();
            if (tracks.Count == 0) return;
            AppendShelf(new DiscoverShelf(title, tracks, artistId, kind));
        }
        catch (CatalogException) { } // One empty or failing shelf should not hide the rest.
    }

    void RenderDiscover()
    {
        CloseHistoryPage();
        DiscoverShelves.Children.Clear();
        foreach (var shelf in discoverShelves) DiscoverShelves.Children.Add(BuildShelf(shelf));
    }

    UIElement BuildShelf(DiscoverShelf shelf)
    {
        var root = new StackPanel { Margin = new Thickness(0, 0, 0, 22), Tag = shelf };
        if (shelf.Kind == "mix") root.Children.Add(BuildMixCard(shelf));
        else
        {
            var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            var playAll = new Button { Content = "Play all", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(8, 0, 0, 0) };
            playAll.Click += async (_, _) => await Guard(() => PlayShelf(shelf, 0));
            DockPanel.SetDock(playAll, Dock.Right);
            header.Children.Add(playAll);
            if (shelf.Kind == "history")
            {
                var seeAll = new Button { Content = "See all", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(8, 0, 0, 0), Background = Brushes.Transparent, ToolTip = "Full listening history" };
                seeAll.Click += async (_, _) => await Guard(ShowHistoryPage);
                DockPanel.SetDock(seeAll, Dock.Right);
                header.Children.Add(seeAll);
            }
            header.Children.Add(new TextBlock { Text = shelf.Title, FontSize = 20, FontWeight = FontWeights.Bold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            root.Children.Add(header);
        }
        var cards = new StackPanel { Orientation = Orientation.Horizontal };
        for (int i = 0; i < shelf.Tracks.Count; i++) cards.Children.Add(BuildCard(shelf, i));
        var scroll = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = cards, Padding = new Thickness(0, 0, 0, 6) };
        // Wheel over a shelf scrolls the page, Shift+wheel scrolls the shelf.
        scroll.PreviewMouseWheel += (_, e) =>
        {
            if (Keyboard.Modifiers == ModifierKeys.Shift) { scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset - e.Delta); e.Handled = true; return; }
            e.Handled = true;
            DiscoverScroll.ScrollToVerticalOffset(DiscoverScroll.VerticalOffset - e.Delta);
        };
        root.Children.Add(scroll);
        return root;
    }

    UIElement BuildCard(DiscoverShelf shelf, int index)
    {
        var track = shelf.Tracks[index];
        var cover = new Grid { Width = 168, Height = 168, Background = new SolidColorBrush(Color.FromRgb(0x25, 0x25, 0x25)) };
        UI.RoundedClip.SetRadius(cover, 8);
        cover.Children.Add(new TextBlock { Text = UI.Symbols.Music, FontFamily = UI.Symbols.Font, FontSize = 32, Foreground = Brushes.Gray, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        // t500x500 gives sharp covers; SoundCloud serves "-large" (100px) by default.
        cover.Children.Add(new UI.Artwork { DecodeWidth = 336, Stretch = Stretch.UniformToFill, Url = track.Artwork?.Replace("-large.", "-t500x500.") });
        var body = new StackPanel { Width = 168 };
        body.Children.Add(cover);
        body.Children.Add(new TextBlock { Text = track.Title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
        body.Children.Add(new TextBlock { Text = track.Description, Foreground = new SolidColorBrush(Color.FromRgb(0xAA, 0xAA, 0xAA)), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
        var card = new Button { Content = body, Background = Brushes.Transparent, Padding = new Thickness(4), Margin = new Thickness(0, 0, 10, 0), ToolTip = $"{track.Title}\n{track.Artist}", Cursor = Cursors.Hand, HorizontalContentAlignment = HorizontalAlignment.Left };
        System.Windows.Automation.AutomationProperties.SetName(card, track.Title);
        card.Click += async (_, _) => await Guard(() => PlayShelf(shelf, index));
        var menu = new ContextMenu();
        menu.Items.Add(CreateMenuItem("Play", async () => await Guard(() => PlayShelf(shelf, index))));
        menu.Items.Add(CreateMenuItem("Add to queue", () => { queue.Tracks.Add(track); store.SaveQueue(queue.Tracks); SyncMiniPlayer(); SetStatus("Added to queue"); }));
        menu.Items.Add(CreateMenuItem("Start radio", async () => await Guard(() => StartRadio(track))));
        if (track.ArtistId != null) menu.Items.Add(CreateMenuItem($"Open {track.Artist}", async () => await Guard(() => OpenArtistShelf(track))));
        menu.Items.Add(CreateMenuItem("Open on SoundCloud", () => { if (Uri.TryCreate(track.Permalink, UriKind.Absolute, out var u) && u.Scheme == "https") System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); }));
        card.ContextMenu = menu;
        return card;
    }

    static MenuItem CreateMenuItem(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    async Task PlayShelf(DiscoverShelf shelf, int index)
    {
        store.SaveQueue(shelf.Tracks);
        queue.Tracks.Clear(); queue.Tracks.AddRange(shelf.Tracks); queue.Index = index;
        queue.ResetNavigation();
        if (SmartShuffleOn) ShuffleUpcoming();
        SyncMiniPlayer();
        await Play(shelf.Tracks[index]);
    }

    async Task StartRadio(Track seed)
    {
        var api = Discovery() ?? throw new CatalogException("Radio needs the DIPlayer catalog server.");
        var related = (await api.Related(seed.Id, CancellationToken.None)).Tracks.Where(t => t.Access == "playable" && t.Id != seed.Id);
        await PlayShelf(new DiscoverShelf($"{seed.Title} radio", [seed, .. related.DistinctBy(t => t.Id).Take(40)]), 0);
    }

    Task OpenArtistShelf(Track track) => OpenArtist(track.ArtistId!, track.Artist);
    async Task OpenArtist(string artistId, string name)
    {
        var api = Discovery() ?? throw new CatalogException("Artist pages need the DIPlayer catalog server.");
        var page = await api.UserTracks(artistId, null, CancellationToken.None);
        var tracks = page.Tracks.Where(t => t.Access == "playable").ToList();
        if (tracks.Count == 0) { SetStatus("This artist has no playable tracks."); return; }
        var shelf = new DiscoverShelf(name, tracks, artistId);
        discoverShelves.RemoveAll(s => s.ArtistId == artistId);
        discoverShelves.Insert(0, shelf);
        if (view != "discover") SetView("discover");
        RenderDiscover();
        DiscoverScroll.ScrollToTop();
    }

    // Autoplay: when the queue runs out, continue with tracks related to the last one, like SoundCloud does.
    async Task<bool> ExtendQueueWithRadio()
    {
        if (settings.RepeatMode != 0 || current == null || Discovery() is not { } api || !radioSeeds.Add(current.Id)) return false;
        try
        {
            var known = queue.Tracks.Select(t => t.Id).ToHashSet();
            var more = (await api.Related(current.Id, CancellationToken.None)).Tracks
                .Where(t => t.Access == "playable" && known.Add(t.Id)).Take(15).ToList();
            if (more.Count == 0) return false;
            queue.Tracks.AddRange(more);
            store.SaveQueue(queue.Tracks);
            SyncMiniPlayer();
            SetStatus("Autoplay: continuing with similar tracks");
            return true;
        }
        catch (CatalogException) { return false; }
    }
}
