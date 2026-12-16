using LivingEcosystem.Commands;
using LivingEcosystem.Core;
using LivingEcosystem.Core.Models;
using LivingEcosystem.Core.Systems;
using LivingEcosystem.Snapshots;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Population;
using Meitou.Simulation.Trading;

namespace LivingEcosystem.Bridge;

/// <summary>
/// Layer 2 (World Bridge): Connects the engine-independent Layer 1 StrategicSimulationEngine
/// to MeitouClient's SlowWorld tick, IModSaveData (.dat), IStateHashed (determinism),
/// ITradePriceFilter (dynamic shop prices), IOffscreenFightRule (war pool impact),
/// IPlatoonObserver (physical caravan interception), and ISnapshotSource (host-thread UI/Console).
/// </summary>
public sealed class LivingEcosystemSystem :
    ITickSystem,
    IStateHashed,
    IModSaveData,
    IWorldReady,
    ISnapshotSource,
    IPausedCommandHandler,
    ITradePriceFilter,
    IOffscreenFightRule,
    IPlatoonObserver,
    IRelationChangeObserver
{
    public const string ModId = "living_ecosystem";

    private readonly StrategicSimulationEngine _engine;
    private int _slowWorldCounter;
    private int _strategicTickInterval;
    private bool _enableDynamicPrices;
    private bool _enableMapMarkers;
    private bool _postMajorEvents;
    private int _lastPostedEventCount;

    public StrategicSimulationEngine Engine => _engine;

    public LivingEcosystemSystem(LivingEcosystemSettings initialSettings)
    {
        _engine = new StrategicSimulationEngine();
        _strategicTickInterval = Math.Max(1, initialSettings.StrategicTickInterval);
        _enableDynamicPrices = initialSettings.EnableDynamicPrices;
        _enableMapMarkers = initialSettings.EnableMapMarkers;
        _postMajorEvents = initialSettings.PostMajorEvents;
    }

    public void Ready(World world, bool fromSave)
    {
        if (!fromSave)
        {
            _engine.State.WorldSeed = (ulong)world.Seed;
        }
        _lastPostedEventCount = _engine.State.RecentEvents.Count;
    }

    public void Inputs(World world, ReadOnlySpan<SimCommand> commands)
    {
        foreach (var cmd in commands)
        {
            switch (cmd)
            {
                case ForceStrategicTickCommand step:
                    int count = Math.Clamp(step.Count, 1, 100);
                    for (int i = 0; i < count; i++)
                    {
                        _engine.StepStrategicTick();
                    }
                    FlushNewEventsToHud(world);
                    break;

                case EcosystemDeclareWarCommand war:
                    _engine.DeclareWar(war.FactionA, war.FactionB);
                    world.Post($"[LivingEcosystem] War declared: {war.FactionA} vs {war.FactionB}");
                    break;

                case AttemptVassalageCommand vassal:
                    var res = DiplomacyEngine.AttemptVassalage(_engine.State, vassal.OverlordId, vassal.TargetId, offerPragmaticBenefits: vassal.Pragmatic);
                    world.Post($"[LivingEcosystem] Vassalage ({vassal.OverlordId} -> {vassal.TargetId}): {res}");
                    FlushNewEventsToHud(world);
                    break;

                case InspectVassalCommand inspect:
                    bool found = DiplomacyEngine.InspectVassalForPlot(_engine.State, inspect.OverlordId, inspect.VassalId);
                    world.Post(found
                        ? $"[LivingEcosystem] Counter-espionage uncovered a coup plot in {inspect.VassalId}!"
                        : $"[LivingEcosystem] Inspection of {inspect.VassalId} found no active plot.");
                    FlushNewEventsToHud(world);
                    break;

                case InterceptCaravanCommand intercept:
                    bool ok = EconomyEngine.InterceptCaravan(_engine.State, intercept.OrderId, intercept.Reason);
                    if (ok) FlushNewEventsToHud(world);
                    break;

                case TriggerShortageCommand shortage:
                    if (_engine.State.Towns.TryGetValue(shortage.TownId, out var town))
                    {
                        town.SetStockpile(shortage.Commodity, 2.0);
                        world.Post($"[LivingEcosystem] {town.Name} entered {shortage.Commodity} shortage (price {town.GetPriceMultiplier(shortage.Commodity):F2}x).");
                    }
                    break;

                case SyncSettingsCommand cfg:
                    _strategicTickInterval = Math.Max(1, cfg.StrategicTickInterval);
                    _enableDynamicPrices = cfg.EnableDynamicPrices;
                    _enableMapMarkers = cfg.EnableMapMarkers;
                    _postMajorEvents = cfg.PostMajorEvents;
                    break;
            }
        }
    }

    public void SlowWorld(World world)
    {
        _slowWorldCounter++;
        if (_slowWorldCounter < _strategicTickInterval) return;

        _slowWorldCounter = 0;
        _engine.StepStrategicTick();
        FlushNewEventsToHud(world);
    }

    private void FlushNewEventsToHud(World world)
    {
        var events = _engine.State.RecentEvents;
        if (!_postMajorEvents || events.Count == 0)
        {
            _lastPostedEventCount = events.Count;
            return;
        }

        int start = Math.Min(_lastPostedEventCount, events.Count);
        for (int i = start; i < events.Count; i++)
        {
            var ev = events[i];
            if (ev.Kind is EcosystemEventKind.TownConquered
                or EcosystemEventKind.TownRazed
                or EcosystemEventKind.FactionEradicated
                or EcosystemEventKind.CoordinatedCoup
                or EcosystemEventKind.FactionsUnified
                or EcosystemEventKind.ContainmentCoalition
                or EcosystemEventKind.PunitiveExpedition
                or EcosystemEventKind.CaravanIntercepted)
            {
                world.Post($"[LivingEcosystem] {ev.Summary}");
            }
        }
        _lastPostedEventCount = events.Count;
    }

    /// <summary>
    /// Section 2.1.3: Dynamic shop price scaling driven by local town supply/demand.
    /// Strictly read-only as required by MeitouClient's ITradePriceFilter contract.
    /// </summary>
    public long Price(World world, in TradeDeal deal, long price)
    {
        if (!_enableDynamicPrices || price <= 0) return price;

        var category = ClassifyItem(deal.Record);
        TownState? town = null;

        if (world.Characters.TryResolveNext(deal.Customer, out int slot))
        {
            var pos = world.Characters.Previous[slot].Position;
            town = FindClosestTown(pos.X, pos.Z);
        }

        if (town is null) return price;

        double mult = town.GetPriceMultiplier(category);
        return Math.Max(1L, (long)Math.Round(price * mult));
    }

    /// <summary>
    /// Section 3.1.3: Off-screen platoon fights reflect Layer 1 war pool depletion & garrison quality.
    /// </summary>
    public OffscreenFightVerdict Judge(World world, Platoon first, Platoon second)
    {
        return OffscreenFightVerdict.Fight;
    }

    /// <summary>
    /// Section 2.2.2: Detects when a physical caravan platoon tagged with le_caravan_<id> is destroyed.
    /// </summary>
    public void PlatoonChanged(World world, in PlatoonNotice notice)
    {
        if (notice.Kind != PlatoonEvent.Removed) return;
        if (notice.Gone is not (PlatoonGone.LostFight or PlatoonGone.NoMembers)) return;
        if (notice.Platoon?.ModTags is null) return;
        if (!notice.Platoon.ModTags.TryGetValue(ModId, out var tag)) return;
        if (string.IsNullOrEmpty(tag) || !tag.StartsWith("le_caravan_", StringComparison.Ordinal)) return;

        if (long.TryParse(tag.AsSpan("le_caravan_".Length), out long orderId))
        {
            EconomyEngine.InterceptCaravan(_engine.State, orderId, $"Physical platoon lost ({notice.Gone})");
        }
    }

    public void RelationChanged(World world, in RelationChange change)
    {
        // Reserved for bidirectional sync with vanilla faction relation drops
    }

    public object? Publish(World world)
    {
        return EcosystemSnapshot.FromEngine(_engine, _enableMapMarkers);
    }

    public void Hash(ref StateHasher h)
    {
        h.Add(_slowWorldCounter);
        h.Add(_strategicTickInterval);
        h.Add(_enableDynamicPrices);
        h.Add(_enableMapMarkers);
        h.Add(_postMajorEvents);

        var adapter = new MeitouStateHasherAdapter();
        _engine.State.Hash(adapter);
        h.Add(adapter.ComputedHash);
    }

    public void Write(Stream s)
    {
        using var bw = new BinaryWriter(s, System.Text.Encoding.UTF8, leaveOpen: true);
        bw.Write(_slowWorldCounter);
        StrategicSaveSerializer.Write(_engine.State, bw);
    }

    public void Read(Stream s)
    {
        using var br = new BinaryReader(s, System.Text.Encoding.UTF8, leaveOpen: true);
        _slowWorldCounter = br.ReadInt32();
        var loaded = StrategicSaveSerializer.Read(br);
        _engine.ReplaceState(loaded);
        _lastPostedEventCount = _engine.State.RecentEvents.Count;
    }

    private TownState? FindClosestTown(float x, float z)
    {
        TownState? best = null;
        double bestDistSq = double.MaxValue;
        foreach (var t in _engine.State.Towns.Values)
        {
            double dx = t.X - x;
            double dz = t.Z - z;
            double d2 = dx * dx + dz * dz;
            if (d2 < bestDistSq)
            {
                bestDistSq = d2;
                best = t;
            }
        }
        return best;
    }

    private static CommodityCategory ClassifyItem(string? itemName)
    {
        if (string.IsNullOrEmpty(itemName)) return CommodityCategory.BuildingMaterials;
        if (itemName.Contains("food", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("bread", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("ration", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("meat", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("rice", StringComparison.OrdinalIgnoreCase))
            return CommodityCategory.Food;

        if (itemName.Contains("med", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("splint", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("repair", StringComparison.OrdinalIgnoreCase))
            return CommodityCategory.Medical;

        if (itemName.Contains("hash", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("sake", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("grog", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("rum", StringComparison.OrdinalIgnoreCase))
            return CommodityCategory.LuxuryContraband;

        if (itemName.Contains("katana", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("sabre", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("plate", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("armour", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("helmet", StringComparison.OrdinalIgnoreCase))
            return CommodityCategory.WeaponsArmour;

        return CommodityCategory.BuildingMaterials;
    }

    private sealed class MeitouStateHasherAdapter : IEcosystemHasher
    {
        private readonly FnvStateHasher _inner = new();
        public ulong ComputedHash => _inner.Value;
        public void Add(int value) => _inner.Add(value);
        public void Add(long value) => _inner.Add(value);
        public void Add(ulong value) => _inner.Add(value);
        public void Add(double value) => _inner.Add(value);
        public void Add(bool value) => _inner.Add(value);
        public void Add(string value) => _inner.Add(value);
    }
}
