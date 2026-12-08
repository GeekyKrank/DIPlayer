using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using DIPlayer.Core;

namespace DIPlayer;

// Apple Music-style album / playlist page for SoundCloud sets: big cover on a blurred backdrop,
// title, artist, meta line, actions and a numbered track list. View name: "album".
public partial class MainWindow
{
    sealed record ScAlbumRow(Track Track, Button Button, TextBlock Number, TextBlock Glyph, TextBlock Title, TextBlock Artist);

    const int ScAlbumTrackCap = 500;
    const double ScAlbumCompactWidth = 700;
    const double ScAlbumDescriptionLine = 18;

    CancellationTokenSource? scAlbumCancel;
    Task scAlbumLoad = Task.CompletedTask;
    readonly List<Track> scAlbumTracks = [];
    readonly List<ScAlbumRow> scAlbumRows = [];
    PlaylistDetails? scAlbumDetails;
    string scAlbumId = "", scAlbumTitle = "";
    string? scAlbumArtistName, scAlbumArtistId, scAlbumSavedId;
    bool scAlbumComplete, scAlbumDescriptionExpanded, scAlbumSaving;

    Grid scAlbumBackdrop = null!;
    UI.Artwork scAlbumBackdropArt = null!, scAlbumCoverArt = null!;
    ScrollViewer scAlbumScroll = null!;
    Grid scAlbumHeader = null!;
    Border scAlbumCoverFrame = null!;
    StackPanel scAlbumInfo = null!, scAlbumList = null!;
    TextBlock scAlbumKind = null!, scAlbumTitleText = null!, scAlbumArtistText = null!, scAlbumMeta = null!, scAlbumDescription = null!, scAlbumStatus = null!, scAlbumFooter = null!;
    Button scAlbumMore = null!, scAlbumPlay = null!, scAlbumShuffle = null!, scAlbumAdd = null!, scAlbumShare = null!;
    WrapPanel scAlbumButtons = null!;

