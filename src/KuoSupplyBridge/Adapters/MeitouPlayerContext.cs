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

    public bool IsAnyPlayerNear(float x, float z, double radius) => GetNearbyPlayerFactions(x, z, radius).Count > 0;

    public IReadOnlyList<int> GetNearbyPlayerFactions(float x, float z, double radius)
    {
        if (_world is not { } world || !(radius > 0) || !double.IsFinite(radius)) return [];

        try
        {
            var chars = world.Characters;
            var hot = chars.Previous;
            int count = Math.Min(chars.Count, hot.Length);
            double r2 = radius * radius;
            SortedSet<int>? found = null;

            for (int i = 0; i < count; i++)
            {
                if (!hot[i].Alive) continue;
                var cold = chars.Cold(i);
                if (cold is not { IsPlayer: true }) continue;

                double dx = hot[i].Position.X - x;
                double dz = hot[i].Position.Z - z;
                if (dx * dx + dz * dz <= r2)
                {
                    found ??= [];
                    found.Add(cold.Faction >= 0 ? cold.Faction : -1);
                }
            }
            return found is null ? [] : [.. found];
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return [];
        }
    }

    public IReadOnlyList<int> GetActivePlayerFactions()
    {
        if (_world is not { } world) return [];

        try
        {
            var list = new List<int>();
            var seen = new HashSet<int>();
            var factions = world.Players.Factions;
            for (int i = 0; i < factions.Count; i++)
            {
                var f = factions[i];
                if (!f.Exists || f.Dissolved) continue;
                if (seen.Add(f.Index)) list.Add(f.Index);
            }
            if (list.Count == 0 && world.Player is { Exists: true } p && p.Faction >= 0)
                list.Add(p.Faction);
            list.Sort();
            return list;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return [];
        }
    }

    public bool PayCats(long cats) => PayCatsToFaction(-1, cats);

    public bool PayCatsToFaction(int factionIndex, long cats)
    {
        if (_world is not { } world || cats <= 0) return false;

        try
        {
            var factions = world.Players.Factions;
            if (factionIndex >= 0)
            {
                for (int i = 0; i < factions.Count; i++)
                {
                    var f = factions[i];
                    if (f.Index == factionIndex && f.Exists && !f.Dissolved)
                    {
                        f.Money += cats;
                        return true;
                    }
                }
            }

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

    public bool AdjustFactionRelation(string factionIdOrName, float delta) => AdjustFactionRelationForFaction(-1, factionIdOrName, delta);

    public bool AdjustFactionRelationForFaction(int factionIndex, string factionIdOrName, float delta)
    {
        if (_world is not { } world || _population?.Relations is not { } rels) return false;
        if (string.IsNullOrWhiteSpace(factionIdOrName) || !float.IsFinite(delta) || delta == 0f) return false;

        try
        {
            int targetIdx = rels.IndexOf(factionIdOrName);
            if (targetIdx < 0) targetIdx = rels.Find(factionIdOrName);
            int actorIdx = factionIndex >= 0
                ? factionIndex
                : (world.Player.Faction >= 0 ? world.Player.Faction : _population.PlayerFaction);
            if (targetIdx < 0 || actorIdx < 0 || targetIdx == actorIdx) return false;

            rels.Add(actorIdx, targetIdx, Math.Clamp(delta, -25f, 25f));
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    public int ResolveFactionIndex(string factionIdOrName)
    {
        if (string.IsNullOrWhiteSpace(factionIdOrName)) return -1;

        try
        {
            if (_population?.Relations is { } rels)
            {
                int idx = rels.IndexOf(factionIdOrName);
                if (idx < 0) idx = rels.Find(factionIdOrName);
                if (idx >= 0) return idx;
            }

            if (_world is { } world)
            {
                var factions = world.Players.Factions;
                for (int i = 0; i < factions.Count; i++)
                {
                    var f = factions[i];
                    if (!f.Exists || f.Dissolved) continue;
                    if (string.Equals(f.FactionName, factionIdOrName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(f.FactionTag, factionIdOrName, StringComparison.OrdinalIgnoreCase))
                        return f.Index;
                }
            }
            return -1;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return -1;
        }
    }
}
