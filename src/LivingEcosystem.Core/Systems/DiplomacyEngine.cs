using LivingEcosystem.Core.Diagnostics;
using LivingEcosystem.Core.Models;

namespace LivingEcosystem.Core.Systems;

/// <summary>
/// Section 5: Two-Way Vassalage, Overextension, Cultural Compatibility,
/// False Submission (3-Phase Coup), Counter-Espionage, and Deep Unification.
/// Fixes A1 (ClearVassalageState on all transitions), A3 (protect PlayerFaction in UnifyFactions,
/// transfer sub-vassals, clear IsCapital), M4 (secession when Trust reaches 0), and M5 (strict bool parsing).
/// </summary>
public sealed class DiplomacyEngine
{
    public const int TicksRequiredForUnification = 20;

    public void Tick(StrategicWorldState state, EcosystemLogger? logger = null)
    {
        UpdateOverextension(state);
        ProcessVassalTributesAndPlots(state, logger);
    }

    private static void UpdateOverextension(StrategicWorldState state)
    {
        var factions = state.GetFactionsSpan();
        for (int i = 0; i < factions.Length; i++)
        {
            var faction = factions[i];
            if (faction.IsEradicated) continue;
            int ownedTowns = state.CountTownsOwnedBy(faction.FactionId);
            int totalManaged = ownedTowns + faction.VassalFactionIds.Count * 2;
            int excess = Math.Max(0, totalManaged - faction.GovernanceCap);
            faction.Overextension = Math.Clamp(excess * 15.0, 0.0, 100.0);
        }
    }

    public static int ComputeCulturalCompatibility(FactionState overlord, FactionState target, bool overlordHasSkeletonOrProstheticLeader = false)
    {
        if (target.HasTrait(FactionTraits.Fanatic) && overlordHasSkeletonOrProstheticLeader)
        {
            return -100;
        }

        int score = 20;
        if ((overlord.Traits & target.Traits & (FactionTraits.Mercantile | FactionTraits.Scientific | FactionTraits.Honorable | FactionTraits.Fanatic)) != 0)
        {
            score += 35;
        }

        if ((overlord.HasTrait(FactionTraits.Slaver) && target.HasTrait(FactionTraits.Honorable)) ||
            (overlord.HasTrait(FactionTraits.Honorable) && target.HasTrait(FactionTraits.Slaver)))
            score -= 35;

        if ((overlord.HasTrait(FactionTraits.Fanatic) && target.HasTrait(FactionTraits.Scientific)) ||
            (overlord.HasTrait(FactionTraits.Scientific) && target.HasTrait(FactionTraits.Fanatic)))
            score -= 45;

        if ((overlord.HasTrait(FactionTraits.Criminal) && target.HasTrait(FactionTraits.Honorable)) ||
            (overlord.HasTrait(FactionTraits.Honorable) && target.HasTrait(FactionTraits.Criminal)))
            score -= 40;

        return Math.Clamp(score, -100, 100);
    }

    private static bool WouldCreateVassalCycle(StrategicWorldState state, string overlordId, string targetId)
    {
        string? cursor = overlordId;
        int guard = 0;
        while (!string.IsNullOrEmpty(cursor) && guard++ < 64)
        {
            if (string.Equals(cursor, targetId, StringComparison.Ordinal)) return true;
            if (!state.Factions.TryGetValue(cursor, out var f)) break;
            cursor = f.OverlordFactionId;
        }
        return false;
    }

