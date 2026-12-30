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
    readonly BridgeEngine _engine;

    double _lastHour = double.NaN;
    int _lastSummaryDay = -1;

    public BridgeEngine Engine => _engine;
    public KuoReflectionSource Kuo => _kuo;
    public SupplyLinesReflectionSink Supply => _supply;

    public KuoSupplyBridgeSystem(PopulationData population, BridgeSettings settings, Action<string> log)
    {
        _settings = settings;
        _log = log;
        _supply = new SupplyLinesReflectionSink(log);
        _kuo = new KuoReflectionSource(population, _supply.FindNodeByName, log);
        _engine = new BridgeEngine(_kuo, _supply, log);
    }

    public void SlowWorld(World world)
    {
        if (!_settings.Enabled) return;

        double hours = world.GameHours;
        if (!double.IsFinite(hours)) return;

        int currentDay = (int)(hours / 24.0) + 1;

        if (double.IsNaN(_lastHour))
        {
            _lastHour = Math.Floor(hours);
            _supply.RetryBind();
            _kuo.RetryBind();
            _engine.StepHour(BridgeConfigSnapshot.From(_settings), 1, currentDay);
            return;
        }

        if (hours < _lastHour + 1.0) return;

        int elapsed = Math.Clamp((int)Math.Floor(hours - _lastHour), 1, 24);
        _lastHour = Math.Floor(hours);

        _supply.RetryBind();
        _kuo.RetryBind();
        _engine.StepHour(BridgeConfigSnapshot.From(_settings), elapsed, currentDay);

        int day = currentDay;
        if (_settings.DailyLog && day != _lastSummaryDay)
        {
            _lastSummaryDay = day;
            _log($"day {day}: {_engine.Summary()}");
        }
    }

    public double ArmyMultiplier(string nationKey) =>
        _engine.ComputeArmyMultiplier(BridgeConfigSnapshot.From(_settings), nationKey);

    public string StatusReport() =>
        $"{_engine.Summary()} | kuo={_kuo.StatusText} | supply={_supply.StatusText}";

    public void Write(Stream stream) => _engine.Write(stream);
    public void Read(Stream stream) => _engine.Read(stream);
}
