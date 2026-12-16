using LivingEcosystem.Core.Diagnostics;
using LivingEcosystem.Core.Models;

namespace LivingEcosystem.Core.Systems;

/// <summary>
/// Section 2: Dynamic Economy, Supply/Demand Price Fluctuation, and Profit-Driven Caravans.
/// </summary>
public sealed class EconomyEngine
{
    public const int MaxActiveCaravans = 24;

    public void Tick(StrategicWorldState state, EcosystemLogger? logger = null)
    {
        UpdateTownProductionAndConsumption(state, logger);
        AdvanceActiveCaravans(state, logger);
        GenerateProfitDrivenCaravans(state, logger);
    }

    private static void UpdateTownProductionAndConsumption(StrategicWorldState state, EcosystemLogger? logger)
    {
        foreach (var town in state.Towns.Values)
        {
            if (town.IsRazed) continue;

            double infraMult = 1.0 + (town.InfrastructureLevel - 1) * 0.25;
            double unrestPenalty = Math.Clamp(1.0 - (town.Unrest / 150.0), 0.35, 1.0);

            // Production per commodity
            for (int i = 0; i < TownState.CommodityCount; i++)
            {
                var cat = (CommodityCategory)i;
                double produced = town.GetProduction(cat) * infraMult * unrestPenalty;
                town.AddStockpile(cat, produced);
            }

            // Continuous consumption of Food & Medical (Section 2.1.2)
            double foodConsumed = (town.Population * 0.12) + (town.GarrisonStrength * 0.20);
            double medConsumed = (town.Population * 0.04) + (town.GarrisonStrength * (town.IsUnderSiege ? 0.18 : 0.06));
            double matConsumed = town.InfrastructureLevel * 1.5;

            town.AddStockpile(CommodityCategory.Food, -foodConsumed);
            town.AddStockpile(CommodityCategory.Medical, -medConsumed);
            town.AddStockpile(CommodityCategory.BuildingMaterials, -matConsumed);

            // Feed owner faction war pools & garrison quality from local stockpiles
            if (state.Factions.TryGetValue(town.OwnerFactionId, out var owner) && !owner.IsEradicated)
            {
                if (town.HasShortage(CommodityCategory.Food) || town.HasShortage(CommodityCategory.Medical))
                {
                    // Shortage degrades garrison morale/quality and slows regeneration
                    town.GarrisonQuality = Math.Max(15.0, town.GarrisonQuality - 1.5);
                    town.Unrest = Math.Min(100.0, town.Unrest + 1.2);
                    logger?.Debug(state.StrategicTick, LogSegment.Economy, "TownShortage",
                        $"{town.Name} shortage (Food={town.GetStockpile(CommodityCategory.Food):F1}, Med={town.GetStockpile(CommodityCategory.Medical):F1})",
                        $"FoodMult={town.GetPriceMultiplier(CommodityCategory.Food):F2}x, Quality={town.GarrisonQuality:F1}");
                }
                else
                {
                    // Well-supplied towns recover garrison and feed faction supplies & taxes
                    double targetQuality = 45.0 + (town.InfrastructureLevel * 8.0) + (owner.TechLevel * 5.0);
                    if ((owner.ActiveCrisisMeasures & CrisisMeasures.WarEconomyRationing) != 0)
                    {
                        targetQuality = Math.Min(targetQuality, 28.0); // Rusted/Shoddy rationing (4.1.5)
                    }
                    town.GarrisonQuality += Math.Clamp(targetQuality - town.GarrisonQuality, -2.0, 2.0);

                    if (!town.IsUnderSiege && town.GarrisonStrength < town.GarrisonMax && owner.Manpower > 2)
                    {
                        int reinforce = Math.Min(2, town.GarrisonMax - town.GarrisonStrength);
                        // Section 6.2.2: Occupied cities of foreign culture produce no local recruits
                        bool sameCulture = string.Equals(town.OwnerFactionId, town.OriginalCultureFactionId, StringComparison.Ordinal);
                        if (sameCulture || owner.Manpower >= 10)
                        {
                            town.GarrisonStrength += reinforce;
                            owner.Manpower = Math.Max(0, owner.Manpower - (sameCulture ? 1 : reinforce));
                        }
                    }

                    owner.Supplies = Math.Min(5000.0, owner.Supplies + 6.0);
                    long taxIncome = (long)(town.Population * 4 * (owner.TaxReliefActive ? 0.5 : 1.0));
                    owner.Cats += taxIncome;
                }
            }
        }
    }

