using LivingEcosystem.Core.Diagnostics;
using LivingEcosystem.Core.Models;

namespace LivingEcosystem.Core.Systems;

/// <summary>
/// Section 4: Strategic Faction AI — Crisis & Anti-Snowball Protocols (4.1)
/// and Non-Expansionist / Playing Tall Infrastructure & Retaliation (4.2).
/// </summary>
public sealed class StrategicAiEngine
{
    public void Tick(StrategicWorldState state, EcosystemLogger? logger = null)
    {
        foreach (var faction in state.Factions.Values)
        {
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

    /// <summary>
    /// Section 4.1.1 - 4.1.8: Computes Desperation Index and activates trait-specific survival measures.
    /// </summary>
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
            // 4.1.5 War Economy & Rationing
            measures |= CrisisMeasures.WarEconomyRationing;

            // 4.1.3 Asymmetric Sabotage: target enemy food caravans
            measures |= CrisisMeasures.AsymmetricSabotage;
            ExecuteAsymmetricSabotage(state, faction, logger);

            // 4.1.6 Forced Mobilization / Slavery or Civil Militias
            measures |= CrisisMeasures.ForcedMobilization;
            if (faction.HasTrait(FactionTraits.Slaver) || faction.HasTrait(FactionTraits.Criminal))
            {
                faction.Manpower += 6;
                faction.Supplies += 10.0;
            }
            else if (faction.HasTrait(FactionTraits.Fanatic) || faction.HasTrait(FactionTraits.Honorable))
            {
                faction.Manpower += 8;
            }
        }

        if (faction.DesperationIndex >= 65.0)
        {
            // 4.1.2 Strategic Retreat & Scorched Earth
            measures |= CrisisMeasures.StrategicRetreat;
            // 4.1.7 Desperate Mercantilism & Contraband
            measures |= CrisisMeasures.DesperateMercantilism;
            faction.Cats += 3_500;
            // 4.1.8 Mercenaries & Rebels
            measures |= CrisisMeasures.MercenariesAndRebels;
            if (faction.Cats >= 8_000)
            {
                faction.Cats -= 8_000;
                faction.Manpower += 18; // Hired mercenary defense squad
            }
        }

        faction.ActiveCrisisMeasures = measures;
        if (measures != CrisisMeasures.None && previous == CrisisMeasures.None)
        {
            string msg = $"{faction.Name} crossed Desperation {faction.DesperationIndex:F0}% and activated Crisis Protocols ({measures})!";
            state.EmitEvent(EcosystemEventKind.CrisisActivated, faction.FactionId, string.Empty, msg);
            logger?.Warn(state.StrategicTick, LogSegment.StrategicAi, "CrisisActivated", msg, $"Measures={measures}");
        }
    }

    private static void ExecuteAsymmetricSabotage(StrategicWorldState state, FactionState desperateFaction, EcosystemLogger? logger)
    {
        // Intercept an enemy food caravan if one is in flight (Section 4.1.3)
        for (int i = 0; i < state.ActiveCaravans.Count; i++)
        {
            var caravan = state.ActiveCaravans[i];
            if (caravan.IsIntercepted || caravan.IsCompleted) continue;
            if (caravan.Commodity != CommodityCategory.Food) continue;
            if (!state.Towns.TryGetValue(caravan.DestinationTownId, out var dest)) continue;
            if (!desperateFaction.IsAtWarWith(dest.OwnerFactionId)) continue;

            double roll = DeterministicRng.NextDouble(state.WorldSeed, state.StrategicTick, "sabotage", (ulong)caravan.OrderId);
            if (roll < 0.35)
            {
                EconomyEngine.InterceptCaravan(state, caravan.OrderId, $"Sabotage by {desperateFaction.Name}", logger);
                string msg = $"{desperateFaction.Name} sabotage squad ambushed food caravan bound for {dest.Name}!";
                state.EmitEvent(EcosystemEventKind.SabotageLaunched, desperateFaction.FactionId, dest.TownId, msg);
                logger?.Info(state.StrategicTick, LogSegment.StrategicAi, "AsymmetricSabotage", msg, $"OrderId={caravan.OrderId}, Roll={roll:F2}");
                break;
            }
        }
    }

