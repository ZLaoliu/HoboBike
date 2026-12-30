using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Game;
using HoboBike.Core;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;

namespace HoboBike.GameBridge
{
    /// <summary>
    /// Real-time CPU Linear-Blend-Skinned (LBS) full-body cycling rider renderer for Hobo: Tough Life!
    /// Drives BOTH the local first-person player (body visible + real character head in ShadowsOnly for
    /// true bearded/beanie ground shadow with zero camera clipping) AND remote multiplayer teammates
    /// (body + real character head both visible so co-op riders sit, grip, steer, and pedal authentically!).
    ///
    /// Exact 1:1 port of the Blender-verified BIO_V9 solver at 1.30x bike scale / 1.32x rider scale:
    /// - Positive saddle seating + stopped left-foot-on-ground hip slide
    /// - Flat-sole foot leveling via T-pose REST_FOOT_WORLD_ROT (0.0mm pedal & ground contact)
    /// - Whole-arm 3-pass straight-wrist coupled IK + 72% ForeArm axial pronation/supination roll
    /// - Distinct biomechanical grip modes: concentric cylinder wrap (Rusty/Street/Sport) &
    ///   semi-pronated 2-finger braking-ready Hoods grip (Luxury drop bar)
    /// - Pre-baked SKM v2 real character head mesh (0.000ms/frame GPU static mesh attached to Head bone!)
    /// </summary>
    public sealed class SkinnedBikeRiderVisual
    {
        private const float PlayerWorldScale = 1.32f;

        private readonly struct FingerCurlSpec
        {
            public readonly float A1;
            public readonly float A2;
            public readonly float A3;
            public readonly float Splay;

            public FingerCurlSpec(float a1, float a2, float a3, float splay)
            {
                A1 = a1; A2 = a2; A3 = a3; Splay = splay;
            }
        }

        private sealed class TierPoseConfig
        {
            public bool IsHoodsGrip;
            public float HipUp, HipFwd;
            public float HipPitch, SpinePitch, Spine1Pitch, ShProtract;
            public float StopDrop, StopFwd, StopLeft;
            public float GripOffOut, GripOffUp, GripOffFwd;
            // Cylinder grip params (Rusty / Street / Sport)
            public float BarSweepDeg, BarDroopDeg, PalmDiagDeg, MaxDiagDeg;
            // Hoods grip params (Luxury road drop bar)
            public float HoodRollDeg, HoodPitchDeg, HoodToeInDeg, HoodArmPitchBlend, HoodArmYawBlend;
            // Wrist-to-grip anatomical tunnel offset
            public float TunnelFwdM, TunnelDorM, TunnelThmM;
            // Whole-arm elbow pole
            public float ElbowOut, ElbowDrop, ElbowFwd;
            // Individual finger curls (index 0=Pinky F01 .. 3=Index F04) & thumb
            public FingerCurlSpec[] Fingers = Array.Empty<FingerCurlSpec>();
            public float Thumb0X, Thumb0Y, Thumb0Z, Thumb1, Thumb2;
        }

        private readonly struct HandLocalBasis
        {
            public readonly Vector3 Fwd;
            public readonly Vector3 Dor;
            public readonly Vector3 Thm;
            public readonly Quaternion InvBasis;
            public readonly bool Valid;

            public HandLocalBasis(Vector3 fwd, Vector3 dor, Vector3 thm, Quaternion invBasis)
            {
                Fwd = fwd;
                Dor = dor;
                Thm = thm;
                InvBasis = invBasis;
                Valid = true;
            }
        }

        // Exact Blender BIO_V9 verified parameters per tier
        private static readonly TierPoseConfig CfgRusty = new()
        {
            IsHoodsGrip = false,
            HipUp = 0.026f, HipFwd = -0.010f,
            HipPitch = 21.0f, SpinePitch = 6.0f, Spine1Pitch = 4.0f, ShProtract = 8.0f,
            StopDrop = -0.065f, StopFwd = 0.08f, StopLeft = -0.04f,
            GripOffOut = -0.003f, GripOffUp = -0.003f, GripOffFwd = 0.002f,
            BarSweepDeg = 45.0f, BarDroopDeg = -6.0f, PalmDiagDeg = 18.0f, MaxDiagDeg = 30.0f,
            TunnelFwdM = 0.092f, TunnelDorM = -0.042f, TunnelThmM = 0.003f,
            ElbowOut = 0.14f, ElbowDrop = 0.30f, ElbowFwd = 0.10f,
            Fingers = new[]
            {
                new FingerCurlSpec(56f, 70f, 48f, 3f),
                new FingerCurlSpec(54f, 70f, 46f, 1f),
                new FingerCurlSpec(52f, 68f, 45f, 0f),
                new FingerCurlSpec(48f, 66f, 44f, -2f),
            },
            Thumb0X = -12f, Thumb0Y = -22f, Thumb0Z = -30f, Thumb1 = 34f, Thumb2 = 28f,
        };

        private static readonly TierPoseConfig CfgStreet = new()
        {
            IsHoodsGrip = false,
            HipUp = 0.015f, HipFwd = 0.012f,
            HipPitch = 19.0f, SpinePitch = 6.0f, Spine1Pitch = 4.0f, ShProtract = 8.0f,
            StopDrop = -0.105f, StopFwd = 0.10f, StopLeft = -0.05f,
            GripOffOut = 0.024f, GripOffUp = -0.0075f, GripOffFwd = -0.021f,
            BarSweepDeg = 31.0f, BarDroopDeg = -6.4f, PalmDiagDeg = 16.0f, MaxDiagDeg = 30.0f,
            TunnelFwdM = 0.097f, TunnelDorM = -0.038f, TunnelThmM = 0.003f,
            ElbowOut = 0.15f, ElbowDrop = 0.32f, ElbowFwd = 0.12f,
            Fingers = new[]
            {
                new FingerCurlSpec(60f, 74f, 50f, 3f),
                new FingerCurlSpec(58f, 74f, 48f, 1f),
                new FingerCurlSpec(56f, 72f, 46f, 0f),
                new FingerCurlSpec(52f, 70f, 45f, -2f),
            },
            Thumb0X = -12f, Thumb0Y = -22f, Thumb0Z = -30f, Thumb1 = 34f, Thumb2 = 28f,
        };

        private static readonly TierPoseConfig CfgSport = new()
        {
            IsHoodsGrip = false,
            HipUp = 0.030f, HipFwd = -0.008f,
            HipPitch = 34.0f, SpinePitch = 7.0f, Spine1Pitch = 5.0f, ShProtract = 14.0f,
            StopDrop = -0.045f, StopFwd = 0.08f, StopLeft = -0.04f,
            GripOffOut = -0.003f, GripOffUp = 0.002f, GripOffFwd = -0.005f,
            BarSweepDeg = 11.0f, BarDroopDeg = 4.0f, PalmDiagDeg = 13.0f, MaxDiagDeg = 28.0f,
            TunnelFwdM = 0.091f, TunnelDorM = -0.043f, TunnelThmM = 0.003f,
            ElbowOut = 0.23f, ElbowDrop = 0.22f, ElbowFwd = 0.18f,
            Fingers = new[]
            {
                new FingerCurlSpec(56f, 70f, 48f, 3f),
                new FingerCurlSpec(54f, 70f, 46f, 1f),
                new FingerCurlSpec(52f, 68f, 45f, 0f),
                new FingerCurlSpec(48f, 66f, 44f, -2f),
            },
            Thumb0X = -12f, Thumb0Y = -22f, Thumb0Z = -30f, Thumb1 = 34f, Thumb2 = 28f,
        };

        private static readonly TierPoseConfig CfgLuxury = new()
        {
            IsHoodsGrip = true,
            HipUp = 0.012f, HipFwd = 0.022f,
            HipPitch = 50.0f, SpinePitch = 8.0f, Spine1Pitch = 5.0f, ShProtract = 22.0f,
            StopDrop = -0.105f, StopFwd = 0.11f, StopLeft = -0.05f,
            GripOffOut = 0.002f, GripOffUp = -0.011f, GripOffFwd = -0.002f,
            HoodRollDeg = 62.0f, HoodPitchDeg = -20.0f, HoodToeInDeg = 2.0f,
            HoodArmPitchBlend = 0.45f, HoodArmYawBlend = 0.35f,
            TunnelFwdM = 0.080f, TunnelDorM = -0.048f, TunnelThmM = -0.008f,
            ElbowOut = 0.06f, ElbowDrop = 0.31f, ElbowFwd = 0.15f,
            Fingers = new[]
            {
                new FingerCurlSpec(54f, 70f, 48f, 3f),
                new FingerCurlSpec(50f, 68f, 46f, 1f),
                new FingerCurlSpec(11f, 74f, 58f, -2f),
                new FingerCurlSpec(15f, 76f, 62f, -3f),
            },
            Thumb0X = -10f, Thumb0Y = -22f, Thumb0Z = -24f, Thumb1 = 30f, Thumb2 = 24f,
        };

        private static readonly Dictionary<ProfileManager.ProfileType, SkinnedRiderAsset> AssetCache = new();
        private static string _modelsDir = string.Empty;

