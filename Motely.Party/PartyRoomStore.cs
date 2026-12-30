using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Motely.Party;

public sealed class PartyServerOptions
{
    public string DataDir { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "motely-party"
    );
    public long BatchesPerLease { get; init; } = PartyProtocol.DefaultBatchesPerLease;
    public int LeaseSeconds { get; init; } = PartyProtocol.DefaultLeaseSeconds;
    public string DefaultJaml { get; init; } = PartyProtocol.DefaultJaml;
    public bool Quiet { get; init; }
}

public sealed class PartyClientConnection
{
    public required string Id { get; init; }
    public required string WorkerId { get; init; }
    public required WebSocket Socket { get; init; }
    public string Name { get; set; } = "player";
    public bool Sweeping { get; set; }
    public long Searched { get; set; }
    public SemaphoreSlim SendLock { get; } = new(1, 1);
}

public sealed class PartyRoomStore
{
    private readonly PartyServerOptions _options;
    private readonly ConcurrentDictionary<string, PartyRoom> _rooms = new(StringComparer.Ordinal);

    public PartyRoomStore(PartyServerOptions options)
    {
        _options = options;
        Directory.CreateDirectory(_options.DataDir);
        LoadExistingRooms();
    }

    public int RoomCount => _rooms.Count;

    public PartyRoom GetOrCreate(string rawRoom)
    {
        var room = PartyProtocol.SanitizeRoom(rawRoom);
        return _rooms.GetOrAdd(room, name => new PartyRoom(name, _options, RoomFilePath(name)));
    }

    public IReadOnlyList<RoomSummary> ListSummaries()
    {
        return
        [
            .. _rooms.Values
                .Select(r => r.GetSummary())
                .OrderBy(s => s.Room, StringComparer.Ordinal),
        ];
    }

    public void PruneExpiredLeases()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var room in _rooms.Values)
            room.PruneExpiredLeases(now);
    }

    private string RoomFilePath(string room) => Path.Combine(_options.DataDir, $"{room}.json");

    private void LoadExistingRooms()
    {
        foreach (var file in Directory.EnumerateFiles(_options.DataDir, "*.json"))
        {
            try
            {
                var json = File.ReadAllText(file);
                var saved = JsonSerializer.Deserialize<PersistedRoom>(json, PartyProtocol.Json);
                if (saved?.State is null)
                    continue;
                var room = PartyProtocol.SanitizeRoom(saved.State.Room);
                saved.State.Room = room;
                saved.State.Finds ??= [];
                saved.State.Members ??= [];
                saved.State.Chat ??= [];
                saved.Leases ??= [];
                _rooms[room] = new PartyRoom(room, _options, RoomFilePath(room), saved);
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                if (!_options.Quiet)
                    Console.Error.WriteLine($"motely-party: skipped {file}: {ex.Message}");
            }
        }
    }
}

public sealed class PartyRoom
{
    private readonly PartyServerOptions _options;
    private readonly string _filePath;
    private readonly object _gate = new();
    private readonly PartyState _state;
    private readonly Dictionary<string, PartyLease> _leases;
    private readonly ConcurrentDictionary<string, PartyClientConnection> _connections = new(StringComparer.Ordinal);

    public PartyRoom(string name, PartyServerOptions options, string filePath, PersistedRoom? saved = null)
    {
        _options = options;
        _filePath = filePath;
        _state = saved?.State ?? new PartyState
        {
            Room = name,
            Jaml = options.DefaultJaml,
        };
        _leases = saved?.Leases ?? [];
    }

    public string Name => _state.Room;

    public PartyClientConnection AddConnection(WebSocket socket, string? name)
    {
        var id = Guid.NewGuid().ToString("N");
        var conn = new PartyClientConnection
        {
            Id = id,
            WorkerId = id[..12],
            Socket = socket,
            Name = PartyProtocol.SanitizeName(name),
        };
        _connections[id] = conn;
        return conn;
    }

    public async Task RemoveConnectionAsync(PartyClientConnection conn)
    {
        _connections.TryRemove(conn.Id, out _);
        await BroadcastPresenceAsync();
    }

