using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DIPlayer;

/// <summary>
/// Player motion: the track screen grows out of the footer artwork and is sucked back into it
/// (a dock-style "genie"), the footer recoils when the screen lands, and transport presses and
/// track changes get small springs. Everything honours the Motion preference.
/// </summary>
public partial class MainWindow
{
    static readonly IEasingFunction SpringOut = Frozen(new SineEase { EasingMode = EasingMode.EaseInOut });
    static IEasingFunction Frozen(EasingFunctionBase easing) { easing.Freeze(); return easing; }


    static readonly Brush AeroIdleBrush = FrozenBrush(Color.FromArgb(0xB8, 0xD8, 0xEE, 0xFF));
    static readonly Brush AeroLikedBrush = FrozenBrush(Color.FromRgb(0x8C, 0xF2, 0x5A));
    static Brush FrozenBrush(Color color) { var brush = new SolidColorBrush(color); brush.Freeze(); return brush; }
    Brush IdleIcon => settings.AeroTheme ? AeroIdleBrush : Brushes.Gray;
    Brush LikedIcon => settings.AeroTheme ? AeroLikedBrush : Brushes.White;

    void InitializePlayerMotion()
    {
        foreach (var button in new[] { PlayPause, YouTubePlay }) button.Click += (s, _) => Pop((FrameworkElement)s, .1);
        foreach (var panel in new Panel[] { Transport, YouTubeTransport, PlaybackModes, YouTubeFooterDetails })
            foreach (var button in panel.Children.OfType<Button>().Where(b => b != PlayPause && b != YouTubePlay))
                button.Click += (s, _) => Pop((FrameworkElement)s, .16);
        YouTubeLike.Click += (s, _) => Pop((FrameworkElement)s, .3);
        // The first open used to stall while the track screen built its templates; lay it out
        // invisibly once the window is idle so the first genie runs as smoothly as later ones.
        Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            if (YouTubeLyricsOverlay.Visibility != Visibility.Collapsed) return;
            YouTubeLyricsOverlay.Visibility = Visibility.Hidden;
            YouTubeLyricsOverlay.UpdateLayout();
            if (YouTubeLyricsOverlay.Visibility == Visibility.Hidden) YouTubeLyricsOverlay.Visibility = Visibility.Collapsed;
        });
    }

    bool PlayerMotionActive => UI.Motion.Active(this) && IsVisible && WindowState != WindowState.Minimized;

    FrameworkElement FooterArtworkFrame => (browserMode ? YouTubeNowArtwork : NowArtwork) is FrameworkElement art
        ? (FrameworkElement?)FindAncestor<Border>(art) ?? art : NowArtwork;
    FrameworkElement FooterSurface => browserMode ? YouTubePlayerSurface : NativePlayer;

    static T? FindAncestor<T>(DependencyObject start) where T : DependencyObject
    {
        for (var node = VisualTreeHelper.GetParent(start); node != null; node = VisualTreeHelper.GetParent(node))
            if (node is T match) return match;
        return null;
    }

    /// <summary>Footer artwork bounds in the coordinates of the window grid that the track screen fills.</summary>
    Rect FooterTarget(out Size area)
    {
        var root = (FrameworkElement)WindowFrame.Child;
        area = new Size(Math.Max(1, root.ActualWidth), Math.Max(1, root.ActualHeight));
        var art = FooterArtworkFrame;
        if (art.IsVisible && art.ActualWidth > 0)
            try { return art.TransformToVisual(root).TransformBounds(new Rect(art.RenderSize)); }
            catch (InvalidOperationException) { }
        return new Rect(area.Width * .1, area.Height - 70, 48, 48);
    }

    UI.Genie? genie;
    double genieT = 1, genieFrom, genieTo;
    TimeSpan genieStart, genieDuration;
    bool genieLanded;
    Action? genieDone;
    EventHandler? genieTick;

    /// <summary>Snapshot of the track screen's layers (not the overlay itself, whose opacity may be animating).</summary>
    BitmapSource SnapshotTrackScreen(Size area)
    {
        const double scale = .65;
        var shot = new RenderTargetBitmap(Math.Max(1, (int)(area.Width * scale)), Math.Max(1, (int)(area.Height * scale)), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        foreach (UIElement layer in YouTubeLyricsOverlay.Children)
            if (layer.Visibility == Visibility.Visible) shot.Render(layer);
        shot.Freeze();
        return shot;
    }

    void RunGenie(BitmapSource shot, Size area, Rect target, double from, double to, int milliseconds, Action done)
    {
        StopGenie(false);
        genie ??= new UI.Genie(GenieView);
        genieFrom = from; genieTo = to; genieT = from; genieLanded = false; genieDone = done;
        genieDuration = TimeSpan.FromMilliseconds(milliseconds * Math.Abs(to - from));
        genieStart = TimeSpan.MinValue;
        genie.Show(shot, area, target, from);
        genieTick = (_, e) =>
        {
            var now = ((RenderingEventArgs)e).RenderingTime;
            if (genieStart == TimeSpan.MinValue) genieStart = now;
            double p = genieDuration.TotalMilliseconds <= 0 ? 1 : Math.Clamp((now - genieStart).TotalMilliseconds / genieDuration.TotalMilliseconds, 0, 1);
            genieT = genieFrom + (genieTo - genieFrom) * p;
            genie.Update(genieT);
            // The player takes the hit just as the funnel reaches it.
            if (genieTo > genieFrom && !genieLanded && genieT > .8)
            {
                genieLanded = true;
                Bounce(FooterSurface, 10, 640);
                if (settings.AeroTheme) Bounce(AeroFooterGlass, 10, 640);
                Pop(FooterArtworkFrame, .22);
            }
            if (p >= 1) StopGenie(true);
        };
        CompositionTarget.Rendering += genieTick;
    }

    void StopGenie(bool finished)
    {
        if (genieTick != null) CompositionTarget.Rendering -= genieTick;
        genieTick = null;
        genie?.Hide();
        var done = genieDone;
        genieDone = null;
        if (finished) done?.Invoke();
    }

    void AnimateTrackScreenOpen()
    {
        double from = genieTick != null ? genieT : 1;
        StopGenie(false);
        YouTubeLyricsOverlay.BeginAnimation(OpacityProperty, null);
        if (!PlayerMotionActive) return;
        var target = FooterTarget(out var area);
        YouTubeLyricsOverlay.UpdateLayout();
        var shot = SnapshotTrackScreen(area);
        // The real screen waits, invisible, while its picture pours out of the player.
        YouTubeLyricsOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 0, TimeSpan.Zero) { FillBehavior = FillBehavior.HoldEnd });
        Bounce(FooterSurface, -6, 420);
        if (settings.AeroTheme) Bounce(AeroFooterGlass, -6, 420);
        RunGenie(shot, area, target, from, 0, 560, () => YouTubeLyricsOverlay.BeginAnimation(OpacityProperty, null));
    }

    void AnimateTrackScreenClose(Action completed)
    {
        double from = genieTick != null ? genieT : 0;
        StopGenie(false);
        YouTubeLyricsOverlay.BeginAnimation(OpacityProperty, null);
        if (!PlayerMotionActive) { UI.Motion.Conceal(YouTubeLyricsOverlay, completed); return; }
        var target = FooterTarget(out var area);
        var shot = SnapshotTrackScreen(area);
        UI.Motion.Reset(YouTubeLyricsOverlay);
        YouTubeLyricsOverlay.Visibility = Visibility.Collapsed;
        completed();
        RunGenie(shot, area, target, from, 1, 620, () => { });
    }

    bool trackScreenMorphing => false;

    void ResetTrackScreenTransform()
    {
        StopGenie(false);
        YouTubeLyricsOverlay.BeginAnimation(OpacityProperty, null);
    }

    /// <summary>A damped vertical recoil: down by <paramref name="depth"/>, a small rebound, then rest.</summary>
    void Bounce(FrameworkElement element, double depth, int milliseconds)
    {
        if (!PlayerMotionActive || !element.IsVisible) return;
        if (element.RenderTransform is not TranslateTransform { IsFrozen: false } shift)
        {
            if (element.RenderTransform != Transform.Identity && element.RenderTransform is not TranslateTransform) return;
            shift = new TranslateTransform();
            element.RenderTransform = shift;
        }
        var frames = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(milliseconds), FillBehavior = FillBehavior.Stop };
        double t = milliseconds;
        frames.KeyFrames.Add(new EasingDoubleKeyFrame(depth, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(t * .18)), Frozen(new CubicEase { EasingMode = EasingMode.EaseOut })));
        frames.KeyFrames.Add(new EasingDoubleKeyFrame(-depth * .38, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(t * .45)), SpringOut));
        frames.KeyFrames.Add(new EasingDoubleKeyFrame(depth * .14, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(t * .7)), SpringOut));
        frames.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(t)), SpringOut));
        shift.BeginAnimation(TranslateTransform.YProperty, frames);
    }

    /// <summary>A springy scale pop around the element centre.</summary>
    void Pop(FrameworkElement element, double amount)
    {
        if (!PlayerMotionActive || !element.IsVisible) return;
        if (element.RenderTransform is not ScaleTransform { IsFrozen: false } scale)
        {
            if (element.RenderTransform != Transform.Identity) return;
            scale = new ScaleTransform();
            element.RenderTransform = scale;
        }
        element.RenderTransformOrigin = new Point(.5, .5);
        var frames = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(360), FillBehavior = FillBehavior.Stop };
        frames.KeyFrames.Add(new EasingDoubleKeyFrame(1 - amount * .5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(70)), SpringOut));
        frames.KeyFrames.Add(new EasingDoubleKeyFrame(1 + amount, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(170)), SpringOut));
        frames.KeyFrames.Add(new EasingDoubleKeyFrame(1 - amount * .15, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(270)), SpringOut));
        frames.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(360)), SpringOut));
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, frames);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, frames);
    }

    /// <summary>New track: the footer title block slides in from the right while fading up.</summary>
    void SlideInTrackInfo(FrameworkElement info)
    {
        if (!PlayerMotionActive || !info.IsVisible) return;
        if (info.RenderTransform is not TranslateTransform { IsFrozen: false } shift)
        {
            if (info.RenderTransform != Transform.Identity) return;
            shift = new TranslateTransform();
            info.RenderTransform = shift;
        }
        shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(22, 0, TimeSpan.FromMilliseconds(420)) { EasingFunction = UI.Motion.Decelerate, FillBehavior = FillBehavior.Stop });
        info.BeginAnimation(OpacityProperty, new DoubleAnimation(0.15, 1, TimeSpan.FromMilliseconds(300)) { EasingFunction = UI.Motion.Gentle, FillBehavior = FillBehavior.Stop });
        Pop(FooterArtworkFrame, .1);
    }
}
