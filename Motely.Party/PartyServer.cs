using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Motely.Party;

public static class PartyServerHost
{
    public static async Task<int> RunAsync(
        string host,
        int port,
        PartyServerOptions options,
        CancellationToken cancellationToken
    )
    {
        var store = new PartyRoomStore(options);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        if (!options.Quiet)
            builder.Logging.AddConsole().SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls($"http://{host}:{port}");

        await using var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });

        app.MapGet("/", () => Results.Text(DashboardHtml, "text/html; charset=utf-8"));

        app.MapGet("/api/health", () => Results.Ok(new { ok = true, rooms = store.RoomCount }));

        app.MapGet("/api/rooms", () => Results.Json(new { rooms = store.ListSummaries() }, PartyProtocol.Json));

        app.MapGet("/api/room", (HttpContext ctx) =>
        {
            var roomName = PartyProtocol.SanitizeRoom(ctx.Request.Query["room"]);
            var format = ctx.Request.Query["format"].ToString();
            var room = store.GetOrCreate(roomName);
            if (string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase))
                return Results.Text(room.GetFindsCsv(), "text/csv; charset=utf-8");
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Json(room.GetStateSnapshot(), PartyProtocol.Json);
        });

        app.Map("/parties/{party}/{room}", async (HttpContext ctx, string party, string room) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsync("Expected WebSocket upgrade.");
                return;
            }

            var target = store.GetOrCreate(room);
            var playerName = ctx.Request.Query["name"].ToString();
            using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
            var conn = target.AddConnection(socket, playerName);

            try
            {
                await ReceiveLoopAsync(target, conn, ctx.RequestAborted);
            }
            finally
            {
                await target.RemoveConnectionAsync(conn);
            }
        });

        using var pruneTimer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        var pruneTask = Task.Run(async () =>
        {
            try
            {
                while (await pruneTimer.WaitForNextTickAsync(cancellationToken))
                    store.PruneExpiredLeases();
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);

        if (!options.Quiet)
        {
            Console.Error.WriteLine($"motely-party: listening on http://{host}:{port}");
            Console.Error.WriteLine($"motely-party: ws endpoint ws://{host}:{port}/parties/{PartyProtocol.DefaultParty}/<room>?name=<name>");
            Console.Error.WriteLine($"motely-party: data dir {options.DataDir} ({store.RoomCount} saved room(s))");
        }

        await app.StartAsync(cancellationToken);
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
            await pruneTask;
        }
        return 0;
    }

    private static async Task ReceiveLoopAsync(
        PartyRoom room,
        PartyClientConnection conn,
        CancellationToken cancellationToken
    )
    {
        var buffer = new byte[8192];
        using var ms = new MemoryStream();
        while (conn.Socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            ms.SetLength(0);
            WebSocketReceiveResult result;
            try
            {
                do
                {
                    result = await conn.Socket.ReceiveAsync(buffer, cancellationToken);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await conn.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
            {
                return;
            }

            if (result.MessageType != WebSocketMessageType.Text)
                continue;
            var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            await room.HandleMessageAsync(conn, text);
        }
    }

    private const string DashboardHtml = """
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8" />
          <meta name="viewport" content="width=device-width,initial-scale=1" />
          <title>Motely Search Party</title>
          <style>
            :root { color-scheme: dark; --bg: #0f1115; --card: #171a21; --line: #272c38; --fg: #e8ecf1; --muted: #8f98a8; --accent: #5eead4; --gold: #f5c542; }
            * { box-sizing: border-box; }
            body { margin: 0; font: 14px/1.45 system-ui, -apple-system, sans-serif; background: var(--bg); color: var(--fg); padding: 24px; }
            .wrap { max-width: 1080px; margin: 0 auto; display: grid; gap: 16px; }
            .card { background: var(--card); border: 1px solid var(--line); border-radius: 12px; padding: 16px; }
            .head { display: grid; grid-template-columns: 1fr auto; gap: 12px; align-items: center; }
            h1 { margin: 0; font-size: 20px; }
            .muted { color: var(--muted); font-size: 12px; }
            .rooms { display: grid; grid-template-columns: repeat(auto-fill, minmax(220px, 1fr)); gap: 10px; }
            .room-btn { text-align: left; background: #1d222c; border: 1px solid var(--line); border-radius: 10px; padding: 10px 12px; color: var(--fg); cursor: pointer; }
            .room-btn.active { border-color: var(--accent); }
            .stats { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 10px; }
            .stat { background: #11141b; border: 1px solid var(--line); border-radius: 10px; padding: 10px 12px; }
            .stat b { display: block; font-size: 18px; color: var(--accent); }
            .split { display: grid; grid-template-columns: 1.2fr 1fr; gap: 16px; }
            table { width: 100%; border-collapse: collapse; font-size: 13px; }
            th, td { text-align: left; padding: 6px 8px; border-bottom: 1px solid var(--line); }
            .seed { font-family: ui-monospace, SFMono-Regular, Consolas, monospace; color: var(--gold); font-weight: 600; }
            pre { margin: 0; padding: 10px; background: #11141b; border: 1px solid var(--line); border-radius: 8px; overflow: auto; font-size: 12px; }
            .btn { background: #1d222c; color: var(--fg); border: 1px solid var(--line); border-radius: 8px; padding: 7px 12px; cursor: pointer; text-decoration: none; font-size: 13px; }
            .btn:hover { border-color: var(--accent); }
            @media (max-width: 780px) { .stats { grid-template-columns: repeat(2, 1fr); } .split { grid-template-columns: 1fr; } }
          </style>
        </head>
        <body>
          <div class="wrap">
            <div class="card head">
              <div>
                <h1>Motely Search Party — Local Server</h1>
                <div class="muted" id="meta">Loading rooms…</div>
              </div>
              <a class="btn" id="csvLink" href="/api/room?room=main&format=csv">Download CSV</a>
            </div>
            <div class="card">
              <div class="muted" style="margin-bottom:8px">Rooms</div>
              <div class="rooms" id="rooms"></div>
            </div>
            <div class="stats">
              <div class="stat"><span class="muted">Room</span><b id="stRoom">main</b></div>
              <div class="stat"><span class="muted">Deck / Stake</span><b id="stDeck">—</b></div>
              <div class="stat"><span class="muted">Total Searched</span><b id="stSearched">0</b></div>
              <div class="stat"><span class="muted">Next Batch</span><b id="stBatch">0</b></div>
            </div>
            <div class="split">
              <div class="card">
                <div class="muted" style="margin-bottom:8px">Top Finds</div>
                <table><thead><tr><th>Seed</th><th>Score</th><th>By</th></tr></thead><tbody id="finds"></tbody></table>
              </div>
              <div class="card">
                <div class="muted" style="margin-bottom:8px">Workers</div>
                <table><thead><tr><th>Name</th><th>Status</th><th>Searched</th></tr></thead><tbody id="members"></tbody></table>
              </div>
            </div>
            <div class="card">
              <div class="head" style="margin-bottom:8px">
                <div class="muted">Join this room with native SIMD (all CPU cores)</div>
                <button class="btn" id="copyBtn">Copy command</button>
              </div>
              <pre id="joinCmd"></pre>
            </div>
            <div class="card">
              <div class="muted" style="margin-bottom:8px">Active JAML Filter</div>
              <pre id="jaml"></pre>
            </div>
          </div>
          <script>
            let activeRoom = new URLSearchParams(location.search).get('room') || 'main';
            const esc = (s) => String(s ?? '').replace(/[&<>]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;' }[c]));
            const fmt = (n) => Number(n || 0).toLocaleString();
            const joinCmdFor = (room) => `dotnet "D:\\JimbosAnteMarkupLanguage2\\Motely.Party\\bin\\Release\\net11.0\\Motely.Party.dll" join --server ${location.origin} --room ${room}`;
            document.getElementById('copyBtn').onclick = () => navigator.clipboard?.writeText(joinCmdFor(activeRoom));
            async function refresh() {
              try {
                const rr = await fetch('/api/rooms', { cache: 'no-store' });
                const rdata = await rr.json();
                const list = rdata.rooms || [];
                document.getElementById('meta').textContent = `${list.length} room(s) • updated ${new Date().toLocaleTimeString()}`;
                const roomsEl = document.getElementById('rooms');
                if (!list.length) {
                  roomsEl.innerHTML = `<div class="muted">No active rooms yet. Connect a worker to create "${esc(activeRoom)}".</div>`;
                } else {
                  roomsEl.innerHTML = list.map((r) => `
                    <button class="room-btn ${r.room === activeRoom ? 'active' : ''}" onclick="selectRoom('${esc(r.room)}')">
                      <div><b>${esc(r.room)}</b></div>
                      <div class="muted">${esc(r.deck)} / ${esc(r.stake)} • ${r.members} worker(s) • ${r.finds} find(s)</div>
                    </button>`).join('');
                }
                const sr = await fetch(`/api/room?room=${encodeURIComponent(activeRoom)}`, { cache: 'no-store' });
                const s = await sr.json();
                document.getElementById('stRoom').textContent = s.room || activeRoom;
                document.getElementById('stDeck').textContent = `${s.deck || '?'} / ${s.stake || '?'}`;
                document.getElementById('stSearched').textContent = fmt(s.totalSearched);
                document.getElementById('stBatch').textContent = s.nextBatch || '0';
                document.getElementById('csvLink').href = `/api/room?room=${encodeURIComponent(activeRoom)}&format=csv`;
                document.getElementById('joinCmd').textContent = joinCmdFor(activeRoom);
                document.getElementById('jaml').textContent = s.jaml || '';
                document.getElementById('finds').innerHTML = (s.finds || []).slice(0, 50).map((f) =>
                  `<tr><td class="seed">${esc(f.seed)}</td><td>${f.score}</td><td>${esc(f.by)}</td></tr>`
                ).join('') || '<tr><td colspan="3" class="muted">No finds yet</td></tr>';
                document.getElementById('members').innerHTML = (s.members || []).map((m) =>
                  `<tr><td>${esc(m.name)}</td><td>${m.sweeping ? 'sweeping' : 'idle'}</td><td>${fmt(m.searched)}</td></tr>`
                ).join('') || '<tr><td colspan="3" class="muted">No workers connected</td></tr>';
              } catch (e) {
                document.getElementById('meta').textContent = `Offline: ${e}`;
              }
            }
            window.selectRoom = (r) => { activeRoom = r; refresh(); };
            refresh();
            setInterval(refresh, 2000);
          </script>
        </body>
        </html>
        """;
}
