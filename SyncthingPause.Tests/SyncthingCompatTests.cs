using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SyncthingPause.Tests;

/// <summary>v3.3.1 — behavior that depends on how specific Syncthing versions answer.</summary>
[TestClass]
public class SyncthingCompatTests
{
    private string _tempDir = null!;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SyncthingPauseCompat_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, true);
    }

    private SyncthingApi Api(string url) => new(new AppConfig(_tempDir) { WebUI = url, ApiKey = "testkey" });

    // --- Completion ---

    [TestMethod]
    [DataRow("""{"completion":0,"globalBytes":0,"needBytes":0,"needDeletes":0}""", false, "every folder paused")]
    [DataRow("""{"completion":100,"globalBytes":500,"needBytes":0,"needDeletes":0}""", false, "up to date")]
    [DataRow("""{"completion":42.3,"globalBytes":500,"needBytes":288,"needDeletes":0}""", true, "partly synced")]
    [DataRow("""{"completion":0,"globalBytes":500,"needBytes":500,"needDeletes":0}""", true, "nothing synced yet")]
    [DataRow("""{"completion":95,"globalBytes":0,"needBytes":0,"needDeletes":3}""", true, "only deletes left")]
    [DataRow("""{"completion":0}""", true, "no counters: trust the percentage")]
    [DataRow("""{}""", false, "no percentage")]
    public void IsSyncing_ReadsCompletionAnswer(string json, bool expected, string why)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.AreEqual(expected, TrayApplicationContext.IsSyncing(doc.RootElement), why);
    }

    // --- Timeouts ---

    [TestMethod]
    public async Task Timeouts_LongOverrideHonored_AndDefaultStillFiveSeconds()
    {
        // Both waits overlap so the test costs ~6s, not ~11s.
        using var server = new HttpStub(async ctx =>
        {
            await Task.Delay(ctx.Request.Url!.AbsolutePath == "/slow" ? 6000 : 20_000);
            return "ok";
        });
        using var api = Api(server.Url);

        var slow = Task.Run(() => api.Post("/slow", timeoutMs: 15_000));
        var stalled = Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            var (status, _) = api.Get("/stalled");
            return (status, sw.ElapsedMilliseconds);
        });

        Assert.AreEqual(200, (await slow).StatusCode, "a 15s limit must not be cut to 5s");
        var (stalledStatus, ms) = await stalled;
        Assert.AreEqual(-1, stalledStatus);
        Assert.IsTrue(ms is > 4000 and < 9000, $"default limit fired after {ms}ms, expected ~5000ms");
    }

    // --- TLS ---

    [TestMethod]
    public void TlsHandshakeRejected_IsReportedAsTls_AndRefusedConnectionIsNot()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var api = Api($"https://127.0.0.1:{port}");
        try
        {
            _ = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                _ = await stream.ReadAsync(new byte[4096]);
                // Fatal alert 70 (protocol_version): what a TLS 1.3-only server sends an older client.
                await stream.WriteAsync(new byte[] { 0x15, 0x03, 0x03, 0x00, 0x02, 0x02, 0x46 });
            });

            Assert.AreEqual(-1, api.Get("/rest/system/status").StatusCode);
            Assert.IsTrue(api.LastFailureWasTls);
        }
        finally
        {
            listener.Stop();
        }

        Assert.AreEqual(-1, api.Get("/rest/system/status").StatusCode);
        Assert.IsFalse(api.LastFailureWasTls, "a refused connection is not a TLS failure");
    }

    [TestMethod]
    public void DescribeFailure_NamesHttpsOnlyForTlsFailures()
    {
        Assert.AreEqual("HTTP 403", SyncthingApi.DescribeFailure(403, tlsFailure: false, osHasTls13: false));
        Assert.AreEqual("HTTP -1", SyncthingApi.DescribeFailure(-1, tlsFailure: false, osHasTls13: false));
        Assert.AreEqual("HTTPS connection failed", SyncthingApi.DescribeFailure(-1, tlsFailure: true, osHasTls13: true));
        StringAssert.Contains(SyncthingApi.DescribeFailure(-1, tlsFailure: true, osHasTls13: false), "Windows 11");
    }

    // --- Folder pause ---

    [TestMethod]
    public void ApplyConfigPause_OneFolder_FlipsOnlyThatFolder_AndKeepsEverythingElse()
    {
        const string before = """
            {"version":52,"folders":[
              {"id":"a","paused":false,"rescanIntervalS":7200,"fsWatcherEnabled":false,"futureSetting":{"x":1}},
              {"id":"b","paused":false,"rescanIntervalS":60}],
             "devices":[{"deviceID":"D1","paused":false}],"options":{"relaysEnabled":false}}
            """;
        string? put = null;
        var methods = new List<string>();
        using var server = new HttpStub(async ctx =>
        {
            methods.Add($"{ctx.Request.HttpMethod} {ctx.Request.Url!.AbsolutePath}");
            if (ctx.Request.HttpMethod != "PUT") return before;
            using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            put = await reader.ReadToEndAsync();
            return "";
        });
        using var api = Api(server.Url);

        var (folders, devices, ok) = TrayApplicationContext.ApplyConfigPause(api, true, ["a"], []);

        Assert.IsTrue(ok);
        CollectionAssert.AreEqual(new[] { "a" }, folders);
        Assert.AreEqual(0, devices.Count);
        CollectionAssert.AreEqual(new[] { "GET /rest/config", "PUT /rest/config" }, methods);

        var expected = JsonNode.Parse(before)!;
        expected["folders"]![0]!["paused"] = true;
        Assert.IsTrue(JsonNode.DeepEquals(expected, JsonNode.Parse(put!)), put);
    }

    /// <summary>Loopback HTTP server that handles requests concurrently.</summary>
    private sealed class HttpStub : IDisposable
    {
        private readonly HttpListener _listener = new();
        public string Url { get; }

        public HttpStub(Func<HttpListenerContext, Task<string>> respond)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            Url = $"http://localhost:{port}";
            _listener.Prefixes.Add(Url + "/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch { return; /* disposed */ }
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var bytes = Encoding.UTF8.GetBytes(await respond(ctx));
                            await ctx.Response.OutputStream.WriteAsync(bytes);
                            ctx.Response.Close();
                        }
                        catch { /* client gave up or server disposed */ }
                    });
                }
            });
        }

        public void Dispose() => _listener.Close();
    }
}
