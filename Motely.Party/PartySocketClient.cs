using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Motely;
using Motely.Enums;
using Motely.Filters;

namespace Motely.Party;

public sealed class PartyWorkerOptions
{
    public required string Server { get; init; }
    public required string Room { get; init; }
    public string Party { get; init; } = PartyProtocol.DefaultParty;
    public string Name { get; init; } = Environment.MachineName;
    public int Threads { get; init; } = Environment.ProcessorCount;
    public string? JamlPath { get; init; }
    public MotelyDeck? DeckOverride { get; init; }
    public MotelyStake? StakeOverride { get; init; }
    public int BatchCharCount { get; init; } = CliSearchMode.DefaultBatchCharacterCount;
    public string? Cutoff { get; init; }
    public int? MaxLeases { get; init; }
    public bool NoReconnect { get; init; }
    public bool Quiet { get; init; }
}

public sealed class PartySocketWorker
{
    private readonly PartyWorkerOptions _options;
    private readonly object _stateGate = new();
    private PartyState? _currentState;
    private CancellationTokenSource? _activeSweepCts;
    private string _workerId = "";
    private bool _pushedInitialJaml;
    private int _minAcceptedScore = int.MinValue;

    private void RaiseBestScore(int candidate)
    {
        while (true)
        {
            int cur = Volatile.Read(ref _minAcceptedScore);
            if (candidate <= cur)
                return;
            if (Interlocked.CompareExchange(ref _minAcceptedScore, candidate, cur) == cur)
                return;
        }
    }

    public PartySocketWorker(PartyWorkerOptions options)
    {
        _options = options;
    }

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        var uri = PartyProtocol.BuildPartyWebSocketUri(_options.Server, _options.Party, _options.Room, _options.Name);
        int completedLeases = 0;
        int backoffMs = 500;

        while (!cancellationToken.IsCancellationRequested)
        {
            if (_options.MaxLeases is { } limit && completedLeases >= limit)
                break;

            try
            {
                completedLeases = await RunSingleConnectionAsync(uri, completedLeases, cancellationToken);
                if (_options.MaxLeases is { } doneLimit && completedLeases >= doneLimit)
                    break;
                if (_options.NoReconnect || cancellationToken.IsCancellationRequested)
                    break;
                backoffMs = 500;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is WebSocketException or HttpRequestException or IOException)
            {
                if (_options.NoReconnect || cancellationToken.IsCancellationRequested)
                {
                    Console.Error.WriteLine($"motely-party: connection error: {ex.Message}");
                    return 1;
                }
                if (!_options.Quiet)
                    Console.Error.WriteLine($"motely-party: disconnected ({ex.Message}); reconnecting in {backoffMs}ms...");
                try
                {
                    await Task.Delay(backoffMs, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                backoffMs = Math.Min(backoffMs * 2, 10_000);
            }
        }

        if (!_options.Quiet)
            Console.Error.WriteLine($"motely-party: finished {completedLeases} lease(s).");
        return 0;
    }

    private async Task<int> RunSingleConnectionAsync(Uri uri, int completedLeases, CancellationToken cancellationToken)
    {
        if (!_options.Quiet)
            Console.Error.WriteLine($"motely-party: connecting to {uri}");

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(uri, cancellationToken);

        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var leases = Channel.CreateUnbounded<PartyLease>();
        var outbound = Channel.CreateUnbounded<(byte[] Payload, TaskCompletionSource? Ack)>();
        var initialStateTcs = new TaskCompletionSource<PartyState>(TaskCreationOptions.RunContinuationsAsynchronously);

        var sendTask = SendLoopAsync(ws, outbound.Reader, sessionCts.Token);
        var recvTask = ReceiveLoopAsync(ws, leases.Writer, initialStateTcs, sessionCts.Token);

        Task QueueSendAsync(object payload, bool waitAck = true)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, PartyProtocol.Json);
            TaskCompletionSource? ack = waitAck ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
            if (!outbound.Writer.TryWrite((bytes, ack)))
                return Task.CompletedTask;
            return ack?.Task ?? Task.CompletedTask;
        }

        await QueueSendAsync(new { type = "sync_request" });
        var initial = await initialStateTcs.Task.WaitAsync(sessionCts.Token);

        _workerId = initial.Members.FirstOrDefault(m =>
                string.Equals(m.Name, PartyProtocol.SanitizeName(_options.Name), StringComparison.Ordinal))?.Id
            ?? (string.IsNullOrEmpty(_workerId) ? Guid.NewGuid().ToString("N")[..12] : _workerId);

