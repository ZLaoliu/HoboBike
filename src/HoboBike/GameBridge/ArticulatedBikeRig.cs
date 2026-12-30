using System;
using System.Collections.Generic;
using HoboBike.Core;
using UnityEngine;

namespace HoboBike.GameBridge
{
    /// <summary>
    /// Bound runtime handle to all articulated pivots, IK empty anchors, headlamp spotlight,
    /// bell dome vibrator, and Mat_BikeMain skin-swappable renderers of an instantiated .glb bicycle.
    /// </summary>
    public sealed class ArticulatedBikeRig
    {
        public Transform VisualRoot { get; private set; } = null!;
        public BikeQualityTier Tier { get; private set; }

        // Articulated Pivots
        public Transform? Frame { get; private set; }
        public Transform? SteeringPivot { get; private set; }
        public Transform? FrontWheelPivot { get; private set; }
        public Transform? RearWheelPivot { get; private set; }
        public Transform? CrankPivot { get; private set; }
        public Transform? LeftPedalPivot { get; private set; }
        public Transform? RightPedalPivot { get; private set; }
        public Transform? BellDome { get; private set; }
        public Transform? HeadlampAnchor { get; private set; }

        // Full-Body Humanoid IK Anchors (exact Unity coordinates after glTF X-mirror: Left = -X, Right = +X)
        public Transform? SaddleAnchor { get; private set; }
        public Transform? LeftHandGrip { get; private set; }
        public Transform? RightHandGrip { get; private set; }
        public Transform? LeftElbowHint { get; private set; }
        public Transform? RightElbowHint { get; private set; }
        public Transform? LeftKneeHint { get; private set; }
        public Transform? RightKneeHint { get; private set; }
        public Transform? LeftFootTarget { get; private set; }
        public Transform? RightFootTarget { get; private set; }

        // Rest local rotations (captured from neutral pose on bind so steering rotates around true head-tube axis!)
        private Quaternion _baseSteerRot = Quaternion.identity;
        private Quaternion _baseFrontWheelRot = Quaternion.identity;
        private Quaternion _baseRearWheelRot = Quaternion.identity;
        private Quaternion _baseCrankRot = Quaternion.identity;
        private Quaternion _baseLeftPedalRot = Quaternion.identity;
        private Quaternion _baseRightPedalRot = Quaternion.identity;
        private Vector3 _baseBellLocalPos = Vector3.zero;
        private Quaternion _baseBellLocalRot = Quaternion.identity;

        private Light? _headlampLight;
        private float _bellAnimTimer;
        private readonly List<(MeshRenderer Renderer, int SlotIndex)> _mainPaintSlots = new();

        public bool IsHeadlampOn => _headlampLight != null && _headlampLight.enabled;
        public bool HasArticulatedRig => SteeringPivot != null && CrankPivot != null && SaddleAnchor != null;

        public static ArticulatedBikeRig Bind(Transform visualRoot, BikeQualityTier tier)
        {
            var rig = new ArticulatedBikeRig
            {
                VisualRoot = visualRoot,
                Tier = tier
            };

            var all = visualRoot.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                var t = all[i];
                if (t == null) continue;
                switch (t.name)
                {
                    case "Frame": rig.Frame = t; break;
                    case "SteeringPivot": rig.SteeringPivot = t; break;
                    case "FrontWheelPivot": rig.FrontWheelPivot = t; break;
                    case "RearWheelPivot": rig.RearWheelPivot = t; break;
                    case "CrankPivot": rig.CrankPivot = t; break;
                    case "LeftPedalPivot": rig.LeftPedalPivot = t; break;
                    case "RightPedalPivot": rig.RightPedalPivot = t; break;
                    case "BellDome": rig.BellDome = t; break;
                    case "HeadlampAnchor": rig.HeadlampAnchor = t; break;
                    case "SaddleAnchor": rig.SaddleAnchor = t; break;
                    case "LeftHandGrip": rig.LeftHandGrip = t; break;
                    case "RightHandGrip": rig.RightHandGrip = t; break;
                    case "LeftElbowHint": rig.LeftElbowHint = t; break;
                    case "RightElbowHint": rig.RightElbowHint = t; break;
                    case "LeftKneeHint": rig.LeftKneeHint = t; break;
                    case "RightKneeHint": rig.RightKneeHint = t; break;
                    case "LeftFootTarget": rig.LeftFootTarget = t; break;
                    case "RightFootTarget": rig.RightFootTarget = t; break;
                }
            }

