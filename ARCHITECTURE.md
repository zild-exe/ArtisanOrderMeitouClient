# Architecture & Modding Guide

Quick reference for developers modifying **Blacksmith Orders (MeitouClient Port)**.

## File Map (`src/`)

| File | Responsibility |
| :--- | :--- |
| `BlacksmithOrdersMod.cs` | `IMod` entry point. Wires `ModLocale`, `BlacksmithSettings`, `CatalogCache`, `BlacksmithPanelSession`, `ItemIconBridge`, `OrderSystem`, dialogue hook, and `MeitouUi.AddPanel`. |
| `OrderModel.cs` | Data types, view snapshots, order statuses, and crafting rules (price multiplier, duration tiers `6/12/15/20/24h`, series formula, armour grades, `HardMaxQuantity = 50`, `FormatDuration`). |
| `OrderCommands.cs` | `SimCommand` records queued from UI/settings into the simulation tick (`PlaceOrderCommand`, `CollectOrderCommand`, `TransferWorkshopCommand`, `SyncSettingsCommand`, `ClearHistoryCommand`). |
| `OrderSystem.cs` | Deterministic simulation system (`ITickSystem`, `IStateHashed`, `IModSaveData`, `IWorldReady`, `ICharacterDeathObserver`). Manages active orders vs. bounded history, artisan shop trade cache, FIFO queue (`ConcurrentOrdersPerArtisan`), time-cheat handling, auto-equip collection, death loss, and `Import` recovery. |
| `OrderPersistence.cs` | Framed binary save format (`BOM1`) stored in `meitou-mods/blacksmith-orders.dat` inside the save folder. Per-record length prefix allows skipping corrupt/truncated entries without wiping valid orders. |
| `CatalogCache.cs` | Caches unlocked recipes (keyed by `research.Version`), weapon grades (`"PLAYER_WEAPONS"` sorted last), FCS `AttachSlot` armour categories, live shop trade detection, and thread-safe `ComputeBaseValue` cache. |
| `Settings.cs` | Defines Meitou Mod Settings (`[Setting]` attributes across `General`, `Pricing & Crafting`, and `Performance`). |
| `Localization.cs` | Loads `Localization/{en,fr,pl,ru}.json` with fallback to `en.json`. |
| `ItemIconBridge.cs` | One-time compiled `Expression` delegate bridge to Meitou's item icon renderer. Full weapon view for weapons; inventory-footprint aspect-ratio correction for armour; safe PNG fallback if internal helpers change. |
| `BlacksmithUi.cs` | Native GPU Meitou panel (`1280x800`, `HoldPause: false`): Catalogue, Search, scrollable Quality dropdown, Basket, Confirm, My Orders (live countdown + dark green completed bar), Order Details, and NPC dialogue reply injection. |

## Data Flow

```text
Dialogue reply / UI click / Setting change
        │
        ▼ (never mutates world directly)
  SimCommand queued via Enqueue(...)
        │
        ▼ (simulation tick: Inputs / serial phase)
   OrderSystem applies changes + hashes state
        │
        ▼ (only when version / research / Cats changes)
  Immutable UI snapshot published to BlacksmithPanelSession
        │
        ▼
  BlacksmithUi renders frame (with optimistic Cats/pending order feedback)
```

## Key Invariants (Do Not Break)

- **Determinism:** Never mutate world state from UI callbacks or outside ticks. Use `SimCommand` + `Enqueue`. Keep `IStateHashed.Hash` in sync with persisted order state.
- **No `gameVersion` lock:** Keep `apiVersion: 7` (lowest supporting `MeitouUi`) and avoid adding a strict upper `gameVersion` cap in `meitou.json` unless a newer API is actually required.
- **Public APIs only:** Do not rely on `internal` Meitou members (e.g., `PlayerRoster.IsPlayed`, `GameRecord.IntTable`, `CraftBench.PlayerWeapons`). `ItemIconBridge` wraps internal icon rendering behind compiled delegates with safe fallbacks.
- **Save compatibility:** Never change `id` (`"blacksmith-orders"`) in `meitou.json` or players lose saved orders. Keep `BOM1` binary reading backward-compatible if adding fields.
- **Armour categories (`AttachSlot`):** `Hat = 3`, `Body = 5` (default when missing), `Legs = 6`, `Shirt = 8`, `Boots = 9`, `Gloves = 10`, `Backpack = 12`, else `Other`.
- **Order history bounds:** `OrderSystem` separates active orders from collected/lost history so large saves stay fast.
- **Image constraints:** Meitou requires mod PNGs to be `<= 8 MB`, `<= 1024px` per side, and `<= 64` files per mod. Current `assets/gui/` has 25 PNGs, all referenced in `BlacksmithUi.cs`.
- **Dropdown scroll isolation:** While a quality dropdown is open, `BlacksmithUi` renders a frozen non-scrollable clip well and uses `blockClick` (not `disabled`) so the background does not dim or steal wheel scrolling.
- **Time-cheat support:** `OrderSystem` chains `StartedAtHour` on fast-forward and shifts active start times back when `now + 0.001 < _lastObservedHour` on rewind.

## Quick Guide: Where to Edit What?

- **Change default price / crafting time / queue rules:** `src/Settings.cs` and `src/OrderModel.cs`.
- **Add a new Mod Setting:** Add property to `src/Settings.cs` -> add field to `SyncSettingsCommand` in `src/OrderCommands.cs` -> wire in `src/BlacksmithOrdersMod.cs` -> apply in `src/OrderSystem.cs`.
- **Add or edit translations:** Edit `assets/Localization/{en,fr,pl,ru}.json`, or add a new `<lang>.json` and add the code to `BlacksmithSettings.LanguageChoices` / `[Setting(Options = ...)]`.
- **Change UI layout, colors, or icon sizes:** `src/BlacksmithUi.cs` (note: keep `HoldPause: false` so Cats/orders update while open).
- **Fix weapon/armour icon rendering:** `src/ItemIconBridge.cs`.
- **Fix category sorting bugs:** `src/CatalogCache.cs`.
- **Fix save/load format:** `src/OrderPersistence.cs` (bump magic/version header if breaking `BOM1`).
- **Update for a breaking Meitou release:** Run `.\build.ps1` against the newest Meitou folder, fix compile errors, bump `version` in `meitou.json`, and test.

## Verification

1. Build and package:
   ```powershell
   .\build.ps1
   ```
   Output goes to `release\BlacksmithOrdersMeitou\` (32 files).
2. Determinism check (use a save with >= 64 characters when possible):
   ```powershell
   "<MeitouDir>\meitou-tools.exe" mod-check "<SaveFolder>" --mod "release\BlacksmithOrdersMeitou" --ticks 120
   ```
   Expected: `PASS 120 ticks agree run to run and across thread counts`.
