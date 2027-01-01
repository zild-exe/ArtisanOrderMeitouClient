namespace BlacksmithOrdersMeitou;

public enum ArtisanTrade : byte
{
    None = 0,
    Armour = 1,
    Weapon = 2,
}

public enum OrderStatus : byte
{
    Queued = 0,
    InProduction = 1,
    Ready = 2,
    Collected = 3,
    Lost = 4,
    Suspended = 5,
}

public enum OrderFilterTab : byte
{
    InProgress = 0,
    Ready = 1,
    History = 2,
    All = 3,
}

public static class OrderRules
{
    public const int MinQuantity = 1;
    public const int MaxQuantity = 10;
    public const int HardMaxQuantity = 50;
    public const int MaxLinesPerOrder = 50;
    public const int MaxStringLength = 128;
    public const float InteractionRange = 35f;
    public const float InteractionHeightRange = 12f;
    public const double ServiceMarkupFactor = 1.25;
    public const double DefaultTimeMultiplier = 1.0;
    public const double DefaultSeriesExtraFactor = 0.75;
    public const double CheckIntervalGameHours = 0.25;

    // Exact armour qualities preserved from the RE_Kenshi Blacksmith Orders report.
    public static readonly int[] ArmourGrades = [5, 20, 40, 60, 80, 100];

    public static int UnitPrice(int baseValue, double priceMultiplier = ServiceMarkupFactor)
    {
        if (baseValue <= 0) return 0;
        double mult = double.IsFinite(priceMultiplier) ? Math.Clamp(priceMultiplier, 0.1, 5.0) : ServiceMarkupFactor;
        // Exact integer math for default 1.25 (+25% rounded up) to avoid FP drift.
        if (Math.Abs(mult - 1.25) < 1e-6)
            return (int)(((long)baseValue * 5L + 3L) / 4L);
        return (int)Math.Ceiling((double)baseValue * mult);
    }

    public static long LinePrice(int baseValue, int quantity, double priceMultiplier = ServiceMarkupFactor, int maxQty = MaxQuantity) =>
        (long)UnitPrice(baseValue, priceMultiplier) * Math.Clamp(quantity, MinQuantity, Math.Clamp(maxQty, 1, HardMaxQuantity));

    public static double UnitDurationHours(int baseValue) => baseValue switch
    {
        <= 1000 => 6.0,
        <= 3000 => 12.0,
        <= 6000 => 15.0,
        <= 10000 => 20.0,
        _ => 24.0,
    };

    public static double SeriesDurationHours(
        int baseValue,
        int quantity,
        double timeMultiplier = DefaultTimeMultiplier,
        double seriesExtraFactor = DefaultSeriesExtraFactor,
        int maxQty = MaxQuantity)
    {
        int qty = Math.Clamp(quantity, MinQuantity, Math.Clamp(maxQty, 1, HardMaxQuantity));
        double tm = double.IsFinite(timeMultiplier) ? Math.Clamp(timeMultiplier, 0.05, 5.0) : DefaultTimeMultiplier;
        double sf = double.IsFinite(seriesExtraFactor) ? Math.Clamp(seriesExtraFactor, 0.0, 1.0) : DefaultSeriesExtraFactor;
        return UnitDurationHours(baseValue) * tm * (1.0 + sf * (qty - 1));
    }

    public static bool IsActive(OrderStatus status) =>
        status is OrderStatus.Queued or OrderStatus.InProduction or OrderStatus.Ready or OrderStatus.Suspended;

    public static bool IsFinished(OrderStatus status) =>
        status is OrderStatus.Collected or OrderStatus.Lost;

    public static bool IsPendingWork(OrderStatus status) =>
        status is OrderStatus.Queued or OrderStatus.InProduction;

    public static int ArmourTierIndex(int quality)
    {
        for (int i = 0; i < ArmourGrades.Length; i++)
        {
            if (quality <= ArmourGrades[i]) return i;
        }
        return ArmourGrades.Length - 1;
    }

