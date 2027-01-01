using System.Collections;
using System.Reflection;
using KuoSupplyBridge.Core;

namespace KuoSupplyBridge.Adapters;

/// <summary>
/// Zero-compile-dependency reflection adapter for PZA's Service Record
/// (<c>PZA.ServiceRecord.Meitou.ServiceRecordApi</c> v1+).
/// Fails closed if Service Record is absent or changes signatures.
/// </summary>
public sealed class ServiceRecordReflectionSource : IServiceRecordSource
{
    const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    readonly Action<string> _log;

    PropertyInfo? _readyProp;
    MethodInfo? _battlesMethod;
    bool _triedBind;
    bool _bound;
    string _status = "not bound";

    public bool IsBound => _bound;
    public string StatusText => _status;

    public bool IsActive
    {
        get
        {
            if (!_bound || _readyProp == null) return false;
            try { return _readyProp.GetValue(null) is true; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
        }
    }

    public ServiceRecordReflectionSource(Action<string> log) => _log = log;

    public bool TryBind()
    {
        if (_bound) return true;
        if (_triedBind) return false;
        _triedBind = true;

        try
        {
            var asm = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "PZAServiceRecord.Meitou", StringComparison.Ordinal));
            if (asm == null)
            {
                _status = "PZAServiceRecord.Meitou assembly not loaded";
                return false;
            }

            var api = asm.GetType("PZA.ServiceRecord.Meitou.ServiceRecordApi");
            if (api == null)
            {
                _status = "ServiceRecordApi type not found";
                return false;
            }

            _readyProp = api.GetProperty("Ready", AnyStatic);
            _battlesMethod = api.GetMethod("Battles", AnyStatic, [typeof(double)]);
            if (_readyProp == null || _battlesMethod == null)
            {
                _status = "ServiceRecordApi.Ready or Battles missing";
                return false;
            }

            _bound = true;
            _status = "linked to ServiceRecordApi (battles)";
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

    public IReadOnlyList<BattleReportSnapshot> GetBattles(double sinceHours)
    {
        var list = new List<BattleReportSnapshot>();
        if (!_bound || _battlesMethod == null) return list;

        try
        {
            if (_battlesMethod.Invoke(null, [sinceHours]) is not IEnumerable rows) return list;
            foreach (var row in rows)
            {
                if (row is not IReadOnlyDictionary<string, object> d) continue;
                list.Add(new BattleReportSnapshot(
                    Number: GetInt(d, "Number"),
                    StartHours: GetDouble(d, "StartHours", -1),
                    EndHours: GetDouble(d, "EndHours", -1),
                    Day: GetInt(d, "Day", -1),
                    Enemy: GetString(d, "Enemy"),
                    Place: GetString(d, "Place"),
                    PlaceOwner: GetString(d, "PlaceOwner"),
                    Outcome: GetString(d, "Outcome"),
                    Raid: GetBool(d, "Raid"),
                    EnemyCount: GetInt(d, "EnemyCount"),
                    EnemyDown: GetInt(d, "EnemyDown"),
                    OursCount: GetInt(d, "OursCount"),
                    OursDown: GetInt(d, "OursDown"),
                    Title: GetString(d, "Title")));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return list;
        }
        return list;
    }

    static string GetString(IReadOnlyDictionary<string, object> d, string k) =>
        d.TryGetValue(k, out var v) ? v?.ToString() ?? "" : "";

    static bool GetBool(IReadOnlyDictionary<string, object> d, string k) =>
        d.TryGetValue(k, out var v) && v is true;

    static int GetInt(IReadOnlyDictionary<string, object> d, string k, int fallback = 0) =>
        d.TryGetValue(k, out var v) && v is int i ? i : fallback;

    static double GetDouble(IReadOnlyDictionary<string, object> d, string k, double fallback = 0) =>
        d.TryGetValue(k, out var v) ? v switch
        {
            double dd when double.IsFinite(dd) => dd,
            float ff when float.IsFinite(ff) => ff,
            int ii => ii,
            _ => fallback,
        } : fallback;
}