    public static DiplomaticActionResult AttemptVassalage(
        StrategicWorldState state,
        string overlordId,
        string targetId,
        bool overlordHasSkeletonOrProstheticLeader = false,
        bool offerPragmaticBenefits = false,
        EcosystemLogger? logger = null)
    {
        if (!state.Factions.TryGetValue(overlordId, out var overlord) ||
            !state.Factions.TryGetValue(targetId, out var target) ||
            overlord.IsEradicated || target.IsEradicated || overlordId == targetId)
        {
            logger?.Warn(state.StrategicTick, LogSegment.Diplomacy, "AttemptVassalage",
                $"Invalid vassalage request {overlordId} -> {targetId}", nameof(DiplomaticActionResult.InvalidTarget));
            return DiplomaticActionResult.InvalidTarget;
        }

        if (string.Equals(target.OverlordFactionId, overlordId, StringComparison.Ordinal) ||
            WouldCreateVassalCycle(state, overlordId, targetId))
        {
            logger?.Warn(state.StrategicTick, LogSegment.Diplomacy, "AttemptVassalage",
                $"Blocked cyclic or duplicate vassalage {overlordId} -> {targetId}", nameof(DiplomaticActionResult.InvalidTarget));
            return DiplomaticActionResult.InvalidTarget;
        }

        if (target.HasTrait(FactionTraits.MajorEmpire) && state.GetTownsOwnedBy(targetId).Count > 1)
        {
            logger?.Info(state.StrategicTick, LogSegment.Diplomacy, "AttemptVassalage",
                $"{target.Name} refused full vassalage to {overlord.Name} (intact major empire)", nameof(DiplomaticActionResult.RejectedTooLarge));
            return DiplomaticActionResult.RejectedTooLarge;
        }

        int compat = ComputeCulturalCompatibility(overlord, target, overlordHasSkeletonOrProstheticLeader);
        if (compat <= -90)
        {
            logger?.Info(state.StrategicTick, LogSegment.Diplomacy, "AttemptVassalage",
                $"{target.Name} rejected {overlord.Name} due to absolute cultural taboo (compat={compat})", nameof(DiplomaticActionResult.RejectedCulturalTaboo));
            return DiplomaticActionResult.RejectedCulturalTaboo;
        }

        double overlordPower = state.ComputeMilitaryPower(overlord);
        double targetPower = Math.Max(1.0, state.ComputeMilitaryPower(target));

        bool pragmaticAccept = offerPragmaticBenefits &&
            (target.HasTrait(FactionTraits.Scientific) || target.HasTrait(FactionTraits.Mercantile) || target.HasTrait(FactionTraits.PlayingTall));

        if (!pragmaticAccept && overlordPower < targetPower * 1.35)
        {
            logger?.Info(state.StrategicTick, LogSegment.Diplomacy, "AttemptVassalage",
                $"{overlord.Name} ({overlordPower:F0}) lacked leverage over {target.Name} ({targetPower:F0})", nameof(DiplomaticActionResult.RejectedInsufficientPower));
            return DiplomaticActionResult.RejectedInsufficientPower;
        }

        // Clean up previous overlord & reset all stale vassal policies (fixes A1)
        if (!string.IsNullOrEmpty(target.OverlordFactionId) &&
            state.Factions.TryGetValue(target.OverlordFactionId, out var previousOverlord))
        {
            FactionState.RemoveSorted(previousOverlord.VassalFactionIds, targetId);
        }
        target.ClearVassalageState();

        FactionState.RemoveSorted(overlord.ActiveWars, targetId);
        FactionState.RemoveSorted(target.ActiveWars, overlordId);

        target.OverlordFactionId = overlordId;
        FactionState.AddSortedUnique(overlord.VassalFactionIds, targetId);
        target.TrustWithOverlord = pragmaticAccept ? 70.0 : Math.Clamp(50.0 + compat * 0.4, 15.0, 85.0);

        bool falseSubmission = !pragmaticAccept && compat < 10 && overlordPower >= targetPower * 1.35;
        target.IsFalseSubmission = falseSubmission;

        if (falseSubmission)
        {
            string msg = $"{target.Name} publicly submitted to {overlord.Name} (covertly plotting resistance).";
            state.EmitEvent(EcosystemEventKind.FalseSubmissionStarted, targetId, overlordId, msg);
            logger?.Warn(state.StrategicTick, LogSegment.Diplomacy, "AttemptVassalage", msg,
                $"{DiplomaticActionResult.AcceptedAsFalseSubmission} (Compat={compat})");
            return DiplomaticActionResult.AcceptedAsFalseSubmission;
        }

        string okMsg = $"{target.Name} became a vassal of {overlord.Name} (Trust: {target.TrustWithOverlord:F0}).";
        state.EmitEvent(EcosystemEventKind.VassalageEstablished, targetId, overlordId, okMsg);
        logger?.Info(state.StrategicTick, LogSegment.Diplomacy, "AttemptVassalage", okMsg,
            $"{DiplomaticActionResult.Accepted} (Pragmatic={pragmaticAccept}, Compat={compat})");
        return DiplomaticActionResult.Accepted;
    }

