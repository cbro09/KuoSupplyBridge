using System.Numerics;
using KuoSupplyBridge.Adapters;
using KuoSupplyBridge.Core;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Dialogue;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Population;
using Meitou.Simulation.Trading;

namespace KuoSupplyBridge;

/// <summary>
/// Per-world tick system driving <see cref="BridgeEngine"/> once per game hour, observing real player
/// trades and combat for zero-free-money contract payouts, handling explicit Mark-for-Sale cage commands,
/// brokering Fiefdom marked-slave caravan exports, and publishing UI state snapshots.
/// </summary>
public sealed class KuoSupplyBridgeSystem :
    ITickSystem,
    IWorldReady,
    IPausedCommandHandler,
    IModSaveData,
    ISnapshotSource,
    ITradeObserver,
    ICombatHitObserver,
    ICharacterDeathObserver
{
    public const string SystemName = "kuo-supply-bridge";
    const double FiefdomExportCooldownHours = 6.0;

    readonly PopulationData? _population;
    readonly BridgeSettings _settings;
    readonly Action<string> _log;
    readonly SupplyLinesReflectionSink _supply;
    readonly KuoReflectionSource _kuo;
    readonly WastelandReflectionSink _wasteland;
    readonly MeitouPlayerContext _player;
    readonly ServiceRecordReflectionSource _serviceRecord;
    readonly OpenArmsReflectionSource _openArms;
    readonly FiefdomReflectionAdapter _fiefdom;
    readonly BridgeEngine _engine;
    readonly Func<bool>? _ensureArmyPatch;
    readonly Func<bool>? _ensureSlavePatches;
    readonly Func<bool>? _ensureFiefdomBuyPatch;

    readonly Dictionary<string, double> _lastFiefdomSlaveExportHour = new(StringComparer.OrdinalIgnoreCase);
    IReadOnlyList<SlaverRateEntry> _cachedSlaverRates = [];
    double _lastHour = double.NaN;
    int _lastSummaryDay = -1;
    bool _loggedBindSummary;
    bool _loggedUnboundOnce;
    bool _triedLateArmyPatch;

    public BridgeEngine Engine => _engine;
    public KuoReflectionSource Kuo => _kuo;
    public SupplyLinesReflectionSink Supply => _supply;
    public WastelandReflectionSink Wasteland => _wasteland;
    public ServiceRecordReflectionSource ServiceRecord => _serviceRecord;
    public OpenArmsReflectionSource OpenArms => _openArms;
    public FiefdomReflectionAdapter Fiefdom => _fiefdom;

    public KuoSupplyBridgeSystem(
        PopulationData? population,
        BridgeSettings settings,
        Action<string> log,
        Func<bool>? ensureArmyPatch = null,
        Func<bool>? ensureSlavePatches = null,
        Func<bool>? ensureFiefdomBuyPatch = null)
    {
        _population = population;
        _settings = settings;
        _log = log;
        _ensureArmyPatch = ensureArmyPatch;
        _ensureSlavePatches = ensureSlavePatches;
        _ensureFiefdomBuyPatch = ensureFiefdomBuyPatch;
        _supply = new SupplyLinesReflectionSink(log);
        _kuo = new KuoReflectionSource(population, _supply.FindNodeByName, log);
        _wasteland = new WastelandReflectionSink(log);
        _player = new MeitouPlayerContext(population);
        _serviceRecord = new ServiceRecordReflectionSource(log);
        _openArms = new OpenArmsReflectionSource(log);
        _fiefdom = new FiefdomReflectionAdapter(log, OnFiefdomCaravanSale);
        _engine = new BridgeEngine(_kuo, _supply, log, _wasteland, _player, _serviceRecord, _openArms);
    }

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        if (commands.Count == 0) return;

        for (int i = 0; i < commands.Count; i++)
        {
            if (commands[i] is not ToggleMarkForSaleCommand cmd) continue;
            HandleToggleMarkForSale(world, cmd);
        }
    }

    internal static bool CanMarkForSale(
        bool isPlayer,
        int captiveFaction,
        int ownerFaction,
        byte slaveState,
        int slaveOwner,
        bool isDead,
        bool isAnimal,
        bool isOutOrOnLoan,
        out string? rejectReason)
    {
        if (isPlayer)
        {
            rejectReason = "player character cannot be marked for sale";
            return false;
        }
        if (captiveFaction == ownerFaction)
        {
            rejectReason = $"belongs to faction {ownerFaction}";
            return false;
        }
        if (isDead)
        {
            rejectReason = "is dead";
            return false;
        }
        if (isAnimal)
        {
            rejectReason = "is an animal";
            return false;
        }
        if (slaveState != 0 && slaveOwner == ownerFaction)
        {
            rejectReason = $"is an enslaved worker of faction {ownerFaction}";
            return false;
        }
        if (isOutOrOnLoan)
        {
            rejectReason = "is currently out working or on loan via Open Arms";
            return false;
        }
        rejectReason = null;
        return true;
    }

    internal void HandleToggleMarkForSale(World world, ToggleMarkForSaleCommand cmd)
    {
        if (cmd.CaptiveLastingId == 0 || string.IsNullOrWhiteSpace(cmd.CageSiteId)) return;

        var seat = world.Players.SeatOf(cmd);
        int ownerFaction = seat?.Faction is { Exists: true, Dissolved: false } sf
            ? sf.Index
            : world.Player.Faction;
        if (ownerFaction < 0) return;

        // Verify the cage exists and belongs to the commanding player's clan.
        var cage = world.Fixtures.Find(cmd.CageSiteId);
        if (cage == null || cage.Owner != ownerFaction) return;

        // Verify the captive is alive, non-player, eligible, and actually occupying this cage.
        var cid = world.LastingIds.Find(new LastingId(cmd.CaptiveLastingId));
        if (cid.IsNone || !world.Characters.TryResolveNext(cid, out int slot)) return;
        var cold = world.Characters.Cold(slot);
        if (cold == null) return;

        bool isDead = cold.Medical is { Dead: true } ||
                      (uint)slot >= (uint)world.Characters.Previous.Length ||
                      !world.Characters.Previous[slot].Alive;
        bool isOutOrOnLoan = _openArms.IsSlaveOutOrOnLoan(cmd.CaptiveLastingId);

        if (!CanMarkForSale(
                cold.IsPlayer,
                cold.Faction,
                ownerFaction,
                cold.SlaveState,
                cold.SlaveOwner,
                isDead,
                SquadRegistry.IsAnimal(cold),
                isOutOrOnLoan,
                out string? rejectReason))
        {
            _log($"mark-for-sale ignored: {cold.Name} ({cmd.CaptiveLastingId}) {rejectReason}");
            return;
        }
        if (cage.Occupant != cid) return;

        bool nowMarked = _engine.TryToggleMarkForSale(cmd.CaptiveLastingId);
        _log($"mark-for-sale: {cold.Name} ({cmd.CaptiveLastingId}) => {(nowMarked ? "QUEUED" : "CLEARED")} by faction {ownerFaction}");
    }

    public void Traded(World world, in TradeSale sale)
    {
        _player.SetWorld(world);
        if (!_settings.Enabled || sale.Buyback || sale.Kind != TradeSaleKind.WindowSell || sale.Units <= 0)
            return;
        if (!_player.IsHumanFaction(sale.Seller.Faction))
            return;

        string? good = _supply.ClassifyItemGood(sale.Record);
        if (!SupplyLinesReflectionSink.IsFoodGood(good)) return;

        string? nodeId = ResolveTradeNodeId(world, sale.Site, sale.Seller.Character);
        if (!string.IsNullOrEmpty(nodeId))
            _engine.RecordFoodDelivery(nodeId, sale.Seller.Faction, sale.Units);
    }

    public void HitResolved(World world, in CombatHit hit)
    {
        _player.SetWorld(world);
        if (!_settings.Enabled || hit.Attacker.IsNone) return;
        if (!world.Characters.TryResolveNext(hit.Attacker, out int slot)) return;
        var cold = world.Characters.Cold(slot);
        if (cold == null || !_player.IsHumanFaction(cold.Faction)) return;

        double radius = Math.Clamp(_settings.ContractProximityRadius, 100, 1500);
        _engine.RecordCombatParticipation(cold.Faction, hit.VictimPosition.X, hit.VictimPosition.Z, radius);
    }

    public void Died(World world, in CharacterDeath death)
    {
        _player.SetWorld(world);
        if (!_settings.Enabled || !_player.IsHumanFaction(death.KillerFaction)) return;
        if (death.Victim.IsNone || !world.Characters.TryResolveNext(death.Victim, out int slot)) return;
        var hot = world.Characters.Previous;
        if ((uint)slot >= (uint)hot.Length) return;

        var pos = hot[slot].Position;
        double radius = Math.Clamp(_settings.ContractProximityRadius, 100, 1500);
        _engine.RecordCombatParticipation(death.KillerFaction, pos.X, pos.Z, radius);
    }

    internal void OnNpcSlaveSold(World world, CharacterCold captive, CharacterCold slaver, CharacterId customer)
    {
        _player.SetWorld(world);
        var cfg = BridgeConfigSnapshot.From(_settings);
        if (!cfg.Enabled || !cfg.BridgeSlaveLabour || !_supply.IsBound || !_supply.IsActive) return;

        string? nodeId = ResolveCharacterNodeId(world, slaver, customer);
        if (string.IsNullOrEmpty(nodeId)) return;

        int sellerFaction = world.Player.Faction;
        if (!customer.IsNone && world.Characters.TryResolveNext(customer, out int cSlot))
        {
            var custCold = world.Characters.Cold(cSlot);
            if (custCold != null && _player.IsHumanFaction(custCold.Faction))
                sellerFaction = custCold.Faction;
        }

        long basePrice = SlaveTradePatches.GetBaseSalePrice(captive, fallback: 400);

        var (mult, delta, labour) = _engine.HandleNpcSlaveSale(cfg, nodeId, sellerFaction, basePrice);
        _log($"slave sale at {nodeId}: {captive.Name} base={basePrice}c, labourMult={mult:0.00}x, adj={delta:+#;-#;0}c, +{labour:0.##} labour");
    }

    internal void OnOpenArmsSlaveSold(OpenArmsSlaveSale sale) =>
        ApplyOpenArmsSlaveSale(
            _settings,
            _engine,
            _supply,
            _player,
            (w, buyer) => ResolveCharacterNodeId(w, buyer),
            _log,
            sale);

    internal static void ApplyOpenArmsSlaveSale(
        BridgeSettings settings,
        BridgeEngine engine,
        ISupplySink supply,
        MeitouPlayerContext player,
        Func<World, CharacterCold?, string?> resolveNodeId,
        Action<string> log,
        OpenArmsSlaveSale sale)
    {
        if (sale.World == null || sale.BasePrice <= 0) return;

        player.SetWorld(sale.World);
        var cfg = BridgeConfigSnapshot.From(settings);
        if (!cfg.Enabled || !cfg.BridgeSlaveLabour || !supply.IsBound || !supply.IsActive) return;

        string? nodeId = resolveNodeId(sale.World, sale.Buyer);
        if (string.IsNullOrEmpty(nodeId)) return;

        int sellerFaction = sale.SellerFaction >= 0 ? sale.SellerFaction : sale.World.Player.Faction;
        if (sellerFaction < 0) return;

        var (mult, delta, labour) = engine.HandleNpcSlaveSale(cfg, nodeId, sellerFaction, sale.BasePrice);
        string slaveLabel = string.IsNullOrEmpty(sale.SlaveName) ? $"slot#{sale.Slot}" : sale.SlaveName;
        log($"open-arms slave sale at {nodeId}: {slaveLabel} (faction={sellerFaction}) base={sale.BasePrice}c, labourMult={mult:0.00}x, adj={delta:+#;-#;0}c, +{labour:0.##} labour");
    }

    internal void OnNpcSlaveBought(World world, CharacterCold slaver)
    {
        _player.SetWorld(world);
        var cfg = BridgeConfigSnapshot.From(_settings);
        if (!cfg.Enabled || !cfg.BridgeSlaveLabour || !_supply.IsBound || !_supply.IsActive) return;

        string? nodeId = ResolveCharacterNodeId(world, slaver);
        if (string.IsNullOrEmpty(nodeId)) return;

        double removed = _engine.HandleNpcSlavePurchase(cfg, nodeId);
        if (removed > 0)
            _log($"slave purchase at {nodeId}: -{removed:0.##} labour (anti-exploit)");
    }

    long OnFiefdomCaravanSale(World world, string originTownKey, string destId, string itemRecord, int units, long price)
    {
        _player.SetWorld(world);
        var cfg = BridgeConfigSnapshot.From(_settings);
        if (!cfg.Enabled || !_supply.IsBound || !_supply.IsActive) return price;

        string? destNodeId = ResolveSiteNodeId(destId);
        if (string.IsNullOrEmpty(destNodeId)) return price;

        int townNum = _fiefdom.ResolveTownNumber(world, originTownKey);
        var playerTown = townNum >= 0 ? world.Buildings.FindTown(townNum) : null;
        int ownerFaction = playerTown?.Owner ?? world.Player.Faction;
        if (ownerFaction < 0) return price;

        string? goodKey = _supply.ClassifyItemGood(itemRecord);
        long adjustedPrice = price;

        // 1. Two-way Starsector goods economy: Supply Lines' native FiefdomLink already handles
        //    outgoing caravan sales when registered (avoid double-counting); fallback activates only if absent.
        if (units > 0 && !string.IsNullOrEmpty(goodKey))
            adjustedPrice = _engine.HandleFiefdomCaravanSale(
                cfg, destNodeId, goodKey, units, price,
                nativeSupplyLinesHandlesSales: _fiefdom.HasSupplyLinesSaleHandler());

        // 2. Legitimate food caravan credit for SiegeRelief / SupplyCrisis (zero free money!).
        if (units > 0 && SupplyLinesReflectionSink.IsFoodGood(goodKey))
            _engine.RecordFoodDelivery(destNodeId, ownerFaction, units);

        // 3. Explicit Mark-for-Sale slave exports ONLY at Slaver NPC towns (with 6h per-route cooldown).
        if (!cfg.BridgeSlaveLabour || _engine.MarkedForSale.Count == 0 || !_supply.IsSlaverTown(destNodeId))
            return adjustedPrice;

        string routeKey = $"{originTownKey}|{destNodeId}";
        if (_lastFiefdomSlaveExportHour.TryGetValue(routeKey, out double lastExport) &&
            world.GameHours < lastExport + FiefdomExportCooldownHours)
            return adjustedPrice;

        var candidates = CollectExportCandidates(world, originTownKey, playerTown, townNum, ownerFaction);
        if (candidates.Count == 0) return adjustedPrice;

        int exported = 0;
        int maxTrip = Math.Clamp(cfg.MaxSlavesPerCaravanTrip, 1, 16);

        for (int i = 0; i < candidates.Count && exported < maxTrip; i++)
        {
            var p = candidates[i];
            if (p.LastingId == 0 || string.IsNullOrEmpty(p.CageSite)) continue;
            if (!_engine.MarkedForSale.Contains(p.LastingId)) continue;
            if (_openArms.IsSlaveOutOrOnLoan(p.LastingId)) continue;
            if (world.Fixtures.Find(p.CageSite) is { } cage && cage.Owner != ownerFaction) continue;
            if (!world.Characters.TryResolveNext(p.Id, out int slot)) continue;
            var cold = world.Characters.Cold(slot);
            if (cold == null || cold.IsPlayer || cold.Faction == ownerFaction) continue;
            if (cold.Medical is { Dead: true } || SquadRegistry.IsAnimal(cold)) continue;
            if (cold.SlaveState != 0 && cold.SlaveOwner == ownerFaction) continue;
            if ((uint)slot >= (uint)world.Characters.Previous.Length || !world.Characters.Previous[slot].Alive) continue;

            long basePrice = Math.Max(100L, SlaveTradePatches.GetBaseSalePrice(cold, fallback: 400));

            // Release cleanly from cage & slave state before despawning from the world.
            try
            {
                world.Fixtures.ReleaseHeld(world, p.Id);
                FixtureRegistry.ClearSlave(world, cold);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _log($"fiefdom slave release warning for {p.Name}: {ex.GetType().Name}: {ex.Message}");
            }

            if (!world.Characters.Remove(p.Id)) continue;

            // Clean up Open Arms rebellion plots, CaptiveLedger entry, and Overseer pen state.
            _openArms.ReleaseExportedCaptive(p.LastingId);

            var (mult, payout, labour) = _engine.RecordFiefdomSlaveExport(
                cfg, destNodeId, ownerFaction, p.LastingId, p.Name, basePrice);
            _log($"fiefdom slave export: {p.Name} ({originTownKey} -> {destNodeId}) {mult:0.00}x, {payout}c, +{labour:0.##} labour");
            exported++;
        }

        if (exported > 0)
            _lastFiefdomSlaveExportHour[routeKey] = world.GameHours;

        return adjustedPrice;
    }

    internal void OnFiefdomCaravanBought(World world, string destId, string itemRecord, int units)
    {
        _player.SetWorld(world);
        var cfg = BridgeConfigSnapshot.From(_settings);
        if (!cfg.Enabled || !cfg.BridgeFiefdomCaravanGoods || units <= 0 || !_supply.IsBound || !_supply.IsActive)
            return;

        string? destNodeId = ResolveSiteNodeId(destId);
        if (string.IsNullOrEmpty(destNodeId)) return;

        string? goodKey = _supply.ClassifyItemGood(itemRecord);
        if (string.IsNullOrEmpty(goodKey)) return;

        _engine.HandleFiefdomCaravanBuy(cfg, destNodeId, goodKey, units);
    }

    internal readonly record struct ExportCandidate(CharacterId Id, ulong LastingId, string Name, string CageSite);

    internal static List<ExportCandidate> MergeAndFilterExportCandidates(
        IEnumerable<ExportCandidate> fiefdomPrisoners,
        IEnumerable<ExportCandidate> cageScanCandidates,
        IReadOnlySet<ulong> markedForSale,
        Func<ulong, bool> isOutOrOnLoan)
    {
        var result = new List<ExportCandidate>();
        var seen = new HashSet<ulong>();

        void AddIfEligible(ExportCandidate c)
        {
            if (c.LastingId == 0 || string.IsNullOrEmpty(c.CageSite)) return;
            if (!markedForSale.Contains(c.LastingId)) return;
            if (isOutOrOnLoan(c.LastingId)) return;
            if (!seen.Add(c.LastingId)) return;
            result.Add(c);
        }

        foreach (var c in fiefdomPrisoners) AddIfEligible(c);
        foreach (var c in cageScanCandidates) AddIfEligible(c);
        return result;
    }

    List<ExportCandidate> CollectExportCandidates(
        World world,
        string originTownKey,
        PlayerTown? playerTown,
        int townNum,
        int ownerFaction)
    {
        var fromFiefdom = _fiefdom.GetPrisoners(world, originTownKey)
            .Select(p => new ExportCandidate(p.Id, p.LastingId, p.Name, p.CageSite));

        var fromCages = new List<ExportCandidate>();
        if (playerTown != null && townNum >= 0)
        {
            var cages = world.Fixtures.Cages;
            for (int i = 0; i < cages.Count; i++)
            {
                var cage = cages[i];
                if (string.IsNullOrEmpty(cage.Id) || cage.Owner != ownerFaction || cage.Occupant.IsNone) continue;
                if (!IsCageInPlayerTown(world, cage, playerTown, townNum, ownerFaction)) continue;
                if (!world.Characters.TryResolveNext(cage.Occupant, out int slot)) continue;
                var cold = world.Characters.Cold(slot);
                if (cold == null || cold.IsPlayer || cold.Faction == ownerFaction) continue;
                if (cold.Medical is { Dead: true } || SquadRegistry.IsAnimal(cold)) continue;
                if (cold.SlaveState != 0 && cold.SlaveOwner == ownerFaction) continue;
                if ((uint)slot >= (uint)world.Characters.Previous.Length || !world.Characters.Previous[slot].Alive) continue;

                ulong lid = cold.LastingId.IsNone ? 0UL : cold.LastingId.Value;
                if (lid == 0) continue;
                fromCages.Add(new ExportCandidate(cage.Occupant, lid, cold.Name, cage.Id));
            }
        }

        return MergeAndFilterExportCandidates(
            fromFiefdom,
            fromCages,
            _engine.MarkedForSale,
            _openArms.IsSlaveOutOrOnLoan);
    }

    static bool IsCageInPlayerTown(World world, Fixture cage, PlayerTown playerTown, int townNum, int ownerFaction)
    {
        if (cage.Wild > 0) return cage.Wild == townNum;

        BuildSite? site = !string.IsNullOrEmpty(cage.Id) ? world.Buildings.Find(cage.Id) : null;
        if (site == null && !string.IsNullOrEmpty(cage.Building))
            site = world.Buildings.Find(cage.Building);
        if (site != null)
        {
            if (!site.Complete || site.Destroyed || site.Owner != ownerFaction) return false;
            int siteTown = site.Town;
            if (siteTown <= 0 && !string.IsNullOrEmpty(site.Parent) && world.Buildings.Find(site.Parent) is { Town: > 0 } outer)
                siteTown = outer.Town;
            if (siteTown > 0) return siteTown == townNum;
        }

        float radius = playerTown.Radius;
        if (!float.IsFinite(radius) || radius <= 0f) return false;
        float dx = cage.Position.X - playerTown.Position.X;
        float dz = cage.Position.Z - playerTown.Position.Z;
        return dx * dx + dz * dz <= radius * radius;
    }

    string? ResolveTradeNodeId(World world, string? siteIdOrName, CharacterId sellerCharacter)
    {
        if (ResolveSiteNodeId(siteIdOrName) is { Length: > 0 } nodeId)
            return nodeId;
        return sellerCharacter.IsNone
            ? null
            : ResolveCharacterNodeId(world, slaver: null, fallbackCharacter: sellerCharacter);
    }

    string? ResolveSiteNodeId(string? siteIdOrName) =>
        ResolveSiteNodeId(siteIdOrName, _supply.FindNodeByName, _supply.GetNodes(), _population?.Sites);

    internal static string? ResolveSiteNodeId(
        string? siteIdOrName,
        Func<string, string?> findNodeByName,
        IReadOnlyList<SupplyNodeSnapshot> nodes,
        IReadOnlyList<TownSite>? sites = null)
    {
        if (string.IsNullOrWhiteSpace(siteIdOrName)) return null;

        // (a) Display name lookup via EconomyApi.FindNodeByName.
        if (findNodeByName(siteIdOrName) is { Length: > 0 } byName) return byName;

        // (b) Direct match or "town:<id>" match against SupplyWorld nodes (Fiefdom passes bare site.InstanceId).
        string prefixed = siteIdOrName.StartsWith("town:", StringComparison.OrdinalIgnoreCase)
            ? siteIdOrName
            : $"town:{siteIdOrName}";
        for (int i = 0; i < nodes.Count; i++)
        {
            string id = nodes[i].NodeId;
            if (string.Equals(id, siteIdOrName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, prefixed, StringComparison.OrdinalIgnoreCase))
                return id;
        }

        // (c) Fallback through PopulationData.Sites matching InstanceId or Town.Id.
        if (sites is { Count: > 0 })
        {
            for (int i = 0; i < sites.Count; i++)
            {
                var s = sites[i];
                bool match =
                    (!string.IsNullOrEmpty(s.InstanceId) && string.Equals(s.InstanceId, siteIdOrName, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(s.Town?.Id) && string.Equals(s.Town.Id, siteIdOrName, StringComparison.OrdinalIgnoreCase));
                if (!match) continue;

                if (!string.IsNullOrEmpty(s.InstanceId))
                {
                    string instPrefixed = $"town:{s.InstanceId}";
                    for (int j = 0; j < nodes.Count; j++)
                    {
                        if (string.Equals(nodes[j].NodeId, instPrefixed, StringComparison.OrdinalIgnoreCase))
                            return nodes[j].NodeId;
                    }
                }

                string? townName = s.Town?.Name;
                if (!string.IsNullOrWhiteSpace(townName) && findNodeByName(townName) is { Length: > 0 } siteNodeId)
                    return siteNodeId;
            }
        }

        return null;
    }

    string? ResolveCharacterNodeId(World world, CharacterCold? slaver, CharacterId fallbackCharacter = default)
    {
        var sites = _population?.Sites;

        // (a) Resolve directly via the character's squad town -> matching TownSite index -> Town.Name.
        if (slaver != null && slaver.SquadId >= 0)
        {
            var squad = world.Squads.Find(slaver.SquadId);
            if (squad != null && ResolveNodeIdForTownIndex(squad.Town, sites, _supply.FindNodeByName) is { Length: > 0 } bySquadTown)
                return bySquadTown;
        }

        var pos = Vector3.Zero;
        bool foundPos = false;
        var chars = world.Characters;
        var hot = chars.Previous;

        // (b) Resolve via LastingId only when non-zero (unnamed NPC slavers often have LastingId == 0).
        if (slaver != null && slaver.LastingId.Value != 0)
        {
            var cid = world.LastingIds.Find(slaver.LastingId);
            if (!cid.IsNone && chars.TryResolveNext(cid, out int slot) && (uint)slot < (uint)hot.Length)
            {
                pos = hot[slot].Position;
                foundPos = true;
            }
        }

        // (c) Scan CharacterTable by reference identity for unnamed NPC slavers.
        if (!foundPos && slaver != null)
        {
            int count = Math.Min(chars.Count, hot.Length);
            for (int i = 0; i < count; i++)
            {
                if (ReferenceEquals(chars.Cold(i), slaver))
                {
                    pos = hot[i].Position;
                    foundPos = true;
                    break;
                }
            }
        }

        // (d) Optional fallback CharacterId (e.g. customer in OnNpcSlaveSold or sale.Seller.Character in Traded).
        if (!foundPos && !fallbackCharacter.IsNone && chars.TryResolveNext(fallbackCharacter, out int fbSlot))
        {
            if (slaver == null)
            {
                var fbCold = chars.Cold(fbSlot);
                if (fbCold != null && fbCold.SquadId >= 0)
                {
                    var fbSquad = world.Squads.Find(fbCold.SquadId);
                    if (fbSquad != null && ResolveNodeIdForTownIndex(fbSquad.Town, sites, _supply.FindNodeByName) is { Length: > 0 } byFbTown)
                        return byFbTown;
                }
            }
            if ((uint)fbSlot < (uint)hot.Length)
            {
                pos = hot[fbSlot].Position;
                foundPos = true;
            }
        }

        if (!foundPos) return null;

        // Match nearest TownSite within 600m first, then fall back to Supply Lines node coordinates.
        if (sites is { Count: > 0 })
        {
            TownSite? nearest = null;
            float bestD2 = 600f * 600f;
            for (int i = 0; i < sites.Count; i++)
            {
                var s = sites[i];
                float dx = s.Position.X - pos.X;
                float dz = s.Position.Z - pos.Z;
                float d2 = dx * dx + dz * dz;
                if (d2 < bestD2)
                {
                    bestD2 = d2;
                    nearest = s;
                }
            }

            string? townName = nearest?.Town?.Name;
            if (!string.IsNullOrWhiteSpace(townName) && _supply.FindNodeByName(townName) is { Length: > 0 } nid)
                return nid;
        }

        return ResolveNearestSupplyNode(pos, _supply.GetNodes(), maxDistance: 600f);
    }

    internal static string? ResolveNodeIdForTownIndex(
        int townIndex,
        IReadOnlyList<TownSite>? sites,
        Func<string, string?> findNodeByName)
    {
        if (townIndex < 0 || sites is not { Count: > 0 }) return null;
        for (int i = 0; i < sites.Count; i++)
        {
            if (sites[i].Index != townIndex) continue;
            string? townName = sites[i].Town?.Name;
            return !string.IsNullOrWhiteSpace(townName) && findNodeByName(townName) is { Length: > 0 } nid
                ? nid
                : null;
        }
        return null;
    }

    internal static string? ResolveNearestSupplyNode(
        Vector3 pos,
        IReadOnlyList<SupplyNodeSnapshot> nodes,
        float maxDistance = 600f)
    {
        string? bestNode = null;
        double bestNodeD2 = (double)maxDistance * maxDistance;
        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            if (!n.Active || n.IsPlayerBase) continue;
            double dx = n.X - pos.X;
            double dz = n.Z - pos.Z;
            double d2 = dx * dx + dz * dz;
            if (d2 < bestNodeD2)
            {
                bestNodeD2 = d2;
                bestNode = n.NodeId;
            }
        }
        return bestNode;
    }

    public object Publish(World world)
    {
        var marked = _engine.SnapshotMarkedForSale();
        var rates = _cachedSlaverRates;
        return new BridgeUiSnapshot(marked, rates);
    }

    public void Ready(World world, bool loaded)
    {
        _player.SetWorld(world);
        _openArms.SetWorld(world);
        _ensureSlavePatches?.Invoke();
        _ensureFiefdomBuyPatch?.Invoke();
    }

    public void SlowWorld(World world)
    {
        _player.SetWorld(world);
        _openArms.SetWorld(world);
        if (!_settings.Enabled) return;

        double hours = world.GameHours;
        if (!double.IsFinite(hours)) return;

        int currentDay = (int)(hours / 24.0) + 1;

        if (double.IsNaN(_lastHour))
        {
            _lastHour = Math.Floor(hours);
            BindAll();
            TryEnsureLateArmyPatch();
            _ensureSlavePatches?.Invoke();
            _ensureFiefdomBuyPatch?.Invoke();
            var cfgInit = BridgeConfigSnapshot.From(_settings);
            _engine.StepHour(cfgInit, 1, currentDay);
            RefreshSlaverRatesCache(cfgInit);
            LogBindSummaryIfReady(isFirstTick: true);
            return;
        }

        if (hours < _lastHour + 1.0) return;

        int elapsed = Math.Clamp((int)Math.Floor(hours - _lastHour), 1, 24);
        _lastHour = Math.Floor(hours);

        BindAll();
        TryEnsureLateArmyPatch();
        var cfg = BridgeConfigSnapshot.From(_settings);
        _engine.StepHour(cfg, elapsed, currentDay);
        RefreshSlaverRatesCache(cfg);
        PruneStaleMarkedCaptives(world);
        LogBindSummaryIfReady(isFirstTick: false);

        if (_settings.DailyLog && currentDay != _lastSummaryDay)
        {
            _lastSummaryDay = currentDay;
            _log($"day {currentDay}: {_engine.Summary()}");
        }
    }

    void BindAll()
    {
        _supply.RetryBind();
        _supply.TryBind();
        _kuo.RetryBind();
        _kuo.TryBind();
        _wasteland.RetryBind();
        _wasteland.TryBind();
        _serviceRecord.RetryBind();
        _serviceRecord.TryBind();
        _openArms.RetryBind();
        _openArms.TryBind();
        _fiefdom.RetryBind();
        _fiefdom.TryBind();
    }

    void RefreshSlaverRatesCache(BridgeConfigSnapshot cfg)
    {
        if (!_supply.IsBound || !_supply.IsActive || !_supply.HasLabourPricing)
        {
            _cachedSlaverRates = [];
            return;
        }
        _cachedSlaverRates = _supply.GetSlaverMarketRates(cfg.SlavePriceMinMult, cfg.SlavePriceMaxMult);
    }

    void PruneStaleMarkedCaptives(World world)
    {
        if (_engine.MarkedForSale.Count == 0) return;
        _engine.PruneMarkedForSale(lid =>
        {
            var cid = world.LastingIds.Find(new LastingId(lid));
            if (cid.IsNone || !world.Characters.TryResolveNext(cid, out int slot)) return false;
            var cold = world.Characters.Cold(slot);
            if (cold == null || cold.IsPlayer) return false;
            if (cold.Medical is { Dead: true } || SquadRegistry.IsAnimal(cold)) return false;
            if ((uint)slot >= (uint)world.Characters.Previous.Length || !world.Characters.Previous[slot].Alive) return false;
            if (_openArms.IsSlaveOutOrOnLoan(lid)) return false;
            // Keep only while actually held inside a cage, not recruited, and not enslaved as a worker by the cage owner.
            var cages = world.Fixtures.Cages;
            for (int i = 0; i < cages.Count; i++)
            {
                if (cages[i].Occupant != cid) continue;
                return cold.Faction != cages[i].Owner &&
                       (cold.SlaveState == 0 || cold.SlaveOwner != cages[i].Owner);
            }
            return false;
        });
    }

    internal void TryEnsureLateArmyPatch()
    {
        if (KuoReflectionSource.IsArmyPatchInstalled || _triedLateArmyPatch || !_kuo.IsBound) return;
        _triedLateArmyPatch = true;
        _ensureArmyPatch?.Invoke();
    }

    internal void LogBindSummaryIfReady(bool isFirstTick)
    {
        if (_loggedBindSummary) return;

        if (_kuo.IsBound && _supply.IsBound)
        {
            _loggedBindSummary = true;
            _log($"bridge link ready: {FormatLinkStatus()}");
        }
        else if (isFirstTick && !_loggedUnboundOnce)
        {
            _loggedUnboundOnce = true;
            _log($"bridge link pending: {FormatLinkStatus()}");
        }
    }

    public string FormatLinkStatus() =>
        $"KUO: {_kuo.StatusText} (active={_kuo.IsActive}) | " +
        $"SupplyLines: {_supply.StatusText} (active={_supply.IsActive}, deep={_supply.HasDeepWorldHooks}, labour={_supply.HasLabourPricing}) | " +
        $"TWR: {_wasteland.StatusText} (active={_wasteland.IsActive}, contracts={_engine.ActiveContracts.Count}) | " +
        $"SR: {_serviceRecord.StatusText} (active={_serviceRecord.IsActive}) | " +
        $"OpenArms: {_openArms.StatusText} (active={_openArms.IsActive}) | " +
        $"Fiefdom: {_fiefdom.StatusText} | " +
        $"armyPatch={KuoReflectionSource.IsArmyPatchInstalled} | " +
        $"slavePatch={SlaveTradePatches.IsInstalled} | " +
        $"openArmsSalePatch={OpenArmsSalePatch.IsInstalled} | " +
        $"fiefdomBuyPatch={FiefdomCaravanBuyPatch.IsInstalled} | " +
        $"nativeFiefdomSales={_fiefdom.HasSupplyLinesSaleHandler()}";

    public string TestLinkReport()
    {
        BindAll();
        if (!KuoReflectionSource.IsArmyPatchInstalled && _kuo.IsBound)
        {
            _triedLateArmyPatch = false;
            TryEnsureLateArmyPatch();
        }
        _ensureSlavePatches?.Invoke();
        _ensureFiefdomBuyPatch?.Invoke();
        return FormatLinkStatus();
    }

    public double ArmyMultiplier(string nationKey) =>
        _engine.ComputeArmyMultiplier(BridgeConfigSnapshot.From(_settings), nationKey);

    public string StatusReport() =>
        $"{_engine.Summary()} | kuo={_kuo.StatusText} | supply={_supply.StatusText} (deep={_supply.HasDeepWorldHooks}, labour={_supply.HasLabourPricing}) | " +
        $"twr={_wasteland.StatusText} (contracts={_engine.ActiveContracts.Count}) | sr={_serviceRecord.StatusText} | " +
        $"oa={_openArms.StatusText} | fiefdom={_fiefdom.StatusText} | armyPatch={KuoReflectionSource.IsArmyPatchInstalled} | slavePatch={SlaveTradePatches.IsInstalled} | openArmsSalePatch={OpenArmsSalePatch.IsInstalled} | fiefdomBuyPatch={FiefdomCaravanBuyPatch.IsInstalled}";

    public void Write(Stream stream) => _engine.Write(stream);
    public void Read(Stream stream) => _engine.Read(stream);
}
