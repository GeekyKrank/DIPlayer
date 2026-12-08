using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DIPlayer.UI;

/// <summary>
/// Frutiger Aero recolouring. The dark interface uses literal colours throughout its templates,
/// so instead of duplicating every template the palette remaps neutral greys on load:
/// dark surfaces become blue glass, grey strokes become white highlights, grey text becomes
/// light, and slider fills turn green. Originals are kept and restored when the theme is off.
/// </summary>
public static class AeroPalette
{
    /// <summary>Marks a subtree that already carries its own Aero styling.</summary>
    public static readonly DependencyProperty KeepProperty = DependencyProperty.RegisterAttached(
        "Keep", typeof(bool), typeof(AeroPalette), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));
    public static bool GetKeep(DependencyObject d) => (bool)d.GetValue(KeepProperty);
    public static void SetKeep(DependencyObject d, bool value) => d.SetValue(KeepProperty, value);

    enum Role { Surface, Stroke, Text }
    sealed record Change(object Original, Brush Applied);

    static readonly ConditionalWeakTable<DependencyObject, Dictionary<DependencyProperty, Change>> changes = new();
    static readonly List<WeakReference<DependencyObject>> touched = [];
    static bool registered;

    public static bool Active { get; private set; }

    public static void SetActive(bool active, IEnumerable<Window> windows)
    {
        if (!registered)
        {
            registered = true;
            EventManager.RegisterClassHandler(typeof(FrameworkElement), FrameworkElement.LoadedEvent,
                new RoutedEventHandler((s, _) => { if (Active && s is DependencyObject d) Apply(d); }), true);
        }
        foreach (var window in windows)
            if (hooked.Add(window)) window.LayoutUpdated += (_, _) => ScheduleWalk(window);
        if (Active == active) return;
        Active = active;
        if (active) foreach (var window in windows) Walk(window);
        else { Restore(); visited = new(); }
    }

    // Content inside panels that were never templated is not loaded through the visual tree;
    // a debounced walk after layout catches it once it appears. Visited elements cost one lookup.
    static readonly HashSet<Window> hooked = [];
    static ConditionalWeakTable<DependencyObject, object> visited = new();
    static readonly object seen = new();
    static System.Windows.Threading.DispatcherTimer? walkTimer;
    static readonly HashSet<Window> pendingWalks = [];
    static void ScheduleWalk(Window window)
    {
        if (!Active) return;
        pendingWalks.Add(window);
        if (walkTimer == null)
        {
            walkTimer = new(System.Windows.Threading.DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromMilliseconds(400) };
            walkTimer.Tick += (_, _) =>
            {
                walkTimer!.Stop();
                var windows = pendingWalks.ToArray();
                pendingWalks.Clear();
                if (Active) foreach (var w in windows) Walk(w);
            };
        }
        if (!walkTimer.IsEnabled) walkTimer.Start();
    }

    static void Walk(DependencyObject root)
    {
        if (visited.TryGetValue(root, out _)) { WalkChildren(root); return; }
        visited.AddOrUpdate(root, seen);
        Apply(root);
        WalkChildren(root);
    }

    static void WalkChildren(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++) Walk(VisualTreeHelper.GetChild(root, i));
    }

    static void Restore()
    {
        foreach (var reference in touched)
        {
            if (!reference.TryGetTarget(out var d) || !changes.TryGetValue(d, out var map)) continue;
            foreach (var (property, change) in map)
            {
                // Code-behind may have replaced the colour since; keep its newer value.
                if (!ReferenceEquals(d.ReadLocalValue(property), change.Applied)) continue;
                if (change.Original == DependencyProperty.UnsetValue) d.ClearValue(property);
                else d.SetValue(property, change.Original);
            }
            changes.Remove(d);
        }
        touched.Clear();
    }

    static void Apply(DependencyObject d)
    {
        if (GetKeep(d)) return;
        switch (d)
        {
            case Border b: Map(b, Border.BackgroundProperty, Role.Surface); Map(b, Border.BorderBrushProperty, Role.Stroke); break;
            case Panel p: Map(p, Panel.BackgroundProperty, Role.Surface); break;
            case Shape s: Map(s, Shape.FillProperty, Role.Surface); Map(s, Shape.StrokeProperty, Role.Stroke); break;
            case TextBlock t: Map(t, TextBlock.ForegroundProperty, Role.Text); break;
        }
        if (d is Control c)
        {
            Map(c, Control.BackgroundProperty, Role.Surface);
            Map(c, Control.BorderBrushProperty, Role.Stroke);
            Map(c, Control.ForegroundProperty, Role.Text);
        }
    }

    static void Map(DependencyObject d, DependencyProperty property, Role role)
    {
        if (changes.TryGetValue(d, out var map) && map.ContainsKey(property)) return;
        var source = DependencyPropertyHelper.GetValueSource(d, property);
        if (source.IsExpression || source.IsAnimated || source.IsCoerced) return;
        if (source.BaseValueSource is BaseValueSource.Default or BaseValueSource.Inherited or BaseValueSource.Unknown
            or BaseValueSource.StyleTrigger or BaseValueSource.TemplateTrigger or BaseValueSource.ParentTemplateTrigger) return;
        if (d.GetValue(property) is not Brush brush) return;
        var mapped = MapBrush(brush, role, d);
        if (mapped == null) return;
        if (map == null) { map = []; changes.Add(d, map); touched.Add(new(d)); }
        map[property] = new(d.ReadLocalValue(property), mapped);
        d.SetValue(property, mapped);
    }

    static Brush? MapBrush(Brush brush, Role role, DependencyObject d)
    {
        bool popup = role == Role.Surface && InPopup(d);
        switch (brush)
        {
            case SolidColorBrush solid:
            {
                if (role == Role.Surface && IsLight(solid.Color) && solid.Color.A > 0 && InSliderFill(d)) return SliderFill;
                var color = MapColor(solid.Color, role, popup, false);
                if (color == solid.Color) return null;
                var result = new SolidColorBrush(color) { Opacity = solid.Opacity };
                result.Freeze();
                return result;
            }
            case GradientBrush gradient:
            {
                var copy = gradient.CloneCurrentValue();
                bool changed = false;
                foreach (var stop in copy.GradientStops)
                {
                    var color = MapColor(stop.Color, role, popup, true);
                    if (color != stop.Color) { stop.Color = color; changed = true; }
                }
                if (!changed) return null;
                copy.Freeze();
                return copy;
            }
            default: return null;
        }
    }

    static Color MapColor(Color c, Role role, bool popup, bool gradient)
    {
        if (c.A == 0) return c;
        byte max = Math.Max(c.R, Math.Max(c.G, c.B)), min = Math.Min(c.R, Math.Min(c.G, c.B));
        if (max - min > 48) return c; // real colours (errors, accents) stay as designed
        double light = (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255, alpha = c.A / 255d;
        switch (role)
        {
            case Role.Surface when light < .22:
                if (popup) return Color.FromArgb((byte)(255 * Math.Max(alpha, .94)), 26, 82, 142);
                return Color.FromArgb((byte)(255 * alpha * (gradient ? .12 : .36)), 52, 138, 212);
            case Role.Surface when light < .62:
                return Color.FromArgb((byte)(255 * alpha * .4), 255, 255, 255);
            case Role.Stroke when light < .62:
                return Color.FromArgb((byte)(255 * alpha * .55), 255, 255, 255);
            case Role.Text when light is > .35 and < .85:
                return Color.FromArgb(c.A, 226, 242, 255);
            default:
                return c;
        }
    }

    static bool IsLight(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255 >= .62;

    static readonly Brush SliderFill = CreateSliderFill();
    static Brush CreateSliderFill()
    {
        var brush = new LinearGradientBrush(Color.FromRgb(0xB8, 0xF5, 0x7A), Color.FromRgb(0x3F, 0xB8, 0x2A), 90);
        brush.Freeze();
        return brush;
    }

    static bool InSliderFill(DependencyObject d)
    {
        bool repeat = false;
        for (int depth = 0; d != null && depth < 8; depth++)
        {
            if (d is RepeatButton) repeat = true;
            if (d is Slider) return repeat;
            d = VisualTreeHelper.GetParent(d) ?? (d as FrameworkElement)?.TemplatedParent!;
        }
        return false;
    }

    static bool InPopup(DependencyObject d)
    {
        DependencyObject? current = d;
        while (current != null)
        {
            var parent = current is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(current) : null;
            if (parent == null) return current.GetType().Name == "PopupRoot";
            current = parent;
        }
        return false;
    }
}
