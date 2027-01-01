using System.Collections.Concurrent;
using Meitou.Data;
using Meitou.Data.Characters;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.Gameplay.Economy;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Population;
using Meitou.Simulation.Trading;

namespace BlacksmithOrdersMeitou;

public sealed record WeaponGradeOption(
    string ManufacturerId,
    string ManufacturerName,
    string ModelId,
    string ModelName,
    int Level)
{
    public string DisplayLabel =>
        string.IsNullOrEmpty(ManufacturerName) ? ModelName : $"{ModelName} ({ManufacturerName})";
}

public sealed record CatalogEntry(
    string RecordId,
    string Name,
    bool IsWeapon,
    int Category);

/// <summary>
/// Caches unlocked armour/weapon recipes and weapon model/manufacturer definitions.
/// Rebuilds ONLY when ResearchState.Version changes (O(1) cache hit on UI open/filter).
/// </summary>
public sealed class CatalogCache
{
    readonly GameDatabase _db;
    readonly PriceConstants _prices;
    readonly List<WeaponGradeOption> _weaponGrades;
    readonly ConcurrentDictionary<(string RecordId, bool IsWeapon, int ArmourQuality, string MakerId, int WeaponLevel), int> _baseValueCache = new();

    readonly Dictionary<ResearchState, (long Version, List<CatalogEntry> Armour, List<CatalogEntry> Weapons)> _byResearch = new();
    List<CatalogEntry>? _allArmourEntries;
    List<CatalogEntry>? _allWeaponEntries;
    (int Version, int Faction, ArtisanTrade Trade, long ResearchVer) _replicaCacheKey = (-1, -1, ArtisanTrade.None, -1);
    List<CatalogEntry> _replicaCachedEntries = [];

    public CatalogCache(GameDatabase db)
    {
        _db = db;
        _prices = PriceConstants.FromDatabase(db);
        _weaponGrades = BuildWeaponGrades(db);
    }

    public PriceConstants Prices => _prices;
    public IReadOnlyList<WeaponGradeOption> WeaponGrades => _weaponGrades;

    public IReadOnlyList<CatalogEntry> GetEntries(ResearchState research, ArtisanTrade trade, bool requireResearched = true)
    {
        if (!requireResearched)
        {
            EnsureAllCraftableBuilt();
            return trade == ArtisanTrade.Weapon ? _allWeaponEntries! : _allArmourEntries!;
        }

        var cached = GetOrBuildForResearch(research);
        return trade == ArtisanTrade.Weapon ? cached.Weapons : cached.Armour;
    }

    public IReadOnlyList<CatalogEntry> BuildEntriesFromIds(int snapshotVersion, int factionIndex, long researchVersion, ArtisanTrade trade, IReadOnlyList<string> ids)
    {
        var key = (snapshotVersion, factionIndex, trade, researchVersion);
        if (key == _replicaCacheKey) return _replicaCachedEntries;

        bool isWeapon = trade == ArtisanTrade.Weapon;
        var list = new List<CatalogEntry>(ids.Count);
        foreach (string id in ids)
        {
            if (_db.Find(id) is not { } rec) continue;
            if (isWeapon && rec.Type == FcsRecordType.Weapon)
                list.Add(new CatalogEntry(rec.StringId, rec.Name, IsWeapon: true, Category: 0));
            else if (!isWeapon && rec.Type == FcsRecordType.Armour)
                list.Add(new CatalogEntry(rec.StringId, rec.Name, IsWeapon: false, ClassifyArmourCategory(rec)));
        }

        _replicaCacheKey = key;
        _replicaCachedEntries = list;
        return list;
    }

