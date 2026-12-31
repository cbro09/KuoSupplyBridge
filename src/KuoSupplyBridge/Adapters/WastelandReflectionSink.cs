using System.Reflection;
using KuoSupplyBridge.Core;

namespace KuoSupplyBridge.Adapters;

/// <summary>
/// Zero-compile-dependency reflection adapter for The Wasteland Remembers
/// (<c>LivingWasteland.MeitouMod.WastelandApi</c> v1–v11).
/// Fails closed if TWR is absent, older than expected, or changes method signatures.
/// </summary>
public sealed class WastelandReflectionSink : IWastelandSink
{
    const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    readonly Action<string> _log;

    Type? _apiType;
    PropertyInfo? _versionProp;
    FieldInfo? _versionField;
    PropertyInfo? _readyProp;
    MethodInfo? _reportAtNodeMethod;
    MethodInfo? _reportMethod;
    MethodInfo? _noteMethod;
    MethodInfo? _forgiveMethod;
    MethodInfo? _postJobMethod;
    MethodInfo? _closeJobMethod;

    bool _triedBind;
    bool _bound;
    int _apiVersion;
    string _status = "not bound";

    public bool IsBound => _bound;
    public int ApiVersion => _apiVersion;
    public string StatusText => _status;

    public bool IsActive
    {
        get
        {
            if (!_bound || _readyProp == null) return false;
            try
            {
                return _readyProp.GetValue(null) is true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return false;
            }
        }
    }

    public WastelandReflectionSink(Action<string> log) => _log = log;

    public bool TryBind()
    {
        if (_bound) return true;
        if (_triedBind) return false;
        _triedBind = true;

        try
        {
            var asm = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "LivingWastelandMeitou", StringComparison.Ordinal));
            if (asm == null)
            {
                _status = "LivingWastelandMeitou assembly not loaded";
                return false;
            }

            _apiType = asm.GetType("LivingWasteland.MeitouMod.WastelandApi");
            if (_apiType == null)
            {
                _status = "WastelandApi type not found";
                return false;
            }

            _versionProp = _apiType.GetProperty("Version", AnyStatic);
            _versionField = _apiType.GetField("Version", AnyStatic);
            _readyProp = _apiType.GetProperty("Ready", AnyStatic);

            _reportAtNodeMethod = _apiType.GetMethod("ReportAtNode", AnyStatic,
                [typeof(string), typeof(string), typeof(string), typeof(string), typeof(int), typeof(string)]);
            _reportMethod = _apiType.GetMethod("Report", AnyStatic,
                [typeof(string), typeof(string), typeof(string), typeof(string), typeof(int), typeof(string)]);
            _noteMethod = _apiType.GetMethod("Note", AnyStatic, [typeof(string)]);
            _forgiveMethod = _apiType.GetMethod("Forgive", AnyStatic, [typeof(string), typeof(double), typeof(string)]);
            _postJobMethod = _apiType.GetMethod("PostJob", AnyStatic,
                [typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(string)]);
            _closeJobMethod = _apiType.GetMethod("CloseJob", AnyStatic, [typeof(string), typeof(string)]);

            if (_readyProp == null)
            {
                _status = "WastelandApi.Ready property missing";
                return false;
            }

            object? rawVer = _versionField?.GetValue(null) ?? _versionProp?.GetValue(null);
            _apiVersion = rawVer is int v ? v : 0;

            var caps = new List<string>();
            if (_reportAtNodeMethod != null || _reportMethod != null) caps.Add("news");
            if (_noteMethod != null) caps.Add("notes");
            if (_forgiveMethod != null) caps.Add("forgive");
            if (_postJobMethod != null && _closeJobMethod != null) caps.Add("jobs");

            _bound = true;
            _status = caps.Count > 0
                ? $"linked to WastelandApi v{_apiVersion} ({string.Join(", ", caps)})"
                : $"linked to WastelandApi v{_apiVersion}";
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

    public bool ReportAtNode(string nodeId, string kind, string faction, string text, int weight, string source)
    {
        if (!_bound || string.IsNullOrWhiteSpace(nodeId) || string.IsNullOrWhiteSpace(kind)) return false;
        try
        {
            int clamped = Math.Clamp(weight, 0, 100);
            if (_reportAtNodeMethod != null)
                return _reportAtNodeMethod.Invoke(null, [nodeId, kind, faction ?? "", text ?? "", clamped, source ?? ""]) is true;
            if (_reportMethod != null)
                return _reportMethod.Invoke(null, [kind, nodeId, faction ?? "", text ?? "", clamped, source ?? ""]) is true;
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    public bool Note(string text)
    {
        if (!_bound || _noteMethod == null || string.IsNullOrWhiteSpace(text)) return false;
        try
        {
            return _noteMethod.Invoke(null, [text]) is true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    public bool Forgive(string faction, double amount, string reason)
    {
        if (!_bound || _forgiveMethod == null || string.IsNullOrWhiteSpace(faction) || !(amount > 0) || !double.IsFinite(amount))
            return false;
        try
        {
            return _forgiveMethod.Invoke(null, [faction, amount, reason ?? ""]) is true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    public bool PostJob(string id, string title, string giver, string place, string objective, string reward, string source)
    {
        if (!_bound || _postJobMethod == null || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title))
            return false;
        try
        {
            return _postJobMethod.Invoke(null, [id, title, giver ?? "", place ?? "", objective ?? "", reward ?? "", source ?? ""]) is true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    public bool CloseJob(string id, string source)
    {
        if (!_bound || _closeJobMethod == null || string.IsNullOrWhiteSpace(id)) return false;
        try
        {
            return _closeJobMethod.Invoke(null, [id, source ?? ""]) is true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }
}
