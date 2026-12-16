using LivingEcosystem.Core;
using LivingEcosystem.Core.Models;

namespace LivingEcosystem.Snapshots;

/// <summary>
/// Immutable host-thread snapshot published via ISnapshotSource (WorldSnapshot.Extras).
/// UI extensions, map markers, frame notifications (M1), and console commands read this safely without touching World.
/// </summary>
public sealed class EcosystemSnapshot
{
    public ulong StrategicTick { get; init; }
    public string Summary { get; init; } = string.Empty;
    public IReadOnlyList<TownSnapshotView> Towns { get; init; } = Array.Empty<TownSnapshotView>();
    public IReadOnlyList<FactionSnapshotView> Factions { get; init; } = Array.Empty<FactionSnapshotView>();
    public IReadOnlyList<CaravanSnapshotView> Caravans { get; init; } = Array.Empty<CaravanSnapshotView>();
    public IReadOnlyList<string> RecentEvents { get; init; } = Array.Empty<string>();
    public IReadOnlyList<MajorEventView> MajorEvents { get; init; } = Array.Empty<MajorEventView>();

    public static EcosystemSnapshot FromEngine(StrategicSimulationEngine engine)
    {
        var state = engine.State;
        var towns = new List<TownSnapshotView>(state.Towns.Count);
        foreach (var t in state.Towns.Values)
        {
            towns.Add(new TownSnapshotView(
                t.TownId,
                t.Name,
                t.OwnerFactionId,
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
        foreach (var f in state.Factions.Values)
        {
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
                f.IsFalseSubmission,
                f.ActiveCrisisMeasures.ToString(),
                f.ActiveWars.Count,
                f.VassalFactionIds.Count));
        }

        var caravans = new List<CaravanSnapshotView>(state.ActiveCaravans.Count);
        foreach (var c in state.ActiveCaravans)
        {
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
                or EcosystemEventKind.PunitiveExpedition
                or EcosystemEventKind.CaravanIntercepted)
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
            RecentEvents = events,
            MajorEvents = majorEvents
        };
    }
}

public sealed record MajorEventView(long Sequence, string Summary);

public sealed record DialogueReadout(
    ulong StrategicTick,
    bool AnyTownShortage,
    double MaxFactionDesperation)
{
    public static readonly DialogueReadout Empty = new(0, false, 0.0);

    public static DialogueReadout FromState(StrategicWorldState state)
    {
        bool anyShortage = false;
        foreach (var t in state.Towns.Values)
        {
            if (!t.IsRazed && (t.HasShortage(CommodityCategory.Food) || t.HasShortage(CommodityCategory.Medical)))
            {
                anyShortage = true;
                break;
            }
        }

        double maxDesp = 0.0;
        foreach (var f in state.Factions.Values)
        {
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
    bool IsFalseSubmission,
    string CrisisMeasures,
    int ActiveWars,
    int VassalCount);

public sealed record CaravanSnapshotView(
    long OrderId,
    string OriginTownId,
    string DestinationTownId,
    string Commodity,
    double Quantity,
    double Progress);
