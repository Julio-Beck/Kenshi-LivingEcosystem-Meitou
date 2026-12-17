using LivingEcosystem.Commands;
using LivingEcosystem.Core;
using LivingEcosystem.Core.Diagnostics;
using LivingEcosystem.Core.Models;
using LivingEcosystem.Core.Systems;
using LivingEcosystem.Snapshots;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Trading;

namespace LivingEcosystem.Bridge;

/// <summary>
/// Layer 2 (World Bridge): Connects Layer 1 StrategicSimulationEngine to MeitouClient hooks.
/// Performance optimizations:
/// - FPS-1: Dirty-tracked cached EcosystemSnapshot (0 allocs on 99.9% of Publish ticks)
/// - FPS-3: Zero-alloc primitive throttle for Price() debug logs
/// - FPS-6: Dirty-tracked zero-alloc struct FnvStateHasher cache + flat TownState[] spatial lookup
/// - FPS-8: Unused stub hooks (IOffscreenFightRule, IRelationChangeObserver) omitted for zero engine dispatch overhead
/// </summary>
public sealed class LivingEcosystemSystem :
    ITickSystem,
    IStateHashed,
    IModSaveData,
    IWorldReady,
    ISnapshotSource,
    IPausedCommandHandler,
    ITradePriceFilter,
    IPlatoonObserver
{
    public const string ModId = "living_ecosystem";

    private readonly StrategicSimulationEngine _engine;
    private readonly EcosystemLogger _logger;
    private readonly PhysicalCampaignBridge _physicalBridge;
    private readonly IReadOnlyDictionary<string, CommodityCategory> _itemCategoryLookup;
    private readonly IReadOnlyDictionary<string, (float X, float Z)> _liveTownCoordinates;
    private readonly Action<World, LivingEcosystemSystem>? _onWorldReady;

    // Simulation state (hashed & deterministic)
    private int _slowWorldCounter;
    private int _strategicTickInterval;
    private bool _enableDynamicPrices;

    // Non-simulation runtime caches (never hashed directly; derived deterministically from simulation state)
    private bool _loadedFromModSave;
    private volatile DialogueReadout _dialogueReadout = DialogueReadout.Empty;

    private EcosystemSnapshot? _cachedSnapshot;
    private bool _snapshotDirty = true;

    private ulong _cachedStateHash;
    private bool _stateHashDirty = true;

    // Primitive debug log throttle for Price() (fixes FPS-3: 0 string allocations)
    private ulong _lastPriceLogTick = ulong.MaxValue;
    private string? _lastPriceLogTownId;
    private CommodityCategory _lastPriceLogCategory;

    public StrategicSimulationEngine Engine => _engine;
    public EcosystemLogger Logger => _logger;
    public DialogueReadout CurrentDialogueReadout => _dialogueReadout;

    public LivingEcosystemSystem(
        LivingEcosystemSettings initialSettings,
        EcosystemLogger logger,
        IReadOnlyDictionary<string, CommodityCategory>? itemCategoryLookup = null,
        IReadOnlyDictionary<string, (float X, float Z)>? liveTownCoordinates = null,
        Action<World, LivingEcosystemSystem>? onWorldReady = null)
    {
        _logger = logger;
        _physicalBridge = new PhysicalCampaignBridge(logger);
        _itemCategoryLookup = itemCategoryLookup ?? new Dictionary<string, CommodityCategory>(StringComparer.Ordinal);
        _liveTownCoordinates = liveTownCoordinates ?? new Dictionary<string, (float X, float Z)>(StringComparer.Ordinal);
        _onWorldReady = onWorldReady;
        _engine = new StrategicSimulationEngine(logger: logger);
        _engine.War.RequirePhysicalArrivalForConquest = true;
        _strategicTickInterval = Math.Max(1, initialSettings.StrategicTickInterval);
        _enableDynamicPrices = initialSettings.EnableDynamicPrices;
        MarkStateDirty();
    }

    public void Ready(World world, bool fromSave)
    {
        if (!_loadedFromModSave)
        {
            _engine.State.WorldSeed = (ulong)world.Seed;
        }

        int hydrated = HydrateLiveTownCoordinates();
        _physicalBridge.InitializeFromWorld(world, _engine.State);
        MarkStateDirty();
        _onWorldReady?.Invoke(world, this);

        if (_logger.IsEnabled(LogSegment.Bridge, LogLevel.Info))
        {
            _logger.Info(_engine.State.StrategicTick, LogSegment.Bridge, "WorldReady",
                $"World initialized (fromSave={fromSave}, loadedModData={_loadedFromModSave}, hydratedTowns={hydrated}/{_engine.State.Towns.Count}, seed=0x{_engine.State.WorldSeed:X16})",
                $"Towns={_engine.State.Towns.Count}, Factions={_engine.State.Factions.Count}");
        }
    }

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        if (commands.Count == 0) return;

        bool stateChanged = false;
        for (int i = 0; i < commands.Count; i++)
        {
            var cmd = commands[i];
            switch (cmd)
            {
                case ForceStrategicTickCommand step:
                    int count = Math.Clamp(step.Count, 1, 100);
                    if (_logger.IsEnabled(LogSegment.Commands, LogLevel.Info))
                        _logger.Info(_engine.State.StrategicTick, LogSegment.Commands, "ForceStrategicTick", $"Executing {count} strategic tick(s)");
                    for (int k = 0; k < count; k++)
                    {
                        _engine.StepStrategicTick();
                    }
                    _physicalBridge.Tick(world, _engine.State, processEvents: true);
                    stateChanged = true;
                    break;

                case EcosystemDeclareWarCommand war:
                    if (_logger.IsEnabled(LogSegment.Commands, LogLevel.Info))
                        _logger.Info(_engine.State.StrategicTick, LogSegment.Commands, "DeclareWarCommand", $"Applying war: {war.FactionA} vs {war.FactionB}");
                    _engine.DeclareWar(war.FactionA, war.FactionB);
                    world.Post($"[LivingEcosystem] War declared: {war.FactionA} vs {war.FactionB}");
                    stateChanged = true;
                    break;

                case AttemptVassalageCommand vassal:
                    var res = DiplomacyEngine.AttemptVassalage(_engine.State, vassal.OverlordId, vassal.TargetId, offerPragmaticBenefits: vassal.Pragmatic, logger: _logger);
                    if (_logger.IsEnabled(LogSegment.Commands, LogLevel.Info))
                        _logger.Info(_engine.State.StrategicTick, LogSegment.Commands, "AttemptVassalageCommand",
                            $"Vassalage {vassal.OverlordId} -> {vassal.TargetId} (pragmatic={vassal.Pragmatic})", res.ToString());
                    world.Post($"[LivingEcosystem] Vassalage ({vassal.OverlordId} -> {vassal.TargetId}): {res}");
                    stateChanged = true;
                    break;

                case SetVassalPolicyCommand policy:
                    bool applied = DiplomacyEngine.SetVassalPolicy(_engine.State, policy.VassalId, policy.Policy, policy.Value, _logger);
                    world.Post(applied
                        ? $"[LivingEcosystem] Vassal policy updated: {policy.VassalId} {policy.Policy}={policy.Value}"
                        : $"[LivingEcosystem] Failed setting vassal policy {policy.Policy} on '{policy.VassalId}'.");
                    stateChanged = true;
                    break;

                case InspectVassalCommand inspect:
                    bool found = DiplomacyEngine.InspectVassalForPlot(_engine.State, inspect.OverlordId, inspect.VassalId, _logger);
                    if (_logger.IsEnabled(LogSegment.Commands, LogLevel.Info))
                        _logger.Info(_engine.State.StrategicTick, LogSegment.Commands, "InspectVassalCommand",
                            $"Inspect {inspect.OverlordId} -> {inspect.VassalId}", $"PlotFound={found}");
                    world.Post(found
                        ? $"[LivingEcosystem] Counter-espionage uncovered a coup plot in {inspect.VassalId}!"
                        : $"[LivingEcosystem] Inspection of {inspect.VassalId} found no active plot.");
                    stateChanged = true;
                    break;

                case InterceptCaravanCommand intercept:
                    bool ok = EconomyEngine.InterceptCaravan(_engine.State, intercept.OrderId, intercept.Reason, _logger, removeImmediately: true);
                    if (_logger.IsEnabled(LogSegment.Commands, LogLevel.Info))
                        _logger.Info(_engine.State.StrategicTick, LogSegment.Commands, "InterceptCaravanCommand",
                            $"Intercept caravan #{intercept.OrderId} ({intercept.Reason})", $"Success={ok}");
                    stateChanged = true;
                    break;

                case TriggerShortageCommand shortage:
                    if (_engine.State.Towns.TryGetValue(shortage.TownId, out var town))
                    {
                        town.SetStockpile(shortage.Commodity, 2.0);
                        double mult = town.GetPriceMultiplier(shortage.Commodity);
                        if (_logger.IsEnabled(LogSegment.Commands, LogLevel.Info))
                            _logger.Info(_engine.State.StrategicTick, LogSegment.Commands, "TriggerShortageCommand",
                                $"Forced {shortage.Commodity} shortage in {town.Name}", $"PriceMult={mult:F2}x");
                        world.Post($"[LivingEcosystem] {town.Name} entered {shortage.Commodity} shortage (price {mult:F2}x).");
                        stateChanged = true;
                    }
                    else if (_logger.IsEnabled(LogSegment.Commands, LogLevel.Warning))
                    {
                        _logger.Warn(_engine.State.StrategicTick, LogSegment.Commands, "TriggerShortageCommand",
                            $"Unknown townId '{shortage.TownId}'", "NotFound");
                    }
                    break;

                case SyncSettingsCommand cfg:
                    _strategicTickInterval = Math.Max(1, cfg.StrategicTickInterval);
                    _enableDynamicPrices = cfg.EnableDynamicPrices;
                    if (_logger.IsEnabled(LogSegment.Commands, LogLevel.Debug))
                        _logger.Debug(_engine.State.StrategicTick, LogSegment.Commands, "SyncSettingsCommand",
                            $"Synced simulation settings (interval={_strategicTickInterval}, prices={_enableDynamicPrices})");
                    break;

                case RevealAllTownsCommand:
                    var pop = world.SystemOf<Meitou.Simulation.Population.PopulationSystem>();
                    if (pop is not null)
                    {
                        int revealedSites = 0;
                        int totalOnMapSites = 0;
                        int revealedCamps = 0;
                        var sites = pop.Data.Sites;
                        var wildSites = pop.WildSites;
                        // Include TownKnowledge.Recent (just like MapItems.Read!) so villages, outposts,
                        // ruins, abandoned mines, ancient labs, farms, and waystations are IMMEDIATELY
                        // visible even at full map zoom-out (WorldMap.AddPlace checks `recent` for level 0!).
                        var flags = Meitou.Simulation.Player.TownKnowledge.Discovered
                            | Meitou.Simulation.Player.TownKnowledge.Explored
                            | Meitou.Simulation.Player.TownKnowledge.Recent;

                        var factionsToReveal = new List<Meitou.Simulation.Player.PlayerFaction>(Math.Max(1, world.Players.Factions.Count));
                        for (int pf = 0; pf < world.Players.Factions.Count; pf++)
                        {
                            var f = world.Players.Factions[pf];
                            if (f is not null && !factionsToReveal.Contains(f))
                                factionsToReveal.Add(f);
                        }
                        if (world.Player.Seat?.Faction is { } seatFac && !factionsToReveal.Contains(seatFac))
                        {
                            factionsToReveal.Add(seatFac);
                        }

                        for (int pf = 0; pf < factionsToReveal.Count; pf++)
                        {
                            var playerFac = factionsToReveal[pf];

                            // 1. Reveal ALL placed sites: cities, villages, outposts, ruins, abandoned mines, ancient labs, farms, slave camps, waystations
                            for (int s = 0; s < sites.Count; s++)
                            {
                                var site = sites[s];
                                if (site.Index < 0) continue;
                                if (pf == 0) totalOnMapSites++;

                                if (playerFac.Know(site.Index, flags) && pf == 0)
                                {
                                    revealedSites++;
                                }

                                try
                                {
                                    int facIdx = pop.Data.FactionOfSite(site.Index);
                                    if (facIdx >= 0)
                                    {
                                        playerFac.Meet(facIdx);
                                    }
                                }
                                catch
                                {
                                    // Non-fatal: some ruins/neutral sites have no faction mapping
                                }
                            }

                            // 2. Reveal ALL wild sites: bandit camps, nests, wildlife lairs
                            try
                            {
                                for (int w = 0; w < wildSites.Count; w++)
                                {
                                    var ws = wildSites[w];
                                    if (ws.Retired || ws.Nest is null || ws.Spots.Count == 0) continue;

                                    var spot = ws.Spots[0];
                                    var facRec = ws.Faction >= 0 && ws.Faction < pop.Data.Factions.Count
                                        ? pop.Data.FactionRecord(ws.Faction)
                                        : null;
                                    var campView = new Meitou.Simulation.Player.CampView(
                                        w,
                                        ws.Nest.Id,
                                        ws.Nest.Name,
                                        facRec?.Id ?? ws.Nest.Faction ?? "",
                                        facRec?.NotReal ?? false,
                                        new System.Numerics.Vector3(spot.X, 0f, spot.Y),
                                        flags);
                                    if (playerFac.KnowCamp(campView, flags) && pf == 0)
                                    {
                                        revealedCamps++;
                                    }
                                    if (ws.Faction >= 0)
                                    {
                                        playerFac.Meet(ws.Faction);
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                _logger.Warn(_engine.State.StrategicTick, LogSegment.Commands, "RevealAllTowns.WildSites",
                                    $"Partial wild-site reveal warning: {ex.Message}");
                            }

                            world.Post(playerFac, $"{totalOnMapSites} location(s) added to the map (+{revealedCamps} camps/nests).");
                        }

                        stateChanged = true;
                        if (_logger.IsEnabled(LogSegment.Commands, LogLevel.Info))
                            _logger.Info(_engine.State.StrategicTick, LogSegment.Commands, "RevealAllTowns",
                                $"Revealed {revealedSites} new / {totalOnMapSites} total sites + {revealedCamps} camps/nests across {factionsToReveal.Count} player faction(s)",
                                $"TotalSites={sites.Count}, TotalWild={wildSites.Count}, TownsArrayLen={(factionsToReveal.Count > 0 ? factionsToReveal[0].Towns.Length : 0)}");
                    }
                    break;
            }
        }

        if (stateChanged)
        {
            MarkStateDirty();
        }
    }

    public void SlowWorld(World world)
    {
        _slowWorldCounter++;
        if (_slowWorldCounter >= _strategicTickInterval)
        {
            _slowWorldCounter = 0;
            _engine.StepStrategicTick();
            _physicalBridge.Tick(world, _engine.State, processEvents: true);
            MarkStateDirty();
            return;
        }

        // Steer loaded 3D war squads & refresh army positions every 30 SlowWorld ticks when armies are active (FPS-friendly)
        if (_physicalBridge.HasActiveArmies && (_slowWorldCounter % 30) == 0)
        {
            if (_physicalBridge.Tick(world, _engine.State, processEvents: false))
            {
                _snapshotDirty = true;
            }
        }
    }

    /// <summary>
    /// Section 2.1.3: Dynamic shop price scaling driven by local town supply/demand.
    /// Zero heap allocations per query (flat TownState[] span + primitive debug throttle).
    /// </summary>
    public long Price(World world, in TradeDeal deal, long price)
    {
        if (!_enableDynamicPrices || price <= 0) return price;

        TownState? town = null;
        if (world.Characters.TryResolveNext(deal.Customer, out int slot) && slot >= 0)
        {
            var nextArr = world.Characters.Next;
            var prevArr = world.Characters.Previous;
            if (slot < nextArr.Length)
            {
                var pos = nextArr[slot].Position;
                town = TradePricingHelper.FindClosestTownWithinRadius(_engine.State, pos.X, pos.Z);
            }
            else if (slot < prevArr.Length)
            {
                var pos = prevArr[slot].Position;
                town = TradePricingHelper.FindClosestTownWithinRadius(_engine.State, pos.X, pos.Z);
            }
        }

        if (town is null) return price;

        var category = ResolveItemCategory(deal);
        double mult = town.GetPriceMultiplier(category);
        long adjusted = Math.Max(1L, (long)Math.Round(price * mult));

        // Primitive throttle (fixes FPS-3: 0 string allocations per item query)
        if (_logger.IsEnabled(LogSegment.Bridge, LogLevel.Debug))
        {
            ulong tick = _engine.State.StrategicTick;
            if (_lastPriceLogTick != tick ||
                _lastPriceLogCategory != category ||
                !string.Equals(_lastPriceLogTownId, town.TownId, StringComparison.Ordinal))
            {
                _lastPriceLogTick = tick;
                _lastPriceLogTownId = town.TownId;
                _lastPriceLogCategory = category;
                _logger.Debug(tick, LogSegment.Bridge, "TradePriceFilter.Price",
                    $"Record='{deal.Record}' ({category}) at {town.Name} (base={price})",
                    $"Adjusted={adjusted} ({mult:F2}x)");
            }
        }

        return adjusted;
    }

    public void PlatoonChanged(World world, in PlatoonNotice notice)
    {
        if (notice.Kind != PlatoonEvent.Removed) return;
        if (notice.Gone is not (PlatoonGone.LostFight or PlatoonGone.NoMembers)) return;
        if (notice.Platoon?.ModTags is null) return;
        if (!notice.Platoon.ModTags.TryGetValue(ModId, out var tag)) return;
        if (string.IsNullOrEmpty(tag) || !tag.StartsWith("le_caravan_", StringComparison.Ordinal)) return;

        if (long.TryParse(tag.AsSpan("le_caravan_".Length), out long orderId))
        {
            bool intercepted = EconomyEngine.InterceptCaravan(_engine.State, orderId, $"Physical platoon lost ({notice.Gone})", _logger, removeImmediately: true);
            MarkStateDirty();
            if (_logger.IsEnabled(LogSegment.Bridge, LogLevel.Warning))
            {
                _logger.Warn(_engine.State.StrategicTick, LogSegment.Bridge, "PlatoonChanged",
                    $"Physical caravan platoon '{tag}' lost ({notice.Gone})", $"Intercepted={intercepted}");
            }
        }
    }

    /// <summary>
    /// Fixes FPS-1: Returns cached immutable EcosystemSnapshot (0 allocations on 99.9% of ticks).
    /// </summary>
    public object? Publish(World world)
    {
        if (_snapshotDirty || _cachedSnapshot is null)
        {
            _cachedSnapshot = EcosystemSnapshot.FromEngine(_engine, _physicalBridge.BuildArmyViews(world));
            _snapshotDirty = false;
        }
        return _cachedSnapshot;
    }

    /// <summary>
    /// Fixes FPS-6: Dirty-tracked zero-allocation struct FnvStateHasher.
    /// </summary>
    public void Hash(ref StateHasher h)
    {
        h.Add(_slowWorldCounter);
        h.Add(_strategicTickInterval);
        h.Add(_enableDynamicPrices);

        if (_stateHashDirty)
        {
            _cachedStateHash = _engine.State.ComputeHash();
            _stateHashDirty = false;
        }
        h.Add(_cachedStateHash);
    }

    public void Write(Stream s)
    {
        try
        {
            using var bw = new BinaryWriter(s, System.Text.Encoding.UTF8, leaveOpen: true);
            bw.Write(_slowWorldCounter);
            StrategicSaveSerializer.Write(_engine.State, bw);
            if (_logger.IsEnabled(LogSegment.SaveLoad, LogLevel.Info))
            {
                _logger.Info(_engine.State.StrategicTick, LogSegment.SaveLoad, "SaveData.Write",
                    $"Serialized isolated mod save (Tick={_engine.State.StrategicTick}, Towns={_engine.State.Towns.Count}, Caravans={_engine.State.ActiveCaravans.Count})",
                    $"Hash=0x{_engine.State.ComputeHash():X16}");
            }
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
            int parsedCounter = Math.Max(0, br.ReadInt32());
            var loaded = StrategicSaveSerializer.Read(br);

            _slowWorldCounter = parsedCounter;
            _engine.ReplaceState(loaded);
            _loadedFromModSave = true;
            MarkStateDirty();
            if (_logger.IsEnabled(LogSegment.SaveLoad, LogLevel.Info))
            {
                _logger.Info(_engine.State.StrategicTick, LogSegment.SaveLoad, "SaveData.Read",
                    $"Restored isolated mod save (Tick={_engine.State.StrategicTick}, Towns={_engine.State.Towns.Count})",
                    $"Hash=0x{_engine.State.ComputeHash():X16}");
            }
        }
        catch (Exception ex)
        {
            _logger.Error(_engine.State.StrategicTick, LogSegment.SaveLoad, "SaveData.Read", "Failed reading isolated mod save", ex);
            throw;
        }
    }

    private void MarkStateDirty()
    {
        _snapshotDirty = true;
        _stateHashDirty = true;
        _dialogueReadout = DialogueReadout.FromState(_engine.State);
    }

    private int HydrateLiveTownCoordinates()
    {
        if (_liveTownCoordinates.Count == 0) return 0;

        int updated = 0;
        var towns = _engine.State.GetTownsSpan();
        for (int i = 0; i < towns.Length; i++)
        {
            var town = towns[i];
            string key = ItemCategoryMapper.NormalizeTownKey(town.Name);
            if (_liveTownCoordinates.TryGetValue(key, out var pos) ||
                (town.TownId == "fishing_village" && _liveTownCoordinates.TryGetValue("fishingvillage", out pos)))
            {
                if (float.IsFinite(pos.X) && float.IsFinite(pos.Z))
                {
                    town.X = pos.X;
                    town.Z = pos.Z;
                    updated++;
                }
            }
        }
        return updated;
    }

    private CommodityCategory ResolveItemCategory(in TradeDeal deal)
    {
        if (ItemCategoryMapper.ClassifyLiveItem(deal.Item) is { } liveCat)
        {
            return liveCat;
        }
        if (!string.IsNullOrEmpty(deal.Record) && _itemCategoryLookup.TryGetValue(deal.Record, out var mapped))
        {
            return mapped;
        }
        return TradePricingHelper.ClassifyItem(deal.Record);
    }
}
