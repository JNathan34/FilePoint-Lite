using System;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Security.Principal;
using System.Threading;
using System.Security.Cryptography;
using FilePoint.Windows;

internal static class DownloadStartTests
{
    internal static void RunLive()
    {
        var saved = SavedConnection.Load() ?? throw new InvalidOperationException("No saved connection.");
        using var api = new FilePointApi(new Uri(saved.Address));
        api.RestoreAccount(saved);
        var watch = Stopwatch.StartNew();
        var files = api.List("Downloads", "/").Files!;
        Console.WriteLine($"Listing: {watch.ElapsedMilliseconds} ms");
        foreach (var file in files.OrderByDescending(file => file.Size).Take(3))
        {
            watch.Restart();
            long length = api.GetFileLength("Downloads", "/" + file.Name);
            Console.WriteLine($"Length lookup: {length} bytes, {watch.ElapsedMilliseconds} ms");
            watch.Restart();
            var block = api.Read("Downloads", "/" + file.Name, length, 0, (int)Math.Min(length, 256 * 1024));
            Console.WriteLine($"First {block.Length} bytes: {watch.ElapsedMilliseconds} ms");
        }
        using var identity = WindowsIdentity.GetCurrent();
        using var mount = new DriveMount(new FilePointDrive(api, new FolderIcons(), identity.User!, api.GetWritableSources(), canRecycle: true));
        string fixture = "FilePoint-download-check-" + Guid.NewGuid().ToString("N") + ".bin";
        string remote = Path.Combine(mount.Path, "Downloads", fixture);
        byte[] fixtureBlock = new byte[1024 * 1024];
        new Random(42).NextBytes(fixtureBlock);
        using (var output = File.Create(remote))
            for (int i = 0; i < 256; i++) output.Write(fixtureBlock);
        watch.Restart();
        using (var input = new FileStream(remote, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 0))
        {
            int value = input.ReadByte();
            if (value != fixtureBlock[0]) throw new InvalidOperationException("Read content changed.");
            Console.WriteLine($"Read/write source first byte: {watch.ElapsedMilliseconds} ms");
        }
        using var expected = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int i = 0; i < 256; i++) expected.AppendData(fixtureBlock);
        try { Copy(remote, "source build move", true, expected.GetHashAndReset()); }
        finally
        {
            if (File.Exists(remote)) api.Recycle("Downloads", "/" + fixture);
            foreach (var recycled in api.ListRecycledItems().Where(item => item.Source == "Downloads" && item.Path == "/" + fixture))
                api.ChangeRecycledItem(recycled.Id, restore: false);
        }
    }

    private static void Copy(string source, string label, bool move = false, byte[]? expected = null)
    {
        string target = Path.Combine(Path.GetTempPath(), "FilePoint-download-check-" + Guid.NewGuid().ToString("N") + ".bin");
        var watch = Stopwatch.StartNew();
        long firstBytes = -1;
        using var timer = new Timer(_ =>
        {
            try
            {
                if (new FileInfo(target).Length > 0)
                    Interlocked.CompareExchange(ref firstBytes, watch.ElapsedMilliseconds, -1);
            }
            catch (IOException) { }
        }, null, 0, 20);
        try
        {
            if (move)
                Microsoft.VisualBasic.FileIO.FileSystem.MoveFile(source, target,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs);
            else
                Microsoft.VisualBasic.FileIO.FileSystem.CopyFile(source, target,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs);
            Console.WriteLine($"Shell copy ({label}): first destination bytes {firstBytes} ms, total {watch.ElapsedMilliseconds} ms, {new FileInfo(target).Length} bytes");
            using var input = File.OpenRead(target);
            if (expected is not null && !SHA256.HashData(input).SequenceEqual(expected))
                throw new InvalidOperationException("Downloaded contents changed.");
            if (move && File.Exists(source)) throw new InvalidOperationException("Moved source still exists.");
            Console.WriteLine("Downloaded SHA-256 matches; moved source no longer exists.");
        }
        finally { File.Delete(target); }
    }
}
