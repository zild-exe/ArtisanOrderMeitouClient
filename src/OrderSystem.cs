using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Items;
using Meitou.Simulation.Player;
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
/// Supports both singleplayer and Meitou multiplayer (API 9 networked commands + ISnapshotSource replication):
/// - Per-faction order ownership, wallet deduction, research checks, notifications, and history pruning.
/// - Strict server-side validation: distance to artisan, alive/conscious checks, seat ownership,
///   grade/model whitelist, line/qty bounds, recomputed pricing, and host-only settings/clear-history.
/// - Performance: throttled SlowWorld (~4x/game hour), bounded history, O(1) death observer, immutable snapshots.
/// </summary>
public sealed class OrderSystem : ITickSystem, IStateHashed, IModSaveData, IWorldReady, ICharacterDeathObserver, ISnapshotSource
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
    long _lastSnapshotSig = long.MinValue;
    bool _lastPublishedRequireResearch = true;
    int _lastShopSquadCount = -1;
    bool _dirty = true;
    int _uiVersion;

    // Settings synced serially via host-only SyncSettingsCommand so simulation stays deterministic.
    bool _notifyOnReady = true;
    bool _requireResearchedRecipes = true;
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

    // Thread-safe immutable snapshots for UI thread and multiplayer replication.
    UiOrderState _uiState = new(0, [], [], new Dictionary<int, (bool, bool)>(), [], [], [], new(0, 0, 0, 0), 0, 0);
    OrderNetworkSnapshot? _networkSnapshot;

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

    // Returned reference stays identical until state/research/cats/shops change, so ReplicaModExtras skips re-encoding.
    public object? Publish(World world) => Volatile.Read(ref _networkSnapshot);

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
                case SyncSettingsCommand s when cmd.Seat == 0:
                    _notifyOnReady = s.NotifyOnReady;
                    if (_requireResearchedRecipes != s.RequireResearchedRecipes)
                    {
                        _requireResearchedRecipes = s.RequireResearchedRecipes;
                        changed = true;
                    }
                    double newPrice = double.IsFinite(s.PriceMultiplier) ? Math.Clamp(s.PriceMultiplier, 0.1, 5.0) : OrderRules.ServiceMarkupFactor;
                    double newTime = double.IsFinite(s.TimeMultiplier) ? Math.Clamp(s.TimeMultiplier, 0.05, 5.0) : OrderRules.DefaultTimeMultiplier;
                    double newSeries = double.IsFinite(s.SeriesExtraFactor) ? Math.Clamp(s.SeriesExtraFactor, 0.0, 1.0) : OrderRules.DefaultSeriesExtraFactor;
                    int newMaxQty = Math.Clamp(s.MaxQuantityPerLine, 1, OrderRules.HardMaxQuantity);
                    if (Math.Abs(_priceMultiplier - newPrice) > 1e-6 || Math.Abs(_timeMultiplier - newTime) > 1e-6
                        || Math.Abs(_seriesExtraFactor - newSeries) > 1e-6 || _maxQuantityPerLine != newMaxQty)
                    {
                        _priceMultiplier = newPrice;
                        _timeMultiplier = newTime;
                        _seriesExtraFactor = newSeries;
                        _maxQuantityPerLine = newMaxQty;
                        changed = true;
                    }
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

                case ClearHistoryCommand when cmd.Seat == 0:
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

        long sig = ComputeWorldSignature(world);
        if (changed || _dirty || sig != _lastSnapshotSig || _requireResearchedRecipes != _lastPublishedRequireResearch)
            PublishUiState(world);
    }

    public void Died(World world, in CharacterDeath death)
    {
        if (death.Victim.IsNone || !world.Characters.TryResolveNext(death.Victim, out int slot)) return;
        if (world.Characters.Cold(slot) is not { } cold) return;

        var lastingId = cold.LastingId;
        if (lastingId.IsNone) return;

        if (!_activeByArtisan.TryGetValue(lastingId.Value, out var orderIds) || orderIds.Count == 0) return;

        var notifiedFactions = new HashSet<int>();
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
                notifiedFactions.Add(order.OwnerFactionIndex);
            }

            MoveOrderToHistory(order);
        }

        if (notifiedFactions.Count > 0)
        {
            string msg = $"{artisanName}: {_locale.Get("artisan.death")}";
            foreach (int fIdx in notifiedFactions)
                PostToFaction(world, fIdx, msg);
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
            h.Add(o.OwnerFactionIndex);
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
        if (cmd.Lines.Count == 0 || cmd.Lines.Count > OrderRules.MaxLinesPerOrder) return false;
        if (cmd.Trade is not (ArtisanTrade.Armour or ArtisanTrade.Weapon)) return false;

        if (!TryResolveActor(world, cmd, cmd.Buyer, out int buyerSlot, out _, out var playerFaction))
        {
            world.Post(cmd, _locale.Get("artisan.invalid"));
            return false;
        }

        if (!world.Characters.TryResolveNext(cmd.Artisan, out int artisanSlot)) return false;
        if (world.Characters.Cold(artisanSlot) is not { } artisanCold || !IsAliveAndConscious(artisanCold) || artisanCold.IsPlayer)
            return false;

        if (!IsNear(world, buyerSlot, artisanSlot))
        {
            world.Post(cmd, _locale.Get("artisan.invalid"));
            return false;
        }

        var (canArmour, canWeapon) = CatalogCache.DetectTrades(world, artisanCold, _population);
        bool tradeOk = cmd.Trade == ArtisanTrade.Armour ? canArmour : canWeapon;
        if (!tradeOk)
        {
            world.Post(cmd, _locale.Get("artisan.invalid"));
            return false;
        }

        var research = playerFaction.Research;
        var builtLines = new List<OrderLine>(cmd.Lines.Count);
        long computedTotal = 0;
        double totalDuration = 0;

        foreach (var input in cmd.Lines)
        {
            if (input.Quantity < OrderRules.MinQuantity || input.Quantity > _maxQuantityPerLine)
            {
                world.Post(cmd, _locale.Get("artisan.invalid"));
                return false;
            }

            if (_population.Db.Find(input.RecordId) is not { } rec)
            {
                world.Post(cmd, _locale.Get("artisan.invalid"));
                return false;
            }

            bool isWeapon = cmd.Trade == ArtisanTrade.Weapon;
            if (input.IsWeapon != isWeapon) return false;
            if (isWeapon && rec.Type != FcsRecordType.Weapon) return false;
            if (!isWeapon && rec.Type != FcsRecordType.Armour) return false;

            // Validate armour quality or weapon grade against server whitelist to prevent crafted stat injection.
            if (isWeapon)
            {
                bool gradeValid = false;
                foreach (var wg in _catalog.WeaponGrades)
                {
                    if (wg.ManufacturerId == input.ManufacturerId && wg.ModelId == input.ModelId && wg.Level == input.WeaponLevel)
                    {
                        gradeValid = true;
                        break;
                    }
                }
                if (!gradeValid)
                {
                    world.Post(cmd, _locale.Get("artisan.invalid"));
                    return false;
                }
            }
            else
            {
                if (!OrderRules.ArmourGrades.Contains(input.ArmourQuality))
                {
                    world.Post(cmd, _locale.Get("artisan.invalid"));
                    return false;
                }
            }

            var craftKind = isWeapon ? Meitou.Data.Gameplay.Construction.CraftKind.Weapon : Meitou.Data.Gameplay.Construction.CraftKind.Armour;
            if (_requireResearchedRecipes && !research.UnlockedCrafts.Contains((craftKind, input.RecordId)))
            {
                world.Post(cmd, _locale.Get("artisan.invalid"));
                return false;
            }

            int baseValue = _catalog.ComputeBaseValue(input.RecordId, isWeapon, input.ArmourQuality, input.ManufacturerId, input.WeaponLevel);
            if (baseValue <= 0)
            {
                world.Post(cmd, _locale.Get("artisan.invalid"));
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

        // Strict server-side price confirmation (prevents stale quotes or tampered totals).
        if (computedTotal <= 0 || cmd.ExpectedTotal != computedTotal)
        {
            world.Post(cmd, _locale.Get("artisan.changed"));
            return false;
        }

        if (playerFaction.Money < computedTotal)
        {
            world.Post(cmd, _locale.Get("artisan.funds"));
            return false;
        }

        // Debit atomically from the buyer's own faction before registering order.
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
            OwnerFactionIndex = playerFaction.Index,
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

        if (!TryResolveActor(world, cmd, cmd.Collector, out int collectorSlot, out var collectorCold, out var playerFaction))
            return false;
        if (collectorCold.Inventory is not { } inventory) return false;

        if (!OwnsOrder(world, order, playerFaction))
            return false;

        if (!world.Characters.TryResolveNext(cmd.Artisan, out int artisanSlot)) return false;
        if (world.Characters.Cold(artisanSlot) is not { } artisanCold || !IsAliveAndConscious(artisanCold) || artisanCold.IsPlayer)
            return false;

        var artisanLastingId = world.LastingIds.GetOrGive(cmd.Artisan);
        if (artisanLastingId.Value != order.ArtisanLastingId)
            return false;

        if (!IsNear(world, collectorSlot, artisanSlot))
        {
            world.Post(cmd, _locale.Get("artisan.invalid"));
            return false;
        }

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

                // Uses the collecting player's personal AutoEquip choice without touching server state.
                if (cmd.AutoEquip && InventoryCommands.TryEquip(inventory, item, collectorCold))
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
            world.Post(cmd, _locale.Get("artisan.missing"));
        else if (partialAny)
            world.Post(cmd, _locale.Get("artisan.partial"));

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
        if (cmd.ExpectedTrade is not (ArtisanTrade.Armour or ArtisanTrade.Weapon)) return false;

        var playerFaction = ResolveSenderFaction(world, cmd);
        if (playerFaction is null) return false;

        if (!_activeByArtisan.TryGetValue(cmd.OldArtisanLastingId, out var oldOrderIds) || oldOrderIds.Count == 0)
            return false;

        if (!world.Characters.TryResolveNext(cmd.NewArtisan, out int slot)) return false;
        if (world.Characters.Cold(slot) is not { } cold || !IsAliveAndConscious(cold) || cold.IsPlayer) return false;

        var (canArmour, canWeapon) = CatalogCache.DetectTrades(world, cold, _population);
        bool tradeOk = cmd.ExpectedTrade == ArtisanTrade.Armour ? canArmour : canWeapon;
        if (!tradeOk)
        {
            world.Post(cmd, _locale.Get("import.artisan.unavailable"));
            return false;
        }

        var newLastingId = world.LastingIds.GetOrGive(cmd.NewArtisan);
        if (_activeByArtisan.TryGetValue(newLastingId.Value, out var existing))
        {
            foreach (long id in existing)
            {
                if (_orders.TryGetValue(id, out var eo) && OwnsOrder(world, eo, playerFaction))
                {
                    world.Post(cmd, _locale.Get("import.artisan.unavailable"));
                    return false;
                }
            }
        }

        var transferred = new List<long>();
        foreach (long id in oldOrderIds.ToList())
        {
            if (!_orders.TryGetValue(id, out var order) || order.Status != OrderStatus.Suspended) continue;
            if (!OwnsOrder(world, order, playerFaction)) continue;
            if (order.Trade != cmd.ExpectedTrade) continue;
            transferred.Add(id);
        }

        if (transferred.Count == 0)
        {
            world.Post(cmd, _locale.Get("import.artisan.unavailable"));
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

        world.Post(cmd, _locale.Get("import.artisan.done"));
        return true;
    }

    bool AdvanceQueues(World world, double now)
    {
        if (_pendingWorkByArtisan.Count == 0) return false;

        bool changed = false;

        foreach (var (artisanId, queue) in _pendingWorkByArtisan.ToList())
        {
            for (int i = queue.Count - 1; i >= 0; i--)
            {
                if (!_orders.TryGetValue(queue[i], out var o) || !OrderRules.IsPendingWork(o.Status))
                {
                    queue.RemoveAt(i);
                    changed = true;
                }
            }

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
                        PostToFaction(world, earliestDone.OwnerFactionIndex,
                            _locale.Format("artisan.notification", "{artisan}", earliestDone.ArtisanName));
                    }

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

    static bool IsAliveAndConscious(CharacterCold cold) =>
        cold.Medical?.Dead != true && cold.Medical?.Unconscious != true;

    static bool IsNear(World world, int slotA, int slotB)
    {
        Vector3 a = world.Characters.Next[slotA].Position;
        Vector3 b = world.Characters.Next[slotB].Position;
        float dx = a.X - b.X;
        float dz = a.Z - b.Z;
        float dy = MathF.Abs(a.Y - b.Y);
        return (dx * dx + dz * dz) <= OrderRules.InteractionRange * OrderRules.InteractionRange
            && dy <= OrderRules.InteractionHeightRange;
    }

    static PlayerFaction? ResolveSenderFaction(World world, SimCommand cmd)
    {
        var seat = world.Players.SeatOf(cmd);
        if (seat is not null && seat.Faction.Exists) return seat.Faction;
        if (cmd.Seat > 0) return null;
        return world.Players.Factions.Count > 0 ? world.Players.Factions[0] : null;
    }

    static bool TryResolveActor(
        World world,
        SimCommand cmd,
        CharacterId actorId,
        out int slot,
        out CharacterCold cold,
        out PlayerFaction faction)
    {
        slot = -1;
        cold = null!;
        faction = null!;

        if (!world.Characters.TryResolveNext(actorId, out slot)) return false;
        if (world.Characters.Cold(slot) is not { } found || !IsAliveAndConscious(found)) return false;

        var seat = world.Players.SeatOf(cmd);
        if (seat is not null && seat.Faction.Exists)
        {
            if (!seat.Faction.Includes(found)) return false;
            cold = found;
            faction = seat.Faction;
            return true;
        }

        if (cmd.Seat > 0) return false;
        if (world.Players.Of(found.Faction) is { } ownFaction)
        {
            cold = found;
            faction = ownFaction;
            return true;
        }

        if (found.IsPlayer && world.Players.Factions.Count > 0)
        {
            cold = found;
            faction = world.Players.Factions[0];
            return true;
        }

        return false;
    }

    static bool OwnsOrder(World world, ArtisanOrder order, PlayerFaction faction)
    {
        if (order.OwnerFactionIndex == faction.Index) return true;
        return order.OwnerFactionIndex < 0 && world.Players.Factions.Count > 0 && world.Players.Factions[0] == faction;
    }

    static void PostToFaction(World world, int ownerFactionIndex, string message)
    {
        var target = ownerFactionIndex >= 0 ? world.Players.Of(ownerFactionIndex) : null;
        target ??= world.Players.Factions.Count > 0 ? world.Players.Factions[0] : null;
        if (target is not null)
            world.Post(target, message);
        else
            world.Post(message);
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

        _historyIds.Sort();
        bool removed = false;

        // 1. Per-(artisan, ownerFaction) history cap so one faction doesn't wipe another's history.
        var perKeyCounts = new Dictionary<(ulong Artisan, int Faction), int>();
        for (int i = _historyIds.Count - 1; i >= 0; i--)
        {
            long id = _historyIds[i];
            if (!_orders.TryGetValue(id, out var order))
            {
                _historyIds.RemoveAt(i);
                removed = true;
                continue;
            }

            var key = (order.ArtisanLastingId, order.OwnerFactionIndex);
            int count = perKeyCounts.GetValueOrDefault(key) + 1;
            perKeyCounts[key] = count;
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
        int shopCount = 0;
        bool added = false;

        foreach (var squad in world.Squads.All)
        {
            if (squad.Shop is null || world.Players.Of(squad.Faction) is not null) continue;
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

    static long ComputeWorldSignature(World world)
    {
        unchecked
        {
            long h = 17;
            h = h * 31 + world.Players.Factions.Count;
            foreach (var pf in world.Players.Factions)
            {
                if (!pf.Exists) continue;
                h = h * 31 + pf.Index;
                h = h * 31 + pf.Money;
                h = h * 31 + pf.Research.Version;
            }
            return h;
        }
    }

    void PublishUiState(World world)
    {
        double now = world.GameHours;
        _uiVersion++;

        var tradesSnapshot = new Dictionary<int, (bool Armour, bool Weapon)>(_squadTradesCache);
        var rules = new ServerOrderRules(
            _requireResearchedRecipes,
            (float)_priceMultiplier,
            (float)_timeMultiplier,
            (float)_seriesExtraFactor,
            _maxQuantityPerLine,
            _concurrentOrdersPerArtisan);

        var factionsDict = new Dictionary<int, FactionOrderSnapshot>(world.Players.Factions.Count);

        foreach (var pf in world.Players.Factions)
        {
            if (!pf.Exists) continue;

            var active = new List<OrderView>();
            var history = new List<OrderView>();
            var workshopsMap = new SortedDictionary<(ulong, ArtisanTrade), (string Name, int Count, int Remaining)>();
            int readyCount = 0;

            foreach (var (_, orderIds) in _activeByArtisan)
            {
                foreach (long id in orderIds)
                {
                    if (!_orders.TryGetValue(id, out var o) || !OwnsOrder(world, o, pf)) continue;
                    active.Add(ToView(o, now));

                    if (o.Status == OrderStatus.Ready) readyCount++;
                    if (o.Status == OrderStatus.Suspended)
                    {
                        var key = (o.ArtisanLastingId, o.Trade);
                        var prev = workshopsMap.GetValueOrDefault(key);
                        workshopsMap[key] = (o.ArtisanName, prev.Count + 1, prev.Remaining + o.TotalRemaining);
                    }
                }
            }

            for (int i = _historyIds.Count - 1; i >= 0; i--)
            {
                if (_orders.TryGetValue(_historyIds[i], out var o) && OwnsOrder(world, o, pf))
                    history.Add(ToView(o, now));
            }

            var workshops = new List<ImportedWorkshopView>(workshopsMap.Count);
            foreach (var ((oldId, trade), info) in workshopsMap)
                workshops.Add(new ImportedWorkshopView(oldId, info.Name, trade, info.Count, info.Remaining));

            var armEntries = _catalog.GetEntries(pf.Research, ArtisanTrade.Armour, _requireResearchedRecipes);
            var wepEntries = _catalog.GetEntries(pf.Research, ArtisanTrade.Weapon, _requireResearchedRecipes);
            var armIds = armEntries.Select(e => e.RecordId).ToList();
            var wepIds = wepEntries.Select(e => e.RecordId).ToList();
            var summary = new OrderStoreSummary(active.Count, readyCount, history.Count, workshops.Count);

            factionsDict[pf.Index] = new FactionOrderSnapshot(
                pf.Index,
                pf.Money,
                pf.Research.Version,
                armIds,
                wepIds,
                active,
                history,
                workshops,
                summary);
        }

        var netSnapshot = new OrderNetworkSnapshot(_uiVersion, now, rules, tradesSnapshot, factionsDict);
        Volatile.Write(ref _networkSnapshot, netSnapshot);

        // Keep UiState updated for local singleplayer/host convenience.
        if (world.Players.Factions.Count > 0)
        {
            var pf0 = world.Players.Factions[0];
            var f0Snap = netSnapshot.ForFaction(pf0.Index);
            var arm0 = _catalog.GetEntries(pf0.Research, ArtisanTrade.Armour, _requireResearchedRecipes);
            var wep0 = _catalog.GetEntries(pf0.Research, ArtisanTrade.Weapon, _requireResearchedRecipes);
            Volatile.Write(ref _uiState, new UiOrderState(
                now,
                arm0,
                wep0,
                tradesSnapshot,
                f0Snap?.ActiveOrders ?? [],
                f0Snap?.HistoryOrders ?? [],
                f0Snap?.ImportedWorkshops ?? [],
                f0Snap?.Summary ?? new(0, 0, 0, 0),
                pf0.Money,
                _uiVersion));
        }

        _lastSnapshotSig = ComputeWorldSignature(world);
        _lastPublishedRequireResearch = _requireResearchedRecipes;
        _dirty = false;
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
