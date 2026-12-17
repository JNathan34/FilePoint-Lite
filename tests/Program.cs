using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using DokanNet;
using FilePoint.Windows;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--check-icons", var directory])
        {
            var folders = Directory.GetDirectories(directory);
            foreach (string folder in folders)
            {
                string ini = Path.Combine(folder, "desktop.ini");
                string virtualName = File.ReadLines(ini).Single(line => line.StartsWith("IconFile=", StringComparison.Ordinal))
                    ["IconFile=".Length..];
                Require(virtualName.StartsWith(".filepoint-icon-") && Path.GetFileName(virtualName) == virtualName,
                    "Expected a FilePoint icon");
                var bytes = File.ReadAllBytes(Path.Combine(folder, virtualName));
                var initial = File.ReadAllText(ini);
                string icon = IconResource(ini);
                Require(Path.IsPathFullyQualified(icon) && File.ReadAllBytes(icon).SequenceEqual(bytes),
                    "Cached artwork matches the mounted icon");
                CheckShellIcon(folder, icon);
                _ = Directory.GetFileSystemEntries(folder);
                Require(File.ReadAllText(ini) == initial, "Unstable folder metadata");
                CheckShellIcon(folder, icon);
            }
            Console.WriteLine($"Passed Shell icon lookup before and after enumeration for {folders.Length} folders.");
            return;
        }
        if (args.Contains("--metadata-live"))
        {
            MetadataTests.RunLive();
            return;
        }
        if (args.Contains("--writes"))
        {
            WriteTests.Run();
            return;
        }
        if (args.Contains("--download-start-live"))
        {
            DownloadStartTests.RunLive();
            return;
        }
        if (args.Contains("--transfers-live"))
        {
            TransferTests.RunLive(args.Contains("--large") ? 1024 : 128);
            return;
        }
        if (args.Contains("--performance"))
        {
            PerformanceTests.Run(args.Contains("--baseline"));
            return;
        }
        if (args.Contains("--performance-live"))
        {
            PerformanceTests.RunLive();
            return;
        }
        if (args.Contains("--updates-live"))
        {
            UpdateTests.Live().GetAwaiter().GetResult();
            return;
        }
        CloudCacheTests.Run();
        var fixture = new Fixture();
        using var api = new FilePointApi(new Uri("https://filepoint.example"), fixture);
        try
        {
            api.Login("A + B", "p+%£", "");
            throw new InvalidOperationException("A verification challenge must request a code.");
        }
        catch (VerificationRequiredException) { }
        Require(api.Login("A + B", "p+%£", "123456") == "fixture.header.signature", "Password login");
        Require(api.GetAccount().Scopes[0].Name == "Test source", "Account scopes");
        TestRememberedSignIn();
        SessionTests.Run();
        Require(api.GetConnectedDevices().Any(device => device.Name == "USB Drive" && device.Status == "ready"),
            "Use the web app's authenticated device feed");
        Require(api.GetDiskSpace() == new DiskSpace(20_000_000_000, 7_000_000_000),
            "Capacity excludes folder aliases and sources outside the account");
        Require(DriveMount.PickPath(["C:\\"]) == "F:\\" && DriveMount.PickPath(["f:\\"]) == "P:\\",
            "F: is preferred with an available fallback");
        Require(api.List("Test source", "/").Folders?.Length == 3, "Listing");
        Require(api.List("Test source", "/").Files?[0].Size == 4096 && api.GetFileLength("Test source", "/file.txt") == 12,
            "File downloads report the true length rather than the listing's allocated size");
        Require(api.GetIcons("Home", "/").Icons?.ContainsKey("Test source") == true,
            "Home icon manifest uses an empty path");
        Require(api.GetIcons("Test source", "/My folder/").Icons?.ContainsKey("Nested folder") == true,
            "Nested icon manifest uses a source-relative path");
        Require(api.GetSourceRootIcon("Test source", "/")?.Url?.EndsWith("&v=test-root", StringComparison.Ordinal) == true,
            "Source ICO fallback uses the empty path and retains the icon version");
        Require(Encoding.ASCII.GetString(api.Read("Test source", "/file.txt", 12, 4, 4)) == "4567", "HTTP byte range");
        try
        {
            api.Read("Test source", "/file.txt", 13, 4, 4);
            throw new InvalidOperationException("Changed file length was accepted.");
        }
        catch (IOException) { }

        var icons = new FolderIcons();
        var choice = api.GetIcons("Test source", "/").Icons!["My folder"];
        byte[] generated = Task.Run(() => icons.Load(choice, api)).GetAwaiter().GetResult();
        using var image = new MemoryStream(generated);
        var decoder = new IconBitmapDecoder(image, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        Require(decoder.Frames.Select(frame => frame.PixelWidth).Order().SequenceEqual(
            new[] { 16, 20, 24, 28, 32, 40, 48, 64, 96, 128, 256 }),
            "Native icon frames for Explorer tabs across display scaling levels");
        var frame = decoder.Frames.Single(frame => frame.PixelWidth == 32);
        byte[] centre = new byte[4]; frame.CopyPixels(new System.Windows.Int32Rect(16, 18, 1, 1), centre, 4, 0);
        Require(centre[3] > 200, "Default folders use the same filled body as FilePoint Web");
        using (var policy = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Assets", "Content-icons.json"))))
        {
            var root = policy.RootElement;
            Require(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Assets", root.GetProperty("font").GetString()!)))) == root.GetProperty("sha256").GetString(), "Content font matches the Desktop/Lite shared manifest");
        }
        var ico = icons.Load(api.GetIcons("Test source", "/").Icons!["ICO folder"], api);
        Require(ico.SequenceEqual(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Assets", "FilePoint.ico"))),
            "Original ICO bytes");
        Require(Encoding.Unicode.GetString(FolderIcons.DesktopIni(choice)).Contains(FolderIcons.FileName(choice)),
            "Explorer icon metadata");
        Console.WriteLine("Passed API authentication, file ranges, original ICOs and Material icon rendering.");
        UpdateTests.Run().GetAwaiter().GetResult();
        RecycleShellTests.Run();
        TestScopedDevices(icons);
        TestOfficeLockFiles(icons);
        TestConnectionRecovery(icons);

        if (args.Contains("--native"))
        {
            RecycleShellTests.CheckNativeLibrary();
            WriteTests.Run();
            TestNative(api, icons, fixture);
            TestUnavailableCapacity(icons);
            TestRemount(api, icons);
            PerformanceTests.Run();
        }
        SignInTests.Run(args);
    }

    private static void TestScopedDevices(FolderIcons icons)
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var api = new FilePointApi(new Uri("https://filepoint.example"),
            new Fixture { HomeScope = "/Connected devices/USB Drive" });
        api.UseToken("fixture.header.signature");
        var drive = new FilePointDrive(api, icons, identity.User!);
        var info = new MockDokanFileInfo();
        Require(drive.FindFiles(@"\Connected devices\USB Drive", out var files, info) == DokanResult.Success &&
            files.Any(file => file.FileName == "portable.txt"), "Scoped devices use paths relative to Home");
        Require(drive.FindFiles(@"\Connected devices", out var devices, info) == DokanResult.Success &&
            !devices.Any(device => device.FileName == "Another USB"), "Do not display devices outside the Home scope");

        // Chromium can inspect file attributes first, then use that same
        // handle to stream an external drag-and-drop upload.
        using var normalApi = new FilePointApi(new Uri("https://filepoint.example"), new Fixture());
        normalApi.UseToken("fixture.header.signature");
        var browserDrive = new FilePointDrive(normalApi, icons, identity.User!);
        var browserInfo = new MockDokanFileInfo();
        Require(browserDrive.CreateFile(@"\Drives\Test source\file.txt", DokanNet.FileAccess.ReadAttributes,
            FileShare.Read, FileMode.Open, FileOptions.None, FileAttributes.Normal, browserInfo) == DokanResult.Success,
            "Browser metadata open");
        Require(browserDrive.GetFileInformation(@"\Drives\Test source\file.txt", out var browserMetadata, browserInfo) == DokanResult.Success &&
            browserMetadata.Length == 12,
            "Browser metadata must report actual bytes before the first read, not the allocated listing size");
        Require(browserDrive.GetFileInformation(@"\Drives\Test source\file.txt", out var pathMetadata, new MockDokanFileInfo()) == DokanResult.Success &&
            pathMetadata.Length == 12, "Path-only metadata must report the same exact length");
        Require(browserDrive.FindFilesWithPattern(@"\Drives\Test source", "file.txt", out var selectedFile, new MockDokanFileInfo()) == DokanResult.Success &&
            selectedFile.Single().Length == 12, "Exact-name file picker lookup must report actual bytes");
        byte[] browserBytes = new byte[12];
        Require(browserDrive.ReadFile(@"\Drives\Test source\file.txt", browserBytes, out int transferred, 0, browserInfo) == DokanResult.Success &&
            transferred == 12 && Encoding.ASCII.GetString(browserBytes) == "0123456789AB",
            "Browser metadata handle streams the authoritative file length");
    }

    private static void TestOfficeLockFiles(FolderIcons icons)
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var api = new FilePointApi(new Uri("https://filepoint.example"), new Fixture());
        api.UseToken("fixture.header.signature");
        var drive = new FilePointDrive(api, icons, identity.User!);
        Require(drive.FindFiles(@"\Drives\Test source", out var files, new MockDokanFileInfo()) == DokanResult.Success &&
            files.Any(file => file.FileName == "file.txt") &&
            !files.Any(file => file.FileName == "~$file.txt"),
            "Hide Office temporary lock files while keeping the real document visible");
    }

    private static void TestConnectionRecovery(FolderIcons icons)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var fixture = new Fixture { Offline = true };
        using var api = new FilePointApi(new Uri("https://filepoint.example"), fixture);
        api.UseToken("fixture.header.signature");
        var drive = new FilePointDrive(api, icons, identity.User!);
        const string source = @"\Drives\Test source";
        Require(drive.FindFiles(source, out _, new MockDokanFileInfo()) == (NtStatus)0xC000023C,
            "Explorer receives a network-unreachable status for an offline listing");
        Require(drive.Connection == DriveConnection.Offline, "A running mount can be offline");
        fixture.Offline = false;
        drive.CheckConnection();
        Require(drive.FindFiles(source, out var files, new MockDokanFileInfo()) == DokanResult.Success &&
            files.Any(file => file.FileName == "file.txt"),
            "The same drive and sign-in can list files after connectivity returns");
        fixture.Unreachable = true;
        drive.CheckConnection();
        int calls = fixture.Requests;
        Require(drive.FindFiles(source + @"\Plain folder", out _, new MockDokanFileInfo()) == (NtStatus)0xC000023C &&
            fixture.Requests == calls, "An uncached folder fails promptly without inventing empty contents");
        fixture.Unreachable = false;
        fixture.Rejected = true;
        drive.CheckConnection();
        Require(drive.Connection == DriveConnection.SignInRequired &&
            drive.FindFiles(source, out _, new MockDokanFileInfo()) == DokanResult.AccessDenied,
            "A rejected sign-in must not return offline listings");
        Console.WriteLine("Passed offline detection, prompt uncached errors and sign-in rejection.");
    }

    private static void TestNative(FilePointApi api, FolderIcons icons, Fixture fixture)
    {
        if (Environment.GetEnvironmentVariable("FILEPOINT_ARCH") is { } architecture)
            Require(RuntimeInformation.ProcessArchitecture.ToString().Equals(architecture, StringComparison.OrdinalIgnoreCase),
                "Native filesystem tests must run on the target architecture");
        using var identity = WindowsIdentity.GetCurrent();
        var fs = new FilePointDrive(api, icons, identity.User!);
        using var host = new DriveMount(fs);
        string mount = host.Path;
        var disk = new DriveInfo(mount);
        Require(disk.TotalSize == 20_000_000_000 && disk.AvailableFreeSpace == 7_000_000_000,
            "Windows receives server capacity");
        ExplorerIntegration.RegisterDriveIcon(mount);
        try { CheckShellIcon(mount, "FilePoint.ico"); }
        finally { ExplorerIntegration.UnregisterDriveIcon(mount); }
        string source = Path.Combine(mount, "Drives", "Test source");
        fixture.Offline = true;
        try
        {
            try
            {
                Directory.GetFiles(source);
                throw new InvalidOperationException("The offline listing should fail.");
            }
            catch (IOException error)
            {
                Require((error.HResult & 0xffff) == 1231, "Windows maps the outage to ERROR_NETWORK_UNREACHABLE");
            }
            Require(host.IsRunning, "The drive stays mounted while offline");
        }
        finally { fixture.Offline = false; fs.CheckConnection(); }
        Require(Directory.GetFiles(source).Any(path => Path.GetFileName(path) == "file.txt"),
            "Explorer can list files on the same mount once connectivity returns");
        Require(Directory.Exists(Path.Combine(mount, "Drives")) && !Directory.Exists(Path.Combine(mount, "Test source")),
            "Physical storage sources are grouped under Drives");
        Require(Directory.Exists(Path.Combine(mount, "Drives", "Backup")) && !Directory.Exists(Path.Combine(mount, "Backup")),
            "Backup is grouped with the drives without moving the server source");
        Require(Directory.GetDirectories(mount).Length == 3 && !Directory.Exists(Path.Combine(mount, "Home")), "Drive scopes");
        void CheckTabIcon(string directory, IconChoice expected)
        {
            string iniPath = Path.Combine(directory, "desktop.ini");
            byte[] image = File.ReadAllBytes(Path.Combine(directory, FolderIcons.FileName(expected)));
            string local = IconResource(iniPath);
            Require(Path.IsPathFullyQualified(local) && !local.StartsWith(mount, StringComparison.OrdinalIgnoreCase) &&
                File.ReadAllBytes(local).SequenceEqual(image), "Explorer receives matching local artwork");
            CheckShellIcon(directory, local);
        }

        string devices = Path.Combine(mount, "Connected devices");
        string usb = Path.Combine(devices, "USB Drive");
        Require(Directory.GetDirectories(devices).Length == 2 && !Directory.Exists(Path.Combine(devices, "Locked USB")),
            "Only ready devices appear in Explorer");
        CheckTabIcon(devices, new IconChoice(null, "/__foldericons/device-icon?kind=device"));
        CheckTabIcon(usb, new IconChoice(null, "/__foldericons/device-icon?kind=usb"));
        Require(File.ReadAllText(Path.Combine(usb, "PORTABLE.txt")) == "0123456789AB", "Open a device file through Explorer");
        fixture.DeviceAttached = false;
        Require(SpinWait.SpinUntil(() => Directory.GetDirectories(devices).Length == 0, TimeSpan.FromSeconds(8)),
            "Devices disappear after the server reports disconnection and the folder refreshes");
        var rootIcon = api.GetIcons("Home", "").Icons!["Test source"];
        CheckTabIcon(source, rootIcon);
        string scoped = Path.Combine(mount, "Scoped source");
        CheckTabIcon(scoped, new IconChoice("hard_drive", null));
        CheckTabIcon(Path.Combine(scoped, "Scoped child"), new IconChoice("person", null));
        Require(File.ReadAllText(Path.Combine(source, "FILE.txt")) == "0123456789AB",
            "File open through Windows when the listing reports allocated size");
        string folder = Path.Combine(source, "My folder");
        Require(File.GetAttributes(folder).HasFlag(FileAttributes.System), "Explorer processes folder metadata without a read-only directory flag");
        string ini = Path.Combine(folder, "desktop.ini");
        Require(File.GetAttributes(ini).HasFlag(FileAttributes.System), "Synthetic metadata attributes");
        var choice = new IconChoice("folder", null);
        Require(File.ReadAllText(ini).Contains(FolderIcons.FileName(choice)), "Synthetic desktop.ini contents");
        Require(File.ReadAllBytes(Path.Combine(folder, FolderIcons.FileName(choice))).Length > 100, "Synthetic ICO contents");
        CheckTabIcon(folder, choice);
        string original = File.ReadAllText(ini);
        var children = Directory.GetFiles(folder);
        Require(children.Length == 2 && children.Contains(Path.Combine(folder, "desktop (server 2).ini")) &&
            File.ReadAllText(Path.Combine(folder, "desktop (server 2).ini")) == "0123456789AB",
            "Keep the original server ini accessible even if the first alias is taken");
        Require(File.ReadAllText(ini) == original, "Enumerating a child must not replace its generated desktop.ini");
        CheckTabIcon(folder, choice);
        CheckTabIcon(Path.Combine(source, "Plain folder"), new IconChoice("folder", null));
        CheckTabIcon(Path.Combine(folder, "Nested folder"), new IconChoice("person", null));
        var icoChoice = api.GetIcons("Test source", "/").Icons!["ICO folder"];
        CheckTabIcon(Path.Combine(source, "ICO folder"), icoChoice);
        string remoteIcon = Path.Combine(source, "ICO folder", FolderIcons.FileName(icoChoice));
        byte[] artwork = File.ReadAllBytes(remoteIcon);
        int transitions = 0;
        fs.ConnectionChanged += () => Interlocked.Increment(ref transitions);
        fixture.Unreachable = true;
        fs.CheckConnection();
        fs.CheckConnection();
        Require(transitions == 1 && fs.Connection == DriveConnection.Offline && host.IsRunning,
            "Notify only once per outage while keeping the mount");
        Require(Directory.GetDirectories(source).Length == 3 && File.ReadAllText(ini) == original &&
            File.ReadAllBytes(remoteIcon).SequenceEqual(artwork), "Cached folder listings and artwork survive an outage");
        CheckTabIcon(folder, choice);
        fixture.Unreachable = false;
        fs.CheckConnection();
        Require(transitions == 2 && fs.Connection == DriveConnection.Connected &&
            Directory.GetDirectories(source).Length == 3, "Recovery refreshes the same mount");
        bool blocked = false;
        try { File.WriteAllText(Path.Combine(source, "blocked.txt"), "blocked"); }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException) { blocked = true; }
        Require(blocked && !File.Exists(Path.Combine(source, "blocked.txt")), "Read-only mount");
        Console.WriteLine("Passed native mount, server capacity, file open, Shell icons, and read-only enforcement.");
    }

    private static void TestUnavailableCapacity(FolderIcons icons)
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var api = new FilePointApi(new Uri("https://filepoint.example"),
            new Fixture { HomeScope = "/Connected devices/USB Drive" });
        api.UseToken("fixture.header.signature");
        using var host = new DriveMount(new FilePointDrive(api, icons, identity.User!));
        Require(Directory.GetDirectories(host.Path).Length > 0,
            "Windows can browse a drive without capacity statistics");
        try
        {
            long size = new DriveInfo(host.Path).TotalSize;
            throw new InvalidOperationException($"Windows returned {size} bytes for a drive with unavailable capacity.");
        }
        catch (IOException error)
        {
            Require((error.HResult & 0xffff) == 50, "Windows reports unavailable capacity as ERROR_NOT_SUPPORTED");
        }
    }

    private static void TestRemount(FilePointApi api, FolderIcons icons)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User!;
        string mount;
        using (var host = new DriveMount(new FilePointDrive(api, icons, user)))
        {
            mount = host.Path;
            Require(host.IsRunning, "A healthy mount is detected as running");
            using var driver = new Dokan(new DokanNet.Logging.NullLogger());
            Require(driver.RemoveMountPoint(mount), "Simulate Windows losing the FilePoint mount");
            Require(SpinWait.SpinUntil(() => !host.IsRunning, TimeSpan.FromSeconds(10)), "Detect the dropped mount");
        }
        using var restored = new DriveMount(new FilePointDrive(api, icons, user), mount);
        Require(restored.IsRunning && restored.Path == mount &&
            File.ReadAllText(Path.Combine(mount, "Drives", "Test source", "FILE.txt")) == "0123456789AB",
            "Restore the same drive letter and read files with the existing sign-in");
        Console.WriteLine("Passed dropped-drive detection and remount with the existing session.");
    }

    private static string IconResource(string ini) =>
        File.ReadLines(ini).Single(line => line.StartsWith("IconResource=", StringComparison.Ordinal))
            ["IconResource=".Length..^2];

    private static void CheckShellIcon(string path, string expectedName)
    {
        const uint iconLocation = 0x00001000;
        var result = SHGetFileInfo(path, 0, out var fileInfo, (uint)Marshal.SizeOf<ShellFileInfo>(), iconLocation);
        Require(result != IntPtr.Zero && (Path.IsPathFullyQualified(expectedName)
            ? string.Equals(fileInfo.DisplayName, expectedName, StringComparison.OrdinalIgnoreCase)
            : Path.GetFileName(fileInfo.DisplayName) == expectedName),
            $"Windows Shell icon for '{Path.GetFileName(path)}' returned '{fileInfo.DisplayName}'.");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, out ShellFileInfo info, uint size, uint flags);

    private static void Require(bool condition, string name)
    {
        if (!condition)
            throw new InvalidOperationException(name);
    }

    private static void TestRememberedSignIn()
    {
        string address = "https://filepoint.example/";
        string path = Path.Combine(Path.GetTempPath(), $"FilePoint-sign-in-{Guid.NewGuid():N}.bin");
        var login = new SavedConnection(address, null, "A + B", "p+%£");
        try
        {
            login.Save(path);
            Require(SavedConnection.Load(path) == login &&
                !Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains("p+%£", StringComparison.Ordinal),
                "Remember a username and password in an encrypted Windows credential file");
            using var api = new FilePointApi(new Uri(address), new Fixture { RequireVerificationCode = false });
            Require(api.RestoreAccount(SavedConnection.Load(path)!).Username == "Test", "Reconnect with the stored password");
            var verified = login with { Token = "fixture.header.signature" };
            using var mfa = new FilePointApi(new Uri(address), new Fixture());
            Require(mfa.RestoreAccount(verified).Username == "Test", "Reuse an active verified session without asking for another code");
            try
            {
                mfa.RestoreAccount(verified with { Token = "expired.header.signature" });
                throw new InvalidOperationException("An expired verified session must ask for a new code.");
            }
            catch (VerificationRequiredException) { }
            File.WriteAllBytes(path, ProtectedData.Protect(
                """{"Address":"https://filepoint.example/","Token":"fixture.header.signature"}"""u8.ToArray(),
                null, DataProtectionScope.CurrentUser));
            var legacy = SavedConnection.Load(path)!;
            Require(!legacy.HasPassword && api.RestoreAccount(legacy).Username == "Test",
                "Reconnect using an API token saved by an earlier FilePoint version");
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".tmp");
        }
    }

    private sealed class Fixture : HttpMessageHandler
    {
        internal string HomeScope { get; init; } = "/";
        internal volatile bool DeviceAttached = true;
        internal volatile bool Offline;
        internal volatile bool Unreachable, Rejected;
        internal int Requests;
        internal bool RequireVerificationCode { get; init; } = true;

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            if (Rejected) return new(HttpStatusCode.Unauthorized);
            if (Unreachable) throw new HttpRequestException("Simulated Wi-Fi loss.");
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/api/auth/login")
            {
                Require(request.Method == HttpMethod.Post && uri.Query == "?username=A%20%2B%20B", "Username encoding");
                Require(request.Headers.GetValues("X-Password").Single() == "p%2B%25%C2%A3", "Password encoding");
                if (RequireVerificationCode && !request.Headers.Contains("X-Secret"))
                    return new(HttpStatusCode.Forbidden)
                    {
                        Content = new StringContent("""{"status":403,"message":"OTP code is required for user"}""")
                    };
                if (RequireVerificationCode)
                    Require(request.Headers.GetValues("X-Secret").Single() == "123456", "Verification code");
                return Text("fixture.header.signature");
            }
            if (uri.AbsolutePath == "/api/users" && request.Headers.Authorization?.Parameter == "expired.header.signature")
                return new(HttpStatusCode.Unauthorized);
            Require(request.Headers.Authorization?.Parameter == "fixture.header.signature", "Bearer authentication");
            return uri.AbsolutePath switch
            {
                "/api/users" => Text($$"""
                    {"username":"Test","scopes":[{"name":"Test source","scope":"/"},{"name":"Home","scope":"{{HomeScope}}"},
                    {"name":"Scoped source","scope":"/Team space"},{"name":"Backup","scope":"/"}]}
                    """),
                "/__foldericons/devices" => Text(DeviceAttached ? """
                    {"devices":[
                       {"name":"USB Drive","path":"Connected devices/USB Drive","source":"Home","status":"ready",
                        "iconUrl":"/__foldericons/device-icon?kind=usb"},
                       {"name":"Another USB","path":"Connected devices/Another USB","source":"Home","status":"ready"},
                       {"name":"Locked USB","path":"Connected devices/Locked USB","source":"Home","status":"locked"},
                       {"name":"Invalid device","path":"Documents/Invalid device","source":"Home","status":"ready"}]}
                    """ : """{"devices":[]}"""),
                "/api/resources" when Offline => throw new HttpRequestException("Simulated network outage."),
                "/api/resources" when HomeScope == "/" &&
                    uri.Query == "?source=Home&path=%2FConnected%20devices%2FUSB%20Drive" =>
                    Text("""{"files":[{"name":"portable.txt","size":4096}]}"""),
                "/api/resources" when HomeScope == "/Connected devices/USB Drive" &&
                    uri.Query == "?source=Home&path=%2F" => Text("""{"files":[{"name":"portable.txt","size":4096}]}"""),
                "/api/resources" when uri.Query == "?source=Test%20source&path=%2F" => Text("""
                    {"folders":[{"name":"My folder"},{"name":"ICO folder"},{"name":"Plain folder"}],"files":[{"name":"file.txt","size":4096},{"name":"~$file.txt","size":128}]}
                    """),
                "/api/resources" when uri.Query == "?source=Test%20source&path=%2FMy%20folder" =>
                    Text("""{"folders":[{"name":"Nested folder"}],"files":[{"name":"desktop.ini","size":4096},{"name":"desktop (server).ini","size":4096}]}"""),
                "/api/resources" when uri.Query == "?source=Scoped%20source&path=%2F" =>
                    Text("""{"folders":[{"name":"Scoped child"}]}"""),
                "/api/resources" => Text("{}"),
                "/__foldericons/icons" when uri.Query.Contains("path=%2F", StringComparison.Ordinal) =>
                    new(HttpStatusCode.Forbidden),
                "/__foldericons/icons" when uri.Query == "?source=Home&path=" =>
                    Text("""
                        {"icons":{"Test source":{"url":"/__foldericons/icon?source=Home&path=Test%20source&v=home-test"}},
                         "storage":{"Test source":{"category":"drive","total":20000000000,"free":7000000000},
                                    "Scoped source":{"category":"folder","total":20000000000,"free":7000000000},
                                    "Backup":{"category":"folder","total":20000000000,"free":7000000000},
                                    "Other":{"category":"drive","total":10000000000,"free":10000000000},
                                    "Connected devices":{"category":"folder"}}}
                        """),
                "/__foldericons/icons" when uri.Query == "?source=Test%20source&path=" =>
                    Text("""{"icons":{"My folder":{"material":"folder"},"ICO folder":{"url":"/__foldericons/icon?id=fixture"}}}"""),
                "/__foldericons/icons" when uri.Query == "?source=Test%20source&path=My%20folder" =>
                    Text("""{"icons":{"Nested folder":{"material":"person"}}}"""),
                "/__foldericons/icons" when uri.Query == "?source=Scoped%20source&path=Team%20space" =>
                    Text("""{"icons":{"Scoped child":{"material":"person"}}}"""),
                "/__foldericons/icons" => Text("""{"icons":{}}"""),
                "/__foldericons/folder-icon" when uri.Query == "?source=Scoped%20source&path=Team%20space" =>
                    Text("""{"icon":"hard_drive"}"""),
                "/__foldericons/folder-icon" when uri.Query == "?source=Test%20source&path=" =>
                    Text("""{"icon":""}"""),
                "/__foldericons/icon" when request.Method == HttpMethod.Head && uri.Query == "?source=Test%20source&path=" =>
                    new(HttpStatusCode.OK) { Headers = { ETag = new EntityTagHeaderValue("\"test-root\"") } },
                "/__foldericons/icon" or "/__foldericons/device-icon" => new(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Assets", "FilePoint.ico")))
                },
                "/api/resources/download" => Download(request),
                _ => new(HttpStatusCode.NotFound)
            };
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Send(request, cancellationToken));

        private static HttpResponseMessage Text(string content) => new(HttpStatusCode.OK) { Content = new StringContent(content) };

        private static HttpResponseMessage Download(HttpRequestMessage request)
        {
            Require(request.RequestUri!.Query is "?source=Test%20source&file=%2Ffile.txt" or
                "?source=Test%20source&file=%2FMy%20folder%2Fdesktop.ini" or
                "?source=Home&file=%2FConnected%20devices%2FUSB%20Drive%2Fportable.txt", "Download path encoding");
            if (request.Method == HttpMethod.Head)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([]) { Headers = { ContentLength = 12 } }
                };
            var range = request.Headers.Range!.Ranges.Single();
            int from = (int)range.From!.Value, to = (int)range.To!.Value;
            var content = new ByteArrayContent(Encoding.ASCII.GetBytes("0123456789AB")[from..(to + 1)]);
            content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, 12);
            return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
        }
    }
}
