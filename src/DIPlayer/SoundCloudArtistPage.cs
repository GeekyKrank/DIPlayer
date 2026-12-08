using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using DIPlayer.Core;

namespace DIPlayer;

// Apple Music–style SoundCloud artist page: hero header, top songs grid, albums, playlists and about.
// The visual tree is built once in code and lives inside ScArtistPanel (MainWindow.xaml).
public partial class MainWindow
{
    const int ScArtistTopShown = 12;
    CancellationTokenSource? scArtistCancel;
    string? scArtistId;
    string scArtistName = "";
    string? scArtistPermalink;
    DateTimeOffset scArtistLoaded;
    List<Track> scArtistTop = [];
    Dictionary<string, long> scArtistPlays = [];
    int scArtistColumns = 2;
    bool scArtistBuilt;

    readonly ScrollViewer scArtistScroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, CanContentScroll = false };
    readonly Grid scArtistHero = new() { Height = 360, ClipToBounds = true };
    readonly UI.Artwork scArtistHeroImage = new() { Stretch = Stretch.UniformToFill, DecodeWidth = 1200, RenderTransformOrigin = new Point(0.5, 0.5), IsHitTestVisible = false };
    readonly ScaleTransform scArtistHeroScale = new(1, 1);
    readonly TranslateTransform scArtistHeroShift = new();
    readonly TextBlock scArtistTitle = new() { FontSize = 60, FontWeight = FontWeights.Bold, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis, FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI") };
    readonly TextBlock scArtistMeta = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)), Margin = new Thickness(2, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    readonly Button scArtistFollow = new() { Height = 40, Padding = new Thickness(18, 0, 18, 0), Margin = new Thickness(12, 0, 0, 0), Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock scArtistFollowGlyph = new() { FontFamily = UI.Symbols.Font, FontWeight = FontWeights.Normal, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
    readonly TextBlock scArtistFollowText = new() { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock scArtistSongsStatus = new() { Foreground = new SolidColorBrush(Color.FromRgb(0xAA, 0xAA, 0xAA)), FontSize = 12, TextWrapping = TextWrapping.Wrap };
    readonly Grid scArtistSongs = new();
    readonly StackPanel scArtistAlbumsSection = new() { Visibility = Visibility.Collapsed };
    readonly StackPanel scArtistAlbums = new() { Orientation = Orientation.Horizontal };
    readonly StackPanel scArtistPlaylistsSection = new() { Visibility = Visibility.Collapsed };
    readonly StackPanel scArtistPlaylists = new() { Orientation = Orientation.Horizontal };
    readonly StackPanel scArtistAboutSection = new() { Visibility = Visibility.Collapsed };
    readonly TextBlock scArtistAbout = new() { TextWrapping = TextWrapping.Wrap, FontSize = 14, FontWeight = FontWeights.Normal, MaxWidth = 820, HorizontalAlignment = HorizontalAlignment.Left, Foreground = new SolidColorBrush(Color.FromRgb(0xD0, 0xD0, 0xD0)), LineHeight = 21 };
    readonly WrapPanel scArtistFacts = new() { Margin = new Thickness(0, 16, 0, 0) };

    partial void InitScArtistPage()
    {
        EnsureScArtistPage();
        if (ScAccount() is { } account) account.Changed += () => Dispatcher.BeginInvoke(new Action(SyncScArtistFollow));
        // "Go to artist" from the footer. OpenLyricsArtist (XAML) already routes SoundCloud tracks here;
        // this only acts when no other handler took the click, e.g. if the footer markup changes.
        NowArtist.AddHandler(UIElement.MouseLeftButtonUpEvent, new MouseButtonEventHandler(async (_, e) =>
        {
            if (e.Handled || browserMode || current is not { ArtistId: { } id } track) return;
            e.Handled = true;
            await Guard(() => OpenArtistPage(id, track.Artist));
        }), true);
    }

    void EnsureScArtistPage()
    {
        if (scArtistBuilt) return;
        scArtistBuilt = true;
        scPanels["artist"] = ScArtistPanel;

        // Hero: banner (or an enlarged, blurred avatar) with a dark gradient and the artist name on top.
        UI.RoundedClip.SetRadius(scArtistHero, 14);
        scArtistHero.Children.Add(new Rectangle { Fill = new LinearGradientBrush(Color.FromRgb(0x2A, 0x2A, 0x2E), Color.FromRgb(0x12, 0x12, 0x14), 90) });
        var transforms = new TransformGroup();
        transforms.Children.Add(scArtistHeroScale);
        transforms.Children.Add(scArtistHeroShift);
        scArtistHeroImage.RenderTransform = transforms;
        scArtistHero.Children.Add(scArtistHeroImage);
        var shade = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        shade.GradientStops.Add(new GradientStop(Color.FromArgb(0x30, 0, 0, 0), 0));
        shade.GradientStops.Add(new GradientStop(Color.FromArgb(0x10, 0, 0, 0), 0.35));
        shade.GradientStops.Add(new GradientStop(Color.FromArgb(0xB0, 0x08, 0x08, 0x08), 0.72));
        shade.GradientStops.Add(new GradientStop(Color.FromArgb(0xF4, 0x08, 0x08, 0x08), 1));
        shade.Freeze();
        scArtistHero.Children.Add(new Rectangle { Fill = shade, IsHitTestVisible = false });

        var heroText = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(32, 0, 32, 28) };
        heroText.Children.Add(scArtistTitle);
        heroText.Children.Add(scArtistMeta);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 18, 0, 0) };
        var play = ScArtistRoundButton(UI.Symbols.Play, 56, 20, Brushes.White, ScArtistBrush(0xFF, 0x10, 0x10, 0x10), "Play top songs");
        play.Click += async (_, _) => await Guard(() => PlayScArtistTop(0, false));
        var shuffle = ScArtistRoundButton(UI.Symbols.Shuffle, 44, 15, ScArtistBrush(0x38, 0xFF, 0xFF, 0xFF), Brushes.White, "Shuffle");
        shuffle.Margin = new Thickness(12, 0, 0, 0);
        shuffle.Click += async (_, _) => await Guard(() => PlayScArtistTop(0, true));
        var followBody = new StackPanel { Orientation = Orientation.Horizontal };
        followBody.Children.Add(scArtistFollowGlyph);
        followBody.Children.Add(scArtistFollowText);
        scArtistFollow.Content = followBody;
        scArtistFollow.Template = ScArtistTemplate(20, null);
        scArtistFollow.Background = ScArtistBrush(0x38, 0xFF, 0xFF, 0xFF);
        scArtistFollow.Foreground = Brushes.White;
        scArtistFollow.Click += async (_, _) => await Guard(ToggleScArtistFollow);
        actions.Children.Add(play);
        actions.Children.Add(shuffle);
        actions.Children.Add(scArtistFollow);
        heroText.Children.Add(actions);
        scArtistHero.Children.Add(heroText);

        // Body sections.
        var body = new StackPanel { Margin = new Thickness(32, 8, 32, 32) };
        var songsHeader = ScArtistSectionHeader("Top Songs");
        songsHeader.Margin = new Thickness(0, 24, 0, 10);
        body.Children.Add(songsHeader);
        body.Children.Add(scArtistSongsStatus);
        body.Children.Add(scArtistSongs);

        scArtistAlbumsSection.Children.Add(ScArtistSectionHeader("Albums"));
        scArtistAlbumsSection.Children.Add(ScArtistShelfScroll(scArtistAlbums));
        body.Children.Add(scArtistAlbumsSection);
        scArtistPlaylistsSection.Children.Add(ScArtistSectionHeader("Playlists"));
        scArtistPlaylistsSection.Children.Add(ScArtistShelfScroll(scArtistPlaylists));
        body.Children.Add(scArtistPlaylistsSection);
        scArtistAboutSection.Children.Add(ScArtistSectionHeader("About"));
        scArtistAboutSection.Children.Add(scArtistAbout);
        scArtistAboutSection.Children.Add(scArtistFacts);
        body.Children.Add(scArtistAboutSection);

        var page = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
        page.Children.Add(scArtistHero);
        page.Children.Add(body);
        scArtistScroll.Content = page;
        // Gentle parallax: the hero picture moves slower than the page.
        scArtistScroll.ScrollChanged += (_, _) => scArtistHeroShift.Y = Math.Min(scArtistScroll.VerticalOffset, scArtistHero.Height) * 0.4;
        scArtistScroll.SizeChanged += (_, e) =>
        {
            int columns = e.NewSize.Width >= 1080 ? 3 : e.NewSize.Width >= 660 ? 2 : 1;
            scArtistTitle.FontSize = e.NewSize.Width < 560 ? 40 : scArtistName.Length > 22 ? 46 : 60;
            if (columns == scArtistColumns) return;
            scArtistColumns = columns;
            LayoutScArtistSongs();
        };
        ScArtistPanel.Children.Add(scArtistScroll);

        // Back button stays pinned top-left while the page scrolls.
        var back = ScArtistRoundButton(UI.Symbols.Back, 38, 16, ScArtistBrush(0x8C, 0x10, 0x10, 0x10), Brushes.White, "Back");
        back.HorizontalAlignment = HorizontalAlignment.Left;
        back.VerticalAlignment = VerticalAlignment.Top;
        back.Margin = new Thickness(16, 16, 0, 0);
        back.Click += (_, _) => ScBack();
        ScArtistPanel.Children.Add(back);
        SyncScArtistFollow();
    }

    /// <summary>Opens the native artist page for a SoundCloud user.</summary>
    async Task OpenArtistPage(string artistId, string name)
    {
        if (string.IsNullOrWhiteSpace(artistId)) { SetStatus("This artist is not available."); return; }
        EnsureScArtistPage();
        bool fresh = scArtistId == artistId && scArtistLoaded != default && DateTimeOffset.UtcNow - scArtistLoaded < TimeSpan.FromMinutes(15);
        ScNavigate("artist");
        if (fresh) { SyncScArtistFollow(); return; }

        scArtistCancel?.Cancel();
        var cancel = scArtistCancel = new CancellationTokenSource();
        var ct = cancel.Token;
        ResetScArtistPage(artistId, name);

        var extras = ScExtras();
        var discovery = Discovery();
        if (extras == null && discovery == null) { scArtistSongsStatus.Text = "Artist pages need the DIPlayer catalog server."; return; }
        var profileTask = ScArtistTry<ArtistProfile>(extras == null ? null : () => extras.Artist(artistId, ct), ct);
        var tracksTask = ScArtistTry<TrackPage>(discovery == null ? null : () => discovery.UserTracks(artistId, null, ct), ct);
        var playlistsTask = ScArtistTry<List<PlaylistDetails>>(extras == null ? null : () => extras.ArtistPlaylists(artistId, ct), ct);

        var profile = await profileTask;
        if (ct.IsCancellationRequested) return;
        if (profile != null) ApplyScArtistProfile(profile);

        var page = await tracksTask;
        if (ct.IsCancellationRequested) return;
        var tracks = page?.Tracks.Where(t => t.Access == "playable").DistinctBy(t => t.Id).ToList() ?? [];
        scArtistTop = tracks;
        if (profile == null) ApplyScArtistFallbackHero(tracks);
        scArtistSongsStatus.Text = page == null ? "Could not load tracks." : tracks.Count == 0 ? "This artist has no playable tracks." : "";
        scArtistSongsStatus.Visibility = scArtistSongsStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        LayoutScArtistSongs();
        var statsTask = extras != null && tracks.Count > 1 ? LoadScArtistStats(extras, tracks, artistId, ct) : Task.CompletedTask;

        var playlists = await playlistsTask;
        if (ct.IsCancellationRequested) return;
        RenderScArtistCollections(playlists ?? []);
        if (profile == null && page == null && playlists == null) SetStatus("Could not load this artist. Check your connection and try again.");
        else scArtistLoaded = DateTimeOffset.UtcNow;
        await statsTask;
    }

    void ResetScArtistPage(string artistId, string name)
    {
        scArtistId = artistId;
        scArtistName = name;
        scArtistPermalink = null;
        scArtistLoaded = default;
        scArtistTop = [];
        scArtistPlays = [];
        scArtistTitle.Text = name;
        scArtistTitle.FontSize = scArtistScroll.ActualWidth is > 0d and < 560d ? 40 : name.Length > 22 ? 46 : 60;
        scArtistMeta.Text = "";
        scArtistHeroImage.Url = null;
        scArtistHeroImage.Effect = null;
        scArtistHeroScale.ScaleX = scArtistHeroScale.ScaleY = 1;
        scArtistSongs.Children.Clear();
        scArtistSongsStatus.Text = "Loading…";
        scArtistSongsStatus.Visibility = Visibility.Visible;
        scArtistAlbums.Children.Clear();
        scArtistPlaylists.Children.Clear();
        scArtistAlbumsSection.Visibility = scArtistPlaylistsSection.Visibility = scArtistAboutSection.Visibility = Visibility.Collapsed;
        scArtistFacts.Children.Clear();
        SyncScArtistFollow();
        UI.SmoothScroll.Stop(scArtistScroll);
        scArtistScroll.ScrollToTop();
    }

    void ApplyScArtistProfile(ArtistProfile profile)
    {
        scArtistName = profile.Name.Length > 0 ? profile.Name : scArtistName;
        scArtistTitle.Text = scArtistName;
        scArtistPermalink = profile.Permalink;
        var meta = new List<string>();
        if (profile.Followers > 0) meta.Add($"{ScArtistCount(profile.Followers)} followers");
        if (!string.IsNullOrWhiteSpace(profile.City)) meta.Add(profile.City.Trim());
        if (profile.TrackCount > 0) meta.Add($"{profile.TrackCount} tracks");
        scArtistMeta.Text = string.Join("  ·  ", meta);
        if (!string.IsNullOrWhiteSpace(profile.Banner)) SetScArtistHero(profile.Banner, false);
        else SetScArtistHero(profile.Avatar, true);

        scArtistAbout.Text = profile.Description?.Trim() ?? "";
        scArtistAbout.Visibility = scArtistAbout.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        scArtistFacts.Children.Clear();
        AddScArtistFact("Followers", ScArtistCount(profile.Followers));
        AddScArtistFact("Following", ScArtistCount(profile.Followings));
        AddScArtistFact("Tracks", profile.TrackCount.ToString());
        if (profile.PlaylistCount > 0) AddScArtistFact("Playlists", profile.PlaylistCount.ToString());
        if (!string.IsNullOrWhiteSpace(profile.City)) AddScArtistFact("Hometown", profile.City.Trim());
        if (ScArtistProfileUri(profile.Permalink) is { } uri)
        {
            var open = new Button { Content = "Open on SoundCloud", Padding = new Thickness(14, 8, 14, 8), Margin = new Thickness(0, 4, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            open.Click += (_, _) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            scArtistFacts.Children.Add(open);
        }
        scArtistAboutSection.Visibility = Visibility.Visible;
    }

    void ApplyScArtistFallbackHero(List<Track> tracks)
    {
        if (scArtistHeroImage.Url == null && tracks.FirstOrDefault(t => t.Artwork != null) is { } first) SetScArtistHero(first.Artwork, true);
    }

    void SetScArtistHero(string? url, bool blurred)
    {
        scArtistHeroImage.Effect = blurred ? new BlurEffect { Radius = 48, RenderingBias = RenderingBias.Performance, KernelType = KernelType.Gaussian } : null;
        // Blurred avatars are enlarged so the soft edges stay outside the hero.
        scArtistHeroScale.ScaleX = scArtistHeroScale.ScaleY = blurred ? 1.35 : 1;
        scArtistHeroImage.DecodeWidth = blurred ? 500 : 1200;
        scArtistHeroImage.Url = url;
    }

    void AddScArtistFact(string label, string value)
    {
        var fact = new StackPanel { Margin = new Thickness(0, 0, 32, 10) };
        fact.Children.Add(new TextBlock { Text = label.ToUpperInvariant(), FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(0x8C, 0x8C, 0x8C)) });
        fact.Children.Add(new TextBlock { Text = value, FontSize = 16, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 3, 0, 0) });
        scArtistFacts.Children.Add(fact);
    }

    static Uri? ScArtistProfileUri(string? permalink)
    {
        if (string.IsNullOrWhiteSpace(permalink)) return null;
        string text = permalink.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? permalink : "https://soundcloud.com/" + permalink.TrimStart('/');
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme == "https" ? uri : null;
    }

    // Plays are not part of the track list, so fetch them (a few at a time) and order "Top Songs" by popularity.
    async Task LoadScArtistStats(ISoundCloudExtras extras, List<Track> tracks, string artistId, CancellationToken ct)
    {
        var plays = new Dictionary<string, long>();
        var gate = new SemaphoreSlim(4);
        var jobs = tracks.Take(25).Select(async track =>
        {
            await gate.WaitAsync(ct);
            try { var stats = await extras.Stats(track.Id, ct); lock (plays) plays[track.Id] = stats.Plays; }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { }
            finally { gate.Release(); }
        }).ToList();
        try { await Task.WhenAny(Task.WhenAll(jobs), Task.Delay(TimeSpan.FromSeconds(10), ct)); }
        catch (OperationCanceledException) { return; }
        if (ct.IsCancellationRequested || scArtistId != artistId) return;
        Dictionary<string, long> snapshot;
        lock (plays) snapshot = new(plays);
        if (snapshot.Count == 0) return;
        scArtistPlays = snapshot;
        scArtistTop = tracks.OrderByDescending(t => snapshot.TryGetValue(t.Id, out long n) ? n : -1).ToList();
        LayoutScArtistSongs();
    }

    void LayoutScArtistSongs()
    {
        scArtistSongs.Children.Clear();
        scArtistSongs.RowDefinitions.Clear();
        scArtistSongs.ColumnDefinitions.Clear();
        int count = Math.Min(ScArtistTopShown, scArtistTop.Count);
        if (count == 0) return;
        int columns = Math.Min(Math.Clamp(scArtistColumns, 1, 3), count);
        int rows = (count + columns - 1) / columns;
        for (int c = 0; c < columns; c++) scArtistSongs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int r = 0; r < rows; r++) scArtistSongs.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        // Column-major like Apple Music: 1-4 in the first column, 5-8 in the second…
        for (int i = 0; i < count; i++)
        {
            var row = ScArtistSongRow(i);
            Grid.SetColumn(row, i / rows);
            Grid.SetRow(row, i % rows);
            scArtistSongs.Children.Add(row);
        }
    }

    UIElement ScArtistSongRow(int index)
    {
        var track = scArtistTop[index];
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var cover = new Grid { Width = 44, Height = 44, HorizontalAlignment = HorizontalAlignment.Left, Background = new SolidColorBrush(Color.FromRgb(0x25, 0x25, 0x25)) };
        UI.RoundedClip.SetRadius(cover, 5);
        cover.Children.Add(new TextBlock { Text = UI.Symbols.Music, FontFamily = UI.Symbols.Font, FontSize = 14, Foreground = Brushes.Gray, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        cover.Children.Add(new UI.Artwork { DecodeWidth = 88, Stretch = Stretch.UniformToFill, Url = track.Artwork });
        grid.Children.Add(cover);

        var line = new Border { BorderBrush = new SolidColorBrush(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(0, 0, 0, 1), IsHitTestVisible = false };
        Grid.SetColumn(line, 1); Grid.SetColumnSpan(line, 2);
        grid.Children.Add(line);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        text.Children.Add(new TextBlock { Text = track.Title, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        string sub = scArtistPlays.TryGetValue(track.Id, out long plays) ? $"{ScArtistCount(plays)} plays" : track.Artist;
        text.Children.Add(new TextBlock { Text = sub, FontSize = 12, FontWeight = FontWeights.Normal, Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A)), Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        var duration = new TextBlock { Text = track.Duration, FontSize = 12, FontWeight = FontWeights.Normal, Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A)), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(duration, 2);
        grid.Children.Add(duration);

        var button = new Button
        {
            Content = grid, Template = ScArtistTemplate(8, ScArtistBrush(0x1C, 0xFF, 0xFF, 0xFF)), Background = Brushes.Transparent,
            Padding = new Thickness(6, 5, 10, 5), Margin = new Thickness(0, 0, 16, 2), Cursor = Cursors.Hand,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center, ToolTip = $"{track.Title}\n{track.Artist}  ·  {track.Duration}",
        };
        System.Windows.Automation.AutomationProperties.SetName(button, track.Title);
        button.Click += async (_, _) => await Guard(() => PlayScArtistTop(index, false));
        var menu = new ContextMenu();
        menu.Items.Add(CreateMenuItem("Play", async () => await Guard(() => PlayScArtistTop(index, false))));
        menu.Items.Add(CreateMenuItem("Add to queue", () => { queue.Tracks.Add(track); store.SaveQueue(queue.Tracks); SyncMiniPlayer(); SetStatus("Added to queue"); }));
        menu.Items.Add(CreateMenuItem("Start radio", async () => await Guard(() => StartRadio(track))));
        menu.Items.Add(CreateMenuItem("Open on SoundCloud", () => { if (Uri.TryCreate(track.Permalink, UriKind.Absolute, out var u) && u.Scheme == "https") System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); }));
        button.ContextMenu = menu;
        return button;
    }

    async Task PlayScArtistTop(int index, bool shuffle)
    {
        var tracks = scArtistTop;
        if (tracks.Count == 0) { SetStatus("This artist has no playable tracks yet."); return; }
        if (shuffle) { tracks = tracks.OrderBy(_ => Random.Shared.Next()).ToList(); index = 0; }
        await PlayShelf(new DiscoverShelf($"{scArtistName} · Top Songs", tracks, scArtistId), Math.Clamp(index, 0, tracks.Count - 1));
    }

    void RenderScArtistCollections(List<PlaylistDetails> collections)
    {
        scArtistAlbums.Children.Clear();
        scArtistPlaylists.Children.Clear();
        foreach (var item in collections.DistinctBy(p => p.Info.Id))
            (item.IsAlbum ? scArtistAlbums : scArtistPlaylists).Children.Add(ScArtistCollectionCard(item));
        scArtistAlbumsSection.Visibility = scArtistAlbums.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        scArtistPlaylistsSection.Visibility = scArtistPlaylists.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    UIElement ScArtistCollectionCard(PlaylistDetails item)
    {
        var info = item.Info;
        var cover = new Grid { Width = 176, Height = 176, Background = new SolidColorBrush(Color.FromRgb(0x25, 0x25, 0x25)) };
        UI.RoundedClip.SetRadius(cover, 8);
        cover.Children.Add(new TextBlock { Text = UI.Symbols.Album, FontFamily = UI.Symbols.Font, FontSize = 34, Foreground = Brushes.Gray, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        cover.Children.Add(new UI.Artwork { DecodeWidth = 352, Stretch = Stretch.UniformToFill, Url = info.Artwork });
        string? year = ScArtistYear(item.ReleaseDate) ?? ScArtistYear(info.CreatedAt);
        string sub = item.IsAlbum ? (year != null ? $"Album · {year}" : "Album") : $"{info.Count} tracks";
        var body = new StackPanel { Width = 176 };
        body.Children.Add(cover);
        body.Children.Add(new TextBlock { Text = info.Title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
        body.Children.Add(new TextBlock { Text = sub, FontSize = 12, FontWeight = FontWeights.Normal, Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A)), Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
        var card = new Button
        {
            Content = body, Template = ScArtistTemplate(10, ScArtistBrush(0x14, 0xFF, 0xFF, 0xFF)), Background = Brushes.Transparent,
            Padding = new Thickness(6), Margin = new Thickness(0, 0, 8, 0), Cursor = Cursors.Hand, ToolTip = $"{info.Title}\n{sub}",
            HorizontalContentAlignment = HorizontalAlignment.Left, VerticalContentAlignment = VerticalAlignment.Top,
        };
        System.Windows.Automation.AutomationProperties.SetName(card, info.Title);
        card.Click += async (_, _) => await Guard(() => OpenPlaylistPage(info.Id, info.Title));
        var menu = new ContextMenu();
        menu.Items.Add(CreateMenuItem("Open", async () => await Guard(() => OpenPlaylistPage(info.Id, info.Title))));
        if (ScArtistProfileUri(item.Permalink) is { } uri)
            menu.Items.Add(CreateMenuItem("Open on SoundCloud", () => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })));
        card.ContextMenu = menu;
        return card;
    }

    static string? ScArtistYear(string? date) => date is { Length: >= 4 } && int.TryParse(date.AsSpan(0, 4), out int year) && year > 1900 ? year.ToString() : null;

    async Task ToggleScArtistFollow()
    {
        if (scArtistId is not { } id) return;
        var account = ScAccount();
        if (account is not { SignedIn: true }) { SetStatus("Sign in to follow"); return; }
        bool follow = !account.IsFollowing(id);
        string name = scArtistName;
        scArtistFollow.IsEnabled = false;
        try
        {
            await account.SetFollow(id, follow, CancellationToken.None);
            SetStatus(follow ? $"Following {name}" : $"Unfollowed {name}");
        }
        finally { scArtistFollow.IsEnabled = true; SyncScArtistFollow(); }
    }

    void SyncScArtistFollow()
    {
        bool following = scArtistId != null && ScAccount() is { SignedIn: true } account && account.IsFollowing(scArtistId);
        scArtistFollowGlyph.Text = following ? UI.Symbols.Check : UI.Symbols.Plus;
        scArtistFollowText.Text = following ? "Following" : "Follow";
        scArtistFollow.Background = following ? ScArtistBrush(0x20, 0xFF, 0xFF, 0xFF) : ScArtistBrush(0x38, 0xFF, 0xFF, 0xFF);
        scArtistFollow.ToolTip = following ? $"Unfollow {scArtistName}" : $"Follow {scArtistName}";
        System.Windows.Automation.AutomationProperties.SetName(scArtistFollow, scArtistFollowText.Text);
    }

    StackPanel ScArtistSectionHeader(string title)
    {
        var header = new StackPanel { Margin = new Thickness(0, 34, 0, 12) };
        header.Children.Add(new TextBlock { Text = title, FontSize = 22, FontWeight = FontWeights.Bold });
        return header;
    }

    static ScrollViewer ScArtistShelfScroll(StackPanel cards)
    {
        var scroll = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, CanContentScroll = false, Content = cards, Padding = new Thickness(0, 0, 0, 6), Margin = new Thickness(-6, 0, 0, 0) };
        // The wheel scrolls the page (SmoothScroll skips viewers that cannot move vertically); Shift+wheel scrolls the shelf.
        scroll.PreviewMouseWheel += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Shift) return;
            e.Handled = true;
            UI.SmoothScroll.HorizontalBy(scroll, -e.Delta / 120.0 * 180);
        };
        return scroll;
    }

    static Button ScArtistRoundButton(string glyph, double size, double fontSize, Brush background, Brush foreground, string name)
    {
        var button = new Button
        {
            Width = size, Height = size, Padding = new Thickness(0), Margin = new Thickness(0), Cursor = Cursors.Hand,
            Background = background, Foreground = foreground, Template = ScArtistTemplate(size / 2, null), ToolTip = name,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            Content = new TextBlock { Text = glyph, FontFamily = UI.Symbols.Font, FontWeight = FontWeights.Normal, FontSize = fontSize, Foreground = foreground },
        };
        System.Windows.Automation.AutomationProperties.SetName(button, name);
        return button;
    }

    /// <summary>Plain rounded button: hover tints the background (or dims when no hover brush is given).</summary>
    static ControlTemplate ScArtistTemplate(double radius, Brush? hover)
    {
        var border = new FrameworkElementFactory(typeof(Border), "Bd");
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, new TemplateBindingExtension(Control.HorizontalContentAlignmentProperty));
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, new TemplateBindingExtension(Control.VerticalContentAlignmentProperty));
        border.AppendChild(presenter);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var over = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        if (hover != null) over.Setters.Add(new Setter(Border.BackgroundProperty, hover, "Bd"));
        else over.Setters.Add(new Setter(UIElement.OpacityProperty, 0.86));
        template.Triggers.Add(over);
        var pressed = new Trigger { Property = Button.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(UIElement.OpacityProperty, 0.7));
        template.Triggers.Add(pressed);
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.5));
        template.Triggers.Add(disabled);
        return template;
    }

    static SolidColorBrush ScArtistBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    static string ScArtistCount(long n) => n >= 1_000_000_000 ? $"{n / 1_000_000_000.0:0.#}B" : n >= 1_000_000 ? $"{n / 1_000_000.0:0.#}M" : n >= 1_000 ? $"{n / 1_000.0:0.#}K" : n.ToString();

    /// <summary>Runs one optional request; failures leave that part of the page empty instead of failing the page.</summary>
    static async Task<T?> ScArtistTry<T>(Func<Task<T>>? load, CancellationToken ct) where T : class
    {
        if (load == null) return null;
        try { return await load(); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }
}
