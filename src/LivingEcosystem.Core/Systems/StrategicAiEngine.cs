using LivingEcosystem.Core.Diagnostics;
using LivingEcosystem.Core.Models;

namespace LivingEcosystem.Core.Systems;

/// <summary>
/// Section 4: Strategic Faction AI — Crisis & Anti-Snowball Protocols (4.1)
/// and Non-Expansionist / Playing Tall Infrastructure & Retaliation (4.2).
/// Fixes M4: Faction-unique sabotage RNG, grounded ForcedMobilization & Mercenaries flags,
/// no PlayingTall Cats tug-of-war, and landless aggressor handling in RespondToProvocation.
/// </summary>
public sealed class StrategicAiEngine
{
    public void Tick(StrategicWorldState state, EcosystemLogger? logger = null)
    {
        var factions = state.GetFactionsSpan();
        for (int i = 0; i < factions.Length; i++)
        {
            var faction = factions[i];
            if (faction.IsEradicated || faction.HasTrait(FactionTraits.PlayerFaction)) continue;

            if (faction.HasTrait(FactionTraits.PlayingTall))
            {
                TickPlayingTall(state, faction, logger);
            }
            else
            {
                TickDesperationAndCrisis(state, faction, logger);
            }
        }
    }

    private static void TickDesperationAndCrisis(StrategicWorldState state, FactionState faction, EcosystemLogger? logger)
    {
        double myPower = Math.Max(1.0, state.ComputeMilitaryPower(faction));
        double enemyPower = 0.0;
        foreach (var enemyId in faction.ActiveWars)
        {
            if (state.Factions.TryGetValue(enemyId, out var enemy) && !enemy.IsEradicated)
            {
                enemyPower += state.ComputeMilitaryPower(enemy);
            }
        }

        double ratioFactor = enemyPower > 0.0 ? Math.Clamp((enemyPower / myPower - 1.0) * 45.0, 0.0, 60.0) : 0.0;
        double supplyStress = faction.Supplies < 120.0 ? (120.0 - faction.Supplies) * 0.25 : 0.0;
        double catStress = faction.Cats < 15_000 ? 15.0 : 0.0;

        faction.DesperationIndex = Math.Clamp(Math.Round(ratioFactor + supplyStress + catStress, 2), 0.0, 100.0);

        var previous = faction.ActiveCrisisMeasures;
        var measures = CrisisMeasures.None;

        if (faction.DesperationIndex >= 40.0)
        {
            measures |= CrisisMeasures.WarEconomyRationing;
            measures |= CrisisMeasures.AsymmetricSabotage;
            ExecuteAsymmetricSabotage(state, faction, logger);

            var sourceTown = state.FindFirstTownOwnedBy(faction.FactionId);
            bool canMobilize = sourceTown is not null &&
                               (faction.HasTrait(FactionTraits.Slaver) ||
                                faction.HasTrait(FactionTraits.Criminal) ||
                                faction.HasTrait(FactionTraits.Fanatic) ||
                                faction.HasTrait(FactionTraits.Honorable));
            if (canMobilize && faction.Manpower < 300)
            {
                measures |= CrisisMeasures.ForcedMobilization;
                if (faction.HasTrait(FactionTraits.Slaver) || faction.HasTrait(FactionTraits.Criminal))
                {
                    faction.Manpower += 5;
                    faction.Supplies = Math.Min(5000.0, faction.Supplies + 8.0);
                    sourceTown!.Unrest = Math.Min(100.0, sourceTown.Unrest + 1.5);
                }
                else
                {
                    faction.Manpower += 6;
                    sourceTown!.Population = Math.Max(20, sourceTown.Population - 1);
                }
            }
        }

        if (faction.DesperationIndex >= 65.0)
        {
            measures |= CrisisMeasures.StrategicRetreat;
            ExecuteStrategicRetreat(state, faction, logger);

            if (ExecuteDesperateMercantilism(state, faction))
            {
                measures |= CrisisMeasures.DesperateMercantilism;
            }

            if (faction.Cats >= 8_000 && faction.Manpower < 250)
            {
                measures |= CrisisMeasures.MercenariesAndRebels;
                faction.Cats -= 8_000;
                faction.Manpower += 18;
            }
        }

        faction.ActiveCrisisMeasures = measures;
        if (measures != CrisisMeasures.None && previous == CrisisMeasures.None)
        {
            string msg = $"{faction.Name} crossed Desperation {faction.DesperationIndex:F0}% and activated Crisis Protocols ({measures})!";
            state.EmitEvent(EcosystemEventKind.CrisisActivated, faction.FactionId, string.Empty, msg);
            if (logger is not null && logger.IsEnabled(LogSegment.StrategicAi, LogLevel.Warning))
            {
                logger.Warn(state.StrategicTick, LogSegment.StrategicAi, "CrisisActivated", msg, $"Measures={measures}");
            }
        }
    }

