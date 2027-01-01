using System.Collections;
using System.Reflection;
using KuoSupplyBridge.Core;

namespace KuoSupplyBridge.Adapters;

/// <summary>
/// Zero-compile-dependency reflection adapter for PZA's Supply Lines (<c>SupplyLines.Meitou.EconomyApi</c>).
/// Uses public v4 API methods where available and gracefully adds optional deep hooks on <c>SupplyWorld</c>
/// (<c>SetBesieged</c>, <c>ApplyRaidShock</c>, <c>RaiderHome</c>, road risk) when accessible.
/// </summary>
public sealed class SupplyLinesReflectionSink : ISupplySink
{
    const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    readonly Action<string> _log;

    Type? _apiType;
    PropertyInfo? _activeProp;
    PropertyInfo? _genProp;
    MethodInfo? _nodesMethod;
    MethodInfo? _findNodeByNameMethod;
    MethodInfo? _addTreasuryMethod;
    MethodInfo? _tryConsumeMethod;
    MethodInfo? _recordEventMethod;

    // Optional deep SupplyWorld hooks (for SetBesieged, ApplyRaidShock, RaiderHome, road hazard)
    FieldInfo? _worldField;
    MethodInfo? _findNodeMethod;
    MethodInfo? _setBesiegedMethod;
    MethodInfo? _applyRaidShockMethod;
    MethodInfo? _raiderHomeMethod;
    MethodInfo? _addStockMethod;
    PropertyInfo? _roadsProp;

    bool _triedBind;
    bool _bound;
    bool _hasDeep;
    string _status = "not bound";

    public bool IsBound => _bound;
    public bool HasDeepWorldHooks => _hasDeep;
    public string StatusText => _status;

    public bool IsActive
    {
        get
        {
            if (!_bound || _activeProp == null) return false;
            return _activeProp.GetValue(null) is true;
        }
    }

    public long Generation
    {
        get
        {
            if (!_bound || _genProp == null) return -1;
            return _genProp.GetValue(null) is long g ? g : -1;
        }
    }

    public SupplyLinesReflectionSink(Action<string> log) => _log = log;

    public bool TryBind()
    {
        if (_bound) return true;
        if (_triedBind) return false;
        _triedBind = true;

        try
        {
            var asm = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "SupplyLines.Meitou", StringComparison.Ordinal));
            if (asm == null)
            {
                _status = "SupplyLines.Meitou assembly not loaded";
                return false;
            }

            _apiType = asm.GetType("PZA.SupplyLines.Meitou.EconomyApi");
            if (_apiType == null)
            {
                _status = "EconomyApi type not found";
                return false;
            }

            _activeProp = _apiType.GetProperty("Active", AnyStatic);
            _genProp = _apiType.GetProperty("Generation", AnyStatic);
            _nodesMethod = _apiType.GetMethod("Nodes", AnyStatic, Type.EmptyTypes);
            _findNodeByNameMethod = _apiType.GetMethod("FindNodeByName", AnyStatic, [typeof(string)]);
            _addTreasuryMethod = _apiType.GetMethod("AddTreasury", AnyStatic, [typeof(string), typeof(double)]);
            _tryConsumeMethod = _apiType.GetMethod("TryConsume", AnyStatic, [typeof(string), typeof(string), typeof(double), typeof(string)]);
            _recordEventMethod = _apiType.GetMethod("RecordEvent", AnyStatic,
                [typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(double)]);

            if (_activeProp == null || _addTreasuryMethod == null || _tryConsumeMethod == null || _recordEventMethod == null)
            {
                _status = "required EconomyApi v4 methods missing";
                return false;
            }

            // Optional deep SupplyWorld hooks
            _worldField = _apiType.GetField("s_world", AnyStatic);
            if (_worldField != null)
            {
                var wt = _worldField.FieldType;
                _findNodeMethod = wt.GetMethod("Find", AnyInstance, [typeof(string)]);
                _setBesiegedMethod = wt.GetMethod("SetBesieged", AnyInstance, [typeof(string), typeof(bool)]);
                _applyRaidShockMethod = wt.GetMethod("ApplyRaidShock", AnyInstance,
                    [typeof(string), typeof(string), typeof(double?), typeof(string)]);
                _raiderHomeMethod = wt.GetMethod("RaiderHome", AnyInstance, [typeof(string), wt.GetMethod("Find", AnyInstance, [typeof(string)])?.ReturnType ?? typeof(object)]);
                _addStockMethod = wt.GetMethod("AddStock", AnyInstance, [typeof(string), typeof(string), typeof(double)]);
                _roadsProp = wt.GetProperty("Roads", AnyInstance);
                _hasDeep = _setBesiegedMethod != null && _applyRaidShockMethod != null;
            }