    private static void AdvanceActiveCaravans(StrategicWorldState state, EcosystemLogger? logger)
    {
        for (int i = state.ActiveCaravans.Count - 1; i >= 0; i--)
        {
            var caravan = state.ActiveCaravans[i];
            if (caravan.IsIntercepted || caravan.IsCompleted)
            {
                state.ActiveCaravans.RemoveAt(i);
                continue;
            }

            // Distance-based travel speed (Kenshi world coords ~10k-60k)
            double step = Math.Clamp(12000.0 / Math.Max(4000.0, caravan.Distance), 0.10, 0.50);
            caravan.Progress += step;

            // Off-screen banditry/sabotage interception check (Section 2.2.2 & 6.2.1)
            double risk = 0.02 + (caravan.Distance / 60000.0) * 0.08 + state.RegionalBanditryBonus * 0.01;
            if (state.Towns.TryGetValue(caravan.DestinationTownId, out var destTown) && destTown.IsUnderSiege)
            {
                risk += 0.12;
            }

            double roll = DeterministicRng.NextDouble(state.WorldSeed, state.StrategicTick, "caravan_risk", (ulong)caravan.OrderId);
            if (roll < Math.Clamp(risk, 0.01, 0.45))
            {
                InterceptCaravan(state, caravan.OrderId, "Bandit Ambush / Raid", logger);
                state.ActiveCaravans.RemoveAt(i);
                continue;
            }

            if (caravan.Progress >= 1.0)
            {
                CompleteCaravan(state, caravan, logger);
                state.ActiveCaravans.RemoveAt(i);
            }
        }
    }

    private static void CompleteCaravan(StrategicWorldState state, CaravanOrder caravan, EcosystemLogger? logger)
    {
        caravan.IsCompleted = true;
        if (state.Towns.TryGetValue(caravan.DestinationTownId, out var dest) && !dest.IsRazed)
        {
            dest.AddStockpile(caravan.Commodity, caravan.Quantity);
            if (caravan.Commodity == CommodityCategory.Food || caravan.Commodity == CommodityCategory.Medical)
            {
                dest.GarrisonQuality = Math.Min(100.0, dest.GarrisonQuality + 1.0);
            }
        }

        long profitPaid = (long)Math.Max(100, caravan.ExpectedProfit);
        if (state.Factions.TryGetValue(caravan.FactionId, out var faction) && !faction.IsEradicated)
        {
            faction.Cats += profitPaid;
        }

        string msg = $"Caravan #{caravan.OrderId} ({caravan.Commodity}) delivered {caravan.Quantity:F0} units to {caravan.DestinationTownId}";
        state.EmitEvent(EcosystemEventKind.CaravanArrived, caravan.OriginTownId, caravan.DestinationTownId, msg);
        logger?.Info(state.StrategicTick, LogSegment.Economy, "CompleteCaravan", msg, $"Profit=+{profitPaid} Cats");
    }

    /// <summary>
    /// Section 2.2.2: Physical or off-screen interception destroys the cargo:
    /// destination remains in shortage, guard morale & quality drop.
    /// </summary>
    public static bool InterceptCaravan(StrategicWorldState state, long orderId, string reason, EcosystemLogger? logger = null)
    {
        var caravan = state.ActiveCaravans.Find(c => c.OrderId == orderId);
        if (caravan is null || caravan.IsIntercepted || caravan.IsCompleted)
        {
            logger?.Warn(state.StrategicTick, LogSegment.Economy, "InterceptCaravan",
                $"Caravan #{orderId} not found or already finished ({reason})", "false");
            return false;
        }

        caravan.IsIntercepted = true;
        double newQuality = 0.0;
        if (state.Towns.TryGetValue(caravan.DestinationTownId, out var dest) && !dest.IsRazed)
        {
            dest.GarrisonQuality = Math.Max(10.0, dest.GarrisonQuality - 4.5);
            dest.Unrest = Math.Min(100.0, dest.Unrest + 3.5);
            newQuality = dest.GarrisonQuality;
        }

        string msg = $"Caravan #{caravan.OrderId} ({caravan.Commodity}) to {caravan.DestinationTownId} intercepted ({reason}); garrison morale dropped!";
        state.EmitEvent(EcosystemEventKind.CaravanIntercepted, caravan.DestinationTownId, caravan.FactionId, msg);
        logger?.Warn(state.StrategicTick, LogSegment.Economy, "InterceptCaravan", msg, $"Intercepted=true, DestQuality={newQuality:F1}");
        return true;
    }

