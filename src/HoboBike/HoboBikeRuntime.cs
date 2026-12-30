using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Core.Net;
using Game;
using HoboBike.Core;
using HoboBike.GameBridge;
using HoboBike.Net;
using HoboBike.UI;
using Rewired;
using UI;
using UnityEngine;

namespace HoboBike
{
    /// <summary>
    /// Pure managed runtime orchestrator for HoboBike (decoupled from MonoBehaviour IL2CPP bridging).
    /// Coordinates spawning, persistence, dual lockpicking minigames, first-person riding physics,
    /// police AI enforcement/impound/prison, Anton services, P2P multiplayer sync, and temporary F9 debug tools.
    /// </summary>
    public sealed class HoboBikeRuntime
    {
        private BikeSpawnerService _spawner = null!;
        private BikeRidingBridge _riding = null!;
        private RemoteRiderPoseController _remoteRiders = null!;
        private PoliceEnforcementBridge _police = null!;
        private BikeAudioSynth _audio = null!;
        private BikeNetworkTransport _net = null!;
        private BikeDebugHelper _debug = null!;
        private AntonConversationBridge _antonDialogue = null!;

        private BikeUiTheme? _theme;
        private GameObject? _canvasGo;
        private DialLockMinigameView? _dialView;
        private ULockMinigameView? _uLockView;
        private BikeWorldPromptHud? _hud;
        private QuestOrRideModalView? _questOrRideModal;
        private BikeRenameModalView? _renameModal;
        private BikeDebugOverlayView? _debugView;

        private bool _uiBuilt;
        private bool _wasInGame;
        private bool _loggedMapReady;
        private bool _loggedFirstTickDone;
        private bool _weDisabledMovement;
        private bool _weDisabledInteractos;
        private bool _wasMenuActive;
        private bool _wasVanillaUiOpen;
        private bool _wasAppFocused = true;
        private float _enteredGameAtTime;
        private float _hostSystemsReadyAtTime;

        // Chunked snapshot sequencing & client reassembly
        private uint _nextSnapshotGenId = 1;
        private readonly SnapshotReassembler _snapshotReassembler = new();

        // Cached session identity & tuning config (eliminates per-frame GetComponent/ToString/new BikeTuningConfig!)
        private string _cachedLocalPlayerId = string.Empty;
        private string _cachedLocalPlayerName = string.Empty;
        private BikeTuningConfig _cachedTuningConfig = new();
        private float _nextConfigRefreshTick;

        // Active lockpick session state
        private uint _pickingBikeNetId;
        private BikeSpawnSpot? _pickingVanillaSpot;
        private WorldBikeState? _pickingTempState;
        private bool _pickingOwnedOtherPlayerBike;
        private bool _weTriggeredVanillaCrime;
        private uint _lastLockpickBikeNetId;
        private int _lastLockpickAppraisedValue;
        private float _lastLockpickActiveAt = -100f;

        // Throttled timers
        private float _nextPopulationTick;
        private float _nextAbandonedSweepTick;
        private float _nextFleetLifecycleTick;
        private float _nextTransformSyncTick;
        private float _nextDebugRefreshTick;
        private float _nextPresenceCollectTick;
        private float _nextBobbyPinCacheTick;
        private int _cachedBobbyPinCount;
        private float _nextAimRaycastTick;
        private WorldBikeInstance? _cachedAimedBike;
        private float _lastErrorLogAt;
        private bool _wasPhysicalEscDown;

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private const int VkEscape = 0x1B;
        private const float AntonCustodyMaxDistance = 18.0f;

        private readonly List<PlayerPresence> _playersScratch = new();
        private readonly List<WorldBikeState> _allStatesScratch = new();
        private readonly List<Vec3> _playerPositionsScratch = new();

        public void Initialize()
        {
            _spawner = new BikeSpawnerService();
            _riding = new BikeRidingBridge();
            _remoteRiders = new RemoteRiderPoseController();
            _police = new PoliceEnforcementBridge();
            _audio = new BikeAudioSynth();
            _net = new BikeNetworkTransport();
            _debug = new BikeDebugHelper();

            _antonDialogue = new AntonConversationBridge(new AntonDialogueCallbacks
            {
                IsFreeRoamUnlocked = () => _spawner.FreeRoamBikesUnlocked,
                GetNearbyServiceBike = () => AntonBridge.FindNearbyServiceBike(_spawner.LiveBikes, GetLocalPlayerPos(), ResolveLocalPlayerId())?.State,
                HasActiveAntonBikeQuest = () => _spawner.HasActiveAntonBikeQuest(out _),
                GetConfig = GetCachedTuningConfig,
                ExecuteLaunder = ExecuteAntonLaunderDialogue,
                ExecuteFenceSell = ExecuteAntonFenceDialogue,
                ExecuteRepair = ExecuteAntonRepairDialogue,
                GetOwnedLaunderedBikes = () => FleetLifecycleRules.GetOwnedLaunderedBikes(_spawner.CollectAllStates(), ResolveLocalPlayerId()),
                GetOwnedBikeByNetId = netId =>
                {
                    if (_spawner.TryGetAnyBikeState(netId, out var st) &&
                        st.IsLaundered &&
                        string.Equals(st.OwnerPlayerId, ResolveLocalPlayerId(), StringComparison.Ordinal))
                    {
                        return st;
                    }
                    return null;
                },
                IsBikeNearbyAnton = IsOwnedBikeNearbyAnton,
                ExecuteStoreBike = ExecuteAntonStoreBikeDialogue,
                ExecuteRetrieveBike = ExecuteAntonRetrieveBikeDialogue,
                ExecuteSellOwnedBike = ExecuteAntonSellOwnedBikeDialogue
            });

            BikeGameHooks.ActiveAntonDialogue = _antonDialogue;
            BikeGameHooks.OnQuestCompleted += HandleQuestCompleted;
            BikeGameHooks.InterceptVanillaBikeAction = HandleVanillaBikeIntercept;
            BikeGameHooks.OnForcedConversationStarting = HandleForcedConversationStarting;
            BikeGameHooks.OnP2PManagerEnabling = _net.NotifyP2PManagerEnabling;
            BikeGameHooks.OnCustomNetworkMessage = _net.HandleMainThreadPacket;
        }

        public void Shutdown()
        {
            BikeGameHooks.ActiveAntonDialogue = null;
            BikeGameHooks.OnQuestCompleted -= HandleQuestCompleted;
            BikeGameHooks.InterceptVanillaBikeAction = null;
            BikeGameHooks.OnForcedConversationStarting = null;
            BikeGameHooks.OnP2PManagerEnabling = null;
            BikeGameHooks.OnCustomNetworkMessage = null;
            SetVanillaCrimeBehavior(false);
            _spawner?.Reset();
            _riding?.Dispose();
            _remoteRiders?.Reset();
            _audio?.Dispose();
            _net?.Reset();
        }

        public void TickUpdate()
        {
            bool inGame = IsInActiveGameplay();
            if (!inGame)
            {
                if (_wasInGame)
                {
                    try { HandleLeftGame(); }
                    catch (Exception ex) { LogThrottled("LeaveGame", ex); }
                }
                else if (Application.isFocused && (Cursor.lockState == CursorLockMode.Locked || !Cursor.visible))
                {
                    ReleaseCursorForMenu();
                }
                return;
            }

            if (!_wasInGame)
            {
                _wasInGame = true;
                _loggedMapReady = false;
                _loggedFirstTickDone = false;
                _enteredGameAtTime = Time.unscaledTime;
                _hostSystemsReadyAtTime = 0f;
                _cachedLocalPlayerId = string.Empty;
                _cachedLocalPlayerName = string.Empty;
                _nextConfigRefreshTick = 0f;
                BikePlugin.LogSource.LogInfo("[Runtime] Entered active gameplay scene; settling 1.5s before indexing...");
            }

            // Give the game 1.5 seconds after map load settles before indexing props & building UI
            if (Time.unscaledTime - _enteredGameAtTime < 1.5f)
                return;

            try { _audio.EnsureInitialized(); } catch (Exception ex) { LogThrottled("Audio", ex); }
            try { EnsureUiBuilt(); } catch (Exception ex) { LogThrottled("UI", ex); }

            try
            {
                if (!_spawner.EnsureIndexed())
                    return;
            }
            catch (Exception ex)
            {
                LogThrottled("Index", ex);
                return;
            }

            string localId = ResolveLocalPlayerId();
            string localName = ResolveLocalPlayerName();

            try { _net.TickHandshakeAndSession(localId, localName); } catch (Exception ex) { LogThrottled("NetReg", ex); }
            bool isAuthority = _net.IsHostAuthority;

            try
            {
                if (!_spawner.EnsureWorldLoaded(isAuthority, GetCurrentGameHours(), localId))
                    return;
            }
            catch (Exception ex)
            {
                LogThrottled("WorldLoad", ex);
                return;
            }

            if (!_loggedMapReady)
            {
                _loggedMapReady = true;
                _hostSystemsReadyAtTime = Time.unscaledTime + 3.0f;
                BikePlugin.LogSource.LogInfo(
                    $"[Runtime] World ready! Unlocked={_spawner.FreeRoamBikesUnlocked}, LiveBikes={_spawner.LiveBikes.Count}, StoredBikes={_spawner.StoredBikes.Count}, " +
                    $"DebugMode={BikePlugin.Settings.EnableDebugTestingMode.Value} (press {BikePlugin.Settings.ToggleDebugPanelKey.Value}).");
                if (BikePlugin.Settings.EnableDebugTestingMode.Value)
                {
#if HOBOBIKE_EN
                    _hud?.ShowToast($"HoboBike ready · Press [{BikePlugin.Settings.ToggleDebugPanelKey.Value}] to open Debug Panel", 4.5f);
#else
                    _hud?.ShowToast($"HoboBike 已就绪 · 按 [{BikePlugin.Settings.ToggleDebugPanelKey.Value}] 打开调试面板", 4.5f);
#endif
                }
            }

            var cfg = GetCachedTuningConfig();
            float gameHours = GetCurrentGameHours();
            float dt = Mathf.Min(Time.deltaTime, 0.08f);

            bool anyModModalOpenNow = IsAnyLockpickOrChoiceModalOpen() || IsRenameModalOpen() || (_debugView != null && _debugView.IsOpen);
            bool escPressedThisFrame = anyModModalOpenNow ? PollEscapeRisingEdge() : ResetEscapePollingIdle();

            // 0. Debug stat-lock, F9 toggle & direct pointer clicks on interactive mod overlays
            try
            {
                TickDebugMode(cfg, gameHours, localId, localName, escPressedThisFrame);
                _debugView?.UpdatePointerInteraction();
                _questOrRideModal?.UpdatePointerInteraction();
            }
            catch (Exception ex) { LogThrottled("DebugUI", ex); }

            // 1. Drain incoming P2P network messages on main thread
            try { DrainNetworkPackets(cfg, gameHours, localId, localName); } catch (Exception ex) { LogThrottled("NetDrain", ex); }

            // 2. Host-authoritative population maintenance, fleet lifecycle, abandoned bike sweep, and police AI enforcement
            // Deferred 3.0s after World ready so heavy old-save world/AI/hideout initialization finishes cleanly first!
            if (Time.unscaledTime >= _hostSystemsReadyAtTime)
            {
                bool traceFirst = !_loggedFirstTickDone;
                try
                {
                    if (traceFirst) BikePlugin.LogSource.LogInfo("[Trace] Host tick #1: collecting players...");
                    if (traceFirst || Time.unscaledTime >= _nextPresenceCollectTick)
                    {
                        _nextPresenceCollectTick = Time.unscaledTime + 0.20f;
                        CollectAllPlayerPresences(localId, localName, _playersScratch);
                    }
                    if (isAuthority)
                    {
                        if (traceFirst) BikePlugin.LogSource.LogInfo("[Trace] Host tick #1: running population, lifecycle & police...");
                        TickHostWorldSystems(dt, cfg, gameHours, localId);
                    }
                    else
                    {
                        _police.TickClientNpcVisibilityWatchdog();
                    }
                    if (traceFirst)
                    {
                        _loggedFirstTickDone = true;
                        BikePlugin.LogSource.LogInfo($"[Trace] Host tick #1 complete! LiveBikes={_spawner.LiveBikes.Count}, StoredBikes={_spawner.StoredBikes.Count}, ActiveCops={_police.CountActivePoliceNpcs()}.");
                    }
                }
                catch (Exception ex) { LogThrottled("HostSys", ex); }
            }

            // 3. Native Prison arrest detection (Difference #2: confiscate + fine + shortfall timer extension) & post-release clean-slate guard
            try
            {
                _police.TickPrisonLifecycle(
                    localId,
                    GetLocalPlayerPos(),
                    ctx => HandleCommitBikeArrestOnPrisonEnter(ctx, cfg, gameHours, localId));
            }
            catch { }

            // 4. Toast timer
            try { _hud?.TickToast(); } catch (Exception ex) { LogThrottled("Toast", ex); }

            bool menuActive = IsMenuActive();
            bool vanillaGuiOpen = IsVanillaGuiActive();
            bool modalActive = IsAnyLockpickOrChoiceModalOpen() || IsRenameModalOpen() || (_debugView != null && _debugView.IsOpen);

            try
            {
                if (menuActive && IsAnyLockpickOrChoiceModalOpen())
                    AbortActiveLockpickAndModals(notifyHost: true);
                if (menuActive && IsRenameModalOpen())
                {
                    _renameModal?.Close();
                    SyncCursorForModals();
                }
                if (menuActive && _debugView != null && _debugView.IsOpen)
                {
                    _debugView.SetOpen(false);
                    SyncCursorForModals();
                }
            }
            catch (Exception ex) { LogThrottled("MenuAbort", ex); }

            // 4.5 Custom bike naming modal (IME-aware, handles Enter/Esc/Cancel cleanly)
            if (!menuActive && IsRenameModalOpen())
            {
                try { TickRenameModal(localId, escPressedThisFrame); }
                catch (Exception ex) { LogThrottled("RenameModal", ex); }
            }

            // 5. Handle active lockpicking minigame (real-time non-pausing world!)
            //    ESC closes lockpicking immediately (3-source detection: Unity Input + Rewired RawInput + Win32 VK_ESCAPE)
            //    and suppresses vanilla Pause Menu for 0.35s just like vanilla GUILockManager!
            if (IsAnyLockpickOrChoiceModalOpen() && escPressedThisFrame)
            {
                try
                {
                    BikeGameHooks.SuppressEscapeMenuUntil = Time.unscaledTime + 0.35f;
                    AbortActiveLockpickAndModals(notifyHost: true);
                }
                catch (Exception ex) { LogThrottled("LockpickEsc", ex); }
            }
            else if (!menuActive && (_pickingBikeNetId != 0 || _pickingTempState != null || (_dialView != null && _dialView.IsOpen) || (_uLockView != null && _uLockView.IsOpen)))
            {
                try { TickActiveLockpickMinigame(dt, cfg, gameHours, localId); }
                catch (Exception ex) { LogThrottled("Lockpick", ex); }
            }

            // 6. Riding vs On-foot world bike interaction (Anton services are now 100% native inside Anton's vanilla dialogue!)
            modalActive = IsAnyLockpickOrChoiceModalOpen() || IsRenameModalOpen() || (_debugView != null && _debugView.IsOpen);
            bool canActInWorld = !menuActive && !vanillaGuiOpen && !modalActive && !IsInConversation() && !IsChatActive();
            try
            {
                if (_riding.IsRiding)
                {
                    _hud?.HidePrompt();
                    if (canActInWorld && Input.GetKeyDown(BikePlugin.Settings.InteractBikeKey.Value))
                    {
                        PerformLocalDismount(gameHours, localId);
                    }
                    else
                    {
                        _riding.UpdateRiding(
                            dt,
                            cfg,
                            _audio,
                            msg => _hud?.ShowToast(msg, 3.0f),
                            crashedBike => HandleCrashKnockOff(crashedBike, gameHours, localId),
                            allowControlInput: canActInWorld);

                        if (_riding.IsRiding && _riding.MountedBike != null && Time.unscaledTime >= _nextTransformSyncTick)
                        {
                            _nextTransformSyncTick = Time.unscaledTime + 0.05f;
                            SendRiderTransformSync(_riding.MountedBike);
                        }
                    }
                }
                else if (canActInWorld)
                {
                    TickOnFootInteractions(cfg, gameHours, localId, localName);
                }
                else
                {
                    _hud?.HidePrompt();
                }
            }
            catch (Exception ex) { LogThrottled("RideInteract", ex); }

            // 8. Riding telemetry & chase alert banner
            try
            {
                _hud?.UpdateRidingTelemetry(
                    _riding.IsRiding,
                    _riding.MountedBike?.State,
                    _riding.CurrentKinematics,
                    _police.IsLocalPlayerChased,
                    _police.LocalEscapeCountdownSec);
            }
            catch (Exception ex) { LogThrottled("Telemetry", ex); }

            // 9. Host auto-save & final cursor lock reconciliation (dual-monitor safe + menu safe!)
            try { _spawner.TickAutoSave(isAuthority); } catch (Exception ex) { LogThrottled("AutoSave", ex); }
            try
            {
                bool curMenuActive = IsMenuActive();
                bool curVanillaWants = curMenuActive || IsVanillaGuiActive() || IsInConversation() || IsChatActive();
                bool curModModal = IsAnyLockpickOrChoiceModalOpen() || IsRenameModalOpen() || (_debugView != null && _debugView.IsOpen);
                ReconcileCursorState(curMenuActive, curVanillaWants, curModModal);
            }
            catch { }
        }

