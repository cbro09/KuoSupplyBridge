# KuoSupplyBridge

Thin, zero-compile-dependency **client + server** (`"serverOnly": false`, `"apiVersion": 11`) MeitouClient C# bridge connecting **KUO: Standalone** (`KuoLivingWorld`), **PZA's Supply Lines** (`SupplyLines.Meitou`), **The Wasteland Remembers** (`WastelandApi` v11), **PZA's Service Record** (`ServiceRecordApi`), **Open Arms** (`open.arms`), and **Fiefdom** (`FiefdomApi`).

## Features

- **In-game `Mark for Sale` cage button *(v0.4.0)*** — click any occupied cage you own and toggle **`Mark for Sale`** / **`Queued for Sale (Cancel)`** (MP-synced command + snapshot extra). Shows the top 3 Slaver NPC towns and their live labour payout multipliers right in the tooltip. **Only** captives you explicitly mark are ever exported — recruits, working slaves, and unmarked prisoners are never touched.
- **Dynamic slave labour market *(v0.4.0 / v0.5.0)*** — hooks both vanilla NPC Slave Shop sales/purchases (`CharacterTrading.Sell`, skipping recruit donations; `BuyFree`) **and** **Open Arms** Overseer Market Caravan / bulk slaver dialogue (`OpenArms.Slavery.SlaveSale.SellTo` + `Hand`, skipping `SellCaptive` and anti-double-count guarded against `CharacterTrading.Sell`) directly into Supply Lines `Good.Labour` stock (`+1.0` per sale, `-1.0` per purchase to block buy/resell loops) using a live scarcity curve computed from `Node.Stock[Labour] / SupplyWorld.Cap(node, Labour)` (`0%` starved → **`2.00×`**, `50%` balanced → **`1.00×`**, `100%` flooded → **`0.60×`**, honouring `SupplyWorld.PriceMultiplier` if a future Supply Lines release prices `Labour` directly). Supply Lines initializes `Good.Labour` stock to `0.0` on new worlds, so slaver towns naturally open eager for labour (`2.00×`) and drop toward `0.60×` as slaves are sold. Dedicated-server Clans-safe: explicit seller faction adjustments never fall through to another clan or touch empty ghost Seat 0, and negative scarcity deltas are clamped at `>= 0`.
- **Fiefdom caravan marked-slave export *(v0.4.0)*** — when your Fiefdom trader caravan visits a Slaver NPC town (`Profile.Slaver = true`), it automatically exports up to `MaxSlavesPerCaravanTrip` (default 4) captives you marked `Mark for Sale` in that town's cages at the destination's live labour multiplier, cleanly releasing them from cages & slave state before paying your clan purse and recording `kuo_fiefdom_slave_export` in the Supply Ledger.
- **Zero-free-money contract verification *(v0.4.0)*** — `RequireActiveParticipation` defaults to **`true`**:
  - `Siege Relief` & `Supply Crisis` require a clan to **actually sell food** (`≥ MinFoodUnitsForRelief`, default 5 units, non-buyback via `ITradeObserver.Traded` or your Fiefdom food caravan via `FiefdomApi.RegisterCaravanSaleHandler`) into the town. Standing nearby or owning an unrelated Fiefdom earns **0 Cats**.
  - `Break Assault` & `Clear Camp` require a clan to **actually land combat hits or kills** (`ICombatHitObserver` / `ICharacterDeathObserver`) near the town or outlaw camp.
