using Meitou.Simulation;

namespace BlacksmithOrdersMeitou;

public sealed record PlaceOrderLineInput(
    string RecordId,
    bool IsWeapon,
    int ArmourQuality,
    string ManufacturerId,
    string ModelId,
    int WeaponLevel,
    int Quantity);

public sealed record PlaceOrderCommand(
    CharacterId Artisan,
    CharacterId Buyer,
    ArtisanTrade Trade,
    long ExpectedTotal,
    IReadOnlyList<PlaceOrderLineInput> Lines) : SimCommand;

public sealed record CollectOrderCommand(
    long OrderId,
    CharacterId Collector,
    CharacterId Artisan) : SimCommand;

public sealed record TransferWorkshopCommand(
    ulong OldArtisanLastingId,
    CharacterId NewArtisan,
    ArtisanTrade ExpectedTrade) : SimCommand;

public sealed record SyncSettingsCommand(
    bool NotifyOnReady,
    bool RequireResearchedRecipes,
    bool AutoEquipOnCollect,
    float PriceMultiplier,
    float TimeMultiplier,
    float SeriesExtraFactor,
    int MaxQuantityPerLine,
    int ConcurrentOrdersPerArtisan,
    bool AutoPruneHistory,
    int MaxHistoryPerArtisan,
    int MaxTotalHistory) : SimCommand;

public sealed record ClearHistoryCommand : SimCommand;
