using System.Collections;
using System.Numerics;
using System.Reflection;
using HarmonyLib;
using KuoSupplyBridge.Adapters;
using KuoSupplyBridge.Core;
using Meitou.Simulation;
using Xunit;

namespace KuoSupplyBridge.Tests;

public sealed class StarsectorEconomyTests
{
    static BridgeConfigSnapshot DefaultCfg() => BridgeConfigSnapshot.From(new BridgeSettings());

    [Fact]
    public void CaravanSale_StarvingTown_PaysMarkup_AndFeedsSupplyStockBeforePricing()
    {
        var kuo = new FakeKuo();
        var supply = new FakeSupply();
        supply.GoodPriceByKey["town:squin|arms"] = 1.80;

        var engine = new BridgeEngine(kuo, supply);
        long adjusted = engine.HandleFiefdomCaravanSale(DefaultCfg(), "town:squin", "arms", units: 4, basePrice: 1000);

        Assert.Equal(1800L, adjusted);
        Assert.Single(supply.PriceQueries);
        Assert.Equal(("town:squin", "arms", 0.0), supply.PriceQueries[0]); // Queried BEFORE AddStock
        Assert.Single(supply.AddedStock);
        Assert.Equal(("town:squin", "arms", 4.0), supply.AddedStock[0]);
        Assert.Equal(1, engine.Stats.FiefdomGoodsSoldToSupply);
        Assert.Equal(4.0, engine.Stats.FiefdomGoodsUnitsFed, 3);
        Assert.Equal(800L, engine.Stats.FiefdomCaravanCatsDelta);
        Assert.Contains(supply.Events, e => e.Key == "kuo_fiefdom_sale" && e.Node == "town:squin" && e.Good == "arms" && Math.Abs(e.Amount - 4.0) < 0.001);
    }

    [Fact]
    public void CaravanSale_FloodedTown_ClampsTo040Floor_AndIgnoresLabour()
    {
        var kuo = new FakeKuo();
        var supply = new FakeSupply();
        supply.GoodPriceByKey["town:heft|food.rice"] = 0.15; // Below 0.40 floor
        supply.GoodPriceByKey["town:heft|labour"] = 1.50;

        var engine = new BridgeEngine(kuo, supply);
        long adjusted = engine.HandleFiefdomCaravanSale(DefaultCfg(), "town:heft", "food.rice", units: 10, basePrice: 1000);

        Assert.Equal(400L, adjusted);
        Assert.Equal(-600L, engine.Stats.FiefdomCaravanCatsDelta);
        Assert.Equal(1, engine.Stats.FiefdomGoodsSoldToSupply);

        // Labour must be ignored by the goods economy handler (handled by slave market path instead).
        long labourUnchanged = engine.HandleFiefdomCaravanSale(DefaultCfg(), "town:heft", "labour", units: 3, basePrice: 500);
        Assert.Equal(500L, labourUnchanged);
        Assert.Single(supply.AddedStock);
        Assert.Equal(1, engine.Stats.FiefdomGoodsSoldToSupply);
    }

    [Fact]
    public void CaravanBuy_DrainsSupplyLinesStock_AndIgnoresLabour()
    {
        var kuo = new FakeKuo();
        var supply = new FakeSupply();
        var engine = new BridgeEngine(kuo, supply);

        double removed = engine.HandleFiefdomCaravanBuy(DefaultCfg(), "town:stack", "iron", units: 6);
        Assert.Equal(6.0, removed, 3);
        Assert.Single(supply.RemovedStock);
        Assert.Equal(("town:stack", "iron", 6.0), supply.RemovedStock[0]);
        Assert.Equal(1, engine.Stats.FiefdomGoodsBoughtFromSupply);
        Assert.Equal(6.0, engine.Stats.FiefdomGoodsUnitsDrained, 3);
        Assert.Contains(supply.Events, e => e.Key == "kuo_fiefdom_buy" && e.Node == "town:stack" && e.Good == "iron" && Math.Abs(e.Amount - 6.0) < 0.001);

        double labourRemoved = engine.HandleFiefdomCaravanBuy(DefaultCfg(), "town:stack", "labour", units: 2);
        Assert.Equal(0.0, labourRemoved, 3);
        Assert.Single(supply.RemovedStock);
    }