        private readonly bool _isRemoteThirdPerson;
        private SkinnedRiderAsset? _asset;
        private ProfileManager.ProfileType _loadedProfile = ProfileManager.ProfileType.NOTHING;

        private GameObject? _rootGo;
        private Mesh? _mesh;
        private MeshFilter? _meshFilter;
        private MeshRenderer? _meshRenderer;
        private Material? _ownedFallbackMaterial;

        // Pre-baked static GPU Head mesh (SKM v2 Submesh 1 -> ShadowsOnly for local FPV, Visible for remote co-op!)
        private GameObject? _realHeadGo;
        private Mesh? _realHeadMesh;
        private MeshRenderer? _realHeadRenderer;
        private bool _usingProceduralFallbackHead;

        // Real un-optimized parent-child 58-node skeleton!
        private Transform[] _boneTfs = Array.Empty<Transform>();
        private Quaternion[] _restLocalRots = Array.Empty<Quaternion>();
        private Matrix4x4[] _bindPoses = Array.Empty<Matrix4x4>();
        private Matrix4x4[] _skinMatrices = Array.Empty<Matrix4x4>();

        // Precomputed T-pose rest references (exact flat-sole boot leveling & hand local basis)
        private Quaternion _restLeftFootWorldRot = Quaternion.identity;
        private Quaternion _restRightFootWorldRot = Quaternion.identity;
        private float _soleBelowAnkle = 0.1032f;
        private float _ballAheadAnkle = 0.1068f;
        private HandLocalBasis _leftHandBasis;
        private HandLocalBasis _rightHandBasis;

        private const MeshUpdateFlags DynamicUploadFlags =
            MeshUpdateFlags.DontRecalculateBounds |
            MeshUpdateFlags.DontValidateIndices |
            MeshUpdateFlags.DontResetBoneBounds |
            MeshUpdateFlags.DontNotifyMeshUsers;

        // Pre-allocated upload buffers (ZERO GC per frame!)
        private Il2CppStructArray<Vector3>? _outVerts;
        private Il2CppStructArray<Vector3>? _outNorms;

        // Bound bone indices inside _boneTfs
        private int _iHips = -1, _iSpine = -1, _iSpine1 = -1, _iNeck = -1, _iHead = -1;
        private int _iLShoulder = -1, _iLArm = -1, _iLForeArm = -1, _iLHand = -1;
        private int _iRShoulder = -1, _iRArm = -1, _iRForeArm = -1, _iRHand = -1;
        private int _iLF1 = -1, _iLF3 = -1, _iLF4 = -1;
        private int _iRF1 = -1, _iRF3 = -1, _iRF4 = -1;
        private int _iLUpLeg = -1, _iLLeg = -1, _iLFoot = -1, _iLToe = -1;
        private int _iRUpLeg = -1, _iRLeg = -1, _iRFoot = -1, _iRToe = -1;
        // Exact per-finger bone indices [0..4 = Finger01(Pinky)..Finger05(Thumb), 0..2 = _01.._03]
        private readonly int[,] _leftFingerBones = new int[5, 3];
        private readonly int[,] _rightFingerBones = new int[5, 3];

        private float _leftFootGroundBlend = 1f;

        // Local-space skinning pose cache: skips 58-bone IK + 4,278-vert LBS + GPU upload when rider pose is unchanged!
        private bool _hasCachedLocalPose;
        private BikeQualityTier _cachedTier;
        private float _cachedSteerDeg;
        private float _cachedPedalPhase;
        private float _cachedPedalAmp;
        private float _cachedGroundBlend;
        private bool _cachedHasRig;
        private Vector3 _cachedHeadBikeLocalPos;
        private Quaternion _cachedHeadBikeLocalRot = Quaternion.identity;
        private Vector3 _cachedEyeBaseBikeLocal;

        public SkinnedBikeRiderVisual(bool isRemoteThirdPerson = false)
        {
            _isRemoteThirdPerson = isRemoteThirdPerson;
            ResetFingerIndices();
        }

        public bool IsReady =>
            _rootGo != null &&
            _asset != null &&
            _mesh != null &&
            _outVerts != null &&
            _outNorms != null &&
            _boneTfs.Length > 0 &&
            _iHips >= 0 &&
            _iHips < _boneTfs.Length &&
            _boneTfs[_iHips] != null;

        public bool EnsureBuiltForPlayer(PlayerManager pm)
        {
            var profile = ProfileManager.ProfileType.Common;
            Material? liveMat = null;
            try
            {
                if (pm != null && pm.Model != null)
                {
                    profile = pm.Model.currentProfile;
                    var smr = pm.Model.skinMeshRenderer;
                    if (smr != null && smr.sharedMaterials != null && smr.sharedMaterials.Length > 0)
                        liveMat = smr.sharedMaterials[0];
                }
            }
            catch { }

            return EnsureBuiltForProfile(profile, liveMat);
        }

        public bool EnsureBuiltForProfile(ProfileManager.ProfileType profile, Material? liveMaterial)
        {
            if (profile == ProfileManager.ProfileType.NOTHING)
                profile = ProfileManager.ProfileType.Common;

            if (IsReady && _loadedProfile == profile)
            {
                ApplyLiveMaterial(liveMaterial);
                return true;
            }

            Dispose();

            var asset = LoadOrGetAsset(profile);
            if (asset == null)
                return false;

            _asset = asset;
            _loadedProfile = profile;

            string tag = _isRemoteThirdPerson ? "Remote" : "Local";
            _rootGo = new GameObject($"HoboBike_SkinnedRider_{tag}_{profile}");
            UnityEngine.Object.DontDestroyOnLoad(_rootGo);
            _rootGo.transform.position = Vector3.zero;
            _rootGo.transform.rotation = Quaternion.identity;
            _rootGo.transform.localScale = new Vector3(PlayerWorldScale, PlayerWorldScale, PlayerWorldScale);

            // 1. Construct real parent-child 58-bone Transform hierarchy in T-pose!
            int nn = asset.Nodes.Length;
            _boneTfs = new Transform[nn];
            _restLocalRots = new Quaternion[nn];
            _bindPoses = new Matrix4x4[nn];
            _skinMatrices = new Matrix4x4[nn];
            ResetBoneIndices();

            for (int i = 0; i < nn; i++)
            {
                var nd = asset.Nodes[i];
                var bGo = new GameObject(string.IsNullOrEmpty(nd.Name) ? $"Node_{i}" : nd.Name);
                var parentTf = (nd.ParentIndex >= 0 && nd.ParentIndex < i) ? _boneTfs[nd.ParentIndex] : _rootGo.transform;
                bGo.transform.SetParent(parentTf, false);
                bGo.transform.localPosition = new Vector3(nd.LocalPos.X, nd.LocalPos.Y, nd.LocalPos.Z);
                Quaternion restRot;
                restRot.x = nd.LocalRot.X;
                restRot.y = nd.LocalRot.Y;
                restRot.z = nd.LocalRot.Z;
                restRot.w = nd.LocalRot.W;
                _restLocalRots[i] = restRot;
                bGo.transform.localRotation = restRot;
                bGo.transform.localScale = new Vector3(nd.LocalScale.X, nd.LocalScale.Y, nd.LocalScale.Z);
                _boneTfs[i] = bGo.transform;

                var bp = nd.BindPose;
                var m = new Matrix4x4();
                m.m00 = bp[0]; m.m01 = bp[1]; m.m02 = bp[2]; m.m03 = bp[3];
                m.m10 = bp[4]; m.m11 = bp[5]; m.m12 = bp[6]; m.m13 = bp[7];
                m.m20 = bp[8]; m.m21 = bp[9]; m.m22 = bp[10]; m.m23 = bp[11];
                m.m30 = bp[12]; m.m31 = bp[13]; m.m32 = bp[14]; m.m33 = bp[15];
                _bindPoses[i] = m;

                ClassifyBone(i, nd.Name);
            }

            // 1b. Precompute exact T-pose flat-sole boot offsets & anatomical hand local bases!
            PrecomputeRestAnatomicalReferences(asset);

            // 2. Construct live dynamic body Mesh on _rootGo (verified-unstripped Mesh APIs ONLY!)
            _mesh = new Mesh { name = $"RiderBody_{tag}_{profile}" };
            _mesh.MarkDynamic();
            int vc = asset.VertexCount;
            _outVerts = new Il2CppStructArray<Vector3>(vc);
            _outNorms = new Il2CppStructArray<Vector3>(vc);
            var uvs = new Il2CppStructArray<Vector2>(vc);
            Span<Vector3> outVertsSpan = _outVerts.AsSpan();
            Span<Vector3> outNormsSpan = _outNorms.AsSpan();
            Span<Vector2> uvsSpan = uvs.AsSpan();
            for (int v = 0; v < vc; v++)
            {
                int v3 = v * 3;
                ref Vector2 uv = ref uvsSpan[v];
                uv.x = asset.UVs[v].X;
                uv.y = asset.UVs[v].Y;
                ref Vector3 ov = ref outVertsSpan[v];
                ov.x = asset.RestPositions[v3];
                ov.y = asset.RestPositions[v3 + 1];
                ov.z = asset.RestPositions[v3 + 2];
                ref Vector3 on = ref outNormsSpan[v];
                on.x = asset.RestNormals[v3];
                on.y = asset.RestNormals[v3 + 1];
                on.z = asset.RestNormals[v3 + 2];
            }

            var tris = new Il2CppStructArray<int>(asset.Indices.Length);
            asset.Indices.AsSpan().CopyTo(tris.AsSpan());

            _mesh.vertices = _outVerts;
            _mesh.normals = _outNorms;
            _mesh.uv = uvs;
            _mesh.subMeshCount = 1;
            _mesh.SetTriangles(tris, 0);
            _mesh.bounds = new Bounds(new Vector3(0f, 1.0f, 0f), new Vector3(2.4f, 2.6f, 2.4f));

            _meshFilter = _rootGo.AddComponent<MeshFilter>();
            _meshFilter.sharedMesh = _mesh;
            _meshRenderer = _rootGo.AddComponent<MeshRenderer>();

            // 3. Build static GPU Real Character Head (SKM v2 Submesh 1 -> 0.000ms CPU/frame!)
            //    Local player: ShadowsOnly (zero camera clipping, real bearded/beanie ground shadow!)
            //    Remote player: ShadowCastingMode.On (100% visible real face, beard, eyes & beanie!)
            BuildRealOrFallbackHead(asset);
            ApplyLiveMaterial(liveMaterial);

            _rootGo.SetActive(false);
            _leftFootGroundBlend = 1f;

            string matName = (_meshRenderer != null && _meshRenderer.sharedMaterial != null) ? _meshRenderer.sharedMaterial.name : "fallback";
            BikePlugin.LogSource.LogInfo(
                $"[SkinnedRider] Built {tag} BIO_V9 rider '{profile}': bodyVerts={vc}, headVerts={asset.HeadVertexCount}, " +
                $"bones={nn}, soleOff={_soleBelowAnkle:F3}m, mat={matName}.");
            return true;
        }

