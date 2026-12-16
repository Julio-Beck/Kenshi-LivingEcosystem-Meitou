using LivingEcosystem.Core.Diagnostics;
using LivingEcosystem.Core.Models;

namespace LivingEcosystem.Core.Systems;

/// <summary>
/// Section 2: Dynamic Economy, Supply/Demand Price Fluctuation, and Profit-Driven Caravans.
/// Fixes A1 (no TaxRelief penalty on vassal's own taxes), A2 (stockpile cap, GarrisonQuality <= 100,
/// steady manpower regen, calibrated food balance to prevent 100-tick famine spiral),
/// and A4 (no phantom profit on razed destination, carrier faction war/sanction checks).
/// </summary>
public sealed class EconomyEngine
{
    public const int MaxActiveCaravans = 24;

    private readonly List<TownState>[] _surplusByCommodity =
    [
        new List<TownState>(16),
        new List<TownState>(16),
        new List<TownState>(16),
        new List<TownState>(16),
        new List<TownState>(16)
    ];

    public void Tick(StrategicWorldState state, EcosystemLogger? logger = null)
    {
        UpdateTownProductionAndConsumption(state, logger);
        AdvanceActiveCaravans(state, logger);
        GenerateProfitDrivenCaravans(state, logger);
    }

    private static void UpdateTownProductionAndConsumption(StrategicWorldState state, EcosystemLogger? logger)
    {
        var towns = state.GetTownsSpan();
        bool debugEcon = logger is not null && logger.IsEnabled(LogSegment.Economy, LogLevel.Debug);

        for (int tIdx = 0; tIdx < towns.Length; tIdx++)
        {
            var town = towns[tIdx];
            if (town.IsRazed) continue;

            double infraMult = 1.0 + (town.InfrastructureLevel - 1) * 0.25;
            double unrestPenalty = Math.Clamp(1.0 - (town.Unrest / 250.0), 0.60, 1.0);

            for (int i = 0; i < TownState.CommodityCount; i++)
            {
                var cat = (CommodityCategory)i;
                double produced = town.GetProduction(cat) * infraMult * unrestPenalty;
                double cap = Math.Max(300.0, town.GetDemand(cat) * 4.5);
                double next = Math.Min(cap, town.GetStockpile(cat) + produced);
                town.SetStockpile(cat, next);
            }

            bool hasOwner = state.Factions.TryGetValue(town.OwnerFactionId, out var owner);
            bool ownerAtWar = hasOwner && owner!.ActiveWars.Count > 0;
            double foodConsumed = (town.Population * 0.10) + (town.GarrisonStrength * 0.16);
            double medConsumed = (town.Population * 0.03) + (town.GarrisonStrength * (town.IsUnderSiege ? 0.16 : 0.05));
            double matConsumed = town.InfrastructureLevel * 1.5 + (town.IsUnderSiege ? 4.0 : 0.0);
            double weaponsConsumed = (town.GarrisonStrength * 0.06) + (ownerAtWar ? 4.0 : 1.0) + (town.IsUnderSiege ? 5.0 : 0.0);
            double luxuryConsumed = Math.Max(1.0, town.Population * 0.04);

            town.AddStockpile(CommodityCategory.Food, -foodConsumed);
            town.AddStockpile(CommodityCategory.Medical, -medConsumed);
            town.AddStockpile(CommodityCategory.BuildingMaterials, -matConsumed);
            town.AddStockpile(CommodityCategory.WeaponsArmour, -weaponsConsumed);
            town.AddStockpile(CommodityCategory.LuxuryContraband, -luxuryConsumed);

            if (hasOwner && !owner!.IsEradicated)
            {
                if (town.HasShortage(CommodityCategory.Food) || town.HasShortage(CommodityCategory.Medical))
                {
                    town.GarrisonQuality = Math.Clamp(town.GarrisonQuality - 1.5, 10.0, 100.0);
                    town.Unrest = Math.Min(100.0, town.Unrest + 1.2);
                    if (debugEcon)
                    {
                        logger!.Debug(state.StrategicTick, LogSegment.Economy, "TownShortage",
                            $"{town.Name} shortage (Food={town.GetStockpile(CommodityCategory.Food):F1}, Med={town.GetStockpile(CommodityCategory.Medical):F1})",
                            $"FoodMult={town.GetPriceMultiplier(CommodityCategory.Food):F2}x, Quality={town.GarrisonQuality:F1}");
                    }
                }
                else
                {
                    double baseTarget = 45.0 + (town.InfrastructureLevel * 8.0) + (owner.TechLevel * 5.0) + (owner.HasTrait(FactionTraits.PlayingTall) ? 10.0 : 0.0);
                    double targetQuality = Math.Clamp(baseTarget, 10.0, 100.0);
                    if ((owner.ActiveCrisisMeasures & CrisisMeasures.WarEconomyRationing) != 0)
                    {
                        targetQuality = Math.Min(targetQuality, 28.0);
                    }
                    town.GarrisonQuality = Math.Clamp(town.GarrisonQuality + Math.Clamp(targetQuality - town.GarrisonQuality, -2.0, 2.0), 10.0, 100.0);

                    bool sameCulture = string.Equals(town.OwnerFactionId, town.OriginalCultureFactionId, StringComparison.Ordinal);
                    if (!town.IsUnderSiege && sameCulture && owner.Manpower < 600)
                    {
                        int recruits = Math.Max(1, town.Population / 60);
                        owner.Manpower = Math.Min(600, owner.Manpower + recruits);
                    }

                    if (!town.IsUnderSiege && town.GarrisonStrength < town.GarrisonMax && owner.Manpower > 2)
                    {
                        int reinforce = Math.Min(2, town.GarrisonMax - town.GarrisonStrength);
                        if (sameCulture || owner.Manpower >= 10)
                        {
                            town.GarrisonStrength += reinforce;
                            owner.Manpower = Math.Max(0, owner.Manpower - (sameCulture ? 1 : reinforce));
                        }
                    }

                    owner.Supplies = Math.Min(5000.0, owner.Supplies + 6.0);
                    long taxIncome = (long)(town.Population * 4);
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

            double step = Math.Clamp(12000.0 / Math.Max(4000.0, caravan.Distance), 0.10, 0.50);
            caravan.Progress += step;

            double risk = 0.02 + (caravan.Distance / 60000.0) * 0.08 + state.RegionalBanditryBonus * 0.01;
            if (state.Towns.TryGetValue(caravan.DestinationTownId, out var destTown) && destTown.IsUnderSiege)
            {
                risk += 0.12;
            }

            double roll = DeterministicRng.NextDouble(state.WorldSeed, state.StrategicTick, "caravan_risk", (ulong)caravan.OrderId);
            if (roll < Math.Clamp(risk, 0.01, 0.45))
            {
                InterceptCaravan(state, caravan.OrderId, "Bandit Ambush / Raid", logger, removeImmediately: false);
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

        if (!state.Towns.TryGetValue(caravan.DestinationTownId, out var dest) || dest.IsRazed)
        {
            if (state.Towns.TryGetValue(caravan.OriginTownId, out var origin) && !origin.IsRazed)
            {
                double cap = Math.Max(300.0, origin.GetDemand(caravan.Commodity) * 4.5);
                origin.SetStockpile(caravan.Commodity, Math.Min(cap, origin.GetStockpile(caravan.Commodity) + caravan.Quantity * 0.5));
            }
            if (logger is not null && logger.IsEnabled(LogSegment.Economy, LogLevel.Warning))
            {
                logger.Warn(state.StrategicTick, LogSegment.Economy, "CompleteCaravan",
                    $"Caravan #{caravan.OrderId} ({caravan.Commodity}) found {caravan.DestinationTownId} razed; cargo returned with no profit.",
                    "Profit=0 (DestinationRazed)");
            }
            return;
        }

        double destCap = Math.Max(300.0, dest.GetDemand(caravan.Commodity) * 4.5);
        dest.SetStockpile(caravan.Commodity, Math.Min(destCap, dest.GetStockpile(caravan.Commodity) + caravan.Quantity));
        if (caravan.Commodity == CommodityCategory.Food || caravan.Commodity == CommodityCategory.Medical)
        {
            dest.GarrisonQuality = Math.Min(100.0, dest.GarrisonQuality + 1.0);
        }

        long profitPaid = (long)Math.Max(100, caravan.ExpectedProfit);
        if (state.Factions.TryGetValue(caravan.FactionId, out var faction) && !faction.IsEradicated)
        {
            faction.Cats += profitPaid;
        }

        string msg = $"Caravan #{caravan.OrderId} ({caravan.Commodity}) delivered {caravan.Quantity:F0} units to {caravan.DestinationTownId}";
        state.EmitEvent(EcosystemEventKind.CaravanArrived, caravan.OriginTownId, caravan.DestinationTownId, msg);
        if (logger is not null && logger.IsEnabled(LogSegment.Economy, LogLevel.Info))
        {
            logger.Info(state.StrategicTick, LogSegment.Economy, "CompleteCaravan", msg, $"Profit=+{profitPaid} Cats");
        }
    }

    public static bool InterceptCaravan(
        StrategicWorldState state,
        long orderId,
        string reason,
        EcosystemLogger? logger = null,
        bool removeImmediately = false)
    {
        int index = -1;
        for (int i = 0; i < state.ActiveCaravans.Count; i++)
        {
            if (state.ActiveCaravans[i].OrderId == orderId)
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            if (logger is not null && logger.IsEnabled(LogSegment.Economy, LogLevel.Warning))
                logger.Warn(state.StrategicTick, LogSegment.Economy, "InterceptCaravan", $"Caravan #{orderId} not found ({reason})", "false");
            return false;
        }

        var caravan = state.ActiveCaravans[index];
        if (caravan.IsIntercepted || caravan.IsCompleted)
        {
            if (logger is not null && logger.IsEnabled(LogSegment.Economy, LogLevel.Warning))
                logger.Warn(state.StrategicTick, LogSegment.Economy, "InterceptCaravan", $"Caravan #{orderId} already finished ({reason})", "false");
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

        if (removeImmediately)
        {
            state.ActiveCaravans.RemoveAt(index);
        }

        string msg = $"Caravan #{caravan.OrderId} ({caravan.Commodity}) to {caravan.DestinationTownId} intercepted ({reason}); garrison morale dropped!";
        state.EmitEvent(EcosystemEventKind.CaravanIntercepted, caravan.DestinationTownId, caravan.FactionId, msg);
        if (logger is not null && logger.IsEnabled(LogSegment.Economy, LogLevel.Warning))
        {
            logger.Warn(state.StrategicTick, LogSegment.Economy, "InterceptCaravan", msg, $"Intercepted=true, DestQuality={newQuality:F1}");
        }
        return true;
    }

    private static bool AreTradeHostile(FactionState a, FactionState b)
    {
        return a.IsAtWarWith(b.FactionId) ||
               a.HasSanctionAgainst(b.FactionId) ||
               b.HasSanctionAgainst(a.FactionId);
    }

    private static bool HasCaravanInFlight(List<CaravanOrder> activeCaravans, string destTownId, CommodityCategory cat)
    {
        for (int i = 0; i < activeCaravans.Count; i++)
        {
            var o = activeCaravans[i];
            if (!o.IsCompleted && !o.IsIntercepted &&
                o.Commodity == cat &&
                string.Equals(o.DestinationTownId, destTownId, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private void GenerateProfitDrivenCaravans(StrategicWorldState state, EcosystemLogger? logger)
    {
        if (state.ActiveCaravans.Count >= MaxActiveCaravans) return;

        var towns = state.GetTownsSpan();
        bool tradersGuildAlive = state.Factions.TryGetValue("traders_guild", out var tg) && !tg.IsEradicated;

        // Pre-index surplus origins per commodity once per tick (O(T * C) instead of O(T^2 * C), 0 list allocations)
        for (int c = 0; c < TownState.CommodityCount; c++)
        {
            _surplusByCommodity[c].Clear();
        }
        for (int i = 0; i < towns.Length; i++)
        {
            var t = towns[i];
            if (t.IsRazed) continue;
            for (int c = 0; c < TownState.CommodityCount; c++)
            {
                if (t.HasSurplus((CommodityCategory)c))
                {
                    _surplusByCommodity[c].Add(t);
                }
            }
        }

        for (int d = 0; d < towns.Length; d++)
        {
            var dest = towns[d];
            if (dest.IsRazed || state.ActiveCaravans.Count >= MaxActiveCaravans) continue;

            state.Factions.TryGetValue(dest.OwnerFactionId, out var destFac);

            for (int c = 0; c < TownState.CommodityCount; c++)
            {
                var cat = (CommodityCategory)c;
                var surplusOrigins = _surplusByCommodity[c];
                if (surplusOrigins.Count == 0 || !dest.HasShortage(cat)) continue;
                if (HasCaravanInFlight(state.ActiveCaravans, dest.TownId, cat)) continue;

                TownState? bestOrigin = null;
                double bestOriginPrice = 1.0;
                double bestScore = 0.0;
                string bestCarrierId = string.Empty;
                double destPrice = dest.GetPriceMultiplier(cat);

                for (int oIdx = 0; oIdx < surplusOrigins.Count; oIdx++)
                {
                    var origin = surplusOrigins[oIdx];
                    if (ReferenceEquals(origin, dest) || !origin.HasSurplus(cat)) continue;

                    state.Factions.TryGetValue(origin.OwnerFactionId, out var originFac);
                    if (originFac is not null && destFac is not null && AreTradeHostile(originFac, destFac))
                        continue;

                    string carrierId = origin.OwnerFactionId;
                    if (tradersGuildAlive && tg is not null)
                    {
                        bool tgBlocked = (originFac is not null && AreTradeHostile(tg, originFac)) ||
                                         (destFac is not null && AreTradeHostile(tg, destFac));
                        if (!tgBlocked)
                        {
                            carrierId = "traders_guild";
                        }
                    }

                    double originPrice = origin.GetPriceMultiplier(cat);
                    double spread = destPrice - originPrice;
                    if (spread <= 0.25) continue;

                    double dist = Math.Max(50.0, StrategicWorldState.DistanceBetween(origin, dest));
                    double score = (spread * 1000.0) / dist;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestOrigin = origin;
                        bestOriginPrice = originPrice;
                        bestCarrierId = carrierId;
                    }
                }

                if (bestOrigin is not null)
                {
                    double qty = Math.Min(bestOrigin.GetStockpile(cat) * 0.25, dest.GetDemand(cat) * 0.65);
                    if (qty < 5.0) continue;

                    double dist = Math.Max(50.0, StrategicWorldState.DistanceBetween(bestOrigin, dest));
                    double profit = Math.Max(100.0, qty * 60.0 * (destPrice - bestOriginPrice));
                    bestOrigin.AddStockpile(cat, -qty);

                    long id = state.NextCaravanOrderId++;
                    var order = new CaravanOrder
                    {
                        OrderId = id,
                        FactionId = bestCarrierId,
                        OriginTownId = bestOrigin.TownId,
                        DestinationTownId = dest.TownId,
                        Commodity = cat,
                        Quantity = Math.Round(qty, 2),
                        ExpectedProfit = Math.Round(profit, 2),
                        Distance = Math.Round(dist, 2),
                        LinkedPlatoonTag = $"le_caravan_{id}"
                    };
                    state.ActiveCaravans.Add(order);
                    string msg = $"Caravan #{id} dispatched {order.Quantity:F0} {cat} from {bestOrigin.Name} -> {dest.Name} (carrier={bestCarrierId}, spread {destPrice:F2}x vs {bestOriginPrice:F2}x)";
                    state.EmitEvent(EcosystemEventKind.CaravanDispatched, bestOrigin.TownId, dest.TownId, msg);
                    if (logger is not null && logger.IsEnabled(LogSegment.Economy, LogLevel.Info))
                    {
                        logger.Info(state.StrategicTick, LogSegment.Economy, "DispatchCaravan", msg, $"OrderId={id}, ExpectedProfit={order.ExpectedProfit:F0}");
                    }
                    break;
                }
            }
        }
    }
}
