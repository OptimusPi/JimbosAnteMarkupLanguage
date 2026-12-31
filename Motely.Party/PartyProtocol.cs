using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Motely.Party;

public static partial class PartyProtocol
{
    public const int MaxFinds = 500;
    public const int MaxChat = 60;
    public const long DefaultBatchesPerLease = 64;
    public const int DefaultLeaseSeconds = 45;
    public const string DefaultParty = "search-party";
    public const string DefaultRoom = "main";
    public const string DefaultDeck = "Ghost";
    public const string DefaultStake = "White";
    public const string DefaultFilterSlug = "perkeo-showman-neg-tag";
    public const int MaxJamlLength = 64_000;
    public const int MaxNameLength = 24;
    public const int MaxChatLength = 240;

    public const string DefaultJaml = """
        name: Perkeo Showman NegTag
        deck: Ghost
        stake: White
        must:
          - legendaryJoker: Perkeo
            antes: [1, 2, 3, 4]
          - joker: Showman
            antes: [1, 2, 3, 4]
          - smallBlindTag: NegativeTag
            antes: [1, 2, 3, 4]
        should:
          - uncommonJoker: OopsAll6s
            antes: [1, 2, 3, 4]
            score: 100
        """;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string SanitizeRoom(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return DefaultRoom;
        var s = NonRoomChars().Replace(raw.Trim().ToLowerInvariant(), "-").Trim('-');
        if (s.Length == 0)
            return DefaultRoom;
        return s.Length > 48 ? s[..48] : s;
    }

    public static string SanitizeName(string? raw)
    {
        var s = string.IsNullOrWhiteSpace(raw) ? "player" : raw.Trim();
        return s.Length > MaxNameLength ? s[..MaxNameLength] : s;
    }

    public static string SanitizeSeed(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        var s = NonSeedChars().Replace(raw.Trim().ToUpperInvariant(), "");
        return s.Length > 32 ? s[..32] : s;
    }

    public static string NormalizeBaseHttpUrl(string server)
    {
        var trimmed = server.Trim().TrimEnd('/');
        if (trimmed.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
            return "http://" + trimmed[5..];
        if (trimmed.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            return "https://" + trimmed[6..];
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return trimmed;
        return "http://" + trimmed;
    }

    public static Uri BuildPartyWebSocketUri(string server, string party, string room, string name)
    {
        var http = new Uri(NormalizeBaseHttpUrl(server));
        var wsScheme = http.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws";
        var safeParty = Uri.EscapeDataString(string.IsNullOrWhiteSpace(party) ? DefaultParty : party.Trim());
        var safeRoom = Uri.EscapeDataString(SanitizeRoom(room));
        var safeName = Uri.EscapeDataString(SanitizeName(name));
        var portPart = http.IsDefaultPort ? "" : $":{http.Port}";
        return new Uri($"{wsScheme}://{http.Host}{portPart}/parties/{safeParty}/{safeRoom}?name={safeName}");
    }

    [GeneratedRegex("[^a-z0-9-]")]
    private static partial Regex NonRoomChars();

    [GeneratedRegex("[^A-Z0-9_-]")]
    private static partial Regex NonSeedChars();
}

public sealed class PartyFind
{
    public string Seed { get; set; } = "";
    public int Score { get; set; }
    public string By { get; set; } = "player";
}

public sealed class PartyMember
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "player";
    public bool Sweeping { get; set; }
    public long Searched { get; set; }
}

public sealed class PartyChatLine
{
    public string Name { get; set; } = "player";
    public string Text { get; set; } = "";
    public long Ts { get; set; }
}

public sealed class PartyState
{
    public string Room { get; set; } = PartyProtocol.DefaultRoom;
    public string Jaml { get; set; } = PartyProtocol.DefaultJaml;
    public string Deck { get; set; } = PartyProtocol.DefaultDeck;
    public string Stake { get; set; } = PartyProtocol.DefaultStake;
    public string FilterSlug { get; set; } = PartyProtocol.DefaultFilterSlug;
    public string NextBatch { get; set; } = "0";
    public List<PartyFind> Finds { get; set; } = [];
    public List<PartyMember> Members { get; set; } = [];
    public List<PartyChatLine> Chat { get; set; } = [];
    public long TotalSearched { get; set; }
    public int? BestScore { get; set; }
}

public sealed class PartyLease
{
    public string From { get; set; } = "0";
    public string To { get; set; } = "0";
    public long ExpiresAt { get; set; }
}

public sealed class PersistedRoom
{
    public PartyState State { get; set; } = new();
    public Dictionary<string, PartyLease> Leases { get; set; } = [];
}

public sealed class RoomSummary
{
    public string Room { get; set; } = "";
    public string FilterSlug { get; set; } = "";
    public string Deck { get; set; } = "";
    public string Stake { get; set; } = "";
    public string NextBatch { get; set; } = "0";
    public int Finds { get; set; }
    public int Members { get; set; }
    public long TotalSearched { get; set; }
}

public sealed class ServerEnvelope
{
    public string Type { get; set; } = "";
    public PartyState? State { get; set; }
    public string? WorkerId { get; set; }
    public string? From { get; set; }
    public string? To { get; set; }
    public PartyFind? Find { get; set; }
    public int? BestScore { get; set; }
    public PartyChatLine? Line { get; set; }
    public List<PartyMember>? Members { get; set; }
    public long? TotalSearched { get; set; }
    public string? Message { get; set; }
}
