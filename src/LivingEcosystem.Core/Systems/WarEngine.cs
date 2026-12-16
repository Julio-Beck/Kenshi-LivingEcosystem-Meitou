using LivingEcosystem.Core.Diagnostics;
using LivingEcosystem.Core.Models;

namespace LivingEcosystem.Core.Systems;

/// <summary>
/// Section 3 & 6.2: Off-Screen War Simulation, Pool Consumption, Conquest/Razing,
/// Complete Faction Eradication, Diaspora, Governance Cap, and Containment Coalitions.
/// </summary>
public sealed class WarEngine
{
    public void Tick(StrategicWorldState state, EcosystemLogger? logger = null)
    {
        DecayRegionalBanditry(state);
        ProcessHostileOccupationUnrest(state, logger);
        ResolveOffScreenCampaigns(state, logger);
        DecayLandlessFactions(state, logger);
        CheckGovernanceCaps(state, logger);
        CheckBalanceOfPowerCoalitions(state, logger);
    }

    private static void DecayRegionalBanditry(StrategicWorldState state)
    {
        if (state.RegionalBanditryBonus > 0.0)
        {
            state.RegionalBanditryBonus = Math.Max(0.0, state.RegionalBanditryBonus - 0.15);
        }
    }

    /// <summary>
    /// Fixes A4: Landless factions lose deserting manpower & command cohesion every tick
    /// instead of remaining stuck forever in a zombie state.
    /// </summary>
    private static void DecayLandlessFactions(StrategicWorldState state, EcosystemLogger? logger)
    {
        foreach (var faction in state.Factions.Values)
        {
            if (faction.IsEradicated || faction.HasTrait(FactionTraits.PlayerFaction)) continue;
            if (faction.FactionId == "traders_guild") continue; // Nomadic trade guild has no fixed capital

            if (state.GetTownsOwnedBy(faction.FactionId).Count == 0)
            {
                faction.Manpower = Math.Max(0, faction.Manpower - Math.Max(15, faction.Manpower / 3));
                faction.CommandChainAlive = Math.Max(0, faction.CommandChainAlive - 1);
                CheckFactionEradication(state, faction, logger);
            }
        }
    }

    private static void ProcessHostileOccupationUnrest(StrategicWorldState state, EcosystemLogger? logger)
    {
        foreach (var town in state.Towns.Values)
        {
            if (town.IsRazed) continue;

            bool foreignOccupation = !string.Equals(town.OwnerFactionId, town.OriginalCultureFactionId, StringComparison.Ordinal);
            if (foreignOccupation)
            {
                double policingRatio = town.GarrisonStrength / Math.Max(10.0, town.Population * 0.4);
                if (policingRatio < 1.0)
                {
                    town.Unrest = Math.Min(100.0, town.Unrest + (1.0 - policingRatio) * 3.5);
                }
                else
                {
                    town.Unrest = Math.Max(0.0, town.Unrest - 0.8);
                }

                if (town.Unrest >= 95.0 && state.Factions.TryGetValue(town.OriginalCultureFactionId, out var orig) && !orig.IsEradicated)
                {
                    town.GarrisonStrength = Math.Max(5, town.GarrisonStrength - 15);
                    town.Unrest = 60.0;
                    string msg = $"Popular uprising in {town.Name} weakened occupying garrison!";
                    state.EmitEvent(EcosystemEventKind.BattleResolved, town.TownId, town.OwnerFactionId, msg);
                    logger?.Warn(state.StrategicTick, LogSegment.War, "OccupationUprising", msg, $"Garrison={town.GarrisonStrength}, Unrest={town.Unrest:F0}");
                }
            }
            else if (!town.IsUnderSiege && !town.HasShortage(CommodityCategory.Food))
            {
                town.Unrest = Math.Max(0.0, town.Unrest - 1.5);
            }
        }
    }

