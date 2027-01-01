using System.Collections;
using System.Reflection;
using KuoSupplyBridge.Core;
using Meitou.Simulation;

namespace KuoSupplyBridge.Adapters;

/// <summary>
/// Zero-compile-dependency reflection adapter for Open Arms (<c>OpenArms.Prisoners.PrisonerSystem</c>,
/// <c>OpenArms.Rebellion.RebellionSystem</c>, <c>OpenArms.Slavery.CaptiveSystem</c>, and
/// <c>OpenArms.Overseeing.OverseerSystem</c>). Fails closed if Open Arms is absent or changes internals.
/// </summary>
public sealed class OpenArmsReflectionSource : IOpenArmsSource
{
    const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    const string CaptiveLedgerTypeName = "OpenArms.Slavery.CaptiveLedger";

    readonly Action<string> _log;

    World? _world;
    object? _prisonerSys;
    object? _rebellionSys;
    object? _captiveSys;
    object? _overseerSys;

    PropertyInfo? _recordsProp;
    PropertyInfo? _townsProp;
    PropertyInfo? _rebelsProp;
    MethodInfo? _quellMethod;

    FieldInfo? _ledgerField;
    MethodInfo? _ledgerReleaseMethod;
    PropertyInfo? _ledgerRecordsProp;
    FieldInfo? _ledgerRecordsField;

