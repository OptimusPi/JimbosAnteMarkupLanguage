using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Motely.Party;

namespace Motely.Tests;

public class PartyTests
{
    [Fact]
    public void Protocol_SanitizesRoomAndBuildsPartyUri()
    {
        Assert.Equal("my-room-1", PartyProtocol.SanitizeRoom("  My Room_1!! "));
        Assert.Equal("main", PartyProtocol.SanitizeRoom("   "));
        Assert.Equal("EFPEEOX5", PartyProtocol.SanitizeSeed("efpeeox5!!"));

        var ws = PartyProtocol.BuildPartyWebSocketUri("http://127.0.0.1:8787", "search-party", "Test Room", "alice");
        Assert.Equal("ws://127.0.0.1:8787/parties/search-party/test-room?name=alice", ws.ToString());

        var wss = PartyProtocol.BuildPartyWebSocketUri("https://seedfinder.app", "search-party", "main", "nat");
        Assert.Equal("wss://seedfinder.app/parties/search-party/main?name=nat", wss.ToString());
    }

    [Fact]
    public async Task Server_PersistsRoomStateAndSweepsWithLocalMotelyWorker()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), $"motely-party-xunit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);
        int port = GetFreePort();
        using var serverCts = new CancellationTokenSource();

        var options = new PartyServerOptions
        {
            DataDir = dataDir,
            BatchesPerLease = 2,
            LeaseSeconds = 30,
            Quiet = true,
        };
        var serverTask = PartyServerHost.RunAsync("127.0.0.1", port, options, serverCts.Token);

        try
        {
            using var http = new HttpClient();
            await WaitForHealthAsync(http, port);

            var jamlPath = Path.Combine(dataDir, "smoke.yaml");
            await File.WriteAllTextAsync(
                jamlPath,
                """
                name: Party Smoke
                deck: Red
                stake: White
                must:
                  - joker: Blueprint
                    antes: [1]
                should:
                  - joker: Brainstorm
                    antes: [1, 2]
                    score: 10
                """
            );

            var worker = new PartySocketWorker(new PartyWorkerOptions
            {
                Server = $"http://127.0.0.1:{port}",
                Room = "xunit-room",
                Name = "xunit-worker",
                Threads = 2,
                JamlPath = jamlPath,
                BatchCharCount = 2,
                Cutoff = "off",
                MaxLeases = 1,
                NoReconnect = true,
                Quiet = true,
            });

            int exit = await worker.RunAsync(CancellationToken.None);
            Assert.Equal(0, exit);

            var stateJson = await http.GetStringAsync($"http://127.0.0.1:{port}/api/room?room=xunit-room");
            var state = JsonSerializer.Deserialize<PartyState>(stateJson, PartyProtocol.Json);
            Assert.NotNull(state);
            Assert.Equal("xunit-room", state.Room);
            Assert.Equal("2", state.NextBatch);
            Assert.True(state.TotalSearched >= 2450);
            Assert.NotEmpty(state.Finds);

            var csv = await http.GetStringAsync($"http://127.0.0.1:{port}/api/room?room=xunit-room&format=csv");
            Assert.StartsWith("seed,score,found_by", csv);
            Assert.Contains(",xunit-worker", csv);

            // Verify room reload from disk preserves finds and cursor.
            var reloaded = new PartyRoomStore(options);
            var summary = reloaded.ListSummaries().Single(s => s.Room == "xunit-room");
            Assert.Equal("2", summary.NextBatch);
            Assert.Equal(state.Finds.Count, summary.Finds);

            // Verify invalid JAML filter is rejected cleanly with error message.
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(PartyProtocol.BuildPartyWebSocketUri($"http://127.0.0.1:{port}", "search-party", "xunit-room", "bad"), CancellationToken.None);
            var badFilter = Encoding.UTF8.GetBytes("""{"type":"filter","jaml":"not_a_key: [1, 2"}""");
            await ws.SendAsync(badFilter, WebSocketMessageType.Text, true, CancellationToken.None);
            var buf = new byte[4096];
            var res = await ws.ReceiveAsync(buf, CancellationToken.None);
            var reply = JsonSerializer.Deserialize<ServerEnvelope>(Encoding.UTF8.GetString(buf, 0, res.Count), PartyProtocol.Json);
            Assert.NotNull(reply);
            Assert.Equal("error", reply.Type);
            Assert.Contains("Invalid JAML", reply.Message);
        }
        finally
        {
            serverCts.Cancel();
            try
            {
                await serverTask;
            }
            catch
            {
            }
            if (Directory.Exists(dataDir))
                Directory.Delete(dataDir, recursive: true);
        }
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task WaitForHealthAsync(HttpClient http, int port)
    {
        for (int i = 0; i < 40; i++)
        {
            try
            {
                using var resp = await http.GetAsync($"http://127.0.0.1:{port}/api/health");
                if (resp.IsSuccessStatusCode)
                    return;
            }
            catch
            {
            }
            await Task.Delay(100);
        }
        throw new TimeoutException($"Motely.Party test server did not become healthy on port {port}.");
    }
}
