using System.Diagnostics;
using System.Text.Json;
using System.Windows;
namespace DIPlayer;

public partial class MainWindow
{
    bool youtubeKeepCards, youtubeOpeningCollection;
    int youtubeCollectionRequest;
    YouTubeItem? youtubeCollection;
    sealed record PendingYouTubeTrack(string VideoId, DateTime Expires);
    PendingYouTubeTrack? youtubePendingTrack;

    PendingYouTubeTrack? PresentYouTubeTrack(YouTubeItem? item, string? id)
    {
        ClearPendingYouTubeTrack();
        if (item == null || id == null || youtubeState?.VideoId == id) return null;

        youtubePendingTrack = new(id, DateTime.UtcNow.AddSeconds(8));
        youtubeTimer.Interval = TimeSpan.FromMilliseconds(150);
        YouTubeNowTitle.Text = item.Title;
        YouTubeNowArtist.Text = "Starting playback…";
        YouTubeNowArtwork.Url = item.Artwork;
        YouTubeViewStat.Visibility = YouTubeLikeStat.Visibility = Visibility.Collapsed;
        YouTubePosition.IsEnabled = false;
        progressFrameTimer.Stop();
        YouTubePosition.Value = 0;
        SetFooterTime(true, 0, 0);
        return youtubePendingTrack;
    }

    void ClearPendingYouTubeTrack()
    {
        if (youtubePendingTrack == null) return;
        youtubePendingTrack = null;
        youtubeTimer.Interval = TimeSpan.FromSeconds(1);
    }

    async Task PlayYouTubeKey(string key, bool seedQueue = true, bool videoCard = false, YouTubeItem? item = null)
    {
        if (musicBrowser?.CoreWebView2 is not { } core) return;
        int generation = browserGeneration;
        if (clipMode && publicClipBrowser != null) CloseTrackClip();
        if (seedQueue) SeedYouTubeQueue(key);
        string? id = VideoIdFromWatchKey(key);
        youtubeSelectedVideoId = id != null && (videoCard || youtubeQueueVideoIds.Contains(id)) ? id : null;
        youtubeKeepCards = true;
        youtubePaginationRevision++;
        var pending = PresentYouTubeTrack(item ?? youtubeItems.FirstOrDefault(candidate => candidate.Key == key), id);
        try
        {
            // Set queue ownership in the same browser call that starts playback.
            string result = await core.ExecuteScriptAsync(YouTubeQueueScript() + YouTubeBridge.Navigate(key));
            if (generation != browserGeneration || !browserMode) return;
            if (result == "false" && ReferenceEquals(youtubePendingTrack, pending)) ClearPendingYouTubeTrack();
            if (YouTubeNativePanel.Visibility != Visibility.Visible || youtubeWebsiteVisible) ShowYouTubeNative();
            else await RefreshYouTubeNative();
        }
        catch
        {
            if (ReferenceEquals(youtubePendingTrack, pending)) ClearPendingYouTubeTrack();
            throw;
        }
    }

    void CancelYouTubeCollectionLoad()
    {
        youtubeCollectionRequest++;
        youtubeOpeningCollection = false;
        YouTubeCollectionLoadMessage.Visibility = Visibility.Collapsed;
    }

