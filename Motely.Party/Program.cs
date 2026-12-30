using System.CommandLine;
using System.CommandLine.Invocation;
using System.Runtime.InteropServices;
using System.Text.Json;
using Motely;
using Motely.Enums;
using Motely.Party;

using var cts = new CancellationTokenSource();

void Interrupt(PosixSignalContext context)
{
    if (cts.IsCancellationRequested)
        return;
    context.Cancel = true;
    cts.Cancel();
}

using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, Interrupt);
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Interrupt);

RootCommand root = new("Local Search Party server (PartyServer-compatible) and WebSocket CLI worker (PartySocket-compatible) for Motely.");

// --- serve ---
Option<string> hostOption = new("--host") { Description = "Bind address.", DefaultValueFactory = _ => "127.0.0.1" };
Option<int> portOption = new("--port") { Description = "Bind port.", DefaultValueFactory = _ => 8787 };
Option<string?> dataDirOption = new("--data-dir") { Description = "Directory for persisted room JSON files." };
Option<int> leaseSecondsOption = new("--lease-seconds") { Description = "Seconds before an unfinished batch lease expires.", DefaultValueFactory = _ => PartyProtocol.DefaultLeaseSeconds };
Option<long> batchesPerLeaseOption = new("--batches-per-lease") { Description = "Sequential batches handed out per lease.", DefaultValueFactory = _ => PartyProtocol.DefaultBatchesPerLease };
Option<string?> defaultJamlOption = new("--default-jaml") { Description = "Default JAML filter file for new rooms." };
Option<bool> quietOption = new("--quiet", "-q") { Description = "Reduce stderr logs." };

Command serveCmd = new("serve", "Run a local PartyServer-compatible Search Party server.")
{
    hostOption,
    portOption,
    dataDirOption,
    leaseSecondsOption,
    batchesPerLeaseOption,
    defaultJamlOption,
    quietOption,
};
serveCmd.SetAction(async (pr, ct) =>
{
    var defaultJaml = PartyProtocol.DefaultJaml;
    if (pr.GetValue(defaultJamlOption) is { } jamlPath)
        defaultJaml = await File.ReadAllTextAsync(jamlPath, ct);

    var options = new PartyServerOptions
    {
        DataDir = pr.GetValue(dataDirOption)
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "motely-party"),
        BatchesPerLease = Math.Max(1, pr.GetValue(batchesPerLeaseOption)),
        LeaseSeconds = Math.Max(5, pr.GetValue(leaseSecondsOption)),
        DefaultJaml = defaultJaml,
        Quiet = pr.GetValue(quietOption),
    };
    return await PartyServerHost.RunAsync(pr.GetValue(hostOption)!, pr.GetValue(portOption), options, ct);
});
root.Subcommands.Add(serveCmd);

// --- join ---
Option<string> serverOption = new("--server") { Description = "Party server URL or host:port.", DefaultValueFactory = _ => "http://127.0.0.1:8787" };
Option<string> roomOption = new("--room") { Description = "Room name.", DefaultValueFactory = _ => PartyProtocol.DefaultRoom };
Option<string> partyOption = new("--party") { Description = "Party route name.", DefaultValueFactory = _ => PartyProtocol.DefaultParty };
Option<string> nameOption = new("--name") { Description = "Worker display name.", DefaultValueFactory = _ => Environment.MachineName };
Option<int> threadsOption = new("--threads", "-t") { Description = "Local Motely SIMD worker threads.", DefaultValueFactory = _ => Environment.ProcessorCount };
Option<string?> jamlOption = new("--jaml") { Description = "Optional JAML filter file to push to the room on join." };
Option<MotelyDeck?> deckOption = new("--deck") { Description = "Override deck." };
Option<MotelyStake?> stakeOption = new("--stake") { Description = "Override stake." };
Option<int> batchCharCountOption = new("--batchCharCount") { Description = "Sequential batchCharCount.", DefaultValueFactory = _ => CliSearchMode.DefaultBatchCharacterCount };
Option<string?> cutoffOption = new("--cutoff") { Description = "Score cutoff ('auto', 'max', 'off', or integer)." };
Option<int?> maxLeasesOption = new("--max-leases") { Description = "Stop after N completed leases." };
Option<bool> noReconnectOption = new("--no-reconnect") { Description = "Exit instead of reconnecting if the WebSocket drops." };
Option<bool> joinQuietOption = new("--quiet", "-q") { Description = "Reduce stderr logs." };

