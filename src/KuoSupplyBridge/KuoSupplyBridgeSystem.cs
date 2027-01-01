using KuoSupplyBridge.Adapters;
using KuoSupplyBridge.Core;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Population;

namespace KuoSupplyBridge;

/// <summary>
/// Per-world tick system driving <see cref="BridgeEngine"/> once per game hour and persisting bridge state in the save sidecar.
/// </summary>
public sealed class KuoSupplyBridgeSystem : ITickSystem, IModSaveData
{
    public const string SystemName = "kuo-supply-bridge";

    readonly BridgeSettings _settings;
    readonly Action<string> _log;
    readonly SupplyLinesReflectionSink _supply;
    readonly KuoReflectionSource _kuo;
    readonly WastelandReflectionSink _wasteland;
    readonly MeitouPlayerContext _player;
    readonly ServiceRecordReflectionSource _serviceRecord;
    readonly OpenArmsReflectionSource _openArms;
    readonly BridgeEngine _engine;
    readonly Func<bool>? _ensureArmyPatch;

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

    public KuoSupplyBridgeSystem(
        PopulationData? population,
        BridgeSettings settings,
        Action<string> log,
        Func<bool>? ensureArmyPatch = null)
    {
        _settings = settings;
        _log = log;
        _ensureArmyPatch = ensureArmyPatch;
        _supply = new SupplyLinesReflectionSink(log);
        _kuo = new KuoReflectionSource(population, _supply.FindNodeByName, log);
        _wasteland = new WastelandReflectionSink(log);
        _player = new MeitouPlayerContext(population);
        _serviceRecord = new ServiceRecordReflectionSource(log);
        _openArms = new OpenArmsReflectionSource(log);
        _engine = new BridgeEngine(_kuo, _supply, log, _wasteland, _player, _serviceRecord, _openArms);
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
            TryEnsureLateArmyPatch();
            _engine.StepHour(BridgeConfigSnapshot.From(_settings), 1, currentDay);
            LogBindSummaryIfReady(isFirstTick: true);
            return;
        }

        if (hours < _lastHour + 1.0) return;

        int elapsed = Math.Clamp((int)Math.Floor(hours - _lastHour), 1, 24);
        _lastHour = Math.Floor(hours);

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
        TryEnsureLateArmyPatch();
        _engine.StepHour(BridgeConfigSnapshot.From(_settings), elapsed, currentDay);
        LogBindSummaryIfReady(isFirstTick: false);

        int day = currentDay;
        if (_settings.DailyLog && day != _lastSummaryDay)
        {
            _lastSummaryDay = day;
            _log($"day {day}: {_engine.Summary()}");
        }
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
        $"SupplyLines: {_supply.StatusText} (active={_supply.IsActive}, deep={_supply.HasDeepWorldHooks}) | " +
        $"TWR: {_wasteland.StatusText} (active={_wasteland.IsActive}, contracts={_engine.ActiveContracts.Count}) | " +
        $"SR: {_serviceRecord.StatusText} (active={_serviceRecord.IsActive}) | " +
        $"OpenArms: {_openArms.StatusText} (active={_openArms.IsActive}) | " +
        $"armyPatch={KuoReflectionSource.IsArmyPatchInstalled}";

    public string TestLinkReport()
    {
        _kuo.RetryBind();
        _kuo.TryBind();
        _supply.RetryBind();
        _supply.TryBind();
        _wasteland.RetryBind();
        _wasteland.TryBind();
        _serviceRecord.RetryBind();
        _serviceRecord.TryBind();
        _openArms.RetryBind();
        _openArms.TryBind();
        if (!KuoReflectionSource.IsArmyPatchInstalled && _kuo.IsBound)
        {
            _triedLateArmyPatch = false;
            TryEnsureLateArmyPatch();
        }
        return FormatLinkStatus();
    }

    public double ArmyMultiplier(string nationKey) =>
        _engine.ComputeArmyMultiplier(BridgeConfigSnapshot.From(_settings), nationKey);

    public string StatusReport() =>
        $"{_engine.Summary()} | kuo={_kuo.StatusText} | supply={_supply.StatusText} (deep={_supply.HasDeepWorldHooks}) | " +
        $"twr={_wasteland.StatusText} (contracts={_engine.ActiveContracts.Count}) | sr={_serviceRecord.StatusText} | " +
        $"oa={_openArms.StatusText} | armyPatch={KuoReflectionSource.IsArmyPatchInstalled}";

    public void Write(Stream stream) => _engine.Write(stream);
    public void Read(Stream stream) => _engine.Read(stream);
}
