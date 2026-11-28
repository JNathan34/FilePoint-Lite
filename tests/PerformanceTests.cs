using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using FilePoint.Windows;

internal static class PerformanceTests
{
    internal static void RunLive()
    {
        var saved = SavedConnection.Load() ?? throw new InvalidOperationException("No saved connection.");
        using var api = new FilePointApi(new Uri(saved.Address));
        api.RestoreAccount(saved);
        using var identity = WindowsIdentity.GetCurrent();
        using var mount = new DriveMount(new FilePointDrive(api, new FolderIcons(), identity.User!));
        var watch = Stopwatch.StartNew();
        string[] sources = Directory.GetDirectories(mount.Path);
        Console.WriteLine($"Live mounted root: {sources.Length} sources, {watch.ElapsedMilliseconds} ms");
        string source = sources.First(path => Path.GetFileName(path) == "Documents");
        string folder = Path.Combine(source, "College", "ICT LEVEL 3");
        watch.Restart();
        var entries = Directory.GetFileSystemEntries(folder);
        Console.WriteLine($"Live course folder, cold: {entries.Length} entries, {watch.ElapsedMilliseconds} ms");
        watch.Restart();
        Require(Directory.GetFileSystemEntries(folder).Length == entries.Length, "Live repeated listing");
        Console.WriteLine($"Live course folder, warm: {watch.ElapsedMilliseconds} ms");
        string? file = Directory.GetFiles(folder).FirstOrDefault();
        if (file is null)
            file = Directory.GetDirectories(folder).Take(4)
                .SelectMany(child => Directory.GetFiles(child)).FirstOrDefault();
        if (file is not null)
        {
            watch.Restart();
            using var input = File.OpenRead(file);
            int count = input.Read(new byte[64 * 1024]);
            Console.WriteLine($"Live file open and initial read: {count} bytes, {watch.ElapsedMilliseconds} ms");
        }
    }

    internal static void Run(bool baseline = false)
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var server = new Server();
        using var api = new FilePointApi(new Uri("https://filepoint.example"), server);
        var icons = new FolderIcons();
        var drive = new FilePointDrive(api, icons, identity.User!);
        using var mount = new DriveMount(drive);
        string file = Path.Combine(mount.Path, "Documents", "large.bin");
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < 8; i++)
            using (var input = File.OpenRead(file))
                Require(input.Length == Server.Length, "Exact length on repeated opens");
        Console.WriteLine($"Repeated opens: {server.Heads} HEAD requests, {watch.ElapsedMilliseconds} ms");
        int before = server.Reads;
        watch.Restart();
        using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 0))
        {
            var buffer = new byte[64 * 1024];
            long offset = 0;
            int count;
            while ((count = input.Read(buffer)) > 0)
            {
                for (int i = 0; i < count; i++)
                    Require(buffer[i] == (byte)((offset + i) % 251), "Sequential data integrity");
                offset += count;
            }
            Require(offset == Server.Length, "Read to EOF");
            input.Position = 31;
            Require(input.ReadByte() == 31, "Backward seek");
            input.Position = Server.Length - 7;
            Require(input.ReadByte() == (Server.Length - 7) % 251, "Tail seek");
        }
        int reads = server.Reads - before;
        Console.WriteLine($"8 MiB read with 10 ms request latency: {reads} GET requests, {watch.ElapsedMilliseconds} ms");
        var choice = new IconChoice(null, "/__foldericons/icon?id=shared&v=1");
        before = server.Icons;
        Parallel.For(0, 12, _ => Require(icons.Load(choice, api).Length > 22, "Shared icon"));
        int iconRequests = server.Icons - before;
        Console.WriteLine($"12 repeated icon loads: {iconRequests} GET requests");
        if (!baseline)
        {
            Require(server.Heads == 1, "Reuse exact length within the directory snapshot");
            Require(reads <= 8, "Sequential reads must amortize network latency");
            Require(iconRequests == 1, "Coalesce repeated icon downloads");
            server.FileLength += 3;
            drive.RefreshListings();
            using (var input = File.OpenRead(file))
                Require(input.Length == server.FileLength, "Refresh invalidates the cached exact length");
            Require(server.Heads == 2, "Refreshed listing checks the current server length");
            var retry = new IconChoice(null, "/__foldericons/icon?id=retry&v=1");
            server.FailIcon = true;
            try { icons.Load(retry, api); throw new InvalidOperationException("Expected icon failure"); }
            catch (HttpRequestException) { }
            Require(icons.Load(retry, api).Length > 22, "Retry failed icon downloads");
            server.FailHead = true;
            drive.RefreshListings();
            try { using var input = File.OpenRead(file); throw new InvalidOperationException("Expected length failure"); }
            catch (IOException) { }
            using (var input = File.OpenRead(file))
                Require(input.Length == server.FileLength, "Retry failed length requests");
        }
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private sealed class Server : HttpMessageHandler
    {
        internal const int Length = 8 * 1024 * 1024 + 17;
        internal int Heads, Reads, Icons;
        internal int FileLength = Length;
        internal bool FailIcon, FailHead;
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken token)
        {
            Thread.Sleep(10);
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/api/users") return Json("""{"username":"test","scopes":[{"name":"Documents","scope":"/"}]}""");
            if (path == "/api/resources") return Json("""{"files":[{"name":"large.bin","size":9000000}]}""");
            if (path == "/__foldericons/icons") return Json("{}");
            if (path == "/__foldericons/folder-icon") return Json("{}");
            if (path == "/__foldericons/icon" && request.Method != HttpMethod.Head)
            {
                Interlocked.Increment(ref Icons);
                if (FailIcon) { FailIcon = false; return new(HttpStatusCode.ServiceUnavailable); }
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Assets", "FilePoint.ico"))) };
            }
            if (path != "/api/resources/download") return new(HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Head)
            {
                Interlocked.Increment(ref Heads);
                if (FailHead) { FailHead = false; return new(HttpStatusCode.ServiceUnavailable); }
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([]) { Headers = { ContentLength = FileLength } } };
            }
            Interlocked.Increment(ref Reads);
            var range = request.Headers.Range!.Ranges.Single();
            long from = range.From!.Value, to = range.To!.Value;
            var bytes = new byte[(int)(to - from + 1)];
            for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)((from + i) % 251);
            return new(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(bytes) { Headers = { ContentRange = new ContentRangeHeaderValue(from, to, FileLength) } } };
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(Send(request, token));
        private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
    }
}
