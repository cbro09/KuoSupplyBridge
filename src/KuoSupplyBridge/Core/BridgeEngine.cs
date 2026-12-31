using System.Text;

namespace KuoSupplyBridge.Core;

/// <summary>
/// Pure, deterministic bridge coordinator linking KUO: Standalone war events into Supply Lines economy mutations.
/// Safe to unit-test without MeitouClient, KUO, or Supply Lines loaded.
/// </summary>
public sealed class BridgeEngine
{
    public const int SaveFormatVersion = 3;

    readonly IKuoSource _kuo;
    readonly ISupplySink _supply;
    readonly Action<string> _log;

    readonly Dictionary<string, TrackedAssault> _tracked = new(StringComparer.Ordinal);
    readonly HashSet<string> _besiegedByBridge = new(StringComparer.Ordinal);
    readonly Dictionary<string, (int Points, int Day)> _lastTownPressure = new(StringComparer.Ordinal);

    bool _initialized;
    bool _loadedFromSave;
    int _ledgerCursor;
    int _lastRaidsWon;
    int _lastAttritionDay = -1;
    int _lastAmbushes;
    long _lastSupplyGen = -1;

    public BridgeStats Stats { get; } = new();
    public IReadOnlyDictionary<string, TrackedAssault> Tracked => _tracked;
    public IReadOnlySet<string> BesiegedByBridge => _besiegedByBridge;
    public int LedgerCursor => _ledgerCursor;
    public int LastRaidsWon => _lastRaidsWon;
    public int LastAttritionDay => _lastAttritionDay;
    public int LastAmbushes => _lastAmbushes;

    public BridgeEngine(IKuoSource kuo, ISupplySink supply, Action<string>? log = null)
    {
        _kuo = kuo ?? throw new ArgumentNullException(nameof(kuo));
        _supply = supply ?? throw new ArgumentNullException(nameof(supply));
        _log = log ?? (_ => { });
    }

