using System;
using System.Buffers.Text;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FilePoint.Windows;

internal static class SessionTests
{
    internal static void Run()
    {
        var server = new Server();
        var address = new Uri("https://filepoint.example");
        using var api = new FilePointApi(address, server, server.Clock);
        api.RestoreAccount(new SavedConnection(address.AbsoluteUri, null, "Tester", "fixture-password"));
        Require(api.GetDiskSpace() == new DiskSpace(20_000_000_000, 7_000_000_000), "Initial capacity");
        using var upload = new WritableFile(api, "Storage", "/file.txt", "file.txt",
            exists: false, truncate: false, keepAlive: () => { });
        var cacheScope = api.IconCacheScope;

        server.Clock.Now += TimeSpan.FromHours(12) - TimeSpan.FromMinutes(5);
        Parallel.For(0, 4, _ =>
            Require(api.GetDiskSpace() == new DiskSpace(20_000_000_000, 7_000_000_000),
                "Mounted capacity survives session renewal"));
        Require(server.Renewals == 1 && server.Logins == 1 && api.IconCacheScope == cacheScope,
            "Concurrent requests share one session renewal and keep their artwork cache");
        server.Clock.Now += TimeSpan.FromMinutes(6);
        upload.Write([1], 0, () => { });
        upload.Save(() => { });
        Require(server.ExpiredCommits == 1 && server.UploadStarts == 2,
            "An upload with an expired staging token is restaged and committed once with the new session");

        server.Clock.Now += TimeSpan.FromHours(13);
        Require(api.GetDiskSpace() == new DiskSpace(20_000_000_000, 7_000_000_000) &&
            server.Logins == 2 && server.Renewals == 1, "Remembered password reconnects after session expiry");

        api.UseToken(server.CurrentToken);
        server.Clock.Now += TimeSpan.FromHours(12) - TimeSpan.FromMinutes(5);
        Require(api.GetDiskSpace() is not null && server.Renewals == 1 && server.Logins == 2,
            "Explicit API tokens never use password session renewal");
        Console.WriteLine("Passed password session renewal, recovery after expiry, and staging ownership.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddYears(56);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Server : HttpMessageHandler
    {
        internal TestClock Clock { get; } = new();
        internal int Logins;
        internal int Renewals;
        internal int ExpiredCommits;
        internal int UploadStarts;
        internal string CurrentToken = "";
        private DateTimeOffset expires;
        private string? uploadOwner;
        private DateTimeOffset uploadExpires;

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? token = request.Headers.Authorization?.Parameter;
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/auth/login":
                    Logins++;
                    return IssueToken();
                case "/__foldericons/native-files" when request.Method == HttpMethod.Put:
                    Require(token == uploadOwner, "Upload chunks use the staging owner's token");
                    return Text("{}");
                case "/__foldericons/native-files" when request.Method == HttpMethod.Patch:
                    Require(token == uploadOwner, "Upload commit uses the staging owner's token");
                    if (Clock.Now >= uploadExpires)
                    {
                        ExpiredCommits++;
                        return new(HttpStatusCode.Unauthorized);
                    }
                    return Text("""{"length":1,"revision":"new"}""");
                case "/__foldericons/native-files" when request.Method == HttpMethod.Delete:
                    Require(token == uploadOwner, "Upload cancellation uses the staging owner's token");
                    return Text("{}");
            }

            if (token != CurrentToken || Clock.Now >= expires)
                return new(HttpStatusCode.Unauthorized);

            switch (request.RequestUri.AbsolutePath)
            {
                case "/api/auth/renew":
                    Renewals++;
                    return IssueToken();
                case "/api/users":
                    return Text("""{"username":"Tester","scopes":[{"name":"Home","scope":"/"},{"name":"Storage","scope":"/"}]}""");
                case "/__foldericons/icons":
                    return Text("""{"storage":{"Storage":{"category":"drive","total":20000000000,"free":7000000000}}}""");
                case "/__foldericons/native-files":
                    UploadStarts++;
                    uploadOwner = token;
                    uploadExpires = expires;
                    return Text("""{"upload":"fixture-upload","length":0}""");
                default:
                    return new(HttpStatusCode.NotFound);
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Send(request, cancellationToken));

        private HttpResponseMessage IssueToken()
        {
            expires = Clock.Now.AddHours(12);
            var payload = Base64Url.EncodeToString(Encoding.UTF8.GetBytes($$"""{"exp":{{expires.ToUnixTimeSeconds()}}}"""));
            CurrentToken = $"fixture.{payload}.signature";
            return Text(CurrentToken);
        }

        private static HttpResponseMessage Text(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    }
}