    public async Task HandleMessageAsync(PartyClientConnection conn, string raw)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(raw);
        }
        catch (JsonException)
        {
            await SendAsync(conn, new ServerEnvelope { Type = "error", Message = "Bad JSON message." });
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp) || typeProp.ValueKind != JsonValueKind.String)
            {
                await SendAsync(conn, new ServerEnvelope { Type = "error", Message = "Missing message type." });
                return;
            }

            switch (typeProp.GetString())
            {
                case "hello":
                    conn.Name = PartyProtocol.SanitizeName(GetString(root, "name"));
                    await BroadcastPresenceAsync();
                    return;

                case "sync_request":
                    PartyState snapshot;
                    lock (_gate)
                    {
                        _state.Members = SnapshotMembers();
                        snapshot = CloneState(_state);
                    }
                    await SendAsync(conn, new ServerEnvelope { Type = "state", State = snapshot });
                    return;

                case "filter":
                {
                    var jaml = GetString(root, "jaml");
                    if (string.IsNullOrEmpty(jaml) || jaml.Length > PartyProtocol.MaxJamlLength)
                    {
                        await SendAsync(conn, new ServerEnvelope { Type = "error", Message = "Filter too large or empty." });
                        return;
                    }
                    if (!Motely.Filters.JamlConfigLoader.TryLoad(jaml, out _, out var loadError))
                    {
                        await SendAsync(conn, new ServerEnvelope { Type = "error", Message = $"Invalid JAML: {loadError}" });
                        return;
                    }
                    PartyState updated;
                    lock (_gate)
                    {
                        _state.Jaml = jaml;
                        var deck = GetString(root, "deck");
                        var stake = GetString(root, "stake");
                        var slug = GetString(root, "filterSlug");
                        if (!string.IsNullOrWhiteSpace(deck))
                            _state.Deck = deck.Trim().Length > 40 ? deck.Trim()[..40] : deck.Trim();
                        if (!string.IsNullOrWhiteSpace(stake))
                            _state.Stake = stake.Trim().Length > 40 ? stake.Trim()[..40] : stake.Trim();
                        if (!string.IsNullOrWhiteSpace(slug))
                            _state.FilterSlug = slug.Trim().Length > 80 ? slug.Trim()[..80] : slug.Trim();
                        _state.NextBatch = "0";
                        _state.Finds.Clear();
                        _state.TotalSearched = 0;
                        _leases.Clear();
                        _state.Members = SnapshotMembers();
                        updated = CloneState(_state);
                        PersistLocked();
                    }
                    await BroadcastAsync(new ServerEnvelope { Type = "state", State = updated });
                    return;
                }

                case "lease_request":
                {
                    var workerId = GetString(root, "workerId");
                    if (string.IsNullOrWhiteSpace(workerId))
                        workerId = conn.WorkerId;
                    bool presenceChanged = !conn.Sweeping;
                    conn.Sweeping = true;

                    PartyLease lease;
                    lock (_gate)
                    {
                        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        if (_leases.TryGetValue(workerId, out var existing) && existing.ExpiresAt > now)
                        {
                            lease = existing;
                        }
                        else
                        {
                            if (!long.TryParse(_state.NextBatch, out var from))
                                from = 0;
                            var to = from + _options.BatchesPerLease;
                            _state.NextBatch = to.ToString();
                            lease = new PartyLease
                            {
                                From = from.ToString(),
                                To = to.ToString(),
                                ExpiresAt = now + (_options.LeaseSeconds * 1000L),
                            };
                            _leases[workerId] = lease;
                            PersistLocked();
                        }
                    }

                    if (presenceChanged)
                        await BroadcastPresenceAsync();

                    await SendAsync(
                        conn,
                        new ServerEnvelope
                        {
                            Type = "lease",
                            WorkerId = workerId,
                            From = lease.From,
                            To = lease.To,
                        }
                    );
                    return;
                }

                case "lease_done":
                {
                    var workerId = GetString(root, "workerId") ?? conn.WorkerId;
                    var from = GetString(root, "from");
                    var searched = Math.Clamp(GetLong(root, "searched"), 0, 100_000_000);
                    lock (_gate)
                    {
                        if (_leases.TryGetValue(workerId, out var existing) && existing.From == from)
                            _leases.Remove(workerId);
                        conn.Searched += searched;
                        _state.TotalSearched += searched;
                        PersistLocked();
                    }
                    await BroadcastPresenceAsync();
                    return;
                }

                case "sweeping":
                {
                    conn.Sweeping = GetBool(root, "sweeping");
                    if (!conn.Sweeping)
                    {
                        lock (_gate)
                        {
                            _leases.Remove(conn.WorkerId);
                            PersistLocked();
                        }
                    }
                    await BroadcastPresenceAsync();
                    return;
                }

                case "find":
                {
                    var seed = PartyProtocol.SanitizeSeed(GetString(root, "seed"));
                    if (seed.Length == 0)
                        return;
                    var score = (int)Math.Clamp(GetLong(root, "score"), int.MinValue, int.MaxValue);
                    var by = !string.IsNullOrWhiteSpace(conn.Name)
                        ? conn.Name
                        : GetString(root, "workerId") ?? "player";

                    PartyFind? added = null;
                    lock (_gate)
                    {
                        var idx = _state.Finds.FindIndex(f => string.Equals(f.Seed, seed, StringComparison.Ordinal));
                        if (idx >= 0)
                        {
                            if (score <= _state.Finds[idx].Score)
                                return;
                            _state.Finds.RemoveAt(idx);
                        }
                        added = new PartyFind { Seed = seed, Score = score, By = by };
                        _state.Finds.Add(added);
                        _state.Finds.Sort(static (a, b) =>
                        {
                            var cmp = b.Score.CompareTo(a.Score);
                            return cmp != 0 ? cmp : string.Compare(a.Seed, b.Seed, StringComparison.Ordinal);
                        });
                        if (_state.Finds.Count > PartyProtocol.MaxFinds)
                            _state.Finds.RemoveRange(PartyProtocol.MaxFinds, _state.Finds.Count - PartyProtocol.MaxFinds);
                        PersistLocked();
                    }
                    await BroadcastAsync(new ServerEnvelope { Type = "find", Find = added });
                    return;
                }

                case "chat":
                {
                    var text = (GetString(root, "text") ?? "").Trim();
                    if (text.Length == 0)
                        return;
                    if (text.Length > PartyProtocol.MaxChatLength)
                        text = text[..PartyProtocol.MaxChatLength];
                    var line = new PartyChatLine
                    {
                        Name = PartyProtocol.SanitizeName(conn.Name ?? GetString(root, "name")),
                        Text = text,
                        Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    };
                    lock (_gate)
                    {
                        _state.Chat.Add(line);
                        if (_state.Chat.Count > PartyProtocol.MaxChat)
                            _state.Chat.RemoveRange(0, _state.Chat.Count - PartyProtocol.MaxChat);
                        PersistLocked();
                    }
                    await BroadcastAsync(new ServerEnvelope { Type = "chat", Line = line });
                    return;
                }

                case "reset":
                {
                    PartyState resetState;
                    lock (_gate)
                    {
                        _state.NextBatch = "0";
                        _state.Finds.Clear();
                        _state.TotalSearched = 0;
                        _leases.Clear();
                        _state.Members = SnapshotMembers();
                        resetState = CloneState(_state);
                        PersistLocked();
                    }
                    await BroadcastAsync(new ServerEnvelope { Type = "state", State = resetState });
                    return;
                }
            }
        }
    }

    public PartyState GetStateSnapshot()
    {
        lock (_gate)
        {
            _state.Members = SnapshotMembers();
            return CloneState(_state);
        }
    }

    public RoomSummary GetSummary()
    {
        lock (_gate)
        {
            return new RoomSummary
            {
                Room = _state.Room,
                FilterSlug = _state.FilterSlug,
                Deck = _state.Deck,
                Stake = _state.Stake,
                NextBatch = _state.NextBatch,
                Finds = _state.Finds.Count,
                Members = _connections.Count,
                TotalSearched = _state.TotalSearched,
            };
        }
    }

    public string GetFindsCsv()
    {
        var sb = new StringBuilder();
        sb.AppendLine("seed,score,found_by");
        lock (_gate)
        {
            foreach (var f in _state.Finds)
                sb.AppendLine($"{f.Seed},{f.Score},{f.By}");
        }
        return sb.ToString();
    }

    public void PruneExpiredLeases(long nowMs)
    {
        lock (_gate)
        {
            List<string>? expired = null;
            foreach (var (id, lease) in _leases)
            {
                if (lease.ExpiresAt <= nowMs)
                    (expired ??= []).Add(id);
            }
            if (expired is null)
                return;
            foreach (var id in expired)
                _leases.Remove(id);
            PersistLocked();
        }
    }

    private List<PartyMember> SnapshotMembers()
    {
        return
        [
            .. _connections.Values.Select(c => new PartyMember
            {
                Id = c.WorkerId,
                Name = c.Name,
                Sweeping = c.Sweeping,
                Searched = c.Searched,
            }),
        ];
    }

    private async Task BroadcastPresenceAsync()
    {
        List<PartyMember> members;
        long totalSearched;
        lock (_gate)
        {
            members = SnapshotMembers();
            _state.Members = members;
            totalSearched = _state.TotalSearched;
        }
        await BroadcastAsync(
            new ServerEnvelope
            {
                Type = "presence",
                Members = members,
                TotalSearched = totalSearched,
            }
        );
    }

    private async Task BroadcastAsync(ServerEnvelope envelope)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, PartyProtocol.Json);
        var tasks = _connections.Values
            .Where(c => c.Socket.State == WebSocketState.Open)
            .Select(c => SendBytesAsync(c, bytes));
        await Task.WhenAll(tasks);
    }

    private static Task SendAsync(PartyClientConnection conn, ServerEnvelope envelope)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, PartyProtocol.Json);
        return SendBytesAsync(conn, bytes);
    }

    private static async Task SendBytesAsync(PartyClientConnection conn, byte[] bytes)
    {
        if (conn.Socket.State != WebSocketState.Open)
            return;
        await conn.SendLock.WaitAsync();
        try
        {
            if (conn.Socket.State == WebSocketState.Open)
                await conn.Socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
        }
        catch (WebSocketException)
        {
            // Client disconnected mid-send.
        }
        finally
        {
            conn.SendLock.Release();
        }
    }

    private void PersistLocked()
    {
        var persisted = new PersistedRoom
        {
            State = _state,
            Leases = _leases,
        };
        var json = JsonSerializer.Serialize(persisted, PartyProtocol.Json);
        var tmp = _filePath + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, _filePath, overwrite: true);
    }

    private static PartyState CloneState(PartyState src) => new()
    {
        Room = src.Room,
        Jaml = src.Jaml,
        Deck = src.Deck,
        Stake = src.Stake,
        FilterSlug = src.FilterSlug,
        NextBatch = src.NextBatch,
        Finds = [.. src.Finds.Select(f => new PartyFind { Seed = f.Seed, Score = f.Score, By = f.By })],
        Members = [.. src.Members.Select(m => new PartyMember { Id = m.Id, Name = m.Name, Sweeping = m.Sweeping, Searched = m.Searched })],
        Chat = [.. src.Chat.Select(c => new PartyChatLine { Name = c.Name, Text = c.Text, Ts = c.Ts })],
        TotalSearched = src.TotalSearched,
    };

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static long GetLong(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var prop))
            return 0;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var i))
            return i;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var d) && double.IsFinite(d))
            return (long)Math.Floor(d);
        if (prop.ValueKind == JsonValueKind.String && long.TryParse(prop.GetString(), out var s))
            return s;
        return 0;
    }

    private static bool GetBool(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.True;
}