        if (!_pushedInitialJaml && !string.IsNullOrWhiteSpace(_options.JamlPath))
        {
            var resolved = CliFilterPath.Resolve(_options.JamlPath) ?? _options.JamlPath;
            var jamlText = await File.ReadAllTextAsync(resolved, sessionCts.Token);
            var cfg = JamlConfigLoader.FromJaml(jamlText);
            var slug = Path.GetFileNameWithoutExtension(resolved);
            await QueueSendAsync(new
            {
                type = "filter",
                jaml = jamlText,
                deck = (_options.DeckOverride ?? cfg.Deck).ToString(),
                stake = (_options.StakeOverride ?? cfg.Stake).ToString(),
                filterSlug = slug,
            });
            _pushedInitialJaml = true;
            if (!_options.Quiet)
                Console.Error.WriteLine($"motely-party: pushed filter {slug} to room {initial.Room}");
        }

        try
        {
            while (!sessionCts.IsCancellationRequested)
            {
                if (_options.MaxLeases is { } limit && completedLeases >= limit)
                    break;

                await QueueSendAsync(new { type = "lease_request", workerId = _workerId });

                PartyLease lease;
                try
                {
                    lease = await leases.Reader.ReadAsync(sessionCts.Token);
                }
                catch (ChannelClosedException)
                {
                    break;
                }

                PartyState state;
                lock (_stateGate)
                {
                    state = _currentState ?? initial;
                }

                if (!long.TryParse(lease.From, out var fromBatch) || !long.TryParse(lease.To, out var toBatch) || toBatch <= fromBatch)
                    continue;

                if (!_options.Quiet)
                    Console.Error.WriteLine($"motely-party: sweeping batches {fromBatch}..{toBatch} ({_options.Threads} thread(s))");

                var leaseSw = System.Diagnostics.Stopwatch.StartNew();
                int leaseFinds = 0;
                long searched = await RunLeaseSweepAsync(
                    (seed, score) =>
                    {
                        int minScore = Volatile.Read(ref _minAcceptedScore);
                        if (score < minScore)
                            return;
                        RaiseBestScore(score);
                        Interlocked.Increment(ref leaseFinds);
                        Console.WriteLine($"{seed},{score}");
                        QueueSendAsync(new { type = "find", seed, score, workerId = _workerId }, waitAck: false);
                    },
                    state,
                    fromBatch,
                    toBatch,
                    sessionCts.Token
                );
                leaseSw.Stop();
                completedLeases++;

                if (!_options.Quiet)
                {
                    var secs = Math.Max(0.001, leaseSw.Elapsed.TotalSeconds);
                    var rate = searched / secs;
                    Console.Error.WriteLine(
                        $"motely-party: lease #{completedLeases} done — {searched:N0} seeds in {secs:F2}s ({rate / 1_000_000.0:F2}M seeds/s), {leaseFinds} find(s)"
                    );
                }

                // Waits until every preceding queued find has been transmitted before lease_done.
                await QueueSendAsync(new
                {
                    type = "lease_done",
                    workerId = _workerId,
                    from = lease.From,
                    searched,
                });
            }
        }
        finally
        {
            try
            {
                if (ws.State == WebSocketState.Open)
                {
                    await QueueSendAsync(new { type = "sweeping", workerId = _workerId, sweeping = false });
                }
            }
            catch
            {
            }

            outbound.Writer.TryComplete();
            try
            {
                await sendTask;
            }
            catch
            {
            }

            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
            }
            catch
            {
            }

