using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using DIPlayer.Core;
using WpfEllipse = System.Windows.Shapes.Ellipse;
using WpfPath = System.Windows.Shapes.Path;

namespace DIPlayer;

// SoundCloud-style timed comments: as playback passes a comment's timestamp, a small white bubble
// pops up just above the centre of the footer. At most one bubble is visible; bursts are thinned out.
public partial class MainWindow
{
    const int ScCommentHoldMs = 4000, ScCommentAppearMs = 250, ScCommentGapMs = 380, ScCommentMaxPending = 2, ScCommentStaleMs = 8000;
    readonly DispatcherTimer scCommentTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly List<TrackComment> scComments = [], scCommentPending = [];
    CancellationTokenSource? scCommentCancel;
    string? scCommentTrackId;
    bool scCommentsLoading, scCommentShowing;
    int scCommentNext, scCommentGeneration;
    double scCommentLastPosition;
    long scCommentHideAt, scCommentFreeAt;
    Grid? scCommentBubble;
    UI.Artwork? scCommentAvatar;
    TextBlock? scCommentInitial, scCommentUser, scCommentTime, scCommentBody;
    ScaleTransform? scCommentScale;
    TranslateTransform? scCommentShift;

    partial void InitScComments()
    {
        BuildScCommentBubble();
        AddScCommentsPreference();
        scCommentTimer.Tick += (_, _) => ScCommentTick();
        ScTrackStarted += ScCommentTrackStarted;
        IsVisibleChanged += (_, _) => { if (!IsVisible) HideScComment(true); };
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) HideScComment(true); };
    }

    // ---------- UI ----------

    void BuildScCommentBubble()
    {
        // The root grid of the window; the bubble floats at the bottom of the content row, right above the footer.
        if (WindowFrame.Child is not Grid host) return;
        var ink = new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x14)); ink.Freeze();
        var body = new SolidColorBrush(Color.FromRgb(0x2B, 0x2B, 0x2B)); body.Freeze();
        var muted = new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8A)); muted.Freeze();
        var placeholder = new SolidColorBrush(Color.FromRgb(0xE4, 0xE4, 0xE4)); placeholder.Freeze();

        // Background shape (rounded card + tail) carries the shadow, so the text above it stays crisp.
        var shape = new Grid { Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Direction = 270, Opacity = .32, Color = Colors.Black, RenderingBias = RenderingBias.Performance } };
        shape.Children.Add(new Border { Background = Brushes.White, CornerRadius = new CornerRadius(14), Margin = new Thickness(0, 0, 0, 7) });
        shape.Children.Add(new WpfPath { Data = Geometry.Parse("M0,0 L16,0 L8,8 Z"), Fill = Brushes.White, Width = 16, Height = 8, VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center });

        var avatar = new Grid { Width = 24, Height = 24, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0) };
        avatar.Children.Add(new WpfEllipse { Fill = placeholder });
        scCommentInitial = new TextBlock { FontSize = 11, FontWeight = FontWeights.Bold, Foreground = muted, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        avatar.Children.Add(scCommentInitial);
        scCommentAvatar = new UI.Artwork { Width = 24, Height = 24, DecodeWidth = 48, Stretch = Stretch.UniformToFill };
        UI.RoundedClip.SetRadius(scCommentAvatar, 12);
        avatar.Children.Add(scCommentAvatar);

        scCommentUser = new TextBlock { FontSize = 12, FontWeight = FontWeights.Bold, Foreground = ink, TextTrimming = TextTrimming.CharacterEllipsis };
        scCommentTime = new TextBlock { FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = muted, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var header = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(scCommentTime, Dock.Right);
        header.Children.Add(scCommentTime);
        header.Children.Add(scCommentUser);
        scCommentBody = new TextBlock
        {
            FontSize = 12.5, FontWeight = FontWeights.Normal, Foreground = body, Margin = new Thickness(0, 1, 0, 0),
            TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
            LineHeight = 17, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, MaxHeight = 51 // three lines
        };
        var text = new StackPanel { Margin = new Thickness(9, 0, 0, 0) };
        text.Children.Add(header);
        text.Children.Add(scCommentBody);
        Grid.SetColumn(text, 1);

        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layout.Children.Add(avatar);
        layout.Children.Add(text);

        scCommentScale = new ScaleTransform(1, 1);
        scCommentShift = new TranslateTransform();
        var transforms = new TransformGroup();
        transforms.Children.Add(scCommentScale);
        transforms.Children.Add(scCommentShift);
        scCommentBubble = new Grid
        {
            MaxWidth = 360, MinWidth = 150, Margin = new Thickness(24, 0, 24, 4),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false, Focusable = false, Visibility = Visibility.Collapsed,
            RenderTransformOrigin = new Point(.5, 1), RenderTransform = transforms
        };
        scCommentBubble.Children.Add(shape);
        scCommentBubble.Children.Add(new Border { Margin = new Thickness(0, 0, 0, 7), Padding = new Thickness(10, 8, 14, 9), Child = layout });
        Grid.SetColumn(scCommentBubble, 1);
        Grid.SetRow(scCommentBubble, 2);
        Panel.SetZIndex(scCommentBubble, 30); // above pages and settings, below lyrics / equalizer overlays
        host.Children.Add(scCommentBubble);
    }

    void AddScCommentsPreference()
    {
        if (TrackStatsPreference.Parent is not Panel panel) return;
        var box = new CheckBox { Content = "Show SoundCloud comments while playing", IsChecked = settings.ScShowComments, Margin = new Thickness(0, 8, 0, 0) };
        box.Click += (_, _) =>
        {
            settings.ScShowComments = box.IsChecked == true;
            ScCommentsPreferenceChanged();
            if (DiagnosticLibraryDirectory() == null) _ = Guard(() => { settings.Save(); return Task.CompletedTask; });
        };
        panel.Children.Insert(panel.Children.IndexOf(TrackStatsPreference) + 1, box);
    }

    void ScCommentsPreferenceChanged()
    {
        if (!settings.ScShowComments) { scCommentPending.Clear(); HideScComment(true); return; }
        if (browserMode || current is not { } track || scCommentsLoading || (scCommentTrackId == track.Id && scComments.Count > 0)) return;
        ResetScComments();
        scCommentTrackId = track.Id;
        _ = LoadScComments(track.Id);
    }

    // ---------- Data ----------

    void ScCommentTrackStarted(Track track)
    {
        if (scCommentTrackId == track.Id && (scCommentsLoading || scComments.Count > 0))
        {
            // Same track again (retry, resume, repeat-one): keep the comments, just follow the new position.
            ScCommentResync(player.Position);
            if (scComments.Count > 0) scCommentTimer.Start();
            return;
        }
        ResetScComments();
        scCommentTrackId = track.Id;
        if (settings.ScShowComments && !browserMode) _ = LoadScComments(track.Id);
    }

    async Task LoadScComments(string trackId)
    {
        if (ScExtras() is not { } extras) return;
        scCommentCancel?.Cancel();
        var cancel = scCommentCancel = new CancellationTokenSource();
        scCommentsLoading = true;
        try
        {
            var loaded = await extras.Comments(trackId, cancel.Token);
            if (cancel.IsCancellationRequested || scCommentTrackId != trackId || loaded == null) return;
            scComments.Clear();
            scComments.AddRange(loaded.Where(c => c.TimestampMs > 0 && !string.IsNullOrWhiteSpace(c.Body)).OrderBy(c => c.TimestampMs));
            ScCommentResync(player.Position);
            if (scComments.Count > 0) scCommentTimer.Start();
        }
        catch (Exception) { } // comments are decorative; a failed request just means no bubbles
        finally { if (ReferenceEquals(scCommentCancel, cancel)) scCommentsLoading = false; }
    }

    void ResetScComments()
    {
        scCommentCancel?.Cancel();
        scCommentCancel = null;
        scCommentsLoading = false;
        scCommentTrackId = null;
        scComments.Clear();
        scCommentPending.Clear();
        scCommentNext = 0;
        scCommentTimer.Stop();
        HideScComment(false);
    }

    /// <summary>Points at the first comment after <paramref name="position"/> (seconds); used on start and after seeks.</summary>
    void ScCommentResync(double position)
    {
        long ms = (long)(position * 1000);
        int index = scComments.FindIndex(c => c.TimestampMs > ms);
        scCommentNext = index < 0 ? scComments.Count : index;
        scCommentPending.Clear();
        scCommentLastPosition = position;
    }

    bool ScCommentsEligible() =>
        settings.ScShowComments && !browserMode && IsVisible && WindowState != WindowState.Minimized
        && !SettingsPanel.IsVisible && !YouTubeLyricsOverlay.IsVisible;

    void ScCommentTick()
    {
        if (scCommentTrackId == null || current?.Id != scCommentTrackId) { ResetScComments(); return; }
        long now = Environment.TickCount64;
        bool eligible = ScCommentsEligible();
        if (!eligible) { scCommentPending.Clear(); HideScComment(true); }

        double position = player.Position;
        bool playing = player.Playing && !player.Paused && player.Duration > 0;
        if (playing)
        {
            // A jump backwards or a leap forwards larger than a few ticks is a seek: restart from there.
            if (position < scCommentLastPosition - .75 || position > scCommentLastPosition + 2.5) ScCommentResync(position);
            else
            {
                long ms = (long)(position * 1000);
                while (scCommentNext < scComments.Count && scComments[scCommentNext].TimestampMs <= ms)
                {
                    if (eligible) scCommentPending.Add(scComments[scCommentNext]);
                    scCommentNext++;
                }
                // Piling up: drop stale ones and keep only the most recent few.
                scCommentPending.RemoveAll(c => c.TimestampMs < ms - ScCommentStaleMs);
                if (scCommentPending.Count > ScCommentMaxPending) scCommentPending.RemoveRange(0, scCommentPending.Count - ScCommentMaxPending);
                scCommentLastPosition = position;
            }
        }
        else if (Math.Abs(position - scCommentLastPosition) > .75) ScCommentResync(position); // seeked while paused

        if (scCommentShowing && now >= scCommentHideAt) HideScComment(false);
        if (!scCommentShowing && eligible && playing && now >= scCommentFreeAt && scCommentPending.Count > 0)
        {
            var comment = scCommentPending[0];
            scCommentPending.RemoveAt(0);
            ShowScComment(comment, now);
        }
    }

    // ---------- Animation ----------

    void ShowScComment(TrackComment comment, long now)
    {
        if (scCommentBubble is not { } bubble || scCommentUser == null || scCommentInitial == null || scCommentTime == null || scCommentBody == null || scCommentAvatar == null) return;
        string user = string.IsNullOrWhiteSpace(comment.User) ? "SoundCloud listener" : comment.User.Trim();
        string text = string.Join(' ', comment.Body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length > 280) text = text[..280].TrimEnd() + "…";
        scCommentUser.Text = user;
        scCommentInitial.Text = char.ToUpperInvariant(user[0]).ToString();
        scCommentTime.Text = "at " + FormatScCommentTime(comment.TimestampMs);
        scCommentBody.Text = text;
        scCommentAvatar.Url = string.IsNullOrWhiteSpace(comment.Avatar) ? null : comment.Avatar;

        scCommentShowing = true;
        scCommentHideAt = now + ScCommentHoldMs + ScCommentAppearMs;
        scCommentGeneration++;
        StopScCommentAnimations();
        bubble.Visibility = Visibility.Visible;
        if (!UI.Motion.Active(this)) return;
        var appear = TimeSpan.FromMilliseconds(ScCommentAppearMs);
        var rise = TimeSpan.FromMilliseconds(320);
        bubble.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, appear) { EasingFunction = UI.Motion.Gentle, FillBehavior = FillBehavior.Stop });
        scCommentShift?.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, rise) { EasingFunction = UI.Motion.Decelerate, FillBehavior = FillBehavior.Stop });
        scCommentScale?.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(.9, 1, rise) { EasingFunction = UI.Motion.Decelerate, FillBehavior = FillBehavior.Stop });
        scCommentScale?.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(.9, 1, rise) { EasingFunction = UI.Motion.Decelerate, FillBehavior = FillBehavior.Stop });
    }

    void HideScComment(bool immediate)
    {
        if (scCommentBubble is not { } bubble) return;
        bool wasShowing = scCommentShowing;
        scCommentShowing = false;
        if (!wasShowing && (!immediate || bubble.Visibility == Visibility.Collapsed)) return; // already hidden or fading out
        int generation = ++scCommentGeneration;
        scCommentFreeAt = Environment.TickCount64 + ScCommentGapMs;
        if (immediate || !bubble.IsVisible || !UI.Motion.Active(this))
        {
            StopScCommentAnimations();
            bubble.Visibility = Visibility.Collapsed;
            return;
        }
        var duration = TimeSpan.FromMilliseconds(220);
        var fade = new DoubleAnimation(0, duration) { EasingFunction = UI.Motion.Accelerate, FillBehavior = FillBehavior.HoldEnd };
        fade.Completed += (_, _) =>
        {
            if (generation != scCommentGeneration) return; // a newer bubble took over
            StopScCommentAnimations();
            bubble.Visibility = Visibility.Collapsed;
        };
        bubble.BeginAnimation(UIElement.OpacityProperty, fade);
        scCommentShift?.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-8, duration) { EasingFunction = UI.Motion.Accelerate, FillBehavior = FillBehavior.HoldEnd });
        scCommentScale?.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(.96, duration) { EasingFunction = UI.Motion.Accelerate, FillBehavior = FillBehavior.HoldEnd });
        scCommentScale?.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(.96, duration) { EasingFunction = UI.Motion.Accelerate, FillBehavior = FillBehavior.HoldEnd });
    }

    void StopScCommentAnimations()
    {
        scCommentBubble?.BeginAnimation(UIElement.OpacityProperty, null);
        scCommentShift?.BeginAnimation(TranslateTransform.YProperty, null);
        scCommentScale?.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scCommentScale?.BeginAnimation(ScaleTransform.ScaleYProperty, null);
    }

    static string FormatScCommentTime(long milliseconds)
    {
        var time = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}" : $"{time.Minutes}:{time.Seconds:00}";
    }
}
