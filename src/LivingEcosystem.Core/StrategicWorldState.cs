using LivingEcosystem.Core.Models;

namespace LivingEcosystem.Core;

/// <summary>
/// Complete deterministic state container for Layer 1 (Off-Screen Strategic Simulation).
/// Uses SortedDictionary for deterministic order plus flat contiguous caches (FPS-6/FPS-7)
/// for zero-allocation spatial scans, ownership counts, military power, and hashing.
/// </summary>
public sealed class StrategicWorldState
{
    public const int MaxRecentEvents = 256;

    public ulong WorldSeed { get; set; } = 0x4B454E534849UL;
    public ulong StrategicTick { get; set; }
    public long NextCaravanOrderId { get; set; } = 1;
    public long NextEventSequence { get; set; } = 1;
    public double RegionalBanditryBonus { get; set; }

    public SortedDictionary<string, FactionState> Factions { get; } = new(StringComparer.Ordinal);
    public SortedDictionary<string, TownState> Towns { get; } = new(StringComparer.Ordinal);
    public List<CaravanOrder> ActiveCaravans { get; } = new();
    public List<EcosystemEvent> RecentEvents { get; } = new();

    // Flat contiguous caches for cache-friendly O(N) scans with 0 enumerator allocations (never hashed)
    private TownState[] _townsFlatCache = Array.Empty<TownState>();
    private int _townsFlatCachedCount = -1;
    private FactionState[] _factionsFlatCache = Array.Empty<FactionState>();
    private int _factionsFlatCachedCount = -1;

    public ReadOnlySpan<TownState> GetTownsSpan()
    {
        int count = Towns.Count;
        if (_townsFlatCachedCount != count)
        {
            var arr = count == 0 ? Array.Empty<TownState>() : new TownState[count];
            int idx = 0;
            foreach (var t in Towns.Values)
            {
                arr[idx++] = t;
            }
            _townsFlatCache = arr;
            _townsFlatCachedCount = count;
        }
        return _townsFlatCache;
    }

    public ReadOnlySpan<FactionState> GetFactionsSpan()
    {
        int count = Factions.Count;
        if (_factionsFlatCachedCount != count)
        {
            var arr = count == 0 ? Array.Empty<FactionState>() : new FactionState[count];
            int idx = 0;
            foreach (var f in Factions.Values)
            {
                arr[idx++] = f;
            }
            _factionsFlatCache = arr;
            _factionsFlatCachedCount = count;
        }
        return _factionsFlatCache;
    }

    public void InvalidateTownsCache() => _townsFlatCachedCount = -1;
    public void InvalidateFactionsCache() => _factionsFlatCachedCount = -1;

    public void EmitEvent(EcosystemEventKind kind, string primaryId, string secondaryId, string summary)
    {
        long seq = NextEventSequence++;
        RecentEvents.Add(new EcosystemEvent(seq, StrategicTick, kind, primaryId, secondaryId, summary));
        if (RecentEvents.Count > MaxRecentEvents)
        {
            RecentEvents.RemoveAt(0);
        }
    }

    public void CleanupFactionReferences(string factionId)
    {
        if (Factions.TryGetValue(factionId, out var removed))
        {
            removed.ActiveWars.Clear();
            removed.ActiveAlliances.Clear();
            removed.TradeSanctionsAgainst.Clear();
            removed.VassalFactionIds.Clear();
            removed.ClearVassalageState();
        }

        var factions = GetFactionsSpan();
        for (int i = 0; i < factions.Length; i++)
        {
            var other = factions[i];
            if (string.Equals(other.FactionId, factionId, StringComparison.Ordinal)) continue;

            FactionState.RemoveSorted(other.ActiveWars, factionId);
            FactionState.RemoveSorted(other.ActiveAlliances, factionId);
            FactionState.RemoveSorted(other.TradeSanctionsAgainst, factionId);
            FactionState.RemoveSorted(other.VassalFactionIds, factionId);

            if (string.Equals(other.OverlordFactionId, factionId, StringComparison.Ordinal))
            {
                other.ClearVassalageState();
            }
        }
    }

    /// <summary>Zero-allocation count of intact towns owned by factionId (fixes FPS-7).</summary>
    public int CountTownsOwnedBy(string factionId)
    {
        var towns = GetTownsSpan();
        int count = 0;
        for (int i = 0; i < towns.Length; i++)
        {
            var t = towns[i];
            if (!t.IsRazed && string.Equals(t.OwnerFactionId, factionId, StringComparison.Ordinal))
                count++;
        }
        return count;
    }

