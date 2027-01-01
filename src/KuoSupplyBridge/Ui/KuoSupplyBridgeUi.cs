using Meitou.Game.Ui;
using Meitou.Simulation;
using Meitou.Simulation.Locks;

namespace KuoSupplyBridge.Ui;

/// <summary>
/// Native in-game building panel button on owned occupied cages allowing players to explicitly
/// toggle "Mark for Sale" on a captive so Fiefdom caravans only ever export chosen captives.
/// Shows live Supply Lines <c>Good.Labour</c> market multipliers in the tooltip.
/// </summary>
public sealed class KuoSupplyBridgeUi : IUiExtension
{
    public string Id => KuoSupplyBridgeMod.Id;
    public int ApiVersion => 1;

    public void Register(UiRegistration registration)
    {
        registration.AddBuildingActions(BuildCageActions);
    }

    static IEnumerable<UiBuildingAction> BuildCageActions(UiBuildingContext ctx)
    {
        var b = ctx.Building;
        if (!b.Owned || string.IsNullOrEmpty(b.SiteId)) yield break;

        var snap = ctx.Snapshot;
        if (snap.Cages is not { Count: > 0 }) yield break;

        CageSpot? matched = null;
        for (int i = 0; i < snap.Cages.Count; i++)
        {
            var c = snap.Cages[i];
            if (string.Equals(c.Id, b.SiteId, StringComparison.Ordinal))
            {
                matched = c;
                break;
            }
        }

        if (matched is null || matched.Occupant.IsNone) yield break;

        CharacterSnapshot? occ = null;
        for (int i = 0; i < snap.Characters.Count; i++)
        {
            var ch = snap.Characters[i];
            if (ch.Id == matched.Occupant)
            {
                occ = ch;
                break;
            }
        }

        if (occ is null || occ.IsPlayer || occ.LastingId.Value == 0) yield break;
        if (IsOwnedTownSlave(snap, matched.Owner, occ)) yield break;

        ulong lid = occ.LastingId.Value;
        string siteId = b.SiteId;
        bool marked = BridgeUiClient.IsMarked(lid);
        string ratesText = FormatRatesTooltip();

        string caption = marked ? "Queued for Sale (Cancel)" : "Mark for Sale";
        string tooltip = marked
            ? $"{occ.Name} is explicitly queued for sale on outgoing Fiefdom caravans bound for Slaver NPC towns. Click to cancel and keep them safe.{ratesText}"
            : $"Queue {occ.Name} for export on outgoing Fiefdom caravans bound for Slaver NPC towns (unmarked captives, recruits, enslaved workers, and slaves currently out working or on loan are never sold).{ratesText}";

        yield return new UiBuildingAction(
            caption,
            tooltip,
            () => ctx.Enqueue(new ToggleMarkForSaleCommand(lid, siteId) { Tick = ctx.Tick }))
        {
            Priority = 50,
        };
    }

    static bool IsOwnedTownSlave(WorldSnapshot snap, int cageOwnerFaction, CharacterSnapshot occ)
    {
        if (occ.Slave is not { State: not 0 } sv) return false;
        if (string.IsNullOrEmpty(sv.Owner) || snap.HumanFactions is not { Count: > 0 } humans) return false;

        for (int i = 0; i < humans.Count; i++)
        {
            var hf = humans[i];
            if (hf.Index != cageOwnerFaction) continue;
            return string.Equals(sv.Owner, hf.Name, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(sv.Owner, hf.Id, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    static string FormatRatesTooltip()
    {
        var rates = BridgeUiClient.SlaverRates;
        if (rates.Count == 0) return "";

        int take = Math.Min(3, rates.Count);
        var parts = new string[take];
        for (int i = 0; i < take; i++)
        {
            var r = rates[i];
            long estCats = (long)Math.Round(400.0 * r.Multiplier);
            parts[i] = $"{r.TownName} {r.Multiplier:0.00}x (~{estCats}c)";
        }
        return "\nTop labour markets: " + string.Join(" | ", parts);
    }
}
