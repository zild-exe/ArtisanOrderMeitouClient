using Meitou.Simulation;
using Meitou.Simulation.Network;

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
    CharacterId Artisan,
    bool AutoEquip = true) : SimCommand;

public sealed record TransferWorkshopCommand(
    ulong OldArtisanLastingId,
    CharacterId NewArtisan,
    ArtisanTrade ExpectedTrade) : SimCommand;

// Host-only commands (intentionally NOT registered with RegisterCommand so remote seats cannot send them).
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

internal static class CodecHelpers
{
    public static void WriteCharacterId(BinaryWriter w, CharacterId id)
    {
        w.Write(id.Slot);
        w.Write(id.Generation);
    }

    public static CharacterId ReadCharacterId(BinaryReader r) => new(r.ReadInt32(), r.ReadInt32());

    public static void WriteBoundedString(BinaryWriter w, string value, int maxLen = OrderRules.MaxStringLength)
    {
        if (string.IsNullOrEmpty(value)) { w.Write(""); return; }
        w.Write(value.Length <= maxLen ? value : value[..maxLen]);
    }

    public static string ReadBoundedString(BinaryReader r, int maxLen = OrderRules.MaxStringLength)
    {
        string s = r.ReadString();
        if (s.Length > maxLen) throw new InvalidDataException($"String length {s.Length} exceeds limit {maxLen}.");
        return s;
    }

    public static void WriteOrderView(BinaryWriter w, OrderView o)
    {
        w.Write(o.OrderId);
        w.Write(o.ArtisanLastingId);
        WriteBoundedString(w, o.ArtisanName);
        w.Write((byte)o.Trade);
        w.Write((byte)o.Status);
        w.Write(o.TotalPaid);
        w.Write(o.StartedAtHour);
        w.Write(o.TotalDurationHours);
        w.Write(o.RemainingHours);
        w.Write(o.Progress);
        w.Write(o.TotalOrdered);
        w.Write(o.TotalCollected);
        w.Write(o.TotalRemaining);
        w.Write(o.IsImportedWorkshop);
        w.Write(o.Lines.Count);
        foreach (var l in o.Lines)
        {
            WriteBoundedString(w, l.RecordId);
            w.Write(l.IsWeapon);
            WriteBoundedString(w, l.Name);
            WriteBoundedString(w, l.QualityLabel);
            w.Write(l.OrderedQty);
            w.Write(l.CollectedQty);
            w.Write(l.RemainingQty);
            w.Write(l.UnitPrice);
        }
    }

    public static OrderView ReadOrderView(BinaryReader r)
    {
        long orderId = r.ReadInt64();
        ulong artisanLastingId = r.ReadUInt64();
        string artisanName = ReadBoundedString(r);
        var trade = (ArtisanTrade)r.ReadByte();
        var status = (OrderStatus)r.ReadByte();
        long totalPaid = r.ReadInt64();
        double startedAt = r.ReadDouble();
        double totalDuration = r.ReadDouble();
        double remaining = r.ReadDouble();
        float progress = r.ReadSingle();
        int totalOrdered = r.ReadInt32();
        int totalCollected = r.ReadInt32();
        int totalRemaining = r.ReadInt32();
        bool isImported = r.ReadBoolean();
        int lineCount = r.ReadInt32();
        if (lineCount < 0 || lineCount > 256) throw new InvalidDataException("Invalid OrderView line count.");

        var lines = new List<OrderLineView>(lineCount);
        for (int i = 0; i < lineCount; i++)
        {
            lines.Add(new OrderLineView(
                ReadBoundedString(r),
                r.ReadBoolean(),
                ReadBoundedString(r),
                ReadBoundedString(r),
                r.ReadInt32(),
                r.ReadInt32(),
                r.ReadInt32(),
                r.ReadInt32()));
        }

        return new OrderView(orderId, artisanLastingId, artisanName, trade, status, totalPaid, startedAt,
            totalDuration, remaining, progress, totalOrdered, totalCollected, totalRemaining, isImported, lines);
    }
}

