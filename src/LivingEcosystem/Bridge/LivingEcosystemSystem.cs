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
/// Layer 2 (World Bridge): Connects Layer 1 StrategicSimulationEngine to MeitouClient hooks.
/// Fixes C1 (per-world thread-safe DialogueReadout), C2 (UI prefs excluded from StateHasher),
/// C3 (_loadedFromModSave for vanilla saves), A1 (monotonic event sequence), A2 (bounded trade radius + FCS lookup + throttled logging).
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
    private readonly LivingEcosystemUiPreferences _uiPrefs;
    private readonly IReadOnlyDictionary<string, CommodityCategory> _itemCategoryLookup;
    private readonly Action<World, LivingEcosystemSystem>? _onWorldReady;

    // Simulation state (hashed & deterministic)
    private int _slowWorldCounter;
    private int _strategicTickInterval;
    private bool _enableDynamicPrices;

    // Non-simulation runtime state (not hashed)
    private bool _loadedFromModSave;
    private long _lastPostedEventSequence;
    private volatile DialogueReadout _dialogueReadout = DialogueReadout.Empty;
    private volatile string? _lastLoggedPriceKey;

    public StrategicSimulationEngine Engine => _engine;
    public EcosystemLogger Logger => _logger;
    public DialogueReadout CurrentDialogueReadout => _dialogueReadout;

    public LivingEcosystemSystem(
        LivingEcosystemSettings initialSettings,
        EcosystemLogger logger,
        LivingEcosystemUiPreferences uiPrefs,
        IReadOnlyDictionary<string, CommodityCategory>? itemCategoryLookup = null,
        Action<World, LivingEcosystemSystem>? onWorldReady = null)
    {
        _logger = logger;
        _uiPrefs = uiPrefs;
        _itemCategoryLookup = itemCategoryLookup ?? new Dictionary<string, CommodityCategory>(StringComparer.Ordinal);
        _onWorldReady = onWorldReady;
        _engine = new StrategicSimulationEngine(logger: logger);
        _strategicTickInterval = Math.Max(1, initialSettings.StrategicTickInterval);
        _enableDynamicPrices = initialSettings.EnableDynamicPrices;
        RefreshDialogueReadout();
    }

    public void Ready(World world, bool fromSave)
    {
        // Fixes C3: Adopt world.Seed whenever no prior living_ecosystem.dat was loaded (new game OR first load of a vanilla save)
        if (!_loadedFromModSave)
        {
            _engine.State.WorldSeed = (ulong)world.Seed;
        }

        _lastPostedEventSequence = _engine.State.RecentEvents.Count > 0
            ? _engine.State.RecentEvents[^1].Sequence
            : 0;

        RefreshDialogueReadout();
        _onWorldReady?.Invoke(world, this);

        _logger.Info(_engine.State.StrategicTick, LogSegment.Bridge, "WorldReady",
            $"World initialized (fromSave={fromSave}, loadedModData={_loadedFromModSave}, seed=0x{_engine.State.WorldSeed:X16})",
            $"Towns={_engine.State.Towns.Count}, Factions={_engine.State.Factions.Count}");
    }

    public void Inputs(World world, ReadOnlySpan<SimCommand> commands)
    {
        bool stateChanged = false;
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
                    stateChanged = true;
                    break;

                case EcosystemDeclareWarCommand war:
                    _logger.Info(_engine.State.StrategicTick, LogSegment.Commands, "DeclareWarCommand", $"Applying war: {war.FactionA} vs {war.FactionB}");
                    _engine.DeclareWar(war.FactionA, war.FactionB);
                    world.Post($"[LivingEcosystem] War declared: {war.FactionA} vs {war.FactionB}");
                    stateChanged = true;
                    break;

                case AttemptVassalageCommand vassal:
                    var res = DiplomacyEngine.AttemptVassalage(_engine.State, vassal.OverlordId, vassal.TargetId, offerPragmaticBenefits: vassal.Pragmatic, logger: _logger);
                    _logger.Info(_engine.State.StrategicTick, LogSegment.Commands, "AttemptVassalageCommand",
                        $"Vassalage {vassal.OverlordId} -> {vassal.TargetId} (pragmatic={vassal.Pragmatic})", res.ToString());
                    world.Post($"[LivingEcosystem] Vassalage ({vassal.OverlordId} -> {vassal.TargetId}): {res}");
                    FlushNewEventsToHud(world);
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
                    _logger.Info(_engine.State.StrategicTick, LogSegment.Commands, "InspectVassalCommand",
                        $"Inspect {inspect.OverlordId} -> {inspect.VassalId}", $"PlotFound={found}");
                    world.Post(found
                        ? $"[LivingEcosystem] Counter-espionage uncovered a coup plot in {inspect.VassalId}!"
                        : $"[LivingEcosystem] Inspection of {inspect.VassalId} found no active plot.");
                    FlushNewEventsToHud(world);
                    stateChanged = true;
                    break;

                case InterceptCaravanCommand intercept:
                    bool ok = EconomyEngine.InterceptCaravan(_engine.State, intercept.OrderId, intercept.Reason, _logger, removeImmediately: true);
                    _logger.Info(_engine.State.StrategicTick, LogSegment.Commands, "InterceptCaravanCommand",
                        $"Intercept caravan #{intercept.OrderId} ({intercept.Reason})", $"Success={ok}");
                    if (ok) FlushNewEventsToHud(world);
                    stateChanged = true;
                    break;

                case TriggerShortageCommand shortage:
                    if (_engine.State.Towns.TryGetValue(shortage.TownId, out var town))
                    {
                        town.SetStockpile(shortage.Commodity, 2.0);
                        double mult = town.GetPriceMultiplier(shortage.Commodity);
                        _logger.Info(_engine.State.StrategicTick, LogSegment.Commands, "TriggerShortageCommand",
                            $"Forced {shortage.Commodity} shortage in {town.Name}", $"PriceMult={mult:F2}x");
                        world.Post($"[LivingEcosystem] {town.Name} entered {shortage.Commodity} shortage (price {mult:F2}x).");
                        stateChanged = true;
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
                    _logger.Debug(_engine.State.StrategicTick, LogSegment.Commands, "SyncSettingsCommand",
                        $"Synced simulation settings (interval={_strategicTickInterval}, prices={_enableDynamicPrices})");
                    break;
            }
        }

        if (stateChanged)
        {
            RefreshDialogueReadout();
        }
    }

    public void SlowWorld(World world)
    {
        _slowWorldCounter++;
        if (_slowWorldCounter < _strategicTickInterval) return;

        _slowWorldCounter = 0;
        _engine.StepStrategicTick();
        RefreshDialogueReadout();
        FlushNewEventsToHud(world);
    }

    /// <summary>
    /// Fixes A1: Tracks monotonic EcosystemEvent.Sequence so HUD never stops posting after buffer wraps at 256 events.
    /// </summary>
    private void FlushNewEventsToHud(World world)
    {
        var events = _engine.State.RecentEvents;
        if (events.Count == 0) return;

        bool postToHud = _uiPrefs.PostMajorEvents;
        for (int i = 0; i < events.Count; i++)
        {
            var ev = events[i];
            if (ev.Sequence <= _lastPostedEventSequence) continue;

            _lastPostedEventSequence = ev.Sequence;
            if (!postToHud) continue;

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
    }

    /// <summary>
    /// Section 2.1.3: Dynamic shop price scaling driven by local town supply/demand.
    /// Fixes A2: Bounded radius (4000u), FCS lookup table + Kenshi item classifier, and throttled debug logging.
    /// </summary>
    public long Price(World world, in TradeDeal deal, long price)
    {
        if (!_enableDynamicPrices || price <= 0) return price;

        TownState? town = null;
        if (world.Characters.TryResolveNext(deal.Customer, out int slot))
        {
            var pos = world.Characters.Previous[slot].Position;
            town = TradePricingHelper.FindClosestTownWithinRadius(_engine.State, pos.X, pos.Z);
        }

        if (town is null) return price;

        var category = ResolveItemCategory(deal.Record);
        double mult = town.GetPriceMultiplier(category);
        long adjusted = Math.Max(1L, (long)Math.Round(price * mult));

        if (_logger.IsEnabled(LogSegment.Bridge, LogLevel.Debug))
        {
            string logKey = $"{_engine.State.StrategicTick}:{town.TownId}:{category}";
            if (!string.Equals(_lastLoggedPriceKey, logKey, StringComparison.Ordinal))
            {
                _lastLoggedPriceKey = logKey;
                _logger.Debug(_engine.State.StrategicTick, LogSegment.Bridge, "TradePriceFilter.Price",
                    $"Record='{deal.Record}' ({category}) at {town.Name} (base={price})",
                    $"Adjusted={adjusted} ({mult:F2}x)");
            }
        }

        return adjusted;
    }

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
            bool intercepted = EconomyEngine.InterceptCaravan(_engine.State, orderId, $"Physical platoon lost ({notice.Gone})", _logger, removeImmediately: true);
            RefreshDialogueReadout();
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
        return EcosystemSnapshot.FromEngine(_engine);
    }

    public void Hash(ref StateHasher h)
    {
        // Fixes C2: Only deterministic simulation fields enter StateHasher (no UI, HUD, or logger settings).
        h.Add(_slowWorldCounter);
        h.Add(_strategicTickInterval);
        h.Add(_enableDynamicPrices);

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
            _loadedFromModSave = true;
            _lastPostedEventSequence = _engine.State.RecentEvents.Count > 0
                ? _engine.State.RecentEvents[^1].Sequence
                : 0;
            RefreshDialogueReadout();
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

    private CommodityCategory ResolveItemCategory(string? recordId)
    {
        if (!string.IsNullOrEmpty(recordId) && _itemCategoryLookup.TryGetValue(recordId, out var mapped))
        {
            return mapped;
        }
        return TradePricingHelper.ClassifyItem(recordId);
    }

    private void RefreshDialogueReadout()
    {
        _dialogueReadout = DialogueReadout.FromState(_engine.State);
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
