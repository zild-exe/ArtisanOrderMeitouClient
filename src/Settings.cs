using Meitou.Modding;

namespace BlacksmithOrdersMeitou;

/// <summary>
/// Options shown on Meitou's Settings -> Mods page via ModContext.AddSettings.
/// Gameplay/economy/history settings use Server = true so multiplayer hosts enforce them for all players.
/// </summary>
public sealed class BlacksmithSettings
{
    public const string Auto = "auto";
    public static readonly string[] LanguageChoices = ["auto", "en", "fr", "pl", "ru"];

    [Setting("Language", Hint = "Interface language (auto follows game language).", Options = ["auto", "en", "fr", "pl", "ru"], SubGroup = "General")]
    public string Language { get; set; } = Auto;

    [Setting("Notify when order ready", Hint = "Post a message when an artisan finishes your full order.", SubGroup = "General", Server = true)]
    public bool NotifyOnReady { get; set; } = true;

    [Setting("Require researched blueprints", Hint = "On: show only items unlocked by your research (original rule). Off: allow ordering all craftable gear immediately.", SubGroup = "General", Server = true)]
    public bool RequireResearchedRecipes { get; set; } = true;

    [Setting("Auto-equip claimed gear", Hint = "Equip claimed weapons and armour into empty equipment slots first before placing in inventory.", SubGroup = "General")]
    public bool AutoEquipOnCollect { get; set; } = true;

    [Setting("Price multiplier", Hint = "Multiplier on base item value (1.25 = +25% service fee, default original rule).", Min = 0.1, Max = 5.0, Step = 0.05, SubGroup = "Pricing & Crafting", Server = true)]
    public float PriceMultiplier { get; set; } = 1.25f;

    [Setting("Crafting time multiplier", Hint = "Multiplier on crafting duration (1.0 = original 6-24h tiers, lower = faster).", Min = 0.05, Max = 5.0, Step = 0.05, SubGroup = "Pricing & Crafting", Server = true)]
    public float TimeMultiplier { get; set; } = 1.0f;

    [Setting("Bulk quantity time factor", Hint = "Extra duration fraction per additional copy of the same item (0.75 = +75% per extra copy).", Min = 0.0, Max = 1.0, Step = 0.05, SubGroup = "Pricing & Crafting", Server = true)]
    public float SeriesExtraFactor { get; set; } = 0.75f;

    [Setting("Max quantity per line", Hint = "Maximum copies allowed per item and quality in one order (default 10).", Min = 1, Max = 50, Step = 1, SubGroup = "Pricing & Crafting", Server = true)]
    public int MaxQuantityPerLine { get; set; } = 10;

    [Setting("Concurrent orders per artisan", Hint = "How many orders each artisan crafts at the same time (1 = original FIFO queue).", Min = 1, Max = 20, Step = 1, SubGroup = "Pricing & Crafting", Server = true)]
    public int ConcurrentOrdersPerArtisan { get; set; } = 1;

    [Setting("Auto-prune finished history", Hint = "Automatically drop oldest collected/lost orders to prevent lag and save bloat.", SubGroup = "Performance", Server = true)]
    public bool AutoPruneHistory { get; set; } = true;

    [Setting("Max history per artisan", Hint = "Maximum collected/lost orders kept per artisan.", Min = 5, Max = 500, Step = 5, SubGroup = "Performance", VisibleWhen = nameof(AutoPruneHistory), Server = true)]
    public int MaxHistoryPerArtisan { get; set; } = 30;

    [Setting("Max total history", Hint = "Maximum collected/lost orders kept across all artisans.", Min = 10, Max = 2000, Step = 10, SubGroup = "Performance", VisibleWhen = nameof(AutoPruneHistory), Server = true)]
    public int MaxTotalHistory { get; set; } = 150;

    [Setting("Rows per page", Hint = "Limits how many catalog items or orders are drawn at once for smooth FPS.", Min = 5, Max = 100, Step = 5, SubGroup = "Performance")]
    public int PageSize { get; set; } = 30;

    [Setting("Clear completed history", Hint = "Immediately removes all collected and lost orders from this save (host only in multiplayer).", Button = "Clear history", SubGroup = "Performance")]
    public Action? ClearHistoryAction { get; set; }
}
