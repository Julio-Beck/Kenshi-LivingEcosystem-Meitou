using LivingEcosystem.Core;
using LivingEcosystem.Core.Models;
using LivingEcosystem.Core.Systems;
using Xunit;

namespace LivingEcosystem.Tests;

public sealed class WarAndConquestTests
{
    [Fact]
    public void OffScreenBattle_ConsumesRealWarPools_AndTransfersSovereigntyWhenGarrisonFalls()
    {
        var state = KenshiPresetFactory.CreateDefaultWorld();
        var attacker = state.Factions["holy_nation"];
        var defender = state.Factions["flotsam_ninjas"];
        var target = state.Towns["flotsam_village"];

        double suppliesBefore = attacker.Supplies;
        long catsBefore = attacker.Cats;
        target.GarrisonStrength = 5; // nearly defeated

        WarEngine.ResolveTownBattle(state, attacker, defender, target, supplyDistance: 500.0);

        Assert.True(attacker.Supplies < suppliesBefore);
        Assert.True(attacker.Cats < catsBefore);
        Assert.Equal("holy_nation", target.OwnerFactionId);
        Assert.True(target.Unrest >= 50.0); // foreign occupation unrest (6.2.2)
    }

    [Fact]
    public void CompleteFactionEradication_SpawnsDiasporaAndSendsRefugeesToPlayingTallTowns()
    {
        var state = KenshiPresetFactory.CreateDefaultWorld();
        var attacker = state.Factions["holy_nation"];
        var defender = state.Factions["flotsam_ninjas"];
        var target = state.Towns["flotsam_village"];
        var neutralTown = state.Towns["worlds_end"];

        int popBefore = neutralTown.Population;
        double banditryBefore = state.RegionalBanditryBonus;
        defender.CommandChainAlive = 1; // capital fall wipes command chain

        WarEngine.ConquerTown(state, attacker, defender, target, ConquestOutcome.Razed);

        Assert.True(target.IsRazed);
        Assert.True(defender.IsEradicated);
        Assert.True(state.RegionalBanditryBonus > banditryBefore);
        Assert.True(neutralTown.Population > popBefore);
    }

    [Fact]
    public void ContainmentCoalition_FormsWhenGlobalThreatIndexSpikes()
    {
        var engine = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld());
        var aggressor = engine.State.Factions["united_cities"];
        aggressor.GlobalThreatIndex = 85.0;

        engine.StepStrategicTick();

        Assert.Contains(engine.State.RecentEvents, e => e.Kind == EcosystemEventKind.ContainmentCoalition && e.PrimaryId == "united_cities");
        Assert.True(aggressor.ActiveWars.Count >= 2);
        Assert.DoesNotContain("traders_guild", aggressor.ActiveWars);
        Assert.DoesNotContain("dust_bandits", aggressor.ActiveWars);
    }
}
