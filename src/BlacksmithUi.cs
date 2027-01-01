using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Economy;
using Meitou.Data.Ui;
using Meitou.Game.Host.Input;
using Meitou.Game.Ui;
using Meitou.Modding;
using Meitou.Simulation;

namespace BlacksmithOrdersMeitou;

public enum ActivePanelTab : byte
{
    Catalog = 0,
    Basket = 1,
    Confirm = 2,
    Orders = 3,
    Imported = 4,
}

public sealed record PendingOptimisticOrder(
    int SubmittedAtVersion,
    long PaidAmount,
    OrderView View);

/// <summary>
/// Holds the current open panel session state (UI thread only).
/// Never mutates simulation state directly; dispatches SimCommands via Enqueue.
/// Tracks optimistic Cats/Order display until the simulation tick commits the queued PlaceOrderCommand.
/// </summary>
public sealed class BlacksmithPanelSession
{
    public const string PanelId = "blacksmith_orders_panel";

    public CharacterId ArtisanId { get; private set; }
    public ulong ArtisanLastingId { get; private set; }
    public string ArtisanName { get; private set; } = "";
    public CharacterId BuyerId { get; private set; }
    public int BuyerFactionIndex { get; private set; } = -1;
    public ArtisanTrade Trade { get; private set; }
    public bool CanArmour { get; private set; }
    public bool CanWeapon { get; private set; }

    public ActivePanelTab Tab { get; set; } = ActivePanelTab.Catalog;
    public OrderFilterTab OrderFilter { get; set; } = OrderFilterTab.InProgress;
    public int ArmourCategoryFilter { get; set; }
    public int DefaultGradeIndex { get; set; }
    public int CatalogPage { get; set; }
    public int OrdersPage { get; set; }
    public long SelectedOrderId { get; set; }

    // Search box state (driven by AddKeyInput while panel is open).
    public string SearchQuery { get; set; } = "";
    public bool SearchFocused { get; set; }

    // Quality dropdown overlay state + frozen catalog scroll so dropdown wheel never scrolls background.
    public string? OpenDropdownRecordId { get; set; }
    public UiRect OpenDropdownAnchor { get; set; }
    public float FrozenCatalogScroll { get; set; }

    // Optimistic local UI updates while waiting for simulation tick (e.g. if player paused manually).
    public List<PendingOptimisticOrder> PendingOrders { get; } = [];
    long _nextTempOrderId = -1;

    readonly Dictionary<string, int> _rowGradeIndex = new(StringComparer.Ordinal);
    readonly Dictionary<string, int> _rowQuantity = new(StringComparer.Ordinal);

    // Cached filtered catalog list (UI thread only) so DrawCatalog allocates zero lists on steady frames.
    (int StateVersion, ArtisanTrade Trade, int Category, string Query) _cachedFilterKey = (-1, ArtisanTrade.None, -1, "");
    List<CatalogEntry> _cachedFilteredCatalog = [];

