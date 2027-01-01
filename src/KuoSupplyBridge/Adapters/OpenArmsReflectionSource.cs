using System.Collections;
using System.Reflection;
using KuoSupplyBridge.Core;
using Meitou.Simulation;

namespace KuoSupplyBridge.Adapters;

/// <summary>
/// Zero-compile-dependency reflection adapter for Open Arms (<c>OpenArms.Prisoners.PrisonerSystem</c>
/// and <c>OpenArms.Rebellion.RebellionSystem</c>). Fails closed if Open Arms is absent or changes internals.
/// </summary>
public sealed class OpenArmsReflectionSource : IOpenArmsSource
{
    const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    readonly Action<string> _log;

    World? _world;
    object? _prisonerSys;
    object? _rebellionSys;
    PropertyInfo? _recordsProp;
    PropertyInfo? _townsProp;
    PropertyInfo? _rebelsProp;

    bool _triedBind;
    bool _bound;
    string _status = "not bound";

    public bool IsBound => _bound;
    public bool IsActive => _bound && _world != null && (_prisonerSys != null || _rebellionSys != null);
    public string StatusText => _status;

    public OpenArmsReflectionSource(Action<string> log) => _log = log;

    public void SetWorld(World? world)
    {
        if (!ReferenceEquals(_world, world))
        {
            _world = world;
            _prisonerSys = null;
            _rebellionSys = null;
            _bound = false;
            _triedBind = false;
        }
    }

    public bool TryBind()
    {
        if (_bound) return true;
        if (_triedBind) return false;
        _triedBind = true;

        try
        {
            if (_world == null)
            {
                _status = "waiting for world";
                return false;
            }

            foreach (var sys in _world.Systems)
            {
                if (sys == null) continue;
                string? fn = sys.GetType().FullName;
                if (fn == "OpenArms.Prisoners.PrisonerSystem")
                {
                    _prisonerSys = sys;
                    _recordsProp = sys.GetType().GetProperty("Records", AnyInstance);
                    _townsProp = _recordsProp?.PropertyType.GetProperty("Towns", AnyInstance);
                }
                else if (fn == "OpenArms.Rebellion.RebellionSystem")
                {
                    _rebellionSys = sys;
                    _rebelsProp = sys.GetType().GetProperty("Rebels", AnyInstance);
                }
            }

            if (_prisonerSys == null && _rebellionSys == null)
            {
                _status = "OpenArms systems not loaded";
                return false;
            }

            var caps = new List<string>();
            if (_prisonerSys != null && _recordsProp != null && _townsProp != null) caps.Add("work-hours");
            if (_rebellionSys != null && _rebelsProp != null) caps.Add("rebellions");

            _bound = true;
            _status = caps.Count > 0
                ? $"linked to OpenArms ({string.Join(", ", caps)})"
                : "linked to OpenArms";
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

    public OpenArmsSnapshot? ReadSnapshot(long currentDay)
    {
        if (!_bound || !IsActive) return null;

        try
        {
            double workHours = 0;
            int activeOutposts = 0;
            int held = 0;
            int restless = 0;
            long day = currentDay >= 0 ? currentDay : (_world != null ? (long)Math.Floor(_world.GameHours / 24.0) : 0);
            Dictionary<string, double>? byTown = null;

            if (_prisonerSys != null && _recordsProp?.GetValue(_prisonerSys) is { } records &&
                _townsProp?.GetValue(records) is IDictionary towns)
            {
                foreach (DictionaryEntry townEntry in towns)
                {
                    if (townEntry.Value is not IDictionary days) continue;
                    // OpenArms PrisonerRecords.DayOf uses Floor(gameHours / 24), which is currentDay - 1 relative to 1-indexed bridge day.
                    long oaDay = _world != null ? (long)Math.Floor(_world.GameHours / 24.0) : day;
                    object? townDay = days.Contains(oaDay) ? days[oaDay] : null;
                    if (townDay == null) continue;

                    activeOutposts++;
                    double townHours = 0;
                    var dt = townDay.GetType();
                    if (dt.GetProperty("Hours", AnyInstance)?.GetValue(townDay) is IDictionary hoursMap)
                    {
                        foreach (DictionaryEntry h in hoursMap)
                        {
                            if (h.Value is double d && double.IsFinite(d) && d > 0)
                                townHours += d;
                        }
                    }
                    workHours += townHours;
                    if (townHours > 0 && townEntry.Key is not null)
                    {
                        string? townKey = ResolveOpenArmsTownKey(_world, townEntry.Key);
                        if (!string.IsNullOrEmpty(townKey))
                        {
                            byTown ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                            byTown[townKey] = byTown.GetValueOrDefault(townKey) + townHours;
                        }
                    }
                    if (dt.GetProperty("Held", AnyInstance)?.GetValue(townDay) is int hCount && hCount > 0)
                        held += hCount;
                    if (dt.GetProperty("Restless", AnyInstance)?.GetValue(townDay) is int rCount && rCount > 0)
                        restless += rCount;
                }
            }

            int rebels = 0;
            if (_rebellionSys != null && _rebelsProp?.GetValue(_rebellionSys) is ICollection rebelCol)
                rebels = rebelCol.Count;

            return new OpenArmsSnapshot(workHours, activeOutposts, held, restless, rebels, day, byTown);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    internal static string? ResolveOpenArmsTownKey(World? world, object rawKey)
    {
        if (rawKey is int townNum)
        {
            string? resolved = world?.Buildings.FindTown(townNum)?.Name;
            return !string.IsNullOrWhiteSpace(resolved) ? resolved : townNum.ToString();
        }
        string? text = rawKey.ToString();
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (world != null && int.TryParse(text, out int parsed))
        {
            string? resolved = world.Buildings.FindTown(parsed)?.Name;
            if (!string.IsNullOrWhiteSpace(resolved)) return resolved;
        }
        return text;
    }
}