    static readonly Brush ScAlbumDim = ScAlbumFrozen(new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A)));
    static readonly Brush ScAlbumSeparator = ScAlbumFrozen(new SolidColorBrush(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)));
    static Brush ScAlbumFrozen(SolidColorBrush brush) { brush.Freeze(); return brush; }
    Brush ScAlbumAccent => TryFindResource("Accent") as Brush ?? Brushes.White;

    partial void InitScAlbumPage()
    {
        BuildScAlbumPage();
        scPanels["album"] = ScAlbumPanel;
        // Leaving the page back to search: bring the artist / playlist chips back.
        ScAlbumPanel.IsVisibleChanged += (_, _) =>
        {
            if (!ScAlbumPanel.IsVisible && view == "search" && SearchExtras.Children.Count > 0) SearchExtras.Visibility = Visibility.Visible;
        };
        ScTrackStarted += _ => ScAlbumSyncRows();
    }

    /// <summary>Opens the Apple Music-style page of a SoundCloud album or playlist.</summary>
    async Task OpenPlaylistPage(string playlistId, string title)
    {
        scAlbumCancel?.Cancel();
        var cancel = new CancellationTokenSource();
        scAlbumCancel = cancel;
        var ct = cancel.Token;
        scAlbumId = playlistId; scAlbumTitle = title;
        scAlbumDetails = null; scAlbumArtistName = null; scAlbumArtistId = null; scAlbumSavedId = null;
        scAlbumComplete = false; scAlbumDescriptionExpanded = false;
        scAlbumTracks.Clear(); scAlbumRows.Clear(); scAlbumList.Children.Clear();
        scAlbumStatus.Text = "Loading…"; scAlbumStatus.Visibility = Visibility.Visible;
        scAlbumFooter.Text = "";
        SetScAlbumAddState(false);
        ScAlbumRenderHeader();
        ScNavigate("album");
        scAlbumScroll.ScrollToTop();
        ApplyScAlbumLayout(ScAlbumPanel.ActualWidth);

        var tracks = ScAlbumLoadTracks(playlistId, ct);
        scAlbumLoad = tracks;
        await Task.WhenAll(ScAlbumLoadDetails(playlistId, ct), tracks);
    }

    async Task ScAlbumLoadDetails(string playlistId, CancellationToken ct)
    {
        if (ScExtras() is not { } extras) return;
        try
        {
            var details = await extras.Playlist(playlistId, ct);
            if (ct.IsCancellationRequested || scAlbumId != playlistId) return;
            scAlbumDetails = details;
            ScAlbumRenderHeader();
        }
        catch (Exception e) when (e is CatalogException or HttpRequestException or NotImplementedException or NotSupportedException or System.Text.Json.JsonException) { }
    }

    async Task ScAlbumLoadTracks(string playlistId, CancellationToken ct)
    {
        string? next = null;
        var cursors = new HashSet<string>();
        var seen = new HashSet<string>();
        try
        {
            do
            {
                var page = await Catalog().PlaylistTracks(playlistId, next, ct);
                ct.ThrowIfCancellationRequested();
                foreach (var track in page.Tracks)
                {
                    if (scAlbumTracks.Count >= ScAlbumTrackCap) break;
                    if (!seen.Add(track.Id)) continue;
                    scAlbumTracks.Add(track);
                    var row = BuildScAlbumRow(track, scAlbumTracks.Count);
                    scAlbumRows.Add(row);
                    scAlbumList.Children.Add(row.Button);
                }
                if (scAlbumTracks.Count > 0) scAlbumStatus.Visibility = Visibility.Collapsed;
                ScAlbumRenderHeader();
                next = page.Next;
                if (next != null && !cursors.Add(next)) break;
                if (next != null && scAlbumTracks.Count < ScAlbumTrackCap) await Task.Delay(150, ct);
            } while (next != null && scAlbumTracks.Count < ScAlbumTrackCap);
        }
        catch (Exception e) when (e is CatalogException or HttpRequestException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            if (scAlbumId != playlistId) return;
            string message = e switch { CatalogException => e.Message, HttpRequestException => "No connection. Check your network.", _ => "The server timed out. Try again." };
            if (scAlbumTracks.Count == 0) { scAlbumStatus.Text = message; scAlbumStatus.Visibility = Visibility.Visible; }
            else SetStatus($"Loaded {scAlbumTracks.Count} tracks. {message}");
        }
        if (ct.IsCancellationRequested || scAlbumId != playlistId) return;
        scAlbumComplete = true;
        if (scAlbumTracks.Count == 0 && scAlbumStatus.Text == "Loading…") scAlbumStatus.Text = "This playlist is empty.";
        ScAlbumRenderHeader();
    }

    // ---------- layout ----------

    void BuildScAlbumPage()
    {
        ScAlbumPanel.ClipToBounds = true;
        ScAlbumPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        ScAlbumPanel.RowDefinitions.Add(new RowDefinition());
        ScAlbumPanel.SizeChanged += (_, e) => ApplyScAlbumLayout(e.NewSize.Width);

        // Backdrop: a heavily blurred, enlarged copy of the cover that fades out downwards.
        scAlbumBackdropArt = new UI.Artwork
        {
            DecodeWidth = 160, Stretch = Stretch.UniformToFill, Opacity = 0.55, IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(1.5, 1.5),
            Effect = new BlurEffect { Radius = 70, RenderingBias = RenderingBias.Performance },
            CacheMode = new BitmapCache { RenderAtScale = 0.5 },
        };
        var fade = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        fade.GradientStops.Add(new GradientStop(Colors.Black, 0));
        fade.GradientStops.Add(new GradientStop(Color.FromArgb(0xAA, 0, 0, 0), 0.55));
        fade.GradientStops.Add(new GradientStop(Colors.Transparent, 1));
        fade.Freeze();
        scAlbumBackdrop = new Grid { Height = 520, VerticalAlignment = VerticalAlignment.Top, ClipToBounds = true, IsHitTestVisible = false, OpacityMask = fade };
        scAlbumBackdrop.Children.Add(scAlbumBackdropArt);
        Grid.SetRowSpan(scAlbumBackdrop, 2);
        ScAlbumPanel.Children.Add(scAlbumBackdrop);

        var back = new Button { Content = UI.Symbols.Back, ToolTip = "Back", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(20, 4, 0, 4), Background = new SolidColorBrush(Color.FromArgb(0x55, 0, 0, 0)) };
        if (TryFindResource("IconButton") is Style iconStyle) back.Style = iconStyle;
        back.FontFamily = UI.Symbols.Font; back.FontWeight = FontWeights.Normal; back.FontSize = 16;
        System.Windows.Automation.AutomationProperties.SetName(back, "Back");
        back.Click += (_, _) => ScBack();
        ScAlbumPanel.Children.Add(back);

        // Header: cover + info.
        scAlbumCoverArt = new UI.Artwork { DecodeWidth = 540, Stretch = Stretch.UniformToFill };
        var coverClip = new Grid { Background = new SolidColorBrush(Color.FromRgb(0x25, 0x25, 0x25)) };
        UI.RoundedClip.SetRadius(coverClip, 8);
        coverClip.Children.Add(new TextBlock { Text = UI.Symbols.Album, FontFamily = UI.Symbols.Font, FontSize = 64, Foreground = Brushes.Gray, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        coverClip.Children.Add(scAlbumCoverArt);
        scAlbumCoverFrame = new Border
        {
            Width = 270, Height = 270, CornerRadius = new CornerRadius(8), Background = new SolidColorBrush(Color.FromRgb(0x25, 0x25, 0x25)),
            Effect = new DropShadowEffect { BlurRadius = 34, ShadowDepth = 10, Direction = 270, Opacity = 0.5, Color = Colors.Black, RenderingBias = RenderingBias.Performance },
            Child = coverClip, VerticalAlignment = VerticalAlignment.Top,
        };

        scAlbumKind = new TextBlock { FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = ScAlbumDim, Margin = new Thickness(0, 0, 0, 6) };
        scAlbumTitleText = new TextBlock { FontSize = 32, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 84, Foreground = Brushes.White };
        scAlbumArtistText = new TextBlock { FontSize = 22, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        scAlbumArtistText.MouseEnter += (_, _) => { if (scAlbumArtistId != null) scAlbumArtistText.TextDecorations = TextDecorations.Underline; };
        scAlbumArtistText.MouseLeave += (_, _) => scAlbumArtistText.TextDecorations = null;
        scAlbumArtistText.MouseLeftButtonUp += async (_, _) =>
        {
            if (scAlbumArtistId is { } artistId && scAlbumArtistName is { } name) await Guard(() => OpenArtistPage(artistId, name));
        };
        scAlbumMeta = new TextBlock { FontSize = 12, Foreground = ScAlbumDim, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
        scAlbumDescription = new TextBlock
        {
            FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(0xC4, 0xC4, 0xC4)), TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight, LineHeight = ScAlbumDescriptionLine, MaxHeight = ScAlbumDescriptionLine * 2, MaxWidth = 640,
        };
        scAlbumDescription.SizeChanged += (_, _) => UpdateScAlbumMore();
        scAlbumMore = new Button { Content = "More", Background = Brushes.Transparent, Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeights.SemiBold, Padding = new Thickness(0, 2, 0, 2), Margin = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
        scAlbumMore.Click += (_, _) =>
        {
            scAlbumDescriptionExpanded = !scAlbumDescriptionExpanded;
            scAlbumDescription.MaxHeight = scAlbumDescriptionExpanded ? double.PositiveInfinity : ScAlbumDescriptionLine * 2;
            scAlbumMore.Content = scAlbumDescriptionExpanded ? "Less" : "More";
        };
        var descriptionBlock = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        descriptionBlock.Children.Add(scAlbumDescription);
        descriptionBlock.Children.Add(scAlbumMore);

        scAlbumPlay = ScAlbumActionButton(UI.Symbols.Play, "Play", true);
        scAlbumPlay.Click += async (_, _) => await Guard(() => ScAlbumPlayFrom(null, false));
        scAlbumShuffle = ScAlbumActionButton(UI.Symbols.Shuffle, "Shuffle", false);
        scAlbumShuffle.Click += async (_, _) => await Guard(() => ScAlbumPlayFrom(null, true));
        scAlbumAdd = ScAlbumActionButton(UI.Symbols.Plus, "Add to library", false);
        scAlbumAdd.Click += async (_, _) => await Guard(ScAlbumAddToLibrary);
        scAlbumShare = ScAlbumActionButton(UI.Symbols.Share, null, false);
        scAlbumShare.ToolTip = "Copy link";
        System.Windows.Automation.AutomationProperties.SetName(scAlbumShare, "Copy link");
        scAlbumShare.Click += (_, _) => ScAlbumShare();
        scAlbumButtons = new WrapPanel { Margin = new Thickness(-3, 16, 0, 0) };
        foreach (var button in new[] { scAlbumPlay, scAlbumShuffle, scAlbumAdd, scAlbumShare }) scAlbumButtons.Children.Add(button);

        scAlbumInfo = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
        foreach (UIElement child in new UIElement[] { scAlbumKind, scAlbumTitleText, scAlbumArtistText, scAlbumMeta, descriptionBlock, scAlbumButtons }) scAlbumInfo.Children.Add(child);

        scAlbumHeader = new Grid { Margin = new Thickness(0, 4, 0, 28) };
        scAlbumHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        scAlbumHeader.ColumnDefinitions.Add(new ColumnDefinition());
        scAlbumHeader.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        scAlbumHeader.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        scAlbumHeader.Children.Add(scAlbumCoverFrame);
        scAlbumHeader.Children.Add(scAlbumInfo);

        scAlbumList = new StackPanel();
        scAlbumStatus = new TextBlock { Foreground = ScAlbumDim, Margin = new Thickness(8, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        scAlbumFooter = new TextBlock { Foreground = ScAlbumDim, FontSize = 12, Margin = new Thickness(8, 18, 0, 0), TextWrapping = TextWrapping.Wrap };

        var content = new StackPanel { Margin = new Thickness(32, 8, 28, 28) };
        content.Children.Add(scAlbumHeader);
        content.Children.Add(scAlbumStatus);
        content.Children.Add(scAlbumList);
        content.Children.Add(scAlbumFooter);
        scAlbumScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, CanContentScroll = false, Content = content };
        Grid.SetRow(scAlbumScroll, 1);
        ScAlbumPanel.Children.Add(scAlbumScroll);
        ApplyScAlbumLayout(0);
    }

    Button ScAlbumActionButton(string glyph, string? text, bool primary)
    {
        var body = new StackPanel { Orientation = Orientation.Horizontal };
        body.Children.Add(new TextBlock { Text = glyph, FontFamily = UI.Symbols.Font, FontWeight = FontWeights.Normal, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        if (text != null) body.Children.Add(new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        var button = new Button
        {
            Content = body, MinWidth = text == null ? 40 : 108, Height = 36, Padding = new Thickness(text == null ? 0 : 18, 0, text == null ? 0 : 18, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            Background = primary ? new SolidColorBrush(Color.FromRgb(0xF4, 0xF4, 0xF4)) : new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF)),
            Foreground = primary ? new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x11)) : Brushes.White,
            Margin = new Thickness(3, 3, 7, 3),
        };
        if (text != null) System.Windows.Automation.AutomationProperties.SetName(button, text);
        return button;
    }

    void ApplyScAlbumLayout(double width)
    {
        bool compact = width > 0 && width < ScAlbumCompactWidth;
        double cover = compact ? Math.Clamp(width - 120, 160, 240) : width >= 1000 ? 270 : 230;
        scAlbumCoverFrame.Width = scAlbumCoverFrame.Height = cover;
        Grid.SetColumn(scAlbumCoverFrame, 0); Grid.SetRow(scAlbumCoverFrame, 0);
        Grid.SetColumnSpan(scAlbumCoverFrame, compact ? 2 : 1);
        scAlbumCoverFrame.HorizontalAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        Grid.SetColumn(scAlbumInfo, compact ? 0 : 1); Grid.SetRow(scAlbumInfo, compact ? 1 : 0);
        Grid.SetColumnSpan(scAlbumInfo, compact ? 2 : 1);
        scAlbumInfo.Margin = compact ? new Thickness(0, 22, 0, 0) : new Thickness(30, 0, 0, 0);
        var align = compact ? TextAlignment.Center : TextAlignment.Left;
        foreach (var text in new[] { scAlbumKind, scAlbumTitleText, scAlbumArtistText, scAlbumMeta, scAlbumDescription }) text.TextAlignment = align;
        scAlbumDescription.HorizontalAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        scAlbumMore.HorizontalAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        scAlbumButtons.HorizontalAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        scAlbumTitleText.FontSize = compact ? 26 : 32;
        scAlbumArtistText.FontSize = compact ? 18 : 22;
        scAlbumArtistText.HorizontalAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
    }

    void UpdateScAlbumMore()
    {
        if (scAlbumDescriptionExpanded) { scAlbumMore.Visibility = Visibility.Visible; return; }
        if (string.IsNullOrWhiteSpace(scAlbumDescription.Text) || scAlbumDescription.ActualWidth <= 0) { scAlbumMore.Visibility = Visibility.Collapsed; return; }
        var probe = new TextBlock
        {
            Text = scAlbumDescription.Text, FontSize = scAlbumDescription.FontSize, FontFamily = scAlbumDescription.FontFamily, TextWrapping = TextWrapping.Wrap,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight, LineHeight = ScAlbumDescriptionLine,
        };
        probe.Measure(new Size(scAlbumDescription.ActualWidth, double.PositiveInfinity));
        scAlbumMore.Visibility = probe.DesiredSize.Height > ScAlbumDescriptionLine * 2 + 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------- header ----------

    void ScAlbumRenderHeader()
    {
        var details = scAlbumDetails;
        string title = details?.Info.Title is { Length: > 0 } t ? t : scAlbumTitle;
        scAlbumTitle = title;
        scAlbumTitleText.Text = title;
        scAlbumKind.Text = details?.IsAlbum == true ? "ALBUM" : "PLAYLIST";

        // Album artist: from the playlist itself, otherwise the single artist of all its tracks.
        if (details != null && !string.IsNullOrWhiteSpace(details.Artist)) { scAlbumArtistName = details.Artist; scAlbumArtistId = details.ArtistId; }
        else if (scAlbumTracks.Count > 0 && scAlbumTracks.Select(x => x.Artist).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
        { scAlbumArtistName = scAlbumTracks[0].Artist; scAlbumArtistId = scAlbumTracks[0].ArtistId; }
        else { scAlbumArtistName = null; scAlbumArtistId = null; }
        scAlbumArtistText.Text = scAlbumArtistName ?? "";
        scAlbumArtistText.Visibility = string.IsNullOrWhiteSpace(scAlbumArtistName) ? Visibility.Collapsed : Visibility.Visible;
        scAlbumArtistText.Foreground = ScAlbumAccent;
        scAlbumArtistText.Cursor = scAlbumArtistId != null ? Cursors.Hand : Cursors.Arrow;
        scAlbumArtistText.ToolTip = scAlbumArtistId != null ? $"Open {scAlbumArtistName}" : null;

        string? artwork = details?.Info.Artwork;
        if (string.IsNullOrWhiteSpace(artwork)) artwork = scAlbumTracks.Select(x => x.Artwork).FirstOrDefault(u => !string.IsNullOrWhiteSpace(u));
        string? large = artwork?.Replace("-large.", "-t500x500.");
        if (scAlbumCoverArt.Url != large) scAlbumCoverArt.Url = large;
        string? soft = settings.SoftBackdrop ? artwork : null;
        if (scAlbumBackdropArt.Url != soft) scAlbumBackdropArt.Url = soft;
        scAlbumBackdrop.Visibility = soft != null ? Visibility.Visible : Visibility.Collapsed;

        int count = scAlbumComplete ? scAlbumTracks.Count : Math.Max(scAlbumTracks.Count, details?.Info.Count ?? 0);
        long duration = details is { DurationMs: > 0 } d ? d.DurationMs : scAlbumTracks.Sum(x => x.DurationMs);
        string? year = ScAlbumYear(details?.ReleaseDate) ?? ScAlbumYear(details?.Info.CreatedAt);
        var meta = new List<string>();
        if (details?.Genre is { } genre && !string.IsNullOrWhiteSpace(genre)) meta.Add(CultureInfo.CurrentCulture.TextInfo.ToTitleCase(genre.Trim()));
        if (year != null) meta.Add(year);
        string songs = count == 1 ? "1 song" : $"{count} songs";
        if (duration > 0) songs += ", " + ScAlbumLength(duration);
        if (count > 0) meta.Add(songs);
        scAlbumMeta.Text = string.Join(" · ", meta);
        scAlbumMeta.Visibility = meta.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        string description = details?.Description?.Trim() ?? "";
        if (scAlbumDescription.Text != description)
        {
            scAlbumDescription.Text = description;
            scAlbumDescription.Visibility = description.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateScAlbumMore();
        }

        bool any = scAlbumTracks.Any(x => x.Access == "playable");
        scAlbumPlay.IsEnabled = scAlbumShuffle.IsEnabled = any;
        scAlbumAdd.IsEnabled = scAlbumSavedId == null && !scAlbumSaving && (scAlbumTracks.Count > 0 || !scAlbumComplete);
        scAlbumShare.IsEnabled = !string.IsNullOrWhiteSpace(details?.Permalink);

        var footer = new List<string>();
        if (ScAlbumDate(details?.ReleaseDate ?? details?.Info.CreatedAt) is { } date) footer.Add(date.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture));
        if (scAlbumComplete && scAlbumTracks.Count > 0)
        {
            string total = scAlbumTracks.Count == 1 ? "1 song" : $"{scAlbumTracks.Count} songs";
            total += ", " + ScAlbumLength(scAlbumTracks.Sum(x => x.DurationMs));
            if (scAlbumTracks.Count >= ScAlbumTrackCap) total += $" (first {ScAlbumTrackCap})";
            footer.Add(total);
        }
        scAlbumFooter.Text = string.Join("\n", footer);

        foreach (var row in scAlbumRows) ScAlbumSyncArtist(row);
    }

    static string? ScAlbumYear(string? value) => value == null ? null : Regex.Match(value, @"\b(19|20)\d{2}\b") is { Success: true } m ? m.Value : null;

    static DateTimeOffset? ScAlbumDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string normalized = Regex.Replace(value.Trim(), @"([+-]\d{2})(\d{2})$", "$1:$2");
        return DateTimeOffset.TryParse(normalized, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date : null;
    }

    static string ScAlbumLength(long ms)
    {
        var span = TimeSpan.FromMilliseconds(ms);
        int hours = (int)span.TotalHours;
        if (hours > 0) return span.Minutes > 0 ? $"{hours} hr {span.Minutes} min" : $"{hours} hr";
        return $"{Math.Max(1, (int)Math.Round(span.TotalMinutes))} min";
    }

    // ---------- track list ----------

    ScAlbumRow BuildScAlbumRow(Track track, int number)
    {
        bool playable = track.Access == "playable";
        var numberText = new TextBlock { Text = number.ToString(CultureInfo.InvariantCulture), Foreground = ScAlbumDim, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var glyph = new TextBlock { Text = UI.Symbols.Play, FontFamily = UI.Symbols.Font, FontWeight = FontWeights.Normal, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        var numberCell = new Grid { Width = 36 };
        numberCell.Children.Add(numberText); numberCell.Children.Add(glyph);

        var title = new TextBlock { Text = track.Title, FontSize = 13.5, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brushes.White };
        var artist = new TextBlock { Text = track.Artist, FontSize = 12, Foreground = ScAlbumDim, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 0) };
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 12, 0) };
        text.Children.Add(title); text.Children.Add(artist);
        if (!playable && track.Availability.Length > 0)
            text.Children.Add(new TextBlock { Text = track.Availability, FontSize = 11, Foreground = ScAlbumDim, TextTrimming = TextTrimming.CharacterEllipsis });

        var duration = new TextBlock { Text = track.Duration, Foreground = ScAlbumDim, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        var separator = new Border { Height = 1, Background = ScAlbumSeparator, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(8, 0, 0, 0), IsHitTestVisible = false };

        var grid = new Grid { MinHeight = 48 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(text, 1); Grid.SetColumn(duration, 2);
        Grid.SetColumn(separator, 1); Grid.SetColumnSpan(separator, 2);
        grid.Children.Add(numberCell); grid.Children.Add(text); grid.Children.Add(duration); grid.Children.Add(separator);

        var button = new Button
        {
            Content = grid, Background = Brushes.Transparent, Padding = new Thickness(4, 0, 8, 0), Margin = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            Opacity = playable ? 1 : 0.45, ToolTip = playable ? $"{track.Title}\n{track.Artist}" : track.Availability is { Length: > 0 } issue ? issue : "Unavailable",
        };
        System.Windows.Automation.AutomationProperties.SetName(button, $"{number}. {track.Title}, {track.Artist}");
        var row = new ScAlbumRow(track, button, numberText, glyph, title, artist);
        button.MouseEnter += (_, _) => ScAlbumSyncRow(row, true);
        button.MouseLeave += (_, _) => ScAlbumSyncRow(row, false);
        button.PreviewMouseLeftButtonDown += (_, e) => { if (e.ClickCount > 1) e.Handled = true; }; // a double-click plays once
        button.Click += async (_, _) => await Guard(() => ScAlbumPlayFrom(track, false));

        var menu = new ContextMenu();
        menu.Items.Add(CreateMenuItem("Play", async () => await Guard(() => ScAlbumPlayFrom(track, false))));
        menu.Items.Add(CreateMenuItem("Add to queue", () => { queue.Tracks.Add(track); store.SaveQueue(queue.Tracks); SyncMiniPlayer(); if (view == "queue") ShowQueue(); SetStatus("Added to queue"); }));
        menu.Items.Add(CreateMenuItem("Start radio", async () => await Guard(() => StartRadio(track))));
        if (track.ArtistId is { } trackArtistId) menu.Items.Add(CreateMenuItem($"Go to {track.Artist}", async () => await Guard(() => OpenArtistPage(trackArtistId, track.Artist))));
        button.ContextMenu = menu;

        ScAlbumSyncArtist(row);
        ScAlbumSyncRow(row, false);
        return row;
    }

    void ScAlbumSyncArtist(ScAlbumRow row)
    {
        bool same = scAlbumArtistName != null && string.Equals(row.Track.Artist, scAlbumArtistName, StringComparison.OrdinalIgnoreCase);
        row.Artist.Visibility = same || string.IsNullOrWhiteSpace(row.Track.Artist) ? Visibility.Collapsed : Visibility.Visible;
    }

    void ScAlbumSyncRow(ScAlbumRow row, bool hover)
    {
        bool playing = current?.Id == row.Track.Id;
        bool showPlay = hover && row.Track.Access == "playable";
        row.Glyph.Text = showPlay ? UI.Symbols.Play : UI.Symbols.Volume;
        row.Glyph.Foreground = playing && !showPlay ? ScAlbumAccent : Brushes.White;
        row.Glyph.Visibility = showPlay || playing ? Visibility.Visible : Visibility.Collapsed;
        row.Number.Visibility = row.Glyph.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        row.Title.FontWeight = playing ? FontWeights.SemiBold : FontWeights.Normal;
    }

    void ScAlbumSyncRows()
    {
        foreach (var row in scAlbumRows) ScAlbumSyncRow(row, row.Button.IsMouseOver);
    }

    // ---------- actions ----------

    async Task ScAlbumPlayFrom(Track? start, bool shuffle)
    {
        if (start != null && start.Access != "playable")
        {
            SetStatus(start.Availability is { Length: > 0 } issue ? issue : "This track is unavailable.");
            return;
        }
        var playable = scAlbumTracks.Where(x => x.Access == "playable").ToList();
        if (playable.Count == 0) { SetStatus("This playlist has no playable tracks."); return; }
        if (shuffle) playable = [.. playable.OrderBy(_ => Random.Shared.Next())];
        int index = start == null ? 0 : Math.Max(0, playable.FindIndex(x => x.Id == start.Id));
        string albumId = scAlbumId;
        var queued = playable.Select(x => x.Id).ToHashSet();
        await PlayShelf(new DiscoverShelf(scAlbumTitle, playable), index);
        if (scAlbumComplete) return;

        // Still loading: append the rest of the album once it arrives, unless the queue changed meanwhile.
        try { await scAlbumLoad; }
        catch (OperationCanceledException) { return; }
        if (scAlbumId != albumId || queue.Tracks.Count == 0 || !queued.Contains(queue.Tracks[^1].Id)) return;
        var more = scAlbumTracks.Where(x => x.Access == "playable" && !queued.Contains(x.Id)).ToList();
        if (more.Count == 0) return;
        if (shuffle) more = [.. more.OrderBy(_ => Random.Shared.Next())];
        queue.Tracks.AddRange(more);
        store.SaveQueue(queue.Tracks);
        SyncMiniPlayer();
        if (view == "queue") ShowQueue();
    }

    async Task ScAlbumAddToLibrary()
    {
        if (scAlbumSavedId != null || scAlbumSaving) return;
        string albumId = scAlbumId;
        scAlbumSaving = true;
        scAlbumAdd.IsEnabled = false;
        try
        {
            if (!scAlbumComplete)
            {
                SetStatus("Loading all tracks…");
                await scAlbumLoad;
            }
        }
        catch (OperationCanceledException) { return; }
        finally { scAlbumSaving = false; }
        if (scAlbumId != albumId) return;
        if (scAlbumTracks.Count == 0) { SetStatus("This playlist has no tracks to save."); scAlbumAdd.IsEnabled = true; return; }

        string? source = null;
        if (scAlbumDetails?.Permalink is { Length: > 0 } link)
        {
            try { source = SoundCloudCatalog.PublicPlaylistUrl(link); }
            catch (CatalogException) { }
        }
        string local = store.Create(scAlbumTitle, source, false);
        store.SetArtwork(local, scAlbumDetails?.Info.Artwork ?? scAlbumTracks.Select(x => x.Artwork).FirstOrDefault(u => !string.IsNullOrWhiteSpace(u)));
        store.SetCreatedAt(local, scAlbumDetails?.Info.CreatedAt);
        store.Add(local, scAlbumTracks);
        if (scAlbumTracks.Count >= (scAlbumDetails?.Info.Count ?? 0) && scAlbumTracks.Count < ScAlbumTrackCap) store.Complete(local);
        scAlbumSavedId = local;
        RefreshPlaylists(local);
        SetScAlbumAddState(true);
        SetStatus($"Added “{scAlbumTitle}” to your library");
    }

    void SetScAlbumAddState(bool added)
    {
        if (scAlbumAdd.Content is StackPanel body && body.Children.Count == 2 && body.Children[0] is TextBlock glyph && body.Children[1] is TextBlock label)
        {
            glyph.Text = added ? UI.Symbols.Check : UI.Symbols.Plus;
            label.Text = added ? "Added" : "Add to library";
        }
        scAlbumAdd.IsEnabled = !added;
    }

    void ScAlbumShare()
    {
        string? link = scAlbumDetails?.Permalink;
        if (string.IsNullOrWhiteSpace(link)) { SetStatus("No link is available for this playlist."); return; }
        if (!link.StartsWith("http", StringComparison.OrdinalIgnoreCase)) link = "https://soundcloud.com/" + link.TrimStart('/');
        try { Clipboard.SetText(link); SetStatus("Link copied to clipboard"); }
        catch (System.Runtime.InteropServices.ExternalException) { SetStatus("Could not access the clipboard. Try again."); }
    }
}
