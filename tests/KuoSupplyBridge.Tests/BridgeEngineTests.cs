using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HarmonyLib;
using KuoSupplyBridge.Adapters;
using KuoSupplyBridge.Core;
using Meitou.Data.Gameplay;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Population;
using Xunit;

namespace KuoSupplyBridge.Tests;

public sealed class BridgeEngineTests
{
    static BridgeConfigSnapshot DefaultCfg(
        bool enabled = true,
        bool chargeMob = true,
        bool drainSiege = true,
        bool transferPlunder = true,
        bool scaleArmies = true,
        bool logEvents = true) => new(
            Enabled: enabled,
            ChargeMobilization: chargeMob,
            DrainBesiegedTowns: drainSiege,
            TransferRaidPlunder: transferPlunder,
            ScaleArmiesBySupply: scaleArmies,
            LogEventsToLedger: logEvents,
            MobilizationCatsPerMan: 150,
            MobilizationFoodPerMan: 0.15,
            MobilizationArmsPerMan: 0.10,
            SiegeHourlyDrainScale: 1.0,
            RaidLossFraction: 0.20,
            ConquestLossFraction: 0.15,
            MinArmySupplyMultiplier: 0.50,
            MaxArmySupplyMultiplier: 1.15);

    [Fact]
    public void NewSiegeLaunch_DeductsMobilization_BumpsRisk_EmitsEvent()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var engine = new BridgeEngine(kuo, supply);

        // Initial tick seeds state
        engine.StepHour(DefaultCfg());

        // Launch siege of Squin staged from Blister Hill
        kuo.Assaults.Add(new AssaultSnapshot(
            "hn", "holy_nation", 10, "town_squin", "town:squin", "shek",
            StartDay: 2, StartHours: 25, AtTarget: -1,
            Kind: BridgeOpKind.Siege, Forces: 40, Men: 40,
            StagingRecordId: "town_blister", StagingNodeId: "town:blister"));

        engine.StepHour(DefaultCfg());

