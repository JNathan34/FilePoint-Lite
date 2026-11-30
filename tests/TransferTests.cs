using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using FilePoint.Windows;
using Microsoft.VisualBasic.FileIO;

internal static class TransferTests
{
    internal static void RunLive(int mebibytes = 128)
    {
        var saved = SavedConnection.Load() ?? throw new InvalidOperationException("No saved connection.");
        using var handler = new Traffic();
        using var api = new FilePointApi(new Uri(saved.Address), handler);
        api.RestoreAccount(saved);
        using var identity = WindowsIdentity.GetCurrent();
        var drive = new FilePointDrive(api, new FolderIcons(), identity.User!, api.GetWritableSources(), canRecycle: true);
        using var mount = new DriveMount(drive);
        string folder = "/FilePoint-transfer-check-" + Guid.NewGuid().ToString("N");
        bool createdDownloads = false, createdDocuments = false;
        try
        {
            api.CreateDirectory("Downloads", folder);
            createdDownloads = true;
            api.CreateDirectory("Documents", folder);
            createdDocuments = true;
            string from = Path.Combine(mount.Path, "Downloads", folder.TrimStart('/'), "transfer.bin");
            string to = Path.Combine(mount.Path, "Documents", folder.TrimStart('/'), "transfer.bin");
            byte[] block = new byte[1024 * 1024];
            new Random(924).NextBytes(block);
            using var expected = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var watch = Stopwatch.StartNew();
            using (var output = new FileStream(from, FileMode.CreateNew, FileAccess.Write, FileShare.None, 0))
            {
                for (int i = 0; i < mebibytes; i++) { output.Write(block); expected.AppendData(block); }
                Console.WriteLine($"Live {mebibytes} MiB upload: writes {watch.ElapsedMilliseconds} ms, PUT bytes {handler.Uploaded}");
                watch.Restart();
                output.Flush(true);
                output.SetLength((long)mebibytes * 1024 * 1024);
            }
            Console.WriteLine($"Live upload flush/EOF/close: {watch.ElapsedMilliseconds} ms, total PUT bytes {handler.Uploaded}");
            if (handler.Uploaded != (long)mebibytes * 1024 * 1024) throw new InvalidOperationException("File was uploaded more than once.");
            long downloaded = handler.Downloaded, uploaded = handler.Uploaded;
            watch.Restart();
            FileSystem.MoveFile(from, to, UIOption.OnlyErrorDialogs);
            Console.WriteLine($"Live Downloads to Documents move: {watch.ElapsedMilliseconds} ms, GET bytes {handler.Downloaded - downloaded}, PUT bytes {handler.Uploaded - uploaded}");
            if (handler.Downloaded != downloaded || handler.Uploaded != uploaded || File.Exists(from) || !File.Exists(to))
                throw new InvalidOperationException("Move did not stay on the server.");
            using (var input = File.OpenRead(to))
                if (!SHA256.HashData(input).SequenceEqual(expected.GetHashAndReset()))
                    throw new InvalidOperationException("Transferred contents changed.");
            Console.WriteLine("Live moved file SHA-256 matches the original.");
            string nested = Path.Combine(mount.Path, "Documents", folder.TrimStart('/'), "Nested");
            Directory.CreateDirectory(nested);
            File.WriteAllText(Path.Combine(nested, "notes.txt"), "FilePoint move verification");
            downloaded = handler.Downloaded; uploaded = handler.Uploaded;
            watch.Restart();
            FileSystem.MoveDirectory(nested, Path.Combine(mount.Path, "Downloads", folder.TrimStart('/'), "Nested"), UIOption.OnlyErrorDialogs);
            if (handler.Downloaded != downloaded || handler.Uploaded != uploaded)
                throw new InvalidOperationException("Folder move transferred file contents.");
            Console.WriteLine($"Live populated folder move: {watch.ElapsedMilliseconds} ms, zero GET/PUT file bytes.");
        }
        finally
        {
            if (createdDownloads) api.Recycle("Downloads", folder);
            if (createdDocuments) api.Recycle("Documents", folder);
            foreach (var item in api.ListRecycledItems().Where(item => item.Path == folder &&
                item.Source is "Downloads" or "Documents"))
                api.ChangeRecycledItem(item.Id, restore: false);
        }
    }

    private sealed class Traffic : DelegatingHandler
    {
        internal long Uploaded, Downloaded;
        internal Traffic() : base(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { }
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken token)
        {
            var response = base.Send(request, token);
            if (request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath == "/__foldericons/native-files")
                Uploaded += request.Content!.Headers.ContentLength ?? 0;
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/api/resources/download")
                Downloaded += response.Content.Headers.ContentLength ?? 0;
            return response;
        }
    }
}
