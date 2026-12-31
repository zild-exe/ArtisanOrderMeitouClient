using Meitou.Data.Fcs;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Items;
using Meitou.Simulation.Population;

namespace BlacksmithOrdersMeitou;

/// <summary>
/// Thread-safe immutable state published by OrderSystem after mutations/throttled ticks.
/// UI reads this without ever touching mutable simulation collections.
/// </summary>
public sealed record UiOrderState(
    double GameHours,
    IReadOnlyList<CatalogEntry> ArmourCatalog,
    IReadOnlyList<CatalogEntry> WeaponCatalog,
    IReadOnlyDictionary<int, (bool Armour, bool Weapon)> SquadTrades,
    IReadOnlyList<OrderView> ActiveOrders,
    IReadOnlyList<OrderView> HistoryOrders,
    IReadOnlyList<ImportedWorkshopView> ImportedWorkshops,
    OrderStoreSummary Summary,
    long PlayerCats,
    int Version);

/// <summary>
/// Core simulation system for Blacksmith Orders.
/// Performance guarantees:
/// - Only artisans with queued/in-production orders are checked in throttled SlowWorld (~4x/game hour).
/// - Finished orders live in a bounded history list (configurable in Mod Settings) so saves and UI stay fast.
/// - Artisan deaths are handled in O(1) via ICharacterDeathObserver with zero world scanning.
/// - Active/history views are published as immutable snapshots for lock-free native UI rendering.
/// </summary>
public sealed class OrderSystem : ITickSystem, IStateHashed, IModSaveData, IWorldReady, ICharacterDeathObserver
{
    readonly ModLocale _locale;
    readonly CatalogCache _catalog;
    readonly PopulationData _population;
    readonly Action<string> _log;

    // Deterministic sorted state (safe for IStateHashed & meitou-tools mod-check).
    readonly SortedDictionary<long, ArtisanOrder> _orders = [];
    readonly SortedDictionary<ulong, List<long>> _activeByArtisan = [];
    readonly SortedDictionary<ulong, List<long>> _pendingWorkByArtisan = [];
    readonly List<long> _historyIds = [];

    long _nextOrderId = 1;
    double _nextCheckHour;
    double _lastObservedHour = double.NaN;
    long _lastPublishedResearchVersion = -1;
    bool _lastPublishedRequireResearch = true;
    long _lastPublishedCats = -1;
    int _lastShopSquadCount = -1;
    bool _dirty = true;
    int _uiVersion;

    // Settings synced serially via SyncSettingsCommand so simulation stays deterministic.
    bool _notifyOnReady = true;
    bool _requireResearchedRecipes = true;
    bool _autoEquipOnCollect = true;
    double _priceMultiplier = OrderRules.ServiceMarkupFactor;
    double _timeMultiplier = OrderRules.DefaultTimeMultiplier;
    double _seriesExtraFactor = OrderRules.DefaultSeriesExtraFactor;
    int _maxQuantityPerLine = OrderRules.MaxQuantity;
    int _concurrentOrdersPerArtisan = 1;
    bool _autoPruneHistory = true;
    int _maxHistoryPerArtisan = 30;
    int _maxTotalHistory = 150;

    // Cached shop trades per squad id so dialogue hook does zero world access and zero Barman false-positives.
    readonly Dictionary<int, (bool Armour, bool Weapon)> _squadTradesCache = [];

    // Thread-safe immutable snapshot for UI thread.
    UiOrderState _uiState = new(0, [], [], new Dictionary<int, (bool, bool)>(), [], [], [], new(0, 0, 0, 0), 0, 0);

