using System;
using System.Collections.Generic;
using Game;
using HoboBike.Core;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Invector.vCamera;
using Invector.vCharacterController;
using UnityEngine;

namespace HoboBike.GameBridge
{
    /// <summary>
    /// Drives the local player's strictly first-person cycling experience:
    /// - Cleanly exits crouch on mount (unstripped fields + Animator integer hashes; ZERO stripped string Animator calls)
    /// - A/D steering pivots real 3D handlebars/fork around true head-tube axis AND rotates camera heading with bike yaw delta
    /// - Mouse free-look via FreeLookResistanceModel (±142 deg horizontal, -82 deg sky to +78 deg chest/pedals,
    ///   smooth progressive resistance near limits, zero resistance returning inward, NO angle HUD, NO third-person)
    /// - LateUpdate pipeline: 3D ArticulatedBikeRig -> BikeRiderPoseSolver (full-body 2-Bone IK) -> seated head eye camera
    /// - Real 3D headlamp spotlight on HeadlampAnchor & vibrating 3D BellDome
    /// </summary>
    public sealed class BikeRidingBridge
    {
        private static readonly int HashInputVertical = Animator.StringToHash("InputVertical");
        private static readonly int HashInputHorizontal = Animator.StringToHash("InputHorizontal");
        private static readonly int HashInputMagnitude = Animator.StringToHash("InputMagnitude");
        private static readonly int HashIsCrouching = Animator.StringToHash("IsCrouching");

        private readonly FreeLookResistanceModel _freeLook = new();
        private readonly BikeRiderPoseSolver _poseSolver = new();
        private readonly SkinnedBikeRiderVisual _skinnedRider = new();

        private WorldBikeInstance? _mountedBike;
        private SkinnedMeshRenderer? _hiddenVanillaBodySmr;
        private BikeKinematicsState _kinematics;
        private float _verticalVelocity;
        private bool _isAirborne;
        private bool _wasGroundedLastFrame = true;
        private float _airborneTime;
        private float _smoothedGroundRiseVel;
        private float _airbornePitchDeg;
        private float _landingDip;
        private float _landingDipVel;
        private float _crashCooldownUntil;
        private float _brakeSoundCooldownUntil;
        private float _appliedCameraRoll;
        private float _cameraFollowHeadingDeg;
        private readonly Vector3[] _whiskerOrigins = new Vector3[3];

        // Saved vanilla camera/controller/IK states restored cleanly on dismount
        private vFirstPersonCamera? _fpCamera;
        private vThirdPersonCamera? _savedTpCamera;
        private bool _savedTpCameraEnabled;
        private bool _savedLockCamera;
        private bool _savedLockCameraInput;
        private bool _savedAutoCrouch;
        private readonly List<(Behaviour Comp, bool PrevEnabled)> _disabledIkBehaviours = new();
        private Camera? _boundCamera;
        private Animator? _localAnimator;
        private bool _cameraCaptured;
        private float _savedCameraFov = 60f;
        private bool _hasSavedCameraFov;
        private const float RidingCameraFov = 78f;
        private int _lastFinalPoseFrame = -1;
        private float _cachedSlopeDeg;
        private float _nextSlopeSampleTime;
        private float _cachedGroundY;
        private bool _hasCachedGroundY;
        private float _nextGroundSampleTime;
        private float _nextAnimSuppressTime;
        private bool _basicInputLocked;
        private static readonly Il2CppStructArray<RaycastHit> _raycastHitBuf = new(16);
        private static Il2CppReferenceArray<Camera>? _cameraBuf;
        private static Camera? _cachedActiveCamera;
        private static float _nextCamResolveTime;

        public bool IsRiding => _mountedBike != null;
        public WorldBikeInstance? MountedBike => _mountedBike;
        public BikeKinematicsState CurrentKinematics => _kinematics;
        public bool IsHeadlampOn => _mountedBike?.Rig?.IsHeadlampOn ?? false;

        public bool TryMount(WorldBikeInstance bike, string localPlayerId, float currentGameHours)
        {
            if (_mountedBike != null || bike == null || bike.RootGo == null)
                return false;

            var pm = PlayerManager.Instance;
            if (pm == null || pm.Controller == null)
                return false;

            _mountedBike = bike;
            bike.State.CurrentRiderPlayerId = localPlayerId;
            bike.State.LastRiderPlayerId = localPlayerId;
            bike.State.LastTouchedGameTime = currentGameHours;
            bike.State.PoliceImpoundProgress = 0f;
            bike.State.InspectingCopNetId = -1;

            var bikePos = bike.RootGo.transform.position;
            float yaw = bike.RootGo.transform.eulerAngles.y;

            _kinematics = new BikeKinematicsState
            {
                SpeedMps = 0f,
                YawDegrees = yaw,
                SteerAngleDegrees = 0f,
                LeanRollDegrees = 0f,
                PitchDiveDegrees = 0f,
                PedalPhaseRadians = 0f,
                WheelSpinRadians = bike.WheelSpinAngle * Mathf.Deg2Rad,
                IsActivelyPedaling = false,
                IsSprintingActive = false
            };
            _verticalVelocity = 0f;
            _isAirborne = false;
            _wasGroundedLastFrame = true;
            _airborneTime = 0f;
            _smoothedGroundRiseVel = 0f;
            _airbornePitchDeg = 0f;
            _landingDip = 0f;
            _landingDipVel = 0f;
            _appliedCameraRoll = 0f;
            _cachedSlopeDeg = 0f;
            _nextSlopeSampleTime = 0f;
            _cachedGroundY = bikePos.y;
            _hasCachedGroundY = false;
            _nextGroundSampleTime = 0f;
            _nextAnimSuppressTime = 0f;
            _basicInputLocked = false;
            _cameraFollowHeadingDeg = yaw;
            _freeLook.Reset(initialRelativeYawDeg: 0f, initialPitchDeg: 5f);
            _poseSolver.Reset();
            _skinnedRider.ResetPoseState();

            // Build real LBS cycling body (using live player's exact coat/arms/legs material!) and hide stiff standing Optimized-GameObjects body
            bool builtLbsRider = _skinnedRider.EnsureBuiltForPlayer(pm);
            if (builtLbsRider)
            {
                try
                {
                    var model = pm.Model;
                    var smr = model != null ? model.skinMeshRenderer : null;
                    if (smr != null)
                    {
                        _hiddenVanillaBodySmr = smr;
                        smr.enabled = false;
                    }
                }
                catch { }
                _skinnedRider.SetVisible(true);
            }

            // Disable mounted bike collider while riding so it never snags the rider's CharacterController
            if (bike.PhysicsCollider != null)
                bike.PhysicsCollider.enabled = false;

            var ctrlTf = pm.Controller.transform;
            var cc = pm.Controller.CharacterController;
            bool wasCrouching = pm.Controller.isCrouching;

            if (cc != null) cc.enabled = false;
            ctrlTf.position = new Vector3(bikePos.x, bikePos.y + 0.02f, bikePos.z);
            ctrlTf.rotation = Quaternion.Euler(0f, yaw, 0f);
            if (cc != null)
            {
                if (wasCrouching && cc.height < 1.55f)
                {
                    cc.height = 1.80f;
                    cc.center = new Vector3(cc.center.x, 0.90f, cc.center.z);
                }
                cc.enabled = true;
            }

            // Force exit crouch + clear sprint momentum + lock vanilla walking input WITHOUT disabling CharacterController!
            try
            {
                _savedAutoCrouch = pm.Controller.autoCrouch;
                ForceExitCrouchAndSuppressLocomotion(pm, forceFullSync: true);
            }
            catch { }

            // Take clean first-person camera & IK control (restored seamlessly on dismount!)
            BikeGameHooks.OnRidingLateUpdateSlot = OnRidingLateUpdateSlot;
            BikeGameHooks.LocalPlayerRidingBike = true;
            CaptureFirstPersonCamera(pm);

            // Reset handlebar/crank from parked angle to neutral riding ready pose
            bike.Rig?.ApplyKinematics(0f, _kinematics.WheelSpinRadians, 0f, 0f);

            string boundCamName = _boundCamera != null ? _boundCamera.name : "NULL";
            BikePlugin.LogSource.LogInfo(
                $"[Riding] Mounted bike #{bike.State.NetId} ({bike.State.Stats.TierDisplayName}, legal={bike.State.LegalStatus}, wasCrouching={wasCrouching}, " +
                $"cam={boundCamName}, fpCam={_fpCamera != null}, lbsRider={_skinnedRider.IsReady}, disabledIK={_disabledIkBehaviours.Count}).");
            return true;
        }

