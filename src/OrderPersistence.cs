using System.Text;

namespace BlacksmithOrdersMeitou;

/// <summary>
/// Compact, deterministic, corruption-tolerant binary persistence for IModSaveData.
/// Every order is length-prefixed so a single corrupt record is skipped without losing the rest.
/// </summary>
public static class OrderPersistence
{
    const uint Magic = 0x424F4D31; // "BOM1"
    const ushort FormatVersion = 2;
    const int MaxOrdersSafetyCap = 50_000;
    const int MaxLinesPerOrder = 256;
    const int MaxRecordBytes = 1024 * 1024;

    public sealed record LoadedData(long NextOrderId, double NextCheckHour, List<ArtisanOrder> Orders, int SkippedCorrupt);

    public static void Write(Stream stream, long nextOrderId, double nextCheckHour, IEnumerable<ArtisanOrder> orders)
    {
        var sorted = orders.OrderBy(o => o.OrderId).ToList();

        using var bw = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        bw.Write(Magic);
        bw.Write(FormatVersion);
        bw.Write(nextOrderId);
        bw.Write(nextCheckHour);
        bw.Write(sorted.Count);

        using var buffer = new MemoryStream(256);
        using var rec = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);

        foreach (var order in sorted)
        {
            buffer.SetLength(0);
            WriteOrder(rec, order);
            rec.Flush();

            int len = (int)buffer.Length;
            bw.Write(len);
            bw.Write(buffer.GetBuffer(), 0, len);
        }

