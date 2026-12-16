using LivingEcosystem.Core.Diagnostics;
using LivingEcosystem.Core.Models;
using LivingEcosystem.Core.Systems;

namespace LivingEcosystem.Core;

/// <summary>
/// Orchestrator for Layer 1 (Off-Screen Strategic Simulation).
/// Runs cleanly inside MeitouClient's SlowWorld tick and in standalone xUnit tests.
/// </summary>
public sealed class StrategicSimulationEngine
{
    public StrategicWorldState State { get; private set; }
    public EcosystemLogger Logger { get; }
    public EconomyEngine Economy { get; } = new();
    public WarEngine War { get; } = new();
    public StrategicAiEngine StrategicAi { get; } = new();
    public DiplomacyEngine Diplomacy { get; } = new();

    public StrategicSimulationEngine(StrategicWorldState? initialState = null, EcosystemLogger? logger = null)
    {
        State = initialState ?? KenshiPresetFactory.CreateDefaultWorld();
        Logger = logger ?? new EcosystemLogger();
    }

    public void ReplaceState(StrategicWorldState loadedState)
    {
        State = loadedState;
        Logger.Info(State.StrategicTick, LogSegment.SaveLoad, "ReplaceState",
            $"Loaded state replaced (Factions={State.Factions.Count}, Towns={State.Towns.Count}, Caravans={State.ActiveCaravans.Count})",
            $"Hash=0x{State.ComputeHash():X16}");
    }

    public void StepStrategicTick()
    {
        State.StrategicTick++;
        ulong t = State.StrategicTick;
        bool debugCore = Logger.IsEnabled(LogSegment.Core, LogLevel.Debug);
        if (debugCore)
        {
            Logger.Debug(t, LogSegment.Core, "StepStrategicTick.Begin", $"Advancing strategic tick to {t}");
        }

        try
        {
            Economy.Tick(State, Logger);
            War.Tick(State, Logger);
            StrategicAi.Tick(State, Logger);
            Diplomacy.Tick(State, Logger);

            if (debugCore)
            {
                Logger.Debug(t, LogSegment.Core, "StepStrategicTick.End",
                    BuildStatusSummary(),
                    $"Caravans={State.ActiveCaravans.Count}");
            }
        }
        catch (Exception ex)
        {
            Logger.Error(t, LogSegment.Core, "StepStrategicTick", $"Unhandled exception on strategic tick {t}", ex);
            throw;
        }
    }

    public void DeclareWar(string factionA, string factionB)
    {
        if (!State.Factions.TryGetValue(factionA, out var a) || !State.Factions.TryGetValue(factionB, out var b))
        {
            Logger.Warn(State.StrategicTick, LogSegment.Diplomacy, "DeclareWar",
                $"Failed: unknown faction(s) '{factionA}' / '{factionB}'", "false");
            return;
        }
        if (a.IsEradicated || b.IsEradicated || factionA == factionB)
        {
            Logger.Warn(State.StrategicTick, LogSegment.Diplomacy, "DeclareWar",
                $"Skipped invalid war declaration between '{factionA}' and '{factionB}'", "false");
            return;
        }
        FactionState.AddSortedUnique(a.ActiveWars, factionB);
        FactionState.AddSortedUnique(b.ActiveWars, factionA);
        FactionState.RemoveSorted(a.ActiveAlliances, factionB);
        FactionState.RemoveSorted(b.ActiveAlliances, factionA);

        // Fixes A3: Declaring war between overlord and vassal immediately breaks vassalage
        if (string.Equals(a.OverlordFactionId, factionB, StringComparison.Ordinal))
        {
            FactionState.RemoveSorted(b.VassalFactionIds, factionA);
            a.ClearVassalageState();
        }
        else if (string.Equals(b.OverlordFactionId, factionA, StringComparison.Ordinal))
        {
            FactionState.RemoveSorted(a.VassalFactionIds, factionB);
            b.ClearVassalageState();
        }

        Logger.Info(State.StrategicTick, LogSegment.War, "DeclareWar",
            $"War declared between {a.Name} ({factionA}) and {b.Name} ({factionB})", "AtWar=true");
    }

