using System.Collections.Concurrent;

namespace DIPlayer.Server;

// Bounded in-memory cache for public catalog GET results. Never used for stream URLs or /auth.
// Only successful results are stored; exceptions and cancellations are not cached.
public sealed class ResponseCache(int limit = 2000)
{
    public static readonly TimeSpan Search = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan Discovery = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan Pages = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan Stats = TimeSpan.FromMinutes(5);

    readonly ConcurrentDictionary<string, (DateTimeOffset Expires, object Value)> entries = new(StringComparer.Ordinal);

    public async Task<T> Get<T>(string key, TimeSpan ttl, Func<Task<T>> load) where T : class
    {
        var now = DateTimeOffset.UtcNow;
        if (entries.TryGetValue(key, out var hit))
        {
            if (hit.Expires > now && hit.Value is T cached) return cached;
            entries.TryRemove(key, out _);
        }
        T value = await load();
        Store(key, value, ttl);
        return value;
    }

    void Store(string key, object value, TimeSpan ttl)
    {
        var now = DateTimeOffset.UtcNow;
        if (entries.Count >= limit)
        {
            foreach (var entry in entries)
                if (entry.Value.Expires <= now) entries.TryRemove(entry.Key, out _);
            if (entries.Count >= limit)
                foreach (string old in entries.ToArray().OrderBy(e => e.Value.Expires).Take(entries.Count - limit + limit / 10 + 1).Select(e => e.Key))
                    entries.TryRemove(old, out _);
        }
        entries[key] = (now + ttl, value);
    }
}
