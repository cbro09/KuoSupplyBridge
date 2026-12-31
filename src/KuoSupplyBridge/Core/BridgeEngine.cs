using System.Text;

namespace KuoSupplyBridge.Core;

/// <summary>
/// Pure, deterministic bridge coordinator linking KUO: Standalone war events into Supply Lines economy mutations.
/// Safe to unit-test without MeitouClient, KUO, or Supply Lines loaded.
/// </summary>
public sealed class BridgeEngine
{
    public const int SaveFormatVersion = 4;
    public const string WastelandSource = "KuoSupplyBridge";

    readonly IKuoSource _kuo;
    readonly ISupplySink _supply;
    readonly IWastelandSink? _wasteland;
    readonly IPlayerContext? _player;
    readonly Action<string> _log;

    readonly Dictionary<string, TrackedAssault> _tracked = new(StringComparer.Ordinal);
    readonly HashSet<string> _besiegedByBridge = new(StringComparer.Ordinal);
    readonly Dictionary<string, (int Points, int Day)> _lastTownPressure = new(StringComparer.Ordinal);
    readonly Dictionary<string, WarContract> _contracts = new(StringComparer.Ordinal);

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
    public IReadOnlyDictionary<string, WarContract> ActiveContracts => _contracts;
    public int LedgerCursor => _ledgerCursor;
    public int LastRaidsWon => _lastRaidsWon;
    public int LastAttritionDay => _lastAttritionDay;
    public int LastAmbushes => _lastAmbushes;

    public BridgeEngine(
        IKuoSource kuo,
        ISupplySink supply,
        Action<string>? log = null,
        IWastelandSink? wasteland = null,
        IPlayerContext? player = null)
    {
        _kuo = kuo ?? throw new ArgumentNullException(nameof(kuo));
        _supply = supply ?? throw new ArgumentNullException(nameof(supply));
        _log = log ?? (_ => { });
        _wasteland = wasteland;
        _player = player;
    }

    bool WastelandReady()
    {
        if (_wasteland == null) return false;
        try
        {
            return _wasteland.TryBind() && _wasteland.IsBound && _wasteland.IsActive;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Stats.Errors++;
            return false;
        }
    }

    void ReportWasteland(BridgeConfigSnapshot cfg, string nodeId, string kind, string faction, string text, int weight)
    {
        if (!cfg.ReportToWastelandRemembers || string.IsNullOrEmpty(nodeId) || !WastelandReady()) return;
        try
        {
            if (_wasteland!.ReportAtNode(nodeId, kind, faction ?? "", text ?? "", weight, WastelandSource))
                Stats.WastelandReports++;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Stats.Errors++;
        }
    }

    void SafeNote(string text)
    {
        if (!WastelandReady() || string.IsNullOrWhiteSpace(text)) return;
        try { _wasteland!.Note(text); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Stats.Errors++; }
    }

    void SafeForgive(string faction, double amount, string reason)
    {
        if (!(amount > 0) || string.IsNullOrWhiteSpace(faction) || !WastelandReady()) return;
        try { _wasteland!.Forgive(faction, amount, reason); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Stats.Errors++; }
    }

    void SafeCloseJob(string id)
    {
        if (string.IsNullOrEmpty(id) || !WastelandReady()) return;
        try { _wasteland!.CloseJob(id, WastelandSource); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Stats.Errors++; }
    }

    bool SafeIsPlayerNear(float x, float z, double radius)
    {
        if (_player == null) return false;
        try { return _player.IsAnyPlayerNear(x, z, radius); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Stats.Errors++; return false; }
    }