        public WorldBikeInstance? Dismount(bool causedByCrash = false, float currentGameHours = 0f)
        {
            if (_mountedBike == null)
                return null;

            var bike = _mountedBike;
            _mountedBike = null;

            float finalWorldYaw = _freeLook.ComputeWorldCameraYaw(_cameraFollowHeadingDeg);
            float finalPitch = _freeLook.PitchDeg;

            bike.State.CurrentRiderPlayerId = string.Empty;
            bike.State.SpeedMps = 0f;
            bike.State.SteerAngleDegrees = 0f;
            bike.State.RollDegrees = causedByCrash ? 68f : 0f;
            bike.State.LastTouchedGameTime = currentGameHours;

            // Ground-snap the parked bike cleanly
            var pm = PlayerManager.Instance;
            if (bike.RootGo != null)
            {
                Vector3 dropPos = bike.RootGo.transform.position;
                dropPos.y = SampleGroundHeight(dropPos, dropPos.y, bike.RootGo.transform);
                bike.RootGo.transform.position = dropPos;
                bike.RootGo.transform.rotation = Quaternion.Euler(0f, _kinematics.YawDegrees, causedByCrash ? 68f : 0f);

                bike.State.Position = new Vec3(dropPos.x, dropPos.y, dropPos.z);
                bike.State.YawDegrees = _kinematics.YawDegrees;
                bike.NetTargetPos = dropPos;
                bike.NetTargetYaw = _kinematics.YawDegrees;
                bike.NetTargetRoll = bike.State.RollDegrees;
            }
            bike.Rig?.ResetToParkedPose();

            // Restore vanilla body SkinnedMeshRenderer based on live visibility, hide LBS cycling rider, and release camera seamlessly!
            _skinnedRider.SetVisible(false);
            if (_hiddenVanillaBodySmr != null)
            {
                try { _hiddenVanillaBodySmr.enabled = (pm == null || pm.isVisible); } catch { }
                _hiddenVanillaBodySmr = null;
            }
            _poseSolver.RestoreHiddenHead();
            ReleaseFirstPersonCamera(pm, finalWorldYaw, finalPitch);
            BikeGameHooks.OnRidingLateUpdateSlot = null;
            BikeGameHooks.LocalPlayerRidingBike = false;
            _localAnimator = null;
            _basicInputLocked = false;
            _cachedSlopeDeg = 0f;
            _nextSlopeSampleTime = 0f;

            // Step player slightly to the left of the parked bike so they don't clip into it, then re-enable bike collider!
            if (pm != null && pm.Controller != null)
            {
                var ctrlTf = pm.Controller.transform;
                var cc = pm.Controller.CharacterController;
                Vector3 leftOffset = Quaternion.Euler(0f, _kinematics.YawDegrees, 0f) * new Vector3(-0.98f, 0.08f, 0f);
                if (cc != null)
                {
                    if (!cc.enabled) cc.enabled = true;
                    cc.Move(leftOffset);
                }
                else if (ctrlTf != null)
                {
                    ctrlTf.position += leftOffset;
                }

                pm.Controller.autoCrouch = _savedAutoCrouch;
                pm.Controller.stopMove = false;
                pm.Controller.lockMovement = false;
                pm.Controller.lockSpeed = false;
                pm.Controller.lockRotation = false;
                pm.Controller.disableGravity = false;
                pm.Controller.ResetMovement();
                try
                {
                    var inp = pm.Input;
                    if (inp != null) inp.SetLockBasicInput(false);
                }
                catch { }
            }

            if (bike.PhysicsCollider != null)
                bike.PhysicsCollider.enabled = true;

            _appliedCameraRoll = 0f;
            _verticalVelocity = 0f;
            _isAirborne = false;
            _wasGroundedLastFrame = true;
            _airborneTime = 0f;
            _smoothedGroundRiseVel = 0f;
            _airbornePitchDeg = 0f;
            _landingDip = 0f;
            _landingDipVel = 0f;
            _kinematics = default;
            return bike;
        }

        public void ForceAbortOnLeaveGame()
        {
            BikeGameHooks.OnRidingLateUpdateSlot = null;
            BikeGameHooks.LocalPlayerRidingBike = false;
            _skinnedRider.SetVisible(false);
            if (_hiddenVanillaBodySmr != null)
            {
                try
                {
                    var pmLeave = PlayerManager.Instance;
                    _hiddenVanillaBodySmr.enabled = (pmLeave == null || pmLeave.isVisible);
                }
                catch { }
                _hiddenVanillaBodySmr = null;
            }
            _poseSolver.Reset();
            RestoreDisabledIkBehaviours();
            if (_boundCamera != null && _hasSavedCameraFov)
            {
                try { _boundCamera.fieldOfView = _savedCameraFov; } catch { }
            }
            _hasSavedCameraFov = false;
            _mountedBike = null;
            _cameraCaptured = false;
            _fpCamera = null;
            _savedTpCamera = null;
            _boundCamera = null;
            _cachedActiveCamera = null;
            _localAnimator = null;
            _basicInputLocked = false;
            _cachedSlopeDeg = 0f;
            _nextSlopeSampleTime = 0f;
            _appliedCameraRoll = 0f;
            _verticalVelocity = 0f;
            _isAirborne = false;
            _wasGroundedLastFrame = true;
            _airborneTime = 0f;
            _smoothedGroundRiseVel = 0f;
            _airbornePitchDeg = 0f;
            _landingDip = 0f;
            _landingDipVel = 0f;
            _kinematics = default;
        }