    public string BuildStatusSummary()
    {
        int aliveFactions = 0;
        int activeWars = 0;
        var factions = State.GetFactionsSpan();
        for (int i = 0; i < factions.Length; i++)
        {
            var f = factions[i];
            if (!f.IsEradicated)
            {
                aliveFactions++;
                activeWars += f.ActiveWars.Count;
            }
        }
        int intactTowns = 0;
        int shortageTowns = 0;
        var towns = State.GetTownsSpan();
        for (int i = 0; i < towns.Length; i++)
        {
            var t = towns[i];
            if (!t.IsRazed) intactTowns++;
            if (t.HasShortage(CommodityCategory.Food) || t.HasShortage(CommodityCategory.Medical)) shortageTowns++;
        }

        return $"[LivingEcosystem] Tick={State.StrategicTick} | Factions={aliveFactions}/{State.Factions.Count} | Towns={intactTowns}/{State.Towns.Count} (Shortages={shortageTowns}) | Caravans={State.ActiveCaravans.Count} | Wars={activeWars / 2} | Banditry=+{State.RegionalBanditryBonus:F1}";
    }
}

/// <summary>
/// Seeds a canonical Kenshi geopolitical baseline for headless tests and startup fallback.
/// Fixes C3: Coordinates use Kenshi/Ogre3D orientation (North = -Z, South = +Z) and are
/// hydrated with exact live TownSite coordinates at runtime from MeitouClient's PopulationData.Sites.
/// Fixes A2: Balanced food/medical production prevents irreversible 100-tick global famine death spiral.
/// </summary>
public static class KenshiPresetFactory
{
    public static StrategicWorldState CreateDefaultWorld(ulong seed = 0x4B454E534849UL)
    {
        var state = new StrategicWorldState { WorldSeed = seed };

        AddFaction(state, "holy_nation", "The Holy Nation",
            FactionTraits.Fanatic | FactionTraits.DictatorialSuperpower | FactionTraits.MajorEmpire,
            cats: 120_000, supplies: 800, manpower: 420, tech: 2, govCap: 8);

        AddFaction(state, "united_cities", "United Cities",
            FactionTraits.Slaver | FactionTraits.Mercantile | FactionTraits.DictatorialSuperpower | FactionTraits.MajorEmpire,
            cats: 180_000, supplies: 750, manpower: 450, tech: 2, govCap: 9);

        AddFaction(state, "shek_kingdom", "Shek Kingdom",
            FactionTraits.Honorable | FactionTraits.MajorEmpire,
            cats: 70_000, supplies: 520, manpower: 320, tech: 2, govCap: 6);

        AddFaction(state, "tech_hunters", "Tech Hunters",
            FactionTraits.Scientific | FactionTraits.PlayingTall,
            cats: 110_000, supplies: 600, manpower: 160, tech: 4, govCap: 4);

        AddFaction(state, "traders_guild", "Traders Guild",
            FactionTraits.Mercantile | FactionTraits.Slaver,
            cats: 220_000, supplies: 650, manpower: 180, tech: 2, govCap: 5);

        AddFaction(state, "flotsam_ninjas", "Flotsam Ninjas",
            FactionTraits.Honorable,
            cats: 25_000, supplies: 240, manpower: 110, tech: 2, govCap: 3);

        AddFaction(state, "dust_bandits", "Dust Bandits",
            FactionTraits.Criminal | FactionTraits.MinorBandit,
            cats: 18_000, supplies: 180, manpower: 140, tech: 1, govCap: 2);

        AddFaction(state, "deadcat", "Deadcat",
            FactionTraits.PlayingTall | FactionTraits.Mercantile,
            cats: 30_000, supplies: 260, manpower: 90, tech: 2, govCap: 2);

        AddFaction(state, "player", "Player Faction",
            FactionTraits.PlayerFaction,
            cats: 25_000, supplies: 250, manpower: 60, tech: 2, govCap: 6);

        // Initial canonical rivalries
        FactionState.AddSortedUnique(state.Factions["holy_nation"].ActiveWars, "shek_kingdom");
        FactionState.AddSortedUnique(state.Factions["shek_kingdom"].ActiveWars, "holy_nation");
        FactionState.AddSortedUnique(state.Factions["holy_nation"].ActiveWars, "flotsam_ninjas");
        FactionState.AddSortedUnique(state.Factions["flotsam_ninjas"].ActiveWars, "holy_nation");

        // Iconic Kenshi towns (North = -Z, South = +Z; exact coordinates hydrated from PopulationData.Sites in-game)
        AddTown(state, "blister_hill", "Blister Hill", "holy_nation", -12000f, -18000f, isCapital: true, pop: 220, garrison: 95, foodProd: 65, medProd: 22);
        AddTown(state, "stack", "Stack", "holy_nation", -19000f, -4000f, isCapital: false, pop: 150, garrison: 65, foodProd: 44, medProd: 16);
        AddTown(state, "bad_teeth", "Bad Teeth", "holy_nation", -6000f, -5000f, isCapital: false, pop: 130, garrison: 60, foodProd: 42, medProd: 14);

        AddTown(state, "heft", "Heft", "united_cities", 32000f, -24000f, isCapital: true, pop: 240, garrison: 100, foodProd: 46, medProd: 24, harsh: true);
        AddTown(state, "sho_battai", "Sho-Battai", "united_cities", 24000f, -34000f, isCapital: false, pop: 180, garrison: 75, foodProd: 38, medProd: 20, harsh: true);

        AddTown(state, "admag", "Admag", "shek_kingdom", -34000f, 12000f, isCapital: true, pop: 170, garrison: 85, foodProd: 36, medProd: 18);
        AddTown(state, "squin", "Squin", "shek_kingdom", -24000f, 10000f, isCapital: false, pop: 140, garrison: 70, foodProd: 32, medProd: 16);

        AddTown(state, "worlds_end", "World's End", "tech_hunters", -4000f, -34000f, isCapital: true, pop: 120, garrison: 65, foodProd: 32, medProd: 35, quality: 80, infra: 3);
        AddTown(state, "flotsam_village", "Flotsam Village", "flotsam_ninjas", -16000f, -32000f, isCapital: true, pop: 80, garrison: 45, foodProd: 26, medProd: 14);
        AddTown(state, "dust_king_tower", "Dust King's Tower", "dust_bandits", -12000f, 6000f, isCapital: true, pop: 60, garrison: 40, foodProd: 20, medProd: 10);
        AddTown(state, "fishing_village", "Deadcat Fishing Village", "deadcat", -14000f, -44000f, isCapital: true, pop: 90, garrison: 45, foodProd: 48, medProd: 16);

        return state;
    }

