using System;
using System.Collections.Generic;
using Game;
using HoboBike.Core;
using UnityEngine;

namespace HoboBike.GameBridge
{
    /// <summary>
    /// Rig-agnostic, idempotent full-body cycling IK solver built specifically for Hobo: Tough Life's
    /// live Game.HumanoidAnimator.boneStructure (indexed by ESimplifiedHumanBodyBones) + active-only fallback scan.
    ///
    /// Key invariants:
    /// - Binds DIRECTLY to the live rendered skeleton via Game.HumanoidAnimator.boneStructure (and skips inactive LOD/dummy rigs!)
    /// - Captures neutral standing localRotations on first bind and resets them each frame before solving so
    ///   50Hz AnimatePhysics vs 90+ FPS rendering NEVER causes rotational drift, jitter, or overwrite!
    /// - Supports posing multiple active skeletons if a separate shadow/body rig exists under the player.
    /// </summary>
    public sealed class BikeRiderPoseSolver
    {
        private sealed class RiderBones
        {
            public Transform? Hips;
            public Transform? Spine;
            public Transform? Chest;
            public Transform? Neck;
            public Transform? Head;

            public Transform? LeftShoulder;
            public Transform? LeftUpperArm;
            public Transform? LeftLowerArm;
            public Transform? LeftHand;

            public Transform? RightShoulder;
            public Transform? RightUpperArm;
            public Transform? RightLowerArm;
            public Transform? RightHand;

            public Transform? LeftUpperLeg;
            public Transform? LeftLowerLeg;
            public Transform? LeftFoot;

            public Transform? RightUpperLeg;
            public Transform? RightLowerLeg;
            public Transform? RightFoot;

            public readonly List<Transform> LeftFingers = new();
            public readonly List<Transform> RightFingers = new();

            // Captured neutral standing pose for idempotent frame-rate-independent solving!
            public Quaternion RestHipsLocalRot;
            public Quaternion RestSpineLocalRot;
            public Quaternion RestChestLocalRot;
            public Quaternion RestNeckLocalRot;
            public Quaternion RestHeadLocalRot;
            public Quaternion RestLUpperArmLocalRot;
            public Quaternion RestLLowerArmLocalRot;
            public Quaternion RestLHandLocalRot;
            public Quaternion RestRUpperArmLocalRot;
            public Quaternion RestRLowerArmLocalRot;
            public Quaternion RestRHandLocalRot;
            public Quaternion RestLUpperLegLocalRot;
            public Quaternion RestLLowerLegLocalRot;
            public Quaternion RestLFootLocalRot;
            public Quaternion RestRUpperLegLocalRot;
            public Quaternion RestRLowerLegLocalRot;
            public Quaternion RestRFootLocalRot;
            public readonly List<Quaternion> RestLeftFingerLocalRots = new();
            public readonly List<Quaternion> RestRightFingerLocalRots = new();
            public Quaternion LastWrittenSpineLocalRot;
            public bool RestCaptured;

            public Vector3 SavedHeadScale = Vector3.one;
            public bool HeadScaleHidden;
            public string SourceTag = string.Empty;

            public bool IsValid => Hips != null && LeftUpperArm != null && LeftLowerArm != null && LeftHand != null &&
                                   LeftUpperLeg != null && LeftLowerLeg != null && LeftFoot != null;

            public int BoundCoreCount
            {
                get
                {
                    int c = 0;
                    if (Hips != null) c++;
                    if (Spine != null) c++;
                    if (Chest != null) c++;
                    if (Neck != null) c++;
                    if (Head != null) c++;
                    if (LeftUpperArm != null) c++;
                    if (LeftLowerArm != null) c++;
                    if (LeftHand != null) c++;
                    if (RightUpperArm != null) c++;
                    if (RightLowerArm != null) c++;
                    if (RightHand != null) c++;
                    if (LeftUpperLeg != null) c++;
                    if (LeftLowerLeg != null) c++;
                    if (LeftFoot != null) c++;
                    if (RightUpperLeg != null) c++;
                    if (RightLowerLeg != null) c++;
                    if (RightFoot != null) c++;
                    return c;
                }
            }