        public void UpdateRiding(
            float dt,
            BikeTuningConfig cfg,
            BikeAudioSynth audio,
            Action<string> showToast,
            Action<WorldBikeInstance> onCrashKnockOff,
            bool allowControlInput = true)
        {
            if (_mountedBike == null || _mountedBike.RootGo == null)
                return;

            var pm = PlayerManager.Instance;
            var ch = Character.Instance;
            if (pm == null || pm.Controller == null || ch == null || pm.InConversation || pm.IsChatActive)
                return;

            // Keep crouch exited & vanilla walking/sprinting suppressed while keeping CharacterController SOLID against walls!
            try { ForceExitCrouchAndSuppressLocomotion(pm, forceFullSync: false); } catch { }

            // 1. Read local player riding & free-look inputs (suppressed cleanly while Map/Bag/F9 UI is open!)
            float throttle = 0f;
            float steer = 0f;
            bool sprint = false;
            bool brake = !allowControlInput;

            if (allowControlInput)
            {
                if (Input.GetKey(KeyCode.W)) throttle += 1f;
                if (Input.GetKey(KeyCode.S)) throttle -= 1f;

                if (Input.GetKey(KeyCode.D)) steer += 1f;
                if (Input.GetKey(KeyCode.A)) steer -= 1f;

                sprint = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
                brake = Input.GetKey(KeyCode.Space);

                // Mouse free-look with progressive edge resistance (NO angle HUD, strictly first-person!)
                float sens = BikePlugin.Settings.FreeLookMouseSensitivity.Value;
                float mx = Input.GetAxisRaw("Mouse X") * sens;
                float my = Input.GetAxisRaw("Mouse Y") * sens;
                if (Mathf.Abs(mx) > 0.0001f || Mathf.Abs(my) > 0.0001f)
                {
                    // Positive my (mouse up) decreases pitch toward -82 deg sky; negative my looks down toward +78 deg chest/pedals
                    _freeLook.ApplyMouseDelta(mx, -my);
                }

                // Real 3D Bell & Headlamp hotkeys
                if (Input.GetKeyDown(BikePlugin.Settings.RingBellKey.Value))
                {
                    audio.PlayBell();
                    _mountedBike.Rig?.TriggerBellRing();
                }
                if (Input.GetKeyDown(BikePlugin.Settings.ToggleHeadlampKey.Value))
                {
                    bool on = _mountedBike.Rig?.ToggleHeadlamp() ?? false;
#if HOBOBIKE_EN
                    showToast(on ? "Headlamp: ON" : "Headlamp: OFF");
#else
                    showToast(on ? "车头灯：开启" : "车头灯：关闭");
#endif
                }
            }

            if (brake && _kinematics.SpeedMps > 4.5f && Time.unscaledTime >= _brakeSoundCooldownUntil)
            {
                _brakeSoundCooldownUntil = Time.unscaledTime + 0.65f;
                audio.PlayBrake();
            }

            // 2. Gather real survival stats & terrain slope (throttled to ~15 Hz with zero-alloc RaycastNonAlloc!)
            var ctrlTf = pm.Controller.transform;
            if (ctrlTf == null)
                return;
            float currentStamina = ch.Stamina != null ? ch.Stamina.GetValue() : 100f;
            float maxCapacity = ch.Capacity != null ? Mathf.Max(1f, ch.Capacity.GetValue()) : 40f;
            float weightRatio = Mathf.Clamp(ch.ActualWeight / maxCapacity, 0f, 1.5f);
            float nowSlopeT = Time.unscaledTime;
            if (nowSlopeT >= _nextSlopeSampleTime)
            {
                bool movingFast = Mathf.Abs(_kinematics.SpeedMps) > 0.08f;
                _nextSlopeSampleTime = nowSlopeT + (movingFast ? 0.08f : 0.45f);
                _cachedSlopeDeg = SampleForwardSlopeDegrees(ctrlTf.position, _kinematics.YawDegrees, _mountedBike.RootGo.transform);
            }
            float slopeDeg = _cachedSlopeDeg;

            // 3. Step pure kinematics (A/D steers handlebars & updates YawDegrees; airborne preserves flight momentum!)
            var step = BikeKinematicsModel.Step(
                _kinematics,
                new BikeControlInput { Throttle = throttle, Steer = steer, Sprint = sprint, Brake = brake },
                _mountedBike.State.Stats,
                _mountedBike.State.Durability,
                weightRatio,
                slopeDeg,
                currentStamina,
                dt,
                cfg,
                isAirborne: _isAirborne);

            _kinematics = step.NextState;

            // 4. Consume real stamina smoothly
            if (step.StaminaConsumed > 0.001f && ch.Stamina != null)
            {
                try { ch.Stamina.ChangeBaseValue(-step.StaminaConsumed, false, false); } catch { }
            }

            // 5. Move CharacterController forward + double-guard wall collision via UNSTRIPPED Physics.RaycastNonAlloc whiskers (ZERO allocs!)
            Vector3 fwd = Quaternion.Euler(0f, _kinematics.YawDegrees, 0f) * Vector3.forward;
            Vector3 right = Quaternion.Euler(0f, _kinematics.YawDegrees, 0f) * Vector3.right;
            Vector3 horizontalMove = fwd * step.ForwardDisplacement;

            var cc = pm.Controller.CharacterController;
            Vector3 beforePos = ctrlTf.position;

            bool hitSolidWallFrontal = false;
            float horizDist = horizontalMove.magnitude;
            if (horizDist > 0.002f)
            {
                Vector3 moveDir = horizontalMove / horizDist;
                float probeDist = horizDist + 0.42f;
                float bestWallDist = float.MaxValue;
                Vector3 bestWallNormal = Vector3.zero;

                _whiskerOrigins[0] = beforePos + new Vector3(0f, 0.65f, 0f);
                _whiskerOrigins[1] = beforePos + new Vector3(0f, 1.35f, 0f) + right * 0.24f;
                _whiskerOrigins[2] = beforePos + new Vector3(0f, 1.35f, 0f) - right * 0.24f;

                Transform? bikeRootTf = _mountedBike.RootGo != null ? _mountedBike.RootGo.transform : null;
                for (int r = 0; r < _whiskerOrigins.Length; r++)
                {
                    int hitCount = Physics.RaycastNonAlloc(_whiskerOrigins[r], moveDir, _raycastHitBuf, probeDist, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
                    for (int i = 0; i < hitCount; i++)
                    {
                        var hit = _raycastHitBuf[i];
                        var col = hit.collider;
                        if (col == null || col.isTrigger) continue;
                        var colTf = col.transform;
                        if (colTf == null) continue;
                        if (colTf.IsChildOf(ctrlTf)) continue;
                        if (bikeRootTf != null && colTf.IsChildOf(bikeRootTf)) continue;
                        if (hit.normal.y >= 0.55f) continue;

                        if (hit.distance < bestWallDist)
                        {
                            bestWallDist = hit.distance;
                            bestWallNormal = hit.normal;
                        }
                    }
                }

                if (bestWallDist < float.MaxValue)
                {
                    float headOnDot = Vector3.Dot(moveDir, -bestWallNormal);
                    if (headOnDot >= 0.62f)
                    {
                        float safeDist = Mathf.Max(0f, bestWallDist - 0.36f);
                        horizontalMove = moveDir * Mathf.Min(horizDist, safeDist);
                        hitSolidWallFrontal = true;
                    }
                    else
                    {
                        Vector3 flatNormal = new Vector3(bestWallNormal.x, 0f, bestWallNormal.z).normalized;
                        horizontalMove = Vector3.ProjectOnPlane(horizontalMove, flatNormal);
                    }
                }
            }

            if (cc != null)
            {
                if (!cc.enabled) cc.enabled = true;

                Transform? bikeRootForGnd = _mountedBike.RootGo != null ? _mountedBike.RootGo.transform : null;
                float nowGndPre = Time.unscaledTime;
                if (!_hasCachedGroundY || horizDist > 0.002f || _isAirborne || !cc.isGrounded || nowGndPre >= _nextGroundSampleTime)
                {
                    _cachedGroundY = SampleGroundHeight(beforePos, beforePos.y, bikeRootForGnd, maxRayDist: 16.0f);
                    _hasCachedGroundY = true;
                    _nextGroundSampleTime = nowGndPre + 0.35f;
                }
                float preHeightAboveGround = beforePos.y - _cachedGroundY;
                bool groundedNow = cc.isGrounded && preHeightAboveGround <= 0.22f && _verticalVelocity <= 0.15f;

                if (groundedNow)
                {
                    if (_isAirborne)
                    {
                        HandleBikeLanding(audio, showToast);
                        _isAirborne = false;
                        _airborneTime = 0f;
                    }
                    // Track upward ramp momentum when riding fast up an incline
                    float rampVel = (_kinematics.SpeedMps > 2.0f && slopeDeg > 1.5f)
                        ? (_kinematics.SpeedMps * Mathf.Sin(slopeDeg * Mathf.Deg2Rad))
                        : 0f;
                    _smoothedGroundRiseVel = Mathf.Lerp(_smoothedGroundRiseVel, rampVel, Mathf.Clamp01(dt * 10f));
                    _verticalVelocity = -0.55f;
                    _wasGroundedLastFrame = true;
                }
                else
                {
                    if (_wasGroundedLastFrame)
                    {
                        // Natural BMX/road drop-off launch! Preserves ramp lift + subtle forward speed pop (NEVER starts at -2.2m/s!)
                        float speedPop = (preHeightAboveGround > 0.25f && _kinematics.SpeedMps > 4.0f)
                            ? Mathf.Clamp((_kinematics.SpeedMps - 3.8f) * 0.22f, 0f, 1.65f)
                            : 0f;
                        _verticalVelocity = Mathf.Clamp(Mathf.Max(0f, _smoothedGroundRiseVel * 0.90f) + speedPop, 0.25f, 3.8f);
                        _wasGroundedLastFrame = false;
                    }
                    _isAirborne = true;
                    _airborneTime += dt;
                    // Smooth cinematic bicycle hangtime gravity (11.5 m/s^2 gives authentic floaty jump arc over drops & stairs!)
                    _verticalVelocity = Mathf.Max(-19.5f, _verticalVelocity - 11.5f * dt);
                }

                Vector3 totalMove = horizontalMove + new Vector3(0f, _verticalVelocity * dt, 0f);
                var flags = cc.Move(totalMove);

                bool sidesCollided = hitSolidWallFrontal || (flags & CollisionFlags.Sides) != 0;
                if (sidesCollided && _kinematics.SpeedMps >= 4.5f && Time.unscaledTime >= _crashCooldownUntil)
                {
                    float actualHoriz = Vector2.Distance(new Vector2(beforePos.x, beforePos.z), new Vector2(ctrlTf.position.x, ctrlTf.position.z));
                    float expectedHoriz = Mathf.Abs(step.ForwardDisplacement);
                    if (hitSolidWallFrontal || (expectedHoriz > 0.04f && actualHoriz < expectedHoriz * 0.45f))
                    {
                        HandleCrashImpact(_kinematics.SpeedMps, audio, showToast, onCrashKnockOff);
                        if (_mountedBike == null)
                            return;
                    }
                }
            }
            else if (!hitSolidWallFrontal)
            {
                Vector3 nextPos = beforePos + horizontalMove;
                nextPos.y = SampleGroundHeight(nextPos, beforePos.y);
                ctrlTf.position = nextPos;
            }

            // Align rider root heading directly with bike heading
            ctrlTf.rotation = Quaternion.Euler(0f, _kinematics.YawDegrees, 0f);

            if (_mountedBike.RootGo == null)
                return;

            // Sample post-move ground height & handle instant drop detection / landing / zero-snap mid-air flight!
            Vector3 ridePos = ctrlTf.position;
            float nowGndT = Time.unscaledTime;
            bool needGroundSample = !_hasCachedGroundY || horizDist > 0.002f || _isAirborne || (cc != null && !cc.isGrounded) || nowGndT >= _nextGroundSampleTime;
            if (needGroundSample)
            {
                _cachedGroundY = SampleGroundHeight(ridePos, ridePos.y, _mountedBike.RootGo.transform, maxRayDist: 16.0f);
                _hasCachedGroundY = true;
                _nextGroundSampleTime = nowGndT + 0.35f;
            }
            float groundY = _cachedGroundY;
            float postHeightAboveGround = ridePos.y - groundY;

            if (cc != null)
            {
                if (cc.isGrounded && postHeightAboveGround <= 0.18f && _verticalVelocity <= 0.15f)
                {
                    if (_isAirborne)
                    {
                        HandleBikeLanding(audio, showToast);
                        _isAirborne = false;
                        _airborneTime = 0f;
                    }
                    _wasGroundedLastFrame = true;
                }
                else if (postHeightAboveGround > 0.24f)
                {
                    if (!_isAirborne && _wasGroundedLastFrame)
                    {
                        float speedPop = _kinematics.SpeedMps > 4.0f
                            ? Mathf.Clamp((_kinematics.SpeedMps - 3.8f) * 0.22f, 0f, 1.65f)
                            : 0f;
                        _verticalVelocity = Mathf.Clamp(Mathf.Max(0f, _smoothedGroundRiseVel * 0.90f) + speedPop, 0.25f, 3.8f);
                        _wasGroundedLastFrame = false;
                    }
                    _isAirborne = true;
                }
            }

            // Smooth suspension landing dip recovery
            _landingDip = Mathf.SmoothDamp(_landingDip, 0f, ref _landingDipVel, 0.12f, 2.5f, dt);

            // CRITICAL: While airborne, NEVER snap bikeWorldPos.y down to groundY — follow the true parabolic arc 1:1!
            float bikeWorldY = (_isAirborne || postHeightAboveGround > 0.15f)
                ? ridePos.y
                : (Mathf.Lerp(ridePos.y, groundY, 0.65f) - _landingDip);
            Vector3 bikeWorldPos = new Vector3(ridePos.x, bikeWorldY, ridePos.z);

            // Dynamic airborne nose pitch (nose lifts smoothly on takeoff, dips gently along descent arc!)
            float targetAirPitch = _isAirborne
                ? Mathf.Clamp(-Mathf.Atan2(_verticalVelocity, Mathf.Max(Mathf.Abs(_kinematics.SpeedMps), 5.0f)) * Mathf.Rad2Deg * 0.65f, -14f, 14f)
                : 0f;
            _airbornePitchDeg = Mathf.Lerp(_airbornePitchDeg, targetAirPitch, Mathf.Clamp01(dt * (_isAirborne ? 7.5f : 12f)));

            _mountedBike.RootGo.transform.position = bikeWorldPos;
            _mountedBike.RootGo.transform.rotation = Quaternion.Euler(
                _kinematics.PitchDiveDegrees + _airbornePitchDeg,
                _kinematics.YawDegrees,
                _kinematics.LeanRollDegrees);
            _mountedBike.WheelSpinAngle = _kinematics.WheelSpinRadians * Mathf.Rad2Deg;

            // Smooth vestibular camera heading follow (glides softly behind A/D bike turns instead of rigid snapping!)
            float headingDiff = Mathf.DeltaAngle(_cameraFollowHeadingDeg, _kinematics.YawDegrees);
            // Clamp maximum lag to ±24 deg so sharp U-turns keep forward sightline clear
            if (Mathf.Abs(headingDiff) > 24f)
            {
                _cameraFollowHeadingDeg = _kinematics.YawDegrees - Mathf.Sign(headingDiff) * 24f;
                headingDiff = Mathf.Sign(headingDiff) * 24f;
            }
            float smoothT = 1f - Mathf.Exp(-4.2f * dt);
            _cameraFollowHeadingDeg = (_cameraFollowHeadingDeg + headingDiff * smoothT + 360f) % 360f;

            // Smooth corner lean roll value (subtle ±3.5 deg max)
            if (BikePlugin.Settings.EnableCameraCornerLean.Value)
                _appliedCameraRoll = Mathf.Lerp(_appliedCameraRoll, _kinematics.LeanRollDegrees, Mathf.Clamp01(dt * 6f));
            else
                _appliedCameraRoll = 0f;

            // Write live state back to WorldBikeState for persistence & co-op sync
            var st = _mountedBike.State;
            st.Position = new Vec3(bikeWorldPos.x, bikeWorldPos.y, bikeWorldPos.z);
            st.YawDegrees = _kinematics.YawDegrees;
            st.RollDegrees = _kinematics.LeanRollDegrees;
            st.SpeedMps = _kinematics.SpeedMps;
            st.SteerAngleDegrees = _kinematics.SteerAngleDegrees;
        }

        /// <summary>
        /// Runs inside vFirstPersonCamera.LateUpdate's exact slot (BEFORE Unity's SkinnedMeshRenderer skinning job!)
        /// AND falls back to HoboBikeBehaviour.LateUpdate if fpCam was not active.
        /// Zero URP beginCameraRendering trampoline overhead -> steady 90 FPS & 100% live GPU skinning!
        /// </summary>
        private void OnRidingLateUpdateSlot()
        {
            var pm = PlayerManager.Instance;
            if (_mountedBike == null || pm == null || pm.Controller == null) return;
            ApplyFinalRiderPoseAndCamera(pm, Time.deltaTime);
        }

        public void LateUpdateRiding(float dt)
        {
            if (_mountedBike == null || _mountedBike.RootGo == null)
                return;

            var pm = PlayerManager.Instance;
            if (pm == null || pm.Controller == null)
                return;

            BikeGameHooks.LocalPlayerRidingBike = true;
            if (_savedTpCamera != null && _savedTpCamera.enabled)
                _savedTpCamera.enabled = false;
            if (pm.Input != null)
            {
                pm.Input.lockCameraInput = true;
                pm.Input.ignoreCameraRotation = true;
            }

            // When vFirstPersonCamera is active, let OnRidingLateUpdateSlot() run our pose+camera
            // in vFirstPersonCamera's LATE scene slot (after all other LateUpdates & right before GPU skinning!).
            // Fall back here only if vFirstPersonCamera is absent or disabled.
            if (_fpCamera == null || !_fpCamera.enabled)
                ApplyFinalRiderPoseAndCamera(pm, dt);
        }

        private void UpdateArticulatedBikeVisuals(float dt)
        {
            if (_mountedBike == null || _mountedBike.RootGo == null) return;

            if (_mountedBike.Rig != null && _mountedBike.Rig.HasArticulatedRig)
            {
                _mountedBike.Rig.ApplyKinematics(
                    _kinematics.SteerAngleDegrees,
                    _kinematics.WheelSpinRadians,
                    _kinematics.PedalPhaseRadians,
                    dt);
            }
            else
            {
                if (_mountedBike.HandlebarPivot != null)
                    _mountedBike.HandlebarPivot.localRotation = Quaternion.Euler(0f, _kinematics.SteerAngleDegrees, 0f);
                float wDeg = _kinematics.WheelSpinRadians * Mathf.Rad2Deg;
                if (_mountedBike.FrontWheel != null)
                    _mountedBike.FrontWheel.localRotation = Quaternion.Euler(wDeg, 0f, 0f);
                if (_mountedBike.RearWheel != null)
                    _mountedBike.RearWheel.localRotation = Quaternion.Euler(wDeg, 0f, 0f);
            }
        }

        private void ApplyFinalRiderPoseAndCamera(PlayerManager pm, float dt)
        {
            if (_mountedBike == null || _mountedBike.RootGo == null || pm.Controller == null)
                return;

            int frame = Time.frameCount;
            if (_lastFinalPoseFrame == frame)
                return;
            _lastFinalPoseFrame = frame;

            Transform bikeTf = _mountedBike.RootGo.transform;
            pm.Controller.transform.rotation = Quaternion.Euler(0f, _kinematics.YawDegrees, 0f);

            // 1. Update 3D articulated bike rig BEFORE IK so grip & foot anchors are at exact final world coordinates!
            UpdateArticulatedBikeVisuals(dt);

            // 2. Drive real LBS-skinned full-body cycling rider (true seated pelvis, arms gripping turning handlebars,
            //    legs pedaling 360 deg on horizontal pedals, real seated shadow!) while keeping stiff standing SMR hidden!
            Vector3 eyeWorldPos;
            if (_skinnedRider.IsReady)
            {
                if (_hiddenVanillaBodySmr != null && _hiddenVanillaBodySmr.enabled)
                    _hiddenVanillaBodySmr.enabled = false;

                eyeWorldPos = _skinnedRider.UpdatePoseAndSkin(
                    _mountedBike.Rig,
                    bikeTf,
                    _mountedBike.State.Stats.Quality,
                    _kinematics.SpeedMps,
                    _kinematics.SteerAngleDegrees,
                    _kinematics.PedalPhaseRadians,
                    _kinematics.IsActivelyPedaling,
                    _freeLook.RelativeYawDeg,
                    _freeLook.PitchDeg,
                    dt);
            }
            else
            {
                Animator? anim = ResolveLocalAnimator(pm);
                eyeWorldPos = _poseSolver.ApplyRiderPose(
                    _fpCamera != null ? _fpCamera.humanoidAnimator : null,
                    pm.Model != null ? pm.Model.transform : null,
                    pm.Controller.transform,
                    anim,
                    _mountedBike.Rig,
                    bikeTf,
                    _mountedBike.State.Stats.Quality,
                    _kinematics.SpeedMps,
                    _kinematics.SteerAngleDegrees,
                    _kinematics.PedalPhaseRadians,
                    _kinematics.IsActivelyPedaling,
                    _freeLook.RelativeYawDeg,
                    _freeLook.PitchDeg,
                    hideLocalHeadMesh: true,
                    dt: dt);
            }

            // 3. Anchor first-person camera at real seated eye point with smooth damped heading & progressive free-look
            var cam = _boundCamera != null ? _boundCamera : ResolveActiveCamera();
            if (cam != null && cam.transform != null)
            {
                if (!_cameraCaptured) CaptureFirstPersonCamera(pm);
                float worldYaw = _freeLook.ComputeWorldCameraYaw(_cameraFollowHeadingDeg);
                float worldPitch = _freeLook.PitchDeg;
                float forwardFactor = Mathf.Cos(_freeLook.RelativeYawDeg * Mathf.Deg2Rad);
                float roll = _appliedCameraRoll * forwardFactor;

                Quaternion camRot = Quaternion.Euler(worldPitch, worldYaw, roll);
                cam.transform.SetPositionAndRotation(eyeWorldPos, camRot);

                if (_hasSavedCameraFov)
                {
                    float targetFov = Mathf.Max(_savedCameraFov, RidingCameraFov);
                    float fovT = 1f - Mathf.Exp(-8f * Mathf.Max(0.001f, dt));
                    try { cam.fieldOfView = Mathf.Lerp(cam.fieldOfView, targetFov, fovT); } catch { }
                }
            }
        }

        /// <summary>
        /// Short-range anti-stuck rescue: uprights a fallen or geometry-wedged bike within 3.2m
        /// and nudges it gently toward the player's clear standing spot (never remote teleport).
        /// </summary>
        public bool TryUnstickNearbyBike(WorldBikeInstance bike, Vector3 playerPos, out Vec3 newPos, out float newYaw)
        {
            newPos = bike.State.Position;
            newYaw = bike.State.YawDegrees;

            if (bike?.RootGo == null || bike.State.IsBeingRidden)
                return false;

            Vector3 bikePos = bike.RootGo.transform.position;
            float dist = Vector3.Distance(bikePos, playerPos);
            if (dist > 3.6f)
                return false;

            // Place uprighted bike safely 1.45m BESIDE the player (NEVER on top of the player's capsule!)
            Vector3 fromPlayer = bikePos - playerPos;
            fromPlayer.y = 0f;
            if (fromPlayer.sqrMagnitude < 0.04f)
            {
                var cam = ResolveActiveCamera();
                fromPlayer = cam != null ? cam.transform.forward : Vector3.forward;
                fromPlayer.y = 0f;
            }
            fromPlayer = fromPlayer.sqrMagnitude > 0.001f ? fromPlayer.normalized : Vector3.forward;

            Vector3 safeTarget = playerPos + fromPlayer * 1.45f;
            // Sample true world ground IGNORING both the player's capsule AND the bike's own collider!
            float groundY = SampleGroundHeight(safeTarget, playerPos.y, bike.RootGo.transform);
            // Clamp against ceilings/overhangs so bike can NEVER jump onto the player's head!
            safeTarget.y = Mathf.Clamp(groundY, playerPos.y - 1.2f, playerPos.y + 0.35f);

            float uprightYaw = Mathf.Atan2(-fromPlayer.z, fromPlayer.x) * Mathf.Rad2Deg;
            bike.RootGo.transform.position = safeTarget;
            bike.RootGo.transform.rotation = Quaternion.Euler(0f, uprightYaw, 0f);
            bike.Rig?.ResetToParkedPose();

            bike.State.Position = new Vec3(safeTarget.x, safeTarget.y, safeTarget.z);
            bike.State.YawDegrees = uprightYaw;
            bike.State.RollDegrees = 0f;
            bike.NetTargetPos = safeTarget;
            bike.NetTargetYaw = uprightYaw;
            bike.NetTargetRoll = 0f;

            newPos = bike.State.Position;
            newYaw = uprightYaw;
            return true;
        }

        private void CaptureFirstPersonCamera(PlayerManager pm)
        {
            _cameraCaptured = true;
            var cam = ResolveActiveCamera();
            _boundCamera = cam;
            if (cam != null && !_hasSavedCameraFov)
            {
                try
                {
                    float curFov = cam.fieldOfView;
                    if (curFov >= 35f && curFov <= 115f)
                    {
                        _savedCameraFov = curFov;
                        _hasSavedCameraFov = true;
                    }
                }
                catch { }
            }

            // Locate the real vFirstPersonCamera (captured via Harmony hook or scene lookup!)
            try
            {
                _fpCamera = BikeGameHooks.ActiveFirstPersonCamera;
                if (_fpCamera == null && cam != null)
                    _fpCamera = cam.GetComponent<vFirstPersonCamera>() ?? cam.GetComponentInParent<vFirstPersonCamera>();
                if (_fpCamera == null)
                    _fpCamera = UnityEngine.Object.FindObjectOfType<vFirstPersonCamera>();
            }
            catch { }

            try
            {
                if (pm.Input != null)
                {
                    _savedLockCameraInput = pm.Input.lockCameraInput;
                    pm.Input.lockCameraInput = true;
                    pm.Input.ignoreCameraRotation = true;
                    _savedTpCamera = pm.Input.tpCamera;
                }
            }
            catch { }

            try
            {
                if (_savedTpCamera != null)
                {
                    _savedTpCameraEnabled = _savedTpCamera.enabled;
                    _savedLockCamera = _savedTpCamera.lockCamera;
                    _savedTpCamera.lockCamera = true;
                    _savedTpCamera.enabled = false;
                }
            }
            catch { }

            // Temporarily disable competing vanilla HeadTrackSimple / vHeadTrack / IKSolver on the player
            DisableCompetingIkBehaviours(pm);
        }

        private void DisableCompetingIkBehaviours(PlayerManager pm)
        {
            _disabledIkBehaviours.Clear();
            if (pm.Controller == null) return;
            try
            {
                void DisableAll<T>(GameObject go) where T : Behaviour
                {
                    var comps = go.GetComponentsInChildren<T>(true);
                    for (int i = 0; i < comps.Length; i++)
                    {
                        var c = comps[i];
                        if (c == null) continue;
                        _disabledIkBehaviours.Add((c, c.enabled));
                        c.enabled = false;
                    }
                }
                DisableAll<HeadTrackSimple>(pm.Controller.gameObject);
                DisableAll<vHeadTrack>(pm.Controller.gameObject);
                DisableAll<IKSolver>(pm.Controller.gameObject);
            }
            catch { }
        }

        private void RestoreDisabledIkBehaviours()
        {
            for (int i = 0; i < _disabledIkBehaviours.Count; i++)
            {
                var (comp, prev) = _disabledIkBehaviours[i];
                if (comp != null)
                {
                    try { comp.enabled = prev; } catch { }
                }
            }
            _disabledIkBehaviours.Clear();
        }

        private void ReleaseFirstPersonCamera(PlayerManager? pm, float finalWorldYaw, float finalPitch)
        {
            if (!_cameraCaptured)
                return;
            _cameraCaptured = false;

            RestoreDisabledIkBehaviours();

            try
            {
                if (_fpCamera != null)
                {
                    // Sync vFirstPersonCamera yaw/pitch seamlessly on dismount!
                    _fpCamera.x = finalWorldYaw;
                    _fpCamera.y = Mathf.Clamp(-finalPitch, -75f, 75f);
                }
            }
            catch { }

            try
            {
                if (_savedTpCamera != null)
                {
                    _savedTpCamera.mouseX = finalWorldYaw;
                    _savedTpCamera.mouseY = Mathf.Clamp(-finalPitch, -75f, 75f);
                    _savedTpCamera.lockCamera = _savedLockCamera;
                    _savedTpCamera.enabled = _savedTpCameraEnabled;
                }
                if (pm != null && pm.Input != null)
                {
                    pm.Input.lockCameraInput = _savedLockCameraInput;
                    pm.Input.ignoreCameraRotation = false;
                }
            }
            catch { }

            if (_boundCamera != null && _hasSavedCameraFov)
            {
                try { _boundCamera.fieldOfView = _savedCameraFov; } catch { }
            }
            _hasSavedCameraFov = false;

            _boundCamera = null;
            _fpCamera = null;
            _savedTpCamera = null;
        }

        private void ForceExitCrouchAndSuppressLocomotion(PlayerManager pm, bool forceFullSync)
        {
            var ctrl = pm.Controller;
            if (ctrl == null) return;

            bool wasSprinting = ctrl.isSprinting || pm.inSprint;
            pm.inSprint = false;
            ctrl.isCrouching = false;
            ctrl.inCrouchArea = false;
            ctrl.autoCrouch = false;
            ctrl.isSprinting = false;
            if (wasSprinting || forceFullSync)
                ctrl.Sprint(false);
            ctrl.input = Vector2.zero;
            ctrl.oldInput = Vector2.zero;
            ctrl.speed = 0f;
            ctrl._speed = 0f;
            ctrl.stopMove = true;
            ctrl.lockMovement = true;
            ctrl.lockSpeed = true;
            ctrl.lockRotation = true;
            ctrl.disableGravity = true;

            var inp = pm.Input;
            if (inp != null)
            {
                inp.oldInput = Vector2.zero;
                inp.lockCameraInput = true;
                if (forceFullSync || !_basicInputLocked)
                {
                    inp.SetLockBasicInput(true);
                    _basicInputLocked = true;
                }
            }

            // ONLY call verified unstripped integer-hash Animator setters (NEVER string overloads in IL2CPP!),
            // throttled once settled because the vanilla body SMR is hidden while riding!
            float nowT = Time.unscaledTime;
            if (forceFullSync || nowT >= _nextAnimSuppressTime)
            {
                _nextAnimSuppressTime = nowT + 0.25f;
                var anim = ResolveLocalAnimator(pm);
                if (anim != null)
                {
                    anim.SetBool(HashIsCrouching, false);
                    anim.SetFloat(HashInputVertical, 0f);
                    anim.SetFloat(HashInputHorizontal, 0f);
                    anim.SetFloat(HashInputMagnitude, 0f);
                }
            }
        }

        private Animator? ResolveLocalAnimator(PlayerManager pm)
        {
            if (_localAnimator != null)
                return _localAnimator;
            try
            {
                if (pm.Controller == null) return null;
                Animator? a = pm.Controller.GetComponent<Animator>();
                if (a == null) a = pm.Controller.GetComponentInChildren<Animator>();
                _localAnimator = a;
                return a;
            }
            catch
            {
                return null;
            }
        }

        private void HandleCrashImpact(
            float impactSpeed,
            BikeAudioSynth audio,
            Action<string> showToast,
            Action<WorldBikeInstance> onCrashKnockOff)
        {
            if (_mountedBike == null) return;

            _crashCooldownUntil = Time.unscaledTime + 1.1f;
            var crash = BikeKinematicsModel.EvaluateCrash(impactSpeed);
            if (!crash.IsCrash) return;

            audio.PlayCrash();
            _mountedBike.State.Durability = Mathf.Max(0f, _mountedBike.State.Durability - crash.DurabilityLoss);

            if (crash.TriggerKnockOff)
            {
                var ch = Character.Instance;
                try
                {
                    if (ch != null && ch.Health != null && crash.HealthDamage > 0f)
                        ch.Health.ChangeBaseValue(-crash.HealthDamage, true, false);
                    if (ch != null && ch.Morale != null && crash.MoraleLoss > 0f)
                        ch.Morale.ChangeBaseValue(-crash.MoraleLoss, true, false);
                }
                catch { }

#if HOBOBIKE_EN
                showToast($"High-speed crash! Bike Durability -{crash.DurabilityLoss:0}, Health -{crash.HealthDamage:0}");
#else
                showToast($"高速撞车摔下！车辆耐久 -{crash.DurabilityLoss:0}，生命 -{crash.HealthDamage:0}");
#endif
                var crashedBike = _mountedBike;
                onCrashKnockOff(crashedBike);
            }
            else
            {
                _kinematics = new BikeKinematicsState
                {
                    SpeedMps = _kinematics.SpeedMps * 0.25f,
                    YawDegrees = _kinematics.YawDegrees,
                    SteerAngleDegrees = _kinematics.SteerAngleDegrees,
                    LeanRollDegrees = _kinematics.LeanRollDegrees,
                    PitchDiveDegrees = 3.0f,
                    PedalPhaseRadians = _kinematics.PedalPhaseRadians,
                    WheelSpinRadians = _kinematics.WheelSpinRadians,
                    IsActivelyPedaling = false,
                    IsSprintingActive = false
                };
#if HOBOBIKE_EN
                showToast($"Hard scrape! Bike Durability -{crash.DurabilityLoss:0} ({_mountedBike.State.Durability:0}/{_mountedBike.State.Stats.MaxDurability:0} left)");
#else
                showToast($"剐蹭撞击！车辆耐久 -{crash.DurabilityLoss:0}（剩余 {_mountedBike.State.Durability:0}/{_mountedBike.State.Stats.MaxDurability:0}）");
#endif
            }
        }

        private void HandleBikeLanding(BikeAudioSynth audio, Action<string> showToast)
        {
            if (_airborneTime < 0.16f)
                return;

            float fallSpeed = Mathf.Max(0f, -_verticalVelocity);
            _landingDip = Mathf.Clamp(fallSpeed * 0.015f, 0.025f, 0.11f);
            _landingDipVel = 0f;
            audio.PlayLandingThud(Mathf.Clamp01(fallSpeed / 10.0f));

            // Only extreme high-roof drops (fallSpeed > 12.5 m/s) chip bike durability; normal stairs/curbs land cleanly!
            if (_mountedBike != null && fallSpeed > 12.5f && Time.unscaledTime >= _crashCooldownUntil)
            {
                _crashCooldownUntil = Time.unscaledTime + 1.0f;
                float durLoss = Mathf.Round(Mathf.Clamp((fallSpeed - 12.0f) * 2.2f, 3f, 14f));
                _mountedBike.State.Durability = Mathf.Max(0f, _mountedBike.State.Durability - durLoss);
#if HOBOBIKE_EN
                showToast($"Hard landing! Frame Durability -{durLoss:0}");
#else
                showToast($"高处重落地！车架耐久 -{durLoss:0}");
#endif
            }
        }

        /// <summary>
        /// Samples solid world ground height using verified-unstripped Physics.RaycastNonAlloc (ZERO heap allocs!),
        /// strictly ignoring triggers, the local player's collider, and the bicycle's own collider!
        /// </summary>
        private static float SampleGroundHeight(Vector3 pos, float fallbackY, Transform? ignoreBikeRoot = null, float maxRayDist = 4.5f)
        {
            Vector3 origin;
            origin.x = pos.x;
            origin.y = pos.y + 1.0f;
            origin.z = pos.z;

            Transform? playerTf = null;
            var pm = PlayerManager.Instance;
            if (pm != null && pm.Controller != null)
                playerTf = pm.Controller.transform;

            int hitCount = Physics.RaycastNonAlloc(origin, Vector3.down, _raycastHitBuf, maxRayDist, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
            if (hitCount > 0)
            {
                float bestDist = float.MaxValue;
                float bestY = fallbackY;
                for (int i = 0; i < hitCount; i++)
                {
                    var hit = _raycastHitBuf[i];
                    var col = hit.collider;
                    if (col == null || col.isTrigger) continue;
                    var colTf = col.transform;
                    if (colTf == null) continue;
                    if (playerTf != null && colTf.IsChildOf(playerTf)) continue;
                    if (ignoreBikeRoot != null && colTf.IsChildOf(ignoreBikeRoot)) continue;
                    if (hit.normal.y < 0.45f) continue; // ignore vertical walls

                    if (hit.distance < bestDist)
                    {
                        bestDist = hit.distance;
                        bestY = hit.point.y;
                    }
                }
                if (bestDist < float.MaxValue)
                    return bestY;
            }
            return fallbackY;
        }

        /// <summary>
        /// Samples true terrain slope along the bicycle's real 1.80m front-to-rear wheelbase using
        /// SampleGroundHeight (strictly ignoring player colliders, bike colliders, and triggers!).
        /// Guaranteed physically antisymmetric: turning 180 deg flips uphill (+deg) to downhill (-deg) exactly!
        /// </summary>
        private static float SampleForwardSlopeDegrees(Vector3 pos, float yawDeg, Transform? ignoreBikeRoot = null)
        {
            const float halfWheelbase = 0.90f;
            Vector3 fwd = Quaternion.Euler(0f, yawDeg, 0f) * Vector3.forward;
            Vector3 frontPt = pos + fwd * halfWheelbase;
            Vector3 rearPt = pos - fwd * halfWheelbase;

            float yCenter = SampleGroundHeight(pos, pos.y, ignoreBikeRoot);
            float yFront = SampleGroundHeight(new Vector3(frontPt.x, yCenter, frontPt.z), yCenter, ignoreBikeRoot);
            float yRear = SampleGroundHeight(new Vector3(rearPt.x, yCenter, rearPt.z), yCenter, ignoreBikeRoot);

            float dy = yFront - yRear;
            // Reject abrupt sidewalk curbs / staircases (>0.65m step across 1.8m) so stepping off a curb never launches the bike
            if (Mathf.Abs(dy) > 0.65f)
                return 0f;

            float deg = Mathf.Atan2(dy, halfWheelbase * 2f) * Mathf.Rad2Deg;
            // Small flat-pavement cobblestone noise deadband (±1.2 deg)
            return Mathf.Abs(deg) < 1.2f ? 0f : deg;
        }

        /// <summary>
        /// Resolves the active gameplay 3D camera using ONLY verified unstripped IL2CPP APIs:
        /// 1. CameraManager.Instance.m_Camera (unstripped field — NEVER call stripped .Camera property!)
        /// 2. InteractoGlobalManager.Instance.TargetCamera
        /// 3. Camera.main
        /// 4. Camera.GetAllCameras(buf) [Cached=True] (game camera has tag="Untagged"!)
        /// </summary>
        public static Camera? ResolveActiveCamera()
        {
            if (_cachedActiveCamera != null && _cachedActiveCamera.enabled && _cachedActiveCamera.gameObject != null && _cachedActiveCamera.gameObject.activeInHierarchy && Time.unscaledTime < _nextCamResolveTime)
                return _cachedActiveCamera;

            _nextCamResolveTime = Time.unscaledTime + 1.0f;
            Camera? cam = null;

            try
            {
                var cm = global::Core.CameraManager.Instance;
                if (cm != null) cam = cm.m_Camera;
            }
            catch { }
            if (cam == null)
            {
                try
                {
                    var igm = global::UI.InteractoGlobalManager.Instance;
                    if (igm != null) cam = igm.TargetCamera;
                }
                catch { }
            }
            if (cam == null)
            {
                try { cam = Camera.main; } catch { }
            }
            if (cam == null)
            {
                try
                {
                    int cnt = Camera.allCamerasCount;
                    if (cnt > 0)
                    {
                        if (_cameraBuf == null || _cameraBuf.Length < cnt)
                            _cameraBuf = new Il2CppReferenceArray<Camera>(Math.Max(cnt, 8));
                        int got = Camera.GetAllCameras(_cameraBuf);
                        for (int i = 0; i < got; i++)
                        {
                            var c = _cameraBuf[i];
                            if (c == null || !c.enabled || c.gameObject == null || !c.gameObject.activeInHierarchy) continue;
                            if (c.name != null && c.name.IndexOf("Reflection", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                            cam = c;
                            break;
                        }
                    }
                }
                catch { }
            }

            _cachedActiveCamera = cam;
            return cam;
        }

        public void Dispose()
        {
            ForceAbortOnLeaveGame();
            _skinnedRider.Dispose();
        }
    }
}
