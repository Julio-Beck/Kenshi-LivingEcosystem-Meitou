using System.Numerics;
using LivingEcosystem.Core;
using LivingEcosystem.Core.Diagnostics;
using LivingEcosystem.Core.Models;
using LivingEcosystem.Snapshots;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Movement.Formations;
using Meitou.Simulation.Population;

namespace LivingEcosystem.Bridge;

/// <summary>
/// Layer 2 (World Bridge — Physical Campaigns & Town Sovereignty):
/// Translates Layer 1 strategic wars and conquests into real physical NPC platoons marching
/// along Kenshi's road network to assault enemy cities, actively steers them in 3D when loaded
/// (synchronized brisk military march, carrying downed/limping comrades, executing downed enemies),
/// and applies physical town version overrides when a city changes sovereignty.
/// </summary>
public sealed class PhysicalCampaignBridge
{
    public const string ModId = "living_ecosystem";
    public const int MaxActiveWarPlatoons = 30;
    private const int MaxSoldiersPerPlatoon = 16;
    private const int MaxPlatoonsPerExpedition = 10;
    private const float ArrivalRadiusSq = 180f * 180f;
    private const float EngageEnemyRadiusSq = 240f * 240f;
    private const float ExecuteEnemyRadiusSq = 75f * 75f;
    private const float LocalWaypointStep = 550f;
    private const double UnconsciousDisregardSeconds = 100.0;

    // Synchronized military march parameters (Kenshi units/sec: Crawl=5, Walk~22, Jog/RunCap=55, Sprint=70-120)
    private const string MarchSpeedCapKey = "le_march";
    private const float BaseBriskMarchSpeed = 48f;    // Crisp brisk military march (below RunCap=55, zero sprinting)
    private const float MinBriskMarchSpeed = 30f;     // Floor so heavy armor / carriers keep moving briskly (> Walk)
    private const float ExpeditionHoldBackSpeed = 24f;// Steady walk pace while lead platoon waits for trailing platoons
    private const float LimpCarryLegFactor = 0.72f;   // Carry conscious allies whose legs are below 72% speed
    private const float HealthyCarrierLegFactor = 0.85f;
    private const float SquadStretchLimit = 18f;      // Slow vanguard if > 18u ahead of squad rear
    private const float SquadCatchUpLag = 15f;        // Mild catch-up boost if > 15u behind squad leader
    private const float ExpeditionStretchLimit = 45f; // Slow lead platoon if > 45u ahead of rear-most platoon
    private const float ExpeditionMaxSyncGap = 450f;  // Ignore a rear platoon stuck >450u behind so main army never stalls forever

    private readonly EcosystemLogger _logger;

    // Resolved once at WorldReady from live PopulationData (never hashed)
    private readonly Dictionary<string, int> _factionToIndex = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _factionToMilitaryTemplate = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _townToSiteIndex = new(StringComparer.Ordinal);

    // Live tracked war platoons & per-defender unconscious timers (runtime only, never hashed)
    private readonly List<TrackedArmy> _trackedArmies = new(MaxActiveWarPlatoons);
    private readonly Dictionary<CharacterId, double> _unconsciousSinceSeconds = new();
    private readonly List<MedicalEvent> _scratchMedicalEvents = new(8);
    private readonly Dictionary<(string Attacker, string Town), float> _expeditionRearDist = new();
    private readonly List<CharacterId> _scratchNeedsCarry = new(16);
    private readonly List<CharacterId> _scratchNeedsAid = new(8);
    private readonly HashSet<CharacterId> _scratchAssignedCarriers = new();
    private readonly HashSet<CharacterId> _scratchBeingPickedUp = new();
    private long _lastProcessedEventSeq;
    private bool _indexed;

    private sealed class TrackedArmy
    {
        public int PlatoonId { get; set; }
        public string Tag { get; init; } = string.Empty;
        public string AttackerFactionId { get; init; } = string.Empty;
        public string AttackerName { get; init; } = string.Empty;
        public string TargetTownId { get; init; } = string.Empty;
        public string TargetTownName { get; init; } = string.Empty;
        public Vector3 OriginPos { get; init; }
        public Vector3 TargetPos { get; init; }
        public double MarchDistance { get; init; }
        public bool ReachedCity { get; set; }
        public int AssaultChecksIn3D { get; set; }
        public int SteerTickCount { get; set; }
    }

    public PhysicalCampaignBridge(EcosystemLogger logger)
    {
        _logger = logger;
    }

    public bool HasActiveArmies => _trackedArmies.Count > 0;

    public void InitializeFromWorld(World world, StrategicWorldState state)
    {
        _factionToIndex.Clear();
        _factionToMilitaryTemplate.Clear();
        _townToSiteIndex.Clear();
        _trackedArmies.Clear();
        _unconsciousSinceSeconds.Clear();
        _indexed = false;

        var pop = world.SystemOf<PopulationSystem>();
        if (pop is null) return;

        var data = pop.Data;

        // 1. Match Layer 1 factions to live Meitou FactionData indices & military squad templates
        for (int fIdx = 0; fIdx < data.Factions.Count; fIdx++)
        {
            var fac = data.Factions[fIdx];
            string canonical = MatchCanonicalFactionId(fac.BaseName) ?? MatchCanonicalFactionId(fac.Name) ?? "";
            if (string.IsNullOrEmpty(canonical)) continue;

            if (!_factionToIndex.ContainsKey(canonical))
            {
                _factionToIndex[canonical] = fIdx;
            }

            if (!_factionToMilitaryTemplate.ContainsKey(canonical))
            {
                string? tpl = PickMilitaryTemplate(fac, data.Db);
                if (!string.IsNullOrEmpty(tpl))
                {
                    _factionToMilitaryTemplate[canonical] = tpl;
                }
            }
        }

        // 2. Match Layer 1 towns to live Meitou TownSite indices
        var towns = state.GetTownsSpan();
        for (int sIdx = 0; sIdx < data.Sites.Count; sIdx++)
        {
            var site = data.Sites[sIdx];
            string normName = ItemCategoryMapper.NormalizeTownKey(site.Record.Name);
            string normId = ItemCategoryMapper.NormalizeTownKey(site.Record.Id);

            for (int t = 0; t < towns.Length; t++)
            {
                var town = towns[t];
                if (_townToSiteIndex.ContainsKey(town.TownId)) continue;

                string targetKey = ItemCategoryMapper.NormalizeTownKey(town.Name);
                if (string.Equals(normName, targetKey, StringComparison.Ordinal) ||
                    string.Equals(normId, targetKey, StringComparison.Ordinal))
                {
                    _townToSiteIndex[town.TownId] = sIdx;
                    break;
                }
            }
        }

        // 3. Re-attach any mod-spawned war platoons restored from a save
        foreach (var p in world.Platoons.All)
        {
            if (p.Dead || !p.ModTags.TryGetValue(ModId, out var tag)) continue;
            if (!tag.StartsWith("war:", StringComparison.Ordinal)) continue;

            var parts = tag.Split(':');
            if (parts.Length < 3) continue;

            string atkId = parts[1];
            string tgtTownId = parts[2];
            if (!state.Towns.TryGetValue(tgtTownId, out var tgtTown)) continue;
            string atkName = state.Factions.TryGetValue(atkId, out var atkFac) ? atkFac.Name : atkId;

            Vector3 targetPos = ResolveTownPosition3D(pop, tgtTown);
            PopulationSystem.HoldPlatoon(world, p.Id, ModId, held: true);
            PopulationSystem.SendPlatoon(world, p.Id, ModId, new Vector2(targetPos.X, targetPos.Z));

            _trackedArmies.Add(new TrackedArmy
            {
                PlatoonId = p.Id,
                Tag = tag,
                AttackerFactionId = atkId,
                AttackerName = atkName,
                TargetTownId = tgtTownId,
                TargetTownName = tgtTown.Name,
                TargetPos = targetPos,
                MarchDistance = 15000.0,
                ReachedCity = false
            });
        }

        _lastProcessedEventSeq = state.RecentEvents.Count > 0
            ? state.RecentEvents[^1].Sequence
            : 0;
        _indexed = true;

        if (_logger.IsEnabled(LogSegment.Bridge, LogLevel.Info))
        {
            _logger.Info(state.StrategicTick, LogSegment.Bridge, "PhysicalBridge.Init",
                $"Mapped {_factionToIndex.Count} factions ({_factionToMilitaryTemplate.Count} military templates), {_townToSiteIndex.Count} town sites, {_trackedArmies.Count} restored war platoons.");
        }
    }