            public void PrepareNeutralFramePose()
            {
                if (Hips == null) return;
                // Detect whether Unity's Animator wrote a fresh standing-idle pose since last frame:
                // - If Spine.localRotation differs from what we wrote last frame -> Animator just ticked! Snapshot fresh neutral pose.
                // - If Spine.localRotation equals what we wrote (50Hz AnimatePhysics between 90fps frames) -> restore snapshot to avoid accumulation!
                bool animatorRefreshed = !RestCaptured || (Spine != null && Quaternion.Angle(Spine.localRotation, LastWrittenSpineLocalRot) > 0.15f);
                if (animatorRefreshed)
                {
                    RestCaptured = true;
                    RestHipsLocalRot = Hips.localRotation;
                    if (Spine != null) RestSpineLocalRot = Spine.localRotation;
                    if (Chest != null) RestChestLocalRot = Chest.localRotation;
                    if (Neck != null) RestNeckLocalRot = Neck.localRotation;
                    if (Head != null) RestHeadLocalRot = Head.localRotation;
                    if (LeftUpperArm != null) RestLUpperArmLocalRot = LeftUpperArm.localRotation;
                    if (LeftLowerArm != null) RestLLowerArmLocalRot = LeftLowerArm.localRotation;
                    if (LeftHand != null) RestLHandLocalRot = LeftHand.localRotation;
                    if (RightUpperArm != null) RestRUpperArmLocalRot = RightUpperArm.localRotation;
                    if (RightLowerArm != null) RestRLowerArmLocalRot = RightLowerArm.localRotation;
                    if (RightHand != null) RestRHandLocalRot = RightHand.localRotation;
                    if (LeftUpperLeg != null) RestLUpperLegLocalRot = LeftUpperLeg.localRotation;
                    if (LeftLowerLeg != null) RestLLowerLegLocalRot = LeftLowerLeg.localRotation;
                    if (LeftFoot != null) RestLFootLocalRot = LeftFoot.localRotation;
                    if (RightUpperLeg != null) RestRUpperLegLocalRot = RightUpperLeg.localRotation;
                    if (RightLowerLeg != null) RestRLowerLegLocalRot = RightLowerLeg.localRotation;
                    if (RightFoot != null) RestRFootLocalRot = RightFoot.localRotation;
                    RestLeftFingerLocalRots.Clear();
                    for (int i = 0; i < LeftFingers.Count; i++) RestLeftFingerLocalRots.Add(LeftFingers[i].localRotation);
                    RestRightFingerLocalRots.Clear();
                    for (int i = 0; i < RightFingers.Count; i++) RestRightFingerLocalRots.Add(RightFingers[i].localRotation);
                }
                else
                {
                    ResetToRestPose();
                }
            }

            public void RecordWrittenPose()
            {
                if (Spine != null)
                    LastWrittenSpineLocalRot = Spine.localRotation;
            }

            public void ResetToRestPose()
            {
                if (!RestCaptured) return;
                if (Hips != null) Hips.localRotation = RestHipsLocalRot;
                if (Spine != null) Spine.localRotation = RestSpineLocalRot;
                if (Chest != null) Chest.localRotation = RestChestLocalRot;
                if (Neck != null) Neck.localRotation = RestNeckLocalRot;
                if (Head != null) Head.localRotation = RestHeadLocalRot;
                if (LeftUpperArm != null) LeftUpperArm.localRotation = RestLUpperArmLocalRot;
                if (LeftLowerArm != null) LeftLowerArm.localRotation = RestLLowerArmLocalRot;
                if (LeftHand != null) LeftHand.localRotation = RestLHandLocalRot;
                if (RightUpperArm != null) RightUpperArm.localRotation = RestRUpperArmLocalRot;
                if (RightLowerArm != null) RightLowerArm.localRotation = RestRLowerArmLocalRot;
                if (RightHand != null) RightHand.localRotation = RestRHandLocalRot;
                if (LeftUpperLeg != null) LeftUpperLeg.localRotation = RestLUpperLegLocalRot;
                if (LeftLowerLeg != null) LeftLowerLeg.localRotation = RestLLowerLegLocalRot;
                if (LeftFoot != null) LeftFoot.localRotation = RestLFootLocalRot;
                if (RightUpperLeg != null) RightUpperLeg.localRotation = RestRUpperLegLocalRot;
                if (RightLowerLeg != null) RightLowerLeg.localRotation = RestRLowerLegLocalRot;
                if (RightFoot != null) RightFoot.localRotation = RestRFootLocalRot;
                for (int i = 0; i < LeftFingers.Count && i < RestLeftFingerLocalRots.Count; i++)
                    if (LeftFingers[i] != null) LeftFingers[i].localRotation = RestLeftFingerLocalRots[i];
                for (int i = 0; i < RightFingers.Count && i < RestRightFingerLocalRots.Count; i++)
                    if (RightFingers[i] != null) RightFingers[i].localRotation = RestRightFingerLocalRots[i];
            }
        }

