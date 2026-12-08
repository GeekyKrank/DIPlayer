using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DIPlayer.Core;

namespace DIPlayer;

// Smart shuffle (your tracks + similar ones) and rich search (artists and playlists next to tracks).
public partial class MainWindow
{
    readonly HashSet<string> smartInjected = [];
    int smartPlayed;

    bool SmartShuffleOn => !browserMode && settings.Shuffle && settings.SmartShuffle;
    // Smart shuffle pre-shuffles the queue itself, so the queue then plays it in order.
    bool QueueShuffle => settings.Shuffle && !SmartShuffleOn;

    void ShuffleUpcoming()
    {
        int start = Math.Max(queue.Index + 1, 0);
        var list = queue.Tracks;
        for (int i = list.Count - 1; i > start; i--)
        {
            int j = Random.Shared.Next(start, i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
        queue.ResetNavigation();
        store.SaveQueue(list);
        SyncMiniPlayer();
    }

    // After every 3 of your own tracks, slip in one similar track right after the current one.
    async Task SmartShuffleInject(Track playing)
    {
        if (!SmartShuffleOn || smartInjected.Contains(playing.Id) || Discovery() is not { } api) return;
        if (++smartPlayed % 3 != 0) return;
        try
        {
            var known = queue.Tracks.Select(t => t.Id).ToHashSet();
            var related = (await api.Related(playing.Id, CancellationToken.None)).Tracks
                .Where(t => t.Access == "playable" && !known.Contains(t.Id)).ToList();
            if (related.Count == 0 || !SmartShuffleOn || current?.Id != playing.Id) return;
            var pick = related[Random.Shared.Next(Math.Min(related.Count, 5))];
            int at = Math.Clamp(queue.Index + 1, 0, queue.Tracks.Count);
            queue.Tracks.Insert(at, pick);
            smartInjected.Add(pick.Id);
            store.SaveQueue(queue.Tracks);
            SyncMiniPlayer();
            if (view == "queue") ShowQueue();
        }
        catch (Exception e) when (e is CatalogException or HttpRequestException) { }
    }

    async Task LoadSearchExtras(string text, CancellationToken ct, int generation)
    {
        SearchExtras.Children.Clear();
        SearchExtras.Visibility = Visibility.Collapsed;
        if (Discovery() is not { } api) return;
        try
        {
            var artistsTask = api.SearchArtists(text, ct);
            var playlistsTask = api.SearchPlaylists(text, ct);
            List<ArtistInfo> artists = [];
            List<PlaylistInfo> playlists = [];
            try { artists = await artistsTask; } catch (CatalogException) { }
            try { playlists = await playlistsTask; } catch (CatalogException) { }
            if (ct.IsCancellationRequested || generation != searchGeneration || view != "search") return;
            if (artists.Count > 0) SearchExtras.Children.Add(ExtrasRow("Artists", artists.Take(8).Select(ArtistChip)));
            if (playlists.Count > 0) SearchExtras.Children.Add(ExtrasRow("Playlists", playlists.Take(8).Select(PlaylistChip)));
            SearchExtras.Visibility = SearchExtras.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException) { }
        catch (HttpRequestException) { }
    }

    UIElement ExtrasRow(string title, IEnumerable<UIElement> items)
    {
        var root = new StackPanel { Margin = new Thickness(3, 0, 0, 10) };
        root.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var item in items) row.Children.Add(item);
        root.Children.Add(new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = row });
        return root;
    }

    Button Chip(string? artwork, double radius, string title, string subtitle)
    {
        var cover = new Grid { Width = 44, Height = 44, Background = new SolidColorBrush(Color.FromRgb(0x25, 0x25, 0x25)), Margin = new Thickness(0, 0, 10, 0) };
        UI.RoundedClip.SetRadius(cover, radius);
        cover.Children.Add(new UI.Artwork { DecodeWidth = 96, Stretch = Stretch.UniformToFill, Url = artwork });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 170 };
        text.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock { Text = subtitle, FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(0xAA, 0xAA, 0xAA)), TextTrimming = TextTrimming.CharacterEllipsis });
        var body = new StackPanel { Orientation = Orientation.Horizontal };
        body.Children.Add(cover); body.Children.Add(text);
        var button = new Button { Content = body, Padding = new Thickness(6, 4, 12, 4), Margin = new Thickness(0, 0, 8, 4), Cursor = Cursors.Hand, ToolTip = title };
        System.Windows.Automation.AutomationProperties.SetName(button, title);
        return button;
    }

    UIElement ArtistChip(ArtistInfo artist)
    {
        var chip = Chip(artist.Avatar, 22, artist.Name, $"{FormatCount(artist.Followers)} followers · {artist.TrackCount} tracks");
        chip.Click += async (_, _) => await Guard(() => OpenArtist(artist.Id, artist.Name));
        return chip;
    }

    UIElement PlaylistChip(PlaylistInfo playlist)
    {
        var chip = Chip(playlist.Artwork, 6, playlist.Title, $"Playlist · {playlist.Count} tracks");
        chip.Click += async (_, _) => await Guard(async () =>
        {
            SetStatus("Loading playlist…");
            var page = await Catalog().PlaylistTracks(playlist.Id, null, CancellationToken.None);
            var tracks = page.Tracks.Where(t => t.Access == "playable").DistinctBy(t => t.Id).ToList();
            if (tracks.Count == 0) { SetStatus("This playlist has no playable tracks."); return; }
            await PlayShelf(new DiscoverShelf(playlist.Title, tracks), 0);
        });
        return chip;
    }

    static string FormatCount(int n) => n >= 1_000_000 ? $"{n / 1_000_000.0:0.#}M" : n >= 1_000 ? $"{n / 1_000.0:0.#}K" : n.ToString();
}
