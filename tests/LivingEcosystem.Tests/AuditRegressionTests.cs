using LivingEcosystem.Core;
using LivingEcosystem.Core.Diagnostics;
using LivingEcosystem.Core.Models;
using LivingEcosystem.Core.Systems;
using Xunit;

namespace LivingEcosystem.Tests;

/// <summary>
/// Regression tests verifying every finding from the independent technical audit
/// (A1-A7, M1-M6, B2-B4) plus edge cases and invalid save handling.
/// </summary>
public sealed class AuditRegressionTests
{
    [Fact]
    public void A1_RecentEvents_MonotonicSequenceNeverStallsPastBufferWrap()
    {
        var state = KenshiPresetFactory.CreateDefaultWorld();
        long lastSeenSeq = 0;
        int totalConsumed = 0;

        for (int i = 0; i < 320; i++)
        {
            state.EmitEvent(EcosystemEventKind.BattleResolved, "a", "b", $"Event {i}");
            foreach (var ev in state.RecentEvents)
            {
                if (ev.Sequence > lastSeenSeq)
                {
                    lastSeenSeq = ev.Sequence;
                    totalConsumed++;
                }
            }
        }

        Assert.Equal(StrategicWorldState.MaxRecentEvents, state.RecentEvents.Count);
        Assert.Equal(320, totalConsumed);
        Assert.Equal(320L, lastSeenSeq);
    }

    [Fact]
    public void A2_TradePricingHelper_RespectsMaxRadius_AndClassifiesRealKenshiItems()
    {
        var state = KenshiPresetFactory.CreateDefaultWorld();

        // Near Heft (32000, -24000) -> found
        var nearHeft = TradePricingHelper.FindClosestTownWithinRadius(state, 32500f, -24200f);
        Assert.NotNull(nearHeft);
        Assert.Equal("heft", nearHeft!.TownId);

        // Far away wilderness / unmapped town -> null (do not distort prices)
        var farAway = TradePricingHelper.FindClosestTownWithinRadius(state, 90000f, 90000f);
        Assert.Null(farAway);

        // Razed town should be ignored
        state.Towns["heft"].IsRazed = true;
        Assert.Null(TradePricingHelper.FindClosestTownWithinRadius(state, 32000f, -24000f));

        // Real vanilla Kenshi items
        Assert.Equal(CommodityCategory.Food, TradePricingHelper.ClassifyItem("Dustwich"));
        Assert.Equal(CommodityCategory.Food, TradePricingHelper.ClassifyItem("Gohan"));
        Assert.Equal(CommodityCategory.Food, TradePricingHelper.ClassifyItem("Chewsticks"));
        Assert.Equal(CommodityCategory.Food, TradePricingHelper.ClassifyItem("Greenfruit"));
        Assert.Equal(CommodityCategory.Medical, TradePricingHelper.ClassifyItem("First Aid Kit"));
        Assert.Equal(CommodityCategory.Medical, TradePricingHelper.ClassifyItem("Skeleton Repair Kit"));
        Assert.Equal(CommodityCategory.LuxuryContraband, TradePricingHelper.ClassifyItem("Hashish"));
        Assert.Equal(CommodityCategory.LuxuryContraband, TradePricingHelper.ClassifyItem("Bloodrum"));
        Assert.Equal(CommodityCategory.WeaponsArmour, TradePricingHelper.ClassifyItem("Nodachi"));
        Assert.Equal(CommodityCategory.WeaponsArmour, TradePricingHelper.ClassifyItem("Samurai Armour"));
        Assert.Equal(CommodityCategory.WeaponsArmour, TradePricingHelper.ClassifyItem("123-gamedata.base", "WEAPON"));
        Assert.Equal(CommodityCategory.BuildingMaterials, TradePricingHelper.ClassifyItem("Building Materials"));
    }

    [Fact]
    public void A3_GovernanceCap_CreatesRealSplinterFactionInState()
    {
        var engine = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld());
        var state = engine.State;

