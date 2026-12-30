using System;
using System.Collections.Generic;
using Core.Net;
using Game;
using Game.AI;
using HoboBike.Core;
using UnityEngine;
using UnityEngine.AI;

namespace HoboBike.GameBridge
{
    public sealed class ActiveCopTask
    {
        public int CopNetId { get; init; }
        public BehaviorServer Cop { get; init; } = null!;
        public PoliceEnforcementState Mode { get; set; }
        public uint TargetBikeNetId { get; set; }
        public string TargetPlayerId { get; set; } = string.Empty;
        public BehaviorServer? TargetSimThiefNpc { get; set; }
        public float SimThiefOrigSpeed { get; set; }
        public float NextFleeWaypointTime { get; set; }
        public int AppraisedValueRef { get; set; }
        public float OutOfSightTimer { get; set; }
        public float OriginalSpeed { get; set; }
        public Vec3 ChaseAnchorPos { get; set; }
        public float LastBroadcastTick { get; set; }
        public float NextNavCommandTime { get; set; }
        public float NextLosCheckTime { get; set; }
        public float AgentInactiveTimer { get; set; }
        public bool LastSawTarget { get; set; } = true;
    }

    public readonly struct PlayerPresence
    {
        public string PlayerId { get; init; }
        public string DisplayName { get; init; }
        public Vec3 Position { get; init; }
        public uint RidingBikeNetId { get; init; }
        public uint LockpickingBikeNetId { get; init; }
    }

    public sealed class PendingBikeArrestContext
    {
        public uint BikeNetId { get; set; }
        public int AppraisedValue { get; set; }
        public bool BikeAlreadyConfiscated { get; set; }
        public Vec3 ArrestAnchorPos { get; set; }
        public float ArmedAtTime { get; set; }
        public float ExpiresAtTime { get; set; }
        public string Reason { get; set; } = string.Empty;
    }

    /// <summary>
    /// Host-authoritative police AI enforcement bridge + native vanilla confrontation & prison arrest penalty executor.
    /// - Lockpicking witnessing (warning shout -> 3s grace -> monitor on cancel / forced confrontation on persist)
    ///   is delegated 100% natively to vanilla PlayerManager.TriggerCrimeBehavior(true/false) for BOTH patrol cops
    ///   and vanilla street witness NPCs (e.g. smoking residents/workers).
    /// - Difference #1: Patrol cops spotting a player riding an illegal bike immediately chase with NO warning shout,
    ///   then open vanilla AIManagerServer.StartConversationWithNPC(..., forcedConversation: true) on catch so the
    ///   player gets the native resist-arrest / talk / surrender dialogue.
    /// - Difference #2: Upon actual arrest into MapLocation.Location.Prison, confiscates the illegal bike, charges
    ///   the bike-value fine, and extends native Character.portFromPrison.timer when cash is insufficient.
    /// </summary>
    public sealed class PoliceEnforcementBridge
    {
        private readonly Dictionary<int, ActiveCopTask> _copTasks = new();
        private readonly Dictionary<int, float> _copConfrontCooldownUntil = new();
        private readonly List<BehaviorServer> _copScratch = new();
        private readonly List<int> _removeTaskKeys = new();

        // Local client chase HUD state (driven by host broadcasts or singleplayer host)
        public bool IsLocalPlayerChased { get; private set; }
        public float LocalEscapeCountdownSec { get; private set; }

        // Armed bike-crime context during vanilla police forced confrontation (consumed ONLY if player actually enters Prison!)
        private PendingBikeArrestContext? _pendingBikeArrest;
        private bool _wasInPoliceConv;
        private float _lastPoliceConvEndedAt = -100f;
        public PendingBikeArrestContext? ActivePendingArrest => _pendingBikeArrest;

        // Native vanilla Prison timer extension & post-release grace (NO teleport-back loop, NO re-chase on exit!)
        private bool _pendingPrisonArrestActive;
        private int _pendingExtraPrisonSeconds;
        private int _pendingMinPrisonSeconds;
        private float _prisonTimerApplyDeadline;
        private bool _wasInPrisonLocation;
        private float _postPrisonGraceUntil;

        // Live simulated thief NPC for singleplayer F9 theft-alarm & real police pursuit test
        private BehaviorServer? _simThiefNpc;
        private string _simThiefId = string.Empty;
        private float _simThiefOrigSpeed;

        private float _lastScanTime = -10f;
        private float _nextCopCacheRefreshTime;
        private float _nextClientVisWatchdogTime;
        private bool _loggedFirstPoliceDiscovery;
        private int _zeroCopScanCount;

        // Safe single-tick delta limit for Core.Net.BitWriter.WriteDelta (max wire delta is 163.83m; keep well under!)
        private const float MaxSafeNetworkWarpMeters = 120f;
        // Keep pursuing patrol cops inside their active NavigationNode sync zone so NPCServerSynchronizer never despawns them on clients!
        private const float MaxCopChaseLeashMeters = 75f;

        private static readonly Vector3[] OwnerCallSpawnOffsets =
        {
            new(16f, 0f, 8f), new(-16f, 0f, 8f), new(8f, 0f, -16f), new(-10f, 0f, -14f), new(18f, 0f, 0f)
        };

        public void Reset()
        {
            foreach (var t in _copTasks.Values)
            {
                RestoreCopSpeed(t);
                RestoreSimThiefSpeed(t.TargetSimThiefNpc, t.SimThiefOrigSpeed);
            }
            _copTasks.Clear();
            _copConfrontCooldownUntil.Clear();
            RestoreSimThiefSpeed(_simThiefNpc, _simThiefOrigSpeed);
            _simThiefNpc = null;
            _simThiefId = string.Empty;
            IsLocalPlayerChased = false;
            LocalEscapeCountdownSec = 0f;
            _pendingBikeArrest = null;
            _wasInPoliceConv = false;
            _lastPoliceConvEndedAt = -100f;
            _pendingPrisonArrestActive = false;
            _pendingExtraPrisonSeconds = 0;
            _wasInPrisonLocation = false;
            _postPrisonGraceUntil = 0f;
            _lastScanTime = -10f;
            _nextCopCacheRefreshTime = 0f;
            _nextClientVisWatchdogTime = 0f;
            _copScratch.Clear();
            _loggedFirstPoliceDiscovery = false;
            _zeroCopScanCount = 0;
        }

        public static bool IsTalkablePolice(ITalkable? npc)
        {
            if (npc == null) return false;
            try { return IsPoliceArchetype(npc.Archetype()); }
            catch { return false; }
        }

        public void ArmPendingBikeArrest(
            uint bikeNetId,
            int appraisedValue,
            bool bikeAlreadyConfiscated,
            Vec3 anchorPos,
            string reason)
        {
            float now = Time.unscaledTime;
            _pendingBikeArrest = new PendingBikeArrestContext
            {
                BikeNetId = bikeNetId,
                AppraisedValue = Math.Max(115, appraisedValue),
                BikeAlreadyConfiscated = bikeAlreadyConfiscated,
                ArrestAnchorPos = anchorPos,
                ArmedAtTime = now,
                ExpiresAtTime = now + 15.0f,
                Reason = reason
            };
            BikePlugin.LogSource.LogInfo(
                $"[Police] Armed bike arrest context: bike=#{bikeNetId}, value={_pendingBikeArrest.AppraisedValue}, alreadyConfiscated={bikeAlreadyConfiscated}, reason={reason}.");
        }

        public void ClearPendingBikeArrest()
        {
            _pendingBikeArrest = null;
        }

        public static bool IsPoliceArchetype(NPCAttributes.Archetype arch) => arch switch
        {
            NPCAttributes.Archetype.NPC_M_PolicajtUniversal => true,
            NPCAttributes.Archetype.Specific_MestskaHlidka => true,
            NPCAttributes.Archetype.Specific_NPC_PolicajtRukavicka => true,
            NPCAttributes.Archetype.Specific_PolicistaKvapil => true,
            NPCAttributes.Archetype.Specific_PorucikHajek => true,
            NPCAttributes.Archetype.Inside_PolicistaVeSluzbe => true,
            _ => false
        };