        public void SetVisible(bool visible)
        {
            if (_rootGo != null && _rootGo.activeSelf != visible)
                _rootGo.SetActive(visible);
        }

        public void ResetPoseState()
        {
            _leftFootGroundBlend = 1f;
            _hasCachedLocalPose = false;
        }

        /// <summary>
        /// Solves full-body BIO_V9 biomechanical 2-Bone IK on the 58-bone hierarchy,
        /// skins the body mesh in ~0.08ms (or 0.00ms via pose cache when unchanged),
        /// updates the static GPU Real Head transform, and returns the natural seated eye position.
        /// </summary>
        public Vector3 UpdatePoseAndSkin(
            ArticulatedBikeRig? rig,
            Transform bikeTf,
            BikeQualityTier tier,
            float speedMps,
            float steerDeg,
            float pedalPhaseRad,
            bool isActivelyPedaling,
            float freeLookRelYawDeg,
            float freeLookPitchDeg,
            float dt)
        {
            float scl = GlbModelLoader.BikeWorldScale;
            Vector3 saddleWorld = rig?.SaddleAnchor != null
                ? rig.SaddleAnchor.position
                : bikeTf.TransformPoint(new Vector3(0f, 0.94f * scl, -0.27f * scl));
            Vector3 fallbackEye = saddleWorld + bikeTf.up * 0.78f + bikeTf.forward * 0.10f;

            if (!IsReady || _asset == null || _rootGo == null || _iHips < 0)
                return fallbackEye;

            if (!_rootGo.activeSelf)
                _rootGo.SetActive(true);

            // 1. Anchor rider root to bike world transform
            _rootGo.transform.SetPositionAndRotation(bikeTf.position, bikeTf.rotation);

            // Fast-path: when tier/steer/pedal/ground-blend haven't changed (stationary or coasting straight),
            // skip 58-bone IK + LBS + GPU upload and only update Real Head look rotation & eye peek!
            bool stoppedNow = Mathf.Abs(speedMps) < 0.35f;
            float nextGroundBlend = Mathf.MoveTowards(_leftFootGroundBlend, stoppedNow ? 1f : 0f, Mathf.Max(0.01f, dt) * 4.5f);
            float nextPedalAmp = isActivelyPedaling ? Mathf.Clamp01(Mathf.Abs(speedMps) / 3.5f) : 0f;
            bool hasRigNow = rig != null && rig.HasArticulatedRig;

            if (_hasCachedLocalPose &&
                _cachedTier == tier &&
                _cachedHasRig == hasRigNow &&
                Mathf.Abs(steerDeg - _cachedSteerDeg) < 0.08f &&
                Mathf.Abs(pedalPhaseRad - _cachedPedalPhase) < 0.008f &&
                Mathf.Abs(nextPedalAmp - _cachedPedalAmp) < 0.01f &&
                Mathf.Abs(nextGroundBlend - _cachedGroundBlend) < 0.004f)
            {
                _leftFootGroundBlend = nextGroundBlend;
                UpdateRealHeadTransform(
                    bikeTf,
                    bikeTf.TransformPoint(_cachedHeadBikeLocalPos),
                    bikeTf.rotation * _cachedHeadBikeLocalRot,
                    freeLookRelYawDeg,
                    freeLookPitchDeg);

                return ComputeFinalEyeWithPeek(bikeTf, bikeTf.TransformPoint(_cachedEyeBaseBikeLocal), freeLookRelYawDeg);
            }

            _leftFootGroundBlend = nextGroundBlend;
            TierPoseConfig cfg = GetTierConfig(tier);

            // 2. Reset all 58 bone localRotations to cached T-pose (idempotent every frame, zero drift!)
            int boneCount = _boneTfs.Length;
            for (int i = 0; i < boneCount; i++)
            {
                var tf = _boneTfs[i];
                if (tf == null)
                    return fallbackEye;
                tf.localRotation = _restLocalRots[i];
            }

            // 3. Seat pelvis ON TOP of SaddleAnchor (+ smooth forward/down/left shift when stopping to plant left boot!)
            Transform hipsTf = _boneTfs[_iHips];
            float hipRockDeg = Mathf.Sin(pedalPhaseRad) * 1.6f * nextPedalAmp;
            float hipBob = Mathf.Abs(Mathf.Sin(pedalPhaseRad)) * 0.008f * nextPedalAmp;

            hipsTf.position = saddleWorld
                + bikeTf.up * (cfg.HipUp + cfg.StopDrop * _leftFootGroundBlend + hipBob)
                + bikeTf.forward * (cfg.HipFwd + cfg.StopFwd * _leftFootGroundBlend)
                + bikeTf.right * (cfg.StopLeft * _leftFootGroundBlend);

            // 4. Pelvis & spine forward lean + steering torso counter-yaw & outer shoulder protraction (exact BIO_V9)
            float steerExtraLean = Mathf.Abs(steerDeg) * 0.12f;
            float totalTorsoLean = cfg.HipPitch + steerExtraLean + cfg.SpinePitch + cfg.Spine1Pitch;
            float torsoSteerYaw = steerDeg * 0.50f;
            float lShProtract = Mathf.Clamp(cfg.ShProtract + steerDeg * 0.58f, -14f, 40f);
            float rShProtract = Mathf.Clamp(cfg.ShProtract - steerDeg * 0.58f, -14f, 40f);

            hipsTf.rotation =
                Quaternion.AngleAxis(hipRockDeg, bikeTf.forward) *
                Quaternion.AngleAxis(cfg.HipPitch + steerExtraLean, bikeTf.right) *
                hipsTf.rotation;

            if (_iSpine >= 0)
            {
                _boneTfs[_iSpine].rotation =
                    Quaternion.AngleAxis(cfg.SpinePitch, bikeTf.right) *
                    Quaternion.AngleAxis(torsoSteerYaw * 0.45f, bikeTf.up) *
                    _boneTfs[_iSpine].rotation;
            }
            if (_iSpine1 >= 0)
            {
                _boneTfs[_iSpine1].rotation =
                    Quaternion.AngleAxis(cfg.Spine1Pitch, bikeTf.right) *
                    Quaternion.AngleAxis(torsoSteerYaw * 0.55f, bikeTf.up) *
                    _boneTfs[_iSpine1].rotation;
            }
            if (_iLShoulder >= 0)
                _boneTfs[_iLShoulder].rotation = Quaternion.AngleAxis(lShProtract, bikeTf.up) * _boneTfs[_iLShoulder].rotation;
            if (_iRShoulder >= 0)
                _boneTfs[_iRShoulder].rotation = Quaternion.AngleAxis(-rShProtract, bikeTf.up) * _boneTfs[_iRShoulder].rotation;

            // 5. Level Neck & Head naturally against torso lean (never twist Neck with local free-look so collar stays clear!)
            float neckCounterPitch = -totalTorsoLean * 0.82f;
            if (_iNeck >= 0)
                _boneTfs[_iNeck].rotation = Quaternion.AngleAxis(neckCounterPitch * 0.56f, bikeTf.right) * _boneTfs[_iNeck].rotation;
            if (_iHead >= 0)
                _boneTfs[_iHead].rotation = Quaternion.AngleAxis(neckCounterPitch * 0.44f, bikeTf.right) * _boneTfs[_iHead].rotation;

            // 6. Steered handlebar frame & 3-pass BIO_V9 whole-arm straight-wrist grip solver
            Vector3 lGripRaw = rig?.LeftHandGrip != null
                ? rig.LeftHandGrip.position
                : bikeTf.TransformPoint(new Vector3(-0.26f * scl, 1.00f * scl, 0.24f * scl));
            Vector3 rGripRaw = rig?.RightHandGrip != null
                ? rig.RightHandGrip.position
                : bikeTf.TransformPoint(new Vector3(0.26f * scl, 1.00f * scl, 0.24f * scl));

            Vector3 barRight = rGripRaw - lGripRaw;
            barRight = barRight.sqrMagnitude > 1e-4f ? barRight.normalized : bikeTf.right;
            Vector3 barFwd = Vector3.Cross(barRight, bikeTf.up);
            barFwd = barFwd.sqrMagnitude > 1e-4f ? barFwd.normalized : bikeTf.forward;
            Vector3 barUp = Vector3.Cross(barFwd, barRight);
            barUp = barUp.sqrMagnitude > 1e-4f ? barUp.normalized : bikeTf.up;

            float offOut = cfg.GripOffOut * scl;
            float offUp = cfg.GripOffUp * scl;
            float offFwd = cfg.GripOffFwd * scl;
            Vector3 lGrip = lGripRaw - barRight * offOut + barUp * offUp + barFwd * offFwd;
            Vector3 rGrip = rGripRaw + barRight * offOut + barUp * offUp + barFwd * offFwd;

            SolveBiomechArm(isLeft: true, lGrip, barRight, barFwd, barUp, bikeTf, cfg, steerDeg);
            SolveBiomechArm(isLeft: false, rGrip, barRight, barFwd, barUp, bikeTf, cfg, steerDeg);

            // 7. Legs & exact flat-sole foot leveling on rotating pedals (+ left boot flat on ground when stopped!)
            Vector3 lPedalPos = rig?.LeftFootTarget != null
                ? rig.LeftFootTarget.position
                : bikeTf.TransformPoint(new Vector3(-0.12f * scl, 0.28f * scl, -0.22f * scl));
            Vector3 rPedalPos = rig?.RightFootTarget != null
                ? rig.RightFootTarget.position
                : bikeTf.TransformPoint(new Vector3(0.12f * scl, 0.28f * scl, 0.08f * scl));

            Vector3 sadLocal = bikeTf.InverseTransformPoint(saddleWorld);
            Vector3 hipsLocal = bikeTf.InverseTransformPoint(hipsTf.position);
            Vector3 lPedLocal = bikeTf.InverseTransformPoint(lPedalPos);
            Vector3 rPedLocal = bikeTf.InverseTransformPoint(rPedalPos);
            float crankLocalY = rig?.CrankPivot != null
                ? bikeTf.InverseTransformPoint(rig.CrankPivot.position).y
                : 0.35f * scl;

            ComputePedalAnkleTargetAndPitch(lPedalPos, lPedLocal.y, crankLocalY, bikeTf, out Vector3 lPedAnkle, out float lPedPitch);
            ComputePedalAnkleTargetAndPitch(rPedalPos, rPedLocal.y, crankLocalY, bikeTf, out Vector3 rAnkleTgt, out float rAnkPitch);

            Vector3 lGroundSole = bikeTf.TransformPoint(new Vector3(-0.27f, 0.0f, sadLocal.z + 0.12f));
            Vector3 lGroundAnkle = lGroundSole + bikeTf.up * _soleBelowAnkle - bikeTf.forward * 0.04f;
            Vector3 lAnkleTgt = Vector3.Lerp(lPedAnkle, lGroundAnkle, _leftFootGroundBlend);
            float lAnkPitch = Mathf.Lerp(lPedPitch, 0f, _leftFootGroundBlend);

            Vector3 lKneePedal = bikeTf.TransformPoint(new Vector3(
                lPedLocal.x - 0.025f,
                (hipsLocal.y + lPedLocal.y) * 0.56f,
                Mathf.Max(lPedLocal.z, sadLocal.z) + 0.48f));
            Vector3 lKneeGround = bikeTf.TransformPoint(new Vector3(-0.30f, 0.62f, sadLocal.z + 0.42f));
            Vector3 lKneePole = Vector3.Lerp(lKneePedal, lKneeGround, _leftFootGroundBlend);

            Vector3 rKneePole = bikeTf.TransformPoint(new Vector3(
                rPedLocal.x + 0.025f,
                (hipsLocal.y + rPedLocal.y) * 0.56f,
                Mathf.Max(rPedLocal.z, sadLocal.z) + 0.48f));

            if (_iLUpLeg >= 0 && _iLLeg >= 0 && _iLFoot >= 0)
            {
                SolveAndApplyLimb(_boneTfs[_iLUpLeg], _boneTfs[_iLLeg], _boneTfs[_iLFoot], lAnkleTgt, lKneePole);
                _boneTfs[_iLFoot].rotation = bikeTf.rotation * Quaternion.AngleAxis(lAnkPitch, Vector3.right) * _restLeftFootWorldRot;
            }
            if (_iRUpLeg >= 0 && _iRLeg >= 0 && _iRFoot >= 0)
            {
                SolveAndApplyLimb(_boneTfs[_iRUpLeg], _boneTfs[_iRLeg], _boneTfs[_iRFoot], rAnkleTgt, rKneePole);
                _boneTfs[_iRFoot].rotation = bikeTf.rotation * Quaternion.AngleAxis(rAnkPitch, Vector3.right) * _restRightFootWorldRot;
            }

            // 8. Compute 58 skinning matrices and perform fast 2-bone LBS on body mesh!
            PerformLinearBlendSkinning();

            // 8b. Place static GPU Real Head directly on Head bone (+ smooth look yaw/pitch!)
            Vector3 headWorldPos = _iHead >= 0 ? _boneTfs[_iHead].position : fallbackEye;
            Quaternion headWorldRot = _iHead >= 0 ? _boneTfs[_iHead].rotation : bikeTf.rotation;
            UpdateRealHeadTransform(bikeTf, headWorldPos, headWorldRot, freeLookRelYawDeg, freeLookPitchDeg);

            // 9. Seated human eye anchor (verified across all 4 bikes in BIO_V9 FPV renders!)
            Vector3 eyeBaseWorld = _iHead >= 0
                ? headWorldPos + bikeTf.up * 0.130f + bikeTf.forward * 0.085f
                : (_iNeck >= 0
                    ? _boneTfs[_iNeck].position + bikeTf.up * 0.230f + bikeTf.forward * 0.105f
                    : fallbackEye);

            // Cache local-space pose anchors so stationary/coasting frames skip redundant IK + LBS!
            _hasCachedLocalPose = true;
            _cachedTier = tier;
            _cachedHasRig = hasRigNow;
            _cachedSteerDeg = steerDeg;
            _cachedPedalPhase = pedalPhaseRad;
            _cachedPedalAmp = nextPedalAmp;
            _cachedGroundBlend = _leftFootGroundBlend;
            _cachedHeadBikeLocalPos = bikeTf.InverseTransformPoint(headWorldPos);
            _cachedHeadBikeLocalRot = Quaternion.Inverse(bikeTf.rotation) * headWorldRot;
            _cachedEyeBaseBikeLocal = bikeTf.InverseTransformPoint(eyeBaseWorld);

            return ComputeFinalEyeWithPeek(bikeTf, eyeBaseWorld, freeLookRelYawDeg);
        }