    public void StepHour(BridgeConfigSnapshot cfg, int hoursElapsed = 1, int currentDay = -1)
    {
        if (!cfg.Enabled) return;
        int steps = Math.Clamp(hoursElapsed, 1, 24);

        try
        {
            if (!_kuo.TryBind() || !_supply.TryBind()) return;
            if (!_kuo.IsActive || !_supply.IsActive) return;

            long gen = _supply.Generation;
            if (_lastSupplyGen >= 0 && gen != _lastSupplyGen)
            {
                // Supply Lines world was replaced (new game / reload). Reset siege markers we applied to the old instance.
                _besiegedByBridge.Clear();
                _initialized = false;
            }
            _lastSupplyGen = gen;

            var assaults = _kuo.GetAssaults();
            var ledger = _kuo.GetLedger();
            int raidsWon = _kuo.GetRaidsWon();
            int ambushes = _kuo.GetAmbushes();
            var pressures = _kuo.GetTownPressures();

            if (!_initialized)
            {
                _initialized = true;
                if (!_loadedFromSave)
                {
                    _ledgerCursor = ledger.Count;
                    _lastRaidsWon = raidsWon;
                    _lastAmbushes = ambushes;
                    _lastTownPressure.Clear();
                    foreach (var p in pressures)
                        _lastTownPressure[p.TownRecordId] = (p.Points, p.Day);
                }
                else
                {
                    // Guard against truncated ledger after rollback/import
                    if (_ledgerCursor > ledger.Count) _ledgerCursor = ledger.Count;
                    if (_lastRaidsWon > raidsWon) _lastRaidsWon = raidsWon;
                    if (_lastAmbushes > ambushes) _lastAmbushes = ambushes;
                    // Upgrading a v1/v2 save: seed current ambush pressure without retroactive drain.
                    if (_lastTownPressure.Count == 0 && pressures.Count > 0)
                    {
                        foreach (var p in pressures)
                            _lastTownPressure[p.TownRecordId] = (p.Points, p.Day);
                    }
                }

                // Seed currently running assaults without double-charging mobilization on first boot/load.
                foreach (var a in assaults)
                {
                    if (!_tracked.ContainsKey(a.Key))
                    {
                        _tracked[a.Key] = new TrackedAssault(
                            a.Key, a.Nation, a.Faction, a.TownRecordId, a.TownNodeId,
                            a.StagingNodeId, a.Kind, MarkedBesieged: false);
                    }
                }
                Stats.Steps++;
                return;
            }

            // 0. Decay road risk hourly before new marches/active sieges re-bump hazard (mirrors DustlifeLink.Sync).
            if (cfg.DecayRoadRisk && _supply.DecayRoadRisk(steps) > 0)
                Stats.RoadDecaySteps++;

            var currentByKey = new Dictionary<string, AssaultSnapshot>(assaults.Count, StringComparer.Ordinal);
            foreach (var a in assaults)
                currentByKey[a.Key] = a;

            // Read ledger delta once per hour
            var newLedger = new List<LedgerEntry>();
            if (_ledgerCursor > ledger.Count) _ledgerCursor = ledger.Count;
            for (int i = _ledgerCursor; i < ledger.Count; i++)
                newLedger.Add(ledger[i]);
            _ledgerCursor = ledger.Count;

            int raidsWonDelta = raidsWon >= _lastRaidsWon ? raidsWon - _lastRaidsWon : 0;
            _lastRaidsWon = raidsWon;

            int ambushesDelta = ambushes >= _lastAmbushes ? ambushes - _lastAmbushes : 0;
            _lastAmbushes = ambushes;

            HandleAmbushPressures(cfg, pressures, ambushesDelta, currentDay);

            // 1. Detect newly launched assaults
            foreach (var a in assaults)
            {
                if (_tracked.ContainsKey(a.Key)) continue;
                string stagingNode = ResolveStagingNode(a);
                HandleAssaultStarted(cfg, a, stagingNode);
                _tracked[a.Key] = new TrackedAssault(
                    a.Key, a.Nation, a.Faction, a.TownRecordId, a.TownNodeId,
                    stagingNode, a.Kind, MarkedBesieged: false);
            }

            // 2. Process active sieges at target walls
            var activeSiegeNodes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var a in assaults)
            {
                if (a.Kind == BridgeOpKind.Siege && a.IsAtTarget && !string.IsNullOrEmpty(a.TownNodeId))
                {
                    activeSiegeNodes.Add(a.TownNodeId);
                    if (cfg.DrainBesiegedTowns)
                        HandleActiveSiege(cfg, a, steps);

                    if (_tracked.TryGetValue(a.Key, out var t) && !t.MarkedBesieged)
                        _tracked[a.Key] = t with { MarkedBesieged = true };
                }
            }

            // 3. Process ended assaults
            var ended = _tracked.Values.Where(t => !currentByKey.ContainsKey(t.Key)).ToList();
            foreach (var t in ended)
            {
                _tracked.Remove(t.Key);
                HandleAssaultEnded(cfg, t, newLedger, ref raidsWonDelta);
            }

            // 4. Clear siege flags only when NO active KUO siege remains on that node
            if (_besiegedByBridge.Count > 0)
            {
                var toClear = _besiegedByBridge.Where(id => !activeSiegeNodes.Contains(id)).ToList();
                foreach (var nodeId in toClear)
                {
                    _besiegedByBridge.Remove(nodeId);
                    _supply.SetBesieged(nodeId, false);
                }
            }

            // 5. Daily starvation -> KUO war exhaustion (once per game day)
            if (cfg.FamineWarExhaustion && currentDay > 0 && currentDay != _lastAttritionDay)
            {
                _lastAttritionDay = currentDay;
                ApplyDailyFamineAttrition(cfg);
            }

            Stats.Steps++;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Stats.Errors++;
            _log($"step error (continuing fail-closed): {ex.GetType().Name}: {ex.Message}");
        }
    }

    void HandleAmbushPressures(
        BridgeConfigSnapshot cfg,
        IReadOnlyList<TownPressureSnapshot> pressures,
        int ambushesDelta,
        int currentDay)
    {
        var seen = new HashSet<string>(pressures.Count, StringComparer.Ordinal);
        int remainingDelta = ambushesDelta;

        for (int i = 0; i < pressures.Count; i++)
        {
            var p = pressures[i];
            if (string.IsNullOrEmpty(p.TownRecordId)) continue;
            seen.Add(p.TownRecordId);

            _lastTownPressure.TryGetValue(p.TownRecordId, out var prev);

            int hits = 0;
            if (p.Points > prev.Points)
            {
                hits = p.Points - prev.Points;
            }
            else if (remainingDelta > 0 && p.Points > 0 && p.Day > prev.Day && (currentDay <= 0 || p.Day == currentDay))
            {
                // Pressure already at PressureMax, but KUO recorded a new ambush on a newer day.
                hits = 1;
            }

            _lastTownPressure[p.TownRecordId] = (p.Points, p.Day);

            if (!cfg.AmbushSupplyDisruption || hits <= 0 || string.IsNullOrEmpty(p.TownNodeId))
                continue;

            remainingDelta = Math.Max(0, remainingDelta - hits);

            _supply.BumpRoadRisk(p.TownNodeId, targetMin: 2, cap: 5);

            double foodDrain = Math.Round(cfg.AmbushFoodDrain * hits, 3);
            double armsDrain = Math.Round(cfg.AmbushArmsDrain * hits, 3);
            double drained = 0;
            if (foodDrain > 0 && _supply.TryConsume(p.TownNodeId, "food", foodDrain, "kuo_ambush"))
                drained += foodDrain;
            if (armsDrain > 0 && _supply.TryConsume(p.TownNodeId, "arms", armsDrain, "kuo_ambush"))
                drained += armsDrain;

            Stats.AmbushDisruptions += hits;
            Stats.AmbushGoodsDrained += drained;

            if (cfg.LogEventsToLedger && _supply.RecordEvent("kuo_ambush", p.TownNodeId, "", "", "food", drained))
                Stats.LedgerEventsEmitted++;
        }

        if (_lastTownPressure.Count > seen.Count)
        {
            var stale = _lastTownPressure.Keys.Where(k => !seen.Contains(k)).ToList();
            foreach (var k in stale)
                _lastTownPressure.Remove(k);
        }
    }

    void ApplyDailyFamineAttrition(BridgeConfigSnapshot cfg)
    {
        if (cfg.FamineAttritionMaxMenPerDay <= 0 || cfg.FamineAttritionThreshold <= 0) return;

        var warring = _kuo.GetWarringNations();
        if (warring.Count == 0) return;

        var nodes = _supply.GetNodes();
        if (nodes.Count == 0) return;

        foreach (var nation in warring)
        {
            var factions = _kuo.GetFactionsForNation(nation);
            if (factions.Count == 0) continue;

            double fedSum = 0;
            int count = 0;
            double minFed = double.MaxValue;
            string minFedNode = "";
            string minFedFaction = "";

            for (int i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                if (!n.Active || n.IsPlayerBase || !factions.Contains(n.HolderFaction)) continue;

                double fed = Math.Clamp(double.IsFinite(n.Fed) ? n.Fed : 1.0, 0.0, 1.25);
                fedSum += fed;
                count++;
                if (fed < minFed)
                {
                    minFed = fed;
                    minFedNode = n.NodeId;
                    minFedFaction = n.HolderFaction;
                }
            }

            if (count == 0) continue;
            double avgFed = fedSum / count;
            if (avgFed >= cfg.FamineAttritionThreshold) continue;

            double severity = Math.Clamp((cfg.FamineAttritionThreshold - avgFed) / cfg.FamineAttritionThreshold, 0.0, 1.0);
            double wantMen = Math.Round(cfg.FamineAttritionMaxMenPerDay * severity, 2);
            if (wantMen <= 0) continue;

            double applied = _kuo.ApplyNationAttrition(nation, wantMen);
            if (applied <= 0) continue;

            Stats.FamineAttritionTicks++;
            Stats.FamineAttritionMen += applied;
            if (cfg.LogEventsToLedger && _supply.RecordEvent("kuo_famine_attrition", minFedNode, "", minFedFaction, "food", applied))
                Stats.LedgerEventsEmitted++;
        }
    }

    public double ComputeArmyMultiplier(BridgeConfigSnapshot cfg, string nationKey)
    {
        if (!cfg.Enabled || !cfg.ScaleArmiesBySupply) return 1.0;
        if (!_kuo.IsBound || !_supply.IsBound || !_supply.IsActive) return 1.0;
        if (string.IsNullOrWhiteSpace(nationKey)) return 1.0;

        try
        {
            var factions = _kuo.GetFactionsForNation(nationKey);
            if (factions.Count == 0) return 1.0;

            var nodes = _supply.GetNodes();
            double sum = 0;
            int count = 0;
            for (int i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                if (!n.Active || n.IsPlayerBase) continue;
                if (!factions.Contains(n.HolderFaction)) continue;

                double fed = Math.Clamp(double.IsFinite(n.Fed) ? n.Fed : 1.0, 0.0, 1.25);
                // Supply Lines ProsperityScore is typically ~0..1 (higher = healthier). Clamp safely.
                double prosp = Math.Clamp(double.IsFinite(n.ProsperityScore) ? n.ProsperityScore : 0.5, 0.0, 1.25);
                sum += 0.65 * fed + 0.35 * prosp;
                count++;
            }

            if (count == 0) return 1.0;
            double health = sum / count;
            // Map health [0.0 .. 1.0] -> [Min .. Max], neutral at ~0.75..0.85
            double mult = cfg.MinArmySupplyMultiplier + health * (cfg.MaxArmySupplyMultiplier - cfg.MinArmySupplyMultiplier);
            double clamped = Math.Clamp(mult, cfg.MinArmySupplyMultiplier, cfg.MaxArmySupplyMultiplier);
            Stats.SupplyMultiplierCalls++;
            return clamped;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Stats.Errors++;
            return 1.0;
        }
    }

    string ResolveStagingNode(AssaultSnapshot a)
    {
        if (!string.IsNullOrEmpty(a.StagingNodeId)) return a.StagingNodeId;
        if (!string.IsNullOrEmpty(a.TownNodeId))
        {
            var home = _supply.FindRaiderHome(a.Faction, a.TownNodeId);
            if (!string.IsNullOrEmpty(home)) return home;
        }
        return "";
    }

    void HandleAssaultStarted(BridgeConfigSnapshot cfg, AssaultSnapshot a, string stagingNode)
    {
        if (a.Kind == BridgeOpKind.Relief) return; // Defending allies don't pay offensive march shock here.

        int men = a.EffectiveMen;
        double scale = a.Kind == BridgeOpKind.Support ? 0.5 : 1.0;

        if (cfg.ChargeMobilization && !string.IsNullOrEmpty(stagingNode))
        {
            double catsCost = Math.Round(men * cfg.MobilizationCatsPerMan * scale);
            if (catsCost > 0)
            {
                double applied = _supply.AddTreasury(stagingNode, -catsCost);
                if (applied < 0) Stats.MobilizationCatsSpent += -applied;
            }

            double foodCost = men * cfg.MobilizationFoodPerMan * scale;
            if (foodCost > 0 && _supply.TryConsume(stagingNode, "food", foodCost, "kuo_mobilize"))
                Stats.MobilizationGoodsSpent += foodCost;

            double armsCost = men * cfg.MobilizationArmsPerMan * scale;
            if (armsCost > 0 && _supply.TryConsume(stagingNode, "arms", armsCost, "kuo_mobilize"))
                Stats.MobilizationGoodsSpent += armsCost;

            Stats.MobilizationsCharged++;
        }

        if (!string.IsNullOrEmpty(a.TownNodeId))
            _supply.BumpRoadRisk(a.TownNodeId, targetMin: 1, cap: 5);

        if (cfg.LogEventsToLedger)
        {
            string key = a.Kind == BridgeOpKind.Raid ? "kuo_raid" : "kuo_march";
            if (_supply.RecordEvent(key, a.TownNodeId, stagingNode, a.Faction, "arms", men))
                Stats.LedgerEventsEmitted++;
        }
    }

    void HandleActiveSiege(BridgeConfigSnapshot cfg, AssaultSnapshot a, int steps)
    {
        if (!_besiegedByBridge.Contains(a.TownNodeId))
        {
            _besiegedByBridge.Add(a.TownNodeId);
            _supply.SetBesieged(a.TownNodeId, true);
        }

        _supply.BumpRoadRisk(a.TownNodeId, targetMin: 2, cap: 5);

        if (cfg.SiegeHourlyDrainScale <= 0) return;

        double men = a.EffectiveMen;
        double mult = cfg.SiegeHourlyDrainScale * steps;
        double foodDrain = Math.Round(Math.Clamp(men * 0.02, 0.25, 4.0) * mult, 3);
        double armsDrain = Math.Round(Math.Clamp(men * 0.01, 0.10, 2.0) * mult, 3);
        double medsDrain = Math.Round(Math.Clamp(men * 0.005, 0.05, 1.0) * mult, 3);

        double drained = 0;
        if (_supply.TryConsume(a.TownNodeId, "food", foodDrain, "kuo_siege")) drained += foodDrain;
        if (_supply.TryConsume(a.TownNodeId, "arms", armsDrain, "kuo_siege")) drained += armsDrain;
        if (_supply.TryConsume(a.TownNodeId, "meds", medsDrain, "kuo_siege")) drained += medsDrain;

        if (drained > 0)
        {
            Stats.SiegeDrainHours += steps;
            Stats.SiegeGoodsDrained += drained;
            if (cfg.LogEventsToLedger && Stats.SiegeDrainHours % 3 == 0)
            {
                if (_supply.RecordEvent("kuo_siege_drain", a.TownNodeId, a.StagingNodeId, a.Faction, "food", drained))
                    Stats.LedgerEventsEmitted++;
            }
        }
    }

    void HandleAssaultEnded(BridgeConfigSnapshot cfg, TrackedAssault t, List<LedgerEntry> newLedger, ref int raidsWonDelta)
    {
        if (string.IsNullOrEmpty(t.TownNodeId)) return;

        if (t.Kind == BridgeOpKind.Siege)
        {
            bool conquered = newLedger.Any(e =>
                e.IsAssault &&
                string.Equals(e.TownRecordId, t.TownRecordId, StringComparison.Ordinal) &&
                string.Equals(e.ToNation, t.Nation, StringComparison.Ordinal));

            if (conquered)
            {
                double lost = 0;
                if (cfg.TransferRaidPlunder && cfg.ConquestLossFraction > 0)
                {
                    string? raiderHome = !string.IsNullOrEmpty(t.StagingNodeId)
                        ? t.StagingNodeId
                        : _supply.FindRaiderHome(t.Faction, t.TownNodeId);
                    lost = _supply.ApplyRaidShock(t.TownNodeId, raiderHome, cfg.ConquestLossFraction, t.Faction);
                }

                Stats.ConquestsApplied++;
                if (cfg.LogEventsToLedger)
                {
                    if (_supply.RecordEvent("kuo_town_taken", t.TownNodeId, t.StagingNodeId, t.Faction, "arms", lost))
                        Stats.LedgerEventsEmitted++;
                }
            }
            return;
        }

        if (t.Kind == BridgeOpKind.Raid)
        {
            bool won = _kuo.IsTownPlundered(t.TownRecordId) || raidsWonDelta > 0;
            if (!won) return;
            if (raidsWonDelta > 0) raidsWonDelta--;

            double lost = 0;
            if (cfg.TransferRaidPlunder && cfg.RaidLossFraction > 0)
            {
                string? raiderHome = !string.IsNullOrEmpty(t.StagingNodeId)
                    ? t.StagingNodeId
                    : _supply.FindRaiderHome(t.Faction, t.TownNodeId);
                lost = _supply.ApplyRaidShock(t.TownNodeId, raiderHome, cfg.RaidLossFraction, t.Faction);
            }

            Stats.RaidsPlundered++;
            if (cfg.LogEventsToLedger)
            {
                if (_supply.RecordEvent("kuo_raid_plunder", t.TownNodeId, t.StagingNodeId, t.Faction, "food", lost))
                    Stats.LedgerEventsEmitted++;
            }
        }
    }

    public string Summary() =>
        $"KuoSupplyBridge: {(_kuo.IsBound ? "KUO ok" : "KUO missing")} | " +
        $"{(_supply.IsBound ? (_supply.HasDeepWorldHooks ? "SupplyLines ok (deep)" : "SupplyLines ok (public-api)") : "SupplyLines missing")} | " +
        $"steps={Stats.Steps}, tracked={_tracked.Count}, besieged={_besiegedByBridge.Count}, " +
        $"mob={Stats.MobilizationsCharged} ({Stats.MobilizationCatsSpent:0}c, {Stats.MobilizationGoodsSpent:0.0}g), " +
        $"siegeDrain={Stats.SiegeGoodsDrained:0.0}g, ambushes={Stats.AmbushDisruptions} ({Stats.AmbushGoodsDrained:0.0}g), " +
        $"raids={Stats.RaidsPlundered}, conquests={Stats.ConquestsApplied}, " +
        $"famineLoss={Stats.FamineAttritionMen:0.0}m, roadDecay={Stats.RoadDecaySteps}, " +
        $"ledger={Stats.LedgerEventsEmitted}, errors={Stats.Errors}";

    public void Write(Stream stream)
    {
        using var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        w.Write(SaveFormatVersion);
        w.Write(_ledgerCursor);
        w.Write(_lastRaidsWon);
        w.Write(_tracked.Count);
        foreach (var t in _tracked.Values.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            w.Write(t.Key);
            w.Write(t.Nation);
            w.Write(t.Faction);
            w.Write(t.TownRecordId);
            w.Write(t.TownNodeId);
            w.Write(t.StagingNodeId);
            w.Write((byte)t.Kind);
            w.Write(t.MarkedBesieged);
        }
        w.Write(_besiegedByBridge.Count);
        foreach (var id in _besiegedByBridge.OrderBy(x => x, StringComparer.Ordinal))
            w.Write(id);
        w.Write(_lastAttritionDay);
        w.Write(_lastAmbushes);
        w.Write(_lastTownPressure.Count);
        foreach (var kv in _lastTownPressure.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            w.Write(kv.Key);
            w.Write(kv.Value.Points);
            w.Write(kv.Value.Day);
        }
    }

    public void Read(Stream stream)
    {
        using var r = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        int ver = r.ReadInt32();
        if (ver != 1 && ver != 2 && ver != SaveFormatVersion) return;

        _tracked.Clear();
        _besiegedByBridge.Clear();
        _lastTownPressure.Clear();
        _ledgerCursor = Math.Max(0, r.ReadInt32());
        _lastRaidsWon = Math.Max(0, r.ReadInt32());

        int trackedCount = Math.Clamp(r.ReadInt32(), 0, 4096);
        for (int i = 0; i < trackedCount; i++)
        {
            var t = new TrackedAssault(
                Key: r.ReadString(),
                Nation: r.ReadString(),
                Faction: r.ReadString(),
                TownRecordId: r.ReadString(),
                TownNodeId: r.ReadString(),
                StagingNodeId: r.ReadString(),
                Kind: (BridgeOpKind)r.ReadByte(),
                MarkedBesieged: r.ReadBoolean());
            _tracked[t.Key] = t;
        }

        int siegeCount = Math.Clamp(r.ReadInt32(), 0, 4096);
        for (int i = 0; i < siegeCount; i++)
            _besiegedByBridge.Add(r.ReadString());

        _lastAttritionDay = ver >= 2 ? r.ReadInt32() : -1;

        if (ver >= 3)
        {
            _lastAmbushes = Math.Max(0, r.ReadInt32());
            int pressureCount = Math.Clamp(r.ReadInt32(), 0, 4096);
            for (int i = 0; i < pressureCount; i++)
            {
                string key = r.ReadString();
                int points = r.ReadInt32();
                int day = r.ReadInt32();
                _lastTownPressure[key] = (points, day);
            }
        }
        else
        {
            _lastAmbushes = 0;
        }

        _loadedFromSave = true;
        _initialized = false;
    }
}