- **Mobilization logistics** — deducts staging town treasury cats, food, and arms when KUO launches a siege or raid (`ChargeMobilization`).
- **Live siege pressure** — sets Supply Lines `Besieged` flags and drains town food/arms/meds each hour while an assault stands at the walls (`DrainBesiegedTowns`). Safely tracks overlapping sieges so flags clear only when all sieges end.
- **Off-screen caravan ambushes** — watches KUO's `Warfare.Ambushes` counter and town `pressure` map to bump road hazard and drain food/arms from pressured towns (`AmbushSupplyDisruption`, `AmbushFoodDrain`, `AmbushArmsDrain`).
- **Hourly road-risk decay** — decrements Supply Lines `RoadEdge.HostileBandsNear` each hour (automatically skipped if `Dustlife` is loaded) so frontier roads recover after KUO sieges end (`DecayRoadRisk`).
- **Starvation → war exhaustion** — applies daily KUO attrition (`Warfare.AddLoss`) to warring nations whose average Supply Lines `Fed` drops below the famine threshold (`FamineWarExhaustion`).
- **Raid & conquest plunder** — calls `SupplyWorld.ApplyRaidShock` on won raids and town conquests so loot caravans walk home (with automatic fallback to public `EconomyApi.TryConsume` if internal hooks ever shift).
- **Supply-health army scaling** — optional Harmony postfix on `KuoLivingWorld.Warfare.Army` clamping levy caps to `[MinArmySupplyMultiplier, MaxArmySupplyMultiplier]` based on a nation's average `Fed` and `ProsperityScore`.
- **Two-way Starsector-style caravan & war economy *(v0.6.0)*** — **PZA's Supply Lines** (`v0.20.3`) natively registers `FiefdomLink` (`pza.supplylines`) to feed outgoing **Fiefdom** caravan sales (`arms`, `materials`, `iron`, `food.*`, `contraband`) into town stock with live scarcity/glut pricing; `KuoSupplyBridge` auto-detects `pza.supplylines` on `FiefdomApi.CaravanSaleHandlers` so sales are **never double-counted** (and activates its own `[0.40×, 2.00×]` fallback only if Supply Lines' native link is absent). `KuoSupplyBridge v0.6.0` closes the **opposite half (drains OUT)** so towns never all max out:
  - Fiefdom caravan **purchases** (both trader bags in `trip.Manifest` and pack-animal overflow in `_packManifests`) drain NPC town Supply Lines stock via a Harmony patch on `FiefdomSystem.BuyDesiredGoodsAtDestinationTown`.
  - Warring nations burn daily `arms`, `materials`, and `iron` upkeep across active non-player towns (`WartimeDailySupplyDrain`, with `RemoveStock` partial-drain fallback so strained towns drain cleanly to `0`), plus `materials` drains on mobilisation, siege hours, and caravan ambushes.
  - Low-`ProsperityScore` warring nations suffer daily `KUO` war exhaustion (`LowProsperityWarExhaustion`, `Warfare.AddLoss`), and army levy scaling weights `0.55 × Fed + 0.45 × ProsperityScore`.