        /// <summary>
        /// Correctly resolves a BehaviorServer's archetype via cached template.Archetype first,
        /// then AIManagerMaster.Attributes.GetArchtypeFromID(archetypeId), without requiring netInitialized
        /// (which can be false in singleplayer!).
        /// </summary>
        private static bool IsBehaviorPolice(BehaviorServer bs, string? goName = null)
        {
            if (bs == null || bs.gameObject == null || !bs.gameObject.activeInHierarchy)
                return false;

            // Fast zero-allocation path: check cached template.Archetype first (avoids string & dictionary allocations!)
            try
            {
                var tpl = bs.template;
                if (tpl != null)
                    return IsPoliceArchetype(tpl.Archetype);
            }
            catch { }

            try
            {
                var aimMaster = AIManagerMaster.Instance;
                var attrs = aimMaster != null ? aimMaster.Attributes : null;
                if (attrs != null)
                {
                    var arch = attrs.GetArchtypeFromID(bs.ArchetypeId);
                    if (IsPoliceArchetype(arch))
                        return true;
                }
            }
            catch { }

            if (IsPoliceArchetype((NPCAttributes.Archetype)bs.ArchetypeId))
                return true;

            if (!string.IsNullOrEmpty(goName))
            {
                if (goName.IndexOf("polic", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    goName.IndexOf("hlidk", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private static bool IsClientBehaviorPolice(BehaviorClient bc, string? goName)
        {
            if (bc == null || bc.gameObject == null || !bc.gameObject.activeInHierarchy) return false;
            try
            {
                if (bc.template != null)
                    return IsPoliceArchetype(bc.template.Archetype);
            }
            catch { }
            try
            {
                var aimMaster = AIManagerMaster.Instance;
                var attrs = aimMaster != null ? aimMaster.Attributes : null;
                if (attrs != null && IsPoliceArchetype(attrs.GetArchtypeFromID(bc.ArchetypeId)))
                    return true;
            }
            catch { }
            if (IsPoliceArchetype((NPCAttributes.Archetype)bc.ArchetypeId))
                return true;
            if (!string.IsNullOrEmpty(goName))
            {
                if (goName.IndexOf("polic", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    goName.IndexOf("hlidk", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Computes nearest threat distance (patrol cop OR angry bike owner if picking an owned bike)
        /// for the real-time lockpicking minigame heartbeat indicator!
        /// </summary>
        public (float Distance, string Label) FindNearestThreat(
            Vec3 playerPos,
            WorldBikeState? targetBike,
            IReadOnlyList<PlayerPresence> players)
        {
            float bestDist = 999f;
            string bestLabel = string.Empty;

            // Check angry bike owner if unauthorized picking their laundered bike
            if (targetBike != null && targetBike.IsLaundered)
            {
                for (int i = 0; i < players.Count; i++)
                {
                    if (string.Equals(players[i].PlayerId, targetBike.OwnerPlayerId, StringComparison.Ordinal))
                    {
                        float d = playerPos.HorizontalDistanceTo(players[i].Position);
                        if (d < bestDist)
                        {
                            bestDist = d;
#if HOBOBIKE_EN
                            bestLabel = $"Owner ({targetBike.OwnerDisplayName})";
#else
                            bestLabel = $"车主({targetBike.OwnerDisplayName})";
#endif
                        }
                    }
                }
            }

            // Check nearby patrol cops across BOTH activeNPCParent and AIManagerServer.SyncNPC!
            try
            {
                RefreshCachedActiveCopsIfStale(fasterWhenEmpty: false);
                for (int i = 0; i < _copScratch.Count; i++)
                {
                    var cop = _copScratch[i];
                    if (cop == null || cop.transform == null) continue;
                    var p = cop.transform.position;
                    float d = playerPos.HorizontalDistanceTo(new Vec3(p.x, p.y, p.z));
                    if (d < bestDist)
                    {
                        bestDist = d;
#if HOBOBIKE_EN
                        bestLabel = "Police";
#else
                        bestLabel = "巡警";
#endif
                    }
                }

                // Client-only fallback when AIManagerServer.SyncNPC is empty
                if (_copScratch.Count == 0)
                {
                    var aimMaster = AIManagerMaster.Instance;
                    var parent = aimMaster != null ? aimMaster.activeNPCParent : null;
                    if (parent != null)
                    {
                        int childCount = Math.Min(parent.childCount, 512);
                        for (int i = 0; i < childCount; i++)
                        {
                            var child = parent.GetChild(i);
                            if (child == null || child.gameObject == null || !child.gameObject.activeInHierarchy) continue;
                            var bc = child.GetComponent<BehaviorClient>();
                            if (bc != null && IsClientBehaviorPolice(bc, bc.template == null ? child.name : null))
                            {
                                var p = child.position;
                                float d = playerPos.HorizontalDistanceTo(new Vec3(p.x, p.y, p.z));
#if HOBOBIKE_EN
                                if (d < bestDist) { bestDist = d; bestLabel = "Police"; }
#else
                                if (d < bestDist) { bestDist = d; bestLabel = "巡警"; }
#endif
                            }
                        }
                    }
                }
            }
            catch { }

            return (bestDist, bestLabel);
        }

        /// <summary>
        /// Host-authoritative per-frame police enforcement tick.
        /// </summary>
        public void TickHostEnforcement(
            float dt,
            BikeTuningConfig cfg,
            IReadOnlyDictionary<uint, WorldBikeInstance> liveBikes,
            IReadOnlyList<PlayerPresence> players,
            string localPlayerId,
            Action<uint, BikeRemoveReason, string> onConfiscateBike,
            Action<int, uint, string, PoliceBroadcastKind, float, int, string> onBroadcastPoliceEvent)
        {
            var aimMaster = AIManagerMaster.Instance;
            var aimServer = AIManagerServer.Instance;
            if (aimMaster == null && aimServer == null)
                return;

            // 1. Update active cop tasks ONLY when there are active tasks!
            if (_copTasks.Count > 0)
            {
                UpdateActiveCopTasks(dt, cfg, liveBikes, players, localPlayerId, onConfiscateBike, onBroadcastPoliceEvent);
                RefreshLocalChaseIndicator(localPlayerId, cfg);
            }

            // 2. Periodically scan idle patrolling cops for illegal bikes (riding OR parked).
            //    NOTE: Lockpicking witnessing is handled 100% natively by vanilla TriggerCrimeBehavior(true/false)
            //    so BOTH patrol cops and smoking/street civilian NPCs give vanilla warning -> monitor / forced confrontation!
            if (Time.unscaledTime - _lastScanTime < 0.65f)
                return;
            _lastScanTime = Time.unscaledTime;

            // Sweep any orphaned partial impound progress if a cop despawned/left cleanly, and check for illegal bikes
            bool anyIllegalBike = false;
            foreach (var b in liveBikes.Values)
            {
                if (b?.State == null || b.State.IsStoredWithAnton)
                    continue;

                if (b.State.PoliceImpoundProgress > 0f &&
                    (b.State.InspectingCopNetId == -1 || !_copTasks.ContainsKey(b.State.InspectingCopNetId)))
                {
                    b.State.PoliceImpoundProgress = 0f;
                    b.State.InspectingCopNetId = -1;
                }
                if (PoliceEnforcementRules.IsBikeSubjectToPoliceEnforcement(b.State))
                {
                    anyIllegalBike = true;
                }
            }

            if (!anyIllegalBike)
            {
                RefreshLocalChaseIndicator(localPlayerId, cfg);
                return;
            }

            float nowScan = Time.unscaledTime;
            RefreshCachedActiveCopsIfStale(fasterWhenEmpty: false);
            for (int i = 0; i < _copScratch.Count; i++)
            {
                var cop = _copScratch[i];
                if (!IsCopLiveAndOnNavMesh(cop))
                    continue;
                if (_copTasks.ContainsKey(cop.NetId))
                    continue;
                if (IsCopBusyInVanillaBehavior(cop))
                    continue;
                if (_copConfrontCooldownUntil.TryGetValue(cop.NetId, out float cdUntil) && nowScan < cdUntil)
                    continue;

                var copTf = cop.transform;
                var copPos = new Vec3(copTf.position.x, copTf.position.y, copTf.position.z);
                var copFwd = new Vec3(copTf.forward.x, 0f, copTf.forward.z);

                bool assigned = false;

                // Priority A (Difference #1): Spot any player riding an ILLEGAL bike -> IMMEDIATE CHASE, NO warning shout!
                for (int p = 0; p < players.Count; p++)
                {
                    var pl = players[p];
                    if (string.Equals(pl.PlayerId, localPlayerId, StringComparison.Ordinal) && nowScan < _postPrisonGraceUntil)
                        continue;
                    if (IsPlayerInForcedConversation(pl.PlayerId, localPlayerId))
                        continue;
                    if (pl.RidingBikeNetId == 0 || !liveBikes.TryGetValue(pl.RidingBikeNetId, out var bikeInst) || bikeInst?.State == null)
                        continue;
                    if (bikeInst.State.IsStoredWithAnton || !PoliceEnforcementRules.IsBikeSubjectToPoliceEnforcement(bikeInst.State))
                        continue;

                    // Check FOV cone + range BEFORE raycasting to avoid wasted Physics.Raycast calls!
                    if (!PoliceEnforcementRules.CanPoliceSeeTarget(copPos, copFwd, pl.Position, cfg.PoliceRideDetectRadius, cfg.PoliceHalfFovDeg, hasUnobstructedLineOfSight: true))
                        continue;

                    if (HasLineOfSight(copPos, pl.Position))
                    {
#if HOBOBIKE_EN
                        StartCopChase(cop, pl.PlayerId, bikeInst.State.NetId, bikeInst.State.Stats.AppraisedValue, onBroadcastPoliceEvent, "Spotted riding a stolen bicycle!");
#else
                        StartCopChase(cop, pl.PlayerId, bikeInst.State.NetId, bikeInst.State.Stats.AppraisedValue, onBroadcastPoliceEvent, "发现骑行非法赃车！");
#endif
                        assigned = true;
                        break;
                    }
                }
                if (assigned) continue;

                // Priority B: Spot any parked ILLEGAL bike on the street!
                foreach (var bikeInst in liveBikes.Values)
                {
                    if (bikeInst?.State == null)
                        continue;
                    var st = bikeInst.State;
                    if (st.IsStoredWithAnton || !PoliceEnforcementRules.IsBikeSubjectToPoliceEnforcement(st) || st.IsBeingRidden)
                        continue;
                    if (st.InspectingCopNetId != -1 && _copTasks.ContainsKey(st.InspectingCopNetId))
                        continue;

                    // Check FOV cone + range BEFORE raycasting!
                    if (!PoliceEnforcementRules.CanPoliceSeeTarget(copPos, copFwd, st.Position, cfg.PoliceParkedDetectRadius, cfg.PoliceHalfFovDeg, hasUnobstructedLineOfSight: true))
                        continue;

                    if (HasLineOfSight(copPos, st.Position))
                    {
                        StartCopInspectParkedBike(cop, bikeInst, onBroadcastPoliceEvent);
                        break;
                    }
                }
            }

            // Update local player chase HUD on host
            RefreshLocalChaseIndicator(localPlayerId, cfg);
        }

        public void HandleLockpickLoudSnapNoise(
            Vec3 noisePos,
            string playerId,
            uint bikeNetId,
            int appraisedValue,
            Action<int, uint, string, PoliceBroadcastKind, float, int, string> onBroadcastPoliceEvent)
        {
            // Lockpicking crime detection now runs 100% natively through vanilla TriggerCrimeBehavior(true/false)
            // so both police and civilian witness NPCs follow the vanilla warning -> monitor / confrontation loop.
        }

        /// <summary>
        /// Places a REAL active street NPC right next to the player's laundered bike to simulate an unauthorized thief,
        /// so calling police with [E] dispatches a REAL patrolling cop to physically chase & subdue the thief!
        /// </summary>
        public bool TryStageSimulatedThiefAtBike(WorldBikeState bike, out string simThiefId, out string simThiefName)
        {
            simThiefId = "sim_thief_npc";
#if HOBOBIKE_EN
            simThiefName = "Sim Thief Bob";
#else
            simThiefName = "模拟盗贼Bob";
#endif

            RestoreSimThiefSpeed(_simThiefNpc, _simThiefOrigSpeed);
            _simThiefNpc = null;
            _simThiefId = string.Empty;

            var npc = FindNearestCivilianNpc(bike.Position, maxDist: 450f);
            if (npc == null)
                return false;

            Vector3 targetSpot = new Vector3(bike.Position.X + 1.15f, bike.Position.Y, bike.Position.Z + 0.65f);
            if (NavMesh.SamplePosition(targetSpot, out var navHit, 5f, NavMesh.AllAreas))
            {
                try
                {
                    var npcAgent = npc.navMeshAgent;
                    _simThiefOrigSpeed = npcAgent != null ? npcAgent.speed : 2.5f;
                    if (npcAgent != null && npcAgent.enabled)
                    {
                        npcAgent.Warp(navHit.position);
                        var holdPos = new Vec3(navHit.position.x, navHit.position.y, navHit.position.z);
                        DriveCopHoldAt(npc, bike.Position, holdPos);
                    }
                    else if (npc.transform != null)
                    {
                        npc.transform.position = navHit.position;
                    }
                    if (npc.transform != null)
                        npc.transform.LookAt(new Vector3(bike.Position.X, navHit.position.y, bike.Position.Z));
                    _simThiefNpc = npc;
                    simThiefId = $"sim_thief_{npc.NetId}";
                    _simThiefId = simThiefId;
                    return true;
                }
                catch { }
            }
            return false;
        }

        public bool HandleOwnerCalledPoliceOnThief(
            Vec3 thiefPos,
            string thiefPlayerId,
            uint bikeNetId,
            int appraisedValue,
            Action<int, uint, string, PoliceBroadcastKind, float, int, string> onBroadcastPoliceEvent)
        {
            // Find nearest cop within safe BitWriter.WriteDelta warp range first (<= 120m; >163.83m overflows SnapshotMsg!)
            var cop = FindNearestCop(thiefPos, maxDist: MaxSafeNetworkWarpMeters)
                   ?? FindNearestCop(thiefPos, maxDist: 650f);
            if (cop == null || !IsCopLiveAndOnNavMesh(cop)) return false;

            float dist = thiefPos.HorizontalDistanceTo(new Vec3(cop.transform.position.x, cop.transform.position.y, cop.transform.position.z));
            var copAgent = cop.navMeshAgent;
            if (dist > 22f && dist <= MaxSafeNetworkWarpMeters && copAgent != null && copAgent.enabled)
            {
                // Try several street offsets around 15~18m away on NavMesh (strictly <= 120m warp so SnapshotMsg delta never overflows!)
                for (int i = 0; i < OwnerCallSpawnOffsets.Length; i++)
                {
                    Vector3 offset = OwnerCallSpawnOffsets[i];
                    Vector3 candidate = new Vector3(thiefPos.X + offset.x, thiefPos.Y, thiefPos.Z + offset.z);
                    if (NavMesh.SamplePosition(candidate, out var navHit, 10f, NavMesh.AllAreas))
                    {
                        if (Vector3.Distance(cop.transform.position, navHit.position) <= MaxSafeNetworkWarpMeters)
                        {
                            try { copAgent.Warp(navHit.position); } catch { }
                        }
                        break;
                    }
                }
            }

            // If this is our live simulated thief NPC, start a REAL visible cop-vs-thief chase right in front of the player!
            if (_simThiefNpc != null && !string.IsNullOrEmpty(_simThiefId) &&
                string.Equals(thiefPlayerId, _simThiefId, StringComparison.Ordinal))
            {
                var simNpc = _simThiefNpc;
                float origSimSpd = _simThiefOrigSpeed;
                _simThiefNpc = null;
                _simThiefId = string.Empty;

                float origCopSpd = copAgent != null ? copAgent.speed : 2.5f;
                if (_copTasks.TryGetValue(cop.NetId, out var prevTask))
                {
                    origCopSpd = prevTask.OriginalSpeed > 0.5f ? prevTask.OriginalSpeed : origCopSpd;
                    if (prevTask.TargetSimThiefNpc != null)
                        RestoreSimThiefSpeed(prevTask.TargetSimThiefNpc, prevTask.SimThiefOrigSpeed);
                }
                var task = new ActiveCopTask
                {
                    CopNetId = cop.NetId,
                    Cop = cop,
                    Mode = PoliceEnforcementState.ChasingPlayer,
                    TargetPlayerId = thiefPlayerId,
                    TargetSimThiefNpc = simNpc,
                    SimThiefOrigSpeed = origSimSpd,
                    TargetBikeNetId = bikeNetId,
                    AppraisedValueRef = appraisedValue,
                    OriginalSpeed = origCopSpd
                };
                _copTasks[cop.NetId] = task;
                BoostCopRunSpeed(task);

                // Spook the thief NPC into fleeing away from the arriving cop!
                KickSimThiefFleeFrom(simNpc, cop.transform.position);
#if HOBOBIKE_EN
                onBroadcastPoliceEvent(cop.NetId, bikeNetId, thiefPlayerId, PoliceBroadcastKind.OwnerCalledPolice, 0f, appraisedValue, "Police arrived and are chasing the thief — grab your bike!");
#else
                onBroadcastPoliceEvent(cop.NetId, bikeNetId, thiefPlayerId, PoliceBroadcastKind.OwnerCalledPolice, 0f, appraisedValue, "巡警已赶到现场追捕盗车贼，快把车骑走。");
#endif
                return true;
            }

#if HOBOBIKE_EN
            StartCopChase(cop, thiefPlayerId, bikeNetId, appraisedValue, onBroadcastPoliceEvent, "The owner called the cops! Nearby patrol is moving in!");
#else
            StartCopChase(cop, thiefPlayerId, bikeNetId, appraisedValue, onBroadcastPoliceEvent, "车主已报警！附近巡警正火速赶来抓捕盗车贼！");
#endif
            return true;
        }

        public bool DebugSummonCopNearby(Vec3 playerPos, float offsetMeters = 13f)
        {
            var cop = FindNearestCop(playerPos, maxDist: MaxSafeNetworkWarpMeters)
                   ?? FindNearestCop(playerPos, maxDist: 600f);
            if (cop == null || !IsCopLiveAndOnNavMesh(cop)) return false;

            Vector3 target = new Vector3(playerPos.X + offsetMeters, playerPos.Y, playerPos.Z + 3f);
            if (NavMesh.SamplePosition(target, out var navHit, 12f, NavMesh.AllAreas))
            {
                try
                {
                    var agent = cop.navMeshAgent;
                    if (agent != null && agent.enabled)
                        agent.Warp(navHit.position);
                    else
                        cop.transform.position = navHit.position;

                    cop.transform.LookAt(new Vector3(playerPos.X, navHit.position.y, playerPos.Z));
                    return true;
                }
                catch { }
            }
            return false;
        }

        /// <summary>
        /// Lightweight 1 Hz client-side self-heal for active BehaviorClient NPCs (including patrolling police).
        /// Fixes vanilla ClientAdaptToSurrounding.OnStart not resetting pUpdateTime on pooled BehaviorClient
        /// instances, which can otherwise leave nearby spawned NPCs stuck at LOD.Invisible (SMR disabled).
        /// </summary>
        public void TickClientNpcVisibilityWatchdog()
        {
            float now = Time.unscaledTime;
            if (now < _nextClientVisWatchdogTime)
                return;
            _nextClientVisWatchdogTime = now + 1.0f;

            try
            {
                var p2p = UniversalP2PManager.activeManager;
                var localPlayer = p2p != null ? p2p.LocalPlayer : null;
                if (localPlayer == null || localPlayer.data == null)
                    return;

                var aimClient = AIManagerClient.Instance;
                var sync = aimClient != null ? aimClient.npcSynchronizer : null;
                var npcs = sync != null ? sync.npcs : null;
                if (npcs == null || npcs.Length == 0)
                    return;

                var localTf = localPlayer.mTransform != null ? localPlayer.mTransform : localPlayer.transform;
                if (localTf == null)
                    return;

                Vector3 localPos = localTf.position;
                uint localInsideId = localPlayer.data.myInsideLockerID;
                int max = Math.Min(npcs.Length, 256);

                for (int i = 0; i < max; i++)
                {
                    var nni = npcs[i];
                    if (nni == null) continue;
                    var node = nni.node;
                    if (node == null) continue;
                    var bc = node.Value;
                    if (bc == null || bc.gameObject == null || !bc.gameObject.activeInHierarchy) continue;
                    if (bc.insideId != localInsideId) continue;

                    var tf = nni.transform != null ? nni.transform : bc.transform;
                    if (tf == null) continue;

                    float distSq = (tf.position - localPos).sqrMagnitude;
                    if (distSq > 2304f) // > 48m: respect vanilla far-LOD culling
                        continue;

                    var sharedModel = bc.GetModel();
                    var mb = sharedModel != null ? sharedModel.Value : null;
                    if (mb == null || !mb.Initialized || !mb.visible)
                        continue;

                    if (mb.currentLOD == CharacterModel.LOD.Culled)
                    {
                        mb.CheckLOD(distSq);
                    }
                    else if (mb.fadingState != -1)
                    {
                        var smr = mb.skinMeshRenderer;
                        if (smr != null && (!smr.enabled || (mb.transparency < 0.05f && mb.fadingState == 0)))
                        {
                            mb.FadeIn();
                        }
                    }
                }
            }
            catch { }
        }

        public int CountActivePoliceNpcs()
        {
            RefreshCachedActiveCopsIfStale(fasterWhenEmpty: false);
            return _copScratch.Count;
        }

        public void ApplyClientPoliceBroadcast(
            PoliceBroadcastKind kind,
            string targetPlayerId,
            string localPlayerId,
            uint bikeNetId,
            float progress,
            int appraisedValue,
            string message,
            IReadOnlyDictionary<uint, WorldBikeInstance> liveBikes,
            BikeAudioSynth audio,
            Action<string, bool> showToast,
            Action<int, uint> onExecuteLocalArrest,
            Action? onLocalChaseStarted = null,
            Action<uint, int, bool>? onLocalConfrontationStarted = null)
        {
            bool targetsMe = string.Equals(targetPlayerId, localPlayerId, StringComparison.Ordinal);

            switch (kind)
            {
                case PoliceBroadcastKind.ChaseStarted:
                case PoliceBroadcastKind.OwnerCalledPolice:
                case PoliceBroadcastKind.NoiseHeard:
                    if (targetsMe)
                    {
                        IsLocalPlayerChased = true;
                        LocalEscapeCountdownSec = 0f;
                        if (kind == PoliceBroadcastKind.ChaseStarted || kind == PoliceBroadcastKind.OwnerCalledPolice)
                            onLocalChaseStarted?.Invoke();
                        audio.PlayPoliceWhistle();
#if HOBOBIKE_EN
                        showToast(string.IsNullOrEmpty(message) ? "Police spotted you — they're in pursuit!" : message, true);
#else
                        showToast(string.IsNullOrEmpty(message) ? "巡警发现你了，正在追捕！" : message, true);
#endif
                    }
                    else if (kind == PoliceBroadcastKind.OwnerCalledPolice && !string.IsNullOrEmpty(message))
                    {
                        audio.PlayPoliceWhistle();
                        showToast(message, false);
                    }
                    break;

                case PoliceBroadcastKind.ChaseEnded:
                    if (targetsMe)
                    {
                        IsLocalPlayerChased = false;
                        LocalEscapeCountdownSec = 0f;
#if HOBOBIKE_EN
                        showToast("Escaped police pursuit!", false);
#else
                        showToast("已成功甩脱巡警追捕！", false);
#endif
                    }
                    break;

                case PoliceBroadcastKind.ImpoundTick:
                    if (liveBikes.TryGetValue(bikeNetId, out var inst))
                        inst.State.PoliceImpoundProgress = progress;
                    if (targetsMe && !string.IsNullOrEmpty(message))
                        showToast(message, true);
                    break;

                case PoliceBroadcastKind.ImpoundFinished:
                    if (targetsMe)
#if HOBOBIKE_EN
                        showToast("Police impounded an illegal bike parked on the street!", true);
#else
                        showToast("巡警已没收路边违停的非法自行车！", true);
#endif
                    break;

                case PoliceBroadcastKind.ConfrontationStarted:
                    if (targetsMe)
                    {
                        IsLocalPlayerChased = false;
                        LocalEscapeCountdownSec = 0f;
                        bool alreadyConfiscated = progress >= 0.5f;
                        onLocalConfrontationStarted?.Invoke(bikeNetId, appraisedValue, alreadyConfiscated);
                        if (!string.IsNullOrEmpty(message))
                            showToast(message, true);
                    }
                    break;

                case PoliceBroadcastKind.PlayerArrested:
                    if (targetsMe)
                    {
                        IsLocalPlayerChased = false;
                        LocalEscapeCountdownSec = 0f;
                        onExecuteLocalArrest(appraisedValue, bikeNetId);
                    }
                    break;
            }
        }

        /// <summary>
        /// Applies bike-value fine (60%), morale hit on shortfall, and extends vanilla Character.portFromPrison.timer
        /// AFTER vanilla police forced conversation sends the player to MapLocation.Location.Prison!
        /// </summary>
        public ArrestPenaltyResult ApplyPostPrisonEntryBikePenalty(
            int bikeAppraisedValue,
            bool bikeConfiscated,
            BikeTuningConfig cfg,
            Action<string, bool> showToast)
        {
            var ch = Character.Instance;
            int currentCash = AntonBridge.GetPlayerCash();
            var penalty = PoliceEnforcementRules.EvaluateArrestPenalty(bikeAppraisedValue, currentCash, cfg, bikeConfiscated);

            try
            {
                if (penalty.CashDeducted > 0)
                    AntonBridge.TryChangePlayerCash(-penalty.CashDeducted);

                if (ch != null && ch.Morale != null && penalty.MoralePenalty > 0f)
                    ch.Morale.ChangeBaseValue(-penalty.MoralePenalty, true, false);

                var pm = PlayerManager.Instance;
                if (pm != null)
                    pm.TriggerCrimeBehavior(false);

                // Only extend vanilla's native Prison countdown timer when player couldn't pay the full bike fine!
                int extraSec = Mathf.CeilToInt(penalty.ExtraPrisonSeconds);
                if (extraSec > 0)
                {
                    _pendingPrisonArrestActive = true;
                    _pendingExtraPrisonSeconds = extraSec;
                    _pendingMinPrisonSeconds = 15;
                    _prisonTimerApplyDeadline = Time.unscaledTime + 8.0f;
                    TryApplyPendingNativePrisonTimer();
                }
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogError($"[Police] ApplyPostPrisonEntryBikePenalty error: {ex.Message}");
            }

            showToast(penalty.SummaryText, true);
            BikePlugin.LogSource.LogInfo($"[Police] Post-Prison bike arrest penalty applied: {penalty.SummaryText}");
            return penalty;
        }

        /// <summary>
        /// Fallback direct arrest executor (retained for legacy PlayerArrested broadcast compatibility).
        /// </summary>
        public ArrestPenaltyResult ExecuteLocalArrestPenalty(
            int bikeAppraisedValue,
            BikeTuningConfig cfg,
            Action<string, bool> showToast)
        {
            var ch = Character.Instance;
            int currentCash = AntonBridge.GetPlayerCash();

            var penalty = PoliceEnforcementRules.EvaluateArrestPenalty(bikeAppraisedValue, currentCash, cfg, bikeConfiscated: true);

            try
            {
                if (penalty.CashDeducted > 0)
                    AntonBridge.TryChangePlayerCash(-penalty.CashDeducted);

                if (ch != null && ch.Morale != null && penalty.MoralePenalty > 0f)
                    ch.Morale.ChangeBaseValue(-penalty.MoralePenalty, true, false);

                if (ch != null)
                {
                    ch.currentCrimeType = penalty.ExtraPrisonSeconds <= 0f
                        ? Character.CrimeType.Easy
                        : (penalty.ExtraPrisonSeconds <= 60f ? Character.CrimeType.Medium : Character.CrimeType.Hard);
                }

                _pendingPrisonArrestActive = true;
                _pendingExtraPrisonSeconds = Mathf.CeilToInt(penalty.ExtraPrisonSeconds);
                _pendingMinPrisonSeconds = 20;
                _prisonTimerApplyDeadline = Time.unscaledTime + 8.0f;

                var pm = PlayerManager.Instance;
                if (pm != null)
                {
                    pm.TriggerCrimeBehavior(false);
                    if (pm.Location == MapLocation.Location.Prison)
                    {
                        try { pm.ChangeLocation(MapLocation.Location.NULL, false); } catch { }
                    }
                    pm.ChangeLocation(MapLocation.Location.Prison, true);
                }

                TryApplyPendingNativePrisonTimer();
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogError($"[Police] ExecuteLocalArrestPenalty error: {ex.Message}");
            }

            showToast(penalty.SummaryText, true);
            BikePlugin.LogSource.LogInfo($"[Police] Local player arrested: {penalty.SummaryText}");
            return penalty;
        }

        /// <summary>
        /// Polled every frame:
        /// 1. Extends native Character.portFromPrison.timer once Prison loads;
        /// 2. Detects vanilla arrest entry into Prison (port_cela) -> commits Difference #2 (confiscate bike + fine + shortfall jail extension);
        /// 3. Detects Prison exit -> cleanly clears any residual crime/wanted state & grants 10s release grace!
        /// </summary>
        public void TickPrisonLifecycle(
            string localPlayerId,
            Vec3 localPlayerPos,
            Action<PendingBikeArrestContext>? onCommitBikeArrestOnPrisonEnter = null)
        {
            TryApplyPendingNativePrisonTimer();

            try
            {
                var pm = PlayerManager.Instance;
                if (pm == null) return;
                bool inPrison = pm.Location == MapLocation.Location.Prison;
                float now = Time.unscaledTime;

                // Keep pending bike-arrest context alive throughout an active police forced conversation
                // (player may spend time negotiating or fighting the resist-arrest brawl!)
                bool inPoliceConv = BikeGameHooks.ConversationActive &&
                                    IsPoliceArchetype((NPCAttributes.Archetype)BikeGameHooks.ActiveConversationArchetypeId);
                if (_wasInPoliceConv && !inPoliceConv)
                    _lastPoliceConvEndedAt = now;
                _wasInPoliceConv = inPoliceConv;

                if (_pendingBikeArrest != null && !inPrison)
                {
                    if (inPoliceConv)
                    {
                        _pendingBikeArrest.ExpiresAtTime = now + 12.0f;
                    }
                    else
                    {
                        bool pastTeleportFadeGrace = (now - _pendingBikeArrest.ArmedAtTime) >= 3.0f &&
                                                     (now - _lastPoliceConvEndedAt) >= 2.5f;
                        if (now > _pendingBikeArrest.ExpiresAtTime ||
                            (pastTeleportFadeGrace && localPlayerPos.HorizontalDistanceTo(_pendingBikeArrest.ArrestAnchorPos) > 18.0f))
                        {
                            BikePlugin.LogSource.LogInfo(
                                $"[Police] Pending bike arrest context cleared (player escaped/resolved without entering Prison; reason={_pendingBikeArrest.Reason}).");
                            _pendingBikeArrest = null;
                        }
                    }
                }

                // Detect transition INTO vanilla Prison (e.g. player surrendered or lost resist-arrest and vanilla executed port_cela!)
                if (!_wasInPrisonLocation && inPrison)
                {
                    ClearAllCopTasksForPlayer(localPlayerId);
                    IsLocalPlayerChased = false;
                    LocalEscapeCountdownSec = 0f;

                    if (_pendingBikeArrest != null)
                    {
                        var ctx = _pendingBikeArrest;
                        _pendingBikeArrest = null;
                        onCommitBikeArrestOnPrisonEnter?.Invoke(ctx);
                    }
                }
                else if (_wasInPrisonLocation && !inPrison)
                {
                    // Just walked out of Prison -> guarantee clean slate so cops NEVER immediately re-chase!
                    var ch = Character.Instance;
                    if (ch != null) ch.currentCrimeType = Character.CrimeType.None;
                    pm.TriggerCrimeBehavior(false);
                    ClearAllCopTasksForPlayer(localPlayerId);
                    _pendingBikeArrest = null;
                    IsLocalPlayerChased = false;
                    LocalEscapeCountdownSec = 0f;
                    _postPrisonGraceUntil = now + 10.0f;
                    BikePlugin.LogSource.LogInfo("[Police] Exited Prison cleanly — cleared crime state & granted 10s release grace.");
                }
                _wasInPrisonLocation = inPrison;
            }
            catch { }
        }

        private void ClearAllCopTasksForPlayer(string playerId)
        {
            _removeTaskKeys.Clear();
            foreach (var kv in _copTasks)
            {
                if (kv.Value.TargetSimThiefNpc == null &&
                    string.Equals(kv.Value.TargetPlayerId, playerId, StringComparison.Ordinal))
                {
                    _removeTaskKeys.Add(kv.Key);
                }
            }
            for (int i = 0; i < _removeTaskKeys.Count; i++)
            {
                if (_copTasks.TryGetValue(_removeTaskKeys[i], out var finished))
                {
                    RestoreCopSpeed(finished);
                    _copTasks.Remove(_removeTaskKeys[i]);
                }
            }
            _removeTaskKeys.Clear();
        }

        /// <summary>
        /// Invoked by MapLocation_Prison.OnEnter Postfix & polled briefly after arrest until Character.portFromPrison
        /// is active, adding shortfall penalty directly to the native prison exit door countdown timer!
        /// </summary>
        public void TryApplyPendingNativePrisonTimer()
        {
            if (!_pendingPrisonArrestActive)
                return;

            if (Time.unscaledTime > _prisonTimerApplyDeadline)
            {
                _pendingPrisonArrestActive = false;
                return;
            }

            try
            {
                var pm = PlayerManager.Instance;
                var ch = Character.Instance;
                if (pm == null || ch == null || pm.Location != MapLocation.Location.Prison)
                    return;

                var port = ch.portFromPrison;
                if (port == null)
                    return;

                int vanillaBase = port.timer;
                int finalTimer = Math.Max(vanillaBase, _pendingMinPrisonSeconds) + _pendingExtraPrisonSeconds;
                port.timer = finalTimer;

                if (ch.prisonTimer == null)
                {
                    ch.prisonTimer = ch.StartCoroutine(ch.PrisonTimer());
                }

                _pendingPrisonArrestActive = false;
                BikePlugin.LogSource.LogInfo(
                    $"[Police] Applied native Prison exit timer: {finalTimer}s (vanillaBase={vanillaBase}s + shortfallExtra={_pendingExtraPrisonSeconds}s).");
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogWarning($"[Police] Native prison timer apply warning: {ex.Message}");
            }
        }

        private void UpdateActiveCopTasks(
            float dt,
            BikeTuningConfig cfg,
            IReadOnlyDictionary<uint, WorldBikeInstance> liveBikes,
            IReadOnlyList<PlayerPresence> players,
            string localPlayerId,
            Action<uint, BikeRemoveReason, string> onConfiscateBike,
            Action<int, uint, string, PoliceBroadcastKind, float, int, string> onBroadcastPoliceEvent)
        {
            _removeTaskKeys.Clear();

            foreach (var kv in _copTasks)
            {
                var task = kv.Value;
                if (!IsCopLiveWithModel(task.Cop))
                {
                    // AIManagerServer.DeactivateNode recycled/pooled this cop (sets model=null & disables NavMeshAgent while keeping GO active!)
                    // Cleanly clear any partial impound progress and drop task WITHOUT calling EnableBehavior() or touching disabled NavMeshAgent!
                    if (task.Mode == PoliceEnforcementState.InspectingParkedBike &&
                        liveBikes.TryGetValue(task.TargetBikeNetId, out var stalledBike) &&
                        stalledBike?.State != null &&
                        stalledBike.State.InspectingCopNetId == task.CopNetId)
                    {
                        stalledBike.State.PoliceImpoundProgress = 0f;
                        stalledBike.State.InspectingCopNetId = -1;
                        onBroadcastPoliceEvent(task.CopNetId, stalledBike.State.NetId, stalledBike.State.LastRiderPlayerId, PoliceBroadcastKind.ImpoundTick, 0f, stalledBike.State.Stats.AppraisedValue, string.Empty);
                    }
                    _removeTaskKeys.Add(kv.Key);
                    continue;
                }

                var copTf = task.Cop.transform;
                var copPos = new Vec3(copTf.position.x, copTf.position.y, copTf.position.z);

                if (task.Mode == PoliceEnforcementState.InspectingParkedBike)
                {
                    if (!liveBikes.TryGetValue(task.TargetBikeNetId, out var bikeInst) ||
                        bikeInst?.State == null ||
                        bikeInst.State.IsStoredWithAnton ||
                        !PoliceEnforcementRules.IsBikeSubjectToPoliceEnforcement(bikeInst.State))
                    {
                        _removeTaskKeys.Add(kv.Key);
                        continue;
                    }

                    var st = bikeInst.State;
                    // If a player hopped on & tried to snatch the bike mid-impound -> IMMEDIATELY CHASE THEM!
                    if (st.IsBeingRidden)
                    {
                        st.PoliceImpoundProgress = 0f;
                        st.InspectingCopNetId = -1;
                        task.Mode = PoliceEnforcementState.ChasingPlayer;
                        task.TargetPlayerId = st.CurrentRiderPlayerId;
                        task.AppraisedValueRef = st.Stats.AppraisedValue;
                        task.ChaseAnchorPos = copPos;
                        task.OutOfSightTimer = 0f;
                        task.AgentInactiveTimer = 0f;
                        BoostCopRunSpeed(task);
#if HOBOBIKE_EN
                        onBroadcastPoliceEvent(task.CopNetId, st.NetId, task.TargetPlayerId, PoliceBroadcastKind.ChaseStarted, 0f, st.Stats.AppraisedValue, "You rode off during a police check — officer in pursuit!");
#else
                        onBroadcastPoliceEvent(task.CopNetId, st.NetId, task.TargetPlayerId, PoliceBroadcastKind.ChaseStarted, 0f, st.Stats.AppraisedValue, "你趁巡警查车时强行骑走，巡警正在追捕！");
#endif
                        continue;
                    }

                    // Throttle CheckLOA + NavMesh SetDestination to 4 Hz (never re-pathfind every frame!)
                    float nowT = Time.unscaledTime;
                    float distToBike = copPos.HorizontalDistanceTo(st.Position);
                    if (distToBike > 2.8f)
                    {
                        if (!IsCopLiveAndOnNavMesh(task.Cop))
                        {
                            task.AgentInactiveTimer += dt;
                            if (task.AgentInactiveTimer >= 2.0f)
                            {
                                st.PoliceImpoundProgress = 0f;
                                st.InspectingCopNetId = -1;
                                _removeTaskKeys.Add(kv.Key);
                            }
                            continue;
                        }
                        task.AgentInactiveTimer = 0f;
                        if (nowT >= task.NextNavCommandTime)
                        {
                            task.NextNavCommandTime = nowT + 0.25f;
                            SafeCheckLoa(task.Cop);
                            DriveCopTo(task.Cop, st.Position, speed: 3.6f);
                        }
                    }
                    else
                    {
                        task.AgentInactiveTimer = 0f;
                        if (nowT >= task.NextNavCommandTime)
                        {
                            task.NextNavCommandTime = nowT + 0.25f;
                            SafeCheckLoa(task.Cop);
                            DriveCopHoldAt(task.Cop, st.Position, copPos);
                            try { copTf.LookAt(new Vector3(st.Position.X, copTf.position.y, st.Position.Z)); } catch { }
                        }
                        var imp = PoliceEnforcementRules.TickParkedImpound(st, dt, cfg.ParkedImpoundDurationSec);

                        if (nowT - task.LastBroadcastTick >= 0.90f)
                        {
                            task.LastBroadcastTick = nowT;
#if HOBOBIKE_EN
                            string msg = $"Police impounding parked hot bike: {imp.Progress * 100f:0}% (stay out of sight!)";
#else
                            string msg = $"巡警正在查扣路边非法黑车：{imp.Progress * 100f:0}%（在场被看到会被逮捕）";
#endif
                            onBroadcastPoliceEvent(task.CopNetId, st.NetId, st.LastRiderPlayerId, PoliceBroadcastKind.ImpoundTick, imp.Progress, st.Stats.AppraisedValue, msg);
                        }

                        if (imp.CompletedNow)
                        {
                            string offenderId = st.LastRiderPlayerId;
                            Vec3 bikePos = st.Position;
                            int valueRef = st.Stats.AppraisedValue;

                            // 1. Confiscate the parked illegal bike
                            onConfiscateBike(st.NetId, BikeRemoveReason.ConfiscatedByPolice, offenderId);
                            onBroadcastPoliceEvent(task.CopNetId, st.NetId, offenderId, PoliceBroadcastKind.ImpoundFinished, 1f, valueRef, string.Empty);

                            // 2. Check if offending player is nearby: if YES -> turn & arrest them! If NO -> resume patrol!
                            if (TryFindPlayer(players, offenderId, out var offender))
                            {
                                bool offenderVisible = HasLineOfSight(copPos, offender.Position);
                                if (PoliceEnforcementRules.ShouldArrestAfterParkedImpound(bikePos, offender.Position, offenderVisible, cfg.ImpoundNearbyArrestRadius))
                                {
                                    task.Mode = PoliceEnforcementState.ChasingPlayer;
                                    task.TargetPlayerId = offenderId;
                                    task.TargetBikeNetId = 0; // bike already confiscated
                                    task.AppraisedValueRef = valueRef;
                                    task.ChaseAnchorPos = copPos;
                                    task.OutOfSightTimer = 0f;
                                    task.AgentInactiveTimer = 0f;
                                    BoostCopRunSpeed(task);
#if HOBOBIKE_EN
                                    onBroadcastPoliceEvent(task.CopNetId, 0, offenderId, PoliceBroadcastKind.ChaseStarted, 0f, valueRef, "Police spotted you near the impounded bike and are moving in!");
#else
                                    onBroadcastPoliceEvent(task.CopNetId, 0, offenderId, PoliceBroadcastKind.ChaseStarted, 0f, valueRef, "巡警没收黑车后发现了附近的你，正冲过来抓捕！");
#endif
                                    continue;
                                }
                            }

                            // Offender not nearby -> confiscate only!
                            _removeTaskKeys.Add(kv.Key);
                        }
                    }
                }
                else if (task.Mode == PoliceEnforcementState.ChasingPlayer)
                {
                    // Branch 1: Real visible cop chasing our live simulated thief NPC!
                    if (task.TargetSimThiefNpc != null)
                    {
                        var simNpc = task.TargetSimThiefNpc;
                        if (!IsCopLiveWithModel(simNpc))
                        {
                            _removeTaskKeys.Add(kv.Key);
                            continue;
                        }

                        var tp = simNpc.transform.position;
                        var thiefVec = new Vec3(tp.x, tp.y, tp.z);
                        float simDist = copPos.HorizontalDistanceTo(thiefVec);
                        if (simDist <= 2.5f)
                        {
                            // Cop visibly caught & subdued the simulated thief!
                            DriveCopHoldAt(task.Cop, thiefVec, copPos);
                            RestoreSimThiefSpeed(simNpc, task.SimThiefOrigSpeed);
#if HOBOBIKE_EN
                            onBroadcastPoliceEvent(task.CopNetId, task.TargetBikeNetId, string.Empty, PoliceBroadcastKind.OwnerCalledPolice, 1f, 0, "Police caught and hauled away the bike thief!");
#else
                            onBroadcastPoliceEvent(task.CopNetId, task.TargetBikeNetId, string.Empty, PoliceBroadcastKind.OwnerCalledPolice, 1f, 0, "👮 巡警已追上并将盗车贼当场制服带走！");
#endif
                            _removeTaskKeys.Add(kv.Key);
                            continue;
                        }

                        // Keep the simulated thief fleeing across the street while the real cop sprints after them!
                        if (Time.unscaledTime >= task.NextFleeWaypointTime)
                        {
                            task.NextFleeWaypointTime = Time.unscaledTime + 1.5f;
                            KickSimThiefFleeFrom(simNpc, copTf.position);
                        }
                        // Throttle cop NavMesh chase updates to 4 Hz
                        if (Time.unscaledTime >= task.NextNavCommandTime)
                        {
                            task.NextNavCommandTime = Time.unscaledTime + 0.25f;
                            DriveCopTo(task.Cop, thiefVec, speed: 6.4f);
                        }
                        continue;
                    }

                    // Branch 2: Chasing a real local or multiplayer player!
                    if (!TryFindPlayer(players, task.TargetPlayerId, out var target))
                    {
                        _removeTaskKeys.Add(kv.Key);
                        continue;
                    }

                    // If the player is already in a vanilla forced conversation (e.g. caught by another cop/NPC), stop chasing!
                    if (IsPlayerInForcedConversation(target.PlayerId, localPlayerId))
                    {
                        _removeTaskKeys.Add(kv.Key);
                        continue;
                    }

                    float dist = copPos.HorizontalDistanceTo(target.Position);
                    float catchRadius = target.RidingBikeNetId != 0
                        ? MathF.Max(cfg.PoliceCatchRadius, 2.85f)
                        : cfg.PoliceCatchRadius;
                    if (dist <= catchRadius)
                    {
                        // CAUGHT! Do NOT instantly teleport to Prison or confiscate yet!
                        // Hand off to 100% vanilla police forced confrontation dialogue (where player can resist arrest,
                        // fight, flee, negotiate, or surrender via 'port_cela' -> Prison, which then commits Difference #2!).
                        uint crimeBikeId = target.RidingBikeNetId != 0 ? target.RidingBikeNetId : task.TargetBikeNetId;
                        int finalValue = task.AppraisedValueRef;
                        bool bikeAlreadyConfiscated = (crimeBikeId == 0 && task.TargetBikeNetId == 0);
                        if (crimeBikeId != 0 && liveBikes.TryGetValue(crimeBikeId, out var caughtBike) && caughtBike?.State != null)
                        {
                            finalValue = caughtBike.State.Stats.AppraisedValue;
                        }

                        // 1. Notify target player FIRST so they dismount cleanly, close mod modals, and arm PendingBikeArrestContext!
                        onBroadcastPoliceEvent(
                            task.CopNetId,
                            crimeBikeId,
                            target.PlayerId,
                            PoliceBroadcastKind.ConfrontationStarted,
                            bikeAlreadyConfiscated ? 1f : 0f,
                            finalValue,
#if HOBOBIKE_EN
                            "Police caught up and stopped you!");
#else
                            "巡警追上并拦住了你！");
#endif

                        // 2. Restore cop NavMesh speed & set a 10s confrontation cooldown so if the player resists and flees
                        //    via [趁机逃跑] or talks their way out, this cop won't immediately re-lock dialogue on frame 1!
                        RestoreCopSpeed(task);
                        _copConfrontCooldownUntil[task.CopNetId] = Time.unscaledTime + 10.0f;

                        // 3. Remove ALL cop chase tasks targeting this player!
                        foreach (var other in _copTasks)
                        {
                            if (other.Value.TargetSimThiefNpc == null &&
                                string.Equals(other.Value.TargetPlayerId, target.PlayerId, StringComparison.Ordinal))
                            {
                                _copConfrontCooldownUntil[other.Key] = Time.unscaledTime + 10.0f;
                                _removeTaskKeys.Add(other.Key);
                            }
                        }

                        // 4. Open 100% native vanilla police forced confrontation dialogue (NPC_M_PolicajtUniversal crime_Medium)!
                        TryStartVanillaPoliceConfrontation(task.Cop, target.PlayerId, localPlayerId);
                        continue;
                    }

                    if (!IsCopLiveAndOnNavMesh(task.Cop))
                    {
                        task.AgentInactiveTimer += dt;
                        if (task.AgentInactiveTimer >= 2.0f)
                        {
                            onBroadcastPoliceEvent(task.CopNetId, task.TargetBikeNetId, task.TargetPlayerId, PoliceBroadcastKind.ChaseEnded, 0f, 0, string.Empty);
                            _removeTaskKeys.Add(kv.Key);
                        }
                        continue;
                    }
                    task.AgentInactiveTimer = 0f;

                    // Keep pursuing patrol cops inside their active sync zone so NPCServerSynchronizer::CanBeActive
                    // doesn't drop/despawn them on remote clients while the host keeps driving them!
                    bool exceededLeash = copPos.HorizontalDistanceTo(task.ChaseAnchorPos) > MaxCopChaseLeashMeters;
                    if (!exceededLeash)
                    {
                        try
                        {
                            var tn = task.Cop.targetNode;
                            if (tn != null && !tn.active)
                            {
                                var tnPos = tn.position;
                                if (copPos.HorizontalDistanceTo(new Vec3(tnPos.x, tnPos.y, tnPos.z)) > MaxCopChaseLeashMeters + 10f)
                                    exceededLeash = true;
                            }
                        }
                        catch { }
                    }
                    if (exceededLeash)
                    {
                        onBroadcastPoliceEvent(task.CopNetId, task.TargetBikeNetId, task.TargetPlayerId, PoliceBroadcastKind.ChaseEnded, 0f, 0, string.Empty);
                        _removeTaskKeys.Add(kv.Key);
                        continue;
                    }

                    // Throttle Line-of-Sight raycast, CheckLOA & NavMesh SetDestination to 4 Hz (eliminates 30fps chase stutter!)
                    float nowChase = Time.unscaledTime;
                    if (nowChase >= task.NextLosCheckTime)
                    {
                        task.NextLosCheckTime = nowChase + 0.25f;
                        SafeCheckLoa(task.Cop);
                        task.LastSawTarget = dist <= cfg.PoliceRideDetectRadius * 1.45f && HasLineOfSight(copPos, target.Position);
                    }

                    if (task.LastSawTarget)
                    {
                        task.OutOfSightTimer = 0f;
                        if (nowChase >= task.NextNavCommandTime)
                        {
                            task.NextNavCommandTime = nowChase + 0.25f;
                            DriveCopTo(task.Cop, target.Position, speed: 6.4f);
                        }
                    }
                    else
                    {
                        task.OutOfSightTimer += dt;
                        if (task.OutOfSightTimer < 4.0f && nowChase >= task.NextNavCommandTime)
                        {
                            task.NextNavCommandTime = nowChase + 0.25f;
                            DriveCopTo(task.Cop, target.Position, speed: 5.5f);
                        }

                        if (task.OutOfSightTimer >= cfg.PoliceEscapeOutOfSightSec)
                        {
                            onBroadcastPoliceEvent(task.CopNetId, task.TargetBikeNetId, task.TargetPlayerId, PoliceBroadcastKind.ChaseEnded, 0f, 0, string.Empty);
                            _removeTaskKeys.Add(kv.Key);
                        }
                    }
                }
            }

            for (int i = 0; i < _removeTaskKeys.Count; i++)
            {
                if (_copTasks.TryGetValue(_removeTaskKeys[i], out var finished))
                {
                    RestoreCopSpeed(finished);
                    RestoreSimThiefSpeed(finished.TargetSimThiefNpc, finished.SimThiefOrigSpeed);
                    _copTasks.Remove(_removeTaskKeys[i]);
                }
            }
        }

        private void StartCopInspectParkedBike(
            BehaviorServer cop,
            WorldBikeInstance bike,
            Action<int, uint, string, PoliceBroadcastKind, float, int, string> onBroadcastPoliceEvent)
        {
            if (!IsCopLiveAndOnNavMesh(cop)) return;
            bike.State.InspectingCopNetId = cop.NetId;
            var agent = cop.navMeshAgent;
            float origSpeed = agent != null ? agent.speed : 2.5f;
            if (_copTasks.TryGetValue(cop.NetId, out var prevTask))
            {
                origSpeed = prevTask.OriginalSpeed > 0.5f ? prevTask.OriginalSpeed : origSpeed;
                if (prevTask.TargetSimThiefNpc != null)
                    RestoreSimThiefSpeed(prevTask.TargetSimThiefNpc, prevTask.SimThiefOrigSpeed);
            }
            var task = new ActiveCopTask
            {
                CopNetId = cop.NetId,
                Cop = cop,
                Mode = PoliceEnforcementState.InspectingParkedBike,
                TargetBikeNetId = bike.State.NetId,
                AppraisedValueRef = bike.State.Stats.AppraisedValue,
                OriginalSpeed = origSpeed
            };
            _copTasks[cop.NetId] = task;
            onBroadcastPoliceEvent(cop.NetId, bike.State.NetId, bike.State.LastRiderPlayerId, PoliceBroadcastKind.ImpoundTick, 0.01f, bike.State.Stats.AppraisedValue,
#if HOBOBIKE_EN
                "Nearby patrol spotted a parked stolen bike and is moving to impound it.");
#else
                "附近巡警发现了停在路边的非法黑车，正走过去查扣。");
#endif
        }

        private void StartCopChase(
            BehaviorServer cop,
            string targetPlayerId,
            uint bikeNetId,
            int appraisedValue,
            Action<int, uint, string, PoliceBroadcastKind, float, int, string> onBroadcastPoliceEvent,
            string reason)
        {
            if (!IsCopLiveAndOnNavMesh(cop)) return;
            var agent = cop.navMeshAgent;
            float origSpeed = agent != null ? agent.speed : 2.5f;
            if (_copTasks.TryGetValue(cop.NetId, out var prevTask))
            {
                origSpeed = prevTask.OriginalSpeed > 0.5f ? prevTask.OriginalSpeed : origSpeed;
                if (prevTask.TargetSimThiefNpc != null)
                    RestoreSimThiefSpeed(prevTask.TargetSimThiefNpc, prevTask.SimThiefOrigSpeed);
            }
            var copPos = cop.transform.position;
            var task = new ActiveCopTask
            {
                CopNetId = cop.NetId,
                Cop = cop,
                Mode = PoliceEnforcementState.ChasingPlayer,
                TargetPlayerId = targetPlayerId,
                TargetBikeNetId = bikeNetId,
                AppraisedValueRef = appraisedValue,
                OriginalSpeed = origSpeed,
                ChaseAnchorPos = new Vec3(copPos.x, copPos.y, copPos.z)
            };
            _copTasks[cop.NetId] = task;
            BoostCopRunSpeed(task);
            onBroadcastPoliceEvent(cop.NetId, bikeNetId, targetPlayerId, PoliceBroadcastKind.ChaseStarted, 0f, appraisedValue, reason);
        }

        private void RefreshLocalChaseIndicator(string localPlayerId, BikeTuningConfig cfg)
        {
            bool chased = false;
            float minOutOfSight = float.MaxValue;
            foreach (var t in _copTasks.Values)
            {
                if (t.Mode == PoliceEnforcementState.ChasingPlayer &&
                    t.TargetSimThiefNpc == null &&
                    string.Equals(t.TargetPlayerId, localPlayerId, StringComparison.Ordinal))
                {
                    chased = true;
                    if (t.OutOfSightTimer < minOutOfSight)
                        minOutOfSight = t.OutOfSightTimer;
                }
            }

            IsLocalPlayerChased = chased;
            LocalEscapeCountdownSec = (chased && minOutOfSight > 0.25f)
                ? Mathf.Max(0f, cfg.PoliceEscapeOutOfSightSec - minOutOfSight)
                : 0f;
        }

        private static bool IsCopBusyInVanillaBehavior(BehaviorServer? cop)
        {
            if (cop == null) return true;
            try
            {
                if (!cop.interactable || cop.IsInConversation())
                    return true;
                // ActionId 1 = vanilla ChaseTarget warning stance, 2 = vanilla ChaseTarget active chase
                int aid = cop.ActionId;
                if (aid == 1 || aid == 2)
                    return true;
            }
            catch { }
            return false;
        }

        private static bool IsPlayerInForcedConversation(string playerId, string localPlayerId)
        {
            try
            {
                var netPlayer = FindNetworkPlayerById(playerId, localPlayerId);
                if (netPlayer != null && netPlayer.data != null && netPlayer.data.inForcedConversation)
                    return true;
                if (string.Equals(playerId, localPlayerId, StringComparison.Ordinal) &&
                    PlayerManager.Instance != null && PlayerManager.Instance.InConversation)
                    return true;
            }
            catch { }
            return false;
        }

        private static UniversalNetworkPlayer? FindNetworkPlayerById(string playerId, string localPlayerId)
        {
            try
            {
                var p2p = UniversalP2PManager.activeManager;
                if (p2p == null) return null;

                if (string.Equals(playerId, localPlayerId, StringComparison.Ordinal))
                    return p2p.LocalPlayer;

                var nonLocals = p2p.NonLocalPlayers;
                if (nonLocals != null)
                {
                    for (int i = 0; i < nonLocals.Count; i++)
                    {
                        var p = nonLocals[i];
                        if (p == null) continue;
                        string pid = HoboBike.Net.BikeNetworkTransport.ResolvePlayerId(p, i);
                        if (string.Equals(pid, playerId, StringComparison.Ordinal))
                            return p;
                    }
                }
            }
            catch { }
            return null;
        }

        private static void TryStartVanillaPoliceConfrontation(BehaviorServer cop, string targetPlayerId, string localPlayerId)
        {
            try
            {
                var aimServer = AIManagerServer.Instance;
                if (aimServer == null || !IsCopLiveWithModel(cop))
                    return;

                var netPlayer = FindNetworkPlayerById(targetPlayerId, localPlayerId);
                if (netPlayer == null)
                {
                    BikePlugin.LogSource.LogWarning($"[Police] Cannot start vanilla forced confrontation: UniversalNetworkPlayer not found for '{targetPlayerId}'.");
                    return;
                }

                if (cop.IsInConversation() || !cop.interactable)
                    return;
                if (netPlayer.data != null && netPlayer.data.inForcedConversation)
                    return;
                if (!string.Equals(targetPlayerId, localPlayerId, StringComparison.Ordinal) && !cop.netInitialized)
                {
                    BikePlugin.LogSource.LogWarning(
                        $"[Police] Skipped remote forced confrontation: cop=#{cop.NetId} is not netInitialized for client '{targetPlayerId}'.");
                    return;
                }

                // Match vanilla BehaviorServer.ProcessAwareness crime severity (Medium -> NPC_M_PolicajtUniversal R[42]:
                // "你涉嫌犯罪，已被逮捕" with 跟着警官走 / 试着解释情况 / [拒捕]!)
                cop.detectedCrimeType = Character.CrimeType.Medium;
                cop.detectedCrimeCounter = Math.Max(1, cop.detectedCrimeCounter + 1);

                var state = aimServer.StartConversationWithNPC(cop, netPlayer, true);
                BikePlugin.LogSource.LogInfo(
                    $"[Police] Triggered native vanilla police forced confrontation (cop=#{cop.NetId}, target={targetPlayerId}, state={state}).");
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogWarning($"[Police] TryStartVanillaPoliceConfrontation warning: {ex.Message}");
            }
        }

        /// <summary>
        /// True only when the NPC is still active in world (NOT returned to AIManagerServer.InactiveNPC pool!).
        /// AIManagerServer.DeactivateNode sets SharedNPCModel to null and disables NavMeshAgent while keeping GameObject.activeInHierarchy == true!
        /// </summary>
        private static bool IsCopLiveWithModel(BehaviorServer? cop)
        {
            if (cop == null || cop.gameObject == null || !cop.gameObject.activeInHierarchy || cop.transform == null)
                return false;
            try
            {
                var sharedModel = cop.GetModel();
                if (sharedModel != null && sharedModel.Value == null)
                    return false;
            }
            catch { }
            return true;
        }

        private static bool IsCopLiveAndOnNavMesh(BehaviorServer? cop)
        {
            if (!IsCopLiveWithModel(cop))
                return false;
            var agent = cop!.navMeshAgent;
            return agent != null && agent.enabled && agent.isOnNavMesh;
        }

        private static void SafeCheckLoa(BehaviorServer? cop)
        {
            try
            {
                if (cop != null && cop.navMeshAgent != null)
                    cop.CheckLOA(0f);
            }
            catch { }
        }

        private static void BoostCopRunSpeed(ActiveCopTask task)
        {
            try
            {
                if (!IsCopLiveAndOnNavMesh(task.Cop)) return;
                task.Cop.navMeshAgent.speed = 6.4f;
            }
            catch { }
        }

        private static void RestoreCopSpeed(ActiveCopTask task)
        {
            try
            {
                // NEVER call EnableBehavior() or touch disabled/pooled agents (prevents resurrecting AIManagerServer.InactiveNPC cops!)
                if (!IsCopLiveAndOnNavMesh(task.Cop)) return;
                var agent = task.Cop.navMeshAgent;
                agent.isStopped = false;
                if (task.OriginalSpeed > 0.5f)
                    agent.speed = task.OriginalSpeed;
            }
            catch { }
        }

        private static void DriveCopTo(BehaviorServer cop, Vec3 target, float speed)
        {
            try
            {
                if (!IsCopLiveAndOnNavMesh(cop))
                    return;
                var agent = cop.navMeshAgent;

                if (speed <= 0.05f)
                {
                    agent.speed = 0.01f;
                    agent.isStopped = true;
                }
                else
                {
                    Vector3 dest;
                    dest.x = target.X;
                    dest.y = target.Y;
                    dest.z = target.Z;
                    agent.isStopped = false;
                    agent.speed = speed;
                    agent.SetDestination(dest);
                }
            }
            catch { }
        }

        private static void DriveCopHoldAt(BehaviorServer cop, Vec3 focusPos, Vec3 copPos)
        {
            try
            {
                if (!IsCopLiveAndOnNavMesh(cop))
                    return;
                var agent = cop.navMeshAgent;

                // Keep Seek's NavMeshAgent remainingDistance > arriveDistance while isStopped=true so the BehaviorTree
                // stays alive in Seek (playing natural Idle animation via AdaptToSurrounding) WITHOUT ending the task,
                // disabling NavMeshAgent, spawning a NavMeshObstacle, or wandering away mid-impound!
                float dx = focusPos.X - copPos.X;
                float dz = focusPos.Z - copPos.Z;
                float len = MathF.Sqrt(dx * dx + dz * dz);
                float nx = len > 0.05f ? dx / len : 1f;
                float nz = len > 0.05f ? dz / len : 0f;

                Vector3 holdTarget;
                holdTarget.x = focusPos.X + nx * 4.5f;
                holdTarget.y = focusPos.Y;
                holdTarget.z = focusPos.Z + nz * 4.5f;
                if (NavMesh.SamplePosition(holdTarget, out var hit, 4f, NavMesh.AllAreas))
                    agent.SetDestination(hit.position);

                agent.speed = 0.01f;
                agent.isStopped = true;
            }
            catch { }
        }

        private void RefreshCachedActiveCopsIfStale(bool fasterWhenEmpty)
        {
            float now = Time.unscaledTime;
            if (now >= _nextCopCacheRefreshTime || (fasterWhenEmpty && _copScratch.Count == 0 && now >= _nextCopCacheRefreshTime - 1.25f))
            {
                _nextCopCacheRefreshTime = now + 2.5f;
                CollectActiveCops(_copScratch);
            }
            else
            {
                // Prune any destroyed/inactive/pooled cached entries cheaply without rescanning SyncNPC!
                for (int i = _copScratch.Count - 1; i >= 0; i--)
                {
                    if (!IsCopLiveWithModel(_copScratch[i]))
                        _copScratch.RemoveAt(i);
                }
            }
        }

        /// <summary>
        /// Main-thread-safe bounded scan of active police NPCs using AIManagerMaster.activeNPCParent
        /// with bounded AIManagerServer.SyncNPC list fallback (never walks raw cross-thread LinkedList pointers).
        /// </summary>
        private void CollectActiveCops(List<BehaviorServer> output)
        {
            output.Clear();
            int parentCount = 0;
            int syncCount = 0;
            try
            {
                var aimMaster = AIManagerMaster.Instance;
                var parent = aimMaster != null ? aimMaster.activeNPCParent : null;
                if (parent != null)
                {
                    parentCount = parent.childCount;
                    int count = Math.Min(parentCount, 512);
                    for (int i = 0; i < count; i++)
                    {
                        var child = parent.GetChild(i);
                        if (child == null || child.gameObject == null || !child.gameObject.activeInHierarchy) continue;

                        var bs = child.GetComponent<BehaviorServer>();
                        if (bs != null && IsCopLiveWithModel(bs) && IsBehaviorPolice(bs, bs.template == null ? child.name : null))
                            output.Add(bs);
                    }
                }

                // Fallback: indexed scan of AIManagerServer.SyncNPC if activeNPCParent yielded 0 cops
                if (output.Count == 0)
                {
                    var aimServer = AIManagerServer.Instance;
                    var syncList = aimServer != null ? aimServer.SyncNPC : null;
                    if (syncList != null)
                    {
                        syncCount = syncList.Count;
                        int max = Math.Min(syncCount, 512);
                        for (int i = 0; i < max; i++)
                        {
                            var nni = syncList[i];
                            if (nni == null) continue;
                            var node = nni.node;
                            if (node == null) continue;
                            var bs = node.Value;
                            // Check police archetype FIRST (cheap enum check) before GetModel() native call on 40+ civilians!
                            if (bs == null || !IsBehaviorPolice(bs, bs.template == null ? bs.gameObject.name : null)) continue;
                            if (!IsCopLiveWithModel(bs)) continue;
                            output.Add(bs);
                        }
                    }
                }

                if (!_loggedFirstPoliceDiscovery)
                {
                    if (output.Count > 0)
                    {
                        _loggedFirstPoliceDiscovery = true;
                        BikePlugin.LogSource.LogInfo($"[Police] Detected {output.Count} active patrolling police NPC(s) (activeParent={parentCount}, syncList={syncCount}).");
                    }
                    else if (parentCount > 0 || syncCount > 0)
                    {
                        _zeroCopScanCount++;
                        if (_zeroCopScanCount == 12)
                        {
                            BikePlugin.LogSource.LogInfo($"[Police] Diagnostic: activeParent={parentCount}, syncList={syncCount}, detectedCops=0 so far.");
                        }
                    }
                }
            }
            catch { }
        }

        private static BehaviorServer? FindNearestCop(Vec3 pos, float maxDist)
        {
            BehaviorServer? best = null;
            float bestDist = maxDist;
            try
            {
                var aimMaster = AIManagerMaster.Instance;
                var parent = aimMaster != null ? aimMaster.activeNPCParent : null;
                if (parent != null)
                {
                    int count = Math.Min(parent.childCount, 512);
                    for (int i = 0; i < count; i++)
                    {
                        var child = parent.GetChild(i);
                        if (child == null || child.gameObject == null || !child.gameObject.activeInHierarchy) continue;

                        var bs = child.GetComponent<BehaviorServer>();
                        if (bs == null || !IsCopLiveAndOnNavMesh(bs) || !IsBehaviorPolice(bs, bs.template == null ? child.name : null)) continue;

                        var p = child.position;
                        float d = pos.HorizontalDistanceTo(new Vec3(p.x, p.y, p.z));
                        if (d < bestDist)
                        {
                            bestDist = d;
                            best = bs;
                        }
                    }
                }

                if (best == null)
                {
                    var aimServer = AIManagerServer.Instance;
                    var syncList = aimServer != null ? aimServer.SyncNPC : null;
                    if (syncList != null)
                    {
                        int max = Math.Min(syncList.Count, 512);
                        for (int i = 0; i < max; i++)
                        {
                            var nni = syncList[i];
                            if (nni == null) continue;
                            var node = nni.node;
                            if (node == null) continue;
                            var bs = node.Value;
                            if (!IsCopLiveAndOnNavMesh(bs)) continue;
                            if (!IsBehaviorPolice(bs, bs.template == null ? bs.gameObject.name : null)) continue;

                            var p = bs.transform.position;
                            float d = pos.HorizontalDistanceTo(new Vec3(p.x, p.y, p.z));
                            if (d < bestDist)
                            {
                                bestDist = d;
                                best = bs;
                            }
                        }
                    }
                }
            }
            catch { }
            return best;
        }

        private static void KickSimThiefFleeFrom(BehaviorServer thiefNpc, Vector3 copPos)
        {
            try
            {
                if (!IsCopLiveAndOnNavMesh(thiefNpc)) return;
                var agent = thiefNpc.navMeshAgent;

                Vector3 away = thiefNpc.transform.position - copPos;
                away.y = 0f;
                if (away.sqrMagnitude < 0.04f) away = Vector3.forward;
                else away.Normalize();

                Vector3 dest = thiefNpc.transform.position + away * 18f;
                if (NavMesh.SamplePosition(dest, out var hit, 12f, NavMesh.AllAreas))
                {
                    agent.isStopped = false;
                    agent.speed = 4.6f; // Slightly slower than cop's 6.4 m/s so cop visibly catches them in ~10s!
                    agent.SetDestination(hit.position);
                }
            }
            catch { }
        }

        private static void RestoreSimThiefSpeed(BehaviorServer? thiefNpc, float origSpeed)
        {
            try
            {
                if (!IsCopLiveAndOnNavMesh(thiefNpc)) return;
                var agent = thiefNpc!.navMeshAgent;
                agent.isStopped = false;
                if (origSpeed > 0.5f)
                    agent.speed = origSpeed;
            }
            catch { }
        }

        private static BehaviorServer? FindNearestCivilianNpc(Vec3 pos, float maxDist)
        {
            BehaviorServer? best = null;
            float bestDist = maxDist;
            try
            {
                // Scan SyncNPC first (activeParent can be 0 while all active NPCs live in SyncNPC!)
                var aimServer = AIManagerServer.Instance;
                var syncList = aimServer != null ? aimServer.SyncNPC : null;
                if (syncList != null)
                {
                    int max = Math.Min(syncList.Count, 512);
                    for (int i = 0; i < max; i++)
                    {
                        var nni = syncList[i];
                        if (nni == null) continue;
                        var node = nni.node;
                        if (node == null) continue;
                        var bs = node.Value;
                        if (!IsCopLiveAndOnNavMesh(bs)) continue;
                        var tpl = bs.template;
                        if (IsBehaviorPolice(bs, tpl == null ? bs.gameObject.name : null)) continue;
                        if (tpl != null && tpl.Archetype == NPCAttributes.Archetype.Specific_Anton) continue;

                        var p = bs.transform.position;
                        float d = pos.HorizontalDistanceTo(new Vec3(p.x, p.y, p.z));
                        if (d < bestDist) { bestDist = d; best = bs; }
                    }
                }

                if (best == null)
                {
                    var aimMaster = AIManagerMaster.Instance;
                    var parent = aimMaster != null ? aimMaster.activeNPCParent : null;
                    if (parent != null)
                    {
                        int count = Math.Min(parent.childCount, 512);
                        for (int i = 0; i < count; i++)
                        {
                            var child = parent.GetChild(i);
                            if (child == null || child.gameObject == null || !child.gameObject.activeInHierarchy) continue;
                            var bs = child.GetComponent<BehaviorServer>();
                            if (!IsCopLiveAndOnNavMesh(bs)) continue;
                            var tpl = bs!.template;
                            if (IsBehaviorPolice(bs, tpl == null ? child.name : null)) continue;
                            if (tpl != null && tpl.Archetype == NPCAttributes.Archetype.Specific_Anton) continue;

                            var p = child.position;
                            float d = pos.HorizontalDistanceTo(new Vec3(p.x, p.y, p.z));
                            if (d < bestDist) { bestDist = d; best = bs; }
                        }
                    }
                }
            }
            catch { }
            return best;
        }

        private static bool TryFindPlayer(IReadOnlyList<PlayerPresence> players, string playerId, out PlayerPresence found)
        {
            for (int i = 0; i < players.Count; i++)
            {
                if (string.Equals(players[i].PlayerId, playerId, StringComparison.Ordinal))
                {
                    found = players[i];
                    return true;
                }
            }
            found = default;
            return false;
        }

        private static bool HasLineOfSight(Vec3 from, Vec3 to)
        {
            float ax = from.X;
            float ay = from.Y + 1.55f;
            float az = from.Z;
            float dx = to.X - ax;
            float dy = (to.Y + 1.25f) - ay;
            float dz = to.Z - az;
            float dist = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
            if (dist < 1.8f) return true;

            // Offset ray origin 0.75m ahead of cop and stop 1.0m before target so neither cop's nor player's capsule blocks sight!
            float invDist = 1f / dist;
            float nx = dx * invDist;
            float ny = dy * invDist;
            float nz = dz * invDist;
            float rayLen = dist - 1.75f;
            if (rayLen <= 0.1f) return true;

            Vector3 origin;
            origin.x = ax + nx * 0.75f;
            origin.y = ay + ny * 0.75f;
            origin.z = az + nz * 0.75f;

            Vector3 dirNorm;
            dirNorm.x = nx;
            dirNorm.y = ny;
            dirNorm.z = nz;

            if (Physics.Raycast(origin, dirNorm, out var hit, rayLen, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
            {
                if (hit.collider != null && !hit.collider.isTrigger)
                    return false;
            }
            return true;
        }
    }
}