    /// <summary>
    /// Section 4.2.1 - 4.2.3: Non-expansionist factions invest in infrastructure/Masterwork gear
    /// and respond to aggression with surgical Punitive Expeditions or Trade Sanctions.
    /// </summary>
    private static void TickPlayingTall(StrategicWorldState state, FactionState faction, EcosystemLogger? logger)
    {
        var towns = state.GetTownsOwnedBy(faction.FactionId);

        // 4.2.1 Invest surplus treasury into internal infrastructure & Specialist/Masterwork quality
        foreach (var town in towns)
        {
            if (faction.Cats >= 25_000 && town.InfrastructureLevel < 5)
            {
                faction.Cats -= 20_000;
                town.InfrastructureLevel++;
                town.GarrisonQuality = Math.Min(98.0, town.GarrisonQuality + 8.0);
                town.GarrisonMax += 10;
                logger?.Info(state.StrategicTick, LogSegment.StrategicAi, "PlayingTall.UpgradeInfra",
                    $"{faction.Name} upgraded {town.Name} infrastructure",
                    $"InfraLevel={town.InfrastructureLevel}, Quality={town.GarrisonQuality:F1}");
            }
            else if (faction.Cats >= 10_000 && town.GarrisonQuality < 92.0)
            {
                faction.Cats -= 4_000;
                town.GarrisonQuality = Math.Min(95.0, town.GarrisonQuality + 3.0);
            }
        }

        // 4.2.3 Peaceful, Not Submissive: handle provocations / active wars
        if (faction.ActiveWars.Count > 0)
        {
            double myPower = state.ComputeMilitaryPower(faction);
            foreach (var enemyId in faction.ActiveWars.ToArray())
            {
                if (!state.Factions.TryGetValue(enemyId, out var enemy) || enemy.IsEradicated) continue;
                RespondToProvocation(state, faction, enemy, myPower, logger);
            }
        }
    }

    /// <summary>
    /// Section 4.2.3: Surgical Punitive Expedition (if stronger) or Trade Sanctions (if outnumbered).
    /// </summary>
    public static void RespondToProvocation(StrategicWorldState state, FactionState tallFaction, FactionState aggressor, double? cachedPower = null, EcosystemLogger? logger = null)
    {
        double myPower = cachedPower ?? state.ComputeMilitaryPower(tallFaction);
        double enemyPower = Math.Max(1.0, state.ComputeMilitaryPower(aggressor));

        if (myPower >= enemyPower * 0.9)
        {
            // Surgical punitive strike against an aggressor outpost (demilitarize, do not annex)
            var enemyTowns = state.GetTownsOwnedBy(aggressor.FactionId);
            if (enemyTowns.Count > 0)
            {
                var target = enemyTowns[^1];
                int damage = Math.Min(target.GarrisonStrength, 25);
                target.GarrisonStrength -= damage;
                tallFaction.Supplies = Math.Max(0.0, tallFaction.Supplies - 20.0);

                // Force truce after surgical strike
                FactionState.RemoveSorted(tallFaction.ActiveWars, aggressor.FactionId);
                FactionState.RemoveSorted(aggressor.ActiveWars, tallFaction.FactionId);

                string msg = $"{tallFaction.Name} launched a surgical punitive strike on {target.Name} (-{damage} garrison) and forced a truce with {aggressor.Name}!";
                state.EmitEvent(EcosystemEventKind.PunitiveExpedition, tallFaction.FactionId, aggressor.FactionId, msg);
                logger?.Info(state.StrategicTick, LogSegment.StrategicAi, "RespondToProvocation", msg, $"Action=PunitiveExpedition, Damage={damage}");
            }
        }
        else
        {
            // Aggressor too large for open war: impose trade sanctions & fortify defense
            if (!tallFaction.HasSanctionAgainst(aggressor.FactionId))
            {
                FactionState.AddSortedUnique(tallFaction.TradeSanctionsAgainst, aggressor.FactionId);
                string msg = $"{tallFaction.Name} imposed medical/tech trade sanctions on {aggressor.Name} and fortified static defenses!";
                state.EmitEvent(EcosystemEventKind.TradeSanctionImposed, tallFaction.FactionId, aggressor.FactionId, msg);
                logger?.Warn(state.StrategicTick, LogSegment.StrategicAi, "RespondToProvocation", msg, $"Action=TradeSanction, MyPower={myPower:F1}, EnemyPower={enemyPower:F1}");
            }
            foreach (var town in state.GetTownsOwnedBy(tallFaction.FactionId))
            {
                town.GarrisonStrength = Math.Min(town.GarrisonMax, town.GarrisonStrength + 5);
            }
        }
    }
}