- **Supply Ledger integration** — emits `kuo_march`, `kuo_raid`, `kuo_ambush`, `kuo_siege_drain`, `kuo_raid_plunder`, `kuo_town_taken`, `kuo_famine_attrition`, `kuo_wartime_upkeep`, `kuo_supply_attrition`, `kuo_contract_done`, `kuo_outlaw_cleared`, `kuo_npc_cleared_camp`, `kuo_road_cleared`, `kuo_slave_sale`, `kuo_fiefdom_slave_export`, `kuo_fiefdom_sale`, and `kuo_fiefdom_buy` via `EconomyApi.RecordEvent`.
- **The Wasteland Remembers live war news** — publishes `caravan-lost`, `raid-sent`, `siege-began`, `town-fell`, `siege-broken`, `war-declared`, `truce-signed`, `warlord-fell`, and `war-contract` via `WastelandApi.ReportAtNode` (`ReportToWastelandRemembers`, `BridgeDiplomacyAndLeaders`).
- **Dynamic Wartime & Outlaw Contracts (TWR `Jobs` tab)** — posts up to 5 reactive contracts (`Siege Relief`, `Break Assault`, `Supply Crisis`, `Clear Camp`) into TWR's multiplayer-synced **Squad Record → `Jobs` tab** (`U` key) with active-participation verification, automatic Cats payout, TWR faction heat pardon, and Squad History notes (`DynamicWarContracts`).
- **KUO Career Merit + balanced enemy retaliation *(v0.3.0)*** — completing player-involved contracts awards capped **KUO Career Merit** (`Break Assault`: +15, `Supply/Relief/Outlaw`: +8, daily cap 24) and triggers tiered blowback from the attacking faction (`Break Assault`: +10 TWR heat / −5 relation; `Siege Relief` / `Supply Crisis`: +5 heat / −2 relation; none for outlaw camps).
- **TWR Outlaw Camps ↔ Supply Lines + NPC strikes *(v0.3.0)*** — active outlaw camps near towns elevate local road risk and post `Clear Camp` jobs (`OutlawCampLoop`). Well-garrisoned towns or nearby KUO patrols can also strike camps (respecting TWR's cooldowns via `StrikeAnswer`/`HideoutStruck`), reopening trade roads and closing open jobs silently (`OutlawNpcStrikes`).
- **KUO Diplomacy & Leader News + Peace cleanup *(v0.3.0)*** — war declarations raise border road risk & broadcast headlines; truces/peace treaties lower road risk and **auto-close stale war contracts** between those two nations; leader deaths/captures forward straight to TWR as `warlord-fell`.
- **PZA Service Record battles *(v0.3.0)*** — major battle victories (`EnemyDown ≥ 8`) push TWR `Moment` entries, calm local Supply Lines road risk, and inflict light KUO war exhaustion on warring enemies (`BridgeServiceRecord`).
- **Open Arms labour & rebellions *(v0.3.0)*** — converts Open Arms slave work hours (every 8 hours → 1 `"labour"` unit, capped 4/hr) into Supply Lines stock at your Fiefdom/base and logs slave rebellions (≥2 rebels rising) to TWR Squad History (`BridgeOpenArms`).
- **Clans (multi-faction) mode *(v0.3.1)*** — tracks which player clan(s) actually delivered food or fought for each contract, splits Cats evenly by default (`SplitMultiClanRewards = true`; turn off to pay each participating clan in full), enforces per-clan daily KUO Career Merit caps (calling `PoliticsSystem.AwardCareerMeritForFaction` on the multi-clan `KuoLivingWorld.dll` fork, falling back cleanly on stock KUO), applies enemy retaliation **only** to participating clans, and routes Open Arms labour per outpost/base.
- **Reload-safe persistence** — saves tracked assaults, siege flags, ledger cursor, raid/ambush counters, town pressure baseline, last attrition day, active contracts + participating clan lists, diplomacy/war baseline, chronicle cursor, per-clan daily merit tallies, outlaw NPC check day, last battle number, Open Arms work cursor, `MarkedForSale` captive queue, per-contract food/combat participation, slave market stats, and v8 Starsector caravan/wartime counters through `IModSaveData` (format v8, backward-compatible with v1–v7).

## How It Plays (Example Scenario)

Imagine you and your friends build a small **Fiefdom** outpost in the Border Zone with farms, smithies, a few caravan traders, and an **Open Arms** Overseer Desk.

1. **The Spark:** Across the border, **KUO: Standalone** declares war and launches a Holy Nation offensive on **Squin**. As the army gathers at **Stack**, `KuoSupplyBridge` bills Stack's Supply Lines treasury, food, and arms, bumps border road danger, logs `kuo_march` in your Supply Ledger (`Shift+U`), and posts `war-declared` headlines across **The Wasteland Remembers**.
2. **The Siege, Outlaw Camps & Contracts:** Once the paladins arrive at Squin's gates, the bridge flips Squin's native `Besieged` flag and drains food, arms, and medkits hourly. Meanwhile, a known **Dust King** outlaw camp near Squin chokes its trade roads. Pressing `U` → **`Jobs`** shows live synced contracts such as **`Siege Relief: Squin`**, **`Break Assault: Squin`**, and **`Clear Camp: Dust King`** (up to 5 active across the map).
3. **Your Move — Profit, Defend, Clear, or Export:**
   - **War Profiteers & Relief Contractors:** Send your **Fiefdom traders** or haul food packs straight into Squin at peak shortage prices (up to **2.20×**). Once you actually sell at least 5 food units and Squin hits 75% food, `KuoSupplyBridge` pays **3,000c + pardon + 8 KUO Career Merit** (daily-capped) — and the Holy Nation lightly notices (+5 heat / −2 relation). If NPCs save the town without you, **0 Cats**.
   - **Garrison Defenders:** Ride into Squin and actually fight the attackers (`ICombatHitObserver` / `ICharacterDeathObserver`) to earn **4,500c + pardon + 15 Career Merit** — earning real **Holy Nation** pushback (+10 heat / −5 relation).
   - **Slave Labour Brokers:** Click any occupied cage in your outpost and hit **`Mark for Sale`** — the tooltip lists the top paying Slaver towns (e.g. `Sho-Battai 1.75x (~700c)`). Your next Fiefdom caravan reaching a Slaver NPC town ships only those marked captives out at the live labour multiplier, turning captives into real Supply Lines `"labour"` stock while leaving recruits and working slaves untouched. Dumping too many slaves into the same town drives its rate down toward **`0.60×`**.
   - **Road Clearers:** Wipe the Dust King's camp for **2,500c + pardon + 8 Merit** (zero faction retaliation) and immediate road-risk relief — or leave it too long and watch Squin's healthy garrison or a KUO patrol clear it themselves via TWR's cooldowns.
4. **The Aftermath Heist:** When a KUO raid sacks a town, `KuoSupplyBridge` triggers Supply Lines' `ApplyRaidShock`, sending a real physical **loot caravan** hauling half the plunder back toward the raiders' nearest town on the World Map (`M`) — ready to be tracked down and ambushed. Once the fighting ends, frontier road danger decays back to normal hour by hour.

## Mods It Works With & Compatibility

### Core Bridged Mods
- **MeitouClient v0.56.0+** (built against **v0.61.0**, .NET 11, API 11). Does nothing in vanilla Kenshi.
- **[KUO: Standalone](https://steamcommunity.com/sharedfiles/filedetails/?id=3852999173)** (`KuoLivingWorld`) by BeatTheCount — source of wars, sieges, raids, conquests, diplomacy, leader events, Career Merit, and army levy caps.
- **[PZA's Supply Lines](https://steamcommunity.com/sharedfiles/filedetails/?id=3853017634)** (`SupplyLines.Meitou`, `EconomyApi` v4+) by PZA — town stockpiles, `labour` stock, treasuries, dynamic prices, road risk, loot caravans, and the `Shift+U` Supply Ledger.

### Optional Deep Integrations (Zero Extra Setup)
- **[The Wasteland Remembers](https://steamcommunity.com/sharedfiles/filedetails/?id=3839368189)** (`LivingWastelandMeitou`, `WastelandApi` v11) — live war/diplomacy/leader news, `Jobs`-tab contracts, outlaw camp loop + NPC strikes, faction heat/pardons, Moments, and Squad History.
- **[PZA's Service Record](https://steamcommunity.com/sharedfiles/filedetails/?id=3845303993)** (`pza.servicerecord`, `ServiceRecordApi` v1+) — major battle wins become TWR Moments, road-risk relief, and light KUO attrition.
- **[Open Arms](https://steamcommunity.com/sharedfiles/filedetails/?id=3849771364)** (`open.arms`) — slave work hours generate Supply Lines `labour` stock; rebellions log to TWR Squad History; export cleanup releases `CaptiveLedger` entries, quells rebellion plots, and clears Overseer pen slave state cleanly; Overseer Market Caravan & bulk slaver dialogue sales (`OpenArms.Slavery.SlaveSale.SellTo`) feed `Good.Labour` stock & scarcity pricing.
- **[Fiefdom](https://steamcommunity.com/sharedfiles/filedetails/?id=3843652260)** — hooks `FiefdomApi.RegisterCaravanSaleHandler` so outgoing food caravans qualify for `Siege Relief` / `Supply Crisis` contracts and caravans visiting Slaver NPC towns export **only** captives marked `Mark for Sale` at live labour prices.

### Fiefdom + Open Arms Cage & Slavery Unification *(v0.4.2 / v0.5.0)*
- **Cage partitioning (no hard conflict):** Open Arms registers `FiefdomApi.RegisterCageFilter("open.arms", ...)` to claim only cages/poles assigned to an Open Arms Overseer Desk. Non-desk cages stay managed by Fiefdom (`AutoCageHostiles = true`, `StewardSentencingAllowed = true`, and **`EnslavePrisoners = false` by default** — Fiefdom only runs parallel slavery if you explicitly turn it on per town).
- **Unified `Mark for Sale` export:** Because `FiefdomApi.GetPrisoners` skips Open Arms desk cages, `KuoSupplyBridge` merges `GetPrisoners` with a town-scoped fallback scan of `world.Fixtures.Cages` (deduplicated by `LastingId`), keeping strict opt-in `MarkedForSale` gating so unmarked captives, recruits, enslaved workers, and slaves currently out working (`Away`) or on loan (`OnLoan`) are never sold or even markable.
- **No `CaptiveLedger` ghost leak:** Right after an exported captive is removed from the world (`world.Characters.Remove`), `KuoSupplyBridge` calls Open Arms' `RebellionSystem.Quell`, `CaptiveLedger.Release`, and clears `Slave`/`Checked`/`Away`/`LoanUntil`/`Borrower` on matching Overseer pens (leaving each pen attached to its desk so Fiefdom never reclaims an empty desk cage).
- **Open Arms caravan & bulk slaver dialogue hook *(v0.5.0)*:** Hooks `OpenArms.Slavery.SlaveSale.SellTo` + private `Hand` via runtime assembly scan (retries on `IWorldReady.Ready` and first tick if Open Arms loads later). Applies Supply Lines `Good.Labour` stock + scarcity pricing **after** `Played.Pay` credits the selling clan, ignores `SellCaptive` (NPC-sold player captives), guards against double-counting with `CharacterTrading.Sell`, and never touches empty ghost Seat 0 in Clans mode.

### Broad Modpack Compatibility
- **Client + Server (`"serverOnly": false`, `apiVersion: 11`):** Because `v0.4.x`+ adds the native in-game **`Mark for Sale`** cage button and MP-synced labour rate tooltips, install `KuoSupplyBridge` on **both the server and joining client PCs** in `mods/KuoSupplyBridge/` and enable `KuoSupplyBridge.mod` in `mods.cfg` (after `ModSettings.mod`).
- **Zero FCS / data edits:** `KuoSupplyBridge.mod` is an empty format-16 stub — touches no `.mod` records, shaders, or assets.
- **Dustlife-aware:** Automatically skips its own hourly road-risk decay if a `Dustlife*` assembly is loaded so road danger never double-decays.
- **Fail-closed:** Zero hard dependencies are declared in `meitou.json` — if any bridged mod is absent or changes internal signatures, `KuoSupplyBridge` degrades gracefully without crashing your save or server.

## Install

### Dedicated Server (Pelican / Linux) + Clients

Extract `KuoSupplyBridge-v0.6.0-workshop.zip` (or `KuoSupplyBridge-v0.6.0-pelican.zip`) into `mods/KuoSupplyBridge/` on **both the dedicated server** (`/home/container/mods/KuoSupplyBridge/` or your mounted workshop/mods path) **and every player's PC** (`Kenshi/mods/KuoSupplyBridge/`), and add `KuoSupplyBridge.mod` at the end of `mods.cfg`.

> **Upgrading from v0.3.x?** Delete the old server-only copy from `<MEITOU_DATA_DIR>/plugins/KuoSupplyBridge/` so it is not loaded twice! Save format v8 reads v1–v7 saves cleanly.

### Solo / Listen Host / Steam Workshop

Extract `KuoSupplyBridge-v0.6.0-workshop.zip` into `Kenshi/mods/KuoSupplyBridge/` (includes the empty FCS format-16 `KuoSupplyBridge.mod` stub and `"loadAfter": ["KuoStandalone", "pza.supplylines", "LivingWastelandMeitou", "pza.servicerecord", "open.arms", "fiefdom"]` in `meitou.json`) and enable it in the Meitou launcher.

### Verify on First Boot

On **dedicated servers**, check `<MEITOU_DATA_DIR>/logs/log.txt` (e.g. `data/logs/log.txt`) after the world ticks for the startup and one-time link summary lines:

```text
[cb.kuosupplybridge] initialized (serverOnly=false, apiVersion=11, version=0.6.0)
[cb.kuosupplybridge] bridge link ready: KUO: linked to KuoLivingWorld.PoliticsSystem (attrition, ambushes, career, multi-clan-career, diplomacy, news) (active=True) | SupplyLines: linked to EconomyApi v4 + SupplyWorld deep hooks + labour pricing + item classification (active=True, deep=True, labour=True) | TWR: linked to WastelandApi v11 (...) (active=True, contracts=0) | SR: linked to ServiceRecordApi (battles) (active=True) | OpenArms: linked to OpenArms (work-hours, rebellions, quell, captive-ledger, overseer-board+run) (active=True) | Fiefdom: linked to Fiefdom (caravan-sales, prisoner-export) | armyPatch=True | slavePatch=True | openArmsSalePatch=True | fiefdomBuyPatch=True
```

> **Note on RCON / Admin Web UI:** MeitouClient's RCON and Admin Web UI do **not** dispatch mod console commands (`AddConsoleCommand`). On dedicated servers, use `data/logs/log.txt` (or the headless `--control-port` console). In **solo / listen-host** games, you can also run these commands in the in-game tilde (`~`) dev console:

```text
kuobridge test-link
kuobridge status
```

### Server Settings (`Options → Mods` or `meitou.user.json`)

All 66 `KuoSupplyBridge` settings are marked `Server = true` (live-editable right inside **Options → Mods → KuoSupplyBridge** on clients/hosts). To pre-seed mod settings on a dedicated server, place them inside `<MEITOU_DATA_DIR>/meitou.user.json` under `"modSettings"`:

```json
{
  "modSettings": {
    "cb.kuosupplybridge": {
      "Enabled": "true",
      "RequireActiveParticipation": "true",
      "MinFoodUnitsForRelief": "5",
      "BridgeSlaveLabour": "true",
      "LabourPerSlaveSold": "1.0",
      "SlavePriceMinMult": "0.5",
      "SlavePriceMaxMult": "2.0",
      "MaxSlavesPerCaravanTrip": "4",
      "BridgeFiefdomCaravanGoods": "true",
      "FiefdomCaravanPriceMinMult": "0.4",
      "FiefdomCaravanPriceMaxMult": "2.0",
      "MobilizationMaterialsPerMan": "0.06",
      "AmbushMaterialsDrain": "0.75",
      "WartimeDailySupplyDrain": "true",
      "WartimeDailyArmsDrain": "1.5",
      "WartimeDailyMaterialsDrain": "1.0",
      "WartimeDailyIronDrain": "1.0",
      "LowProsperityWarExhaustion": "true",
      "LowProsperityAttritionThreshold": "0.45",
      "LowProsperityMaxMenPerDay": "4.0",
      "SplitMultiClanRewards": "true",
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

Requires .NET 11 SDK and MeitouClient v0.61.0 assemblies:

```bash
dotnet build src/KuoSupplyBridge/KuoSupplyBridge.csproj -c Release -p:MeitouDir=/path/to/Meitou-0.61.0-linux-x64
dotnet test tests/KuoSupplyBridge.Tests/KuoSupplyBridge.Tests.csproj -c Release -p:MeitouDir=/path/to/Meitou-0.61.0-linux-x64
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