    [Fact]
    public void FiefdomCaravanBuyPatch_DiffsManifestEntries_AndInvokesCallback()
    {
        FiefdomCaravanBuyPatch.ResetForTests();
        var harmony = new Harmony($"kuosupplybridge.test.buy.{Guid.NewGuid():N}");
        var captured = new List<(string DestId, string Record, int Units)>();

        bool installed = FiefdomCaravanBuyPatch.TryInstallOnType(
            harmony,
            typeof(FakeFiefdomSystem),
            (_, destId, record, units) => captured.Add((destId, record, units)),
            _ => { });

        Assert.True(installed);
        Assert.True(FiefdomCaravanBuyPatch.IsInstalled);

        var sys = new FakeFiefdomSystem();
        var trip = new FakeTraderTrip { DestinationId = "site_squin", Manifest = ["preexisting_item"] };
        sys.BuyDesiredGoodsAtDestinationTown(null!, null!, null!, null!, trip, null!, Vector3.Zero);

        Assert.Equal(2, captured.Count);
        Assert.Contains(("site_squin", "item_iron_plates", 2), captured);
        Assert.Contains(("site_squin", "item_ration_pack", 1), captured);

        harmony.UnpatchAll(harmony.Id);
        FiefdomCaravanBuyPatch.ResetForTests();
    }

    [Fact]
    public void FiefdomCaravanBuyPatch_CapturesPackAnimalOverflowManifests()
    {
        FiefdomCaravanBuyPatch.ResetForTests();
        var harmony = new Harmony($"kuosupplybridge.test.packbuy.{Guid.NewGuid():N}");
        var captured = new List<(string DestId, string Record, int Units)>();

        bool installed = FiefdomCaravanBuyPatch.TryInstallOnType(
            harmony,
            typeof(FakeFiefdomSystemWithPack),
            (_, destId, record, units) => captured.Add((destId, record, units)),
            _ => { });

        Assert.True(installed);

        var sys = new FakeFiefdomSystemWithPack();
        var trip = new FakeTraderTrip { DestinationId = "site_heft", Manifest = ["old_item"] };
        sys.BuyDesiredGoodsAtDestinationTown(null!, null!, null!, null!, trip, null!, Vector3.Zero);

        Assert.Contains(("site_heft", "item_arms_sword", 1), captured);
        Assert.Contains(("site_heft", "item_hashish", 2), captured);   // existing animal list past prior count
        Assert.Contains(("site_heft", "item_dried_meat", 1), captured); // newly added animal list starting at 0

        harmony.UnpatchAll(harmony.Id);
        FiefdomCaravanBuyPatch.ResetForTests();
    }

    [Fact]
    public void CaravanSale_SkipsFallback_WhenNativeSupplyLinesLinkActive()
    {
        var kuo = new FakeKuo();
        var supply = new FakeSupply();
        supply.GoodPriceByKey["town:squin|arms"] = 1.80;

        var engine = new BridgeEngine(kuo, supply);
        long result = engine.HandleFiefdomCaravanSale(
            DefaultCfg(), "town:squin", "arms", units: 5, basePrice: 1000,
            nativeSupplyLinesHandlesSales: true);

        Assert.Equal(1000L, result);
        Assert.Empty(supply.AddedStock);
        Assert.Empty(supply.PriceQueries);
        Assert.Equal(0, engine.Stats.FiefdomGoodsSoldToSupply);
        Assert.Equal(0.0, engine.Stats.FiefdomGoodsUnitsFed, 3);
    }