        private readonly List<RiderBones> _skeletons = new();
        private float _leftFootGroundBlend = 1f;
        private bool _boundAttempted;

        public void Reset()
        {
            RestoreHiddenHead();
            _skeletons.Clear();
            _leftFootGroundBlend = 1f;
            _boundAttempted = false;
        }

        public void RestoreHiddenHead()
        {
            for (int i = 0; i < _skeletons.Count; i++)
            {
                var b = _skeletons[i];
                if (b.HeadScaleHidden && b.Head != null)
                {
                    try { b.Head.localScale = b.SavedHeadScale; } catch { }
                    b.HeadScaleHidden = false;
                }
            }
        }

        public Vector3 ApplyRiderPose(
            HumanoidAnimator? preferredHumanoidAnim,
            Transform? primarySearchRoot,
            Transform? secondarySearchRoot,
            Animator? unityAnim,
            ArticulatedBikeRig? rig,
            Transform bikeTf,
            BikeQualityTier tier,
            float speedMps,
            float steerDeg,
            float pedalPhaseRad,
            bool isActivelyPedaling,
            float freeLookRelYawDeg,
            float freeLookPitchDeg,
            bool hideLocalHeadMesh,
            float dt)
        {
            float scl = GlbModelLoader.BikeWorldScale;
            Vector3 saddleWorld = rig?.SaddleAnchor != null
                ? rig.SaddleAnchor.position
                : bikeTf.TransformPoint(new Vector3(0f, 0.94f * scl, -0.27f * scl));

            Vector3 fallbackEye = saddleWorld + bikeTf.up * 0.90f + bikeTf.forward * 0.18f;

            EnsureSkeletonsBound(preferredHumanoidAnim, primarySearchRoot, secondarySearchRoot, unityAnim);
            if (_skeletons.Count == 0)
                return fallbackEye;

            // Smooth stationary left-foot ground support blend
            bool stopped = Mathf.Abs(speedMps) < 0.35f;
            float targetGroundBlend = stopped ? 1f : 0f;
            _leftFootGroundBlend = Mathf.MoveTowards(_leftFootGroundBlend, targetGroundBlend, Mathf.Max(0.01f, dt) * 4.5f);

            Vector3 computedEye = fallbackEye;
            bool gotEye = false;

            for (int i = 0; i < _skeletons.Count; i++)
            {
                var b = _skeletons[i];
                if (b.Hips == null) continue;
                Vector3 eye = PoseSingleSkeleton(
                    b, rig, bikeTf, saddleWorld, tier, speedMps, steerDeg,
                    pedalPhaseRad, isActivelyPedaling, freeLookRelYawDeg, freeLookPitchDeg, hideLocalHeadMesh);
                if (!gotEye)
                {
                    computedEye = eye;
                    gotEye = true;
                }
            }

            return computedEye;
        }