    public OrderSystem(
        ModLocale locale,
        CatalogCache catalog,
        PopulationData population,
        BlacksmithSettings initialSettings,
        Action<string> log)
    {
        _locale = locale;
        _catalog = catalog;
        _population = population;
        _log = log;
        _notifyOnReady = initialSettings.NotifyOnReady;
        _requireResearchedRecipes = initialSettings.RequireResearchedRecipes;
        _autoEquipOnCollect = initialSettings.AutoEquipOnCollect;
        _priceMultiplier = Math.Clamp(initialSettings.PriceMultiplier, 0.1f, 5.0f);
        _timeMultiplier = Math.Clamp(initialSettings.TimeMultiplier, 0.05f, 5.0f);
        _seriesExtraFactor = Math.Clamp(initialSettings.SeriesExtraFactor, 0.0f, 1.0f);
        _maxQuantityPerLine = Math.Clamp(initialSettings.MaxQuantityPerLine, 1, OrderRules.HardMaxQuantity);
        _concurrentOrdersPerArtisan = Math.Clamp(initialSettings.ConcurrentOrdersPerArtisan, 1, 20);
        _autoPruneHistory = initialSettings.AutoPruneHistory;
        _maxHistoryPerArtisan = Math.Clamp(initialSettings.MaxHistoryPerArtisan, 5, 500);
        _maxTotalHistory = Math.Clamp(initialSettings.MaxTotalHistory, 10, 2000);
    }

    public UiOrderState UiState => Volatile.Read(ref _uiState);
    public CatalogCache Catalog => _catalog;

    public void Ready(World world, bool fromSave)
    {
        if (fromSave && world.Start.Kind == WorldStartKind.Import)
            SuspendActiveOrdersForImport(world.GameHours);

        RefreshSquadTrades(world);
        _dirty = true;
        PublishUiState(world);
    }

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        bool changed = false;

        foreach (var cmd in commands)
        {
            switch (cmd)
            {
                case SyncSettingsCommand s:
                    _notifyOnReady = s.NotifyOnReady;
                    if (_requireResearchedRecipes != s.RequireResearchedRecipes)
                    {
                        _requireResearchedRecipes = s.RequireResearchedRecipes;
                        changed = true;
                    }
                    _autoEquipOnCollect = s.AutoEquipOnCollect;
                    _priceMultiplier = double.IsFinite(s.PriceMultiplier) ? Math.Clamp(s.PriceMultiplier, 0.1, 5.0) : OrderRules.ServiceMarkupFactor;
                    _timeMultiplier = double.IsFinite(s.TimeMultiplier) ? Math.Clamp(s.TimeMultiplier, 0.05, 5.0) : OrderRules.DefaultTimeMultiplier;
                    _seriesExtraFactor = double.IsFinite(s.SeriesExtraFactor) ? Math.Clamp(s.SeriesExtraFactor, 0.0, 1.0) : OrderRules.DefaultSeriesExtraFactor;
                    _maxQuantityPerLine = Math.Clamp(s.MaxQuantityPerLine, 1, OrderRules.HardMaxQuantity);
                    int newConcurrent = Math.Clamp(s.ConcurrentOrdersPerArtisan, 1, 20);
                    if (_concurrentOrdersPerArtisan != newConcurrent)
                    {
                        _concurrentOrdersPerArtisan = newConcurrent;
                        _nextCheckHour = world.GameHours;
                        changed = true;
                    }
                    _autoPruneHistory = s.AutoPruneHistory;
                    _maxHistoryPerArtisan = Math.Clamp(s.MaxHistoryPerArtisan, 5, 500);
                    _maxTotalHistory = Math.Clamp(s.MaxTotalHistory, 10, 2000);
                    if (_autoPruneHistory)
                        changed |= PruneHistory();
                    break;

                case ClearHistoryCommand:
                    changed |= ClearFinishedHistory();
                    break;

                case PlaceOrderCommand place:
                    changed |= HandlePlaceOrder(world, place);
                    break;

                case CollectOrderCommand collect:
                    changed |= HandleCollectOrder(world, collect);
                    break;

                case TransferWorkshopCommand transfer:
                    changed |= HandleTransferWorkshop(world, transfer);
                    break;
            }
        }

