using LivingEcosystem.Core.Models;

namespace LivingEcosystem.Core.Systems;

/// <summary>
/// Engine-independent trade pricing helpers (fixes A2):
/// - Maximum trade radius so unmapped towns/wilderness traders are not warped by distant cities
/// - Rich Kenshi item classification covering real vanilla item names and record types
/// </summary>
public static class TradePricingHelper
{
    public const float DefaultMaxTownRadius = 4000f;

    public static TownState? FindClosestTownWithinRadius(
        StrategicWorldState state,
        float x,
        float z,
        float maxRadius = DefaultMaxTownRadius)
    {
        TownState? best = null;
        double maxDistSq = (double)maxRadius * maxRadius;
        double bestDistSq = maxDistSq;

        foreach (var t in state.Towns.Values)
        {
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
    /// Classifies a Kenshi item using its optional FCS record type (e.g. WEAPON, ARMOUR, CROSSBOW)
    /// and display name / record ID.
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

        string s = itemNameOrRecord;

        // Food (Kenshi vanilla & modded food items)
        if (ContainsAny(s,
            "food", "bread", "ration", "meat", "rice", "gohan", "dustwich",
            "chewstick", "greenfruit", "cactus", "foodcube", "gristle", "fish",
            "dried", "cooked", "meatwrap", "riceweed", "wheatstraw", "flour", "water"))
        {
            return CommodityCategory.Food;
        }

        // Medical & Repair
        if (ContainsAny(s,
            "first aid", "medkit", "med ", "medical", "bandage", "splint",
            "repair kit", "skeleton repair", "authentic skeleton", "robotics"))
        {
            return CommodityCategory.Medical;
        }

        // Luxury & Contraband
        if (ContainsAny(s,
            "hash", "sake", "grog", "rum", "bloodrum", "pearl", "luxury",
            "jewel", "chalice", "ivory", "spice", "hemp", "opium", "contraband"))
        {
            return CommodityCategory.LuxuryContraband;
        }

        // Weapons & Armour
        if (ContainsAny(s,
            "katana", "nodachi", "wakizashi", "naginata", "sabre", "cleaver", "hacker",
            "plank", "fragment axe", "falling sun", "paladin", "crossbow", "toothpick",
            "eagle", "bolt", "plate", "armour", "armor", "helmet", "samurai", "ninja",
            "chainmail", "dustcoat", "leather", "sandals", "boots", "pants", "shirt", "gi"))
        {
            return CommodityCategory.WeaponsArmour;
        }

        return CommodityCategory.BuildingMaterials;
    }

    private static bool ContainsAny(string text, params string[] needles)
    {
        foreach (var n in needles)
        {
            if (text.Contains(n, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
