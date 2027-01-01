using System.Runtime.CompilerServices;
using HarmonyLib;
using KuoSupplyBridge.Adapters;
using KuoSupplyBridge.Core;
using Meitou.Simulation;
using Xunit;

namespace OpenArms.Slavery
{
    /// <summary>
    /// Test fake matching <c>Meitou-Modding-Ecosystem/OpenArms</c> <c>OpenArms/Slavery/SlaveSale.cs</c>
    /// signatures (<c>SellTo</c>, private <c>Hand</c>, and <c>SellCaptive</c>).
    /// </summary>
    internal static class SlaveSale
    {
        public static Func<World, int, CharacterCold, int, long>? FakeHandLogic;
        public static Action<World, int, long>? FakePay;
        public static Action<World, CharacterCold, CharacterCold, CharacterId>? InvokeVanillaSellDuringSale;
        public static bool ThrowMidSale;

        public static long SellTo(World world, CharacterId slaver, int seller = -1)
        {
            if (seller < 0) seller = world.Player.Faction;
            var buyer = new CharacterCold { Name = "Slaver Boss", Faction = 99, SquadId = 7 };

            long paid = 0;
            for (int slot = 0; slot < 3; slot++)
            {
                InvokeVanillaSellDuringSale?.Invoke(world, buyer, buyer, slaver);
                if (ThrowMidSale && slot == 1)
                    throw new InvalidOperationException("simulated mid-sale failure");
                paid += Hand(world, slot, buyer, seller);
            }

            if (paid == 0) return 0;

            // Mirrors OpenArms Played.Pay(world, seller, paid) running BEFORE SellTo returns.
            if (FakePay != null)
                FakePay(world, seller, paid);
            else if (world.Players.Of(seller) is { } pf)
                pf.Money += paid;

            return paid;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static long Hand(World world, int slot, CharacterCold buyer, int seller)
        {
            return FakeHandLogic?.Invoke(world, slot, buyer, seller) ?? 0;
        }

        public static long SellCaptive(World world, int slot, CharacterId slaver, int seller)
        {
            var buyer = new CharacterCold { Name = "Slaver Boss", Faction = 99, SquadId = 7 };
            return Hand(world, slot, buyer, seller);
        }
    }
}

namespace KuoSupplyBridge.Tests
{
    public static class BadOpenArmsSale
    {
        // Intentionally wrong parameter signature to verify fail-closed behaviour.
        public static int SellTo(World world, string wrong) => 0;
    }

    [CollectionDefinition("OpenArmsSalePatch", DisableParallelization = true)]
    public sealed class OpenArmsSalePatchCollection;

    [Collection("OpenArmsSalePatch")]
    public sealed class OpenArmsSalePatchTests : IDisposable
    {
        readonly Harmony _harmony = new($"cb.kuosupplybridge.tests.oa.{Guid.NewGuid():N}");

        public OpenArmsSalePatchTests()
        {
            OpenArmsSalePatch.ResetForTests();
            OpenArms.Slavery.SlaveSale.FakeHandLogic = null;
            OpenArms.Slavery.SlaveSale.FakePay = null;
            OpenArms.Slavery.SlaveSale.InvokeVanillaSellDuringSale = null;
            OpenArms.Slavery.SlaveSale.ThrowMidSale = false;
        }

        public void Dispose()
        {
            _harmony.UnpatchAll(_harmony.Id);
            OpenArmsSalePatch.ResetForTests();
            OpenArms.Slavery.SlaveSale.FakeHandLogic = null;
            OpenArms.Slavery.SlaveSale.FakePay = null;
            OpenArms.Slavery.SlaveSale.InvokeVanillaSellDuringSale = null;
            OpenArms.Slavery.SlaveSale.ThrowMidSale = false;
        }

        sealed class FakeKuo : IKuoSource
        {
            public bool IsBound => true;
            public bool IsActive => true;
            public string StatusText => "fake";
            public bool TryBind() => true;
            public IReadOnlyList<AssaultSnapshot> GetAssaults() => [];
            public IReadOnlyList<LedgerEntry> GetLedger() => [];
            public int GetRaidsWon() => 0;
            public int GetAmbushes() => 0;
            public IReadOnlyList<TownPressureSnapshot> GetTownPressures() => [];
            public bool IsTownPlundered(string townRecordId) => false;
            public IReadOnlyList<string> GetWarringNations() => [];
            public IReadOnlySet<string> GetFactionsForNation(string nationKey) => new HashSet<string>();
            public double ApplyNationAttrition(string nationKey, double menLost) => 0;
        }