    public static string FormatDuration(double hours, string hoursUnit, string minutesUnit, string daysUnit = "d")
    {
        _ = daysUnit;
        double clamped = Math.Max(0.0, hours);
        int totalMinutes = (int)Math.Ceiling(clamped * 60.0);
        int totalHours = totalMinutes / 60;
        int m = totalMinutes % 60;

        if (m == 0) return $"{totalHours} {hoursUnit}";
        if (totalHours == 0) return $"{m} {minutesUnit}";
        return $"{totalHours} {hoursUnit} {m} {minutesUnit}";
    }
}

public sealed record BasketItemKey(
    string RecordId,
    bool IsWeapon,
    int ArmourQuality,
    string ManufacturerId,
    string ModelId,
    int WeaponLevel);

public sealed class BasketLine
{
    public required BasketItemKey Key { get; init; }
    public required string Name { get; init; }
    public required string QualityLabel { get; init; }
    public required int BaseValue { get; init; }
    public required int Quantity { get; set; }

    public int UnitPrice(double priceMultiplier = OrderRules.ServiceMarkupFactor) =>
        OrderRules.UnitPrice(BaseValue, priceMultiplier);
    public long TotalPrice(double priceMultiplier = OrderRules.ServiceMarkupFactor) =>
        (long)UnitPrice(priceMultiplier) * Quantity;
    public double DurationHours(
        double timeMultiplier = OrderRules.DefaultTimeMultiplier,
        double seriesExtraFactor = OrderRules.DefaultSeriesExtraFactor,
        int maxQty = OrderRules.MaxQuantity) =>
        OrderRules.SeriesDurationHours(BaseValue, Quantity, timeMultiplier, seriesExtraFactor, maxQty);
}

public sealed class OrderLine
{
    public required string RecordId { get; init; }
    public required string Name { get; init; }
    public bool IsWeapon { get; init; }
    public int ArmourQuality { get; init; }
    public string ManufacturerId { get; init; } = "";
    public string ModelId { get; init; } = "";
    public int WeaponLevel { get; init; }
    public string QualityLabel { get; init; } = "";
    public int BaseValue { get; init; }
    public int UnitPrice { get; init; }
    public int OrderedQty { get; init; }
    public int CollectedQty { get; set; }
    public double DurationHours { get; init; }

    public int RemainingQty => Math.Max(0, OrderedQty - CollectedQty);
}

public sealed class ArtisanOrder
{
    public long OrderId { get; init; }
    public int OwnerFactionIndex { get; set; } = -1;
    public ulong ArtisanLastingId { get; set; }
    public string ArtisanName { get; set; } = "";
    public ArtisanTrade Trade { get; init; }
    public OrderStatus Status { get; set; }
    public double CreatedAtHour { get; init; }
    public double StartedAtHour { get; set; }
    public double CompletedAtHour { get; set; }
    public double TotalDurationHours { get; set; }
    public double RemainingHoursWhenSuspended { get; set; }
    public long TotalPaid { get; init; }
    public bool ReadyNotified { get; set; }
    public bool DeathNotified { get; set; }
    public bool IsImportedWorkshop { get; set; }
    public List<OrderLine> Lines { get; init; } = [];

    public int TotalOrdered => Lines.Sum(l => l.OrderedQty);
    public int TotalCollected => Lines.Sum(l => l.CollectedQty);
    public int TotalRemaining => Lines.Sum(l => l.RemainingQty);

    public double RemainingHours(double currentGameHour)
    {
        if (Status == OrderStatus.Suspended) return Math.Max(0.0, RemainingHoursWhenSuspended);
        if (Status is OrderStatus.Ready or OrderStatus.Collected or OrderStatus.Lost) return 0.0;
        if (Status == OrderStatus.Queued) return TotalDurationHours;
        double elapsed = Math.Max(0.0, currentGameHour - StartedAtHour);
        return Math.Max(0.0, TotalDurationHours - elapsed);
    }