        bw.Flush();
    }

    public static LoadedData Read(Stream stream)
    {
        var orders = new List<ArtisanOrder>();
        int skipped = 0;

        using var br = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (stream.Length - stream.Position < sizeof(uint) + sizeof(ushort) + sizeof(long) + sizeof(double) + sizeof(int))
            return new LoadedData(1, 0, orders, 1);

        uint magic = br.ReadUInt32();
        ushort version = br.ReadUInt16();
        if (magic != Magic || version is not (1 or FormatVersion))
            return new LoadedData(1, 0, orders, 1);

        long nextOrderId = br.ReadInt64();
        double nextCheckHour = br.ReadDouble();
        if (!double.IsFinite(nextCheckHour) || nextCheckHour < 0) nextCheckHour = 0;

        int count = br.ReadInt32();
        if (count < 0 || count > MaxOrdersSafetyCap)
            return new LoadedData(Math.Max(1, nextOrderId), nextCheckHour, orders, 1);

        long maxSeenId = 0;
        for (int i = 0; i < count; i++)
        {
            if (stream.Length - stream.Position < sizeof(int))
            {
                skipped += count - i;
                break;
            }

            int recordLength = br.ReadInt32();
            if (recordLength <= 0 || recordLength > MaxRecordBytes || stream.Length - stream.Position < recordLength)
            {
                skipped++;
                break; // Framing lost (truncation/corrupt length); keep all previous valid orders.
            }

            byte[] payload = br.ReadBytes(recordLength);
            if (TryReadOrder(payload, version, out var order) && order is not null)
            {
                orders.Add(order);
                if (order.OrderId > maxSeenId) maxSeenId = order.OrderId;
            }
            else
            {
                skipped++;
            }
        }

        return new LoadedData(Math.Max(nextOrderId, maxSeenId + 1), nextCheckHour, orders, skipped);
    }

    static void WriteOrder(BinaryWriter w, ArtisanOrder o)
    {
        w.Write(o.OrderId);
        w.Write(o.ArtisanLastingId);
        w.Write(o.ArtisanName);
        w.Write((byte)o.Trade);
        w.Write((byte)o.Status);
        w.Write(o.CreatedAtHour);
        w.Write(o.StartedAtHour);
        w.Write(o.CompletedAtHour);
        w.Write(o.TotalDurationHours);
        w.Write(o.RemainingHoursWhenSuspended);
        w.Write(o.TotalPaid);
        byte flags = 0;
        if (o.ReadyNotified) flags |= 1;
        if (o.DeathNotified) flags |= 2;
        if (o.IsImportedWorkshop) flags |= 4;
        w.Write(flags);
        w.Write(o.OwnerFactionIndex);

        w.Write(o.Lines.Count);
        foreach (var l in o.Lines)
        {
            w.Write(l.RecordId);
            w.Write(l.Name);
            w.Write(l.IsWeapon);
            w.Write(l.ArmourQuality);
            w.Write(l.ManufacturerId);
            w.Write(l.ModelId);
            w.Write(l.WeaponLevel);
            w.Write(l.QualityLabel);
            w.Write(l.BaseValue);
            w.Write(l.UnitPrice);
            w.Write(l.OrderedQty);
            w.Write(l.CollectedQty);
            w.Write(l.DurationHours);
        }
    }

    static bool TryReadOrder(byte[] payload, ushort version, out ArtisanOrder? order)
    {
        order = null;
        try
        {
            using var ms = new MemoryStream(payload, writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8);

            long orderId = r.ReadInt64();
            ulong artisanId = r.ReadUInt64();
            string artisanName = r.ReadString();
            var trade = (ArtisanTrade)r.ReadByte();
            var status = (OrderStatus)r.ReadByte();
            double createdAt = r.ReadDouble();
            double startedAt = r.ReadDouble();
            double completedAt = r.ReadDouble();
            double totalDuration = r.ReadDouble();
            double remainingSuspended = r.ReadDouble();
            long totalPaid = r.ReadInt64();
            byte flags = r.ReadByte();
            int ownerFactionIndex = version >= 2 ? r.ReadInt32() : -1;

            int lineCount = r.ReadInt32();
            if (orderId <= 0 || trade is not (ArtisanTrade.Armour or ArtisanTrade.Weapon)) return false;
            if ((byte)status > (byte)OrderStatus.Suspended) return false;
            if (lineCount < 1 || lineCount > MaxLinesPerOrder) return false;
            if (!double.IsFinite(createdAt) || !double.IsFinite(startedAt) || !double.IsFinite(completedAt)
                || !double.IsFinite(totalDuration) || !double.IsFinite(remainingSuspended))
                return false;

            var lines = new List<OrderLine>(lineCount);
            for (int i = 0; i < lineCount; i++)
            {
                string recordId = r.ReadString();
                string name = r.ReadString();
                bool isWeapon = r.ReadBoolean();
                int armourQuality = r.ReadInt32();
                string manufacturerId = r.ReadString();
                string modelId = r.ReadString();
                int weaponLevel = r.ReadInt32();
                string qualityLabel = r.ReadString();
                int baseValue = r.ReadInt32();
                int unitPrice = r.ReadInt32();
                int orderedQty = r.ReadInt32();
                int collectedQty = r.ReadInt32();
                double durationHours = r.ReadDouble();

                if (string.IsNullOrEmpty(recordId) || orderedQty < 1 || orderedQty > OrderRules.HardMaxQuantity
                    || collectedQty < 0 || collectedQty > orderedQty || !double.IsFinite(durationHours) || durationHours < 0)
                    return false;

                lines.Add(new OrderLine
                {
                    RecordId = recordId,
                    Name = name,
                    IsWeapon = isWeapon,
                    ArmourQuality = Math.Clamp(armourQuality, 0, 100),
                    ManufacturerId = manufacturerId,
                    ModelId = modelId,
                    WeaponLevel = Math.Max(0, weaponLevel),
                    QualityLabel = qualityLabel,
                    BaseValue = Math.Max(0, baseValue),
                    UnitPrice = Math.Max(0, unitPrice),
                    OrderedQty = orderedQty,
                    CollectedQty = collectedQty,
                    DurationHours = durationHours,
                });
            }

            if (ms.Position != ms.Length) return false;

            order = new ArtisanOrder
            {
                OrderId = orderId,
                OwnerFactionIndex = ownerFactionIndex,
                ArtisanLastingId = artisanId,
                ArtisanName = artisanName,
                Trade = trade,
                Status = status,
                CreatedAtHour = createdAt,
                StartedAtHour = startedAt,
                CompletedAtHour = completedAt,
                TotalDurationHours = Math.Max(0.0, totalDuration),
                RemainingHoursWhenSuspended = Math.Max(0.0, remainingSuspended),
                TotalPaid = Math.Max(0L, totalPaid),
                ReadyNotified = (flags & 1) != 0,
                DeathNotified = (flags & 2) != 0,
                IsImportedWorkshop = (flags & 4) != 0,
                Lines = lines,
            };
            return true;
        }
        catch
        {
            return false;
        }
    }
}
