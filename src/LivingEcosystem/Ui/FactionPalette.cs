using System.Numerics;

namespace LivingEcosystem.Ui;

/// <summary>
/// Distinct geopolitical color palette for faction territory overlays and UI badges.
/// Holy Nation = Orange, Shek Kingdom = Blue, United Cities = Gold, Tech Hunters = Teal,
/// Flotsam Ninjas = Purple, Deadcat = Green, Dust Bandits = Red, Player = Bright Emerald.
/// </summary>
public static class FactionPalette
{
    public static Vector4 GetTerritoryColour(string factionId, float alpha = 0.50f)
    {
        var rgb = GetBaseRgb(factionId);
        return new Vector4(rgb.X, rgb.Y, rgb.Z, alpha);
    }

    public static Vector4 GetSolidColour(string factionId)
    {
        var rgb = GetBaseRgb(factionId);
        return new Vector4(rgb.X, rgb.Y, rgb.Z, 1.0f);
    }

    private static Vector3 GetBaseRgb(string factionId)
    {
        if (string.IsNullOrEmpty(factionId)) return new Vector3(0.65f, 0.65f, 0.65f);

        return factionId switch
        {
            "holy_nation" => new Vector3(1.00f, 0.52f, 0.10f),       // Orange
            "shek_kingdom" => new Vector3(0.20f, 0.52f, 0.98f),      // Blue
            "united_cities" => new Vector3(0.95f, 0.80f, 0.18f),     // Gold
            "tech_hunters" => new Vector3(0.15f, 0.82f, 0.78f),      // Teal
            "flotsam_ninjas" => new Vector3(0.72f, 0.34f, 0.95f),    // Purple
            "deadcat" => new Vector3(0.22f, 0.80f, 0.36f),           // Green
            "traders_guild" => new Vector3(0.88f, 0.65f, 0.28f),     // Amber
            "dust_bandits" => new Vector3(0.92f, 0.22f, 0.22f),      // Red
            "player" => new Vector3(0.18f, 0.95f, 0.55f),            // Bright Emerald
            _ when factionId.StartsWith("dust_bandits", StringComparison.Ordinal) => new Vector3(0.85f, 0.28f, 0.38f),
            _ => DeterministicRgb(factionId)
        };
    }

    private static Vector3 DeterministicRgb(string id)
    {
        uint hash = 2166136261u;
        for (int i = 0; i < id.Length; i++)
        {
            hash ^= id[i];
            hash *= 16777619u;
        }

        float r = 0.35f + ((hash & 0xFF) / 255f) * 0.55f;
        float g = 0.35f + (((hash >> 8) & 0xFF) / 255f) * 0.55f;
        float b = 0.35f + (((hash >> 16) & 0xFF) / 255f) * 0.55f;
        return new Vector3(r, g, b);
    }
}