    /// <summary>
    /// Called on SlowWorld (serial phase).
    /// - Off-screen platoons march via HoldPlatoon + SendPlatoon along Kenshi's road network.
    /// - ONLY when an army physically ARRIVES at the enemy city does siege combat happen:
    ///   * Loaded in 3D: soldiers actively fight real defending guards; city ONLY falls if attackers survive and 0 defenders remain!
    ///   * Unloaded (off-screen): resolves ONE siege clash upon arrival and spends that assault wave, so major cities
    ///     require multiple armies physically marching across the map and surviving the road.
    /// - If a marching army dies on the road, the assault FAILS and the target city takes 0 damage!
    /// </summary>
    public bool Tick(World world, StrategicWorldState state, bool processEvents)
    {
        if (!_indexed) return false;
        var pop = world.SystemOf<PopulationSystem>();
        if (pop is null) return false;

        bool changed = false;

        // Clear siege flags; only towns with an army physically at their gates are under siege!
        var allTowns = state.GetTownsSpan();
        for (int i = 0; i < allTowns.Length; i++)
        {
            allTowns[i].IsUnderSiege = false;
        }

        // Precompute rear-most loaded platoon distance per expedition so multi-platoon armies march as ONE cohesive column
        _expeditionRearDist.Clear();
        for (int i = 0; i < _trackedArmies.Count; i++)
        {
            var a = _trackedArmies[i];
            var p = world.Platoons.Find(a.PlatoonId);
            if (p is null || p.Dead || p.State != PlatoonState.Loaded) continue;
            if (!TryGetLiveSquadPosition(world, p, out var lp)) continue;

            float d = MathF.Sqrt((lp.X - a.TargetPos.X) * (lp.X - a.TargetPos.X) + (lp.Z - a.TargetPos.Z) * (lp.Z - a.TargetPos.Z));
            var key = (a.AttackerFactionId, a.TargetTownId);
            if (!_expeditionRearDist.TryGetValue(key, out float existing) || d > existing)
            {
                _expeditionRearDist[key] = d;
            }
        }

        // 1. Steer existing tracked war platoons (both off-screen and loaded 3D!)
        for (int i = _trackedArmies.Count - 1; i >= 0; i--)
        {
            var army = _trackedArmies[i];
            var platoon = world.Platoons.Find(army.PlatoonId);
            if (platoon is null || platoon.Dead)
            {
                if (_logger.IsEnabled(LogSegment.Bridge, LogLevel.Info))
                {
                    _logger.Info(state.StrategicTick, LogSegment.Bridge, "PhysicalArmy.Ended",
                        $"{army.AttackerName} war party (platoon #{army.PlatoonId}) toward {army.TargetTownName} was defeated/lost before conquering (reason={(platoon is null ? "Despawned/Missing" : "Defeated/Dead")})");
                }
                _trackedArmies.RemoveAt(i);
                changed = true;
                continue;
            }

            if (!state.Towns.TryGetValue(army.TargetTownId, out var targetTown) || targetTown.IsRazed)
            {
                PopulationSystem.HoldPlatoon(world, platoon.Id, ModId, held: false);
                _trackedArmies.RemoveAt(i);
                changed = true;
                continue;
            }

            // If attacker already owns this town (or peace was signed), release the platoon
            if (string.Equals(targetTown.OwnerFactionId, army.AttackerFactionId, StringComparison.Ordinal) ||
                !state.Factions.TryGetValue(army.AttackerFactionId, out var atkFac) ||
                atkFac.IsEradicated ||
                !atkFac.IsAtWarWith(targetTown.OwnerFactionId))
            {
                PopulationSystem.HoldPlatoon(world, platoon.Id, ModId, held: false);
                _trackedArmies.RemoveAt(i);
                changed = true;
                continue;
            }

            int defenderFacIdx = _factionToIndex.TryGetValue(targetTown.OwnerFactionId, out int dfi) ? dfi : -1;

            float posX = platoon.Position.X;
            float posZ = platoon.Position.Y;
            if (platoon.State == PlatoonState.Loaded && TryGetLiveSquadPosition(world, platoon, out var livePos))
            {
                posX = livePos.X;
                posZ = livePos.Z;
            }

            float dx = posX - army.TargetPos.X;
            float dz = posZ - army.TargetPos.Z;
            float distToTarget = MathF.Sqrt(dx * dx + dz * dz);
            bool nearCity = platoon.ModArrived || (dx * dx + dz * dz) <= ArrivalRadiusSq;

            if (nearCity)
            {
                targetTown.IsUnderSiege = true;
                if (!army.ReachedCity)
                {
                    army.ReachedCity = true;
                    changed = true;
                    if (_logger.IsEnabled(LogSegment.Bridge, LogLevel.Info))
                    {
                        _logger.Info(state.StrategicTick, LogSegment.Bridge, "PhysicalArmy.Arrived",
                            $"{army.AttackerName} war party (platoon #{platoon.Id}) physically arrived at {army.TargetTownName} gates!");
                    }
                }
            }

            if (platoon.State == PlatoonState.Loaded)
            {
                bool expeditionHoldBack = !nearCity &&
                    _expeditionRearDist.TryGetValue((army.AttackerFactionId, army.TargetTownId), out float rearDist) &&
                    (rearDist - distToTarget) > ExpeditionStretchLimit &&
                    (rearDist - distToTarget) <= ExpeditionMaxSyncGap;

                // Loaded in 3D: actively steer into combat, regroup/heal/carry downed & limping allies, execute downed enemies, and march in synchronized formation!
                var (aliveAttackers, activeDefenders) = SteerLoadedWarSquad(world, pop, platoon, army, defenderFacIdx, atkFac.Traits, nearCity, expeditionHoldBack);

                if (aliveAttackers == 0)
                {
                    // Attacking squad was wiped out or failed to instantiate on cliff -> remove & despawn ghost platoon immediately!
                    pop.DespawnPlatoon(world, platoon.Id);
                    _trackedArmies.RemoveAt(i);
                    changed = true;
                    continue;
                }

                if (nearCity)
                {
                    army.AssaultChecksIn3D++;
                    // Require at least 3 checks at the city gates so town guards are definitely loaded,
                    // and conquer once 0 active defenders remain (unconscious > 100s or fleeing defenders no longer hold the city!)
                    if (army.AssaultChecksIn3D >= 3 && activeDefenders == 0 &&
                        state.Factions.TryGetValue(targetTown.OwnerFactionId, out var defFac))
                    {
                        bool raze = atkFac.HasTrait(FactionTraits.MinorBandit) || atkFac.HasTrait(FactionTraits.Criminal);
                        LivingEcosystem.Core.Systems.WarEngine.ConquerTown(
                            state, atkFac, defFac, targetTown,
                            raze ? ConquestOutcome.Razed : ConquestOutcome.Annexed,
                            _logger);
                        if (raze)
                        {
                            TryRazeTownBuildings(world, pop, state, targetTown.TownId);
                        }
                        PopulationSystem.HoldPlatoon(world, platoon.Id, ModId, held: false);
                        _trackedArmies.RemoveAt(i);
                        changed = true;
                    }
                }
            }
            else if (nearCity)
            {
                // Unloaded (off-screen) arrival: the army physically marched all the way across the map and reached the gates!
                // Resolve ONE siege clash for this arriving army, then consume this assault wave.
                if (state.Factions.TryGetValue(targetTown.OwnerFactionId, out var defFac))
                {
                    LivingEcosystem.Core.Systems.WarEngine.ResolveTownBattle(
                        state, atkFac, defFac, targetTown, army.MarchDistance,
                        counter: (ulong)platoon.Id, preferRaze: false, logger: _logger);
                }

                pop.DespawnPlatoon(world, platoon.Id);
                _trackedArmies.RemoveAt(i);
                changed = true;
            }
            else if (!platoon.Held || !platoon.ModGoal.HasValue)
            {
                // Off-screen marching along roads toward target town
                PopulationSystem.HoldPlatoon(world, platoon.Id, ModId, held: true);
                PopulationSystem.SendPlatoon(world, platoon.Id, ModId, new Vector2(army.TargetPos.X, army.TargetPos.Z));
            }
        }

        // 2. Process newly emitted Layer 1 CampaignDispatched, TownConquered & TownRazed events
        if (processEvents)
        {
            var events = state.RecentEvents;
            for (int i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                if (ev.Sequence <= _lastProcessedEventSeq) continue;
                _lastProcessedEventSeq = ev.Sequence;

                if (ev.Kind == EcosystemEventKind.CampaignDispatched)
                {
                    if (TryDispatchWarParty(world, pop, state, ev.PrimaryId, ev.SecondaryId, ev.Summary))
                    {
                        changed = true;
                    }
                }
                else if (ev.Kind == EcosystemEventKind.TownConquered)
                {
                    if (TryApplyPhysicalConquest(world, pop, state, ev.PrimaryId, ev.SecondaryId))
                    {
                        changed = true;
                    }
                }
                else if (ev.Kind == EcosystemEventKind.TownRazed)
                {
                    if (TryRazeTownBuildings(world, pop, state, ev.SecondaryId))
                    {
                        changed = true;
                    }
                }
            }
        }

        return changed || _trackedArmies.Count > 0;
    }