    [Fact]
    public void DailyWartimeDrain_FallsBackToRemoveStock_WhenTryConsumeReturnsFalse()
    {
        var kuo = new FakeKuo();
        var supply = new FakeSupply { RejectTryConsume = true, PartialRemoveReturn = 0.4 };
        kuo.NationFactions["hn"] = ["holy_nation"];
        kuo.WarringNations.Add("hn");
        supply.Nodes.Add(new SupplyNodeSnapshot("town:stack", "holy_nation", Active: true, IsPlayerBase: false, Fed: 0.90, ProsperityScore: 0.80, 40, 20));

        var cfg = DefaultCfg() with { FamineWarExhaustion = false, LowProsperityWarExhaustion = false };
        var engine = new BridgeEngine(kuo, supply);

        engine.StepHour(cfg, 1, currentDay: 1);
        engine.StepHour(cfg, 1, currentDay: 2);

        Assert.Equal(3, supply.RemovedStock.Count);
        Assert.Contains(supply.RemovedStock, r => r.Node == "town:stack" && r.Good == "arms" && Math.Abs(r.Amount - 1.5) < 0.001);
        Assert.Contains(supply.RemovedStock, r => r.Node == "town:stack" && r.Good == "materials" && Math.Abs(r.Amount - 1.0) < 0.001);
        Assert.Contains(supply.RemovedStock, r => r.Node == "town:stack" && r.Good == "iron" && Math.Abs(r.Amount - 1.0) < 0.001);
        Assert.Equal(1, engine.Stats.WartimeDailyDrainTicks);
        Assert.Equal(1.2, engine.Stats.WartimeDailyGoodsDrained, 3); // 3 goods * 0.4 partial removal
    }

    [Fact]
    public void DailyWartimeDrain_ConsumesArmsMaterialsIronForWarringNationsOnly_OncePerDay()
    {
        var kuo = new FakeKuo();
        var supply = new FakeSupply();
        kuo.NationFactions["hn"] = ["holy_nation"];
        kuo.NationFactions["peaceful"] = ["traders_guild"];
        kuo.WarringNations.Add("hn");

        supply.Nodes.Add(new SupplyNodeSnapshot("town:stack", "holy_nation", Active: true, IsPlayerBase: false, Fed: 0.90, ProsperityScore: 0.80, 40, 20));
        supply.Nodes.Add(new SupplyNodeSnapshot("town:mybase", "holy_nation", Active: true, IsPlayerBase: true, Fed: 0.90, ProsperityScore: 0.80, 10, 5));
        supply.Nodes.Add(new SupplyNodeSnapshot("town:heng", "traders_guild", Active: true, IsPlayerBase: false, Fed: 0.90, ProsperityScore: 0.80, 40, 20));

        var cfg = DefaultCfg() with { FamineWarExhaustion = false, LowProsperityWarExhaustion = false };
        var engine = new BridgeEngine(kuo, supply);

        // Day 1 seeds baseline without firing daily upkeep.
        engine.StepHour(cfg, 1, currentDay: 1);
        Assert.Empty(supply.Consumed);

        // Day 2 fires once across active non-player warring towns only.
        engine.StepHour(cfg, 1, currentDay: 2);
        engine.StepHour(cfg, 1, currentDay: 2);

        Assert.Equal(3, supply.Consumed.Count);
        Assert.Contains(supply.Consumed, c => c.Node == "town:stack" && c.Good == "arms" && Math.Abs(c.Amount - 1.5) < 0.001 && c.Reason == "kuo_wartime_upkeep");
        Assert.Contains(supply.Consumed, c => c.Node == "town:stack" && c.Good == "materials" && Math.Abs(c.Amount - 1.0) < 0.001 && c.Reason == "kuo_wartime_upkeep");
        Assert.Contains(supply.Consumed, c => c.Node == "town:stack" && c.Good == "iron" && Math.Abs(c.Amount - 1.0) < 0.001 && c.Reason == "kuo_wartime_upkeep");
        Assert.DoesNotContain(supply.Consumed, c => c.Node == "town:heng" || c.Node == "town:mybase");
        Assert.Equal(1, engine.Stats.WartimeDailyDrainTicks);
        Assert.Equal(3.5, engine.Stats.WartimeDailyGoodsDrained, 3);
        Assert.Contains(supply.Events, e => e.Key == "kuo_wartime_upkeep" && e.Node == "town:stack");
    }

