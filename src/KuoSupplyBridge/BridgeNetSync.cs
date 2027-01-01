using KuoSupplyBridge.Core;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Network;

namespace KuoSupplyBridge;

/// <summary>
/// Player command toggling whether a specific caged captive is explicitly queued for sale
/// on Fiefdom caravans bound for Slaver NPC towns.
/// </summary>
public sealed record ToggleMarkForSaleCommand(ulong CaptiveLastingId, string CageSiteId) : SimCommand, IPausedCommand;

/// <summary>
/// Replicated snapshot extra carrying the server-authoritative Mark-for-Sale queue
/// and live Supply Lines <c>Good.Labour</c> market rates for Slaver NPC towns.
/// </summary>
public sealed record BridgeUiSnapshot(
    IReadOnlyList<ulong> MarkedForSale,
    IReadOnlyList<SlaverRateEntry> SlaverRates)
{
    public static readonly BridgeUiSnapshot Empty = new([], []);
}

/// <summary>
/// Client-side cache updated via <see cref="ModContext.AddFrame"/> so the cage UI button
/// always reflects the authoritative server state in multiplayer and solo play.
/// </summary>
public static class BridgeUiClient
{
    static volatile BridgeUiSnapshot _current = BridgeUiSnapshot.Empty;
    static volatile HashSet<ulong> _markedSet = [];

    public static IReadOnlyList<SlaverRateEntry> SlaverRates => _current.SlaverRates;

    public static bool IsMarked(ulong lastingId) =>
        lastingId != 0 && _markedSet.Contains(lastingId);

    public static void OnFrame(ModFrame frame)
    {
        try
        {
            var snap = frame.Snapshot;
            if (snap is null) return;
            if (snap.Extra<BridgeUiSnapshot>() is { } extra)
                Apply(extra);
        }
        catch
        {
            // Never disrupt the frame loop if an extra payload is absent.
        }
    }

    internal static void Apply(BridgeUiSnapshot extra)
    {
        _current = extra;
        var set = new HashSet<ulong>(extra.MarkedForSale.Count);
        for (int i = 0; i < extra.MarkedForSale.Count; i++)
            set.Add(extra.MarkedForSale[i]);
        _markedSet = set;
    }

    public static void Reset()
    {
        _current = BridgeUiSnapshot.Empty;
        _markedSet = [];
    }
}

/// <summary>
/// Registers KuoSupplyBridge's replicated command and snapshot extra codecs with MeitouClient API 11.
/// </summary>
public static class BridgeNetSync
{
    public const string SnapshotExtraName = "kuobridge-ui";
    public const string MarkForSaleCommandName = "kuobridge-mark-sale";

    public static void Register(ModContext context)
    {
        context.RegisterSnapshotExtra(SnapshotExtraName, new BridgeUiSnapshotCodec());
        context.RegisterCommand(
            MarkForSaleCommandName,
            new ToggleMarkForSaleCodec(),
            (w, cmd) => ValidSeat(w, cmd) && cmd.CaptiveLastingId != 0 && cmd.CageSiteId is { Length: > 0 and <= 160 });
        context.AddFrame(BridgeUiClient.OnFrame);
    }

    static bool ValidSeat(World w, SimCommand cmd)
    {
        try
        {
            var seat = w.Players.SeatOf(cmd);
            if (seat is not null)
                return seat.Faction is { Exists: true, Dissolved: false };
            return w.Player.Exists;
        }
        catch
        {
            return false;
        }
    }
}

public sealed class ToggleMarkForSaleCodec : ICommandCodec<ToggleMarkForSaleCommand>
{
    public void Write(BinaryWriter w, ToggleMarkForSaleCommand cmd)
    {
        w.Write(cmd.CaptiveLastingId);
        w.Write(cmd.CageSiteId ?? "");
    }

    public ToggleMarkForSaleCommand Read(BinaryReader r, long tick) =>
        new(r.ReadUInt64(), r.ReadString()) { Tick = tick };
}

public sealed class BridgeUiSnapshotCodec : ISnapshotExtraCodec<BridgeUiSnapshot>
{
    internal const int WireVersion = 1;
    const int MaxMarked = 4096;
    const int MaxRates = 256;

    public void Write(BinaryWriter w, BridgeUiSnapshot extra)
    {
        w.Write(WireVersion);
        var marked = extra.MarkedForSale ?? [];
        int mCount = Math.Min(marked.Count, MaxMarked);
        w.Write(mCount);
        for (int i = 0; i < mCount; i++)
            w.Write(marked[i]);

        var rates = extra.SlaverRates ?? [];
        int rCount = Math.Min(rates.Count, MaxRates);
        w.Write(rCount);
        for (int i = 0; i < rCount; i++)
        {
            var r = rates[i];
            w.Write(r.NodeId ?? "");
            w.Write(r.TownName ?? "");
            w.Write(r.Multiplier);
        }
    }

    public BridgeUiSnapshot Read(BinaryReader r)
    {
        int ver = r.ReadInt32();
        if (ver != WireVersion) return BridgeUiSnapshot.Empty;

        int mCount = Math.Clamp(r.ReadInt32(), 0, MaxMarked);
        var marked = new List<ulong>(mCount);
        for (int i = 0; i < mCount; i++)
        {
            ulong lid = r.ReadUInt64();
            if (lid != 0) marked.Add(lid);
        }

        int rCount = Math.Clamp(r.ReadInt32(), 0, MaxRates);
        var rates = new List<SlaverRateEntry>(rCount);
        for (int i = 0; i < rCount; i++)
        {
            string nodeId = r.ReadString();
            string name = r.ReadString();
            double mult = r.ReadDouble();
            if (!double.IsFinite(mult) || mult <= 0) mult = 1.0;
            rates.Add(new SlaverRateEntry(nodeId, name, mult));
        }

        return new BridgeUiSnapshot(marked, rates);
    }
}
