using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DIPlayer;

/// <summary>
/// Frutiger Aero mode: sky photo, glass title band, a two-card glass sidebar, glass content,
/// a playlist header with a glossy green play orb, a numbered track table and a full-width glossy
/// player whose progress bar sits under the transport. Everything is reverted when switched off.
/// </summary>
public partial class MainWindow
{
    const double AeroSidebarWidth = 262;
    readonly ObservableCollection<PlaylistCard> aeroPlaylists = [];
    readonly Dictionary<FrameworkElement, Thickness> aeroMargins = [];
    readonly Dictionary<(DependencyObject, DependencyProperty), object> aeroOriginals = [];
    bool aeroApplied;
    bool? aeroSidebarYouTube;

    double FooterHeight(bool compact) => settings.AeroTheme ? compact ? 136 : 104 : compact ? 112 : 76;

    void ToggleAeroTheme(object sender, RoutedEventArgs e)
    {
        settings.AeroTheme = !settings.AeroTheme;
        ApplyAeroTheme();
        if (DiagnosticLibraryDirectory() == null) _ = Guard(() => { settings.Save(); return Task.CompletedTask; });
    }

    /// <summary>Sets a value while remembering the original, so switching the theme off restores it exactly.</summary>
    void AeroSet(DependencyObject target, DependencyProperty property, object value)
    {
        var key = (target, property);
        if (!aeroOriginals.ContainsKey(key)) aeroOriginals[key] = target.ReadLocalValue(property);
        target.SetValue(property, value);
    }

    void AeroRestore()
    {
        foreach (var ((target, property), original) in aeroOriginals)
        {
            if (original == DependencyProperty.UnsetValue) target.ClearValue(property);
            else target.SetValue(property, original);
        }
        aeroOriginals.Clear();
    }

    void ApplyAeroTheme()
    {
        bool on = settings.AeroTheme;
        // Layout values are layered over the palette: applied after it, and undone before it,
        // so each layer restores exactly what it replaced.
        if (on) UI.AeroPalette.SetActive(true, Application.Current.Windows.OfType<Window>());
        AeroToggle.Tag = YouTubeAeroToggle.Tag = on ? "on" : null;
        if (on != aeroApplied)
        {
            aeroApplied = on;
            if (on) ApplyAeroLayout(); else RemoveAeroLayout();
        }
        if (!on) UI.AeroPalette.SetActive(false, Application.Current.Windows.OfType<Window>());
        PlayerRow.Height = new GridLength(FooterHeight(compactLayout == true));
        UpdatePlaylistLayout();
        ApplyLibraryView();
        RefreshAeroSidebar();
        SyncPlaybackModes();
        miniPlayer?.ApplyAero(on, (Style)FindResource("AeroPlayOrb"));
        SyncWallpaper();
    }

