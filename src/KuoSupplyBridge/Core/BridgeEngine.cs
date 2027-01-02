using System.Text;

namespace KuoSupplyBridge.Core;

/// <summary>
/// Pure, deterministic bridge coordinator linking KUO: Standalone war events into Supply Lines economy mutations.
/// Safe to unit-test without MeitouClient, KUO, or Supply Lines loaded.
/// </summary>
public sealed class BridgeEngine
{
    public const int SaveFormatVersion = 8;
    public const string WastelandSource = "KuoSupplyBridge";

    readonly IKuoSource _kuo;
    readonly ISupplySink _supply;
    readonly IWastelandSink? _wasteland;
    readonly IPlayerContext? _player;
    readonly IServiceRecordSource? _serviceRecord;
    readonly IOpenArmsSource? _openArms;
    readonly Action<string> _log;

    readonly Dictionary<string, TrackedAssault> _tracked = new(StringComparer.Ordinal);
    readonly HashSet<string> _besiegedByBridge = new(StringComparer.Ordinal);
    readonly Dictionary<string, (int Points, int Day)> _lastTownPressure = new(StringComparer.Ordinal);
    readonly Dictionary<string, WarContract> _contracts = new(StringComparer.Ordinal);
    readonly HashSet<string> _knownActiveWars = new(StringComparer.Ordinal);

    // v0.4.0 zero-free-money participation tracking + in-game Mark for Sale queue
    readonly Dictionary<string, Dictionary<int, int>> _contractFoodDelivered = new(StringComparer.Ordinal);
    readonly Dictionary<string, HashSet<int>> _contractCombatClans = new(StringComparer.Ordinal);
    readonly Dictionary<string, (float X, float Z)> _lastContractCoords = new(StringComparer.Ordinal);
    readonly HashSet<ulong> _markedForSale = [];

    bool _initialized;
    bool _loadedFromSave;
    int _ledgerCursor;
    int _lastRaidsWon;
    int _lastAttritionDay = -1;
    int _lastAmbushes;
    long _lastSupplyGen = -1;

    // v0.3.0 / v0.3.1 state
    int _chronicleCursor;
    int _meritDay = -1;
    int _meritAwardedToday;
    readonly Dictionary<int, int> _meritAwardedTodayByFaction = [];
    int _lastOutlawNpcCheckDay = -1;
    int _lastBattleNumber;
    long _openArmsDay = -1;
    double _lastOpenArmsWorkHours;
    double _openArmsPendingHours;
    readonly Dictionary<string, double> _lastOpenArmsWorkHoursByTown = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, double> _openArmsPendingHoursByTown = new(StringComparer.OrdinalIgnoreCase);
    int _lastOpenArmsRebels;

    public BridgeStats Stats { get; } = new();
    public IReadOnlyDictionary<string, TrackedAssault> Tracked => _tracked;
    public IReadOnlySet<string> BesiegedByBridge => _besiegedByBridge;
    public IReadOnlyDictionary<string, WarContract> ActiveContracts => _contracts;
    public IReadOnlySet<string> KnownActiveWars => _knownActiveWars;
    public IReadOnlySet<ulong> MarkedForSale => _markedForSale;
    public IReadOnlyDictionary<string, Dictionary<int, int>> ContractFoodDelivered => _contractFoodDelivered;
    public IReadOnlyDictionary<string, HashSet<int>> ContractCombatClans => _contractCombatClans;
    public int LedgerCursor => _ledgerCursor;
    public int LastRaidsWon => _lastRaidsWon;
    public int LastAttritionDay => _lastAttritionDay;
    public int LastAmbushes => _lastAmbushes;
    public int ChronicleCursor => _chronicleCursor;
    public int MeritAwardedToday => _meritAwardedToday;
    public IReadOnlyDictionary<int, int> MeritAwardedTodayByFaction => _meritAwardedTodayByFaction;
    public int LastBattleNumber => _lastBattleNumber;