    private static bool TryGetLiveSquadPosition(World world, Platoon platoon, out Vector3 position)
    {
        position = default;
        if (platoon.SquadId < 0) return false;
        var squad = world.Squads.Find(platoon.SquadId);
        if (squad is null || squad.Dead || squad.Members.Count == 0) return false;

        var chars = world.Characters;
        var nextSpan = chars.Next;

        // Prefer live leader position; fallback to first living member's actual 3D position
        if (!squad.Leader.Equals(default(CharacterId)) &&
            chars.IsAlive(squad.Leader) &&
            chars.TryResolveNext(squad.Leader, out int leaderSlot) &&
            leaderSlot >= 0 && leaderSlot < nextSpan.Length)
        {
            position = nextSpan[leaderSlot].Position;
            return true;
        }

        for (int i = 0; i < squad.Members.Count; i++)
        {
            var m = squad.Members[i];
            if (chars.IsAlive(m) && chars.TryResolveNext(m, out int slot) && slot >= 0 && slot < nextSpan.Length)
            {
                position = nextSpan[slot].Position;
                return true;
            }
        }

        return false;
    }

    private (int AliveAttackers, int ActiveDefenders) SteerLoadedWarSquad(
        World world,
        PopulationSystem pop,
        Platoon platoon,
        TrackedArmy army,
        int defenderFacIdx,
        FactionTraits attackerTraits,
        bool nearCity,
        bool expeditionHoldBack)
    {
        if (platoon.SquadId < 0) return (0, 1);
        var squad = world.Squads.Find(platoon.SquadId);
        if (squad is null || squad.Dead || squad.Members.Count == 0) return (0, 1);

        var chars = world.Characters;
        var nextSpan = chars.Next;

        if (!TryGetLiveSquadPosition(world, platoon, out var squadPos))
        {
            return (0, 1);
        }

        // 1. Align native squad AI home/patrol with the assault target so native AI NEVER pulls them back home (fixes forward-back loop!)
        var target2D = new Vector2(army.TargetPos.X, army.TargetPos.Z);
        squad.HomeCentre = target2D;
        platoon.GoingHome = false;

        // 2. Follow Kenshi's road network from Platoon.Route if available (avoids walking straight into mountains/cliffs!)
        Vector3 moveTarget = army.TargetPos;
        if (platoon.Route is { Count: > 0 })
        {
            while (platoon.RouteStep < platoon.Route.Count - 1)
            {
                var wp = platoon.Route[platoon.RouteStep];
                float wx = wp.X - squadPos.X;
                float wz = wp.Y - squadPos.Z;
                if ((wx * wx + wz * wz) <= 180f * 180f)
                {
                    platoon.RouteStep++;
                }
                else
                {
                    break;
                }
            }

            if (platoon.RouteStep >= 0 && platoon.RouteStep < platoon.Route.Count)
            {
                var wp = platoon.Route[platoon.RouteStep];
                moveTarget = new Vector3(wp.X, squadPos.Y, wp.Y);
            }
        }

        // Clamp single-step distance to local loaded navmesh so pathfinding never fails across unloaded zones
        float toTargetX = moveTarget.X - squadPos.X;
        float toTargetZ = moveTarget.Z - squadPos.Z;
        float distSq = toTargetX * toTargetX + toTargetZ * toTargetZ;
        if (distSq > (LocalWaypointStep + 150f) * (LocalWaypointStep + 150f))
        {
            float invDist = LocalWaypointStep / MathF.Sqrt(distSq);
            moveTarget = new Vector3(
                squadPos.X + toTargetX * invDist,
                squadPos.Y,
                squadPos.Z + toTargetZ * invDist);
        }

        squad.PatrolPoint = new Vector2(moveTarget.X, moveTarget.Z);

        // 3. Find nearest CONSCIOUS defender to fight AND count active defenders still holding the city:
        //    - Conscious standing defenders count.
        //    - Unconscious defenders count for up to 100 in-game seconds; past 100s they are disregarded!
        //    - Fleeing defenders do NOT hold the city; near the city attackers may pursue/imprison/enslave them.
        //    - On the open road (not nearCity), downed enemy bodies are IGNORED so victorious armies never stall!
        double simSeconds = world.Tick * (double)world.TickSeconds;
        CharacterId nearestCombatEnemy = default;
        float bestCombatDistSq = EngageEnemyRadiusSq;
        CharacterId nearestDownedForSlaver = default;
        float bestCaptureDistSq = EngageEnemyRadiusSq;
        int activeDefendersAtCity = 0;
        const float cityDefenseRadiusSq = 280f * 280f;

        bool isSlaver = (attackerTraits & FactionTraits.Slaver) != 0;

        if (defenderFacIdx >= 0)
        {
            int hw = Math.Min(chars.HighWater, nextSpan.Length);
            for (int s = 0; s < hw; s++)
            {
                var c = chars.Cold(s);
                if (c is null || c.Faction != defenderFacIdx) continue;
                var cid = chars.IdOf(s);
                if (!chars.IsAlive(cid) || c.Medical?.Dead == true)
                {
                    _unconsciousSinceSeconds.Remove(cid);
                    continue;
                }

                // IMPORTANT: PlayingDead, Coma, and Unconscious are ALL downed (cannot be targeted by melee attack!)
                bool unconsciousOrDowned = c.Medical is { } med && (med.Unconscious || med.Coma || med.PlayingDead);
                bool fleeing = c.Fleeing;

                bool unconsciousTimedOut = false;
                if (unconsciousOrDowned)
                {
                    if (!_unconsciousSinceSeconds.TryGetValue(cid, out double since))
                    {
                        _unconsciousSinceSeconds[cid] = simSeconds;
                        since = simSeconds;
                    }
                    unconsciousTimedOut = (simSeconds - since) >= UnconsciousDisregardSeconds;
                }
                else
                {
                    _unconsciousSinceSeconds.Remove(cid);
                }

                var ePos = nextSpan[s].Position;

                float tdx = ePos.X - army.TargetPos.X;
                float tdz = ePos.Z - army.TargetPos.Z;
                bool insideCity = (tdx * tdx + tdz * tdz) <= cityDefenseRadiusSq;

                if (insideCity && !fleeing && !unconsciousTimedOut)
                {
                    activeDefendersAtCity++;
                }

                float ex = ePos.X - squadPos.X;
                float ez = ePos.Z - squadPos.Z;
                float dSq = ex * ex + ez * ez;

                if (!unconsciousOrDowned && !fleeing)
                {
                    if (dSq < bestCombatDistSq)
                    {
                        bestCombatDistSq = dSq;
                        nearestCombatEnemy = cid;
                    }
                }
                else if (dSq < bestCaptureDistSq)
                {
                    bestCaptureDistSq = dSq;
                    nearestDownedForSlaver = cid;
                }
            }
        }

        bool hasCombatEnemy = !nearestCombatEnemy.Equals(default(CharacterId));

        // Check if ANY member of this squad is currently fighting (including third-party bandits/wildlife!)
        bool anyMemberInCombat = false;
        for (int m = 0; m < squad.Members.Count; m++)
        {
            var mid = squad.Members[m];
            if (!chars.IsAlive(mid) || !chars.TryResolveNext(mid, out int mSlot)) continue;
            var mCold = chars.Cold(mSlot);
            if (mCold is not null && mCold.InCombat)
            {
                anyMemberInCombat = true;
                break;
            }
        }

        // 3b. Coup-de-grace execution: when combat ends and no standing enemies remain, execute nearby downed /
        //     playing-dead / comatose enemies (both target city faction AND hostile third-party bandits!) so nobody fakes death and stalls the army!
        if (!hasCombatEnemy && !anyMemberInCombat && !isSlaver)
        {
            var relations = pop.Data.Relations;
            int squadFac = squad.Faction;
            int hw = Math.Min(chars.HighWater, nextSpan.Length);
            for (int s = 0; s < hw; s++)
            {
                var c = chars.Cold(s);
                if (c is null || c.Faction == squadFac) continue;
                bool isTargetEnemy = (defenderFacIdx >= 0 && c.Faction == defenderFacIdx)
                    || (squadFac >= 0 && c.Faction >= 0 && relations.Get(squadFac, c.Faction) <= -25f);
                if (!isTargetEnemy) continue;

                var cid = chars.IdOf(s);
                if (!chars.IsAlive(cid) || c.Medical is null || c.Medical.Dead) continue;
                if (!(c.Medical.Unconscious || c.Medical.Coma || c.Medical.PlayingDead)) continue;

                var ePos = nextSpan[s].Position;
                float ex = ePos.X - squadPos.X;
                float ez = ePos.Z - squadPos.Z;
                if ((ex * ex + ez * ez) <= ExecuteEnemyRadiusSq)
                {
                    _scratchMedicalEvents.Clear();
                    c.Medical.Kill(_scratchMedicalEvents);
                    _unconsciousSinceSeconds.Remove(cid);
                }
            }
        }

        // 4. Scan own squad for:
        //    - Downed (Unconscious/Coma) OR severely limping conscious allies (LegFactor < 0.72) needing to be carried
        //    - Healthy squad leader & uniform brisk march speed (no sprinting, matched to slowest healthy/carrying soldier)
        //    - Elastic cohesion bounds along the march vector so vanguard never runs away from the rear!
        _scratchNeedsCarry.Clear();
        _scratchNeedsAid.Clear();
        _scratchAssignedCarriers.Clear();
        _scratchBeingPickedUp.Clear();

        var forward2D = new Vector2(moveTarget.X - squadPos.X, moveTarget.Z - squadPos.Z);
        float fwdLen = forward2D.Length();
        forward2D = fwdLen > 0.001f ? forward2D / fwdLen : new Vector2(1f, 0f);
        var right2D = new Vector2(-forward2D.Y, forward2D.X);

        CharacterId leaderId = squad.Leader;
        bool leaderValid = false;
        Vector3 leaderPos = squadPos;
        int healthyAttackers = 0;
        float slowestHealthyTopSpeed = BaseBriskMarchSpeed;
        float minMarchProgress = float.MaxValue;
        float leaderProgress = 0f;

        for (int m = 0; m < squad.Members.Count; m++)
        {
            var mid = squad.Members[m];
            if (!chars.IsAlive(mid) || !chars.TryResolveNext(mid, out int mSlot)) continue;
            var mCold = chars.Cold(mSlot);
            if (mCold is null) continue;

            // Already being carried on a comrade's shoulder: skip for marching/carrying scans
            if (!mCold.CarriedBy.Equals(default(CharacterId))) continue;

            var mm = mCold.Medical;
            bool downed = mm is not null && (mm.Unconscious || mm.Coma);
            float legFactor = mm is not null ? Speed.LegFactor(mm) : 1f;
            bool severelyLimping = !downed && legFactor < LimpCarryLegFactor && mCold.Carrying.Equals(default(CharacterId));

            if (downed)
            {
                _scratchNeedsAid.Add(mid);
                _scratchNeedsCarry.Add(mid);
                continue;
            }

            if (severelyLimping)
            {
                _scratchNeedsCarry.Add(mid);
            }

            healthyAttackers++;

            // Track carriers already walking over to lift a comrade so we never interrupt their Pickup order
            if (!mCold.CarryTarget.Equals(default(CharacterId)) && mCold.Carrying.Equals(default(CharacterId)))
            {
                _scratchAssignedCarriers.Add(mid);
                _scratchBeingPickedUp.Add(mCold.CarryTarget);
            }

            // Pick/validate a healthy non-limping squad leader
            if (!severelyLimping && mid.Equals(leaderId))
            {
                leaderValid = true;
                leaderPos = nextSpan[mSlot].Position;
            }

            if (!severelyLimping)
            {
                float memberTop = mCold.MoverTopSpeed ?? mCold.TopSpeedNow ?? BaseBriskMarchSpeed;
                if (memberTop >= 15f && memberTop < slowestHealthyTopSpeed)
                {
                    slowestHealthyTopSpeed = memberTop;
                }

                var mPos = nextSpan[mSlot].Position;
                float prog = (mPos.X - squadPos.X) * forward2D.X + (mPos.Z - squadPos.Z) * forward2D.Y;
                if (prog < minMarchProgress) minMarchProgress = prog;
            }
        }

        // Promote a healthy, non-limping member to squad leader if current leader is dead/downed/limping
        if (!leaderValid)
        {
            leaderId = default;
            for (int m = 0; m < squad.Members.Count; m++)
            {
                var mid = squad.Members[m];
                if (!chars.IsAlive(mid) || !chars.TryResolveNext(mid, out int mSlot)) continue;
                var mCold = chars.Cold(mSlot);
                if (mCold is null || !mCold.CarriedBy.Equals(default(CharacterId))) continue;
                if (mCold.Medical is { } mm && (mm.Unconscious || mm.Coma || Speed.LegFactor(mm) < LimpCarryLegFactor)) continue;
                leaderId = mid;
                leaderPos = nextSpan[mSlot].Position;
                squad.Leader = leaderId;
                leaderValid = true;
                break;
            }
        }

        if (leaderValid)
        {
            leaderProgress = (leaderPos.X - squadPos.X) * forward2D.X + (leaderPos.Z - squadPos.Z) * forward2D.Y;
        }
        if (minMarchProgress == float.MaxValue) minMarchProgress = leaderProgress;

        float squadMarchPace = Math.Clamp(slowestHealthyTopSpeed, MinBriskMarchSpeed, BaseBriskMarchSpeed);

        // Configure squad formation & gait
        if (hasCombatEnemy)
        {
            squad.ForceSpeed = Squad.NoForceSpeed;
        }
        else
        {
            squad.Shape = FormationShape.Column;
            squad.LeaderAhead = true;
            squad.FormationGap = 2.4f;
            squad.ForceSpeed = (byte)MoveSpeed.Jog;
        }

        // 4b. When out of combat, assign healthy unencumbered soldiers to pick up downed OR severely limping allies
        if (!hasCombatEnemy && _scratchNeedsCarry.Count > 0)
        {
            for (int n = 0; n < _scratchNeedsCarry.Count; n++)
            {
                var injuredId = _scratchNeedsCarry[n];
                if (_scratchBeingPickedUp.Contains(injuredId)) continue;
                if (!chars.TryResolveNext(injuredId, out int injSlot)) continue;
                var injCold = chars.Cold(injSlot);
                if (injCold is null || !injCold.CarriedBy.Equals(default(CharacterId))) continue;

                // Find an available healthy, non-carrying squadmate (prefer non-leader so column head stays steady)
                CharacterId bestCarrier = default;
                for (int pass = 0; pass < 2 && bestCarrier.Equals(default(CharacterId)); pass++)
                {
                    for (int m = 0; m < squad.Members.Count; m++)
                    {
                        var cid = squad.Members[m];
                        if (cid.Equals(injuredId) || _scratchAssignedCarriers.Contains(cid)) continue;
                        if (pass == 0 && cid.Equals(leaderId)) continue;
                        if (!chars.IsAlive(cid) || !chars.TryResolveNext(cid, out int cSlot)) continue;
                        var cCold = chars.Cold(cSlot);
                        if (cCold is null || cCold.InCombat) continue;
                        if (!cCold.CarriedBy.Equals(default(CharacterId)) || !cCold.Carrying.Equals(default(CharacterId))) continue;
                        if (cCold.Medical is { } cm && (cm.Unconscious || cm.Coma || Speed.LegFactor(cm) < HealthyCarrierLegFactor)) continue;
                        if (!CarrySystem.CanBeLifted(world, injCold, cCold)) continue;

                        bestCarrier = cid;
                        break;
                    }
                }

                if (!bestCarrier.Equals(default(CharacterId)))
                {
                    _scratchAssignedCarriers.Add(bestCarrier);
                    _scratchBeingPickedUp.Add(injuredId);
                    world.GiveOrder(bestCarrier, TaskType.Pickup, target: injuredId, queued: false);
                }
            }
        }

        bool hasDownedForSlaver = isSlaver && !nearestDownedForSlaver.Equals(default(CharacterId));
        int aliveAttackers = 0;
        army.SteerTickCount++;
        bool periodicRefresh = (army.SteerTickCount % 2) == 1;
        int aidAssigned = 0;
        int prisonerEscortAssigned = 0;
        const int maxEscortGuards = 2;
        int columnIndex = 0;

        // 5. Priority:
        //    - Combat: remove march speed cap, restore full combat sprint speed, attack together
        //    - Post-battle: bandage downed allies, carry downed & limping allies, slavers shackle prisoners
        //    - Synchronized Brisk March: everyone matches MoveSpeed.Jog + SpeedCaps("le_march"),
        //      leader advances along Kenshi's road network, squadmates follow in tight Column formation!
        for (int m = 0; m < squad.Members.Count; m++)
        {
            var memberId = squad.Members[m];
            if (!chars.IsAlive(memberId) || !chars.TryResolveNext(memberId, out int slot)) continue;
            aliveAttackers++;

            var cold = chars.Cold(slot);
            if (cold is null || !cold.CarriedBy.Equals(default(CharacterId))) continue;
            if (cold.Medical is { } cm && (cm.Unconscious || cm.Coma)) continue;

            if (hasCombatEnemy)
            {
                // Restore full sprint/combat speed immediately when target-faction enemies are in range
                cold.SpeedCaps.Remove(MarchSpeedCapKey);
                cold.ModeOverride = null;
                cold.RunSpeed = (byte)MoveSpeed.Run;

                if (!cold.InCombat)
                {
                    world.GiveOrder(memberId, TaskType.UnprovokedFocusedMeleeAttack, target: nearestCombatEnemy, queued: false);
                }
                continue;
            }

            if (cold.InCombat || anyMemberInCombat)
            {
                // Squad is actively fighting (e.g., road bandits): remove march cap so everyone fights together instead of half marching away!
                cold.SpeedCaps.Remove(MarchSpeedCapKey);
                cold.ModeOverride = null;
                cold.RunSpeed = (byte)MoveSpeed.Run;
                continue;
            }

            // If this member is actively walking over to pick up an injured ally, let them finish lifting at brisk pace
            if (_scratchAssignedCarriers.Contains(memberId))
            {
                cold.RunSpeed = (byte)MoveSpeed.Jog;
                cold.ModeOverride = (byte)MoveSpeed.Jog;
                cold.SpeedCaps.Set(MarchSpeedCapKey, BaseBriskMarchSpeed);
                continue;
            }

            // If this limping ally is waiting to be picked up by a comrade, slow down to a gentle walk so the carrier reaches them immediately
            if (_scratchBeingPickedUp.Contains(memberId))
            {
                cold.RunSpeed = (byte)MoveSpeed.Walk;
                cold.ModeOverride = (byte)MoveSpeed.Walk;
                cold.SpeedCaps.Set(MarchSpeedCapKey, 12f);
                continue;
            }

            // Synchronized brisk march speed in real Kenshi units/sec (Crawl=5, Walk~22, Jog/RunCap=55, Sprint=70-120)
            var mPos = nextSpan[slot].Position;
            float prog = (mPos.X - squadPos.X) * forward2D.X + (mPos.Z - squadPos.Z) * forward2D.Y;
            float memberPace = squadMarchPace;

            if (expeditionHoldBack)
            {
                // Lead platoon walks steadily while trailing platoons of the same army catch up
                memberPace = MathF.Min(memberPace, ExpeditionHoldBackSpeed);
            }
            else if ((prog - minMarchProgress) > SquadStretchLimit)
            {
                // Front of the squad slows smoothly to brisk walk so stragglers close ranks
                memberPace = MathF.Max(22f, memberPace * 0.65f);
            }
            else if (leaderValid && (leaderProgress - prog) > SquadCatchUpLag)
            {
                // Stragglers who just finished bandaging/picking up briskly catch back up into column
                memberPace = MathF.Min(memberPace * 1.25f, 62f);
            }

            cold.RunSpeed = (byte)MoveSpeed.Jog;
            cold.ModeOverride = (byte)MoveSpeed.Jog;
            cold.SpeedCaps.Set(MarchSpeedCapKey, memberPace);

            if (!periodicRefresh) continue;

            if (aidAssigned < _scratchNeedsAid.Count && aidAssigned < 2 && !memberId.Equals(leaderId))
            {
                world.GiveOrder(memberId, TaskType.FirstAidOrder, target: _scratchNeedsAid[aidAssigned], queued: false);
                aidAssigned++;
            }
            else if (hasDownedForSlaver && prisonerEscortAssigned < maxEscortGuards && !memberId.Equals(leaderId) && (nearCity || healthyAttackers >= 6))
            {
                prisonerEscortAssigned++;
                world.GiveOrder(memberId, TaskType.CaptureNewSlaves, target: nearestDownedForSlaver, queued: false);
            }
            else if (!leaderValid || memberId.Equals(leaderId))
            {
                world.GiveOrder(memberId, TaskType.MoveCusOrdered, point: moveTarget, queued: false);
            }
            else
            {
                // March in tight 2-abreast military column slots toward moveTarget at synchronized SpeedCaps pace
                // (avoids FollowPlayerOrder huddling/freezing when the leader pauses!)
                int rank = (columnIndex / 2) + 1;
                float side = (columnIndex % 2 == 0 ? -1f : 1f) * 1.8f;
                float back = rank * 2.6f;
                var slotTarget = new Vector3(
                    moveTarget.X - forward2D.X * back + right2D.X * side,
                    moveTarget.Y,
                    moveTarget.Z - forward2D.Y * back + right2D.Y * side);
                world.GiveOrder(memberId, TaskType.MoveCusOrdered, point: slotTarget, queued: false);
                columnIndex++;
            }
        }

        return (aliveAttackers, activeDefendersAtCity);
    }