        private void SolveBiomechArm(
            bool isLeft,
            Vector3 gripPt,
            Vector3 barRight,
            Vector3 barFwd,
            Vector3 barUp,
            Transform bikeTf,
            TierPoseConfig cfg,
            float steerDeg)
        {
            int iArm = isLeft ? _iLArm : _iRArm;
            int iFore = isLeft ? _iLForeArm : _iRForeArm;
            int iHand = isLeft ? _iLHand : _iRHand;
            if (iArm < 0 || iFore < 0 || iHand < 0)
                return;

            HandLocalBasis hb = isLeft ? _leftHandBasis : _rightHandBasis;
            if (!hb.Valid)
                return;

            Transform armTf = _boneTfs[iArm];
            Transform foreTf = _boneTfs[iFore];
            Transform handTf = _boneTfs[iHand];

            float side = isLeft ? -1f : 1f;
            float zSign = isLeft ? -1f : 1f;

            // 1. Pure anatomical local-axis finger & thumb poses (exact BIO_V9 mirror rule: only Z flips sign!)
            int[,] fBones = isLeft ? _leftFingerBones : _rightFingerBones;
            for (int f = 0; f < 4 && f < cfg.Fingers.Length; f++)
            {
                var fc = cfg.Fingers[f];
                int i1 = fBones[f, 0];
                int i2 = fBones[f, 1];
                int i3 = fBones[f, 2];
                if (i1 >= 0) _boneTfs[i1].localRotation = _restLocalRots[i1] * Quaternion.Euler(0f, -fc.A1, fc.Splay * zSign);
                if (i2 >= 0) _boneTfs[i2].localRotation = _restLocalRots[i2] * Quaternion.Euler(0f, -fc.A2, 0f);
                if (i3 >= 0) _boneTfs[i3].localRotation = _restLocalRots[i3] * Quaternion.Euler(0f, -fc.A3, 0f);
            }

            int t1 = fBones[4, 0];
            int t2 = fBones[4, 1];
            int t3 = fBones[4, 2];
            if (t1 >= 0) _boneTfs[t1].localRotation = _restLocalRots[t1] * Quaternion.Euler(cfg.Thumb0X, cfg.Thumb0Y, cfg.Thumb0Z * zSign);
            if (t2 >= 0) _boneTfs[t2].localRotation = _restLocalRots[t2] * Quaternion.Euler(0f, -cfg.Thumb1, 0f);
            if (t3 >= 0) _boneTfs[t3].localRotation = _restLocalRots[t3] * Quaternion.Euler(0f, -cfg.Thumb2, 0f);

            // 2. Compute elbow pole with inner-turn rib tuck & forearm reach lengths
            Vector3 shPos = armTf.position;
            bool isInner = isLeft ? (steerDeg < 0f) : (steerDeg > 0f);
            float turnT = Mathf.Clamp01(Mathf.Abs(steerDeg) / 28f);
            float eo = cfg.ElbowOut * (isInner ? (1f - 0.45f * turnT) : 1f);
            float ef = cfg.ElbowFwd - (isInner ? (0.10f * turnT) : 0f);
            Vector3 elbowPole = shPos + bikeTf.right * (side * eo) - bikeTf.up * cfg.ElbowDrop + barFwd * ef;

            float uLen = Vector3.Distance(armTf.position, foreTf.position);
            float lLen = Vector3.Distance(foreTf.position, handTf.position);
            if (uLen < 0.02f || lLen < 0.02f)
                return;

            // 3. Three-pass coupled whole-arm + straight-wrist fixed-point solver (exact BIO_V9!)
            Vector3 targetHandPos = gripPt - barFwd * 0.085f + barUp * 0.025f;
            Quaternion targetHandRot = handTf.rotation;
            Vector3 wDor = barUp;

            for (int iter = 0; iter < 3; iter++)
            {
                var sol = TwoBoneIkMath.Solve(
                    new Vec3(shPos.x, shPos.y, shPos.z),
                    new Vec3(targetHandPos.x, targetHandPos.y, targetHandPos.z),
                    new Vec3(elbowPole.x, elbowPole.y, elbowPole.z),
                    uLen,
                    lLen,
                    maxStretchRatio: 0.994f);

                var elbowP = new Vector3(sol.MidPos.X, sol.MidPos.Y, sol.MidPos.Z);
                var wristP = new Vector3(sol.EndPos.X, sol.EndPos.Y, sol.EndPos.Z);
                Vector3 armApproach = (wristP - elbowP);
                armApproach = armApproach.sqrMagnitude > 1e-6f ? armApproach.normalized : barFwd;

                Vector3 wFwd;
                Vector3 wThm;

                if (cfg.IsHoodsGrip)
                {
                    // Road drop-bar HOODS: longitudinal semi-pronated 2-finger braking-ready handshake frame!
                    float basePitchR = cfg.HoodPitchDeg * Mathf.Deg2Rad;
                    float baseToeinR = cfg.HoodToeInDeg * Mathf.Deg2Rad;
                    float appFwd = Mathf.Max(0.15f, Vector3.Dot(armApproach, barFwd));
                    float appUp = Vector3.Dot(armApproach, barUp);
                    float appIn = Vector3.Dot(armApproach, -barRight * side);
                    float armPitchR = Mathf.Atan2(appUp, appFwd);
                    float armYawR = Mathf.Atan2(appIn, appFwd);

                    float pb = cfg.HoodArmPitchBlend;
                    float yb = cfg.HoodArmYawBlend;
                    float effPitchR = Mathf.Clamp(basePitchR * (1f - pb) + armPitchR * pb, -26.0f * Mathf.Deg2Rad, -18.0f * Mathf.Deg2Rad);
                    float effToeinR = Mathf.Clamp(baseToeinR * (1f - yb) + armYawR * yb, -4.0f * Mathf.Deg2Rad, 5.5f * Mathf.Deg2Rad);

                    Vector3 horizDir = (barFwd * Mathf.Cos(effToeinR) - (barRight * side) * Mathf.Sin(effToeinR)).normalized;
                    wFwd = (horizDir * Mathf.Cos(effPitchR) + barUp * Mathf.Sin(effPitchR)).normalized;

                    float rollR = cfg.HoodRollDeg * Mathf.Deg2Rad;
                    Vector3 rawDor = (barUp * Mathf.Cos(rollR) + (barRight * side) * Mathf.Sin(rollR)).normalized;
                    wDor = Vector3.ProjectOnPlane(rawDor, wFwd);
                    wDor = wDor.sqrMagnitude > 1e-6f ? wDor.normalized : barUp;
                    wThm = (isLeft ? Vector3.Cross(wDor, wFwd) : Vector3.Cross(wFwd, wDor)).normalized;
                }
                else
                {
                    // Concentric swept/MTB cylinder wrap (Rusty / Street / Sport)
                    Vector3 horizOut = Quaternion.AngleAxis(cfg.BarSweepDeg * side, barUp) * (barRight * side);
                    float drRad = cfg.BarDroopDeg * Mathf.Deg2Rad;
                    Vector3 tubeOut = (horizOut * Mathf.Cos(drRad) + barUp * Mathf.Sin(drRad)).normalized;
                    Vector3 tubeInward = -tubeOut;

                    float rawSin = Vector3.Dot(armApproach, tubeInward);
                    float baseSin = Mathf.Sin(cfg.PalmDiagDeg * Mathf.Deg2Rad);
                    float minS = Mathf.Sin(Mathf.Max(2f, cfg.PalmDiagDeg - 12f) * Mathf.Deg2Rad);
                    float maxS = Mathf.Sin(cfg.MaxDiagDeg * Mathf.Deg2Rad);
                    float effSin = Mathf.Clamp(0.45f * baseSin + 0.55f * rawSin, minS, maxS);
                    float effCos = Mathf.Sqrt(Mathf.Max(0.01f, 1f - effSin * effSin));

                    Vector3 perpApp = Vector3.ProjectOnPlane(armApproach, tubeInward);
                    perpApp = perpApp.sqrMagnitude > 1e-6f ? perpApp.normalized : barFwd;

                    wFwd = (perpApp * effCos + tubeInward * effSin).normalized;
                    wThm = (tubeInward * effCos - perpApp * effSin).normalized;
                    wDor = (isLeft ? Vector3.Cross(wFwd, wThm) : Vector3.Cross(wThm, wFwd)).normalized;
                    if (Vector3.Dot(wDor, barUp) < 0f)
                        wDor = -wDor;
                }

                targetHandRot = HandRotFromWorldFrame(hb, wFwd, wDor, handTf.rotation);
                Vector3 wristToTunnel =
                    wFwd * cfg.TunnelFwdM +
                    wDor * cfg.TunnelDorM +
                    wThm * cfg.TunnelThmM;
                targetHandPos = gripPt - wristToTunnel;
            }

            // 4. Apply 2-bone arm IK + distribute 72% axial pronation/supination roll onto ForeArm (zero cuff crease!)
            SolveAndApplyLimb(armTf, foreTf, handTf, targetHandPos, elbowPole);
            Vector3 foreDir = handTf.position - foreTf.position;
            if (foreDir.sqrMagnitude > 1e-6f)
            {
                foreDir.Normalize();
                Vector3 curHandDor = (handTf.rotation * hb.Dor).normalized;
                Vector3 curP = Vector3.ProjectOnPlane(curHandDor, foreDir);
                Vector3 desP = Vector3.ProjectOnPlane(wDor, foreDir);
                if (curP.sqrMagnitude > 1e-4f && desP.sqrMagnitude > 1e-4f)
                {
                    float rollDeg = Vector3.SignedAngle(curP.normalized, desP.normalized, foreDir);
                    foreTf.rotation = Quaternion.AngleAxis(rollDeg * 0.72f, foreDir) * foreTf.rotation;
                }
            }
            handTf.rotation = targetHandRot;
        }

