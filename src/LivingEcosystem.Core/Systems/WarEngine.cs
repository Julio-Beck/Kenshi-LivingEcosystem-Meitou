using LivingEcosystem.Core.Diagnostics;
using LivingEcosystem.Core.Models;

namespace LivingEcosystem.Core.Systems;

/// <summary>
/// Section 3 & 6.2: Off-Screen War Simulation, Pool Consumption, Conquest/Razing,
/// Complete Faction Eradication, Diaspora, Governance Cap, and Containment Coalitions.
/// Fixes A3 (clear IsCapital on annexation, break vassalage on coalition war, exclude landless from coalitions)
/// and M4 (require Cats >= 500 for campaigns, debit parent faction on splinter, prevent _splinter_splinter recursion).
/// </summary>
public sealed class WarEngine
{
    private readonly List<FactionState> _scratchBandits = new(8);
    private readonly List<FactionState> _scratchCoalition = new(8);

    /// <summary>
    /// When true (live MeitouClient world), WarEngine never deals remote off-screen damage or flips towns magically;
    /// instead it dispatches CampaignDispatched orders so PhysicalCampaignBridge spawns real marching armies,
    /// and battles/conquests only resolve once a real army physically reaches the target city and defeats its defenders.
    /// Defaults to false for headless deterministic unit tests.
    /// </summary>
    public bool RequirePhysicalArrivalForConquest { get; set; }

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

    private static void DecayLandlessFactions(StrategicWorldState state, EcosystemLogger? logger)
    {
        var factions = state.GetFactionsSpan();
        for (int i = 0; i < factions.Length; i++)
        {
            var faction = factions[i];
            if (faction.IsEradicated || faction.HasTrait(FactionTraits.PlayerFaction)) continue;
            if (faction.FactionId == "traders_guild") continue;

            if (!state.HasAnyTownOwnedBy(faction.FactionId))
            {
                faction.Manpower = Math.Max(0, faction.Manpower - Math.Max(15, faction.Manpower / 3));
                faction.CommandChainAlive = Math.Max(0, faction.CommandChainAlive - 1);
                CheckFactionEradication(state, faction, logger);
            }
        }
    }