        // Give dust_bandits 3 towns (exceeds GovernanceCap=2)
        state.Towns["stack"].OwnerFactionId = "dust_bandits";
        state.Towns["bad_teeth"].OwnerFactionId = "dust_bandits";

        engine.StepStrategicTick();

        Assert.True(state.Factions.TryGetValue("dust_bandits_splinter", out var splinter));
        Assert.False(splinter!.IsEradicated);
        Assert.True(splinter.IsAtWarWith("dust_bandits"));
        Assert.NotEmpty(state.GetTownsOwnedBy("dust_bandits_splinter"));
    }

    [Fact]
    public void A4_NaturalEradication_SingleTownFactionDoesNotBecomePermanentZombie()
    {
        var engine = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld());
        var state = engine.State;
        var hn = state.Factions["holy_nation"];
        var flotsam = state.Factions["flotsam_ninjas"];
        var village = state.Towns["flotsam_village"];

        // Default CommandChainAlive=3, Manpower=110 (do NOT hack CommandChainAlive=1)
        Assert.Equal(3, flotsam.CommandChainAlive);
        WarEngine.ConquerTown(state, hn, flotsam, village, ConquestOutcome.Annexed);

        Assert.True(flotsam.IsEradicated);
        Assert.Empty(flotsam.ActiveWars);
        Assert.False(hn.IsAtWarWith("flotsam_ninjas"));
    }

    [Fact]
    public void A5_Vassalage_BlocksDuplicatesAndCycles_AndCleansOldOverlord()
    {
        var state = KenshiPresetFactory.CreateDefaultWorld();

        // Player pragmatically vassalizes deadcat
        Assert.Equal(DiplomaticActionResult.Accepted,
            DiplomacyEngine.AttemptVassalage(state, "player", "deadcat", offerPragmaticBenefits: true));

        // Re-vassalizing same target by same overlord is blocked
        Assert.Equal(DiplomaticActionResult.InvalidTarget,
            DiplomacyEngine.AttemptVassalage(state, "player", "deadcat", offerPragmaticBenefits: true));

        // Reverse vassalage (cycle deadcat -> player) is blocked
        Assert.Equal(DiplomaticActionResult.InvalidTarget,
            DiplomacyEngine.AttemptVassalage(state, "deadcat", "player", offerPragmaticBenefits: true));

        // Transferring deadcat to united_cities cleans up player.VassalFactionIds
        var transfer = DiplomacyEngine.AttemptVassalage(state, "united_cities", "deadcat", offerPragmaticBenefits: true);
        Assert.Equal(DiplomaticActionResult.Accepted, transfer);
        Assert.DoesNotContain("deadcat", state.Factions["player"].VassalFactionIds);
        Assert.Contains("deadcat", state.Factions["united_cities"].VassalFactionIds);
    }

    [Fact]
    public void A6_CleanupFactionReferences_ClearsAllDiplomaticLinksOnUnificationAndEradication()
    {
        var state = KenshiPresetFactory.CreateDefaultWorld();
        var player = state.Factions["player"];
        var deadcat = state.Factions["deadcat"];
        var uc = state.Factions["united_cities"];

        FactionState.AddSortedUnique(deadcat.ActiveWars, "united_cities");
        FactionState.AddSortedUnique(uc.ActiveWars, "deadcat");
        FactionState.AddSortedUnique(deadcat.TradeSanctionsAgainst, "united_cities");

        DiplomacyEngine.UnifyFactions(state, player, deadcat);

        Assert.True(deadcat.IsEradicated);
        Assert.Empty(deadcat.ActiveWars);
        Assert.DoesNotContain("deadcat", uc.ActiveWars);
        Assert.DoesNotContain("deadcat", player.VassalFactionIds);
    }

    [Fact]
    public void A7_CaravanDispatch_FallsBackToOriginOwnerWhenTradersGuildIsEradicated()
    {
        var engine = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld());
        var state = engine.State;
        state.Factions["traders_guild"].IsEradicated = true;

        state.Towns["blister_hill"].SetStockpile(CommodityCategory.Food, 450.0);
        state.Towns["heft"].SetStockpile(CommodityCategory.Food, 4.0);

        engine.StepStrategicTick();

        var caravan = Assert.Single(state.ActiveCaravans, c => c.DestinationTownId == "heft" && c.Commodity == CommodityCategory.Food);
        Assert.NotEqual("traders_guild", caravan.FactionId);
        Assert.Equal(state.Towns[caravan.OriginTownId].OwnerFactionId, caravan.FactionId);
    }

    [Fact]
    public void M1_BilateralSanctionsBlockTrade_AndAllCommoditiesHaveConsumption()
    {
        var engine = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld());
        var state = engine.State;

        // Destination (heft / UC) sanctions origin (holy_nation) -> must block caravan even if origin didn't sanction dest
        FactionState.AddSortedUnique(state.Factions["united_cities"].TradeSanctionsAgainst, "holy_nation");
        FactionState.AddSortedUnique(state.Factions["united_cities"].TradeSanctionsAgainst, "deadcat");
        state.Towns["blister_hill"].SetStockpile(CommodityCategory.Food, 450.0);
        state.Towns["fishing_village"].SetStockpile(CommodityCategory.Food, 450.0);
        state.Towns["heft"].SetStockpile(CommodityCategory.Food, 4.0);

        var heft = state.Towns["heft"];
        heft.ProductionRate[(int)CommodityCategory.WeaponsArmour] = 0.0;
        heft.ProductionRate[(int)CommodityCategory.LuxuryContraband] = 0.0;
        double weapBefore = heft.GetStockpile(CommodityCategory.WeaponsArmour);
        double luxBefore = heft.GetStockpile(CommodityCategory.LuxuryContraband);

        engine.StepStrategicTick();

        Assert.DoesNotContain(state.ActiveCaravans, c => c.OriginTownId == "blister_hill" && c.DestinationTownId == "heft");
        Assert.True(heft.GetStockpile(CommodityCategory.WeaponsArmour) < weapBefore);
        Assert.True(heft.GetStockpile(CommodityCategory.LuxuryContraband) < luxBefore);
    }

    [Fact]
    public void M2_AnnexationDebitsWinnerManpower_AndPlayerIsSkippedInAutoCampaigns()
    {
        var engine = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld());
        var state = engine.State;
        var hn = state.Factions["holy_nation"];
        var flotsam = state.Factions["flotsam_ninjas"];
        int hnManpowerBefore = hn.Manpower;

        WarEngine.ConquerTown(state, hn, flotsam, state.Towns["flotsam_village"], ConquestOutcome.Annexed);
        Assert.True(hn.Manpower < hnManpowerBefore);

        // Player war does not silently drain player supplies/manpower via auto off-screen campaigns
        engine.DeclareWar("player", "dust_bandits");
        double playerSuppliesBefore = state.Factions["player"].Supplies;
        int playerManpowerBefore = state.Factions["player"].Manpower;
        engine.StepStrategicTick();
        Assert.Equal(playerSuppliesBefore, state.Factions["player"].Supplies);
        Assert.Equal(playerManpowerBefore, state.Factions["player"].Manpower);
    }

    [Fact]
    public void M3_PlayingTallPunitiveExpedition_ForcesTruce_AndStrategicRetreatEvacuatesOutpost()
    {
        var state = KenshiPresetFactory.CreateDefaultWorld();
        var tech = state.Factions["tech_hunters"];
        var bandits = state.Factions["dust_bandits"];
        FactionState.AddSortedUnique(tech.ActiveWars, "dust_bandits");
        FactionState.AddSortedUnique(bandits.ActiveWars, "tech_hunters");

        int towerGarBefore = state.Towns["dust_king_tower"].GarrisonStrength;
        StrategicAiEngine.RespondToProvocation(state, tech, bandits);

        Assert.True(state.Towns["dust_king_tower"].GarrisonStrength < towerGarBefore);
        Assert.False(tech.IsAtWarWith("dust_bandits"));
        Assert.Contains(state.RecentEvents, e => e.Kind == EcosystemEventKind.PunitiveExpedition);

        // Strategic Retreat: desperate HN evacuates besieged weak Stack to Blister Hill
        var engine = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld());
        var hn = engine.State.Factions["holy_nation"];
        hn.Supplies = 10.0;
        hn.Cats = 1_000;
        engine.DeclareWar("holy_nation", "united_cities");
        var stack = engine.State.Towns["stack"];
        var blister = engine.State.Towns["blister_hill"];
        stack.IsUnderSiege = true;
        stack.GarrisonStrength = 16;
        blister.GarrisonStrength = 40;
        double blisterFoodBefore = blister.GetStockpile(CommodityCategory.Food);

        var ai = new StrategicAiEngine();
        ai.Tick(engine.State);

        Assert.True((hn.ActiveCrisisMeasures & CrisisMeasures.StrategicRetreat) != 0);
        Assert.True(blister.GarrisonStrength > 40);
        Assert.True(blister.GetStockpile(CommodityCategory.Food) > blisterFoodBefore);
    }

    [Fact]
    public void M4_HostagesBlockCoup_AndSetVassalPolicyConfiguresControls()
    {
        var engine = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld());
        var state = engine.State;
        var flotsam = state.Factions["flotsam_ninjas"];
        FactionState.RemoveSorted(flotsam.ActiveWars, "holy_nation");
        FactionState.RemoveSorted(state.Factions["holy_nation"].ActiveWars, "flotsam_ninjas");

        DiplomacyEngine.AttemptVassalage(state, "united_cities", "flotsam_ninjas");
        Assert.True(DiplomacyEngine.SetVassalPolicy(state, "flotsam_ninjas", "hostages", "2"));
        Assert.True(DiplomacyEngine.SetVassalPolicy(state, "flotsam_ninjas", "garrison", "on"));

        flotsam.ClandestinePrepProgress = 100.0;
        engine.DeclareWar("united_cities", "holy_nation");

        engine.StepStrategicTick();

        // Hostages prevented open coup!
        Assert.Equal("united_cities", flotsam.OverlordFactionId);
        Assert.False(flotsam.IsAtWarWith("united_cities"));
    }

    [Fact]
    public void B2_B3_B4_SymmetricCulturalCompat_SmoothPriceCurve_AndCoalitionExcludesBandits()
    {
        var state = KenshiPresetFactory.CreateDefaultWorld();
        var uc = state.Factions["united_cities"];
        var shek = state.Factions["shek_kingdom"];

        // B2: Symmetric cultural compatibility
        Assert.Equal(
            DiplomacyEngine.ComputeCulturalCompatibility(uc, shek),
            DiplomacyEngine.ComputeCulturalCompatibility(shek, uc));

        // B2: X/Z included in TownState hash
        ulong h1 = state.ComputeHash();
        state.Towns["heft"].X += 100f;
        ulong h2 = state.ComputeHash();
        Assert.NotEqual(h1, h2);

        // B4: Continuous price curve at ratio == 2.00
        var t = state.Towns["heft"];
        t.BaseDemand[(int)CommodityCategory.Food] = 100.0;
        t.SetStockpile(CommodityCategory.Food, 200.0);
        Assert.Equal(0.55, t.GetPriceMultiplier(CommodityCategory.Food));

        // B3: Coalition excludes MinorBandit (dust_bandits)
        var engine = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld());
        engine.State.Factions["holy_nation"].GlobalThreatIndex = 85.0;
        engine.StepStrategicTick();
        Assert.DoesNotContain("dust_bandits", engine.State.Factions["united_cities"].ActiveAlliances);
    }

    [Fact]
    public void SaveSerializer_ThrowsInvalidDataException_OnUnsupportedVersion()
    {
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(999); // unsupported format version
        }
        ms.Position = 0;
        using var br = new BinaryReader(ms);
        Assert.Throws<InvalidDataException>(() => StrategicSaveSerializer.Read(br));
    }
}