        private void ComputePedalAnkleTargetAndPitch(
            Vector3 pedalWorld,
            float pedalLocalY,
            float crankLocalY,
            Transform bikeTf,
            out Vector3 ankleWorld,
            out float pitchDeg)
        {
            float strokeNorm = Mathf.Clamp((pedalLocalY - crankLocalY) / 0.215f, -1f, 1f);
            pitchDeg = 2.0f - strokeNorm * 4.0f;
            float pr = pitchDeg * Mathf.Deg2Rad;
            float upOff = _soleBelowAnkle * Mathf.Cos(pr) + _ballAheadAnkle * Mathf.Sin(pr);
            float backOff = _ballAheadAnkle * Mathf.Cos(pr) - _soleBelowAnkle * Mathf.Sin(pr);
            ankleWorld = pedalWorld + bikeTf.up * upOff - bikeTf.forward * backOff;
        }

        private void UpdateRealHeadTransform(
            Transform bikeTf,
            Vector3 headWorldPos,
            Quaternion headBaseWorldRot,
            float freeLookRelYawDeg,
            float freeLookPitchDeg)
        {
            if (_realHeadGo == null || _realHeadGo.transform == null)
                return;

            float shPitch = Mathf.Clamp(freeLookPitchDeg * 0.55f, -35f, 35f);
            float shYaw = Mathf.Clamp(freeLookRelYawDeg * 0.85f, -95f, 95f);

            if (_usingProceduralFallbackHead)
            {
                _realHeadGo.transform.SetPositionAndRotation(
                    headWorldPos,
                    bikeTf.rotation * Quaternion.Euler(shPitch, shYaw, 0f));
            }
            else
            {
                Quaternion lookDelta =
                    Quaternion.AngleAxis(shYaw, bikeTf.up) *
                    Quaternion.AngleAxis(shPitch, bikeTf.right);
                _realHeadGo.transform.SetPositionAndRotation(
                    headWorldPos,
                    lookDelta * headBaseWorldRot);
            }
        }