    public int ComputeBaseValue(string recordId, bool isWeapon, int armourQuality, string manufacturerId, int weaponLevel)
    {
        var key = (recordId, isWeapon, armourQuality, manufacturerId, weaponLevel);
        if (_baseValueCache.TryGetValue(key, out int cached)) return cached;

        int value = 0;
        if (_db.Find(recordId) is { } record)
        {
            if (isWeapon)
            {
                GameRecord? maker = string.IsNullOrEmpty(manufacturerId) ? null : _db.Find(manufacturerId);
                value = Math.Max(0, ItemValue.Of(_db, record, weaponLevel, applyCategoryMult: true, _prices, maker));
            }
            else
            {
                value = Math.Max(0, ItemValue.Of(_db, record, armourQuality, applyCategoryMult: true, _prices));
            }
        }

        _baseValueCache.TryAdd(key, value);
        return value;
    }

    (long Version, List<CatalogEntry> Armour, List<CatalogEntry> Weapons) GetOrBuildForResearch(ResearchState research)
    {
        if (_byResearch.TryGetValue(research, out var cached) && cached.Version == research.Version)
            return cached;

        var armour = new List<CatalogEntry>();
        var weapons = new List<CatalogEntry>();

        foreach (var (kind, id) in research.UnlockedCrafts)
        {
            if (kind == CraftKind.Armour && _db.Find(id) is { Type: FcsRecordType.Armour } armourRec)
            {
                int category = ClassifyArmourCategory(armourRec);
                armour.Add(new CatalogEntry(armourRec.StringId, armourRec.Name, IsWeapon: false, category));
            }
            else if (kind == CraftKind.Weapon && _db.Find(id) is { Type: FcsRecordType.Weapon } weaponRec)
            {
                weapons.Add(new CatalogEntry(weaponRec.StringId, weaponRec.Name, IsWeapon: true, Category: 0));
            }
        }

        armour.Sort(static (a, b) =>
        {
            int cmp = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return cmp != 0 ? cmp : string.Compare(a.RecordId, b.RecordId, StringComparison.Ordinal);
        });
        weapons.Sort(static (a, b) =>
        {
            int cmp = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return cmp != 0 ? cmp : string.Compare(a.RecordId, b.RecordId, StringComparison.Ordinal);
        });

        var built = (research.Version, armour, weapons);
        _byResearch[research] = built;
        return built;
    }

    void EnsureAllCraftableBuilt()
    {
        if (_allArmourEntries is not null && _allWeaponEntries is not null) return;

        var everArmour = new HashSet<string>(StringComparer.Ordinal);
        var everWeapon = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rec in _db.OfType(FcsRecordType.Research))
        {
            var rdata = ResearchData.From(rec);
            foreach (var (kind, id, _) in rdata.EnableCrafts)
            {
                if (kind == CraftKind.Armour) everArmour.Add(id);
                else if (kind == CraftKind.Weapon) everWeapon.Add(id);
            }
        }

        var armour = new List<CatalogEntry>(everArmour.Count);
        foreach (string id in everArmour)
        {
            if (_db.Find(id) is { Type: FcsRecordType.Armour } armourRec)
                armour.Add(new CatalogEntry(armourRec.StringId, armourRec.Name, IsWeapon: false, ClassifyArmourCategory(armourRec)));
        }

        var weapons = new List<CatalogEntry>(everWeapon.Count);
        foreach (string id in everWeapon)
        {
            if (_db.Find(id) is { Type: FcsRecordType.Weapon } weaponRec)
                weapons.Add(new CatalogEntry(weaponRec.StringId, weaponRec.Name, IsWeapon: true, Category: 0));
        }

        armour.Sort(static (a, b) =>
        {
            int cmp = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return cmp != 0 ? cmp : string.Compare(a.RecordId, b.RecordId, StringComparison.Ordinal);
        });
        weapons.Sort(static (a, b) =>
        {
            int cmp = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return cmp != 0 ? cmp : string.Compare(a.RecordId, b.RecordId, StringComparison.Ordinal);
        });

