# Artisan Order - Meitou Port

![Artisan Order](workshop_preview.png)

## Credits

- **Original mod:**\
  [Artisan Order](https://steamcommunity.com/sharedfiles/filedetails/?id=3812554509) by **Maitre LaBuz**.
- **MeitouClient port:**\
  Unofficial native C# code-mod port written for MeitouClient (no RE_Kenshi plugin or original DLL required).
- Original localization strings (`en`, `fr`, `pl`, `ru`) and GUI textures are sourced from the original mod.

---

> If the original author (**Maitre LaBuz**) would like this repository or port taken down, mention it and this repo will be removed.

An unofficial native MeitouClient port of **Artisan Order** (`BlacksmithOrdersMeitou`), allowing you to commission custom weapons and armour directly from Armoursmith and Weaponsmith NPCs.

## New & Modified Features

- **Live native UI:**\
  Cats and order progress update in real time without closing the window.
- **Real item icons:**\
  Displays actual weapon and armour icons with corrected proportions (no squished armour or cropped weapons).
- **Smoother with many orders:**\
  Automatically limits old completed history and caches data to prevent lag in long saves.
- **Customizable crafting rules:**\
  Adjust price multiplier, crafting speed, bulk time cost, max quantity per item, and how many orders an artisan works on at once from Mod Settings.
- **Auto-equip on claim:**\
  Equips claimed weapons and armour into empty slots automatically before putting extras in your inventory.
- **Live countdown & time-cheat support:**\
  Shows remaining time in hours and minutes, and works properly when forwarding or rewinding time in Meitou.
- **Easier browsing:**\
  Search by name, fixed armour categories, scrollable quality dropdown (without dimming or scrolling the list behind it), and 30 items per page by default.
- **Clearer order view:**\
  Full quality text in Order Details and a dark green progress bar for collected orders.
- **Cleaner shop dialogue:**\
  Only shows order options on real Armoursmith and Weaponsmith NPCs, and closes the dialogue box automatically when opening the catalogue.
- **Safer saves:**\
  Keeps mod order data separate from vanilla save files, protects against corrupted entries, and lets you transfer active orders after an import.
- **Multiplayer support (not tested yet):**\
  Added host/client sync (API 9+), server-enforced economy/crafting settings, per-faction wallets and research, and anti-exploit validation (range, ownership, alive/conscious checks, and grade/price verification).

## Requirements

- **Requires:** A recent version of MeitouClient (API 9+). It may not work on older versions, and future Meitou updates should keep working as long as they don't break/change the mod APIs it uses.
- **No RE_Kenshi required.** The original Workshop mod does not need to be enabled.

## Installation

1. Subscribe on [Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3867112164), or download the latest release package and copy the `BlacksmithOrdersMeitou` folder into `<Kenshi>\mods\`.
2. Enable `BlacksmithOrdersMeitou` in **Meitou Launcher**.

## How to Use

To see and order an item in a vendor's catalog, you need to unlock its research first.
If you'd rather order anything right away without researching, just turn off "Require researched blueprints" in Settings -> Mods -> BlacksmithOrdersMeitou.

- Speak to an **Armoursmith** or **Weaponsmith** NPC and select the order dialogue option.
- Pick the gear you want, set its quality and quantity, add it to your **Basket**, and confirm the order.

## Multiplayer Notes

**WORKS ON MULTIPLAYER (NOT TESTED).**

- **How it works:**\
  Each faction keeps its own money, unlocked research, and orders, and you need to be near the artisan to place or collect an order.
- **Host / server controls:**\
  Price, crafting time, research requirement, max quantity, concurrent orders, notifications, and history limits (plus the Clear history button) are set by the host and apply to everyone.
- **Players control:**\
  Each player can still pick their own Language, Rows per page, and Auto-equip on claim without affecting anyone else.

## Mod Settings (`Settings -> Mods -> BlacksmithOrdersMeitou`)

### General
- **Language:**\
  Interface language (`auto`, `en`, `fr`, `pl`, `ru`). `auto` follows your game language. *(Default: `auto`)*
- **Notify when order ready:**\
  Posts a notification message when an artisan finishes your full order. *(Default: `On`)*
- **Require researched blueprints:**\
  When enabled, only shows items unlocked by your research (original rule). Disable to order all craftable gear immediately. *(Default: `On`)*
- **Auto-equip claimed gear:**\
  Equips claimed weapons and armour into empty equipment slots first before placing overflow or extra copies in your inventory. *(Default: `On`, client-side)*

### Pricing & Crafting
- **Price multiplier:**\
  Scales the base item price (`0.1`-`5.0`). `1.25` adds a +25% service fee (original rule). *(Default: `1.25`)*
- **Crafting time multiplier:**\
  Scales crafting duration (`0.05`-`5.0`). `1.0` uses the original 6-24h tiers; lower values craft faster. *(Default: `1.0`)*
- **Bulk quantity time factor:**\
  Extra duration fraction added per additional copy of the same item (`0.0`-`1.0`). `0.75` adds +75% per extra copy. *(Default: `0.75`)*
- **Max quantity per line:**\
  Maximum copies allowed per item and quality in a single order (`1`-`50`). *(Default: `10`)*
- **Concurrent orders per artisan:**\
  How many orders each artisan crafts at the same time (`1`-`20`). `1` keeps the original FIFO queue. *(Default: `1`)*

### Performance
- **Auto-prune finished history:**\
  Automatically drops the oldest collected/lost orders to prevent lag and save bloat. *(Default: `On`)*
- **Max history per artisan:**\
  Maximum collected/lost orders kept per artisan (`5`-`500`, shown when auto-prune is on). *(Default: `30`)*
- **Max total history:**\
  Maximum collected/lost orders kept across all artisans (`10`-`2000`, shown when auto-prune is on). *(Default: `150`)*
- **Rows per page:**\
  Limits how many catalogue items or orders are drawn per page for smooth FPS (`5`-`100`). *(Default: `30`)*
- **Clear completed history:**\
  Button that immediately removes all collected and lost orders from the current save. *(Host only in multiplayer)*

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