            _bound = true;
            _status = _hasDeep ? "linked to EconomyApi v4 + SupplyWorld deep hooks" : "linked to EconomyApi v4 (public API fallback)";
            _log(_status);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _status = $"bind failed: {ex.GetType().Name}: {ex.Message}";
            _log(_status);
            return false;
        }
    }

    public void RetryBind()
    {
        if (!_bound) _triedBind = false;
    }

    public string? FindNodeByName(string? name)
    {
        if (!_bound || string.IsNullOrWhiteSpace(name) || _findNodeByNameMethod == null) return null;
        return _findNodeByNameMethod.Invoke(null, [name]) as string;
    }

    public IReadOnlyList<SupplyNodeSnapshot> GetNodes()
    {
        var list = new List<SupplyNodeSnapshot>();
        if (!_bound || _nodesMethod?.Invoke(null, null) is not IEnumerable rows) return list;

        foreach (var row in rows)
        {
            if (row is not IReadOnlyDictionary<string, object> d) continue;
            list.Add(new SupplyNodeSnapshot(
                NodeId: GetString(d, "Node"),
                HolderFaction: GetString(d, "Holder"),
                Active: GetBool(d, "Active"),
                IsPlayerBase: GetBool(d, "IsPlayerBase"),
                Fed: GetDouble(d, "Fed", 1.0),
                ProsperityScore: GetDouble(d, "ProsperityScore", 0.5),
                Residents: GetInt(d, "Residents"),
                Guards: GetInt(d, "Guards"),
                Name: GetString(d, "Name"),
                Besieged: GetBool(d, "Besieged"),
                CountedFrom: GetString(d, "CountedFrom"),
                X: GetFloat(d, "X"),
                Z: GetFloat(d, "Z")));
        }
        return list;
    }

    public double AddTreasury(string nodeId, double catsDelta)
    {
        if (!_bound || string.IsNullOrEmpty(nodeId) || !double.IsFinite(catsDelta) || catsDelta == 0) return 0;
        var res = _addTreasuryMethod!.Invoke(null, [nodeId, catsDelta]);
        return res is double d && double.IsFinite(d) ? d : 0;
    }

    public bool TryConsume(string nodeId, string good, double amount, string reason)
    {
        if (!_bound || string.IsNullOrEmpty(nodeId) || !(amount > 0) || !double.IsFinite(amount)) return false;
        return _tryConsumeMethod!.Invoke(null, [nodeId, good, amount, reason]) is true;
    }

    public bool RecordEvent(string key, string nodeId, string otherNodeId, string faction, string goodKey, double amount)
    {
        if (!_bound || string.IsNullOrWhiteSpace(key)) return false;
        return _recordEventMethod!.Invoke(null, [key, nodeId, otherNodeId, faction, goodKey, amount]) is true;
    }

    public bool SetBesieged(string nodeId, bool besieged)
    {
        if (!_hasDeep || string.IsNullOrEmpty(nodeId) || _worldField?.GetValue(null) is not { } world) return false;
        return _setBesiegedMethod!.Invoke(world, [nodeId, besieged]) is true;
    }

    public double ApplyRaidShock(string targetNodeId, string? raiderNodeId, double lossFraction, string? raiderFaction)
    {
        if (string.IsNullOrEmpty(targetNodeId) || !(lossFraction > 0)) return 0;

        if (_hasDeep && _worldField?.GetValue(null) is { } world)
        {
            double? frac = lossFraction;
            var res = _applyRaidShockMethod!.Invoke(world, [targetNodeId, raiderNodeId, frac, raiderFaction]);
            if (res is double d && double.IsFinite(d)) return d;
        }

        // Public EconomyApi fallback: drain a representative amount if SupplyWorld deep hook is absent.
        double fallback = 0;
        if (TryConsume(targetNodeId, "food", 10.0 * lossFraction, "kuo_raid_fallback")) fallback += 10.0 * lossFraction;
        if (TryConsume(targetNodeId, "arms", 5.0 * lossFraction, "kuo_raid_fallback")) fallback += 5.0 * lossFraction;
        return fallback;
    }

    public string? FindRaiderHome(string? faction, string targetNodeId)
    {
        if (!_hasDeep || string.IsNullOrEmpty(faction) || string.IsNullOrEmpty(targetNodeId)) return null;
        if (_worldField?.GetValue(null) is not { } world || _findNodeMethod == null || _raiderHomeMethod == null) return null;

        var target = _findNodeMethod.Invoke(world, [targetNodeId]);
        if (target == null) return null;

        var home = _raiderHomeMethod.Invoke(world, [faction, target]);
        return home?.GetType().GetProperty("Id", AnyInstance)?.GetValue(home) as string;
    }

    public void BumpRoadRisk(string nodeId, int targetMin = 1, int cap = 5)
    {
        if (!_bound || string.IsNullOrEmpty(nodeId) || _roadsProp == null || _worldField?.GetValue(null) is not { } world)
            return;

        var roads = _roadsProp.GetValue(world);
        if (roads == null) return;
        var neighborsMethod = roads.GetType().GetMethod("Neighbors", AnyInstance, [typeof(string)]);
        if (neighborsMethod?.Invoke(roads, [nodeId]) is not IEnumerable edges) return;

        foreach (var edge in edges)
        {
            if (edge == null) continue;
            var prop = edge.GetType().GetProperty("HostileBandsNear", AnyInstance);
            if (prop == null || !prop.CanWrite) continue;
            int cur = prop.GetValue(edge) is int v ? v : 0;
            int next = Math.Min(cap, Math.Max(cur + 1, targetMin));
            if (next != cur) prop.SetValue(edge, next);
        }
    }

    public int DecayRoadRisk(int steps = 1)
    {
        if (!_bound || steps <= 0 || _roadsProp == null || _worldField?.GetValue(null) is not { } world)
            return 0;

        // Avoid double-decaying if Dustlife is loaded (DustlifeLink.Sync already decrements HostileBandsNear hourly).
        if (AppDomain.CurrentDomain.GetAssemblies().Any(a =>
                a.GetName().Name?.StartsWith("Dustlife", StringComparison.OrdinalIgnoreCase) == true))
            return 0;

        var roads = _roadsProp.GetValue(world);
        if (roads == null) return 0;
        var edgesProp = roads.GetType().GetProperty("Edges", AnyInstance);
        if (edgesProp?.GetValue(roads) is not IEnumerable edges) return 0;

        int decayed = 0;
        foreach (var edge in edges)
        {
            if (edge == null) continue;
            var prop = edge.GetType().GetProperty("HostileBandsNear", AnyInstance);
            if (prop == null || !prop.CanWrite) continue;
            int cur = prop.GetValue(edge) is int v ? v : 0;
            if (cur <= 0) continue;
            int next = Math.Max(0, cur - steps);
            prop.SetValue(edge, next);
            decayed++;
        }
        return decayed;
    }

    public double AddStock(string nodeId, string good, double amount)
    {
        if (!_bound || _addStockMethod == null || string.IsNullOrEmpty(nodeId) || string.IsNullOrEmpty(good) ||
            !(amount > 0) || !double.IsFinite(amount) || _worldField?.GetValue(null) is not { } world)
            return 0;

        try
        {
            var res = _addStockMethod.Invoke(world, [nodeId, good, amount]);
            return res is double d && double.IsFinite(d) && d > 0 ? d : 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return 0;
        }
    }

    public int CalmRoadRisk(string nodeId, int delta = 1)
    {
        if (!_bound || delta <= 0 || string.IsNullOrEmpty(nodeId) || _roadsProp == null || _worldField?.GetValue(null) is not { } world)
            return 0;

        try
        {
            var roads = _roadsProp.GetValue(world);
            if (roads == null) return 0;
            var neighborsMethod = roads.GetType().GetMethod("Neighbors", AnyInstance, [typeof(string)]);
            if (neighborsMethod?.Invoke(roads, [nodeId]) is not IEnumerable edges) return 0;

            int calmed = 0;
            foreach (var edge in edges)
            {
                if (edge == null) continue;
                var prop = edge.GetType().GetProperty("HostileBandsNear", AnyInstance);
                if (prop == null || !prop.CanWrite) continue;
                int cur = prop.GetValue(edge) is int v ? v : 0;
                if (cur <= 0) continue;
                int next = Math.Max(0, cur - delta);
                prop.SetValue(edge, next);
                calmed++;
            }
            return calmed;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return 0;
        }
    }

    static string GetString(IReadOnlyDictionary<string, object> d, string key) =>
        d.TryGetValue(key, out var v) ? v?.ToString() ?? "" : "";

    static bool GetBool(IReadOnlyDictionary<string, object> d, string key) =>
        d.TryGetValue(key, out var v) && v is true;

    static int GetInt(IReadOnlyDictionary<string, object> d, string key) =>
        d.TryGetValue(key, out var v) && v is int i ? i : 0;

    static double GetDouble(IReadOnlyDictionary<string, object> d, string key, double fallback) =>
        d.TryGetValue(key, out var v) ? v switch
        {
            double dd when double.IsFinite(dd) => dd,
            float ff when float.IsFinite(ff) => ff,
            int ii => ii,
            _ => fallback,
        } : fallback;

    static float GetFloat(IReadOnlyDictionary<string, object> d, string key, float fallback = 0f) =>
        d.TryGetValue(key, out var v) ? v switch
        {
            float ff when float.IsFinite(ff) => ff,
            double dd when double.IsFinite(dd) => (float)dd,
            int ii => ii,
            _ => fallback,
        } : fallback;
}