    PropertyInfo? _boardProp;
    PropertyInfo? _runProp;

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
            _captiveSys = null;
            _overseerSys = null;
            _recordsProp = null;
            _townsProp = null;
            _rebelsProp = null;
            _quellMethod = null;
            _ledgerField = null;
            _ledgerReleaseMethod = null;
            _ledgerRecordsProp = null;
            _ledgerRecordsField = null;
            _boardProp = null;
            _runProp = null;
            _bound = false;
            _triedBind = false;
        }
    }

    public bool TryBind()
    {
        if (_bound) return true;
        if (_triedBind) return false;

        if (_world == null)
        {
            _triedBind = true;
            _status = "waiting for world";
            return false;
        }

        return TryBindSystems(_world.Systems);
    }

    internal bool TryBindSystems(IEnumerable<object?> systems)
    {
        if (_bound) return true;
        if (_triedBind) return false;
        _triedBind = true;

        try
        {
            foreach (var sys in systems)
            {
                if (sys == null) continue;
                var st = sys.GetType();
                string? fn = st.FullName;
                if (fn == "OpenArms.Prisoners.PrisonerSystem")
                {
                    _prisonerSys = sys;
                    _recordsProp = st.GetProperty("Records", AnyInstance);
                    _townsProp = _recordsProp?.PropertyType.GetProperty("Towns", AnyInstance);
                }
                else if (fn == "OpenArms.Rebellion.RebellionSystem")
                {
                    _rebellionSys = sys;
                    _rebelsProp = st.GetProperty("Rebels", AnyInstance);
                    _quellMethod = st.GetMethod("Quell", AnyInstance, [typeof(ulong)]);
                }
                else if (fn == "OpenArms.Slavery.CaptiveSystem")
                {
                    _captiveSys = sys;
                    _ledgerField = st.GetFields(AnyInstance)
                        .FirstOrDefault(f => f.FieldType.FullName == CaptiveLedgerTypeName);
                    if (_ledgerField != null)
                    {
                        var lt = _ledgerField.FieldType;
                        _ledgerReleaseMethod = lt.GetMethod("Release", BindingFlags.NonPublic | BindingFlags.Instance, [typeof(ulong)])
                            ?? lt.GetMethod("Release", AnyInstance, [typeof(ulong)]);
                        _ledgerRecordsProp = lt.GetProperty("Records", AnyInstance);
                        _ledgerRecordsField = lt.GetField("_records", AnyInstance);
                    }
                }
                else if (fn == "OpenArms.Overseeing.OverseerSystem")
                {
                    _overseerSys = sys;
                    _boardProp = st.GetProperty("Board", BindingFlags.Public | BindingFlags.Instance);
                    _runProp = st.GetProperty("Run", BindingFlags.Public | BindingFlags.Instance);
                }
            }

            if (_prisonerSys == null && _rebellionSys == null && _captiveSys == null && _overseerSys == null)
            {
                _status = "OpenArms systems not loaded";
                return false;
            }

            var caps = new List<string>();
            if (_prisonerSys != null && _recordsProp != null && _townsProp != null) caps.Add("work-hours");
            if (_rebellionSys != null && _rebelsProp != null) caps.Add("rebellions");
            if (_rebellionSys != null && _quellMethod != null) caps.Add("quell");
            if (_captiveSys != null && _ledgerField != null && _ledgerReleaseMethod != null) caps.Add("captive-ledger");
            if (_overseerSys != null && _boardProp != null)
                caps.Add(_runProp != null ? "overseer-board+run" : "overseer-board");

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

    /// <summary>
    /// Returns true if any Open Arms Overseer desk pen (or loose pen) tracks <paramref name="lastingId"/>
    /// as currently out working (<c>Away</c>) or on loan (<c>OnLoan</c>). Fails safe to false when absent.
    /// </summary>
    public bool IsSlaveOutOrOnLoan(ulong lastingId)
    {
        if (lastingId == 0 || _overseerSys == null || _boardProp == null) return false;

        try
        {
            object? board = _boardProp.GetValue(_overseerSys);
            if (board == null) return false;

            foreach (var pen in EnumeratePens(board))
            {
                if (pen == null) continue;
                var pt = pen.GetType();
                if (!TryReadUInt64(pt, pen, "Slave", out ulong slave) || slave != lastingId) continue;

                bool away = TryReadBool(pt, pen, "Away", out bool a) && a;
                bool onLoan = TryReadBool(pt, pen, "OnLoan", out bool l)
                    ? l
                    : TryReadDouble(pt, pen, "LoanUntil", out double until) && !double.IsNaN(until);
                if (away || onLoan) return true;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }

        return false;
    }

    /// <summary>
    /// Cleans up Open Arms state for a captive that has been removed from the world after export:
    /// quells rebellion plots, releases the <c>CaptiveLedger</c> entry to prevent ghost leaks,
    /// and clears slave state on matching Overseer pens while keeping the pens attached to their desks.
    /// </summary>
    public void ReleaseExportedCaptive(ulong lastingId)
    {
        if (lastingId == 0) return;

        // 1. Rebellion plots / active rebels
        if (_rebellionSys != null && _quellMethod != null)
        {
            try
            {
                _quellMethod.Invoke(_rebellionSys, [lastingId]);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }

        // 2. CaptiveLedger record release (prevents permanent ghost entry after LastingIds removal)
        if (_captiveSys != null && _ledgerField != null && _ledgerReleaseMethod != null)
        {
            try
            {
                object? ledger = _ledgerField.GetValue(_captiveSys);
                if (ledger != null)
                {
                    var records = _ledgerRecordsProp?.GetValue(ledger) as IDictionary
                        ?? _ledgerRecordsField?.GetValue(ledger) as IDictionary;
                    if (records == null || records.Contains(lastingId))
                        _ledgerReleaseMethod.Invoke(ledger, [lastingId]);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }

        // 3. OverseerBoard pens (clear slave fields without detaching the pen from its desk)
        if (_overseerSys != null && _boardProp != null)
        {
            try
            {
                object? board = _boardProp.GetValue(_overseerSys);
                if (board != null)
                {
                    foreach (var pen in EnumeratePens(board))
                    {
                        if (pen == null) continue;
                        var pt = pen.GetType();
                        if (!TryReadUInt64(pt, pen, "Slave", out ulong slave) || slave != lastingId) continue;

                        TrySetProperty(pt, pen, "Slave", 0UL);
                        TrySetProperty(pt, pen, "Checked", 0UL);
                        TrySetProperty(pt, pen, "Away", false);
                        TrySetProperty(pt, pen, "LoanUntil", double.NaN);
                        TrySetProperty(pt, pen, "Borrower", 0UL);
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }
    }

    static IEnumerable<object?> EnumeratePens(object board)
    {
        var bt = board.GetType();
        if (bt.GetProperty("AllPens", AnyInstance)?.GetValue(board) is IEnumerable allPens)
        {
            var snapshot = new List<object?>();
            foreach (var p in allPens) snapshot.Add(p);
            return snapshot;
        }

        var fallback = new List<object?>();
        if (bt.GetProperty("Desks", AnyInstance)?.GetValue(board) is IDictionary desks)
        {
            foreach (var desk in desks.Values)
            {
                if (desk == null) continue;
                if (desk.GetType().GetProperty("Pens", AnyInstance)?.GetValue(desk) is not IEnumerable pens) continue;
                foreach (var p in pens) fallback.Add(p);
            }
        }
        return fallback;
    }

    static bool TryReadUInt64(Type type, object target, string name, out ulong value)
    {
        value = 0;
        try
        {
            var prop = type.GetProperty(name, AnyInstance);
            if (prop?.GetValue(target) is ulong u)
            {
                value = u;
                return true;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        return false;
    }

    static bool TryReadBool(Type type, object target, string name, out bool value)
    {
        value = false;
        try
        {
            var prop = type.GetProperty(name, AnyInstance);
            if (prop?.GetValue(target) is bool b)
            {
                value = b;
                return true;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        return false;
    }

    static bool TryReadDouble(Type type, object target, string name, out double value)
    {
        value = double.NaN;
        try
        {
            var prop = type.GetProperty(name, AnyInstance);
            if (prop?.GetValue(target) is double d)
            {
                value = d;
                return true;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        return false;
    }

    static void TrySetProperty(Type type, object target, string name, object value)
    {
        try
        {
            var prop = type.GetProperty(name, AnyInstance);
            if (prop is { CanWrite: true })
                prop.SetValue(target, value);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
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
