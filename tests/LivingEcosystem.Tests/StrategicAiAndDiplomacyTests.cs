using LivingEcosystem.Core;
using LivingEcosystem.Core.Models;
using LivingEcosystem.Core.Systems;
using Xunit;

namespace LivingEcosystem.Tests;

public sealed class StrategicAiAndDiplomacyTests
{
    [Fact]
    public void DesperateFaction_ActivatesCrisisProtocolsAndWarEconomyRationing()
    {
        var engine = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld());
        var flotsam = engine.State.Factions["flotsam_ninjas"];
        flotsam.Supplies = 40.0;
        flotsam.Cats = 5_000;

        engine.StepStrategicTick();

        Assert.True(flotsam.DesperationIndex >= 40.0);
        Assert.True((flotsam.ActiveCrisisMeasures & CrisisMeasures.WarEconomyRationing) != 0);
        Assert.True((flotsam.ActiveCrisisMeasures & CrisisMeasures.AsymmetricSabotage) != 0);
    }

    [Fact]
    public void PlayingTallFaction_ImposesTradeSanctionsAgainstStrongerAggressor()
    {
        var engine = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld());
        var deadcat = engine.State.Factions["deadcat"];
        var uc = engine.State.Factions["united_cities"];

        engine.DeclareWar("united_cities", "deadcat");
        engine.StepStrategicTick();

        Assert.True(deadcat.HasSanctionAgainst("united_cities"));
        Assert.Contains(engine.State.RecentEvents, e => e.Kind == EcosystemEventKind.TradeSanctionImposed);
    }

    [Fact]
    public void Vassalage_EnforcesMajorEmpireLimit_AndCulturalTaboos()
    {
        var state = KenshiPresetFactory.CreateDefaultWorld();

        // Major empire with multiple towns refuses full submission (5.1.1)
        var majorRes = DiplomacyEngine.AttemptVassalage(state, "united_cities", "holy_nation");
        Assert.Equal(DiplomaticActionResult.RejectedTooLarge, majorRes);

        // Fanatic faction rejects Skeleton/Prosthetic overlord (5.1.3)
        state.Towns["stack"].OwnerFactionId = "united_cities";
        state.Towns["bad_teeth"].OwnerFactionId = "united_cities";
        var tabooRes = DiplomacyEngine.AttemptVassalage(state, "player", "holy_nation", overlordHasSkeletonOrProstheticLeader: true);
        Assert.Equal(DiplomaticActionResult.RejectedCulturalTaboo, tabooRes);

        // Pragmatic vassalage works for Scientific/PlayingTall factions (5.1.5)
        var pragmaticRes = DiplomacyEngine.AttemptVassalage(state, "player", "tech_hunters", offerPragmaticBenefits: true);
        Assert.Equal(DiplomaticActionResult.Accepted, pragmaticRes);
        Assert.Equal("player", state.Factions["tech_hunters"].OverlordFactionId);
    }

    [Fact]
    public void FalseSubmission_ProgressesToCoordinatedCoup_UnlessBlockedByHostagesOrUncovered()
    {
        var engine = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld());
        var state = engine.State;
        var uc = state.Factions["united_cities"];
        var flotsam = state.Factions["flotsam_ninjas"];
        // Isolate UC <-> Flotsam diplomacy from initial Holy Nation war
        FactionState.RemoveSorted(flotsam.ActiveWars, "holy_nation");
        FactionState.RemoveSorted(state.Factions["holy_nation"].ActiveWars, "flotsam_ninjas");

        // UC (Slaver) forces Flotsam (Honorable) into vassalage -> cultural hostility triggers False Submission
        var res = DiplomacyEngine.AttemptVassalage(state, "united_cities", "flotsam_ninjas");
        Assert.Equal(DiplomaticActionResult.AcceptedAsFalseSubmission, res);
        Assert.True(flotsam.IsFalseSubmission);

        // Advance a few ticks so clandestine prep crosses 20% -> counter-espionage detects plot
        for (int i = 0; i < 3; i++) engine.StepStrategicTick();
        Assert.True(DiplomacyEngine.InspectVassalForPlot(state, "united_cities", "flotsam_ninjas"));
        Assert.True(flotsam.PlotUncoveredByOverlord);

        // Put UC in a vulnerable state (war + stretched supplies) and let plot progress with no hostages:
        // Because the plot was uncovered (M4), 10 ticks is no longer enough to trigger the coup.
        engine.DeclareWar("united_cities", "holy_nation");
        flotsam.PoliticalHostagesHeldByOverlord = 0;
        for (int i = 0; i < 10; i++) engine.StepStrategicTick();
        Assert.DoesNotContain(state.RecentEvents, e => e.Kind == EcosystemEventKind.CoordinatedCoup && e.PrimaryId == "flotsam_ninjas");

        // Keep UC engaged in active war so the delayed coup triggers once prep reaches 100%
        engine.DeclareWar("united_cities", "shek_kingdom");
        for (int i = 0; i < 10; i++) engine.StepStrategicTick();
        Assert.Contains(state.RecentEvents, e => e.Kind == EcosystemEventKind.CoordinatedCoup && e.PrimaryId == "flotsam_ninjas");
        Assert.Null(flotsam.OverlordFactionId);
        Assert.True(flotsam.IsAtWarWith("united_cities"));
    }

    [Fact]
    public void DeepIntegration_UnifiesOverlordAndLoyalVassal_IntoSinglePoliticalBloc()
    {
        var engine = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld());
        var state = engine.State;
        var player = state.Factions["player"];
        var deadcat = state.Factions["deadcat"];

        var res = DiplomacyEngine.AttemptVassalage(state, "player", "deadcat", offerPragmaticBenefits: true);
        Assert.Equal(DiplomaticActionResult.Accepted, res);

        deadcat.TaxReliefActive = true;
        deadcat.TrustWithOverlord = 98.0;

        for (int i = 0; i < DiplomacyEngine.TicksRequiredForUnification + 1; i++)
        {
            engine.StepStrategicTick();
        }

        Assert.Contains(state.RecentEvents, e => e.Kind == EcosystemEventKind.FactionsUnified && e.PrimaryId == "player");
        Assert.Equal("player", state.Towns["fishing_village"].OwnerFactionId);
        Assert.True(deadcat.IsEradicated);
        Assert.True(player.GovernanceCap > 6);
    }
}