    private static void GenerateProfitDrivenCaravans(StrategicWorldState state, EcosystemLogger? logger)
    {
        if (state.ActiveCaravans.Count >= MaxActiveCaravans) return;

        foreach (var dest in state.Towns.Values)
        {
            if (dest.IsRazed || state.ActiveCaravans.Count >= MaxActiveCaravans) continue;

            for (int c = 0; c < TownState.CommodityCount; c++)
            {
                var cat = (CommodityCategory)c;
                if (!dest.HasShortage(cat)) continue;

                // Avoid duplicating an identical in-flight caravan
                bool alreadyInFlight = state.ActiveCaravans.Exists(o =>
                    !o.IsCompleted && !o.IsIntercepted &&
                    o.DestinationTownId == dest.TownId &&
                    o.Commodity == cat);
                if (alreadyInFlight) continue;

                TownState? bestOrigin = null;
                double bestScore = 0.0;
                double destPrice = dest.GetPriceMultiplier(cat);

                foreach (var origin in state.Towns.Values)
                {
                    if (origin.IsRazed || origin.TownId == dest.TownId) continue;
                    if (!origin.HasSurplus(cat)) continue;

                    // Respect active wars and trade sanctions (Section 4.2.3)
                    if (state.Factions.TryGetValue(origin.OwnerFactionId, out var originFac) &&
                        state.Factions.TryGetValue(dest.OwnerFactionId, out var destFac))
                    {
                        if (originFac.IsAtWarWith(destFac.FactionId) || originFac.HasSanctionAgainst(destFac.FactionId))
                            continue;
                    }

                    double spread = destPrice - origin.GetPriceMultiplier(cat);
                    if (spread <= 0.25) continue;

                    double dist = Math.Max(50.0, StrategicWorldState.DistanceBetween(origin, dest));
                    double score = (spread * 1000.0) / dist;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestOrigin = origin;
                    }
                }

                if (bestOrigin is not null)
                {
                    double qty = Math.Min(bestOrigin.GetStockpile(cat) * 0.25, dest.GetDemand(cat) * 0.65);
                    if (qty < 5.0) continue;

                    bestOrigin.AddStockpile(cat, -qty);
                    double dist = Math.Max(50.0, StrategicWorldState.DistanceBetween(bestOrigin, dest));
                    double profit = qty * 60.0 * (destPrice - bestOrigin.GetPriceMultiplier(cat));

                    long id = state.NextCaravanOrderId++;
                    var order = new CaravanOrder
                    {
                        OrderId = id,
                        FactionId = state.Factions.ContainsKey("traders_guild") ? "traders_guild" : bestOrigin.OwnerFactionId,
                        OriginTownId = bestOrigin.TownId,
                        DestinationTownId = dest.TownId,
                        Commodity = cat,
                        Quantity = Math.Round(qty, 2),
                        ExpectedProfit = Math.Round(profit, 2),
                        Distance = Math.Round(dist, 2),
                        LinkedPlatoonTag = $"le_caravan_{id}"
                    };
                    state.ActiveCaravans.Add(order);
                    string msg = $"Caravan #{id} dispatched {order.Quantity:F0} {cat} from {bestOrigin.Name} -> {dest.Name} (spread {destPrice:F2}x)";
                    state.EmitEvent(EcosystemEventKind.CaravanDispatched, bestOrigin.TownId, dest.TownId, msg);
                    logger?.Info(state.StrategicTick, LogSegment.Economy, "DispatchCaravan", msg, $"OrderId={id}, ExpectedProfit={order.ExpectedProfit:F0}");
                    break;
                }
            }
        }
    }
}
