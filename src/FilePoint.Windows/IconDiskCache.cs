using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FilePoint.Windows;

// Artwork only: directory contents and credentials are never persisted here.
internal sealed class IconDiskCache(string directory)
{
    private readonly ConcurrentDictionary<string, byte> refreshing = new();

    private string CachePath(string key) =>
        Path.Combine(directory, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".ico");

    // Only advertise an existing local icon to the Shell. A missing, stale or
    // damaged entry must go back through the virtual file's normal loader.
    internal string? LocalResource(string key, bool versioned)
    {
        string path = CachePath(key);
        if (!Path.IsPathFullyQualified(path) || path.Length >= 260 || path.IndexOfAny([',', '%', '\r', '\n']) >= 0)
            return null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is < 22 or > 8 * 1024 * 1024 ||
                (!versioned && info.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-1)))
                return null;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1);
            Span<byte> header = stackalloc byte[6];
            file.ReadExactly(header);
            return ValidHeader(header, file.Length) ? path : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    internal byte[] Load(string key, bool versioned, Func<byte[]> download)
    {
        string path = CachePath(key);
        try
        {
            var info = new FileInfo(path);
            if (info.Exists)
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (stream.Length is < 22 or > 8 * 1024 * 1024) throw new IOException("Invalid icon cache size.");
                byte[] data = new byte[stream.Length];
                stream.ReadExactly(data);
                if (Valid(data))
                {
                    if (!versioned && info.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-1) && refreshing.TryAdd(path, 0))
                        _ = Task.Run(() =>
                        {
                            try { Save(path, download()); }
                            catch (Exception) { /* Retry on the next cache check; retain usable artwork. */ }
                            finally { refreshing.TryRemove(path, out _); }
                        });
                    return data;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }

        byte[] image = download();
        Save(path, image);
        return image;
    }

    private static bool ValidHeader(ReadOnlySpan<byte> header, long length)
    {
        if (header is not [0, 0, 1, 0, var low, var high, ..]) return false;
        int count = low | (high << 8);
        return count > 0 && 6 + count * 16 < length;
    }

    private static bool Valid(byte[] image) => ValidHeader(image, image.Length);

    private void Save(string path, byte[] image)
    {
        if (!Valid(image) || image.Length > 8 * 1024 * 1024)
            return;
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(temporary, image);
            // Explorer can briefly hold the previous ICO without delete sharing
            // while another tab asks for a refresh. Keep the old file until the swap.
            for (int retry = 0; ; retry++)
            {
                try { File.Move(temporary, path, true); break; }
                catch (IOException error) when ((error.HResult & 0xffff) == 32 && retry < 4)
                {
                    Thread.Sleep(15 << retry);
                }
                catch (UnauthorizedAccessException) when (retry < 4 && File.Exists(path))
                {
                    Thread.Sleep(15 << retry);
                }
            }
            // Trim after each new asset so large custom ICOs cannot accumulate
            // past the disk budget between maintenance passes.
            {
                long size = 0;
                int count = 0;
                foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.ico").OrderByDescending(file => file.LastWriteTimeUtc))
                {
                    size += file.Length;
                    if (++count > 512 || size > 64 * 1024 * 1024)
                        file.Delete();
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
