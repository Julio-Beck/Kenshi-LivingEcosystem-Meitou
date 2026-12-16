using LivingEcosystem.Core.Diagnostics;
using LivingEcosystem.Core.Models;

namespace LivingEcosystem.Core.Systems;

/// <summary>
/// Section 5: Two-Way Vassalage, Overextension, Cultural Compatibility,
/// False Submission (3-Phase Coup), Counter-Espionage, and Deep Unification.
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
        foreach (var faction in state.Factions.Values)
        {
            if (faction.IsEradicated) continue;
            int ownedTowns = state.GetTownsOwnedBy(faction.FactionId).Count;
            int totalManaged = ownedTowns + faction.VassalFactionIds.Count * 2;
            int excess = Math.Max(0, totalManaged - faction.GovernanceCap);
            faction.Overextension = Math.Clamp(excess * 15.0, 0.0, 100.0);
        }
    }

    /// <summary>
    /// Section 5.1.3: Cultural Compatibility score [-100..+100].
    /// </summary>
    public static int ComputeCulturalCompatibility(FactionState overlord, FactionState target, bool overlordHasSkeletonOrProstheticLeader = false)
    {
        // Absolute taboo: Holy Nation / Fanatic rejects Skeleton/Prosthetic leaders
        if (target.HasTrait(FactionTraits.Fanatic) && overlordHasSkeletonOrProstheticLeader)
        {
            return -100;
        }

        int score = 20;
        if ((overlord.Traits & target.Traits & (FactionTraits.Mercantile | FactionTraits.Scientific | FactionTraits.Honorable | FactionTraits.Fanatic)) != 0)
        {
            score += 35;
        }
        if (overlord.HasTrait(FactionTraits.Slaver) && target.HasTrait(FactionTraits.Honorable)) score -= 35;
        if (overlord.HasTrait(FactionTraits.Fanatic) && target.HasTrait(FactionTraits.Scientific)) score -= 45;
        if (overlord.HasTrait(FactionTraits.Criminal) && target.HasTrait(FactionTraits.Honorable)) score -= 40;
        return Math.Clamp(score, -100, 100);
    }

    /// <summary>
    /// Section 5.1 & 5.2: Request or enforce vassalage (works for both Player and AI overlords).
    /// </summary>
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

        // Section 5.1.1: Major empires refuse full submission while intact (> 1 town)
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

        // Section 5.1.5: Pragmatic Vassalage for utilitarian/scientific/mercantile factions
        bool pragmaticAccept = offerPragmaticBenefits &&
            (target.HasTrait(FactionTraits.Scientific) || target.HasTrait(FactionTraits.Mercantile) || target.HasTrait(FactionTraits.PlayingTall));

        if (!pragmaticAccept && overlordPower < targetPower * 1.35)
        {
            logger?.Info(state.StrategicTick, LogSegment.Diplomacy, "AttemptVassalage",
                $"{overlord.Name} ({overlordPower:F0}) lacked leverage over {target.Name} ({targetPower:F0})", nameof(DiplomaticActionResult.RejectedInsufficientPower));
            return DiplomaticActionResult.RejectedInsufficientPower;
        }

        // End any active war between them (Phase 1 Public Facade or genuine submission)
        FactionState.RemoveSorted(overlord.ActiveWars, targetId);
        FactionState.RemoveSorted(target.ActiveWars, overlordId);

        target.OverlordFactionId = overlordId;
        FactionState.AddSortedUnique(overlord.VassalFactionIds, targetId);
        target.TrustWithOverlord = pragmaticAccept ? 70.0 : Math.Clamp(50.0 + compat * 0.4, 15.0, 85.0);
        target.TicksAtMaxTrust = 0;

        // Section 5.2.1: If forced to submit despite cultural hostility, enter False Submission!
        bool falseSubmission = !pragmaticAccept && compat < 10 && overlordPower >= targetPower * 1.35;
        target.IsFalseSubmission = falseSubmission;
        target.ClandestineWeaponStock = 0.0;
        target.ClandestinePrepProgress = 0.0;
        target.PlotUncoveredByOverlord = false;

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

    /// <summary>
    /// Section 5.1.6: Counter-espionage inspection of a vassal's warehouses and caravans.
    /// </summary>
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
            string msg = $"Counter-espionage uncovered clandestine Masterwork weapon caches in {vassal.Name}! Coup disrupted.";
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
        foreach (var vassal in state.Factions.Values)
        {
            if (vassal.IsEradicated || string.IsNullOrEmpty(vassal.OverlordFactionId)) continue;
            if (!state.Factions.TryGetValue(vassal.OverlordFactionId, out var overlord) || overlord.IsEradicated)
            {
                vassal.OverlordFactionId = null;
                vassal.IsFalseSubmission = false;
                continue;
            }

            // Tribute payment (suspended if Tax Relief is active -> loyalty bonus, Section 5.1.6)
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

            // Section 5.2.2 & 5.2.3: False Submission Clandestine Prep & Coordinated Coup
            if (vassal.IsFalseSubmission)
            {
                double prepGain = vassal.OverlordGarrisonPresent ? 4.0 : 14.0;
                vassal.ClandestineWeaponStock = Math.Min(100.0, vassal.ClandestineWeaponStock + prepGain * 0.8);
                vassal.ClandestinePrepProgress = Math.Min(100.0, vassal.ClandestinePrepProgress + prepGain);

                // Political hostages block open rebellion while alive (Section 5.1.6)
                bool hostagesBlockCoup = vassal.PoliticalHostagesHeldByOverlord > 0;
                bool overlordVulnerable = overlord.ActiveWars.Count > 0 || overlord.Supplies < 100.0 || overlord.Overextension >= 45.0;

                if (!hostagesBlockCoup && vassal.ClandestinePrepProgress >= 100.0 && overlordVulnerable)
                {
                    ExecuteCoordinatedCoup(state, vassal, overlord, logger);
                    continue;
                }
            }

            // Section 5.3: Deep Integration & Faction Unification
            if (!vassal.IsFalseSubmission && vassal.TrustWithOverlord >= 95.0)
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

    /// <summary>
    /// Section 5.2.3: Phase 3 — Secret Assassins + Trojan Horse + Blitz!
    /// </summary>
    public static void ExecuteCoordinatedCoup(StrategicWorldState state, FactionState rebelVassal, FactionState overlord, EcosystemLogger? logger = null)
    {
        rebelVassal.OverlordFactionId = null;
        rebelVassal.IsFalseSubmission = false;
        FactionState.RemoveSorted(overlord.VassalFactionIds, rebelVassal.FactionId);

        FactionState.AddSortedUnique(rebelVassal.ActiveWars, overlord.FactionId);
        FactionState.AddSortedUnique(overlord.ActiveWars, rebelVassal.FactionId);

        // Convert stockpiled Masterwork weapons into sudden elite surge
        foreach (var town in state.GetTownsOwnedBy(rebelVassal.FactionId))
        {
            town.GarrisonQuality = Math.Min(95.0, town.GarrisonQuality + rebelVassal.ClandestineWeaponStock * 0.35);
            town.GarrisonStrength = Math.Min(town.GarrisonMax, town.GarrisonStrength + 15);
        }

        // Secret assassins strike overlord command chain & capital garrison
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

        rebelVassal.ClandestineWeaponStock = 0.0;
        rebelVassal.ClandestinePrepProgress = 0.0;

        string msg = $"TREASON! {rebelVassal.Name} triggered a Coordinated Coup (Assassins + Trojan Horse + Blitz) against {overlord.Name}!";
        state.EmitEvent(EcosystemEventKind.CoordinatedCoup, rebelVassal.FactionId, overlord.FactionId, msg);
        logger?.Warn(state.StrategicTick, LogSegment.Diplomacy, "ExecuteCoordinatedCoup", msg, $"OverlordCmdChain={overlord.CommandChainAlive}");
    }

    /// <summary>
    /// Section 5.3.2: Merges two aligned factions into a single unified political bloc.
    /// </summary>
    public static void UnifyFactions(StrategicWorldState state, FactionState overlord, FactionState vassal, EcosystemLogger? logger = null)
    {
        overlord.Cats += vassal.Cats;
        overlord.Supplies += vassal.Supplies;
        overlord.Manpower += vassal.Manpower;
        overlord.TechLevel = Math.Max(overlord.TechLevel, vassal.TechLevel);
        overlord.GovernanceCap += Math.Max(1, vassal.GovernanceCap / 2);

        // Transfer all towns & align original culture (hybrid bloc)
        foreach (var town in state.GetTownsOwnedBy(vassal.FactionId))
        {
            town.OwnerFactionId = overlord.FactionId;
            town.OriginalCultureFactionId = overlord.FactionId;
            town.Unrest = 0.0;
        }

        vassal.OverlordFactionId = null;
        vassal.IsEradicated = true;
        vassal.Cats = 0;
        vassal.Manpower = 0;
        vassal.Supplies = 0;
        FactionState.RemoveSorted(overlord.VassalFactionIds, vassal.FactionId);

        string msg = $"UNIFICATION! {vassal.Name} formally merged with {overlord.Name}, forming a unified political bloc!";
        state.EmitEvent(EcosystemEventKind.FactionsUnified, overlord.FactionId, vassal.FactionId, msg);
        logger?.Info(state.StrategicTick, LogSegment.Diplomacy, "UnifyFactions", msg, $"NewGovCap={overlord.GovernanceCap}");
    }
}
