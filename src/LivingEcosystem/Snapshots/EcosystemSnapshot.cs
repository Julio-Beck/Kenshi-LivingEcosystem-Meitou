using LivingEcosystem.Core;
using LivingEcosystem.Core.Models;

namespace LivingEcosystem.Snapshots;

/// <summary>
/// Immutable host-thread snapshot published via ISnapshotSource (WorldSnapshot.Extras).
/// UI extensions, colored territory overlays, native panels, frame notifications, and console commands read this safely without touching World.
/// </summary>
public sealed class EcosystemSnapshot
{
    public ulong StrategicTick { get; init; }
    public string Summary { get; init; } = string.Empty;
    public IReadOnlyList<TownSnapshotView> Towns { get; init; } = Array.Empty<TownSnapshotView>();
    public IReadOnlyList<FactionSnapshotView> Factions { get; init; } = Array.Empty<FactionSnapshotView>();
    public IReadOnlyList<CaravanSnapshotView> Caravans { get; init; } = Array.Empty<CaravanSnapshotView>();
    public IReadOnlyList<MarchingArmyView> ActiveArmies { get; init; } = Array.Empty<MarchingArmyView>();
    public IReadOnlyList<string> RecentEvents { get; init; } = Array.Empty<string>();
    public IReadOnlyList<MajorEventView> MajorEvents { get; init; } = Array.Empty<MajorEventView>();

    public static EcosystemSnapshot FromEngine(
        StrategicSimulationEngine engine,
        IReadOnlyList<MarchingArmyView>? activeArmies = null)
    {
        var state = engine.State;

        var towns = new List<TownSnapshotView>(state.Towns.Count);
        var townSpan = state.GetTownsSpan();
        for (int i = 0; i < townSpan.Length; i++)
        {
            var t = townSpan[i];
            string ownerName = state.Factions.TryGetValue(t.OwnerFactionId, out var ownerFac)
                ? ownerFac.Name
                : t.OwnerFactionId;
            string origName = state.Factions.TryGetValue(t.OriginalCultureFactionId, out var origFac)
                ? origFac.Name
                : t.OriginalCultureFactionId;

            towns.Add(new TownSnapshotView(
                t.TownId,
                t.Name,
                t.OwnerFactionId,
                ownerName,
                t.OriginalCultureFactionId,
                origName,
                t.IsCapital,
                t.X,
                t.Z,
                t.IsRazed,
                t.IsUnderSiege,
                t.HasShortage(CommodityCategory.Food),
                t.HasShortage(CommodityCategory.Medical),
                t.GarrisonStrength,
                t.GarrisonMax,
                t.GetEquipmentTierLabel(),
                t.Unrest,
                t.GetPriceMultiplier(CommodityCategory.Food),
                t.GetPriceMultiplier(CommodityCategory.Medical)));
        }

        var factions = new List<FactionSnapshotView>(state.Factions.Count);
        var factionSpan = state.GetFactionsSpan();
        for (int i = 0; i < factionSpan.Length; i++)
        {
            var f = factionSpan[i];
            string? overlordName = null;
            if (!string.IsNullOrEmpty(f.OverlordFactionId) &&
                state.Factions.TryGetValue(f.OverlordFactionId, out var ov))
            {
                overlordName = ov.Name;
            }

            string warNames = f.ActiveWars.Count == 0
                ? "None"
                : string.Join(", ", f.ActiveWars.Select(wid =>
                    state.Factions.TryGetValue(wid, out var wf) ? wf.Name : wid));

            factions.Add(new FactionSnapshotView(
                f.FactionId,
                f.Name,
                f.Cats,
                f.Supplies,
                f.Manpower,
                f.DesperationIndex,
                f.GlobalThreatIndex,
                f.Overextension,
                f.IsEradicated,
                f.OverlordFactionId,
                overlordName,
                f.IsFalseSubmission,
                f.TaxReliefActive,
                f.PoliticalHostagesHeldByOverlord > 0,
                f.OverlordGarrisonPresent,
                f.TrustWithOverlord,
                f.ActiveCrisisMeasures.ToString(),
                f.ActiveWars.Count,
                warNames,
                f.VassalFactionIds.Count));
        }

        var caravans = new List<CaravanSnapshotView>(state.ActiveCaravans.Count);
        for (int i = 0; i < state.ActiveCaravans.Count; i++)
        {
            var c = state.ActiveCaravans[i];
            if (c.IsIntercepted || c.IsCompleted) continue;
            caravans.Add(new CaravanSnapshotView(
                c.OrderId,
                c.OriginTownId,
                c.DestinationTownId,
                c.Commodity.ToString(),
                c.Quantity,
                c.Progress));
        }

        var events = new List<string>(Math.Min(12, state.RecentEvents.Count));
        int start = Math.Max(0, state.RecentEvents.Count - 12);
        for (int i = start; i < state.RecentEvents.Count; i++)
        {
            var e = state.RecentEvents[i];
            events.Add($"[#{e.Sequence}][T{e.Tick}] {e.Summary}");
        }

        var majorEvents = new List<MajorEventView>();
        int majorStart = Math.Max(0, state.RecentEvents.Count - 32);
        for (int i = majorStart; i < state.RecentEvents.Count; i++)
        {
            var ev = state.RecentEvents[i];
            if (ev.Kind is EcosystemEventKind.TownConquered
                or EcosystemEventKind.TownRazed
                or EcosystemEventKind.FactionEradicated
                or EcosystemEventKind.CoordinatedCoup
                or EcosystemEventKind.FactionsUnified
                or EcosystemEventKind.ContainmentCoalition
                or EcosystemEventKind.PunitiveExpedition)
            {
                majorEvents.Add(new MajorEventView(ev.Sequence, ev.Summary));
            }
        }

        return new EcosystemSnapshot
        {
            StrategicTick = state.StrategicTick,
            Summary = engine.BuildStatusSummary(),
            Towns = towns,
            Factions = factions,
            Caravans = caravans,
            ActiveArmies = activeArmies ?? Array.Empty<MarchingArmyView>(),
            RecentEvents = events,
            MajorEvents = majorEvents
        };
    }