Command joinCmd = new("join", "Join a Search Party room over WebSocket and sweep leased batches locally with Motely.")
{
    serverOption,
    roomOption,
    partyOption,
    nameOption,
    threadsOption,
    jamlOption,
    deckOption,
    stakeOption,
    batchCharCountOption,
    cutoffOption,
    maxLeasesOption,
    noReconnectOption,
    joinQuietOption,
};
joinCmd.SetAction(async (pr, ct) =>
{
    var worker = new PartySocketWorker(new PartyWorkerOptions
    {
        Server = pr.GetValue(serverOption)!,
        Room = pr.GetValue(roomOption)!,
        Party = pr.GetValue(partyOption)!,
        Name = pr.GetValue(nameOption)!,
        Threads = Math.Max(1, pr.GetValue(threadsOption)),
        JamlPath = pr.GetValue(jamlOption),
        DeckOverride = pr.GetValue(deckOption),
        StakeOverride = pr.GetValue(stakeOption),
        BatchCharCount = pr.GetValue(batchCharCountOption),
        Cutoff = pr.GetValue(cutoffOption),
        MaxLeases = pr.GetValue(maxLeasesOption),
        NoReconnect = pr.GetValue(noReconnectOption),
        Quiet = pr.GetValue(joinQuietOption),
    });
    return await worker.RunAsync(ct);
});
root.Subcommands.Add(joinCmd);

// --- rooms ---
Option<string> roomsServerOption = new("--server") { Description = "Party server URL or host:port.", DefaultValueFactory = _ => "http://127.0.0.1:8787" };
Command roomsCmd = new("rooms", "List rooms on a PartyServer.") { roomsServerOption };
roomsCmd.SetAction(async (pr, ct) =>
{
    using var http = new HttpClient();
    var url = $"{PartyProtocol.NormalizeBaseHttpUrl(pr.GetValue(roomsServerOption)!)}/api/rooms";
    var body = await http.GetStringAsync(url, ct);
    Console.WriteLine(body);
    return 0;
});
root.Subcommands.Add(roomsCmd);

// --- finds ---
Option<string> findsServerOption = new("--server") { Description = "Party server URL or host:port.", DefaultValueFactory = _ => "http://127.0.0.1:8787" };
Option<string> findsRoomOption = new("--room") { Description = "Room name.", DefaultValueFactory = _ => PartyProtocol.DefaultRoom };
Option<bool> csvOption = new("--csv") { Description = "Return CSV instead of JSON room state." };
Command findsCmd = new("finds", "Fetch room state or finds CSV from a PartyServer.") { findsServerOption, findsRoomOption, csvOption };
findsCmd.SetAction(async (pr, ct) =>
{
    using var http = new HttpClient();
    var baseUrl = PartyProtocol.NormalizeBaseHttpUrl(pr.GetValue(findsServerOption)!);
    var room = Uri.EscapeDataString(PartyProtocol.SanitizeRoom(pr.GetValue(findsRoomOption)));
    var suffix = pr.GetValue(csvOption) ? "&format=csv" : "";
    var body = await http.GetStringAsync($"{baseUrl}/api/room?room={room}{suffix}", ct);
    Console.Write(body);
    if (!body.EndsWith('\n'))
        Console.WriteLine();
    return 0;
});
root.Subcommands.Add(findsCmd);

var parsed = root.Parse(args);
return await parsed.InvokeAsync(new InvocationConfiguration { ProcessTerminationTimeout = null }, cts.Token);
