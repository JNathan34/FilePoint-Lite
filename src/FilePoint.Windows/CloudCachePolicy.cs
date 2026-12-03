using System;
using System.Collections.Concurrent;

namespace FilePoint.Windows;

// Tracks hydration lifetimes independently of NTFS last-access timestamps,
// which Windows may disable or update lazily. The provider must report open,
// close and upload acknowledgement events before requesting eviction.
internal sealed class CloudCachePolicy
{
    internal static readonly TimeSpan Retention = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    private sealed class Entry
    {
        internal DateTimeOffset LastUse;
        internal int OpenCount;
        internal bool Dirty, Evicted;
    }

    internal void Hydrated(string identity, DateTimeOffset now)
    {
        var entry = entries.GetOrAdd(identity, _ => new Entry());
        lock (entry) { entry.LastUse = now; entry.Evicted = false; }
    }

    internal void Opened(string identity, DateTimeOffset now)
    {
        var entry = entries.GetOrAdd(identity, _ => new Entry());
        lock (entry) { entry.OpenCount++; entry.LastUse = now; entry.Evicted = false; }
    }

    internal void Closed(string identity, DateTimeOffset now)
    {
        if (!entries.TryGetValue(identity, out var entry)) return;
        lock (entry) { entry.OpenCount = Math.Max(0, entry.OpenCount - 1); entry.LastUse = now; }
    }

    internal void Changed(string identity, DateTimeOffset now)
    {
        var entry = entries.GetOrAdd(identity, _ => new Entry());
        lock (entry) { entry.Dirty = true; entry.LastUse = now; entry.Evicted = false; }
    }

    internal void UploadConfirmed(string identity, DateTimeOffset now)
    {
        if (!entries.TryGetValue(identity, out var entry)) return;
        lock (entry) { entry.Dirty = false; entry.LastUse = now; }
    }

    // The adapter must use a Windows protected handle/oplock and verify the
    // placeholder is in sync. Returning false retries on a later maintenance
    // pass. Dehydration releases local data; it must never delete the file.
    internal void EvictExpired(DateTimeOffset now, Func<string, bool> tryDehydrate)
    {
        foreach (var pair in entries)
        {
            var entry = pair.Value;
            lock (entry)
            {
                if (entry.Evicted || entry.Dirty || entry.OpenCount != 0 || now - entry.LastUse < Retention)
                    continue;
                if (tryDehydrate(pair.Key)) entry.Evicted = true;
            }
        }
    }
}
