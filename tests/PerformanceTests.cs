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
        if (!baseline) CheckDiskCacheRefresh();
        using var identity = WindowsIdentity.GetCurrent();
        using var server = new Server();
        using var api = new FilePointApi(new Uri("https://filepoint.example"), server);
        using var cache = new TemporaryCache();
        var icons = new FolderIcons(cache.Path);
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
        Parallel.For(0, 12, _ => Require(icons.Load(new IconChoice("folder", null), api).Length > 22, "Default folder"));
        Require(server.Icons == before, "Default blue folders never download server artwork");
        before = server.Icons;
        Parallel.For(0, 12, _ => Require(icons.Load(choice, api).Length > 22, "Shared icon"));
        int iconRequests = server.Icons - before;
        Console.WriteLine($"12 repeated icon loads: {iconRequests} GET requests");
        if (!baseline)
        {
            int listingRequests = server.Listings;
            int manifests = server.Manifests;
            string child = Path.Combine(mount.Path, "Documents", "Child");
            var childChoice = new IconChoice(null, "/__foldericons/icon?id=child&v=1");
            before = server.Icons;
            Require(File.ReadAllText(Path.Combine(child, "desktop.ini")).Contains(FolderIcons.FileName(childChoice)),
                "Read child desktop.ini directly from its parent metadata");
            Require(server.Icons == before, "Reading desktop.ini must not download artwork");
            Require(File.ReadAllBytes(Path.Combine(child, FolderIcons.FileName(childChoice))).Length > 22, "Read child artwork");
            string? localIcon = icons.LocalResource(childChoice, api, offline: false);
            Require(localIcon is not null && File.ReadAllText(Path.Combine(child, "desktop.ini"))
                .Contains($"IconResource={localIcon},0"), "A second tab gets an absolute local icon resource");
            Require(server.Icons == before + 1, "A repeated tab icon lookup reuses the first download");
            Require(server.Listings == listingRequests && server.Manifests == manifests,
                "Shell icon requests must not enumerate child directories or scan their icons");
            Console.WriteLine("Child Shell icon lookup: 0 child listings, 0 child manifests");
            before = server.Icons;
            var restarted = new FolderIcons(cache.Path);
            Require(restarted.Load(childChoice, api).Length > 22 && server.Icons == before,
                "Reuse downloaded artwork after recreating the icon service");
            restarted.Load(childChoice with { Url = "/__foldericons/icon?id=child&v=2" }, api);
            Require(server.Icons == before + 1, "A changed server version downloads new artwork");
            api.UseToken("other.account.session");
            Require(restarted.LocalResource(childChoice, api, offline: true) is null,
                "A new session cannot reuse another account’s local icon path");
            restarted.Load(childChoice, api);
            Require(server.Icons == before + 2, "Separate icon caches between authenticated sessions");
            Console.WriteLine("Restarted icon cache: 0 downloads; changed icon version and account each fetch fresh artwork");
            // Opening a directory with remote artwork must not download that
            // artwork as part of producing the directory's real entries.
            before = server.Icons;
            Directory.GetFileSystemEntries(child);
            Require(server.Icons == before, "Folder contents take priority over downloading its own icon");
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
            drive.CheckConnection();
            using (var input = File.OpenRead(file))
                Require(input.Length == server.FileLength, "Retry failed length requests");
            Console.WriteLine("Waiting for directory metadata expiry to verify background refresh...");
            Thread.Sleep(16_000);
            server.Unreachable = true;
            Require(Directory.GetDirectories(Path.GetDirectoryName(file)!).Contains(child) &&
                drive.Connection == DriveConnection.Offline, "Retain an expired directory snapshot during an outage");
            Require(File.ReadAllText(Path.Combine(child, "desktop.ini")).Contains(FolderIcons.FileName(childChoice)),
                "A new Explorer tab can still resolve icon metadata after expiry");
            server.Unreachable = false;
            drive.CheckConnection();
            Require(Directory.GetDirectories(Path.GetDirectoryName(file)!).Contains(child), "Refresh after recovery");
            Console.WriteLine("Passed expired listing and offline tab icon recovery.");
            Thread.Sleep(16_000);
            using var changed = new ManualResetEventSlim();
            drive.MetadataChanged += _ => changed.Set();
            server.BlockManifest = true;
            server.IconVersion = 3;
            try
            {
                var listTask = Task.Run(() => Directory.GetFileSystemEntries(Path.GetDirectoryName(file)!));
                Require(server.ManifestStarted.Wait(TimeSpan.FromSeconds(5)), "Start stale metadata refresh");
                Require(listTask.Wait(TimeSpan.FromSeconds(2)), "A blocked metadata refresh must not block the file listing");
                Require(listTask.Result.Any(entry => Path.GetFileName(entry) == "large.bin"), "Return actual entries during refresh");
            }
            finally { server.ManifestReleased.Set(); }
            Require(changed.Wait(TimeSpan.FromSeconds(5)), "Notify Explorer when background icon metadata changes");
            Require(File.ReadAllText(Path.Combine(child, "desktop.ini")).Contains(
                FolderIcons.FileName(new IconChoice(null, "/__foldericons/icon?id=child&v=3"))),
                "Changed background metadata replaces old icon choices");
            Console.WriteLine("Blocked background icon check: listing stayed available; new icon version applied after release");
            string newIcon = Path.Combine(child, FolderIcons.FileName(childChoice with { Url = "/__foldericons/icon?id=child&v=3" }));
            server.Unreachable = true;
            drive.CheckConnection();
            Require(File.ReadAllBytes(newIcon).SequenceEqual(icons.Load(new IconChoice("folder", null), api)),
                "An uncached image has a local blue icon while offline");
            server.Unreachable = false;
            drive.CheckConnection();
            Require(File.ReadAllBytes(newIcon).SequenceEqual(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Assets", "FilePoint.ico"))),
                "A temporary fallback must not replace remote artwork in the cache");
        }
    }

    private sealed class TemporaryCache : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "FilePoint-icon-test-" + Guid.NewGuid().ToString("N"));
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }

    private static void CheckDiskCacheRefresh()
    {
        using var cache = new TemporaryCache();
        var disk = new IconDiskCache(cache.Path);
        byte[] original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Assets", "FilePoint.ico"));
        disk.Load("unversioned", false, () => original);
        string file = Directory.GetFiles(cache.Path, "*.ico").Single();
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-2));
        Require(disk.LocalResource("unversioned", false) is null && disk.LocalResource("unversioned", true) == file,
            "Stale artwork can be used offline but must refresh online");
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        byte[] updated = (byte[])original.Clone();
        updated[^1] ^= 1;
        try
        {
            var read = Task.Run(() => disk.Load("unversioned", false, () =>
            {
                started.Set();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                return updated;
            }));
            Require(read.Wait(TimeSpan.FromSeconds(2)) && read.Result.SequenceEqual(original), "Expired artwork stays available during refresh");
            Require(started.Wait(TimeSpan.FromSeconds(2)), "Refresh expired unversioned artwork in the background");
        }
        finally
        {
            // Reproduce a tab briefly holding the old icon during replacement.
            using var oldIcon = File.OpenRead(file);
            release.Set();
            Thread.Sleep(50);
        }
        Require(SpinWait.SpinUntil(() =>
        {
            try { return File.ReadAllBytes(file).SequenceEqual(updated); }
            catch (IOException) { return false; }
        }, TimeSpan.FromSeconds(5)), "Persist the background artwork update");
        File.WriteAllBytes(file, [1, 2, 3]);
        Require(disk.LocalResource("unversioned", true) is null, "Do not advertise a corrupt local icon");
        Require(disk.Load("unversioned", false, () => original).SequenceEqual(original), "Recover from a corrupt disk cache entry");
        Console.WriteLine("Expired icon served during blocked background refresh; refreshed and corrupt-cache recovery passed");
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private sealed class Server : HttpMessageHandler
    {
        internal const int Length = 8 * 1024 * 1024 + 17;
        internal int Heads, Reads, Icons, Listings, Manifests;
        internal int FileLength = Length;
        internal bool FailIcon, FailHead;
        internal volatile bool BlockManifest, Unreachable;
        internal int IconVersion = 1;
        internal readonly ManualResetEventSlim ManifestStarted = new(), ManifestReleased = new();
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken token)
        {
            if (Unreachable) throw new HttpRequestException("Simulated network failure.");
            Thread.Sleep(10);
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/api/users") return Json("""{"username":"test","scopes":[{"name":"Documents","scope":"/"}]}""");
            if (path == "/api/resources")
            {
                Interlocked.Increment(ref Listings);
                return Json("""{"folders":[{"name":"Child"}],"files":[{"name":"large.bin","size":9000000}]}""");
            }
            if (path == "/__foldericons/icons")
            {
                Interlocked.Increment(ref Manifests);
                if (BlockManifest)
                {
                    ManifestStarted.Set();
                    if (!ManifestReleased.Wait(TimeSpan.FromSeconds(10)))
                        throw new TimeoutException("Test did not release the metadata request.");
                }
                return Json("""{"icons":{"Child":{"url":"/__foldericons/icon?id=child&v=VERSION"}}}"""
                    .Replace("VERSION", IconVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }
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