    public FactionSnapshotView? FindFaction(string factionId)
    {
        for (int i = 0; i < Factions.Count; i++)
        {
            if (string.Equals(Factions[i].FactionId, factionId, StringComparison.Ordinal))
                return Factions[i];
        }
        return null;
    }

    public TownSnapshotView? FindTown(string townId)
    {
        for (int i = 0; i < Towns.Count; i++)
        {
            if (string.Equals(Towns[i].TownId, townId, StringComparison.Ordinal))
                return Towns[i];
        }
        return null;
    }

    public TownSnapshotView? FindNearestTown(float x, float z, float maxRadius)
    {
        float bestDistSq = maxRadius * maxRadius;
        TownSnapshotView? best = null;
        for (int i = 0; i < Towns.Count; i++)
        {
            var t = Towns[i];
            float dx = t.X - x;
            float dz = t.Z - z;
            float dSq = dx * dx + dz * dz;
            if (dSq <= bestDistSq)
            {
                bestDistSq = dSq;
                best = t;
            }
        }
        return best;
    }
}

public sealed record MajorEventView(long Sequence, string Summary);

public sealed record MarchingArmyView(
    int PlatoonId,
    string AttackerFactionId,
    string AttackerName,
    string TargetTownId,
    string TargetTownName,
    float X,
    float Z,
    bool Arrived);

public sealed record DialogueReadout(
    ulong StrategicTick,
    bool AnyTownShortage,
    double MaxFactionDesperation)
{
    public static readonly DialogueReadout Empty = new(0, false, 0.0);

    public static DialogueReadout FromState(StrategicWorldState state)
    {
        bool anyShortage = false;
        var towns = state.GetTownsSpan();
        for (int i = 0; i < towns.Length; i++)
        {
            var t = towns[i];
            if (!t.IsRazed && (t.HasShortage(CommodityCategory.Food) || t.HasShortage(CommodityCategory.Medical)))
            {
                anyShortage = true;
                break;
            }
        }

        double maxDesp = 0.0;
        var factions = state.GetFactionsSpan();
        for (int i = 0; i < factions.Length; i++)
        {
            var f = factions[i];
            if (!f.IsEradicated && f.DesperationIndex > maxDesp)
            {
                maxDesp = f.DesperationIndex;
            }
        }

        return new DialogueReadout(state.StrategicTick, anyShortage, maxDesp);
    }
}

public sealed record TownSnapshotView(
    string TownId,
    string Name,
    string OwnerFactionId,
    string OwnerName,
    string OriginalCultureFactionId,
    string OriginalCultureName,
    bool IsCapital,
    float X,
    float Z,
    bool IsRazed,
    bool IsUnderSiege,
    bool FoodShortage,
    bool MedShortage,
    int GarrisonStrength,
    int GarrisonMax,
    string EquipmentTier,
    double Unrest,
    double FoodPriceMult,
    double MedPriceMult);

public sealed record FactionSnapshotView(
    string FactionId,
    string Name,
    long Cats,
    double Supplies,
    int Manpower,
    double DesperationIndex,
    double GlobalThreatIndex,
    double Overextension,
    bool IsEradicated,
    string? OverlordFactionId,
    string? OverlordName,
    bool IsFalseSubmission,
    bool TaxReliefActive,
    bool HostagesHeld,
    bool GarrisonedByOverlord,
    double TrustWithOverlord,
    string CrisisMeasures,
    int ActiveWars,
    string ActiveWarNames,
    int VassalCount);

public sealed record CaravanSnapshotView(
    long OrderId,
    string OriginTownId,
    string DestinationTownId,
    string Commodity,
    double Quantity,
    double Progress);