        private Vector3 PoseSingleSkeleton(
            RiderBones b,
            ArticulatedBikeRig? rig,
            Transform bikeTf,
            Vector3 saddleWorld,
            BikeQualityTier tier,
            float speedMps,
            float steerDeg,
            float pedalPhaseRad,
            bool isActivelyPedaling,
            float freeLookRelYawDeg,
            float freeLookPitchDeg,
            bool hideLocalHeadMesh)
        {
            float scl = GlbModelLoader.BikeWorldScale;

            // Refresh or restore neutral standing pose cleanly (immune to crouch bleed & 50Hz/90FPS accumulation!)
            b.PrepareNeutralFramePose();

            // 1. Measure real leg segment lengths & seat pelvis onto SaddleAnchor
            float thighLen = (b.LeftUpperLeg != null && b.LeftLowerLeg != null)
                ? Vector3.Distance(b.LeftUpperLeg.position, b.LeftLowerLeg.position) : 0.54f;
            float shinLen = (b.LeftLowerLeg != null && b.LeftFoot != null)
                ? Vector3.Distance(b.LeftLowerLeg.position, b.LeftFoot.position) : 0.52f;
            float totalLegLen = thighLen + shinLen;

            float pedalAmp = isActivelyPedaling ? Mathf.Clamp01(Mathf.Abs(speedMps) / 3.5f) : 0f;
            float hipRockDeg = Mathf.Sin(pedalPhaseRad) * 1.8f * pedalAmp;
            float hipBob = Mathf.Abs(Mathf.Sin(pedalPhaseRad)) * 0.010f * pedalAmp;

            Vector3 desiredHipsPos = saddleWorld + bikeTf.up * (0.10f + hipBob) - bikeTf.forward * 0.02f;
            if (rig?.CrankPivot != null && totalLegLen > 0.3f)
            {
                float crankRadius = 0.17f * scl;
                float lowestAnkleY = rig.CrankPivot.position.y - crankRadius + 0.09f;
                float maxComfortableHipY = lowestAnkleY + totalLegLen * 0.94f;
                if (desiredHipsPos.y > maxComfortableHipY)
                    desiredHipsPos.y = maxComfortableHipY;
            }

            b.Hips!.position = desiredHipsPos;
            b.Hips.rotation = Quaternion.AngleAxis(hipRockDeg, bikeTf.forward) * b.Hips.rotation;

            // 2. Natural forward torso lean per bicycle frame geometry
            float torsoLeanDeg = tier switch
            {
                BikeQualityTier.Rusty => 16f,
                BikeQualityTier.Street => 15f,
                BikeQualityTier.Sport => 27f,
                BikeQualityTier.Luxury => 36f,
                _ => 20f
            };
            float torsoSteerYaw = steerDeg * 0.15f;

            if (b.Spine != null)
            {
                b.Spine.rotation =
                    Quaternion.AngleAxis(torsoLeanDeg * 0.52f, bikeTf.right) *
                    Quaternion.AngleAxis(torsoSteerYaw * 0.5f, bikeTf.up) *
                    b.Spine.rotation;
            }
            if (b.Chest != null)
            {
                b.Chest.rotation =
                    Quaternion.AngleAxis(torsoLeanDeg * 0.48f, bikeTf.right) *
                    Quaternion.AngleAxis(torsoSteerYaw * 0.5f, bikeTf.up) *
                    b.Chest.rotation;
            }

            // 3. Level neck/head naturally against torso lean + apply free-look orientation
            float neckCounterPitch = -torsoLeanDeg * 0.72f;
            float clampedHeadYaw = Mathf.Clamp(freeLookRelYawDeg, -85f, 85f);
            float clampedHeadPitch = Mathf.Clamp(freeLookPitchDeg, -45f, 45f);
            if (b.Neck != null)
            {
                b.Neck.rotation =
                    Quaternion.AngleAxis(clampedHeadYaw * 0.40f, bikeTf.up) *
                    Quaternion.AngleAxis(neckCounterPitch + clampedHeadPitch * 0.35f, bikeTf.right) *
                    b.Neck.rotation;
            }
            if (b.Head != null)
            {
                b.Head.rotation =
                    Quaternion.AngleAxis(clampedHeadYaw * 0.60f, bikeTf.up) *
                    Quaternion.AngleAxis(neckCounterPitch * 0.30f + clampedHeadPitch * 0.65f, bikeTf.right) *
                    b.Head.rotation;
            }

            // 4. Arms -> 2-Bone IK onto moving handlebar grips
            Vector3 lGrip = rig?.LeftHandGrip != null
                ? rig.LeftHandGrip.position
                : bikeTf.TransformPoint(new Vector3(-0.26f * scl, 1.00f * scl, 0.24f * scl));
            Vector3 rGrip = rig?.RightHandGrip != null
                ? rig.RightHandGrip.position
                : bikeTf.TransformPoint(new Vector3(0.26f * scl, 1.00f * scl, 0.24f * scl));

            Vector3 lElbowPole = rig?.LeftElbowHint != null
                ? rig.LeftElbowHint.position
                : bikeTf.TransformPoint(new Vector3(-0.34f * scl, 0.88f * scl, -0.02f * scl));
            Vector3 rElbowPole = rig?.RightElbowHint != null
                ? rig.RightElbowHint.position
                : bikeTf.TransformPoint(new Vector3(0.34f * scl, 0.88f * scl, -0.02f * scl));

            Vector3 wristOffset = -bikeTf.forward * (0.04f * scl) + bikeTf.up * (0.015f * scl);
            SolveAndApplyLimb(b.LeftUpperArm, b.LeftLowerArm, b.LeftHand, lGrip + wristOffset, lElbowPole);
            SolveAndApplyLimb(b.RightUpperArm, b.RightLowerArm, b.RightHand, rGrip + wristOffset, rElbowPole);

            CurlFingers(b.LeftFingers, bikeTf.right, 34f);
            CurlFingers(b.RightFingers, bikeTf.right, 34f);

            // 5. Legs -> 2-Bone IK onto moving horizontal pedals (+ left foot on pavement when stopped!)
            Vector3 lPedalPos = rig?.LeftFootTarget != null
                ? rig.LeftFootTarget.position
                : bikeTf.TransformPoint(new Vector3(-0.12f * scl, 0.28f * scl, -0.22f * scl));
            Vector3 rPedalPos = rig?.RightFootTarget != null
                ? rig.RightFootTarget.position
                : bikeTf.TransformPoint(new Vector3(0.12f * scl, 0.28f * scl, 0.08f * scl));

            Vector3 leftGroundSupport = bikeTf.TransformPoint(new Vector3(-0.36f * scl, 0.08f * scl, -0.10f * scl));
            Vector3 lFootTarget = Vector3.Lerp(lPedalPos, leftGroundSupport, _leftFootGroundBlend);
            Vector3 ankleUpOffset = bikeTf.up * (0.075f * scl) - bikeTf.forward * (0.035f * scl);

            Vector3 lKneePole = rig?.LeftKneeHint != null
                ? rig.LeftKneeHint.position
                : bikeTf.TransformPoint(new Vector3(-0.18f * scl, 0.62f * scl, 0.22f * scl));
            Vector3 rKneePole = rig?.RightKneeHint != null
                ? rig.RightKneeHint.position
                : bikeTf.TransformPoint(new Vector3(0.18f * scl, 0.62f * scl, 0.22f * scl));

            if (_leftFootGroundBlend > 0.01f)
                lKneePole = Vector3.Lerp(lKneePole, bikeTf.TransformPoint(new Vector3(-0.36f * scl, 0.56f * scl, 0.10f * scl)), _leftFootGroundBlend);

            SolveAndApplyLimb(b.LeftUpperLeg, b.LeftLowerLeg, b.LeftFoot, lFootTarget + ankleUpOffset, lKneePole);
            SolveAndApplyLimb(b.RightUpperLeg, b.RightLowerLeg, b.RightFoot, rPedalPos + ankleUpOffset, rKneePole);

            if (b.LeftFoot != null)
            {
                float lAnklePitch = Mathf.Lerp(TwoBoneIkMath.ComputePedalAnklePitchDegrees(pedalPhaseRad + Mathf.PI), 0f, _leftFootGroundBlend);
                b.LeftFoot.rotation = Quaternion.AngleAxis(lAnklePitch, bikeTf.right) * b.LeftFoot.rotation;
            }
            if (b.RightFoot != null)
            {
                float rAnklePitch = TwoBoneIkMath.ComputePedalAnklePitchDegrees(pedalPhaseRad);
                b.RightFoot.rotation = Quaternion.AngleAxis(rAnklePitch, bikeTf.right) * b.RightFoot.rotation;
            }

            // 6. Compute natural seated rider eye position right at eye level (NOT 14cm above skull!)
            //    so the top of the handlebars & gripping hands appear naturally in forward gaze!
            Vector3 eyePos;
            if (b.Head != null)
                eyePos = b.Head.position + bikeTf.up * 0.055f + bikeTf.forward * 0.05f;
            else if (b.Neck != null)
                eyePos = b.Neck.position + bikeTf.up * 0.16f + bikeTf.forward * 0.06f;
            else
                eyePos = saddleWorld + bikeTf.up * 0.78f + bikeTf.forward * 0.08f;

            if (hideLocalHeadMesh && b.Head != null)
            {
                if (!b.HeadScaleHidden)
                {
                    b.SavedHeadScale = b.Head.localScale;
                    b.HeadScaleHidden = true;
                }
                b.Head.localScale = new Vector3(0.001f, 0.001f, 0.001f);
            }

            b.RecordWrittenPose();
            return eyePos;
        }