        public void TickLateUpdate()
        {
            if (!_wasInGame || !_loggedMapReady)
                return;

            try
            {
                _riding.LateUpdateRiding(Time.deltaTime);
                _remoteRiders.UpdateRemoteBikesAndRiders(_spawner.LiveBikes, ResolveLocalPlayerId(), Time.deltaTime);
            }
            catch (Exception ex)
            {
                LogThrottled("LateUpdate", ex);
            }
        }

        // =========================================================================
        // Temporary Debug Testing Mode (F9)
        // =========================================================================
        private void TickDebugMode(BikeTuningConfig cfg, float gameHours, string localId, string localName, bool escPressedThisFrame)
        {
            if (!BikePlugin.Settings.EnableDebugTestingMode.Value)
                return;

            _debug.TickStatLock();

            if (!IsMenuActive() && !IsChatActive() && !IsAnyLockpickOrChoiceModalOpen() && !IsRenameModalOpen())
            {
                if (Input.GetKeyDown(BikePlugin.Settings.ToggleDebugPanelKey.Value) && _debugView != null)
                {
                    _debugView.SetOpen(!_debugView.IsOpen);
                    SyncCursorForModals();
                    _nextDebugRefreshTick = 0f;
                }
                else if (_debugView != null && _debugView.IsOpen && escPressedThisFrame)
                {
                    BikeGameHooks.SuppressEscapeMenuUntil = Time.unscaledTime + 0.35f;
                    _debugView.SetOpen(false);
                    SyncCursorForModals();
                }
            }

            if (_debugView != null && _debugView.IsOpen && Time.unscaledTime >= _nextDebugRefreshTick)
            {
                _nextDebugRefreshTick = Time.unscaledTime + 0.35f;
                _debugView.RefreshTelemetry(
                    _debug.LockAllStatsEnabled,
                    _spawner.FreeRoamBikesUnlocked,
                    _spawner.LiveBikes.Count,
                    _police.CountActivePoliceNpcs(),
                    AntonBridge.GetAntonReputation(),
                    AntonBridge.GetPlayerCash(),
                    AntonBridge.GetBobbyPinCount(),
                    AntonBridge.GetLocalSkillLevel(Skill.Type.LockPicking));
            }
        }

        private BikeDebugCallbacks BuildDebugCallbacks() => new()
        {
            OnToggleLockStats = () =>
            {
                _debug.LockAllStatsEnabled = !_debug.LockAllStatsEnabled;
                if (_debug.LockAllStatsEnabled) BikeDebugHelper.RefillAllSurvivalStats();
#if HOBOBIKE_EN
                _debugView?.ShowStatus(_debug.LockAllStatsEnabled ? "Locked all survival stats (full HP/Stamina/Food/Warmth, 0 debuffs)" : "Stat lock disabled");
#else
                _debugView?.ShowStatus(_debug.LockAllStatsEnabled ? "✓ 已锁定全部生存状态（满血/满体力/满温饱/零负面）" : "已关闭状态锁定");
#endif
                _nextDebugRefreshTick = 0f;
            },
            OnRefillStats = () =>
            {
                BikeDebugHelper.RefillAllSurvivalStats();
#if HOBOBIKE_EN
                _debugView?.ShowStatus("Refilled Health, Food, Morale, Energy, Warmth, Stamina and cleared all debuffs");
#else
                _debugView?.ShowStatus("已补满生命、饱食、士气、精力、温暖、体力并清除全部负面状态");
#endif
            },
            OnAddCrowns = () =>
            {
                _debugView?.ShowStatus(BikeDebugHelper.AddCrowns(2000));
                _nextDebugRefreshTick = 0f;
            },
            OnZeroCrowns = () =>
            {
                _debugView?.ShowStatus(BikeDebugHelper.ZeroCrowns());
                _nextDebugRefreshTick = 0f;
            },
            OnAddAntonRep = () =>
            {
                _debugView?.ShowStatus(BikeDebugHelper.AddAntonReputation(30));
                _nextDebugRefreshTick = 0f;
            },
            OnGiveBobbyPins = () =>
            {
                _debugView?.ShowStatus(BikeDebugHelper.GiveBobbyPins(10));
                _nextDebugRefreshTick = 0f;
            },
            OnBoostSkills = () =>
            {
                _debugView?.ShowStatus(BikeDebugHelper.BoostLockAndStealSkills(2));
                _nextDebugRefreshTick = 0f;
            },
            OnToggleUnlockFreeRoam = () =>
            {
                bool next = !_spawner.FreeRoamBikesUnlocked;
                _spawner.DebugSetUnlocked(next);
                if (next)
                {
                    var cfg = BikePlugin.Settings.BuildTuningConfig();
                    var spawned = _spawner.MaintainCityPopulation(GetCurrentGameHours(), cfg, _ => false);
#if HOBOBIKE_EN
                    _debugView?.ShowStatus($"Force-unlocked free-roam bikes! Spawned {spawned.Count} bikes across the city");
#else
                    _debugView?.ShowStatus($"✓ 已强制解锁自由偷车！全城已补刷 {spawned.Count} 辆自行车");
#endif
                }
                else
                {
#if HOBOBIKE_EN
                    _debugView?.ShowStatus("Switched to locked state (requires completing Anton's bike theft quest)");
#else
                    _debugView?.ShowStatus("已切换为未解锁状态（需完成安东偷车任务解锁）");
#endif
                }
                _nextDebugRefreshTick = 0f;
            },
            OnSpawnBikeTier = tier =>
            {
                var pos = GetLocalPlayerPos();
                var cam = BikeRidingBridge.ResolveActiveCamera();
                Vector3 fwd = cam != null ? cam.transform.forward : Vector3.forward;
                fwd.y = 0f;
                if (fwd.sqrMagnitude < 0.01f) fwd = Vector3.forward; else fwd.Normalize();

                Vector3 spawnPos = new Vector3(pos.X, pos.Y, pos.Z) + fwd * 3.2f;
                if (Physics.Raycast(new Vector3(spawnPos.x, spawnPos.y + 4f, spawnPos.z), Vector3.down, out var hit, 12f))
                    spawnPos.y = hit.point.y;

                float yaw = Mathf.Atan2(fwd.x, fwd.z) * Mathf.Rad2Deg + 90f;
                var inst = _spawner.DebugSpawnStreetBike(new Vec3(spawnPos.x, spawnPos.y, spawnPos.z), yaw, tier, GetCurrentGameHours());
                if (_net.IsHostAuthority)
                    _net.BroadcastToModPeers(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = inst.State }, reliable: true);

#if HOBOBIKE_EN
                _debugView?.ShowStatus($"Spawned [{BikeLocale.BikeNounWithTier(inst.State.Stats.Quality)}] 3m ahead ({inst.State.Stats.LockDisplayName} {inst.State.Stats.LockStarsString}). Close F9 and press E to lockpick!");
#else
                _debugView?.ShowStatus($"已在身前 3m 刷出【{inst.State.Stats.TierDisplayName}自行车】({inst.State.Stats.LockDisplayName} {inst.State.Stats.LockStarsString})，按 F9 关面板靠近按 E 撬锁！");
#endif
                _nextDebugRefreshTick = 0f;
            },
            OnDamageNearestBike = () =>
            {
                var target = _riding.MountedBike ?? _spawner.FindNearestBike(GetLocalPlayerPos(), 10f);
                if (target == null)
                {
#if HOBOBIKE_EN
                    _debugView?.ShowStatus("No bicycle found within 10m");
#else
                    _debugView?.ShowStatus("附近 10m 内没有找到自行车");
#endif
                    return;
                }
                target.State.Durability = Mathf.Max(1f, Mathf.Round(target.State.Stats.MaxDurability * 0.15f));
                _spawner.MarkSaveDirty();
#if HOBOBIKE_EN
                _debugView?.ShowStatus($"Set #{target.State.NetId} durability to {target.State.Durability:0}/{target.State.Stats.MaxDurability:0} (test [G] emergency repair or Anton repair)");
#else
                _debugView?.ShowStatus($"已将 #{target.State.NetId} 耐久设为 {target.State.Durability:0}/{target.State.Stats.MaxDurability:0}（可测 [G] 应急抢修或安东修车）");
#endif
            },
            OnSummonPoliceNearby = () =>
            {
                bool ok = _police.DebugSummonCopNearby(GetLocalPlayerPos(), 13f);
#if HOBOBIKE_EN
                _debugView?.ShowStatus(ok
                    ? "Moved nearest patrol cop 13m away! Lockpick to test warning/watch/resist, or ride a stolen bike to trigger pursuit!"
                    : "No patrol cop NPC currently loaded (try moving to a main street or square)");
#else
                _debugView?.ShowStatus(ok
                    ? "已将最近巡警调至你 13m 外！撬锁可测原版喊话/监视/拒捕对话，骑黑车可测直接追捕！"
                    : "地图当前未刷新巡警 NPC（请到商业街/广场等主干道再试）");
#endif
            },
            OnTeleportToAnton = () =>
            {
                if (!BikeDebugHelper.TryFindAntonPosition(out var antonPos))
                {
#if HOBOBIKE_EN
                    _debugView?.ShowStatus("Could not locate Anton's coordinates (make sure city NPCs are loaded)");
#else
                    _debugView?.ShowStatus("未定位到安东坐标（请确保地图 NPC 已加载）");
#endif
                    return;
                }
                WorldBikeInstance? bringBike = _riding.IsRiding
                    ? _riding.Dismount(false, GetCurrentGameHours())
                    : _spawner.FindNearestBike(GetLocalPlayerPos(), 10f, b => b.LegalStatus != BikeLegalStatus.StreetLocked);

                bool ok = BikeDebugHelper.TeleportPlayerAndBike(antonPos, bringBike);
                if (ok)
                {
                    _debugView?.SetOpen(false);
                    SyncCursorForModals();
#if HOBOBIKE_EN
                    _hud?.ShowToast(bringBike != null ? "Teleported to Anton with your bike! Talk to him to test launder/fence/repair." : "Teleported near Anton!", 4.5f);
#else
                    _hud?.ShowToast(bringBike != null ? "已携带你的自行车传送至安东附近！快与安东对话测试洗白/销赃/修车" : "已传送至安东附近！", 4.5f);
#endif
                }
                else
                {
#if HOBOBIKE_EN
                    _debugView?.ShowStatus("Teleport failed, please retry");
#else
                    _debugView?.ShowStatus("传送失败，请重试");
#endif
                }
            },
            OnSimulateTheftAlert = () =>
            {
                string localId = ResolveLocalPlayerId();
                WorldBikeState? owned = null;
                foreach (var inst in _spawner.LiveBikes.Values)
                {
                    if (inst.State.IsLaundered &&
                        !inst.State.IsStoredWithAnton &&
                        string.Equals(inst.State.OwnerPlayerId, localId, StringComparison.Ordinal))
                    {
                        owned = inst.State;
                        break;
                    }
                }
                if (owned == null)
                {
#if HOBOBIKE_EN
                    _debugView?.ShowStatus("Launder and park 1 owned bike on the street first before simulating a thief!");
#else
                    _debugView?.ShowStatus("请先在安东处洗白并停放 1 辆属于自己的自行车在城中街头，再模拟他人强撬！");
#endif
                    return;
                }

                bool stagedNpc = _police.TryStageSimulatedThiefAtBike(owned, out string simId, out string simName);
                owned.ActiveLockpickerPlayerId = simId;
                owned.ActiveLockpickerName = simName;
                _audio.PlayPoliceWhistle();
#if HOBOBIKE_EN
                _hud?.ShowToast(
                    stagedNpc
                        ? $"ALERT: {simName} is picking your legal bike! Aim at it and press [E] to call cops."
                        : $"ALERT: {simName} is picking your legal bike! Get close and press [E] to call cops.",
                    7.0f, true);
                _debugView?.ShowStatus(stagedNpc
                    ? "Staged a real street NPC picking your legal bike! Close F9, aim at the bike, and press [E] to summon a real patrol cop!"
                    : "Simulated theft alert triggered! Close F9, aim at your legal bike, and press [E] to call cops!");
#else
                _hud?.ShowToast(
                    stagedNpc
                        ? $"警报：{simName} 正在撬你的合法自行车，瞄准按 [E] 呼叫巡警。"
                        : $"警报：{simName} 正在撬你的合法自行车，靠近按 [E] 呼叫巡警。",
                    7.0f, true);
                _debugView?.ShowStatus(stagedNpc
                    ? "已将一名真实路人 NPC 调到你的洗白车旁模拟撬锁！关面板瞄准车辆按 [E] 召唤真巡警现场追捕！"
                    : "已触发模拟强撬！按 F9 关面板瞄准洗白车按 [E] 体验现场报警！");
#endif
            },
            OnCloseRequested = () =>
            {
                _debugView?.SetOpen(false);
                SyncCursorForModals();
            }
        };

        // =========================================================================
        // Host-Authoritative World Systems
        // =========================================================================
        private void TickHostWorldSystems(float dt, BikeTuningConfig cfg, float gameHours, string localId)
        {
            if (Time.unscaledTime >= _nextPopulationTick)
            {
                _nextPopulationTick = Time.unscaledTime + 3.0f;
                bool wasUnlocked = _spawner.FreeRoamBikesUnlocked;
                bool nowUnlocked = _spawner.RefreshUnlockStateFromVanillaQuests();

                if (!wasUnlocked && nowUnlocked)
                {
#if HOBOBIKE_EN
                    _hud?.ShowToast("Free-roam bike theft unlocked · City bicycles are now spawning", 5.0f);
#else
                    _hud?.ShowToast("自由偷车已解锁 · 全城自行车开始持续刷新", 5.0f);
#endif
                    BroadcastFullSnapshot();
                }

                if (nowUnlocked)
                {
                    var spawned = _spawner.MaintainCityPopulation(gameHours, cfg, pos => IsAnyPlayerNear(pos, 25f));
                    for (int i = 0; i < spawned.Count; i++)
                        _net.BroadcastToModPeers(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = spawned[i] }, reliable: true);
                }
            }

            // Periodic fleet lifecycle tick (~every 5s):
            // 1) Legacy timestamp init for migrated saves
            // 2) Long-unused street laundered bikes stolen by unseen thief (Anton-stored bikes immune!)
            // 3) Excess (>12) & stale (>=12h) untouched wild bikes rotated/pruned away from players
            if (Time.unscaledTime >= _nextFleetLifecycleTick)
            {
                _nextFleetLifecycleTick = Time.unscaledTime + 5.0f;
                _spawner.CollectAllStatesNonAlloc(_allStatesScratch);

                if (FleetLifecycleRules.EnsureLegacyTimestampsInitialized(_allStatesScratch, gameHours))
                    _spawner.MarkSaveDirty();

                var unusedStolen = FleetLifecycleRules.FindLongUnusedLaunderedBikes(
                    _allStatesScratch, gameHours, cfg.LaunderedStreetUnusedStealHours);
                for (int i = 0; i < unusedStolen.Count; i++)
                {
                    var stolen = unusedStolen[i];
                    if (string.Equals(stolen.OwnerPlayerId, localId, StringComparison.Ordinal))
                        _hud?.ShowToast(FormatStolenBikeToast(stolen), 5.5f, isUrgentRed: true);
                    HostRemoveAndBroadcastBike(stolen.NetId, BikeRemoveReason.StolenByUnseenThief, stolen.OwnerPlayerId);
                }

                _playerPositionsScratch.Clear();
                for (int i = 0; i < _playersScratch.Count; i++)
                    _playerPositionsScratch.Add(_playersScratch[i].Position);

                var wildToDespawn = FleetLifecycleRules.FindWildBikesToRotateOrPrune(
                    _allStatesScratch, _playerPositionsScratch, gameHours, cfg);
                for (int i = 0; i < wildToDespawn.Count; i++)
                {
                    HostRemoveAndBroadcastBike(wildToDespawn[i].NetId, BikeRemoveReason.WildRotated, string.Empty);
                }
            }