            if (rig.SteeringPivot != null) rig._baseSteerRot = rig.SteeringPivot.localRotation;
            if (rig.FrontWheelPivot != null) rig._baseFrontWheelRot = rig.FrontWheelPivot.localRotation;
            if (rig.RearWheelPivot != null) rig._baseRearWheelRot = rig.RearWheelPivot.localRotation;
            if (rig.CrankPivot != null) rig._baseCrankRot = rig.CrankPivot.localRotation;
            if (rig.LeftPedalPivot != null) rig._baseLeftPedalRot = rig.LeftPedalPivot.localRotation;
            if (rig.RightPedalPivot != null) rig._baseRightPedalRot = rig.RightPedalPivot.localRotation;
            if (rig.BellDome != null)
            {
                rig._baseBellLocalPos = rig.BellDome.localPosition;
                rig._baseBellLocalRot = rig.BellDome.localRotation;
            }

            // Record every MeshRenderer slot bound to Mat_BikeMain so runtime skin swapping ONLY touches the painted body
            // and never disturbs Mat_BikeChain (alpha cutout) or bell metallic materials!
            var renderers = visualRoot.GetComponentsInChildren<MeshRenderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                var mr = renderers[i];
                if (mr == null) continue;
                var mats = mr.sharedMaterials;
                if (mats == null) continue;
                for (int s = 0; s < mats.Length; s++)
                {
                    var m = mats[s];
                    if (m != null && m.name.StartsWith("Mat_BikeMain", StringComparison.OrdinalIgnoreCase))
                        rig._mainPaintSlots.Add((mr, s));
                }
            }

