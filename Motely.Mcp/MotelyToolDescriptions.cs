namespace Motely.Mcp;

/// <summary>
/// Bot-facing tool descriptions. Keep the first three aligned with Motely.Web/src/webmcp-tools.ts:
/// an agent that learns the WebMCP surface can use this server without relearning the words.
/// Every description says WHEN to call it, WHEN NOT to, an example, and the cost.
/// </summary>
internal static class MotelyToolDescriptions
{
    public const string SeedValidate =
        "Validate a JAML seed filter and confirm it builds a search plan. " +
        "WHEN: before seed_search/best_seed/analyze_seed, or when debugging filter syntax. " +
        "INPUT: filter = JAML text, a file path, or a bare Filters/ name like \"longCola\". " +
        "DO NOT USE FOR: finding seeds. " +
        "RETURNS: ok + deck/stake/must/should/mustNot counts, or Error with line-numbered reason. " +
        "Example: {\"filter\":\"name: F\\ndeck: Red\\nstake: White\\nmust:\\n  - joker: Blueprint\\n    antes: [1]\"} " +
        "-> ok: F (Red White) - 1 must, 0 should, 0 mustNot; the search plan builds. Cost: milliseconds.";

    public const string SeedSearch =
        "Search Balatro seeds against a JAML filter with the native Motely engine. " +
        "WHEN: filter is valid and you want matching seeds. DO NOT USE FOR: validating filters (use seed_validate). " +
        "INPUT: filter = JAML text, file path, or Filters/ name. " +
        "Modes (exactly one selector must match mode): " +
        "replay (default) = filter's own `seeds:` block, no selector; " +
        "seeds = pass seeds as comma list or seed-file path; " +
        "keyword = pass keyword like \"COLA\"; " +
        "random = pass randomCount integer >= 1; " +
        "sequential = bounded ~3M-seed sweep from start, no selector (prefer random/keyword for quick probes). " +
        "collect caps kept matches (default 100, max 10000). " +
        "Example: {\"filter\":\"longCola\",\"mode\":\"seeds\",\"seeds\":\"GSNQDOAA,F6Z71ZAA\",\"collect\":10} " +
        "-> \"longCola: 1 matched / 2 searched in 2ms (1,000 seeds/s).\\nMatches: GSNQDOAA\". " +
        "Cost: native SIMD; collect stops early.";

    public const string SoulOrder =
        "Check a seed's anteless Soul order: the run-global sequence of legendary faces from the Joker4 stream. " +
        "FACE is ANTELESS - ante only affects where the Soul card appears and its edition. " +
        "WHEN: checking Perkeo-then-Perkeo or which legendary appears at Soul position N. " +
        "DO NOT USE FOR: searching many seeds (use seed_search). " +
        "INPUT: seed (1-8 chars, 0->O), deck, stake, maxAnte (default 39 = whole run), heldJokers comma list for Showman/with. " +
        "Example: {\"seed\":\"JNN5KG71\",\"deck\":\"Ghost\",\"stake\":\"White\"} " +
        "-> soul order for JNN5KG71 (Ghost White): Perkeo -> Chicot -> Canio. Cost: one Jamlyzer walk, typically <1ms.";

    public const string BestSeed =
        "Rank a list of seeds against a JAML filter and return the best by should-score. " +
        "WHEN: you already have a seed pile (file, motely CSV, or comma list) and want the top seed. " +
        "DO NOT USE FOR: validating filters (seed_validate) or finding new seeds (seed_search). " +
        "The filter's own cutoff is ignored so every listed seed can be ranked. " +
        "INPUT: filter, seeds = file path or comma list, top (default 10, max 100). " +
        "Example: {\"filter\":\"longCola\",\"seeds\":\"mySeeds.txt\",\"top\":10} " +
        "-> best seed for simpleCola from 46,000 listed seeds: ABC12345, score 130. " +
        "Note: filters with no `should:` clauses score all seeds 0. Cost: milliseconds to seconds for large lists.";

    public const string AnalyzeSeed =
        "Inspect one seed like Blueprint: antes, bosses, vouchers, tags, shops, packs, and anteless Soul order. " +
        "WHEN: debugging why a seed matched/missed, or checking where a Soul/edition appears. " +
        "DO NOT USE FOR: searching seed space (use seed_search). " +
        "INPUT: seed; optional filter (JAML text/path/name) to use exact search window/with; or deck/stake/maxAnte(1-39)/shopLimit(1-100). " +
        "Example: {\"seed\":\"GSNQDOAA\",\"filter\":\"longCola\"} -> compact text + structured antes/Soul order. " +
        "Cost: one Jamlyzer walk; larger windows produce more text.";
}