public sealed class PlaceOrderCommandCodec : ICommandCodec<PlaceOrderCommand>
{
    public void Write(BinaryWriter w, PlaceOrderCommand c)
    {
        CodecHelpers.WriteCharacterId(w, c.Artisan);
        CodecHelpers.WriteCharacterId(w, c.Buyer);
        w.Write((byte)c.Trade);
        w.Write(c.ExpectedTotal);
        w.Write(c.Lines.Count);
        foreach (var l in c.Lines)
        {
            CodecHelpers.WriteBoundedString(w, l.RecordId);
            w.Write(l.IsWeapon);
            w.Write(l.ArmourQuality);
            CodecHelpers.WriteBoundedString(w, l.ManufacturerId);
            CodecHelpers.WriteBoundedString(w, l.ModelId);
            w.Write(l.WeaponLevel);
            w.Write(l.Quantity);
        }
    }

    public PlaceOrderCommand Read(BinaryReader r, long tick)
    {
        var artisan = CodecHelpers.ReadCharacterId(r);
        var buyer = CodecHelpers.ReadCharacterId(r);
        var trade = (ArtisanTrade)r.ReadByte();
        long expectedTotal = r.ReadInt64();
        int count = r.ReadInt32();
        if (count < 1 || count > OrderRules.MaxLinesPerOrder)
            throw new InvalidDataException($"Order line count {count} out of bounds.");

        var lines = new List<PlaceOrderLineInput>(count);
        for (int i = 0; i < count; i++)
        {
            lines.Add(new PlaceOrderLineInput(
                CodecHelpers.ReadBoundedString(r),
                r.ReadBoolean(),
                r.ReadInt32(),
                CodecHelpers.ReadBoundedString(r),
                CodecHelpers.ReadBoundedString(r),
                r.ReadInt32(),
                r.ReadInt32()));
        }

        return new PlaceOrderCommand(artisan, buyer, trade, expectedTotal, lines) { Tick = tick };
    }
}

public sealed class CollectOrderCommandCodec : ICommandCodec<CollectOrderCommand>
{
    public void Write(BinaryWriter w, CollectOrderCommand c)
    {
        w.Write(c.OrderId);
        CodecHelpers.WriteCharacterId(w, c.Collector);
        CodecHelpers.WriteCharacterId(w, c.Artisan);
        w.Write(c.AutoEquip);
    }

    public CollectOrderCommand Read(BinaryReader r, long tick) =>
        new(r.ReadInt64(), CodecHelpers.ReadCharacterId(r), CodecHelpers.ReadCharacterId(r), r.ReadBoolean()) { Tick = tick };
}

public sealed class TransferWorkshopCommandCodec : ICommandCodec<TransferWorkshopCommand>
{
    public void Write(BinaryWriter w, TransferWorkshopCommand c)
    {
        w.Write(c.OldArtisanLastingId);
        CodecHelpers.WriteCharacterId(w, c.NewArtisan);
        w.Write((byte)c.ExpectedTrade);
    }

    public TransferWorkshopCommand Read(BinaryReader r, long tick) =>
        new(r.ReadUInt64(), CodecHelpers.ReadCharacterId(r), (ArtisanTrade)r.ReadByte()) { Tick = tick };
}

public sealed class OrderNetworkSnapshotCodec : ISnapshotExtraCodec<OrderNetworkSnapshot>
{
    public void Write(BinaryWriter w, OrderNetworkSnapshot s)
    {
        w.Write(s.Version);
        w.Write(s.GameHours);
        w.Write(s.Rules.RequireResearchedRecipes);
        w.Write(s.Rules.PriceMultiplier);
        w.Write(s.Rules.TimeMultiplier);
        w.Write(s.Rules.SeriesExtraFactor);
        w.Write(s.Rules.MaxQuantityPerLine);
        w.Write(s.Rules.ConcurrentOrdersPerArtisan);

        w.Write(s.SquadTrades.Count);
        foreach (var (sqId, trades) in s.SquadTrades)
        {
            w.Write(sqId);
            w.Write(trades.Armour);
            w.Write(trades.Weapon);
        }

        w.Write(s.Factions.Count);
        foreach (var (fIdx, f) in s.Factions)
        {
            w.Write(fIdx);
            w.Write(f.PlayerCats);
            w.Write(f.ResearchVersion);
            WriteStringList(w, f.UnlockedArmourIds);
            WriteStringList(w, f.UnlockedWeaponIds);

            w.Write(f.ActiveOrders.Count);
            foreach (var o in f.ActiveOrders) CodecHelpers.WriteOrderView(w, o);

            w.Write(f.HistoryOrders.Count);
            foreach (var o in f.HistoryOrders) CodecHelpers.WriteOrderView(w, o);

            w.Write(f.ImportedWorkshops.Count);
            foreach (var ws in f.ImportedWorkshops)
            {
                w.Write(ws.OldArtisanLastingId);
                CodecHelpers.WriteBoundedString(w, ws.OldArtisanName);
                w.Write((byte)ws.Trade);
                w.Write(ws.OrderCount);
                w.Write(ws.RemainingItems);
            }

            w.Write(f.Summary.ActiveOrders);
            w.Write(f.Summary.ReadyOrders);
            w.Write(f.Summary.HistoryOrders);
            w.Write(f.Summary.SuspendedWorkshops);
        }
    }