        private void EnsureSkeletonsBound(
            HumanoidAnimator? preferredHumanoidAnim,
            Transform? primaryRoot,
            Transform? secondaryRoot,
            Animator? unityAnim)
        {
            // Keep existing valid active skeletons
            if (_skeletons.Count > 0 && _skeletons[0].Hips != null && _skeletons[0].Hips!.gameObject.activeInHierarchy)
                return;

            _skeletons.Clear();
            var seenHips = new HashSet<IntPtr>();

            // Priority 1: Direct Game.HumanoidAnimator.boneStructure from vFirstPersonCamera / PlayerController!
            void TryAddFromHumanoidAnimator(HumanoidAnimator? ha, string tag)
            {
                if (ha == null || ha.boneStructure == null || ha.boneStructure.Length < 21) return;
                var bs = ha.boneStructure;
                var hips = bs[(int)ESimplifiedHumanBodyBones.Hips];
                if (hips == null || seenHips.Contains(hips.Pointer)) return;

                var b = new RiderBones
                {
                    SourceTag = tag,
                    Hips = hips,
                    LeftUpperLeg = bs[(int)ESimplifiedHumanBodyBones.LeftUpLeg],
                    LeftLowerLeg = bs[(int)ESimplifiedHumanBodyBones.LeftLeg],
                    LeftFoot = bs[(int)ESimplifiedHumanBodyBones.LeftFoot],
                    RightUpperLeg = bs[(int)ESimplifiedHumanBodyBones.RightUpLeg],
                    RightLowerLeg = bs[(int)ESimplifiedHumanBodyBones.RightLeg],
                    RightFoot = bs[(int)ESimplifiedHumanBodyBones.RightFoot],
                    Spine = bs[(int)ESimplifiedHumanBodyBones.Spine],
                    Chest = bs[(int)ESimplifiedHumanBodyBones.Spine1],
                    RightShoulder = bs[(int)ESimplifiedHumanBodyBones.RightShoulder],
                    RightUpperArm = bs[(int)ESimplifiedHumanBodyBones.RightArm],
                    RightLowerArm = bs[(int)ESimplifiedHumanBodyBones.RightForeArm],
                    RightHand = bs[(int)ESimplifiedHumanBodyBones.RightHand],
                    LeftShoulder = bs[(int)ESimplifiedHumanBodyBones.LeftShoulder],
                    LeftUpperArm = bs[(int)ESimplifiedHumanBodyBones.LeftArm],
                    LeftLowerArm = bs[(int)ESimplifiedHumanBodyBones.LeftForeArm],
                    LeftHand = bs[(int)ESimplifiedHumanBodyBones.LeftHand],
                    Head = bs[(int)ESimplifiedHumanBodyBones.Head],
                    Neck = bs[(int)ESimplifiedHumanBodyBones.Neck]
                };
                CollectFingers(b.LeftHand, b.LeftFingers, "LeftHandFinger0");
                CollectFingers(b.RightHand, b.RightFingers, "RightHandFinger0");
                seenHips.Add(hips.Pointer);
                _skeletons.Add(b);
            }

            TryAddFromHumanoidAnimator(preferredHumanoidAnim, "fpCam.humanoidAnimator");

            if (secondaryRoot != null)
            {
                var has = secondaryRoot.GetComponentsInChildren<HumanoidAnimator>(false);
                for (int i = 0; i < has.Length; i++)
                    TryAddFromHumanoidAnimator(has[i], $"secondary.HA[{i}]");
            }
            if (primaryRoot != null && primaryRoot != secondaryRoot)
            {
                var has = primaryRoot.GetComponentsInChildren<HumanoidAnimator>(false);
                for (int i = 0; i < has.Length; i++)
                    TryAddFromHumanoidAnimator(has[i], $"primary.HA[{i}]");
            }

            // Priority 2: Active-only transform scan (NEVER bind inactive LOD/dummy profiles!)
            if (_skeletons.Count == 0)
            {
                foreach (var root in new[] { primaryRoot, secondaryRoot, unityAnim?.transform })
                {
                    if (root == null) continue;
                    var all = root.GetComponentsInChildren<Transform>(false); // ACTIVE ONLY!
                    for (int i = 0; i < all.Length; i++)
                    {
                        var t = all[i];
                        if (t == null || !t.gameObject.activeInHierarchy) continue;
                        string n = StripPrefix(t.name);
                        if (!Matches(n, "Hips", "Pelvis", "Bip01 Pelvis") || seenHips.Contains(t.Pointer)) continue;

                        var b = BuildFromActiveHips(t, $"activeScan:{root.name}");
                        if (b.IsValid)
                        {
                            seenHips.Add(t.Pointer);
                            _skeletons.Add(b);
                        }
                    }
                }
            }

            if (!_boundAttempted)
            {
                _boundAttempted = true;
                if (_skeletons.Count > 0)
                {
                    for (int i = 0; i < _skeletons.Count; i++)
                    {
                        var sk = _skeletons[i];
                        float legLen = (sk.LeftUpperLeg != null && sk.LeftLowerLeg != null && sk.LeftFoot != null)
                            ? Vector3.Distance(sk.LeftUpperLeg.position, sk.LeftLowerLeg.position) + Vector3.Distance(sk.LeftLowerLeg.position, sk.LeftFoot.position)
                            : 0f;
                        BikePlugin.LogSource.LogInfo(
                            $"[PoseSolver] Bound active skeleton #{i} ({sk.SourceTag}): bones={sk.BoundCoreCount}/17, active={sk.Hips!.gameObject.activeInHierarchy}, legLen={legLen:F2}m, path={GetPath(sk.Hips)}");
                    }
                }
                else
                {
                    BikePlugin.LogSource.LogWarning(
                        $"[PoseSolver] Could not bind any active skeleton! prefHA={preferredHumanoidAnim != null}, primary={primaryRoot?.name ?? "null"}, secondary={secondaryRoot?.name ?? "null"}");
                }
            }
        }