    private static void ResolveOffScreenCampaigns(StrategicWorldState state, EcosystemLogger? logger)
    {
        foreach (var town in state.Towns.Values)
        {
            town.IsUnderSiege = false;
        }

        ulong battleCounter = 0;
        foreach (var attacker in state.Factions.Values)
        {
            if (attacker.IsEradicated || attacker.ActiveWars.Count == 0) continue;
            // Fixes M2: Player conducts their own campaigns rather than silent automatic off-screen pool drain
            if (attacker.HasTrait(FactionTraits.PlayerFaction)) continue;
            if (attacker.HasTrait(FactionTraits.PlayingTall)) continue;
            if (attacker.Supplies < 35.0 || attacker.Manpower < 15) continue;

            var attackerTowns = state.GetTownsOwnedBy(attacker.FactionId);
            if (attackerTowns.Count == 0) continue;

            // Fixes M2: Evaluate all (ownTown, enemyTown) pairs to pick the truly closest front
            TownState? targetTown = null;
            double bestDistance = double.MaxValue;

            foreach (var enemyId in attacker.ActiveWars)
            {
                if (!state.Factions.TryGetValue(enemyId, out var enemy) || enemy.IsEradicated) continue;
                var enemyTowns = state.GetTownsOwnedBy(enemyId);
                foreach (var town in enemyTowns)
                {
                    foreach (var ownTown in attackerTowns)
                    {
                        double dist = StrategicWorldState.DistanceBetween(ownTown, town);
                        if (dist < bestDistance)
                        {
                            bestDistance = dist;
                            targetTown = town;
                        }
                    }
                }
            }

            if (targetTown is null) continue;
            if (!state.Factions.TryGetValue(targetTown.OwnerFactionId, out var defender)) continue;

            ResolveTownBattle(state, attacker, defender, targetTown, bestDistance, ++battleCounter, preferRaze: false, logger: logger);
        }
    }

    public static void ResolveTownBattle(
        StrategicWorldState state,
        FactionState attacker,
        FactionState defender,
        TownState targetTown,
        double supplyDistance,
        ulong counter = 1,
        bool preferRaze = false,
        EcosystemLogger? logger = null)
    {
        targetTown.IsUnderSiege = true;

        double distanceAttrition = 1.0 + Math.Pow(supplyDistance / 25000.0, 1.5) * 0.35;
        double envAttrition = targetTown.IsHarshEnvironment && attacker.TechLevel < 3 ? 1.45 : 1.0;

        double supplyCost = 22.0 * distanceAttrition * envAttrition;
        long catCost = (long)(800 * distanceAttrition);
        attacker.Supplies = Math.Max(0.0, attacker.Supplies - supplyCost);
        attacker.Cats = Math.Max(0, attacker.Cats - catCost);

        defender.Supplies = Math.Max(0.0, defender.Supplies - 14.0);
        defender.Cats = Math.Max(0, defender.Cats - 400);

        double atkRoll = 0.85 + DeterministicRng.NextDouble(state.WorldSeed, state.StrategicTick, "war_atk", counter) * 0.30;
        double defRoll = 0.85 + DeterministicRng.NextDouble(state.WorldSeed, state.StrategicTick, "war_def", counter) * 0.30;

        double atkPower = (25.0 + attacker.Manpower * 0.18 + attacker.TechLevel * 6.0) / (distanceAttrition * envAttrition) * atkRoll;
        double defPower = (targetTown.GarrisonStrength * (0.6 + targetTown.GarrisonQuality / 100.0) + targetTown.InfrastructureLevel * 8.0) * defRoll;

        if (defender.Supplies < 20.0) defPower *= 0.65;
        if (attacker.Supplies < 20.0) atkPower *= 0.65;

        int defenderLosses = Math.Max(1, (int)Math.Round(atkPower * 0.35));
        int attackerLosses = Math.Max(1, (int)Math.Round(defPower * 0.25));

        targetTown.GarrisonStrength = Math.Max(0, targetTown.GarrisonStrength - defenderLosses);
        attacker.Manpower = Math.Max(0, attacker.Manpower - attackerLosses);

        targetTown.AddStockpile(CommodityCategory.Medical, -defenderLosses * 0.8);

        string msg = $"{attacker.Name} assaulted {targetTown.Name} ({defender.Name}): atk -{attackerLosses}, garrison -{defenderLosses} (rem {targetTown.GarrisonStrength})";
        state.EmitEvent(EcosystemEventKind.BattleResolved, attacker.FactionId, targetTown.TownId, msg);
        logger?.Info(state.StrategicTick, LogSegment.War, "ResolveTownBattle", msg,
            $"AtkPower={atkPower:F1}, DefPower={defPower:F1}, RemGarrison={targetTown.GarrisonStrength}, AtkSup={attacker.Supplies:F0}");

        if (targetTown.GarrisonStrength <= 0)
        {
            bool raze = preferRaze || attacker.HasTrait(FactionTraits.MinorBandit) || attacker.HasTrait(FactionTraits.Criminal);
            ConquerTown(state, attacker, defender, targetTown, raze ? ConquestOutcome.Razed : ConquestOutcome.Annexed, logger);
        }
    }

