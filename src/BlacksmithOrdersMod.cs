using Meitou.Modding;
using Meitou.Simulation;

namespace BlacksmithOrdersMeitou;

/// <summary>
/// MeitouClient native code-mod port of Blacksmith Orders (RE_Kenshi).
/// Supports singleplayer and multiplayer (API 9 networked commands + snapshot extras).
/// </summary>
public sealed class BlacksmithOrdersMod : IMod
{
    OrderSystem? _system;

    public void Initialize(ModContext c)
    {
        var locale = new ModLocale(c.Folder, c.Language);
        var settings = new BlacksmithSettings();
        settings.ClearHistoryAction = () =>
        {
            // Host-only: ClearHistoryCommand is intentionally NOT registered for remote seats.
            c.Enqueue(new ClearHistoryCommand { Tick = c.Tick });
            c.Log("queued clear completed orders history.");
        };

        var group = c.AddSettings(settings);
        locale.SetLanguage(settings.Language, c.Language);

        group.Changed += _ =>
        {
            locale.SetLanguage(settings.Language, c.Language);
            // Host-only: SyncSettingsCommand is intentionally NOT registered for remote seats.
            c.Enqueue(new SyncSettingsCommand(
                settings.NotifyOnReady,
                settings.RequireResearchedRecipes,
                settings.AutoEquipOnCollect,
                settings.PriceMultiplier,
                settings.TimeMultiplier,
                settings.SeriesExtraFactor,
                settings.MaxQuantityPerLine,
                settings.ConcurrentOrdersPerArtisan,
                settings.AutoPruneHistory,
                settings.MaxHistoryPerArtisan,
                settings.MaxTotalHistory)
            { Tick = c.Tick });
        };

        // Register multiplayer seat commands (API 9). SyncSettingsCommand and ClearHistoryCommand stay unregistered (host-only).
        c.RegisterCommand("place_order", new PlaceOrderCommandCodec(), static (world, cmd) =>
            world.Players.SeatOf(cmd) is { Faction.Exists: true } seat
            && cmd.Lines.Count is > 0 and <= OrderRules.MaxLinesPerOrder
            && cmd.Trade is ArtisanTrade.Armour or ArtisanTrade.Weapon
            && cmd.ExpectedTotal > 0
            && world.Characters.TryResolveNext(cmd.Buyer, out int buyerSlot)
            && seat.Faction.Includes(world.Characters.Cold(buyerSlot)));

        c.RegisterCommand("collect_order", new CollectOrderCommandCodec(), static (world, cmd) =>
            world.Players.SeatOf(cmd) is { Faction.Exists: true } seat
            && cmd.OrderId > 0
            && world.Characters.TryResolveNext(cmd.Collector, out int colSlot)
            && seat.Faction.Includes(world.Characters.Cold(colSlot)));

        c.RegisterCommand("transfer_workshop", new TransferWorkshopCommandCodec(), static (world, cmd) =>
            world.Players.SeatOf(cmd) is { Faction.Exists: true }
            && cmd.OldArtisanLastingId > 0
            && cmd.ExpectedTrade is ArtisanTrade.Armour or ArtisanTrade.Weapon);

        // Replicate per-faction order state and server-enforced rules to joined multiplayer clients.
        c.RegisterSnapshotExtra("orders_state", new OrderNetworkSnapshotCodec());

        var catalog = new CatalogCache(c.Data);
        var session = new BlacksmithPanelSession();
        var icons = new ItemIconBridge(c.Interface, c.Id, c.Data);

        c.AddSystem("orders", ctx =>
        {
            var sys = new OrderSystem(locale, catalog, c.Population, settings, c.Log);
            _system = sys;
            return sys;
        }, SystemAnchor.End);

        c.AddUi(new BlacksmithDialogueExtension(c, locale, session, () => _system));

        var panelRenderer = new BlacksmithPanelRenderer(
            c,
            locale,
            settings,
            session,
            catalog,
            icons,
            () => _system);

        c.MeitouUi.AddPanel(
            BlacksmithPanelSession.PanelId,
            new MeitouPanelOptions(locale.Get("artisan.brand"), BlacksmithPanelRenderer.PanelWidth, BlacksmithPanelRenderer.PanelHeight, Draggable: true, Closable: true, HoldPause: false),
            (hudCtx, canvas, rect) => panelRenderer.Draw(hudCtx, canvas, rect));

        c.Log($"Blacksmith Orders (Meitou port v1.1.0, API 9 MP-safe) initialized. Language={locale.ActiveLanguage}");
    }
}
