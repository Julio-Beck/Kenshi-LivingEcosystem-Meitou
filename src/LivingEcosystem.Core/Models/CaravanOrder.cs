namespace LivingEcosystem.Core.Models;

/// <summary>
/// Profit-driven physical/off-screen caravan transport order (Section 2.2).
/// </summary>
public sealed class CaravanOrder
{
    public long OrderId { get; set; }
    public string FactionId { get; set; } = string.Empty;
    public string OriginTownId { get; set; } = string.Empty;
    public string DestinationTownId { get; set; } = string.Empty;
    public CommodityCategory Commodity { get; set; }
    public double Quantity { get; set; }
    public double ExpectedProfit { get; set; }
    public double Distance { get; set; }
    public double Progress { get; set; }
    public bool IsIntercepted { get; set; }
    public bool IsCompleted { get; set; }
    public string LinkedPlatoonTag { get; set; } = string.Empty;

    public void Hash<THasher>(ref THasher h) where THasher : IEcosystemHasher
    {
        h.Add(OrderId);
        h.Add(FactionId);
        h.Add(OriginTownId);
        h.Add(DestinationTownId);
        h.Add((int)Commodity);
        h.Add(Quantity);
        h.Add(ExpectedProfit);
        h.Add(Distance);
        h.Add(Progress);
        h.Add(IsIntercepted);
        h.Add(IsCompleted);
        h.Add(LinkedPlatoonTag);
    }
}

public sealed record EcosystemEvent(
    long Sequence,
    ulong Tick,
    EcosystemEventKind Kind,
    string PrimaryId,
    string SecondaryId,
    string Summary);
