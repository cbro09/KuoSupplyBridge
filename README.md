# KuoSupplyBridge

Thin, zero-compile-dependency **server-only** (`"serverOnly": true`, `"apiVersion": 11`) MeitouClient C# bridge connecting **KUO: Standalone** (`KuoLivingWorld`) wars, sieges, and raids into **PZA's Supply Lines** (`SupplyLines.Meitou` `EconomyApi` v4).

## Features

- **Mobilization logistics** — deducts staging town treasury cats, food, and arms when KUO launches a siege or raid (`ChargeMobilization`).
- **Live siege pressure** — sets Supply Lines `Besieged` flags and drains town food/arms/meds each hour while an assault stands at the walls (`DrainBesiegedTowns`). Safely tracks overlapping sieges so flags clear only when all sieges end.
- **Off-screen caravan ambushes** — watches KUO's `Warfare.Ambushes` counter and town `pressure` map to bump road hazard and drain food/arms from pressured towns (`AmbushSupplyDisruption`, `AmbushFoodDrain`, `AmbushArmsDrain`), so off-screen ambush campaigns feed straight into town shortages, army scaling, and daily war exhaustion.
- **Hourly road-risk decay** — decrements Supply Lines `RoadEdge.HostileBandsNear` each hour (automatically skipped if `Dustlife` is loaded) so frontier roads recover after KUO sieges end (`DecayRoadRisk`).
- **Starvation → war exhaustion** — applies daily KUO attrition (`Warfare.AddLoss`) to warring nations whose average Supply Lines `Fed` drops below the famine threshold (`FamineWarExhaustion`).
- **Raid & conquest plunder** — calls `SupplyWorld.ApplyRaidShock` on won raids and town conquests so loot caravans walk home (with automatic fallback to public `EconomyApi.TryConsume` if internal hooks ever shift).
- **Supply-health army scaling** — optional Harmony postfix on `KuoLivingWorld.Warfare.Army` clamping levy caps to `[MinArmySupplyMultiplier, MaxArmySupplyMultiplier]` based on a nation's average `Fed` and `ProsperityScore`.
- **Supply Ledger integration** — emits `kuo_march`, `kuo_raid`, `kuo_ambush`, `kuo_siege_drain`, `kuo_raid_plunder`, `kuo_town_taken`, and `kuo_famine_attrition` via `EconomyApi.RecordEvent`.
- **Reload-safe persistence** — saves tracked assaults, siege flags, ledger cursor, raid/ambush counters, town pressure baseline, and last attrition day through `IModSaveData` (format v3, backward-compatible with v1/v2) so reloads never double-charge mobilization, ambushes, or attrition.

## How It Plays (Example Scenario)

Imagine you and your friends build a small **Fiefdom** outpost in the Border Zone with farms, smithies, and a few caravan traders.

1. **The Spark:** Across the border, **KUO: Standalone** launches a Holy Nation offensive on **Squin**. As the army gathers at **Stack**, `KuoSupplyBridge` bills Stack's Supply Lines treasury, food, and arms, raises road danger on the approaches, and logs `kuo_march` in your Supply Ledger (`Shift+U`).
2. **The Siege:** Once the paladins arrive at Squin's gates, the bridge flips Squin's native `Besieged` flag in Supply Lines and drains food, arms, and medkits every hour of the siege. If you run **The Wasteland Remembers**, bars automatically start buzzing about the siege too.
3. **Your Move — Profit or Sabotage:**
   - **War Profiteers:** Squin's food shelves thin out and Supply Lines drives local shortage prices up toward **2.20×**. While wary NPC caravans hang back from the dangerous roads, you send your **Fiefdom traders** straight in to sell at peak markup — draining Squin's treasury while literally keeping its garrison fed enough to hold out.
   - **Economic Guerrillas:** Instead of fighting 60 paladins head-on, your squad hits Holy Nation farms and intercepts their Supply Lines food caravans — while KUO's off-screen caravan ambushes also drain pressured towns and raise frontier road hazard. As Stack and Bad Teeth go hungry, `KuoSupplyBridge` shrinks the Holy Nation's next KUO army levy cap down toward **0.50×** and ticks daily starvation war exhaustion (`Warfare.AddLoss`), tipping their war posture toward the defensive or a truce — while well-fed Squin rallies up to **1.15×**.
4. **The Aftermath Heist:** When a KUO raid sacks a town, `KuoSupplyBridge` triggers Supply Lines' `ApplyRaidShock`, sending a real physical **loot caravan** hauling half the plunder back toward the raiders' nearest town on the World Map (`M`) — ready to be tracked down and ambushed. Once the fighting ends, frontier road danger decays back to normal hour by hour.

## Mods It Works With & Compatibility

