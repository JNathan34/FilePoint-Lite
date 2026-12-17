using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DokanNet;

namespace FilePoint.Windows;

internal enum DriveConnection { Connected, Offline, SignInRequired }

internal sealed class FilePointDrive : IDokanOperations
{
    private const FileAttributes VirtualAttributes = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReadOnly;
    private const string DevicesFolder = "Connected devices";
    internal const string DrivesFolder = "Drives";
    internal const string RecycleBinFolder = "Recycle Bin.{D4EB4E87-11D0-4C0A-B6F5-7B786253E902}";
    private static readonly StringComparer NameComparer = StringComparer.OrdinalIgnoreCase;
    private readonly FilePointApi api;
    private readonly FolderIcons icons;
    private readonly Node root = new("", "", "/", @"\", true, 0, DateTimeOffset.UnixEpoch, false, null);
    private readonly string sddl;
    private readonly SecurityIdentifier user;
    private readonly HashSet<string> writableSources;
    private readonly Action<string>? uploadFailed;
    private readonly bool canRecycle;
    private readonly bool hasRecycleBin;
    private readonly Action<string>? recycleFailed;
    private readonly ConcurrentDictionary<string, byte> writers = new(NameComparer);
    internal bool CanWrite => writableSources.Count > 0;
    private readonly ConcurrentDictionary<string, CachedDirectory> directories = new(NameComparer);
    private readonly ConcurrentDictionary<string, CachedManifest> manifests = new(StringComparer.Ordinal);
    private readonly System.Threading.SemaphoreSlim metadataRefresh = new(1);
    internal event Action<string>? MetadataChanged;
    private int connection;
    internal DriveConnection Connection => (DriveConnection)Volatile.Read(ref connection);
    internal event Action? ConnectionChanged;
    private readonly object spaceLock = new();
    private DateTimeOffset spaceExpires;
    private DiskSpace? diskSpace;

    private sealed record Node(string Name, string Source, string Path, string WindowsPath, bool Directory,
        long Length, DateTimeOffset Modified, bool Hidden, IconChoice? Icon, byte[]? Data = null, string IconScope = "",
        bool IsDeviceGroup = false, bool VisibleShortcut = false, bool IsDriveGroup = false)
    {
        // Share the authoritative download length across Explorer's repeated opens of
        // one listing. A refreshed/invalidated directory creates fresh nodes and lengths.
        internal Lazy<long>? ExactLength { get; set; }
        // System enables desktop.ini without the ReadOnly flag that blocks
        // Win32 directory deletion. Write permissions still come from the source.
        internal FileAttributes Attributes => Directory
            ? FileAttributes.Directory | (Icon is null ? 0 : FileAttributes.System) |
              (Hidden ? FileAttributes.Hidden : 0)
            : Data is not null && !VisibleShortcut ? VirtualAttributes :
              FileAttributes.ReadOnly | (Hidden ? FileAttributes.Hidden : 0);
    }

    private sealed record CachedDirectory(DateTimeOffset Expires, Lazy<Node[]> Children);
    private sealed class CachedManifest(Func<IconManifest?> load)
    {
        internal readonly Lazy<IconManifest?> Value = new(load);
        internal DateTimeOffset Expires = DateTimeOffset.UtcNow.AddSeconds(15);
        internal bool Refreshing;
    }

    private sealed class OpenFile(Node node, WritableFile? writable = null)
    {
        internal Node Node { get; set; } = node;
        internal WritableFile? Writable { get; } = writable;
        internal bool WriterReserved { get; set; } = writable is not null;
        internal bool DeletePending { get; set; }
        internal bool FailedWrite { get; set; }
        internal bool FailedCleanupSave { get; set; }
        internal byte[]? Block { get; set; }
        internal long Offset { get; set; }
    }

    internal FilePointDrive(FilePointApi api, FolderIcons icons, SecurityIdentifier user,
        IEnumerable<string>? writableSources = null, Action<string>? uploadFailed = null,
        bool canRecycle = false, Action<string>? recycleFailed = null, bool hasRecycleBin = false)
    {
        this.api = api;
        this.icons = icons;
        this.user = user;
        this.writableSources = new HashSet<string>(writableSources ?? [], StringComparer.Ordinal);
        this.uploadFailed = uploadFailed;
        this.canRecycle = canRecycle;
        this.hasRecycleBin = hasRecycleBin;
        this.recycleFailed = recycleFailed;
        sddl = $"O:{user}G:{user}D:P(A;;FA;;;SY)(A;;{(CanWrite ? "FA" : "FRFX")};;;{user})";
    }

    private void SetConnection(DriveConnection state)
    {
        if (Interlocked.Exchange(ref connection, (int)state) == (int)state)
            return;

        if (state != DriveConnection.Offline)
        {
            // A successful probe must revalidate stale listings, including in
            // open tabs. Never continue browsing a rejected session's cache.
            var paths = directories.Keys;
            RefreshListings();
            lock (spaceLock)
            {
                spaceExpires = default;
                if (state == DriveConnection.SignInRequired) diskSpace = null;
            }
            MetadataChanged?.Invoke(@"\");
            foreach (var path in paths.Where(path => path != @"\").Take(64))
                MetadataChanged?.Invoke(path);
        }
        ConnectionChanged?.Invoke();
    }

    internal void CheckConnection()
    {
        try
        {
            api.GetAccount();
            SetConnection(DriveConnection.Connected);
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            SetConnection(DriveConnection.SignInRequired);
        }
        catch (ObjectDisposedException) { /* Disconnected while the probe was running. */ }
        catch (Exception error) when (IsIconLookupFailure(error) || error is InvalidDataException)
        {
            SetConnection(DriveConnection.Offline);
        }
    }

    private NtStatus Status(Exception exception)
    {
        if (FilePointApi.IsConnectionFailure(exception))
            SetConnection(DriveConnection.Offline);
        return MapStatus(exception);
    }

    private static NtStatus MapStatus(Exception exception) => exception switch
    {
        OperationCanceledException => NtStatus.IoTimeout,
        _ when FilePointApi.IsConnectionFailure(exception) => (NtStatus)0xC000023C, // STATUS_NETWORK_UNREACHABLE
        FileNotFoundException => DokanResult.FileNotFound,
        DirectoryNotFoundException => DokanResult.PathNotFound,
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => DokanResult.AccessDenied,
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => DokanResult.FileNotFound,
        HttpRequestException { StatusCode: HttpStatusCode.Conflict } => DokanResult.SharingViolation,
        HttpRequestException { StatusCode: (HttpStatusCode)507 } => DokanResult.DiskFull,
        IOException error when (error.HResult & 0xffff) is 39 or 112 => DokanResult.DiskFull,
        UnauthorizedAccessException => DokanResult.AccessDenied,
        _ => DokanResult.Error
    };

    public NtStatus CreateFile(string name, DokanNet.FileAccess access, FileShare share,
        FileMode mode, FileOptions options, FileAttributes attributes, IDokanFileInfo info)
    {
        try
        {
            // This mount is restricted to the interactive user session by
            // DriveMount. Dokan may not expose a requestor token for Explorer's
            // reconnect/metadata requests (especially after a network change),
            // so rejecting a missing or transient requestor here makes the
            // whole drive appear to have an ACL problem even though its SDDL is
            // valid. Windows still applies the descriptor returned by
            // GetFileSecurity, and the mount is not exposed outside this
            // session.
            const uint writeOrDelete = 0x500D0116;
            bool write = mode != FileMode.Open || ((uint)access & writeOrDelete) != 0 || options.HasFlag(FileOptions.DeleteOnClose);
            if (Connection == DriveConnection.SignInRequired)
                return DokanResult.AccessDenied;
            if (write && Connection == DriveConnection.Offline)
                return (NtStatus)0xC000023C;
            if (write && !CanWrite)
                return ReadOnly;
            Node item;
            try { item = Resolve(name); }
            catch (FileNotFoundException) when (write && mode is FileMode.Create or FileMode.CreateNew or FileMode.OpenOrCreate or FileMode.Append)
            {
                return OpenNew(name, attributes, options, info);
            }
            if (info.IsDirectory && !item.Directory)
                return DokanResult.NotADirectory;
            info.IsDirectory = item.Directory;
            if (write)
            {
                if (mode == FileMode.CreateNew)
                    return DokanResult.FileExists;
                if (!IsWritable(item))
                    return ReadOnly;
                if (options.HasFlag(FileOptions.DeleteOnClose))
                {
                    var status = CheckRecycle(item, null);
                    if (status != DokanResult.Success)
                        return status;
                }
                const uint writeData = 0x50000006;
                if (!item.Directory && (mode is FileMode.Create or FileMode.Truncate or FileMode.Append ||
                    ((uint)access & writeData) != 0))
                    return OpenWritable(item, true, mode is FileMode.Create or FileMode.Truncate, info);
            }
            const uint readData = 0xA0000021; // Read/execute, including generic access.
            info.Context = new OpenFile(((uint)access & readData) == 0 ? item : WithFileLength(item));
            return DokanResult.Success;
        }
        catch (Exception exception) { return Status(exception); }
    }

    private bool IsWritable(Node node) => node.Data is null && writableSources.Contains(node.Source);

    private NtStatus OpenNew(string name, FileAttributes attributes, FileOptions options, IDokanFileInfo info)
    {
        int separator = name.LastIndexOf('\\');
        if (separator <= 0)
            return ReadOnly;
        string leaf = name[(separator + 1)..];
        if (!ValidName(leaf) || leaf.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) ||
            leaf.StartsWith(".filepoint-", StringComparison.OrdinalIgnoreCase) ||
            leaf.Equals(".plexpoint-recycle-bin", StringComparison.OrdinalIgnoreCase) ||
            leaf.Equals(".plexpoint-history", StringComparison.OrdinalIgnoreCase))
            return DokanResult.AccessDenied;
        var parent = Resolve(name[..separator]);
        if (!parent.Directory)
            return DokanResult.NotADirectory;
        if (!IsWritable(parent))
            return ReadOnly;
        bool directory = info.IsDirectory || attributes.HasFlag(FileAttributes.Directory);
        var item = new Node(leaf, parent.Source, parent.Path.TrimEnd('/') + "/" + leaf, ChildPath(parent, leaf),
            directory, 0, DateTimeOffset.UtcNow, false, directory ? new IconChoice("folder", null) : null, IconScope: parent.IconScope);
        if (!directory)
            return OpenWritable(item, false, true, info);
        if (options.HasFlag(FileOptions.DeleteOnClose))
            return ReadOnly;
        api.CreateDirectory(item.Source, item.Path);
        directories.TryRemove(parent.WindowsPath, out _);
        info.IsDirectory = true;
        info.Context = new OpenFile(item);
        return DokanResult.Success;
    }

    private NtStatus OpenWritable(Node item, bool exists, bool truncate, IDokanFileInfo info)
    {
        if (!writers.TryAdd(item.WindowsPath, 0))
            return DokanResult.SharingViolation;
        try
        {
            var local = new WritableFile(api, item.Source, item.Path, item.Name, exists, truncate,
                () => info.TryResetTimeout(60_000));
            info.Context = new OpenFile(item, local);
            return DokanResult.Success;
        }
        catch
        {
            writers.TryRemove(item.WindowsPath, out _);
            throw;
        }
    }

    public void Cleanup(string name, IDokanFileInfo info)
    {
        if (info.Context is not OpenFile open)
            return;
        lock (open)
        {
            open.DeletePending = info.DeletePending;
            if (open.DeletePending && open.Writable?.IsNew != true && CanRecycle(open.Node))
            {
                var node = open.Node;
                bool reserved = open.WriterReserved || writers.TryAdd(node.WindowsPath, 0);
                try
                {
                    if (!reserved)
                        throw new IOException("The item is open for writing.");
                    api.Recycle(node.Source, node.Path);
                    open.Writable?.Discard();
                    directories.TryRemove(node.WindowsPath[..node.WindowsPath.LastIndexOf('\\')], out _);
                    if (node.Directory)
                        directories.Clear();
                }
                catch (Exception)
                {
                    recycleFailed?.Invoke(node.Name);
                    if (open.Writable is not null)
                        open.FailedWrite = true; // Preserve any unsaved changes locally.
                }
                finally
                {
                    if (reserved && !open.WriterReserved)
                        writers.TryRemove(node.WindowsPath, out _);
                }
            }
            else if (open.DeletePending && open.Writable?.IsNew == true)
            {
                open.Writable.Discard();
            }
            if (open.Writable is { } local && !open.DeletePending && !open.FailedWrite)
            {
                // Windows can start its next move/delete step before CloseFile runs.
                try { Save(open, local, info); }
                catch (Exception) { open.FailedCleanupSave = true; }
            }
            ReleaseWriter(open);
            if (open.Writable is null)
                info.Context = null;
        }
    }

    public void CloseFile(string name, IDokanFileInfo info)
    {
        if (info.Context is not OpenFile { Writable: { } local } open)
            return;
        info.Context = null;
        try
        {
            lock (open)
            {
                try
                {
                    using (local)
                    {
                        if (!open.DeletePending && !info.DeletePending && !open.FailedWrite && !open.FailedCleanupSave)
                            Save(open, local, info);
                    }
                    if (open.FailedCleanupSave)
                        uploadFailed?.Invoke(local.LocalPath);
                }
                finally { ReleaseWriter(open); }
            }
        }
        catch (Exception) { uploadFailed?.Invoke(local.LocalPath); }
    }

    private void ReleaseWriter(OpenFile open)
    {
        if (!open.WriterReserved)
            return;
        writers.TryRemove(open.Node.WindowsPath, out _);
        open.WriterReserved = false;
    }

    private bool ReserveWriter(OpenFile open) =>
        open.WriterReserved || (open.WriterReserved = writers.TryAdd(open.Node.WindowsPath, 0));

    public NtStatus GetFileInformation(string name, out FileInformation information, IDokanFileInfo info)
    {
        information = default;
        try
        {
            var open = info.Context as OpenFile;
            var item = open?.Node ?? Resolve(name);
            if (open?.Writable is { } local)
            {
                lock (open)
                    item = item with { Length = local.Length };
            }
            else
            {
                // Browsers snapshot the size before uploading. Correcting it only
                // on ReadFile is too late: the promised body length already differs.
                item = WithFileLength(item);
                if (open is not null) open.Node = item;
            }
            information = Info(item);
            return DokanResult.Success;
        }
        catch (Exception exception) { return Status(exception); }
    }

    public NtStatus ReadFile(string name, byte[] buffer, out int transferred, long offset, IDokanFileInfo info)
    {
        transferred = 0;
        try
        {
            var open = info.Context as OpenFile ?? new OpenFile(WithFileLength(Resolve(name)));
            var item = open.Node;
            if (item.Directory)
                return (NtStatus)0xC00000BA;
            if (offset < 0)
                return DokanResult.InvalidParameter;
            // Chromium often opens a dropped file with FILE_READ_ATTRIBUTES,
            // then reads that very handle to stream its upload.  That open
            // deliberately avoided a HEAD request, so refresh the size at the
            // point bytes are actually requested.  Directory listings can use
            // allocation sizes, which must never become a download range.
            if (item.Data is null)
            {
                item = WithFileLength(item);
                open.Node = item;
            }
            if (open.Writable is { HasLocalData: true } local)
            {
                lock (open)
                {
                    using var heartbeat = new System.Threading.Timer(_ => info.TryResetTimeout(60_000), null, 0, 10_000);
                    local.Data.Position = offset;
                    transferred = local.Data.Read(buffer);
                }
                return DokanResult.Success;
            }
            if (buffer.Length == 0 || offset >= item.Length)
                return DokanResult.Success;

            int count = (int)Math.Min(buffer.Length, item.Length - offset);
            if (item.Data is { } data)
            {
                Array.Copy(data, offset, buffer, 0, count);
            }
            else
            {
                lock (open)
                {
                    int copied = 0;
                    while (copied < count)
                    {
                        long start = offset + copied;
                        if (open.Block is null || start < open.Offset || start >= open.Offset + open.Block.Length)
                        {
                            // Keep isolated thumbnail/metadata reads small, then read ahead
                            // for copies and applications consuming the file sequentially.
                            bool sequential = open.Block is not null && start == open.Offset + open.Block.Length;
                            int blockSize = (int)Math.Min(item.Length - start,
                                Math.Max(count - copied, sequential ? 4 * 1024 * 1024 : 256 * 1024));
                            open.Block = api.Read(item.Source, item.Path, item.Length, start, blockSize);
                            open.Offset = start;
                        }
                        int inBlock = (int)(start - open.Offset);
                        int chunk = Math.Min(count - copied, open.Block.Length - inBlock);
                        Array.Copy(open.Block, inBlock, buffer, copied, chunk);
                        copied += chunk;
                    }
                }
            }
            transferred = count;
            return DokanResult.Success;
        }
        catch (Exception exception) { return Status(exception); }
    }

    public NtStatus FindFiles(string name, out IList<FileInformation> files, IDokanFileInfo info) =>
        FindFilesWithPattern(name, "*", out files, info);

    public NtStatus FindFilesWithPattern(string name, string pattern, out IList<FileInformation> files, IDokanFileInfo info)
    {
        files = [];
        try
        {
            // Listing a root or resolving a nested folder can make several bounded HTTP
            // requests. Keep Dokan from dropping the whole drive while they time out.
            using var heartbeat = new System.Threading.Timer(_ => info.TryResetTimeout(60_000), null, 10_000, 10_000);
            var folder = (info.Context as OpenFile)?.Node ?? Resolve(name);
            if (!folder.Directory)
                return DokanResult.NotADirectory;
            if ((NameComparer.Equals(pattern, "desktop.ini") || pattern.StartsWith(".filepoint-icon-", StringComparison.OrdinalIgnoreCase)) &&
                pattern.IndexOfAny(['*', '?']) < 0 && FolderIconFile(folder, pattern) is { } iconFile)
            {
                files = [Info(iconFile)];
                return DokanResult.Success;
            }
            bool exactName = pattern.IndexOfAny(['*', '?']) < 0;
            files = Children(folder)
                // Explorer opens the icon files by name. Wildcard enumeration feeds folder copy and delete.
                .Where(node => node.Data is null || node.VisibleShortcut || NameComparer.Equals(pattern, node.Name))
                .Where(node => FileSystemName.MatchesWin32Expression(pattern, node.Name))
                .Select(node => Info(exactName ? WithFileLength(node) : node)).ToArray();
            return DokanResult.Success;
        }
        catch (Exception exception) { return Status(exception); }
    }

    public NtStatus GetFileSecurity(string name, out FileSystemSecurity? security,
        AccessControlSections sections, IDokanFileInfo info)
    {
        security = info.IsDirectory ? new DirectorySecurity() : new FileSecurity();
        security.SetSecurityDescriptorSddlForm(sddl);
        return DokanResult.Success;
    }

    public NtStatus GetVolumeInformation(out string label, out FileSystemFeatures features, out string name,
        out uint maxNameLength, IDokanFileInfo info)
    {
        label = "FilePoint";
        name = "FilePoint";
        maxNameLength = 255;
        features = FileSystemFeatures.CasePreservedNames | FileSystemFeatures.UnicodeOnDisk |
            FileSystemFeatures.PersistentAcls | (CanWrite ? 0 : FileSystemFeatures.ReadOnlyVolume);
        return DokanResult.Success;
    }

    public NtStatus GetDiskFreeSpace(out long available, out long total, out long free, IDokanFileInfo info)
    {
        available = total = free = 0;
        lock (spaceLock)
        {
            if (Connection == DriveConnection.Connected && spaceExpires <= DateTimeOffset.UtcNow)
            {
                try { diskSpace = api.GetDiskSpace(); }
                catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                {
                    diskSpace = null;
                }
                catch (Exception error) when (IsIconLookupFailure(error) || error is OverflowException or InvalidDataException)
                {
                    // Keep the last known reading through brief server or network outages.
                    if (FilePointApi.IsConnectionFailure(error)) SetConnection(DriveConnection.Offline);
                }
                spaceExpires = DateTimeOffset.UtcNow.AddSeconds(diskSpace is null ? 5 : 30);
            }
            if (diskSpace is not { } space)
                // NotImplemented tells Dokan to advertise a synthetic 1 GB volume.
                return (NtStatus)0xC00000BB; // STATUS_NOT_SUPPORTED
            available = free = space.Free;
            total = space.Total;
            return DokanResult.Success;
        }
    }

    private const NtStatus ReadOnly = (NtStatus)0xC00000A2;
    public NtStatus WriteFile(string name, byte[] buffer, out int written, long offset, IDokanFileInfo info)
    {
        written = 0;
        if (info.Context is not OpenFile { Writable: { } local } open)
            return ReadOnly;
        try
        {
            lock (open)
            {
                // Dokan can deliver paging writes after Cleanup for memory-mapped files.
                if (!ReserveWriter(open))
                    return DokanResult.SharingViolation;
                using var heartbeat = new System.Threading.Timer(_ => info.TryResetTimeout(60_000), null, 0, 10_000);
                local.Write(buffer, info.WriteToEndOfFile ? local.Length : offset,
                    () => info.TryResetTimeout(60_000));
                written = buffer.Length;
            }
            return DokanResult.Success;
        }
        catch (Exception exception)
        {
            open.FailedWrite = true;
            uploadFailed?.Invoke(local.LocalPath);
            return Status(exception);
        }
    }

    public NtStatus SetFileAttributes(string name, FileAttributes attributes, IDokanFileInfo info) => WritableMetadata(info);
    public NtStatus SetFileTime(string name, DateTime? created, DateTime? accessed, DateTime? written, IDokanFileInfo info) => WritableMetadata(info);
    private NtStatus WritableMetadata(IDokanFileInfo info) => info.Context is OpenFile open && IsWritable(open.Node)
        ? DokanResult.Success : ReadOnly;
    private bool CanRecycle(Node node) => canRecycle && IsWritable(node) && node.Path != "/";

    private NtStatus CheckRecycle(Node node, WritableFile? writable)
    {
        if (writable?.IsNew == true)
            return DokanResult.Success;
        if (!CanRecycle(node))
            return ReadOnly;
        if (writable is null && writers.ContainsKey(node.WindowsPath))
            return DokanResult.SharingViolation;
        if (node.Directory)
        {
            var listing = api.List(node.Source, node.Path);
            if (listing.Files is { Length: > 0 } || listing.Folders is { Length: > 0 })
                return NtStatus.DirectoryNotEmpty;
        }
        return DokanResult.Success;
    }

    public NtStatus DeleteFile(string name, IDokanFileInfo info)
    {
        try
        {
            var open = info.Context as OpenFile;
            return CheckRecycle(open?.Node ?? Resolve(name), open?.Writable);
        }
        catch (Exception exception) { return Status(exception); }
    }

    public NtStatus DeleteDirectory(string name, IDokanFileInfo info) => DeleteFile(name, info);
    public NtStatus MoveFile(string name, string target, bool replace, IDokanFileInfo info)
    {
        if (info.Context is not OpenFile open || !IsWritable(open.Node))
            return ReadOnly;
        try
        {
            lock (open)
            {
                var node = open.Node;
                int targetSeparator = target.LastIndexOf('\\');
                if (targetSeparator <= 0 || node.Path == "/" || open.FailedWrite)
                    return DokanResult.AccessDenied;
                var parent = Resolve(target[..targetSeparator]);
                string leaf = target[(targetSeparator + 1)..];
                if (!parent.Directory || !ValidName(leaf) || !IsWritable(parent) ||
                    NameComparer.Equals(leaf, "desktop.ini") || leaf.StartsWith(".filepoint-", StringComparison.OrdinalIgnoreCase))
                    return DokanResult.AccessDenied;
                if (node.Source != parent.Source && !CanRecycle(node))
                    return DokanResult.AccessDenied;
                string targetWindowsPath = ChildPath(parent, leaf);
                bool sameName = NameComparer.Equals(node.WindowsPath, targetWindowsPath);
                var destination = sameName ? null : Children(parent).FirstOrDefault(child => NameComparer.Equals(child.Name, leaf));
                if (destination is not null && (!replace || destination.Directory || !IsWritable(destination)))
                    return DokanResult.FileExists;
                string targetPath = destination?.Path ?? parent.Path.TrimEnd('/') + "/" + leaf;
                if (node.Source == parent.Source && targetPath == node.Path)
                    return DokanResult.Success;
                bool reserveSource = !open.WriterReserved;
                if (reserveSource && !writers.TryAdd(node.WindowsPath, 0))
                    return DokanResult.SharingViolation;
                if (!sameName && !writers.TryAdd(targetWindowsPath, 0))
                {
                    if (reserveSource)
                        writers.TryRemove(node.WindowsPath, out _);
                    return DokanResult.SharingViolation;
                }
                try
                {
                    if (open.Writable is { } local)
                        Save(open, local, info);
                    using var heartbeat = new System.Threading.Timer(_ => info.TryResetTimeout(60_000), null, 0, 10_000);
                    if (node.Source == parent.Source)
                    {
                        var moved = api.Rename(node.Source, node.Path, targetPath, replace: destination is not null);
                        open.Writable?.Renamed(parent.Source, targetPath, moved.Revision);
                    }
                    else
                    {
                        api.Move(node.Source, node.Path, parent.Source, targetPath, replace: destination is not null);
                        if (open.Writable is { } writable)
                            writable.Moved(parent.Source, targetPath);
                    }
                    open.Node = node with { Name = destination?.Name ?? leaf, Source = parent.Source,
                        Path = targetPath, WindowsPath = targetWindowsPath, IconScope = parent.IconScope };
                    open.Block = null;
                    directories.TryRemove(node.WindowsPath[..node.WindowsPath.LastIndexOf('\\')], out _);
                    directories.TryRemove(parent.WindowsPath, out _);
                    if (node.Directory)
                        directories.Clear();
                    if (!sameName && !reserveSource)
                        writers.TryRemove(node.WindowsPath, out _);
                    return DokanResult.Success;
                }
                finally
                {
                    if (reserveSource)
                        writers.TryRemove(node.WindowsPath, out _);
                    if (!sameName && (reserveSource || open.Node == node))
                        writers.TryRemove(targetWindowsPath, out _);
                }
            }
        }
        catch (Exception exception) { return Status(exception); }
    }
    public NtStatus SetEndOfFile(string name, long length, IDokanFileInfo info) => Resize(length, info, false);
    public NtStatus SetAllocationSize(string name, long length, IDokanFileInfo info) => Resize(length, info, true);
    private NtStatus Resize(long length, IDokanFileInfo info, bool allocation)
    {
        if (info.Context is not OpenFile { Writable: { } local } open)
            return ReadOnly;
        try
        {
            lock (open)
            {
                if (!allocation || length < local.Length)
                {
                    if (!ReserveWriter(open))
                        return DokanResult.SharingViolation;
                    using var heartbeat = new System.Threading.Timer(_ => info.TryResetTimeout(60_000), null, 0, 10_000);
                    local.Resize(length);
                }
            }
            return DokanResult.Success;
        }
        catch (Exception exception)
        {
            open.FailedWrite = true;
            uploadFailed?.Invoke(local.LocalPath);
            return Status(exception);
        }
    }
    public NtStatus SetFileSecurity(string name, FileSystemSecurity security, AccessControlSections sections, IDokanFileInfo info) => ReadOnly;
    public NtStatus LockFile(string name, long offset, long length, IDokanFileInfo info) => DokanResult.NotImplemented;
    public NtStatus UnlockFile(string name, long offset, long length, IDokanFileInfo info) => DokanResult.NotImplemented;
    public NtStatus FlushFileBuffers(string name, IDokanFileInfo info)
    {
        if (info.Context is not OpenFile { Writable: { } local } open)
            return DokanResult.Success;
        try
        {
            lock (open)
            {
                if (open.FailedWrite)
                    return DokanResult.Error;
                Save(open, local, info);
            }
            return DokanResult.Success;
        }
        catch (Exception exception)
        {
            uploadFailed?.Invoke(local.LocalPath);
            return Status(exception);
        }
    }

    private void Save(OpenFile open, WritableFile local, IDokanFileInfo info)
    {
        using var heartbeat = new System.Threading.Timer(_ => info.TryResetTimeout(60_000), null, 0, 10_000);
        local.Save(() => info.TryResetTimeout(60_000));
        string path = open.Node.WindowsPath;
        directories.TryRemove(path[..path.LastIndexOf('\\')], out _);
    }
    public NtStatus Mounted(string mountPoint, IDokanFileInfo info) => DokanResult.Success;
    public NtStatus Unmounted(IDokanFileInfo info) => DokanResult.Success;
    public NtStatus FindStreams(string name, out IList<FileInformation> streams, IDokanFileInfo info)
    {
        streams = [];
        return DokanResult.NotImplemented;
    }

    private Node Resolve(string path)
    {
        var folder = root;
        string leaf = Path.GetFileName(path);
        bool artwork = NameComparer.Equals(leaf, "desktop.ini") ||
            leaf.StartsWith(".filepoint-icon-", StringComparison.OrdinalIgnoreCase);
        foreach (string part in path.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!folder.Directory)
                throw new DirectoryNotFoundException();
            // Shell reads desktop.ini and its ICO for every visible child. These
            // belong to the folder itself, and must not enumerate its contents.
            var found = FolderIconFile(folder, part) ??
                Children(folder, artwork).FirstOrDefault(child => NameComparer.Equals(child.Name, part));
            if (found is null)
                throw new FileNotFoundException();
            folder = found;
        }
        return folder;
    }

    private Node WithFileLength(Node item)
    {
        if (item.Directory || item.Data is not null)
            return item;
        if (Connection == DriveConnection.Offline && item.ExactLength?.IsValueCreated != true)
            throw new HttpRequestException("This file needs a connection to FilePoint.");
        try { return item with { Length = item.ExactLength?.Value ?? api.GetFileLength(item.Source, item.Path) }; }
        catch
        {
            // Lazy also caches exceptions; a transient outage must be retryable.
            item.ExactLength = null;
            throw;
        }
    }

    private Node[] Children(Node folder, bool artwork = false)
    {
        if (Connection == DriveConnection.SignInRequired)
            throw new UnauthorizedAccessException();
        if (Connection == DriveConnection.Offline)
        {
            if (directories.TryGetValue(folder.WindowsPath, out var cached))
                return cached.Children.Value;
            throw new HttpRequestException("This folder needs a connection to FilePoint.");
        }
        var now = DateTimeOffset.UtcNow;
        if (directories.Count > 768)
            foreach (var entry in directories.Where(pair => pair.Key != @"\").OrderBy(pair => pair.Value.Expires).Take(64))
                directories.TryRemove(entry);
        var result = directories.AddOrUpdate(folder.WindowsPath,
            _ => CreateCache(folder, now, null),
            (_, entry) => artwork || entry.Expires > now ||
                !entry.Children.IsValueCreated ? entry : CreateCache(folder, now, entry.Children.Value));
        try
        {
            return result.Children.Value;
        }
        catch
        {
            directories.TryRemove(new KeyValuePair<string, CachedDirectory>(folder.WindowsPath, result));
            throw;
        }
    }

    private CachedDirectory CreateCache(Node folder, DateTimeOffset now, Node[]? previous) =>
        new(now.AddSeconds(folder.IsDeviceGroup ? 3 : 15), new Lazy<Node[]>(() =>
        {
            try { return List(folder); }
            catch (Exception error) when (previous is not null && FilePointApi.IsConnectionFailure(error))
            {
                SetConnection(DriveConnection.Offline);
                return previous;
            }
        }));

    private Node[] List(Node folder)
    {
        if (folder.Source == "__recycle__")
            return [];
        if (folder.IsDriveGroup)
            return ListSources(drivesOnly: true);
        if (folder.Source.Length == 0)
            return ListSources();
        if (folder.IsDeviceGroup)
            return ListDevices(folder);

        var manifestRequest = Task.Run(() => ReadManifest(folder.Source, folder.IconScope + folder.Path, folder.WindowsPath));
        Listing listing;
        IconManifest? manifest;
        try { listing = api.List(folder.Source, folder.Path); }
        finally { manifest = manifestRequest.GetAwaiter().GetResult(); }
        var hidden = new HashSet<string>(manifest?.Hidden ?? [], StringComparer.Ordinal);
        var entries = new Dictionary<string, Node>(NameComparer);
        // Explorer must see the same desktop.ini before and after enumerating
        // this folder. Keep real server files reachable under distinct names.
        string? iconName = folder.Icon is { } icon ? FolderIcons.FileName(icon) : null;
        var conflicts = new List<(RemoteItem Item, bool Directory)>();
        foreach (var item in listing.Folders ?? [])
            AddRemote(item, true);
        foreach (var item in listing.Files ?? [])
            AddRemote(item, false);
        foreach (var (item, directory) in conflicts)
        {
            string stem = Path.GetFileNameWithoutExtension(item.Name), extension = Path.GetExtension(item.Name);
            string alias = $"{stem} (server){extension}";
            for (int index = 2; entries.ContainsKey(alias); index++)
                alias = $"{stem} (server {index}){extension}";
            AddRemote(item, directory, alias);
        }

        return entries.Values.OrderBy(node => node.Name, NameComparer).ToArray();

        void AddRemote(RemoteItem item, bool directory, string? alias = null)
        {
            if (!ValidName(item.Name) || (!directory && IsOfficeLockFile(item.Name)) ||
                item.Name is ".plexpoint-recycle-bin" or ".plexpoint-history")
                return;
            if (alias is null && (NameComparer.Equals(item.Name, "desktop.ini") || NameComparer.Equals(item.Name, iconName)))
            {
                conflicts.Add((item, directory));
                return;
            }
            string name = alias ?? item.Name;
            var entry = new Node(name, folder.Source, folder.Path.TrimEnd('/') + "/" + item.Name,
                ChildPath(folder, name), directory, Math.Max(item.Size, 0), item.Modified,
                alias is not null || item.Hidden || hidden.Contains(item.Name),
                directory ? FindIcon(manifest, item.Name) ?? new IconChoice("folder", null) : null,
                IconScope: folder.IconScope);
            if (!directory)
            {
                string source = entry.Source, path = entry.Path;
                entry.ExactLength = new Lazy<long>(() => api.GetFileLength(source, path));
            }
            entries.TryAdd(name, entry);
        }
    }

    private static bool IsOfficeLockFile(string name) =>
        name.StartsWith("~$", StringComparison.Ordinal) && name.Length > 2;

    private Node? FolderIconFile(Node folder, string requestedName)
    {
        if (!NameComparer.Equals(requestedName, "desktop.ini") &&
            !requestedName.StartsWith(".filepoint-icon-", StringComparison.OrdinalIgnoreCase))
            return null;
        if (folder.Icon is { } choice)
        {
            var name = FolderIcons.FileName(choice);
            bool ini = NameComparer.Equals(requestedName, "desktop.ini");
            if (!ini && !NameComparer.Equals(requestedName, name))
                return null;
            try
            {
                bool offline = Connection == DriveConnection.Offline;
                if (ini)
                    return Synthetic("desktop.ini", FolderIcons.DesktopIni(choice, icons.LocalResource(choice, api, offline)));
                var image = icons.Load(choice, api, offline);
                return Synthetic(name, image);
            }
            catch (Exception error) when (IsIconLookupFailure(error) || error is NotSupportedException
                or FileFormatException or InvalidDataException or ArgumentException)
            {
                if (ini)
                    return Synthetic("desktop.ini", FolderIcons.DesktopIni(choice));
                // Never leave Explorer caching a missing image for this folder.
                return Synthetic(name, icons.Load(new IconChoice("folder", null), api));
            }
        }
        return null;

        Node Synthetic(string name, byte[] bytes) => new(name, folder.Source, "", ChildPath(folder, name),
            false, bytes.Length, DateTimeOffset.UnixEpoch, true, null, bytes);
    }

    private Node[] ListSources(bool drivesOnly = false)
    {
        var scopes = api.GetAccount().Scopes ?? [];
        var homeSource = scopes.FirstOrDefault(scope => scope.Name == "Home");
        string homeScope = homeSource?.Scope?.Trim('/') ?? "";
        var home = homeSource is not null && homeScope.Length == 0
            ? ReadManifest("Home", "") : null;
        var sources = scopes.Where(scope => scope.Name != "Home" && ValidName(scope.Name))
            .DistinctBy(scope => scope.Name, NameComparer)
            .AsParallel().WithDegreeOfParallelism(4)
            .Select(scope =>
            {
                string iconScope = scope.Scope?.Trim('/') ?? "";
                var choice = iconScope.Length == 0 && home?.Icons is not null
                    ? FindIcon(home, scope.Name) : ReadSourceRootIcon(scope.Name, iconScope);
                choice ??= new IconChoice(home?.Storage?.GetValueOrDefault(scope.Name)?.Category == "drive" ? "hard_drive" : "folder", null);
                bool drive = home?.Storage?.GetValueOrDefault(scope.Name)?.Category == "drive" ||
                    scope.Name is "Backup" or DrivesFolder ||
                    (home?.Storage?.ContainsKey(scope.Name) != true && choice.Material == "hard_drive");
                return new Node(scope.Name, scope.Name, "/", (drive ? @"\Drives\" : @"\") + scope.Name,
                    true, 0, DateTimeOffset.UnixEpoch, false, choice, IconScope: iconScope);
            })
            .ToList();

        var drives = sources.Where(source => source.WindowsPath.StartsWith(@"\Drives\", StringComparison.Ordinal)).ToArray();
        if (drivesOnly)
            return drives.OrderBy(node => node.Name, NameComparer).ToArray();
        sources.RemoveAll(source => drives.Contains(source));
        if (drives.Length > 0)
            sources.Add(new Node(DrivesFolder, "", "/", @"\Drives", true, 0, DateTimeOffset.UnixEpoch,
                false, new IconChoice("storage", null), IsDriveGroup: true));

        if ((home?.Storage?.ContainsKey(DevicesFolder) == true || homeScope == DevicesFolder ||
             homeScope.StartsWith(DevicesFolder + "/", StringComparison.Ordinal)) &&
            !sources.Any(source => NameComparer.Equals(source.Name, DevicesFolder)))
        {
            sources.Add(new Node(DevicesFolder, "Home", "/", ChildPath(root, DevicesFolder), true, 0,
                DateTimeOffset.UnixEpoch, false, FindIcon(home, DevicesFolder) ?? new IconChoice(null, "/__foldericons/device-icon?kind=device"),
                IconScope: homeScope, IsDeviceGroup: true));
        }

        if (hasRecycleBin && !sources.Any(source => NameComparer.Equals(source.Name, RecycleBinFolder)))
        {
            sources.Add(new Node(RecycleBinFolder, "__recycle__", "/", ChildPath(root, RecycleBinFolder), true, 0,
                DateTimeOffset.UnixEpoch, false, new IconChoice("delete", null)));
        }

        return sources.OrderBy(node => node.Name, NameComparer).ToArray();
    }

    internal void WarmRootIcons()
    {
        // Windows may reuse its first tab's image list without opening the
        // virtual ICO. Prepare the small set of top-level resources once.
        try
        {
            foreach (var node in Children(root).Take(16))
            {
                if (Connection != DriveConnection.Connected) break;
                if (node.Icon is not { Url: not null } choice) continue;
                try { icons.Load(choice, api); }
                catch (Exception error) when (IsIconLookupFailure(error) || error is NotSupportedException
                    or FileFormatException or InvalidDataException or ArgumentException) { }
            }
        }
        catch (Exception error) when (IsIconLookupFailure(error) || error is ObjectDisposedException
            or InvalidDataException or UnauthorizedAccessException) { }
    }

    internal void RefreshListings()
    {
        manifests.Clear();
        directories.Clear();
    }

    private Node[] ListDevices(Node folder)
    {
        ConnectedDevice[] devices;
        try { devices = api.GetConnectedDevices(); }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            devices = [];
        }

        var entries = new Dictionary<string, Node>(NameComparer);
        foreach (var device in devices.Take(64))
        {
            if (device is not { Source: "Home", Status: "ready", Name: { } name, Path: { } path } ||
                !ValidName(name) || path != DevicesFolder + "/" + name)
                continue;

            string scope = folder.IconScope;
            if (scope.Length != 0 && path != scope && !path.StartsWith(scope + "/", StringComparison.Ordinal))
                continue;
            string relative = "/" + path[scope.Length..].TrimStart('/');
            var icon = device.IconUrl is { } url && url.StartsWith("/__foldericons/device-icon?", StringComparison.Ordinal)
                ? new IconChoice(null, url) : new IconChoice("usb", null);
            entries.TryAdd(name, new Node(name, "Home", relative, ChildPath(folder, name), true, 0,
                DateTimeOffset.UnixEpoch, false, icon, IconScope: scope));
        }
        return entries.Values.OrderBy(node => node.Name, NameComparer).ToArray();
    }

    private IconChoice? ReadSourceRootIcon(string source, string path)
    {
        try { return api.GetSourceRootIcon(source, path); }
        catch (Exception error) when (IsIconLookupFailure(error)) { return null; }
    }

    private IconManifest? ReadManifest(string source, string path, string windowsPath = @"\")
    {
        string key = source + "\n" + path;
        if (manifests.Count > 768)
            manifests.Clear();
        var cached = manifests.GetOrAdd(key, _ => new CachedManifest(() => FetchManifest(source, path)));
        // First visit obtains hidden-file metadata too. Subsequent visits use
        // the last metadata while one low-priority worker checks for changes.
        var value = cached.Value.Value;
        lock (cached)
        {
            if (!cached.Refreshing && cached.Expires <= DateTimeOffset.UtcNow)
            {
                cached.Refreshing = true;
                _ = Task.Run(async () =>
                {
                    await metadataRefresh.WaitAsync();
                    try
                    {
                        // An explicit refresh or reconnect may have superseded us.
                        if (!manifests.TryGetValue(key, out var current) || !ReferenceEquals(current, cached))
                            return;
                        var fresh = FetchManifest(source, path);
                        if (fresh is null)
                            return;
                        var replacement = new CachedManifest(() => fresh);
                        if (manifests.TryUpdate(key, replacement, cached) &&
                            Connection == DriveConnection.Connected && !SameFolderMetadata(value, fresh))
                        {
                            directories.TryRemove(windowsPath, out _);
                            if (windowsPath == @"\")
                            {
                                directories.TryRemove(@"\Drives", out _);
                                MetadataChanged?.Invoke(@"\Drives");
                            }
                            MetadataChanged?.Invoke(windowsPath);
                        }
                    }
                    catch (Exception) { /* Keep the last usable metadata through outages/disconnects. */ }
                    finally
                    {
                        lock (cached)
                        {
                            cached.Expires = DateTimeOffset.UtcNow.AddSeconds(15);
                            cached.Refreshing = false;
                        }
                        metadataRefresh.Release();
                    }
                });
            }
        }
        return value;
    }

    // Free-space changes in the Home manifest do not change Explorer icons.
    private static bool SameFolderMetadata(IconManifest? previous, IconManifest current) =>
        previous is not null && (previous.Hidden ?? []).SequenceEqual(current.Hidden ?? []) &&
        previous.Icons?.Count == current.Icons?.Count &&
        (previous.Icons is null || previous.Icons.All(pair =>
            current.Icons!.TryGetValue(pair.Key, out var choice) && choice == pair.Value)) &&
        previous.Storage?.Count == current.Storage?.Count &&
        (previous.Storage is null || previous.Storage.All(pair =>
            current.Storage!.TryGetValue(pair.Key, out var volume) && volume?.Category == pair.Value?.Category));

    private IconManifest? FetchManifest(string source, string path)
    {
        try
        {
            return api.GetIcons(source, path);
        }
        catch (Exception error) when (IsIconLookupFailure(error))
        {
            return null;
        }
    }

    private static bool IsIconLookupFailure(Exception error) =>
        error is HttpRequestException or System.Text.Json.JsonException or IOException or OperationCanceledException;

    private static IconChoice? FindIcon(IconManifest? manifest, string name) =>
        manifest?.Icons is { } choices && choices.TryGetValue(name, out var choice) ? choice : null;

    private static string ChildPath(Node folder, string name) => folder.WindowsPath.TrimEnd('\\') + "\\" + name;

    private static bool ValidName(string name)
    {
        if (name.Length is 0 or > 255 || name[^1] is '.' or ' ' || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;
        string stem = name.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$")
            && !(stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT"))
                && "123456789¹²³".Contains(stem[3]));
    }

    private FileInformation Info(Node item)
    {
        DateTime time = item.Modified.Year < 1601 ? DateTime.UnixEpoch : item.Modified.UtcDateTime;
        return new FileInformation
        {
            FileName = item.Name,
            Attributes = !item.Directory && IsWritable(item)
                ? item.Hidden ? FileAttributes.Hidden : FileAttributes.Normal
                : item.Attributes,
            Length = item.Directory ? 0 : item.Length,
            CreationTime = time,
            LastWriteTime = time,
            LastAccessTime = time
        };
    }
}