    public static bool SetVassalPolicy(
        StrategicWorldState state,
        string vassalId,
        string policy,
        string value,
        EcosystemLogger? logger = null)
    {
        if (!state.Factions.TryGetValue(vassalId, out var vassal) || string.IsNullOrEmpty(vassal.OverlordFactionId))
        {
            logger?.Warn(state.StrategicTick, LogSegment.Diplomacy, "SetVassalPolicy",
                $"'{vassalId}' is not an active vassal", "false");
            return false;
        }

        switch (policy.ToLowerInvariant())
        {
            case "hostages":
                if (!int.TryParse(value, out int count) || count < 0)
                {
                    logger?.Warn(state.StrategicTick, LogSegment.Diplomacy, "SetVassalPolicy",
                        $"Invalid hostages count '{value}'", "false");
                    return false;
                }
                vassal.PoliticalHostagesHeldByOverlord = count;
                logger?.Info(state.StrategicTick, LogSegment.Diplomacy, "SetVassalPolicy",
                    $"Set political hostages for {vassal.Name}", $"Hostages={vassal.PoliticalHostagesHeldByOverlord}");
                return true;

            case "garrison":
                if (!EcosystemLogger.TryParseStrictBool(value, out bool garrisonOn))
                {
                    logger?.Warn(state.StrategicTick, LogSegment.Diplomacy, "SetVassalPolicy",
                        $"Invalid boolean '{value}' for garrison (expected on|off|true|false|1|0)", "false");
                    return false;
                }
                vassal.OverlordGarrisonPresent = garrisonOn;
                logger?.Info(state.StrategicTick, LogSegment.Diplomacy, "SetVassalPolicy",
                    $"Set overlord garrison presence in {vassal.Name}", $"Garrison={vassal.OverlordGarrisonPresent}");
                return true;

            case "taxrelief":
                if (!EcosystemLogger.TryParseStrictBool(value, out bool taxReliefOn))
                {
                    logger?.Warn(state.StrategicTick, LogSegment.Diplomacy, "SetVassalPolicy",
                        $"Invalid boolean '{value}' for taxrelief (expected on|off|true|false|1|0)", "false");
                    return false;
                }
                vassal.TaxReliefActive = taxReliefOn;
                logger?.Info(state.StrategicTick, LogSegment.Diplomacy, "SetVassalPolicy",
                    $"Set tax relief for {vassal.Name}", $"TaxRelief={vassal.TaxReliefActive}");
                return true;

            default:
                logger?.Warn(state.StrategicTick, LogSegment.Diplomacy, "SetVassalPolicy",
                    $"Unknown policy '{policy}'", "false");
                return false;
        }
    }

    public static bool InspectVassalForPlot(StrategicWorldState state, string overlordId, string vassalId, EcosystemLogger? logger = null)
    {
        if (!state.Factions.TryGetValue(vassalId, out var vassal))
        {
            logger?.Warn(state.StrategicTick, LogSegment.Diplomacy, "InspectVassalForPlot", $"Unknown vassal '{vassalId}'", "false");
            return false;
        }
        if (!string.Equals(vassal.OverlordFactionId, overlordId, StringComparison.Ordinal))
        {
            logger?.Warn(state.StrategicTick, LogSegment.Diplomacy, "InspectVassalForPlot", $"'{vassalId}' is not a vassal of '{overlordId}'", "false");
            return false;
        }

        if (vassal.IsFalseSubmission && vassal.ClandestinePrepProgress >= 20.0)
        {
            vassal.PlotUncoveredByOverlord = true;
            vassal.ClandestineWeaponStock *= 0.25;
            vassal.ClandestinePrepProgress *= 0.3;
            string msg = $"Counter-espionage uncovered clandestine Masterwork weapon caches in {vassal.Name}! Coup disrupted and slowed.";
            state.EmitEvent(EcosystemEventKind.PlotDiscovered, overlordId, vassalId, msg);
            logger?.Warn(state.StrategicTick, LogSegment.Diplomacy, "InspectVassalForPlot", msg, "PlotDiscovered=true");
            return true;
        }

        logger?.Debug(state.StrategicTick, LogSegment.Diplomacy, "InspectVassalForPlot",
            $"Inspection of {vassal.Name} by {overlordId} found no active plot (Prep={vassal.ClandestinePrepProgress:F0}%)", "false");
        return false;
    }

