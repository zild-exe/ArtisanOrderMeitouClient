using Meitou.Modding;
using Meitou.Simulation;

namespace BlacksmithOrdersMeitou;

/// <summary>
/// MeitouClient native code-mod port of Blacksmith Orders (RE_Kenshi).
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
            c.Enqueue(new ClearHistoryCommand { Tick = c.Tick });
            c.Log("queued clear completed orders history.");
        };

        var group = c.AddSettings(settings);
        locale.SetLanguage(settings.Language, c.Language);

        group.Changed += _ =>
        {
            locale.SetLanguage(settings.Language, c.Language);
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
            icons,
            () => _system);

        c.MeitouUi.AddPanel(
            BlacksmithPanelSession.PanelId,
            new MeitouPanelOptions(locale.Get("artisan.brand"), BlacksmithPanelRenderer.PanelWidth, BlacksmithPanelRenderer.PanelHeight, Draggable: true, Closable: true, HoldPause: false),
            (hudCtx, canvas, rect) => panelRenderer.Draw(hudCtx, canvas, rect));

        c.Log($"Blacksmith Orders (Meitou port) initialized. Language={locale.ActiveLanguage}");
    }
}