            if (Time.unscaledTime >= _nextAbandonedSweepTick)
            {
                _nextAbandonedSweepTick = Time.unscaledTime + 8.0f;
                _spawner.CollectAllStatesNonAlloc(_allStatesScratch);
                var expired = PoliceEnforcementRules.FindAbandonedBikesToConfiscate(
                    _allStatesScratch, gameHours, cfg.AbandonedBikeTimeoutHours, pos => IsAnyPlayerNear(pos, 24f));

                for (int i = 0; i < expired.Count; i++)
                    HostRemoveAndBroadcastBike(expired[i], BikeRemoveReason.AbandonedSweep, string.Empty);
            }

            _police.TickHostEnforcement(
                dt,
                cfg,
                _spawner.LiveBikes,
                _playersScratch,
                localId,
                onConfiscateBike: (bikeId, reason, offenderId) => HostRemoveAndBroadcastBike(bikeId, reason, offenderId),
                onBroadcastPoliceEvent: (copId, bikeId, targetId, kind, prog, val, msg) =>
                {
                    _police.ApplyClientPoliceBroadcast(
                        kind, targetId, localId, bikeId, prog, val, msg,
                        _spawner.LiveBikes, _audio,
                        (t, red) => _hud?.ShowToast(t, 4.5f, red),
                        (appVal, bId) => HandleLocalPlayerArrested(appVal, bId, cfg, gameHours, localId),
                        onLocalChaseStarted: HandleLocalPoliceChaseStarted,
                        onLocalConfrontationStarted: HandleLocalConfrontationStarted);

                    _net.BroadcastToModPeers(new BikePacket
                    {
                        Op = BikePacketOp.PoliceAlertBroadcast,
                        IntValue1 = copId,
                        BikeNetId = bikeId,
                        TargetPlayerId = targetId,
                        SubCode = (byte)kind,
                        FloatValue1 = prog,
                        IntValue2 = val,
                        TextMessage = msg
                    }, reliable: kind != PoliceBroadcastKind.ImpoundTick);
                });
        }

        // =========================================================================
        // On-Foot World Bike Interactions (STRICT Crosshair Raycast Aiming!)
        // =========================================================================
        private void TickOnFootInteractions(BikeTuningConfig cfg, float gameHours, string localId, string localName)
        {
            Vec3 playerPos = GetLocalPlayerPos();
            var cam = BikeRidingBridge.ResolveActiveCamera();

            // Strict crosshair aim onto a bike within 3.6m (throttled to 20 Hz to avoid 450 raycasts/s + IL2CPP wrapper GC;
            // forces an immediate live refresh on any interaction keypress so controls stay 0ms responsive!)
            bool anyActionKeyDown =
                Input.GetKeyDown(BikePlugin.Settings.InteractBikeKey.Value) ||
                Input.GetKeyDown(BikePlugin.Settings.ToggleTeammatePermKey.Value) ||
                Input.GetKeyDown(BikePlugin.Settings.RenameBikeKey.Value) ||
                Input.GetKeyDown(BikePlugin.Settings.UnstickBikeKey.Value) ||
                Input.GetKeyDown(BikePlugin.Settings.EmergencyRepairKey.Value);

            float nowAimT = Time.unscaledTime;
            if (anyActionKeyDown || nowAimT >= _nextAimRaycastTick)
            {
                _nextAimRaycastTick = nowAimT + 0.05f;
                _cachedAimedBike = _spawner.FindCrosshairAimedBike(cam, maxDistance: 3.6f, b => !b.IsBeingRidden);
            }
            else if (_cachedAimedBike != null)
            {
                var cst = _cachedAimedBike.State;
                if (_cachedAimedBike.RootGo == null ||
                    cst == null ||
                    cst.IsBeingRidden ||
                    cst.IsStoredWithAnton ||
                    !_spawner.LiveBikes.ContainsKey(cst.NetId))
                {
                    _cachedAimedBike = null;
                }
            }

            var aimedBike = _cachedAimedBike;
            if (aimedBike == null)
            {
                // Still allow catching a thief on your own bike if you are within 4.5m and aiming toward the bike/thief!
                foreach (var inst in _spawner.LiveBikes.Values)
                {
                    var st = inst.State;
                    if (!st.IsLaundered || !string.Equals(st.OwnerPlayerId, localId, StringComparison.Ordinal) || !st.IsBeingLockpicked)
                        continue;

                    Vec3 thiefPos = ResolvePlayerPosOrFallback(st.ActiveLockpickerPlayerId, st.Position);
                    if (OwnershipAndTheftRules.CanOwnerCallPoliceOnThief(st, localId, playerPos, thiefPos) &&
                        IsCameraLookingNear(cam, st.Position, maxAngleDeg: 26f))
                    {
#if HOBOBIKE_EN
                        string fallbackThief = "Thief";
#else
                        string fallbackThief = "盗贼";
#endif
                        _hud?.ShowCatchThiefPrompt(
                            string.IsNullOrEmpty(st.ActiveLockpickerName) ? fallbackThief : st.ActiveLockpickerName,
                            st.GetDisplayName());

                        if (Input.GetKeyDown(BikePlugin.Settings.InteractBikeKey.Value))
                            RequestCallPoliceOnThief(st.NetId, localId, st.ActiveLockpickerPlayerId, playerPos, cfg);
                        return;
                    }
                }

                _hud?.HidePrompt();
                return;
            }

            var bikeState = aimedBike.State;

            // Priority: If aiming at your own laundered bike while an unauthorized thief is actively picking it -> Call Police!
            if (bikeState.IsLaundered &&
                string.Equals(bikeState.OwnerPlayerId, localId, StringComparison.Ordinal) &&
                bikeState.IsBeingLockpicked)
            {
                Vec3 thiefPos = ResolvePlayerPosOrFallback(bikeState.ActiveLockpickerPlayerId, bikeState.Position);
                if (OwnershipAndTheftRules.CanOwnerCallPoliceOnThief(bikeState, localId, playerPos, thiefPos))
                {
#if HOBOBIKE_EN
                    string fallbackThief = "Thief";
#else
                    string fallbackThief = "盗贼";
#endif
                    _hud?.ShowCatchThiefPrompt(
                        string.IsNullOrEmpty(bikeState.ActiveLockpickerName) ? fallbackThief : bikeState.ActiveLockpickerName,
                        bikeState.GetDisplayName());

                    if (Input.GetKeyDown(BikePlugin.Settings.InteractBikeKey.Value))
                        RequestCallPoliceOnThief(bikeState.NetId, localId, bikeState.ActiveLockpickerPlayerId, playerPos, cfg);
                    return;
                }
            }

            var nearBike = aimedBike;
            var access = OwnershipAndTheftRules.EvaluateRideAccess(bikeState, localId);
            if (Time.unscaledTime >= _nextBobbyPinCacheTick)
            {
                _nextBobbyPinCacheTick = Time.unscaledTime + 0.45f;
                _cachedBobbyPinCount = AntonBridge.GetBobbyPinCount();
            }
            _hud?.ShowBikePrompt(bikeState, localId, access, _cachedBobbyPinCount);

            if (Input.GetKeyDown(BikePlugin.Settings.InteractBikeKey.Value))
            {
                if (access == RideAccessResult.AllowedLegal || access == RideAccessResult.AllowedIllegal)
                {
                    RequestMountBike(nearBike, gameHours, localId);
                }
                else if (access == RideAccessResult.RequiresLockpickStreet || access == RideAccessResult.RequiresLockpickOwned)
                {
                    int livePins = AntonBridge.GetBobbyPinCount();
                    _cachedBobbyPinCount = livePins;
                    int needGrit = AntonBridge.GetRequiredGritForLockStars(bikeState.Stats.LockStars);
                    if (bikeState.Stats.LockKind == BikeLockKind.HeavyULock && livePins <= 0 && AntonBridge.GetPlayerGrit() < needGrit)
                    {
#if HOBOBIKE_EN
                        _hud?.ShowToast($"Need a Lockpick for pin locks, or {needGrit} Willpower to force-open.", 3.5f, true);
#else
                        _hud?.ShowToast($"撬弹子锁需要发夹，或消耗 {needGrit} 点毅力强开。", 3.5f, true);
#endif
                    }
                    else
                        RequestStartLockpick(nearBike, localId, localName);
                }
                return;
            }

            if (Input.GetKeyDown(BikePlugin.Settings.ToggleTeammatePermKey.Value) &&
                bikeState.IsLaundered &&
                string.Equals(bikeState.OwnerPlayerId, localId, StringComparison.Ordinal))
            {
                RequestToggleTeammatePermission(bikeState.NetId, localId);
                return;
            }

            if (Input.GetKeyDown(BikePlugin.Settings.RenameBikeKey.Value) &&
                bikeState.IsLaundered &&
                string.Equals(bikeState.OwnerPlayerId, localId, StringComparison.Ordinal) &&
                _renameModal != null)
            {
                _hud?.HidePrompt();
                _renameModal.Open(
                    bikeState.NetId,
                    bikeState.CustomName,
                    BikeLocale.DefaultBikeDisplayName(bikeState.Stats?.Quality, bikeState.NetId));
                SyncCursorForModals();
                return;
            }

            if (Input.GetKeyDown(BikePlugin.Settings.UnstickBikeKey.Value) && bikeState.LegalStatus != BikeLegalStatus.StreetLocked)
            {
                var pPosV = new Vector3(playerPos.X, playerPos.Y, playerPos.Z);
                if (_riding.TryUnstickNearbyBike(nearBike, pPosV, out var newPos, out float newYaw))
                {
#if HOBOBIKE_EN
                    _hud?.ShowToast("Uprighted and unstuck the bicycle.", 2.2f);
#else
                    _hud?.ShowToast("已将自行车扶正并推离卡点。", 2.2f);
#endif
                    if (_net.IsHostAuthority)
                    {
                        _spawner.MarkSaveDirty();
                        _net.BroadcastToModPeers(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = bikeState }, reliable: true);
                    }
                    else
                    {
                        _net.SendToHost(new BikePacket
                        {
                            Op = BikePacketOp.ReqUnstickBike,
                            BikeNetId = bikeState.NetId,
                            PlayerId = localId,
                            Position = newPos,
                            FloatValue1 = newYaw
                        }, reliable: true);
                    }
                }
                return;
            }

            if (Input.GetKeyDown(BikePlugin.Settings.EmergencyRepairKey.Value) &&
                bikeState.LegalStatus != BikeLegalStatus.StreetLocked &&
                bikeState.DurabilityRatio < 0.30f)
            {
                if (AntonBridge.TryChangePlayerCash(-5))
                {
                    float targetDur = Mathf.Ceil(bikeState.Stats.MaxDurability * 0.32f);
                    bikeState.Durability = targetDur;
#if HOBOBIKE_EN
                    _hud?.ShowToast($"Spent 5 cr for an emergency chain patch (durability {targetDur:0}/{bikeState.Stats.MaxDurability:0}).", 3.0f);
#else
                    _hud?.ShowToast($"已花 5 cr 应急接好车链（耐久恢复至 {targetDur:0}/{bikeState.Stats.MaxDurability:0}）。", 3.0f);
#endif
                    if (_net.IsHostAuthority)
                    {
                        _spawner.MarkSaveDirty();
                        _net.BroadcastToModPeers(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = bikeState }, reliable: true);
                    }
                    else
                    {
                        _net.SendToHost(new BikePacket
                        {
                            Op = BikePacketOp.ReqRideStateChange,
                            BikeNetId = bikeState.NetId,
                            PlayerId = localId,
                            BoolFlag1 = false,
                            Position = bikeState.Position,
                            FloatValue1 = bikeState.YawDegrees,
                            FloatValue2 = targetDur
                        }, reliable: true);
                    }
                }
                else
                {
#if HOBOBIKE_EN
                    _hud?.ShowToast("Emergency chain repair costs 5 cr — not enough crowns!", 3.0f, true);
#else
                    _hud?.ShowToast("应急抢修材料费需要 5 cr，克朗不足！", 3.0f, true);
#endif
                }
            }
        }

        // =========================================================================
        // Dual Lockpicking Minigames & Vanilla Bike Quest Integration
        // =========================================================================
        private bool HandleVanillaBikeIntercept(HBT_QPM_Bike vanillaBike)
        {
            if (!_spawner.FreeRoamBikesUnlocked)
                return false;

            if (_riding.IsRiding || IsAnyLockpickOrChoiceModalOpen())
                return true;

            var spot = _spawner.FindSpotByVanillaBike(vanillaBike);
            if (spot == null)
                return false;

            var stats = BikeStatGenerator.Generate(Environment.TickCount ^ spot.SpotKey.GetHashCode(), null, spot.IsLuxurySpot);
            if (stats.LockKind == BikeLockKind.HeavyULock && AntonBridge.GetBobbyPinCount() <= 0)
            {
#if HOBOBIKE_EN
                _hud?.ShowToast("Need at least 1 Lockpick to pick a heavy U-lock!", 3.5f, true);
#else
                _hud?.ShowToast("撬重型 U 型弹子锁至少需要 1 枚开锁器/发夹！", 3.5f, true);
#endif
                return true;
            }

            _pickingVanillaSpot = spot;
            _pickingTempState = new WorldBikeState
            {
                NetId = 0,
                SpawnSpotKey = spot.SpotKey,
                Stats = stats,
                Durability = stats.MaxDurability,
                LegalStatus = BikeLegalStatus.StreetLocked,
                LockSeed = Environment.TickCount,
                Position = spot.Position,
                YawDegrees = spot.YawDegrees,
                PaintRgba = stats.DefaultPaintRgba
            };
            _pickingBikeNetId = 0;
            _pickingOwnedOtherPlayerBike = false;

            OpenMinigameForBike(_pickingTempState, isStealingOwned: false);
            return true;
        }

        private void RequestStartLockpick(WorldBikeInstance bike, string localId, string localName)
        {
            if (_net.IsHostAuthority)
            {
                var check = OwnershipAndTheftRules.CanStartLockpick(bike.State, localId);
                if (!check.Allowed)
                {
                    _hud?.ShowToast(check.Reason, 3.0f, true);
                    return;
                }

                HostBeginLockpickSession(bike.State, localId, localName, check.NotifyOwner, check.OwnerPlayerId);
                BeginLocalLockpickUi(bike.State, check.NotifyOwner);
            }
            else
            {
                _net.SendToHost(new BikePacket
                {
                    Op = BikePacketOp.ReqStartLockpick,
                    BikeNetId = bike.State.NetId,
                    PlayerId = localId,
                    PlayerName = localName
                }, reliable: true);
            }
        }

        private void BeginLocalLockpickUi(WorldBikeState bike, bool isStealingOwned)
        {
            _pickingBikeNetId = bike.NetId;
            _pickingVanillaSpot = null;
            _pickingTempState = null;
            _pickingOwnedOtherPlayerBike = isStealingOwned;
            OpenMinigameForBike(bike, isStealingOwned);
        }

        private void OpenMinigameForBike(WorldBikeState bike, bool isStealingOwned)
        {
            int lpSkill = AntonBridge.GetLocalSkillLevel(Skill.Type.LockPicking);
            int stSkill = AntonBridge.GetLocalSkillLevel(Skill.Type.Stealing);
            string label = BikeLocale.BikeNounWithTier(bike.Stats.Quality);

            if (bike.Stats.LockKind == BikeLockKind.ChainDial)
            {
                var eng = new DialLockEngine(bike.Stats.LockStars, bike.LockSeed, lpSkill, stSkill);
                _dialView?.Open(eng, label, isStealingOwned);
            }
            else
            {
                var eng = new ULockPinEngine(bike.Stats.LockStars, bike.LockSeed, lpSkill, stSkill);
                _uLockView?.Open(eng, label, AntonBridge.GetBobbyPinCount(), isStealingOwned);
            }

            // Record lockpick context & activate 100% NATIVE vanilla crime witness flag (just like vanilla HBT_QPM_Lock.StartUnlock!):
            // Both patrolling cops AND vanilla witness NPCs (including smoking residents/workers) now warn -> monitor / confront naturally!
            _lastLockpickBikeNetId = bike.NetId;
            _lastLockpickAppraisedValue = bike.Stats != null ? bike.Stats.AppraisedValue : 115;
            _lastLockpickActiveAt = Time.unscaledTime;
            SetVanillaCrimeBehavior(true);

            _nextPresenceCollectTick = 0f;
            SyncCursorForModals();
        }

        private void TickActiveLockpickMinigame(float dt, BikeTuningConfig cfg, float gameHours, string localId)
        {
            WorldBikeState? targetState = _pickingTempState;
            if (targetState == null && _spawner.LiveBikes.TryGetValue(_pickingBikeNetId, out var inst))
                targetState = inst.State;

            if (targetState == null)
            {
                AbortActiveLockpickAndModals(notifyHost: false);
                return;
            }

            // ZERO per-frame NPC/cop scanning during lockpicking (threat radar UI was removed; scanning SyncNPC 90x/s caused IL2CPP GC freezes!)
            int result = 0;

            if (_dialView != null && _dialView.IsOpen)
            {
                result = _dialView.TickAndHandleInput(dt, _audio, 999f, string.Empty);
            }
            else if (_uLockView != null && _uLockView.IsOpen)
            {
                result = _uLockView.TickAndHandleInput(
                    dt,
                    _audio,
                    999f,
                    string.Empty,
                    onPickBrokenLoudSnap: () =>
                    {
                        AntonBridge.ConsumeOneBobbyPin();
                        _nextBobbyPinCacheTick = 0f;
                    });
            }
            else
            {
                return;
            }

            if (result == 0)
                return;

            if (result < 0)
            {
                if (result == -2)
                {
#if HOBOBIKE_EN
                    _hud?.ShowToast("Out of Lockpicks — lockpicking failed!", 3.5f, true);
#else
                    _hud?.ShowToast("背包里没有剩余发夹了，开锁失败！", 3.5f, true);
#endif
                }
                AbortActiveLockpickAndModals(notifyHost: true);
                return;
            }

            AntonBridge.AwardLockpickSkillExp(targetState.Stats.LockStars);
            CompleteLocalLockpickSuccess(targetState, cfg, gameHours, localId);
        }

        private void CompleteLocalLockpickSuccess(WorldBikeState targetState, BikeTuningConfig cfg, float gameHours, string localId)
        {
            // Lock is now picked -> clear vanilla crime flag immediately (just like vanilla HBT_QPM_Lock.Unlocked!)
            SetVanillaCrimeBehavior(false);
            _lastLockpickActiveAt = Time.unscaledTime;

            bool hasActiveQuest = _spawner.HasActiveAntonBikeQuest(out uint questItemId);
            bool eligibleForQuestChoice = hasActiveQuest && !_pickingOwnedOtherPlayerBike && targetState.LegalStatus == BikeLegalStatus.StreetLocked;

            if (eligibleForQuestChoice && _questOrRideModal != null)
            {
                _questOrRideModal.Open(targetState.Stats, takeToBag =>
                {
                    FinalizeLockpickChoice(targetState, takeToBag, questItemId, cfg, gameHours, localId);
                });
                SyncCursorForModals();
            }
            else
            {
                FinalizeLockpickChoice(targetState, takeToInventory: false, questItemId, cfg, gameHours, localId);
            }
        }

        private void FinalizeLockpickChoice(
            WorldBikeState targetState,
            bool takeToInventory,
            uint questItemId,
            BikeTuningConfig cfg,
            float gameHours,
            string localId)
        {
            uint netId = _pickingBikeNetId;
            var vanillaSpot = _pickingVanillaSpot;
            var tempState = _pickingTempState;

            _pickingBikeNetId = 0;
            _pickingVanillaSpot = null;
            _pickingTempState = null;
            _pickingOwnedOtherPlayerBike = false;
            _nextPresenceCollectTick = 0f;
            SyncCursorForModals();

            if (takeToInventory)
            {
                uint itemId = vanillaSpot != null && vanillaSpot.VanillaReceiveItemId != 0
                    ? vanillaSpot.VanillaReceiveItemId
                    : (targetState.Stats.ModelArchetype == BikeModelArchetype.Luxury && _spawner.DefaultLuxuryQuestItemId != 0
                        ? _spawner.DefaultLuxuryQuestItemId
                        : questItemId);

                bool granted = AntonBridge.TryGrantVanillaQuestBikeItem(itemId);
#if HOBOBIKE_EN
                _hud?.ShowToast(granted ? "Stashed the stolen quest bike in your bag — deliver it to Anton!" : "Not enough inventory space for the quest bike!", 4.0f, !granted);
#else
                _hud?.ShowToast(granted ? "已将偷来的任务自行车装入背包，快送去给安东！" : "背包空间不足，无法装入任务自行车！", 4.0f, !granted);
#endif

                if (vanillaSpot?.VanillaBikeComponent != null)
                {
                    try { vanillaSpot.VanillaBikeComponent.parent?.DeactivateModel(vanillaSpot.VanillaBikeComponent.bitMaskPosition); } catch { }
                }
                else if (netId != 0)
                {
                    if (_net.IsHostAuthority)
                    {
                        _spawner.SetSpotRespawnCooldown(targetState.SpawnSpotKey, gameHours, cfg);
                        HostRemoveAndBroadcastBike(netId, BikeRemoveReason.TakenToQuestInventory, localId);
                    }
                    else
                    {
                        _net.SendToHost(new BikePacket { Op = BikePacketOp.LockpickEnded, BikeNetId = netId, PlayerId = localId, BoolFlag1 = true, BoolFlag2 = true }, reliable: true);
                    }
                }
                return;
            }

            var st = targetState.Stats;
#if HOBOBIKE_EN
            _hud?.ShowToast(
                $"Unlocked · {BikeLocale.BikeNounWithTier(st.Quality)} (Est. {st.AppraisedValue} cr · Hot bike — watch for cops)",
                4.5f);
#else
            _hud?.ShowToast(
                $"解锁成功 · {st.TierDisplayName}自行车（估值 {st.AppraisedValue} 克朗 · 黑车留意巡警）",
                4.5f);
#endif

            if (vanillaSpot != null && tempState != null)
            {
                try { vanillaSpot.VanillaBikeComponent?.parent?.DeactivateModel(vanillaSpot.VanillaBikeComponent.bitMaskPosition); } catch { }
                if (_net.IsHostAuthority)
                {
                    tempState.NetId = _spawner.AllocateNextNetId();
                    tempState.SpawnSpotKey = string.Empty;
                    OwnershipAndTheftRules.ApplyLockpickSuccess(tempState, localId, gameHours);
                    var inst = _spawner.UpsertBikeFromState(tempState);
                    _spawner.SetSpotRespawnCooldown(vanillaSpot.SpotKey, gameHours, cfg);
                    _spawner.MarkSaveDirty();
                    _net.BroadcastToModPeers(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = tempState }, reliable: true);
                    RequestMountBike(inst, gameHours, localId);
                }
                return;
            }

            if (netId != 0)
            {
                if (_net.IsHostAuthority)
                {
                    HostFinishLockpick(netId, localId, success: true, takeToInventory: false, cfg, gameHours);
                    if (_spawner.LiveBikes.TryGetValue(netId, out var inst))
                        RequestMountBike(inst, gameHours, localId);
                }
                else
                {
                    _net.SendToHost(new BikePacket { Op = BikePacketOp.LockpickEnded, BikeNetId = netId, PlayerId = localId, BoolFlag1 = true, BoolFlag2 = false }, reliable: true);
                }
            }
        }

        private void AbortActiveLockpickAndModals(bool notifyHost, bool preserveCursorForVanillaConv = false)
        {
            uint netId = _pickingBikeNetId;
            bool wasLockpicking = (_dialView != null && _dialView.IsOpen) ||
                                  (_uLockView != null && _uLockView.IsOpen) ||
                                  netId != 0 ||
                                  _pickingTempState != null;
            if (wasLockpicking)
                _lastLockpickActiveAt = Time.unscaledTime;

            // Always clear vanilla crime flag on cancel/abort so watching cops/civilians transition cleanly into 10s monitor!
            SetVanillaCrimeBehavior(false);

            _dialView?.Close();
            _uLockView?.Close();
            _questOrRideModal?.Close();
            _pickingBikeNetId = 0;
            _pickingVanillaSpot = null;
            _pickingTempState = null;
            _pickingOwnedOtherPlayerBike = false;
            _nextPresenceCollectTick = 0f;
            SyncCursorForModals(preserveCursorForVanillaConv);

            if (notifyHost && netId != 0)
            {
                string localId = ResolveLocalPlayerId();
                if (_net.IsHostAuthority)
                    HostFinishLockpick(netId, localId, success: false, takeToInventory: false, BikePlugin.Settings.BuildTuningConfig(), GetCurrentGameHours());
                else
                    _net.SendToHost(new BikePacket { Op = BikePacketOp.LockpickEnded, BikeNetId = netId, PlayerId = localId, BoolFlag1 = false, BoolFlag2 = false }, reliable: true);
            }
        }

        // =========================================================================
        // Custom Bike Naming Modal Tick ([N])
        // =========================================================================
        private void TickRenameModal(string localId, bool escPressedThisFrame)
        {
            if (_renameModal == null || !_renameModal.IsOpen)
                return;

            // Capture TargetBikeNetId BEFORE TickAndHandleInput closes the modal and resets TargetBikeNetId to 0!
            uint targetBikeNetId = _renameModal.TargetBikeNetId;
            int res = _renameModal.TickAndHandleInput(out string committedName, escPressedThisFrame);
            if (res == 0)
                return;

            if (res < 0)
            {
                BikeGameHooks.SuppressEscapeMenuUntil = Time.unscaledTime + 0.35f;
                SyncCursorForModals();
                return;
            }

            SyncCursorForModals();
            if (targetBikeNetId == 0 || !_spawner.TryGetAnyBikeState(targetBikeNetId, out var bike))
                return;

            if (!bike.IsLaundered || !string.Equals(bike.OwnerPlayerId, localId, StringComparison.Ordinal))
                return;

            string sanitized = WorldBikeState.SanitizeCustomName(committedName, BikeRenameModalView.MaxNameLength);
            bike.CustomName = sanitized;

            if (_net.IsHostAuthority)
            {
                _spawner.MarkSaveDirty();
                _net.BroadcastToModPeers(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = bike }, reliable: true);
            }
            else
            {
                _net.SendToHost(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = bike }, reliable: true);
            }

