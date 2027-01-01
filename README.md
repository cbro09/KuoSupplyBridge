# KuoSupplyBridge

Thin, zero-compile-dependency **server-only** (`"serverOnly": true`, `"apiVersion": 11`) MeitouClient C# bridge connecting **KUO: Standalone** (`KuoLivingWorld`), **PZA's Supply Lines** (`SupplyLines.Meitou`), **The Wasteland Remembers** (`WastelandApi` v11), **PZA's Service Record** (`ServiceRecordApi`), and **Open Arms** (`open.arms`).

## Features

- **Mobilization logistics** — deducts staging town treasury cats, food, and arms when KUO launches a siege or raid (`ChargeMobilization`).
- **Live siege pressure** — sets Supply Lines `Besieged` flags and drains town food/arms/meds each hour while an assault stands at the walls (`DrainBesiegedTowns`). Safely tracks overlapping sieges so flags clear only when all sieges end.
- **Off-screen caravan ambushes** — watches KUO's `Warfare.Ambushes` counter and town `pressure` map to bump road hazard and drain food/arms from pressured towns (`AmbushSupplyDisruption`, `AmbushFoodDrain`, `AmbushArmsDrain`).
- **Hourly road-risk decay** — decrements Supply Lines `RoadEdge.HostileBandsNear` each hour (automatically skipped if `Dustlife` is loaded) so frontier roads recover after KUO sieges end (`DecayRoadRisk`).
- **Starvation → war exhaustion** — applies daily KUO attrition (`Warfare.AddLoss`) to warring nations whose average Supply Lines `Fed` drops below the famine threshold (`FamineWarExhaustion`).
- **Raid & conquest plunder** — calls `SupplyWorld.ApplyRaidShock` on won raids and town conquests so loot caravans walk home (with automatic fallback to public `EconomyApi.TryConsume` if internal hooks ever shift).
- **Supply-health army scaling** — optional Harmony postfix on `KuoLivingWorld.Warfare.Army` clamping levy caps to `[MinArmySupplyMultiplier, MaxArmySupplyMultiplier]` based on a nation's average `Fed` and `ProsperityScore`.
- **Supply Ledger integration** — emits `kuo_march`, `kuo_raid`, `kuo_ambush`, `kuo_siege_drain`, `kuo_raid_plunder`, `kuo_town_taken`, `kuo_famine_attrition`, `kuo_contract_done`, `kuo_outlaw_cleared`, `kuo_npc_cleared_camp`, and `kuo_road_cleared` via `EconomyApi.RecordEvent`.
- **The Wasteland Remembers live war news** — publishes `caravan-lost`, `raid-sent`, `siege-began`, `town-fell`, `siege-broken`, `war-declared`, `truce-signed`, `warlord-fell`, and `war-contract` via `WastelandApi.ReportAtNode` (`ReportToWastelandRemembers`, `BridgeDiplomacyAndLeaders`).
- **Dynamic Wartime & Outlaw Contracts (TWR `Jobs` tab)** — posts up to 5 reactive contracts (`Siege Relief`, `Break Assault`, `Supply Crisis`, `Clear Camp`) into TWR's multiplayer-synced **Squad Record → `Jobs` tab** (`U` key) with anti-AFK proximity/Fiefdom verification, automatic Cats payout, TWR faction heat pardon, and Squad History notes (`DynamicWarContracts`). Zero client install required.
- **KUO Career Merit + balanced enemy retaliation *(v0.3.0)*** — completing player-involved contracts awards capped **KUO Career Merit** (`Break Assault`: +15, `Supply/Relief/Outlaw`: +8, daily cap 24) and triggers tiered blowback from the attacking faction (`Break Assault`: +10 TWR heat / −5 relation; `Siege Relief` / `Supply Crisis`: +5 heat / −2 relation; none for outlaw camps).
- **TWR Outlaw Camps ↔ Supply Lines + NPC strikes *(v0.3.0)*** — active outlaw camps near towns elevate local road risk and post `Clear Camp` jobs (`OutlawCampLoop`). Well-garrisoned towns or nearby KUO patrols can also strike camps (respecting TWR's cooldowns via `StrikeAnswer`/`HideoutStruck`), reopening trade roads and closing open jobs silently (`OutlawNpcStrikes`).
- **KUO Diplomacy & Leader News + Peace cleanup *(v0.3.0)*** — war declarations raise border road risk & broadcast headlines; truces/peace treaties lower road risk and **auto-close stale war contracts** between those two nations; leader deaths/captures forward straight to TWR as `warlord-fell`.
- **PZA Service Record battles *(v0.3.0)*** — major battle victories (`EnemyDown ≥ 8`) push TWR `Moment` entries, calm local Supply Lines road risk, and inflict light KUO war exhaustion on warring enemies (`BridgeServiceRecord`).
- **Open Arms labour & rebellions *(v0.3.0)*** — converts Open Arms slave work hours (every 8 hours → 1 `"labour"` unit, capped 4/hr) into Supply Lines stock at your Fiefdom/base and logs slave rebellions (≥2 rebels rising) to TWR Squad History (`BridgeOpenArms`).
- **Clans (multi-faction) mode *(v0.3.1)*** — tracks which player clan(s) participate near each contract town/camp (or own the supplying Fiefdom), splits Cats evenly by default (`SplitMultiClanRewards = true`; turn off to pay each participating clan in full), enforces per-clan daily KUO Career Merit caps (calling `PoliticsSystem.AwardCareerMeritForFaction` on the multi-clan `KuoLivingWorld.dll` fork, falling back cleanly on stock KUO), applies enemy retaliation **only** to participating clans, and routes Open Arms labour per outpost/base.
- **Reload-safe persistence** — saves tracked assaults, siege flags, ledger cursor, raid/ambush counters, town pressure baseline, last attrition day, active contracts + participating clan lists, diplomacy/war baseline, chronicle cursor, per-clan daily merit tallies, outlaw NPC check day, last battle number, and Open Arms work cursor through `IModSaveData` (format v6, backward-compatible with v1–v5).

## How It Plays (Example Scenario)

Imagine you and your friends build a small **Fiefdom** outpost in the Border Zone with farms, smithies, a few caravan traders, and an **Open Arms** Overseer Desk.

1. **The Spark:** Across the border, **KUO: Standalone** declares war and launches a Holy Nation offensive on **Squin**. As the army gathers at **Stack**, `KuoSupplyBridge` bills Stack's Supply Lines treasury, food, and arms, bumps border road danger, logs `kuo_march` in your Supply Ledger (`Shift+U`), and posts `war-declared` headlines across **The Wasteland Remembers**.
2. **The Siege, Outlaw Camps & Contracts:** Once the paladins arrive at Squin's gates, the bridge flips Squin's native `Besieged` flag and drains food, arms, and medkits hourly. Meanwhile, a known **Dust King** outlaw camp near Squin chokes its trade roads. Pressing `U` → **`Jobs`** shows live synced contracts such as **`Siege Relief: Squin`**, **`Break Assault: Squin`**, and **`Clear Camp: Dust King`** (up to 5 active across the map).
3. **Your Move — Profit, Defend, Clear, or Sabotage:**
   - **War Profiteers & Relief Contractors:** Send your **Fiefdom traders** into Squin at peak shortage prices (up to **2.20×**). When food hits 75%, `KuoSupplyBridge` pays **3,000c + pardon + 8 KUO Career Merit** (daily-capped) — and the Holy Nation lightly notices (+5 heat / −2 relation).
   - **Garrison Defenders:** Ride into Squin (`ContractProximityRadius`, default 450 units) and help break the assault for **4,500c + pardon + 15 Career Merit** — earning real **Holy Nation** pushback (+10 heat / −5 relation). If nobody helped and no Fiefdom participated, the contract closes silently with no payout.
   - **Road Clearers:** Wipe the Dust King's camp for **2,500c + pardon + 8 Merit** (zero faction retaliation) and immediate road-risk relief — or leave it too long and watch Squin's healthy garrison or a KUO patrol clear it themselves via TWR's cooldowns.
   - **Living World Loop:** Every major battle your squad wins in **Service Record** becomes a TWR **Moment**, opens local trade roads, and chips away at warring enemy attrition. Back at base, every 8 hours worked under **Open Arms** produces real Supply Lines `labour` stock — until a rebellion hits Squad History. If **High Inquisitor Seta** falls or a truce is signed, TWR gossips immediately and stale wartime contracts auto-close cleanly.
4. **The Aftermath Heist:** When a KUO raid sacks a town, `KuoSupplyBridge` triggers Supply Lines' `ApplyRaidShock`, sending a real physical **loot caravan** hauling half the plunder back toward the raiders' nearest town on the World Map (`M`) — ready to be tracked down and ambushed. Once the fighting ends, frontier road danger decays back to normal hour by hour.

## Mods It Works With & Compatibility

### Core Bridged Mods
- **MeitouClient v0.56.0+** (built against **v0.59.2**, .NET 11, API 11). Does nothing in vanilla Kenshi.
- **[KUO: Standalone](https://steamcommunity.com/sharedfiles/filedetails/?id=3852999173)** (`KuoLivingWorld`) by BeatTheCount — source of wars, sieges, raids, conquests, diplomacy, leader events, Career Merit, and army levy caps.
- **[PZA's Supply Lines](https://steamcommunity.com/sharedfiles/filedetails/?id=3853017634)** (`SupplyLines.Meitou`, `EconomyApi` v4+) by PZA — town stockpiles, `labour` stock, treasuries, dynamic prices, road risk, loot caravans, and the `Shift+U` Supply Ledger.

### Optional Deep Integrations (Zero Extra Setup)
- **[The Wasteland Remembers](https://steamcommunity.com/sharedfiles/filedetails/?id=3839368189)** (`LivingWastelandMeitou`, `WastelandApi` v11) — live war/diplomacy/leader news, `Jobs`-tab contracts, outlaw camp loop + NPC strikes, faction heat/pardons, Moments, and Squad History.
- **[PZA's Service Record](https://steamcommunity.com/sharedfiles/filedetails/?id=3845303993)** (`pza.servicerecord`, `ServiceRecordApi` v1+) — major battle wins become TWR Moments, road-risk relief, and light KUO attrition.
- **[Open Arms](https://steamcommunity.com/sharedfiles/filedetails/?id=3849771364)** (`open.arms`) — slave work hours generate Supply Lines `labour` stock; rebellions log to TWR Squad History.
- **[Fiefdom](https://steamcommunity.com/sharedfiles/filedetails/?id=3843652260)** — Supply Lines natively links with Fiefdom (`FiefdomLink` / `FiefdomTowns`), so your outpost's traders sell at war-shortage prices, receive Open Arms `labour`, and count toward `Siege Relief` / `Supply Crisis` participation.

### Broad Modpack Compatibility
- **Server-only & zero parity impact:** Marked `"serverOnly": true` (`apiVersion: 11`) — works in solo saves, listen hosts, and dedicated servers. On multiplayer servers, joining clients do **not** need it installed (even for dynamic contracts, because TWR syncs the `Jobs` tab over its existing netcode).
- **Zero FCS / data edits:** Touches no `.mod` records, assets, UI, or shaders, so it plays cleanly alongside FCS gear/animation packs, UI/shader mods (e.g. NUE, Item Markers, TimeLight), physics mods (LEAF, Sashimono), and QoL mods.
- **Dustlife-aware:** Automatically skips its own hourly road-risk decay if a `Dustlife*` assembly is loaded so road danger never double-decays.
- **Fail-closed:** Zero hard dependencies are declared in `meitou.json` — if any bridged mod is absent or changes internal signatures, `KuoSupplyBridge` degrades gracefully without crashing your save or server.

## Install

### Dedicated Server (Pelican / Linux)

Extract `KuoSupplyBridge-v0.3.1-pelican.zip` into your server's plugins directory:

```text
<MEITOU_DATA_DIR>/plugins/KuoSupplyBridge/
```

On Pelican containers this is `/home/container/data/plugins/KuoSupplyBridge/`. No `mods.cfg` entry or client install is required because `"serverOnly": true` excludes it from the client parity hash, and MeitouClient appends `plugins/` after `mods.cfg`.

### Solo / Listen Host / Steam Workshop

Extract `KuoSupplyBridge-v0.3.1-workshop.zip` into `Kenshi/mods/KuoSupplyBridge/` (includes an empty FCS format-16 `KuoSupplyBridge.mod` stub and `"loadAfter": ["KuoStandalone", "pza.supplylines", "LivingWastelandMeitou", "pza.servicerecord", "open.arms"]` in `meitou.json`) and enable it in the Meitou launcher. On multiplayer servers, joining clients still do not need it installed.

### Verify on First Boot

On **dedicated servers**, check `<MEITOU_DATA_DIR>/logs/log.txt` (e.g. `data/logs/log.txt`) after the world ticks for the startup and one-time link summary lines:

```text
[cb.kuosupplybridge] initialized (serverOnly=true, apiVersion=11, version=0.3.1)
[cb.kuosupplybridge] bridge link ready: KUO: linked to KuoLivingWorld.PoliticsSystem (attrition, ambushes, career, multi-clan-career, diplomacy, news) (active=True) | SupplyLines: linked to EconomyApi v4 + SupplyWorld deep hooks (active=True, deep=True) | TWR: linked to WastelandApi v11 (news, notes, forgive, heat, moments, jobs, outlaws) (active=True, contracts=0) | SR: linked to ServiceRecordApi (battles) (active=True) | OpenArms: linked to OpenArms (work-hours, rebellions) (active=True) | armyPatch=True
```

> **Note on RCON / Admin Web UI:** MeitouClient's RCON and Admin Web UI do **not** dispatch mod console commands (`AddConsoleCommand`). On dedicated servers, use `data/logs/log.txt` (or the headless `--control-port` console). In **solo / listen-host** games, you can also run these commands in the in-game tilde (`~`) dev console:

```text
kuobridge test-link
kuobridge status
```

### Dedicated Server Settings (`meitou.user.json`)

All 47 `KuoSupplyBridge` settings are marked `Server = true` (live-editable via **Settings → Mods** on listen hosts). To pre-seed mod settings on a dedicated server, place them inside `<MEITOU_DATA_DIR>/meitou.user.json` (e.g. `data/meitou.user.json`) under the top-level `"modSettings"` object (not `server-mod-settings.json` / `"serverModSettings"`):

```json
{
  "modSettings": {
    "cb.kuosupplybridge": {
      "Enabled": "true",
      "ReportToWastelandRemembers": "true",
      "DynamicWarContracts": "true",
      "AwardCareerMerit": "true",
      "ContractAttackerRetaliation": "true",
      "OutlawCampLoop": "true",
      "OutlawNpcStrikes": "true",
      "BridgeDiplomacyAndLeaders": "true",
      "BridgeServiceRecord": "true",
      "BridgeOpenArms": "true",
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