    private static void ProcessVassalTributesAndPlots(StrategicWorldState state, EcosystemLogger? logger)
    {
        var factions = state.GetFactionsSpan();
        for (int i = 0; i < factions.Length; i++)
        {
            var vassal = factions[i];
            if (vassal.IsEradicated || string.IsNullOrEmpty(vassal.OverlordFactionId)) continue;
            if (!state.Factions.TryGetValue(vassal.OverlordFactionId, out var overlord) || overlord.IsEradicated)
            {
                vassal.ClearVassalageState();
                continue;
            }

            if (vassal.TaxReliefActive)
            {
                vassal.TrustWithOverlord = Math.Min(100.0, vassal.TrustWithOverlord + 3.0);
            }
            else
            {
                long tribute = Math.Min(vassal.Cats / 10, 2_500);
                vassal.Cats -= tribute;
                overlord.Cats += tribute;
                double trustDelta = overlord.Overextension > 30.0 ? -1.5 : 1.0;
                vassal.TrustWithOverlord = Math.Clamp(vassal.TrustWithOverlord + trustDelta, 0.0, 100.0);
            }

            bool hostagesBlockCoup = vassal.PoliticalHostagesHeldByOverlord > 0;

            // Fixes M4: If Trust drops to 0 under overlord overextension without hostages, vassal secedes/rebels
            if (!vassal.IsFalseSubmission && vassal.TrustWithOverlord <= 0.0 && !hostagesBlockCoup)
            {
                ExecuteCoordinatedCoup(state, vassal, overlord, logger);
                continue;
            }

            if (vassal.IsFalseSubmission)
            {
                double prepGain = vassal.OverlordGarrisonPresent ? 4.0 : 14.0;
                if (vassal.PlotUncoveredByOverlord)
                {
                    prepGain *= 0.45;
                }

                vassal.ClandestineWeaponStock = Math.Min(100.0, vassal.ClandestineWeaponStock + prepGain * 0.8);
                vassal.ClandestinePrepProgress = Math.Min(100.0, vassal.ClandestinePrepProgress + prepGain);

                bool overlordVulnerable = overlord.ActiveWars.Count > 0 || overlord.Supplies < 100.0 || overlord.Overextension >= 45.0;

                if (!hostagesBlockCoup && vassal.ClandestinePrepProgress >= 100.0 && overlordVulnerable)
                {
                    ExecuteCoordinatedCoup(state, vassal, overlord, logger);
                    continue;
                }
            }

            // Section 5.3: Deep Integration & Faction Unification (never auto-eradicate PlayerFaction, fixes A3)
            if (!vassal.IsFalseSubmission && !vassal.HasTrait(FactionTraits.PlayerFaction) && vassal.TrustWithOverlord >= 95.0)
            {
                vassal.TicksAtMaxTrust++;
                if (vassal.TicksAtMaxTrust >= TicksRequiredForUnification)
                {
                    UnifyFactions(state, overlord, vassal, logger);
                }
            }
            else
            {
                vassal.TicksAtMaxTrust = 0;
            }
        }
    }