    private static void ExecuteStrategicRetreat(StrategicWorldState state, FactionState faction, EcosystemLogger? logger)
    {
        var capital = state.FindCapitalOwnedBy(faction.FactionId);
        if (capital is null) return;

        var towns = state.GetTownsSpan();
        for (int i = 0; i < towns.Length; i++)
        {
            var outpost = towns[i];
            if (outpost.IsRazed || outpost.IsCapital || !outpost.IsUnderSiege) continue;
            if (!string.Equals(outpost.OwnerFactionId, faction.FactionId, StringComparison.Ordinal)) continue;
            if (outpost.GarrisonStrength > 20) continue;

            double evacFood = outpost.GetStockpile(CommodityCategory.Food) * 0.5;
            if (evacFood > 1.0)
            {
                outpost.AddStockpile(CommodityCategory.Food, -evacFood);
                capital.AddStockpile(CommodityCategory.Food, evacFood);
            }
            int evacTroops = Math.Max(0, outpost.GarrisonStrength / 2);
            if (evacTroops > 0)
            {
                outpost.GarrisonStrength -= evacTroops;
                capital.GarrisonStrength = Math.Min(capital.GarrisonMax, capital.GarrisonStrength + evacTroops);
                if (logger is not null && logger.IsEnabled(LogSegment.StrategicAi, LogLevel.Info))
                {
                    logger.Info(state.StrategicTick, LogSegment.StrategicAi, "StrategicRetreat",
                        $"{faction.Name} evacuated {evacTroops} troops and {evacFood:F0} food from {outpost.Name} to {capital.Name}",
                        $"CapitalGarrison={capital.GarrisonStrength}");
                }
            }
        }
    }

    private static bool ExecuteDesperateMercantilism(StrategicWorldState state, FactionState faction)
    {
        if (faction.Cats >= 25_000) return false;

        var towns = state.GetTownsSpan();
        for (int i = 0; i < towns.Length; i++)
        {
            var town = towns[i];
            if (town.IsRazed || !string.Equals(town.OwnerFactionId, faction.FactionId, StringComparison.Ordinal)) continue;
            double sold = Math.Min(15.0, town.GetStockpile(CommodityCategory.LuxuryContraband));
            if (sold >= 2.0)
            {
                town.AddStockpile(CommodityCategory.LuxuryContraband, -sold);
                town.Unrest = Math.Min(100.0, town.Unrest + 2.0);
                faction.Cats += (long)(sold * 180.0);
                return true;
            }
        }
        return false;
    }

    private static void ExecuteAsymmetricSabotage(StrategicWorldState state, FactionState desperateFaction, EcosystemLogger? logger)
    {
        for (int i = 0; i < state.ActiveCaravans.Count; i++)
        {
            var caravan = state.ActiveCaravans[i];
            if (caravan.IsIntercepted || caravan.IsCompleted) continue;
            if (caravan.Commodity != CommodityCategory.Food) continue;
            if (!state.Towns.TryGetValue(caravan.DestinationTownId, out var dest)) continue;
            if (!desperateFaction.IsAtWarWith(dest.OwnerFactionId)) continue;

            double roll = DeterministicRng.NextDouble(state.WorldSeed, state.StrategicTick, $"sabotage:{desperateFaction.FactionId}", (ulong)caravan.OrderId);
            if (roll < 0.35)
            {
                long orderId = caravan.OrderId;
                EconomyEngine.InterceptCaravan(state, orderId, $"Sabotage by {desperateFaction.Name}", logger, removeImmediately: true);
                string msg = $"{desperateFaction.Name} sabotage squad ambushed food caravan bound for {dest.Name}!";
                state.EmitEvent(EcosystemEventKind.SabotageLaunched, desperateFaction.FactionId, dest.TownId, msg);
                if (logger is not null && logger.IsEnabled(LogSegment.StrategicAi, LogLevel.Info))
                {
                    logger.Info(state.StrategicTick, LogSegment.StrategicAi, "AsymmetricSabotage", msg, $"OrderId={orderId}, Roll={roll:F2}");
                }
                break;
            }
        }
    }

