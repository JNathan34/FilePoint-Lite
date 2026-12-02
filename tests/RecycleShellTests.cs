using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FilePoint.Windows;

internal static class RecycleShellTests
{
    internal static void Run()
    {
        using var server = new Server();
        using var api = new FilePointApi(new Uri("https://filepoint.example"), server);
        api.UseToken("fixture.header.signature");
        var account = new Account("test", [], false, new AccountPermissions(true, true));
        string pipeName = "FilePoint.Recycle.Test." + Guid.NewGuid().ToString("N");
        int changes = 0;
        using var bridge = new RecycleShellBridge(api, account, () => changes++, pipeName);
        Require(Call(pipeName, 1).SequenceEqual(new[] { "one", "two" }), "List the server bin through the private bridge");
        Require(Call(pipeName, 2, "one").SequenceEqual(new[] { "two" }) && server.Restored.Contains("one"), "Restore the selected item");
        server.Items.Add("three", "Third.txt");
        Require(CallMany(pipeName, 2, ["two", "three"]).Length == 0 && server.Restored.Contains("two") && server.Restored.Contains("three"),
            "Restore multiple displayed items");
        server.Items.Add("two", "Second.txt");
        server.Items.Add("three", "Third.txt");
        server.Items.Add("new", "New arrival.txt");
        Require(CallMany(pipeName, 3, ["two", "three"]).SequenceEqual(new[] { "new" }) && !server.Deleted.Contains("new"),
            "Empty the displayed snapshot without deleting a new arrival");
        Call(pipeName, 3, "missing", expectError: true);
        Require(server.Items.ContainsKey("new") && changes == 3, "Reject stale IDs before changing any item");
        string readOnlyPipe = pipeName + ".readonly";
        using var readOnly = new RecycleShellBridge(api, account with { Permissions = new AccountPermissions(false, false) }, () => { }, readOnlyPipe);
        Call(readOnlyPipe, 3, "new", expectError: true);
        Require(server.Items.ContainsKey("new"), "Enforce account permissions on the bridge");
        Console.WriteLine("Passed native Recycle Bin listing, restore, empty snapshot, stale IDs and permission checks.");
    }

    private static string[] Call(string name, int operation, string? id = null, bool expectError = false)
        => CallMany(name, operation, id is null ? [] : [id], expectError);

    private static string[] CallMany(string name, int operation, string[] ids, bool expectError = false)
    {
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut);
        client.Connect(5000);
        using var writer = new BinaryWriter(client, Encoding.Unicode, leaveOpen: true);
        using var reader = new BinaryReader(client, Encoding.Unicode, leaveOpen: true);
        writer.Write(1); writer.Write(operation); writer.Write(ids.Length);
        foreach (string id in ids) RecycleShellBridge.WriteText(writer, id);
        writer.Flush();
        Require(reader.ReadInt32() == 1, "Bridge response version");
        int error = reader.ReadInt32();
        if (expectError) { Require(error == 1 && RecycleShellBridge.ReadText(reader).Length > 0, "Bridge reports an error"); return []; }
        Require(error == 0, "Bridge operation succeeds");
        reader.ReadInt32(); reader.ReadInt32(); int count = reader.ReadInt32();
        var resultIds = new List<string>();
        for (int i = 0; i < count; i++)
        {
            resultIds.Add(RecycleShellBridge.ReadText(reader));
            Require(RecycleShellBridge.ReadText(reader).Length > 0, "Deleted item name");
            Require(RecycleShellBridge.ReadText(reader).StartsWith("Documents\\", StringComparison.Ordinal), "Original location");
            RecycleShellBridge.ReadText(reader); RecycleShellBridge.ReadText(reader);
        }
        return resultIds.ToArray();
    }

    internal static void CheckNativeLibrary()
    {
        string name = "FilePoint.Shell." + typeof(FilePointApi).Assembly.GetName().Version!.ToString(3) + ".dll";
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", name);
        if (!File.Exists(path)) path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "FilePoint Windows", "Assets", name);
        IntPtr library = NativeLibrary.Load(path);
        try
        {
            var getFactory = Marshal.GetDelegateForFunctionPointer<GetFactory>(NativeLibrary.GetExport(library, "DllGetClassObject"));
            var clsid = new Guid("D4EB4E87-11D0-4C0A-B6F5-7B786253E902");
            var factoryId = new Guid("00000001-0000-0000-C000-000000000046");
            Require(getFactory(ref clsid, ref factoryId, out var factory) == 0, "Create the native Shell class factory");
            try
            {
                var create = Marshal.GetDelegateForFunctionPointer<CreateInstance>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(factory), 3 * IntPtr.Size));
                var folderId = new Guid("000214E6-0000-0000-C000-000000000046");
                Require(create(factory, IntPtr.Zero, ref folderId, out var folder) == 0, "Create the native Shell folder");
                try
                {
                    var viewId = new Guid("000214E3-0000-0000-C000-000000000046");
                    var createView = Marshal.GetDelegateForFunctionPointer<CreateView>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(folder), 8 * IntPtr.Size));
                    Require(createView(folder, IntPtr.Zero, ref viewId, out var view) == 0, "Create the native Explorer view");
                    Marshal.Release(view);
                }
                finally { Marshal.Release(folder); }
            }
            finally { Marshal.Release(factory); }
            var unload = Marshal.GetDelegateForFunctionPointer<CanUnload>(NativeLibrary.GetExport(library, "DllCanUnloadNow"));
            Require(unload() == 0, "Release all native COM objects before unloading");
        }
        finally { NativeLibrary.Free(library); }
        Console.WriteLine("Passed native Shell DLL loading, class factory, folder, view and COM lifetime checks.");
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetFactory(ref Guid clsid, ref Guid iid, out IntPtr factory);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateInstance(IntPtr self, IntPtr outer, ref Guid iid, out IntPtr folder);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateView(IntPtr self, IntPtr owner, ref Guid iid, out IntPtr view);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CanUnload();
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

    private sealed class Server : HttpMessageHandler
    {
        internal Dictionary<string, string> Items { get; } = new() { ["one"] = "First.txt", ["two"] = "Second.txt" };
        internal List<string> Restored { get; } = [];
        internal List<string> Deleted { get; } = [];
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method != HttpMethod.Get)
            {
                using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                foreach (var element in body.RootElement.GetProperty("ids").EnumerateArray())
                {
                    string id = element.GetString()!;
                    if (!Items.Remove(id)) return new(HttpStatusCode.NotFound);
                    (request.Method == HttpMethod.Post ? Restored : Deleted).Add(id);
                }
                return Json(new { changed = true });
            }
            var items = Items.Select(pair => new { id = pair.Key, name = pair.Value, source = "Documents", path = "/" + pair.Value,
                isDir = false, deletedAt = DateTimeOffset.UnixEpoch }).ToArray();
            return Json(new { count = items.Length, items });
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(Send(request, token));
        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value)) };
    }
}