        if (changed)
        {
            _dirty = true;
            PublishUiState(world);
        }
    }

    public void SlowWorld(World world)
    {
        double now = world.GameHours;
        long researchVer = world.Research.Version;
        long cats = world.Players.Factions.Count > 0 ? world.Players.Factions[0].Money : 0;

        bool changed = false;

        // Handle Meitou time-cheat rewind (and big jumps) cleanly so queues never stall.
        if (!double.IsNaN(_lastObservedHour) && now + 0.001 < _lastObservedHour)
        {
            double delta = now - _lastObservedHour;
            foreach (var (_, o) in _orders)
            {
                if (o.Status == OrderStatus.InProduction)
                    o.StartedAtHour = Math.Min(now, o.StartedAtHour + delta);
            }
            _nextCheckHour = now;
            changed = true;
        }
        _lastObservedHour = now;

        if (now >= _nextCheckHour)
        {
            _nextCheckHour = now + OrderRules.CheckIntervalGameHours;
            changed |= AdvanceQueues(world, now);
            changed |= RefreshSquadTrades(world);
        }

        if (changed || _dirty || researchVer != _lastPublishedResearchVersion || _requireResearchedRecipes != _lastPublishedRequireResearch || cats != _lastPublishedCats)
            PublishUiState(world);
    }

    public void Died(World world, in CharacterDeath death)
    {
        if (death.Victim.IsNone || !world.Characters.TryResolveNext(death.Victim, out int slot)) return;
        if (world.Characters.Cold(slot) is not { } cold) return;

        var lastingId = cold.LastingId;
        if (lastingId.IsNone) return;

        if (!_activeByArtisan.TryGetValue(lastingId.Value, out var orderIds) || orderIds.Count == 0) return;

        bool lostAny = false;
        string artisanName = cold.Name;

        // Copy because status updates remove from _activeByArtisan.
        foreach (long orderId in orderIds.ToList())
        {
            if (!_orders.TryGetValue(orderId, out var order)) continue;
            if (!OrderRules.IsActive(order.Status) || order.Status == OrderStatus.Suspended) continue;

            order.Status = OrderStatus.Lost;
            order.CompletedAtHour = world.GameHours;
            if (string.IsNullOrEmpty(artisanName)) artisanName = order.ArtisanName;

            if (!order.DeathNotified)
            {
                order.DeathNotified = true;
                lostAny = true;
            }

            MoveOrderToHistory(order);
        }

        if (lostAny)
        {
            world.Post($"{artisanName}: {_locale.Get("artisan.death")}");
            if (_autoPruneHistory) PruneHistory();
            _dirty = true;
        }
    }

    public void Hash(ref StateHasher h)
    {
        h.Add(_nextOrderId);
        h.Add(_nextCheckHour);
        h.Add(_orders.Count);

        foreach (var (_, o) in _orders)
        {
            h.Add(o.OrderId);
            h.Add(o.ArtisanLastingId);
            h.Add((int)o.Trade);
            h.Add((int)o.Status);
            h.Add(o.StartedAtHour);
            h.Add(o.CompletedAtHour);
            h.Add(o.TotalDurationHours);
            h.Add(o.RemainingHoursWhenSuspended);
            h.Add(o.TotalPaid);
            h.Add(o.ReadyNotified);
            h.Add(o.DeathNotified);
            h.Add(o.IsImportedWorkshop);
            h.Add(o.Lines.Count);
            foreach (var l in o.Lines)
            {
                h.Add(Rng.StableHash(l.RecordId));
                h.Add(l.IsWeapon);
                h.Add(l.ArmourQuality);
                h.Add(l.WeaponLevel);
                h.Add(l.OrderedQty);
                h.Add(l.CollectedQty);
            }
        }
    }

    public void Write(Stream stream) =>
        OrderPersistence.Write(stream, _nextOrderId, _nextCheckHour, _orders.Values);

    public void Read(Stream stream)
    {
        var loaded = OrderPersistence.Read(stream);
        _orders.Clear();
        _activeByArtisan.Clear();
        _pendingWorkByArtisan.Clear();
        _historyIds.Clear();

        _nextOrderId = loaded.NextOrderId;
        _nextCheckHour = loaded.NextCheckHour;

        foreach (var order in loaded.Orders)
        {
            _orders[order.OrderId] = order;
            IndexOrder(order);
        }

        if (loaded.SkippedCorrupt > 0)
            _log($"skipped {loaded.SkippedCorrupt} corrupt order record(s) during load.");

        if (_autoPruneHistory)
            PruneHistory();

        _dirty = true;
    }

    bool HandlePlaceOrder(World world, PlaceOrderCommand cmd)
    {
        if (cmd.Lines.Count == 0) return false;
        if (!world.Characters.TryResolveNext(cmd.Artisan, out int artisanSlot)) return false;
        if (world.Characters.Cold(artisanSlot) is not { } artisanCold || artisanCold.Medical?.Dead == true) return false;

        var (canArmour, canWeapon) = CatalogCache.DetectTrades(world, artisanCold, _population);
        bool tradeOk = cmd.Trade == ArtisanTrade.Armour ? canArmour : cmd.Trade == ArtisanTrade.Weapon && canWeapon;
        if (!tradeOk)
        {
            world.Post(_locale.Get("artisan.invalid"));
            return false;
        }

        var research = world.Research;
        var builtLines = new List<OrderLine>(cmd.Lines.Count);
        long computedTotal = 0;
        double totalDuration = 0;

        foreach (var input in cmd.Lines)
        {
            if (input.Quantity < OrderRules.MinQuantity || input.Quantity > _maxQuantityPerLine)
            {
                world.Post(_locale.Get("artisan.invalid"));
                return false;
            }

            if (_population.Db.Find(input.RecordId) is not { } rec)
            {
                world.Post(_locale.Get("artisan.invalid"));
                return false;
            }

            bool isWeapon = cmd.Trade == ArtisanTrade.Weapon;
            if (isWeapon && rec.Type != FcsRecordType.Weapon) return false;
            if (!isWeapon && rec.Type != FcsRecordType.Armour) return false;

            var craftKind = isWeapon ? Meitou.Data.Gameplay.Construction.CraftKind.Weapon : Meitou.Data.Gameplay.Construction.CraftKind.Armour;
            if (_requireResearchedRecipes && !research.UnlockedCrafts.Contains((craftKind, input.RecordId)))
            {
                world.Post(_locale.Get("artisan.invalid"));
                return false;
            }

            int baseValue = _catalog.ComputeBaseValue(input.RecordId, isWeapon, input.ArmourQuality, input.ManufacturerId, input.WeaponLevel);
            if (baseValue <= 0)
            {
                world.Post(_locale.Get("artisan.invalid"));
                return false;
            }

            int unitPrice = OrderRules.UnitPrice(baseValue, _priceMultiplier);
            double lineDuration = OrderRules.SeriesDurationHours(baseValue, input.Quantity, _timeMultiplier, _seriesExtraFactor, _maxQuantityPerLine);
            string qualityLabel = FormatQualityLabel(isWeapon, input.ArmourQuality, input.ModelId, input.ManufacturerId);

            builtLines.Add(new OrderLine
            {
                RecordId = input.RecordId,
                Name = rec.Name,
                IsWeapon = isWeapon,
                ArmourQuality = Math.Clamp(input.ArmourQuality, 0, 100),
                ManufacturerId = input.ManufacturerId,
                ModelId = input.ModelId,
                WeaponLevel = input.WeaponLevel,
                QualityLabel = qualityLabel,
                BaseValue = baseValue,
                UnitPrice = unitPrice,
                OrderedQty = input.Quantity,
                CollectedQty = 0,
                DurationHours = lineDuration,
            });

            computedTotal += (long)unitPrice * input.Quantity;
            totalDuration += lineDuration;
        }

        // Guard against stale quotes (price changed before click arrived).
        if (cmd.ExpectedTotal > 0 && computedTotal != cmd.ExpectedTotal)
        {
            world.Post(_locale.Get("artisan.changed"));
            return false;
        }

        var playerFaction = world.Players.Factions[0];
        if (playerFaction.Money < computedTotal)
        {
            world.Post(_locale.Get("artisan.funds"));
            return false;
        }

        // Debit atomically before registering order.
        playerFaction.Money -= computedTotal;

        var lastingId = world.LastingIds.GetOrGive(cmd.Artisan);
        int runningCount = 0;
        if (_pendingWorkByArtisan.TryGetValue(lastingId.Value, out var q))
        {
            foreach (long id in q)
            {
                if (_orders.TryGetValue(id, out var existing) && existing.Status == OrderStatus.InProduction)
                    runningCount++;
            }
        }
        bool startImmediately = runningCount < _concurrentOrdersPerArtisan;
        double now = world.GameHours;

        var order = new ArtisanOrder
        {
            OrderId = _nextOrderId++,
            ArtisanLastingId = lastingId.Value,
            ArtisanName = artisanCold.Name,
            Trade = cmd.Trade,
            Status = startImmediately ? OrderStatus.InProduction : OrderStatus.Queued,
            CreatedAtHour = now,
            StartedAtHour = startImmediately ? now : 0.0,
            TotalDurationHours = totalDuration,
            TotalPaid = computedTotal,
            Lines = builtLines,
        };

        _orders[order.OrderId] = order;
        IndexOrder(order);
        return true;
    }

    bool HandleCollectOrder(World world, CollectOrderCommand cmd)
    {
        if (!_orders.TryGetValue(cmd.OrderId, out var order)) return false;
        if (order.Status != OrderStatus.Ready) return false;
        if (!world.Characters.TryResolveNext(cmd.Collector, out int collectorSlot)) return false;
        if (world.Characters.Cold(collectorSlot) is not { Inventory: { } inventory } collectorCold) return false;

        bool deliveredAny = false;
        bool equippedAny = false;
        bool missingAny = false;
        bool partialAny = false;

        foreach (var line in order.Lines)
        {
            int remaining = line.RemainingQty;
            if (remaining <= 0) continue;

            if (_population.Db.Find(line.RecordId) is null)
            {
                missingAny = true;
                continue;
            }

            int delivered = 0;
            for (int i = 0; i < remaining; i++)
            {
                var item = CreateCraftedItem(line);
                if (item is null)
                {
                    missingAny = true;
                    break;
                }

                // Try equipping directly into a free equipment slot first (weapon back/hip, armour head/body/legs/boots/shirt)
                // when enabled, then fall back to main/backpack grids.
                if (_autoEquipOnCollect && InventoryCommands.TryEquip(inventory, item, collectorCold))
                {
                    delivered++;
                    equippedAny = true;
                }
                else if (inventory.Add(item))
                {
                    delivered++;
                }
                else
                {
                    partialAny = true;
                    break;
                }
            }

            if (delivered > 0)
            {
                line.CollectedQty += delivered;
                deliveredAny = true;
            }
        }

        if (equippedAny)
            CharacterRefresh.Refresh(_population, collectorCold, CharacterRefreshKind.Equipment);

        if (missingAny)
            world.Post(_locale.Get("artisan.missing"));
        else if (partialAny)
            world.Post(_locale.Get("artisan.partial"));

        if (order.TotalRemaining == 0)
        {
            order.Status = OrderStatus.Collected;
            order.CompletedAtHour = world.GameHours;
            MoveOrderToHistory(order);
            if (_autoPruneHistory) PruneHistory();
            return true;
        }

        return deliveredAny;
    }

    bool HandleTransferWorkshop(World world, TransferWorkshopCommand cmd)
    {
        if (!_activeByArtisan.TryGetValue(cmd.OldArtisanLastingId, out var oldOrderIds) || oldOrderIds.Count == 0)
            return false;

        if (!world.Characters.TryResolveNext(cmd.NewArtisan, out int slot)) return false;
        if (world.Characters.Cold(slot) is not { } cold || cold.Medical?.Dead == true) return false;

        var (canArmour, canWeapon) = CatalogCache.DetectTrades(world, cold, _population);
        bool tradeOk = cmd.ExpectedTrade == ArtisanTrade.Armour ? canArmour : cmd.ExpectedTrade == ArtisanTrade.Weapon && canWeapon;
        if (!tradeOk)
        {
            world.Post(_locale.Get("import.artisan.unavailable"));
            return false;
        }

        var newLastingId = world.LastingIds.GetOrGive(cmd.NewArtisan);
        if (_activeByArtisan.TryGetValue(newLastingId.Value, out var existing) && existing.Count > 0)
        {
            world.Post(_locale.Get("import.artisan.unavailable"));
            return false;
        }

        var transferred = new List<long>();
        foreach (long id in oldOrderIds.ToList())
        {
            if (!_orders.TryGetValue(id, out var order) || order.Status != OrderStatus.Suspended) continue;
            if (order.Trade != cmd.ExpectedTrade) continue;
            transferred.Add(id);
        }

        if (transferred.Count == 0)
        {
            world.Post(_locale.Get("import.artisan.unavailable"));
            return false;
        }

        transferred.Sort();
        bool startedOne = false;
        double now = world.GameHours;

        foreach (long id in transferred)
        {
            var order = _orders[id];
            UnindexOrder(order);

            order.ArtisanLastingId = newLastingId.Value;
            order.ArtisanName = cold.Name;
            order.IsImportedWorkshop = false;

            if (order.TotalRemaining == 0)
            {
                order.Status = OrderStatus.Collected;
            }
            else if (order.RemainingHoursWhenSuspended <= 0.0)
            {
                order.Status = OrderStatus.Ready;
            }
            else if (!startedOne)
            {
                order.Status = OrderStatus.InProduction;
                order.TotalDurationHours = Math.Max(order.TotalDurationHours, order.RemainingHoursWhenSuspended);
                order.StartedAtHour = now - (order.TotalDurationHours - order.RemainingHoursWhenSuspended);
                startedOne = true;
            }
            else
            {
                order.Status = OrderStatus.Queued;
            }

            IndexOrder(order);
        }

        world.Post(_locale.Get("import.artisan.done"));
        return true;
    }

    bool AdvanceQueues(World world, double now)
    {
        if (_pendingWorkByArtisan.Count == 0) return false;

        bool changed = false;

        foreach (var (artisanId, queue) in _pendingWorkByArtisan.ToList())
        {
            // Clean stale entries first.
            for (int i = queue.Count - 1; i >= 0; i--)
            {
                if (!_orders.TryGetValue(queue[i], out var o) || !OrderRules.IsPendingWork(o.Status))
                {
                    queue.RemoveAt(i);
                    changed = true;
                }
            }

            // Advance up to _concurrentOrdersPerArtisan orders simultaneously, handling fast-forward jumps
            // by freeing the earliest finishing slot and feeding the next queued order at that exact timestamp.
            bool progressed = true;
            while (progressed && queue.Count > 0)
            {
                progressed = false;
                var inProd = new List<ArtisanOrder>();
                foreach (long id in queue)
                {
                    if (_orders.TryGetValue(id, out var o) && o.Status == OrderStatus.InProduction)
                        inProd.Add(o);
                }

                // Promote queued orders into open slots immediately.
                if (inProd.Count < _concurrentOrdersPerArtisan)
                {
                    foreach (long id in queue)
                    {
                        if (inProd.Count >= _concurrentOrdersPerArtisan) break;
                        if (!_orders.TryGetValue(id, out var o) || o.Status != OrderStatus.Queued) continue;

                        o.Status = OrderStatus.InProduction;
                        o.StartedAtHour = now;
                        inProd.Add(o);
                        changed = true;
                    }
                }

                // Complete any finished in-production orders, earliest finish first.
                ArtisanOrder? earliestDone = null;
                double earliestFinish = double.PositiveInfinity;
                foreach (var o in inProd)
                {
                    double finishAt = o.StartedAtHour + o.TotalDurationHours;
                    if (now >= finishAt && finishAt < earliestFinish)
                    {
                        earliestFinish = finishAt;
                        earliestDone = o;
                    }
                }

                if (earliestDone is not null)
                {
                    earliestDone.Status = OrderStatus.Ready;
                    earliestDone.CompletedAtHour = earliestFinish;
                    queue.Remove(earliestDone.OrderId);
                    changed = true;
                    progressed = true;

                    if (_notifyOnReady && !earliestDone.ReadyNotified)
                    {
                        earliestDone.ReadyNotified = true;
                        world.Post(_locale.Format("artisan.notification", "{artisan}", earliestDone.ArtisanName));
                    }

                    // Immediately start next queued order at the exact freed timestamp if a slot is actually open.
                    if (inProd.Count - 1 < _concurrentOrdersPerArtisan)
                    {
                        foreach (long id in queue)
                        {
                            if (!_orders.TryGetValue(id, out var next) || next.Status != OrderStatus.Queued) continue;
                            next.Status = OrderStatus.InProduction;
                            next.StartedAtHour = earliestFinish;
                            break;
                        }
                    }
                }
            }

            if (queue.Count == 0)
                _pendingWorkByArtisan.Remove(artisanId);
        }

        return changed;
    }

    void SuspendActiveOrdersForImport(double now)
    {
        foreach (var (_, order) in _orders)
        {
            if (order.Status is not (OrderStatus.Queued or OrderStatus.InProduction or OrderStatus.Ready)) continue;

            order.RemainingHoursWhenSuspended = order.RemainingHours(now);
            order.Status = OrderStatus.Suspended;
            order.IsImportedWorkshop = true;
        }

        _pendingWorkByArtisan.Clear();
    }

    ItemInstance? CreateCraftedItem(OrderLine line)
    {
        var item = _population.Items.Create(line.RecordId, quantity: 1);
        if (item is null) return null;

        if (line.IsWeapon)
        {
            if (!string.IsNullOrEmpty(line.ModelId))
            {
                item.CompanyId = line.ManufacturerId;
                item.MaterialId = line.ModelId;
                item.Level = line.WeaponLevel;
            }
        }
        else
        {
            int q = Math.Clamp(line.ArmourQuality, 0, 100);
            item.Quality = q;
            item.Level = q;
        }

        return item;
    }

    string FormatQualityLabel(bool isWeapon, int armourQuality, string modelId, string manufacturerId)
    {
        if (!isWeapon)
            return _locale.GradeName(OrderRules.ArmourTierIndex(armourQuality));

        string modelName = _population.Db.Find(modelId)?.Name ?? modelId;
        string makerName = _population.Db.Find(manufacturerId)?.Name ?? "";
        return string.IsNullOrEmpty(makerName) ? modelName : $"{modelName} ({makerName})";
    }

    void IndexOrder(ArtisanOrder order)
    {
        if (OrderRules.IsActive(order.Status))
        {
            if (!_activeByArtisan.TryGetValue(order.ArtisanLastingId, out var list))
                _activeByArtisan[order.ArtisanLastingId] = list = [];
            if (!list.Contains(order.OrderId))
            {
                list.Add(order.OrderId);
                list.Sort();
            }

            if (OrderRules.IsPendingWork(order.Status))
            {
                if (!_pendingWorkByArtisan.TryGetValue(order.ArtisanLastingId, out var pq))
                    _pendingWorkByArtisan[order.ArtisanLastingId] = pq = [];
                if (!pq.Contains(order.OrderId))
                {
                    pq.Add(order.OrderId);
                    pq.Sort();
                }
            }
        }
        else
        {
            if (!_historyIds.Contains(order.OrderId))
                _historyIds.Add(order.OrderId);
        }
    }

    void UnindexOrder(ArtisanOrder order)
    {
        if (_activeByArtisan.TryGetValue(order.ArtisanLastingId, out var list))
        {
            list.Remove(order.OrderId);
            if (list.Count == 0) _activeByArtisan.Remove(order.ArtisanLastingId);
        }

        if (_pendingWorkByArtisan.TryGetValue(order.ArtisanLastingId, out var pq))
        {
            pq.Remove(order.OrderId);
            if (pq.Count == 0) _pendingWorkByArtisan.Remove(order.ArtisanLastingId);
        }

        _historyIds.Remove(order.OrderId);
    }

    void MoveOrderToHistory(ArtisanOrder order)
    {
        if (_activeByArtisan.TryGetValue(order.ArtisanLastingId, out var list))
        {
            list.Remove(order.OrderId);
            if (list.Count == 0) _activeByArtisan.Remove(order.ArtisanLastingId);
        }

        if (_pendingWorkByArtisan.TryGetValue(order.ArtisanLastingId, out var pq))
        {
            pq.Remove(order.OrderId);
            if (pq.Count == 0) _pendingWorkByArtisan.Remove(order.ArtisanLastingId);
        }

        if (!_historyIds.Contains(order.OrderId))
            _historyIds.Add(order.OrderId);
    }

    bool ClearFinishedHistory()
    {
        if (_historyIds.Count == 0) return false;
        foreach (long id in _historyIds)
            _orders.Remove(id);
        _historyIds.Clear();
        return true;
    }

    bool PruneHistory()
    {
        if (_historyIds.Count == 0) return false;

        _historyIds.Sort(); // Oldest order IDs first.
        bool removed = false;

        // 1. Per-artisan history cap.
        var perArtisanCounts = new Dictionary<ulong, int>();
        for (int i = _historyIds.Count - 1; i >= 0; i--)
        {
            long id = _historyIds[i];
            if (!_orders.TryGetValue(id, out var order))
            {
                _historyIds.RemoveAt(i);
                removed = true;
                continue;
            }

            int count = perArtisanCounts.GetValueOrDefault(order.ArtisanLastingId) + 1;
            perArtisanCounts[order.ArtisanLastingId] = count;
            if (count > _maxHistoryPerArtisan)
            {
                _orders.Remove(id);
                _historyIds.RemoveAt(i);
                removed = true;
            }
        }

        // 2. Global total history cap.
        while (_historyIds.Count > _maxTotalHistory)
        {
            long oldestId = _historyIds[0];
            _historyIds.RemoveAt(0);
            _orders.Remove(oldestId);
            removed = true;
        }

        return removed;
    }

    bool RefreshSquadTrades(World world)
    {
        int playerFaction = _population.PlayerFactionOf(world);
        int shopCount = 0;
        bool added = false;

        foreach (var squad in world.Squads.All)
        {
            if (squad.Shop is null || squad.Faction == playerFaction) continue;
            shopCount++;
            if (!_squadTradesCache.ContainsKey(squad.Id))
            {
                _squadTradesCache[squad.Id] = CatalogCache.DetectTradesForSquad(squad, _population.Db);
                added = true;
            }
        }

        if (shopCount != _lastShopSquadCount)
        {
            _lastShopSquadCount = shopCount;
            added = true;
        }

        return added;
    }

    void PublishUiState(World world)
    {
        double now = world.GameHours;
        var active = new List<OrderView>();
        var history = new List<OrderView>(_historyIds.Count);
        var workshopsMap = new SortedDictionary<(ulong, ArtisanTrade), (string Name, int Count, int Remaining)>();
        int readyCount = 0;

        foreach (var (_, orderIds) in _activeByArtisan)
        {
            foreach (long id in orderIds)
            {
                if (!_orders.TryGetValue(id, out var o)) continue;
                var view = ToView(o, now);
                active.Add(view);

                if (o.Status == OrderStatus.Ready) readyCount++;
                if (o.Status == OrderStatus.Suspended)
                {
                    var key = (o.ArtisanLastingId, o.Trade);
                    var prev = workshopsMap.GetValueOrDefault(key);
                    workshopsMap[key] = (o.ArtisanName, prev.Count + 1, prev.Remaining + o.TotalRemaining);
                }
            }
        }

        // Newest history first for UI convenience.
        for (int i = _historyIds.Count - 1; i >= 0; i--)
        {
            if (_orders.TryGetValue(_historyIds[i], out var o))
                history.Add(ToView(o, now));
        }

        var workshops = new List<ImportedWorkshopView>(workshopsMap.Count);
        foreach (var ((oldId, trade), info) in workshopsMap)
            workshops.Add(new ImportedWorkshopView(oldId, info.Name, trade, info.Count, info.Remaining));

        long cats = world.Players.Factions.Count > 0 ? world.Players.Factions[0].Money : 0;
        var summary = new OrderStoreSummary(active.Count, readyCount, history.Count, workshops.Count);
        var research = world.Research;
        var armourCatalog = _catalog.GetEntries(research, ArtisanTrade.Armour, _requireResearchedRecipes);
        var weaponCatalog = _catalog.GetEntries(research, ArtisanTrade.Weapon, _requireResearchedRecipes);
        var tradesSnapshot = new Dictionary<int, (bool Armour, bool Weapon)>(_squadTradesCache);

        _lastPublishedResearchVersion = research.Version;
        _lastPublishedRequireResearch = _requireResearchedRecipes;
        _lastPublishedCats = cats;
        _uiVersion++;
        _dirty = false;
        Volatile.Write(ref _uiState, new UiOrderState(now, armourCatalog, weaponCatalog, tradesSnapshot, active, history, workshops, summary, cats, _uiVersion));
    }

    static OrderView ToView(ArtisanOrder o, double now)
    {
        var lineViews = new List<OrderLineView>(o.Lines.Count);
        foreach (var l in o.Lines)
            lineViews.Add(new OrderLineView(l.RecordId, l.IsWeapon, l.Name, l.QualityLabel, l.OrderedQty, l.CollectedQty, l.RemainingQty, l.UnitPrice));

        return new OrderView(
            o.OrderId,
            o.ArtisanLastingId,
            o.ArtisanName,
            o.Trade,
            o.Status,
            o.TotalPaid,
            o.StartedAtHour,
            o.TotalDurationHours,
            o.RemainingHours(now),
            o.ProgressFraction(now),
            o.TotalOrdered,
            o.TotalCollected,
            o.TotalRemaining,
            o.IsImportedWorkshop,
            lineViews);
    }
}
