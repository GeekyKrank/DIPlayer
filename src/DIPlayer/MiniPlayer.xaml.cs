using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Threading;
using DIPlayer.Core;

namespace DIPlayer;

public partial class MiniPlayer : Window
{
    readonly Func<int, Task> command;
    readonly Action restore;
    readonly Action sync;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr handle, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)] struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }

    public MiniPlayer(Func<int, Task> command, Action restore, Action sync)
    {
        this.command = command; this.restore = restore; this.sync = sync;
        InitializeComponent();
        timer.Tick += (_, _) => sync();
        SourceInitialized += (_, _) => { int rounded = 2; DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 33, ref rounded, sizeof(int)); };
        Closed += (_, _) => timer.Stop();
    }
    public void ShowAbove(Window main)
    {
        UI.Motion.SetEnabled(this, UI.Motion.GetEnabled(main));
        if (IsVisible) { sync(); return; }
        // Create the source before converting monitor pixels to this window's DIP units.
        new WindowInteropHelper(this).EnsureHandle();
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var area = SystemParameters.WorkArea;
        if (GetMonitorInfo(MonitorFromWindow(new WindowInteropHelper(main).Handle, 2), ref info))
        {
            var transform = PresentationSource.FromVisual(main)?.CompositionTarget?.TransformFromDevice ?? System.Windows.Media.Matrix.Identity;
            var first = transform.Transform(new Point(info.Work.Left, info.Work.Top));
            var last = transform.Transform(new Point(info.Work.Right, info.Work.Bottom));
            area = new System.Windows.Rect(first, last);
        }
        Width = Math.Min(400, area.Width - 16);
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Top + 16;
        sync(); Show();
    }
    public void Update(Track? track, bool playing, bool previous, bool next)
    {
        if (!IsVisible) return;
        TrackTitle.Text = track?.Title ?? "DIPlayer";
        TrackArtist.Text = track?.Artist ?? "Choose a track";
        if (Cover.Url != track?.Artwork) Cover.Url = track?.Artwork;
        ToggleButton.Content = playing ? UI.Symbols.Pause : UI.Symbols.Play;
        PreviousButton.IsEnabled = previous;
        NextButton.IsEnabled = next;
        PreviousButton.ToolTip = previous ? "Previous" : "Start of queue";
        NextButton.ToolTip = next ? "Next" : "End of queue";
    }
    bool aero;
    /// <summary>Frutiger Aero skin: glossy blue glass bar, white type, a silver play orb.</summary>
    public void ApplyAero(bool on, Style? playOrb)
    {
        if (aero == on) return;
        aero = on;
        UI.AeroPalette.SetKeep(Frame, on);
        if (on)
        {
            var glass = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            glass.GradientStops.Add(new GradientStop(Color.FromRgb(0x86, 0xCE, 0xF8), 0));
            glass.GradientStops.Add(new GradientStop(Color.FromRgb(0x4C, 0xA2, 0xE6), .45));
            glass.GradientStops.Add(new GradientStop(Color.FromRgb(0x34, 0x88, 0xD6), .8));
            glass.GradientStops.Add(new GradientStop(Color.FromRgb(0x3C, 0x92, 0xDC), 1));
            glass.Freeze();
            Background = glass; Frame.Background = glass;
            Frame.BorderBrush = new SolidColorBrush(Color.FromArgb(0xE0, 0xFF, 0xFF, 0xFF));
            Gloss.Visibility = Visibility.Visible; Frame.Padding = new Thickness(9, 7, 12, 7); Gloss.Margin = new Thickness(-8, -6, -11, 0); if (Frame.Child is Grid layout) layout.ColumnDefinitions[4].Width = new GridLength(44);
            CoverFrame.Background = new SolidColorBrush(Color.FromArgb(0x50, 0xFF, 0xFF, 0xFF));
            CoverFrame.BorderBrush = Brushes.White; CoverFrame.BorderThickness = new Thickness(1);
            Foreground = Brushes.White;
            TrackArtist.Foreground = new SolidColorBrush(Color.FromRgb(0xDC, 0xEE, 0xFF));
            HideButton.Foreground = new SolidColorBrush(Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF));
            foreach (var button in new[] { RestoreButton, PreviousButton, NextButton }) button.Foreground = Brushes.White;
            if (playOrb != null)
            {
                ToggleButton.ClearValue(TemplateProperty);
                ToggleButton.Style = playOrb;
                ToggleButton.Width = ToggleButton.Height = 34;
                ToggleButton.Margin = new Thickness(3, 0, 3, 0);
                ToggleButton.FontSize = 13;
            }
        }
        else
        {
            static SolidColorBrush Hex(uint argb) => new(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
            Background = Hex(0xFF101010); Foreground = Hex(0xFFEEEEEE); Frame.ClearValue(Border.BackgroundProperty); Frame.Padding = new Thickness(9, 7, 9, 7); if (Frame.Child is Grid layout) layout.ColumnDefinitions[4].Width = new GridLength(36);
            Frame.BorderBrush = Hex(0xFF303030);
            Gloss.Visibility = Visibility.Collapsed;
            CoverFrame.Background = Hex(0xFF242424); CoverFrame.ClearValue(Border.BorderBrushProperty); CoverFrame.ClearValue(Border.BorderThicknessProperty);
            TrackArtist.Foreground = Hex(0xFF999999);
            HideButton.Foreground = Hex(0xFF888888);
            foreach (var button in new[] { RestoreButton, PreviousButton, NextButton }) button.ClearValue(ForegroundProperty);
            ToggleButton.ClearValue(StyleProperty);
            ToggleButton.Template = (ControlTemplate)FindResource("RoundPlaybackTemplate");
            ToggleButton.Width = ToggleButton.Height = 30;
            ToggleButton.Margin = new Thickness(3, 0, 3, 0);
            ToggleButton.FontSize = 13;
        }
    }
    void MiniVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (timer == null) return;
        if (IsVisible) { sync(); timer.Start(); } else timer.Stop();
    }
    async void PreviousClick(object sender, RoutedEventArgs e) { await command(-1); sync(); }
    async void NextClick(object sender, RoutedEventArgs e) { await command(1); sync(); }
    async void ToggleClick(object sender, RoutedEventArgs e) { await command(0); sync(); }
    void HideClick(object sender, RoutedEventArgs e) => Hide();
    void RestoreClick(object sender, RoutedEventArgs e) { e.Handled = true; restore(); }
    void MiniPointerDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject element)
            for (var node = element; node != null && node != this; node = node is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
                if (node is System.Windows.Controls.Primitives.ButtonBase) return;
        if (e.ClickCount == 2) { restore(); e.Handled = true; }
    }
}