    bool SafePayCats(long cats)
    {
        if (_player == null || cats <= 0) return false;
        try { return _player.PayCats(cats); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Stats.Errors++; return false; }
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

                // Re-post any contracts loaded from a v4 save straight into TWR's Jobs tab.
                if (cfg.DynamicWarContracts && _contracts.Count > 0)
                    SyncContractsToWasteland();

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

            var ambushedNodes = HandleAmbushPressures(cfg, pressures, ambushesDelta, currentDay);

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
            var conqueredNodes = new HashSet<string>(StringComparer.Ordinal);
            var endedLostAssaultKeys = new HashSet<string>(StringComparer.Ordinal);
            var ended = _tracked.Values.Where(t => !currentByKey.ContainsKey(t.Key)).ToList();
            foreach (var t in ended)
            {
                _tracked.Remove(t.Key);
                if (HandleAssaultEnded(cfg, t, newLedger, ref raidsWonDelta, out bool conquered))
                {
                    endedLostAssaultKeys.Add(t.Key);
                    if (conquered && !string.IsNullOrEmpty(t.TownNodeId))
                        conqueredNodes.Add(t.TownNodeId);
                }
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

            // 5. Dynamic wartime contracts (displayed via TWR Jobs tab with anti-AFK participation guard)
            UpdateDynamicContracts(cfg, currentDay, assaults, activeSiegeNodes, ambushedNodes, conqueredNodes, endedLostAssaultKeys);

            // 6. Daily starvation -> KUO war exhaustion (once per game day)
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

    HashSet<string> HandleAmbushPressures(
        BridgeConfigSnapshot cfg,
        IReadOnlyList<TownPressureSnapshot> pressures,
        int ambushesDelta,
        int currentDay)
    {
        var ambushedNodes = new HashSet<string>(StringComparer.Ordinal);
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
            ambushedNodes.Add(p.TownNodeId);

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

            ReportWasteland(cfg, p.TownNodeId, "caravan-lost", "", "", 55);
        }

        if (_lastTownPressure.Count > seen.Count)
        {
            var stale = _lastTownPressure.Keys.Where(k => !seen.Contains(k)).ToList();
            foreach (var k in stale)
                _lastTownPressure.Remove(k);
        }

        return ambushedNodes;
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

        if (a.Kind == BridgeOpKind.Raid)
            ReportWasteland(cfg, a.TownNodeId, "raid-sent", a.Faction, "", 60);
    }

    void HandleActiveSiege(BridgeConfigSnapshot cfg, AssaultSnapshot a, int steps)
    {
        if (!_besiegedByBridge.Contains(a.TownNodeId))
        {
            _besiegedByBridge.Add(a.TownNodeId);
            _supply.SetBesieged(a.TownNodeId, true);
            ReportWasteland(cfg, a.TownNodeId, "siege-began", a.Faction, "", 75);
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

    bool HandleAssaultEnded(
        BridgeConfigSnapshot cfg,
        TrackedAssault t,
        List<LedgerEntry> newLedger,
        ref int raidsWonDelta,
        out bool conquered)
    {
        conquered = false;
        if (string.IsNullOrEmpty(t.TownNodeId)) return false;

        if (t.Kind == BridgeOpKind.Siege)
        {
            conquered = newLedger.Any(e =>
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

                ReportWasteland(cfg, t.TownNodeId, "town-fell", t.Faction, "", 90);
                return true;
            }

            ReportWasteland(cfg, t.TownNodeId, "siege-broken", t.Faction, "", 70);
            return false;
        }

        if (t.Kind == BridgeOpKind.Raid)
        {
            bool won = _kuo.IsTownPlundered(t.TownRecordId) || raidsWonDelta > 0;
            if (!won) return false;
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
            return true;
        }

        return false;
    }

    void UpdateDynamicContracts(
        BridgeConfigSnapshot cfg,
        int currentDay,
        IReadOnlyList<AssaultSnapshot> assaults,
        HashSet<string> activeSiegeNodes,
        HashSet<string> ambushedNodes,
        HashSet<string> conqueredNodes,
        HashSet<string> endedLostAssaultKeys)
    {
        if (!cfg.DynamicWarContracts)
        {
            if (_contracts.Count > 0)
            {
                foreach (var c in _contracts.Values)
                    SafeCloseJob(c.Id);
                _contracts.Clear();
            }
            return;
        }

        var nodes = _supply.GetNodes();
        var nodeById = new Dictionary<string, SupplyNodeSnapshot>(nodes.Count, StringComparer.Ordinal);
        bool hasPlayerFiefdom = false;

        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            if (string.IsNullOrEmpty(n.NodeId)) continue;
            nodeById[n.NodeId] = n;
            if (n.Active && (n.IsPlayerBase || string.Equals(n.CountedFrom, "fiefdom", StringComparison.OrdinalIgnoreCase)))
                hasPlayerFiefdom = true;
        }

        var assaultByKey = new Dictionary<string, AssaultSnapshot>(assaults.Count, StringComparer.Ordinal);
        for (int i = 0; i < assaults.Count; i++)
            assaultByKey[assaults[i].Key] = assaults[i];

        // Evaluate active contracts (involvement tracking, completion, expiry/cancellation).
        if (_contracts.Count > 0)
        {
            var existing = _contracts.Values.OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
            for (int i = 0; i < existing.Count; i++)
            {
                var c = existing[i];
                nodeById.TryGetValue(c.TownNodeId, out var node);

                bool near = node != null && SafeIsPlayerNear(node.X, node.Z, cfg.ContractProximityRadius);
                bool involved = c.PlayerInvolved || (c.Kind == WarContractKind.BreakAssault ? near : (near || hasPlayerFiefdom));
                if (involved != c.PlayerInvolved)
                {
                    c = c with { PlayerInvolved = involved };
                    _contracts[c.Id] = c;
                }

                // Expiry / invalidation
                if ((currentDay > 0 && currentDay > c.ExpiryDay) ||
                    conqueredNodes.Contains(c.TownNodeId) ||
                    node == null ||
                    !node.Active)
                {
                    SafeCloseJob(c.Id);
                    _contracts.Remove(c.Id);
                    Stats.ContractsExpired++;
                    continue;
                }

                double fed = double.IsFinite(node.Fed) ? node.Fed : 1.0;
                bool completed = c.Kind switch
                {
                    WarContractKind.SiegeRelief => fed >= c.TargetFed,
                    WarContractKind.SupplyCrisis => fed >= c.TargetFed,
                    WarContractKind.BreakAssault => !assaultByKey.ContainsKey(c.AssaultKey) && !endedLostAssaultKeys.Contains(c.AssaultKey),
                    _ => false,
                };

                if (!completed) continue;

                SafeCloseJob(c.Id);
                _contracts.Remove(c.Id);

                if (!c.PlayerInvolved)
                    continue; // Anti-AFK guard: resolve silently with no payout if no player/Fiefdom participated.

                if (c.RewardCats > 0 && SafePayCats(c.RewardCats))
                    Stats.ContractCatsPaid += c.RewardCats;

                if (cfg.ContractHeatPardon > 0)
                    SafeForgive(c.DefenderFaction, cfg.ContractHeatPardon, "war contract");

                SafeNote($"{FormatContractTitle(c)} completed at {c.TownName} ({c.RewardCats:N0}c).");
                ReportWasteland(cfg, c.TownNodeId, "war-contract", c.DefenderFaction, $"{c.TownName} fulfilled a wartime contract.", 50);

                if (cfg.LogEventsToLedger && _supply.RecordEvent("kuo_contract_done", c.TownNodeId, "", c.DefenderFaction, "food", c.RewardCats))
                    Stats.LedgerEventsEmitted++;

                Stats.ContractsCompleted++;
            }
        }

        // Spawn new reactive wartime contracts up to the configured cap (max 5 per TWR source).
        int maxActive = Math.Clamp(cfg.MaxActiveContracts, 1, 5);
        int startDay = currentDay > 0 ? currentDay : 1;
        int expiryDay = startDay + Math.Clamp(cfg.ContractDurationDays, 1, 14);

        // Priority 1: SiegeRelief on besieged active non-player towns with Fed < 0.55.
        if (_contracts.Count < maxActive && activeSiegeNodes.Count > 0)
        {
            foreach (var nodeId in activeSiegeNodes.OrderBy(x => x, StringComparer.Ordinal))
            {
                if (_contracts.Count >= maxActive) break;
                if (!nodeById.TryGetValue(nodeId, out var node)) continue;
                if (!node.Active || node.IsPlayerBase) continue;
                double fed = double.IsFinite(node.Fed) ? node.Fed : 1.0;
                if (fed >= 0.55) continue;

                string id = $"kuo.relief.{node.NodeId}";
                if (_contracts.ContainsKey(id)) continue;

                var attacker = assaults.FirstOrDefault(a =>
                    a.Kind == BridgeOpKind.Siege &&
                    string.Equals(a.TownNodeId, node.NodeId, StringComparison.Ordinal));
                bool involved = hasPlayerFiefdom || SafeIsPlayerNear(node.X, node.Z, cfg.ContractProximityRadius);
                string townName = string.IsNullOrWhiteSpace(node.Name) ? node.NodeId : node.Name;

                _contracts[id] = new WarContract(
                    Id: id,
                    Kind: WarContractKind.SiegeRelief,
                    TownNodeId: node.NodeId,
                    TownName: townName,
                    DefenderFaction: node.HolderFaction,
                    AttackerFaction: attacker?.Faction ?? "",
                    AssaultKey: attacker?.Key ?? "",
                    StartDay: startDay,
                    ExpiryDay: expiryDay,
                    TargetFed: 0.75,
                    RewardCats: cfg.ContractReliefRewardCats,
                    PlayerInvolved: involved);
                Stats.ContractsPosted++;
            }
        }

        // Priority 2: BreakAssault on active Sieges or Raids with >= 15 effective men.
        if (_contracts.Count < maxActive && assaults.Count > 0)
        {
            foreach (var a in assaults.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                if (_contracts.Count >= maxActive) break;
                if (a.Kind != BridgeOpKind.Siege && a.Kind != BridgeOpKind.Raid) continue;
                if (a.EffectiveMen < 15 || string.IsNullOrEmpty(a.TownNodeId)) continue;
                if (!nodeById.TryGetValue(a.TownNodeId, out var node)) continue;
                if (!node.Active || node.IsPlayerBase) continue;

                string id = $"kuo.break.{node.NodeId}.{a.Id}";
                if (_contracts.ContainsKey(id)) continue;

                bool involved = SafeIsPlayerNear(node.X, node.Z, cfg.ContractProximityRadius);
                string townName = string.IsNullOrWhiteSpace(node.Name) ? node.NodeId : node.Name;

                _contracts[id] = new WarContract(
                    Id: id,
                    Kind: WarContractKind.BreakAssault,
                    TownNodeId: node.NodeId,
                    TownName: townName,
                    DefenderFaction: node.HolderFaction,
                    AttackerFaction: a.Faction,
                    AssaultKey: a.Key,
                    StartDay: startDay,
                    ExpiryDay: expiryDay,
                    TargetFed: 0.0,
                    RewardCats: cfg.ContractAssaultRewardCats,
                    PlayerInvolved: involved);
                Stats.ContractsPosted++;
            }
        }

        // Priority 3: SupplyCrisis on ambushed or warring-nation non-besieged towns with Fed < 0.45.
        if (_contracts.Count < maxActive && nodes.Count > 0)
        {
            var warringFactions = new HashSet<string>(StringComparer.Ordinal);
            var warring = _kuo.GetWarringNations();
            for (int i = 0; i < warring.Count; i++)
            {
                foreach (var f in _kuo.GetFactionsForNation(warring[i]))
                    warringFactions.Add(f);
            }

            foreach (var node in nodes.OrderBy(x => x.NodeId, StringComparer.Ordinal))
            {
                if (_contracts.Count >= maxActive) break;
                if (string.IsNullOrEmpty(node.NodeId) || !node.Active || node.IsPlayerBase) continue;
                if (activeSiegeNodes.Contains(node.NodeId) || node.Besieged) continue;

                double fed = double.IsFinite(node.Fed) ? node.Fed : 1.0;
                if (fed >= 0.45) continue;
                if (!ambushedNodes.Contains(node.NodeId) && !warringFactions.Contains(node.HolderFaction)) continue;

                string id = $"kuo.supply.{node.NodeId}";
                if (_contracts.ContainsKey(id)) continue;

                bool involved = hasPlayerFiefdom || SafeIsPlayerNear(node.X, node.Z, cfg.ContractProximityRadius);
                string townName = string.IsNullOrWhiteSpace(node.Name) ? node.NodeId : node.Name;

                _contracts[id] = new WarContract(
                    Id: id,
                    Kind: WarContractKind.SupplyCrisis,
                    TownNodeId: node.NodeId,
                    TownName: townName,
                    DefenderFaction: node.HolderFaction,
                    AttackerFaction: "",
                    AssaultKey: "",
                    StartDay: startDay,
                    ExpiryDay: expiryDay,
                    TargetFed: 0.65,
                    RewardCats: cfg.ContractCrisisRewardCats,
                    PlayerInvolved: involved);
                Stats.ContractsPosted++;
            }
        }

        SyncContractsToWasteland();
    }

    void SyncContractsToWasteland()
    {
        if (_contracts.Count == 0 || !WastelandReady()) return;

        foreach (var c in _contracts.Values.OrderBy(x => x.Id, StringComparer.Ordinal))
        {
            string title = FormatContractTitle(c);
            string giver = string.IsNullOrWhiteSpace(c.DefenderFaction) ? "Garrison Command" : c.DefenderFaction;
            string objective = c.Kind switch
            {
                WarContractKind.SiegeRelief => $"Restore {c.TownName} food stores to {(int)Math.Round(c.TargetFed * 100)}% before day {c.ExpiryDay}.",
                WarContractKind.SupplyCrisis => $"Stabilise {c.TownName} food supply to {(int)Math.Round(c.TargetFed * 100)}% before day {c.ExpiryDay}.",
                WarContractKind.BreakAssault => string.IsNullOrWhiteSpace(c.AttackerFaction)
                    ? $"Help defend {c.TownName} until the assault breaks (by day {c.ExpiryDay})."
                    : $"Help defend {c.TownName} against {c.AttackerFaction} until broken (by day {c.ExpiryDay}).",
                _ => $"Assist {c.TownName} before day {c.ExpiryDay}.",
            };
            string reward = $"{c.RewardCats:N0}c + pardon";

            try
            {
                _wasteland!.PostJob(c.Id, title, giver, c.TownName, objective, reward, WastelandSource);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Stats.Errors++;
            }
        }
    }

    static string FormatContractTitle(WarContract c) => c.Kind switch
    {
        WarContractKind.SiegeRelief => $"Siege Relief: {c.TownName}",
        WarContractKind.SupplyCrisis => $"Supply Crisis: {c.TownName}",
        WarContractKind.BreakAssault => $"Break Assault: {c.TownName}",
        _ => $"War Contract: {c.TownName}",
    };

    public string Summary() =>
        $"KuoSupplyBridge: {(_kuo.IsBound ? "KUO ok" : "KUO missing")} | " +
        $"{(_supply.IsBound ? (_supply.HasDeepWorldHooks ? "SupplyLines ok (deep)" : "SupplyLines ok (public-api)") : "SupplyLines missing")} | " +
        $"steps={Stats.Steps}, tracked={_tracked.Count}, besieged={_besiegedByBridge.Count}, " +
        $"mob={Stats.MobilizationsCharged} ({Stats.MobilizationCatsSpent:0}c, {Stats.MobilizationGoodsSpent:0.0}g), " +
        $"siegeDrain={Stats.SiegeGoodsDrained:0.0}g, ambushes={Stats.AmbushDisruptions} ({Stats.AmbushGoodsDrained:0.0}g), " +
        $"raids={Stats.RaidsPlundered}, conquests={Stats.ConquestsApplied}, " +
        $"famineLoss={Stats.FamineAttritionMen:0.0}m, roadDecay={Stats.RoadDecaySteps}, " +
        $"twrReports={Stats.WastelandReports}, contracts={_contracts.Count} (+{Stats.ContractsCompleted}/{Stats.ContractCatsPaid}c), " +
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
        w.Write(_contracts.Count);
        foreach (var c in _contracts.Values.OrderBy(x => x.Id, StringComparer.Ordinal))
        {
            w.Write(c.Id);
            w.Write((byte)c.Kind);
            w.Write(c.TownNodeId);
            w.Write(c.TownName);
            w.Write(c.DefenderFaction);
            w.Write(c.AttackerFaction);
            w.Write(c.AssaultKey);
            w.Write(c.StartDay);
            w.Write(c.ExpiryDay);
            w.Write(c.TargetFed);
            w.Write(c.RewardCats);
            w.Write(c.PlayerInvolved);
        }
    }

    public void Read(Stream stream)
    {
        using var r = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        int ver = r.ReadInt32();
        if (ver != 1 && ver != 2 && ver != 3 && ver != SaveFormatVersion) return;

        _tracked.Clear();
        _besiegedByBridge.Clear();
        _lastTownPressure.Clear();
        _contracts.Clear();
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

        if (ver >= 4)
        {
            int contractCount = Math.Clamp(r.ReadInt32(), 0, 64);
            for (int i = 0; i < contractCount; i++)
            {
                var c = new WarContract(
                    Id: r.ReadString(),
                    Kind: (WarContractKind)r.ReadByte(),
                    TownNodeId: r.ReadString(),
                    TownName: r.ReadString(),
                    DefenderFaction: r.ReadString(),
                    AttackerFaction: r.ReadString(),
                    AssaultKey: r.ReadString(),
                    StartDay: r.ReadInt32(),
                    ExpiryDay: r.ReadInt32(),
                    TargetFed: r.ReadDouble(),
                    RewardCats: r.ReadInt32(),
                    PlayerInvolved: r.ReadBoolean());
                _contracts[c.Id] = c;
            }
        }

        _loadedFromSave = true;
        _initialized = false;
    }
}