    public BridgeEngine(
        IKuoSource kuo,
        ISupplySink supply,
        Action<string>? log = null,
        IWastelandSink? wasteland = null,
        IPlayerContext? player = null,
        IServiceRecordSource? serviceRecord = null,
        IOpenArmsSource? openArms = null)
    {
        _kuo = kuo ?? throw new ArgumentNullException(nameof(kuo));
        _supply = supply ?? throw new ArgumentNullException(nameof(supply));
        _log = log ?? (_ => { });
        _wasteland = wasteland;
        _player = player;
        _serviceRecord = serviceRecord;
        _openArms = openArms;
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

    bool ServiceRecordReady()
    {
        if (_serviceRecord == null) return false;
        try
        {
            return _serviceRecord.TryBind() && _serviceRecord.IsBound && _serviceRecord.IsActive;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Stats.Errors++;
            return false;
        }
    }

    bool OpenArmsReady()
    {
        if (_openArms == null) return false;
        try
        {
            return _openArms.TryBind() && _openArms.IsBound && _openArms.IsActive;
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

    void SafeAddHeat(string townName, double amount, string reason)
    {
        if (!(amount > 0) || string.IsNullOrWhiteSpace(townName) || !WastelandReady()) return;
        try { _wasteland!.AddHeat(townName, amount, reason); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Stats.Errors++; }
    }

    void SafeMoment(string caption, string place, int weight)
    {
        if (string.IsNullOrWhiteSpace(caption) || !WastelandReady()) return;
        try { _wasteland!.Moment(caption, place ?? "", weight); }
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

    bool SafeAdjustRelation(string factionIdOrName, float delta)
    {
        if (_player == null || string.IsNullOrWhiteSpace(factionIdOrName) || delta == 0f) return false;
        try { return _player.AdjustFactionRelation(factionIdOrName, delta); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Stats.Errors++; return false; }
    }

    IReadOnlyList<int> SafeGetNearbyPlayerFactions(float x, float z, double radius)
    {
        if (_player == null) return [];
        try { return _player.GetNearbyPlayerFactions(x, z, radius); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Stats.Errors++; return []; }
    }

    bool SafePayCatsToFaction(int factionIndex, long cats)
    {
        if (_player == null || cats <= 0) return false;
        try { return _player.PayCatsToFaction(factionIndex, cats); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Stats.Errors++; return false; }
    }

    bool SafeAdjustRelationForFaction(int factionIndex, string factionIdOrName, float delta)
    {
        if (_player == null || string.IsNullOrWhiteSpace(factionIdOrName) || delta == 0f) return false;
        try { return _player.AdjustFactionRelationForFaction(factionIndex, factionIdOrName, delta); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Stats.Errors++; return false; }
    }

    int SafeResolveFactionIndex(string factionIdOrName)
    {
        if (_player == null || string.IsNullOrWhiteSpace(factionIdOrName)) return -1;
        try { return _player.ResolveFactionIndex(factionIdOrName); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Stats.Errors++; return -1; }
    }

    static IReadOnlyList<int>? MergeFactions(IReadOnlyList<int>? existing, params IEnumerable<int>[] additions)
    {
        SortedSet<int>? set = null;
        if (existing is { Count: > 0 })
        {
            set = new SortedSet<int>(existing);
        }
        foreach (var src in additions)
        {
            foreach (int id in src)
            {
                if (set is null) set = [];
                set.Add(id);
            }
        }
        if (set is null || set.Count == 0) return existing;
        if (existing is not null && existing.Count == set.Count && existing.SequenceEqual(set))
            return existing;
        return [.. set];
    }

    static string WarPairKey(string a, string b) =>
        string.Compare(a, b, StringComparison.Ordinal) <= 0 ? $"{a}|{b}" : $"{b}|{a}";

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

                    _knownActiveWars.Clear();
                    foreach (var w in SafeGetActiveWars())
                        _knownActiveWars.Add(WarPairKey(w.NationA, w.NationB));

                    _chronicleCursor = SafeGetChronicleNews().Count;

                    if (ServiceRecordReady())
                    {
                        var battles = SafeGetBattles();
                        _lastBattleNumber = battles.Count > 0 ? battles.Max(b => b.Number) : 0;
                    }

                    if (OpenArmsReady())
                    {
                        var oa = SafeReadOpenArms(currentDay);
                        if (oa != null)
                        {
                            _openArmsDay = oa.Day;
                            _lastOpenArmsWorkHours = oa.TotalWorkHoursToday;
                            _lastOpenArmsRebels = oa.ActiveRebels;
                        }
                    }
                }
                else
                {
                    // Guard against truncated ledger/news after rollback/import
                    if (_ledgerCursor > ledger.Count) _ledgerCursor = ledger.Count;
                    if (_lastRaidsWon > raidsWon) _lastRaidsWon = raidsWon;
                    if (_lastAmbushes > ambushes) _lastAmbushes = ambushes;
                    var existingNews = SafeGetChronicleNews();
                    if (_chronicleCursor > existingNews.Count) _chronicleCursor = existingNews.Count;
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

                // Re-post any contracts loaded from a v4/v5 save straight into TWR's Jobs tab.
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

            var nodes = _supply.GetNodes();

            // 5. KUO Diplomacy & leader deaths/captures (closes stale war contracts on peace)
            HandleDiplomacyAndLeaders(cfg, nodes);

            // 6. TWR Outlaw Camps <-> Supply Lines road risk + NPC strikes
            var outlaws = cfg.OutlawCampLoop ? SafeGetOutlaws() : [];
            var npcStruckOutlaws = HandleOutlawCamps(cfg, currentDay, nodes, assaults, outlaws);

            // 7. Dynamic wartime & outlaw camp contracts (TWR Jobs tab with anti-AFK, Career Merit & retaliation)
            UpdateDynamicContracts(cfg, currentDay, nodes, assaults, activeSiegeNodes, ambushedNodes, conqueredNodes, endedLostAssaultKeys, outlaws, npcStruckOutlaws);

            // 8. PZA Service Record major battle wins -> TWR Moments + road clearing + light KUO attrition
            HandleServiceRecordBattles(cfg, nodes);

            // 9. Open Arms slave work hours -> Supply Lines labour + rebellions -> TWR Squad History
            HandleOpenArms(cfg, currentDay, nodes);

            // 10. Daily supply/war upkeep & exhaustion (once per game day)
            if (currentDay > 0 && currentDay != _lastAttritionDay &&
                (cfg.FamineWarExhaustion || cfg.WartimeDailySupplyDrain || cfg.LowProsperityWarExhaustion))
            {
                _lastAttritionDay = currentDay;
                if (cfg.FamineWarExhaustion) ApplyDailyFamineAttrition(cfg);
                if (cfg.WartimeDailySupplyDrain) ApplyDailyWartimeDrain(cfg);
                if (cfg.LowProsperityWarExhaustion) ApplyDailyLowProsperityAttrition(cfg);
            }

            Stats.Steps++;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Stats.Errors++;
            _log($"step error (continuing fail-closed): {ex.GetType().Name}: {ex.Message}");
        }
    }

    IReadOnlyList<WarPairSnapshot> SafeGetActiveWars()
    {
        try { return _kuo.GetActiveWars(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Stats.Errors++; return []; }
    }

    IReadOnlyList<ChronicleNewsSnapshot> SafeGetChronicleNews()
    {
        try { return _kuo.GetChronicleNews(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Stats.Errors++; return []; }
    }

    IReadOnlyList<OutlawCampSnapshot> SafeGetOutlaws()
    {
        if (!WastelandReady()) return [];
        try { return _wasteland!.GetOutlaws(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Stats.Errors++; return []; }
    }

    IReadOnlyList<BattleReportSnapshot> SafeGetBattles()
    {
        if (!ServiceRecordReady()) return [];
        try { return _serviceRecord!.GetBattles(0); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Stats.Errors++; return []; }
    }

    OpenArmsSnapshot? SafeReadOpenArms(long currentDay)
    {
        if (!OpenArmsReady()) return null;
        try { return _openArms!.ReadSnapshot(currentDay); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Stats.Errors++; return null; }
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
            double matsDrain = Math.Round(cfg.AmbushMaterialsDrain * hits, 3);
            double drained = 0;
            if (foodDrain > 0 && _supply.TryConsume(p.TownNodeId, "food", foodDrain, "kuo_ambush"))
                drained += foodDrain;
            if (armsDrain > 0 && _supply.TryConsume(p.TownNodeId, "arms", armsDrain, "kuo_ambush"))
                drained += armsDrain;
            if (matsDrain > 0 && _supply.TryConsume(p.TownNodeId, "materials", matsDrain, "kuo_ambush"))
                drained += matsDrain;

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

    double DrainGoodAllowPartial(string nodeId, string good, double amount, string reason)
    {
        if (amount <= 0) return 0;
        if (_supply.TryConsume(nodeId, good, amount, reason))
            return amount;
        double removed = _supply.RemoveStock(nodeId, good, amount);
        return removed > 0 ? removed : 0;
    }

    void ApplyDailyWartimeDrain(BridgeConfigSnapshot cfg)
    {
        if (cfg.WartimeDailyArmsDrain <= 0 && cfg.WartimeDailyMaterialsDrain <= 0 && cfg.WartimeDailyIronDrain <= 0)
            return;

        var warring = _kuo.GetWarringNations();
        if (warring.Count == 0) return;

        var nodes = _supply.GetNodes();
        if (nodes.Count == 0) return;

        foreach (var nation in warring)
        {
            var factions = _kuo.GetFactionsForNation(nation);
            if (factions.Count == 0) continue;

            double nationDrained = 0;
            string sampleNode = "";
            string sampleFaction = "";

            for (int i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                if (!n.Active || n.IsPlayerBase || !factions.Contains(n.HolderFaction)) continue;

                if (string.IsNullOrEmpty(sampleNode))
                {
                    sampleNode = n.NodeId;
                    sampleFaction = n.HolderFaction;
                }

                nationDrained += DrainGoodAllowPartial(n.NodeId, "arms", cfg.WartimeDailyArmsDrain, "kuo_wartime_upkeep");
                nationDrained += DrainGoodAllowPartial(n.NodeId, "materials", cfg.WartimeDailyMaterialsDrain, "kuo_wartime_upkeep");
                nationDrained += DrainGoodAllowPartial(n.NodeId, "iron", cfg.WartimeDailyIronDrain, "kuo_wartime_upkeep");
            }

            if (nationDrained <= 0) continue;

            Stats.WartimeDailyDrainTicks++;
            Stats.WartimeDailyGoodsDrained += nationDrained;
            if (cfg.LogEventsToLedger && _supply.RecordEvent("kuo_wartime_upkeep", sampleNode, "", sampleFaction, "arms", nationDrained))
                Stats.LedgerEventsEmitted++;
        }
    }

    void ApplyDailyLowProsperityAttrition(BridgeConfigSnapshot cfg)
    {
        if (cfg.LowProsperityMaxMenPerDay <= 0 || cfg.LowProsperityAttritionThreshold <= 0) return;

        var warring = _kuo.GetWarringNations();
        if (warring.Count == 0) return;

        var nodes = _supply.GetNodes();
        if (nodes.Count == 0) return;

        foreach (var nation in warring)
        {
            var factions = _kuo.GetFactionsForNation(nation);
            if (factions.Count == 0) continue;

            double prospSum = 0;
            int count = 0;
            double minProsp = double.MaxValue;
            string minProspNode = "";
            string minProspFaction = "";

            for (int i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                if (!n.Active || n.IsPlayerBase || !factions.Contains(n.HolderFaction)) continue;

                double prosp = Math.Clamp(double.IsFinite(n.ProsperityScore) ? n.ProsperityScore : 0.5, 0.0, 1.25);
                prospSum += prosp;
                count++;
                if (prosp < minProsp)
                {
                    minProsp = prosp;
                    minProspNode = n.NodeId;
                    minProspFaction = n.HolderFaction;
                }
            }

            if (count == 0) continue;
            double avgProsp = prospSum / count;
            if (avgProsp >= cfg.LowProsperityAttritionThreshold) continue;

            double severity = Math.Clamp((cfg.LowProsperityAttritionThreshold - avgProsp) / cfg.LowProsperityAttritionThreshold, 0.0, 1.0);
            double wantMen = Math.Round(cfg.LowProsperityMaxMenPerDay * severity, 2);
            if (wantMen <= 0) continue;

            double applied = _kuo.ApplyNationAttrition(nation, wantMen);
            if (applied <= 0) continue;

            Stats.LowProsperityAttritionTicks++;
            Stats.LowProsperityAttritionMen += applied;
            if (cfg.LogEventsToLedger && _supply.RecordEvent("kuo_supply_attrition", minProspNode, "", minProspFaction, "arms", applied))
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
                sum += 0.55 * fed + 0.45 * prosp;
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

            double matsCost = men * cfg.MobilizationMaterialsPerMan * scale;
            if (matsCost > 0 && _supply.TryConsume(stagingNode, "materials", matsCost, "kuo_mobilize"))
                Stats.MobilizationGoodsSpent += matsCost;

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
        double matsDrain = Math.Round(Math.Clamp(men * 0.01, 0.10, 2.0) * mult, 3);
        double medsDrain = Math.Round(Math.Clamp(men * 0.005, 0.05, 1.0) * mult, 3);

        double drained = 0;
        if (_supply.TryConsume(a.TownNodeId, "food", foodDrain, "kuo_siege")) drained += foodDrain;
        if (_supply.TryConsume(a.TownNodeId, "arms", armsDrain, "kuo_siege")) drained += armsDrain;
        if (_supply.TryConsume(a.TownNodeId, "materials", matsDrain, "kuo_siege")) drained += matsDrain;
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

    void HandleDiplomacyAndLeaders(BridgeConfigSnapshot cfg, IReadOnlyList<SupplyNodeSnapshot> nodes)
    {
        if (!cfg.BridgeDiplomacyAndLeaders) return;

        var activeWars = SafeGetActiveWars();
        var currentKeys = new HashSet<string>(StringComparer.Ordinal);
        var pairByKey = new Dictionary<string, WarPairSnapshot>(StringComparer.Ordinal);
        for (int i = 0; i < activeWars.Count; i++)
        {
            var w = activeWars[i];
            if (string.IsNullOrEmpty(w.NationA) || string.IsNullOrEmpty(w.NationB)) continue;
            string key = WarPairKey(w.NationA, w.NationB);
            currentKeys.Add(key);
            pairByKey[key] = w;
        }

        // New war declarations
        foreach (var kv in pairByKey)
        {
            if (_knownActiveWars.Contains(kv.Key)) continue;
            _knownActiveWars.Add(kv.Key);

            var facsA = _kuo.GetFactionsForNation(kv.Value.NationA);
            var facsB = _kuo.GetFactionsForNation(kv.Value.NationB);
            string nodeId = "";
            for (int i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                if (!n.Active || n.IsPlayerBase) continue;
                if (facsA.Contains(n.HolderFaction) || facsB.Contains(n.HolderFaction))
                {
                    if (string.IsNullOrEmpty(nodeId)) nodeId = n.NodeId;
                    _supply.BumpRoadRisk(n.NodeId, targetMin: 1, cap: 3);
                }
            }
            if (!string.IsNullOrEmpty(nodeId))
                ReportWasteland(cfg, nodeId, "war-declared", "", $"War broke out between {kv.Value.NationA} and {kv.Value.NationB}.", 95);
            Stats.DiplomacyEvents++;
        }

        // Ended wars (peace / truce signed) -> headline, road relief & auto-cancel stale contracts between those two nations
        var endedKeys = _knownActiveWars.Where(k => !currentKeys.Contains(k)).ToList();
        foreach (var key in endedKeys)
        {
            _knownActiveWars.Remove(key);
            var parts = key.Split('|');
            if (parts.Length != 2) continue;
            string nationA = parts[0];
            string nationB = parts[1];

            var facsA = _kuo.GetFactionsForNation(nationA);
            var facsB = _kuo.GetFactionsForNation(nationB);
            string nodeId = "";
            for (int i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                if (!n.Active || n.IsPlayerBase) continue;
                if (facsA.Contains(n.HolderFaction) || facsB.Contains(n.HolderFaction))
                {
                    if (string.IsNullOrEmpty(nodeId)) nodeId = n.NodeId;
                    _supply.CalmRoadRisk(n.NodeId, 1);
                }
            }
            if (!string.IsNullOrEmpty(nodeId))
                ReportWasteland(cfg, nodeId, "truce-signed", "", $"A truce holds between {nationA} and {nationB}.", 85);

            // Auto-close stale war contracts between these two nations (no payout)
            var stale = _contracts.Values
                .Where(c => c.Kind != WarContractKind.ClearOutlawCamp &&
                            ((facsA.Contains(c.DefenderFaction) && facsB.Contains(c.AttackerFaction)) ||
                             (facsB.Contains(c.DefenderFaction) && facsA.Contains(c.AttackerFaction))))
                .ToList();
            foreach (var c in stale)
            {
                SafeCloseJob(c.Id);
                _contracts.Remove(c.Id);
                Stats.ContractsExpired++;
            }

            Stats.DiplomacyEvents++;
        }

        // Leader deaths (Kind=1) and captures (Kind=2) from KUO Chronicle
        var news = SafeGetChronicleNews();
        if (_chronicleCursor > news.Count) _chronicleCursor = news.Count;
        for (int i = _chronicleCursor; i < news.Count; i++)
        {
            var item = news[i];
            if (item.Kind == 1 || item.Kind == 2)
            {
                string nodeId = !string.IsNullOrEmpty(item.SiteNodeId)
                    ? item.SiteNodeId
                    : nodes.FirstOrDefault(n => n.Active && !n.IsPlayerBase)?.NodeId ?? "";
                if (!string.IsNullOrEmpty(nodeId))
                    ReportWasteland(cfg, nodeId, "warlord-fell", "", item.Text, 85);
                Stats.DiplomacyEvents++;
            }
        }
        _chronicleCursor = news.Count;
    }

    static SupplyNodeSnapshot? FindNearestTown(IReadOnlyList<SupplyNodeSnapshot> nodes, float x, float z, double maxRadius)
    {
        SupplyNodeSnapshot? best = null;
        double bestDist2 = maxRadius * maxRadius;
        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            if (!n.Active || n.IsPlayerBase) continue;
            double dx = n.X - x;
            double dz = n.Z - z;
            double d2 = dx * dx + dz * dz;
            if (d2 <= bestDist2)
            {
                bestDist2 = d2;
                best = n;
            }
        }
        return best;
    }

    static bool IsOutlawCampActive(OutlawCampSnapshot o) =>
        o.HasCamp &&
        (string.Equals(o.Status, "alive", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(o.Status, "succeeded", StringComparison.OrdinalIgnoreCase)) &&
        (string.Equals(o.Mood, "raiding", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(o.Mood, "gathering", StringComparison.OrdinalIgnoreCase));

    HashSet<string> HandleOutlawCamps(
        BridgeConfigSnapshot cfg,
        int currentDay,
        IReadOnlyList<SupplyNodeSnapshot> nodes,
        IReadOnlyList<AssaultSnapshot> assaults,
        IReadOnlyList<OutlawCampSnapshot> outlaws)
    {
        var npcStruck = new HashSet<string>(StringComparer.Ordinal);
        if (!cfg.OutlawCampLoop || outlaws.Count == 0 || nodes.Count == 0) return npcStruck;

        bool canTryNpcStrike = cfg.OutlawNpcStrikes && currentDay > 0 && currentDay != _lastOutlawNpcCheckDay && WastelandReady();
        bool struckOneToday = false;

        foreach (var o in outlaws.OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            if (!IsOutlawCampActive(o)) continue;
            var nearTown = FindNearestTown(nodes, o.CampX, o.CampZ, 2500.0);
            if (nearTown == null) continue;

            _supply.BumpRoadRisk(nearTown.NodeId, targetMin: 1, cap: 4);
            Stats.OutlawRoadBumps++;

            if (!canTryNpcStrike || struckOneToday || !o.Known) continue;

            double fed = double.IsFinite(nearTown.Fed) ? nearTown.Fed : 1.0;
            bool healthyGarrison = !nearTown.Besieged && nearTown.Guards >= 12 && fed >= 0.65;
            bool nearAssault = assaults.Any(a => string.Equals(a.TownNodeId, nearTown.NodeId, StringComparison.Ordinal));
            if (!healthyGarrison && !nearAssault) continue;

            string answer;
            try { answer = _wasteland!.StrikeAnswer(o.Name); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Stats.Errors++; continue; }
            if (!string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase)) continue;

            string townName = string.IsNullOrWhiteSpace(nearTown.Name) ? nearTown.NodeId : nearTown.Name;
            string striker = nearAssault ? "KUO patrol" : $"{townName} garrison";
            bool ok;
            try { ok = _wasteland!.HideoutStruck(o.Name, striker, bloodied: true, WastelandSource); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Stats.Errors++; continue; }

            if (!ok) continue;

            struckOneToday = true;
            _lastOutlawNpcCheckDay = currentDay;
            npcStruck.Add(o.Name);
            _supply.CalmRoadRisk(nearTown.NodeId, 2);

            if (cfg.LogEventsToLedger && _supply.RecordEvent("kuo_npc_cleared_camp", nearTown.NodeId, "", nearTown.HolderFaction, "arms", 0))
                Stats.LedgerEventsEmitted++;

            ReportWasteland(cfg, nearTown.NodeId, "warlord-fell", nearTown.HolderFaction, $"{striker} raided {o.Name}'s camp and reopened the road.", 60);

            string jobId = $"kuo.outlaw.{o.Name}";
            if (_contracts.Remove(jobId))
                SafeCloseJob(jobId);

            Stats.OutlawNpcStrikes++;
            Stats.OutlawCampsCleared++;
        }

        if (canTryNpcStrike && !struckOneToday)
            _lastOutlawNpcCheckDay = currentDay;

        return npcStruck;
    }

    void HandleServiceRecordBattles(BridgeConfigSnapshot cfg, IReadOnlyList<SupplyNodeSnapshot> nodes)
    {
        if (!cfg.BridgeServiceRecord || !ServiceRecordReady()) return;

        var battles = SafeGetBattles();
        if (battles.Count == 0) return;

        foreach (var b in battles.OrderBy(x => x.Number))
        {
            if (b.Number <= _lastBattleNumber) continue;
            _lastBattleNumber = b.Number;

            bool isWin = string.Equals(b.Outcome, "broken", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(b.Outcome, "beaten-off", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(b.Outcome, "hard-win", StringComparison.OrdinalIgnoreCase);
            if (!isWin || b.EnemyDown < 8) continue;

            string caption = string.IsNullOrWhiteSpace(b.Title)
                ? $"Won against {b.Enemy} ({b.EnemyDown} downed)"
                : b.Title;
            SafeMoment(caption, b.Place, Math.Clamp(55 + b.EnemyDown * 2, 60, 95));

            if (!string.IsNullOrWhiteSpace(b.Place))
            {
                var node = nodes.FirstOrDefault(n =>
                    n.Active && string.Equals(n.Name, b.Place, StringComparison.OrdinalIgnoreCase));
                if (node != null)
                {
                    int calm = b.EnemyDown >= 15 ? 2 : 1;
                    _supply.CalmRoadRisk(node.NodeId, calm);
                    if (cfg.LogEventsToLedger && _supply.RecordEvent("kuo_road_cleared", node.NodeId, "", node.HolderFaction, "arms", b.EnemyDown))
                        Stats.LedgerEventsEmitted++;
                }
            }

            if (!string.IsNullOrWhiteSpace(b.Enemy))
            {
                string? nation = null;
                try { nation = _kuo.FindNationForFaction(b.Enemy); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { Stats.Errors++; }
                if (!string.IsNullOrEmpty(nation) && _kuo.GetWarringNations().Contains(nation))
                {
                    double loss = Math.Clamp(Math.Round(b.EnemyDown * 0.25, 2), 1.0, 5.0);
                    _kuo.ApplyNationAttrition(nation, loss);
                }
            }

            Stats.ServiceRecordBattles++;
        }
    }

    void HandleOpenArms(BridgeConfigSnapshot cfg, int currentDay, IReadOnlyList<SupplyNodeSnapshot> nodes)
    {
        if (!cfg.BridgeOpenArms || !OpenArmsReady()) return;

        var snap = SafeReadOpenArms(currentDay);
        if (snap == null) return;

        if (_openArmsDay != snap.Day)
        {
            _openArmsDay = snap.Day;
            _lastOpenArmsWorkHours = 0;
            _lastOpenArmsWorkHoursByTown.Clear();
        }

        if (snap.WorkHoursByTown is { Count: > 0 } byTown)
        {
            foreach (var (townKey, totalHours) in byTown.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (!double.IsFinite(totalHours) || totalHours < 0) continue;
                double prev = _lastOpenArmsWorkHoursByTown.GetValueOrDefault(townKey);
                double delta = totalHours - prev;
                _lastOpenArmsWorkHoursByTown[townKey] = totalHours;
                if (delta <= 0 || !double.IsFinite(delta)) continue;

                double pending = _openArmsPendingHoursByTown.GetValueOrDefault(townKey) + delta;
                if (pending >= 8.0)
                {
                    double units = Math.Min(4.0, Math.Floor(pending / 8.0));
                    pending -= units * 8.0;

                    var targetNode = SelectOpenArmsTargetNode(nodes, townKey);
                    if (targetNode != null)
                    {
                        double added = _supply.AddStock(targetNode.NodeId, "labour", units);
                        if (added > 0) Stats.OpenArmsLabourUnits += added;
                    }
                }
                _openArmsPendingHoursByTown[townKey] = pending;
            }
            _lastOpenArmsWorkHours = snap.TotalWorkHoursToday;
        }
        else
        {
            double delta = snap.TotalWorkHoursToday - _lastOpenArmsWorkHours;
            if (delta > 0 && double.IsFinite(delta))
            {
                _openArmsPendingHours += delta;
                if (_openArmsPendingHours >= 8.0)
                {
                    double units = Math.Min(4.0, Math.Floor(_openArmsPendingHours / 8.0));
                    _openArmsPendingHours -= units * 8.0;

                    var targetNode = SelectOpenArmsTargetNode(nodes, townKey: null);
                    if (targetNode != null)
                    {
                        double added = _supply.AddStock(targetNode.NodeId, "labour", units);
                        if (added > 0) Stats.OpenArmsLabourUnits += added;
                    }
                }
            }
            _lastOpenArmsWorkHours = snap.TotalWorkHoursToday;
        }

        if (snap.ActiveRebels > _lastOpenArmsRebels && snap.ActiveRebels >= 2)
        {
            SafeNote($"Slave rebellion broke out ({snap.ActiveRebels} rebels rising).");
            Stats.OpenArmsRebellions++;
        }
        _lastOpenArmsRebels = snap.ActiveRebels;
    }

    internal static SupplyNodeSnapshot? SelectOpenArmsTargetNode(
        IReadOnlyList<SupplyNodeSnapshot> nodes,
        string? townKey)
    {
        static bool IsFiefdomCounted(SupplyNodeSnapshot n) =>
            string.Equals(n.CountedFrom, "fiefdom", StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(townKey))
        {
            static bool MatchesKey(SupplyNodeSnapshot n, string key) =>
                string.Equals(n.NodeId, key, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(n.NodeId, $"town:{key}", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(n.Name, key, StringComparison.OrdinalIgnoreCase);

            var exactNonCounted = nodes.FirstOrDefault(n => n.Active && !IsFiefdomCounted(n) && MatchesKey(n, townKey));
            if (exactNonCounted != null) return exactNonCounted;
        }

        // Prefer non-counted player bases (SupplyWorld.AddStock returns 0 on Counted != null nodes).
        var nonCountedBase = nodes.FirstOrDefault(n => n.Active && n.IsPlayerBase && !IsFiefdomCounted(n));
        if (nonCountedBase != null) return nonCountedBase;

        if (!string.IsNullOrWhiteSpace(townKey))
        {
            var exactCounted = nodes.FirstOrDefault(n =>
                n.Active &&
                (string.Equals(n.NodeId, townKey, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(n.NodeId, $"town:{townKey}", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(n.Name, townKey, StringComparison.OrdinalIgnoreCase)));
            if (exactCounted != null) return exactCounted;
        }

        return nodes.FirstOrDefault(n => n.Active && IsFiefdomCounted(n))
               ?? nodes.FirstOrDefault(n => n.Active);
    }

    void AwardCappedCareerMerit(BridgeConfigSnapshot cfg, int currentDay, WarContract c, IReadOnlyList<int> recipients)
    {
        if (!cfg.AwardCareerMerit || cfg.CareerMeritDailyCap <= 0 || recipients.Count == 0) return;

        if (currentDay > 0 && currentDay != _meritDay)
        {
            _meritDay = currentDay;
            _meritAwardedToday = 0;
            _meritAwardedTodayByFaction.Clear();
        }

        string? nation = null;
        try { nation = _kuo.FindNationForFaction(c.DefenderFaction); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Stats.Errors++; return; }
        if (string.IsNullOrEmpty(nation)) return;

        int want = c.Kind == WarContractKind.BreakAssault ? cfg.CareerMeritBreakAssault : cfg.CareerMeritSupply;
        if (want <= 0) return;

        string reason = $"for {FormatContractTitle(c)}";
        foreach (int fIdx in recipients)
        {
            int used = _meritAwardedTodayByFaction.GetValueOrDefault(fIdx);
            int remaining = Math.Max(0, cfg.CareerMeritDailyCap - used);
            int grant = Math.Min(want, remaining);
            if (grant <= 0) continue;

            try
            {
                int applied = fIdx >= 0
                    ? _kuo.AwardCareerMeritForFaction(fIdx, nation, grant, reason)
                    : _kuo.AwardCareerMerit(nation, grant, reason);
                if (applied > 0)
                {
                    _meritAwardedTodayByFaction[fIdx] = used + applied;
                    _meritAwardedToday = Math.Max(_meritAwardedToday, used + applied);
                    Stats.CareerMeritAwarded += applied;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Stats.Errors++;
            }
        }
    }

    void ApplyAttackerRetaliation(BridgeConfigSnapshot cfg, WarContract c, IReadOnlyList<SupplyNodeSnapshot> nodes, IReadOnlyList<int> recipients)
    {
        if (!cfg.ContractAttackerRetaliation || c.Kind == WarContractKind.ClearOutlawCamp || recipients.Count == 0) return;
        if (string.IsNullOrWhiteSpace(c.AttackerFaction)) return;

        double heat = c.Kind == WarContractKind.BreakAssault ? cfg.BreakAssaultEnemyHeat : cfg.SupplyEnemyHeat;
        double rel = c.Kind == WarContractKind.BreakAssault ? cfg.BreakAssaultEnemyRelation : cfg.SupplyEnemyRelation;

        if (heat > 0)
        {
            string attackerTown = nodes.FirstOrDefault(n =>
                                      n.Active && !n.IsPlayerBase &&
                                      string.Equals(n.HolderFaction, c.AttackerFaction, StringComparison.OrdinalIgnoreCase))?.Name
                                  ?? c.TownName;
            if (!string.IsNullOrWhiteSpace(attackerTown))
                SafeAddHeat(attackerTown, heat, "aided enemy in war");
        }

        if (rel < 0)
        {
            foreach (int fIdx in recipients)
            {
                if (fIdx >= 0) SafeAdjustRelationForFaction(fIdx, c.AttackerFaction, (float)rel);
                else SafeAdjustRelation(c.AttackerFaction, (float)rel);
            }
        }

        if (heat > 0 || rel < 0)
            Stats.RetaliationsApplied++;
    }

    void UpdateDynamicContracts(
        BridgeConfigSnapshot cfg,
        int currentDay,
        IReadOnlyList<SupplyNodeSnapshot> nodes,
        IReadOnlyList<AssaultSnapshot> assaults,
        HashSet<string> activeSiegeNodes,
        HashSet<string> ambushedNodes,
        HashSet<string> conqueredNodes,
        HashSet<string> endedLostAssaultKeys,
        IReadOnlyList<OutlawCampSnapshot> outlaws,
        HashSet<string> npcStruckOutlaws)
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

        var nodeById = new Dictionary<string, SupplyNodeSnapshot>(nodes.Count, StringComparer.Ordinal);
        bool hasPlayerFiefdom = false;
        var fiefdomOwnerFactions = new SortedSet<int>();

        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            if (string.IsNullOrEmpty(n.NodeId)) continue;
            nodeById[n.NodeId] = n;
            if (n.Active && (n.IsPlayerBase || string.Equals(n.CountedFrom, "fiefdom", StringComparison.OrdinalIgnoreCase)))
            {
                hasPlayerFiefdom = true;
                int ownerIdx = SafeResolveFactionIndex(n.HolderFaction);
                fiefdomOwnerFactions.Add(ownerIdx >= 0 ? ownerIdx : -1);
            }
        }

        var assaultByKey = new Dictionary<string, AssaultSnapshot>(assaults.Count, StringComparer.Ordinal);
        for (int i = 0; i < assaults.Count; i++)
            assaultByKey[assaults[i].Key] = assaults[i];

        var outlawByName = new Dictionary<string, OutlawCampSnapshot>(outlaws.Count, StringComparer.Ordinal);
        for (int i = 0; i < outlaws.Count; i++)
            outlawByName[outlaws[i].Name] = outlaws[i];

        // Evaluate active contracts (per-clan involvement tracking, completion, expiry/cancellation).
        if (_contracts.Count > 0)
        {
            var existing = _contracts.Values.OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
            for (int i = 0; i < existing.Count; i++)
            {
                var c = existing[i];
                nodeById.TryGetValue(c.TownNodeId, out var node);

                if (node != null)
                    _lastContractCoords[c.Id] = (node.X, node.Z);
                if (c.Kind == WarContractKind.ClearOutlawCamp && outlawByName.TryGetValue(c.AssaultKey, out var ocCamp))
                    _lastContractCoords[c.Id] = (ocCamp.CampX, ocCamp.CampZ);

                if (!cfg.RequireActiveParticipation)
                {
                    var nearTownFactions = node != null
                        ? SafeGetNearbyPlayerFactions(node.X, node.Z, cfg.ContractProximityRadius)
                        : [];
                    var nearCampFactions = c.Kind == WarContractKind.ClearOutlawCamp &&
                                           outlawByName.TryGetValue(c.AssaultKey, out var oc)
                        ? SafeGetNearbyPlayerFactions(oc.CampX, oc.CampZ, cfg.ContractProximityRadius)
                        : [];

                    IReadOnlyList<int>? participants = c.Kind switch
                    {
                        WarContractKind.BreakAssault => MergeFactions(c.ParticipatingFactions, nearTownFactions),
                        WarContractKind.ClearOutlawCamp => MergeFactions(c.ParticipatingFactions, nearTownFactions, nearCampFactions),
                        _ => hasPlayerFiefdom
                            ? MergeFactions(c.ParticipatingFactions, nearTownFactions, fiefdomOwnerFactions)
                            : MergeFactions(c.ParticipatingFactions, nearTownFactions),
                    };
                    bool involved = c.PlayerInvolved || (participants is { Count: > 0 });
                    if (involved != c.PlayerInvolved || !ReferenceEquals(participants, c.ParticipatingFactions))
                    {
                        c = c with { PlayerInvolved = involved, ParticipatingFactions = participants };
                        _contracts[c.Id] = c;
                    }
                }
                else
                {
                    var earned = GetActiveParticipants(cfg, c);
                    bool involved = earned.Count > 0;
                    if (involved != c.PlayerInvolved ||
                        !ListsEqual(c.ParticipatingFactions, earned))
                    {
                        c = c with { PlayerInvolved = involved, ParticipatingFactions = earned.Count > 0 ? earned : null };
                        _contracts[c.Id] = c;
                    }
                }

                // Expiry / invalidation
                if ((currentDay > 0 && currentDay > c.ExpiryDay) ||
                    (c.Kind != WarContractKind.ClearOutlawCamp && conqueredNodes.Contains(c.TownNodeId)) ||
                    node == null ||
                    !node.Active)
                {
                    SafeCloseJob(c.Id);
                    _contracts.Remove(c.Id);
                    ClearContractTracking(c.Id);
                    Stats.ContractsExpired++;
                    continue;
                }

                double fed = double.IsFinite(node.Fed) ? node.Fed : 1.0;
                bool completed;
                if (c.Kind == WarContractKind.ClearOutlawCamp)
                {
                    if (!outlawByName.TryGetValue(c.AssaultKey, out var curOutlaw))
                    {
                        completed = true;
                    }
                    else
                    {
                        string st = curOutlaw.Status ?? "";
                        string md = curOutlaw.Mood ?? "";
                        completed = !curOutlaw.HasCamp ||
                                    string.Equals(st, "dead", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(st, "jailed", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(st, "enslaved", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(st, "joined", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(md, "lying-low", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(md, "wounded", StringComparison.OrdinalIgnoreCase);
                    }
                }
                else
                {
                    completed = c.Kind switch
                    {
                        WarContractKind.SiegeRelief => fed >= c.TargetFed,
                        WarContractKind.SupplyCrisis => fed >= c.TargetFed,
                        WarContractKind.BreakAssault => !assaultByKey.ContainsKey(c.AssaultKey) && !endedLostAssaultKeys.Contains(c.AssaultKey),
                        _ => false,
                    };
                }

                if (!completed) continue;

                SafeCloseJob(c.Id);
                _contracts.Remove(c.Id);

                IReadOnlyList<int> recipients = cfg.RequireActiveParticipation
                    ? GetActiveParticipants(cfg, c)
                    : (c.ParticipatingFactions is { Count: > 0 } pf
                        ? pf
                        : (c.PlayerInvolved ? [-1] : []));
                ClearContractTracking(c.Id);

                if (c.Kind == WarContractKind.ClearOutlawCamp && npcStruckOutlaws.Contains(c.AssaultKey))
                    continue; // NPC garrison already struck it this tick; no player payout.

                if (c.Kind == WarContractKind.ClearOutlawCamp)
                {
                    _supply.CalmRoadRisk(c.TownNodeId, 2);
                    if (cfg.LogEventsToLedger && _supply.RecordEvent("kuo_outlaw_cleared", c.TownNodeId, "", c.DefenderFaction, "arms", c.RewardCats))
                        Stats.LedgerEventsEmitted++;
                    Stats.OutlawCampsCleared++;
                }

                if (recipients.Count == 0)
                    continue; // Zero free money: resolve silently with no payout if no clan actually delivered food / fought.

                if (c.RewardCats > 0)
                {
                    int perClanCats = cfg.SplitMultiClanRewards && recipients.Count > 1
                        ? Math.Max(1, c.RewardCats / recipients.Count)
                        : c.RewardCats;
                    foreach (int fIdx in recipients)
                    {
                        bool paid = fIdx >= 0 ? SafePayCatsToFaction(fIdx, perClanCats) : SafePayCats(perClanCats);
                        if (paid) Stats.ContractCatsPaid += perClanCats;
                    }
                }

                if (cfg.ContractHeatPardon > 0)
                    SafeForgive(c.DefenderFaction, cfg.ContractHeatPardon, "war contract");

                AwardCappedCareerMerit(cfg, currentDay, c, recipients);
                ApplyAttackerRetaliation(cfg, c, nodes, recipients);

                SafeNote($"{FormatContractTitle(c)} completed at {c.TownName} ({c.RewardCats:N0}c).");
                ReportWasteland(cfg, c.TownNodeId, "war-contract", c.DefenderFaction, $"{c.TownName} fulfilled a wartime contract.", 50);

                if (c.Kind != WarContractKind.ClearOutlawCamp && cfg.LogEventsToLedger &&
                    _supply.RecordEvent("kuo_contract_done", c.TownNodeId, "", c.DefenderFaction, "food", c.RewardCats))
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
                var near = cfg.RequireActiveParticipation ? [] : SafeGetNearbyPlayerFactions(node.X, node.Z, cfg.ContractProximityRadius);
                var participants = cfg.RequireActiveParticipation
                    ? null
                    : (hasPlayerFiefdom
                        ? MergeFactions(null, near, fiefdomOwnerFactions)
                        : MergeFactions(null, near));
                bool involved = participants is { Count: > 0 };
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
                    PlayerInvolved: involved,
                    ParticipatingFactions: participants);
                _lastContractCoords[id] = (node.X, node.Z);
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

                var participants = cfg.RequireActiveParticipation
                    ? null
                    : MergeFactions(null, SafeGetNearbyPlayerFactions(node.X, node.Z, cfg.ContractProximityRadius));
                bool involved = participants is { Count: > 0 };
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
                    PlayerInvolved: involved,
                    ParticipatingFactions: participants);
                _lastContractCoords[id] = (node.X, node.Z);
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

            var activeWarPairs = SafeGetActiveWars();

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

                // Resolve enemy nation primary faction so SupplyCrisis applies light retaliation against the foe.
                string attackerFaction = "";
                string? defNation = null;
                try { defNation = _kuo.FindNationForFaction(node.HolderFaction); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { Stats.Errors++; }
                if (!string.IsNullOrEmpty(defNation))
                {
                    foreach (var wp in activeWarPairs)
                    {
                        string? enemyNation = string.Equals(wp.NationA, defNation, StringComparison.Ordinal) ? wp.NationB
                            : string.Equals(wp.NationB, defNation, StringComparison.Ordinal) ? wp.NationA
                            : null;
                        if (enemyNation == null) continue;
                        attackerFaction = _kuo.GetFactionsForNation(enemyNation).FirstOrDefault() ?? "";
                        if (!string.IsNullOrEmpty(attackerFaction)) break;
                    }
                }

                var near = cfg.RequireActiveParticipation ? [] : SafeGetNearbyPlayerFactions(node.X, node.Z, cfg.ContractProximityRadius);
                var participants = cfg.RequireActiveParticipation
                    ? null
                    : (hasPlayerFiefdom
                        ? MergeFactions(null, near, fiefdomOwnerFactions)
                        : MergeFactions(null, near));
                bool involved = participants is { Count: > 0 };
                string townName = string.IsNullOrWhiteSpace(node.Name) ? node.NodeId : node.Name;

                _contracts[id] = new WarContract(
                    Id: id,
                    Kind: WarContractKind.SupplyCrisis,
                    TownNodeId: node.NodeId,
                    TownName: townName,
                    DefenderFaction: node.HolderFaction,
                    AttackerFaction: attackerFaction,
                    AssaultKey: "",
                    StartDay: startDay,
                    ExpiryDay: expiryDay,
                    TargetFed: 0.65,
                    RewardCats: cfg.ContractCrisisRewardCats,
                    PlayerInvolved: involved,
                    ParticipatingFactions: participants);
                _lastContractCoords[id] = (node.X, node.Z);
                Stats.ContractsPosted++;
            }
        }

        // Priority 4: ClearOutlawCamp on known active TWR outlaw camps disrupting trade roads.
        if (_contracts.Count < maxActive && cfg.OutlawCampLoop && outlaws.Count > 0)
        {
            foreach (var o in outlaws.OrderBy(x => x.Name, StringComparer.Ordinal))
            {
                if (_contracts.Count >= maxActive) break;
                if (!o.Known || !IsOutlawCampActive(o) || npcStruckOutlaws.Contains(o.Name)) continue;

                var nearTown = FindNearestTown(nodes, o.CampX, o.CampZ, 2500.0);
                if (nearTown == null) continue;

                string id = $"kuo.outlaw.{o.Name}";
                if (_contracts.ContainsKey(id)) continue;

                var participants = cfg.RequireActiveParticipation
                    ? null
                    : MergeFactions(
                        null,
                        SafeGetNearbyPlayerFactions(o.CampX, o.CampZ, cfg.ContractProximityRadius),
                        SafeGetNearbyPlayerFactions(nearTown.X, nearTown.Z, cfg.ContractProximityRadius));
                bool involved = participants is { Count: > 0 };
                string townName = string.IsNullOrWhiteSpace(nearTown.Name) ? nearTown.NodeId : nearTown.Name;

                _contracts[id] = new WarContract(
                    Id: id,
                    Kind: WarContractKind.ClearOutlawCamp,
                    TownNodeId: nearTown.NodeId,
                    TownName: townName,
                    DefenderFaction: nearTown.HolderFaction,
                    AttackerFaction: o.Faction,
                    AssaultKey: o.Name,
                    StartDay: startDay,
                    ExpiryDay: expiryDay,
                    TargetFed: 0.0,
                    RewardCats: cfg.ContractOutlawRewardCats,
                    PlayerInvolved: involved,
                    ParticipatingFactions: participants);
                _lastContractCoords[id] = (o.CampX, o.CampZ);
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
                WarContractKind.ClearOutlawCamp => $"Clear {c.AssaultKey}'s outlaw camp near {c.TownName} to reopen trade roads (by day {c.ExpiryDay}).",
                _ => $"Assist {c.TownName} before day {c.ExpiryDay}.",
            };
            string reward = $"{c.RewardCats:N0}c + pardon + merit";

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
        WarContractKind.ClearOutlawCamp => $"Clear Camp: {c.AssaultKey}",
        _ => $"War Contract: {c.TownName}",
    };

    public int RecordFoodDelivery(string townNodeId, int factionIndex, int units)
    {
        if (string.IsNullOrWhiteSpace(townNodeId) || units <= 0) return 0;

        int creditedContracts = 0;
        foreach (var c in _contracts.Values)
        {
            if (c.Kind != WarContractKind.SiegeRelief && c.Kind != WarContractKind.SupplyCrisis)
                continue;
            if (!string.Equals(c.TownNodeId, townNodeId, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!_contractFoodDelivered.TryGetValue(c.Id, out var byClan))
            {
                byClan = [];
                _contractFoodDelivered[c.Id] = byClan;
            }
            byClan[factionIndex] = byClan.GetValueOrDefault(factionIndex) + units;
            creditedContracts++;
        }
        return creditedContracts;
    }

    public int RecordCombatParticipation(int factionIndex, float x, float z, double radius = 450.0)
    {
        if (!(radius > 0) || !double.IsFinite(radius)) return 0;
        double r2 = radius * radius;
        int creditedContracts = 0;

        foreach (var c in _contracts.Values)
        {
            if (c.Kind != WarContractKind.BreakAssault && c.Kind != WarContractKind.ClearOutlawCamp)
                continue;
            if (!_lastContractCoords.TryGetValue(c.Id, out var pos))
                continue;

            double dx = pos.X - x;
            double dz = pos.Z - z;
            if (dx * dx + dz * dz > r2) continue;

            if (!_contractCombatClans.TryGetValue(c.Id, out var set))
            {
                set = [];
                _contractCombatClans[c.Id] = set;
            }
            if (set.Add(factionIndex))
                creditedContracts++;
        }
        return creditedContracts;
    }

    IReadOnlyList<int> GetActiveParticipants(BridgeConfigSnapshot cfg, WarContract c)
    {
        if (c.Kind == WarContractKind.SiegeRelief || c.Kind == WarContractKind.SupplyCrisis)
        {
            if (!_contractFoodDelivered.TryGetValue(c.Id, out var byClan) || byClan.Count == 0)
                return [];
            int minUnits = Math.Max(1, cfg.MinFoodUnitsForRelief);
            var list = new List<int>();
            foreach (var kv in byClan.OrderBy(k => k.Key))
            {
                if (kv.Value >= minUnits)
                    list.Add(kv.Key);
            }
            return list;
        }

        if (_contractCombatClans.TryGetValue(c.Id, out var fighters) && fighters.Count > 0)
        {
            var list = fighters.ToList();
            list.Sort();
            return list;
        }
        return [];
    }

    void ClearContractTracking(string contractId)
    {
        _contractFoodDelivered.Remove(contractId);
        _contractCombatClans.Remove(contractId);
        _lastContractCoords.Remove(contractId);
    }

    static bool ListsEqual(IReadOnlyList<int>? a, IReadOnlyList<int> b)
    {
        int alen = a?.Count ?? 0;
        if (alen != b.Count) return false;
        for (int i = 0; i < alen; i++)
            if (a![i] != b[i]) return false;
        return true;
    }

    public bool TryToggleMarkForSale(ulong lastingId)
    {
        if (lastingId == 0) return false;
        if (_markedForSale.Add(lastingId))
            return true;
        _markedForSale.Remove(lastingId);
        return false;
    }

    public ulong[] SnapshotMarkedForSale() =>
        _markedForSale.Count == 0 ? [] : [.. _markedForSale.OrderBy(x => x)];

    public int PruneMarkedForSale(Func<ulong, bool> stillValid)
    {
        if (_markedForSale.Count == 0) return 0;
        List<ulong>? drop = null;
        foreach (ulong id in _markedForSale)
        {
            if (!stillValid(id))
            {
                drop ??= [];
                drop.Add(id);
            }
        }
        if (drop == null) return 0;
        for (int i = 0; i < drop.Count; i++)
            _markedForSale.Remove(drop[i]);
        return drop.Count;
    }

    public (double Multiplier, long Delta, double LabourAdded) HandleNpcSlaveSale(
        BridgeConfigSnapshot cfg,
        string nodeId,
        int sellerFactionIndex,
        long basePrice)
    {
        if (!cfg.Enabled || !cfg.BridgeSlaveLabour || string.IsNullOrWhiteSpace(nodeId) || !_supply.IsBound)
            return (1.0, 0, 0);

        double rawMult = _supply.GetLabourPriceMultiplier(nodeId);
        if (!double.IsFinite(rawMult) || rawMult <= 0) rawMult = 1.0;
        double mult = Math.Clamp(rawMult, cfg.SlavePriceMinMult, cfg.SlavePriceMaxMult);
        long safeBase = Math.Max(0, basePrice);
        long delta = (long)Math.Round(safeBase * (mult - 1.0));

        long appliedDelta = 0;
        if (delta != 0 && _player != null)
            appliedDelta = _player.AdjustCatsForFaction(sellerFactionIndex, delta);
        if (appliedDelta != 0)
            _supply.RecordPlayerTradeMoney(nodeId, -appliedDelta);

        double labourAdded = cfg.LabourPerSlaveSold > 0
            ? _supply.AddStock(nodeId, "labour", cfg.LabourPerSlaveSold)
            : 0;

        Stats.SlavesSoldToLabour++;
        Stats.SlaveMarketCatsDelta += appliedDelta;

        if (cfg.LogEventsToLedger && _supply.RecordEvent("kuo_slave_sale", nodeId, "", "", "labour", Math.Max(labourAdded, cfg.LabourPerSlaveSold)))
            Stats.LedgerEventsEmitted++;

        return (Math.Round(mult, 2), appliedDelta, labourAdded);
    }

    public double HandleNpcSlavePurchase(BridgeConfigSnapshot cfg, string nodeId)
    {
        if (!cfg.Enabled || !cfg.BridgeSlaveLabour || string.IsNullOrWhiteSpace(nodeId) || !_supply.IsBound)
            return 0;
        if (!(cfg.LabourPerSlaveSold > 0)) return 0;
        return _supply.RemoveStock(nodeId, "labour", cfg.LabourPerSlaveSold);
    }

    public (double Multiplier, long Payout, double LabourAdded) RecordFiefdomSlaveExport(
        BridgeConfigSnapshot cfg,
        string destNodeId,
        int ownerFactionIndex,
        ulong lastingId,
        string captiveName,
        long basePrice)
    {
        _markedForSale.Remove(lastingId);
        if (!cfg.Enabled || !cfg.BridgeSlaveLabour || string.IsNullOrWhiteSpace(destNodeId) || !_supply.IsBound)
            return (1.0, 0, 0);

        double rawMult = _supply.GetLabourPriceMultiplier(destNodeId);
        if (!double.IsFinite(rawMult) || rawMult <= 0) rawMult = 1.0;
        double mult = Math.Clamp(rawMult, cfg.SlavePriceMinMult, cfg.SlavePriceMaxMult);
        long safeBase = Math.Max(1, basePrice);
        long payout = Math.Max(1L, (long)Math.Round(safeBase * mult));

        long paid = _player != null ? _player.AdjustCatsForFaction(ownerFactionIndex, payout) : 0;
        if (paid != 0)
            _supply.RecordPlayerTradeMoney(destNodeId, -paid);

        double labourAdded = cfg.LabourPerSlaveSold > 0
            ? _supply.AddStock(destNodeId, "labour", cfg.LabourPerSlaveSold)
            : 0;

        Stats.FiefdomSlavesExported++;
        Stats.SlavesSoldToLabour++;
        Stats.SlaveMarketCatsDelta += paid;

        if (cfg.LogEventsToLedger && _supply.RecordEvent("kuo_fiefdom_slave_export", destNodeId, "", "", "labour", Math.Max(labourAdded, cfg.LabourPerSlaveSold)))
            Stats.LedgerEventsEmitted++;

        SafeNote($"Caravan sold {captiveName} at {destNodeId} ({mult:0.00}x labour rate, {paid:N0}c).");
        return (Math.Round(mult, 2), paid, labourAdded);
    }

    public long HandleFiefdomCaravanSale(
        BridgeConfigSnapshot cfg,
        string destNodeId,
        string? goodKey,
        int units,
        long basePrice,
        bool nativeSupplyLinesHandlesSales = false)
    {
        if (nativeSupplyLinesHandlesSales ||
            !cfg.Enabled || !cfg.BridgeFiefdomCaravanGoods ||
            string.IsNullOrWhiteSpace(destNodeId) || string.IsNullOrWhiteSpace(goodKey) ||
            units <= 0 || !_supply.IsBound || !_supply.IsActive ||
            string.Equals(goodKey, "labour", StringComparison.OrdinalIgnoreCase))
            return basePrice;

        int safeUnits = Math.Min(units, 1000);

        // Query live scarcity/glut multiplier BEFORE adding the cargo so glutted towns pay less.
        double rawMult = _supply.GetGoodPriceMultiplier(destNodeId, goodKey);
        if (!double.IsFinite(rawMult) || rawMult <= 0) rawMult = 1.0;
        double mult = Math.Clamp(rawMult, cfg.FiefdomCaravanPriceMinMult, cfg.FiefdomCaravanPriceMaxMult);

        long safeBase = Math.Max(0L, basePrice);
        long adjusted = safeBase > 0 ? Math.Max(1L, (long)Math.Round(safeBase * mult)) : 0L;
        long delta = adjusted - safeBase;

        double added = _supply.AddStock(destNodeId, goodKey, safeUnits);
        Stats.FiefdomGoodsSoldToSupply++;
        if (added > 0) Stats.FiefdomGoodsUnitsFed += added;
        Stats.FiefdomCaravanCatsDelta += delta;

        if (cfg.LogEventsToLedger && _supply.RecordEvent("kuo_fiefdom_sale", destNodeId, "", "", goodKey, added > 0 ? added : safeUnits))
            Stats.LedgerEventsEmitted++;

        return adjusted;
    }

    public double HandleFiefdomCaravanBuy(
        BridgeConfigSnapshot cfg,
        string destNodeId,
        string? goodKey,
        int units)
    {
        if (!cfg.Enabled || !cfg.BridgeFiefdomCaravanGoods ||
            string.IsNullOrWhiteSpace(destNodeId) || string.IsNullOrWhiteSpace(goodKey) ||
            units <= 0 || !_supply.IsBound || !_supply.IsActive ||
            string.Equals(goodKey, "labour", StringComparison.OrdinalIgnoreCase))
            return 0;

        int safeUnits = Math.Min(units, 1000);
        double removed = _supply.RemoveStock(destNodeId, goodKey, safeUnits);
        Stats.FiefdomGoodsBoughtFromSupply++;
        if (removed > 0) Stats.FiefdomGoodsUnitsDrained += removed;

        if (cfg.LogEventsToLedger && _supply.RecordEvent("kuo_fiefdom_buy", destNodeId, "", "", goodKey, removed > 0 ? removed : safeUnits))
            Stats.LedgerEventsEmitted++;

        return removed;
    }

    public string Summary() =>
        $"KuoSupplyBridge: {(_kuo.IsBound ? "KUO ok" : "KUO missing")} | " +
        $"{(_supply.IsBound ? (_supply.HasDeepWorldHooks ? "SupplyLines ok (deep)" : "SupplyLines ok (public-api)") : "SupplyLines missing")} | " +
        $"steps={Stats.Steps}, tracked={_tracked.Count}, besieged={_besiegedByBridge.Count}, " +
        $"mob={Stats.MobilizationsCharged} ({Stats.MobilizationCatsSpent:0}c, {Stats.MobilizationGoodsSpent:0.0}g), " +
        $"siegeDrain={Stats.SiegeGoodsDrained:0.0}g, ambushes={Stats.AmbushDisruptions} ({Stats.AmbushGoodsDrained:0.0}g), " +
        $"raids={Stats.RaidsPlundered}, conquests={Stats.ConquestsApplied}, " +
        $"famineLoss={Stats.FamineAttritionMen:0.0}m, roadDecay={Stats.RoadDecaySteps}, " +
        $"twrReports={Stats.WastelandReports}, contracts={_contracts.Count} (+{Stats.ContractsCompleted}/{Stats.ContractCatsPaid}c, merit={Stats.CareerMeritAwarded}, retal={Stats.RetaliationsApplied}), " +
        $"outlaws={Stats.OutlawCampsCleared} (npc={Stats.OutlawNpcStrikes}), diplo={Stats.DiplomacyEvents}, sr={Stats.ServiceRecordBattles}, oa={Stats.OpenArmsLabourUnits:0}L/{Stats.OpenArmsRebellions}R, " +
        $"slaves={Stats.SlavesSoldToLabour} (fiefdom={Stats.FiefdomSlavesExported}, marked={_markedForSale.Count}, net={Stats.SlaveMarketCatsDelta:+#;-#;0}c), " +
        $"caravan=+{Stats.FiefdomGoodsUnitsFed:0.0}/-{Stats.FiefdomGoodsUnitsDrained:0.0}g ({Stats.FiefdomGoodsSoldToSupply}s/{Stats.FiefdomGoodsBoughtFromSupply}b, net={Stats.FiefdomCaravanCatsDelta:+#;-#;0}c), " +
        $"wartime={Stats.WartimeDailyGoodsDrained:0.0}g/{Stats.LowProsperityAttritionMen:0.0}m, " +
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
        // v5 fields
        w.Write(_chronicleCursor);
        w.Write(_knownActiveWars.Count);
        foreach (var wk in _knownActiveWars.OrderBy(x => x, StringComparer.Ordinal))
            w.Write(wk);
        w.Write(_meritDay);
        w.Write(_meritAwardedToday);
        w.Write(_lastOutlawNpcCheckDay);
        w.Write(_lastBattleNumber);
        w.Write(_openArmsDay);
        w.Write(_lastOpenArmsWorkHours);
        // v6 fields (multi-clan Clans mode)
        w.Write(_meritAwardedTodayByFaction.Count);
        foreach (var kv in _meritAwardedTodayByFaction.OrderBy(x => x.Key))
        {
            w.Write(kv.Key);
            w.Write(kv.Value);
        }
        w.Write(_contracts.Count);
        foreach (var c in _contracts.Values.OrderBy(x => x.Id, StringComparer.Ordinal))
        {
            w.Write(c.Id);
            var pf = c.ParticipatingFactions ?? [];
            w.Write(pf.Count);
            for (int i = 0; i < pf.Count; i++) w.Write(pf[i]);
        }
        // v7 fields (zero-free-money tracking, Mark for Sale queue, slave labour stats)
        w.Write(_markedForSale.Count);
        foreach (ulong lid in _markedForSale.OrderBy(x => x))
            w.Write(lid);
        w.Write(_contractFoodDelivered.Count);
        foreach (var kv in _contractFoodDelivered.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            w.Write(kv.Key);
            w.Write(kv.Value.Count);
            foreach (var fkv in kv.Value.OrderBy(x => x.Key))
            {
                w.Write(fkv.Key);
                w.Write(fkv.Value);
            }
        }
        w.Write(_contractCombatClans.Count);
        foreach (var kv in _contractCombatClans.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            w.Write(kv.Key);
            w.Write(kv.Value.Count);
            foreach (int fIdx in kv.Value.OrderBy(x => x))
                w.Write(fIdx);
        }
        w.Write(Stats.SlavesSoldToLabour);
        w.Write(Stats.FiefdomSlavesExported);
        w.Write(Stats.SlaveMarketCatsDelta);
        // v8 fields (Starsector two-way caravan goods economy + wartime daily drains/attrition)
        w.Write(Stats.FiefdomGoodsSoldToSupply);
        w.Write(Stats.FiefdomGoodsUnitsFed);
        w.Write(Stats.FiefdomCaravanCatsDelta);
        w.Write(Stats.FiefdomGoodsBoughtFromSupply);
        w.Write(Stats.FiefdomGoodsUnitsDrained);
        w.Write(Stats.WartimeDailyDrainTicks);
        w.Write(Stats.WartimeDailyGoodsDrained);
        w.Write(Stats.LowProsperityAttritionTicks);
        w.Write(Stats.LowProsperityAttritionMen);
    }

    public void Read(Stream stream)
    {
        using var r = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        int ver = r.ReadInt32();
        if (ver < 1 || ver > SaveFormatVersion) return;

        _tracked.Clear();
        _besiegedByBridge.Clear();
        _lastTownPressure.Clear();
        _contracts.Clear();
        _knownActiveWars.Clear();
        _meritAwardedTodayByFaction.Clear();
        _lastOpenArmsWorkHoursByTown.Clear();
        _openArmsPendingHoursByTown.Clear();
        _contractFoodDelivered.Clear();
        _contractCombatClans.Clear();
        _lastContractCoords.Clear();
        _markedForSale.Clear();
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

        if (ver >= 5)
        {
            _chronicleCursor = Math.Max(0, r.ReadInt32());
            int warCount = Math.Clamp(r.ReadInt32(), 0, 1024);
            for (int i = 0; i < warCount; i++)
                _knownActiveWars.Add(r.ReadString());
            _meritDay = r.ReadInt32();
            _meritAwardedToday = Math.Max(0, r.ReadInt32());
            _lastOutlawNpcCheckDay = r.ReadInt32();
            _lastBattleNumber = Math.Max(0, r.ReadInt32());
            _openArmsDay = r.ReadInt64();
            double wh = r.ReadDouble();
            _lastOpenArmsWorkHours = double.IsFinite(wh) && wh >= 0 ? wh : 0;
        }
        else
        {
            _chronicleCursor = 0;
            _meritDay = -1;
            _meritAwardedToday = 0;
            _lastOutlawNpcCheckDay = -1;
            _lastBattleNumber = 0;
            _openArmsDay = -1;
            _lastOpenArmsWorkHours = 0;
        }

        if (ver >= 6)
        {
            int mCount = Math.Clamp(r.ReadInt32(), 0, 256);
            for (int i = 0; i < mCount; i++)
            {
                int fIdx = r.ReadInt32();
                int used = Math.Max(0, r.ReadInt32());
                _meritAwardedTodayByFaction[fIdx] = used;
            }
            int pfCount = Math.Clamp(r.ReadInt32(), 0, 64);
            for (int i = 0; i < pfCount; i++)
            {
                string id = r.ReadString();
                int listLen = Math.Clamp(r.ReadInt32(), 0, 256);
                var pf = new List<int>(listLen);
                for (int j = 0; j < listLen; j++) pf.Add(r.ReadInt32());
                if (_contracts.TryGetValue(id, out var existing))
                    _contracts[id] = existing with { ParticipatingFactions = pf.Count > 0 ? pf : null };
            }
        }
        else if (_meritAwardedToday > 0)
        {
            _meritAwardedTodayByFaction[-1] = _meritAwardedToday;
        }

        if (ver >= 7)
        {
            int msCount = Math.Clamp(r.ReadInt32(), 0, 4096);
            for (int i = 0; i < msCount; i++)
            {
                ulong lid = r.ReadUInt64();
                if (lid != 0) _markedForSale.Add(lid);
            }
            int fdCount = Math.Clamp(r.ReadInt32(), 0, 64);
            for (int i = 0; i < fdCount; i++)
            {
                string cid = r.ReadString();
                int clanCount = Math.Clamp(r.ReadInt32(), 0, 256);
                var map = new Dictionary<int, int>(clanCount);
                for (int j = 0; j < clanCount; j++)
                {
                    int fIdx = r.ReadInt32();
                    int units = Math.Max(0, r.ReadInt32());
                    map[fIdx] = units;
                }
                if (_contracts.ContainsKey(cid) && map.Count > 0)
                    _contractFoodDelivered[cid] = map;
            }
            int ccCount = Math.Clamp(r.ReadInt32(), 0, 64);
            for (int i = 0; i < ccCount; i++)
            {
                string cid = r.ReadString();
                int clanCount = Math.Clamp(r.ReadInt32(), 0, 256);
                var set = new HashSet<int>(clanCount);
                for (int j = 0; j < clanCount; j++)
                    set.Add(r.ReadInt32());
                if (_contracts.ContainsKey(cid) && set.Count > 0)
                    _contractCombatClans[cid] = set;
            }
            Stats.SlavesSoldToLabour = Math.Max(0L, r.ReadInt64());
            Stats.FiefdomSlavesExported = Math.Max(0L, r.ReadInt64());
            Stats.SlaveMarketCatsDelta = r.ReadInt64();
        }

        if (ver >= 8)
        {
            Stats.FiefdomGoodsSoldToSupply = Math.Max(0L, r.ReadInt64());
            double fedUnits = r.ReadDouble();
            Stats.FiefdomGoodsUnitsFed = double.IsFinite(fedUnits) && fedUnits >= 0 ? fedUnits : 0;
            Stats.FiefdomCaravanCatsDelta = r.ReadInt64();
            Stats.FiefdomGoodsBoughtFromSupply = Math.Max(0L, r.ReadInt64());
            double drainedUnits = r.ReadDouble();
            Stats.FiefdomGoodsUnitsDrained = double.IsFinite(drainedUnits) && drainedUnits >= 0 ? drainedUnits : 0;
            Stats.WartimeDailyDrainTicks = Math.Max(0L, r.ReadInt64());
            double wtDrained = r.ReadDouble();
            Stats.WartimeDailyGoodsDrained = double.IsFinite(wtDrained) && wtDrained >= 0 ? wtDrained : 0;
            Stats.LowProsperityAttritionTicks = Math.Max(0L, r.ReadInt64());
            double lpMen = r.ReadDouble();
            Stats.LowProsperityAttritionMen = double.IsFinite(lpMen) && lpMen >= 0 ? lpMen : 0;
        }

        _loadedFromSave = true;
        _initialized = false;
    }
}
