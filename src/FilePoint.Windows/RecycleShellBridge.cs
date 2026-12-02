using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FilePoint.Windows;

// Explorer receives display data and actions only. Credentials stay in FilePoint.
internal sealed class RecycleShellBridge : IDisposable
{
    private readonly CancellationTokenSource stopping = new();
    private readonly Task listener;
    internal static string PipeName => "FilePoint.Recycle." + WindowsIdentity.GetCurrent().User!.Value;

    internal RecycleShellBridge(FilePointApi api, Account account, Action changed, string? pipeName = null)
    {
        pipeName ??= PipeName;
        listener = Task.Run(async () =>
        {
            while (!stopping.IsCancellationRequested)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 8,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(stopping.Token);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
                    deadline.CancelAfter(TimeSpan.FromMinutes(2));
                    using var registration = deadline.Token.Register(() => pipe.Dispose());
                    using var input = new BinaryReader(pipe, Encoding.Unicode, leaveOpen: true);
                    using var output = new BinaryWriter(pipe, Encoding.Unicode, leaveOpen: true);
                    try
                    {
                        if (input.ReadInt32() != 1) throw new InvalidDataException();
                        int operation = input.ReadInt32(), count = input.ReadInt32();
                        if (operation is < 1 or > 3 || count is < 0 or > 10000 || (operation == 1 && count != 0))
                            throw new InvalidDataException();
                        var ids = new string[count];
                        for (int i = 0; i < count; i++) ids[i] = ReadText(input);
                        if (operation != 1)
                        {
                            if (operation == 2 ? !account.CanRestore : !account.CanDelete)
                                throw new UnauthorizedAccessException();
                            var available = api.ListRecycledItems().Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
                            if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length || ids.Any(id => !available.Contains(id)))
                                throw new IOException("The Recycle Bin changed. Refresh and try again.");
                            try
                            {
                                foreach (string id in ids)
                                {
                                    deadline.Token.ThrowIfCancellationRequested();
                                    api.ChangeRecycledItem(id, restore: operation == 2);
                                }
                            }
                            finally { changed(); }
                        }
                        var items = api.ListRecycledItems().Where(item => !string.IsNullOrWhiteSpace(item.Id))
                            .OrderByDescending(item => item.DeletedAt).ToArray();
                        if (items.Length > 10000) throw new IOException("There are too many items to display. Manage this bin from FilePoint.");
                        using var buffer = new MemoryStream();
                        using (var frame = new BinaryWriter(buffer, Encoding.Unicode, leaveOpen: true))
                        {
                            frame.Write(1); frame.Write(0);
                            frame.Write(account.CanRestore ? 1 : 0); frame.Write(account.CanDelete ? 1 : 0);
                            frame.Write(items.Length);
                            foreach (var item in items)
                            {
                                WriteText(frame, item.Id); WriteText(frame, item.Name);
                                WriteText(frame, item.Source + item.Path.Replace('/', '\\'));
                                WriteText(frame, item.DeletedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
                                WriteText(frame, item.IsDir ? "File folder" : Path.GetExtension(item.Name).TrimStart('.').ToUpperInvariant() + " file");
                            }
                        }
                        buffer.Position = 0; buffer.CopyTo(pipe);
                    }
                    catch (Exception error) when (error is not OperationCanceledException && pipe.IsConnected)
                    {
                        output.Write(1); output.Write(1);
                        WriteText(output, error is UnauthorizedAccessException ? "Your account does not have permission for this action." :
                            error is IOException ? error.Message : "FilePoint could not complete the operation. Refresh to check the current state.");
                        output.Flush();
                    }
                }
                catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException) { }
            }
        });
    }

    internal static string ReadText(BinaryReader reader)
    {
        int length = reader.ReadInt32();
        if (length is < 0 or > 16384) throw new InvalidDataException();
        byte[] bytes = reader.ReadBytes(checked(length * 2));
        if (bytes.Length != length * 2) throw new EndOfStreamException();
        return Encoding.Unicode.GetString(bytes);
    }

    internal static void WriteText(BinaryWriter writer, string text)
    {
        if (text.Length > 16384) throw new InvalidDataException();
        writer.Write(text.Length); writer.Write(Encoding.Unicode.GetBytes(text));
    }

    public void Dispose()
    {
        stopping.Cancel();
        try { listener.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        stopping.Dispose();
    }
}