        sealed class FakeSupply : ISupplySink
        {
            public bool IsBound { get; set; } = true;
            public bool IsActive { get; set; } = true;
            public bool HasDeepWorldHooks => true;
            public bool HasLabourPricing => true;
            public long Generation => 1;
            public string StatusText => "fake";
            public Dictionary<string, double> LabourMults { get; } = new(StringComparer.OrdinalIgnoreCase);
            public List<(string Node, string Good, double Amount)> StockAdded { get; } = [];
            public List<(string Node, double Delta)> TradeMoney { get; } = [];
            public List<string> Events { get; } = [];

            public bool TryBind() => IsBound;
            public IReadOnlyList<SupplyNodeSnapshot> GetNodes() => [];
            public string? FindNodeByName(string townName) => null;
            public string? FindRaiderHome(string? factionName, string nearNodeId) => null;
            public double AddTreasury(string nodeId, double delta) => delta;
            public bool TryConsume(string nodeId, string good, double amount, string reason) => true;
            public bool SetBesieged(string nodeId, bool on) => true;
            public double ApplyRaidShock(string targetNodeId, string? raiderHomeNodeId, double lossFraction, string? raiderFaction) => 0;
            public void BumpRoadRisk(string nodeId, int targetMin = 2, int cap = 5) { }
            public int DecayRoadRisk(int steps = 1) => 0;
            public bool RecordEvent(string kind, string nodeId, string otherNodeId, string faction, string good, double amount)
            {
                Events.Add($"{kind}:{nodeId}:{good}:{amount:0.##}");
                return true;
            }
            public double GetLabourPriceMultiplier(string nodeId) =>
                LabourMults.TryGetValue(nodeId, out var m) ? m : 1.0;
            public double AddStock(string nodeId, string good, double amount)
            {
                StockAdded.Add((nodeId, good, amount));
                return amount;
            }
            public void RecordPlayerTradeMoney(string nodeId, double deltaCats) => TradeMoney.Add((nodeId, deltaCats));
        }

        static Meitou.Simulation.Player.PlayerFaction AddTestFaction(World world, int index, long money, bool dissolved = false)
        {
            var add = typeof(Meitou.Simulation.Player.PlayerRoster).GetMethod(
                "AddFaction",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance,
                null,
                [typeof(int)],
                null)!;
            var pf = (Meitou.Simulation.Player.PlayerFaction)add.Invoke(world.Players, [index])!;
            pf.Money = money;
            if (dissolved)
            {
                typeof(Meitou.Simulation.Player.PlayerFaction)
                    .GetMethod("set_Dissolved", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)!
                    .Invoke(pf, [true]);
            }
            return pf;
        }

        static World CreateClansWorld(out Meitou.Simulation.Player.PlayerFaction seat0Ghost, out Meitou.Simulation.Player.PlayerFaction clan1, out Meitou.Simulation.Player.PlayerFaction clan2, bool seat0Dissolved = false)
        {
            var world = new World(new WorldSettings(), walkability: new OpenGroundWalkability((_, _) => 0f));
            // World initializes Factions[0] as world.Player; configure it as the dedicated-server Seat 0 ghost.
            world.Player.Faction = 0;
            seat0Ghost = world.Players.Factions[0];
            seat0Ghost.Money = 0;
            if (seat0Dissolved)
            {
                typeof(Meitou.Simulation.Player.PlayerFaction)
                    .GetMethod("set_Dissolved", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)!
                    .Invoke(seat0Ghost, [true]);
            }

            clan1 = AddTestFaction(world, 1, 100);
            clan2 = AddTestFaction(world, 2, 50);
            return world;
        }

