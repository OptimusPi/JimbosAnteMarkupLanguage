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
}