    public static void ConquerTown(
        StrategicWorldState state,
        FactionState winner,
        FactionState loser,
        TownState town,
        ConquestOutcome outcome,
        EcosystemLogger? logger = null)
    {
        town.IsUnderSiege = false;
        winner.GlobalThreatIndex = Math.Min(100.0, winner.GlobalThreatIndex + 18.0);

        if (outcome == ConquestOutcome.Razed)
        {
            town.IsRazed = true;
            town.OwnerFactionId = "ruins";
            town.Population = 0;
            town.GarrisonStrength = 0;
            state.RegionalBanditryBonus = Math.Min(25.0, state.RegionalBanditryBonus + 3.0);
            string msg = $"{winner.Name} razed {town.Name} to ruins!";
            state.EmitEvent(EcosystemEventKind.TownRazed, winner.FactionId, town.TownId, msg);
            logger?.Warn(state.StrategicTick, LogSegment.War, "ConquerTown", msg, $"Outcome=Razed, Threat={winner.GlobalThreatIndex:F0}");
        }
        else
        {
            // Fixes M2: Garrisoning an annexed town draws from winner's real Manpower pool
            int desiredGarrison = Math.Min(town.GarrisonMax, Math.Max(12, winner.Manpower / 5));
            int deployed = Math.Min(desiredGarrison, Math.Max(5, winner.Manpower));
            winner.Manpower = Math.Max(0, winner.Manpower - deployed);

            town.OwnerFactionId = winner.FactionId;
            town.GarrisonStrength = deployed;
            town.GarrisonQuality = Math.Clamp(40.0 + winner.TechLevel * 10.0, 25.0, 90.0);
            town.Unrest = string.Equals(winner.FactionId, town.OriginalCultureFactionId, StringComparison.Ordinal) ? 10.0 : 65.0;
            string msg = $"{winner.Name} annexed {town.Name} from {loser.Name}!";
            state.EmitEvent(EcosystemEventKind.TownConquered, winner.FactionId, town.TownId, msg);
            logger?.Info(state.StrategicTick, LogSegment.War, "ConquerTown", msg, $"Outcome=Annexed, DeployedGarrison={deployed}, Unrest={town.Unrest:F0}");
        }

        // Fixes A4: Losing capital damages command chain; losing the very last town collapses remaining command
        if (town.IsCapital)
        {
            loser.CommandChainAlive = Math.Max(0, loser.CommandChainAlive - 2);
        }
        if (state.GetTownsOwnedBy(loser.FactionId).Count == 0)
        {
            loser.CommandChainAlive = Math.Max(0, loser.CommandChainAlive - 1);
        }

        CheckFactionEradication(state, loser, logger);
    }

    /// <summary>
    /// Section 3.2.3 & 3.2.4: Complete faction eradication & diaspora remnants.
    /// </summary>
    public static bool CheckFactionEradication(StrategicWorldState state, FactionState faction, EcosystemLogger? logger = null)
    {
        if (faction.IsEradicated || faction.HasTrait(FactionTraits.PlayerFaction)) return false;

        var remainingTowns = state.GetTownsOwnedBy(faction.FactionId);
        if (remainingTowns.Count == 0 && (faction.CommandChainAlive <= 0 || faction.Manpower < 15))
        {
            faction.IsEradicated = true;
            faction.Supplies = 0;
            faction.Manpower = 0;

            // Fixes A6: Clean up all wars, alliances, sanctions, and vassal/overlord links
            state.CleanupFactionReferences(faction.FactionId);

            // Section 3.2.4: Diaspora increases road banditry & sends refugees to Playing Tall towns
            state.RegionalBanditryBonus = Math.Min(30.0, state.RegionalBanditryBonus + 6.0);
            foreach (var neutralTown in state.Towns.Values)
            {
                if (!neutralTown.IsRazed && state.Factions.TryGetValue(neutralTown.OwnerFactionId, out var owner) &&
                    owner.HasTrait(FactionTraits.PlayingTall))
                {
                    neutralTown.Population += 15;
                }
            }

            string msg = $"{faction.Name} has been completely eradicated! Survivors scattered as diaspora bandits and refugees.";
            state.EmitEvent(EcosystemEventKind.FactionEradicated, faction.FactionId, string.Empty, msg);
            state.EmitEvent(EcosystemEventKind.DiasporaSpawned, faction.FactionId, string.Empty,
                $"Regional road banditry rose (+6.0) following the collapse of {faction.Name}.");
            logger?.Warn(state.StrategicTick, LogSegment.War, "CheckFactionEradication", msg, $"Eradicated=true, Banditry={state.RegionalBanditryBonus:F1}");
            return true;
        }
        return false;
    }

