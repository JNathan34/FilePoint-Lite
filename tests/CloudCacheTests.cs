using System;
using System.Collections.Generic;
using FilePoint.Windows;

internal static class CloudCacheTests
{
    internal static void Run()
    {
        var policy = new CloudCachePolicy();
        var now = DateTimeOffset.UtcNow;
        var evicted = new List<string>();
        bool Dehydrate(string id) { evicted.Add(id); return true; }
        policy.Hydrated("file", now);
        policy.EvictExpired(now.AddMinutes(9), Dehydrate);
        Require(evicted.Count == 0, "Keep recently opened files");
        policy.Opened("FILE", now.AddMinutes(9));
        policy.EvictExpired(now.AddHours(1), Dehydrate);
        Require(evicted.Count == 0, "Keep open files beyond retention");
        policy.Changed("file", now.AddHours(1));
        policy.Closed("file", now.AddHours(1));
        policy.EvictExpired(now.AddHours(2), Dehydrate);
        Require(evicted.Count == 0, "Never evict unuploaded edits");
        policy.UploadConfirmed("file", now.AddHours(2));
        policy.EvictExpired(now.AddHours(2).AddMinutes(9), Dehydrate);
        Require(evicted.Count == 0, "Restart retention after upload confirmation");
        policy.EvictExpired(now.AddHours(2).AddMinutes(10), _ => false);
        policy.EvictExpired(now.AddHours(2).AddMinutes(11), Dehydrate);
        policy.EvictExpired(now.AddHours(3), Dehydrate);
        Require(evicted.Count == 1, "Retry failed dehydration and avoid repeat evictions");
        policy.Hydrated("file", now.AddHours(4));
        policy.EvictExpired(now.AddHours(4).AddMinutes(10), Dehydrate);
        Require(evicted.Count == 2, "Expire files again after another download");
        Console.WriteLine("Passed ten-minute cloud cache retention, active handles, unsaved edits and retry checks.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
