using KuoSupplyBridge.Adapters;
using KuoSupplyBridge.Core;
using KuoSupplyBridge.Ui;
using Meitou.Modding;
using Meitou.Simulation;

namespace KuoSupplyBridge;

/// <summary>
/// Client + server MeitouClient mod entry point hooking KUO: Standalone, PZA's Supply Lines,
/// The Wasteland Remembers, PZA's Service Record, Open Arms, and Fiefdom.
/// Features active-participation (zero free money) war contracts, dynamic Supply Lines labour
/// slave pricing, MP-synced Mark-for-Sale cage button, and Fiefdom caravan marked-slave export.
/// </summary>
public sealed class KuoSupplyBridgeMod : IMod
{
    public const string Id = "cb.kuosupplybridge";
    public const string VersionString = "0.6.0";
    static volatile KuoSupplyBridgeSystem? s_current;

    public void Initialize(ModContext context)
    {
        var settings = new BridgeSettings();
        context.AddSettings(settings);

        BridgeNetSync.Register(context);
        context.AddUi(new KuoSupplyBridgeUi());

        bool EnsureArmyPatch() => KuoReflectionSource.TryInstallArmyPatch(
            context.Harmony,
            nation => s_current?.ArmyMultiplier(nation) ?? 1.0,
            context.Log);

        bool EnsureSlavePatches()
        {
            bool vanilla = SlaveTradePatches.TryInstall(
                context.Harmony,
                (world, captive, slaver, customer) => s_current?.OnNpcSlaveSold(world, captive, slaver, customer),
                (world, slaver) => s_current?.OnNpcSlaveBought(world, slaver),
                context.Log);
            bool openArms = OpenArmsSalePatch.TryInstall(
                context.Harmony,
                sale => s_current?.OnOpenArmsSlaveSold(sale),
                context.Log);
            return vanilla || openArms;
        }

        bool EnsureFiefdomBuyPatch() => FiefdomCaravanBuyPatch.TryInstall(
            context.Harmony,
            (world, destId, itemRecord, units) => s_current?.OnFiefdomCaravanBought(world, destId, itemRecord, units),
            context.Log);

        context.AddSystem(
            KuoSupplyBridgeSystem.SystemName,
            b =>
            {
                var sys = new KuoSupplyBridgeSystem(b.Data, settings, context.Log, EnsureArmyPatch, EnsureSlavePatches, EnsureFiefdomBuyPatch);
                s_current = sys;
                return sys;
            },
            SystemAnchor.End);

        // Optional Harmony patches (fail closed if KUO / Open Arms / Fiefdom are missing or signatures change).
        EnsureArmyPatch();
        EnsureSlavePatches();
        EnsureFiefdomBuyPatch();

        context.AddConsoleCommand(
            "kuobridge",
            "kuobridge [status|test-link]",
            "KuoSupplyBridge: inspect link status and counters across KUO, Supply Lines, TWR, Service Record, Open Arms, and Fiefdom.",
            ctx => ExecuteConsoleCommand(s_current, ctx.Arguments.Count > 0 ? ctx.Arguments[0] : null));

        context.AddDebugCommand(
            "KuoSupplyBridge: status",
            _ => s_current?.StatusReport() ?? "KuoSupplyBridge: no world loaded yet.");

        context.Log($"initialized (serverOnly=false, apiVersion=11, version={VersionString})");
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