    [Fact]
    public void DailyLowProsperityAttrition_AppliesWarExhaustion_WhenAverageProsperityDrops()
    {
        var kuo = new FakeKuo();
        var supply = new FakeSupply();
        kuo.NationFactions["shek"] = ["shek_kingdom"];
        kuo.WarringNations.Add("shek");

        // High Fed (0.95) so famine attrition doesn't trigger, but low ProsperityScore (0.225 -> severity 0.5 -> 2.0 men).
        supply.Nodes.Add(new SupplyNodeSnapshot("town:squin", "shek_kingdom", Active: true, IsPlayerBase: false, Fed: 0.95, ProsperityScore: 0.225, 30, 15));

        var cfg = DefaultCfg() with { WartimeDailySupplyDrain = false };
        var engine = new BridgeEngine(kuo, supply);

        engine.StepHour(cfg, 1, currentDay: 1);
        engine.StepHour(cfg, 1, currentDay: 2);
        engine.StepHour(cfg, 1, currentDay: 2);

        Assert.Single(kuo.AttritionCalls);
        Assert.Equal("shek", kuo.AttritionCalls[0].Nation);
        Assert.Equal(2.0, kuo.AttritionCalls[0].Men, 2);
        Assert.Equal(1, engine.Stats.LowProsperityAttritionTicks);
        Assert.Equal(2.0, engine.Stats.LowProsperityAttritionMen, 2);
        Assert.Contains(supply.Events, e => e.Key == "kuo_supply_attrition" && e.Node == "town:squin" && e.Good == "arms");
    }

    [Fact]
    public void MobilizationSiegeAndAmbush_AllDrainMaterials()
    {
        var kuo = new FakeKuo();
        var supply = new FakeSupply();
        var engine = new BridgeEngine(kuo, supply);
        var cfg = DefaultCfg() with { WartimeDailySupplyDrain = false, FamineWarExhaustion = false, LowProsperityWarExhaustion = false };

        engine.StepHour(cfg, 1, currentDay: 1);

        // Launch siege (50 men -> 50 * 0.06 = 3.0 materials) and have it active at target (50 * 0.01 = 0.50 materials/hr).
        kuo.Assaults.Add(new AssaultSnapshot(
            "hn", "holy_nation", 42, "town_squin", "town:squin", "shek",
            StartDay: 2, StartHours: 25, AtTarget: 26,
            Kind: BridgeOpKind.Siege, Forces: 50, Men: 50,
            StagingRecordId: "town_stack", StagingNodeId: "town:stack"));

        // Plus an ambush against Squin (0.75 materials).
        kuo.Ambushes = 1;
        kuo.TownPressures.Add(new TownPressureSnapshot("town_squin", "town:squin", Points: 1, Day: 2));

        engine.StepHour(cfg, 1, currentDay: 2);

        Assert.Contains(supply.Consumed, c => c.Node == "town:stack" && c.Good == "materials" && Math.Abs(c.Amount - 3.0) < 0.001 && c.Reason == "kuo_mobilize");
        Assert.Contains(supply.Consumed, c => c.Node == "town:squin" && c.Good == "materials" && Math.Abs(c.Amount - 0.5) < 0.001 && c.Reason == "kuo_siege");
        Assert.Contains(supply.Consumed, c => c.Node == "town:squin" && c.Good == "materials" && Math.Abs(c.Amount - 0.75) < 0.001 && c.Reason == "kuo_ambush");
    }

    [Fact]
    public void ComputeArmyMultiplier_Uses55FedAnd45ProsperityWeighting()
    {
        var kuo = new FakeKuo();
        var supply = new FakeSupply();
        kuo.NationFactions["mix"] = ["mix_faction"];
        supply.Nodes.Add(new SupplyNodeSnapshot("town:mix", "mix_faction", Active: true, IsPlayerBase: false, Fed: 1.0, ProsperityScore: 0.0, 20, 10));

        var engine = new BridgeEngine(kuo, supply);
        // health = 0.55 * 1.0 + 0.45 * 0.0 = 0.55
        // mult = 0.50 + 0.55 * (1.15 - 0.50) = 0.50 + 0.3575 = 0.8575
        Assert.Equal(0.8575, engine.ComputeArmyMultiplier(DefaultCfg(), "mix"), 4);
    }

