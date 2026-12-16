namespace LivingEcosystem.Core.Models;

/// <summary>
/// Persistent strategic state for a faction (Sections 3, 4, 5, 6).
/// </summary>
public sealed class FactionState
{
    public string FactionId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public FactionTraits Traits { get; set; }

    // Global War & Economic Pools (Section 1.1.1 & 3.1.2)
    public long Cats { get; set; } = 50_000;
    public double Supplies { get; set; } = 500.0;
    public int Manpower { get; set; } = 200;
    public int TechLevel { get; set; } = 1;

    // Governance & Balance of Power (Section 5.1.2, 6.2.3, 6.2.4)
    public int GovernanceCap { get; set; } = 5;
    public double Overextension { get; set; }
    public double DesperationIndex { get; set; }
    public double GlobalThreatIndex { get; set; }
    public CrisisMeasures ActiveCrisisMeasures { get; set; }

    // Lifecycle (Section 3.2.3)
    public bool IsEradicated { get; set; }
    public int CommandChainAlive { get; set; } = 3;

    // Diplomacy & Vassalage (Section 5.1, 5.2, 5.3)
    public string? OverlordFactionId { get; set; }
    public bool IsFalseSubmission { get; set; }
    public double ClandestineWeaponStock { get; set; }
    public double ClandestinePrepProgress { get; set; }
    public bool PlotUncoveredByOverlord { get; set; }
    public int PoliticalHostagesHeldByOverlord { get; set; }
    public bool OverlordGarrisonPresent { get; set; }
    public bool TaxReliefActive { get; set; }
    public double TrustWithOverlord { get; set; } = 50.0;
    public int TicksAtMaxTrust { get; set; }

    // Sorted lists for 100% deterministic iteration and hashing
    public List<string> ActiveWars { get; } = new();
    public List<string> ActiveAlliances { get; } = new();
    public List<string> TradeSanctionsAgainst { get; } = new();
    public List<string> VassalFactionIds { get; } = new();

    public bool HasTrait(FactionTraits trait) => (Traits & trait) != 0;

    /// <summary>
    /// Resets all vassal-specific state when vassalage ends or transfers (fixes A1).
    /// </summary>
    public void ClearVassalageState()
    {
        OverlordFactionId = null;
        IsFalseSubmission = false;
        ClandestineWeaponStock = 0.0;
        ClandestinePrepProgress = 0.0;
        PlotUncoveredByOverlord = false;
        PoliticalHostagesHeldByOverlord = 0;
        OverlordGarrisonPresent = false;
        TaxReliefActive = false;
        TrustWithOverlord = 50.0;
        TicksAtMaxTrust = 0;
    }

    public bool IsAtWarWith(string otherFactionId) => ActiveWars.BinarySearch(otherFactionId, StringComparer.Ordinal) >= 0;
    public bool IsAlliedWith(string otherFactionId) => ActiveAlliances.BinarySearch(otherFactionId, StringComparer.Ordinal) >= 0;
    public bool HasSanctionAgainst(string otherFactionId) => TradeSanctionsAgainst.BinarySearch(otherFactionId, StringComparer.Ordinal) >= 0;

    public static void AddSortedUnique(List<string> list, string id)
    {
        int idx = list.BinarySearch(id, StringComparer.Ordinal);
        if (idx < 0) list.Insert(~idx, id);
    }

    public static void RemoveSorted(List<string> list, string id)
    {
        int idx = list.BinarySearch(id, StringComparer.Ordinal);
        if (idx >= 0) list.RemoveAt(idx);
    }

    public void Hash<THasher>(ref THasher h) where THasher : IEcosystemHasher
    {
        h.Add(FactionId);
        h.Add((int)Traits);
        h.Add(Cats);
        h.Add(Supplies);
        h.Add(Manpower);
        h.Add(TechLevel);
        h.Add(GovernanceCap);
        h.Add(Overextension);
        h.Add(DesperationIndex);
        h.Add(GlobalThreatIndex);
        h.Add((int)ActiveCrisisMeasures);
        h.Add(IsEradicated);
        h.Add(CommandChainAlive);
        h.Add(OverlordFactionId ?? string.Empty);
        h.Add(IsFalseSubmission);
        h.Add(ClandestineWeaponStock);
        h.Add(ClandestinePrepProgress);
        h.Add(PlotUncoveredByOverlord);
        h.Add(PoliticalHostagesHeldByOverlord);
        h.Add(OverlordGarrisonPresent);
        h.Add(TaxReliefActive);
        h.Add(TrustWithOverlord);
        h.Add(TicksAtMaxTrust);

        h.Add(ActiveWars.Count);
        for (int i = 0; i < ActiveWars.Count; i++) h.Add(ActiveWars[i]);
        h.Add(ActiveAlliances.Count);
        for (int i = 0; i < ActiveAlliances.Count; i++) h.Add(ActiveAlliances[i]);
        h.Add(TradeSanctionsAgainst.Count);
        for (int i = 0; i < TradeSanctionsAgainst.Count; i++) h.Add(TradeSanctionsAgainst[i]);
        h.Add(VassalFactionIds.Count);
        for (int i = 0; i < VassalFactionIds.Count; i++) h.Add(VassalFactionIds[i]);
    }
}
