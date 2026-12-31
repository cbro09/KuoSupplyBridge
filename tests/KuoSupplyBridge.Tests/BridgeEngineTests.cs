using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using KuoSupplyBridge.Adapters;
using KuoSupplyBridge.Core;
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

        // Seed day 1
        engine.StepHour(DefaultCfg(), 1, currentDay: 1);
        // Day 2 hour 1 -> triggers once for starving warring "hn" only
        engine.StepHour(DefaultCfg(), 1, currentDay: 2);
        // Day 2 hour 2 -> must NOT apply twice on same day
        engine.StepHour(DefaultCfg(), 1, currentDay: 2);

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
        reloaded.StepHour(DefaultCfg(), 1, currentDay: 2);
        reloaded.StepHour(DefaultCfg(), 1, currentDay: 2);
        Assert.Single(kuo.AttritionCalls);

        // Toggle off on day 3 -> must NOT apply
        var disabledCfg = DefaultCfg() with { FamineWarExhaustion = false };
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
        Assert.Contains(supply.Events, e => e.Key == "kuo_ambush" && e.Node == "town:stack" && Math.Abs(e.Amount - 2.25) < 0.001);
        Assert.Equal(1, engine.Stats.AmbushDisruptions);
        Assert.Equal(2.25, engine.Stats.AmbushGoodsDrained, 3);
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
        Assert.Contains("supply=not bound (deep=False)", initialStatus);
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
        Assert.Contains("SupplyLines: SupplyLines.Meitou assembly not loaded (active=False, deep=False)", testLink);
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
    }
}
