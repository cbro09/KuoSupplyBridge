using KuoSupplyBridge.Core;
using Meitou.Simulation;
using Meitou.Simulation.Population;

namespace KuoSupplyBridge.Adapters;

/// <summary>
/// Lightweight adapter giving <see cref="BridgeEngine"/> read-only player proximity checks,
/// player-faction Cats payout, and faction relation adjustments on the active <see cref="World"/>.
/// </summary>
public sealed class MeitouPlayerContext : IPlayerContext
{
    readonly PopulationData? _population;
    World? _world;

    public MeitouPlayerContext(PopulationData? population = null) => _population = population;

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

    public bool AdjustFactionRelation(string factionIdOrName, float delta)
    {
        if (_world is not { } world || _population?.Relations is not { } rels) return false;
        if (string.IsNullOrWhiteSpace(factionIdOrName) || !float.IsFinite(delta) || delta == 0f) return false;

        try
        {
            int targetIdx = rels.IndexOf(factionIdOrName);
            if (targetIdx < 0) targetIdx = rels.Find(factionIdOrName);
            int playerIdx = world.Player.Faction >= 0 ? world.Player.Faction : _population.PlayerFaction;
            if (targetIdx < 0 || playerIdx < 0 || targetIdx == playerIdx) return false;

            rels.Add(playerIdx, targetIdx, Math.Clamp(delta, -25f, 25f));
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }
}
