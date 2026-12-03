using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using FilePoint.Windows;

internal static class MetadataTests
{
    internal static void RunLive()
    {
        var saved = SavedConnection.Load() ?? throw new InvalidOperationException("No saved connection.");
        using var api = new FilePointApi(new Uri(saved.Address));
        api.RestoreAccount(saved);
        using var identity = WindowsIdentity.GetCurrent();
        using var mount = new DriveMount(new FilePointDrive(api, new FolderIcons(), identity.User!));
        var samples = api.List("Downloads", "/").Files!.Where(file =>
            Path.GetExtension(file.Name).ToLowerInvariant() is ".docx" or ".xlsx" or ".xlsm").Take(4).ToArray();
        if (samples.Length == 0) throw new InvalidOperationException("No Office samples available.");
        foreach (var sample in samples)
        {
            string remote = "/" + sample.Name;
            string path = Path.Combine(mount.Path, "Downloads", sample.Name);
            long expected = api.GetFileLength("Downloads", remote);
            long metadata = new FileInfo(path).Length;
            using var input = File.OpenRead(path);
            byte[] actual = SHA256.HashData(input);
            byte[] expectedHash = SHA256.HashData(api.Read("Downloads", remote, expected, 0, checked((int)expected)));
            if (metadata != expected || input.Length != expected || !actual.SequenceEqual(expectedHash))
                throw new InvalidOperationException("File metadata and streamed bytes differ.");
            Console.WriteLine($"{Path.GetExtension(path)}: listing {sample.Size}, Windows metadata {metadata}, read length {input.Length}; SHA-256 matches");
        }
    }
}
