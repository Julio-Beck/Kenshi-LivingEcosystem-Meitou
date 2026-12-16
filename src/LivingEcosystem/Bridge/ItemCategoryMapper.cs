using LivingEcosystem.Core.Models;
using LivingEcosystem.Core.Systems;
using Meitou.Data.Fcs;
using Meitou.Simulation.Items;

namespace LivingEcosystem.Bridge;

/// <summary>
/// Maps MeitouClient FCS record types and live ItemInstance metadata to strategic CommodityCategory.
/// Fixes C2: Matches real PascalCase FcsRecordType enum values, inspects ItemInstance.IsFood/Type,
/// and prefers untranslated BaseName so non-English Kenshi installs classify items accurately.
/// </summary>
public static class ItemCategoryMapper
{
    public static bool IsIndexableRecordType(FcsRecordType type) => type is
        FcsRecordType.Item or
        FcsRecordType.Weapon or
        FcsRecordType.Armour or
        FcsRecordType.Crossbow or
        FcsRecordType.Container or
        FcsRecordType.LimbReplacement or
        FcsRecordType.MapItem;

    public static CommodityCategory MapFcsRecord(FcsRecordType type, string? baseName, string? displayName = null)
        => TradePricingHelper.MapFcsRecordName(type.ToString(), baseName, displayName);

    public static CommodityCategory? ClassifyLiveItem(ItemInstance? item)
    {
        if (item is null) return null;
        if (item.IsFood) return CommodityCategory.Food;
        if (item.Type is FcsRecordType.Weapon or FcsRecordType.Armour or FcsRecordType.Crossbow)
            return CommodityCategory.WeaponsArmour;
        if (item.Type == FcsRecordType.LimbReplacement)
            return CommodityCategory.Medical;
        if (item.Type == FcsRecordType.MapItem)
            return CommodityCategory.LuxuryContraband;

        if (!string.IsNullOrWhiteSpace(item.Name))
        {
            var fromName = TradePricingHelper.ClassifyItem(item.Name, item.Type.ToString());
            if (fromName != CommodityCategory.BuildingMaterials) return fromName;
        }

        return null;
    }

    public static string NormalizeTownKey(string? name) => TradePricingHelper.NormalizeTownKey(name);
}
