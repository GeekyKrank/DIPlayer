using System.Diagnostics;
using System.IO.Compression;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DIPlayer;

public partial class MainWindow
{
    const int WallpaperFps = 24;
    CancellationTokenSource? wallpaperPlayback;
    int wallpaperFrame = -1;
    bool wallpaperUnavailable;
    string? albumBackdropArtwork;

    void InitializeAlbumBackdrop()
    {
        System.ComponentModel.DependencyPropertyDescriptor.FromProperty(System.Windows.Controls.Image.SourceProperty, typeof(UI.Artwork))
            .AddValueChanged(YouTubeCollectionArtwork, (_, _) => UpdateAlbumBackdropImage());
    }

    void UpdateAlbumBackdropImage()
    {
        // The small header cover is released when it scrolls out of view.
        // Keep this reference for the album page until its artwork URL changes.
        if (AlbumBackdrop.Visibility == Visibility.Visible && YouTubeCollectionArtwork.Url == albumBackdropArtwork
            && YouTubeCollectionArtwork.Source is { } image) AlbumBackdropImage.Source = image;
    }

    void SyncWallpaper()
    {
        if (settings.AeroTheme)
        {
            AlbumBackdrop.Visibility = WallpaperLayer.Visibility = Visibility.Collapsed;
            StopWallpaper();
            SyncAeroChrome();
            return;
        }
        bool album = browserMode && !youtubeQueueView && youtubeCollection is { Kind: "Album", Artwork.Length: > 0 };
        string? artwork = album ? youtubeCollection!.Artwork : null;
        if (artwork != albumBackdropArtwork)
        {
            albumBackdropArtwork = artwork;
            AlbumBackdropImage.Source = null;
        }
        AlbumBackdrop.Visibility = album ? Visibility.Visible : Visibility.Collapsed;
        WallpaperLayer.Visibility = album ? Visibility.Collapsed : Visibility.Visible;
        UpdateAlbumBackdropImage();
        bool visible = IsVisible && WindowState != WindowState.Minimized;
        if (album || !settings.AnimatedWallpaper || !visible || quitting)
        {
            StopWallpaper();
            return;
        }
        if (YouTubeLyricsOverlay.IsVisible)
        {
            // Keep the last frame for the lyrics fade-out, but release the decoder.
            StopWallpaper(keepFrame: true);
            return;
        }
        if (wallpaperUnavailable || wallpaperPlayback != null) return;

        var playback = new CancellationTokenSource();
        wallpaperPlayback = playback;
        _ = PlayWallpaperAsync(playback, wallpaperFrame);
    }

    async Task PlayWallpaperAsync(CancellationTokenSource playback, int lastFrame)
    {
        try
        {
            await Task.Run(() => DecodeWallpaperAsync(lastFrame, playback.Token), playback.Token);
        }
        catch (OperationCanceledException) when (playback.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or FileFormatException)
        {
            if (ReferenceEquals(wallpaperPlayback, playback))
            {
                wallpaperPlayback = null;
                wallpaperUnavailable = true;
                StopWallpaper();
            }
        }
        finally
        {
            if (ReferenceEquals(wallpaperPlayback, playback)) wallpaperPlayback = null;
            playback.Dispose();
        }
    }

    async Task DecodeWallpaperAsync(int lastFrame, CancellationToken cancellation)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "liquid-backdrop.zip");
        using var archive = ZipFile.OpenRead(path);
        var frames = archive.Entries.Where(entry => entry.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            .OrderBy(entry => entry.Name, StringComparer.Ordinal).ToArray();
        if (frames.Length == 0) throw new InvalidDataException("No wallpaper frames");

        using var bytes = new MemoryStream();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1000d / WallpaperFps));
        var clock = Stopwatch.StartNew();
        int start = lastFrame < 0 ? 0 : (lastFrame + 1) % frames.Length;
        int previous = -1;
        do
        {
            cancellation.ThrowIfCancellationRequested();
            int index = (start + (int)(clock.Elapsed.TotalSeconds * WallpaperFps % frames.Length)) % frames.Length;
            if (index == previous) continue;

            bytes.SetLength(0);
            using (var frame = frames[index].Open()) frame.CopyTo(bytes);
            bytes.Position = 0;
            var image = BitmapFrame.Create(bytes, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            image.Freeze();

            // Backpressure keeps at most one decoded frame waiting for the UI.
            await Dispatcher.InvokeAsync(() =>
            {
                WallpaperVideo.Source = image;
                WallpaperPhoto.Visibility = Visibility.Collapsed;
                wallpaperFrame = index;
            }, DispatcherPriority.Background, cancellation).Task.ConfigureAwait(false);
            previous = index;
        } while (await timer.WaitForNextTickAsync(cancellation).ConfigureAwait(false));
    }

    void StopWallpaper(bool keepFrame = false)
    {
        var playback = wallpaperPlayback;
        wallpaperPlayback = null;
        playback?.Cancel();
        if (keepFrame) return;

        WallpaperVideo.Source = null;
        WallpaperPhoto.Visibility = Visibility.Visible;
        wallpaperFrame = -1;
    }
}
