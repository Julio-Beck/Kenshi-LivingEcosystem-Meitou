namespace LivingEcosystem.Core.Models;

public enum CommodityCategory : byte
{
    Food = 0,
    Medical = 1,
    BuildingMaterials = 2,
    WeaponsArmour = 3,
    LuxuryContraband = 4
}

[Flags]
public enum FactionTraits : uint
{
    None = 0,
    Slaver = 1 << 0,
    Fanatic = 1 << 1,
    Mercantile = 1 << 2,
    Criminal = 1 << 3,
    Honorable = 1 << 4,
    Scientific = 1 << 5,
    PlayingTall = 1 << 6,
    DictatorialSuperpower = 1 << 7,
    MinorBandit = 1 << 8,
    MajorEmpire = 1 << 9,
    PlayerFaction = 1 << 10
}

[Flags]
public enum CrisisMeasures : uint
{
    None = 0,
    StrategicRetreat = 1 << 0,
    AsymmetricSabotage = 1 << 1,
    OpportunisticExpansion = 1 << 2,
    WarEconomyRationing = 1 << 3,
    ForcedMobilization = 1 << 4,
    DesperateMercantilism = 1 << 5,
    MercenariesAndRebels = 1 << 6
}

public enum ConquestOutcome : byte
{
    Annexed = 0,
    Razed = 1
}

public enum DiplomaticActionResult : byte
{
    Accepted = 0,
    AcceptedAsFalseSubmission = 1,
    RejectedTooLarge = 2,
    RejectedCulturalTaboo = 3,
    RejectedInsufficientPower = 4,
    InvalidTarget = 5
}

public enum EcosystemEventKind : byte
{
    CaravanDispatched = 0,
    CaravanArrived = 1,
    CaravanIntercepted = 2,
    BattleResolved = 3,
    TownConquered = 4,
    TownRazed = 5,
    FactionEradicated = 6,
    DiasporaSpawned = 7,
    CrisisActivated = 8,
    SabotageLaunched = 9,
    PunitiveExpedition = 10,
    TradeSanctionImposed = 11,
    VassalageEstablished = 12,
    FalseSubmissionStarted = 13,
    PlotDiscovered = 14,
    CoordinatedCoup = 15,
    FactionsUnified = 16,
    GovernanceFragmentation = 17,
    ContainmentCoalition = 18,
    CampaignDispatched = 19
}