        private static RiderBones BuildFromActiveHips(Transform hips, string tag)
        {
            var b = new RiderBones { SourceTag = tag, Hips = hips };
            var all = hips.GetComponentsInChildren<Transform>(false);
            for (int i = 0; i < all.Length; i++)
            {
                var t = all[i];
                if (t == null) continue;
                string n = StripPrefix(t.name);
                if (b.Spine == null && Matches(n, "Spine", "Bip01 Spine")) b.Spine = t;
                else if (b.Chest == null && Matches(n, "Spine1", "Spine2", "Chest", "Bip01 Spine1")) b.Chest = t;
                else if (b.Neck == null && Matches(n, "Neck", "Bip01 Neck")) b.Neck = t;
                else if (b.Head == null && Matches(n, "Head", "Bip01 Head")) b.Head = t;
                else if (b.LeftUpperArm == null && Matches(n, "LeftArm", "LeftUpperArm", "L_UpperArm", "Bip01 L UpperArm")) b.LeftUpperArm = t;
                else if (b.LeftLowerArm == null && Matches(n, "LeftForeArm", "LeftLowerArm", "L_Forearm", "Bip01 L Forearm")) b.LeftLowerArm = t;
                else if (b.LeftHand == null && Matches(n, "LeftHand", "L_Hand", "Bip01 L Hand")) b.LeftHand = t;
                else if (b.RightUpperArm == null && Matches(n, "RightArm", "RightUpperArm", "R_UpperArm", "Bip01 R UpperArm")) b.RightUpperArm = t;
                else if (b.RightLowerArm == null && Matches(n, "RightForeArm", "RightLowerArm", "R_Forearm", "Bip01 R Forearm")) b.RightLowerArm = t;
                else if (b.RightHand == null && Matches(n, "RightHand", "R_Hand", "Bip01 R Hand")) b.RightHand = t;
                else if (b.LeftUpperLeg == null && Matches(n, "LeftUpLeg", "LeftUpperLeg", "L_Thigh", "Bip01 L Thigh")) b.LeftUpperLeg = t;
                else if (b.LeftLowerLeg == null && Matches(n, "LeftLeg", "LeftLowerLeg", "L_Calf", "Bip01 L Calf")) b.LeftLowerLeg = t;
                else if (b.LeftFoot == null && Matches(n, "LeftFoot", "L_Foot", "Bip01 L Foot")) b.LeftFoot = t;
                else if (b.RightUpperLeg == null && Matches(n, "RightUpLeg", "RightUpperLeg", "R_Thigh", "Bip01 R Thigh")) b.RightUpperLeg = t;
                else if (b.RightLowerLeg == null && Matches(n, "RightLeg", "RightLowerLeg", "R_Calf", "Bip01 R Calf")) b.RightLowerLeg = t;
                else if (b.RightFoot == null && Matches(n, "RightFoot", "R_Foot", "Bip01 R Foot")) b.RightFoot = t;
            }
            CollectFingers(b.LeftHand, b.LeftFingers, "LeftHandFinger0");
            CollectFingers(b.RightHand, b.RightFingers, "RightHandFinger0");
            return b;
        }