#if HOBOBIKE_EN
            _hud?.ShowToast(
                string.IsNullOrEmpty(sanitized)
                    ? $"Restored default name: {bike.GetDisplayName()}"
                    : $"Renamed bicycle to \"{sanitized}\"",
                3.2f);
#else
            _hud?.ShowToast(
                string.IsNullOrEmpty(sanitized)
                    ? $"已恢复默认名称：{bike.GetDisplayName()}"
                    : $"已将车辆命名为「{sanitized}」",
                3.2f);
#endif
        }

        // =========================================================================
        // Native Anton Dialogue Service Handlers (Invoked inside vanilla Conversation!)
        // =========================================================================
        private (bool Success, string AntonReply) ExecuteAntonLaunderDialogue()
        {
            string localId = ResolveLocalPlayerId();
            string localName = ResolveLocalPlayerName();
            var cfg = GetCachedTuningConfig();
            var nearInst = AntonBridge.FindNearbyServiceBike(_spawner.LiveBikes, GetLocalPlayerPos(), localId);
            int rep = AntonBridge.GetAntonReputation();
            int cash = AntonBridge.GetPlayerCash();
            // Pass existingOwnedLaunderedBike: null so players can accumulate up to 4 laundered bikes (no forced 1-bike trade-in!)
            var eval = AntonServiceCalculator.EvaluateLaunder(nearInst?.State, null, rep, cash, cfg);

            if (!eval.CanExecute || nearInst == null)
            {
#if HOBOBIKE_EN
                if (eval.IsEligibleBike && rep < eval.RequiredReputation)
                    return (false, $"I don't think so, no. Not until you prove you're reliable. Need {eval.RequiredReputation} Trust.");
                if (eval.IsEligibleBike && cash < eval.FinalCost)
                    return (false, $"Not enough crowns. Come back when you've got {eval.FinalCost} crowns.");
                return (false, "Don't see a bike out there I can clean up. Park it closer first.");
#else
                if (eval.IsEligibleBike && rep < eval.RequiredReputation)
                    return (false, $"怕是不行，除非你先证明自己足够靠谱。需要 {eval.RequiredReputation} 点信任值。");
                if (eval.IsEligibleBike && cash < eval.FinalCost)
                    return (false, $"钱不够。凑够 {eval.FinalCost} 克朗再来找我。");
                return (false, "外面没看到合适的车。把车停近点再说。");
#endif
            }

            if (!AntonBridge.TryChangePlayerCash(-eval.FinalCost))
            {
#if HOBOBIKE_EN
                return (false, $"Not enough crowns. Come back when you've got {eval.FinalCost} crowns.");
#else
                return (false, $"钱不够。凑够 {eval.FinalCost} 克朗再来找我。");
#endif
            }

            _audio.PlayUnlockSuccess();
#if HOBOBIKE_EN
            _hud?.ShowToast($"Laundered & repainted (-{eval.FinalCost} cr)", 4.0f);
#else
            _hud?.ShowToast($"洗白改漆完成（-{eval.FinalCost} 克朗）", 4.0f);
#endif

            uint newPaint = BikeStatGenerator.PickLaunderedPaint(nearInst.State.PaintRgba, Environment.TickCount);
            if (_net.IsHostAuthority)
            {
                // Run AFTER the launder success toast so if the 4-bike cap evicts an older bike,
                // the urgent red stolen-bike toast is never overwritten!
                HostExecuteAntonService(nearInst.State.NetId, 0, localId, localName, AntonServiceKind.Launder, newPaint);
            }
            else
            {
                _net.SendToHost(new BikePacket
                {
                    Op = BikePacketOp.ReqAntonService,
                    BikeNetId = nearInst.State.NetId,
                    SecondaryBikeNetId = 0,
                    PlayerId = localId,
                    PlayerName = localName,
                    SubCode = (byte)AntonServiceKind.Launder,
                    UIntValue1 = newPaint
                }, reliable: true);
            }

#if HOBOBIKE_EN
            return (true, $"Sure thing. {eval.FinalCost} crowns. I'll have the serial filed off, give it a fresh coat, and write you a used receipt. Cops won't tell a thing.");
#else
            return (true, $"可以。收你 {eval.FinalCost} 克朗。车架号我会让人磨掉重喷，再开张二手票据。条子查不出来。");
#endif
        }

        private (bool Success, string AntonReply) ExecuteAntonFenceDialogue()
        {
            string localId = ResolveLocalPlayerId();
            string localName = ResolveLocalPlayerName();
            var cfg = GetCachedTuningConfig();
            var nearInst = AntonBridge.FindNearbyServiceBike(_spawner.LiveBikes, GetLocalPlayerPos(), localId);
            bool hasQuest = _spawner.HasActiveAntonBikeQuest(out uint questItemId);
            var eval = AntonServiceCalculator.EvaluateFenceSell(nearInst?.State, hasQuest, cfg);

            if (!eval.CanSell || nearInst == null)
            {
#if HOBOBIKE_EN
                return (false, "Don't see any bike worth buying out there. Park it closer first.");
#else
                return (false, "外面没看到能出手的车。停近点再来找我。");
#endif
            }

            AntonBridge.TryChangePlayerCash(+eval.PayoutCrowns);
            if (eval.CanTurnInActiveQuest && questItemId != 0)
                AntonBridge.TryGrantVanillaQuestBikeItem(questItemId);

            if (_net.IsHostAuthority)
            {
                HostExecuteAntonService(nearInst.State.NetId, 0, localId, localName, AntonServiceKind.FenceSell, 0);
            }
            else
            {
                _net.SendToHost(new BikePacket
                {
                    Op = BikePacketOp.ReqAntonService,
                    BikeNetId = nearInst.State.NetId,
                    PlayerId = localId,
                    PlayerName = localName,
                    SubCode = (byte)AntonServiceKind.FenceSell
                }, reliable: true);
            }

#if HOBOBIKE_EN
            string reply = eval.CanTurnInActiveQuest
                ? $"Great. That one counts for the job too. I'll give you {eval.PayoutCrowns} crowns for it. Here's your money."
                : $"Great. I'll give you {eval.PayoutCrowns} crowns for that. Here's your money.";
            _hud?.ShowToast($"Sold bicycle (+{eval.PayoutCrowns} cr)", 4.0f);
#else
            string reply = eval.CanTurnInActiveQuest
                ? $"不错。这辆正好算在合同里。我可以出 {eval.PayoutCrowns} 克朗，给你钱。"
                : $"不错。我可以出 {eval.PayoutCrowns} 克朗。给你钱。";
            _hud?.ShowToast($"自行车已出售（+{eval.PayoutCrowns} 克朗）", 4.0f);
#endif
            return (true, reply);
        }

        private (bool Success, string AntonReply) ExecuteAntonRepairDialogue()
        {
            string localId = ResolveLocalPlayerId();
            string localName = ResolveLocalPlayerName();
            var nearInst = AntonBridge.FindNearbyServiceBike(_spawner.LiveBikes, GetLocalPlayerPos(), localId);
            var eval = AntonServiceCalculator.EvaluateRepair(nearInst?.State, AntonBridge.GetPlayerCash());

            if (!eval.CanExecute || nearInst == null)
            {
#if HOBOBIKE_EN
                return eval.NeedsRepair
                    ? (false, $"Not enough crowns. Fixing this one costs {eval.Cost} crowns.")
                    : (false, "Bike's in decent shape. Doesn't need fixing.");
#else
                return eval.NeedsRepair
                    ? (false, $"钱不够。修这辆得 {eval.Cost} 克朗。")
                    : (false, "车况还好，不用修。");
#endif
            }

            if (!AntonBridge.TryChangePlayerCash(-eval.Cost))
            {
#if HOBOBIKE_EN
                return (false, $"Not enough crowns. Fixing this one costs {eval.Cost} crowns.");
#else
                return (false, $"钱不够。修这辆得 {eval.Cost} 克朗。");
#endif
            }

            if (_net.IsHostAuthority)
            {
                HostExecuteAntonService(nearInst.State.NetId, 0, localId, localName, AntonServiceKind.Repair, 0);
            }
            else
            {
                _net.SendToHost(new BikePacket
                {
                    Op = BikePacketOp.ReqAntonService,
                    BikeNetId = nearInst.State.NetId,
                    PlayerId = localId,
                    PlayerName = localName,
                    SubCode = (byte)AntonServiceKind.Repair
                }, reliable: true);
            }

#if HOBOBIKE_EN
            _hud?.ShowToast($"Repair complete (-{eval.Cost} cr)", 3.5f);
            return (true, $"Done. Fixed up the chain and rims for you. That's {eval.Cost} crowns.");
#else
            _hud?.ShowToast($"维修完成（-{eval.Cost} 克朗）", 3.5f);
            return (true, $"好了。链条和车圈都替你整利索了。收你 {eval.Cost} 克朗。");
#endif
        }

        private bool IsOwnedBikeNearbyAnton(uint bikeNetId)
        {
            if (!_spawner.LiveBikes.TryGetValue(bikeNetId, out var inst))
                return false;

            var st = inst.State;
            if (st.IsStoredWithAnton || st.IsBeingRidden)
                return false;

            Vec3 playerPos = GetLocalPlayerPos();
            if (playerPos.HorizontalDistanceTo(st.Position) <= AntonCustodyMaxDistance)
                return true;

            if (BikeDebugHelper.TryFindAntonPosition(out var antonWorldPos))
            {
                var antonPos = new Vec3(antonWorldPos.x, antonWorldPos.y, antonWorldPos.z);
                if (antonPos.HorizontalDistanceTo(st.Position) <= AntonCustodyMaxDistance)
                    return true;
            }

            return false;
        }

        private (bool Success, string AntonReply) ExecuteAntonStoreBikeDialogue(uint bikeNetId)
        {
            string localId = ResolveLocalPlayerId();
            string localName = ResolveLocalPlayerName();
            var cfg = GetCachedTuningConfig();

            if (!_spawner.TryGetAnyBikeState(bikeNetId, out var bike) ||
                !bike.IsLaundered ||
                !string.Equals(bike.OwnerPlayerId, localId, StringComparison.Ordinal))
            {
#if HOBOBIKE_EN
                return (false, "Don't have that bike on your record.");
#else
                return (false, "我没查到你名下有这辆车。");
#endif
            }

            if (bike.IsStoredWithAnton)
            {
#if HOBOBIKE_EN
                return (false, "That bike's already stashed with me.");
#else
                return (false, "这辆车本来就押在我这儿。");
#endif
            }

            if (bike.IsBeingRidden)
            {
#if HOBOBIKE_EN
                return (false, "Someone's still riding it. Park it first.");
#else
                return (false, "车还在人胯下骑着，停稳了再说。");
#endif
            }

            int storedCount = FleetLifecycleRules.CountStoredWithAnton(_spawner.CollectAllStates(), localId);
            if (storedCount >= cfg.MaxAntonStoredBikes)
            {
#if HOBOBIKE_EN
                return (false, "I only hold up to three bikes for you. Take one out or sell one first.");
#else
                return (false, "我这儿最多替你押三辆。先取走或者卖掉一辆。");
#endif
            }

            if (!IsOwnedBikeNearbyAnton(bikeNetId))
            {
#if HOBOBIKE_EN
                return (false, "That bike isn't here. Ride it over and park nearby if you want me to store it.");
#else
                return (false, "车不在边上。骑过来停这附近我才能收。");
#endif
            }

            int rep = AntonBridge.GetAntonReputation();
            int fee = AntonServiceCalculator.CalculateCustodyFee(bike.Stats, rep);
            if (!AntonBridge.TryChangePlayerCash(-fee))
            {
#if HOBOBIKE_EN
                return (false, $"Not enough crowns. Storing this one costs {fee} crowns.");
#else
                return (false, $"钱不够。押这辆得 {fee} 克朗。");
#endif
            }

            if (_net.IsHostAuthority)
            {
                HostExecuteAntonService(bikeNetId, 0, localId, localName, AntonServiceKind.StoreCustody, 0);
            }
            else
            {
                _net.SendToHost(new BikePacket
                {
                    Op = BikePacketOp.ReqAntonService,
                    BikeNetId = bikeNetId,
                    PlayerId = localId,
                    PlayerName = localName,
                    SubCode = (byte)AntonServiceKind.StoreCustody
                }, reliable: true);
            }

            _audio.PlayUnlockSuccess();
#if HOBOBIKE_EN
            _hud?.ShowToast($"Stored with Anton: {bike.GetDisplayName()} (-{fee} cr)", 4.0f);
            return (true, $"Sure thing. {fee} crowns. I'll have my guys stash it in the back. Cops and thieves won't touch it — grab it whenever you need.");
#else
            _hud?.ShowToast($"已交由安东保管：{bike.GetDisplayName()}（-{fee} 克朗）", 4.0f);
            return (true, $"行。收你 {fee} 克朗，车我让人推里面收好了。条子和小偷都碰不到，随时来取。");
#endif
        }

        private (bool Success, string AntonReply) ExecuteAntonRetrieveBikeDialogue(uint bikeNetId)
        {
            string localId = ResolveLocalPlayerId();
            string localName = ResolveLocalPlayerName();

            if (!_spawner.TryGetAnyBikeState(bikeNetId, out var bike) ||
                !bike.IsLaundered ||
                !string.Equals(bike.OwnerPlayerId, localId, StringComparison.Ordinal) ||
                !bike.IsStoredWithAnton)
            {
#if HOBOBIKE_EN
                return (false, "That bike isn't in storage.");
#else
                return (false, "库房里没有这辆车。");
#endif
            }

            if (_net.IsHostAuthority)
            {
                HostExecuteAntonService(bikeNetId, 0, localId, localName, AntonServiceKind.RetrieveCustody, 0);
            }
            else
            {
                _net.SendToHost(new BikePacket
                {
                    Op = BikePacketOp.ReqAntonService,
                    BikeNetId = bikeNetId,
                    PlayerId = localId,
                    PlayerName = localName,
                    SubCode = (byte)AntonServiceKind.RetrieveCustody
                }, reliable: true);
            }

            _audio.PlayUnlockSuccess();
#if HOBOBIKE_EN
            _hud?.ShowToast($"Retrieved bicycle: {bike.GetDisplayName()}", 4.0f);
            return (true, "Brought it out for you. Parked right outside. Watch yourself out there.");
#else
            _hud?.ShowToast($"已取回自行车：{bike.GetDisplayName()}", 4.0f);
            return (true, "车给你推出来了，就停在外边。骑的时候自己多留神。");
#endif
        }

        private (bool Success, string AntonReply) ExecuteAntonSellOwnedBikeDialogue(uint bikeNetId)
        {
            string localId = ResolveLocalPlayerId();
            string localName = ResolveLocalPlayerName();

            if (!_spawner.TryGetAnyBikeState(bikeNetId, out var bike) ||
                !bike.IsLaundered ||
                !string.Equals(bike.OwnerPlayerId, localId, StringComparison.Ordinal))
            {
#if HOBOBIKE_EN
                return (false, "Don't have that bike on your record.");
#else
                return (false, "我没查到你名下有这辆车。");
#endif
            }

            if (bike.IsBeingRidden)
            {
#if HOBOBIKE_EN
                return (false, "Get off the bike first, then we'll talk money.");
#else
                return (false, "先从车上下来，我再给你算钱。");
#endif
            }

            int payout = AntonServiceCalculator.CalculateOwnedSellPrice(bike, AntonBridge.GetAntonReputation());
            if (payout <= 0)
            {
#if HOBOBIKE_EN
                return (false, "Can't take this one.");
#else
                return (false, "这辆车我收不了。");
#endif
            }

            string bikeLabel = bike.GetDisplayName();
            AntonBridge.TryChangePlayerCash(+payout);

            if (_net.IsHostAuthority)
            {
                HostExecuteAntonService(bikeNetId, 0, localId, localName, AntonServiceKind.SellOwned, 0);
            }
            else
            {
                _net.SendToHost(new BikePacket
                {
                    Op = BikePacketOp.ReqAntonService,
                    BikeNetId = bikeNetId,
                    PlayerId = localId,
                    PlayerName = localName,
                    SubCode = (byte)AntonServiceKind.SellOwned
                }, reliable: true);
            }

#if HOBOBIKE_EN
            _hud?.ShowToast($"Sold {bikeLabel} (+{payout} cr)", 4.0f);
            return (true, $"Great. Clean paperwork on this one — I'll give you {payout} crowns. Here's your money.");
#else
            _hud?.ShowToast($"已出售 {bikeLabel}（+{payout} 克朗）", 4.0f);
            return (true, $"不错。这车手续干净，我可以出 {payout} 克朗。给你钱。");
#endif
        }

        // =========================================================================
        // Mounting, Dismounting, Crashing, Calling Police & Host Handlers
        // =========================================================================
        private void RequestMountBike(WorldBikeInstance bike, float gameHours, string localId)
        {
            if (!_riding.TryMount(bike, localId, gameHours))
                return;

            if (_net.IsHostAuthority)
            {
                _spawner.MarkSaveDirty();
                _net.BroadcastToModPeers(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = bike.State }, reliable: true);
            }
            else
            {
                _net.SendToHost(new BikePacket
                {
                    Op = BikePacketOp.ReqRideStateChange,
                    BikeNetId = bike.State.NetId,
                    PlayerId = localId,
                    BoolFlag1 = true,
                    Position = bike.State.Position,
                    FloatValue1 = bike.State.YawDegrees,
                    FloatValue2 = bike.State.Durability
                }, reliable: true);
            }
        }

        private void PerformLocalDismount(float gameHours, string localId, bool causedByCrash = false)
        {
            var dismounted = _riding.Dismount(causedByCrash, gameHours);
            if (dismounted == null)
                return;

            if (_net.IsHostAuthority)
            {
                _spawner.MarkSaveDirty();
                _net.BroadcastToModPeers(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = dismounted.State }, reliable: true);
            }
            else
            {
                _net.SendToHost(new BikePacket
                {
                    Op = BikePacketOp.ReqRideStateChange,
                    BikeNetId = dismounted.State.NetId,
                    PlayerId = localId,
                    BoolFlag1 = false,
                    Position = dismounted.State.Position,
                    FloatValue1 = dismounted.State.YawDegrees,
                    FloatValue2 = dismounted.State.Durability
                }, reliable: true);
            }
        }

        private void HandleCrashKnockOff(WorldBikeInstance crashedBike, float gameHours, string localId)
        {
            // Clean dismount & knock-off without calling vanilla PlayerStunned() (which triggers the full-screen red blood vignette!)
            PerformLocalDismount(gameHours, localId, causedByCrash: true);
            try
            {
                var pm = PlayerManager.Instance;
                if (pm?.Controller != null)
                {
                    pm.Controller.ResetMovement();
                }
            }
            catch { }
        }

        private void HandleLocalPlayerArrested(int bikeAppraisedValue, uint confiscatedBikeId, BikeTuningConfig cfg, float gameHours, string localId)
        {
            AbortActiveLockpickAndModals(notifyHost: false);
            if (_riding.IsRiding)
                PerformLocalDismount(gameHours, localId, causedByCrash: false);

            _police.ExecuteLocalArrestPenalty(bikeAppraisedValue, cfg, (msg, urgent) => _hud?.ShowToast(msg, 6.5f, urgent));
        }

        private void HandleLocalConfrontationStarted(uint bikeNetId, int appraisedValue, bool bikeAlreadyConfiscated)
        {
            string localId = ResolveLocalPlayerId();
            float gameHours = GetCurrentGameHours();

            _police.ArmPendingBikeArrest(
                bikeNetId,
                appraisedValue,
                bikeAlreadyConfiscated,
                GetLocalPlayerPos(),
                "cop_chase_caught");

            if (IsAnyLockpickOrChoiceModalOpen())
                AbortActiveLockpickAndModals(notifyHost: true, preserveCursorForVanillaConv: true);
            else
                SetVanillaCrimeBehavior(false);

            if (IsRenameModalOpen())
            {
                _renameModal?.Close();
                SyncCursorForModals(preserveCursorForVanillaConv: true);
            }
            if (_debugView != null && _debugView.IsOpen)
            {
                _debugView.SetOpen(false);
                SyncCursorForModals(preserveCursorForVanillaConv: true);
            }

            if (_riding.IsRiding)
                PerformLocalDismount(gameHours, localId, causedByCrash: false);
        }

        private void HandleForcedConversationStarting(ITalkable? npc)
        {
            string localId = ResolveLocalPlayerId();
            float gameHours = GetCurrentGameHours();
            Vec3 playerPos = GetLocalPlayerPos();

            // If a police NPC opened a vanilla forced confrontation (e.g. caught player lockpicking a bike or near an illegal bike),
            // arm the pending bike-arrest context BEFORE closing lockpick/dismounting so Difference #2 fires ONLY if player enters Prison!
            if (PoliceEnforcementBridge.IsTalkablePolice(npc) && _police.ActivePendingArrest == null)
            {
                if (_riding.MountedBike != null && PoliceEnforcementRules.IsBikeSubjectToPoliceEnforcement(_riding.MountedBike.State))
                {
                    var st = _riding.MountedBike.State;
                    _police.ArmPendingBikeArrest(st.NetId, st.Stats.AppraisedValue, false, playerPos, "forced_conv_riding_illegal");
                }
                else if (_pickingTempState != null)
                {
                    _police.ArmPendingBikeArrest(0, _pickingTempState.Stats.AppraisedValue, false, playerPos, "forced_conv_lockpick_vanilla");
                }
                else if (_pickingBikeNetId != 0 && _spawner.LiveBikes.TryGetValue(_pickingBikeNetId, out var lpInst) && lpInst?.State != null)
                {
                    _police.ArmPendingBikeArrest(lpInst.State.NetId, lpInst.State.Stats.AppraisedValue, false, playerPos, "forced_conv_lockpick_mod");
                }
                else if (_lastLockpickAppraisedValue > 0 && Time.unscaledTime - _lastLockpickActiveAt <= 18.0f)
                {
                    _police.ArmPendingBikeArrest(_lastLockpickBikeNetId, _lastLockpickAppraisedValue, false, playerPos, "forced_conv_recent_lockpick");
                }
                else
                {
                    // Check if local player has an illegal bike parked right beside them (<= 12m)
                    var nearIllegal = _spawner.FindNearestBike(
                        playerPos,
                        12.0f,
                        b => !b.IsStoredWithAnton &&
                             PoliceEnforcementRules.IsBikeSubjectToPoliceEnforcement(b) &&
                             (string.IsNullOrEmpty(b.LastRiderPlayerId) || string.Equals(b.LastRiderPlayerId, localId, StringComparison.Ordinal)));
                    if (nearIllegal != null)
                    {
                        _police.ArmPendingBikeArrest(nearIllegal.State.NetId, nearIllegal.State.Stats.AppraisedValue, false, playerPos, "forced_conv_nearby_illegal");
                    }
                }
            }

            // Seamlessly yield mod UI & riding state to the vanilla forced confrontation dialogue (police OR smoking/street NPC)!
            if (IsAnyLockpickOrChoiceModalOpen())
                AbortActiveLockpickAndModals(notifyHost: true, preserveCursorForVanillaConv: true);
            else
                SetVanillaCrimeBehavior(false);

            if (IsRenameModalOpen())
            {
                _renameModal?.Close();
                SyncCursorForModals(preserveCursorForVanillaConv: true);
            }
            if (_debugView != null && _debugView.IsOpen)
            {
                _debugView.SetOpen(false);
                SyncCursorForModals(preserveCursorForVanillaConv: true);
            }

            if (_riding.IsRiding)
                PerformLocalDismount(gameHours, localId, causedByCrash: false);
        }

        private void HandleCommitBikeArrestOnPrisonEnter(
            PendingBikeArrestContext ctx,
            BikeTuningConfig cfg,
            float gameHours,
            string localId)
        {
            AbortActiveLockpickAndModals(notifyHost: false);
            if (_riding.IsRiding)
                PerformLocalDismount(gameHours, localId, causedByCrash: false);

            uint confiscateNetId = 0;
            int finalValue = ctx.AppraisedValue;

            if (!ctx.BikeAlreadyConfiscated)
            {
                WorldBikeInstance? targetInst = null;
                if (ctx.BikeNetId != 0 && _spawner.LiveBikes.TryGetValue(ctx.BikeNetId, out var direct) &&
                    direct?.State != null && !direct.State.IsStoredWithAnton &&
                    PoliceEnforcementRules.IsBikeSubjectToPoliceEnforcement(direct.State))
                {
                    targetInst = direct;
                }
                else if (ctx.BikeNetId == 0)
                {
                    targetInst = _spawner.FindNearestBike(
                        ctx.ArrestAnchorPos,
                        12.0f,
                        b => !b.IsStoredWithAnton &&
                             PoliceEnforcementRules.IsBikeSubjectToPoliceEnforcement(b) &&
                             (string.IsNullOrEmpty(b.LastRiderPlayerId) || string.Equals(b.LastRiderPlayerId, localId, StringComparison.Ordinal)));
                }

                if (targetInst?.State != null)
                {
                    confiscateNetId = targetInst.State.NetId;
                    finalValue = targetInst.State.Stats.AppraisedValue;
                    if (_net.IsHostAuthority)
                    {
                        HostRemoveAndBroadcastBike(confiscateNetId, BikeRemoveReason.ConfiscatedByPolice, localId);
                    }
                    else
                    {
                        _net.SendToHost(new BikePacket
                        {
                            Op = BikePacketOp.NotifyBikeArrestCommitted,
                            BikeNetId = confiscateNetId,
                            PlayerId = localId
                        }, reliable: true);
                    }
                }
            }

            bool bikeConfiscated = ctx.BikeAlreadyConfiscated || confiscateNetId != 0;
            _police.ApplyPostPrisonEntryBikePenalty(
                finalValue,
                bikeConfiscated,
                cfg,
                (msg, urgent) => _hud?.ShowToast(msg, 6.5f, urgent));
        }

        private void SetVanillaCrimeBehavior(bool active)
        {
            if (_weTriggeredVanillaCrime == active && active)
                return;

            _weTriggeredVanillaCrime = active;
            try
            {
                var pm = PlayerManager.Instance;
                if (pm != null)
                    pm.TriggerCrimeBehavior(active);
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogWarning($"[Police] TriggerCrimeBehavior({active}) warning: {ex.Message}");
            }
        }

        private void RequestToggleTeammatePermission(uint bikeNetId, string localId)
        {
            if (_net.IsHostAuthority)
            {
                if (_spawner.LiveBikes.TryGetValue(bikeNetId, out var inst) &&
                    OwnershipAndTheftRules.TryToggleTeammatePermission(inst.State, localId, out bool allow))
                {
                    _spawner.MarkSaveDirty();
#if HOBOBIKE_EN
                    _hud?.ShowToast(allow ? "Access shared: teammates can now legally ride your bike." : "Access restricted: owner only (others lockpicking will trigger an alert).", 3.5f);
#else
                    _hud?.ShowToast(allow ? "已开放权限：队友现在可合法借骑你的自行车。" : "已关闭权限：仅限你本人骑乘（他人撬锁将触发警报）。", 3.5f);
#endif
                    _net.BroadcastToModPeers(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = inst.State }, reliable: true);
                }
            }
            else
            {
                _net.SendToHost(new BikePacket { Op = BikePacketOp.ReqToggleTeammatePerm, BikeNetId = bikeNetId, PlayerId = localId }, reliable: true);
            }
        }

        private void RequestCallPoliceOnThief(uint bikeNetId, string ownerId, string thiefId, Vec3 ownerPos, BikeTuningConfig cfg)
        {
            if (_net.IsHostAuthority)
                HostProcessOwnerCallPolice(bikeNetId, ownerId, thiefId, ownerPos);
            else
                _net.SendToHost(new BikePacket { Op = BikePacketOp.ReqCallPoliceOnThief, BikeNetId = bikeNetId, PlayerId = ownerId, TargetPlayerId = thiefId, Position = ownerPos }, reliable: true);
        }

        private void SendRiderTransformSync(WorldBikeInstance bike)
        {
            if (!_net.IsMultiplayerActive)
                return;

            var pkt = new BikePacket
            {
                Op = BikePacketOp.RiderTransformSync,
                BikeNetId = bike.State.NetId,
                Position = bike.State.Position,
                FloatValue1 = bike.State.YawDegrees,
                FloatValue2 = bike.State.RollDegrees,
                FloatValue3 = bike.State.SpeedMps,
                FloatValue4 = bike.State.SteerAngleDegrees
            };

            if (_net.IsHostAuthority)
                _net.BroadcastToModPeers(pkt, reliable: false);
            else
                _net.SendToHost(pkt, reliable: false);
        }

        // =========================================================================
        // Network Packet Dispatch (Host & Client)
        // =========================================================================
        private void DrainNetworkPackets(BikeTuningConfig cfg, float gameHours, string localId, string localName)
        {
            while (_net.TryDequeue(out var msg))
            {
                var pkt = msg.Packet;
                bool isHost = _net.IsHostAuthority;

                switch (pkt.Op)
                {
                    case BikePacketOp.HandshakeHello:
                        if (isHost)
                        {
                            _net.RegisterModPeer(pkt.PlayerId, msg.Sender);
                            var allBikes = _spawner.CollectAllStates();
                            BikePlugin.LogSource.LogInfo($"[Net] Mod peer joined: {pkt.PlayerName} ({pkt.PlayerId}). Sending chunked world snapshot ({allBikes.Count} bikes).");
                            _net.SendChunkedSnapshotToPeer(msg.Sender, _nextSnapshotGenId++, _spawner.FreeRoamBikesUnlocked, allBikes);
                        }
                        break;

                    case BikePacketOp.FullWorldSnapshot:
                        if (!isHost && _snapshotReassembler.TryIngest(pkt, out bool snapUnlocked, out var assembledBikes))
                        {
                            _net.MarkInitialSnapshotReceived();
                            _spawner.ApplyFullWorldSnapshot(snapUnlocked, assembledBikes);
                            BikePlugin.LogSource.LogInfo(
                                $"[Net] Applied complete world snapshot gen={pkt.UIntValue1}: {assembledBikes.Count} bike(s), unlocked={snapUnlocked}.");
                        }
                        break;

                    case BikePacketOp.BikeUpsert:
                        if (pkt.SingleBike != null)
                        {
                            if (!isHost)
                            {
                                _spawner.StoreOrUpsertState(pkt.SingleBike, markDirty: false);
                            }
                            else if (_spawner.TryGetAnyBikeState(pkt.SingleBike.NetId, out var existingBike) &&
                                     existingBike.IsLaundered &&
                                     string.Equals(existingBike.OwnerPlayerId, pkt.SingleBike.OwnerPlayerId, StringComparison.Ordinal))
                            {
                                // Allow authorized client owner to sync CustomName updates cleanly
                                existingBike.CustomName = WorldBikeState.SanitizeCustomName(pkt.SingleBike.CustomName, BikeRenameModalView.MaxNameLength);
                                _spawner.MarkSaveDirty();
                                _net.BroadcastToModPeers(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = existingBike }, reliable: true);
                            }
                        }
                        break;

                    case BikePacketOp.BikeRemoved:
                        if (!isHost)
                        {
                            if ((BikeRemoveReason)pkt.SubCode == BikeRemoveReason.StolenByUnseenThief &&
                                string.Equals(pkt.TargetPlayerId, localId, StringComparison.Ordinal))
                            {
                                _spawner.TryGetAnyBikeState(pkt.BikeNetId, out var lostBike);
                                _hud?.ShowToast(FormatStolenBikeToast(lostBike), 5.5f, isUrgentRed: true);
                            }

                            if (_riding.MountedBike != null && _riding.MountedBike.State.NetId == pkt.BikeNetId)
                                _riding.Dismount(false, gameHours);
                            if (_pickingBikeNetId == pkt.BikeNetId)
                                AbortActiveLockpickAndModals(notifyHost: false);
                            _spawner.RemoveBike(pkt.BikeNetId);
                        }
                        break;

                    case BikePacketOp.RiderTransformSync:
                        if (_spawner.LiveBikes.TryGetValue(pkt.BikeNetId, out var rBike) &&
                            !string.Equals(rBike.State.CurrentRiderPlayerId, localId, StringComparison.Ordinal))
                        {
                            rBike.State.Position = pkt.Position;
                            rBike.State.YawDegrees = pkt.FloatValue1;
                            rBike.State.RollDegrees = pkt.FloatValue2;
                            rBike.State.SpeedMps = pkt.FloatValue3;
                            rBike.State.SteerAngleDegrees = pkt.FloatValue4;
                            rBike.NetTargetPos = new Vector3(pkt.Position.X, pkt.Position.Y, pkt.Position.Z);
                            rBike.NetTargetYaw = pkt.FloatValue1;
                            rBike.NetTargetRoll = pkt.FloatValue2;
                            rBike.NetTargetSpeed = pkt.FloatValue3;
                            rBike.NetTargetSteer = pkt.FloatValue4;

                            if (isHost)
                                _net.BroadcastToModPeers(pkt, reliable: false, excludePlayerId: rBike.State.CurrentRiderPlayerId);
                        }
                        break;

                    case BikePacketOp.ReqStartLockpick:
                        if (isHost && _spawner.LiveBikes.TryGetValue(pkt.BikeNetId, out var lpBike))
                        {
                            var chk = OwnershipAndTheftRules.CanStartLockpick(lpBike.State, pkt.PlayerId);
                            if (chk.Allowed)
                                HostBeginLockpickSession(lpBike.State, pkt.PlayerId, pkt.PlayerName, chk.NotifyOwner, chk.OwnerPlayerId);

                            _net.SendToPeer(msg.Sender, new BikePacket
                            {
                                Op = BikePacketOp.LockpickAuthResult,
                                BikeNetId = pkt.BikeNetId,
                                BoolFlag1 = chk.Allowed,
                                IntValue1 = lpBike.State.LockSeed,
                                TextMessage = chk.Reason
                            }, reliable: true);
                        }
                        break;

                    case BikePacketOp.LockpickAuthResult:
                        if (!isHost)
                        {
                            if (pkt.BoolFlag1 && _spawner.LiveBikes.TryGetValue(pkt.BikeNetId, out var authBike))
                            {
                                authBike.State.LockSeed = pkt.IntValue1;
                                BeginLocalLockpickUi(authBike.State, authBike.State.IsLaundered);
                            }
                            else if (!string.IsNullOrEmpty(pkt.TextMessage))
                            {
                                _hud?.ShowToast(pkt.TextMessage, 3.0f, true);
                            }
                        }
                        break;

                    case BikePacketOp.LockpickEnded:
                        if (isHost)
                            HostFinishLockpick(pkt.BikeNetId, pkt.PlayerId, pkt.BoolFlag1, pkt.BoolFlag2, cfg, gameHours);
                        break;

                    case BikePacketOp.OwnerTheftAlert:
                        _audio.PlayPoliceWhistle();
#if HOBOBIKE_EN
                        _hud?.ShowToast($"ALERT: {pkt.PlayerName} is picking your legal bike! Rush back and press [E] to call cops.", 7.0f, true);
#else
                        _hud?.ShowToast($"警报：{pkt.PlayerName} 正在撬你的合法自行车，赶回现场按 [E] 报警。", 7.0f, true);
#endif
                        break;

                    case BikePacketOp.ReqCallPoliceOnThief:
                        if (isHost)
                            HostProcessOwnerCallPolice(pkt.BikeNetId, pkt.PlayerId, pkt.TargetPlayerId, pkt.Position);
                        break;

                    case BikePacketOp.LockpickForceInterrupted:
                        if (_pickingBikeNetId == pkt.BikeNetId)
                        {
                            AbortActiveLockpickAndModals(notifyHost: false);
                            _audio.PlayPoliceWhistle();
#if HOBOBIKE_EN
                            string fallbackInterrupt = "The owner called the cops — lockpicking interrupted!";
#else
                            string fallbackInterrupt = "车主已报警叫来巡警，撬锁中断。";
#endif
                            _hud?.ShowToast(string.IsNullOrEmpty(pkt.TextMessage) ? fallbackInterrupt : pkt.TextMessage, 5.0f, true);
                        }
                        break;

                    case BikePacketOp.ReqRideStateChange:
                        if (isHost && _spawner.LiveBikes.TryGetValue(pkt.BikeNetId, out var rideInst))
                        {
                            rideInst.State.Position = pkt.Position;
                            rideInst.State.YawDegrees = pkt.FloatValue1;
                            rideInst.State.Durability = pkt.FloatValue2;
                            rideInst.State.LastTouchedGameTime = gameHours;
                            if (pkt.BoolFlag1)
                            {
                                rideInst.State.CurrentRiderPlayerId = pkt.PlayerId;
                                rideInst.State.LastRiderPlayerId = pkt.PlayerId;
                                rideInst.State.PoliceImpoundProgress = 0f;
                                rideInst.State.InspectingCopNetId = -1;
                            }
                            else if (string.Equals(rideInst.State.CurrentRiderPlayerId, pkt.PlayerId, StringComparison.Ordinal))
                            {
                                rideInst.State.CurrentRiderPlayerId = string.Empty;
                                rideInst.State.SpeedMps = 0f;
                            }
                            _spawner.UpsertBikeFromState(rideInst.State);
                            _spawner.MarkSaveDirty();
                            _net.BroadcastToModPeers(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = rideInst.State }, reliable: true);
                        }
                        break;

                    case BikePacketOp.ReqToggleTeammatePerm:
                        if (isHost && _spawner.LiveBikes.TryGetValue(pkt.BikeNetId, out var permInst) &&
                            OwnershipAndTheftRules.TryToggleTeammatePermission(permInst.State, pkt.PlayerId, out _))
                        {
                            _spawner.MarkSaveDirty();
                            _net.BroadcastToModPeers(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = permInst.State }, reliable: true);
                        }
                        break;

                    case BikePacketOp.ReqAntonService:
                        if (isHost)
                            HostExecuteAntonService(pkt.BikeNetId, pkt.SecondaryBikeNetId, pkt.PlayerId, pkt.PlayerName, (AntonServiceKind)pkt.SubCode, pkt.UIntValue1);
                        break;

                    case BikePacketOp.PoliceAlertBroadcast:
                        if (!isHost)
                        {
                            _police.ApplyClientPoliceBroadcast(
                                (PoliceBroadcastKind)pkt.SubCode,
                                pkt.TargetPlayerId,
                                localId,
                                pkt.BikeNetId,
                                pkt.FloatValue1,
                                pkt.IntValue2,
                                pkt.TextMessage,
                                _spawner.LiveBikes,
                                _audio,
                                (t, red) => _hud?.ShowToast(t, 4.5f, red),
                                (appVal, bId) => HandleLocalPlayerArrested(appVal, bId, cfg, gameHours, localId),
                                onLocalChaseStarted: HandleLocalPoliceChaseStarted,
                                onLocalConfrontationStarted: HandleLocalConfrontationStarted);
                        }
                        break;

                    case BikePacketOp.LockpickNoiseAlert:
                        break;

                    case BikePacketOp.ReqUnstickBike:
                        if (isHost && _spawner.LiveBikes.TryGetValue(pkt.BikeNetId, out var stuckBike) && !stuckBike.State.IsBeingRidden)
                        {
                            stuckBike.State.Position = pkt.Position;
                            stuckBike.State.YawDegrees = pkt.FloatValue1;
                            stuckBike.State.RollDegrees = 0f;
                            _spawner.UpsertBikeFromState(stuckBike.State);
                            _spawner.MarkSaveDirty();
                            _net.BroadcastToModPeers(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = stuckBike.State }, reliable: true);
                        }
                        break;

                    case BikePacketOp.NotifyBikeArrestCommitted:
                        if (isHost && pkt.BikeNetId != 0 &&
                            _spawner.LiveBikes.TryGetValue(pkt.BikeNetId, out var arrestedBike) &&
                            arrestedBike?.State != null &&
                            !arrestedBike.State.IsStoredWithAnton &&
                            PoliceEnforcementRules.IsBikeSubjectToPoliceEnforcement(arrestedBike.State))
                        {
                            HostRemoveAndBroadcastBike(pkt.BikeNetId, BikeRemoveReason.ConfiscatedByPolice, pkt.PlayerId);
                        }
                        break;
                }
            }
        }

        private void HostBeginLockpickSession(WorldBikeState bike, string thiefId, string thiefName, bool notifyOwner, string ownerId)
        {
            bike.ActiveLockpickerPlayerId = thiefId;
            bike.ActiveLockpickerName = thiefName;
            _net.BroadcastToModPeers(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = bike }, reliable: true);

            if (notifyOwner && !string.IsNullOrEmpty(ownerId))
            {
                string localId = ResolveLocalPlayerId();
                if (string.Equals(ownerId, localId, StringComparison.Ordinal))
                {
                    _audio.PlayPoliceWhistle();
#if HOBOBIKE_EN
                    _hud?.ShowToast($"ALERT: {thiefName} is picking your legal bike! Rush back and press [E] to call cops.", 7.0f, true);
#else
                    _hud?.ShowToast($"警报：{thiefName} 正在撬你的合法自行车，赶回现场按 [E] 报警。", 7.0f, true);
#endif
                }
                else if (_net.TryGetPeerForPlayer(ownerId, out var ownerPeer))
                {
                    _net.SendToPeer(ownerPeer, new BikePacket
                    {
                        Op = BikePacketOp.OwnerTheftAlert,
                        BikeNetId = bike.NetId,
                        TargetPlayerId = thiefId,
                        PlayerName = thiefName,
                        Position = bike.Position
                    }, reliable: true);
                }
            }
        }

        private void HostFinishLockpick(uint bikeNetId, string thiefId, bool success, bool takeToInventory, BikeTuningConfig cfg, float gameHours)
        {
            if (!_spawner.LiveBikes.TryGetValue(bikeNetId, out var inst))
                return;

            var st = inst.State;
            if (!string.Equals(st.ActiveLockpickerPlayerId, thiefId, StringComparison.Ordinal))
                return;

            st.ActiveLockpickerPlayerId = string.Empty;
            st.ActiveLockpickerName = string.Empty;

            if (!success)
            {
                _net.BroadcastToModPeers(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = st }, reliable: true);
                return;
            }

            if (takeToInventory)
            {
                _spawner.SetSpotRespawnCooldown(st.SpawnSpotKey, gameHours, cfg);
                HostRemoveAndBroadcastBike(bikeNetId, BikeRemoveReason.TakenToQuestInventory, thiefId);
                return;
            }

            bool wasStreet = st.LegalStatus == BikeLegalStatus.StreetLocked;
            if (wasStreet && !string.IsNullOrEmpty(st.SpawnSpotKey))
            {
                _spawner.SetSpotRespawnCooldown(st.SpawnSpotKey, gameHours, cfg);
                st.SpawnSpotKey = string.Empty;
            }

            OwnershipAndTheftRules.ApplyLockpickSuccess(st, thiefId, gameHours);
            _spawner.MarkSaveDirty();
            _net.BroadcastToModPeers(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = st }, reliable: true);
        }

        private void HostProcessOwnerCallPolice(uint bikeNetId, string ownerId, string thiefId, Vec3 ownerPos)
        {
            if (!_spawner.LiveBikes.TryGetValue(bikeNetId, out var inst))
                return;

            var st = inst.State;
            Vec3 thiefPos = ResolvePlayerPosOrFallback(thiefId, st.Position);
            if (!OwnershipAndTheftRules.CanOwnerCallPoliceOnThief(st, ownerId, ownerPos, thiefPos))
                return;

            st.ActiveLockpickerPlayerId = string.Empty;
            st.ActiveLockpickerName = string.Empty;
            _net.BroadcastToModPeers(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = st }, reliable: true);

            if (string.Equals(thiefId, ResolveLocalPlayerId(), StringComparison.Ordinal))
            {
                AbortActiveLockpickAndModals(notifyHost: false);
            }
            else if (_net.TryGetPeerForPlayer(thiefId, out var thiefPeer))
            {
                _net.SendToPeer(thiefPeer, new BikePacket
                {
                    Op = BikePacketOp.LockpickForceInterrupted,
                    BikeNetId = bikeNetId,
#if HOBOBIKE_EN
                    TextMessage = "The owner called the cops — lockpicking interrupted!"
#else
                    TextMessage = "车主已报警并叫来巡警，撬锁中断。"
#endif
                }, reliable: true);
            }

            bool dispatched = _police.HandleOwnerCalledPoliceOnThief(thiefPos, thiefId, bikeNetId, st.Stats.AppraisedValue, BroadcastPoliceAlertFromHost);