        private static Vector3 ComputeFinalEyeWithPeek(Transform bikeTf, Vector3 eyeBaseWorld, float freeLookRelYawDeg)
        {
            float absYaw = Mathf.Abs(freeLookRelYawDeg);
            float lookBackT = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((absYaw - 40f) / 70f));
            float peekSide = Mathf.Sign(freeLookRelYawDeg) * (0.125f * lookBackT);
            float peekUp = 0.075f * lookBackT;
            return eyeBaseWorld + bikeTf.up * peekUp + bikeTf.right * peekSide;
        }

        private static TierPoseConfig GetTierConfig(BikeQualityTier tier) => tier switch
        {
            BikeQualityTier.Rusty => CfgRusty,
            BikeQualityTier.Street => CfgStreet,
            BikeQualityTier.Sport => CfgSport,
            BikeQualityTier.Luxury => CfgLuxury,
            _ => CfgStreet
        };

        private void PrecomputeRestAnatomicalReferences(SkinnedRiderAsset asset)
        {
            _restLeftFootWorldRot = _iLFoot >= 0 ? _boneTfs[_iLFoot].rotation : Quaternion.identity;
            _restRightFootWorldRot = _iRFoot >= 0 ? _boneTfs[_iRFoot].rotation : Quaternion.identity;

            // Exact boot sole-below-ankle & ball-ahead-ankle from rest-pose foot vertices (matches bio_solver.py 1:1!)
            _soleBelowAnkle = 0.1032f;
            _ballAheadAnkle = 0.1068f;
            if (_iLFoot >= 0)
            {
                int nn = _boneTfs.Length;
                var restSmats = new Matrix4x4[nn];
                for (int i = 0; i < nn; i++)
                {
                    Matrix4x4 l2w = _boneTfs[i].localToWorldMatrix;
                    MultiplyMatrix4x4(in l2w, in _bindPoses[i], out restSmats[i]);
                }

                float lfootY0 = _boneTfs[_iLFoot].position.y;
                float lfootZ0 = _boneTfs[_iLFoot].position.z;
                float minBootY = float.MaxValue;
                float maxBootZ = float.MinValue;
                bool foundBoot = false;

                int vc = asset.VertexCount;
                for (int v = 0; v < vc; v++)
                {
                    int b0 = asset.Bone0[v];
                    if (b0 != _iLFoot && b0 != _iLToe)
                        continue;
                    int v3 = v * 3;
                    float px = asset.RestPositions[v3];
                    float py = asset.RestPositions[v3 + 1];
                    float pz = asset.RestPositions[v3 + 2];
                    ref readonly Matrix4x4 m = ref restSmats[b0];
                    float wy = m.m10 * px + m.m11 * py + m.m12 * pz + m.m13;
                    float wz = m.m20 * px + m.m21 * py + m.m22 * pz + m.m23;
                    if (wy < minBootY) minBootY = wy;
                    if (wz > maxBootZ) maxBootZ = wz;
                    foundBoot = true;
                }

                if (foundBoot)
                {
                    _soleBelowAnkle = Mathf.Clamp(lfootY0 - minBootY, 0.06f, 0.16f);
                    _ballAheadAnkle = Mathf.Clamp((maxBootZ - lfootZ0) * 0.48f, 0.06f, 0.15f);
                }
            }

            _leftHandBasis = BuildHandLocalBasis(isLeft: true, _iLHand, _iLF1, _iLF3, _iLF4);
            _rightHandBasis = BuildHandLocalBasis(isLeft: false, _iRHand, _iRF1, _iRF3, _iRF4);
        }

        private HandLocalBasis BuildHandLocalBasis(bool isLeft, int iHand, int iF1, int iF3, int iF4)
        {
            if (iHand < 0 || iF1 < 0 || iF3 < 0 || iF4 < 0)
                return default;

            Transform hB = _boneTfs[iHand];
            Quaternion qInv = Quaternion.Inverse(hB.rotation);
            Vector3 wFwd = (_boneTfs[iF3].position - hB.position).normalized;
            Vector3 wP2I = (_boneTfs[iF4].position - _boneTfs[iF1].position).normalized;
            Vector3 wDor = (isLeft ? Vector3.Cross(wFwd, wP2I) : Vector3.Cross(wP2I, wFwd)).normalized;
            Vector3 wThm = (isLeft ? Vector3.Cross(wFwd, wDor) : Vector3.Cross(wDor, wFwd)).normalized;
            if (Vector3.Dot(wThm, wP2I) < 0f)
                wThm = -wThm;

            Vector3 lFwd = (qInv * wFwd).normalized;
            Vector3 lDor = (qInv * wDor).normalized;
            Vector3 lThm = (qInv * wThm).normalized;
            Vector3 lRhY = Vector3.Cross(lDor, lFwd).normalized;
            Quaternion qBasis = Quaternion.LookRotation(lDor, lRhY);
            return new HandLocalBasis(lFwd, lDor, lThm, Quaternion.Inverse(qBasis));
        }

        private static Quaternion HandRotFromWorldFrame(in HandLocalBasis hb, Vector3 wFwd, Vector3 wDor, Quaternion fallback)
        {
            Vector3 wf = wFwd.normalized;
            Vector3 wd = Vector3.ProjectOnPlane(wDor, wf);
            if (wf.sqrMagnitude < 1e-6f || wd.sqrMagnitude < 1e-6f)
                return fallback;
            wd.Normalize();
            Vector3 wy = Vector3.Cross(wd, wf);
            if (wy.sqrMagnitude < 1e-6f)
                return fallback;
            wy.Normalize();
            Quaternion qWorld = Quaternion.LookRotation(wd, wy);
            return qWorld * hb.InvBasis;
        }

        private void PerformLinearBlendSkinning()
        {
            if (_asset == null || _mesh == null || _rootGo == null || _outVerts == null || _outNorms == null)
                return;

            Matrix4x4 rootW2L = _rootGo.transform.worldToLocalMatrix;
            int nn = _boneTfs.Length;
            for (int i = 0; i < nn; i++)
            {
                var tf = _boneTfs[i];
                if (tf == null) return;
                Matrix4x4 l2w = tf.localToWorldMatrix;
                MultiplyMatrix4x4(in rootW2L, in l2w, out Matrix4x4 rel);
                MultiplyMatrix4x4(in rel, in _bindPoses[i], out _skinMatrices[i]);
            }

            int vc = _asset.VertexCount;
            Span<Vector3> outVerts = _outVerts.AsSpan();
            Span<Vector3> outNorms = _outNorms.AsSpan();
            if (outVerts.Length < vc || outNorms.Length < vc)
                return;

            float[] restPos = _asset.RestPositions;
            float[] restNrm = _asset.RestNormals;
            byte[] b0Arr = _asset.Bone0;
            byte[] b1Arr = _asset.Bone1;
            float[] w0Arr = _asset.Weight0;
            float[] w1Arr = _asset.Weight1;
            Matrix4x4[] mats = _skinMatrices;

            // Direct Span<Vector3> field writes -> ZERO Il2CppStructArray indexer calls & ZERO Vector3..ctor P/Invokes!
            for (int v = 0; v < vc; v++)
            {
                int v3 = v * 3;
                float px = restPos[v3], py = restPos[v3 + 1], pz = restPos[v3 + 2];
                float nx = restNrm[v3], ny = restNrm[v3 + 1], nz = restNrm[v3 + 2];

                int bi0 = b0Arr[v];
                if ((uint)bi0 >= (uint)nn) bi0 = 0;
                float w0 = w0Arr[v];
                ref readonly Matrix4x4 m0 = ref mats[bi0];

                float ox = (m0.m00 * px + m0.m01 * py + m0.m02 * pz + m0.m03) * w0;
                float oy = (m0.m10 * px + m0.m11 * py + m0.m12 * pz + m0.m13) * w0;
                float oz = (m0.m20 * px + m0.m21 * py + m0.m22 * pz + m0.m23) * w0;

                float onx = (m0.m00 * nx + m0.m01 * ny + m0.m02 * nz) * w0;
                float ony = (m0.m10 * nx + m0.m11 * ny + m0.m12 * nz) * w0;
                float onz = (m0.m20 * nx + m0.m21 * ny + m0.m22 * nz) * w0;

                float w1 = w1Arr[v];
                if (w1 > 0.001f)
                {
                    int bi1 = b1Arr[v];
                    if ((uint)bi1 < (uint)nn)
                    {
                        ref readonly Matrix4x4 m1 = ref mats[bi1];
                        ox += (m1.m00 * px + m1.m01 * py + m1.m02 * pz + m1.m03) * w1;
                        oy += (m1.m10 * px + m1.m11 * py + m1.m12 * pz + m1.m13) * w1;
                        oz += (m1.m20 * px + m1.m21 * py + m1.m22 * pz + m1.m23) * w1;

                        onx += (m1.m00 * nx + m1.m01 * ny + m1.m02 * nz) * w1;
                        ony += (m1.m10 * nx + m1.m11 * ny + m1.m12 * nz) * w1;
                        onz += (m1.m20 * nx + m1.m21 * ny + m1.m22 * nz) * w1;
                    }
                }

                ref Vector3 ov = ref outVerts[v];
                ov.x = ox;
                ov.y = oy;
                ov.z = oz;

                ref Vector3 on = ref outNorms[v];
                on.x = onx;
                on.y = ony;
                on.z = onz;
            }

            _mesh.SetVertices(_outVerts, 0, vc, DynamicUploadFlags);
            _mesh.SetNormals(_outNorms, 0, vc, DynamicUploadFlags);
        }