    async Task ActivateYouTubeItem(YouTubeItem item)
    {
        if (youtubeOpeningCollection || musicBrowser?.CoreWebView2 is not { } core) return;
        if (item.Kind == "Track") { await PlayYouTubeKey(item.Key, videoCard: item.IsVideo, item: item); return; }
        if (item.Kind is "Browse" or "Artist") { await NavigateYouTube(item.Key, item.Title); return; }
        if (!Uri.TryCreate("https://music.youtube.com" + item.Key, UriKind.Absolute, out var target)
            || target.Host != "music.youtube.com") return;

        int generation = browserGeneration;
        int request = ++youtubeCollectionRequest;
        bool Current() => generation == browserGeneration && request == youtubeCollectionRequest && browserMode;
        bool showHeader = item.Kind != "Single";
        var previousView = CaptureYouTubeView();
        youtubeOpeningCollection = true;
        if (showHeader)
        {
            RememberYouTubeView(previousView);
            youtubeCollection = item;
            youtubeArtistPage = null;
            youtubeQueueView = false;
            youtubeKeepCards = true;
            youtubeExpectedRoute = youtubeRequestedArtist = null;
            youtubeItems.Clear();
            YouTubeHeading.Text = item.Kind == "Album" ? "Album" : "Playlist";
            youtubeCollectionArtistName = item.ArtistName;
            YouTubeCollectionTitle.Text = item.Title;
            YouTubeCollectionSubtitle.Text = item.Subtitle;
            YouTubeCollectionDescription.Text = "";
            YouTubeCollectionArtwork.Url = item.Artwork;
            YouTubeCollectionLoadMessage.Text = "Loading tracks…";
            YouTubeCollectionLoadMessage.Visibility = Visibility.Visible;
            YouTubeEmpty.Visibility = Visibility.Collapsed;
            UpdateYouTubeShelves(target.AbsoluteUri);
            UI.SmoothScroll.Stop(YouTubeCardsScroll);
            YouTubeCardsScroll.ScrollToTop();
        }

        try
        {
            if (await core.ExecuteScriptAsync(YouTubeBridge.Navigate(item.Key)) == "false" && Current())
                core.Navigate(target.AbsoluteUri);

            var clock = Stopwatch.StartNew();
            while (Current() && clock.Elapsed < TimeSpan.FromSeconds(11))
            {
                string json = await core.ExecuteScriptAsync(YouTubeBridge.CollectionSnapshot);
                if (!Current()) return;
                if (json.Length <= 1024 * 1024 && JsonSerializer.Deserialize<YouTubeState>(json) is { Page.Title.Length: > 0 } detail &&
                    CollectionMatches(detail, target, item.Title, previousView.Collection?.Title))
                {
                    var tracks = detail.Items.Where(track => track.Kind == "Track").DistinctBy(track => track.Key).ToArray();
                    if (tracks.Length > 0)
                    {
                        if (!showHeader && tracks.Length == 1)
                        {
                            SeedYouTubeQueue(tracks[0].Key, tracks);
                            await PlayYouTubeKey(tracks[0].Key, false, tracks[0].IsVideo, tracks[0]);
                            return;
                        }
                        if (!showHeader) RememberYouTubeView(previousView);
                        ShowLoadedYouTubeCollection(item, detail, tracks);
                        return;
                    }
                }

                await Task.Delay(clock.ElapsedMilliseconds < 1800 ? 100 : 250);
            }
        }
        catch (Exception error) when (!Current() &&
            (error is InvalidOperationException or System.Runtime.InteropServices.COMException)) { }
        finally
        {
            if (Current())
            {
                youtubeOpeningCollection = false;
                if (showHeader && youtubeItems.Count == 0)
                    YouTubeCollectionLoadMessage.Text = "Could not load tracks. Go back and try again.";
                else YouTubeCollectionLoadMessage.Visibility = Visibility.Collapsed;
                SyncYouTubeNavigation();
            }
        }
    }

    static bool CollectionMatches(YouTubeState detail, Uri target, string title, string? previousTitle)
    {
        string header = detail.Page!.Title;
        if (header.Equals(title, StringComparison.OrdinalIgnoreCase)) return true;
        return !header.Equals(previousTitle, StringComparison.OrdinalIgnoreCase) && YouTubeRouteMatches(detail.Url, target.PathAndQuery);
    }

    void ShowLoadedYouTubeCollection(YouTubeItem item, YouTubeState detail, YouTubeItem[] tracks)
    {
        string? artwork = detail.Page?.Artwork is string art && art.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? art : item.Artwork;
        youtubeCollection = item with { Artwork = artwork };
        youtubeQueueView = false;
        youtubeKeepCards = true;
        SetYouTubeItems(tracks);
        YouTubeHeading.Text = item.Kind == "Album" ? "Album" : "Playlist";
        youtubeCollectionArtistName = detail.Page?.ArtistName;
        YouTubeCollectionDescription.Text = detail.Page?.Description ?? "";
        YouTubeCollectionTitle.Text = detail.Page?.Title is { Length: > 0 } title ? title : item.Title;
        YouTubeCollectionSubtitle.Text = item.Subtitle + " · " + tracks.Length + " tracks";
        YouTubeCollectionArtwork.Url = artwork;
        YouTubeCollectionLoadMessage.Visibility = Visibility.Collapsed;
        UpdateYouTubeShelves(detail.Url);
        UI.SmoothScroll.Stop(YouTubeCardsScroll);
        YouTubeCardsScroll.ScrollToTop();
        YouTubeStatus.Text = tracks.Length + " tracks · YouTube Music";
        YouTubeEmpty.Visibility = Visibility.Collapsed;
    }

    async void PlayYouTubeCollection(object sender, RoutedEventArgs e)
    {
        var first = youtubeItems.FirstOrDefault(item => item.Kind == "Track");
        if (first != null) await Guard(() => PlayYouTubeKey(first.Key, item: first));
    }
}