        private static void CollectFingers(Transform? hand, List<Transform> dst, string prefix)
        {
            if (hand == null) return;
            var all = hand.GetComponentsInChildren<Transform>(false);
            for (int i = 0; i < all.Length; i++)
            {
                var t = all[i];
                if (t == null) continue;
                string n = StripPrefix(t.name);
                if (n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    !n.StartsWith(prefix + "1", StringComparison.OrdinalIgnoreCase) &&
                    !n.EndsWith("_03", StringComparison.Ordinal))
                {
                    dst.Add(t);
                }
            }
        }

        private static string StripPrefix(string raw)
        {
            int colon = raw.LastIndexOf(':');
            return colon >= 0 ? raw.Substring(colon + 1) : raw;
        }

        private static string GetPath(Transform t)
        {
            var stack = new List<string>();
            Transform? cur = t;
            int guard = 0;
            while (cur != null && guard++ < 10)
            {
                stack.Add(cur.name);
                cur = cur.parent;
            }
            stack.Reverse();
            return string.Join("/", stack);
        }

        private static bool Matches(string name, params string[] candidates)
        {
            for (int i = 0; i < candidates.Length; i++)
                if (string.Equals(name, candidates[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        private static void SolveAndApplyLimb(
            Transform? upper,
            Transform? lower,
            Transform? end,
            Vector3 targetWorld,
            Vector3 poleWorld)
        {
            if (upper == null || lower == null || end == null)
                return;

            Vector3 uPos = upper.position;
            Vector3 lPos = lower.position;
            Vector3 ePos = end.position;

            float upperLen = Vector3.Distance(uPos, lPos);
            float lowerLen = Vector3.Distance(lPos, ePos);
            if (upperLen < 0.02f || lowerLen < 0.02f)
                return;

            var sol = TwoBoneIkMath.Solve(
                new Vec3(uPos.x, uPos.y, uPos.z),
                new Vec3(targetWorld.x, targetWorld.y, targetWorld.z),
                new Vec3(poleWorld.x, poleWorld.y, poleWorld.z),
                upperLen,
                lowerLen,
                maxStretchRatio: 0.994f);

            var midWorld = new Vector3(sol.MidPos.X, sol.MidPos.Y, sol.MidPos.Z);
            var endWorld = new Vector3(sol.EndPos.X, sol.EndPos.Y, sol.EndPos.Z);

            Vector3 curUpperDir = lower.position - upper.position;
            Vector3 desUpperDir = midWorld - upper.position;
            if (curUpperDir.sqrMagnitude > 1e-6f && desUpperDir.sqrMagnitude > 1e-6f)
            {
                Quaternion deltaUpper = Quaternion.FromToRotation(curUpperDir.normalized, desUpperDir.normalized);
                upper.rotation = deltaUpper * upper.rotation;
            }

            Vector3 curLowerDir = end.position - lower.position;
            Vector3 desLowerDir = endWorld - lower.position;
            if (curLowerDir.sqrMagnitude > 1e-6f && desLowerDir.sqrMagnitude > 1e-6f)
            {
                Quaternion deltaLower = Quaternion.FromToRotation(curLowerDir.normalized, desLowerDir.normalized);
                lower.rotation = deltaLower * lower.rotation;
            }
        }

        private static void CurlFingers(List<Transform> fingers, Vector3 curlAxis, float degrees)
        {
            for (int i = 0; i < fingers.Count; i++)
            {
                var f = fingers[i];
                if (f != null)
                    f.rotation = Quaternion.AngleAxis(degrees, curlAxis) * f.rotation;
            }
        }
    }
}
