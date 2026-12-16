namespace LivingEcosystem.Core.Models;

/// <summary>
/// Persistent strategic state for a town or outpost (Section 2.1, 3.2, 4.2, 6.2).
/// </summary>
public sealed class TownState
{
    public const int CommodityCount = 5;

    public string TownId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string OwnerFactionId { get; set; } = string.Empty;
    public string OriginalCultureFactionId { get; set; } = string.Empty;

    public float X { get; set; }
    public float Z { get; set; }
    public bool IsCapital { get; set; }
    public bool IsRazed { get; set; }
    public bool IsUnderSiege { get; set; }
    public bool IsHarshEnvironment { get; set; }

    public int Population { get; set; } = 100;
    public int GarrisonStrength { get; set; } = 50;
    public int GarrisonMax { get; set; } = 60;
    /// <summary>0..100: &lt;30 = Rusted/Shoddy, 30..70 = Standard, &gt;70 = Specialist/Masterwork.</summary>
    public double GarrisonQuality { get; set; } = 50.0;
    /// <summary>0..100: hostile occupation unrest.</summary>
    public double Unrest { get; set; }
    /// <summary>1..5: Playing Tall infrastructure tier.</summary>
    public int InfrastructureLevel { get; set; } = 1;

    public double[] Stockpiles { get; } = new double[CommodityCount];
    public double[] BaseDemand { get; } = new double[CommodityCount];
    public double[] ProductionRate { get; } = new double[CommodityCount];

    public double GetStockpile(CommodityCategory cat) => Stockpiles[(int)cat];
    public void SetStockpile(CommodityCategory cat, double val) => Stockpiles[(int)cat] = Math.Max(0.0, val);
    public void AddStockpile(CommodityCategory cat, double delta) => Stockpiles[(int)cat] = Math.Max(0.0, Stockpiles[(int)cat] + delta);

    public double GetDemand(CommodityCategory cat) => Math.Max(1.0, BaseDemand[(int)cat]);
    public double GetProduction(CommodityCategory cat) => ProductionRate[(int)cat];

    public bool HasShortage(CommodityCategory cat) => GetStockpile(cat) < GetDemand(cat) * 0.45;
    public bool HasSurplus(CommodityCategory cat) => GetStockpile(cat) > GetDemand(cat) * 1.45;

    /// <summary>
    /// Section 2.1.3: Dynamic price multiplier driven by supply/demand ratio and siege scarcity.
    /// Clamped to [0.55, 3.0].
    /// </summary>
    public double GetPriceMultiplier(CommodityCategory cat)
    {
        if (IsRazed) return 2.5;
        double demand = GetDemand(cat);
        double ratio = GetStockpile(cat) / demand;
        double baseMult = ratio switch
        {
            <= 0.10 => 2.6,
            <= 0.35 => 1.8 + (0.35 - ratio) * 3.2,
            <= 1.00 => 1.0 + (1.0 - ratio) * 1.23,
            <= 2.00 => 1.0 - (ratio - 1.0) * 0.45,
            _ => 0.55
        };

        if (IsUnderSiege && (cat == CommodityCategory.Food || cat == CommodityCategory.Medical))
        {
            baseMult *= 1.35;
        }

        return Math.Clamp(Math.Round(baseMult, 3), 0.55, 3.0);
    }

    public string GetEquipmentTierLabel() => GarrisonQuality switch
    {
        < 30.0 => "Rusted / Shoddy",
        < 65.0 => "Standard",
        < 85.0 => "Specialist",
        _ => "Masterwork / Edgewalkers"
    };

    public void Hash<THasher>(ref THasher h) where THasher : IEcosystemHasher
    {
        h.Add(TownId);
        h.Add(OwnerFactionId);
        h.Add(OriginalCultureFactionId);
        h.Add((double)X);
        h.Add((double)Z);
        h.Add(IsCapital);
        h.Add(IsRazed);
        h.Add(IsUnderSiege);
        h.Add(IsHarshEnvironment);
        h.Add(Population);
        h.Add(GarrisonStrength);
        h.Add(GarrisonMax);
        h.Add(GarrisonQuality);
        h.Add(Unrest);
        h.Add(InfrastructureLevel);
        for (int i = 0; i < CommodityCount; i++)
        {
            h.Add(Stockpiles[i]);
            h.Add(BaseDemand[i]);
            h.Add(ProductionRate[i]);
        }
    }
}
