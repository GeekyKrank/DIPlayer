using System.Windows.Input;

namespace DIPlayer;

public partial class MainWindow
{
    readonly System.Windows.Threading.DispatcherTimer volumeSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    void RememberVolume(double value)
    {
        settings.Volume = Math.Clamp(value, 0, 1);
        ScheduleSettingsSave();
    }
    // Debounced settings save (volume, shuffle, repeat); skipped during self-tests so they never touch the user's settings.
    void ScheduleSettingsSave()
    {
        volumeSaveTimer.Stop();
        if (DiagnosticLibraryDirectory() == null) volumeSaveTimer.Start();
    }
    /// <summary>Debounced settings save (shares the volume timer, which writes the whole settings file).</summary>
    void SaveSettingsSoon()
    {
        volumeSaveTimer.Stop();
        if (DiagnosticLibraryDirectory() == null) volumeSaveTimer.Start();
    }
    bool volumeDragging;
    void UpdateVolumePointer(double x)
    {
        double fraction = Math.Clamp((x - 7) / Math.Max(1, VolumeSlider.ActualWidth - 14), 0, 1);
        VolumeSlider.Value = fraction;
        VolumeSlider.ToolTip = $"Volume: {fraction:P0}";
    }
    void VolumePointerDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        VolumeSlider.Focus();
        volumeDragging = VolumeSlider.CaptureMouse();
        UpdateVolumePointer(e.GetPosition(VolumeSlider).X);
    }
    void VolumePointerMove(object sender, MouseEventArgs e)
    {
        if (!volumeDragging || !VolumeSlider.IsMouseCaptured) return;
        e.Handled = true;
        UpdateVolumePointer(e.GetPosition(VolumeSlider).X);
    }
    void VolumePointerUp(object sender, MouseButtonEventArgs e)
    {
        if (!volumeDragging) return;
        e.Handled = true;
        UpdateVolumePointer(e.GetPosition(VolumeSlider).X);
        volumeDragging = false;
        VolumeSlider.ReleaseMouseCapture();
    }
    void VolumeCaptureLost(object sender, MouseEventArgs e) => volumeDragging = false;
}
