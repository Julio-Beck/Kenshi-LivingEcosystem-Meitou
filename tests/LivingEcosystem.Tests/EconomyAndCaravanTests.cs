using LivingEcosystem.Core;
using LivingEcosystem.Core.Models;
using LivingEcosystem.Core.Systems;
using Xunit;

namespace LivingEcosystem.Tests;

public sealed class EconomyAndCaravanTests
{
    [Fact]
    public void ShortageAndSiege_SignificantlyIncreaseDynamicPriceMultiplier()
    {
        var state = KenshiPresetFactory.CreateDefaultWorld();
        var town = state.Towns["heft"];

        double normalPrice = town.GetPriceMultiplier(CommodityCategory.Food);
        town.SetStockpile(CommodityCategory.Food, 5.0);
        double shortagePrice = town.GetPriceMultiplier(CommodityCategory.Food);
        town.IsUnderSiege = true;
        double siegePrice = town.GetPriceMultiplier(CommodityCategory.Food);

        Assert.True(shortagePrice > normalPrice * 1.8, $"Expected shortagePrice ({shortagePrice}) > normalPrice*1.8 ({normalPrice * 1.8})");
        Assert.True(siegePrice > shortagePrice, $"Expected siegePrice ({siegePrice}) > shortagePrice ({shortagePrice})");
    }

    [Fact]
    public void ProfitDrivenCaravan_DispatchesFromSurplusToShortageTown()
    {
        var engine = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld());
        var producer = engine.State.Towns["blister_hill"];
        var consumer = engine.State.Towns["heft"];

        producer.SetStockpile(CommodityCategory.Food, 400.0); // strong surplus
        consumer.SetStockpile(CommodityCategory.Food, 5.0);   // severe shortage

        engine.StepStrategicTick();

        Assert.Contains(engine.State.ActiveCaravans, c =>
            c.DestinationTownId == "heft" &&
            c.Commodity == CommodityCategory.Food &&
            !c.IsIntercepted);
    }

    [Fact]
    public void CaravanInterception_DropsGarrisonQualityAndRaisesUnrest()
    {
        var engine = new StrategicSimulationEngine(KenshiPresetFactory.CreateDefaultWorld());
        var producer = engine.State.Towns["blister_hill"];
        var consumer = engine.State.Towns["heft"];

        producer.SetStockpile(CommodityCategory.Food, 400.0);
        consumer.SetStockpile(CommodityCategory.Food, 5.0);

        engine.StepStrategicTick();

        var caravan = Assert.Single(engine.State.ActiveCaravans, c => c.DestinationTownId == "heft" && c.Commodity == CommodityCategory.Food);
        double qualityBefore = consumer.GarrisonQuality;
        double unrestBefore = consumer.Unrest;

        bool intercepted = EconomyEngine.InterceptCaravan(engine.State, caravan.OrderId, "Player Ambush");

        Assert.True(intercepted);
        Assert.True(caravan.IsIntercepted);
        Assert.True(consumer.GarrisonQuality < qualityBefore);
        Assert.True(consumer.Unrest > unrestBefore);
    }
}
