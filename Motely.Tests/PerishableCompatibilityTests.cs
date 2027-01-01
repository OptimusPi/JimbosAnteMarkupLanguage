using Motely.Analysis;

namespace Motely.Tests;

public sealed class PerishableCompatibilityTests
{
    // The game's perishable_compat = false (game.lua): these never carry the sticker.
    private static readonly HashSet<MotelyItemType> NeverPerishable =
    [
        MotelyItemType.CeremonialDagger, MotelyItemType.RideTheBus, MotelyItemType.Runner,
        MotelyItemType.Constellation, MotelyItemType.GreenJoker, MotelyItemType.RedCard,
        MotelyItemType.Madness, MotelyItemType.SquareJoker, MotelyItemType.Vampire,
        MotelyItemType.Hologram, MotelyItemType.Rocket, MotelyItemType.Obelisk,
        MotelyItemType.LuckyCat, MotelyItemType.FlashCard, MotelyItemType.SpareTrousers,
        MotelyItemType.Castle, MotelyItemType.GlassJoker, MotelyItemType.WeeJoker,
    ];

    [Fact]
    public void OnlyCompatibleJokers_ArePerishable()
    {
        var config = new JamlConfig { Deck = MotelyDeck.Red, Stake = MotelyStake.Gold };
        for (var i = 0; i < 200; i++)
            config.Seeds.Add($"PER{i:D5}".Replace('0', 'Z'));

        var items = MotelyJamlyzer.Analyze(config)
            .SelectMany(s => s.Antes)
            .SelectMany(a => a.ShopItems.Concat(a.Packs.SelectMany(p => p.Items)))
            .ToList();

        Assert.Contains(items, i => i.IsPerishable);
        Assert.Empty(items.Where(i => i.IsPerishable && NeverPerishable.Contains(i.Type)).Select(i => i.Type).Distinct());
    }
}