    void ApplyAeroLayout()
    {
        RailColumn.Width = new GridLength(AeroSidebarWidth);
        RailBorder.Visibility = Visibility.Collapsed;
        AeroSet(BrandTitle, OpacityProperty, 0d);
        AeroSet(BrandLogo, OpacityProperty, 0d);
        AeroSidebar.Visibility = AeroMascot.Visibility = AeroTopBand.Visibility = AeroContentGlass.Visibility
            = AeroFooterGlass.Visibility = AeroBackdrop.Visibility = Visibility.Visible;
        WallpaperShade.Background = new SolidColorBrush(Color.FromArgb(0x0C, 0x00, 0x30, 0x70));

        // Window chrome in the Windows 7 style.
        AeroSet(CaptionMinimize, StyleProperty, FindResource("AeroCaptionButton"));
        AeroSet(MaximizeButton, StyleProperty, FindResource("AeroCaptionButton"));
        AeroSet(CaptionClose, StyleProperty, FindResource("AeroCloseButton"));

        // Panels in the content row get breathing room inside the glass.
        if (WindowFrame.Child is Grid root)
            foreach (UIElement child in root.Children)
                if (child is FrameworkElement element && Grid.GetColumn(element) == 1 && Grid.GetRow(element) == 2 && !ReferenceEquals(element, AeroContentGlass))
                    ShiftMargin(element, new Thickness(0, 16, 0, 6));

        // The player spans the full window width, under both the sidebar and the content.
        AeroSet(NativePlayer, Grid.ColumnProperty, 0);
        AeroSet(NativePlayer, Grid.ColumnSpanProperty, 2);
        AeroSet(NativePlayer, MarginProperty, new Thickness(16, 0, 16, 10));
        AeroSet(YouTubeNativePanel, Grid.ColumnProperty, 0);
        AeroSet(YouTubeNativePanel, Grid.ColumnSpanProperty, 2);
        AeroSet(YouTubeNativePanel, MarginProperty, new Thickness(10, 0, 20, 10));
        foreach (UIElement child in YouTubeNativePanel.Children)
        {
            if (child is not FrameworkElement element) continue;
            int row = Grid.GetRow(element);
            ShiftMargin(element, row >= 3 ? new Thickness(6, 0, 0, 0)
                : row == 0 ? new Thickness(AeroSidebarWidth + 10, 13, 0, 30)
                : row == 2 ? new Thickness(AeroSidebarWidth + 10, 0, 0, 14)
                : new Thickness(AeroSidebarWidth + 10, 0, 0, 0));
        }
        // The YouTube footer fills the same glass bar as the SoundCloud one.
        AeroSet(YouTubePlayerSurface, HeightProperty, FooterHeight(false) - 10);

        StyleFooter(PositionSlider, AeroSeekSlot, AeroSeekRow, Transport, PlayPause, VolumeSlider, PlayerExtras, NativePlayer);
        StyleFooter(YouTubePosition, YouTubeAeroSeekSlot, YouTubeAeroSeekRow, YouTubeTransport, YouTubePlay, YouTubeVolume, YouTubeFooterDetails, YouTubePlayerSurface);
        // Shuffle and repeat flank the transport, as in the classic layout.
        AeroMove(ShuffleButton, Transport, 0);
        AeroMove(RepeatButton, Transport, Transport.Children.Count);
        AeroMove(YouTubeShuffle, YouTubeTransport, 0);
        AeroMove(YouTubeRepeat, YouTubeTransport, YouTubeTransport.Children.Count);
        AeroSet(ControlsColumn, ColumnDefinition.WidthProperty, new GridLength(250));
        AeroSet(YouTubeFooter.ColumnDefinitions[1], ColumnDefinition.WidthProperty, new GridLength(250));

        // Track table with row numbers and a playing highlight.
        aeroTrackTemplate ??= Tracks.ItemTemplate;
        Tracks.ItemTemplate = (DataTemplate)FindResource("AeroTrackTemplate");
        Tracks.AlternationCount = 100000;

        // Collection pages: the glossy green orb and round glass actions.
        AeroSet(YouTubeCollectionPlay, StyleProperty, FindResource("AeroGreenOrb"));
        AeroSet(YouTubeCollectionShare, StyleProperty, FindResource("AeroGlassCircle"));
        AeroSet(YouTubeCollectionMenuButton, StyleProperty, FindResource("AeroGlassCircle"));
        AeroSet(YouTubeCollectionTitle, TextBlock.FontSizeProperty, 42d);
        AeroSet(YouTubeCollectionKind, VisibilityProperty, Visibility.Visible);

        // Search fields become glossy glass capsules; back buttons become round glass pills.
        var fieldFill = FindResource("AeroFieldFill");
        var fieldStroke = new SolidColorBrush(Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF));
        fieldStroke.Freeze();
        foreach (var field in new[] { SearchHeader.Children.OfType<Border>().FirstOrDefault(), LogicalAncestor<Border>(YouTubeSearch) })
        {
            if (field == null) continue;
            AeroSet(field, Border.BackgroundProperty, fieldFill);
            AeroSet(field, Border.BorderBrushProperty, fieldStroke);
            AeroSet(field, Border.CornerRadiusProperty, new CornerRadius(18));
        }
        AeroSet(SearchBox, ForegroundProperty, Brushes.White);
        AeroSet(YouTubeSearch, ForegroundProperty, Brushes.White);
        AeroSet(PlaylistBack, StyleProperty, FindResource("AeroGlassPill"));
        AeroSet(YouTubeBackButton, StyleProperty, FindResource("AeroGlassPill"));
        AeroSet(YouTubeBackButton, PaddingProperty, new Thickness(0));
        AeroSet(YouTubeBackButton, WidthProperty, 34d);

