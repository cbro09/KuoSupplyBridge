# KuoSupplyBridge

Thin, zero-compile-dependency **server-only** (`"serverOnly": true`, `"apiVersion": 11`) MeitouClient C# bridge connecting **KUO: Standalone** (`KuoLivingWorld`) wars, sieges, and raids into **PZA's Supply Lines** (`SupplyLines.Meitou` `EconomyApi` v4).

## Features

- **Mobilization logistics** — deducts staging town treasury cats, food, and arms when KUO launches a siege or raid (`ChargeMobilization`).
- **Live siege pressure** — sets Supply Lines `Besieged` flags and drains town food/arms/meds each hour while an assault stands at the walls (`DrainBesiegedTowns`). Safely tracks overlapping sieges so flags clear only when all sieges end.
- **Hourly road-risk decay** — decrements Supply Lines `RoadEdge.HostileBandsNear` each hour (automatically skipped if `Dustlife` is loaded) so frontier roads recover after KUO sieges end (`DecayRoadRisk`).
- **Starvation → war exhaustion** — applies daily KUO attrition (`Warfare.AddLoss`) to warring nations whose average Supply Lines `Fed` drops below the famine threshold (`FamineWarExhaustion`).
- **Raid & conquest plunder** — calls `SupplyWorld.ApplyRaidShock` on won raids and town conquests so loot caravans walk home (with automatic fallback to public `EconomyApi.TryConsume` if internal hooks ever shift).
- **Supply-health army scaling** — optional Harmony postfix on `KuoLivingWorld.Warfare.Army` clamping levy caps to `[MinArmySupplyMultiplier, MaxArmySupplyMultiplier]` based on a nation's average `Fed` and `ProsperityScore`.
- **Supply Ledger integration** — emits `kuo_march`, `kuo_raid`, `kuo_siege_drain`, `kuo_raid_plunder`, `kuo_town_taken`, and `kuo_famine_attrition` via `EconomyApi.RecordEvent`.
- **Reload-safe persistence** — saves tracked assaults, siege flags, ledger cursor, raid counter, and last attrition day through `IModSaveData` (format v2, backward-compatible with v1) so reloads never double-charge mobilization or attrition.

## Requirements

- **MeitouClient v0.56.0+** (built against **v0.59.2**, .NET 11, API 11). Does nothing in vanilla Kenshi.
- **KUO: Standalone** (`KuoLivingWorld`) by BeatTheCount
- **PZA's Supply Lines** (`SupplyLines.Meitou`, `EconomyApi` v4) by PZA

Zero hard dependencies are declared in `meitou.json` — if either mod is absent or changes internal signatures, `KuoSupplyBridge` fails closed without crashing your save or server.

## Install

### Dedicated Server (Pelican / Linux)

Extract `KuoSupplyBridge-v0.1.1-pelican.zip` into:

```text
/data/plugins/KuoSupplyBridge/
```

No `mods.cfg` entry or client install is required because `"serverOnly": true` excludes it from the client parity hash.

### Solo / Listen Host / Steam Workshop

Extract `KuoSupplyBridge-v0.1.1-workshop.zip` into `Kenshi/mods/KuoSupplyBridge/` (includes an empty FCS format-16 `KuoSupplyBridge.mod` stub) and enable it in the Meitou launcher. On multiplayer servers, joining clients still do not need it installed.

### Verify on First Boot

Run in the in-game dev console or server RCON:

```text
kuobridge test-link
kuobridge status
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