    public IReadOnlyList<MarchingArmyView> BuildArmyViews(World world)
    {
        if (_trackedArmies.Count == 0) return Array.Empty<MarchingArmyView>();

        var views = new List<MarchingArmyView>(_trackedArmies.Count);
        for (int i = 0; i < _trackedArmies.Count; i++)
        {
            var army = _trackedArmies[i];
            var p = world.Platoons.Find(army.PlatoonId);
            if (p is null || p.Dead) continue;

            float x = p.Position.X;
            float z = p.Position.Y;
            if (p.State == PlatoonState.Loaded && TryGetLiveSquadPosition(world, p, out var livePos))
            {
                x = livePos.X;
                z = livePos.Z;
            }

            views.Add(new MarchingArmyView(
                p.Id,
                army.AttackerFactionId,
                army.AttackerName,
                army.TargetTownId,
                army.TargetTownName,
                x,
                z,
                army.ReachedCity));
        }
        return views;
    }

    private bool TryDispatchWarParty(
        World world,
        PopulationSystem pop,
        StrategicWorldState state,
        string attackerId,
        string targetTownId,
        string dispatchSummary = "")
    {
        if (_trackedArmies.Count >= MaxActiveWarPlatoons) return false;
        if (!_factionToIndex.TryGetValue(attackerId, out int factionIdx)) return false;
        if (!_factionToMilitaryTemplate.TryGetValue(attackerId, out var templateId)) return false;
        if (!state.Towns.TryGetValue(targetTownId, out var targetTown)) return false;

        // Avoid duplicating an army already marching from the same attacker to the same town
        string baseTag = $"war:{attackerId}:{targetTownId}";
        for (int i = 0; i < _trackedArmies.Count; i++)
        {
            if (_trackedArmies[i].Tag.StartsWith(baseTag, StringComparison.Ordinal))
                return false;
        }

        var originTown = FindNearestOwnedTown(state, attackerId, targetTown.X, targetTown.Z);
        if (originTown is null) return false;

        int requestedSoldiers = ParseDispatchedSize(dispatchSummary, fallback: 14);
        int homeSite = _townToSiteIndex.TryGetValue(originTown.TownId, out int s) ? s : -1;
        var originPos3D = ResolveTownPosition3D(pop, originTown);
        var originPos2D = new Vector2(originPos3D.X, originPos3D.Z);
        var targetPos3D = ResolveTownPosition3D(pop, targetTown);
        var targetPos2D = new Vector2(targetPos3D.X, targetPos3D.Z);
        double marchDist = Vector2.Distance(originPos2D, targetPos2D);
        string atkName = state.Factions.TryGetValue(attackerId, out var atkFac) ? atkFac.Name : attackerId;

        int spawnedTotal = 0;
        int platoonWave = 0;

        try
        {
            while (spawnedTotal < requestedSoldiers &&
                   platoonWave < MaxPlatoonsPerExpedition &&
                   _trackedArmies.Count < MaxActiveWarPlatoons)
            {
                int remaining = requestedSoldiers - spawnedTotal;
                int cap = Math.Min(remaining, MaxSoldiersPerPlatoon);
                int platoonId = pop.SpawnPlatoon(
                    world,
                    factionIdx,
                    templateId,
                    homeSite,
                    originPos2D,
                    minRadius: 80f,
                    maxRadius: 240f,
                    money: 500,
                    maxMembers: cap);

                if (platoonId < 0) break;

                platoonWave++;
                string tag = platoonWave == 1 ? baseTag : $"{baseTag}:w{platoonWave}";
                var platoon = world.Platoons.Find(platoonId);
                if (platoon is not null)
                {
                    platoon.ModTags[ModId] = tag;
                }

                PopulationSystem.HoldPlatoon(world, platoonId, ModId, held: true);
                PopulationSystem.SendPlatoon(world, platoonId, ModId, targetPos2D);

                _trackedArmies.Add(new TrackedArmy
                {
                    PlatoonId = platoonId,
                    Tag = tag,
                    AttackerFactionId = attackerId,
                    AttackerName = atkName,
                    TargetTownId = targetTownId,
                    TargetTownName = targetTown.Name,
                    OriginPos = originPos3D,
                    TargetPos = targetPos3D,
                    MarchDistance = marchDist,
                    ReachedCity = false
                });

                int actualSize = Math.Max(1, platoon?.Size ?? cap);
                spawnedTotal += actualSize;
            }

            if (spawnedTotal > 0 && _logger.IsEnabled(LogSegment.Bridge, LogLevel.Info))
            {
                _logger.Info(state.StrategicTick, LogSegment.Bridge, "PhysicalArmy.Dispatched",
                    $"Spawned physical {atkName} army ({spawnedTotal}/{requestedSoldiers} soldiers across {platoonWave} platoon(s), template={templateId}) from {originTown.Name} -> {targetTown.Name}!");
            }
            return spawnedTotal > 0;
        }
        catch (Exception ex)
        {
            _logger.Error(state.StrategicTick, LogSegment.Bridge, "PhysicalArmy.Dispatched",
                $"Failed spawning physical war party for {attackerId} -> {targetTownId}", ex);
            return spawnedTotal > 0;
        }
    }