    /// <summary>Zero-allocation check for whether factionId owns at least one intact town (fixes FPS-7).</summary>
    public bool HasAnyTownOwnedBy(string factionId)
    {
        var towns = GetTownsSpan();
        for (int i = 0; i < towns.Length; i++)
        {
            var t = towns[i];
            if (!t.IsRazed && string.Equals(t.OwnerFactionId, factionId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>Zero-allocation check for whether factionId owns an intact capital town (fixes FPS-7).</summary>
    public bool HasCapitalOwnedBy(string factionId) => FindCapitalOwnedBy(factionId) is not null;

    /// <summary>Zero-allocation lookup of the intact capital owned by factionId (fixes FPS-7).</summary>
    public TownState? FindCapitalOwnedBy(string factionId)
    {
        var towns = GetTownsSpan();
        for (int i = 0; i < towns.Length; i++)
        {
            var t = towns[i];
            if (!t.IsRazed && t.IsCapital && string.Equals(t.OwnerFactionId, factionId, StringComparison.Ordinal))
                return t;
        }
        return null;
    }

    /// <summary>Zero-allocation lookup of the first intact town owned by factionId (fixes FPS-7).</summary>
    public TownState? FindFirstTownOwnedBy(string factionId)
    {
        var towns = GetTownsSpan();
        for (int i = 0; i < towns.Length; i++)
        {
            var t = towns[i];
            if (!t.IsRazed && string.Equals(t.OwnerFactionId, factionId, StringComparison.Ordinal))
                return t;
        }
        return null;
    }

    /// <summary>Zero-allocation lookup of the last intact town owned by factionId (fixes FPS-7).</summary>
    public TownState? FindLastTownOwnedBy(string factionId, bool preferNonCapital = false)
    {
        var towns = GetTownsSpan();
        TownState? fallback = null;
        for (int i = towns.Length - 1; i >= 0; i--)
        {
            var t = towns[i];
            if (!t.IsRazed && string.Equals(t.OwnerFactionId, factionId, StringComparison.Ordinal))
            {
                if (!preferNonCapital || !t.IsCapital) return t;
                fallback ??= t;
            }
        }
        return fallback;
    }

    /// <summary>Convenience list helper (kept for public callers/tests); internal hot loops use GetTownsSpan().</summary>
    public List<TownState> GetTownsOwnedBy(string factionId)
    {
        var towns = GetTownsSpan();
        var result = new List<TownState>();
        for (int i = 0; i < towns.Length; i++)
        {
            var t = towns[i];
            if (!t.IsRazed && string.Equals(t.OwnerFactionId, factionId, StringComparison.Ordinal))
            {
                result.Add(t);
            }
        }
        return result;
    }

    /// <summary>Zero-allocation military power computation over flat Towns span (fixes FPS-7).</summary>
    public double ComputeMilitaryPower(FactionState faction)
    {
        if (faction.IsEradicated) return 0.0;
        var towns = GetTownsSpan();
        double garrisonPower = 0.0;
        for (int i = 0; i < towns.Length; i++)
        {
            var t = towns[i];
            if (!t.IsRazed && string.Equals(t.OwnerFactionId, faction.FactionId, StringComparison.Ordinal))
            {
                garrisonPower += t.GarrisonStrength * (0.5 + t.GarrisonQuality / 100.0);
            }
        }
        double supplyFactor = Math.Clamp(faction.Supplies / 200.0, 0.25, 1.5);
        double techFactor = 1.0 + (faction.TechLevel - 1) * 0.2;
        return (garrisonPower + faction.Manpower * 0.5) * supplyFactor * techFactor;
    }

    public static double DistanceBetween(TownState a, TownState b)
    {
        double dx = a.X - b.X;
        double dz = a.Z - b.Z;
        return Math.Sqrt(dx * dx + dz * dz);
    }

    /// <summary>Zero-allocation deterministic state hash (fixes FPS-6).</summary>
    public void Hash<THasher>(ref THasher h) where THasher : IEcosystemHasher
    {
        h.Add(WorldSeed);
        h.Add(StrategicTick);
        h.Add(NextCaravanOrderId);
        h.Add(RegionalBanditryBonus);

        var factions = GetFactionsSpan();
        h.Add(factions.Length);
        for (int i = 0; i < factions.Length; i++)
        {
            factions[i].Hash(ref h);
        }

        var towns = GetTownsSpan();
        h.Add(towns.Length);
        for (int i = 0; i < towns.Length; i++)
        {
            towns[i].Hash(ref h);
        }

        h.Add(ActiveCaravans.Count);
        for (int i = 0; i < ActiveCaravans.Count; i++)
        {
            ActiveCaravans[i].Hash(ref h);
        }
    }

    public ulong ComputeHash()
    {
        var hasher = new FnvStateHasher();
        Hash(ref hasher);
        return hasher.Value;
    }
}