    private static void TickPlayingTall(StrategicWorldState state, FactionState faction, EcosystemLogger? logger)
    {
        var towns = state.GetTownsSpan();
        for (int i = 0; i < towns.Length; i++)
        {
            var town = towns[i];
            if (town.IsRazed || !string.Equals(town.OwnerFactionId, faction.FactionId, StringComparison.Ordinal)) continue;

            double qualityCeiling = Math.Clamp(55.0 + (town.InfrastructureLevel * 8.0) + (faction.TechLevel * 5.0), 10.0, 100.0);
            if (faction.Cats >= 25_000 && town.InfrastructureLevel < 5)
            {
                faction.Cats -= 20_000;
                town.InfrastructureLevel++;
                town.GarrisonQuality = Math.Min(100.0, town.GarrisonQuality + 8.0);
                town.GarrisonMax += 10;
                if (logger is not null && logger.IsEnabled(LogSegment.StrategicAi, LogLevel.Info))
                {
                    logger.Info(state.StrategicTick, LogSegment.StrategicAi, "PlayingTall.UpgradeInfra",
                        $"{faction.Name} upgraded {town.Name} infrastructure",
                        $"InfraLevel={town.InfrastructureLevel}, Quality={town.GarrisonQuality:F1}");
                }
            }
            else if (faction.Cats >= 10_000 && town.GarrisonQuality < qualityCeiling - 2.0)
            {
                faction.Cats -= 4_000;
                town.GarrisonQuality = Math.Min(qualityCeiling, town.GarrisonQuality + 3.0);
            }
        }

        // Iterate backwards to allow RespondToProvocation removing a war without ToArray() allocation (FPS-7)
        if (faction.ActiveWars.Count > 0)
        {
            double myPower = state.ComputeMilitaryPower(faction);
            for (int i = faction.ActiveWars.Count - 1; i >= 0; i--)
            {
                if (i >= faction.ActiveWars.Count) continue;
                string enemyId = faction.ActiveWars[i];
                if (!state.Factions.TryGetValue(enemyId, out var enemy) || enemy.IsEradicated) continue;
                RespondToProvocation(state, faction, enemy, myPower, logger);
            }
        }
    }

    public static void RespondToProvocation(StrategicWorldState state, FactionState tallFaction, FactionState aggressor, double? cachedPower = null, EcosystemLogger? logger = null)
    {
        double myPower = cachedPower ?? state.ComputeMilitaryPower(tallFaction);
        double enemyPower = Math.Max(1.0, state.ComputeMilitaryPower(aggressor));
        var target = state.FindLastTownOwnedBy(aggressor.FactionId);

        if (myPower >= enemyPower * 0.9 && target is not null)
        {
            int damage = Math.Min(target.GarrisonStrength, 25);
            target.GarrisonStrength -= damage;
            tallFaction.Supplies = Math.Max(0.0, tallFaction.Supplies - 20.0);

            FactionState.RemoveSorted(tallFaction.ActiveWars, aggressor.FactionId);
            FactionState.RemoveSorted(aggressor.ActiveWars, tallFaction.FactionId);

            string msg = $"{tallFaction.Name} launched a surgical punitive strike on {target.Name} (-{damage} garrison) and forced a truce with {aggressor.Name}!";
            state.EmitEvent(EcosystemEventKind.PunitiveExpedition, tallFaction.FactionId, aggressor.FactionId, msg);
            if (logger is not null && logger.IsEnabled(LogSegment.StrategicAi, LogLevel.Info))
            {
                logger.Info(state.StrategicTick, LogSegment.StrategicAi, "RespondToProvocation", msg, $"Action=PunitiveExpedition, Damage={damage}");
            }
        }
        else
        {
            if (!tallFaction.HasSanctionAgainst(aggressor.FactionId))
            {
                FactionState.AddSortedUnique(tallFaction.TradeSanctionsAgainst, aggressor.FactionId);
                string msg = $"{tallFaction.Name} imposed medical/tech trade sanctions on {aggressor.Name} and fortified static defenses!";
                state.EmitEvent(EcosystemEventKind.TradeSanctionImposed, tallFaction.FactionId, aggressor.FactionId, msg);
                if (logger is not null && logger.IsEnabled(LogSegment.StrategicAi, LogLevel.Warning))
                {
                    logger.Warn(state.StrategicTick, LogSegment.StrategicAi, "RespondToProvocation", msg, $"Action=TradeSanction, MyPower={myPower:F1}, EnemyPower={enemyPower:F1}");
                }
            }
            var towns = state.GetTownsSpan();
            for (int i = 0; i < towns.Length; i++)
            {
                var town = towns[i];
                if (town.IsRazed || !string.Equals(town.OwnerFactionId, tallFaction.FactionId, StringComparison.Ordinal)) continue;
                if (town.IsUnderSiege || town.HasShortage(CommodityCategory.Food)) continue;
                int add = Math.Min(5, Math.Min(town.GarrisonMax - town.GarrisonStrength, tallFaction.Manpower));
                if (add > 0)
                {
                    town.GarrisonStrength += add;
                    tallFaction.Manpower -= add;
                }
            }
        }
    }
}