    /// <summary>
    /// Section 6.2.3: Governance Cap breaks apart minor/bandit factions that over-expand.
    /// Fixes A3: Creates a real, playable/simulatable FactionState for the splinter warlord.
    /// </summary>
    private static void CheckGovernanceCaps(StrategicWorldState state, EcosystemLogger? logger)
    {
        var candidates = new List<FactionState>();
        foreach (var f in state.Factions.Values)
        {
            if (!f.IsEradicated && f.HasTrait(FactionTraits.MinorBandit))
            {
                candidates.Add(f);
            }
        }

        foreach (var faction in candidates)
        {
            var towns = state.GetTownsOwnedBy(faction.FactionId);
            if (towns.Count <= faction.GovernanceCap) continue;

            var splinterTown = towns[^1];
            string splinterId = $"{faction.FactionId}_splinter";

            if (!state.Factions.TryGetValue(splinterId, out var splinter) || splinter.IsEradicated)
            {
                splinter = new FactionState
                {
                    FactionId = splinterId,
                    Name = $"{faction.Name} Renegades",
                    Traits = FactionTraits.MinorBandit | FactionTraits.Criminal,
                    Cats = Math.Max(5_000, faction.Cats / 4),
                    Supplies = Math.Max(80.0, faction.Supplies / 4),
                    Manpower = Math.Max(30, faction.Manpower / 4),
                    TechLevel = faction.TechLevel,
                    GovernanceCap = Math.Max(1, faction.GovernanceCap),
                    CommandChainAlive = 2
                };
                state.Factions[splinterId] = splinter;
            }

            splinterTown.OwnerFactionId = splinterId;
            splinterTown.Unrest = 30.0;
            FactionState.AddSortedUnique(splinter.ActiveWars, faction.FactionId);
            FactionState.AddSortedUnique(faction.ActiveWars, splinterId);

            string msg = $"{faction.Name} exceeded Governance Cap ({faction.GovernanceCap}); {splinter.Name} seceded in {splinterTown.Name}!";
            state.EmitEvent(EcosystemEventKind.GovernanceFragmentation, faction.FactionId, splinterTown.TownId, msg);
            logger?.Warn(state.StrategicTick, LogSegment.War, "CheckGovernanceCaps", msg, $"SplinterFaction={splinterId}, Town={splinterTown.TownId}");
        }
    }

    /// <summary>
    /// Section 6.2.4: Containment Coalitions (Balance of Power) when Global Threat Index spikes.
    /// Fixes B3: Excludes MinorBandit from formal empire alliances and clears prior alliances with aggressor.
    /// </summary>
    private static void CheckBalanceOfPowerCoalitions(StrategicWorldState state, EcosystemLogger? logger)
    {
        foreach (var aggressor in state.Factions.Values)
        {
            if (aggressor.IsEradicated) continue;
            if (aggressor.GlobalThreatIndex > 0.0)
            {
                aggressor.GlobalThreatIndex = Math.Max(0.0, aggressor.GlobalThreatIndex - 0.5);
            }

            if (aggressor.GlobalThreatIndex < 70.0) continue;

            var coalitionMembers = new List<FactionState>();
            foreach (var other in state.Factions.Values)
            {
                if (other.IsEradicated || other.FactionId == aggressor.FactionId) continue;
                if (other.OverlordFactionId == aggressor.FactionId) continue;
                if (other.HasTrait(FactionTraits.PlayingTall) ||
                    other.HasTrait(FactionTraits.PlayerFaction) ||
                    other.HasTrait(FactionTraits.MinorBandit)) continue;

                if (!other.IsAtWarWith(aggressor.FactionId))
                {
                    coalitionMembers.Add(other);
                }
            }

            if (coalitionMembers.Count >= 2)
            {
                for (int i = 0; i < coalitionMembers.Count; i++)
                {
                    var m = coalitionMembers[i];
                    FactionState.RemoveSorted(m.ActiveAlliances, aggressor.FactionId);
                    FactionState.RemoveSorted(aggressor.ActiveAlliances, m.FactionId);
                    FactionState.AddSortedUnique(m.ActiveWars, aggressor.FactionId);
                    FactionState.AddSortedUnique(aggressor.ActiveWars, m.FactionId);

                    for (int j = i + 1; j < coalitionMembers.Count; j++)
                    {
                        var peer = coalitionMembers[j];
                        FactionState.RemoveSorted(m.ActiveWars, peer.FactionId);
                        FactionState.RemoveSorted(peer.ActiveWars, m.FactionId);
                        FactionState.AddSortedUnique(m.ActiveAlliances, peer.FactionId);
                        FactionState.AddSortedUnique(peer.ActiveAlliances, m.FactionId);
                    }
                }

                aggressor.GlobalThreatIndex = 50.0;
                string msg = $"Balance-of-Power Containment Coalition formed by {coalitionMembers.Count} factions against {aggressor.Name}!";
                state.EmitEvent(EcosystemEventKind.ContainmentCoalition, aggressor.FactionId, string.Empty, msg);
                logger?.Warn(state.StrategicTick, LogSegment.War, "CheckBalanceOfPowerCoalitions", msg, $"CoalitionSize={coalitionMembers.Count}");
            }
        }
    }
}