        Assert.Single(supply.TreasuryDeltas);
        Assert.Equal(("town:blister", -6000.0), supply.TreasuryDeltas[0]);
        Assert.Contains(supply.Consumed, c => c.Node == "town:blister" && c.Good == "food" && Math.Abs(c.Amount - 6.0) < 0.001);
        Assert.Contains(supply.Consumed, c => c.Node == "town:blister" && c.Good == "arms" && Math.Abs(c.Amount - 4.0) < 0.001);
        Assert.Contains("town:squin", supply.BumpedRoads);
        Assert.Contains(supply.Events, e => e.Key == "kuo_march" && e.Node == "town:squin" && e.Other == "town:blister");
        Assert.Equal(1, engine.Stats.MobilizationsCharged);
    }

    [Fact]
    public void ReloadIdempotency_DoesNotDoubleChargeOrReplayLedger()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var engine = new BridgeEngine(kuo, supply);

        kuo.Ledger.Add(new LedgerEntry(1, "town_old", "shek", "hn", true));
        kuo.Assaults.Add(new AssaultSnapshot(
            "hn", "holy_nation", 1, "town_squin", "town:squin", "shek",
            StartDay: 1, StartHours: 10, AtTarget: -1,
            Kind: BridgeOpKind.Siege, Forces: 30, Men: 30,
            StagingRecordId: "town_blister", StagingNodeId: "town:blister"));

        // First boot seeds without paying for pre-existing assault or ledger entry
        engine.StepHour(DefaultCfg());
        Assert.Empty(supply.TreasuryDeltas);
        Assert.Empty(supply.RaidShocks);

        // Save state
        using var ms = new MemoryStream();
        engine.Write(ms);

        // Reload into fresh engine
        ms.Position = 0;
        var reloaded = new BridgeEngine(kuo, supply);
        reloaded.Read(ms);
        reloaded.StepHour(DefaultCfg());

        Assert.Empty(supply.TreasuryDeltas);
        Assert.Empty(supply.RaidShocks);
        Assert.Single(reloaded.Tracked);
        Assert.Equal(1, reloaded.LedgerCursor);
    }

    [Fact]
    public void OverlappingSieges_KeepBesiegedTrueUntilBothEnd_AndDrainHourly()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var engine = new BridgeEngine(kuo, supply);
        engine.StepHour(DefaultCfg());

        var siege1 = new AssaultSnapshot(
            "hn", "holy_nation", 1, "town_squin", "town:squin", "shek",
            StartDay: 2, StartHours: 25, AtTarget: 30,
            Kind: BridgeOpKind.Siege, Forces: 40, Men: 40,
            StagingRecordId: "town_blister", StagingNodeId: "town:blister");
        var siege2 = new AssaultSnapshot(
            "uc", "united_cities", 2, "town_squin", "town:squin", "shek",
            StartDay: 2, StartHours: 26, AtTarget: 31,
            Kind: BridgeOpKind.Siege, Forces: 30, Men: 30,
            StagingRecordId: "town_heft", StagingNodeId: "town:heft");

        kuo.Assaults.Add(siege1);
        kuo.Assaults.Add(siege2);
        engine.StepHour(DefaultCfg());

        Assert.True(supply.BesiegedStates["town:squin"]);
        Assert.Contains("town:squin", engine.BesiegedByBridge);
        Assert.Contains(supply.Consumed, c => c.Node == "town:squin" && c.Reason == "kuo_siege");

        // Siege 1 ends, Siege 2 remains -> still besieged!
        kuo.Assaults.Remove(siege1);
        engine.StepHour(DefaultCfg());
        Assert.True(supply.BesiegedStates["town:squin"]);
        Assert.Contains("town:squin", engine.BesiegedByBridge);

        // Siege 2 ends -> cleared!
        kuo.Assaults.Remove(siege2);
        engine.StepHour(DefaultCfg());
        Assert.False(supply.BesiegedStates["town:squin"]);
        Assert.Empty(engine.BesiegedByBridge);
    }

    [Fact]
    public void WinningRaid_AppliesRaidShockWithRaiderHome_FailedRaidDoesNot()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var engine = new BridgeEngine(kuo, supply);
        engine.StepHour(DefaultCfg());

        var wonRaid = new AssaultSnapshot(
            "shek", "shek_kingdom", 7, "town_stack", "town:stack", "hn",
            StartDay: 3, StartHours: 50, AtTarget: 55,
            Kind: BridgeOpKind.Raid, Forces: 15, Men: 15,
            StagingRecordId: "", StagingNodeId: "");
        var lostRaid = new AssaultSnapshot(
            "hn", "holy_nation", 8, "town_admag", "town:admag", "shek",
            StartDay: 3, StartHours: 50, AtTarget: 55,
            Kind: BridgeOpKind.Raid, Forces: 12, Men: 12,
            StagingRecordId: "town_badteeth", StagingNodeId: "town:badteeth");

        supply.RaiderHomes[("shek_kingdom", "town:stack")] = "town:squin";

        kuo.Assaults.Add(wonRaid);
        kuo.Assaults.Add(lostRaid);
        engine.StepHour(DefaultCfg());

        // End both: wonRaid is plundered + raidsWon++, lostRaid failed
        kuo.Assaults.Clear();
        kuo.PlunderedTowns.Add("town_stack");
        kuo.RaidsWon = 1;
        engine.StepHour(DefaultCfg());

        Assert.Single(supply.RaidShocks);
        Assert.Equal(("town:stack", "town:squin", 0.20, "shek_kingdom"), supply.RaidShocks[0]);
        Assert.Contains(supply.Events, e => e.Key == "kuo_raid_plunder" && e.Node == "town:stack");
        Assert.Equal(1, engine.Stats.RaidsPlundered);
    }

    [Fact]
    public void SiegeConquestInLedger_AppliesConquestShockAndEvent()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var engine = new BridgeEngine(kuo, supply);
        engine.StepHour(DefaultCfg());

        kuo.Assaults.Add(new AssaultSnapshot(
            "hn", "holy_nation", 9, "town_bast", "town:bast", "uc",
            StartDay: 4, StartHours: 90, AtTarget: 92,
            Kind: BridgeOpKind.Siege, Forces: 50, Men: 50,
            StagingRecordId: "town_blister", StagingNodeId: "town:blister"));
        engine.StepHour(DefaultCfg());

        kuo.Assaults.Clear();
        kuo.Ledger.Add(new LedgerEntry(4, "town_bast", "uc", "hn", IsAssault: true));
        engine.StepHour(DefaultCfg());

        Assert.Single(supply.RaidShocks);
        Assert.Equal(("town:bast", "town:blister", 0.15, "holy_nation"), supply.RaidShocks[0]);
        Assert.Contains(supply.Events, e => e.Key == "kuo_town_taken" && e.Node == "town:bast");
        Assert.Equal(1, engine.Stats.ConquestsApplied);
    }

    [Fact]
    public void ArmySupplyMultiplier_ClampsAndHandlesUnknownOrDisabled()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var engine = new BridgeEngine(kuo, supply);

        kuo.NationFactions["starving"] = ["f_starve"];
        kuo.NationFactions["rich"] = ["f_rich"];
        supply.Nodes.Add(new SupplyNodeSnapshot("town:a", "f_starve", Active: true, IsPlayerBase: false, Fed: 0.0, ProsperityScore: 0.0, 20, 10));
        supply.Nodes.Add(new SupplyNodeSnapshot("town:b", "f_rich", Active: true, IsPlayerBase: false, Fed: 1.2, ProsperityScore: 1.2, 40, 20));
        supply.Nodes.Add(new SupplyNodeSnapshot("town:player", "f_starve", Active: true, IsPlayerBase: true, Fed: 1.0, ProsperityScore: 1.0, 10, 5));

        engine.StepHour(DefaultCfg());

        Assert.Equal(0.50, engine.ComputeArmyMultiplier(DefaultCfg(), "starving"), 3);
        Assert.Equal(1.15, engine.ComputeArmyMultiplier(DefaultCfg(), "rich"), 3);
        Assert.Equal(1.00, engine.ComputeArmyMultiplier(DefaultCfg(), "unknown"), 3);
        Assert.Equal(1.00, engine.ComputeArmyMultiplier(DefaultCfg(scaleArmies: false), "starving"), 3);
    }

    [Fact]
    public void FailClosed_WhenEitherModMissingOrThrows()
    {
        var kuo = new FakeKuoSource { BindOk = false };
        var supply = new FakeSupplySink();
        var engine = new BridgeEngine(kuo, supply);

        engine.StepHour(DefaultCfg());
        Assert.Equal(0, engine.Stats.Steps);
        Assert.Equal(0, engine.Stats.Errors);

        kuo.BindOk = true;
        kuo.ThrowOnRead = true;
        engine.StepHour(DefaultCfg());
        Assert.Equal(1, engine.Stats.Errors);
    }

    [Fact]
    public void BinarySaveLoad_RoundTripsTrackedAndSiegedSets()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var engine = new BridgeEngine(kuo, supply);
        engine.StepHour(DefaultCfg());

        kuo.Assaults.Add(new AssaultSnapshot(
            "hn", "holy_nation", 42, "town_hub", "town:hub", "shek",
            StartDay: 5, StartHours: 120, AtTarget: 122,
            Kind: BridgeOpKind.Siege, Forces: 25, Men: 25,
            StagingRecordId: "town_stack", StagingNodeId: "town:stack"));
        kuo.RaidsWon = 3;
        kuo.Ledger.Add(new LedgerEntry(5, "town_x", "a", "b", true));
        engine.StepHour(DefaultCfg());

        using var ms = new MemoryStream();
        engine.Write(ms);

        ms.Position = 0;
        var loaded = new BridgeEngine(kuo, supply);
        loaded.Read(ms);

        Assert.Equal(1, loaded.LedgerCursor);
        Assert.Equal(3, loaded.LastRaidsWon);
        Assert.Single(loaded.Tracked);
        Assert.Contains("town:hub", loaded.BesiegedByBridge);
    }

    [Fact]
    public void PublicApiFallback_WorksWithoutDeepWorldHooks()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink { HasDeepWorldHooks = false };
        var engine = new BridgeEngine(kuo, supply);
        engine.StepHour(DefaultCfg());

        kuo.Assaults.Add(new AssaultSnapshot(
            "shek", "shek_kingdom", 11, "town_stack", "town:stack", "hn",
            StartDay: 6, StartHours: 140, AtTarget: 141,
            Kind: BridgeOpKind.Raid, Forces: 10, Men: 10,
            StagingRecordId: "town_squin", StagingNodeId: "town:squin"));
        engine.StepHour(DefaultCfg());

        kuo.Assaults.Clear();
        kuo.PlunderedTowns.Add("town_stack");
        engine.StepHour(DefaultCfg());

        Assert.Single(supply.RaidShocks);
        Assert.Contains(supply.Events, e => e.Key == "kuo_raid_plunder");
    }

    [Fact]
    public void RoadRiskDecay_ClearsEndedSiegeRoadHazard_WhileKeepingActiveSiegeDangerous()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var engine = new BridgeEngine(kuo, supply);
        engine.StepHour(DefaultCfg());

        var siege = new AssaultSnapshot(
            "hn", "holy_nation", 55, "town_squin", "town:squin", "shek",
            StartDay: 2, StartHours: 30, AtTarget: 32,
            Kind: BridgeOpKind.Siege, Forces: 35, Men: 35,
            StagingRecordId: "town_stack", StagingNodeId: "town:stack");

        kuo.Assaults.Add(siege);
        engine.StepHour(DefaultCfg());
        Assert.True(supply.RoadRiskByNode["town:squin"] >= 2);

        // Next hour while siege is still active: decay runs first, then active siege keeps hazard >= 2
        engine.StepHour(DefaultCfg());
        Assert.True(supply.RoadRiskByNode["town:squin"] >= 2);
        Assert.True(engine.Stats.RoadDecaySteps >= 1);

        // Lift siege: road hazard decays down to 0
        kuo.Assaults.Clear();
        engine.StepHour(DefaultCfg());
        engine.StepHour(DefaultCfg());
        Assert.Equal(0, supply.RoadRiskByNode["town:squin"]);
    }

    [Fact]
    public void FamineWarExhaustion_AppliesDailyAttritionToStarvingWarringNation_OncePerDay()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var engine = new BridgeEngine(kuo, supply);

        kuo.NationFactions["hn"] = ["holy_nation"];
        kuo.NationFactions["shek"] = ["shek_kingdom"];
        kuo.NationFactions["peaceful"] = ["traders_guild"];
        kuo.WarringNations.AddRange(["hn", "shek"]);

        supply.Nodes.Add(new SupplyNodeSnapshot("town:stack", "holy_nation", Active: true, IsPlayerBase: false, Fed: 0.15, ProsperityScore: 0.3, 40, 20));
        supply.Nodes.Add(new SupplyNodeSnapshot("town:squin", "shek_kingdom", Active: true, IsPlayerBase: false, Fed: 0.95, ProsperityScore: 0.8, 30, 15));
        supply.Nodes.Add(new SupplyNodeSnapshot("town:heng", "traders_guild", Active: true, IsPlayerBase: false, Fed: 0.05, ProsperityScore: 0.2, 50, 10));

        var famineOnlyCfg = DefaultCfg() with { LowProsperityWarExhaustion = false };
        // Seed day 1
        engine.StepHour(famineOnlyCfg, 1, currentDay: 1);
        // Day 2 hour 1 -> triggers once for starving warring "hn" only
        engine.StepHour(famineOnlyCfg, 1, currentDay: 2);
        // Day 2 hour 2 -> must NOT apply twice on same day
        engine.StepHour(famineOnlyCfg, 1, currentDay: 2);

        Assert.Single(kuo.AttritionCalls);
        Assert.Equal("hn", kuo.AttritionCalls[0].Nation);
        Assert.Equal(4.0, kuo.AttritionCalls[0].Men, 2); // (0.45 - 0.15) / 0.45 * 6.0 = 4.0
        Assert.Contains(supply.Events, e => e.Key == "kuo_famine_attrition" && e.Node == "town:stack" && e.Faction == "holy_nation");
        Assert.Equal(1, engine.Stats.FamineAttritionTicks);

        // Save and reload on same day 2 -> must NOT double-apply
        using var ms = new MemoryStream();
        engine.Write(ms);
        ms.Position = 0;
        var reloaded = new BridgeEngine(kuo, supply);
        reloaded.Read(ms);
        reloaded.StepHour(famineOnlyCfg, 1, currentDay: 2);
        reloaded.StepHour(famineOnlyCfg, 1, currentDay: 2);
        Assert.Single(kuo.AttritionCalls);

        // Toggle off on day 3 -> must NOT apply
        var disabledCfg = famineOnlyCfg with { FamineWarExhaustion = false };
        reloaded.StepHour(disabledCfg, 1, currentDay: 3);
        Assert.Single(kuo.AttritionCalls);
    }

    [Fact]
    public void SaveLoad_V2RoundTrip_PreservesLastAttritionDay_AndReadsV1()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var engine = new BridgeEngine(kuo, supply);

        engine.StepHour(DefaultCfg(), 1, currentDay: 1);
        engine.StepHour(DefaultCfg(), 1, currentDay: 7);
        Assert.Equal(7, engine.LastAttritionDay);

        using var msV2 = new MemoryStream();
        engine.Write(msV2);
        msV2.Position = 0;

        var loadedV2 = new BridgeEngine(kuo, supply);
        loadedV2.Read(msV2);
        Assert.Equal(7, loadedV2.LastAttritionDay);

        // Construct legacy v1 payload (no trailing LastAttritionDay int)
        using var msV1 = new MemoryStream();
        using (var w = new BinaryWriter(msV1, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write(1); // v1
            w.Write(2); // ledgerCursor
            w.Write(4); // lastRaidsWon
            w.Write(0); // trackedCount
            w.Write(0); // siegeCount
        }
        msV1.Position = 0;

        var loadedV1 = new BridgeEngine(kuo, supply);
        loadedV1.Read(msV1);
        Assert.Equal(2, loadedV1.LedgerCursor);
        Assert.Equal(4, loadedV1.LastRaidsWon);
        Assert.Equal(-1, loadedV1.LastAttritionDay);
    }

    [Fact]
    public void AmbushPressureIncrease_BumpsRoadRiskDrainsStockpileAndLogsEvent()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var engine = new BridgeEngine(kuo, supply);

        // Seed day 1
        engine.StepHour(DefaultCfg(), 1, currentDay: 1);

        // KUO records an ambush against Stack (pressure 0 -> 1)
        kuo.Ambushes = 1;
        kuo.TownPressures.Add(new TownPressureSnapshot("town_stack", "town:stack", Points: 1, Day: 2));
        engine.StepHour(DefaultCfg(), 1, currentDay: 2);

        Assert.True(supply.RoadRiskByNode["town:stack"] >= 2);
        Assert.Contains(supply.Consumed, c => c.Node == "town:stack" && c.Good == "food" && Math.Abs(c.Amount - 1.5) < 0.001 && c.Reason == "kuo_ambush");
        Assert.Contains(supply.Consumed, c => c.Node == "town:stack" && c.Good == "arms" && Math.Abs(c.Amount - 0.75) < 0.001 && c.Reason == "kuo_ambush");
        Assert.Contains(supply.Consumed, c => c.Node == "town:stack" && c.Good == "materials" && Math.Abs(c.Amount - 0.75) < 0.001 && c.Reason == "kuo_ambush");
        Assert.Contains(supply.Events, e => e.Key == "kuo_ambush" && e.Node == "town:stack" && Math.Abs(e.Amount - 3.0) < 0.001);
        Assert.Equal(1, engine.Stats.AmbushDisruptions);
        Assert.Equal(3.0, engine.Stats.AmbushGoodsDrained, 3);
    }

    [Fact]
    public void AmbushAtPressureCap_UsesAmbushDeltaAndNewDay()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var engine = new BridgeEngine(kuo, supply);

        // Seed with town already at pressure cap (3) on day 2
        kuo.Ambushes = 4;
        kuo.TownPressures.Add(new TownPressureSnapshot("town_stack", "town:stack", Points: 3, Day: 2));
        engine.StepHour(DefaultCfg(), 1, currentDay: 2);
        Assert.Empty(supply.Consumed);

        // New ambush on day 3 keeps Points at cap (3) but advances Day and Ambushes
        kuo.Ambushes = 5;
        kuo.TownPressures.Clear();
        kuo.TownPressures.Add(new TownPressureSnapshot("town_stack", "town:stack", Points: 3, Day: 3));
        engine.StepHour(DefaultCfg(), 1, currentDay: 3);

        Assert.Equal(1, engine.Stats.AmbushDisruptions);
        Assert.Contains(supply.Consumed, c => c.Node == "town:stack" && c.Good == "food" && c.Reason == "kuo_ambush");
        Assert.Contains(supply.Consumed, c => c.Node == "town:stack" && c.Good == "arms" && c.Reason == "kuo_ambush");
    }

    [Fact]
    public void AmbushDisruption_DisabledBySetting_DoesNotDrain()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var engine = new BridgeEngine(kuo, supply);

        var cfgOff = DefaultCfg() with { AmbushSupplyDisruption = false };
        engine.StepHour(cfgOff, 1, currentDay: 1);

        kuo.Ambushes = 1;
        kuo.TownPressures.Add(new TownPressureSnapshot("town_stack", "town:stack", Points: 2, Day: 2));
        engine.StepHour(cfgOff, 1, currentDay: 2);

        Assert.Empty(supply.Consumed);
        Assert.Empty(supply.BumpedRoads);
        Assert.Equal(0, engine.Stats.AmbushDisruptions);

        // Re-enabling later must NOT retroactively charge already-tracked pressure
        engine.StepHour(DefaultCfg(), 1, currentDay: 2);
        Assert.Empty(supply.Consumed);
        Assert.Equal(0, engine.Stats.AmbushDisruptions);
    }

    [Fact]
    public void SaveLoadV3_PersistsAmbushPressureAndIsIdempotent()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var engine = new BridgeEngine(kuo, supply);

        engine.StepHour(DefaultCfg(), 1, currentDay: 1);

        kuo.Ambushes = 2;
        kuo.TownPressures.Add(new TownPressureSnapshot("town_stack", "town:stack", Points: 2, Day: 3));
        engine.StepHour(DefaultCfg(), 1, currentDay: 3);
        Assert.Equal(2, engine.Stats.AmbushDisruptions);

        using var msV3 = new MemoryStream();
        engine.Write(msV3);
        msV3.Position = 0;

        supply.Consumed.Clear();
        var reloaded = new BridgeEngine(kuo, supply);
        reloaded.Read(msV3);
        Assert.Equal(2, reloaded.LastAmbushes);

        reloaded.StepHour(DefaultCfg(), 1, currentDay: 3);
        Assert.Empty(supply.Consumed);
        Assert.Equal(0, reloaded.Stats.AmbushDisruptions);

        // Legacy v2 payload must still load cleanly and seed ambush pressure without retroactive drain
        using var msV2 = new MemoryStream();
        using (var w = new BinaryWriter(msV2, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write(2); // v2
            w.Write(0); // ledgerCursor
            w.Write(0); // lastRaidsWon
            w.Write(0); // trackedCount
            w.Write(0); // siegeCount
            w.Write(3); // lastAttritionDay
        }
        msV2.Position = 0;

        var fromV2 = new BridgeEngine(kuo, supply);
        fromV2.Read(msV2);
        Assert.Equal(3, fromV2.LastAttritionDay);
        Assert.Equal(0, fromV2.LastAmbushes);
        fromV2.StepHour(DefaultCfg(), 1, currentDay: 3);
        Assert.Empty(supply.Consumed);
        Assert.Equal(0, fromV2.Stats.AmbushDisruptions);
    }

    [Fact]
    public void RetryBind_StatusReport_And_ConsoleCommand_Behavior()
    {
        var logs = new List<string>();
        var settings = new BridgeSettings();
        var sys = new KuoSupplyBridgeSystem(population: null, settings, logs.Add);

        // Before binding, StatusReport reports initial status + deep flag + armyPatch flag.
        var initialStatus = sys.StatusReport();
        Assert.Contains("kuo=not bound", initialStatus);
        Assert.Contains("supply=not bound (deep=False, labour=False)", initialStatus);
        Assert.Contains("armyPatch=", initialStatus);

        // First TryBind attempts and records missing assemblies; RetryBind clears _triedBind so test-link re-checks.
        Assert.False(sys.Kuo.TryBind());
        Assert.Equal("KuoLivingWorld assembly not loaded", sys.Kuo.StatusText);
        Assert.False(sys.Supply.TryBind());
        Assert.Equal("SupplyLines.Meitou assembly not loaded", sys.Supply.StatusText);

        // Verify RetryBind resets internal _triedBind flag cleanly without throwing.
        sys.Kuo.RetryBind();
        sys.Supply.RetryBind();
        Assert.False(sys.Kuo.TryBind());
        Assert.False(sys.Supply.TryBind());

        // kuobridge test-link / status / null-world console command dispatch
        Assert.Equal("KuoSupplyBridge: no world loaded yet.", KuoSupplyBridgeMod.ExecuteConsoleCommand(null, "status"));
        var testLink = KuoSupplyBridgeMod.ExecuteConsoleCommand(sys, "test-link");
        Assert.Contains("KUO: KuoLivingWorld assembly not loaded (active=False)", testLink);
        Assert.Contains("SupplyLines: SupplyLines.Meitou assembly not loaded (active=False, deep=False, labour=False)", testLink);
        Assert.Contains("armyPatch=", testLink);

        var statusOut = KuoSupplyBridgeMod.ExecuteConsoleCommand(sys, "status");
        Assert.Equal(sys.StatusReport(), statusOut);

        // First-tick pending bind summary logs once and does not spam on repeated ticks.
        sys.LogBindSummaryIfReady(isFirstTick: true);
        sys.LogBindSummaryIfReady(isFirstTick: true);
        Assert.Single(logs, l => l.StartsWith("bridge link pending:", StringComparison.Ordinal));
    }

    [Fact]
    public void HarmonyArmyPostfix_ScalesWarfareArmyReturnValue()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var engine = new BridgeEngine(kuo, supply);

        kuo.NationFactions["starving"] = ["f_starve"];
        kuo.NationFactions["rich"] = ["f_rich"];
        supply.Nodes.Add(new SupplyNodeSnapshot("town:a", "f_starve", Active: true, IsPlayerBase: false, Fed: 0.0, ProsperityScore: 0.0, 20, 10));
        supply.Nodes.Add(new SupplyNodeSnapshot("town:b", "f_rich", Active: true, IsPlayerBase: false, Fed: 1.2, ProsperityScore: 1.2, 40, 20));
        engine.StepHour(DefaultCfg());

        var targetMethod = typeof(SyntheticWarfare).GetMethod(
            nameof(SyntheticWarfare.Army),
            BindingFlags.Public | BindingFlags.Instance)!;
        var harmony = new Harmony($"cb.kuosupplybridge.tests.army.{Guid.NewGuid():N}");
        var prevFn = KuoReflectionSource.ArmyPatchState.MultiplierForNation;

        try
        {
            KuoReflectionSource.ArmyPatchState.MultiplierForNation =
                nation => engine.ComputeArmyMultiplier(DefaultCfg(), nation);

            var postfix = new HarmonyMethod(
                typeof(KuoReflectionSource.ArmyPatchState),
                nameof(KuoReflectionSource.ArmyPatchState.ArmyPostfix));
            harmony.Patch(targetMethod, postfix: postfix);

            var warfare = new SyntheticWarfare();
            Assert.Equal(50, warfare.Army(null, "starving", null)); // 100 * 0.50 -> 50
            Assert.Equal(57, warfare.Army(null, "rich", null));     // 50 * 1.15 (IEEE 754: 57.49999999999999) -> 57
            Assert.Equal(50, warfare.Army(null, "unknown", null));  // 50 * 1.00 -> 50 (untouched)
        }
        finally
        {
            KuoReflectionSource.ArmyPatchState.MultiplierForNation = prevFn;
            harmony.UnpatchAll(harmony.Id);
        }
    }

    [Fact]
    public void WastelandReports_PublishedForWarsAndRespectToggle()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var twr = new FakeWastelandSink();
        var engine = new BridgeEngine(kuo, supply, wasteland: twr);
        engine.StepHour(DefaultCfg(), 1, currentDay: 1);

        // Ambush -> caravan-lost
        kuo.Ambushes = 1;
        kuo.TownPressures.Add(new TownPressureSnapshot("town_stack", "town:stack", Points: 1, Day: 2));
        // Raid -> raid-sent
        var raid = new AssaultSnapshot(
            "shek", "shek_kingdom", 1, "town_badteeth", "town:badteeth", "hn",
            StartDay: 2, StartHours: 25, AtTarget: -1,
            Kind: BridgeOpKind.Raid, Forces: 15, Men: 15,
            StagingRecordId: "town_squin", StagingNodeId: "town:squin");
        // Siege arriving -> siege-began
        var siege = new AssaultSnapshot(
            "hn", "holy_nation", 2, "town_squin", "town:squin", "shek",
            StartDay: 2, StartHours: 25, AtTarget: 26,
            Kind: BridgeOpKind.Siege, Forces: 40, Men: 40,
            StagingRecordId: "town_stack", StagingNodeId: "town:stack");
        kuo.Assaults.Add(raid);
        kuo.Assaults.Add(siege);
        engine.StepHour(DefaultCfg(), 1, currentDay: 2);

        Assert.Contains(twr.Reports, r => r.Node == "town:stack" && r.Kind == "caravan-lost" && r.Weight == 55);
        Assert.Contains(twr.Reports, r => r.Node == "town:badteeth" && r.Kind == "raid-sent" && r.Weight == 60);
        Assert.Contains(twr.Reports, r => r.Node == "town:squin" && r.Kind == "siege-began" && r.Weight == 75);

        // Siege conquered -> town-fell (w=90)
        kuo.Assaults.Remove(siege);
        kuo.Ledger.Add(new LedgerEntry(2, "town_squin", "shek", "hn", IsAssault: true));
        engine.StepHour(DefaultCfg(), 1, currentDay: 2);
        Assert.Contains(twr.Reports, r => r.Node == "town:squin" && r.Kind == "town-fell" && r.Weight == 90);

        // Second siege repelled -> siege-broken (w=70)
        var siege2 = new AssaultSnapshot(
            "uc", "united_cities", 3, "town_hub", "town:hub", "shek",
            StartDay: 3, StartHours: 50, AtTarget: 51,
            Kind: BridgeOpKind.Siege, Forces: 30, Men: 30,
            StagingRecordId: "town_heft", StagingNodeId: "town:heft");
        kuo.Assaults.Add(siege2);
        engine.StepHour(DefaultCfg(), 1, currentDay: 3);
        kuo.Assaults.Remove(siege2);
        engine.StepHour(DefaultCfg(), 1, currentDay: 3);
        Assert.Contains(twr.Reports, r => r.Node == "town:hub" && r.Kind == "siege-broken" && r.Weight == 70);

        // Toggle off suppresses further TWR reports
        int countBeforeOff = twr.Reports.Count;
        var cfgOff = DefaultCfg() with { ReportToWastelandRemembers = false };
        kuo.Ambushes = 2;
        kuo.TownPressures.Clear();
        kuo.TownPressures.Add(new TownPressureSnapshot("town_stack", "town:stack", Points: 2, Day: 4));
        engine.StepHour(cfgOff, 1, currentDay: 4);
        Assert.Equal(countBeforeOff, twr.Reports.Count);
    }

    [Fact]
    public void SiegeReliefContract_PaysWithFiefdomOrProximity_AndForgivesHeat()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var twr = new FakeWastelandSink();
        var player = new FakePlayerContext();
        var engine = new BridgeEngine(kuo, supply, wasteland: twr, player: player);

        var legacyCfg = DefaultCfg() with { RequireActiveParticipation = false };
        supply.Nodes.Add(new SupplyNodeSnapshot("town:squin", "shek_kingdom", true, false, Fed: 0.40, 0.5, 30, 15, Name: "Squin", X: 100, Z: 200));
        supply.Nodes.Add(new SupplyNodeSnapshot("town:outpost", "player", true, false, Fed: 0.90, 0.8, 12, 6, Name: "Outpost", CountedFrom: "fiefdom"));
        engine.StepHour(legacyCfg, 1, currentDay: 1);

        kuo.Assaults.Add(new AssaultSnapshot(
            "hn", "holy_nation", 10, "town_squin", "town:squin", "shek",
            StartDay: 2, StartHours: 25, AtTarget: 26,
            Kind: BridgeOpKind.Siege, Forces: 40, Men: 40,
            StagingRecordId: "town_stack", StagingNodeId: "town:stack"));
        engine.StepHour(legacyCfg, 1, currentDay: 2);

        Assert.True(engine.ActiveContracts.ContainsKey("kuo.relief.town:squin"));
        Assert.Contains(twr.Jobs, j => j.Id == "kuo.relief.town:squin" && j.Title == "Siege Relief: Squin");

        // Player Fiefdom restores Squin food -> completes & pays 3000c + pardon + note + ledger
        supply.Nodes[0] = supply.Nodes[0] with { Fed = 0.80 };
        engine.StepHour(legacyCfg, 1, currentDay: 3);

        Assert.DoesNotContain("kuo.relief.town:squin", engine.ActiveContracts.Keys);
        Assert.Contains("kuo.relief.town:squin", twr.ClosedJobs);
        Assert.Equal(3000, player.PaidCats);
        Assert.Contains(twr.Forgiven, f => f.Faction == "shek_kingdom" && Math.Abs(f.Amount - 8.0) < 0.001);
        Assert.NotEmpty(twr.Notes);
        Assert.Contains(supply.Events, e => e.Key == "kuo_contract_done" && e.Node == "town:squin");
        Assert.Equal(1, engine.Stats.ContractsCompleted);
        Assert.Equal(3000, engine.Stats.ContractCatsPaid);
    }

    [Fact]
    public void WarContract_AntiAfkGuard_ClosesSilentlyWithoutPlayerOrFiefdom()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var twr = new FakeWastelandSink();
        var player = new FakePlayerContext { IsNear = false };
        var engine = new BridgeEngine(kuo, supply, wasteland: twr, player: player);

        supply.Nodes.Add(new SupplyNodeSnapshot("town:squin", "shek_kingdom", true, false, Fed: 0.40, 0.5, 30, 15, Name: "Squin"));
        engine.StepHour(DefaultCfg(), 1, currentDay: 1);

        kuo.Assaults.Add(new AssaultSnapshot(
            "hn", "holy_nation", 11, "town_squin", "town:squin", "shek",
            StartDay: 2, StartHours: 25, AtTarget: 26,
            Kind: BridgeOpKind.Siege, Forces: 30, Men: 30,
            StagingRecordId: "town_stack", StagingNodeId: "town:stack"));
        engine.StepHour(DefaultCfg(), 1, currentDay: 2);
        Assert.True(engine.ActiveContracts.ContainsKey("kuo.relief.town:squin"));

        // Town recovers by itself while player is nowhere near and owns no Fiefdom -> SiegeRelief closes silently, 0 cats
        supply.Nodes[0] = supply.Nodes[0] with { Fed = 0.85 };
        engine.StepHour(DefaultCfg(), 1, currentDay: 3);

        Assert.DoesNotContain("kuo.relief.town:squin", engine.ActiveContracts.Keys);
        Assert.Contains("kuo.relief.town:squin", twr.ClosedJobs);
        Assert.Equal(0, player.PaidCats);
        Assert.Empty(twr.Forgiven);
        Assert.Empty(twr.Notes);
        Assert.Equal(0, engine.Stats.ContractsCompleted);

        // Siege also ends with no player ever nearby -> BreakAssault closes silently, still 0 cats
        kuo.Assaults.Clear();
        engine.StepHour(DefaultCfg(), 1, currentDay: 4);
        Assert.Empty(engine.ActiveContracts);
        Assert.Contains("kuo.break.town:squin.11", twr.ClosedJobs);
        Assert.Equal(0, player.PaidCats);
        Assert.Equal(0, engine.Stats.ContractsCompleted);
    }

    [Fact]
    public void BreakAssaultContract_PaysWhenRepelled_ClosesWhenConquered()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var twr = new FakeWastelandSink();
        var player = new FakePlayerContext { IsNear = true };
        var engine = new BridgeEngine(kuo, supply, wasteland: twr, player: player);

        var legacyCfg = DefaultCfg() with { RequireActiveParticipation = false };
        supply.Nodes.Add(new SupplyNodeSnapshot("town:squin", "shek_kingdom", true, false, Fed: 0.90, 0.7, 30, 15, Name: "Squin"));
        supply.Nodes.Add(new SupplyNodeSnapshot("town:stack", "holy_nation", true, false, Fed: 0.90, 0.7, 30, 15, Name: "Stack"));
        engine.StepHour(legacyCfg, 1, currentDay: 1);

        var repelled = new AssaultSnapshot(
            "hn", "holy_nation", 21, "town_squin", "town:squin", "shek",
            StartDay: 2, StartHours: 25, AtTarget: 26,
            Kind: BridgeOpKind.Siege, Forces: 25, Men: 25,
            StagingRecordId: "town_stack", StagingNodeId: "town:stack");
        var conquered = new AssaultSnapshot(
            "shek", "shek_kingdom", 22, "town_stack", "town:stack", "hn",
            StartDay: 2, StartHours: 25, AtTarget: 26,
            Kind: BridgeOpKind.Siege, Forces: 25, Men: 25,
            StagingRecordId: "town_squin", StagingNodeId: "town:squin");
        kuo.Assaults.Add(repelled);
        kuo.Assaults.Add(conquered);
        engine.StepHour(legacyCfg, 1, currentDay: 2);

        Assert.True(engine.ActiveContracts.ContainsKey("kuo.break.town:squin.21"));
        Assert.True(engine.ActiveContracts.ContainsKey("kuo.break.town:stack.22"));

        // repelled ends without ledger conquest -> pays 4500c; conquered falls in ledger -> expired/closed without payout
        kuo.Assaults.Clear();
        kuo.Ledger.Add(new LedgerEntry(3, "town_stack", "hn", "shek", IsAssault: true));
        engine.StepHour(legacyCfg, 1, currentDay: 3);

        Assert.Equal(4500, player.PaidCats);
        Assert.Equal(1, engine.Stats.ContractsCompleted);
        Assert.Equal(1, engine.Stats.ContractsExpired);
        Assert.Empty(engine.ActiveContracts);
    }

    [Fact]
    public void SupplyCrisisContract_SpawnsOnAmbushOrWarringStarvation()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var twr = new FakeWastelandSink();
        var player = new FakePlayerContext { IsNear = true };
        var engine = new BridgeEngine(kuo, supply, wasteland: twr, player: player);
        var legacyCfg = DefaultCfg() with { RequireActiveParticipation = false };

        kuo.NationFactions["hn"] = ["holy_nation"];
        kuo.WarringNations.Add("hn");
        supply.Nodes.Add(new SupplyNodeSnapshot("town:ambushed", "traders_guild", true, false, Fed: 0.35, 0.5, 25, 10, Name: "Brink"));
        supply.Nodes.Add(new SupplyNodeSnapshot("town:warring", "holy_nation", true, false, Fed: 0.30, 0.4, 30, 12, Name: "Bad Teeth"));
        supply.Nodes.Add(new SupplyNodeSnapshot("town:peaceful", "neutral", true, false, Fed: 0.20, 0.4, 15, 5, Name: "Calm"));
        engine.StepHour(legacyCfg, 1, currentDay: 1);

        kuo.Ambushes = 1;
        kuo.TownPressures.Add(new TownPressureSnapshot("town_ambushed", "town:ambushed", Points: 1, Day: 2));
        engine.StepHour(legacyCfg, 1, currentDay: 2);

        Assert.True(engine.ActiveContracts.ContainsKey("kuo.supply.town:ambushed"));
        Assert.True(engine.ActiveContracts.ContainsKey("kuo.supply.town:warring"));
        Assert.False(engine.ActiveContracts.ContainsKey("kuo.supply.town:peaceful"));

        // Stabilise Brink -> pays 2000c
        supply.Nodes[0] = supply.Nodes[0] with { Fed = 0.70 };
        engine.StepHour(legacyCfg, 1, currentDay: 3);
        Assert.Equal(2000, player.PaidCats);
        Assert.False(engine.ActiveContracts.ContainsKey("kuo.supply.town:ambushed"));
        Assert.True(engine.ActiveContracts.ContainsKey("kuo.supply.town:warring"));
    }

    [Fact]
    public void WarContracts_RespectMaxFiveCap_AndExpire()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var twr = new FakeWastelandSink();
        var engine = new BridgeEngine(kuo, supply, wasteland: twr);

        kuo.NationFactions["hn"] = ["holy_nation"];
        kuo.WarringNations.Add("hn");
        for (int i = 0; i < 8; i++)
        {
            supply.Nodes.Add(new SupplyNodeSnapshot($"town:t{i}", "holy_nation", true, false, Fed: 0.25, 0.4, 20, 10, Name: $"Town {i}"));
        }
        engine.StepHour(DefaultCfg(), 1, currentDay: 1);
        engine.StepHour(DefaultCfg(), 1, currentDay: 2);

        Assert.Equal(5, engine.ActiveContracts.Count);
        Assert.Equal(5, twr.Jobs.Select(j => j.Id).Distinct().Count());

        // Advance past expiry (default 5 days -> expires on day 8) with dynamic spawning disabled so we verify expiry cleanly
        var expireCfg = DefaultCfg() with { ContractDurationDays = 2 };
        // Close existing after day 7 with no renewal by turning nodes healthy? No, let's check expiry counter directly by advancing past ExpiryDay
        engine.StepHour(expireCfg, 1, currentDay: 8);
        Assert.True(engine.Stats.ContractsExpired >= 5);
    }

    [Fact]
    public void SaveLoadV4_RoundTripsContractsAndRepostsOnLoad_AndReadsV3()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var twr = new FakeWastelandSink();
        var player = new FakePlayerContext { IsNear = true };
        var engine = new BridgeEngine(kuo, supply, wasteland: twr, player: player);

        supply.Nodes.Add(new SupplyNodeSnapshot("town:squin", "shek_kingdom", true, false, Fed: 0.40, 0.5, 30, 15, Name: "Squin"));
        engine.StepHour(DefaultCfg(), 1, currentDay: 1);
        kuo.Assaults.Add(new AssaultSnapshot(
            "hn", "holy_nation", 31, "town_squin", "town:squin", "shek",
            StartDay: 2, StartHours: 25, AtTarget: 26,
            Kind: BridgeOpKind.Siege, Forces: 35, Men: 35,
            StagingRecordId: "town_stack", StagingNodeId: "town:stack"));
        engine.StepHour(DefaultCfg(), 1, currentDay: 2);
        Assert.Equal(2, engine.ActiveContracts.Count); // SiegeRelief + BreakAssault

        using var msV4 = new MemoryStream();
        engine.Write(msV4);
        msV4.Position = 0;

        var twrReload = new FakeWastelandSink();
        var reloaded = new BridgeEngine(kuo, supply, wasteland: twrReload, player: player);
        reloaded.Read(msV4);
        Assert.Equal(2, reloaded.ActiveContracts.Count);

        // Seed tick after load immediately re-posts loaded contracts into TWR Jobs tab
        reloaded.StepHour(DefaultCfg(), 1, currentDay: 2);
        Assert.Contains(twrReload.Jobs, j => j.Id == "kuo.relief.town:squin");
        Assert.Contains(twrReload.Jobs, j => j.Id == "kuo.break.town:squin.31");

        // Legacy v3 payload must load cleanly with zero contracts
        using var msV3 = new MemoryStream();
        using (var w = new BinaryWriter(msV3, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write(3); // v3
            w.Write(1); // ledgerCursor
            w.Write(2); // lastRaidsWon
            w.Write(0); // trackedCount
            w.Write(0); // siegeCount
            w.Write(4); // lastAttritionDay
            w.Write(5); // lastAmbushes
            w.Write(0); // pressureCount
        }
        msV3.Position = 0;

        var fromV3 = new BridgeEngine(kuo, supply, wasteland: twrReload, player: player);
        fromV3.Read(msV3);
        Assert.Equal(1, fromV3.LedgerCursor);
        Assert.Equal(5, fromV3.LastAmbushes);
        Assert.Empty(fromV3.ActiveContracts);
    }

    [Fact]
    public void FailClosed_WhenWastelandOrPlayerContextThrows()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var twr = new FakeWastelandSink { ThrowOnCalls = true };
        var player = new FakePlayerContext { ThrowOnCalls = true };
        var engine = new BridgeEngine(kuo, supply, wasteland: twr, player: player);

        supply.Nodes.Add(new SupplyNodeSnapshot("town:squin", "shek_kingdom", true, false, Fed: 0.40, 0.5, 30, 15, Name: "Squin"));
        engine.StepHour(DefaultCfg(), 1, currentDay: 1);

        kuo.Assaults.Add(new AssaultSnapshot(
            "hn", "holy_nation", 40, "town_squin", "town:squin", "shek",
            StartDay: 2, StartHours: 25, AtTarget: 26,
            Kind: BridgeOpKind.Siege, Forces: 30, Men: 30,
            StagingRecordId: "town_stack", StagingNodeId: "town:stack"));
        engine.StepHour(DefaultCfg(), 1, currentDay: 2);

        // Must not throw, and core bridge steps continue
        Assert.Equal(2, engine.Stats.Steps);
        Assert.True(engine.Stats.Errors > 0);
        Assert.True(supply.BesiegedStates["town:squin"]);
    }

    [Fact]
    public void CareerMeritAndTieredRetaliation_EnforceDailyCapAndDifferentiateTiers()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var twr = new FakeWastelandSink();
        var player = new FakePlayerContext { IsNear = true };
        var engine = new BridgeEngine(kuo, supply, wasteland: twr, player: player);

        var legacyCfg = DefaultCfg() with { RequireActiveParticipation = false };
        kuo.NationFactions["shek"] = ["shek_kingdom"];
        kuo.NationFactions["hn"] = ["holy_nation"];
        supply.Nodes.Add(new SupplyNodeSnapshot("town:squin", "shek_kingdom", true, false, Fed: 0.40, 0.5, 30, 15, Name: "Squin"));
        supply.Nodes.Add(new SupplyNodeSnapshot("town:stack", "holy_nation", true, false, Fed: 0.90, 0.7, 30, 15, Name: "Stack"));
        engine.StepHour(legacyCfg, 1, currentDay: 1);

        var siege = new AssaultSnapshot(
            "hn", "holy_nation", 51, "town_squin", "town:squin", "shek",
            StartDay: 2, StartHours: 25, AtTarget: 26,
            Kind: BridgeOpKind.Siege, Forces: 35, Men: 35,
            StagingRecordId: "town_stack", StagingNodeId: "town:stack");
        kuo.Assaults.Add(siege);
        engine.StepHour(legacyCfg, 1, currentDay: 2);

        // Both SiegeRelief and BreakAssault exist on Squin; complete both on day 2
        // BreakAssault = 15 merit (+10 heat / -5 rel), SiegeRelief = 8 merit (+5 heat / -2 rel) -> total 23 <= 24 cap
        kuo.Assaults.Clear();
        supply.Nodes[0] = supply.Nodes[0] with { Fed = 0.80 };
        engine.StepHour(legacyCfg, 1, currentDay: 2);

        Assert.Equal(23, engine.Stats.CareerMeritAwarded);
        Assert.Equal(23, engine.MeritAwardedToday);
        Assert.Contains(twr.AddedHeat, h => h.Town == "Stack" && Math.Abs(h.Amount - 10.0) < 0.001);
        Assert.Contains(twr.AddedHeat, h => h.Town == "Stack" && Math.Abs(h.Amount - 5.0) < 0.001);
        Assert.Contains(player.RelationDeltas, r => r.Faction == "holy_nation" && Math.Abs(r.Delta - (-5f)) < 0.001);
        Assert.Contains(player.RelationDeltas, r => r.Faction == "holy_nation" && Math.Abs(r.Delta - (-2f)) < 0.001);

        // Spawn another SupplyCrisis same day 2 -> daily cap clamps grant from 8 to 1 (24 - 23 = 1)
        kuo.WarringNations.Add("shek");
        kuo.ActiveWars.Add(new WarPairSnapshot("shek", "hn"));
        supply.Nodes[0] = supply.Nodes[0] with { Fed = 0.30 };
        engine.StepHour(legacyCfg, 1, currentDay: 2);
        supply.Nodes[0] = supply.Nodes[0] with { Fed = 0.70 };
        engine.StepHour(legacyCfg, 1, currentDay: 2);

        Assert.Equal(24, engine.Stats.CareerMeritAwarded);
        Assert.Equal(24, engine.MeritAwardedToday);
    }

    [Fact]
    public void OutlawCampLoop_BumpsRoadRisk_PostsJob_AndPaysWithoutRetaliation()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var twr = new FakeWastelandSink();
        var player = new FakePlayerContext { IsNear = true };
        var engine = new BridgeEngine(kuo, supply, wasteland: twr, player: player);
        var legacyCfg = DefaultCfg() with { RequireActiveParticipation = false };

        kuo.NationFactions["shek"] = ["shek_kingdom"];
        supply.Nodes.Add(new SupplyNodeSnapshot("town:squin", "shek_kingdom", true, false, Fed: 0.90, 0.8, 30, 8, Name: "Squin", X: 100, Z: 100));
        twr.Outlaws.Add(new OutlawCampSnapshot("Dust King", "dust_bandits", "alive", "raiding", 35000, HasCamp: true, CampX: 300, CampZ: 200, Known: true));
        engine.StepHour(legacyCfg, 1, currentDay: 1);

        engine.StepHour(legacyCfg, 1, currentDay: 2);
        Assert.True(supply.RoadRiskByNode["town:squin"] >= 1);
        Assert.True(engine.ActiveContracts.ContainsKey("kuo.outlaw.Dust King"));
        Assert.Contains(twr.Jobs, j => j.Id == "kuo.outlaw.Dust King" && j.Title == "Clear Camp: Dust King");

        // Player clears camp -> pays 2500c + pardon + merit, calms road risk, NO enemy retaliation
        twr.Outlaws[0] = twr.Outlaws[0] with { Status = "dead", HasCamp = false };
        engine.StepHour(legacyCfg, 1, currentDay: 3);

        Assert.DoesNotContain("kuo.outlaw.Dust King", engine.ActiveContracts.Keys);
        Assert.Equal(2500, player.PaidCats);
        Assert.Equal(1, engine.Stats.OutlawCampsCleared);
        Assert.Equal(8, engine.Stats.CareerMeritAwarded);
        Assert.Empty(twr.AddedHeat);
        Assert.Empty(player.RelationDeltas);
        Assert.Contains(supply.Events, e => e.Key == "kuo_outlaw_cleared" && e.Node == "town:squin");
    }

    [Fact]
    public void OutlawCampNpcStrike_CallsHideoutStruck_AndClosesJobSilently()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var twr = new FakeWastelandSink();
        var player = new FakePlayerContext { IsNear = true };
        var engine = new BridgeEngine(kuo, supply, wasteland: twr, player: player);

        supply.Nodes.Add(new SupplyNodeSnapshot("town:squin", "shek_kingdom", true, false, Fed: 0.90, 0.8, 30, 16, Name: "Squin", X: 100, Z: 100));
        twr.Outlaws.Add(new OutlawCampSnapshot("Black Dragon", "black_dragons", "alive", "raiding", 15000, HasCamp: true, CampX: 250, CampZ: 150, Known: true));
        twr.StrikeAnswers["Black Dragon"] = "no";
        engine.StepHour(DefaultCfg(), 1, currentDay: 1);

        // Day 2: StrikeAnswer=no -> no NPC strike, player job gets posted
        engine.StepHour(DefaultCfg(), 1, currentDay: 2);
        Assert.True(engine.ActiveContracts.ContainsKey("kuo.outlaw.Black Dragon"));
        Assert.Equal(0, engine.Stats.OutlawNpcStrikes);

        // Day 3: StrikeAnswer=yes -> garrison strikes, calms road risk, closes job silently (0 cats)
        twr.StrikeAnswers["Black Dragon"] = "yes";
        engine.StepHour(DefaultCfg(), 1, currentDay: 3);

        Assert.Contains(twr.StruckHideouts, s => s.Name == "Black Dragon" && s.By == "Squin garrison" && s.Bloodied);
        Assert.DoesNotContain("kuo.outlaw.Black Dragon", engine.ActiveContracts.Keys);
        Assert.Contains("kuo.outlaw.Black Dragon", twr.ClosedJobs);
        Assert.Equal(0, player.PaidCats);
        Assert.Equal(1, engine.Stats.OutlawNpcStrikes);
        Assert.Equal(1, engine.Stats.OutlawCampsCleared);
    }

    [Fact]
    public void DiplomacyAndLeaders_ForwardsNewsAndCancelsStaleContractsOnPeace()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var twr = new FakeWastelandSink();
        var engine = new BridgeEngine(kuo, supply, wasteland: twr);

        kuo.NationFactions["hn"] = ["holy_nation"];
        kuo.NationFactions["shek"] = ["shek_kingdom"];
        supply.Nodes.Add(new SupplyNodeSnapshot("town:squin", "shek_kingdom", true, false, Fed: 0.40, 0.5, 30, 15, Name: "Squin"));
        supply.Nodes.Add(new SupplyNodeSnapshot("town:stack", "holy_nation", true, false, Fed: 0.80, 0.7, 30, 15, Name: "Stack"));
        engine.StepHour(DefaultCfg(), 1, currentDay: 1);

        // War breaks out + leader dies + active siege spawns contract
        kuo.ActiveWars.Add(new WarPairSnapshot("hn", "shek"));
        kuo.ChronicleNews.Add(new ChronicleNewsSnapshot(2, 5, Kind: 1, Text: "High Inquisitor Seta was slain.", Site: 0, SiteNodeId: "town:stack"));
        kuo.Assaults.Add(new AssaultSnapshot(
            "hn", "holy_nation", 71, "town_squin", "town:squin", "shek",
            StartDay: 2, StartHours: 25, AtTarget: 26,
            Kind: BridgeOpKind.Siege, Forces: 30, Men: 30,
            StagingRecordId: "town_stack", StagingNodeId: "town:stack"));
        engine.StepHour(DefaultCfg(), 1, currentDay: 2);

        Assert.Contains(twr.Reports, r => r.Kind == "war-declared" && r.Weight == 95);
        Assert.Contains(twr.Reports, r => r.Kind == "warlord-fell" && r.Text.Contains("Seta"));
        Assert.NotEmpty(engine.ActiveContracts);

        // Peace/truce signed -> truce headline + auto-closes stale war contracts between hn and shek
        kuo.ActiveWars.Clear();
        kuo.Assaults.Clear();
        engine.StepHour(DefaultCfg(), 1, currentDay: 3);

        Assert.Contains(twr.Reports, r => r.Kind == "truce-signed" && r.Weight == 85);
        Assert.Empty(engine.ActiveContracts);
        Assert.True(engine.Stats.ContractsExpired >= 1);
    }

    [Fact]
    public void ServiceRecordBattles_ReportsMajorWins_CalmsRoads_AppliesAttrition_IgnoresDefeats()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var twr = new FakeWastelandSink();
        var sr = new FakeServiceRecordSource();
        var engine = new BridgeEngine(kuo, supply, wasteland: twr, serviceRecord: sr);

        kuo.NationFactions["hn"] = ["holy_nation"];
        kuo.WarringNations.Add("hn");
        supply.Nodes.Add(new SupplyNodeSnapshot("town:squin", "shek_kingdom", true, false, Fed: 0.90, 0.8, 30, 15, Name: "Squin"));
        supply.RoadRiskByNode["town:squin"] = 3;
        engine.StepHour(DefaultCfg(), 1, currentDay: 1);

        // Major win (12 downed) + defeat (overrun)
        sr.Battles.Add(new BattleReportSnapshot(1, 25, 26, 2, "holy_nation", "Squin", "shek_kingdom", "hard-win", false, 15, 12, 8, 2, "Defense of Squin"));
        sr.Battles.Add(new BattleReportSnapshot(2, 27, 28, 2, "holy_nation", "Squin", "shek_kingdom", "overrun", false, 20, 10, 8, 8, "Rout at Squin"));
        engine.StepHour(DefaultCfg(), 1, currentDay: 2);

        Assert.Single(twr.Moments);
        Assert.Equal("Defense of Squin", twr.Moments[0].Caption);
        Assert.Equal(1, supply.RoadRiskByNode["town:squin"]); // 3 - 1 hourly decay - 1 battle calm = 1
        Assert.Contains(supply.Events, e => e.Key == "kuo_road_cleared" && e.Node == "town:squin");
        Assert.Single(kuo.AttritionCalls);
        Assert.Equal(3.0, kuo.AttritionCalls[0].Men, 2); // 12 * 0.25 = 3.0
        Assert.Equal(1, engine.Stats.ServiceRecordBattles);
    }

    [Fact]
    public void OpenArms_AddsLabourStockFromWorkHours_AndNotesRebellions()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var twr = new FakeWastelandSink();
        var oa = new FakeOpenArmsSource();
        var engine = new BridgeEngine(kuo, supply, wasteland: twr, openArms: oa);

        supply.Nodes.Add(new SupplyNodeSnapshot("town:outpost", "player", true, true, Fed: 0.90, 0.8, 12, 6, Name: "Outpost", CountedFrom: "fiefdom"));
        oa.Snapshot = new OpenArmsSnapshot(TotalWorkHoursToday: 2.0, ActiveOutposts: 1, HeldCaptives: 4, RestlessCaptives: 1, ActiveRebels: 0, Day: 1);
        engine.StepHour(DefaultCfg(), 1, currentDay: 1);

        // +18 work hours -> 2 labour units (remainder 2h) + 3 rebels rising -> note
        oa.Snapshot = new OpenArmsSnapshot(TotalWorkHoursToday: 20.0, ActiveOutposts: 1, HeldCaptives: 4, RestlessCaptives: 3, ActiveRebels: 3, Day: 1);
        engine.StepHour(DefaultCfg(), 1, currentDay: 1);

        Assert.Contains(supply.StockAdded, s => s.Node == "town:outpost" && s.Good == "labour" && Math.Abs(s.Amount - 2.0) < 0.001);
        Assert.Equal(2.0, engine.Stats.OpenArmsLabourUnits, 2);
        Assert.Contains(twr.Notes, n => n.Contains("rebellion", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, engine.Stats.OpenArmsRebellions);
    }

    [Fact]
    public void SaveLoadV5_RoundTripsNewState_ReadsV4_AndFailsClosedOnSrOaErrors()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var sr = new FakeServiceRecordSource();
        var oa = new FakeOpenArmsSource();
        var engine = new BridgeEngine(kuo, supply, serviceRecord: sr, openArms: oa);

        kuo.ActiveWars.Add(new WarPairSnapshot("hn", "shek"));
        kuo.ChronicleNews.Add(new ChronicleNewsSnapshot(1, 2, 1, "Leader fell", 0, "town:stack"));
        sr.Battles.Add(new BattleReportSnapshot(7, 10, 11, 1, "bandits", "Squin", "shek_kingdom", "broken", false, 10, 10, 5, 0, "Win"));
        oa.Snapshot = new OpenArmsSnapshot(12.0, 1, 2, 0, 0, 1);
        engine.StepHour(DefaultCfg(), 1, currentDay: 1);

        using var msV5 = new MemoryStream();
        engine.Write(msV5);
        msV5.Position = 0;

        var reloaded = new BridgeEngine(kuo, supply, serviceRecord: sr, openArms: oa);
        reloaded.Read(msV5);
        Assert.Equal(1, reloaded.ChronicleCursor);
        Assert.Contains("hn|shek", reloaded.KnownActiveWars);
        Assert.Equal(7, reloaded.LastBattleNumber);

        // Legacy v4 payload loads cleanly with default v5 values
        using var msV4 = new MemoryStream();
        using (var w = new BinaryWriter(msV4, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write(4); // v4
            w.Write(2); // ledgerCursor
            w.Write(1); // lastRaidsWon
            w.Write(0); // trackedCount
            w.Write(0); // siegeCount
            w.Write(3); // lastAttritionDay
            w.Write(4); // lastAmbushes
            w.Write(0); // pressureCount
            w.Write(0); // contractCount
        }
        msV4.Position = 0;

        var fromV4 = new BridgeEngine(kuo, supply, serviceRecord: sr, openArms: oa);
        fromV4.Read(msV4);
        Assert.Equal(2, fromV4.LedgerCursor);
        Assert.Equal(0, fromV4.ChronicleCursor);
        Assert.Empty(fromV4.KnownActiveWars);

        // Fail-closed when optional ServiceRecord & OpenArms throw
        sr.ThrowOnCalls = true;
        oa.ThrowOnCalls = true;
        var resilient = new BridgeEngine(kuo, supply, serviceRecord: sr, openArms: oa);
        resilient.StepHour(DefaultCfg(), 1, currentDay: 1);
        resilient.StepHour(DefaultCfg(), 1, currentDay: 2);
        Assert.Equal(2, resilient.Stats.Steps);
        Assert.True(resilient.Stats.Errors > 0);
    }

    [Fact]
    public void MultiClan_SingleParticipant_ExcludesNeutralClanFromCatsMeritAndRetaliation()
    {
        var kuo = new MultiClanKuoSource();
        var supply = new FakeSupplySink();
        var twr = new FakeWastelandSink();
        var player = new MultiClanPlayerContext { NearbyFactions = [2] }; // Only Clan 2 nearby; Clan 7 is neutral elsewhere
        var engine = new BridgeEngine(kuo, supply, wasteland: twr, player: player);

        var legacyCfg = DefaultCfg() with { RequireActiveParticipation = false };
        kuo.NationFactions["shek"] = ["shek_kingdom"];
        kuo.NationFactions["hn"] = ["holy_nation"];
        supply.Nodes.Add(new SupplyNodeSnapshot("town:squin", "shek_kingdom", true, false, Fed: 0.90, 0.7, 30, 15, Name: "Squin"));
        supply.Nodes.Add(new SupplyNodeSnapshot("town:stack", "holy_nation", true, false, Fed: 0.90, 0.7, 30, 15, Name: "Stack"));
        engine.StepHour(legacyCfg, 1, currentDay: 1);

        kuo.Assaults.Add(new AssaultSnapshot(
            "hn", "holy_nation", 81, "town_squin", "town:squin", "shek",
            StartDay: 2, StartHours: 25, AtTarget: 26,
            Kind: BridgeOpKind.Siege, Forces: 30, Men: 30,
            StagingRecordId: "town_stack", StagingNodeId: "town:stack"));
        engine.StepHour(legacyCfg, 1, currentDay: 2);

        // Assault breaks -> Clan 2 gets 4500c, +15 merit, -5 HN relation; Clan 7 untouched
        kuo.Assaults.Clear();
        engine.StepHour(legacyCfg, 1, currentDay: 2);

        Assert.Equal(4500, player.CatsByFaction.GetValueOrDefault(2));
        Assert.Equal(0, player.CatsByFaction.GetValueOrDefault(7));
        Assert.Single(kuo.MeritByFaction, m => m.FactionIndex == 2 && m.Nation == "shek" && m.Delta == 15);
        Assert.DoesNotContain(kuo.MeritByFaction, m => m.FactionIndex == 7);
        Assert.Contains(player.RelByFaction, r => r.FactionIndex == 2 && r.Target == "holy_nation" && Math.Abs(r.Delta - (-5f)) < 0.001);
        Assert.DoesNotContain(player.RelByFaction, r => r.FactionIndex == 7);
    }

    [Fact]
    public void MultiClan_TwoParticipants_SplitVsFullPayouts_IndependentMeritCaps_BothRetaliated()
    {
        // SplitMultiClanRewards = true
        var kuo = new MultiClanKuoSource();
        var supply = new FakeSupplySink();
        var twr = new FakeWastelandSink();
        var player = new MultiClanPlayerContext { NearbyFactions = [2, 7] };
        var engine = new BridgeEngine(kuo, supply, wasteland: twr, player: player);
        var splitCfg = DefaultCfg() with { SplitMultiClanRewards = true, RequireActiveParticipation = false };

        kuo.NationFactions["shek"] = ["shek_kingdom"];
        kuo.NationFactions["hn"] = ["holy_nation"];
        supply.Nodes.Add(new SupplyNodeSnapshot("town:squin", "shek_kingdom", true, false, Fed: 0.90, 0.7, 30, 15, Name: "Squin"));
        engine.StepHour(splitCfg, 1, currentDay: 1);

        kuo.Assaults.Add(new AssaultSnapshot(
            "hn", "holy_nation", 82, "town_squin", "town:squin", "shek",
            StartDay: 2, StartHours: 25, AtTarget: 26,
            Kind: BridgeOpKind.Siege, Forces: 30, Men: 30,
            StagingRecordId: "", StagingNodeId: ""));
        engine.StepHour(splitCfg, 1, currentDay: 2);
        kuo.Assaults.Clear();
        engine.StepHour(splitCfg, 1, currentDay: 2);

        Assert.Equal(2250, player.CatsByFaction[2]);
        Assert.Equal(2250, player.CatsByFaction[7]);
        Assert.Equal(15, engine.MeritAwardedTodayByFaction[2]);
        Assert.Equal(15, engine.MeritAwardedTodayByFaction[7]);
        Assert.Contains(player.RelByFaction, r => r.FactionIndex == 2 && r.Target == "holy_nation");
        Assert.Contains(player.RelByFaction, r => r.FactionIndex == 7 && r.Target == "holy_nation");

        // SplitMultiClanRewards = false -> full payout to each clan
        var kuo2 = new MultiClanKuoSource();
        var supply2 = new FakeSupplySink();
        var player2 = new MultiClanPlayerContext { NearbyFactions = [2, 7] };
        var engine2 = new BridgeEngine(kuo2, supply2, wasteland: new FakeWastelandSink(), player: player2);
        kuo2.NationFactions["shek"] = ["shek_kingdom"];
        supply2.Nodes.Add(new SupplyNodeSnapshot("town:squin", "shek_kingdom", true, false, Fed: 0.90, 0.7, 30, 15, Name: "Squin"));
        var fullCfg = DefaultCfg() with { SplitMultiClanRewards = false, RequireActiveParticipation = false };
        engine2.StepHour(fullCfg, 1, currentDay: 1);
        kuo2.Assaults.Add(new AssaultSnapshot(
            "hn", "holy_nation", 83, "town_squin", "town:squin", "shek",
            StartDay: 2, StartHours: 25, AtTarget: 26,
            Kind: BridgeOpKind.Siege, Forces: 30, Men: 30,
            StagingRecordId: "", StagingNodeId: ""));
        engine2.StepHour(fullCfg, 1, currentDay: 2);
        kuo2.Assaults.Clear();
        engine2.StepHour(fullCfg, 1, currentDay: 2);

        Assert.Equal(4500, player2.CatsByFaction[2]);
        Assert.Equal(4500, player2.CatsByFaction[7]);
    }

    [Fact]
    public void MultiClan_FiefdomOwnerCredit_RoutesSiegeReliefToOwningClan()
    {
        var kuo = new MultiClanKuoSource();
        var supply = new FakeSupplySink();
        var player = new MultiClanPlayerContext { NearbyFactions = [] }; // Nobody standing at Squin
        player.FactionIds["clan_beta"] = 7;
        var engine = new BridgeEngine(kuo, supply, wasteland: new FakeWastelandSink(), player: player);
        var legacyCfg = DefaultCfg() with { RequireActiveParticipation = false };

        kuo.NationFactions["shek"] = ["shek_kingdom"];
        supply.Nodes.Add(new SupplyNodeSnapshot("town:squin", "shek_kingdom", true, false, Fed: 0.40, 0.5, 30, 15, Name: "Squin"));
        supply.Nodes.Add(new SupplyNodeSnapshot("town:beta_base", "clan_beta", true, true, Fed: 0.90, 0.8, 10, 5, Name: "Beta Keep", CountedFrom: "fiefdom"));
        engine.StepHour(legacyCfg, 1, currentDay: 1);

        kuo.Assaults.Add(new AssaultSnapshot(
            "hn", "holy_nation", 84, "town_squin", "town:squin", "shek",
            StartDay: 2, StartHours: 25, AtTarget: 26,
            Kind: BridgeOpKind.Siege, Forces: 30, Men: 30,
            StagingRecordId: "", StagingNodeId: ""));
        engine.StepHour(legacyCfg, 1, currentDay: 2);

        // Squin relieved by Beta Keep's Fiefdom -> only Clan 7 gets SiegeRelief payout + merit
        supply.Nodes[0] = supply.Nodes[0] with { Fed = 0.80 };
        engine.StepHour(legacyCfg, 1, currentDay: 2);

        Assert.Equal(3000, player.CatsByFaction.GetValueOrDefault(7));
        Assert.Equal(0, player.CatsByFaction.GetValueOrDefault(2));
        Assert.Single(kuo.MeritByFaction, m => m.FactionIndex == 7 && m.Delta == 8);
    }

    [Fact]
    public void MultiClan_OpenArms_RoutesLabourPerClanBase()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var oa = new FakeOpenArmsSource();
        var engine = new BridgeEngine(kuo, supply, openArms: oa);

        supply.Nodes.Add(new SupplyNodeSnapshot("town:alpha_base", "clan_alpha", true, true, Fed: 0.90, 0.8, 10, 5, Name: "Alpha Hold", CountedFrom: "fiefdom"));
        supply.Nodes.Add(new SupplyNodeSnapshot("town:beta_base", "clan_beta", true, true, Fed: 0.90, 0.8, 10, 5, Name: "Beta Keep", CountedFrom: "fiefdom"));
        oa.Snapshot = new OpenArmsSnapshot(0, 2, 4, 0, 0, 1, new Dictionary<string, double> { ["alpha_base"] = 0, ["beta_base"] = 0 });
        engine.StepHour(DefaultCfg(), 1, currentDay: 1);

        // Alpha works 16h (+2 labour), Beta works 8h (+1 labour)
        oa.Snapshot = new OpenArmsSnapshot(24, 2, 4, 0, 0, 1, new Dictionary<string, double> { ["alpha_base"] = 16, ["beta_base"] = 8 });
        engine.StepHour(DefaultCfg(), 1, currentDay: 1);

        Assert.Contains(supply.StockAdded, s => s.Node == "town:alpha_base" && s.Good == "labour" && Math.Abs(s.Amount - 2.0) < 0.001);
        Assert.Contains(supply.StockAdded, s => s.Node == "town:beta_base" && s.Good == "labour" && Math.Abs(s.Amount - 1.0) < 0.001);
        Assert.Equal(3.0, engine.Stats.OpenArmsLabourUnits, 2);
    }

    [Fact]
    public void SaveLoadV6_RoundTripsMultiClanParticipantsAndMeritCaps_AndReadsV5()
    {
        var kuo = new MultiClanKuoSource();
        var supply = new FakeSupplySink();
        var player = new MultiClanPlayerContext { NearbyFactions = [2, 7] };
        var engine = new BridgeEngine(kuo, supply, wasteland: new FakeWastelandSink(), player: player);
        var legacyCfg = DefaultCfg() with { RequireActiveParticipation = false };

        kuo.NationFactions["shek"] = ["shek_kingdom"];
        supply.Nodes.Add(new SupplyNodeSnapshot("town:squin", "shek_kingdom", true, false, Fed: 0.90, 0.7, 30, 15, Name: "Squin"));
        engine.StepHour(legacyCfg, 1, currentDay: 1);

        kuo.Assaults.Add(new AssaultSnapshot(
            "hn", "holy_nation", 85, "town_squin", "town:squin", "shek",
            StartDay: 2, StartHours: 25, AtTarget: 26,
            Kind: BridgeOpKind.Siege, Forces: 30, Men: 30,
            StagingRecordId: "", StagingNodeId: ""));
        engine.StepHour(legacyCfg, 1, currentDay: 2);

        using var msV6 = new MemoryStream();
        engine.Write(msV6);
        msV6.Position = 0;

        var reloaded = new BridgeEngine(kuo, supply, wasteland: new FakeWastelandSink(), player: player);
        reloaded.Read(msV6);
        var loaded = reloaded.ActiveContracts["kuo.break.town:squin.85"];
        Assert.NotNull(loaded.ParticipatingFactions);
        Assert.Equal([2, 7], loaded.ParticipatingFactions!);

        // Backward-compatible v5 payload loads cleanly
        using var msV5 = new MemoryStream();
        using (var w = new BinaryWriter(msV5, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write(5); // v5
            w.Write(0); // ledgerCursor
            w.Write(0); // lastRaidsWon
            w.Write(0); // trackedCount
            w.Write(0); // siegeCount
            w.Write(1); // lastAttritionDay
            w.Write(0); // lastAmbushes
            w.Write(0); // pressureCount
            w.Write(0); // contractCount
            w.Write(3); // chronicleCursor
            w.Write(0); // activeWarsCount
            w.Write(2); // meritDay
            w.Write(12); // meritAwardedToday
            w.Write(2); // lastOutlawNpcCheckDay
            w.Write(5); // lastBattleNumber
            w.Write(1L); // openArmsDay
            w.Write(4.0); // lastOpenArmsWorkHours
        }
        msV5.Position = 0;

        var fromV5 = new BridgeEngine(kuo, supply);
        fromV5.Read(msV5);
        Assert.Equal(3, fromV5.ChronicleCursor);
        Assert.Equal(12, fromV5.MeritAwardedToday);
        Assert.Equal(12, fromV5.MeritAwardedTodayByFaction[-1]);
    }

    [Fact]
    public void ZeroFreeMoney_SiegeReliefAndSupplyCrisis_RequireRealFoodDelivery()
    {
        var kuo = new MultiClanKuoSource();
        var supply = new FakeSupplySink();
        var player = new MultiClanPlayerContext { NearbyFactions = [2, 7] }; // Both clans standing in Squin doing nothing
        var engine = new BridgeEngine(kuo, supply, wasteland: new FakeWastelandSink(), player: player);

        kuo.NationFactions["shek"] = ["shek_kingdom"];
        supply.Nodes.Add(new SupplyNodeSnapshot("town:squin", "shek_kingdom", true, false, Fed: 0.40, 0.5, 30, 15, Name: "Squin", X: 10, Z: 20));
        supply.Nodes.Add(new SupplyNodeSnapshot("town:alpha_base", "clan_alpha", true, true, Fed: 0.90, 0.8, 10, 5, Name: "Alpha Hold", CountedFrom: "fiefdom"));
        engine.StepHour(DefaultCfg(), 1, currentDay: 1);

        kuo.Assaults.Add(new AssaultSnapshot(
            "hn", "holy_nation", 91, "town_squin", "town:squin", "shek",
            StartDay: 2, StartHours: 25, AtTarget: 26,
            Kind: BridgeOpKind.Siege, Forces: 30, Men: 30,
            StagingRecordId: "", StagingNodeId: ""));
        engine.StepHour(DefaultCfg(), 1, currentDay: 2);

        // Clan 2 delivers only 3 units (< MinFoodUnitsForRelief=5); Clan 7 delivers nothing.
        engine.RecordFoodDelivery("town:squin", 2, 3);
        supply.Nodes[0] = supply.Nodes[0] with { Fed = 0.85 };
        engine.StepHour(DefaultCfg(), 1, currentDay: 2);

        Assert.Equal(0, player.CatsByFaction.GetValueOrDefault(2));
        Assert.Equal(0, player.CatsByFaction.GetValueOrDefault(7));
        Assert.Empty(kuo.MeritByFaction);

        // New SiegeRelief where Clan 7 actually delivers 8 units of food -> only Clan 7 gets paid.
        kuo.Assaults.Clear();
        supply.Nodes[0] = supply.Nodes[0] with { Fed = 0.40 };
        engine.StepHour(DefaultCfg(), 1, currentDay: 3);
        kuo.Assaults.Add(new AssaultSnapshot(
            "hn", "holy_nation", 92, "town_squin", "town:squin", "shek",
            StartDay: 3, StartHours: 49, AtTarget: 50,
            Kind: BridgeOpKind.Siege, Forces: 30, Men: 30,
            StagingRecordId: "", StagingNodeId: ""));
        engine.StepHour(DefaultCfg(), 1, currentDay: 3);
        engine.RecordFoodDelivery("town:squin", 7, 8);
        supply.Nodes[0] = supply.Nodes[0] with { Fed = 0.85 };
        engine.StepHour(DefaultCfg(), 1, currentDay: 3);

        Assert.Equal(0, player.CatsByFaction.GetValueOrDefault(2));
        Assert.Equal(3000, player.CatsByFaction.GetValueOrDefault(7));
        Assert.Single(kuo.MeritByFaction, m => m.FactionIndex == 7 && m.Delta == 8);
    }

    [Fact]
    public void ZeroFreeMoney_BreakAssaultAndOutlawCamp_RequireCombatHitsOrKills()
    {
        var kuo = new MultiClanKuoSource();
        var supply = new FakeSupplySink();
        var twr = new FakeWastelandSink();
        var player = new MultiClanPlayerContext { NearbyFactions = [2, 7] }; // Standing near Squin without fighting
        var engine = new BridgeEngine(kuo, supply, wasteland: twr, player: player);

        kuo.NationFactions["shek"] = ["shek_kingdom"];
        supply.Nodes.Add(new SupplyNodeSnapshot("town:squin", "shek_kingdom", true, false, Fed: 0.90, 0.7, 30, 15, Name: "Squin", X: 100, Z: 200));
        twr.Outlaws.Add(new OutlawCampSnapshot("Dust King", "dust_bandits", "alive", "raiding", 35000, HasCamp: true, CampX: 1200, CampZ: 1200, Known: true));
        engine.StepHour(DefaultCfg(), 1, currentDay: 1);

        kuo.Assaults.Add(new AssaultSnapshot(
            "hn", "holy_nation", 95, "town_squin", "town:squin", "shek",
            StartDay: 2, StartHours: 25, AtTarget: 26,
            Kind: BridgeOpKind.Siege, Forces: 30, Men: 30,
            StagingRecordId: "", StagingNodeId: ""));
        engine.StepHour(DefaultCfg(), 1, currentDay: 2);

        // Only Clan 2 lands a combat hit near Squin; nobody fights at Dust King's camp.
        engine.RecordCombatParticipation(2, 110f, 205f, 450.0);
        // Hit far away from Dust King camp does not credit Clan 7.
        engine.RecordCombatParticipation(7, 3000f, 3000f, 450.0);

        kuo.Assaults.Clear();
        twr.Outlaws[0] = twr.Outlaws[0] with { Status = "dead", HasCamp = false };
        engine.StepHour(DefaultCfg(), 1, currentDay: 3);

        Assert.Equal(4500, player.CatsByFaction.GetValueOrDefault(2)); // BreakAssault only!
        Assert.Equal(0, player.CatsByFaction.GetValueOrDefault(7)); // Outlaw camp closed silently!
    }

    [Fact]
    public void SlaveMarket_DynamicLabourPricing_GlutDiscounts_ShortageBonuses_AndPurchaseBlocksExploit()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var player = new MultiClanPlayerContext();
        player.CatsByFaction[2] = 50; // Small purse to verify clamp >= 0 on heavy glut discount
        var engine = new BridgeEngine(kuo, supply, player: player);
        var cfg = DefaultCfg();

        // 1. Flooded town (0.60x on 400c base -> -160c adjustment, clamped at purse=0 => -50c) + adds 1.0 labour
        supply.LabourMultipliers["town:glut"] = 0.60;
        var (glutMult, glutDelta, glutAdded) = engine.HandleNpcSlaveSale(cfg, "town:glut", 2, 400);
        Assert.Equal(0.60, glutMult, 2);
        Assert.Equal(-50, glutDelta);
        Assert.Equal(0, player.CatsByFaction[2]);
        Assert.Equal(1.0, glutAdded, 2);
        Assert.Contains(supply.StockAdded, s => s.Node == "town:glut" && s.Good == "labour" && Math.Abs(s.Amount - 1.0) < 0.001);
        Assert.Contains(supply.PlayerTradeMoney, m => m.Node == "town:glut" && Math.Abs(m.Delta - 50.0) < 0.001);

        // 2. Starved town (1.80x on 400c base -> +320c bonus) + debits town treasury (-320) + adds 1.0 labour
        supply.LabourMultipliers["town:starved"] = 1.80;
        var (shortMult, shortDelta, shortAdded) = engine.HandleNpcSlaveSale(cfg, "town:starved", 2, 400);
        Assert.Equal(1.80, shortMult, 2);
        Assert.Equal(320, shortDelta);
        Assert.Equal(320, player.CatsByFaction[2]);
        Assert.Equal(1.0, shortAdded, 2);
        Assert.Contains(supply.PlayerTradeMoney, m => m.Node == "town:starved" && Math.Abs(m.Delta - (-320.0)) < 0.001);

        // 3. Anti-exploit: buying a slave removes 1.0 labour
        double removed = engine.HandleNpcSlavePurchase(cfg, "town:starved");
        Assert.Equal(1.0, removed, 2);
        Assert.Contains(supply.StockRemoved, s => s.Node == "town:starved" && s.Good == "labour" && Math.Abs(s.Amount - 1.0) < 0.001);
    }

    [Fact]
    public void MarkForSale_TogglePruneAndFiefdomExport_WorksCleanly()
    {
        var kuo = new FakeKuoSource();
        var supply = new FakeSupplySink();
        var player = new MultiClanPlayerContext();
        var engine = new BridgeEngine(kuo, supply, wasteland: new FakeWastelandSink(), player: player);
        var cfg = DefaultCfg();

        Assert.True(engine.TryToggleMarkForSale(1001UL));
        Assert.True(engine.TryToggleMarkForSale(2002UL));
        Assert.False(engine.TryToggleMarkForSale(2002UL)); // Unmarked!
        Assert.Equal([1001UL], engine.SnapshotMarkedForSale());

        supply.LabourMultipliers["town:sho_battai"] = 1.50;
        var (mult, payout, labour) = engine.RecordFiefdomSlaveExport(cfg, "town:sho_battai", 7, 1001UL, "Dust Bandit", 400);
        Assert.Equal(1.50, mult, 2);
        Assert.Equal(600, payout);
        Assert.Equal(1.0, labour, 2);
        Assert.Equal(600, player.CatsByFaction[7]);
        Assert.Empty(engine.MarkedForSale);
        Assert.Equal(1, engine.Stats.FiefdomSlavesExported);
        Assert.Contains(supply.Events, e => e.Key == "kuo_fiefdom_slave_export" && e.Node == "town:sho_battai" && e.Good == "labour");

        // Prune removes stale/recruited captives
        engine.TryToggleMarkForSale(3003UL);
        engine.TryToggleMarkForSale(4004UL);
        Assert.Equal(1, engine.PruneMarkedForSale(id => id == 4004UL));
        Assert.Equal([4004UL], engine.SnapshotMarkedForSale());
    }

    [Fact]
    public void NetSyncCodecs_RoundTripCommandAndSnapshot_AndPopulateUiClient()
    {
        var cmdCodec = new ToggleMarkForSaleCodec();
        using var cmdMs = new MemoryStream();
        using (var w = new BinaryWriter(cmdMs, System.Text.Encoding.UTF8, leaveOpen: true))
            cmdCodec.Write(w, new ToggleMarkForSaleCommand(987654321UL, "cage-site-42") { Tick = 77 });
        cmdMs.Position = 0;
        ToggleMarkForSaleCommand decodedCmd;
        using (var r = new BinaryReader(cmdMs, System.Text.Encoding.UTF8, leaveOpen: true))
            decodedCmd = cmdCodec.Read(r, 77);
        Assert.Equal(987654321UL, decodedCmd.CaptiveLastingId);
        Assert.Equal("cage-site-42", decodedCmd.CageSiteId);
        Assert.Equal(77, decodedCmd.Tick);

        var snapCodec = new BridgeUiSnapshotCodec();
        var snap = new BridgeUiSnapshot(
            [111UL, 222UL],
            [new SlaverRateEntry("town:sho_battai", "Sho-Battai", 1.75)]);
        using var snapMs = new MemoryStream();
        using (var w = new BinaryWriter(snapMs, System.Text.Encoding.UTF8, leaveOpen: true))
            snapCodec.Write(w, snap);
        snapMs.Position = 0;
        BridgeUiSnapshot decodedSnap;
        using (var r = new BinaryReader(snapMs, System.Text.Encoding.UTF8, leaveOpen: true))
            decodedSnap = snapCodec.Read(r);
        Assert.Equal([111UL, 222UL], decodedSnap.MarkedForSale);
        Assert.Single(decodedSnap.SlaverRates);
        Assert.Equal("Sho-Battai", decodedSnap.SlaverRates[0].TownName);
        Assert.Equal(1.75, decodedSnap.SlaverRates[0].Multiplier, 2);

        BridgeUiClient.Apply(decodedSnap);
        Assert.True(BridgeUiClient.IsMarked(111UL));
        Assert.False(BridgeUiClient.IsMarked(999UL));
        Assert.Single(BridgeUiClient.SlaverRates);
        BridgeUiClient.Reset();
    }

    [Fact]
    public void SaveLoadV7_RoundTripsMarkedForSaleAndParticipation_AndReadsV6()
    {
        var kuo = new MultiClanKuoSource();
        var supply = new FakeSupplySink();
        var player = new MultiClanPlayerContext();
        var engine = new BridgeEngine(kuo, supply, wasteland: new FakeWastelandSink(), player: player);
        kuo.NationFactions["shek"] = ["shek_kingdom"];
        supply.Nodes.Add(new SupplyNodeSnapshot("town:squin", "shek_kingdom", true, false, Fed: 0.40, 0.5, 30, 15, Name: "Squin", X: 50, Z: 60));
        engine.StepHour(DefaultCfg(), 1, currentDay: 1);
        kuo.Assaults.Add(new AssaultSnapshot(
            "hn", "holy_nation", 99, "town_squin", "town:squin", "shek",
            StartDay: 2, StartHours: 25, AtTarget: 26,
            Kind: BridgeOpKind.Siege, Forces: 30, Men: 30,
            StagingRecordId: "", StagingNodeId: ""));
        engine.StepHour(DefaultCfg(), 1, currentDay: 2);

        engine.TryToggleMarkForSale(5555UL);
        engine.RecordFoodDelivery("town:squin", 2, 4);
        engine.RecordCombatParticipation(7, 50f, 60f, 450.0);
        supply.LabourMultipliers["town:squin"] = 1.50;
        engine.RecordFiefdomSlaveExport(DefaultCfg(), "town:squin", 7, 7777UL, "Raider", 400);

        using var msV7 = new MemoryStream();
        engine.Write(msV7);
        msV7.Position = 0;

        var reloaded = new BridgeEngine(kuo, supply, wasteland: new FakeWastelandSink(), player: player);
        reloaded.Read(msV7);
        Assert.Contains(5555UL, reloaded.MarkedForSale);
        Assert.Equal(4, reloaded.ContractFoodDelivered["kuo.relief.town:squin"][2]);
        Assert.Contains(7, reloaded.ContractCombatClans["kuo.break.town:squin.99"]);
        Assert.Equal(1, reloaded.Stats.SlavesSoldToLabour);
        Assert.Equal(1, reloaded.Stats.FiefdomSlavesExported);
        Assert.Equal(600, reloaded.Stats.SlaveMarketCatsDelta);

        // Backward-compatible v6 payload loads cleanly
        using var msV6 = new MemoryStream();
        using (var w = new BinaryWriter(msV6, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write(6); // v6
            w.Write(0); // ledgerCursor
            w.Write(0); // lastRaidsWon
            w.Write(0); // trackedCount
            w.Write(0); // siegeCount
            w.Write(1); // lastAttritionDay
            w.Write(0); // lastAmbushes
            w.Write(0); // pressureCount
            w.Write(0); // contractCount
            w.Write(2); // chronicleCursor
            w.Write(0); // activeWarsCount
            w.Write(2); // meritDay
            w.Write(0); // meritAwardedToday
            w.Write(2); // lastOutlawNpcCheckDay
            w.Write(0); // lastBattleNumber
            w.Write(1L); // openArmsDay
            w.Write(0.0); // lastOpenArmsWorkHours
            w.Write(1); // meritByFaction count
            w.Write(2); w.Write(9);
            w.Write(0); // pf count
        }
        msV6.Position = 0;
        var fromV6 = new BridgeEngine(kuo, supply);
        fromV6.Read(msV6);
        Assert.Equal(9, fromV6.MeritAwardedTodayByFaction[2]);
        Assert.Empty(fromV6.MarkedForSale);
    }

    [Fact]
    public void MarkForSale_CommandAndSystem_ImplementPausedInterfaces()
    {
        Assert.True(typeof(IPausedCommand).IsAssignableFrom(typeof(ToggleMarkForSaleCommand)));
        Assert.True(typeof(IPausedCommandHandler).IsAssignableFrom(typeof(KuoSupplyBridgeSystem)));
    }

    [Fact]
    public void MeitouManifest_HasVersion060_AndLowercaseFiefdomLoadAfter()
    {
        Assert.Equal("0.6.0", KuoSupplyBridgeMod.VersionString);

        string manifestPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "KuoSupplyBridge", "meitou.json"));
        Assert.True(File.Exists(manifestPath), $"Missing manifest at {manifestPath}");

        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var root = doc.RootElement;
        Assert.Equal("0.6.0", root.GetProperty("version").GetString());

        var loadAfter = root.GetProperty("loadAfter").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains("fiefdom", loadAfter);
        Assert.DoesNotContain("Fiefdom", loadAfter);
    }

    [Fact]
    public void SiteAndTownResolutionHelpers_HandleEdgeCases()
    {
        var nodes = new List<SupplyNodeSnapshot>
        {
            new("town:squin", "shek_kingdom", Active: true, IsPlayerBase: false, 0.8, 0.7, 20, 10, Name: "Squin", X: 100, Z: 100),
            new("town:player", "player", Active: true, IsPlayerBase: true, 0.9, 0.9, 10, 5, Name: "Base", X: 105, Z: 105),
            new("town:dead", "shek_kingdom", Active: false, IsPlayerBase: false, 0.0, 0.0, 0, 0, Name: "Ruins", X: 101, Z: 101),
            new("town:far", "holy_nation", Active: true, IsPlayerBase: false, 0.8, 0.7, 30, 15, Name: "Stack", X: 1200, Z: 1200),
        };
        string? FindByName(string name) => name.Equals("Squin", StringComparison.OrdinalIgnoreCase) ? "town:squin" : null;

        // ResolveSiteNodeId edge cases (incl. Fiefdom bare InstanceId and TownSite Town.Id fallback)
        Assert.Null(KuoSupplyBridgeSystem.ResolveSiteNodeId(null, FindByName, nodes));
        Assert.Null(KuoSupplyBridgeSystem.ResolveSiteNodeId("   ", FindByName, nodes));
        Assert.Equal("town:squin", KuoSupplyBridgeSystem.ResolveSiteNodeId("squin", FindByName, nodes));
        Assert.Equal("town:far", KuoSupplyBridgeSystem.ResolveSiteNodeId("TOWN:FAR", FindByName, nodes));
        Assert.Equal("town:far", KuoSupplyBridgeSystem.ResolveSiteNodeId("far", _ => null, nodes));
        Assert.Null(KuoSupplyBridgeSystem.ResolveSiteNodeId("raw_building_1234", FindByName, nodes));

        // ResolveNodeIdForTownIndex & Town.Id fallback (non-sequential TownSite.Index values)
        var squinData = new TownData { Id = "town_squin", Name = "Squin" };
        var unknownData = new TownData { Id = "town_nowhere", Name = "Nowhere" };
        var sites = new List<TownSite>
        {
            new(Index: 7, Record: squinData, Position: new Vector3(100, 0, 100), Zone: default),
            new(Index: 12, Record: unknownData, Position: new Vector3(500, 0, 500), Zone: default),
        };
        Assert.Equal("town:squin", KuoSupplyBridgeSystem.ResolveSiteNodeId("town_squin", FindByName, nodes, sites));
        Assert.Equal("town:squin", KuoSupplyBridgeSystem.ResolveNodeIdForTownIndex(7, sites, FindByName));
        Assert.Null(KuoSupplyBridgeSystem.ResolveNodeIdForTownIndex(12, sites, FindByName));
        Assert.Null(KuoSupplyBridgeSystem.ResolveNodeIdForTownIndex(99, sites, FindByName));
        Assert.Null(KuoSupplyBridgeSystem.ResolveNodeIdForTownIndex(-1, sites, FindByName));
        Assert.Null(KuoSupplyBridgeSystem.ResolveNodeIdForTownIndex(7, null, FindByName));

        // ResolveNearestSupplyNode skips player bases & inactive nodes and enforces 600m radius
        Assert.Equal("town:squin", KuoSupplyBridgeSystem.ResolveNearestSupplyNode(new Vector3(102, 0, 102), nodes, maxDistance: 600f));
        Assert.Null(KuoSupplyBridgeSystem.ResolveNearestSupplyNode(new Vector3(600, 0, 600), nodes, maxDistance: 600f));
        Assert.Equal("town:far", KuoSupplyBridgeSystem.ResolveNearestSupplyNode(new Vector3(1190, 0, 1200), nodes, maxDistance: 600f));
    }

    [Fact]
    public void IsFoodGood_AcceptsPrefixedAndBareFoodKeys_RejectsNonFood()
    {
        Assert.True(SupplyLinesReflectionSink.IsFoodGood("food.grain"));
        Assert.True(SupplyLinesReflectionSink.IsFoodGood("food.rice"));
        Assert.True(SupplyLinesReflectionSink.IsFoodGood("food.cactus"));
        Assert.True(SupplyLinesReflectionSink.IsFoodGood("food.meat"));
        Assert.True(SupplyLinesReflectionSink.IsFoodGood("food.fruit"));
        Assert.True(SupplyLinesReflectionSink.IsFoodGood("FOOD.GRAIN"));
        Assert.True(SupplyLinesReflectionSink.IsFoodGood("grain"));
        Assert.True(SupplyLinesReflectionSink.IsFoodGood("food"));

        Assert.False(SupplyLinesReflectionSink.IsFoodGood("food."));
        Assert.False(SupplyLinesReflectionSink.IsFoodGood("arms"));
        Assert.False(SupplyLinesReflectionSink.IsFoodGood("iron"));
        Assert.False(SupplyLinesReflectionSink.IsFoodGood("materials"));
        Assert.False(SupplyLinesReflectionSink.IsFoodGood("labour"));
        Assert.False(SupplyLinesReflectionSink.IsFoodGood(""));
        Assert.False(SupplyLinesReflectionSink.IsFoodGood(null));
    }

    [Fact]
    public void OpenArmsTargetNode_PrefersNonCountedPlayerBase_FallsBackSafely()
    {
        var fiefdomCounted = new SupplyNodeSnapshot("town:keep", "player", Active: true, IsPlayerBase: true, 0.8, 0.7, 20, 10, Name: "Keep", CountedFrom: "fiefdom");
        var plainBase = new SupplyNodeSnapshot("town:farm", "player", Active: true, IsPlayerBase: true, 0.8, 0.7, 12, 6, Name: "Farm");
        var npcTown = new SupplyNodeSnapshot("town:squin", "shek_kingdom", Active: true, IsPlayerBase: false, 0.8, 0.7, 30, 15, Name: "Squin");

        // Prefers non-counted player base even when townKey matches a Fiefdom-counted node.
        var picked = BridgeEngine.SelectOpenArmsTargetNode([fiefdomCounted, plainBase, npcTown], "Keep");
        Assert.Equal("town:farm", picked?.NodeId);

        // Falls back cleanly to matching Fiefdom-counted node when no non-counted player base exists.
        var countedOnly = BridgeEngine.SelectOpenArmsTargetNode([fiefdomCounted, npcTown], "Keep");
        Assert.Equal("town:keep", countedOnly?.NodeId);

        // Without a townKey, still prefers non-counted player base.
        var fallback = BridgeEngine.SelectOpenArmsTargetNode([npcTown, fiefdomCounted, plainBase], townKey: null);
        Assert.Equal("town:farm", fallback?.NodeId);
    }

    [Fact]
    public void DonateRecruitGuard_TracksNestedDepthAndPreservesException()
    {
        Assert.False(SlaveTradePatches.IsInDonateRecruit);
        SlaveTradePatches.DonateRecruitPrefix();
        Assert.True(SlaveTradePatches.IsInDonateRecruit);
        SlaveTradePatches.DonateRecruitPrefix();
        Assert.True(SlaveTradePatches.IsInDonateRecruit);

        var ex = new InvalidOperationException("boom");
        Assert.Same(ex, SlaveTradePatches.DonateRecruitFinalizer(ex));
        Assert.True(SlaveTradePatches.IsInDonateRecruit);

        Assert.Null(SlaveTradePatches.DonateRecruitFinalizer(null));
        Assert.False(SlaveTradePatches.IsInDonateRecruit);
    }

    sealed class MultiClanKuoSource : IKuoSource
    {
        public bool IsBound => true;
        public bool IsActive => true;
        public string StatusText => "linked (multi-clan-career)";
        public List<AssaultSnapshot> Assaults { get; } = [];
        public Dictionary<string, HashSet<string>> NationFactions { get; } = new(StringComparer.Ordinal);
        public List<(int FactionIndex, string Nation, int Delta, string Reason)> MeritByFaction { get; } = [];

        public bool TryBind() => true;
        public IReadOnlyList<AssaultSnapshot> GetAssaults() => Assaults.ToList();
        public IReadOnlyList<LedgerEntry> GetLedger() => [];
        public int GetRaidsWon() => 0;
        public bool IsTownPlundered(string townRecordId) => false;
        public IReadOnlySet<string> GetFactionsForNation(string nationKey) =>
            NationFactions.TryGetValue(nationKey, out var s) ? s : new HashSet<string>();
        public IReadOnlyList<string> GetWarringNations() => [];
        public double ApplyNationAttrition(string nationKey, double men) => 0;
        public int GetAmbushes() => 0;
        public IReadOnlyList<TownPressureSnapshot> GetTownPressures() => [];
        public string? FindNationForFaction(string factionId) =>
            NationFactions.FirstOrDefault(kv => kv.Value.Contains(factionId)).Key;
        public int AwardCareerMerit(string nationKey, int delta, string reason) =>
            AwardCareerMeritForFaction(-1, nationKey, delta, reason);
        public int AwardCareerMeritForFaction(int factionIndex, string nationKey, int delta, string reason)
        {
            MeritByFaction.Add((factionIndex, nationKey, delta, reason));
            return delta;
        }
    }

    sealed class MultiClanPlayerContext : IPlayerContext
    {
        public List<int> NearbyFactions { get; set; } = [];
        public Dictionary<string, int> FactionIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<int, long> CatsByFaction { get; } = [];
        public List<(int FactionIndex, string Target, float Delta)> RelByFaction { get; } = [];

        public bool IsAnyPlayerNear(float x, float z, double radius) => NearbyFactions.Count > 0;
        public IReadOnlyList<int> GetNearbyPlayerFactions(float x, float z, double radius) => NearbyFactions.ToList();
        public IReadOnlyList<int> GetActivePlayerFactions() => [2, 7];
        public bool IsHumanFaction(int factionIndex) => factionIndex is 2 or 7;
        public bool PayCats(long cats) => PayCatsToFaction(-1, cats);
        public bool PayCatsToFaction(int factionIndex, long cats) => cats > 0 && AdjustCatsForFaction(factionIndex, cats) > 0;
        public long AdjustCatsForFaction(int factionIndex, long delta)
        {
            long before = CatsByFaction.GetValueOrDefault(factionIndex);
            long after = Math.Max(0L, before + delta);
            CatsByFaction[factionIndex] = after;
            return after - before;
        }
        public bool AdjustFactionRelation(string factionIdOrName, float delta) => AdjustFactionRelationForFaction(-1, factionIdOrName, delta);
        public bool AdjustFactionRelationForFaction(int factionIndex, string factionIdOrName, float delta)
        {
            RelByFaction.Add((factionIndex, factionIdOrName, delta));
            return true;
        }
        public int ResolveFactionIndex(string factionIdOrName) =>
            FactionIds.TryGetValue(factionIdOrName, out int id) ? id : -1;
    }

    sealed class FakeServiceRecordSource : IServiceRecordSource
    {
        public bool IsBound => true;
        public bool IsActive => true;
        public string StatusText => "linked";
        public bool ThrowOnCalls { get; set; }
        public List<BattleReportSnapshot> Battles { get; } = [];
        public bool TryBind() => true;
        public IReadOnlyList<BattleReportSnapshot> GetBattles(double sinceHours) =>
            ThrowOnCalls ? throw new InvalidOperationException("sr boom") : Battles.ToList();
    }

    sealed class FakeOpenArmsSource : IOpenArmsSource
    {
        public bool IsBound => true;
        public bool IsActive => true;
        public string StatusText => "linked";
        public bool ThrowOnCalls { get; set; }
        public OpenArmsSnapshot? Snapshot { get; set; }
        public bool TryBind() => true;
        public OpenArmsSnapshot? ReadSnapshot(long currentDay) =>
            ThrowOnCalls ? throw new InvalidOperationException("oa boom") : Snapshot;
    }

    sealed class FakeWastelandSink : IWastelandSink
    {
        public bool IsBound => true;
        public bool IsActive => true;
        public int ApiVersion => 11;
        public string StatusText => "linked";
        public bool ThrowOnCalls { get; set; }

        public List<(string Node, string Kind, string Faction, string Text, int Weight, string Source)> Reports { get; } = [];
        public List<string> Notes { get; } = [];
        public List<(string Faction, double Amount, string Reason)> Forgiven { get; } = [];
        public List<(string Id, string Title, string Giver, string Place, string Objective, string Reward, string Source)> Jobs { get; } = [];
        public List<string> ClosedJobs { get; } = [];
        public List<(string Town, double Amount, string Reason)> AddedHeat { get; } = [];
        public List<(string Caption, string Place, int Weight)> Moments { get; } = [];
        public List<OutlawCampSnapshot> Outlaws { get; } = [];
        public Dictionary<string, string> StrikeAnswers { get; } = new(StringComparer.Ordinal);
        public List<(string Name, string By, bool Bloodied, string Source)> StruckHideouts { get; } = [];

        public bool TryBind() => true;

        public bool ReportAtNode(string nodeId, string kind, string faction, string text, int weight, string source)
        {
            if (ThrowOnCalls) throw new InvalidOperationException("twr boom");
            Reports.Add((nodeId, kind, faction, text, weight, source));
            return true;
        }

        public bool Note(string text)
        {
            if (ThrowOnCalls) throw new InvalidOperationException("twr boom");
            Notes.Add(text);
            return true;
        }

        public bool Forgive(string faction, double amount, string reason)
        {
            if (ThrowOnCalls) throw new InvalidOperationException("twr boom");
            Forgiven.Add((faction, amount, reason));
            return true;
        }

        public bool PostJob(string id, string title, string giver, string place, string objective, string reward, string source)
        {
            if (ThrowOnCalls) throw new InvalidOperationException("twr boom");
            Jobs.Add((id, title, giver, place, objective, reward, source));
            return true;
        }

        public bool CloseJob(string id, string source)
        {
            if (ThrowOnCalls) throw new InvalidOperationException("twr boom");
            ClosedJobs.Add(id);
            return true;
        }

        public bool AddHeat(string townName, double amount, string reason)
        {
            if (ThrowOnCalls) throw new InvalidOperationException("twr boom");
            AddedHeat.Add((townName, amount, reason));
            return true;
        }

        public bool Moment(string caption, string place, int weight)
        {
            if (ThrowOnCalls) throw new InvalidOperationException("twr boom");
            Moments.Add((caption, place, weight));
            return true;
        }

        public IReadOnlyList<OutlawCampSnapshot> GetOutlaws() =>
            ThrowOnCalls ? throw new InvalidOperationException("twr boom") : Outlaws.ToList();

        public string StrikeAnswer(string outlawName) =>
            ThrowOnCalls ? throw new InvalidOperationException("twr boom") : StrikeAnswers.GetValueOrDefault(outlawName, "");

        public bool HideoutStruck(string outlawName, string by, bool bloodied, string source)
        {
            if (ThrowOnCalls) throw new InvalidOperationException("twr boom");
            StruckHideouts.Add((outlawName, by, bloodied, source));
            return true;
        }
    }

    sealed class FakePlayerContext : IPlayerContext
    {
        public bool IsNear { get; set; }
        public bool ThrowOnCalls { get; set; }
        public long PaidCats { get; private set; }
        public List<(string Faction, float Delta)> RelationDeltas { get; } = [];

        public bool IsAnyPlayerNear(float x, float z, double radius)
        {
            if (ThrowOnCalls) throw new InvalidOperationException("player boom");
            return IsNear;
        }

        public bool PayCats(long cats)
        {
            if (ThrowOnCalls) throw new InvalidOperationException("pay boom");
            PaidCats += cats;
            return true;
        }

        public bool AdjustFactionRelation(string factionIdOrName, float delta)
        {
            if (ThrowOnCalls) throw new InvalidOperationException("rel boom");
            RelationDeltas.Add((factionIdOrName, delta));
            return true;
        }
    }

    sealed class SyntheticWarfare
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public int Army(object? g, string nation, object? o) =>
            nation == "starving" ? 100 : 50;
    }

    sealed class FakeKuoSource : IKuoSource
    {
        public bool BindOk { get; set; } = true;
        public bool ThrowOnRead { get; set; }
        public bool IsBound => BindOk;
        public bool IsActive => BindOk;
        public string StatusText => BindOk ? "ok" : "missing";

        public List<AssaultSnapshot> Assaults { get; } = [];
        public List<LedgerEntry> Ledger { get; } = [];
        public int RaidsWon { get; set; }
        public int Ambushes { get; set; }
        public List<TownPressureSnapshot> TownPressures { get; } = [];
        public HashSet<string> PlunderedTowns { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, HashSet<string>> NationFactions { get; } = new(StringComparer.Ordinal);
        public List<string> WarringNations { get; } = [];
        public List<(string Nation, double Men)> AttritionCalls { get; } = [];
        public List<WarPairSnapshot> ActiveWars { get; } = [];
        public List<ChronicleNewsSnapshot> ChronicleNews { get; } = [];
        public List<(string Nation, int Delta, string Reason)> MeritAwards { get; } = [];

        public bool TryBind() => BindOk;
        public IReadOnlyList<AssaultSnapshot> GetAssaults() => ThrowOnRead ? throw new InvalidOperationException("boom") : Assaults.ToList();
        public IReadOnlyList<LedgerEntry> GetLedger() => Ledger.ToList();
        public int GetRaidsWon() => RaidsWon;
        public bool IsTownPlundered(string townRecordId) => PlunderedTowns.Contains(townRecordId);
        public IReadOnlySet<string> GetFactionsForNation(string nationKey) =>
            NationFactions.TryGetValue(nationKey, out var s) ? s : new HashSet<string>();
        public IReadOnlyList<string> GetWarringNations() => WarringNations.ToList();
        public double ApplyNationAttrition(string nationKey, double men)
        {
            AttritionCalls.Add((nationKey, men));
            return men;
        }
        public int GetAmbushes() => Ambushes;
        public IReadOnlyList<TownPressureSnapshot> GetTownPressures() => TownPressures.ToList();
        public IReadOnlyList<WarPairSnapshot> GetActiveWars() => ActiveWars.ToList();
        public IReadOnlyList<ChronicleNewsSnapshot> GetChronicleNews() => ChronicleNews.ToList();
        public string? FindNationForFaction(string factionId) =>
            NationFactions.FirstOrDefault(kv => kv.Value.Contains(factionId)).Key;
        public int AwardCareerMerit(string nationKey, int delta, string reason)
        {
            MeritAwards.Add((nationKey, delta, reason));
            return delta;
        }
    }

    sealed class FakeSupplySink : ISupplySink
    {
        public bool IsBound => true;
        public bool IsActive => true;
        public bool HasDeepWorldHooks { get; set; } = true;
        public long Generation => 1;
        public string StatusText => "ok";

        public List<SupplyNodeSnapshot> Nodes { get; } = [];
        public List<(string Node, double Delta)> TreasuryDeltas { get; } = [];
        public List<(string Node, string Good, double Amount, string Reason)> Consumed { get; } = [];
        public List<(string Key, string Node, string Other, string Faction, string Good, double Amount)> Events { get; } = [];
        public Dictionary<string, bool> BesiegedStates { get; } = new(StringComparer.Ordinal);
        public List<(string Target, string? Home, double Frac, string? Faction)> RaidShocks { get; } = [];
        public Dictionary<(string, string), string> RaiderHomes { get; } = [];
        public List<string> BumpedRoads { get; } = [];
        public Dictionary<string, int> RoadRiskByNode { get; } = new(StringComparer.Ordinal);
        public List<(string Node, string Good, double Amount)> StockAdded { get; } = [];
        public List<(string Node, string Good, double Amount)> StockRemoved { get; } = [];
        public List<(string Node, double Delta)> PlayerTradeMoney { get; } = [];
        public Dictionary<string, double> LabourMultipliers { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool TryBind() => true;
        public IReadOnlyList<SupplyNodeSnapshot> GetNodes() => Nodes;

        public double AddTreasury(string nodeId, double catsDelta)
        {
            TreasuryDeltas.Add((nodeId, catsDelta));
            return catsDelta;
        }

        public bool TryConsume(string nodeId, string good, double amount, string reason)
        {
            Consumed.Add((nodeId, good, amount, reason));
            return true;
        }

        public bool RecordEvent(string key, string nodeId, string otherNodeId, string faction, string goodKey, double amount)
        {
            Events.Add((key, nodeId, otherNodeId, faction, goodKey, amount));
            return true;
        }

        public bool SetBesieged(string nodeId, bool besieged)
        {
            BesiegedStates[nodeId] = besieged;
            return true;
        }

        public double ApplyRaidShock(string targetNodeId, string? raiderNodeId, double lossFraction, string? raiderFaction)
        {
            RaidShocks.Add((targetNodeId, raiderNodeId, lossFraction, raiderFaction));
            return 25.0 * lossFraction;
        }

        public string? FindRaiderHome(string? faction, string targetNodeId) =>
            faction != null && RaiderHomes.TryGetValue((faction, targetNodeId), out var home) ? home : null;

        public void BumpRoadRisk(string nodeId, int targetMin = 1, int cap = 5)
        {
            BumpedRoads.Add(nodeId);
            int cur = RoadRiskByNode.GetValueOrDefault(nodeId, 0);
            RoadRiskByNode[nodeId] = Math.Min(cap, Math.Max(cur + 1, targetMin));
        }

        public int DecayRoadRisk(int steps = 1)
        {
            int decayed = 0;
            foreach (var k in RoadRiskByNode.Keys.ToList())
            {
                int cur = RoadRiskByNode[k];
                if (cur <= 0) continue;
                RoadRiskByNode[k] = Math.Max(0, cur - steps);
                decayed++;
            }
            return decayed;
        }

        public double AddStock(string nodeId, string good, double amount)
        {
            StockAdded.Add((nodeId, good, amount));
            return amount;
        }

        public double RemoveStock(string nodeId, string good, double amount)
        {
            StockRemoved.Add((nodeId, good, amount));
            return amount;
        }

        public double RecordPlayerTradeMoney(string nodeId, double catsDelta)
        {
            PlayerTradeMoney.Add((nodeId, catsDelta));
            return catsDelta;
        }

        public double GetLabourPriceMultiplier(string nodeId) =>
            LabourMultipliers.TryGetValue(nodeId, out var m) ? m : 1.0;

        public int CalmRoadRisk(string nodeId, int delta = 1)
        {
            if (!RoadRiskByNode.TryGetValue(nodeId, out int cur) || cur <= 0) return 0;
            RoadRiskByNode[nodeId] = Math.Max(0, cur - delta);
            return 1;
        }
    }
}