    private static int ParseDispatchedSize(string summary, int fallback)
    {
        if (string.IsNullOrEmpty(summary)) return fallback;
        int idx = summary.IndexOf("[Size=", StringComparison.Ordinal);
        if (idx < 0) return fallback;
        idx += "[Size=".Length;
        int end = summary.IndexOf(']', idx);
        if (end <= idx) return fallback;
        return int.TryParse(summary.AsSpan(idx, end - idx), out int parsed)
            ? Math.Clamp(parsed, 15, 80)
            : fallback;
    }

    private bool TryApplyPhysicalConquest(
        World world,
        PopulationSystem pop,
        StrategicWorldState state,
        string winnerFactionId,
        string townId)
    {
        if (!_townToSiteIndex.TryGetValue(townId, out int siteIdx)) return false;
        if (!_factionToIndex.TryGetValue(winnerFactionId, out int winnerFacIdx)) return false;

        try
        {
            var site = pop.Data.Sites[siteIdx];
            var winnerFac = pop.Data.Factions[winnerFacIdx];

            string? matchingOverrideId = null;
            var overrides = site.Record.OverrideTown;
            if (overrides is not null && overrides.Count > 0)
            {
                var allTowns = TownData.LoadAll(pop.Data.Db);
                for (int i = 0; i < overrides.Count; i++)
                {
                    string ovId = overrides[i].Id;
                    for (int j = 0; j < allTowns.Count; j++)
                    {
                        if (string.Equals(allTowns[j].Id, ovId, StringComparison.Ordinal) &&
                            string.Equals(allTowns[j].Faction, winnerFac.Id, StringComparison.Ordinal))
                        {
                            matchingOverrideId = ovId;
                            break;
                        }
                    }
                    if (matchingOverrideId is not null) break;
                }
            }

            bool switched = false;
            if (matchingOverrideId is not null)
            {
                switched = pop.ApplyTownVersion(world, siteIdx, matchingOverrideId);
            }

            if (_logger.IsEnabled(LogSegment.Bridge, LogLevel.Info))
            {
                _logger.Info(state.StrategicTick, LogSegment.Bridge, "PhysicalConquest",
                    $"Conquest of {site.Record.Name} by {winnerFac.Name}: Override={matchingOverrideId ?? "none"}, Applied={switched}");
            }

            return switched;
        }
        catch (Exception ex)
        {
            _logger.Error(state.StrategicTick, LogSegment.Bridge, "PhysicalConquest",
                $"Failed applying physical conquest for {townId} -> {winnerFactionId}", ex);
            return false;
        }
    }

