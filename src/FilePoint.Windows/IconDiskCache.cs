using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace FilePoint.Windows;

// Artwork only: directory contents and credentials are never persisted here.
internal sealed class IconDiskCache(string directory)
{
    private readonly ConcurrentDictionary<string, byte> refreshing = new();

    internal byte[] Load(string key, bool versioned, Func<byte[]> download)
    {
        string path = Path.Combine(directory, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".ico");
        try
        {
            var info = new FileInfo(path);
            if (info.Exists && info.Length is >= 22 and <= 8 * 1024 * 1024)
            {
                byte[] data = File.ReadAllBytes(path);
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

    private static bool Valid(byte[] image) => image.Length >= 22 &&
        image.AsSpan().StartsWith(new byte[] { 0, 0, 1, 0 });

    private void Save(string path, byte[] image)
    {
        if (!Valid(image) || image.Length > 8 * 1024 * 1024)
            return;
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(temporary, image);
            File.Move(temporary, path, true);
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