### Core Bridged Mods
- **MeitouClient v0.56.0+** (built against **v0.59.2**, .NET 11, API 11). Does nothing in vanilla Kenshi.
- **[KUO: Standalone](https://steamcommunity.com/sharedfiles/filedetails/?id=3852999173)** (`KuoLivingWorld`) by BeatTheCount — source of wars, sieges, raids, conquests, and army levy caps.
- **[PZA's Supply Lines](https://steamcommunity.com/sharedfiles/filedetails/?id=3853017634)** (`SupplyLines.Meitou`, `EconomyApi` v4) by PZA — town stockpiles, treasuries, dynamic prices, road risk, loot caravans, and the `Shift+U` Supply Ledger.

### Great Synergies (Zero Extra Setup)
- **[Fiefdom](https://steamcommunity.com/sharedfiles/filedetails/?id=3843652260)** — Supply Lines natively links with Fiefdom (`FiefdomLink` / `FiefdomTowns`), so your outpost's caravan traders automatically sell at war-shortage prices, refill besieged towns' stockpiles, and draw from their treasuries.
- **[The Wasteland Remembers](https://steamcommunity.com/sharedfiles/filedetails/?id=3839368189)** — Supply Lines natively forwards `siege_began`, `siege_lifted`, and `town_raided` to TWR (`WastelandLink`), turning KUO wars driven through the bridge into bar talk and town news automatically.

### Broad Modpack Compatibility
- **Server-only & zero parity impact:** Marked `"serverOnly": true` (`apiVersion: 11`) — works in solo saves, listen hosts, and dedicated servers. On multiplayer servers, joining clients do **not** need it installed.
- **Zero FCS / data edits:** Touches no `.mod` records, assets, UI, or shaders, so it plays cleanly alongside FCS gear/animation packs, UI/shader mods (e.g. NUE, Item Markers, TimeLight), physics mods (LEAF, Sashimono), and QoL mods.
- **Dustlife-aware:** Automatically skips its own hourly road-risk decay if a `Dustlife*` assembly is loaded so road danger never double-decays.
- **Fail-closed:** Zero hard dependencies are declared in `meitou.json` — if either KUO or Supply Lines is absent or changes internal signatures, `KuoSupplyBridge` degrades gracefully without crashing your save or server.

## Install

### Dedicated Server (Pelican / Linux)

Extract `KuoSupplyBridge-v0.1.3-pelican.zip` into your server's plugins directory:

```text
<MEITOU_DATA_DIR>/plugins/KuoSupplyBridge/
```

On Pelican containers this is `/home/container/data/plugins/KuoSupplyBridge/`. No `mods.cfg` entry or client install is required because `"serverOnly": true` excludes it from the client parity hash, and MeitouClient appends `plugins/` after `mods.cfg`.

### Solo / Listen Host / Steam Workshop

Extract `KuoSupplyBridge-v0.1.3-workshop.zip` into `Kenshi/mods/KuoSupplyBridge/` (includes an empty FCS format-16 `KuoSupplyBridge.mod` stub and `"loadAfter": ["KuoStandalone", "pza.supplylines"]` in `meitou.json`) and enable it in the Meitou launcher. On multiplayer servers, joining clients still do not need it installed.

### Verify on First Boot

On **dedicated servers**, check `<MEITOU_DATA_DIR>/logs/log.txt` (e.g. `data/logs/log.txt`) after the world ticks for the startup and one-time link summary lines:

```text
[cb.kuosupplybridge] initialized (serverOnly=true, apiVersion=11, version=0.1.3)
[cb.kuosupplybridge] bridge link ready: KUO: linked to KuoLivingWorld.PoliticsSystem (attrition, ambushes) (active=True) | SupplyLines: linked to EconomyApi v4 + SupplyWorld deep hooks (active=True, deep=True) | armyPatch=True
```

> **Note on RCON / Admin Web UI:** MeitouClient's RCON and Admin Web UI do **not** dispatch mod console commands (`AddConsoleCommand`). On dedicated servers, use `data/logs/log.txt` (or the headless `--control-port` console). In **solo / listen-host** games, you can also run these commands in the in-game tilde (`~`) dev console:

```text
kuobridge test-link
kuobridge status
```

### Dedicated Server Settings (`meitou.user.json`)

All 22 `KuoSupplyBridge` settings are marked `Server = true` (live-editable via **Settings → Mods** on listen hosts). To pre-seed mod settings on a dedicated server, place them inside `<MEITOU_DATA_DIR>/meitou.user.json` (e.g. `data/meitou.user.json`) under the top-level `"modSettings"` object (not `server-mod-settings.json` / `"serverModSettings"`):

```json
{
  "modSettings": {
    "cb.kuosupplybridge": {
      "Enabled": "true",
      "DailyLog": "true"
    }
  }
}
```

## Build & Test

Requires .NET 11 SDK and MeitouClient v0.59.2 assemblies:

```bash
dotnet build src/KuoSupplyBridge/KuoSupplyBridge.csproj -c Release -p:MeitouDir=/path/to/Meitou-0.59.2-linux-x64
dotnet test tests/KuoSupplyBridge.Tests/KuoSupplyBridge.Tests.csproj -c Release -p:MeitouDir=/path/to/Meitou-0.59.2-linux-x64
```

## Steam Workshop Packaging

The [`workshop/`](workshop/) directory contains:

- `make_mod_stub.py` — generates the empty FCS format-16 `KuoSupplyBridge.mod` stub required by Kenshi's Workshop uploader.
- `description.bbcode.txt` — ready-to-paste Steam Workshop BBCode description.
- `workshop.vdf.example` — `steamcmd` VDF upload template for Kenshi (`appid "233860"`).

## Credits

- **BeatTheCount** — *Kenshi Ultimate Overhaul: Standalone*
- **PZA** — *PZA's Supply Lines*
- **VlcekM & contributors** — *MeitouClient*

## Licence

GPL-3.0-or-later (matching MeitouClient and PZA's Supply Lines). See [LICENSE](LICENSE).
