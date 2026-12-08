using System.Windows;
using System.Windows.Media;

namespace DIPlayer;

public partial class MainWindow
{
    void CycleRepeat(object sender, RoutedEventArgs e)
    {
        settings.RepeatMode = (settings.RepeatMode + 1) % 3;
        SyncPlaybackModes();
        ScheduleSettingsSave();
    }
    void ToggleShuffle(object sender, RoutedEventArgs e)
    {
        // SoundCloud: off -> shuffle -> smart shuffle (mixes in similar tracks) -> off. YouTube keeps on/off.
        if (!browserMode && settings.Shuffle && !settings.SmartShuffle) settings.SmartShuffle = true;
        else { settings.Shuffle = !settings.Shuffle; settings.SmartShuffle = false; }
        queue.ResetNavigation();
        if (SmartShuffleOn) { ShuffleUpcoming(); SetStatus("Smart shuffle: your tracks mixed with similar ones"); }
        SyncPlaybackModes();
        ScheduleSettingsSave();
    }
    void SyncPlaybackModes()
    {
        settings.RepeatMode = Math.Clamp(settings.RepeatMode, 0, 2);
        RepeatButton.Content = settings.RepeatMode == 2 ? UI.Symbols.RepeatOne : UI.Symbols.Repeat;
        RepeatButton.ToolTip = settings.RepeatMode switch { 1 => "Repeat playlist", 2 => "Repeat one track", _ => "Repeat off" };
        ShuffleButton.ToolTip = SmartShuffleOn ? "Smart shuffle on (with similar tracks)" : settings.Shuffle ? "Shuffle on" : "Shuffle off";
        RepeatButton.Foreground = settings.RepeatMode == 0 ? Brushes.Gray : Brushes.White;
        ShuffleButton.Foreground = settings.Shuffle ? Brushes.White : Brushes.Gray;
        RepeatButton.Background = settings.RepeatMode == 0 ? Brushes.Transparent : new SolidColorBrush(Color.FromRgb(45, 45, 45));
        ShuffleButton.Background = SmartShuffleOn ? new SolidColorBrush(Color.FromRgb(255, 85, 0)) : settings.Shuffle ? new SolidColorBrush(Color.FromRgb(45, 45, 45)) : Brushes.Transparent;
        System.Windows.Automation.AutomationProperties.SetName(RepeatButton, (string)RepeatButton.ToolTip);
        System.Windows.Automation.AutomationProperties.SetName(ShuffleButton, (string)ShuffleButton.ToolTip);
    }
}
