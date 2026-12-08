using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DIPlayer.Core;
using DIPlayer.Storage;

namespace DIPlayer;

// Listening history, "Your Mix" and the genre/mood picker for the native Discover page.
public partial class MainWindow
{
    const int MixSize = 30, MixSeeds = 4, HeavyPlays = 3, MaxGenreShelves = 8, HistoryPageSize = 100;
    static readonly string[] DiscoverMoods = ["Chill", "Party", "Workout", "Sleep", "Sad"];

    readonly ListeningHistory scHistory = ListeningHistory.Load(DiagnosticLibraryDirectory());
    // Session-only track details for history ids (history.json itself keeps ids only).
    readonly Dictionary<string, Track> historyTrackCache = [];
    readonly DispatcherTimer genreReloadTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    CancellationTokenSource? historyCancel, genreCancel, mixCancel;
    bool discoverHistoryOpen;
    List<Track>? yourMix;
    string? yourMixDay, yourMixBasis;
    FrameworkElement? discoverGenreBar;
    TextBlock? discoverGenreHint;

    partial void InitScHistory()
    {
        ScTrackStarted += RecordScPlay;
        InitDiscoverGenrePicker();
    }

    void RecordScPlay(Track track)
    {
        if (track.Access == "unknown") return;
        historyTrackCache[track.Id] = track;
        if (scHistory.Record(track.Id, track.DurationMs)) scHistory.Save();
    }

    // ---------- Shelves ----------

    void AppendShelf(DiscoverShelf shelf)
    {
        discoverShelves.Add(shelf);
        if (view != "discover" || discoverHistoryOpen) return;
        var element = BuildShelf(shelf);
        DiscoverShelves.Children.Add(element);
        RevealShelf(element);
    }