    public float ProgressFraction(double currentGameHour)
    {
        if (Status is OrderStatus.Ready or OrderStatus.Collected) return 1f;
        if (Status == OrderStatus.Queued || TotalDurationHours <= 0.0) return 0f;
        if (Status == OrderStatus.Suspended)
            return (float)Math.Clamp(1.0 - (RemainingHoursWhenSuspended / TotalDurationHours), 0.0, 1.0);
        if (Status == OrderStatus.Lost) return 0f;
        return (float)Math.Clamp((currentGameHour - StartedAtHour) / TotalDurationHours, 0.0, 1.0);
    }
}

/// <summary>
/// Immutable, UI-safe snapshot of one order row (UI thread never reads mutable simulation lists).
/// </summary>
public sealed record OrderLineView(
    string RecordId,
    bool IsWeapon,
    string Name,
    string QualityLabel,
    int OrderedQty,
    int CollectedQty,
    int RemainingQty,
    int UnitPrice);

public sealed record OrderView(
    long OrderId,
    ulong ArtisanLastingId,
    string ArtisanName,
    ArtisanTrade Trade,
    OrderStatus Status,
    long TotalPaid,
    double StartedAtHour,
    double TotalDurationHours,
    double RemainingHours,
    float Progress,
    int TotalOrdered,
    int TotalCollected,
    int TotalRemaining,
    bool IsImportedWorkshop,
    IReadOnlyList<OrderLineView> Lines);

public sealed record ImportedWorkshopView(
    ulong OldArtisanLastingId,
    string OldArtisanName,
    ArtisanTrade Trade,
    int OrderCount,
    int RemainingItems);

public sealed record OrderStoreSummary(
    int ActiveOrders,
    int ReadyOrders,
    int HistoryOrders,
    int SuspendedWorkshops);

/// <summary>
/// Server-enforced rules published alongside order snapshots so joined multiplayer clients
/// always display accurate server prices, crafting durations, and quantity limits.
/// </summary>
public sealed record ServerOrderRules(
    bool RequireResearchedRecipes,
    float PriceMultiplier,
    float TimeMultiplier,
    float SeriesExtraFactor,
    int MaxQuantityPerLine,
    int ConcurrentOrdersPerArtisan);

/// <summary>
/// Per-faction view sent inside <see cref="OrderNetworkSnapshot"/> so each player sees their own
/// Cats, unlocked blueprints, active orders, history, and suspended import workshops.
/// </summary>
public sealed record FactionOrderSnapshot(
    int FactionIndex,
    long PlayerCats,
    long ResearchVersion,
    IReadOnlyList<string> UnlockedArmourIds,
    IReadOnlyList<string> UnlockedWeaponIds,
    IReadOnlyList<OrderView> ActiveOrders,
    IReadOnlyList<OrderView> HistoryOrders,
    IReadOnlyList<ImportedWorkshopView> ImportedWorkshops,
    OrderStoreSummary Summary);

/// <summary>
/// Immutable snapshot published via ISnapshotSource and replicated to multiplayer clients via RegisterSnapshotExtra.
/// </summary>
public sealed class OrderNetworkSnapshot(
    int version,
    double gameHours,
    ServerOrderRules rules,
    IReadOnlyDictionary<int, (bool Armour, bool Weapon)> squadTrades,
    IReadOnlyDictionary<int, FactionOrderSnapshot> factions)
{
    public int Version { get; } = version;
    public double GameHours { get; } = gameHours;
    public ServerOrderRules Rules { get; } = rules;
    public IReadOnlyDictionary<int, (bool Armour, bool Weapon)> SquadTrades { get; } = squadTrades;
    public IReadOnlyDictionary<int, FactionOrderSnapshot> Factions { get; } = factions;

    public FactionOrderSnapshot? ForFaction(int factionIndex)
    {
        if (Factions.TryGetValue(factionIndex, out var found)) return found;
        return Factions.Count == 1 ? Factions.Values.First() : null;
    }
}