        [Fact]
        public void OpenArmsSalePatch_ScansAssembly_CapturesCaravanAndBulkSales_AndIgnoresSellCaptive()
        {
            var captured = new List<OpenArmsSlaveSale>();
            var logs = new List<string>();

            Assert.True(OpenArmsSalePatch.TryInstall(_harmony, captured.Add, logs.Add));
            Assert.True(OpenArmsSalePatch.IsInstalled);
            Assert.Contains(logs, l => l.Contains("open-arms sale patch active"));

            var world = CreateClansWorld(out var seat0, out var clan1, out var clan2);
            // Slot 0 = 400c, Slot 1 = 0c (skipped), Slot 2 = 600c
            OpenArms.Slavery.SlaveSale.FakeHandLogic = (_, slot, _, _) => slot switch
            {
                0 => 400,
                2 => 600,
                _ => 0,
            };

            long totalPaid = OpenArms.Slavery.SlaveSale.SellTo(world, new CharacterId(1, 1), seller: 1);
            Assert.Equal(1000, totalPaid);
            Assert.Equal(1100, clan1.Money);
            Assert.Equal(50, clan2.Money);
            Assert.Equal(0, seat0.Money);

            Assert.Equal(2, captured.Count);
            Assert.Equal(0, captured[0].Slot);
            Assert.Equal(400, captured[0].BasePrice);
            Assert.Equal(1, captured[0].SellerFaction);
            Assert.Equal(2, captured[1].Slot);
            Assert.Equal(600, captured[1].BasePrice);
            Assert.Equal(1, captured[1].SellerFaction);

            // SellCaptive calls Hand directly outside SellTo -> must NOT trigger bridge callback!
            captured.Clear();
            long captivePrice = OpenArms.Slavery.SlaveSale.SellCaptive(world, 0, new CharacterId(1, 1), seller: 1);
            Assert.Equal(400, captivePrice);
            Assert.Empty(captured);
        }

        [Fact]
        public void OpenArmsSale_StarvedBalancedFlooded_ClansMode_NeverTouchesGhostSeat0_AndClampsNegativeDelta()
        {
            var world = CreateClansWorld(out var seat0, out var clan1, out var clan2);
            var settings = new BridgeSettings { Enabled = true, BridgeSlaveLabour = true, LabourPerSlaveSold = 1.0, SlavePriceMinMult = 0.5, SlavePriceMaxMult = 2.0 };
            var supply = new FakeSupply();
            var player = new MeitouPlayerContext();
            var engine = new BridgeEngine(new FakeKuo(), supply, player: player);
            var logs = new List<string>();

            Assert.True(OpenArmsSalePatch.TryInstall(_harmony, sale =>
            {
                string node = sale.Slot switch
                {
                    0 => "town:starved",
                    1 => "town:balanced",
                    _ => "town:flooded",
                };
                KuoSupplyBridgeSystem.ApplyOpenArmsSlaveSale(settings, engine, supply, player, (_, _) => node, logs.Add, sale);
            }, logs.Add));

            supply.LabourMults["town:starved"] = 2.00;
            supply.LabourMults["town:balanced"] = 1.00;
            supply.LabourMults["town:flooded"] = 0.60;

            // 1. Clan 1 sells one slave at starved market (2.00x on 400c -> +400c bonus on top of 400c base).
            //    clan1 starts at 100 -> +400 base (Played.Pay) = 500 -> +400 bonus = 900.
            OpenArms.Slavery.SlaveSale.FakeHandLogic = (_, slot, _, _) => slot == 0 ? 400 : 0;
            OpenArms.Slavery.SlaveSale.SellTo(world, new CharacterId(1, 1), seller: 1);
            Assert.Equal(900, clan1.Money);
            Assert.Equal(0, seat0.Money);

            // 2. Clan 2 sells one slave at balanced market (1.00x on 400c -> +0c delta).
            //    clan2 starts at 50 -> +400 base = 450 -> +0 delta = 450.
            OpenArms.Slavery.SlaveSale.FakeHandLogic = (_, slot, _, _) => slot == 1 ? 400 : 0;
            OpenArms.Slavery.SlaveSale.SellTo(world, new CharacterId(1, 1), seller: 2);
            Assert.Equal(450, clan2.Money);
            Assert.Equal(0, seat0.Money);

            // 3. Clan 2 sells one slave at flooded market (0.60x on 400c -> -160c delta).
            //    Wait: Played.Pay ran first (+400 -> 850), then -160 scarcity adj -> 690.
            OpenArms.Slavery.SlaveSale.FakeHandLogic = (_, slot, _, _) => slot == 2 ? 400 : 0;
            OpenArms.Slavery.SlaveSale.SellTo(world, new CharacterId(1, 1), seller: 2);
            Assert.Equal(690, clan2.Money);
            Assert.Equal(0, seat0.Money);

            // 4. Verify Good.Labour stock injected at all three nodes.
            Assert.Contains(supply.StockAdded, s => s.Node == "town:starved" && s.Good == "labour" && Math.Abs(s.Amount - 1.0) < 0.001);
            Assert.Contains(supply.StockAdded, s => s.Node == "town:balanced" && s.Good == "labour" && Math.Abs(s.Amount - 1.0) < 0.001);
            Assert.Contains(supply.StockAdded, s => s.Node == "town:flooded" && s.Good == "labour" && Math.Abs(s.Amount - 1.0) < 0.001);
            Assert.Equal(3, engine.Stats.SlavesSoldToLabour);
            Assert.Equal(3, logs.Count(l => l.Contains("open-arms slave sale at")));

            // 5. Negative delta clamp: even if base payment were skipped/spent, balance never drops below 0!
            clan2.Money = 40;
            OpenArms.Slavery.SlaveSale.FakePay = (_, _, _) => { /* simulate zero purse remaining */ };
            OpenArms.Slavery.SlaveSale.FakeHandLogic = (_, slot, _, _) => slot == 2 ? 400 : 0;
            OpenArms.Slavery.SlaveSale.SellTo(world, new CharacterId(1, 1), seller: 2);
            Assert.Equal(0, clan2.Money);
            Assert.Equal(0, seat0.Money);

            // 6. Dissolved / absent Seat 0 explicit adjustment MUST return 0 and never spill into Clan 1 or Clan 2.
            var ghostWorld = CreateClansWorld(out _, out var gClan1, out var gClan2, seat0Dissolved: true);
            player.SetWorld(ghostWorld);
            long ghostAdj = player.AdjustCatsForFaction(0, 500);
            Assert.Equal(0, ghostAdj);
            Assert.Equal(100, gClan1.Money);
            Assert.Equal(50, gClan2.Money);
        }

