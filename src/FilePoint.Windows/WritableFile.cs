using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace FilePoint.Windows;

internal sealed class WritableFile : IDisposable
{
    private const int ChunkSize = 4 * 1024 * 1024;
    internal static string RecoveryPath => Path.Combine(ExplorerIntegration.DataPath, "Unsaved Uploads");
    private readonly FilePointApi api;
    private string source;
    private string path;
    private NativeUpload? upload;
    private string? revision;
    private bool dirty;
    private long writtenPrefix;
    private long uploadedLength;
    private readonly List<(long Start, long End)> writtenRanges = [];
    private byte[]? chunk;
    private bool deferUpload;
    private bool needsOriginal;
    private readonly FileStream data;
    private readonly long originalLength;

    internal string LocalPath { get; }
    internal long Length => needsOriginal ? originalLength : data.Length;
    // Reading a move source should stream from the server. Hydrate the local
    // staging file only when an edit actually needs to preserve original bytes.
    internal bool HasLocalData => !needsOriginal;
    internal FileStream Data { get { EnsureOriginal(); return data; } }
    internal bool IsNew => revision is null;

    internal WritableFile(FilePointApi api, string source, string path, string name,
        bool exists, bool truncate, Action keepAlive)
    {
        this.api = api;
        this.source = source;
        this.path = path;
        keepAlive();
        upload = api.BeginWrite(source, path, exists);
        revision = upload.Revision;
        string folder = Path.Combine(RecoveryPath, Guid.NewGuid().ToString("N"));
        LocalPath = Path.Combine(folder, name);
        try
        {
            Directory.CreateDirectory(folder);
            data = new FileStream(LocalPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
            if (exists && !truncate)
            {
                // Shell opens move sources with write access. Do not download their
                // contents until an application actually reads or changes the data.
                originalLength = upload.Length;
                needsOriginal = true;
            }
            dirty = !exists || truncate;
            if (exists && !truncate)
                TryCancel();
        }
        catch
        {
            data?.Dispose();
            TryCancel();
            RemoveLocalCopy();
            throw;
        }
    }

    private void EnsureOriginal()
    {
        if (!needsOriginal) return;
        long position = data.Position;
        long length = originalLength;
        for (long offset = 0; offset < length;)
        {
            byte[] bytes = api.Read(source, path, length, offset, (int)Math.Min(ChunkSize, length - offset));
            data.Position = offset;
            data.Write(bytes);
            offset += bytes.Length;
        }
        data.Position = position;
        needsOriginal = false;
    }

    internal void Write(byte[] data, long offset, Action keepAlive)
    {
        dirty = true;
        Data.Position = offset;
        Data.Write(data);
        if (offset < uploadedLength)
        {
            // The server accepts sequential chunks. Replay from disk if an app rewrites one.
            TryCancel();
            deferUpload = true;
            writtenRanges.Clear();
            writtenPrefix = 0;
        }
        if (!deferUpload)
            RegisterWrittenRange(offset, data.Length);
        if (deferUpload || writtenPrefix - uploadedLength < ChunkSize)
            return;
        try
        {
            UploadThrough(writtenPrefix - writtenPrefix % ChunkSize, keepAlive);
        }
        catch (Exception error) when (IsTransferError(error))
        {
            // Finish staging locally. Save retries against the original revision.
            TryCancel();
            deferUpload = true;
        }
    }

    private void RegisterWrittenRange(long offset, int length)
    {
        long start = offset;
        long end = checked(offset + (long)length);
        int index = 0;
        while (index < writtenRanges.Count && writtenRanges[index].End < start)
            index++;

        while (index < writtenRanges.Count && writtenRanges[index].Start <= end)
        {
            start = Math.Min(start, writtenRanges[index].Start);
            end = Math.Max(end, writtenRanges[index].End);
            writtenRanges.RemoveAt(index);
        }
        writtenRanges.Insert(index, (start, end));

        while (writtenRanges.Count > 0 && writtenRanges[0].Start <= writtenPrefix)
        {
            writtenPrefix = Math.Max(writtenPrefix, writtenRanges[0].End);
            writtenRanges.RemoveAt(0);
        }
    }

    internal void Resize(long length)
    {
        // Explorer repeats the final EOF after flushing. Marking that no-op dirty
        // would upload the complete file a second time during Cleanup.
        if (length == Length) return;
        if (length == 0) needsOriginal = false;
        else EnsureOriginal();
        dirty = true;
        Data.SetLength(length);
        writtenPrefix = Math.Min(writtenPrefix, length);
        if (length < uploadedLength)
        {
            TryCancel();
            deferUpload = true;
        }
    }

    internal void Save(Action keepAlive)
    {
        if (!dirty)
            return;
        Data.Flush(flushToDisk: true);
        try
        {
            if (upload is not null)
            {
                try { Commit(keepAlive); }
                catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound ||
                    (error.StatusCode == HttpStatusCode.Unauthorized && upload is { } pending && api.UploadSessionChanged(pending)))
                {
                    // The server can expire a staging session or its original
                    // token while a handle is open. Restage using the same revision.
                    TryCancel();
                    Commit(keepAlive);
                }
            }
            else
                Commit(keepAlive);
        }
        catch
        {
            TryCancel();
            throw;
        }
    }

    private void UploadThrough(long length, Action keepAlive)
    {
        upload ??= api.BeginWrite(source, path, revision is not null, revision);
        while (uploadedLength < length)
        {
            keepAlive();
            chunk ??= new byte[ChunkSize];
            int count = (int)Math.Min(chunk.Length, length - uploadedLength);
            Data.Position = uploadedLength;
            Data.ReadExactly(chunk.AsSpan(0, count));
            api.WriteChunk(upload, uploadedLength, chunk, count);
            uploadedLength += count;
        }
    }

    private void Commit(Action keepAlive)
    {
        UploadThrough(Data.Length, keepAlive);
        keepAlive();
        var committed = api.CommitWrite(upload!, Data.Length);
        upload = null;
        uploadedLength = 0;
        if (committed.Length != Data.Length || string.IsNullOrEmpty(committed.Revision))
            throw new IOException("FilePoint could not confirm the uploaded file.");
        revision = committed.Revision;
        deferUpload = false;
        dirty = false;
    }

    internal void Discard() => dirty = false;

    internal void Renamed(string newSource, string newPath, string newRevision)
    {
        TryCancel();
        source = newSource;
        path = newPath;
        revision = newRevision;
    }

    internal void Moved(string newSource, string newPath)
    {
        TryCancel();
        source = newSource;
        path = newPath;
        var current = api.BeginWrite(source, path, true);
        revision = current.Revision;
        api.CancelWrite(current);
    }

    public void Dispose()
    {
        data.Dispose();
        TryCancel();
        if (!dirty)
            RemoveLocalCopy();
    }

    private void TryCancel()
    {
        uploadedLength = 0;
        if (upload is not { } pending)
            return;
        upload = null;
        try { api.CancelWrite(pending); }
        catch (Exception error) when (IsTransferError(error))
        {
            // The server expires incomplete staging sessions.
        }
    }

    private static bool IsTransferError(Exception error) =>
        error is HttpRequestException or IOException or JsonException or OperationCanceledException;

    private void RemoveLocalCopy()
    {
        try
        {
            File.Delete(LocalPath);
            Directory.Delete(Path.GetDirectoryName(LocalPath)!);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
