using KuoSupplyBridge.Adapters;
using KuoSupplyBridge.Core;
using Meitou.Modding;
using Meitou.Simulation;

namespace KuoSupplyBridge;

/// <summary>
/// Server-only MeitouClient mod entry point hooking KUO: Standalone wars and sieges into PZA's Supply Lines economy.
/// Strictly avoids client-only APIs so it can live in <c>/data/plugins/KuoSupplyBridge/</c> with zero client parity impact.
/// </summary>
public sealed class KuoSupplyBridgeMod : IMod
{
    public const string Id = "cb.kuosupplybridge";
    static volatile KuoSupplyBridgeSystem? s_current;

    public void Initialize(ModContext context)
    {
        var settings = new BridgeSettings();
        context.AddSettings(settings);

        context.AddSystem(
            KuoSupplyBridgeSystem.SystemName,
            b =>
            {
                var sys = new KuoSupplyBridgeSystem(b.Data, settings, context.Log);
                s_current = sys;
                return sys;
            },
            SystemAnchor.End);

        // Optional Harmony postfix on KUO Warfare.Army (fails closed if KUO is missing or changes signature).
        KuoReflectionSource.TryInstallArmyPatch(
            context.Harmony,
            nation => s_current?.ArmyMultiplier(nation) ?? 1.0,
            context.Log);

        context.AddConsoleCommand(
            "kuobridge",
            "kuobridge [status|test-link]",
            "KuoSupplyBridge: inspect link status and counters between KUO: Standalone and PZA's Supply Lines.",
            ctx =>
            {
                var sub = ctx.Arguments.Count > 0 ? ctx.Arguments[0].ToLowerInvariant() : "status";
                var cur = s_current;
                if (cur == null) return "KuoSupplyBridge: no world loaded yet.";

                return sub switch
                {
                    "test-link" =>
                        $"KUO: {(cur.Kuo.TryBind() ? cur.Kuo.StatusText : cur.Kuo.StatusText)} (active={cur.Kuo.IsActive}) | " +
                        $"SupplyLines: {(cur.Supply.TryBind() ? cur.Supply.StatusText : cur.Supply.StatusText)} (active={cur.Supply.IsActive}, deep={cur.Supply.HasDeepWorldHooks})",
                    _ => cur.StatusReport(),
                };
            });

        context.AddDebugCommand(
            "KuoSupplyBridge: status",
            _ => s_current?.StatusReport() ?? "KuoSupplyBridge: no world loaded yet.");

        context.Log("initialized (serverOnly=true, apiVersion=11, version=0.1.2)");
    }
}