            sessionCts.Cancel();
            try
            {
                await recvTask;
            }
            catch
            {
            }
        }

        return completedLeases;
    }

    private async Task<long> RunLeaseSweepAsync(
        Action<string, int> onFind,
        PartyState state,
        long fromBatch,
        long toBatch,
        CancellationToken cancellationToken
    )
    {
        JamlConfig config;
        try
        {
            config = JamlConfigLoader.FromJaml(state.Jaml);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"motely-party: room JAML failed to load: {ex.Message}");
            await Task.Delay(1000, cancellationToken);
            return 0;
        }

        if (!MotelyScoreCutoff.TryResolve(_options.Cutoff, config.Cutoff, out var cutoff, out _, out var cutoffError))
        {
            Console.Error.WriteLine($"motely-party: bad cutoff: {cutoffError}");
            cutoff = MotelyScoreCutoff.Auto();
        }

        var plan = MotelySearchBuilder.CreatePlan(config, cutoff.EngineCutoff);
        var deck = _options.DeckOverride ?? ParseDeck(state.Deck, config.Deck);
        var stake = _options.StakeOverride ?? ParseStake(state.Stake, config.Stake);

        var settings = plan.Settings
            .WithDeck(deck)
            .WithStake(stake)
            .WithThreadCount(_options.Threads)
            .WithBatchCharacterCount(_options.BatchCharCount)
            .WithSequentialSearch()
            .WithStartBatchIndex(fromBatch)
            .WithEndBatchIndex(toBatch)
            .WithScoredResultGate(cutoff.IsMax ? cutoff.ShouldEmit : null);

        if (settings.SeedScoreDesc is not null)
        {
            settings = settings
                .WithAutoScoreCutoff(cutoff.IsAuto)
                .WithScoredResultCallback(result => onFind(result.Seed, result.Score));
        }
        else
        {
            settings = settings.WithSeedMatchCallback(line =>
            {
                var comma = line.IndexOf(',');
                var seed = comma < 0 ? line : line[..comma];
                onFind(seed, 0);
            });
        }

        using var sweepCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_stateGate)
        {
            _activeSweepCts = sweepCts;
        }

        using var search = settings.Start(sweepCts.Token);
        try
        {
            await search.WaitForCompletionAsync(sweepCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await search.WaitForCompletionAsync();
        }
        finally
        {
            lock (_stateGate)
            {
                if (_activeSweepCts == sweepCts)
                    _activeSweepCts = null;
            }
        }
        return search.TotalSeedsSearched;
    }

    private static async Task SendLoopAsync(
        ClientWebSocket ws,
        ChannelReader<(byte[] Payload, TaskCompletionSource? Ack)> reader,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await foreach (var (payload, ack) in reader.ReadAllAsync(cancellationToken))
            {
                try
                {
                    if (ws.State == WebSocketState.Open)
                        await ws.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
                    ack?.TrySetResult();
                }
                catch (Exception ex)
                {
                    ack?.TrySetException(ex);
                    throw;
                }
            }
        }
        catch (OperationCanceledException)
        {
            while (reader.TryRead(out var leftover))
                leftover.Ack?.TrySetCanceled();
        }
    }

    private async Task ReceiveLoopAsync(
        ClientWebSocket ws,
        ChannelWriter<PartyLease> leaseWriter,
        TaskCompletionSource<PartyState> initialStateTcs,
        CancellationToken cancellationToken
    )
    {
        var buffer = new byte[8192];
        using var ms = new MemoryStream();
        try
        {
            while (ws.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                try
                {
                    do
                    {
                        result = await ws.ReceiveAsync(buffer, cancellationToken);
                        if (result.MessageType == WebSocketMessageType.Close)
                            return;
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

                var json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                ServerEnvelope? msg;
                try
                {
                    msg = JsonSerializer.Deserialize<ServerEnvelope>(json, PartyProtocol.Json);
                }
                catch (JsonException)
                {
                    continue;
                }
                if (msg is null)
                    continue;

                switch (msg.Type)
                {
                    case "state" when msg.State is not null:
                        CancellationTokenSource? cancel;
                        lock (_stateGate)
                        {
                            bool changed = _currentState is not null
                                && (!string.Equals(_currentState.Jaml, msg.State.Jaml, StringComparison.Ordinal)
                                    || !string.Equals(_currentState.Deck, msg.State.Deck, StringComparison.Ordinal)
                                    || !string.Equals(_currentState.Stake, msg.State.Stake, StringComparison.Ordinal));
                            _currentState = msg.State;
                            int? serverBest = msg.State.BestScore
                                ?? (msg.State.Finds.Count > 0 ? msg.State.Finds.Max(f => f.Score) : null);
                            Volatile.Write(ref _minAcceptedScore, serverBest ?? int.MinValue);
                            cancel = changed ? _activeSweepCts : null;
                        }
                        initialStateTcs.TrySetResult(msg.State);
                        if (cancel is not null)
                            cancel.Cancel();
                        break;

                    case "lease" when msg.From is not null && msg.To is not null:
                        leaseWriter.TryWrite(new PartyLease { From = msg.From, To = msg.To });
                        break;

                    case "find" when msg.Find is not null:
                        RaiseBestScore(msg.BestScore ?? msg.Find.Score);
                        if (!_options.Quiet && msg.Find.Score >= Volatile.Read(ref _minAcceptedScore))
                            Console.Error.WriteLine($"[find] {msg.Find.Seed} score={msg.Find.Score} by={msg.Find.By}");
                        break;

                    case "chat" when msg.Line is not null && !_options.Quiet:
                        Console.Error.WriteLine($"[chat] {msg.Line.Name}: {msg.Line.Text}");
                        break;

                    case "error" when msg.Message is not null:
                        Console.Error.WriteLine($"[error] {msg.Message}");
                        break;
                }
            }
        }
        finally
        {
            leaseWriter.TryComplete();
            initialStateTcs.TrySetCanceled();
        }
    }

    private static MotelyDeck ParseDeck(string? raw, MotelyDeck fallback) =>
        !string.IsNullOrWhiteSpace(raw) && Enum.TryParse<MotelyDeck>(raw, ignoreCase: true, out var deck)
            ? deck
            : fallback;

    private static MotelyStake ParseStake(string? raw, MotelyStake fallback) =>
        !string.IsNullOrWhiteSpace(raw) && Enum.TryParse<MotelyStake>(raw, ignoreCase: true, out var stake)
            ? stake
            : fallback;
}