        private static void MultiplyMatrix4x4(in Matrix4x4 a, in Matrix4x4 b, out Matrix4x4 r)
        {
            r.m00 = a.m00 * b.m00 + a.m01 * b.m10 + a.m02 * b.m20 + a.m03 * b.m30;
            r.m01 = a.m00 * b.m01 + a.m01 * b.m11 + a.m02 * b.m21 + a.m03 * b.m31;
            r.m02 = a.m00 * b.m02 + a.m01 * b.m12 + a.m02 * b.m22 + a.m03 * b.m32;
            r.m03 = a.m00 * b.m03 + a.m01 * b.m13 + a.m02 * b.m23 + a.m03 * b.m33;

            r.m10 = a.m10 * b.m00 + a.m11 * b.m10 + a.m12 * b.m20 + a.m13 * b.m30;
            r.m11 = a.m10 * b.m01 + a.m11 * b.m11 + a.m12 * b.m21 + a.m13 * b.m31;
            r.m12 = a.m10 * b.m02 + a.m11 * b.m12 + a.m12 * b.m22 + a.m13 * b.m32;
            r.m13 = a.m10 * b.m03 + a.m11 * b.m13 + a.m12 * b.m23 + a.m13 * b.m33;

            r.m20 = a.m20 * b.m00 + a.m21 * b.m10 + a.m22 * b.m20 + a.m23 * b.m30;
            r.m21 = a.m20 * b.m01 + a.m21 * b.m11 + a.m22 * b.m21 + a.m23 * b.m31;
            r.m22 = a.m20 * b.m02 + a.m21 * b.m12 + a.m22 * b.m22 + a.m23 * b.m32;
            r.m23 = a.m20 * b.m03 + a.m21 * b.m13 + a.m22 * b.m23 + a.m23 * b.m33;

            r.m30 = a.m30 * b.m00 + a.m31 * b.m10 + a.m32 * b.m20 + a.m33 * b.m30;
            r.m31 = a.m30 * b.m01 + a.m31 * b.m11 + a.m32 * b.m21 + a.m33 * b.m31;
            r.m32 = a.m30 * b.m02 + a.m31 * b.m12 + a.m32 * b.m22 + a.m33 * b.m32;
            r.m33 = a.m30 * b.m03 + a.m31 * b.m13 + a.m32 * b.m23 + a.m33 * b.m33;
        }

        private static void SolveAndApplyLimb(
            Transform upper,
            Transform lower,
            Transform end,
            Vector3 targetWorld,
            Vector3 poleWorld)
        {
            Vector3 uPos = upper.position;
            Vector3 lPos = lower.position;
            Vector3 ePos = end.position;

            float upperLen = Vector3.Distance(uPos, lPos);
            float lowerLen = Vector3.Distance(lPos, ePos);
            if (upperLen < 0.02f || lowerLen < 0.02f) return;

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
                upper.rotation = Quaternion.FromToRotation(curUpperDir.normalized, desUpperDir.normalized) * upper.rotation;

            Vector3 curLowerDir = end.position - lower.position;
            Vector3 desLowerDir = endWorld - lower.position;
            if (curLowerDir.sqrMagnitude > 1e-6f && desLowerDir.sqrMagnitude > 1e-6f)
                lower.rotation = Quaternion.FromToRotation(curLowerDir.normalized, desLowerDir.normalized) * lower.rotation;
        }

        private void BuildRealOrFallbackHead(SkinnedRiderAsset asset)
        {
            if (_rootGo == null) return;
            try
            {
                if (asset.HasHeadMesh)
                {
                    _usingProceduralFallbackHead = false;
                    _realHeadGo = new GameObject("RealCharacterHead");
                    _realHeadGo.transform.SetParent(_rootGo.transform, false);
                    _realHeadGo.transform.localScale = Vector3.one;

                    int hvc = asset.HeadVertexCount;
                    var verts = new Il2CppStructArray<Vector3>(hvc);
                    var norms = new Il2CppStructArray<Vector3>(hvc);
                    var uvs = new Il2CppStructArray<Vector2>(hvc);
                    Span<Vector3> vs = verts.AsSpan();
                    Span<Vector3> ns = norms.AsSpan();
                    Span<Vector2> us = uvs.AsSpan();
                    for (int v = 0; v < hvc; v++)
                    {
                        int v3 = v * 3;
                        ref Vector3 ov = ref vs[v];
                        ov.x = asset.HeadLocalPositions[v3];
                        ov.y = asset.HeadLocalPositions[v3 + 1];
                        ov.z = asset.HeadLocalPositions[v3 + 2];
                        ref Vector3 on = ref ns[v];
                        on.x = asset.HeadLocalNormals[v3];
                        on.y = asset.HeadLocalNormals[v3 + 1];
                        on.z = asset.HeadLocalNormals[v3 + 2];
                        ref Vector2 ou = ref us[v];
                        ou.x = asset.HeadUVs[v].X;
                        ou.y = asset.HeadUVs[v].Y;
                    }

                    var tris = new Il2CppStructArray<int>(asset.HeadIndices.Length);
                    asset.HeadIndices.AsSpan().CopyTo(tris.AsSpan());

                    _realHeadMesh = new Mesh { name = $"HoboBike_RealHead_{_loadedProfile}" };
                    _realHeadMesh.vertices = verts;
                    _realHeadMesh.normals = norms;
                    _realHeadMesh.uv = uvs;
                    _realHeadMesh.subMeshCount = 1;
                    _realHeadMesh.SetTriangles(tris, 0);
                    _realHeadMesh.RecalculateBounds();

                    var mf = _realHeadGo.AddComponent<MeshFilter>();
                    mf.sharedMesh = _realHeadMesh;
                    _realHeadRenderer = _realHeadGo.AddComponent<MeshRenderer>();
                    _realHeadRenderer.shadowCastingMode = _isRemoteThirdPerson
                        ? ShadowCastingMode.On
                        : ShadowCastingMode.ShadowsOnly;
                    _realHeadRenderer.receiveShadows = _isRemoteThirdPerson;
                    return;
                }

                // Fallback procedural shadow proxy ONLY if loading an older v1 SKM without Submesh 1
                _usingProceduralFallbackHead = true;
                _realHeadGo = new GameObject("ShadowHeadProxy");
                _realHeadGo.transform.SetParent(_rootGo.transform, false);
                _realHeadGo.transform.localScale = Vector3.one;

                const int rings = 10;
                const int segs = 14;
                int vc = (rings + 1) * segs;
                var fbVerts = new Il2CppStructArray<Vector3>(vc);
                var fbNorms = new Il2CppStructArray<Vector3>(vc);

                for (int r = 0; r <= rings; r++)
                {
                    float t = r / (float)rings;
                    float phi = t * Mathf.PI;
                    float sinP = Mathf.Sin(phi);
                    float y = -0.025f + t * 0.265f;
                    float beanieBulge = t > 0.58f ? 1.08f : 1.0f;
                    float rx = 0.088f * sinP * beanieBulge;
                    float rz = 0.106f * sinP * beanieBulge;
                    float zCenter = t < 0.35f ? 0.024f * (1f - t / 0.35f) : (t > 0.72f ? -0.022f * ((t - 0.72f) / 0.28f) : 0.008f);

                    for (int s = 0; s < segs; s++)
                    {
                        float theta = (s / (float)segs) * Mathf.PI * 2f;
                        float cx = Mathf.Cos(theta);
                        float cz = Mathf.Sin(theta);
                        int idx = r * segs + s;
                        fbVerts[idx] = new Vector3(cx * rx, y, zCenter + cz * rz);
                        fbNorms[idx] = new Vector3(cx, -Mathf.Cos(phi) * 0.85f, cz).normalized;
                    }
                }

                var fbTris = new Il2CppStructArray<int>(rings * segs * 6);
                int ti = 0;
                for (int r = 0; r < rings; r++)
                {
                    for (int s = 0; s < segs; s++)
                    {
                        int sNext = (s + 1) % segs;
                        int a = r * segs + s;
                        int b = r * segs + sNext;
                        int c = (r + 1) * segs + s;
                        int d = (r + 1) * segs + sNext;
                        fbTris[ti++] = a; fbTris[ti++] = c; fbTris[ti++] = b;
                        fbTris[ti++] = b; fbTris[ti++] = c; fbTris[ti++] = d;
                    }
                }

                _realHeadMesh = new Mesh { name = "HoboBike_ShadowHeadProxy" };
                _realHeadMesh.vertices = fbVerts;
                _realHeadMesh.normals = fbNorms;
                _realHeadMesh.subMeshCount = 1;
                _realHeadMesh.SetTriangles(fbTris, 0);
                _realHeadMesh.RecalculateBounds();

                var fbMf = _realHeadGo.AddComponent<MeshFilter>();
                fbMf.sharedMesh = _realHeadMesh;
                _realHeadRenderer = _realHeadGo.AddComponent<MeshRenderer>();
                _realHeadRenderer.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
                _realHeadRenderer.receiveShadows = false;
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogWarning($"[SkinnedRider] RealHead init warning: {ex.Message}");
            }
        }