    [Fact]
    public void SaveLoad_V8RoundTrip_AndReadsV7Cleanly()
    {
        var kuo = new FakeKuo();
        var supply = new FakeSupply();
        supply.GoodPriceByKey["town:squin|arms"] = 1.5;

        var engine = new BridgeEngine(kuo, supply);
        engine.HandleFiefdomCaravanSale(DefaultCfg(), "town:squin", "arms", 4, 1000);
        engine.HandleFiefdomCaravanBuy(DefaultCfg(), "town:squin", "iron", 2);
        engine.Stats.WartimeDailyDrainTicks = 3;
        engine.Stats.WartimeDailyGoodsDrained = 10.5;
        engine.Stats.LowProsperityAttritionTicks = 2;
        engine.Stats.LowProsperityAttritionMen = 5.5;

        using var ms = new MemoryStream();
        engine.Write(ms);
        byte[] v8Bytes = ms.ToArray();

        // Confirm v8 round-trip preserves all 9 new counters.
        var reloaded = new BridgeEngine(kuo, supply);
        using (var rs = new MemoryStream(v8Bytes))
            reloaded.Read(rs);

        Assert.Equal(1, reloaded.Stats.FiefdomGoodsSoldToSupply);
        Assert.Equal(4.0, reloaded.Stats.FiefdomGoodsUnitsFed, 3);
        Assert.Equal(500L, reloaded.Stats.FiefdomCaravanCatsDelta);
        Assert.Equal(1, reloaded.Stats.FiefdomGoodsBoughtFromSupply);
        Assert.Equal(2.0, reloaded.Stats.FiefdomGoodsUnitsDrained, 3);
        Assert.Equal(3, reloaded.Stats.WartimeDailyDrainTicks);
        Assert.Equal(10.5, reloaded.Stats.WartimeDailyGoodsDrained, 3);
        Assert.Equal(2, reloaded.Stats.LowProsperityAttritionTicks);
        Assert.Equal(5.5, reloaded.Stats.LowProsperityAttritionMen, 3);

        // Build a valid v7 blob by patching version header 8->7 and truncating the trailing v8 block (72 bytes).
        byte[] v7Bytes = new byte[v8Bytes.Length - (9 * 8)];
        Array.Copy(v8Bytes, v7Bytes, v7Bytes.Length);
        BitConverter.GetBytes(7).CopyTo(v7Bytes, 0);

        var fromV7 = new BridgeEngine(kuo, supply);
        using (var rs = new MemoryStream(v7Bytes))
            fromV7.Read(rs);

        Assert.Equal(0, fromV7.Stats.FiefdomGoodsSoldToSupply);
        Assert.Equal(0.0, fromV7.Stats.FiefdomGoodsUnitsFed, 3);
        Assert.Equal(0, fromV7.Stats.WartimeDailyDrainTicks);
        Assert.Equal(0.0, fromV7.Stats.LowProsperityAttritionMen, 3);
    }

    sealed class FakeTraderTrip
    {
        public string DestinationId { get; set; } = "";
        public List<string> Manifest { get; set; } = [];
    }

    sealed class FakeFiefdomSystem
    {
        public void BuyDesiredGoodsAtDestinationTown(
            World? world,
            object? town,
            object? state,
            object? cold,
            FakeTraderTrip trip,
            object? buyInv,
            Vector3 traderPos)
        {
            trip.Manifest.Add("item_iron_plates");
            trip.Manifest.Add("item_iron_plates");
            trip.Manifest.Add("item_ration_pack");
        }
    }

    sealed class FakeFiefdomSystemWithPack
    {
        readonly Dictionary<ulong, List<string>> _packManifests = new()
        {
            [101UL] = ["existing_pack_item"],
        };

        public void BuyDesiredGoodsAtDestinationTown(
            World? world,
            object? town,
            object? state,
            object? cold,
            FakeTraderTrip trip,
            object? buyInv,
            Vector3 traderPos)
        {
            trip.Manifest.Add("item_arms_sword");
            _packManifests[101UL].Add("item_hashish");
            _packManifests[101UL].Add("item_hashish");
            _packManifests[202UL] = ["item_dried_meat"];
        }
    }

