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

    private static void ProcessHostileOccupationUnrest(StrategicWorldState state, EcosystemLogger? logger)
    {
        foreach (var town in state.Towns.Values)
        {
            if (town.IsRazed) continue;

            bool foreignOccupation = !string.Equals(town.OwnerFactionId, town.OriginalCultureFactionId, StringComparison.Ordinal);
            if (foreignOccupation)
            {
                // Section 6.2.2: Occupied cities suffer unrest unless heavily garrisoned
                double policingRatio = town.GarrisonStrength / Math.Max(10.0, town.Population * 0.4);
                if (policingRatio < 1.0)
                {
                    town.Unrest = Math.Min(100.0, town.Unrest + (1.0 - policingRatio) * 3.5);
                }
                else
                {
                    town.Unrest = Math.Max(0.0, town.Unrest - 0.8);
                }

                // Uprising when unrest reaches critical level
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
        // Reset siege flags each tick before recalculating active fronts
        foreach (var town in state.Towns.Values)
        {
            town.IsUnderSiege = false;
        }

        ulong battleCounter = 0;
        foreach (var attacker in state.Factions.Values)
        {
            if (attacker.IsEradicated || attacker.ActiveWars.Count == 0) continue;
            if (attacker.HasTrait(FactionTraits.PlayingTall)) continue; // Playing Tall only does punitive raids via StrategicAiEngine
            if (attacker.Supplies < 35.0 || attacker.Manpower < 15) continue;

            var attackerTowns = state.GetTownsOwnedBy(attacker.FactionId);
            if (attackerTowns.Count == 0 && !attacker.HasTrait(FactionTraits.PlayerFaction)) continue;

            // Pick closest enemy town across active wars
            TownState? targetTown = null;
            double bestDistance = double.MaxValue;
            TownState? launchBase = attackerTowns.Count > 0 ? attackerTowns[0] : null;

            foreach (var enemyId in attacker.ActiveWars)
            {
                if (!state.Factions.TryGetValue(enemyId, out var enemy) || enemy.IsEradicated) continue;
                foreach (var town in state.GetTownsOwnedBy(enemyId))
                {
                    double dist = launchBase is not null ? StrategicWorldState.DistanceBetween(launchBase, town) : 500.0;
                    if (dist < bestDistance)
                    {
                        bestDistance = dist;
                        targetTown = town;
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

        // Section 6.2.1 & 6.2.5: Distance logistical attrition & harsh environment penalty (Kenshi world coords ~10k-60k)
        double distanceAttrition = 1.0 + Math.Pow(supplyDistance / 25000.0, 1.5) * 0.35;
        double envAttrition = targetTown.IsHarshEnvironment && attacker.TechLevel < 3 ? 1.45 : 1.0;

        // Section 3.1.2: Consume real war pools (Supplies, Manpower, Cats)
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

        // Section 3.1.3: Depleted war pools degrade combat effectiveness
        if (defender.Supplies < 20.0) defPower *= 0.65;
        if (attacker.Supplies < 20.0) atkPower *= 0.65;

        int defenderLosses = Math.Max(1, (int)Math.Round(atkPower * 0.35));
        int attackerLosses = Math.Max(1, (int)Math.Round(defPower * 0.25));

        targetTown.GarrisonStrength = Math.Max(0, targetTown.GarrisonStrength - defenderLosses);
        attacker.Manpower = Math.Max(0, attacker.Manpower - attackerLosses);

        // Consume local town medical supplies during battle
        targetTown.AddStockpile(CommodityCategory.Medical, -defenderLosses * 0.8);

        string msg = $"{attacker.Name} assaulted {targetTown.Name} ({defender.Name}): atk -{attackerLosses}, garrison -{defenderLosses} (rem {targetTown.GarrisonStrength})";
        state.EmitEvent(EcosystemEventKind.BattleResolved, attacker.FactionId, targetTown.TownId, msg);
        logger?.Info(state.StrategicTick, LogSegment.War, "ResolveTownBattle", msg,
            $"AtkPower={atkPower:F1}, DefPower={defPower:F1}, RemGarrison={targetTown.GarrisonStrength}, AtkSup={attacker.Supplies:F0}");

        // Section 3.2.1 & 3.2.2: Dynamic sovereignty transfer when garrison hits 0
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
            town.OwnerFactionId = winner.FactionId;
            town.GarrisonStrength = Math.Min(town.GarrisonMax, Math.Max(12, winner.Manpower / 5));
            town.GarrisonQuality = Math.Clamp(40.0 + winner.TechLevel * 10.0, 25.0, 90.0);
            town.Unrest = string.Equals(winner.FactionId, town.OriginalCultureFactionId, StringComparison.Ordinal) ? 10.0 : 65.0;
            string msg = $"{winner.Name} annexed {town.Name} from {loser.Name}!";
            state.EmitEvent(EcosystemEventKind.TownConquered, winner.FactionId, town.TownId, msg);
            logger?.Info(state.StrategicTick, LogSegment.War, "ConquerTown", msg, $"Outcome=Annexed, NewOwner={winner.FactionId}, Unrest={town.Unrest:F0}");
        }

        if (town.IsCapital)
        {
            loser.CommandChainAlive = Math.Max(0, loser.CommandChainAlive - 2);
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
            faction.ActiveWars.Clear();
            faction.Supplies = 0;
            faction.Manpower = 0;

            // Remove eradicated faction from other factions' war lists
            foreach (var other in state.Factions.Values)
            {
                FactionState.RemoveSorted(other.ActiveWars, faction.FactionId);
                FactionState.RemoveSorted(other.ActiveAlliances, faction.FactionId);
            }

            // Section 3.2.4: Diaspora increases road banditry & sends refugees to neutral towns
            state.RegionalBanditryBonus = Math.Min(30.0, state.RegionalBanditryBonus + 6.0);
            foreach (var neutralTown in state.Towns.Values)
            {
                if (!neutralTown.IsRazed && state.Factions.TryGetValue(neutralTown.OwnerFactionId, out var owner) &&
                    owner.HasTrait(FactionTraits.PlayingTall))
                {
                    neutralTown.Population += 15; // Section 4.2.2: Playing Tall absorbs war refugees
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
    /// </summary>
    private static void CheckGovernanceCaps(StrategicWorldState state, EcosystemLogger? logger)
    {
        foreach (var faction in state.Factions.Values)
        {
            if (faction.IsEradicated || !faction.HasTrait(FactionTraits.MinorBandit)) continue;

            var towns = state.GetTownsOwnedBy(faction.FactionId);
            if (towns.Count > faction.GovernanceCap)
            {
                // Split off the furthest town into a rogue splinter state
                var splinterTown = towns[^1];
                splinterTown.OwnerFactionId = "rebel_splinter";
                splinterTown.Unrest = 30.0;
                string msg = $"{faction.Name} exceeded Governance Cap ({faction.GovernanceCap}); local warlord seceded in {splinterTown.Name}!";
                state.EmitEvent(EcosystemEventKind.GovernanceFragmentation, faction.FactionId, splinterTown.TownId, msg);
                logger?.Warn(state.StrategicTick, LogSegment.War, "CheckGovernanceCaps", msg, $"SplinterTown={splinterTown.TownId}");
            }
        }
    }

    /// <summary>
    /// Section 6.2.4: Containment Coalitions (Balance of Power) when Global Threat Index spikes.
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
                if (other.HasTrait(FactionTraits.PlayingTall) || other.HasTrait(FactionTraits.PlayerFaction)) continue;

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