    /// <summary>
    /// Physically ruins buildings in a razed town (World.Fixtures.SetRuined), intentionally sparing 1-2
    /// surviving buildings (preferring a Bar first, then a Shop — just like The Hub!).
    /// </summary>
    private bool TryRazeTownBuildings(
        World world,
        PopulationSystem pop,
        StrategicWorldState state,
        string townId)
    {
        if (!_townToSiteIndex.TryGetValue(townId, out int siteIdx)) return false;
        if (siteIdx < 0 || siteIdx >= pop.Data.Sites.Count) return false;

        try
        {
            var site = pop.Data.Sites[siteIdx];
            var buildings = site.Buildings;
            if (buildings is null || buildings.Count == 0) return false;

            // Pick up to 2 survivor buildings (1st priority: Bar/Tavern, 2nd priority: Shop or intact house)
            string? sparedBarKey = null;
            string? sparedShopKey = null;
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                if (b.Destroyed || b.IsWall || b.IsGate || string.IsNullOrEmpty(b.Key)) continue;
                if (sparedBarKey is null && b.IsBar)
                {
                    sparedBarKey = b.Key;
                }
                else if (sparedShopKey is null && b.IsShop && b.Key != sparedBarKey)
                {
                    sparedShopKey = b.Key;
                }
            }

            // Fallback: if the town had no bar/shop, spare 1 intact house
            if (sparedBarKey is null && sparedShopKey is null)
            {
                for (int i = 0; i < buildings.Count; i++)
                {
                    var b = buildings[i];
                    if (!b.Destroyed && !b.IsWall && !b.IsGate && b.CanHouse && !string.IsNullOrEmpty(b.Key))
                    {
                        sparedBarKey = b.Key;
                        break;
                    }
                }
            }

            int ruinedCount = 0;
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                if (string.IsNullOrEmpty(b.Key)) continue;
                if (string.Equals(b.Key, sparedBarKey, StringComparison.Ordinal) ||
                    string.Equals(b.Key, sparedShopKey, StringComparison.Ordinal))
                {
                    continue;
                }

                if (world.Fixtures.CanRuin(world, b.Key) && world.Fixtures.SetRuined(world, b.Key, destroyed: true))
                {
                    ruinedCount++;
                }
            }