    public List<CatalogEntry> GetFilteredCatalog(int stateVersion, IReadOnlyList<CatalogEntry> allEntries)
    {
        string query = SearchQuery.Trim();
        var key = (stateVersion, Trade, ArmourCategoryFilter, query);
        if (key == _cachedFilterKey) return _cachedFilteredCatalog;

        _cachedFilterKey = key;
        var filtered = new List<CatalogEntry>(allEntries.Count);
        foreach (var e in allEntries)
        {
            if (Trade == ArtisanTrade.Armour && ArmourCategoryFilter > 0 && e.Category != ArmourCategoryFilter)
                continue;
            if (query.Length > 0 && !e.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;
            filtered.Add(e);
        }
        _cachedFilteredCatalog = filtered;
        return filtered;
    }

    public List<BasketLine> Basket { get; } = [];

    public void ReconcileWithState(int stateVersion)
    {
        for (int i = PendingOrders.Count - 1; i >= 0; i--)
        {
            if (stateVersion > PendingOrders[i].SubmittedAtVersion)
                PendingOrders.RemoveAt(i);
        }
    }

    public long PendingPaidCats => PendingOrders.Sum(p => p.PaidAmount);

    public void AddOptimisticOrder(int currentStateVersion, long paid, double durationHours, double priceMultiplier, IReadOnlyList<BasketLine> lines)
    {
        var lineViews = lines.Select(l => new OrderLineView(
            l.Key.RecordId,
            l.Key.IsWeapon,
            l.Name,
            l.QualityLabel,
            l.Quantity,
            0,
            l.Quantity,
            l.UnitPrice(priceMultiplier))).ToList();

        int totalUnits = lines.Sum(l => l.Quantity);
        var view = new OrderView(
            _nextTempOrderId--,
            ArtisanLastingId,
            ArtisanName,
            Trade,
            OrderStatus.InProduction,
            paid,
            0.0,
            durationHours,
            durationHours,
            0f,
            totalUnits,
            0,
            totalUnits,
            IsImportedWorkshop: false,
            lineViews);

        PendingOrders.Add(new PendingOptimisticOrder(currentStateVersion, paid, view));
    }

    public int GetRowGrade(string recordId, int maxCount)
    {
        if (maxCount <= 0) return 0;
        int idx = _rowGradeIndex.TryGetValue(recordId, out int stored) ? stored : DefaultGradeIndex;
        return Math.Clamp(idx, 0, maxCount - 1);
    }

    public void SetRowGrade(string recordId, int idx) => _rowGradeIndex[recordId] = idx;

    public int GetRowQty(string recordId, int maxQty) =>
        _rowQuantity.TryGetValue(recordId, out int qty) ? Math.Clamp(qty, OrderRules.MinQuantity, Math.Clamp(maxQty, 1, OrderRules.HardMaxQuantity)) : 1;

    public void SetRowQty(string recordId, int qty, int maxQty) =>
        _rowQuantity[recordId] = Math.Clamp(qty, OrderRules.MinQuantity, Math.Clamp(maxQty, 1, OrderRules.HardMaxQuantity));

    public void SwitchTab(ActivePanelTab tab)
    {
        Tab = tab;
        SearchFocused = false;
        OpenDropdownRecordId = null;
    }

    public void OpenFor(CharacterSnapshot npc, CharacterSnapshot player, ArtisanTrade trade, ActivePanelTab tab, bool canArmour, bool canWeapon)
    {
        bool switchedArtisan = ArtisanId != npc.Id || Trade != trade;
        ArtisanId = npc.Id;
        ArtisanLastingId = npc.LastingId.Value;
        ArtisanName = npc.Name;
        BuyerId = player.Id;
        BuyerFactionIndex = player.Faction;
        Trade = trade;
        CanArmour = canArmour;
        CanWeapon = canWeapon;
        SwitchTab(tab);

        if (switchedArtisan)
        {
            Basket.Clear();
            _rowGradeIndex.Clear();
            _rowQuantity.Clear();
            DefaultGradeIndex = 0;
            ArmourCategoryFilter = 0;
            SearchQuery = "";
            CatalogPage = 0;
            OrdersPage = 0;
            SelectedOrderId = 0;
        }
    }

    public long BasketTotal(double priceMultiplier) => Basket.Sum(l => l.TotalPrice(priceMultiplier));
    public long BasketBaseTotal => Basket.Sum(l => (long)l.BaseValue * l.Quantity);
    public int BasketUnits => Basket.Sum(l => l.Quantity);
    public double BasketHours(double timeMultiplier, double seriesExtraFactor, int maxQty) =>
        Basket.Sum(l => l.DurationHours(timeMultiplier, seriesExtraFactor, maxQty));
}

/// <summary>
/// Injects player dialogue replies on compatible armour/weapon merchants and handles keyboard typing for Search.
/// </summary>
public sealed class BlacksmithDialogueExtension(
    ModContext context,
    ModLocale locale,
    BlacksmithPanelSession session,
    Func<OrderSystem?> getSystem) : IUiExtension
{
    public string Id => context.Id;

    public void Register(UiRegistration registration)
    {
        registration.AddDialogueReplies(BuildReplies);
        registration.AddKeyInput(HandleKeyInput);
    }

    bool HandleKeyInput(UiKeyInput k)
    {
        if (k.Kind != UiKeyInputKind.Down) return false;
        if (!context.Interface.IsWindowOpen(BlacksmithPanelSession.PanelId))
        {
            session.SearchFocused = false;
            session.OpenDropdownRecordId = null;
            return false;
        }

        if (k.Key == Key.Escape)
        {
            if (session.OpenDropdownRecordId is not null)
            {
                session.OpenDropdownRecordId = null;
                return true;
            }
            if (session.SearchFocused)
            {
                session.SearchFocused = false;
                return true;
            }
            return false;
        }

        if (!session.SearchFocused || session.Tab != ActivePanelTab.Catalog) return false;

        if (k.Key == Key.Enter)
        {
            session.SearchFocused = false;
            return true;
        }

        if (k.Key == Key.Backspace)
        {
            if (session.SearchQuery.Length > 0)
            {
                session.SearchQuery = session.SearchQuery[..^1];
                session.CatalogPage = 0;
            }
            return true;
        }

        if (TryMapKeyChar(k.Key, out char ch) && session.SearchQuery.Length < 48)
        {
            session.SearchQuery += ch;
            session.CatalogPage = 0;
            return true;
        }

        return false;
    }

    static bool TryMapKeyChar(Key key, out char ch)
    {
        if (key is >= Key.A and <= Key.Z)
        {
            ch = (char)('a' + (key - Key.A));
            return true;
        }
        if (key is >= Key.D0 and <= Key.D9)
        {
            ch = (char)('0' + (key - Key.D0));
            return true;
        }
        ch = key switch
        {
            Key.Space => ' ',
            Key.Minus => '-',
            Key.Period => '.',
            Key.Apostrophe => '\'',
            Key.Slash => '/',
            _ => '\0',
        };
        return ch != '\0';
    }

    IEnumerable<UiDialogueReply> BuildReplies(UiDialogueContext ctx)
    {
        if (ctx.Npc is not { } npc || ctx.Player is not { } player) yield break;
        if (!npc.IsTrader || npc.IsPlayer) yield break;

        var sys = getSystem();
        bool canArmour = false;
        bool canWeapon = false;
        if (sys is not null && sys.UiState.SquadTrades.TryGetValue(npc.SquadId, out var liveTrades))
        {
            (canArmour, canWeapon) = liveTrades;
        }
        else
        {
            (canArmour, canWeapon) = CheckNpcMerchantTrades(npc.RecordId, context.Data);
        }

        if (!canArmour && !canWeapon) yield break;

        if (canArmour)
        {
            yield return new UiDialogueReply(locale.Get("artisan.armour"), () =>
            {
                ctx.Leave();
                session.OpenFor(npc, player, ArtisanTrade.Armour, ActivePanelTab.Catalog, canArmour, canWeapon);
                context.Interface.OpenWindow(BlacksmithPanelSession.PanelId);
            });
        }

        if (canWeapon)
        {
            yield return new UiDialogueReply(locale.Get("artisan.weapon"), () =>
            {
                ctx.Leave();
                session.OpenFor(npc, player, ArtisanTrade.Weapon, ActivePanelTab.Catalog, canArmour, canWeapon);
                context.Interface.OpenWindow(BlacksmithPanelSession.PanelId);
            });
        }

        var primaryTrade = canArmour ? ArtisanTrade.Armour : ArtisanTrade.Weapon;
        yield return new UiDialogueReply(locale.Get("artisan.track"), () =>
        {
            ctx.Leave();
            session.OpenFor(npc, player, primaryTrade, ActivePanelTab.Orders, canArmour, canWeapon);
            context.Interface.OpenWindow(BlacksmithPanelSession.PanelId);
        });

        if (sys is not null && sys.UiState.Summary.SuspendedWorkshops > 0)
        {
            yield return new UiDialogueReply(locale.Get("import.artisan.open"), () =>
            {
                ctx.Leave();
                session.OpenFor(npc, player, primaryTrade, ActivePanelTab.Imported, canArmour, canWeapon);
                context.Interface.OpenWindow(BlacksmithPanelSession.PanelId);
            });
        }
    }

    static (bool Armour, bool Weapon) CheckNpcMerchantTrades(string charRecordId, Meitou.Data.GameDatabase db)
    {
        if (string.IsNullOrEmpty(charRecordId)) return (false, false);

        bool armour = false;
        bool weapon = false;

        foreach (var sq in db.OfType(FcsRecordType.SquadTemplate))
        {
            bool hasChar = sq.GetReferences("leader").Any(r => r.TargetStringId == charRecordId)
                || sq.GetReferences("squad").Any(r => r.TargetStringId == charRecordId);
            if (!hasChar) continue;

            foreach (var vlRef in sq.GetReferences("vendors"))
            {
                if (db.Find(vlRef.TargetStringId) is not { Type: FcsRecordType.VendorList } vlRec) continue;
                var vl = VendorList.From(db, vlRec);
                foreach (var entry in vl.Entries)
                {
                    if (entry.Type == FcsRecordType.Armour) armour = true;
                    else if (entry.Type == FcsRecordType.Weapon) weapon = true;
                    if (armour && weapon) return (true, true);
                }
            }
        }

        return (armour, weapon);
    }
}

/// <summary>
/// Large, crisp native GPU Meitou panel styled faithfully after RE_Kenshi Blacksmith Orders.
/// </summary>
public sealed class BlacksmithPanelRenderer(
    ModContext context,
    ModLocale locale,
    BlacksmithSettings settings,
    BlacksmithPanelSession session,
    CatalogCache catalog,
    ItemIconBridge icons,
    Func<OrderSystem?> getSystem)
{
    public const float PanelWidth = 1280f;
    public const float PanelHeight = 800f;

    static readonly Vector4 ColBgDark = new(0.055f, 0.047f, 0.039f, 0.98f);
    static readonly Vector4 ColCardDark = new(0.078f, 0.068f, 0.055f, 0.90f);
    static readonly Vector4 ColWellDark = new(0.045f, 0.039f, 0.031f, 0.96f);
    static readonly Vector4 ColBrass = new(0.79f, 0.64f, 0.35f, 1f);
    static readonly Vector4 ColBrassDim = new(0.45f, 0.37f, 0.23f, 0.95f);
    static readonly Vector4 ColBrassRule = new(0.32f, 0.26f, 0.16f, 0.85f);
    static readonly Vector4 ColGoldFill = new(0.74f, 0.56f, 0.26f, 0.96f);
    static readonly Vector4 ColGoldHighlight = new(0.88f, 0.70f, 0.36f, 1f);
    static readonly Vector4 ColGoldText = new(0.89f, 0.71f, 0.39f, 1f);
    static readonly Vector4 ColIvory = new(0.94f, 0.90f, 0.82f, 1f);
    static readonly Vector4 ColMuted = new(0.72f, 0.65f, 0.52f, 1f);
    static readonly Vector4 ColInkDark = new(0.09f, 0.07f, 0.04f, 1f);
    static readonly Vector4 ColGood = new(0.42f, 0.79f, 0.44f, 1f);
    static readonly Vector4 ColGoodDark = new(0.18f, 0.46f, 0.22f, 1f);
    static readonly Vector4 ColBad = new(0.86f, 0.34f, 0.29f, 1f);
    static readonly Vector4 ColSurfaceTint = new(0.92f, 0.89f, 0.84f, 0.96f);
    static readonly Vector4 ColTransparent = Vector4.Zero;

    public void Draw(MeitouHudContext ctx, IMeitouCanvas ui, UiRect rect)
    {
        float s = ui.Scale;

        ui.Fill(rect, ColBgDark, 0f);
        ui.Image("gui/surface.png", rect, ColSurfaceTint);
        ui.Fill(rect, new Vector4(0.04f, 0.03f, 0.02f, 0.28f), 0f, ColBrass, 1.5f);

        var inner = new UiRect(rect.X + 5f * s, rect.Y + 5f * s, rect.Width - 10f * s, rect.Height - 10f * s);
        ui.Fill(inner, ColTransparent, 0f, ColBrassDim, 1f);

        var net = ctx.Snapshot.Extra<OrderNetworkSnapshot>();
        var sys = getSystem();
        UiOrderState? state = null;
        ServerOrderRules rules;

        if (net is not null && net.ForFaction(session.BuyerFactionIndex) is { } fSnap)
        {
            var armCat = catalog.BuildEntriesFromIds(net.Version, fSnap.FactionIndex, fSnap.ResearchVersion, ArtisanTrade.Armour, fSnap.UnlockedArmourIds);
            var wepCat = catalog.BuildEntriesFromIds(net.Version, fSnap.FactionIndex, fSnap.ResearchVersion, ArtisanTrade.Weapon, fSnap.UnlockedWeaponIds);
            state = new UiOrderState(
                net.GameHours,
                armCat,
                wepCat,
                net.SquadTrades,
                fSnap.ActiveOrders,
                fSnap.HistoryOrders,
                fSnap.ImportedWorkshops,
                fSnap.Summary,
                fSnap.PlayerCats,
                net.Version);
            rules = net.Rules;
        }
        else if (sys is not null)
        {
            state = sys.UiState;
            rules = new ServerOrderRules(
                settings.RequireResearchedRecipes,
                settings.PriceMultiplier,
                settings.TimeMultiplier,
                settings.SeriesExtraFactor,
                Math.Clamp(settings.MaxQuantityPerLine, 1, OrderRules.HardMaxQuantity),
                Math.Clamp(settings.ConcurrentOrdersPerArtisan, 1, 20));
        }
        else
        {
            ui.Text(locale.Get("common.text_unavailable"), inner.X + 24f * s, inner.Y + 24f * s, 14f, ColIvory);
            return;
        }

        session.ReconcileWithState(state.Version);
        long displayedCats = Math.Max(0L, state.PlayerCats - session.PendingPaidCats);

        float headerH = 54f * s;
        var headerR = new UiRect(inner.X, inner.Y, inner.Width, headerH);
        DrawHeader(ui, headerR, displayedCats);

        float footerH = 48f * s;
        var footerR = new UiRect(inner.X, inner.Y + inner.Height - footerH, inner.Width, footerH);

        float bodyY = headerR.Y + headerH;
        float bodyH = footerR.Y - bodyY;
        var bodyR = new UiRect(inner.X + 12f * s, bodyY + 10f * s, inner.Width - 24f * s, bodyH - 18f * s);

        switch (session.Tab)
        {
            case ActivePanelTab.Catalog:
                DrawCatalog(ui, bodyR, state, rules);
                break;
            case ActivePanelTab.Basket:
                DrawBasket(ui, bodyR, rules);
                break;
            case ActivePanelTab.Confirm:
                DrawConfirm(ctx, ui, bodyR, state, rules, displayedCats);
                break;
            case ActivePanelTab.Orders:
                DrawOrders(ctx, ui, bodyR, state);
                break;
            case ActivePanelTab.Imported:
                DrawImported(ctx, ui, bodyR, state);
                break;
        }

        DrawFooter(ui, footerR, state);
    }

    void DrawHeader(IMeitouCanvas ui, UiRect r, long displayedCats)
    {
        float s = ui.Scale;
        ui.Fill(r, new Vector4(0.04f, 0.035f, 0.028f, 0.65f), 0f);
        ui.Fill(new UiRect(r.X, r.Y + r.Height - 1f, r.Width, 1.5f * s), ColBrassDim);

        ui.Image("gui/sun.png", new UiRect(r.X + 16f * s, r.Y + 9f * s, 36f * s, 36f * s), ColIvory);

        (string titleKey, string subKey) = session.Tab switch
        {
            ActivePanelTab.Basket => ("artisan.final.cart", "artisan.ui.subtitle.workshop"),
            ActivePanelTab.Confirm => ("artisan.final.confirm", "artisan.subtitle.confirm"),
            ActivePanelTab.Orders => ("artisan.final.orders", "artisan.ui.subtitle.workshop"),
            ActivePanelTab.Imported => ("import.artisan.open", "artisan.ui.subtitle.workshop"),
            _ => ("artisan.final.catalog", "artisan.ui.subtitle.catalog"),
        };

        float tx = r.X + 62f * s;
        ui.Text(locale.Get(titleKey), tx, r.Y + 6f * s, 21f, ColIvory);
        ui.Text(locale.Get(subKey), tx, r.Y + 32f * s, 10.5f, ColGoldText, uppercase: true);

        string catsText = $"{displayedCats:N0} {locale.Get("artisan.currency")}";
        float catsW = ui.MeasureText(catsText, 14f);
        float rightEdge = r.X + r.Width - 18f * s;
        ui.Image("gui/icon_coins.png", new UiRect(rightEdge - catsW - 28f * s, r.Y + 17f * s, 18f * s, 18f * s), ColGoldText);
        ui.Text(catsText, rightEdge - catsW, r.Y + 17f * s, 14f, ColGoldText);
    }

    void DrawFooter(IMeitouCanvas ui, UiRect r, UiOrderState state)
    {
        float s = ui.Scale;
        ui.Fill(r, new Vector4(0.04f, 0.035f, 0.028f, 0.68f), 0f);
        ui.Fill(new UiRect(r.X, r.Y, r.Width, 1.5f * s), ColBrassDim);

        ui.Image("gui/sun.png", new UiRect(r.X + 16f * s, r.Y + 8f * s, 30f * s, 30f * s), ColIvory);
        ui.Text(locale.Get("artisan.brand"), r.X + 54f * s, r.Y + 9f * s, 11f, ColIvory, uppercase: true);
        ui.Text(locale.Get("artisan.tagline"), r.X + 54f * s, r.Y + 25f * s, 9f, ColMuted, uppercase: true);

        float btnH = 32f * s;
        float by = r.Y + (r.Height - btnH) * 0.5f;
        float rightX = r.X + r.Width - 16f * s;

        if (session.Tab == ActivePanelTab.Orders)
        {
            float closeW = 124f * s;
            if (StyledButton(ui, "ft_close", new UiRect(rightX - closeW, by, closeW, btnH), locale.Get("artisan.close")))
                context.Interface.CloseWindow(BlacksmithPanelSession.PanelId);
            rightX -= closeW + 10f * s;

            float catW = 180f * s;
            if (StyledButton(ui, "ft_catalog", new UiRect(rightX - catW, by, catW, btnH), locale.Get("artisan.catalog")))
                session.SwitchTab(ActivePanelTab.Catalog);
            rightX -= catW + 10f * s;

            if (state.Summary.SuspendedWorkshops > 0)
            {
                float impW = 180f * s;
                if (StyledButton(ui, "ft_import", new UiRect(rightX - impW, by, impW, btnH),
                    $"{locale.Get("import.artisan.open")} ({state.Summary.SuspendedWorkshops})"))
                    session.SwitchTab(ActivePanelTab.Imported);
            }
            return;
        }

        string ordersCaption = state.Summary.ReadyOrders > 0
            ? $"{locale.Get("artisan.orders")} ({state.Summary.ReadyOrders}!)"
            : locale.Get("artisan.orders");
        float ordersW = 184f * s;
        if (StyledButton(ui, "ft_orders", new UiRect(rightX - ordersW, by, ordersW, btnH), ordersCaption, gold: true))
            session.SwitchTab(ActivePanelTab.Orders);
        rightX -= ordersW + 10f * s;

        if (session.Tab != ActivePanelTab.Catalog)
        {
            float catW = 170f * s;
            if (StyledButton(ui, "ft_catalog", new UiRect(rightX - catW, by, catW, btnH), locale.Get("artisan.catalog")))
                session.SwitchTab(ActivePanelTab.Catalog);
            rightX -= catW + 10f * s;
        }

        if (state.Summary.SuspendedWorkshops > 0 && session.Tab != ActivePanelTab.Imported)
        {
            float impW = 180f * s;
            if (StyledButton(ui, "ft_import", new UiRect(rightX - impW, by, impW, btnH),
                $"{locale.Get("import.artisan.open")} ({state.Summary.SuspendedWorkshops})"))
                session.SwitchTab(ActivePanelTab.Imported);
        }
    }

    void DrawCatalog(IMeitouCanvas ui, UiRect area, UiOrderState state, ServerOrderRules rules)
    {
        float s = ui.Scale;

        float sideW = 224f * s;
        var sideR = new UiRect(area.X, area.Y, sideW, area.Height);
        ui.Fill(sideR, ColCardDark, 0f, ColBrassRule, 1f);

        ui.Image("gui/icon_anvil.png", new UiRect(sideR.X + 14f * s, sideR.Y + 14f * s, 34f * s, 34f * s), ColGoldText);
        string tradeLabel = session.Trade == ArtisanTrade.Weapon
            ? locale.Get("artisan.trade.weapon")
            : locale.Get("artisan.trade.armour");
        ui.Text(tradeLabel, sideR.X + 56f * s, sideR.Y + 14f * s, 13.5f, ColIvory, uppercase: true);
        ui.Text(ui.FitText(session.ArtisanName, sideW - 64f * s, 11f), sideR.X + 56f * s, sideR.Y + 33f * s, 11f, ColMuted);

        float catY = sideR.Y + 60f * s;
        if (session.Trade == ArtisanTrade.Armour)
        {
            (int Cat, string Icon)[] cats =
            [
                (0, "gui/icon_grid.png"),
                (2, "gui/icon_body.png"),
                (4, "gui/icon_legs.png"),
                (1, "gui/icon_helmet.png"),
                (7, "gui/icon_gloves.png"),
                (5, "gui/icon_boots.png"),
                (3, "gui/icon_shirt.png"),
                (8, "gui/icon_bag.png"),
                (6, "gui/icon_diamond.png"),
            ];

            float cBtnH = 26f * s;
            float cGap = 3f * s;
            foreach (var (cat, icon) in cats)
            {
                bool active = session.ArmourCategoryFilter == cat;
                var cRect = new UiRect(sideR.X + 12f * s, catY, sideW - 24f * s, cBtnH);
                if (StyledButton(ui, $"cat_{cat}", cRect, locale.CategoryName(cat), gold: active, icon: icon, alignLeft: true))
                {
                    session.ArmourCategoryFilter = cat;
                    session.CatalogPage = 0;
                    session.OpenDropdownRecordId = null;
                }
                catY += cBtnH + cGap;
            }
        }
        else
        {
            var allBtnR = new UiRect(sideR.X + 12f * s, catY, sideW - 24f * s, 30f * s);
            StyledButton(ui, "cat_all_w", allBtnR, locale.CategoryName(0), gold: true, icon: "gui/icon_grid.png", alignLeft: true);
            catY += 40f * s;

            var artR = new UiRect(sideR.X + 14f * s, catY, sideW - 28f * s, 260f * s);
            ui.Image("gui/workshop.png", artR, new Vector4(1f, 0.96f, 0.88f, 0.92f));
            ui.Fill(artR, ColTransparent, 0f, ColBrassDim, 1f);
            catY += 268f * s;
        }

        float spaceLeft = sideR.Y + sideR.Height - catY - 36f * s;
        if (session.Trade == ArtisanTrade.Armour && spaceLeft >= 90f * s)
        {
            float artH = Math.Min(160f * s, spaceLeft - 10f * s);
            var artR = new UiRect(sideR.X + 14f * s, catY + 6f * s, sideW - 28f * s, artH);
            ui.Image("gui/workshop.png", artR, new Vector4(1f, 0.96f, 0.88f, 0.88f));
            ui.Fill(artR, ColTransparent, 0f, ColBrassRule, 1f);
        }

        ui.Text(ui.FitText(locale.Get("artisan.ui.flavour"), sideW - 22f * s, 10f),
            sideR.X + 12f * s, sideR.Y + sideR.Height - 24f * s, 10f, ColMuted);

        float mainX = sideR.X + sideW + 14f * s;
        float mainW = area.Width - sideW - 14f * s;
        float y = area.Y;

        float topH = 42f * s;
        float searchW = mainW - 236f * s;
        DrawSearchBox(ui, new UiRect(mainX, y, searchW, topH));

        var basketR = new UiRect(mainX + mainW - 222f * s, y, 222f * s, topH);
        string bLine = $"{locale.Get("artisan.basket")} ({session.BasketUnits})";
        string bTotal = $"{session.BasketTotal(rules.PriceMultiplier):N0} {locale.Get("artisan.currency")}";
        if (StyledBasketPill(ui, "open_basket", basketR, bLine, bTotal))
            session.SwitchTab(ActivePanelTab.Basket);

        y += topH + 10f * s;

        float pagerH = 34f * s;
        float tableH = area.Y + area.Height - y - pagerH - 8f * s;
        var tableR = new UiRect(mainX, y, mainW, tableH);
        ui.Fill(tableR, ColCardDark, 0f, ColBrassDim, 1f);

        float thH = 28f * s;
        ui.Fill(new UiRect(tableR.X, tableR.Y, tableR.Width, thH), new Vector4(0.04f, 0.035f, 0.028f, 0.85f));
        ui.Fill(new UiRect(tableR.X, tableR.Y + thH - 1f, tableR.Width, 1f), ColBrassDim);

        float colItemX = tableR.X + 14f * s;
        float colQualX = tableR.X + 416f * s;
        float colPriceX = tableR.X + 624f * s;
        float colQtyX = tableR.X + 732f * s;
        float colActX = tableR.X + 854f * s;

        ui.Text(ui.FitText(locale.Get("artisan.object"), 390f * s, 10f, uppercase: true), colItemX, tableR.Y + 8f * s, 10f, ColGoldText, uppercase: true);
        ui.Text(ui.FitText(locale.Get("artisan.available_quality"), 190f * s, 10f, uppercase: true), colQualX, tableR.Y + 8f * s, 10f, ColGoldText, uppercase: true);
        ui.Text(ui.FitText(locale.Get("artisan.price"), 98f * s, 10f, uppercase: true), colPriceX, tableR.Y + 8f * s, 10f, ColGoldText, uppercase: true);
        ui.Text(ui.FitText(locale.Get("artisan.quantity"), 110f * s, 10f, uppercase: true), colQtyX, tableR.Y + 8f * s, 10f, ColGoldText, uppercase: true);
        ui.Text(ui.FitText(locale.Get("artisan.actions"), 100f * s, 10f, uppercase: true), colActX, tableR.Y + 8f * s, 10f, ColGoldText, uppercase: true);

        var allEntries = session.Trade == ArtisanTrade.Weapon ? state.WeaponCatalog : state.ArmourCatalog;
        var filtered = session.GetFilteredCatalog(state.Version, allEntries);

        float listY = tableR.Y + thH;
        float listH = tableR.Height - thH;

        if (filtered.Count == 0)
        {
            ui.Image("gui/icon_anvil.png", new UiRect(tableR.X + tableR.Width * 0.5f - 20f * s, listY + 90f * s, 40f * s, 40f * s), ColGoldText);
            string emptyTitle = locale.Get("artisan.empty_catalog_title");
            ui.Text(emptyTitle, tableR.X + (tableR.Width - ui.MeasureText(emptyTitle, 14f)) * 0.5f, listY + 140f * s, 14f, ColIvory);
            string emptyBody = locale.Get("artisan.empty_catalog");
            ui.Text(emptyBody, tableR.X + (tableR.Width - ui.MeasureText(emptyBody, 12f)) * 0.5f, listY + 164f * s, 12f, ColMuted);
            return;
        }

        int pageSize = Math.Clamp(settings.PageSize, 5, 100);
        int totalPages = Math.Max(1, (filtered.Count + pageSize - 1) / pageSize);
        session.CatalogPage = Math.Clamp(session.CatalogPage, 0, totalPages - 1);
        int startIdx = session.CatalogPage * pageSize;
        int endIdx = Math.Min(filtered.Count, startIdx + pageSize);

        float rowH = 108f * s;
        var listRect = new UiRect(tableR.X + 1f, listY, tableR.Width - 2f, listH - 1f);
        bool ddIsOpen = session.OpenDropdownRecordId is not null;

        // When dropdown is open, pass non-scrollable height on a frozen clip well so KitInput.Scroll
        // does NOT eat PendingWheel — letting the floating quality dropdown consume 100% of scroll wheel!
        float scroll;
        if (ddIsOpen)
        {
            ui.BeginScrollWell("catalog_list_frozen", listRect, listRect.Height);
            scroll = session.FrozenCatalogScroll;
        }
        else
        {
            scroll = ui.BeginScrollWell("catalog_list", listRect, (endIdx - startIdx) * rowH + 8f * s);
            session.FrozenCatalogScroll = scroll;
        }

        float ry = listY + 2f * s - scroll;

        CatalogEntry? dropdownEntry = null;
        int dropdownGradeCount = 0;

        int maxQty = Math.Clamp(rules.MaxQuantityPerLine, 1, OrderRules.HardMaxQuantity);
        for (int i = startIdx; i < endIdx; i++)
        {
            var entry = filtered[i];
            int gradeCount = session.Trade == ArtisanTrade.Weapon ? catalog.WeaponGrades.Count : OrderRules.ArmourGrades.Length;
            if (gradeCount <= 0) continue;

            int gIdx = session.GetRowGrade(entry.RecordId, gradeCount);
            int qty = session.GetRowQty(entry.RecordId, maxQty);

            int armourQ = session.Trade == ArtisanTrade.Armour ? OrderRules.ArmourGrades[gIdx] : 0;
            WeaponGradeOption? wg = session.Trade == ArtisanTrade.Weapon ? catalog.WeaponGrades[gIdx] : null;
            string qualLabel = session.Trade == ArtisanTrade.Weapon
                ? wg!.ModelName
                : locale.GradeName(gIdx);

            int baseVal = catalog.ComputeBaseValue(entry.RecordId, entry.IsWeapon, armourQ, wg?.ManufacturerId ?? "", wg?.Level ?? 0);
            int unitPrice = OrderRules.UnitPrice(baseVal, rules.PriceMultiplier);
            string durHint = OrderRules.FormatDuration(
                OrderRules.SeriesDurationHours(baseVal, qty, rules.TimeMultiplier, rules.SeriesExtraFactor, maxQty),
                locale.Get("artisan.hours"), locale.Get("artisan.minutes"), locale.Get("artisan.days"));

            // Box-free large 164x94 item image (weapons full view, armours un-squished to inventory footprint).
            var iconBox = new UiRect(colItemX, ry + 7f * s, 164f * s, 94f * s);
            string matId = entry.IsWeapon ? (wg?.ModelId ?? "") : "";
            DrawItemIcon(ui, entry.RecordId, entry.IsWeapon ? "gui/icon_anvil.png" : CategoryIcon(entry.Category), iconBox, matId, isWeapon: entry.IsWeapon);
            ui.Text(ui.FitText(entry.Name, 224f * s, 13f), colItemX + 174f * s, ry + 45f * s, 13f, ColIvory);

            float qBoxY = ry + 39f * s;
            float qBoxH = 30f * s;
            var ddBtnR = new UiRect(colQualX, qBoxY, 192f * s, qBoxH);
            bool ddThisOpen = session.OpenDropdownRecordId == entry.RecordId;
            if (StyledDropdownButton(ui, $"qdd_{entry.RecordId}", ddBtnR, qualLabel, ddThisOpen,
                session.Trade == ArtisanTrade.Weapon ? wg!.DisplayLabel : $"{qualLabel} ({armourQ})", blockClick: ddIsOpen && !ddThisOpen))
            {
                session.SearchFocused = false;
                session.OpenDropdownRecordId = ddThisOpen ? null : entry.RecordId;
                session.OpenDropdownAnchor = ddBtnR;
            }

            if (ddThisOpen)
            {
                dropdownEntry = entry;
                dropdownGradeCount = gradeCount;
                session.OpenDropdownAnchor = ddBtnR;
            }

            ui.Text($"{unitPrice:N0} {locale.Get("artisan.currency")}", colPriceX, ry + 38f * s, 12.5f, ColGoldText);
            ui.Text($"{baseVal:N0}", colPriceX, ry + 57f * s, 10f, ColMuted);

            if (StyledButton(ui, $"qd_{entry.RecordId}", new UiRect(colQtyX, qBoxY, 26f * s, qBoxH), "-", blockClick: ddIsOpen))
                session.SetRowQty(entry.RecordId, qty - 1, maxQty);
            var qValR = new UiRect(colQtyX + 28f * s, qBoxY, 38f * s, qBoxH);
            ui.Fill(qValR, ColWellDark, 0f, ColBrassDim, 1f);
            string qStr = qty.ToString();
            ui.Text(qStr, qValR.X + (qValR.Width - ui.MeasureText(qStr, 12f)) * 0.5f, qBoxY + 8f * s, 12f, ColIvory);
            if (StyledButton(ui, $"qi_{entry.RecordId}", new UiRect(colQtyX + 68f * s, qBoxY, 26f * s, qBoxH), "+", blockClick: ddIsOpen))
                session.SetRowQty(entry.RecordId, qty + 1, maxQty);

            var addR = new UiRect(colActX, qBoxY, tableR.X + tableR.Width - colActX - 12f * s, qBoxH);
            if (StyledButton(ui, $"add_{entry.RecordId}", addR, locale.Get("artisan.add"), icon: "gui/icon_cart.png", iconTint: ColGoldText, blockClick: ddIsOpen, tooltip: $"{locale.Get("artisan.duration")} {durHint}"))
            {
                session.OpenDropdownRecordId = null;
                AddToBasket(entry, armourQ, wg, baseVal, qualLabel, qty, maxQty);
            }

            ui.Fill(new UiRect(tableR.X + 10f * s, ry + rowH - 1f, tableR.Width - 20f * s, 1f), ColBrassRule);
            ry += rowH;
        }

        ui.EndScrollWell();

        DrawPager(ui, "cat_pg", mainX, tableR.Y + tableR.Height + 8f * s, mainW, pagerH, session.CatalogPage, totalPages, filtered.Count,
            newPage => { session.CatalogPage = newPage; session.OpenDropdownRecordId = null; });

        if (dropdownEntry is not null && dropdownGradeCount > 0)
            DrawQualityDropdownOverlay(ui, area, catalog, dropdownEntry, dropdownGradeCount);
    }

    void DrawSearchBox(IMeitouCanvas ui, UiRect r)
    {
        float s = ui.Scale;
        Vector4 border = session.SearchFocused ? ColGoldHighlight : ColBrassDim;
        ui.Fill(r, ColWellDark, 2f, border, session.SearchFocused ? 1.5f : 1f);
        ui.Image("gui/icon_search.png", new UiRect(r.X + 12f * s, r.Y + 12f * s, 18f * s, 18f * s), session.SearchFocused ? ColGoldText : ColMuted);

        bool hasText = session.SearchQuery.Length > 0;
        string display = hasText
            ? session.SearchQuery + (session.SearchFocused ? "_" : "")
            : (session.SearchFocused ? "_" : locale.Get("artisan.search_hint"));
        Vector4 textCol = hasText || session.SearchFocused ? ColIvory : ColMuted;

        float textMaxW = r.Width - (hasText ? 70f : 44f) * s;
        ui.Text(ui.FitText(display, textMaxW, 12.5f), r.X + 38f * s, r.Y + 13f * s, 12.5f, textCol);

        var hitR = hasText ? new UiRect(r.X, r.Y, r.Width - 36f * s, r.Height) : r;
        if (ui.ImageButton("cat_search_focus", hitR, "gui/icon_diamond.png", tint: ColTransparent, tooltip: locale.Get("artisan.search_hint")) == MeitouClick.Left)
        {
            session.OpenDropdownRecordId = null;
            session.SearchFocused = true;
        }

        if (hasText)
        {
            var clrR = new UiRect(r.X + r.Width - 32f * s, r.Y + 6f * s, 26f * s, r.Height - 12f * s);
            if (StyledButton(ui, "cat_search_clr", clrR, "", icon: "gui/icon_close.png", iconTint: ColMuted))
            {
                session.SearchQuery = "";
                session.CatalogPage = 0;
            }
        }
    }

    void DrawQualityDropdownOverlay(IMeitouCanvas ui, UiRect bounds, CatalogCache catalog, CatalogEntry entry, int gradeCount)
    {
        float s = ui.Scale;
        var anchor = session.OpenDropdownAnchor;
        float optH = 26f * s;
        int visibleMax = Math.Min(gradeCount, 9);
        float boxH = visibleMax * optH + 8f * s;
        float boxW = Math.Max(anchor.Width, session.Trade == ArtisanTrade.Weapon ? 260f * s : anchor.Width);

        float ddY = anchor.Y + anchor.Height + 2f * s;
        if (ddY + boxH > bounds.Y + bounds.Height)
            ddY = Math.Max(bounds.Y, anchor.Y - boxH - 2f * s);

        var ddRect = new UiRect(anchor.X, ddY, boxW, boxH);
        ui.Fill(ddRect, new Vector4(0.03f, 0.025f, 0.02f, 0.99f), 2f, ColGoldHighlight, 1.5f);

        int current = session.GetRowGrade(entry.RecordId, gradeCount);
        var scrollRect = new UiRect(ddRect.X + 2f * s, ddRect.Y + 2f * s, ddRect.Width - 4f * s, ddRect.Height - 4f * s);
        float scroll = ui.BeginScrollWell("qual_dd_scroll", scrollRect, gradeCount * optH + 6f * s);
        float oy = ddRect.Y + 4f * s - scroll;

        for (int idx = 0; idx < gradeCount; idx++)
        {
            string label = session.Trade == ArtisanTrade.Weapon
                ? catalog.WeaponGrades[idx].DisplayLabel
                : $"{locale.GradeName(idx)} ({OrderRules.ArmourGrades[idx]})";

            var optR = new UiRect(ddRect.X + 4f * s, oy, ddRect.Width - 20f * s, optH - 2f * s);
            if (StyledButton(ui, $"dd_opt_{idx}", optR, label, gold: idx == current, alignLeft: true))
            {
                session.SetRowGrade(entry.RecordId, idx);
                session.OpenDropdownRecordId = null;
            }
            oy += optH;
        }

        ui.EndScrollWell();
    }

    void AddToBasket(CatalogEntry entry, int armourQuality, WeaponGradeOption? wg, int baseVal, string qualityLabel, int qty, int maxQty)
    {
        var key = new BasketItemKey(
            entry.RecordId,
            entry.IsWeapon,
            entry.IsWeapon ? 0 : armourQuality,
            wg?.ManufacturerId ?? "",
            wg?.ModelId ?? "",
            wg?.Level ?? 0);

        maxQty = Math.Clamp(maxQty, 1, OrderRules.HardMaxQuantity);
        var existing = session.Basket.FirstOrDefault(l => l.Key == key);
        if (existing is not null)
        {
            existing.Quantity = Math.Min(maxQty, existing.Quantity + qty);
            return;
        }

        session.Basket.Add(new BasketLine
        {
            Key = key,
            Name = entry.Name,
            QualityLabel = qualityLabel,
            BaseValue = baseVal,
            Quantity = Math.Clamp(qty, OrderRules.MinQuantity, maxQty),
        });
    }

    void DrawBasket(IMeitouCanvas ui, UiRect area, ServerOrderRules rules)
    {
        float s = ui.Scale;
        float leftW = area.Width * 0.69f;
        float gap = 14f * s;

        var leftCard = new UiRect(area.X, area.Y, leftW, area.Height);
        ui.Fill(leftCard, ColCardDark, 0f, ColBrassDim, 1f);

        var rightCard = new UiRect(leftCard.X + leftW + gap, area.Y, area.Width - leftW - gap, area.Height);
        ui.Fill(rightCard, ColCardDark, 0f, ColBrassDim, 1f);

        if (session.Basket.Count == 0)
        {
            ui.Image("gui/icon_cart.png", new UiRect(leftCard.X + leftCard.Width * 0.5f - 24f * s, leftCard.Y + 170f * s, 48f * s, 48f * s), ColBrassDim);
            string emptyTitle = locale.Get("artisan.empty_cart_title");
            ui.Text(emptyTitle, leftCard.X + (leftCard.Width - ui.MeasureText(emptyTitle, 15f)) * 0.5f, leftCard.Y + 230f * s, 15f, ColGoldText);
            string emptyHelp = locale.Get("artisan.empty_cart_help");
            ui.Text(emptyHelp, leftCard.X + (leftCard.Width - ui.MeasureText(emptyHelp, 12.5f)) * 0.5f, leftCard.Y + 258f * s, 12.5f, ColMuted);
        }
        else
        {
            float thH = 28f * s;
            ui.Fill(new UiRect(leftCard.X, leftCard.Y, leftCard.Width, thH), new Vector4(0.04f, 0.035f, 0.028f, 0.85f));
            ui.Fill(new UiRect(leftCard.X, leftCard.Y + thH - 1f, leftCard.Width, 1f), ColBrassDim);

            ui.Text(locale.Get("artisan.object"), leftCard.X + 14f * s, leftCard.Y + 8f * s, 10f, ColGoldText, uppercase: true);
            ui.Text(locale.Get("artisan.quality"), leftCard.X + 296f * s, leftCard.Y + 8f * s, 10f, ColGoldText, uppercase: true);
            ui.Text(locale.Get("artisan.quantity"), leftCard.X + 420f * s, leftCard.Y + 8f * s, 10f, ColGoldText, uppercase: true);
            ui.Text(locale.Get("artisan.unit_price"), leftCard.X + 516f * s, leftCard.Y + 8f * s, 10f, ColGoldText, uppercase: true);
            ui.Text(locale.Get("artisan.subtotal"), leftCard.X + 604f * s, leftCard.Y + 8f * s, 10f, ColGoldText, uppercase: true);
            ui.Text(locale.Get("artisan.unit_time"), leftCard.X + 698f * s, leftCard.Y + 8f * s, 10f, ColGoldText, uppercase: true);

            float botH = 48f * s;
            float listY = leftCard.Y + thH;
            float listH = leftCard.Height - thH - botH;
            float rowH = 98f * s;
            float scroll = ui.BeginScrollWell("basket_list", new UiRect(leftCard.X + 1f, listY, leftCard.Width - 2f, listH), session.Basket.Count * rowH + 8f * s);
            float ry = listY + 2f * s - scroll;

            int maxQty = Math.Clamp(rules.MaxQuantityPerLine, 1, OrderRules.HardMaxQuantity);
            for (int i = 0; i < session.Basket.Count; i++)
            {
                var line = session.Basket[i];
                var iconBox = new UiRect(leftCard.X + 12f * s, ry + 6f * s, 142f * s, 84f * s);
                DrawItemIcon(ui, line.Key.RecordId, line.Key.IsWeapon ? "gui/icon_anvil.png" : "gui/icon_body.png", iconBox, line.Key.ModelId, isWeapon: line.Key.IsWeapon);

                ui.Text(ui.FitText(line.Name, 128f * s, 12f), leftCard.X + 162f * s, ry + 40f * s, 12f, ColIvory);
                ui.Text(ui.FitText(line.QualityLabel, 118f * s, 11f), leftCard.X + 296f * s, ry + 41f * s, 11f, ColMuted);

                if (StyledButton(ui, $"b_dec_{i}", new UiRect(leftCard.X + 420f * s, ry + 35f * s, 24f * s, 26f * s), "-"))
                {
                    if (line.Quantity > 1) line.Quantity--;
                    else { session.Basket.RemoveAt(i); i--; continue; }
                }
                string qText = line.Quantity.ToString();
                ui.Text(qText, leftCard.X + 452f * s, ry + 40f * s, 12f, ColIvory);
                if (StyledButton(ui, $"b_inc_{i}", new UiRect(leftCard.X + 474f * s, ry + 35f * s, 24f * s, 26f * s), "+"))
                    line.Quantity = Math.Min(maxQty, line.Quantity + 1);

                ui.Text($"{line.UnitPrice(rules.PriceMultiplier):N0}", leftCard.X + 516f * s, ry + 40f * s, 11.5f, ColIvory);
                ui.Text($"{line.TotalPrice(rules.PriceMultiplier):N0}", leftCard.X + 604f * s, ry + 40f * s, 12f, ColGoldText);

                string lineDur = OrderRules.FormatDuration(
                    line.DurationHours(rules.TimeMultiplier, rules.SeriesExtraFactor, maxQty),
                    locale.Get("artisan.hours"), locale.Get("artisan.minutes"), locale.Get("artisan.days"));
                ui.Text(lineDur, leftCard.X + 698f * s, ry + 40f * s, 11.5f, ColMuted);

                if (StyledButton(ui, $"b_rm_{i}", new UiRect(leftCard.X + leftCard.Width - 42f * s, ry + 34f * s, 28f * s, 28f * s), "", icon: "gui/icon_trash.png", danger: true, tooltip: locale.Get("artisan.remove")))
                {
                    session.Basket.RemoveAt(i);
                    i--;
                    continue;
                }

                ui.Fill(new UiRect(leftCard.X + 10f * s, ry + rowH - 1f, leftCard.Width - 20f * s, 1f), ColBrassRule);
                ry += rowH;
            }
            ui.EndScrollWell();

            float by = leftCard.Y + leftCard.Height - botH;
            ui.Fill(new UiRect(leftCard.X, by, leftCard.Width, 1f), ColBrassDim);
            ui.Text(ui.FitText(locale.Get("artisan.info.queue_short"), leftCard.Width - 180f * s, 11f), leftCard.X + 14f * s, by + 16f * s, 11f, ColMuted);
            if (StyledButton(ui, "b_clear", new UiRect(leftCard.X + leftCard.Width - 160f * s, by + 8f * s, 146f * s, 32f * s), locale.Get("artisan.clear"), icon: "gui/icon_trash.png", danger: true))
                session.Basket.Clear();
        }

        ui.Text(locale.Get("artisan.summary"), rightCard.X + 16f * s, rightCard.Y + 14f * s, 13f, ColGoldText, uppercase: true);
        ui.Fill(new UiRect(rightCard.X + 16f * s, rightCard.Y + 38f * s, rightCard.Width - 32f * s, 1f), ColBrassDim);

        int maxQtySum = Math.Clamp(rules.MaxQuantityPerLine, 1, OrderRules.HardMaxQuantity);
        long total = session.BasketTotal(rules.PriceMultiplier);
        long baseSum = session.BasketBaseTotal;
        long serviceFee = total - baseSum;
        string durText = OrderRules.FormatDuration(
            session.BasketHours(rules.TimeMultiplier, rules.SeriesExtraFactor, maxQtySum),
            locale.Get("artisan.hours"), locale.Get("artisan.minutes"), locale.Get("artisan.days"));
        int markupPct = (int)Math.Round((rules.PriceMultiplier - 1.0) * 100.0);
        string serviceLabel = markupPct >= 0 ? $"Service (+{markupPct}%)" : $"Service ({markupPct}%)";

        float sy = rightCard.Y + 54f * s;
        float valX = rightCard.X + rightCard.Width - 16f * s;

        DrawSummaryRow(ui, rightCard.X + 16f * s, valX, sy, locale.Get("artisan.count"), session.BasketUnits.ToString(), ColIvory);
        sy += 32f * s;
        DrawSummaryRow(ui, rightCard.X + 16f * s, valX, sy, locale.Get("artisan.base"), $"{baseSum:N0} {locale.Get("artisan.currency")}", ColIvory);
        sy += 32f * s;
        DrawSummaryRow(ui, rightCard.X + 16f * s, valX, sy, serviceLabel, $"{serviceFee:N0} {locale.Get("artisan.currency")}", ColIvory);
        sy += 40f * s;

        ui.Fill(new UiRect(rightCard.X + 16f * s, sy - 8f * s, rightCard.Width - 32f * s, 1f), ColBrassDim);
        ui.Text(locale.Get("artisan.total"), rightCard.X + 16f * s, sy + 6f * s, 14f, ColIvory);
        string totStr = $"{total:N0} {locale.Get("artisan.currency")}";
        ui.Text(totStr, valX - ui.MeasureText(totStr, 17f), sy + 3f * s, 17f, ColGoldText);
        sy += 44f * s;

        ui.Text(locale.Get("artisan.duration"), rightCard.X + 16f * s, sy + 6f * s, 14f, ColIvory);
        ui.Text(durText, valX - ui.MeasureText(durText, 17f), sy + 3f * s, 17f, ColGoldText);

        float btnW = rightCard.Width - 32f * s;
        float btnX = rightCard.X + 16f * s;
        if (StyledButton(ui, "b_review", new UiRect(btnX, rightCard.Y + rightCard.Height - 96f * s, btnW, 40f * s), locale.Get("artisan.review"), gold: true, disabled: session.Basket.Count == 0))
            session.SwitchTab(ActivePanelTab.Confirm);
        if (StyledButton(ui, "b_back_cat", new UiRect(btnX, rightCard.Y + rightCard.Height - 46f * s, btnW, 34f * s), locale.Get("artisan.catalog")))
            session.SwitchTab(ActivePanelTab.Catalog);
    }

    static void DrawSummaryRow(IMeitouCanvas ui, float x, float rightX, float y, string label, string value, Vector4 valCol)
    {
        ui.Text(label, x, y, 12.5f, ColMuted);
        ui.Text(value, rightX - ui.MeasureText(value, 12.5f), y, 12.5f, valCol);
    }

    void DrawConfirm(MeitouHudContext ctx, IMeitouCanvas ui, UiRect area, UiOrderState state, ServerOrderRules rules, long displayedCats)
    {
        float s = ui.Scale;
        if (session.Basket.Count == 0)
        {
            ui.Text(locale.Get("artisan.empty_cart_title"), area.X + 18f * s, area.Y + 24f * s, 14f, ColGoldText);
            ui.Text(locale.Get("artisan.empty_cart_help"), area.X + 18f * s, area.Y + 48f * s, 12.5f, ColMuted);
            return;
        }

        float bottomBarH = 52f * s;
        float cardsH = area.Height - bottomBarH - 10f * s;
        float leftW = area.Width * 0.57f;
        float gap = 14f * s;

        var leftCard = new UiRect(area.X, area.Y, leftW, cardsH);
        ui.Fill(leftCard, ColCardDark, 0f, ColBrassDim, 1f);
        ui.Text(locale.Get("artisan.summary"), leftCard.X + 16f * s, leftCard.Y + 14f * s, 13f, ColGoldText, uppercase: true);
        ui.Fill(new UiRect(leftCard.X + 16f * s, leftCard.Y + 38f * s, leftCard.Width - 32f * s, 1f), ColBrassDim);

        float linesY = leftCard.Y + 46f * s;
        float linesH = 216f * s;
        var linesBox = new UiRect(leftCard.X + 16f * s, linesY, leftCard.Width - 32f * s, linesH);
        ui.Fill(linesBox, ColWellDark, 0f, ColBrassRule, 1f);

        float scroll = ui.BeginScrollWell("conf_lines", linesBox, session.Basket.Count * 76f * s + 6f * s);
        float ly = linesY + 4f * s - scroll;
        foreach (var l in session.Basket)
        {
            var iconBox = new UiRect(linesBox.X + 8f * s, ly + 4f * s, 116f * s, 66f * s);
            DrawItemIcon(ui, l.Key.RecordId, l.Key.IsWeapon ? "gui/icon_anvil.png" : "gui/icon_body.png", iconBox, l.Key.ModelId, isWeapon: l.Key.IsWeapon);

            ui.Text(ui.FitText(l.Name, 180f * s, 12f), linesBox.X + 132f * s, ly + 28f * s, 12f, ColIvory);
            ui.Text(ui.FitText(l.QualityLabel, 136f * s, 11f), linesBox.X + 318f * s, ly + 29f * s, 11f, ColMuted);
            ui.Text($"x{l.Quantity}", linesBox.X + 460f * s, ly + 28f * s, 12f, ColIvory);
            ui.Text($"{l.TotalPrice(rules.PriceMultiplier):N0} {locale.Get("artisan.currency")}", linesBox.X + 502f * s, ly + 28f * s, 12f, ColGoldText);
            ui.Fill(new UiRect(linesBox.X + 8f * s, ly + 73f * s, linesBox.Width - 16f * s, 1f), ColBrassRule);
            ly += 76f * s;
        }
        ui.EndScrollWell();

        int maxQtyConf = Math.Clamp(rules.MaxQuantityPerLine, 1, OrderRules.HardMaxQuantity);
        long total = session.BasketTotal(rules.PriceMultiplier);
        long baseSum = session.BasketBaseTotal;
        long serviceFee = total - baseSum;
        bool canAfford = displayedCats >= total;
        string durText = OrderRules.FormatDuration(
            session.BasketHours(rules.TimeMultiplier, rules.SeriesExtraFactor, maxQtyConf),
            locale.Get("artisan.hours"), locale.Get("artisan.minutes"), locale.Get("artisan.days"));

        float sy = linesY + linesH + 26f * s;
        ui.Text(locale.Get("artisan.total_quantity"), leftCard.X + 20f * s, sy, 14f, ColIvory);
        ui.Text(session.BasketUnits.ToString(), leftCard.X + leftCard.Width * 0.56f, sy, 15f, ColIvory);
        sy += 34f * s;
        ui.Fill(new UiRect(leftCard.X + 16f * s, sy - 8f * s, leftCard.Width - 32f * s, 1f), ColBrassRule);

        ui.Text(locale.Get("artisan.total"), leftCard.X + 20f * s, sy, 16f, ColIvory);
        ui.Text($"{total:N0} {locale.Get("artisan.currency")}", leftCard.X + leftCard.Width * 0.56f, sy - 2f * s, 20f, canAfford ? ColGoldText : ColBad);
        sy += 44f * s;
        ui.Fill(new UiRect(leftCard.X + 16f * s, sy - 8f * s, leftCard.Width - 32f * s, 1f), ColBrassRule);

        ui.Text(locale.Get("artisan.duration"), leftCard.X + 20f * s, sy, 16f, ColIvory);
        ui.Text(durText, leftCard.X + leftCard.Width * 0.56f, sy - 2f * s, 20f, ColGoldText);
        sy += 50f * s;

        int confPct = (int)Math.Round((rules.PriceMultiplier - 1.0) * 100.0);
        string confServiceLabel = confPct >= 0 ? $"Service (+{confPct}%)" : $"Service ({confPct}%)";
        ui.Text($"{locale.Get("artisan.base")}: {baseSum:N0} {locale.Get("artisan.currency")}   |   {confServiceLabel}: {serviceFee:N0} {locale.Get("artisan.currency")}",
            leftCard.X + 20f * s, sy, 11.5f, ColMuted);

        if (!canAfford)
            ui.Text(locale.Get("artisan.funds"), leftCard.X + 20f * s, sy + 24f * s, 12.5f, ColBad);

        var rightCard = new UiRect(leftCard.X + leftW + gap, area.Y, area.Width - leftW - gap, cardsH);
        ui.Fill(rightCard, ColCardDark, 0f, ColBrassDim, 1f);
        ui.Text(locale.Get("artisan.important"), rightCard.X + 16f * s, rightCard.Y + 14f * s, 13f, ColGoldText, uppercase: true);
        ui.Fill(new UiRect(rightCard.X + 16f * s, rightCard.Y + 38f * s, rightCard.Width - 32f * s, 1f), ColBrassDim);

        (string Icon, Vector4 Tint, string Key)[] terms =
        [
            ("gui/icon_coins.png", ColGoldText, "artisan.info.payment"),
            ("gui/icon_ban.png", ColBad, "artisan.info.cancel"),
            ("gui/icon_hourglass.png", ColGoldText, "artisan.info.queue_short"),
            ("gui/icon_clock.png", ColGoldText, "artisan.info.series"),
            ("gui/icon_group.png", ColGoldText, "artisan.info.group"),
            ("gui/icon_info.png", ColMuted, "artisan.info.death"),
        ];

        float iy = rightCard.Y + 52f * s;
        float stepY = 74f * s;
        foreach (var (icon, tint, key) in terms)
        {
            ui.Image(icon, new UiRect(rightCard.X + 20f * s, iy + 6f * s, 30f * s, 30f * s), tint);
            DrawWrappedText(ui, locale.Get(key), rightCard.X + 64f * s, iy + 4f * s, rightCard.Width - 82f * s, 12f, ColIvory);
            iy += stepY;
            ui.Fill(new UiRect(rightCard.X + 16f * s, iy - 10f * s, rightCard.Width - 32f * s, 1f), ColBrassRule);
        }

        float barY = area.Y + area.Height - 44f * s;
        if (StyledButton(ui, "c_back", new UiRect(area.X, barY, leftW * 0.62f, 42f * s), locale.Get("artisan.back_basket")))
            session.SwitchTab(ActivePanelTab.Basket);

        string payCaption = $"{locale.Get("artisan.pay")}  —  {total:N0} {locale.Get("artisan.currency")}";
        float payX = area.X + leftW * 0.62f + 14f * s;
        float payW = area.Width - (leftW * 0.62f + 14f * s);
        if (StyledButton(ui, "c_pay", new UiRect(payX, barY, payW, 42f * s), payCaption, gold: true, disabled: !canAfford))
        {
            var snapshotLines = session.Basket.ToList();
            var inputs = snapshotLines.Select(l => new PlaceOrderLineInput(
                l.Key.RecordId,
                l.Key.IsWeapon,
                l.Key.ArmourQuality,
                l.Key.ManufacturerId,
                l.Key.ModelId,
                l.Key.WeaponLevel,
                l.Quantity)).ToList();

            double estHours = session.BasketHours(rules.TimeMultiplier, rules.SeriesExtraFactor, maxQtyConf);
            session.AddOptimisticOrder(state.Version, total, estHours, rules.PriceMultiplier, snapshotLines);
            ctx.Enqueue(new PlaceOrderCommand(session.ArtisanId, session.BuyerId, session.Trade, total, inputs) { Tick = context.Tick });
            session.Basket.Clear();
            session.SwitchTab(ActivePanelTab.Orders);
            session.OrderFilter = OrderFilterTab.InProgress;
        }
    }

    void DrawOrders(MeitouHudContext ctx, IMeitouCanvas ui, UiRect area, UiOrderState state)
    {
        float s = ui.Scale;
        float gap = 8f * s;
        float fw = (area.Width - gap * 3f) / 4f;
        float y = area.Y;

        var mergedActive = new List<OrderView>(state.ActiveOrders.Count + session.PendingOrders.Count);
        mergedActive.AddRange(state.ActiveOrders);
        foreach (var p in session.PendingOrders)
            mergedActive.Add(p.View);

        int inProgCount = mergedActive.Count(o => o.Status is OrderStatus.Queued or OrderStatus.InProduction or OrderStatus.Suspended);
        int allCount = mergedActive.Count + state.HistoryOrders.Count;

        if (StyledButton(ui, "f_prog", new UiRect(area.X, y, fw, 32f * s), $"{locale.Get("artisan.ui.active_tab")} ({inProgCount})", gold: session.OrderFilter == OrderFilterTab.InProgress))
        { session.OrderFilter = OrderFilterTab.InProgress; session.OrdersPage = 0; }
        if (StyledButton(ui, "f_ready", new UiRect(area.X + (fw + gap), y, fw, 32f * s), $"{locale.Get("artisan.ui.ready_tab")} ({state.Summary.ReadyOrders})", gold: session.OrderFilter == OrderFilterTab.Ready))
        { session.OrderFilter = OrderFilterTab.Ready; session.OrdersPage = 0; }
        if (StyledButton(ui, "f_hist", new UiRect(area.X + (fw + gap) * 2f, y, fw, 32f * s), $"{locale.Get("artisan.completed")} ({state.Summary.HistoryOrders})", gold: session.OrderFilter == OrderFilterTab.History))
        { session.OrderFilter = OrderFilterTab.History; session.OrdersPage = 0; }
        if (StyledButton(ui, "f_all", new UiRect(area.X + (fw + gap) * 3f, y, fw, 32f * s), $"{locale.Get("artisan.all_orders")} ({allCount})", gold: session.OrderFilter == OrderFilterTab.All))
        { session.OrderFilter = OrderFilterTab.All; session.OrdersPage = 0; }

        y += 40f * s;

        var filtered = new List<OrderView>();
        switch (session.OrderFilter)
        {
            case OrderFilterTab.InProgress:
                foreach (var o in mergedActive)
                    if (o.Status is OrderStatus.Queued or OrderStatus.InProduction or OrderStatus.Suspended) filtered.Add(o);
                break;
            case OrderFilterTab.Ready:
                foreach (var o in mergedActive)
                    if (o.Status == OrderStatus.Ready) filtered.Add(o);
                break;
            case OrderFilterTab.History:
                filtered.AddRange(state.HistoryOrders);
                break;
            case OrderFilterTab.All:
                filtered.AddRange(mergedActive);
                filtered.AddRange(state.HistoryOrders);
                break;
        }

        float bottomH = 304f * s;
        float pagerH = 30f * s;
        float listH = area.Y + area.Height - y - bottomH - pagerH - 14f * s;
        double liveHour = ctx.Snapshot.Clock.GameHours;
        var card = new UiRect(area.X, y, area.Width, listH);
        ui.Fill(card, ColCardDark, 0f, ColBrassDim, 1f);

        if (filtered.Count == 0)
        {
            ui.Image("gui/icon_anvil.png", new UiRect(card.X + card.Width * 0.5f - 18f * s, card.Y + 62f * s, 36f * s, 36f * s), ColGoldText);
            string et = locale.Get("artisan.empty_orders_title");
            ui.Text(et, card.X + (card.Width - ui.MeasureText(et, 14f)) * 0.5f, card.Y + 108f * s, 14f, ColIvory);
            string eh = locale.Get("artisan.empty_orders_help");
            ui.Text(eh, card.X + (card.Width - ui.MeasureText(eh, 12f)) * 0.5f, card.Y + 132f * s, 12f, ColMuted);
        }
        else
        {
            int pageSize = Math.Clamp(settings.PageSize, 5, 100);
            int totalPages = Math.Max(1, (filtered.Count + pageSize - 1) / pageSize);
            session.OrdersPage = Math.Clamp(session.OrdersPage, 0, totalPages - 1);
            int startIdx = session.OrdersPage * pageSize;
            int endIdx = Math.Min(filtered.Count, startIdx + pageSize);

            float rowH = 50f * s;
            float scroll = ui.BeginScrollWell("orders_list", new UiRect(card.X + 1f, card.Y + 1f, card.Width - 2f, card.Height - 2f), (endIdx - startIdx) * rowH + 8f * s);
            float ry = card.Y + 4f * s - scroll;

            for (int i = startIdx; i < endIdx; i++)
            {
                var order = filtered[i];
                bool isPendingSync = order.OrderId < 0;
                bool selected = session.SelectedOrderId == order.OrderId;
                if (selected)
                    ui.Fill(new UiRect(card.X + 4f * s, ry, card.Width - 8f * s, rowH - 2f), new Vector4(0.74f, 0.56f, 0.26f, 0.14f));

                string statusText = StatusLabel(order.Status);
                Vector4 statusColour = StatusColour(order.Status);

                string idLabel = isPendingSync ? "#..." : $"#{order.OrderId}";
                string title = $"{idLabel}   {order.ArtisanName}   ({order.TotalCollected}/{order.TotalOrdered})";
                ui.Text(ui.FitText(title, 380f * s, 12.5f), card.X + 16f * s, ry + 6f * s, 12.5f, ColIvory);
                ui.Text(statusText, card.X + 410f * s, ry + 7f * s, 12f, statusColour);

                // Real-time game-hour countdown right-aligned cleanly BEFORE the View button (no overlap).
                double liveRem = order.RemainingHours;
                float liveProg = order.Progress;
                if (!isPendingSync && order.Status == OrderStatus.InProduction && order.TotalDurationHours > 0.0)
                {
                    double elapsed = Math.Max(0.0, liveHour - order.StartedAtHour);
                    liveRem = Math.Max(0.0, order.TotalDurationHours - elapsed);
                    liveProg = (float)Math.Clamp(elapsed / order.TotalDurationHours, 0.0, 1.0);
                }

                if (order.Status is OrderStatus.Queued or OrderStatus.InProduction)
                {
                    string rem = OrderRules.FormatDuration(liveRem, locale.Get("artisan.hours"), locale.Get("artisan.minutes"), locale.Get("artisan.days"));
                    float remW = ui.MeasureText(rem, 12f);
                    ui.Text(rem, card.X + card.Width - 306f * s - remW, ry + 7f * s, 12f, ColGoldText);
                }

                var barR = new UiRect(card.X + 16f * s, ry + 30f * s, card.Width - 322f * s, 9f * s);
                Vector4 barColour = order.Status == OrderStatus.Collected ? ColGoodDark : statusColour;
                ui.Bar($"op_{order.OrderId}", barR, liveProg, barColour, ColWellDark, 2f);

                if (StyledButton(ui, $"vw_{order.OrderId}", new UiRect(card.X + card.Width - 290f * s, ry + 10f * s, 112f * s, 28f * s),
                    locale.Get("artisan.view"), gold: selected))
                {
                    session.SelectedOrderId = order.OrderId;
                }

                bool sameArtisan = order.ArtisanLastingId == session.ArtisanLastingId && session.ArtisanLastingId != 0;
                if (order.Status == OrderStatus.Ready && sameArtisan)
                {
                    if (StyledButton(ui, $"col_{order.OrderId}", new UiRect(card.X + card.Width - 166f * s, ry + 10f * s, 150f * s, 28f * s),
                        locale.Get("artisan.collect"), gold: true, icon: "gui/icon_check.png"))
                    {
                        ctx.Enqueue(new CollectOrderCommand(order.OrderId, session.BuyerId, session.ArtisanId, settings.AutoEquipOnCollect) { Tick = context.Tick });
                    }
                }

                ui.Fill(new UiRect(card.X + 12f * s, ry + rowH - 2f, card.Width - 24f * s, 1f), ColBrassRule);
                ry += rowH;
            }

            ui.EndScrollWell();

            DrawPager(ui, "ord_pg", area.X, card.Y + card.Height + 6f * s, area.Width, pagerH, session.OrdersPage, totalPages, filtered.Count,
                newPage => session.OrdersPage = newPage);
        }

        float botY = area.Y + area.Height - bottomH;
        float halfW = (area.Width - 14f * s) * 0.5f;

        var detCard = new UiRect(area.X, botY, halfW, bottomH);
        ui.Fill(detCard, ColCardDark, 0f, ColBrassDim, 1f);
        ui.Text(locale.Get("artisan.details"), detCard.X + 14f * s, detCard.Y + 10f * s, 12f, ColGoldText, uppercase: true);
        ui.Fill(new UiRect(detCard.X + 14f * s, detCard.Y + 30f * s, detCard.Width - 28f * s, 1f), ColBrassDim);

        OrderView? selectedOrder = null;
        if (session.SelectedOrderId != 0)
            selectedOrder = filtered.FirstOrDefault(o => o.OrderId == session.SelectedOrderId)
                ?? mergedActive.FirstOrDefault(o => o.OrderId == session.SelectedOrderId)
                ?? state.HistoryOrders.FirstOrDefault(o => o.OrderId == session.SelectedOrderId);
        selectedOrder ??= filtered.FirstOrDefault();

        if (selectedOrder is null)
        {
            ui.Image("gui/icon_anvil.png", new UiRect(detCard.X + 24f * s, detCard.Y + 104f * s, 34f * s, 34f * s), ColGoldText);
            ui.Text(locale.Get("artisan.details"), detCard.X + 68f * s, detCard.Y + 104f * s, 13f, ColIvory);
            ui.Text(locale.Get("artisan.select_order"), detCard.X + 68f * s, detCard.Y + 126f * s, 11.5f, ColMuted);
        }
        else
        {
            float dScroll = ui.BeginScrollWell("det_lines", new UiRect(detCard.X + 10f * s, detCard.Y + 36f * s, detCard.Width - 20f * s, detCard.Height - 44f * s), selectedOrder.Lines.Count * 100f * s + 6f * s);
            float dy = detCard.Y + 38f * s - dScroll;
            float detTextW = Math.Max(180f * s, detCard.Width - 236f * s);
            foreach (var l in selectedOrder.Lines)
            {
                var ib = new UiRect(detCard.X + 14f * s, dy + 6f * s, 154f * s, 86f * s);
                DrawItemIcon(ui, l.RecordId, l.IsWeapon ? "gui/icon_anvil.png" : "gui/icon_body.png", ib, isWeapon: l.IsWeapon);
                ui.Text(ui.FitText(l.Name, detTextW, 13f), detCard.X + 178f * s, dy + 25f * s, 13f, ColIvory);
                ui.Text(ui.FitText(l.QualityLabel, detTextW, 11.5f), detCard.X + 178f * s, dy + 47f * s, 11.5f, ColMuted);
                ui.Text($"{l.CollectedQty}/{l.OrderedQty}", detCard.X + detCard.Width - 54f * s, dy + 38f * s, 12.5f, ColGoldText);
                ui.Fill(new UiRect(detCard.X + 14f * s, dy + 97f * s, detCard.Width - 28f * s, 1f), ColBrassRule);
                dy += 100f * s;
            }
            ui.EndScrollWell();
        }

        var remCard = new UiRect(detCard.X + halfW + 14f * s, botY, halfW, bottomH);
        ui.Fill(remCard, ColCardDark, 0f, ColBrassDim, 1f);
        ui.Text(locale.Get("artisan.reminder"), remCard.X + 14f * s, remCard.Y + 10f * s, 12f, ColGoldText, uppercase: true);
        ui.Fill(new UiRect(remCard.X + 14f * s, remCard.Y + 30f * s, remCard.Width - 28f * s, 1f), ColBrassDim);

        (string Icon, Vector4 Tint, string Key)[] reminders =
        [
            ("gui/icon_info.png", ColGoldText, "artisan.info.visit"),
            ("gui/icon_check.png", ColGoldText, "artisan.info.notify"),
            ("gui/icon_bag.png", ColGoldText, "artisan.info.storage"),
            ("gui/icon_ban.png", ColBad, "artisan.info.death"),
        ];

        float riy = remCard.Y + 40f * s;
        foreach (var (icon, tint, key) in reminders)
        {
            ui.Image(icon, new UiRect(remCard.X + 16f * s, riy + 4f * s, 22f * s, 22f * s), tint);
            DrawWrappedText(ui, locale.Get(key), remCard.X + 48f * s, riy + 2f * s, remCard.Width - 64f * s, 11f, ColIvory);
            riy += 46f * s;
        }
    }

    void DrawImported(MeitouHudContext ctx, IMeitouCanvas ui, UiRect area, UiOrderState state)
    {
        float s = ui.Scale;
        var card = new UiRect(area.X, area.Y, area.Width, area.Height);
        ui.Fill(card, ColCardDark, 0f, ColBrassDim, 1f);

        DrawWrappedText(ui, locale.Get("import.artisan.help"), card.X + 18f * s, card.Y + 16f * s, card.Width - 36f * s, 12f, ColMuted);

        if (state.ImportedWorkshops.Count == 0)
        {
            ui.Text(locale.Get("artisan.empty"), card.X + 18f * s, card.Y + 70f * s, 13f, ColIvory);
            return;
        }

        float rowH = 52f * s;
        float scroll = ui.BeginScrollWell("imp_list", new UiRect(card.X + 1f, card.Y + 64f * s, card.Width - 2f, card.Height - 66f * s), state.ImportedWorkshops.Count * rowH + 6f * s);
        float ry = card.Y + 68f * s - scroll;

        foreach (var ws in state.ImportedWorkshops)
        {
            string trade = ws.Trade == ArtisanTrade.Weapon ? locale.Get("artisan.trade.weapon") : locale.Get("artisan.trade.armour");
            ui.Text($"{ws.OldArtisanName} — {trade} ({ws.OrderCount} / {ws.RemainingItems})", card.X + 18f * s, ry + 15f * s, 13f, ColIvory);

            bool tradeMatch = ws.Trade == ArtisanTrade.Armour ? session.CanArmour : session.CanWeapon;
            if (StyledButton(ui, $"tr_{ws.OldArtisanLastingId}_{ws.Trade}", new UiRect(card.X + card.Width - 240f * s, ry + 10f * s, 220f * s, 32f * s),
                locale.Get("import.artisan.transfer"), gold: tradeMatch, disabled: !tradeMatch))
            {
                ctx.Enqueue(new TransferWorkshopCommand(ws.OldArtisanLastingId, session.ArtisanId, ws.Trade) { Tick = context.Tick });
            }

            ui.Fill(new UiRect(card.X + 12f * s, ry + rowH - 1f, card.Width - 24f * s, 1f), ColBrassRule);
            ry += rowH;
        }

        ui.EndScrollWell();
    }

    void DrawItemIcon(IMeitouCanvas ui, string recordId, string fallbackIcon, UiRect box, string material = "", bool isWeapon = false)
    {
        float s = ui.Scale;
        if (icons.TryDraw(ui, recordId, box, material, 2f, isWeapon)) return;

        float iconSz = Math.Min(36f * s, Math.Min(box.Width, box.Height) - 12f * s);
        ui.Image(fallbackIcon, new UiRect(box.X + (box.Width - iconSz) * 0.5f, box.Y + (box.Height - iconSz) * 0.5f, iconSz, iconSz), ColIvory);
    }

    bool StyledDropdownButton(IMeitouCanvas ui, string id, UiRect r, string label, bool open, string tooltip, bool blockClick = false)
    {
        float s = ui.Scale;
        Vector4 border = open ? ColGoldHighlight : ColBrassDim;
        ui.Fill(r, ColWellDark, 2f, border, 1f);
        ui.Text(ui.FitText(label, r.Width - 28f * s, 11.5f), r.X + 10f * s, r.Y + 8f * s, 11.5f, ColIvory);
        ui.Text("v", r.X + r.Width - 17f * s, r.Y + 8f * s, 11f, ColGoldText);
        if (blockClick) return false;
        return ui.ImageButton(id, r, "gui/icon_diamond.png", tint: ColTransparent, tooltip: tooltip) == MeitouClick.Left;
    }

    void DrawPager(IMeitouCanvas ui, string idPrefix, float x, float y, float w, float h, int page, int totalPages, int totalItems, Action<int> setPage)
    {
        float s = ui.Scale;
        float bw = 132f * s;
        if (StyledButton(ui, $"{idPrefix}_prev", new UiRect(x, y, bw, h), locale.Get("artisan.previous"), disabled: page <= 0))
            setPage(Math.Max(0, page - 1));

        string info = $"{page + 1} / {totalPages}  ({totalItems})";
        float iw = ui.MeasureText(info, 12.5f);
        ui.Text(info, x + (w - iw) * 0.5f, y + 8f * s, 12.5f, ColMuted);

        if (StyledButton(ui, $"{idPrefix}_next", new UiRect(x + w - bw, y, bw, h), locale.Get("artisan.next"), disabled: page >= totalPages - 1))
            setPage(Math.Min(totalPages - 1, page + 1));
    }

    bool StyledBasketPill(IMeitouCanvas ui, string id, UiRect r, string title, string subtitle)
    {
        float s = ui.Scale;
        ui.Fill(r, ColGoldFill, 2f, ColGoldHighlight, 1.2f);
        ui.Image("gui/icon_cart.png", new UiRect(r.X + 14f * s, r.Y + 10f * s, 22f * s, 22f * s), ColInkDark);
        ui.Text(title, r.X + 44f * s, r.Y + 5f * s, 12.5f, ColInkDark);
        ui.Text(subtitle, r.X + 44f * s, r.Y + 22f * s, 11f, ColInkDark);
        ui.Image("gui/icon_chevron.png", new UiRect(r.X + r.Width - 22f * s, r.Y + 13f * s, 15f * s, 15f * s), ColInkDark);
        return ui.ImageButton(id, r, "gui/icon_diamond.png", tint: ColTransparent) == MeitouClick.Left;
    }

    bool StyledButton(
        IMeitouCanvas ui,
        string id,
        UiRect r,
        string label,
        bool gold = false,
        bool danger = false,
        bool disabled = false,
        bool blockClick = false,
        string? icon = null,
        Vector4? iconTint = null,
        bool alignLeft = false,
        string? tooltip = null)
    {
        float s = ui.Scale;
        Vector4 fill = disabled
            ? new Vector4(0.08f, 0.075f, 0.065f, 0.55f)
            : gold
                ? ColGoldFill
                : danger
                    ? new Vector4(0.24f, 0.08f, 0.07f, 0.90f)
                    : new Vector4(0.09f, 0.08f, 0.065f, 0.92f);
        Vector4 border = disabled
            ? new Vector4(0.28f, 0.24f, 0.18f, 0.50f)
            : gold
                ? ColGoldHighlight
                : danger
                    ? ColBad
                    : ColBrassDim;
        Vector4 textCol = disabled
            ? ColMuted
            : gold
                ? ColInkDark
                : danger
                    ? ColBad
                    : ColIvory;

        ui.Fill(r, fill, 2f, border, 1f);

        float contentW = r.Width;
        float iconSz = Math.Min(17f * s, r.Height - 8f * s);

        if (string.IsNullOrEmpty(label) && icon is not null)
        {
            ui.Image(icon, new UiRect(r.X + (r.Width - iconSz) * 0.5f, r.Y + (r.Height - iconSz) * 0.5f, iconSz, iconSz), iconTint ?? textCol);
        }
        else
        {
            float labelW = ui.MeasureText(label, 12f);
            float iconPad = icon is not null ? iconSz + 7f * s : 0f;
            if (alignLeft)
            {
                float startX = r.X + 10f * s;
                if (icon is not null)
                    ui.Image(icon, new UiRect(startX, r.Y + (r.Height - iconSz) * 0.5f, iconSz, iconSz), iconTint ?? textCol);
                ui.Text(ui.FitText(label, contentW - 14f * s - iconPad, 12f), startX + iconPad, r.Y + (r.Height - 14f * s) * 0.5f, 12f, textCol);
            }
            else
            {
                float totalW = iconPad + labelW;
                float startX = r.X + Math.Max(4f * s, (contentW - totalW) * 0.5f);
                if (icon is not null)
                    ui.Image(icon, new UiRect(startX, r.Y + (r.Height - iconSz) * 0.5f, iconSz, iconSz), iconTint ?? textCol);
                ui.Text(ui.FitText(label, contentW - 8f * s - iconPad, 12f), startX + iconPad, r.Y + (r.Height - 14f * s) * 0.5f, 12f, textCol);
            }
        }

        if (blockClick) return false;
        return ui.ImageButton(id, r, "gui/icon_diamond.png", disabled: disabled, tint: ColTransparent, tooltip: tooltip) == MeitouClick.Left;
    }

    string StatusLabel(OrderStatus status) => status switch
    {
        OrderStatus.Queued => locale.Get("artisan.waiting"),
        OrderStatus.InProduction => locale.Get("artisan.making"),
        OrderStatus.Ready => locale.Get("artisan.ready"),
        OrderStatus.Collected => locale.Get("artisan.collected"),
        OrderStatus.Lost => locale.Get("artisan.lost"),
        _ => locale.Get("import.artisan.open"),
    };

    static Vector4 StatusColour(OrderStatus status) => status switch
    {
        OrderStatus.Ready => ColGood,
        OrderStatus.Lost => ColBad,
        OrderStatus.Collected => ColMuted,
        _ => ColGoldText,
    };

    static string CategoryIcon(int category) => category switch
    {
        1 => "gui/icon_helmet.png",
        2 => "gui/icon_body.png",
        3 => "gui/icon_shirt.png",
        4 => "gui/icon_legs.png",
        5 => "gui/icon_boots.png",
        7 => "gui/icon_gloves.png",
        8 => "gui/icon_bag.png",
        _ => "gui/icon_diamond.png",
    };

    static void DrawWrappedText(IMeitouCanvas ui, string text, float x, float y, float maxWidth, float size, Vector4 colour)
    {
        float s = ui.Scale;
        string[] words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string line = "";
        float cy = y;
        float lineStep = (size + 4f) * s;

        foreach (string word in words)
        {
            string next = line.Length == 0 ? word : line + " " + word;
            if (line.Length > 0 && ui.MeasureText(next, size) > maxWidth)
            {
                ui.Text(line, x, cy, size, colour);
                cy += lineStep;
                line = word;
            }
            else
            {
                line = next;
            }
        }
        if (line.Length > 0)
            ui.Text(line, x, cy, size, colour);
    }
}