    /// <summary>Subtle fade + rise when a shelf appears; skipped when motion is off.</summary>
    void RevealShelf(UIElement element)
    {
        if (!UI.Motion.Active(DiscoverShelves)) return;
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = UI.Motion.Gentle, FillBehavior = FillBehavior.Stop });
        var shift = new TranslateTransform();
        element.RenderTransform = shift;
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(420)) { EasingFunction = UI.Motion.Decelerate, FillBehavior = FillBehavior.Stop });
    }

    async Task AddRecentlyPlayedShelf(CancellationToken ct)
    {
        var recent = scHistory.Recent(30);
        if (recent.Count == 0) return;
        try
        {
            var tracks = (await ResolveHistoryTracks(recent.Select(e => e.Id).ToList(), ct)).Where(t => t.Access == "playable").Take(20).ToList();
            ct.ThrowIfCancellationRequested();
            if (tracks.Count > 0) AppendShelf(new DiscoverShelf("Recently played", tracks, null, "history"));
        }
        catch (Exception e) when (e is CatalogException or HttpRequestException) { }
    }

    async Task AddYourMixShelf(IDiscoveryCatalog api, bool regenerate, CancellationToken ct)
    {
        try
        {
            var mix = await LoadYourMix(api, regenerate, ct);
            ct.ThrowIfCancellationRequested();
            if (mix.Count > 0) AppendShelf(new DiscoverShelf("Your Mix", mix, null, "mix"));
        }
        catch (Exception e) when (e is CatalogException or HttpRequestException) { }
    }

    /// <summary>Track details for history ids, in the same order; unknown ids are fetched in batches of 25.</summary>
    async Task<List<Track>> ResolveHistoryTracks(IReadOnlyList<string> ids, CancellationToken ct)
    {
        var found = new Dictionary<string, Track>();
        foreach (string id in ids)
        {
            Track? known = historyTrackCache.GetValueOrDefault(id) ?? metadata.GetValueOrDefault(id);
            if (known != null && known.Access != "unknown") found[id] = known;
        }
        var missing = ids.Where(id => !found.ContainsKey(id)).Distinct().ToList();
        for (int i = 0; i < missing.Count; i += 25)
        {
            var batch = missing.GetRange(i, Math.Min(25, missing.Count - i));
            foreach (var track in await Catalog().GetTracks(batch, ct))
            {
                found[track.Id] = track;
                historyTrackCache[track.Id] = track;
            }
            ct.ThrowIfCancellationRequested();
        }
        return ids.Distinct().Where(found.ContainsKey).Select(id => found[id]).ToList();
    }

    // ---------- Your Mix ----------

    static string MixDayKey() => DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    static int MixDaySeed() { var day = DateTime.Today; return day.Year * 10000 + day.Month * 100 + day.Day; }

    /// <summary>Today's mix (cached for the day, also across restarts), or a freshly built one when <paramref name="regenerate"/>.</summary>
    async Task<List<Track>> LoadYourMix(IDiscoveryCatalog api, bool regenerate, CancellationToken ct)
    {
        string today = MixDayKey();
        if (!regenerate && yourMixDay == today && yourMix is { Count: > 0 }) return yourMix;
        if (!regenerate && scHistory.MixDay == today && scHistory.MixIds.Count > 0)
        {
            var saved = (await ResolveHistoryTracks(scHistory.MixIds, ct)).Where(t => t.Access == "playable").ToList();
            if (saved.Count >= 8)
            {
                yourMix = saved; yourMixDay = today; yourMixBasis = scHistory.MixBasis;
                return saved;
            }
        }
        var seeds = await PickMixSeeds(regenerate, ct);
        if (seeds.Count == 0) return [];
        var related = new List<List<Track>>();
        foreach (var seed in seeds)
        {
            try { related.Add((await api.Related(seed.Id, ct)).Tracks.Where(t => t.Access == "playable").ToList()); }
            catch (CatalogException) { } // one failing seed should not sink the mix
            ct.ThrowIfCancellationRequested();
        }
        // Skip the seeds and anything already played a lot: a mix is for new music.
        var skip = seeds.Select(s => s.Id).ToHashSet();
        foreach (var entry in scHistory.Recent(ListeningHistory.Capacity))
            if (entry.Plays >= HeavyPlays) skip.Add(entry.Id);
        // Interleave the related lists round-robin; at most 3 tracks per artist keeps the mix varied.
        var perArtist = new Dictionary<string, int>();
        var mix = new List<Track>();
        for (int round = 0; mix.Count < MixSize && related.Any(list => round < list.Count); round++)
            foreach (var list in related)
            {
                if (round >= list.Count || mix.Count >= MixSize) continue;
                var track = list[round];
                string artist = track.ArtistId ?? track.Artist;
                if (perArtist.GetValueOrDefault(artist) >= 3 || !skip.Add(track.Id)) continue;
                perArtist[artist] = perArtist.GetValueOrDefault(artist) + 1;
                mix.Add(track);
            }
        if (mix.Count < 5) return [];
        var artists = seeds.Select(s => s.Artist).Where(a => !string.IsNullOrWhiteSpace(a)).Distinct().Take(3).ToList();
        string basis = artists.Count switch
        {
            0 => "Based on what you play",
            1 => $"Based on {artists[0]}",
            _ => $"Based on {string.Join(", ", artists.Take(artists.Count - 1))} and {artists[^1]}",
        };
        foreach (var track in mix) historyTrackCache[track.Id] = track;
        yourMix = mix; yourMixDay = today; yourMixBasis = basis;
        scHistory.SetMix(today, mix.Select(t => t.Id), basis);
        scHistory.Save();
        return mix;
    }

    /// <summary>3–5 seeds from the most played and most recent tracks, plus SoundCloud likes when signed in.</summary>
    async Task<List<Track>> PickMixSeeds(bool fresh, CancellationToken ct)
    {
        var top = scHistory.MostPlayed(8).Select(e => e.Id).ToList();
        var pool = new List<string>(top);
        pool.AddRange(scHistory.Recent(8).Select(e => e.Id));
        if (ScAccount() is { SignedIn: true } account)
        {
            try
            {
                foreach (var liked in (await account.Likes(null, ct)).Tracks.Where(t => t.Access == "playable").Take(12))
                {
                    historyTrackCache[liked.Id] = liked;
                    pool.Add(liked.Id);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException) { } // likes are a bonus, history alone is enough
        }
        var candidates = pool.Distinct().ToArray();
        if (candidates.Length == 0) return [];
        // Same seeds all day (stable mix), different ones when the user asks for a new mix.
        (fresh ? Random.Shared : new Random(MixDaySeed())).Shuffle(candidates);
        // Always keep the all-time favourite in the mix.
        var ordered = top.Take(1).Concat(candidates).Distinct().Take(MixSeeds * 2).ToList();
        var tracks = await ResolveHistoryTracks(ordered, ct);
        return tracks.Where(t => t.Access == "playable").Take(MixSeeds).ToList();
    }

    async Task RegenerateYourMix()
    {
        var api = Discovery() ?? throw new CatalogException("Your Mix needs the DIPlayer catalog server.");
        mixCancel?.Cancel();
        mixCancel = new();
        var ct = mixCancel.Token;
        SetStatus("Building a new mix…");
        var mix = await LoadYourMix(api, true, ct);
        ct.ThrowIfCancellationRequested();
        if (mix.Count == 0) { SetStatus("Play a few tracks first: Your Mix is built from what you listen to."); return; }
        var shelf = new DiscoverShelf("Your Mix", mix, null, "mix");
        int index = discoverShelves.FindIndex(s => s.Kind == "mix");
        if (index >= 0) discoverShelves[index] = shelf;
        else discoverShelves.Insert(discoverShelves.FindIndex(s => s.Kind == "history") + 1, shelf);
        if (view == "discover" && !discoverHistoryOpen)
        {
            var old = DiscoverShelves.Children.OfType<FrameworkElement>().FirstOrDefault(e => e.Tag is DiscoverShelf { Kind: "mix" });
            if (old == null) RenderDiscover();
            else
            {
                int position = DiscoverShelves.Children.IndexOf(old);
                var element = BuildShelf(shelf);
                DiscoverShelves.Children.RemoveAt(position);
                DiscoverShelves.Children.Insert(position, element);
                RevealShelf(element);
            }
        }
        SetStatus("");
    }

    UIElement BuildMixCard(DiscoverShelf shelf)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(18),
            Margin = new Thickness(0, 0, 0, 12),
            Background = new LinearGradientBrush(Color.FromRgb(0x7A, 0x33, 0x14), Color.FromRgb(0x1F, 0x1B, 0x33), 25),
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var collage = new System.Windows.Controls.Primitives.UniformGrid { Rows = 2, Columns = 2, Width = 152, Height = 152, Background = new SolidColorBrush(Color.FromRgb(0x25, 0x25, 0x25)), VerticalAlignment = VerticalAlignment.Center };
        UI.RoundedClip.SetRadius(collage, 10);
        foreach (var track in shelf.Tracks.Take(4))
            collage.Children.Add(new UI.Artwork { DecodeWidth = 152, Stretch = Stretch.UniformToFill, Url = track.Artwork?.Replace("-large.", "-t300x300.") });
        grid.Children.Add(collage);

        var info = new StackPanel { Margin = new Thickness(22, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock { Text = "MADE FOR YOU", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)) });
        info.Children.Add(new TextBlock { Text = "Your Mix", FontSize = 34, FontWeight = FontWeights.Bold, Foreground = Brushes.White, Margin = new Thickness(0, 2, 0, 4) });
        info.Children.Add(new TextBlock
        {
            Text = $"{shelf.Tracks.Count} tracks · {yourMixBasis ?? "Based on what you play"} · Updated daily",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromArgb(0xDD, 0xFF, 0xFF, 0xFF)),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 560,
            HorizontalAlignment = HorizontalAlignment.Left,
        });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
        var play = new Button { Content = UI.Symbols.Play, Width = 48, Height = 48, Margin = new Thickness(0), ToolTip = "Play Your Mix" };
        if (TryFindResource("RoundPlayButton") is Style round) play.Style = round;
        System.Windows.Automation.AutomationProperties.SetName(play, "Play Your Mix");
        play.Click += async (_, _) => await Guard(() => PlayShelf(shelf, 0));
        var shuffle = new Button { Content = "Shuffle", Padding = new Thickness(14, 8, 14, 8), Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        shuffle.Click += async (_, _) => await Guard(() =>
        {
            var order = shelf.Tracks.ToArray();
            Random.Shared.Shuffle(order);
            return PlayShelf(new DiscoverShelf(shelf.Title, [.. order], null, "mix"), 0);
        });
        var remix = new Button { Content = "New mix", Padding = new Thickness(14, 8, 14, 8), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Background = Brushes.Transparent, ToolTip = "Build a different mix now" };
        remix.Click += async (_, _) => await Guard(RegenerateYourMix);
        actions.Children.Add(play);
        actions.Children.Add(shuffle);
        actions.Children.Add(remix);
        info.Children.Add(actions);
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);
        card.Child = grid;
        return card;
    }

    // ---------- Genre / mood picker ----------

    const string GenreChipXaml = """
        <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="ToggleButton">
          <Setter Property="Foreground" Value="#DDDDDD" />
          <Setter Property="FontSize" Value="12" />
          <Setter Property="Padding" Value="14,6" />
          <Setter Property="Margin" Value="0,0,8,8" />
          <Setter Property="Cursor" Value="Hand" />
          <Setter Property="FocusVisualStyle" Value="{x:Null}" />
          <Setter Property="Template">
            <Setter.Value>
              <ControlTemplate TargetType="ToggleButton">
                <Border x:Name="Pill" Background="#1EFFFFFF" BorderBrush="#3A3A3A" BorderThickness="1" CornerRadius="15" Padding="{TemplateBinding Padding}">
                  <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center" />
                </Border>
                <ControlTemplate.Triggers>
                  <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Pill" Property="Background" Value="#33FFFFFF" /></Trigger>
                  <Trigger Property="IsChecked" Value="True"><Setter TargetName="Pill" Property="Background" Value="#F4F4F4" /><Setter TargetName="Pill" Property="BorderBrush" Value="#F4F4F4" /><Setter Property="Foreground" Value="#111111" /></Trigger>
                  <Trigger Property="IsKeyboardFocused" Value="True"><Setter TargetName="Pill" Property="BorderBrush" Value="White" /></Trigger>
                </ControlTemplate.Triggers>
              </ControlTemplate>
            </Setter.Value>
          </Setter>
        </Style>
        """;

    void InitDiscoverGenrePicker()
    {
        if (DiscoverShelves.Parent is not Panel host) return;
        discoverGenreBar = BuildGenrePicker();
        host.Children.Insert(host.Children.IndexOf(DiscoverShelves), discoverGenreBar);
        genreReloadTimer.Tick += async (_, _) =>
        {
            genreReloadTimer.Stop();
            if (view == "discover" && !discoverHistoryOpen && discoverShelves.Count > 0 && Discovery() != null)
                await Guard(() => LoadGenreShelves(4));
            else discoverLoaded = default; // reload on the next visit
        };
    }

    /// <summary>Picked genres/moods in picker order; empty means "random selection".</summary>
    string[] SelectedGenres()
    {
        var chosen = settings.ScGenres ?? Array.Empty<string>();
        return SoundCloudCatalog.Genres.Concat(DiscoverMoods).Where(g => chosen.Contains(g, StringComparer.OrdinalIgnoreCase)).ToArray();
    }

    FrameworkElement BuildGenrePicker()
    {
        Style? chipStyle = null;
        try { chipStyle = (Style)System.Windows.Markup.XamlReader.Parse(GenreChipXaml); }
        catch (System.Windows.Markup.XamlParseException) { }
        var selected = SelectedGenres().ToHashSet();
        var chips = new WrapPanel();
        foreach (string name in SoundCloudCatalog.Genres.Concat(DiscoverMoods))
        {
            bool mood = DiscoverMoods.Contains(name);
            if (name == DiscoverMoods[0])
                chips.Children.Add(new Border { Width = 1, Height = 20, Background = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44)), Margin = new Thickness(2, 5, 10, 13), VerticalAlignment = VerticalAlignment.Top });
            var chip = new System.Windows.Controls.Primitives.ToggleButton { Content = name, Tag = name, IsChecked = selected.Contains(name), ToolTip = mood ? $"Mood: {name}" : $"Genre: {name}" };
            if (chipStyle != null) chip.Style = chipStyle;
            else { chip.Margin = new Thickness(0, 0, 8, 8); chip.Padding = new Thickness(14, 6, 14, 6); }
            System.Windows.Automation.AutomationProperties.SetName(chip, mood ? $"{name} mood" : $"{name} genre");
            chip.Checked += (_, _) => GenreSelectionChanged(chips);
            chip.Unchecked += (_, _) => GenreSelectionChanged(chips);
            chips.Children.Add(chip);
        }
        discoverGenreHint = new TextBlock { FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(0x99, 0x99, 0x99)), Margin = new Thickness(2, 0, 0, 0), TextWrapping = TextWrapping.Wrap };
        UpdateGenreHint(selected.Count);
        var bar = new StackPanel { Margin = new Thickness(0, 0, 0, 20) };
        bar.Children.Add(chips);
        bar.Children.Add(discoverGenreHint);
        return bar;
    }

    void GenreSelectionChanged(Panel chips)
    {
        var picked = chips.Children.OfType<System.Windows.Controls.Primitives.ToggleButton>().Where(c => c.IsChecked == true).Select(c => c.Tag as string).OfType<string>().ToArray();
        settings.ScGenres = picked;
        if (DiagnosticLibraryDirectory() == null)
        {
            try { settings.Save(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        UpdateGenreHint(picked.Length);
        genreReloadTimer.Stop();
        genreReloadTimer.Start();
    }

    void UpdateGenreHint(int count)
    {
        if (discoverGenreHint == null) return;
        discoverGenreHint.Text = count == 0 ? "Pick genres and moods for the shelves below. Nothing picked: a random selection."
            : count > MaxGenreShelves ? $"{count} picked · showing the first {MaxGenreShelves}"
            : $"{count} picked";
    }

    /// <summary>(Re)loads only the genre shelves: the picked genres, or a random handful when none are picked.</summary>
    async Task LoadGenreShelves(int fallbackCount)
    {
        genreCancel?.Cancel();
        genreCancel = new();
        var ct = genreCancel.Token;
        if (Discovery() is not { } api) return;
        discoverShelves.RemoveAll(s => s.Kind == "genre");
        foreach (var element in DiscoverShelves.Children.OfType<FrameworkElement>().Where(e => e.Tag is DiscoverShelf { Kind: "genre" }).ToList())
            DiscoverShelves.Children.Remove(element);
        string[] picked = SelectedGenres();
        var genres = picked.Length > 0 ? picked.Take(MaxGenreShelves) : SoundCloudCatalog.Genres.OrderBy(_ => Random.Shared.Next()).Take(fallbackCount);
        foreach (string genre in genres.ToList())
            await AddShelf(genre, () => api.Genre(genre, null, ct), ct, null, "genre");
    }

    // ---------- Full history page ----------

    void CloseHistoryPage()
    {
        historyCancel?.Cancel();
        discoverHistoryOpen = false;
        if (discoverGenreBar != null) discoverGenreBar.Visibility = Visibility.Visible;
    }

    async Task ShowHistoryPage()
    {
        historyCancel?.Cancel();
        historyCancel = new();
        var ct = historyCancel.Token;
        discoverHistoryOpen = true;
        if (discoverGenreBar != null) discoverGenreBar.Visibility = Visibility.Collapsed;
        DiscoverShelves.Children.Clear();
        DiscoverScroll.ScrollToTop();

        DiscoverShelf? historyShelf = null;
        var page = new StackPanel();
        var back = new Button { Content = "‹  Back to Discover", Background = Brushes.Transparent, Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(-8, 0, 0, 8), HorizontalAlignment = HorizontalAlignment.Left };
        back.Click += (_, _) => { RenderDiscover(); DiscoverScroll.ScrollToTop(); };
        page.Children.Add(back);
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var clear = new Button { Content = "Clear history", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(8, 0, 0, 0), Background = Brushes.Transparent };
        clear.Click += (_, _) => ClearListeningHistory();
        DockPanel.SetDock(clear, Dock.Right);
        var playAll = new Button { Content = "Play all", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(8, 0, 0, 0), IsEnabled = false };
        playAll.Click += async (_, _) => { if (historyShelf is { Tracks.Count: > 0 } shelf) await Guard(() => PlayShelf(shelf, 0)); };
        DockPanel.SetDock(playAll, Dock.Right);
        header.Children.Add(clear);
        header.Children.Add(playAll);
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = "Listening history", FontSize = 24, FontWeight = FontWeights.Bold });
        titles.Children.Add(new TextBlock { Text = $"{scHistory.Count} tracks · {scHistory.TotalPlays} plays · stored only on this PC", FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(0xAA, 0xAA, 0xAA)), Margin = new Thickness(0, 4, 0, 0) });
        header.Children.Add(titles);
        page.Children.Add(header);
        var placeholder = new TextBlock { Text = "Loading…", Foreground = new SolidColorBrush(Color.FromRgb(0xAA, 0xAA, 0xAA)), Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        var list = new StackPanel();
        list.Children.Add(placeholder);
        page.Children.Add(list);
        DiscoverShelves.Children.Add(page);
        RevealShelf(page);

        var entries = scHistory.Recent(HistoryPageSize);
        if (entries.Count == 0) { placeholder.Text = "Nothing here yet. SoundCloud tracks you play show up here."; return; }
        List<Track> tracks;
        try { tracks = await ResolveHistoryTracks(entries.Select(e => e.Id).ToList(), ct); }
        catch (Exception e) when (e is CatalogException or HttpRequestException) { if (!ct.IsCancellationRequested) placeholder.Text = "Could not load track details. Try again later."; return; }
        if (ct.IsCancellationRequested || !discoverHistoryOpen) return;
        var playable = tracks.Where(t => t.Access == "playable").ToList();
        historyShelf = new DiscoverShelf("Listening history", playable, null, "history");
        list.Children.Clear();
        if (playable.Count == 0) { placeholder.Text = "None of these tracks can be played right now."; list.Children.Add(placeholder); return; }
        for (int i = 0; i < playable.Count; i++) list.Children.Add(BuildHistoryRow(historyShelf, i, scHistory.Find(playable[i].Id)));
        playAll.IsEnabled = true;
    }

    UIElement BuildHistoryRow(DiscoverShelf shelf, int index, ListeningHistory.Entry? entry)
    {
        var track = shelf.Tracks[index];
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var cover = new Grid { Width = 44, Height = 44, Background = new SolidColorBrush(Color.FromRgb(0x25, 0x25, 0x25)) };
        UI.RoundedClip.SetRadius(cover, 6);
        cover.Children.Add(new TextBlock { Text = UI.Symbols.Music, FontFamily = UI.Symbols.Font, FontSize = 16, Foreground = Brushes.Gray, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        cover.Children.Add(new UI.Artwork { DecodeWidth = 88, Stretch = Stretch.UniformToFill, Url = track.Artwork });
        grid.Children.Add(cover);
        var text = new StackPanel { Margin = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = track.Title, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock { Text = track.Artist, FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(0xAA, 0xAA, 0xAA)), TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        var meta = new TextBlock
        {
            Text = entry == null ? track.Duration : $"{(entry.Plays == 1 ? "1 play" : $"{entry.Plays} plays")} · {PlayedAgo(entry.LastPlayed)}",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x99, 0x99, 0x99)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(meta, 2);
        grid.Children.Add(meta);
        var row = new Button { Content = grid, Background = Brushes.Transparent, Padding = new Thickness(6), Margin = new Thickness(0, 0, 0, 2), HorizontalContentAlignment = HorizontalAlignment.Stretch, Cursor = Cursors.Hand, ToolTip = $"{track.Title}\n{track.Artist}" };
        System.Windows.Automation.AutomationProperties.SetName(row, track.Title);
        row.Click += async (_, _) => await Guard(() => PlayShelf(shelf, index));
        var menu = new ContextMenu();
        menu.Items.Add(CreateMenuItem("Play", async () => await Guard(() => PlayShelf(shelf, index))));
        menu.Items.Add(CreateMenuItem("Add to queue", () => { queue.Tracks.Add(track); store.SaveQueue(queue.Tracks); SyncMiniPlayer(); SetStatus("Added to queue"); }));
        menu.Items.Add(CreateMenuItem("Start radio", async () => await Guard(() => StartRadio(track))));
        menu.Items.Add(CreateMenuItem("Remove from history", () =>
        {
            if (scHistory.Remove(track.Id)) scHistory.Save();
            if (row.Parent is Panel parent) parent.Children.Remove(row);
            int recent = discoverShelves.FindIndex(s => s.Kind == "history");
            if (recent >= 0)
            {
                var remaining = discoverShelves[recent].Tracks.Where(t => t.Id != track.Id).ToList();
                if (remaining.Count == 0) discoverShelves.RemoveAt(recent);
                else discoverShelves[recent] = discoverShelves[recent] with { Tracks = remaining };
            }
        }));
        row.ContextMenu = menu;
        return row;
    }

    void ClearListeningHistory()
    {
        if (scHistory.Count == 0) return;
        if (System.Windows.MessageBox.Show(this, "Clear your SoundCloud listening history and today's mix? This cannot be undone.", "DIPlayer", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        scHistory.Clear();
        scHistory.Save();
        yourMix = null; yourMixDay = null; yourMixBasis = null;
        discoverShelves.RemoveAll(s => s.Kind is "history" or "mix");
        RenderDiscover();
        SetStatus("Listening history cleared");
    }

    static string PlayedAgo(DateTimeOffset when)
    {
        var age = DateTimeOffset.UtcNow - when;
        if (age < TimeSpan.FromMinutes(1)) return "just now";
        if (age < TimeSpan.FromHours(1)) return $"{(int)age.TotalMinutes} min ago";
        if (age < TimeSpan.FromDays(1)) return $"{(int)age.TotalHours} h ago";
        if (age < TimeSpan.FromDays(7)) return (int)age.TotalDays == 1 ? "yesterday" : $"{(int)age.TotalDays} days ago";
        return when.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture);
    }
}