#if HOBOBIKE_EN
            string ownerFeedback = dispatched
                ? "Cops called! A patrol officer is moving in on the thief — ride your bike away!"
                : "Interrupted the thief, but no patrol cop is nearby! Grab your bike and ride away!";
#else
            string ownerFeedback = dispatched
                ? "已报警，巡警正赶往现场追捕盗车贼，快把车骑走。"
                : "已打断对方撬锁，但附近暂未发现可调派的巡警！快骑走你的车！";
#endif
            if (string.Equals(ownerId, ResolveLocalPlayerId(), StringComparison.Ordinal))
                _hud?.ShowToast(ownerFeedback, 5.0f);
        }

        private void HostExecuteAntonService(uint bikeNetId, uint oldTradeInNetId, string playerId, string playerName, AntonServiceKind kind, uint newPaint)
        {
            float gameHours = GetCurrentGameHours();
            var cfg = GetCachedTuningConfig();

            switch (kind)
            {
                case AntonServiceKind.Launder:
                {
                    if (!_spawner.LiveBikes.TryGetValue(bikeNetId, out var inst))
                        return;

                    if (oldTradeInNetId != 0 && oldTradeInNetId != bikeNetId)
                        HostRemoveAndBroadcastBike(oldTradeInNetId, BikeRemoveReason.TradeInReplaced, playerId);

                    var st = inst.State;
                    st.LegalStatus = BikeLegalStatus.LaunderedOwned;
                    st.OwnerPlayerId = playerId;
                    st.OwnerDisplayName = playerName;
                    st.AllowTeammates = false;
                    st.PaintRgba = newPaint != 0 ? newPaint : BikeStatGenerator.PickLaunderedPaint(st.PaintRgba, Environment.TickCount);
                    st.SkinIndex = 3; // Dedicated clean laundered repaint livery!
                    st.IsLaunderedPaint = true;
                    st.IsStoredWithAnton = false;
                    st.LaunderedAtGameTime = gameHours;
                    st.LastTouchedGameTime = gameHours;
                    st.PoliceImpoundProgress = 0f;
                    st.InspectingCopNetId = -1;
                    _spawner.UpsertBikeFromState(st);
                    _spawner.MarkSaveDirty();
                    _net.BroadcastToModPeers(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = st }, reliable: true);

                    // Enforce hard cap (max 4 owned laundered bikes): silently evict oldest bike(s) with toast!
                    var evicted = FleetLifecycleRules.FindOwnedBikesExceedingCap(
                        _spawner.CollectAllStates(), playerId, cfg.MaxOwnedLaunderedBikes);
                    string localId = ResolveLocalPlayerId();
                    for (int i = 0; i < evicted.Count; i++)
                    {
                        var lost = evicted[i];
                        if (string.Equals(playerId, localId, StringComparison.Ordinal))
                            _hud?.ShowToast(FormatStolenBikeToast(lost), 5.5f, isUrgentRed: true);
                        HostRemoveAndBroadcastBike(lost.NetId, BikeRemoveReason.StolenByUnseenThief, playerId);
                    }
                    break;
                }

                case AntonServiceKind.Repair:
                {
                    if (!_spawner.LiveBikes.TryGetValue(bikeNetId, out var inst))
                        return;
                    var st = inst.State;
                    st.Durability = st.Stats.MaxDurability;
                    _spawner.MarkSaveDirty();
                    _net.BroadcastToModPeers(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = st }, reliable: true);
                    break;
                }

                case AntonServiceKind.FenceSell:
                case AntonServiceKind.SellOwned:
                    HostRemoveAndBroadcastBike(bikeNetId, BikeRemoveReason.SoldToAnton, playerId);
                    break;

                case AntonServiceKind.StoreCustody:
                {
                    if (_spawner.TryGetAnyBikeState(bikeNetId, out var cand) &&
                        cand.IsLaundered &&
                        string.Equals(cand.OwnerPlayerId, playerId, StringComparison.Ordinal) &&
                        !cand.IsStoredWithAnton &&
                        !cand.IsBeingRidden &&
                        FleetLifecycleRules.CountStoredWithAnton(_spawner.CollectAllStates(), playerId) < cfg.MaxAntonStoredBikes &&
                        _spawner.TryStoreBikeWithAnton(bikeNetId, out var stored) && stored != null)
                    {
                        _net.BroadcastToModPeers(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = stored }, reliable: true);
                    }
                    break;
                }

                case AntonServiceKind.RetrieveCustody:
                {
                    if (!_spawner.TryGetAnyBikeState(bikeNetId, out var cand) ||
                        !cand.IsLaundered ||
                        !cand.IsStoredWithAnton ||
                        !string.Equals(cand.OwnerPlayerId, playerId, StringComparison.Ordinal))
                    {
                        return;
                    }
                    Vec3 anchorPos = string.Equals(playerId, ResolveLocalPlayerId(), StringComparison.Ordinal)
                        ? GetLocalPlayerPos()
                        : ResolvePlayerPosOrFallback(playerId, GetLocalPlayerPos());
                    FindSafeGroundSpawnNearAnton(anchorPos, out var spawnPos, out float yawDeg);
                    var restored = _spawner.RetrieveStoredBikeFromAnton(bikeNetId, spawnPos, yawDeg, gameHours);
                    if (restored != null)
                    {
                        _net.BroadcastToModPeers(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = restored.State }, reliable: true);
                    }
                    break;
                }
            }
        }

        private void HostRemoveAndBroadcastBike(uint bikeNetId, BikeRemoveReason reason, string targetPlayerId)
        {
            if (_riding.MountedBike != null && _riding.MountedBike.State.NetId == bikeNetId)
                _riding.Dismount(false, GetCurrentGameHours());

            if (_pickingBikeNetId == bikeNetId)
                AbortActiveLockpickAndModals(notifyHost: false);

            _spawner.RemoveBike(bikeNetId);
            _net.BroadcastToModPeers(new BikePacket
            {
                Op = BikePacketOp.BikeRemoved,
                BikeNetId = bikeNetId,
                SubCode = (byte)reason,
                TargetPlayerId = targetPlayerId
            }, reliable: true);
        }

        private void BroadcastPoliceAlertFromHost(int copId, uint bikeId, string targetId, PoliceBroadcastKind kind, float prog, int val, string msg)
        {
            string localId = ResolveLocalPlayerId();
            _police.ApplyClientPoliceBroadcast(
                kind, targetId, localId, bikeId, prog, val, msg,
                _spawner.LiveBikes, _audio,
                (t, red) => _hud?.ShowToast(t, 4.5f, red),
                (appVal, bId) => HandleLocalPlayerArrested(appVal, bId, GetCachedTuningConfig(), GetCurrentGameHours(), localId),
                onLocalChaseStarted: HandleLocalPoliceChaseStarted,
                onLocalConfrontationStarted: HandleLocalConfrontationStarted);

            _net.BroadcastToModPeers(new BikePacket
            {
                Op = BikePacketOp.PoliceAlertBroadcast,
                IntValue1 = copId,
                BikeNetId = bikeId,
                TargetPlayerId = targetId,
                SubCode = (byte)kind,
                FloatValue1 = prog,
                IntValue2 = val,
                TextMessage = msg
            }, reliable: kind != PoliceBroadcastKind.ImpoundTick);
        }

        private void BroadcastFullSnapshot()
        {
            _net.BroadcastChunkedSnapshot(_nextSnapshotGenId++, _spawner.FreeRoamBikesUnlocked, _spawner.CollectAllStates());
        }

        private void HandleQuestCompleted(string questId, bool isSuccess)
        {
            if (_spawner.HandleQuestCompleted(questId, isSuccess))
            {
#if HOBOBIKE_EN
                _hud?.ShowToast("Free-roam bike theft unlocked · City bike spots are now spawning", 5.5f);
#else
                _hud?.ShowToast("自由偷车已解锁 · 全城自行车点位开始持续刷新", 5.5f);
#endif
                if (_net.IsHostAuthority)
                    BroadcastFullSnapshot();
            }
        }

        // =========================================================================
        // UI Setup & Helpers
        // =========================================================================
        private void EnsureUiBuilt()
        {
            if (_uiBuilt) return;

            _theme = new BikeUiTheme();
            _theme.EnsureGameFont();
            _canvasGo = _theme.CreateOverlayCanvas("HoboBike_OverlayCanvas", sortingOrder: 120);
            var parent = _canvasGo.transform;

            _dialView = new DialLockMinigameView(_theme, parent);
            _uLockView = new ULockMinigameView(_theme, parent);
            _hud = new BikeWorldPromptHud(_theme, parent);
            _questOrRideModal = new QuestOrRideModalView(_theme, parent);
            _renameModal = new BikeRenameModalView(_theme, parent);
            if (BikePlugin.Settings.EnableDebugTestingMode.Value)
                _debugView = new BikeDebugOverlayView(_theme, parent, BuildDebugCallbacks());

            _uiBuilt = true;
        }

        private bool IsAnyLockpickOrChoiceModalOpen() =>
            (_dialView != null && _dialView.IsOpen) ||
            (_uLockView != null && _uLockView.IsOpen) ||
            (_questOrRideModal != null && _questOrRideModal.IsOpen);

        private bool IsRenameModalOpen() =>
            _renameModal != null && _renameModal.IsOpen;

        private void HandleLocalPoliceChaseStarted()
        {
            if (IsAnyLockpickOrChoiceModalOpen())
                AbortActiveLockpickAndModals(notifyHost: true);
            if (IsRenameModalOpen())
            {
                _renameModal?.Close();
                SyncCursorForModals();
            }
        }

        private void SyncCursorForModals(bool preserveCursorForVanillaConv = false)
        {
            bool lockOrChoice = IsAnyLockpickOrChoiceModalOpen();
            bool renameOpen = IsRenameModalOpen();
            bool debugOpen = _debugView != null && _debugView.IsOpen;
            bool blockWorldInput = lockOrChoice || renameOpen;
            bool anyOpen = blockWorldInput || debugOpen;

            BikeGameHooks.ModModalOpen = anyOpen;
            BikeGameHooks.BlockVanillaHotkeys = blockWorldInput;
            // Block BOTH Keyboard & Mouse Rewired maps during lockpicking / rename so LMB/RMB/hotkeys never fire vanilla actions!
            BikeGameHooks.SetRewiredInputBlocked(blockKeyboard: blockWorldInput, blockMouse: blockWorldInput);

            try
            {
                var igm = InteractoGlobalManager.Instance;
                if (blockWorldInput)
                {
                    if (igm != null && igm.IsEnabled)
                    {
                        igm.IsEnabled = false;
                        _weDisabledInteractos = true;
                    }
                }
                else if (_weDisabledInteractos)
                {
                    _weDisabledInteractos = false;
                    if (igm != null) igm.IsEnabled = true;
                }
            }
            catch { }

            // IMPORTANT: Do NOT turn IME off while BikeRenameModalView is open (it manages IMECompositionMode.On <-> Auto)!
            if (!renameOpen)
            {
                try { Input.imeCompositionMode = lockOrChoice ? IMECompositionMode.Off : IMECompositionMode.Auto; } catch { }
            }

            if (anyOpen)
            {
                // Confine cursor inside the game monitor while mod lockpick/rename UI is focused so rapid mouse sweeps
                // never stray onto a second monitor and click out of the game; release freely when unfocused.
                var desiredLock = Application.isFocused ? CursorLockMode.Confined : CursorLockMode.None;
                EnsureCursorVisibleWithLockMode(desiredLock);
                var pm = PlayerManager.Instance;
                if (pm != null && pm.MovementState == PlayerManager.Movement.Enabled)
                {
                    pm.MovementState = PlayerManager.Movement.InputDisabled;
                    _weDisabledMovement = true;
                }
            }
            else if (preserveCursorForVanillaConv)
            {
                // Handing off directly to vanilla forced conversation: do NOT re-enable walking movement or lock cursor!
                _weDisabledMovement = false;
                ReleaseCursorForMenu();
            }
            else
            {
                if (_weDisabledMovement)
                {
                    _weDisabledMovement = false;
                    try
                    {
                        var pm = PlayerManager.Instance;
                        if (pm != null && pm.MovementState == PlayerManager.Movement.InputDisabled)
                            pm.MovementState = PlayerManager.Movement.Enabled;
                    }
                    catch { }
                }

                // NEVER lock cursor when not in active gameplay (e.g., exiting to Main Menu!) or when any vanilla UI/menu is open!
                try
                {
                    if (!IsInActiveGameplay() || IsVanillaUiWantingCursor())
                    {
                        ReleaseCursorForMenu();
                    }
                    else
                    {
                        LockCursorForGameplay();
                        var uiMgr = UIManager.Instance;
                        var guiMgr = uiMgr != null ? uiMgr.GUIManager : null;
                        if (guiMgr != null) guiMgr.CheckCursor();
                    }
                }
                catch { }
            }
        }

        private void ReconcileCursorState(bool menuActive, bool vanillaWantsCursor, bool anyModModalOpen)
        {
            bool focused = Application.isFocused;

            if (menuActive)
            {
                // Opening ESC pause menu MUST ALWAYS free & show the cursor cleanly (never stuck locked in center!)
                if (!_wasMenuActive || !Cursor.visible || Cursor.lockState == CursorLockMode.Locked)
                    ReleaseCursorForMenu();
            }
            else if (anyModModalOpen)
            {
                var desiredLock = focused ? CursorLockMode.Confined : CursorLockMode.None;
                EnsureCursorVisibleWithLockMode(desiredLock);
            }
            else if (vanillaWantsCursor)
            {
                // When entering inventory/map/dialogue from riding (where vFirstPersonCamera is suppressed), ensure cursor unlocks once
                if (!_wasVanillaUiOpen && (!Cursor.visible || Cursor.lockState == CursorLockMode.Locked))
                    ReleaseCursorForMenu();
            }
            else if (focused)
            {
                // Active 3D gameplay (no mod modal, no vanilla UI, no menu):
                // 1) If riding and we just closed a menu/vanilla UI or regained window focus -> re-lock cleanly!
                // 2) If cursor is already hidden (!Cursor.visible, i.e., 3D look mode and NOT a visible third-party overlay like HoboAssist F5)
                //    but lockState slipped to None (e.g., Alt-Tab or dual-monitor drift) -> snap back to CursorLockMode.Locked!
                if (_riding.IsRiding && (_wasMenuActive || _wasVanillaUiOpen || !_wasAppFocused))
                {
                    LockCursorForGameplay();
                }
                else if (!Cursor.visible && Cursor.lockState != CursorLockMode.Locked)
                {
                    Cursor.lockState = CursorLockMode.Locked;
                }
            }

            _wasMenuActive = menuActive;
            _wasVanillaUiOpen = vanillaWantsCursor;
            _wasAppFocused = focused;
        }

        private static void EnsureCursorVisibleWithLockMode(CursorLockMode mode)
        {
            try
            {
                var mc = MouseController.Instance;
                if (mc != null && !mc.isVisible)
                {
                    mc.SetVisibility(true);
                    mc.isVisible = true;
                }
            }
            catch { }
            if (!Cursor.visible) Cursor.visible = true;
            if (Cursor.lockState != mode) Cursor.lockState = mode;
        }

        private static void ReleaseCursorForMenu()
        {
            try
            {
                var mc = MouseController.Instance;
                if (mc != null)
                {
                    mc.SetVisibility(true);
                    mc.isVisible = true;
                }
            }
            catch { }
            Cursor.visible = true;
            Cursor.lockState = CursorLockMode.None;
        }

        private static void LockCursorForGameplay()
        {
            try
            {
                var mc = MouseController.Instance;
                if (mc != null)
                {
                    try { mc.SetVisibility(false); } catch { }
                    mc.isVisible = false;
                }
            }
            catch { }
            Cursor.visible = false;
            Cursor.lockState = CursorLockMode.Locked;
        }

        private void HandleLeftGame()
        {
            _wasInGame = false;
            _loggedMapReady = false;
            _wasMenuActive = false;
            _wasVanillaUiOpen = false;
            _cachedLocalPlayerId = string.Empty;
            _cachedLocalPlayerName = string.Empty;
            _lastLockpickBikeNetId = 0;
            _lastLockpickAppraisedValue = 0;
            _lastLockpickActiveAt = -100f;
            _snapshotReassembler.Reset();

            // Close all mod modals WITHOUT invoking SyncCursorForModals()'s gameplay cursor lock!
            SetVanillaCrimeBehavior(false);
            _dialView?.Close();
            _uLockView?.Close();
            _questOrRideModal?.Close();
            _renameModal?.Close();
            _debugView?.SetOpen(false);
            _pickingBikeNetId = 0;
            _pickingVanillaSpot = null;
            _pickingTempState = null;
            _pickingOwnedOtherPlayerBike = false;
            _weDisabledMovement = false;
            _weDisabledInteractos = false;

            _riding.ForceAbortOnLeaveGame();
            _remoteRiders.Reset();
            _spawner.Reset();
            _police.Reset();
            _net.Reset();
            _antonDialogue.Reset();
            BikeGameHooks.ResetTransientState();
            _hud?.HidePrompt();

            // Explicitly release cursor so returning to Main Menu NEVER leaves cursor trapped in screen center!
            ReleaseCursorForMenu();
        }

        private void CollectAllPlayerPresences(string localId, string localName, List<PlayerPresence> output)
        {
            output.Clear();
            uint localLockpickId = _pickingBikeNetId != 0
                ? _pickingBikeNetId
                : (_pickingTempState != null ? uint.MaxValue : 0u);

            output.Add(new PlayerPresence
            {
                PlayerId = localId,
                DisplayName = localName,
                Position = GetLocalPlayerPos(),
                RidingBikeNetId = _riding.MountedBike != null ? _riding.MountedBike.State.NetId : 0u,
                LockpickingBikeNetId = localLockpickId
            });

            var p2p = UniversalP2PManager.activeManager;
            var list = p2p != null ? p2p.NonLocalPlayers : null;
            if (list == null) return;

            for (int i = 0; i < list.Count; i++)
            {
                var p = list[i];
                if (p == null) continue;
                var tf = p.mTransform != null ? p.mTransform : p.transform;
                if (tf == null) continue;

                string pid = ResolveRemotePlayerId(p, i);
                uint ridingId = 0;
                uint lockpickingId = 0;
                foreach (var b in _spawner.LiveBikes.Values)
                {
                    if (ridingId == 0 && string.Equals(b.State.CurrentRiderPlayerId, pid, StringComparison.Ordinal))
                        ridingId = b.State.NetId;
                    if (lockpickingId == 0 && string.Equals(b.State.ActiveLockpickerPlayerId, pid, StringComparison.Ordinal))
                        lockpickingId = b.State.NetId;
                    if (ridingId != 0 && lockpickingId != 0)
                        break;
                }

                output.Add(new PlayerPresence
                {
                    PlayerId = pid,
#if HOBOBIKE_EN
                    DisplayName = string.IsNullOrWhiteSpace(p.playerName) ? $"Teammate {i + 1}" : p.playerName,
#else
                    DisplayName = string.IsNullOrWhiteSpace(p.playerName) ? $"队友{i + 1}" : p.playerName,
#endif
                    Position = new Vec3(tf.position.x, tf.position.y, tf.position.z),
                    RidingBikeNetId = ridingId,
                    LockpickingBikeNetId = lockpickingId
                });
            }
        }

        private bool IsAnyPlayerNear(Vec3 pos, float radius)
        {
            for (int i = 0; i < _playersScratch.Count; i++)
                if (pos.HorizontalDistanceTo(_playersScratch[i].Position) <= radius)
                    return true;
            return false;
        }

        private Vec3 ResolvePlayerPosOrFallback(string playerId, Vec3 fallback)
        {
            for (int i = 0; i < _playersScratch.Count; i++)
                if (string.Equals(_playersScratch[i].PlayerId, playerId, StringComparison.Ordinal))
                    return _playersScratch[i].Position;
            return fallback;
        }

        private static bool IsInActiveGameplay()
        {
            try
            {
                var ugm = UniversalGameManager.Instance;
                if (ugm == null || !ugm.IsInGame()) return false;
                var ch = Character.Instance;
                return ch != null && ch.isLoaded && PlayerManager.Instance != null;
            }
            catch { return false; }
        }

        private bool ResetEscapePollingIdle()
        {
            if (BikeGameHooks.EscapeRequestedByGame)
                BikeGameHooks.EscapeRequestedByGame = false;
            _wasPhysicalEscDown = false;
            return false;
        }

        private BikeTuningConfig GetCachedTuningConfig()
        {
            if (Time.unscaledTime >= _nextConfigRefreshTick)
            {
                _nextConfigRefreshTick = Time.unscaledTime + 2.0f;
                _cachedTuningConfig = BikePlugin.Settings.BuildTuningConfig();
            }
            return _cachedTuningConfig;
        }

        private static string FormatStolenBikeToast(WorldBikeState? bike)
        {
#if HOBOBIKE_EN
            if (bike != null && !string.IsNullOrWhiteSpace(bike.CustomName))
                return $"Your bike was stolen ({bike.CustomName.Trim()})";
            return "Your bike was stolen";
#else
            if (bike != null && !string.IsNullOrWhiteSpace(bike.CustomName))
                return $"你的车被撬走了（{bike.CustomName.Trim()}）";
            return "你的车被撬走了";
#endif
        }

        private void FindSafeGroundSpawnNearAnton(Vec3 anchorPos, out Vec3 spawnPos, out float yawDeg)
        {
            var cam = BikeRidingBridge.ResolveActiveCamera();
            Vector3 fwd = cam != null ? cam.transform.forward : Vector3.forward;
            fwd.y = 0f;
            if (fwd.sqrMagnitude < 0.01f) fwd = Vector3.forward;
            else fwd.Normalize();
            Vector3 right = new Vector3(fwd.z, 0f, -fwd.x);

            Vector3 basePos = new Vector3(anchorPos.X, anchorPos.Y, anchorPos.Z);
            Vector3 chestOrigin = basePos + new Vector3(0f, 1.0f, 0f);
            yawDeg = Mathf.Atan2(fwd.x, fwd.z) * Mathf.Rad2Deg + 90f;

            // Try clean unobstructed curbside offsets near player/Anton on valid ground without overlapping another parked bike
            float[] forwardDists = { 2.8f, 3.4f, 2.2f, -2.6f, 0f, 0f, 2.0f, -2.0f };
            float[] sideDists = { 0f, 1.4f, -1.4f, 0f, 2.6f, -2.6f, 2.0f, -2.0f };

            for (int i = 0; i < forwardDists.Length; i++)
            {
                Vector3 offset = fwd * forwardDists[i] + right * sideDists[i];
                float dist = offset.magnitude;
                if (dist > 0.7f)
                {
                    Vector3 dir = offset / dist;
                    if (Physics.Raycast(
                        chestOrigin + dir * 0.55f,
                        dir,
                        out _,
                        dist - 0.55f,
                        Physics.DefaultRaycastLayers,
                        QueryTriggerInteraction.Ignore))
                    {
                        continue;
                    }
                }

                Vector3 candidate = basePos + offset;
                if (Physics.Raycast(
                    new Vector3(candidate.x, candidate.y + 2.5f, candidate.z),
                    Vector3.down,
                    out var hit,
                    9.0f,
                    Physics.DefaultRaycastLayers,
                    QueryTriggerInteraction.Ignore))
                {
                    if (Mathf.Abs(hit.point.y - basePos.y) > 2.2f)
                        continue;

                    var vPos = new Vec3(hit.point.x, hit.point.y, hit.point.z);
                    bool overlapsBike = false;
                    foreach (var live in _spawner.LiveBikes.Values)
                    {
                        if (live.State.Position.HorizontalDistanceTo(vPos) < 1.55f)
                        {
                            overlapsBike = true;
                            break;
                        }
                    }
                    if (!overlapsBike)
                    {
                        spawnPos = vPos;
                        return;
                    }
                }
            }

            Vector3 fallback = basePos + fwd * 2.2f;
            if (Physics.Raycast(
                new Vector3(fallback.x, fallback.y + 2.5f, fallback.z),
                Vector3.down,
                out var fHit,
                10.0f,
                Physics.DefaultRaycastLayers,
                QueryTriggerInteraction.Ignore))
            {
                fallback.y = fHit.point.y;
            }
            spawnPos = new Vec3(fallback.x, fallback.y, fallback.z);
        }

        private bool PollEscapeRisingEdge()
        {
            bool pressed = false;
            if (BikeGameHooks.EscapeRequestedByGame)
            {
                BikeGameHooks.EscapeRequestedByGame = false;
                pressed = true;
            }
            try
            {
                if (Input.GetKeyDown(KeyCode.Escape))
                    pressed = true;
            }
            catch { }
            try
            {
                var kb = ReInput.controllers?.Keyboard;
                if (kb != null && kb.GetKeyDown(KeyCode.Escape))
                    pressed = true;
            }
            catch { }
            try
            {
                bool physDown = Application.isFocused && (GetAsyncKeyState(VkEscape) & 0x8000) != 0;
                if (physDown && !_wasPhysicalEscDown)
                    pressed = true;
                _wasPhysicalEscDown = physDown;
            }
            catch { }
            return pressed;
        }

        private static bool IsMenuActive()
        {
            try { return GUIMenuManager.isActive; }
            catch { return false; }
        }

        private static bool IsVanillaGuiActive()
        {
            try
            {
                var uiMgr = UIManager.Instance;
                var guiMgr = uiMgr != null ? uiMgr.GUIManager : null;
                if (guiMgr != null && guiMgr.isGUIActive)
                    return true;
            }
            catch { }
            return false;
        }

        private static bool IsVanillaUiWantingCursor() =>
            IsMenuActive() || IsVanillaGuiActive() || IsInConversation() || IsChatActive();

        private static bool IsCameraLookingNear(Camera? cam, Vec3 worldTarget, float maxAngleDeg)
        {
            if (cam == null) return false;
            Vector3 toTarget = new Vector3(worldTarget.X, worldTarget.Y + 0.65f, worldTarget.Z) - cam.transform.position;
            if (toTarget.sqrMagnitude < 0.01f) return true;
            return Vector3.Angle(cam.transform.forward, toTarget) <= maxAngleDeg;
        }

        private static bool IsInConversation()
        {
            try { return PlayerManager.Instance != null && PlayerManager.Instance.InConversation; }
            catch { return false; }
        }

        private static bool IsChatActive()
        {
            try { return PlayerManager.Instance != null && PlayerManager.Instance.IsChatActive; }
            catch { return false; }
        }

        private static float GetCurrentGameHours()
        {
            try
            {
                var gt = GameTime.Instance;
                // GameTime.RawTime is stored in in-game MINUTES (1440 per 24h day); convert to hours!
                return gt != null ? (gt.RawTime / 60f) : (Time.time / 60f);
            }
            catch { return Time.time / 60f; }
        }

        private static Vec3 GetLocalPlayerPos()
        {
            var pm = PlayerManager.Instance;
            if (pm != null)
            {
                var p = pm.Controller != null ? pm.Controller.transform.position : pm.transform.position;
                return new Vec3(p.x, p.y, p.z);
            }
            return Vec3.Zero;
        }

        private string ResolveLocalPlayerId()
        {
            if (!string.IsNullOrEmpty(_cachedLocalPlayerId) &&
                !string.Equals(_cachedLocalPlayerId, "local_player", StringComparison.Ordinal))
            {
                return _cachedLocalPlayerId;
            }

            string resolved = BikeNetworkTransport.ResolveLocalPlayerId();
            if (!string.Equals(resolved, "local_player", StringComparison.Ordinal))
                _cachedLocalPlayerId = resolved;
            return resolved;
        }

        private string ResolveLocalPlayerName()
        {
            if (!string.IsNullOrEmpty(_cachedLocalPlayerName))
                return _cachedLocalPlayerName;

            try
            {
                var p2p = UniversalP2PManager.activeManager;
                var lp = p2p != null ? p2p.LocalPlayer : null;
                if (lp != null && !string.IsNullOrWhiteSpace(lp.playerName))
                {
                    _cachedLocalPlayerName = lp.playerName;
                    return _cachedLocalPlayerName;
                }
                var localUser = global::Core.MainManager.Instance?.UniversalManager?.LocalUser;
                if (localUser != null && !string.IsNullOrWhiteSpace(localUser.UserName))
                {
                    _cachedLocalPlayerName = localUser.UserName;
                    return _cachedLocalPlayerName;
                }
            }
            catch { }
#if HOBOBIKE_EN
            return "Hobo";
#else
            return "流浪者";
#endif
        }

        private static string ResolveRemotePlayerId(UniversalNetworkPlayer p, int fallbackIndex) =>
            BikeNetworkTransport.ResolvePlayerId(p, fallbackIndex);

        private void LogThrottled(string tag, Exception ex)
        {
            if (Time.unscaledTime - _lastErrorLogAt >= 5f)
            {
                _lastErrorLogAt = Time.unscaledTime;
                BikePlugin.LogSource.LogWarning($"[{tag}] {ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}
