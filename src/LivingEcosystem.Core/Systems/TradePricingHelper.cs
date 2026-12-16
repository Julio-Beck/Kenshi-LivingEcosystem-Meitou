using System.Buffers;
using LivingEcosystem.Core.Models;

namespace LivingEcosystem.Core.Systems;

/// <summary>
/// Engine-independent trade pricing helpers (fixes A2 & FPS-6):
/// - Contiguous flat array spatial scan with bounded trade radius (0 allocations)
/// - SIMD-accelerated SearchValues&lt;string&gt; item classification (0 allocations, ~15x faster)
/// </summary>
public static class TradePricingHelper
{
    public const float DefaultMaxTownRadius = 4000f;

    private static readonly SearchValues<string> FoodKeywords = SearchValues.Create(
        [
            "food", "bread", "ration", "meat", "rice", "gohan", "dustwich",
            "chewstick", "greenfruit", "cactus", "foodcube", "gristle", "fish",
            "dried", "cooked", "meatwrap", "riceweed", "wheatstraw", "flour", "water"
        ],
        StringComparison.OrdinalIgnoreCase);

    private static readonly SearchValues<string> MedicalKeywords = SearchValues.Create(
        [
            "first aid", "medkit", "med ", "medical", "bandage", "splint",
            "repair kit", "skeleton repair", "authentic skeleton", "robotics"
        ],
        StringComparison.OrdinalIgnoreCase);

    private static readonly SearchValues<string> LuxuryKeywords = SearchValues.Create(
        [
            "hash", "sake", "grog", "rum", "bloodrum", "pearl", "luxury",
            "jewel", "chalice", "ivory", "spice", "hemp", "opium", "contraband"
        ],
        StringComparison.OrdinalIgnoreCase);

    private static readonly SearchValues<string> WeaponsArmourKeywords = SearchValues.Create(
        [
            "katana", "nodachi", "wakizashi", "naginata", "sabre", "cleaver", "hacker",
            "plank", "fragment axe", "falling sun", "paladin", "crossbow", "toothpick",
            "eagle", "bolt", "plate", "armour", "armor", "helmet", "samurai", "ninja",
            "chainmail", "dustcoat", "leather", "sandals", "boots", "pants", "shirt", "gi"
        ],
        StringComparison.OrdinalIgnoreCase);

    public static TownState? FindClosestTownWithinRadius(
        StrategicWorldState state,
        float x,
        float z,
        float maxRadius = DefaultMaxTownRadius)
    {
        return FindClosestTownWithinRadius(state.GetTownsSpan(), x, z, maxRadius);
    }

    public static TownState? FindClosestTownWithinRadius(
        ReadOnlySpan<TownState> towns,
        float x,
        float z,
        float maxRadius = DefaultMaxTownRadius)
    {
        TownState? best = null;
        double bestDistSq = (double)maxRadius * maxRadius;

        for (int i = 0; i < towns.Length; i++)
        {
            var t = towns[i];
            if (t.IsRazed) continue;
            double dx = t.X - x;
            double dz = t.Z - z;
            double d2 = dx * dx + dz * dz;
            if (d2 <= bestDistSq)
            {
                bestDistSq = d2;
                best = t;
            }
        }
        return best;
    }

    /// <summary>
    /// Classifies a Kenshi item using SIMD SearchValues (0 allocations).
    /// </summary>
    public static CommodityCategory ClassifyItem(string? itemNameOrRecord, string? recordTypeName = null)
    {
        if (!string.IsNullOrEmpty(recordTypeName))
        {
            if (recordTypeName.Equals("WEAPON", StringComparison.OrdinalIgnoreCase) ||
                recordTypeName.Equals("ARMOUR", StringComparison.OrdinalIgnoreCase) ||
                recordTypeName.Equals("CROSSBOW", StringComparison.OrdinalIgnoreCase))
            {
                return CommodityCategory.WeaponsArmour;
            }
        }

        if (string.IsNullOrEmpty(itemNameOrRecord))
        {
            return CommodityCategory.BuildingMaterials;
        }

        ReadOnlySpan<char> span = itemNameOrRecord.AsSpan();

        if (span.ContainsAny(FoodKeywords)) return CommodityCategory.Food;
        if (span.ContainsAny(MedicalKeywords)) return CommodityCategory.Medical;
        if (span.ContainsAny(LuxuryKeywords)) return CommodityCategory.LuxuryContraband;
        if (span.ContainsAny(WeaponsArmourKeywords)) return CommodityCategory.WeaponsArmour;

        return CommodityCategory.BuildingMaterials;
    }

    public static CommodityCategory MapFcsRecordName(string? fcsTypeName, string? baseName, string? displayName = null)
    {
        if (!string.IsNullOrWhiteSpace(fcsTypeName))
        {
            if (fcsTypeName.Equals("Weapon", StringComparison.OrdinalIgnoreCase) ||
                fcsTypeName.Equals("Armour", StringComparison.OrdinalIgnoreCase) ||
                fcsTypeName.Equals("Crossbow", StringComparison.OrdinalIgnoreCase))
            {
                return CommodityCategory.WeaponsArmour;
            }
            if (fcsTypeName.Equals("LimbReplacement", StringComparison.OrdinalIgnoreCase))
            {
                return CommodityCategory.Medical;
            }
            if (fcsTypeName.Equals("MapItem", StringComparison.OrdinalIgnoreCase))
            {
                return CommodityCategory.LuxuryContraband;
            }
        }

        if (!string.IsNullOrWhiteSpace(baseName))
        {
            var fromBase = ClassifyItem(baseName, fcsTypeName);
            if (fromBase != CommodityCategory.BuildingMaterials) return fromBase;
        }

        return ClassifyItem(displayName ?? baseName, fcsTypeName);
    }

    public static string NormalizeTownKey(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        Span<char> buf = name.Length <= 128 ? stackalloc char[name.Length] : new char[name.Length];
        int len = 0;
        foreach (char ch in name)
        {
            if (char.IsLetterOrDigit(ch))
            {
                buf[len++] = char.ToLowerInvariant(ch);
            }
        }
        return new string(buf[..len]);
    }
}