        [Fact]
        public void OpenArmsSalePatch_AntiDoubleCountGuard_AndExceptionCleanup_WorkCleanly()
        {
            var world = CreateClansWorld(out _, out _, out _);
            var openArmsSales = new List<OpenArmsSlaveSale>();
            int vanillaSellCalls = 0;

            Assert.True(SlaveTradePatches.TryInstall(
                _harmony,
                (_, _, _, _) => vanillaSellCalls++,
                (_, _) => { },
                _ => { }));

            Assert.True(OpenArmsSalePatch.TryInstall(_harmony, openArmsSales.Add, _ => { }));

            OpenArms.Slavery.SlaveSale.FakeHandLogic = (_, slot, _, _) => slot == 0 ? 400 : 0;
            // Simulate CharacterTrading.Sell somehow firing inside SellTo -> MUST be suppressed!
            OpenArms.Slavery.SlaveSale.InvokeVanillaSellDuringSale = (w, c, slaver, cust) =>
                SlaveTradePatches.SellPostfix(w, c, slaver, cust);

            OpenArms.Slavery.SlaveSale.SellTo(world, new CharacterId(1, 1), seller: 1);
            Assert.Single(openArmsSales);
            Assert.Equal(0, vanillaSellCalls);
            Assert.False(OpenArmsSalePatch.IsInSellTo);

            // Outside SellTo, vanilla SellPostfix must fire normally.
            SlaveTradePatches.SellPostfix(world, new CharacterCold(), new CharacterCold(), new CharacterId(1, 1));
            Assert.Equal(1, vanillaSellCalls);

            // Exception mid-SellTo must unwind ThreadStatic depth/frame safely and discard partial sales.
            openArmsSales.Clear();
            OpenArms.Slavery.SlaveSale.ThrowMidSale = true;
            Assert.Throws<InvalidOperationException>(() =>
                OpenArms.Slavery.SlaveSale.SellTo(world, new CharacterId(1, 1), seller: 1));
            Assert.False(OpenArmsSalePatch.IsInSellTo);
            Assert.Empty(openArmsSales);

            // Subsequent sale after exception works normally.
            OpenArms.Slavery.SlaveSale.ThrowMidSale = false;
            OpenArms.Slavery.SlaveSale.InvokeVanillaSellDuringSale = null;
            OpenArms.Slavery.SlaveSale.SellTo(world, new CharacterId(1, 1), seller: 1);
            Assert.Single(openArmsSales);
        }

        [Fact]
        public void OpenArmsSalePatch_FailsClosed_WhenTypeSignatureDiffers()
        {
            var logs = new List<string>();
            bool ok = OpenArmsSalePatch.TryInstallOnType(_harmony, typeof(BadOpenArmsSale), _ => { }, logs.Add);
            Assert.False(ok);
            Assert.False(OpenArmsSalePatch.IsInstalled);
            Assert.Contains(logs, l => l.Contains("signature mismatch"));
        }

        [Fact]
        public void OpenArmsSalePatch_FailsClosed_WhenTypeIsAbsent()
        {
            var logs = new List<string>();
            Assert.False(OpenArmsSalePatch.TryInstall(_harmony, _ => { }, logs.Add, "NoSuchNamespace.NoSuchSlaveSale"));
            Assert.False(OpenArmsSalePatch.IsInstalled);
            Assert.Contains(logs, l => l.Contains("not found"));
        }
    }
}