            if (_logger.IsEnabled(LogSegment.Bridge, LogLevel.Warning))
            {
                _logger.Warn(state.StrategicTick, LogSegment.Bridge, "PhysicalRaze",
                    $"Physically razed {site.Record.Name}: {ruinedCount} buildings turned to ruins (spared Bar='{sparedBarKey ?? "none"}', Shop='{sparedShopKey ?? "none"}').");
            }
            return ruinedCount > 0;
        }
        catch (Exception ex)
        {
            _logger.Error(state.StrategicTick, LogSegment.Bridge, "PhysicalRaze",
                $"Failed physically razing buildings in {townId}", ex);
            return false;
        }
    }

    private Vector3 ResolveTownPosition3D(PopulationSystem pop, TownState town)
    {
        if (_townToSiteIndex.TryGetValue(town.TownId, out int siteIdx) &&
            siteIdx >= 0 && siteIdx < pop.Data.Sites.Count)
        {
            return pop.Data.Sites[siteIdx].Position;
        }
        return new Vector3(town.X, 0f, town.Z);
    }

    private static TownState? FindNearestOwnedTown(StrategicWorldState state, string factionId, float x, float z)
    {
        var towns = state.GetTownsSpan();
        TownState? best = null;
        double bestDistSq = double.MaxValue;

        for (int i = 0; i < towns.Length; i++)
        {
            var t = towns[i];
            if (t.IsRazed || !string.Equals(t.OwnerFactionId, factionId, StringComparison.Ordinal)) continue;
            double dx = t.X - x;
            double dz = t.Z - z;
            double dSq = dx * dx + dz * dz;
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                best = t;
            }
        }
        return best;
    }

    private static string? PickMilitaryTemplate(FactionData fac, Meitou.Data.GameDatabase db)
    {
        // IMPORTANT: Inspect real SquadTemplate data via SquadTemplate.From(rec) so we NEVER pick:
        // - Unique NPC squads (IsUnique == true, which vanish when already claimed)
        // - Traders/shopkeepers (IsTrader || HasShop)
        // - 1-person scouts or lone messengers (prefer real multi-soldier RoamingMilitary patrols!)
        string? bestId = null;
        int bestScore = int.MinValue;

        void EvaluateList(IReadOnlyList<RecordLink>? links, int baseBonus)
        {
            if (links is null) return;
            for (int i = 0; i < links.Count; i++)
            {
                string id = links[i].Id;
                if (string.IsNullOrEmpty(id)) continue;
                if (!db.Records.TryGetValue(id, out var rec)) continue;

                var tpl = SquadTemplate.From(rec);
                if (tpl.IsUnique || tpl.IsTrader || tpl.HasShop) continue;

                string lower = (tpl.Name ?? id).ToLowerInvariant();
                if (lower.Contains("caravan") || lower.Contains("trader") || lower.Contains("shop") ||
                    lower.Contains("slave") || lower.Contains("prisoner") || lower.Contains("refugee") ||
                    lower.Contains("bar") || lower.Contains("civilian") || lower.Contains("farmer") ||
                    lower.Contains("peasant") || lower.Contains("tax") || lower.Contains("prayer"))
                {
                    continue;
                }

                // Estimate real soldier count from template definition
                int expectedMembers = tpl.Leader.HasValue ? 1 : 0;
                for (int s = 0; s < tpl.Squad.Count; s++)
                {
                    expectedMembers += Math.Max(1, tpl.Squad[s].V0);
                }
                for (int s = 0; s < tpl.Squad2.Count; s++)
                {
                    expectedMembers += Math.Max(1, tpl.Squad2[s].V0);
                }
                expectedMembers += Math.Max(0, tpl.NumRandomChars);

                // Skip 1-person lone scouts if multi-soldier squads exist
                if (expectedMembers <= 1) continue;

                int score = baseBonus + Math.Min(expectedMembers, 16) * 15;
                if (tpl.RoamingMilitary) score += 80;
                if (lower.Contains("patrol")) score += 45;
                if (lower.Contains("paladin") || lower.Contains("samurai") || lower.Contains("hundred") ||
                    lower.Contains("warrior") || lower.Contains("ninja") || lower.Contains("bandit")) score += 35;
                if (lower.Contains("war") || lower.Contains("raid") || lower.Contains("assault") || lower.Contains("army")) score += 30;
                if (lower.Contains("guard") || lower.Contains("squad")) score += 10;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestId = id;
                }
            }
        }

        EvaluateList(fac.Squads, baseBonus: 120);
        EvaluateList(fac.SquadDefault, baseBonus: 60);
        EvaluateList(fac.Residents, baseBonus: 20);

        if (bestId is not null) return bestId;
        if (fac.Squads is { Count: > 0 }) return fac.Squads[0].Id;
        if (fac.SquadDefault is { Count: > 0 }) return fac.SquadDefault[0].Id;
        if (fac.Residents is { Count: > 0 }) return fac.Residents[0].Id;
        return null;
    }

    public static string? MatchCanonicalFactionId(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        string lower = name.Trim().ToLowerInvariant();
        if (lower.Contains("holy nation")) return "holy_nation";
        if (lower.Contains("shek kingdom")) return "shek_kingdom";
        if (lower.Contains("united cities")) return "united_cities";
        if (lower.Contains("tech hunters")) return "tech_hunters";
        if (lower.Contains("flotsam")) return "flotsam_ninjas";
        if (lower.Contains("deadcat")) return "deadcat";
        if (lower.Contains("traders guild")) return "traders_guild";
        if (lower.Contains("dust bandits")) return "dust_bandits";
        return null;
    }
}
