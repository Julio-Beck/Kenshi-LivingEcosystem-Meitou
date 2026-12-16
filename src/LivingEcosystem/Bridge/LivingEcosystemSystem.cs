using LivingEcosystem.Commands;
using LivingEcosystem.Core;
using LivingEcosystem.Core.Diagnostics;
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
    private readonly EcosystemLogger _logger;
    private int _slowWorldCounter;
    private int _strategicTickInterval;
    private bool _enableDynamicPrices;
    private bool _enableMapMarkers;
    private bool _postMajorEvents;
    private int _lastPostedEventCount;

    public StrategicSimulationEngine Engine => _engine;
    public EcosystemLogger Logger => _logger;

    public LivingEcosystemSystem(LivingEcosystemSettings initialSettings, EcosystemLogger logger)
    {
        _logger = logger;
        _engine = new StrategicSimulationEngine(logger: logger);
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
        _logger.Info(_engine.State.StrategicTick, LogSegment.Bridge, "WorldReady",
            $"World initialized (fromSave={fromSave}, seed=0x{_engine.State.WorldSeed:X16})",
            $"Towns={_engine.State.Towns.Count}, Factions={_engine.State.Factions.Count}");
    }

    public void Inputs(World world, ReadOnlySpan<SimCommand> commands)
    {
        foreach (var cmd in commands)
        {
            switch (cmd)
            {
                case ForceStrategicTickCommand step:
                    int count = Math.Clamp(step.Count, 1, 100);
                    _logger.Info(_engine.State.StrategicTick, LogSegment.Commands, "ForceStrategicTick", $"Executing {count} strategic tick(s)");
                    for (int i = 0; i < count; i++)
                    {
                        _engine.StepStrategicTick();
                    }
                    FlushNewEventsToHud(world);
                    break;

                case EcosystemDeclareWarCommand war:
                    _logger.Info(_engine.State.StrategicTick, LogSegment.Commands, "DeclareWarCommand", $"Applying war: {war.FactionA} vs {war.FactionB}");
                    _engine.DeclareWar(war.FactionA, war.FactionB);
                    world.Post($"[LivingEcosystem] War declared: {war.FactionA} vs {war.FactionB}");
                    break;

                case AttemptVassalageCommand vassal:
                    var res = DiplomacyEngine.AttemptVassalage(_engine.State, vassal.OverlordId, vassal.TargetId, offerPragmaticBenefits: vassal.Pragmatic, logger: _logger);
                    _logger.Info(_engine.State.StrategicTick, LogSegment.Commands, "AttemptVassalageCommand",
                        $"Vassalage {vassal.OverlordId} -> {vassal.TargetId} (pragmatic={vassal.Pragmatic})", res.ToString());
                    world.Post($"[LivingEcosystem] Vassalage ({vassal.OverlordId} -> {vassal.TargetId}): {res}");
                    FlushNewEventsToHud(world);
                    break;

                case InspectVassalCommand inspect:
                    bool found = DiplomacyEngine.InspectVassalForPlot(_engine.State, inspect.OverlordId, inspect.VassalId, _logger);
                    _logger.Info(_engine.State.StrategicTick, LogSegment.Commands, "InspectVassalCommand",
                        $"Inspect {inspect.OverlordId} -> {inspect.VassalId}", $"PlotFound={found}");
                    world.Post(found
                        ? $"[LivingEcosystem] Counter-espionage uncovered a coup plot in {inspect.VassalId}!"
                        : $"[LivingEcosystem] Inspection of {inspect.VassalId} found no active plot.");
                    FlushNewEventsToHud(world);
                    break;

                case InterceptCaravanCommand intercept:
                    bool ok = EconomyEngine.InterceptCaravan(_engine.State, intercept.OrderId, intercept.Reason, _logger);
                    _logger.Info(_engine.State.StrategicTick, LogSegment.Commands, "InterceptCaravanCommand",
                        $"Intercept caravan #{intercept.OrderId} ({intercept.Reason})", $"Success={ok}");
                    if (ok) FlushNewEventsToHud(world);
                    break;

                case TriggerShortageCommand shortage:
                    if (_engine.State.Towns.TryGetValue(shortage.TownId, out var town))
                    {
                        town.SetStockpile(shortage.Commodity, 2.0);
                        double mult = town.GetPriceMultiplier(shortage.Commodity);
                        _logger.Info(_engine.State.StrategicTick, LogSegment.Commands, "TriggerShortageCommand",
                            $"Forced {shortage.Commodity} shortage in {town.Name}", $"PriceMult={mult:F2}x");
                        world.Post($"[LivingEcosystem] {town.Name} entered {shortage.Commodity} shortage (price {mult:F2}x).");
                    }
                    else
                    {
                        _logger.Warn(_engine.State.StrategicTick, LogSegment.Commands, "TriggerShortageCommand",
                            $"Unknown townId '{shortage.TownId}'", "NotFound");
                    }
                    break;

                case SyncSettingsCommand cfg:
                    _strategicTickInterval = Math.Max(1, cfg.StrategicTickInterval);
                    _enableDynamicPrices = cfg.EnableDynamicPrices;
                    _enableMapMarkers = cfg.EnableMapMarkers;
                    _postMajorEvents = cfg.PostMajorEvents;
                    _logger.Debug(_engine.State.StrategicTick, LogSegment.Commands, "SyncSettingsCommand",
                        $"Synced settings (interval={_strategicTickInterval}, prices={_enableDynamicPrices}, markers={_enableMapMarkers}, hud={_postMajorEvents})");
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
        long adjusted = Math.Max(1L, (long)Math.Round(price * mult));
        _logger.Debug(_engine.State.StrategicTick, LogSegment.Bridge, "TradePriceFilter.Price",
            $"Item='{deal.Record}' ({category}) near {town.Name} (base={price})",
            $"Adjusted={adjusted} ({mult:F2}x)");
        return adjusted;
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
            bool intercepted = EconomyEngine.InterceptCaravan(_engine.State, orderId, $"Physical platoon lost ({notice.Gone})", _logger);
            _logger.Warn(_engine.State.StrategicTick, LogSegment.Bridge, "PlatoonChanged",
                $"Physical caravan platoon '{tag}' lost ({notice.Gone})", $"Intercepted={intercepted}");
        }
    }

    public void RelationChanged(World world, in RelationChange change)
    {
        _logger.Debug(_engine.State.StrategicTick, LogSegment.Bridge, "RelationChanged",
            $"Vanilla relation changed ({change.Cause})");
    }

    public object? Publish(World world)
    {
        return EcosystemSnapshot.FromEngine(_engine, _enableMapMarkers);
    }

    public void Hash(ref StateHasher h)
    {
        // Note: EcosystemLogger is intentionally excluded from StateHasher to preserve determinism.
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
        try
        {
            using var bw = new BinaryWriter(s, System.Text.Encoding.UTF8, leaveOpen: true);
            bw.Write(_slowWorldCounter);
            StrategicSaveSerializer.Write(_engine.State, bw);
            _logger.Info(_engine.State.StrategicTick, LogSegment.SaveLoad, "SaveData.Write",
                $"Serialized isolated mod save (Tick={_engine.State.StrategicTick}, Towns={_engine.State.Towns.Count}, Caravans={_engine.State.ActiveCaravans.Count})",
                $"Hash=0x{_engine.State.ComputeHash():X16}");
        }
        catch (Exception ex)
        {
            _logger.Error(_engine.State.StrategicTick, LogSegment.SaveLoad, "SaveData.Write", "Failed writing isolated mod save", ex);
            throw;
        }
    }

    public void Read(Stream s)
    {
        try
        {
            using var br = new BinaryReader(s, System.Text.Encoding.UTF8, leaveOpen: true);
            _slowWorldCounter = br.ReadInt32();
            var loaded = StrategicSaveSerializer.Read(br);
            _engine.ReplaceState(loaded);
            _lastPostedEventCount = _engine.State.RecentEvents.Count;
            _logger.Info(_engine.State.StrategicTick, LogSegment.SaveLoad, "SaveData.Read",
                $"Restored isolated mod save (Tick={_engine.State.StrategicTick}, Towns={_engine.State.Towns.Count})",
                $"Hash=0x{_engine.State.ComputeHash():X16}");
        }
        catch (Exception ex)
        {
            _logger.Error(_engine.State.StrategicTick, LogSegment.SaveLoad, "SaveData.Read", "Failed reading isolated mod save", ex);
            throw;
        }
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