        // Window buttons sit fully inside the rounded corner; the service switch becomes a glossy pill.
        AeroSet(CaptionButtons, MarginProperty, new Thickness(0, 11, 8, 0));
        AeroSet(HeaderModeSwitch, StyleProperty, FindResource("AeroServiceSwitch"));
        AeroSet(YouTubeModeSwitch, StyleProperty, FindResource("AeroServiceSwitch"));

        // Larger glossy artwork in the player, centred with the title and like button.
        foreach (var (art, info) in new (FrameworkElement Art, Grid Info)[] { (NowArtwork, TrackInfo), (YouTubeNowArtwork, YouTubeNowInfo) })
        {
            var frame = LogicalAncestor<Border>(art);
            if (frame != null)
            {
                AeroSet(frame, WidthProperty, 60d); AeroSet(frame, HeightProperty, 60d);
                AeroSet(frame, Border.CornerRadiusProperty, new CornerRadius(8));
                AeroSet(frame, UI.RoundedClip.RadiusProperty, 8d);
                AeroSet(frame, Border.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(0xD0, 0xFF, 0xFF, 0xFF)));
                AeroSet(frame, Border.BorderThicknessProperty, new Thickness(1.5));
                AeroSet(frame, Border.BackgroundProperty, FindResource("AeroGlassShine"));
            }
            AeroSet(art, WidthProperty, 60d); AeroSet(art, HeightProperty, 60d);
            AeroSet(info.ColumnDefinitions[0], ColumnDefinition.WidthProperty, new GridLength(74));
        }
        AeroSet(PlayerLayout, MarginProperty, new Thickness(16, 8, 12, 8));
        AeroSet(YouTubeFooter, MarginProperty, new Thickness(12, 8, 10, 8));
        AeroSet(YouTubeFooter.RowDefinitions[0], RowDefinition.HeightProperty, new GridLength(1, GridUnitType.Star));

        // Context menus become light Windows 7 glass; the track screen gets a deep-blue base.
        aeroMenuStyles ??= (Resources["TrackContextMenu"], Resources["TrackContextMenuItem"]);
        Resources["TrackContextMenu"] = Resources["AeroTrackContextMenu"];
        Resources["TrackContextMenuItem"] = Resources["AeroTrackContextMenuItem"];
        var deepSky = new LinearGradientBrush(Color.FromRgb(0x0A, 0x2E, 0x62), Color.FromRgb(0x1E, 0x6C, 0xBE), 90);
        deepSky.Freeze();
        AeroSet(LyricsBase, Panel.BackgroundProperty, deepSky);
        AeroSet(LyricsDim, Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(0x38, 0x04, 0x18, 0x38)));

        LoadAeroPhoto();
        aeroSidebarYouTube = null;
        RefreshAeroSidebar();
    }

    DataTemplate? aeroTrackTemplate;
    (object Menu, object Item)? aeroMenuStyles;

    static T? LogicalAncestor<T>(FrameworkElement start) where T : class
    {
        for (var node = start.Parent; node != null; node = (node as FrameworkElement)?.Parent)
            if (node is T match) return match;
        return null;
    }

    void RemoveAeroLayout()
    {
        RailColumn.Width = new GridLength(64);
        RailBorder.Visibility = Visibility.Visible;
        AeroSidebar.Visibility = AeroMascot.Visibility = AeroTopBand.Visibility = AeroContentGlass.Visibility
            = AeroFooterGlass.Visibility = AeroBackdrop.Visibility = Visibility.Collapsed;
        WallpaperShade.Background = new SolidColorBrush(Color.FromArgb(0x64, 0, 0, 0));
        foreach (var (element, margin) in aeroMargins) element.Margin = margin;
        aeroMargins.Clear();
        foreach (var (element, (parent, index)) in Enumerable.Reverse(aeroMoves))
        {
            ((element as FrameworkElement)?.Parent as Panel)?.Children.Remove(element);
            parent.Children.Insert(Math.Min(index, parent.Children.Count), element);
        }
        aeroMoves.Clear();
        UnstyleFooter(PositionSlider, AeroSeekSlot, AeroSeekRow, NativePlayer);
        UnstyleFooter(YouTubePosition, YouTubeAeroSeekSlot, YouTubeAeroSeekRow, YouTubePlayerSurface);
        AeroRestore();
        if (aeroMenuStyles is var (menu, item)) { Resources["TrackContextMenu"] = menu; Resources["TrackContextMenuItem"] = item; }
        if (aeroTrackTemplate != null) Tracks.ItemTemplate = aeroTrackTemplate;
        Tracks.AlternationCount = 0;
    }

    readonly List<(UIElement Element, (Panel Parent, int Index) Origin)> aeroMoves = [];
    void AeroMove(UIElement element, Panel target, int index)
    {
        if (element is not FrameworkElement { Parent: Panel parent } || ReferenceEquals(parent, target)) return;
        aeroMoves.Add((element, (parent, parent.Children.IndexOf(element))));
        parent.Children.Remove(element);
        target.Children.Insert(Math.Min(index, target.Children.Count), element);
    }

    void ShiftMargin(FrameworkElement element, Thickness delta)
    {
        if (!aeroMargins.TryGetValue(element, out var original)) aeroMargins[element] = original = element.Margin;
        element.Margin = new Thickness(original.Left + delta.Left, original.Top + delta.Top, original.Right + delta.Right, original.Bottom + delta.Bottom);
    }

    /// <summary>Moves the seek bar under the transport, between elapsed and total time, and swaps in glossy controls.</summary>
    void StyleFooter(Slider seek, Border slot, Grid seekRow, FrameworkElement transport, Button play, Slider volume, Panel extras, Border surface)
    {
        if (seek.Parent is Panel host && slot.Child == null) { host.Children.Remove(seek); slot.Child = seek; }
        seekRow.Visibility = Visibility.Visible;
        AeroSet(seek, StyleProperty, FindResource("AeroSeekSlider"));
        AeroSet(seek, VerticalAlignmentProperty, VerticalAlignment.Center);
        AeroSet(volume, StyleProperty, FindResource("AeroSeekSlider"));
        AeroSet(volume, WidthProperty, 92d);
        AeroSet(play, StyleProperty, FindResource("AeroPlayOrb"));
        AeroSet(transport, VerticalAlignmentProperty, VerticalAlignment.Top);
        AeroSet(transport, MarginProperty, new Thickness(0, -3, 0, 0));
        AeroSet(extras, Panel.BackgroundProperty, Brushes.Transparent);
        if (surface.Child is Panel grid)
            foreach (var fill in grid.Children.OfType<UI.PlaybackFill>()) AeroSet(fill, VisibilityProperty, Visibility.Collapsed);
    }

    static void UnstyleFooter(Slider seek, Border slot, Grid seekRow, Border surface)
    {
        seekRow.Visibility = Visibility.Collapsed;
        if (!ReferenceEquals(slot.Child, seek) || surface.Child is not Panel grid) return;
        slot.Child = null;
        // Back to its original place: directly above the time label, under the controls.
        int index = grid.Children.IndexOf(seekRow);
        grid.Children.Insert(Math.Max(0, index), seek);
    }

    /// <summary>Called whenever the view changes; keeps the sidebar and collection labels in step.</summary>
    void SyncAeroChrome()
    {
        if (!settings.AeroTheme) return;
        if (aeroSidebarYouTube != browserMode) RefreshAeroSidebar();
        YouTubeCollectionKind.Text = youtubeCollection?.Kind switch { "Album" => "Album", "Artist" => "Artist", null => "", _ => "Playlist" };
    }

    void RefreshAeroSidebar()
    {
        if (!settings.AeroTheme || AeroPlaylists == null) return;
        aeroSidebarYouTube = browserMode;
        aeroPlaylists.Clear();
        if (browserMode)
        {
            aeroPlaylists.Add(new("yt:likes", "Liked music", -1, null, null, null, null));
            aeroPlaylists.Add(new("yt:library", "Library", -1, null, null, null, null));
            aeroPlaylists.Add(new("yt:home", "Recommended for you", -1, null, null, null, null));
        }
        else foreach (var header in store.Playlists(settings.OldestPlaylistsFirst)) aeroPlaylists.Add(MakeCard(header));
        AeroPlaylists.ItemsSource ??= aeroPlaylists;
    }

    void OpenAeroPlaylist(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject source) return;
        if (ItemsControl.ContainerFromElement(AeroPlaylists, source) is not ListBoxItem { Content: PlaylistCard card }) return;
        SettingsPanel.Visibility = Visibility.Collapsed;
        switch (card.Id)
        {
            case "yt:likes": YouTubeLikesClick(sender, e); break;
            case "yt:library": YouTubeLibraryClick(sender, e); break;
            case "yt:home": HomeView(sender, e); break;
            default: OpenLocalPlaylist(card.Id); break;
        }
    }

    void AeroShowAll(object sender, RoutedEventArgs e)
    {
        if (browserMode) YouTubeLibraryClick(sender, e);
        else LibraryView(sender, e);
    }

    async Task VerifyAeroTheme(string directory, bool youtube)
    {
        foreach (var name in new[] { "Chill Vibes", "Workout", "2000s Hits", "Summer Drive", "Focus Flow" })
            if (!store.Playlists().Any(p => p.Name == name)) store.Create(name);
        settings.AeroTheme = true;
        ApplyAeroTheme();
        ShowLibraryOverview();
        await Task.Delay(600); UpdateLayout();
        CheckInteraction(AeroSidebar.IsVisible && aeroPlaylists.Count >= 4, "Aero sidebar did not list playlists");
        Capture(Path.Combine(directory, "aero-library.png"));
        var chill = store.Playlists().First(p => p.Name == "Chill Vibes");
        if (chill.Count == 0)
            store.Add(chill.Id, Enumerable.Range(1, 4).Select(i => new DIPlayer.Core.Track($"aero-{i}", $"Fixture song {i}", "Fixture artist", 200000 + i * 1000, null, "https://soundcloud.com/fixture/" + i, "playable")));
        OpenLocalPlaylist(chill.Id);
        await Task.Delay(600); UpdateLayout();
        CheckInteraction(AeroPlaylistHeader.IsVisible && AeroSeekSlot.Child == PositionSlider, "Aero playlist header or footer missing");
        Capture(Path.Combine(directory, "aero-playlist.png"));
        if (Tracks.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem first)
        {
            var menu = BuildTrackMenu(first);
            first.ContextMenu = menu; menu.PlacementTarget = first; menu.IsOpen = true;
            await Task.Delay(500); menu.UpdateLayout();
            var shot = new RenderTargetBitmap(Math.Max(1, (int)Math.Ceiling(menu.ActualWidth)), Math.Max(1, (int)Math.Ceiling(menu.ActualHeight)), 96, 96, PixelFormats.Pbgra32);
            shot.Render(menu);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(shot));
            using (var file = File.Create(Path.Combine(directory, "aero-track-menu.png"))) encoder.Save(file);
            menu.IsOpen = false;
        }
        var motion = new System.Text.StringBuilder($"motion active={PlayerMotionActive}\n");
        ToggleYouTubeLyrics(this, new RoutedEventArgs());
        await Task.Delay(90);
        motion.AppendLine($"opening 90ms genie={genieT:F2} view={GenieView.Visibility}");
        await Task.Delay(800); UpdateLayout();
        Capture(Path.Combine(directory, "aero-track-screen.png"));
        ToggleYouTubeLyrics(this, new RoutedEventArgs());
        await Task.Delay(260); UpdateLayout();
        motion.AppendLine($"closing 260ms genie={genieT:F2} view={GenieView.Visibility} opacity={YouTubeLyricsOverlay.Opacity:F2}");
        Capture(Path.Combine(directory, "aero-track-closing.png"));
        await Task.Delay(420);
        motion.AppendLine($"landing footer y={(NativePlayer.RenderTransform as TranslateTransform)?.Y:F1} overlay={YouTubeLyricsOverlay.Visibility}");
        await Task.Delay(700);
        var frames = new List<TimeSpan>();
        EventHandler onFrame = (_, e) => frames.Add(((RenderingEventArgs)e).RenderingTime);
        CompositionTarget.Rendering += onFrame;
        ToggleYouTubeLyrics(this, new RoutedEventArgs());
        await Task.Delay(1000);
        CompositionTarget.Rendering -= onFrame;
        var openGaps = frames.Distinct().Zip(frames.Distinct().Skip(1), (a, b) => (b - a).TotalMilliseconds).ToArray();
        if (openGaps.Length > 0) motion.AppendLine($"open frames={openGaps.Length + 1} avg={openGaps.Average():F1}ms max={openGaps.Max():F1}ms over33ms={openGaps.Count(g => g > 33)} first={openGaps[0]:F0}ms");
        frames.Clear();
        CompositionTarget.Rendering += onFrame;
        ToggleYouTubeLyrics(this, new RoutedEventArgs());
        await Task.Delay(1200);
        CompositionTarget.Rendering -= onFrame;
        var gaps = frames.Distinct().Zip(frames.Distinct().Skip(1), (a, b) => (b - a).TotalMilliseconds).ToArray();
        if (gaps.Length > 0) motion.AppendLine($"close+bounce frames={gaps.Length + 1} avg={gaps.Average():F1}ms max={gaps.Max():F1}ms over33ms={gaps.Count(g => g > 33)}");
        var mini = new MiniPlayer(_ => Task.CompletedTask, () => { }, () => { });
        mini.ApplyAero(true, (Style)FindResource("AeroPlayOrb"));
        mini.Left = 100; mini.Top = 100; mini.Show();
        mini.Update(new DIPlayer.Core.Track("m", "TORE UP", "Don Toliver", 1000, null, "https://soundcloud.com/x", "playable"), true, true, true);
        await Task.Delay(500); mini.UpdateLayout();
        var miniShot = new RenderTargetBitmap((int)mini.ActualWidth, (int)mini.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        miniShot.Render((Visual)mini.Content);
        var miniPng = new PngBitmapEncoder(); miniPng.Frames.Add(BitmapFrame.Create(miniShot));
        using (var file = File.Create(Path.Combine(directory, "aero-mini.png"))) miniPng.Save(file);
        mini.Close();
        motion.AppendLine($"settled footer y={(NativePlayer.RenderTransform as TranslateTransform)?.Y:F1} genie={genieT:F2} view={GenieView.Visibility}");
        File.WriteAllText(Path.Combine(directory, "aero-motion.txt"), motion.ToString());
        if (youtube)
        {
            await ApplyBrowserMode(true);
            await Task.Delay(4000); UpdateLayout();
            Capture(Path.Combine(directory, "aero-youtube.png"));
            await ApplyBrowserMode(false);
        }
        settings.AeroTheme = false;
        ApplyAeroTheme();
        ShowLibraryOverview();
        await Task.Delay(400); UpdateLayout();
        CheckInteraction(!AeroSidebar.IsVisible && RailBorder.IsVisible && PositionSlider.Parent != AeroSeekSlot, "Aero theme did not switch off");
        Capture(Path.Combine(directory, "aero-off.png"));
        OpenLocalPlaylist(chill.Id);
        await Task.Delay(600); UpdateLayout();
        Capture(Path.Combine(directory, "dark-playlist.png"));
    }

    /// <summary>A user photo next to the EXE overrides the built-in one; the drawn hills are the last fallback.</summary>
    void LoadAeroPhoto()
    {
        if (AeroBackdropPhoto.Source != null) return;
        var sources = new[] { "aero-background.jpg", "aero-background.png" }
            .Select(name => Path.Combine(AppContext.BaseDirectory, "Assets", name)).Where(File.Exists)
            .Select(path => new Uri(path))
            .Append(new Uri("pack://application:,,,/Assets/aero-background.jpg"));
        foreach (var uri in sources)
        {
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.UriSource = uri;
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.EndInit();
                image.Freeze();
                AeroBackdropPhoto.Source = image;
                AeroDrawnHills.Visibility = Visibility.Collapsed;
                return;
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException or InvalidOperationException) { }
        }
    }
}
