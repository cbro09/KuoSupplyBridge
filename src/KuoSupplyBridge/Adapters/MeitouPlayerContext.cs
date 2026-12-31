using KuoSupplyBridge.Core;
using Meitou.Simulation;

namespace KuoSupplyBridge.Adapters;

/// <summary>
/// Lightweight adapter giving <see cref="BridgeEngine"/> read-only player proximity checks
/// and player-faction Cats payout on the active <see cref="World"/>.
/// </summary>
public sealed class MeitouPlayerContext : IPlayerContext
{
    World? _world;

    public void SetWorld(World? world) => _world = world;

    public bool IsAnyPlayerNear(float x, float z, double radius)
    {
        if (_world is not { } world || !(radius > 0) || !double.IsFinite(radius)) return false;

        try
        {
            var chars = world.Characters;
            var hot = chars.Previous;
            int count = Math.Min(chars.Count, hot.Length);
            double r2 = radius * radius;

            for (int i = 0; i < count; i++)
            {
                if (!hot[i].Alive) continue;
                var cold = chars.Cold(i);
                if (cold is not { IsPlayer: true }) continue;

                double dx = hot[i].Position.X - x;
                double dz = hot[i].Position.Z - z;
                if (dx * dx + dz * dz <= r2)
                    return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    public bool PayCats(long cats)
    {
        if (_world is not { } world || cats <= 0) return false;

        try
        {
            var factions = world.Players.Factions;
            for (int i = 0; i < factions.Count; i++)
            {
                var f = factions[i];
                if (!f.Exists || f.Dissolved) continue;
                f.Money += cats;
                return true;
            }

            if (world.Player is { Exists: true } p)
            {
                p.Money += cats;
                return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }
}
