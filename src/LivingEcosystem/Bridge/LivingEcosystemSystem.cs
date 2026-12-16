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
/// Fixes C2 (live ItemInstance + PascalCase FCS index), C3 (live Kenshi TownSite coordinate hydration),
/// M1 (no host-thread UI preference controlling world.Post inside tick), M3 (atomic Read), M6 (safe Next/Previous bounds).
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
    private readonly IReadOnlyDictionary<string, CommodityCategory> _itemCategoryLookup;
    private readonly IReadOnlyDictionary<string, (float X, float Z)> _liveTownCoordinates;
    private readonly Action<World, LivingEcosystemSystem>? _onWorldReady;

    // Simulation state (hashed & deterministic)
    private int _slowWorldCounter;
    private int _strategicTickInterval;
    private bool _enableDynamicPrices;

    // Non-simulation runtime state (not hashed)
    private bool _loadedFromModSave;
    private volatile DialogueReadout _dialogueReadout = DialogueReadout.Empty;
    private volatile string? _lastLoggedPriceKey;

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
        _itemCategoryLookup = itemCategoryLookup ?? new Dictionary<string, CommodityCategory>(StringComparer.Ordinal);
        _liveTownCoordinates = liveTownCoordinates ?? new Dictionary<string, (float X, float Z)>(StringComparer.Ordinal);
        _onWorldReady = onWorldReady;
        _engine = new StrategicSimulationEngine(logger: logger);
        _strategicTickInterval = Math.Max(1, initialSettings.StrategicTickInterval);
        _enableDynamicPrices = initialSettings.EnableDynamicPrices;
        RefreshDialogueReadout();
    }

    public void Ready(World world, bool fromSave)
    {
        if (!_loadedFromModSave)
        {
            _engine.State.WorldSeed = (ulong)world.Seed;
        }

        // Fixes C3: Hydrate exact live Kenshi world (X, Z) coordinates from PopulationData.Sites
        int hydrated = HydrateLiveTownCoordinates();

        RefreshDialogueReadout();
        _onWorldReady?.Invoke(world, this);

        _logger.Info(_engine.State.StrategicTick, LogSegment.Bridge, "WorldReady",
            $"World initialized (fromSave={fromSave}, loadedModData={_loadedFromModSave}, hydratedTowns={hydrated}/{_engine.State.Towns.Count}, seed=0x{_engine.State.WorldSeed:X16})",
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
                    stateChanged = true;
                    break;

                case InterceptCaravanCommand intercept:
                    bool ok = EconomyEngine.InterceptCaravan(_engine.State, intercept.OrderId, intercept.Reason, _logger, removeImmediately: true);
                    _logger.Info(_engine.State.StrategicTick, LogSegment.Commands, "InterceptCaravanCommand",
                        $"Intercept caravan #{intercept.OrderId} ({intercept.Reason})", $"Success={ok}");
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
    }

    /// <summary>
    /// Section 2.1.3: Dynamic shop price scaling driven by local town supply/demand.
    /// Fixes C2 (live ItemInstance + PascalCase FCS lookup) and M6 (safe Next/Previous bounds).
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
            // Fixes M3: Atomic read — validate full payload before mutating any instance field
            int parsedCounter = Math.Max(0, br.ReadInt32());
            var loaded = StrategicSaveSerializer.Read(br);

            _slowWorldCounter = parsedCounter;
            _engine.ReplaceState(loaded);
            _loadedFromModSave = true;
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

    private int HydrateLiveTownCoordinates()
    {
        if (_liveTownCoordinates.Count == 0) return 0;

        int updated = 0;
        foreach (var town in _engine.State.Towns.Values)
        {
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