    private static void AddFaction(
        StrategicWorldState state, string id, string name, FactionTraits traits,
        long cats, double supplies, int manpower, int tech, int govCap)
    {
        state.Factions[id] = new FactionState
        {
            FactionId = id,
            Name = name,
            Traits = traits,
            Cats = cats,
            Supplies = supplies,
            Manpower = manpower,
            TechLevel = tech,
            GovernanceCap = govCap
        };
    }

    private static void AddTown(
        StrategicWorldState state, string id, string name, string owner,
        float x, float z, bool isCapital, int pop, int garrison,
        double foodProd, double medProd, double quality = 55.0, int infra = 1, bool harsh = false)
    {
        var t = new TownState
        {
            TownId = id,
            Name = name,
            OwnerFactionId = owner,
            OriginalCultureFactionId = owner,
            X = x,
            Z = z,
            IsCapital = isCapital,
            IsHarshEnvironment = harsh,
            Population = pop,
            GarrisonStrength = garrison,
            GarrisonMax = garrison + 20,
            GarrisonQuality = quality,
            InfrastructureLevel = infra
        };

        t.Stockpiles[(int)CommodityCategory.Food] = pop * 0.9;
        t.Stockpiles[(int)CommodityCategory.Medical] = pop * 0.5;
        t.Stockpiles[(int)CommodityCategory.BuildingMaterials] = 80;
        t.Stockpiles[(int)CommodityCategory.WeaponsArmour] = 60;
        t.Stockpiles[(int)CommodityCategory.LuxuryContraband] = 40;

        t.BaseDemand[(int)CommodityCategory.Food] = pop * 0.7;
        t.BaseDemand[(int)CommodityCategory.Medical] = pop * 0.35;
        t.BaseDemand[(int)CommodityCategory.BuildingMaterials] = 50;
        t.BaseDemand[(int)CommodityCategory.WeaponsArmour] = 45;
        t.BaseDemand[(int)CommodityCategory.LuxuryContraband] = 35;

        t.ProductionRate[(int)CommodityCategory.Food] = foodProd;
        t.ProductionRate[(int)CommodityCategory.Medical] = medProd;
        t.ProductionRate[(int)CommodityCategory.BuildingMaterials] = 10;
        t.ProductionRate[(int)CommodityCategory.WeaponsArmour] = 8;
        t.ProductionRate[(int)CommodityCategory.LuxuryContraband] = 5;

        state.Towns[id] = t;
    }
}