    public static void ExecuteCoordinatedCoup(StrategicWorldState state, FactionState rebelVassal, FactionState overlord, EcosystemLogger? logger = null)
    {
        double weaponStock = rebelVassal.ClandestineWeaponStock;
        FactionState.RemoveSorted(overlord.VassalFactionIds, rebelVassal.FactionId);
        // Fixes A1: Reset all vassalage policies (TaxReliefActive, Hostages, Garrison, etc.) on liberation/rebellion
        rebelVassal.ClearVassalageState();

        FactionState.AddSortedUnique(rebelVassal.ActiveWars, overlord.FactionId);
        FactionState.AddSortedUnique(overlord.ActiveWars, rebelVassal.FactionId);

        foreach (var town in state.GetTownsOwnedBy(rebelVassal.FactionId))
        {
            town.GarrisonQuality = Math.Min(95.0, town.GarrisonQuality + weaponStock * 0.35);
            town.GarrisonStrength = Math.Min(town.GarrisonMax, town.GarrisonStrength + 15);
        }

        overlord.CommandChainAlive = Math.Max(0, overlord.CommandChainAlive - 1);
        foreach (var cap in state.GetTownsOwnedBy(overlord.FactionId))
        {
            if (cap.IsCapital)
            {
                cap.GarrisonStrength = Math.Max(5, cap.GarrisonStrength - 12);
                cap.Unrest = Math.Min(100.0, cap.Unrest + 20.0);
                break;
            }
        }

        string msg = $"TREASON! {rebelVassal.Name} triggered a Coordinated Coup (Assassins + Trojan Horse + Blitz) against {overlord.Name}!";
        state.EmitEvent(EcosystemEventKind.CoordinatedCoup, rebelVassal.FactionId, overlord.FactionId, msg);
        logger?.Warn(state.StrategicTick, LogSegment.Diplomacy, "ExecuteCoordinatedCoup", msg, $"OverlordCmdChain={overlord.CommandChainAlive}");
    }

    /// <summary>
    /// Section 5.3.2: Merges two aligned factions into a single unified political bloc.
    /// Fixes A3: Protects PlayerFaction from absorption, transfers sub-vassals to overlord, and clears duplicate IsCapital.
    /// </summary>
    public static bool UnifyFactions(StrategicWorldState state, FactionState overlord, FactionState vassal, EcosystemLogger? logger = null)
    {
        if (vassal.HasTrait(FactionTraits.PlayerFaction) || overlord.IsEradicated || vassal.IsEradicated)
        {
            logger?.Warn(state.StrategicTick, LogSegment.Diplomacy, "UnifyFactions",
                $"Refused unification of {vassal.FactionId} into {overlord.FactionId} (protected or invalid)", "false");
            return false;
        }

        overlord.Cats += vassal.Cats;
        overlord.Supplies = Math.Min(5000.0, overlord.Supplies + vassal.Supplies);
        overlord.Manpower += vassal.Manpower;
        overlord.TechLevel = Math.Max(overlord.TechLevel, vassal.TechLevel);
        overlord.GovernanceCap += Math.Max(1, vassal.GovernanceCap / 2);

        bool overlordHasCapital = state.GetTownsOwnedBy(overlord.FactionId).Exists(t => t.IsCapital);
        foreach (var town in state.GetTownsOwnedBy(vassal.FactionId))
        {
            town.OwnerFactionId = overlord.FactionId;
            town.OriginalCultureFactionId = overlord.FactionId;
            town.Unrest = 0.0;
            if (overlordHasCapital)
            {
                town.IsCapital = false;
            }
            else if (town.IsCapital)
            {
                overlordHasCapital = true;
            }
        }

        // Transfer sub-vassals to overlord before cleanup (fixes A3)
        foreach (var subVassalId in vassal.VassalFactionIds.ToArray())
        {
            if (state.Factions.TryGetValue(subVassalId, out var sub) && !sub.IsEradicated && subVassalId != overlord.FactionId)
            {
                sub.OverlordFactionId = overlord.FactionId;
                FactionState.AddSortedUnique(overlord.VassalFactionIds, subVassalId);
            }
        }

        vassal.IsEradicated = true;
        vassal.Cats = 0;
        vassal.Manpower = 0;
        vassal.Supplies = 0;
        state.CleanupFactionReferences(vassal.FactionId);

        string msg = $"UNIFICATION! {vassal.Name} formally merged with {overlord.Name}, forming a unified political bloc!";
        state.EmitEvent(EcosystemEventKind.FactionsUnified, overlord.FactionId, vassal.FactionId, msg);
        logger?.Info(state.StrategicTick, LogSegment.Diplomacy, "UnifyFactions", msg, $"NewGovCap={overlord.GovernanceCap}");
        return true;
    }
}