    private static void ProcessHostileOccupationUnrest(StrategicWorldState state, EcosystemLogger? logger)
    {
        var towns = state.GetTownsSpan();
        for (int i = 0; i < towns.Length; i++)
        {
            var town = towns[i];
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
                    if (logger is not null && logger.IsEnabled(LogSegment.War, LogLevel.Warning))
                    {
                        logger.Warn(state.StrategicTick, LogSegment.War, "OccupationUprising", msg, $"Garrison={town.GarrisonStrength}, Unrest={town.Unrest:F0}");
                    }
                }
            }
            else if (!town.IsUnderSiege && !town.HasShortage(CommodityCategory.Food))
            {
                town.Unrest = Math.Max(0.0, town.Unrest - 1.5);
            }
        }
    }

    private void ResolveOffScreenCampaigns(StrategicWorldState state, EcosystemLogger? logger)
    {
        var towns = state.GetTownsSpan();
        if (!RequirePhysicalArrivalForConquest)
        {
            for (int i = 0; i < towns.Length; i++)
            {
                towns[i].IsUnderSiege = false;
            }
        }

        ulong battleCounter = 0;
        var factions = state.GetFactionsSpan();
        for (int fIdx = 0; fIdx < factions.Length; fIdx++)
        {
            var attacker = factions[fIdx];
            if (attacker.IsEradicated || attacker.ActiveWars.Count == 0) continue;
            if (attacker.HasTrait(FactionTraits.PlayerFaction)) continue;
            if (attacker.HasTrait(FactionTraits.PlayingTall)) continue;
            if (attacker.Supplies < 35.0 || attacker.Manpower < 15 || attacker.Cats < 500) continue;
            if (!state.HasAnyTownOwnedBy(attacker.FactionId)) continue;

            TownState? targetTown = null;
            double bestDistanceSq = double.MaxValue;

            // Zero-allocation closest front pair search using squared distance (avoids Sqrt inside inner loop!)
            for (int tIdx = 0; tIdx < towns.Length; tIdx++)
            {
                var enemyTown = towns[tIdx];
                if (enemyTown.IsRazed || !attacker.IsAtWarWith(enemyTown.OwnerFactionId)) continue;
                if (!state.Factions.TryGetValue(enemyTown.OwnerFactionId, out var enemyFac) || enemyFac.IsEradicated) continue;

                for (int oIdx = 0; oIdx < towns.Length; oIdx++)
                {
                    var ownTown = towns[oIdx];
                    if (ownTown.IsRazed || !string.Equals(ownTown.OwnerFactionId, attacker.FactionId, StringComparison.Ordinal)) continue;
                    double dx = ownTown.X - enemyTown.X;
                    double dz = ownTown.Z - enemyTown.Z;
                    double d2 = dx * dx + dz * dz;
                    if (d2 < bestDistanceSq)
                    {
                        bestDistanceSq = d2;
                        targetTown = enemyTown;
                    }
                }
            }

            if (targetTown is null) continue;
            if (!state.Factions.TryGetValue(targetTown.OwnerFactionId, out var defender)) continue;

            if (RequirePhysicalArrivalForConquest)
            {
                // Live world mode: calculate required invasion force based on defender garrison & unit quality,
                // verify finite available troops without leaving any town below its defense reserve,
                // and NEVER launch suicide attacks (reinforce frontline from interior instead!).
                int needed = ComputeRequiredInvasionForce(attacker, targetTown);
                int minViable = (int)Math.Ceiling(needed * 0.70);
                var launchTown = FindNearestOwnedTown(state, attacker.FactionId, targetTown.X, targetTown.Z);
                if (launchTown is null) continue;

                int available = ComputeAvailableExpeditionForce(state, attacker, launchTown.TownId);
                double supplyNeeded = needed * 1.2;
                long catNeeded = needed * 25L;

                if (available < minViable || attacker.Supplies < supplyNeeded || attacker.Cats < catNeeded)
                {
                    // Not strong enough to attack without leaving cities undefended -> pull reinforcements from interior!
                    ReinforceFrontlineFromInterior(state, attacker, launchTown, logger);
                    continue;
                }

                int dispatchedSize = Math.Min(needed, available);
                CommitExpeditionForce(state, attacker, launchTown.TownId, dispatchedSize);
                attacker.Supplies = Math.Max(0.0, attacker.Supplies - dispatchedSize * 1.2);
                attacker.Cats = Math.Max(0, attacker.Cats - dispatchedSize * 25L);

                string dispatchMsg = $"{attacker.Name} mobilized {dispatchedSize} soldiers from {launchTown.Name} toward {targetTown.Name} ({defender.Name}) [Size={dispatchedSize}]!";
                state.EmitEvent(EcosystemEventKind.CampaignDispatched, attacker.FactionId, targetTown.TownId, dispatchMsg);
                logger?.Info(state.StrategicTick, LogSegment.War, "DispatchCampaign", dispatchMsg,
                    $"Size={dispatchedSize}/{needed}, Distance={Math.Sqrt(bestDistanceSq):F0}, RemMP={attacker.Manpower}");
            }
            else
            {
                ResolveTownBattle(state, attacker, defender, targetTown, Math.Sqrt(bestDistanceSq), ++battleCounter, preferRaze: false, logger: logger);
            }
        }
    }

    public static int ComputeRequiredInvasionForce(FactionState attacker, TownState targetTown)
    {
        double fortificationMult = targetTown.GarrisonStrength > 20 ? 1.25 : 1.0;
        double targetDefense = targetTown.GarrisonStrength * (0.65 + targetTown.GarrisonQuality / 100.0) * fortificationMult;

        double unitQuality = 1.0;
        if (attacker.HasTrait(FactionTraits.Honorable)) unitQuality = 1.35;       // Shek elite warriors
        else if (attacker.HasTrait(FactionTraits.Scientific)) unitQuality = 1.25; // Tech Hunters
        else if (attacker.HasTrait(FactionTraits.Fanatic)) unitQuality = 1.15;    // Holy Nation Paladins
        else if (attacker.HasTrait(FactionTraits.Slaver) || attacker.HasTrait(FactionTraits.Mercantile)) unitQuality = 1.10; // UC Samurai
        else if (attacker.HasTrait(FactionTraits.MinorBandit) || attacker.HasTrait(FactionTraits.Criminal)) unitQuality = 0.90;

        unitQuality += attacker.TechLevel * 0.05;
        int rawNeeded = (int)Math.Ceiling((targetDefense / unitQuality) * 1.15);
        // Real conquering armies: 15..80 soldiers scaled to actual target city defense (no artificial 32-man cap)
        return Math.Clamp(rawNeeded, 15, 80);
    }

    public static int GetMandatoryGarrisonReserve(TownState town, bool isFrontline)
    {
        double ratio = (isFrontline || town.IsUnderSiege || town.Unrest >= 40.0) ? 0.50 : 0.30;
        return Math.Min(town.GarrisonMax, Math.Max(8, (int)Math.Ceiling(town.GarrisonMax * ratio)));
    }

    public static int ComputeAvailableExpeditionForce(StrategicWorldState state, FactionState faction, string frontlineTownId)
    {
        int total = Math.Max(0, faction.Manpower);
        var towns = state.GetTownsSpan();
        for (int i = 0; i < towns.Length; i++)
        {
            var t = towns[i];
            if (t.IsRazed || !string.Equals(t.OwnerFactionId, faction.FactionId, StringComparison.Ordinal)) continue;
            bool isFront = string.Equals(t.TownId, frontlineTownId, StringComparison.Ordinal);
            int reserve = GetMandatoryGarrisonReserve(t, isFront);
            total += Math.Max(0, t.GarrisonStrength - reserve);
        }
        return total;
    }

    private static void CommitExpeditionForce(StrategicWorldState state, FactionState faction, string frontlineTownId, int count)
    {
        int remaining = count;

        // 1. Draw from faction reserve manpower first
        int fromManpower = Math.Min(remaining, Math.Max(0, faction.Manpower));
        faction.Manpower -= fromManpower;
        remaining -= fromManpower;
        if (remaining <= 0) return;

        var towns = state.GetTownsSpan();

        // 2. Draw surplus garrison from safe interior towns next (keeps frontline fortified!)
        for (int i = 0; i < towns.Length && remaining > 0; i++)
        {
            var t = towns[i];
            if (t.IsRazed || !string.Equals(t.OwnerFactionId, faction.FactionId, StringComparison.Ordinal)) continue;
            if (string.Equals(t.TownId, frontlineTownId, StringComparison.Ordinal)) continue;

            int reserve = GetMandatoryGarrisonReserve(t, isFrontline: false);
            int surplus = Math.Max(0, t.GarrisonStrength - reserve);
            int take = Math.Min(remaining, surplus);
            t.GarrisonStrength -= take;
            remaining -= take;
        }

        // 3. Draw remaining surplus from frontline town (never dropping below 50% defense reserve)
        for (int i = 0; i < towns.Length && remaining > 0; i++)
        {
            var t = towns[i];
            if (t.IsRazed || !string.Equals(t.TownId, frontlineTownId, StringComparison.Ordinal)) continue;

            int reserve = GetMandatoryGarrisonReserve(t, isFrontline: true);
            int surplus = Math.Max(0, t.GarrisonStrength - reserve);
            int take = Math.Min(remaining, surplus);
            t.GarrisonStrength -= take;
            remaining -= take;
        }
    }

    private static void ReinforceFrontlineFromInterior(
        StrategicWorldState state,
        FactionState faction,
        TownState frontlineTown,
        EcosystemLogger? logger)
    {
        if (frontlineTown.GarrisonStrength >= frontlineTown.GarrisonMax) return;

        var towns = state.GetTownsSpan();
        int needed = frontlineTown.GarrisonMax - frontlineTown.GarrisonStrength;
        int transferred = 0;

        for (int i = 0; i < towns.Length && needed > 0; i++)
        {
            var donor = towns[i];
            if (donor.IsRazed || donor.IsUnderSiege) continue;
            if (!string.Equals(donor.OwnerFactionId, faction.FactionId, StringComparison.Ordinal)) continue;
            if (string.Equals(donor.TownId, frontlineTown.TownId, StringComparison.Ordinal)) continue;

            int reserve = GetMandatoryGarrisonReserve(donor, isFrontline: false);
            int surplus = Math.Max(0, donor.GarrisonStrength - reserve);
            if (surplus <= 0) continue;

            int move = Math.Min(Math.Min(surplus, needed), 10);
            donor.GarrisonStrength -= move;
            frontlineTown.GarrisonStrength += move;
            needed -= move;
            transferred += move;
        }

        if (transferred > 0 && logger is not null && logger.IsEnabled(LogSegment.War, LogLevel.Info))
        {
            logger.Info(state.StrategicTick, LogSegment.War, "InteriorReinforcement",
                $"{faction.Name} reinforced frontline {frontlineTown.Name} with +{transferred} troops from interior garrisons",
                $"NewGarrison={frontlineTown.GarrisonStrength}/{frontlineTown.GarrisonMax}");
        }
    }

    private static TownState? FindNearestOwnedTown(StrategicWorldState state, string factionId, float x, float z)
    {
        var towns = state.GetTownsSpan();
        TownState? best = null;
        double bestDistSq = double.MaxValue;
        for (int i = 0; i < towns.Length; i++)
        {
            var t = towns[i];
            if (t.IsRazed || !string.Equals(t.OwnerFactionId, factionId, StringComparison.Ordinal)) continue;
            double dx = t.X - x;
            double dz = t.Z - z;
            double d2 = dx * dx + dz * dz;
            if (d2 < bestDistSq)
            {
                bestDistSq = d2;
                best = t;
            }
        }
        return best;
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

        // Fortified walls & gates give intact garrisons a realistic defensive advantage
        double fortificationMult = targetTown.GarrisonStrength > 20 ? 1.35 : 1.0;
        double atkPower = (22.0 + attacker.Manpower * 0.14 + attacker.TechLevel * 5.0) / (distanceAttrition * envAttrition) * atkRoll;
        double defPower = (targetTown.GarrisonStrength * (0.65 + targetTown.GarrisonQuality / 100.0) + targetTown.InfrastructureLevel * 10.0) * fortificationMult * defRoll;

        if (defender.Supplies < 20.0) defPower *= 0.65;
        if (attacker.Supplies < 20.0) atkPower *= 0.65;

        // Sustained siege attrition rather than instant 3-tick city collapses
        int defenderLosses = Math.Max(1, (int)Math.Round(atkPower * 0.14));
        int attackerLosses = Math.Max(1, (int)Math.Round(defPower * 0.18));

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
        bool wasLoserCapital = town.IsCapital;
        town.IsUnderSiege = false;
        winner.GlobalThreatIndex = Math.Min(100.0, winner.GlobalThreatIndex + 18.0);

        if (outcome == ConquestOutcome.Razed)
        {
            town.IsRazed = true;
            town.IsCapital = false;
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
            int desiredGarrison = Math.Min(town.GarrisonMax, Math.Max(12, winner.Manpower / 5));
            int deployed = Math.Min(desiredGarrison, Math.Max(5, winner.Manpower));
            winner.Manpower = Math.Max(0, winner.Manpower - deployed);

            bool winnerAlreadyHasCapital = state.HasCapitalOwnedBy(winner.FactionId);
            town.OwnerFactionId = winner.FactionId;
            town.IsCapital = !winnerAlreadyHasCapital;
            town.GarrisonStrength = deployed;
            town.GarrisonQuality = Math.Clamp(40.0 + winner.TechLevel * 10.0, 25.0, 90.0);
            town.Unrest = string.Equals(winner.FactionId, town.OriginalCultureFactionId, StringComparison.Ordinal) ? 10.0 : 65.0;
            string msg = $"{winner.Name} annexed {town.Name} from {loser.Name}!";
            state.EmitEvent(EcosystemEventKind.TownConquered, winner.FactionId, town.TownId, msg);
            if (logger is not null && logger.IsEnabled(LogSegment.War, LogLevel.Info))
            {
                logger.Info(state.StrategicTick, LogSegment.War, "ConquerTown", msg, $"Outcome=Annexed, DeployedGarrison={deployed}, Unrest={town.Unrest:F0}");
            }
        }

        if (wasLoserCapital)
        {
            loser.CommandChainAlive = Math.Max(0, loser.CommandChainAlive - 2);
            if (!state.HasCapitalOwnedBy(loser.FactionId))
            {
                var nextCap = state.FindFirstTownOwnedBy(loser.FactionId);
                if (nextCap is not null) nextCap.IsCapital = true;
            }
        }
        if (!state.HasAnyTownOwnedBy(loser.FactionId))
        {
            loser.CommandChainAlive = Math.Max(0, loser.CommandChainAlive - 1);
        }

        CheckFactionEradication(state, loser, logger);
    }

    public static bool CheckFactionEradication(StrategicWorldState state, FactionState faction, EcosystemLogger? logger = null)
    {
        if (faction.IsEradicated || faction.HasTrait(FactionTraits.PlayerFaction)) return false;

        if (!state.HasAnyTownOwnedBy(faction.FactionId) && (faction.CommandChainAlive <= 0 || faction.Manpower < 15))
        {
            faction.IsEradicated = true;
            faction.Supplies = 0;
            faction.Manpower = 0;

            state.CleanupFactionReferences(faction.FactionId);

            state.RegionalBanditryBonus = Math.Min(30.0, state.RegionalBanditryBonus + 6.0);
            var towns = state.GetTownsSpan();
            for (int i = 0; i < towns.Length; i++)
            {
                var neutralTown = towns[i];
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
            if (logger is not null && logger.IsEnabled(LogSegment.War, LogLevel.Warning))
            {
                logger.Warn(state.StrategicTick, LogSegment.War, "CheckFactionEradication", msg, $"Eradicated=true, Banditry={state.RegionalBanditryBonus:F1}");
            }
            return true;
        }
        return false;
    }

    private void CheckGovernanceCaps(StrategicWorldState state, EcosystemLogger? logger)
    {
        _scratchBandits.Clear();
        var allFactions = state.GetFactionsSpan();
        for (int i = 0; i < allFactions.Length; i++)
        {
            var f = allFactions[i];
            if (!f.IsEradicated && f.HasTrait(FactionTraits.MinorBandit))
            {
                _scratchBandits.Add(f);
            }
        }

        for (int b = 0; b < _scratchBandits.Count; b++)
        {
            var faction = _scratchBandits[b];
            if (state.CountTownsOwnedBy(faction.FactionId) <= faction.GovernanceCap) continue;

            var splinterTown = state.FindLastTownOwnedBy(faction.FactionId, preferNonCapital: true);
            if (splinterTown is null) continue;

            string baseId = faction.FactionId.EndsWith("_splinter", StringComparison.Ordinal)
                ? faction.FactionId[..^"_splinter".Length]
                : faction.FactionId;
            string splinterId = $"{baseId}_splinter";
            if (string.Equals(splinterId, faction.FactionId, StringComparison.Ordinal))
            {
                splinterId = $"{baseId}_rogues";
            }

            long splitCats = Math.Min(faction.Cats, Math.Max(2_000, faction.Cats / 4));
            double splitSup = Math.Min(faction.Supplies, Math.Max(40.0, faction.Supplies / 4));
            int splitMp = Math.Min(faction.Manpower, Math.Max(15, faction.Manpower / 4));

            faction.Cats = Math.Max(0, faction.Cats - splitCats);
            faction.Supplies = Math.Max(0.0, faction.Supplies - splitSup);
            faction.Manpower = Math.Max(0, faction.Manpower - splitMp);

            if (!state.Factions.TryGetValue(splinterId, out var splinter) || splinter.IsEradicated)
            {
                splinter = new FactionState
                {
                    FactionId = splinterId,
                    Name = $"{faction.Name} Renegades",
                    Traits = FactionTraits.MinorBandit | FactionTraits.Criminal,
                    Cats = splitCats,
                    Supplies = splitSup,
                    Manpower = splitMp,
                    TechLevel = faction.TechLevel,
                    GovernanceCap = Math.Max(1, faction.GovernanceCap),
                    CommandChainAlive = 2
                };
                state.Factions[splinterId] = splinter;
                state.InvalidateFactionsCache();
            }
            else
            {
                splinter.Cats += splitCats;
                splinter.Supplies = Math.Min(5000.0, splinter.Supplies + splitSup);
                splinter.Manpower += splitMp;
            }

            bool splinterHasCap = state.HasCapitalOwnedBy(splinterId);
            splinterTown.OwnerFactionId = splinterId;
            splinterTown.IsCapital = !splinterHasCap;
            splinterTown.Unrest = 30.0;

            FactionState.AddSortedUnique(splinter.ActiveWars, faction.FactionId);
            FactionState.AddSortedUnique(faction.ActiveWars, splinterId);

            string msg = $"{faction.Name} exceeded Governance Cap ({faction.GovernanceCap}); {splinter.Name} seceded in {splinterTown.Name}!";
            state.EmitEvent(EcosystemEventKind.GovernanceFragmentation, faction.FactionId, splinterTown.TownId, msg);
            if (logger is not null && logger.IsEnabled(LogSegment.War, LogLevel.Warning))
            {
                logger.Warn(state.StrategicTick, LogSegment.War, "CheckGovernanceCaps", msg, $"SplinterFaction={splinterId}, Town={splinterTown.TownId}");
            }
        }
    }

    private void CheckBalanceOfPowerCoalitions(StrategicWorldState state, EcosystemLogger? logger)
    {
        var factions = state.GetFactionsSpan();
        for (int aIdx = 0; aIdx < factions.Length; aIdx++)
        {
            var aggressor = factions[aIdx];
            if (aggressor.IsEradicated) continue;
            if (aggressor.GlobalThreatIndex > 0.0)
            {
                aggressor.GlobalThreatIndex = Math.Max(0.0, aggressor.GlobalThreatIndex - 0.5);
            }

            if (aggressor.GlobalThreatIndex < 70.0) continue;

            _scratchCoalition.Clear();
            for (int oIdx = 0; oIdx < factions.Length; oIdx++)
            {
                var other = factions[oIdx];
                if (other.IsEradicated || other.FactionId == aggressor.FactionId) continue;
                if (other.OverlordFactionId == aggressor.FactionId || aggressor.OverlordFactionId == other.FactionId) continue;
                if (other.HasTrait(FactionTraits.PlayingTall) ||
                    other.HasTrait(FactionTraits.PlayerFaction) ||
                    other.HasTrait(FactionTraits.MinorBandit)) continue;
                if (!state.HasAnyTownOwnedBy(other.FactionId)) continue;

                if (!other.IsAtWarWith(aggressor.FactionId))
                {
                    _scratchCoalition.Add(other);
                }
            }

            if (_scratchCoalition.Count >= 2)
            {
                for (int i = 0; i < _scratchCoalition.Count; i++)
                {
                    var m = _scratchCoalition[i];
                    FactionState.RemoveSorted(m.ActiveAlliances, aggressor.FactionId);
                    FactionState.RemoveSorted(aggressor.ActiveAlliances, m.FactionId);
                    FactionState.AddSortedUnique(m.ActiveWars, aggressor.FactionId);
                    FactionState.AddSortedUnique(aggressor.ActiveWars, m.FactionId);

                    for (int j = i + 1; j < _scratchCoalition.Count; j++)
                    {
                        var peer = _scratchCoalition[j];
                        FactionState.RemoveSorted(m.ActiveWars, peer.FactionId);
                        FactionState.RemoveSorted(peer.ActiveWars, m.FactionId);
                        FactionState.AddSortedUnique(m.ActiveAlliances, peer.FactionId);
                        FactionState.AddSortedUnique(peer.ActiveAlliances, m.FactionId);
                    }
                }

                aggressor.GlobalThreatIndex = 50.0;
                string msg = $"Balance-of-Power Containment Coalition formed by {_scratchCoalition.Count} factions against {aggressor.Name}!";
                state.EmitEvent(EcosystemEventKind.ContainmentCoalition, aggressor.FactionId, string.Empty, msg);
                if (logger is not null && logger.IsEnabled(LogSegment.War, LogLevel.Warning))
                {
                    logger.Warn(state.StrategicTick, LogSegment.War, "CheckBalanceOfPowerCoalitions", msg, $"CoalitionSize={_scratchCoalition.Count}");
                }
            }
        }
    }
}