        private void ApplyLiveMaterial(Material? liveMat)
        {
            if (_meshRenderer == null) return;
            if (liveMat != null)
            {
                _meshRenderer.sharedMaterial = liveMat;
                if (_realHeadRenderer != null) _realHeadRenderer.sharedMaterial = liveMat;
                return;
            }

            if (_meshRenderer.sharedMaterial == null)
            {
                if (_ownedFallbackMaterial == null)
                {
                    var sh = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
                    if (sh != null)
                    {
                        var m = new Material(sh);
                        m.SetColor("_BaseColor", new Color(0.28f, 0.24f, 0.20f, 1f));
                        _ownedFallbackMaterial = m;
                    }
                }
                if (_ownedFallbackMaterial != null)
                    _meshRenderer.sharedMaterial = _ownedFallbackMaterial;
            }
            if (_realHeadRenderer != null) _realHeadRenderer.sharedMaterial = _meshRenderer.sharedMaterial;
        }

        private void ResetFingerIndices()
        {
            for (int f = 0; f < 5; f++)
            {
                for (int j = 0; j < 3; j++)
                {
                    _leftFingerBones[f, j] = -1;
                    _rightFingerBones[f, j] = -1;
                }
            }
        }

        private void ResetBoneIndices()
        {
            _iHips = _iSpine = _iSpine1 = _iNeck = _iHead = -1;
            _iLShoulder = _iLArm = _iLForeArm = _iLHand = -1;
            _iRShoulder = _iRArm = _iRForeArm = _iRHand = -1;
            _iLF1 = _iLF3 = _iLF4 = -1;
            _iRF1 = _iRF3 = _iRF4 = -1;
            _iLUpLeg = _iLLeg = _iLFoot = _iLToe = -1;
            _iRUpLeg = _iRLeg = _iRFoot = _iRToe = -1;
            ResetFingerIndices();
        }

        private void ClassifyBone(int idx, string name)
        {
            switch (name)
            {
                case "Hips": _iHips = idx; break;
                case "Spine": _iSpine = idx; break;
                case "Spine1": _iSpine1 = idx; break;
                case "Neck": _iNeck = idx; break;
                case "Head": _iHead = idx; break;
                case "LeftShoulder": _iLShoulder = idx; break;
                case "LeftArm": _iLArm = idx; break;
                case "LeftForeArm": _iLForeArm = idx; break;
                case "LeftHand": _iLHand = idx; break;
                case "RightShoulder": _iRShoulder = idx; break;
                case "RightArm": _iRArm = idx; break;
                case "RightForeArm": _iRForeArm = idx; break;
                case "RightHand": _iRHand = idx; break;
                case "LeftUpLeg": _iLUpLeg = idx; break;
                case "LeftLeg": _iLLeg = idx; break;
                case "LeftFoot": _iLFoot = idx; break;
                case "LeftToeBase": _iLToe = idx; break;
                case "RightUpLeg": _iRUpLeg = idx; break;
                case "RightLeg": _iRLeg = idx; break;
                case "RightFoot": _iRFoot = idx; break;
                case "RightToeBase": _iRToe = idx; break;
                default:
                    // Verified directly from Hobo*_FPS skeletons: Finger01..04 = Pinky..Index, Finger05 = Thumb!
                    if (name == "LeftHandFinger01_01") _iLF1 = idx;
                    else if (name == "LeftHandFinger03_01") _iLF3 = idx;
                    else if (name == "LeftHandFinger04_01") _iLF4 = idx;
                    else if (name == "RightHandFinger01_01") _iRF1 = idx;
                    else if (name == "RightHandFinger03_01") _iRF3 = idx;
                    else if (name == "RightHandFinger04_01") _iRF4 = idx;

                    TryStoreFingerBone(name, "LeftHandFinger0", _leftFingerBones, idx);
                    TryStoreFingerBone(name, "RightHandFinger0", _rightFingerBones, idx);
                    break;
            }
        }

        private static void TryStoreFingerBone(string name, string prefix, int[,] table, int idx)
        {
            if (!name.StartsWith(prefix, StringComparison.Ordinal) || name.Length < prefix.Length + 4)
                return;
            int fNum = name[prefix.Length] - '1'; // '1'..'5' -> 0..4
            if (fNum < 0 || fNum >= 5)
                return;
            if (name.EndsWith("_01", StringComparison.Ordinal)) table[fNum, 0] = idx;
            else if (name.EndsWith("_02", StringComparison.Ordinal)) table[fNum, 1] = idx;
            else if (name.EndsWith("_03", StringComparison.Ordinal)) table[fNum, 2] = idx;
        }

        public void Dispose()
        {
            if (_realHeadGo != null) { UnityEngine.Object.Destroy(_realHeadGo); _realHeadGo = null; }
            if (_realHeadMesh != null) { UnityEngine.Object.Destroy(_realHeadMesh); _realHeadMesh = null; }
            _realHeadRenderer = null;
            if (_rootGo != null) { UnityEngine.Object.Destroy(_rootGo); _rootGo = null; }
            if (_mesh != null) { UnityEngine.Object.Destroy(_mesh); _mesh = null; }
            if (_ownedFallbackMaterial != null) { UnityEngine.Object.Destroy(_ownedFallbackMaterial); _ownedFallbackMaterial = null; }
            _meshFilter = null;
            _meshRenderer = null;
            _boneTfs = Array.Empty<Transform>();
            _restLocalRots = Array.Empty<Quaternion>();
            _outVerts = null;
            _outNorms = null;
            _asset = null;
            _loadedProfile = ProfileManager.ProfileType.NOTHING;
            _hasCachedLocalPose = false;
            _leftHandBasis = default;
            _rightHandBasis = default;
        }

        private static SkinnedRiderAsset? LoadOrGetAsset(ProfileManager.ProfileType profile)
        {
            if (AssetCache.TryGetValue(profile, out var cached))
                return cached;

            if (string.IsNullOrEmpty(_modelsDir))
                _modelsDir = ResolveModelsDir();
            if (string.IsNullOrEmpty(_modelsDir))
                return null;

            string fn = profile switch
            {
                ProfileManager.ProfileType.Dedek => "rider_dedek.skm",
                ProfileManager.ProfileType.Jack => "rider_jack.skm",
                ProfileManager.ProfileType.Luke => "rider_luke.skm",
                _ => "rider_common.skm"
            };

            string path = Path.Combine(_modelsDir, fn);
            if (!File.Exists(path))
                path = Path.Combine(_modelsDir, "rider_common.skm");
            if (!File.Exists(path))
            {
                BikePlugin.LogSource.LogWarning($"[SkinnedRider] Missing rider skin file: {path}");
                return null;
            }

            try
            {
                var asset = SkinnedRiderAsset.Parse(File.ReadAllBytes(path));
                AssetCache[profile] = asset;
                return asset;
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogError($"[SkinnedRider] Failed loading '{path}': {ex}");
                return null;
            }
        }

        private static string ResolveModelsDir()
        {
            try
            {
                string dllDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? string.Empty;
                string cand = Path.Combine(dllDir, "models");
                if (Directory.Exists(cand)) return cand;
            }
            catch { }

            string fb = Path.Combine(BepInEx.Paths.PluginPath, "HoboBike", "models");
            return Directory.Exists(fb) ? fb : string.Empty;
        }
    }
}