        _allArmourEntries = armour;
        _allWeaponEntries = weapons;
    }

    /// <summary>
    /// Detects which artisan trade(s) an NPC merchant supports by inspecting its squad template vendor lists and live shop stock.
    /// </summary>
    public static (bool Armour, bool Weapon) DetectTrades(World world, CharacterCold cold, PopulationData population)
    {
        if (cold.Faction == population.PlayerFactionOf(world) || cold.Medical?.Dead == true) return (false, false);

        var squad = world.Squads.Find(cold.SquadId);
        return squad is null ? (false, false) : DetectTradesForSquad(squad, population.Db);
    }

    public static (bool Armour, bool Weapon) DetectTradesForSquad(Meitou.Simulation.Factions.Squad squad, GameDatabase db)
    {
        if (squad.Shop is not { } shop) return (false, false);

        bool hasArmour = false;
        bool hasWeapon = false;

        // 1. Live shop stock (works for modded traders & custom inventories too).
        foreach (var item in shop.Stock.Items)
        {
            if (item.Type == FcsRecordType.Armour) hasArmour = true;
            else if (item.Type == FcsRecordType.Weapon) hasWeapon = true;
            if (hasArmour && hasWeapon) return (true, true);
        }

        // 2. Squad template vendor lists (covers restocking or momentarily sold-out merchants).
        if (db.Find(squad.TemplateId) is { Type: FcsRecordType.SquadTemplate } templateRec)
        {
            foreach (var link in templateRec.GetReferences("vendors"))
            {
                if (db.Find(link.TargetStringId) is not { Type: FcsRecordType.VendorList } vlRec) continue;
                var vl = VendorList.From(db, vlRec);
                foreach (var entry in vl.Entries)
                {
                    if (entry.Type == FcsRecordType.Armour) hasArmour = true;
                    else if (entry.Type == FcsRecordType.Weapon) hasWeapon = true;
                    if (hasArmour && hasWeapon) return (true, true);
                }
            }
        }

        return (hasArmour, hasWeapon);
    }

    static List<WeaponGradeOption> BuildWeaponGrades(GameDatabase db)
    {
        var seen = new HashSet<(string ModelId, int Level)>();
        var result = new List<WeaponGradeOption>();

        // Prefer non-PLAYER_WEAPONS makers first so standard smithing/edge/meitou names are deterministic and clean.
        var makers = db.OfType(FcsRecordType.WeaponManufacturer)
            .OrderBy(m => string.Equals(m.StringId, "PLAYER_WEAPONS", StringComparison.Ordinal) ? 1 : 0)
            .ThenBy(m => m.StringId, StringComparer.Ordinal);

        foreach (var maker in makers)
        {
            float overall = maker.GetFloat("overall level");
            foreach (var reference in maker.GetReferences("weapon models"))
            {
                if (reference.Values.Value0 == 0) continue;
                if (db.Find(reference.TargetStringId) is not { Type: FcsRecordType.MaterialSpecsWeapon } model) continue;

                int level = Math.Max(1, (int)(reference.Values.Value0 + overall));
                if (!seen.Add((model.StringId, level))) continue;

                result.Add(new WeaponGradeOption(maker.StringId, maker.Name, model.StringId, model.Name, level));
            }
        }

        result.Sort(static (a, b) =>
        {
            int cmp = a.Level.CompareTo(b.Level);
            if (cmp != 0) return cmp;
            return string.Compare(a.ModelName, b.ModelName, StringComparison.OrdinalIgnoreCase);
        });

        return result;
    }

    /// <summary>
    /// Maps FCS ARMOUR slot values (AttachSlot enum) to Localization category indices:
    /// 1=Helmets, 2=Body armour (default when slot is omitted), 3=Shirts, 4=Trousers, 5=Boots, 6=Other, 7=Arms/gloves, 8=Bags.
    /// </summary>
    static int ClassifyArmourCategory(GameRecord armour)
    {
        int slot = armour.GetInt("slot", (int)AttachSlot.Body);
        return (AttachSlot)slot switch
        {
            AttachSlot.Hat => 1,
            AttachSlot.Body => 2,
            AttachSlot.Shirt => 3,
            AttachSlot.Legs => 4,
            AttachSlot.Boots => 5,
            AttachSlot.Gloves => 7,
            AttachSlot.Backpack => 8,
            _ => 6,
        };
    }
}
