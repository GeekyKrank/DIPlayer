namespace DIPlayer;

public partial class MainWindow
{
    async Task VerifyWallpaper(string directory)
    {
        async Task WaitForFrameAfter(int frame)
        {
            for (int i = 0; i < 60 && (WallpaperVideo.Source == null || wallpaperFrame == frame); i++)
                await Task.Delay(50);
            CheckInteraction(WallpaperVideo.Source != null && wallpaperFrame != frame, "Wallpaper frames did not advance");
        }

        CheckInteraction(AnimatedWallpaperPreference.IsChecked == true && wallpaperPlayback != null,
            "Wallpaper animation is not enabled by default");
        await WaitForFrameAfter(wallpaperFrame);
        Capture(Path.Combine(directory, "animated-wallpaper.png"));

        YouTubeLyricsOverlay.Visibility = System.Windows.Visibility.Visible;
        int coveredFrame = wallpaperFrame;
        await Task.Delay(150);
        CheckInteraction(wallpaperPlayback == null && wallpaperFrame == coveredFrame && WallpaperVideo.Source != null,
            "Wallpaper kept decoding under the lyrics screen");
        YouTubeLyricsOverlay.Visibility = System.Windows.Visibility.Collapsed;
        await WaitForFrameAfter(coveredFrame);

        AnimatedWallpaperPreference.IsChecked = false;
        PreferenceChanged(this, new System.Windows.RoutedEventArgs());
        await Task.Delay(150);
        CheckInteraction(!settings.AnimatedWallpaper && WallpaperVideo.Source == null && wallpaperPlayback == null,
            "Disabling animation did not restore the static wallpaper");
        Capture(Path.Combine(directory, "static-wallpaper.png"));
        await File.WriteAllTextAsync(Path.Combine(directory, "wallpaper-check.txt"),
            "PASS wallpaper advances, pauses behind lyrics, resumes and switches to the static photo without a stale frame.");
    }
}