            rig.EnsureHeadlampLight();
            return rig;
        }

        public void ApplySkinMaterial(Material? skinMat)
        {
            if (skinMat == null || _mainPaintSlots.Count == 0)
                return;

            for (int i = 0; i < _mainPaintSlots.Count; i++)
            {
                var (mr, slot) = _mainPaintSlots[i];
                if (mr == null) continue;
                var mats = mr.sharedMaterials;
                if (mats == null || slot < 0 || slot >= mats.Length) continue;
                mats[slot] = skinMat;
                mr.sharedMaterials = mats;
            }
        }

        /// <summary>
        /// Drives all 3D articulated bicycle components directly from kinematics state:
        /// - SteeringPivot turns around true ~71-73 deg head-tube local Y axis
        /// - Front & Rear wheels spin at true ground angular velocity (wheelSpinRad)
        /// - CrankPivot turns with pedalPhaseRad (freewheels stationary during coasting!)
        /// - Left/Right pedals counter-rotate -crankDeg to stay strictly level horizontal
        /// - BellDome vibrates crisply when rung
        /// </summary>
        public void ApplyKinematics(float steerAngleDeg, float wheelSpinRad, float pedalPhaseRad, float dt)
        {
            if (SteeringPivot != null)
                SteeringPivot.localRotation = _baseSteerRot * Quaternion.Euler(0f, steerAngleDeg, 0f);

            float wheelDeg = wheelSpinRad * Mathf.Rad2Deg;
            if (FrontWheelPivot != null)
                FrontWheelPivot.localRotation = _baseFrontWheelRot * Quaternion.Euler(wheelDeg, 0f, 0f);
            if (RearWheelPivot != null)
                RearWheelPivot.localRotation = _baseRearWheelRot * Quaternion.Euler(wheelDeg, 0f, 0f);

            float crankDeg = pedalPhaseRad * Mathf.Rad2Deg;
            if (CrankPivot != null)
                CrankPivot.localRotation = _baseCrankRot * Quaternion.Euler(crankDeg, 0f, 0f);
            if (LeftPedalPivot != null)
                LeftPedalPivot.localRotation = _baseLeftPedalRot * Quaternion.Euler(-crankDeg, 0f, 0f);
            if (RightPedalPivot != null)
                RightPedalPivot.localRotation = _baseRightPedalRot * Quaternion.Euler(-crankDeg, 0f, 0f);

            if (BellDome != null && _bellAnimTimer > 0f)
            {
                _bellAnimTimer = Mathf.Max(0f, _bellAnimTimer - dt);
                if (_bellAnimTimer > 0f)
                {
                    float decay = _bellAnimTimer / 0.35f;
                    float vib = Mathf.Sin(_bellAnimTimer * 95f) * decay;
                    BellDome.localPosition = _baseBellLocalPos + new Vector3(0f, Mathf.Abs(vib) * 0.004f, 0f);
                    BellDome.localRotation = _baseBellLocalRot * Quaternion.Euler(vib * 8f, vib * 12f, 0f);
                }
                else
                {
                    BellDome.localPosition = _baseBellLocalPos;
                    BellDome.localRotation = _baseBellLocalRot;
                }
            }
        }

        public void ResetToParkedPose()
        {
            if (SteeringPivot != null) SteeringPivot.localRotation = _baseSteerRot * Quaternion.Euler(0f, 14f, 0f);
            if (CrankPivot != null) CrankPivot.localRotation = _baseCrankRot;
            if (LeftPedalPivot != null) LeftPedalPivot.localRotation = _baseLeftPedalRot;
            if (RightPedalPivot != null) RightPedalPivot.localRotation = _baseRightPedalRot;
            if (BellDome != null)
            {
                BellDome.localPosition = _baseBellLocalPos;
                BellDome.localRotation = _baseBellLocalRot;
            }
            _bellAnimTimer = 0f;
            SetHeadlampEnabled(false);
        }

        public void TriggerBellRing()
        {
            _bellAnimTimer = 0.35f;
        }

        public bool ToggleHeadlamp()
        {
            EnsureHeadlampLight();
            if (_headlampLight == null) return false;
            _headlampLight.enabled = !_headlampLight.enabled;
            return _headlampLight.enabled;
        }

        public void SetHeadlampEnabled(bool on)
        {
            if (_headlampLight != null)
                _headlampLight.enabled = on;
        }

        private void EnsureHeadlampLight()
        {
            if (_headlampLight != null || HeadlampAnchor == null)
                return;

            try
            {
                var lightGo = new GameObject("BikeHeadlampSpot");
                lightGo.transform.SetParent(HeadlampAnchor, false);
                lightGo.transform.localPosition = new Vector3(0f, 0.01f, 0.05f);
                // Aim slightly downward onto road ahead (+Z forward in Unity)
                lightGo.transform.localRotation = Quaternion.Euler(11f, 0f, 0f);

                var lt = lightGo.AddComponent<Light>();
                lt.type = LightType.Spot;
                lt.spotAngle = Tier == BikeQualityTier.Luxury ? 64f : 56f;
                lt.range = Tier == BikeQualityTier.Rusty ? 16f : (Tier == BikeQualityTier.Luxury ? 28f : 22f);
                lt.intensity = Tier == BikeQualityTier.Rusty ? 2.6f : (Tier == BikeQualityTier.Luxury ? 4.2f : 3.4f);
                lt.color = Tier == BikeQualityTier.Rusty
                    ? new Color(1.0f, 0.86f, 0.62f, 1f) // classic warm tungsten bulb
                    : new Color(0.96f, 0.98f, 1.0f, 1f); // crisp LED white
                lt.shadows = LightShadows.None; // zero shadow-map cost -> steady 90 FPS
                lt.enabled = false;
                _headlampLight = lt;
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogWarning($"[Rig] Headlamp light init warning: {ex.Message}");
            }
        }
    }
}
