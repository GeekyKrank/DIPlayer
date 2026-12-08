using System.Text.Json;
namespace DIPlayer.Storage;

/// <summary>
/// Local SoundCloud listening history: which tracks were played, when, and how often (last 500 tracks).
/// Like the library and queue it keeps track ids only, never a cross-session copy of SoundCloud metadata;
/// titles and artwork are resolved from the catalog when the history is shown.
/// Also remembers today's "Your Mix" so the mix stays stable for the whole day.
/// </summary>
public sealed class ListeningHistory
{
    public const int Capacity = 500;

    public sealed class Entry
    {
        public string Id { get; set; } = "";
        public DateTimeOffset FirstPlayed { get; set; }
        public DateTimeOffset LastPlayed { get; set; }
        public int Plays { get; set; }
    }

    public sealed class Data
    {
        public int Version { get; set; } = 1;
        public List<Entry> Entries { get; set; } = [];   // most recently played first
        public string? MixDay { get; set; }
        public List<string> MixIds { get; set; } = [];
        public string? MixBasis { get; set; }
    }

    readonly string filePath;
    Data data;

    ListeningHistory(string filePath, Data data)
    {
        this.filePath = filePath;
        this.data = data;
    }

    /// <summary>Loads history.json from <paramref name="directory"/> (the library folder when null).</summary>
    public static ListeningHistory Load(string? directory)
    {
        string file = Path.Combine(directory ?? LibraryStore.DataDirectory, "history.json");
        Data? loaded = null;
        try
        {
            if (File.Exists(file)) loaded = JsonSerializer.Deserialize<Data>(File.ReadAllText(file));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { }
        loaded ??= new Data();
        loaded.Entries = (loaded.Entries ?? new List<Entry>()).Where(e => e != null && !string.IsNullOrWhiteSpace(e.Id))
            .OrderByDescending(e => e.LastPlayed).DistinctBy(e => e.Id).Take(Capacity).ToList();
        foreach (var entry in loaded.Entries) entry.Plays = Math.Max(1, entry.Plays);
        loaded.MixIds = (loaded.MixIds ?? new List<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();
        return new ListeningHistory(file, loaded);
    }

    public int Count => data.Entries.Count;
    public long TotalPlays => data.Entries.Sum(e => (long)e.Plays);
    public IReadOnlyList<Entry> Recent(int count) => data.Entries.Take(Math.Max(0, count)).ToList();
    public IReadOnlyList<Entry> MostPlayed(int count) => data.Entries.OrderByDescending(e => e.Plays).ThenByDescending(e => e.LastPlayed).Take(Math.Max(0, count)).ToList();
    public int PlaysOf(string id) => data.Entries.FirstOrDefault(e => e.Id == id)?.Plays ?? 0;
    public Entry? Find(string id) => data.Entries.FirstOrDefault(e => e.Id == id);

    /// <summary>
    /// Records a play. A repeat of the most recent track inside its own duration (a retry, a resume after sleep,
    /// a reopened stream) is not counted again; a real replay after the track finished is.
    /// </summary>
    public bool Record(string id, long durationMs, DateTimeOffset? at = null)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        var now = at ?? DateTimeOffset.UtcNow;
        var window = TimeSpan.FromMilliseconds(Math.Clamp(durationMs * 0.8, 30_000, 15 * 60_000));
        if (data.Entries.Count > 0 && data.Entries[0].Id == id && now - data.Entries[0].LastPlayed < window) return false;
        int index = data.Entries.FindIndex(e => e.Id == id);
        Entry entry;
        if (index >= 0) { entry = data.Entries[index]; data.Entries.RemoveAt(index); }
        else entry = new Entry { Id = id, FirstPlayed = now };
        entry.LastPlayed = now;
        entry.Plays++;
        data.Entries.Insert(0, entry);
        if (data.Entries.Count > Capacity) data.Entries.RemoveRange(Capacity, data.Entries.Count - Capacity);
        return true;
    }

    public bool Remove(string id) => data.Entries.RemoveAll(e => e.Id == id) > 0;

    public void Clear()
    {
        data.Entries.Clear();
        data.MixDay = null;
        data.MixIds.Clear();
        data.MixBasis = null;
    }

    public string? MixDay => data.MixDay;
    public IReadOnlyList<string> MixIds => data.MixIds;
    public string? MixBasis => data.MixBasis;

    public void SetMix(string day, IEnumerable<string> ids, string? basis)
    {
        data.MixDay = day;
        data.MixIds = ids.Distinct().ToList();
        data.MixBasis = basis;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            File.WriteAllText(filePath + ".tmp", JsonSerializer.Serialize(data));
            File.Move(filePath + ".tmp", filePath, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // History is a convenience; never break playback.
    }
}
