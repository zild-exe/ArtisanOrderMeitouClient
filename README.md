# Artisan Order — Meitou Port

![Artisan Order](workshop_preview.png)

## Credits

- **Original mod:** *Artisan Order / Blacksmith Orders* (Steam Workshop `3812554509`, spun off from *The Mercenarie* `3798671709`) by **Maitre LaBuz**.
- **MeitouClient port:** Unofficial native C# code-mod port written for MeitouClient (no RE_Kenshi plugin or original DLL required).
- Original localization strings (`en`, `fr`, `pl`, `ru`) and GUI textures are sourced from the original mod.

---

An unofficial native MeitouClient port of **Artisan Order** (`BlacksmithOrdersMeitou`), allowing you to commission custom weapons and armour directly from Armoursmith and Weaponsmith NPCs.

## New & Modified Features

- **Native Meitou GPU UI:** Built directly on `MeitouUi` (`HoldPause: false`) so Cats and order progress update live without closing the window.
- **Real Kenshi item icons:** Shows actual weapon and armour icons in Catalogue, Basket, Confirmation, and Order Details (weapons in full view; armour corrected to true inventory footprint aspect ratio to prevent squishing).
- **Large-order lag fix:** Separates active orders from bounded finished history (`AutoPruneHistory`), uses O(1) death observation, caches filtered catalogs and trade capabilities, caches item base values with `ConcurrentDictionary`, and skips redundant snapshot rebuilds.
- **Configurable pricing, crafting & queue settings:** Adds Meitou Mod Settings for `PriceMultiplier`, `TimeMultiplier`, `SeriesExtraFactor`, `MaxQuantityPerLine` (up to `50`), and `ConcurrentOrdersPerArtisan` (`1–20`, FIFO queue).
- **Auto-equip on claim:** Equips claimed weapons and armour into empty equipment slots first before placing overflow or extra copies in inventory/backpack.
- **Live countdown & time-cheat support:** Displays real-time remaining time in hours and minutes (`h` / `min`), properly handles Meitou time-cheat fast-forward (chaining leftover queue time) and rewind.
- **Improved catalogue browsing:** Live keyboard search (`Search equipment`), fixed `AttachSlot` armour categorization (`Body armour`, `Trousers`, `Helmets`, etc.), scrollable floating quality dropdown that does not scroll or dim the background, and configurable pagination (`30` rows/page default).
- **Clear order feedback:** Optimistic Cats and `In progress` updates on order placement, full-width quality text in Order Details, and dark green progress bar for `Collected` orders.
- **Clean dialogue flow:** Detects Armoursmith/Weaponsmith shops from live trade data (no name heuristics) and auto-closes the dialogue window when opening the panel.
- **Safer save persistence:** Uses framed binary save data (`BOM1` via `IModSaveData`) inside `meitou-mods/blacksmith-orders.dat` with per-record corruption recovery, plus `Import` recovery for active orders.

## Requirements

- **MeitouClient** supporting code-mod **`apiVersion: 7`** or newer (no hard `gameVersion` upper cap).
- No RE_Kenshi plugin or original `BlacksmithOrders.dll` is required.

## Installation

1. Download the latest release package and copy the `BlacksmithOrdersMeitou` folder into `<Kenshi>\mods\`.
2. Enable `BlacksmithOrdersMeitou` in **Meitou Launcher**.
3. Configure options under **Settings -> Mods -> BlacksmithOrdersMeitou**.

## How to Use

1. Speak to an **Armoursmith** or **Weaponsmith** NPC and choose the order dialogue option.
2. Pick items, quality/model, and quantity, then add them to your **Basket** and confirm the order.
3. Track crafting time in **My Orders** (dark green bar = collected) and claim completed gear from the same artisan.

## Mod Settings (`Settings -> Mods -> BlacksmithOrdersMeitou`)

| Group | Setting | Default |
| :--- | :--- | :--- |
| General | Language | `auto` (`en`, `fr`, `pl`, `ru`) |
| General | Notify when order ready | `On` |
| General | Require researched blueprints | `On` |
| General | Auto-equip claimed gear | `On` |
| Pricing & Crafting | Price multiplier | `1.25` (+25%) |
| Pricing & Crafting | Crafting time multiplier | `1.0` |
| Pricing & Crafting | Bulk quantity time factor | `0.75` |
| Pricing & Crafting | Max quantity per line | `10` |
| Pricing & Crafting | Concurrent orders per artisan | `1` (FIFO) |
| Performance | Auto-prune finished history | `On` |
| Performance | Max history per artisan | `30` |
| Performance | Max total history | `150` |
| Performance | Rows per page | `30` |
| Performance | Clear completed history | Button |

## Repository Layout

```text
.
├── meitou.json              # MeitouClient mod manifest (apiVersion: 7)
├── build.ps1                # 1-click build & package script (auto-picks latest Meitou version)
├── ARCHITECTURE.md          # Developer guide (file map, data flow, invariants, edit guide)
├── workshop_preview.png     # Steam Workshop / README cover image
├── src/                     # C# source code (.NET 11)
│   └── BlacksmithOrdersMeitou.csproj
├── assets/                  # Non-code mod assets copied into releases
│   ├── BlacksmithOrdersMeitou.mod
│   ├── Localization/        # en, fr, pl, ru
│   └── gui/                 # Surface, workshop, emblem, and icon PNGs
└── release/                 # Git-ignored packaged mod output
    └── BlacksmithOrdersMeitou/
```

## Build & Package

Requirements: **.NET SDK 11** and a local **MeitouClient** installation.

```powershell
.\build.ps1
```

Optional `-Install` switch copies the packaged mod directly into `Kenshi\mods\BlacksmithOrdersMeitou\`:

```powershell
.\build.ps1 -Install
```

For developer notes and invariants, see [ARCHITECTURE.md](ARCHITECTURE.md).

## Feedback & Contributions

Found a bug, compatibility issue, or have a suggestion? Feel free to open an issue or pull request on GitHub.
