using System.Collections;
using System.Reflection;
using Meitou.Simulation;

namespace KuoSupplyBridge.Adapters;

/// <summary>
/// Zero-compile-dependency reflection adapter for <c>Fiefdom.FiefdomApi</c>:
/// registers a caravan sale handler so Fiefdom caravan goods feed Supply Lines with live
/// scarcity/glut pricing, food caravans earn SiegeRelief/SupplyCrisis credit, and caravans
/// arriving at Slaver NPC towns export ONLY captives explicitly marked "Mark for Sale".
/// </summary>
public sealed class FiefdomReflectionAdapter
{
    public const string HandlerId = "cb.kuosupplybridge";
    const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    readonly Action<string> _log;
    readonly Func<World, string, string, string, int, long, long> _onCaravanSale;

    Type? _apiType;
    MethodInfo? _registerSaleMethod;
    MethodInfo? _getTownsMethod;
    MethodInfo? _getPrisonersMethod;
    Func<World, string, string, string, int, long, long>? _handlerDelegate;

    bool _triedBind;
    bool _bound;
    string _status = "not bound";

    public bool IsBound => _bound;
    public string StatusText => _status;

    public FiefdomReflectionAdapter(
        Action<string> log,
        Func<World, string, string, string, int, long, long> onCaravanSale)
    {
        _log = log;
        _onCaravanSale = onCaravanSale;
    }

    public bool TryBind()
    {
        if (_bound) return true;
        if (_triedBind) return false;
        _triedBind = true;

        try
        {
            var asm = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "Fiefdom", StringComparison.Ordinal));
            if (asm == null)
            {
                _status = "Fiefdom assembly not loaded";
                return false;
            }

            _apiType = asm.GetType("Fiefdom.FiefdomApi");
            if (_apiType == null)
            {
                _status = "FiefdomApi type not found";
                return false;
            }

            _registerSaleMethod = _apiType.GetMethod("RegisterCaravanSaleHandler", AnyStatic,
                [typeof(string), typeof(Func<World, string, string, string, int, long, long>)]);
            _getTownsMethod = _apiType.GetMethod("GetTowns", AnyStatic, [typeof(World)]);
            _getPrisonersMethod = _apiType.GetMethod("GetPrisoners", AnyStatic, [typeof(World), typeof(string)]);

            if (_registerSaleMethod == null)
            {
                _status = "FiefdomApi.RegisterCaravanSaleHandler missing";
                return false;
            }

            _handlerDelegate = (world, originTownKey, destId, itemRecord, units, price) =>
            {
                try
                {
                    long adjusted = _onCaravanSale(world, originTownKey ?? "", destId ?? "", itemRecord ?? "", units, price);
                    return adjusted >= 0 ? adjusted : 0L;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _log($"fiefdom caravan callback error: {ex.GetType().Name}: {ex.Message}");
                    return price;
                }
            };

            _registerSaleMethod.Invoke(null, [HandlerId, _handlerDelegate]);
            _bound = true;
            var caps = new List<string> { "caravan-sales" };
            if (_getTownsMethod != null && _getPrisonersMethod != null) caps.Add("prisoner-export");
            _status = $"linked to Fiefdom ({string.Join(", ", caps)})";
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

    /// <summary>
    /// Detects whether PZA's Supply Lines has already registered its native <c>pza.supplylines</c>
    /// caravan sale handler on <c>Fiefdom.FiefdomApi</c>, so KuoSupplyBridge does not double-add
    /// stock or double-multiply payout prices.
    /// </summary>
    public bool HasSupplyLinesSaleHandler()
    {
        if (!_bound || _apiType == null) return false;
        try
        {
            object? raw = _apiType.GetProperty("CaravanSaleHandlers", AnyStatic)?.GetValue(null)
                          ?? _apiType.GetField("s_caravanSales", AnyStatic)?.GetValue(null);
            if (raw is not Array arr) return false;

            for (int i = 0; i < arr.Length; i++)
            {
                if (arr.GetValue(i) is System.Runtime.CompilerServices.ITuple t &&
                    t.Length >= 1 &&
                    string.Equals(t[0] as string, "pza.supplylines", StringComparison.Ordinal))
                    return true;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        return false;
    }

    public int ResolveTownNumber(World world, string townKey)
    {
        if (!_bound || _getTownsMethod == null || string.IsNullOrWhiteSpace(townKey)) return -1;
        try
        {
            if (_getTownsMethod.Invoke(null, [world]) is not IEnumerable towns) return -1;
            foreach (var t in towns)
            {
                if (t == null) continue;
                var tt = t.GetType();
                var key = tt.GetProperty("Key", AnyInstance)?.GetValue(t) as string;
                if (string.Equals(key, townKey, StringComparison.OrdinalIgnoreCase))
                {
                    return tt.GetProperty("Number", AnyInstance)?.GetValue(t) is int n ? n : -1;
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        return -1;
    }

    public IReadOnlyList<(CharacterId Id, ulong LastingId, string Name, string CageSite)> GetPrisoners(World world, string townKey)
    {
        var list = new List<(CharacterId, ulong, string, string)>();
        if (!_bound || _getPrisonersMethod == null || string.IsNullOrWhiteSpace(townKey)) return list;

        try
        {
            if (_getPrisonersMethod.Invoke(null, [world, townKey]) is not IEnumerable rows) return list;
            foreach (var row in rows)
            {
                if (row == null) continue;
                var rt = row.GetType();
                if (rt.GetProperty("Character", AnyInstance)?.GetValue(row) is not CharacterId cid || cid.IsNone) continue;
                ulong lid = rt.GetProperty("LastingId", AnyInstance)?.GetValue(row) is ulong u ? u : 0UL;
                string name = rt.GetProperty("Name", AnyInstance)?.GetValue(row) as string ?? "Captive";
                string cage = rt.GetProperty("CageSite", AnyInstance)?.GetValue(row) as string ?? "";
                if (lid != 0)
                    list.Add((cid, lid, name, cage));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        return list;
    }
}