    sealed class FakeKuo : IKuoSource
    {
        public bool IsBound => true;
        public bool IsActive => true;
        public string StatusText => "fake";
        public List<AssaultSnapshot> Assaults { get; } = [];
        public List<LedgerEntry> Ledger { get; } = [];
        public List<TownPressureSnapshot> TownPressures { get; } = [];
        public List<string> WarringNations { get; } = [];
        public Dictionary<string, HashSet<string>> NationFactions { get; } = new(StringComparer.Ordinal);
        public List<(string Nation, double Men)> AttritionCalls { get; } = [];
        public int Ambushes { get; set; }

        public bool TryBind() => true;
        public IReadOnlyList<AssaultSnapshot> GetAssaults() => Assaults;
        public IReadOnlyList<LedgerEntry> GetLedger() => Ledger;
        public int GetRaidsWon() => 0;
        public bool IsTownPlundered(string townRecordId) => false;
        public IReadOnlySet<string> GetFactionsForNation(string nationKey) =>
            NationFactions.TryGetValue(nationKey, out var s) ? s : new HashSet<string>();
        public IReadOnlyList<string> GetWarringNations() => WarringNations;
        public double ApplyNationAttrition(string nationKey, double men) { AttritionCalls.Add((nationKey, men)); return men; }
        public int GetAmbushes() => Ambushes;
        public IReadOnlyList<TownPressureSnapshot> GetTownPressures() => TownPressures;
    }

    sealed class FakeSupply : ISupplySink
    {
        public bool IsBound => true;
        public bool IsActive => true;
        public bool HasDeepWorldHooks => true;
        public long Generation => 1;
        public string StatusText => "fake";
        public bool RejectTryConsume { get; set; }
        public double? PartialRemoveReturn { get; set; }
        public List<SupplyNodeSnapshot> Nodes { get; } = [];
        public Dictionary<string, double> GoodPriceByKey { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(string Node, string Good, double PriorAdded)> PriceQueries { get; } = [];
        public List<(string Node, string Good, double Amount)> AddedStock { get; } = [];
        public List<(string Node, string Good, double Amount)> RemovedStock { get; } = [];
        public List<(string Node, string Good, double Amount, string Reason)> Consumed { get; } = [];
        public List<(string Key, string Node, string Other, string Faction, string Good, double Amount)> Events { get; } = [];

        public bool TryBind() => true;
        public IReadOnlyList<SupplyNodeSnapshot> GetNodes() => Nodes;
        public double AddTreasury(string nodeId, double catsDelta) => catsDelta;
        public bool TryConsume(string nodeId, string good, double amount, string reason)
        {
            if (RejectTryConsume) return false;
            Consumed.Add((nodeId, good, amount, reason));
            return true;
        }
        public bool RecordEvent(string key, string nodeId, string otherNodeId, string faction, string goodKey, double amount) { Events.Add((key, nodeId, otherNodeId, faction, goodKey, amount)); return true; }
        public bool SetBesieged(string nodeId, bool besieged) => true;
        public double ApplyRaidShock(string targetNodeId, string? raiderNodeId, double lossFraction, string? raiderFaction) => 0;
        public string? FindRaiderHome(string? faction, string targetNodeId) => null;
        public void BumpRoadRisk(string nodeId, int targetMin = 1, int cap = 5) { }
        public int DecayRoadRisk(int steps = 1) => 0;
        public double AddStock(string nodeId, string good, double amount) { AddedStock.Add((nodeId, good, amount)); return amount; }
        public double RemoveStock(string nodeId, string good, double amount)
        {
            RemovedStock.Add((nodeId, good, amount));
            return PartialRemoveReturn ?? amount;
        }
        public double GetGoodPriceMultiplier(string nodeId, string goodKey)
        {
            double prior = AddedStock.Where(a => a.Node == nodeId && a.Good == goodKey).Sum(a => a.Amount);
            PriceQueries.Add((nodeId, goodKey, prior));
            return GoodPriceByKey.TryGetValue($"{nodeId}|{goodKey}", out double m) ? m : 1.0;
        }
    }
}