    public OrderNetworkSnapshot Read(BinaryReader r)
    {
        int version = r.ReadInt32();
        double gameHours = r.ReadDouble();
        var rules = new ServerOrderRules(
            r.ReadBoolean(),
            r.ReadSingle(),
            r.ReadSingle(),
            r.ReadSingle(),
            r.ReadInt32(),
            r.ReadInt32());

        int tradeCount = r.ReadInt32();
        if (tradeCount < 0 || tradeCount > 50_000) throw new InvalidDataException("Invalid SquadTrades count.");
        var trades = new Dictionary<int, (bool Armour, bool Weapon)>(tradeCount);
        for (int i = 0; i < tradeCount; i++)
            trades[r.ReadInt32()] = (r.ReadBoolean(), r.ReadBoolean());

        int factionCount = r.ReadInt32();
        if (factionCount < 0 || factionCount > 256) throw new InvalidDataException("Invalid Factions count.");
        var factions = new Dictionary<int, FactionOrderSnapshot>(factionCount);
        for (int i = 0; i < factionCount; i++)
        {
            int fIdx = r.ReadInt32();
            long cats = r.ReadInt64();
            long researchVer = r.ReadInt64();
            var armIds = ReadStringList(r);
            var wepIds = ReadStringList(r);

            int actCount = r.ReadInt32();
            if (actCount < 0 || actCount > 50_000) throw new InvalidDataException("Invalid active order count.");
            var active = new List<OrderView>(actCount);
            for (int j = 0; j < actCount; j++) active.Add(CodecHelpers.ReadOrderView(r));

            int histCount = r.ReadInt32();
            if (histCount < 0 || histCount > 50_000) throw new InvalidDataException("Invalid history order count.");
            var history = new List<OrderView>(histCount);
            for (int j = 0; j < histCount; j++) history.Add(CodecHelpers.ReadOrderView(r));

            int wsCount = r.ReadInt32();
            if (wsCount < 0 || wsCount > 50_000) throw new InvalidDataException("Invalid workshop count.");
            var workshops = new List<ImportedWorkshopView>(wsCount);
            for (int j = 0; j < wsCount; j++)
            {
                workshops.Add(new ImportedWorkshopView(
                    r.ReadUInt64(),
                    CodecHelpers.ReadBoundedString(r),
                    (ArtisanTrade)r.ReadByte(),
                    r.ReadInt32(),
                    r.ReadInt32()));
            }

            var summary = new OrderStoreSummary(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
            factions[fIdx] = new FactionOrderSnapshot(fIdx, cats, researchVer, armIds, wepIds, active, history, workshops, summary);
        }

        return new OrderNetworkSnapshot(version, gameHours, rules, trades, factions);
    }

    static void WriteStringList(BinaryWriter w, IReadOnlyList<string> list)
    {
        w.Write(list.Count);
        foreach (string s in list) CodecHelpers.WriteBoundedString(w, s);
    }

    static List<string> ReadStringList(BinaryReader r)
    {
        int count = r.ReadInt32();
        if (count < 0 || count > 50_000) throw new InvalidDataException("Invalid string list count.");
        var list = new List<string>(count);
        for (int i = 0; i < count; i++) list.Add(CodecHelpers.ReadBoundedString(r));
        return list;
    }
}
