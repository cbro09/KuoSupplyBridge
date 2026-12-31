using KuoSupplyBridge.Adapters;
using KuoSupplyBridge.Core;
using Meitou.Modding;
using Meitou.Simulation;

namespace KuoSupplyBridge;

/// <summary>
/// Server-only MeitouClient mod entry point hooking KUO: Standalone wars and sieges into PZA's Supply Lines economy
/// and The Wasteland Remembers (live war news + Jobs-tab wartime contracts).
/// Strictly avoids client-only APIs so it can live in <c>data/plugins/KuoSupplyBridge/</c> with zero client parity impact.
/// </summary>
public sealed class KuoSupplyBridgeMod : IMod
{
    public const string Id = "cb.kuosupplybridge";
    public const string VersionString = "0.2.0";
    static volatile KuoSupplyBridgeSystem? s_current;

    public void Initialize(ModContext context)
    {
        var settings = new BridgeSettings();
        context.AddSettings(settings);

        bool EnsureArmyPatch() => KuoReflectionSource.TryInstallArmyPatch(
            context.Harmony,
            nation => s_current?.ArmyMultiplier(nation) ?? 1.0,
            context.Log);

        context.AddSystem(
            KuoSupplyBridgeSystem.SystemName,
            b =>
            {
                var sys = new KuoSupplyBridgeSystem(b.Data, settings, context.Log, EnsureArmyPatch);
                s_current = sys;
                return sys;
            },
            SystemAnchor.End);

        // Optional Harmony postfix on KUO Warfare.Army (fails closed if KUO is missing or changes signature;
        // retried cleanly on first world tick if KUO loaded later in Workshop/solo load order).
        EnsureArmyPatch();

        context.AddConsoleCommand(
            "kuobridge",
            "kuobridge [status|test-link]",
            "KuoSupplyBridge: inspect link status and counters between KUO: Standalone, PZA's Supply Lines, and The Wasteland Remembers.",
            ctx => ExecuteConsoleCommand(s_current, ctx.Arguments.Count > 0 ? ctx.Arguments[0] : null));

        context.AddDebugCommand(
            "KuoSupplyBridge: status",
            _ => s_current?.StatusReport() ?? "KuoSupplyBridge: no world loaded yet.");

        context.Log($"initialized (serverOnly=true, apiVersion=11, version={VersionString})");
    }

    internal static string ExecuteConsoleCommand(KuoSupplyBridgeSystem? cur, string? subcommand)
    {
        if (cur == null) return "KuoSupplyBridge: no world loaded yet.";

        var sub = string.IsNullOrWhiteSpace(subcommand) ? "status" : subcommand.Trim().ToLowerInvariant();
        return sub switch
        {
            "test-link" => cur.TestLinkReport(),
            _ => cur.StatusReport(),
        };
    }
}
