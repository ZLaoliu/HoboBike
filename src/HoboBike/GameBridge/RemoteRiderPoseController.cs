using System;
using System.Collections.Generic;
using Core.Net;
using Game;
using HoboBike.Core;
using UnityEngine;

namespace HoboBike.GameBridge
{
    /// <summary>
    /// Smoothly interpolates remotely ridden WorldBikeInstances and renders full-body + REAL-HEAD
    /// BIO_V9 LBS cycling avatars for remote UniversalNetworkPlayer teammates (replacing the
    /// Optimize-Game-Objects vanilla PlayerClient mesh while riding, and restoring it cleanly on dismount).
    /// </summary>
    public sealed class RemoteRiderPoseController
    {
        private sealed class RemoteRiderEntry
        {
            public SkinnedBikeRiderVisual Visual = null!;
            public UniversalNetworkPlayer? BoundPlayer;
            public SkinnedMeshRenderer? HiddenVanillaSmr;
            public float PedalPhase;
        }

        private readonly Dictionary<uint, RemoteRiderEntry> _entries = new();
        private readonly Stack<SkinnedBikeRiderVisual> _visualPool = new();
        private readonly HashSet<uint> _activeNetIdsScratch = new();
        private readonly List<uint> _staleNetIdsScratch = new();
        private readonly HashSet<UniversalNetworkPlayer> _ridingPlayersScratch = new();
        private float _nextVisibilityWatchdogTime;
        private const int MaxPooledVisuals = 4;

        public void Reset()
        {
            foreach (var entry in _entries.Values)
                RestoreAndDisposeEntry(entry);
            _entries.Clear();
            while (_visualPool.Count > 0)
            {
                try { _visualPool.Pop().Dispose(); } catch { }
            }
            _activeNetIdsScratch.Clear();
            _staleNetIdsScratch.Clear();
            _ridingPlayersScratch.Clear();
            _nextVisibilityWatchdogTime = 0f;
        }

        private SkinnedBikeRiderVisual AcquireVisual()
        {
            while (_visualPool.Count > 0)
            {
                var pooled = _visualPool.Pop();
                if (pooled != null)
                {
                    pooled.ResetPoseState();
                    pooled.SetVisible(false);
                    return pooled;
                }
            }
            return new SkinnedBikeRiderVisual(isRemoteThirdPerson: true);
        }

        private void ReturnOrDisposeVisual(SkinnedBikeRiderVisual? visual)
        {
            if (visual == null)
                return;
            try
            {
                visual.SetVisible(false);
                visual.ResetPoseState();
                if (_visualPool.Count < MaxPooledVisuals)
                {
                    _visualPool.Push(visual);
                    return;
                }
            }
            catch { }
            try { visual.Dispose(); } catch { }
        }

        public void UpdateRemoteBikesAndRiders(
            IReadOnlyDictionary<uint, WorldBikeInstance> liveBikes,
            string localPlayerId,
            float dt)
        {
            if (dt <= 0f)
                return;

            _activeNetIdsScratch.Clear();

            Il2CppSystem.Collections.Generic.List<UniversalNetworkPlayer>? remotePlayers = null;
            bool resolvedRemotePlayers = false;

            if (liveBikes.Count > 0)
            {
                foreach (var inst in liveBikes.Values)
                {
                    var st = inst.State;
                    if (inst.RootGo == null)
                        continue;

                    // Skip the bike currently piloted by the local player
                    if (string.Equals(st.CurrentRiderPlayerId, localPlayerId, StringComparison.Ordinal))
                        continue;

                    if (!st.IsBeingRidden)
                        continue;

                    if (!resolvedRemotePlayers)
                    {
                        resolvedRemotePlayers = true;
                        var p2p = UniversalP2PManager.activeManager;
                        remotePlayers = p2p?.NonLocalPlayers;
                    }

                    // Smoothly interpolate remote bike transform
                    var tf = inst.RootGo.transform;
                    tf.position = Vector3.Lerp(tf.position, inst.NetTargetPos, Mathf.Clamp01(dt * 14f));
                    Quaternion targetRot = Quaternion.Euler(0f, inst.NetTargetYaw, inst.NetTargetRoll);
                    tf.rotation = Quaternion.Slerp(tf.rotation, targetRot, Mathf.Clamp01(dt * 14f));

                    inst.WheelSpinAngle = (inst.WheelSpinAngle + (inst.NetTargetSpeed * dt / BikeKinematicsModel.WheelRadiusMeters) * Mathf.Rad2Deg) % 360f;

                    if (!_entries.TryGetValue(st.NetId, out var entry))
                    {
                        entry = new RemoteRiderEntry { Visual = AcquireVisual() };
                        _entries[st.NetId] = entry;
                    }
                    _activeNetIdsScratch.Add(st.NetId);

                    bool pedaling = inst.NetTargetSpeed > 0.35f;
                    if (pedaling)
                        entry.PedalPhase = (entry.PedalPhase + Mathf.Clamp(inst.NetTargetSpeed * 0.85f, 3.8f, 10.5f) * dt) % (Mathf.PI * 2f);

                    // Drive full articulated .glb rig on remote bike!
                    if (inst.Rig != null && inst.Rig.HasArticulatedRig)
                    {
                        inst.Rig.ApplyKinematics(inst.NetTargetSteer, inst.WheelSpinAngle * Mathf.Deg2Rad, entry.PedalPhase, dt);
                    }
                    else
                    {
                        if (inst.HandlebarPivot != null)
                            inst.HandlebarPivot.localRotation = Quaternion.Euler(0f, inst.NetTargetSteer, 0f);
                        if (inst.FrontWheel != null)
                            inst.FrontWheel.localRotation = Quaternion.Euler(inst.WheelSpinAngle, 0f, 0f);
                        if (inst.RearWheel != null)
                            inst.RearWheel.localRotation = Quaternion.Euler(inst.WheelSpinAngle, 0f, 0f);
                    }

                    // Render remote teammate via full-body + visible real-head BIO_V9 LBS avatar!
                    var rider = FindRemotePlayerByIdOrName(remotePlayers, st.CurrentRiderPlayerId);
                    if (rider != null)
                    {
                        UpdateRemoteRiderVisual(entry, rider, inst, tf, pedaling, dt);
                    }
                    else
                    {
                        ReleaseVanillaSmr(entry, unbindPlayer: true);
                        entry.Visual.SetVisible(false);
                    }
                }
            }

            // Clean up any bike that was dismounted or removed so remote teammates immediately restore their vanilla walking mesh!
            if (_entries.Count > _activeNetIdsScratch.Count)
            {
                _staleNetIdsScratch.Clear();
                foreach (var netId in _entries.Keys)
                {
                    if (!_activeNetIdsScratch.Contains(netId))
                        _staleNetIdsScratch.Add(netId);
                }
                for (int i = 0; i < _staleNetIdsScratch.Count; i++)
                {
                    uint staleId = _staleNetIdsScratch[i];
                    if (_entries.TryGetValue(staleId, out var staleEntry))
                    {
                        ReleaseVanillaSmr(staleEntry, unbindPlayer: true);
                        ReturnOrDisposeVisual(staleEntry.Visual);
                        _entries.Remove(staleId);
                    }
                }
            }

            // Lightweight 1 Hz watchdog: guarantee no non-riding teammate ever gets stuck with a disabled vanilla SMR!
            float now = Time.unscaledTime;
            if (now >= _nextVisibilityWatchdogTime)
            {
                _nextVisibilityWatchdogTime = now + 1.0f;
                if (!resolvedRemotePlayers)
                {
                    var p2p = UniversalP2PManager.activeManager;
                    remotePlayers = p2p?.NonLocalPlayers;
                }
                ReconcileNonRidingTeammateVisibility(remotePlayers);
            }
        }

        private void ReconcileNonRidingTeammateVisibility(
            Il2CppSystem.Collections.Generic.List<UniversalNetworkPlayer>? remotePlayers)
        {
            if (remotePlayers == null || remotePlayers.Count == 0)
                return;

            _ridingPlayersScratch.Clear();
            foreach (var entry in _entries.Values)
            {
                if (entry.BoundPlayer != null && entry.HiddenVanillaSmr != null)
                    _ridingPlayersScratch.Add(entry.BoundPlayer);
            }

            for (int i = 0; i < remotePlayers.Count; i++)
            {
                var p = remotePlayers[i];
                if (p == null || _ridingPlayersScratch.Contains(p))
                    continue;
                try
                {
                    var syncModel = p.syncModel;
                    if (syncModel == null || !syncModel.visible || syncModel.currentLOD == CharacterModel.LOD.Culled)
                        continue;

                    var smr = syncModel.skinMeshRenderer;
                    if (smr != null && !smr.enabled && p.IsVisibleForLocalPlayer())
                    {
                        smr.enabled = true;
                        if (syncModel.visibility < 0.99f)
                            syncModel.FadeIn();
                    }
                }
                catch { }
            }
        }

        private static void UpdateRemoteRiderVisual(
            RemoteRiderEntry entry,
            UniversalNetworkPlayer rider,
            WorldBikeInstance inst,
            Transform bikeTf,
            bool pedaling,
            float dt)
        {
            try
            {
                if (entry.BoundPlayer != rider)
                {
                    ReleaseVanillaSmr(entry, unbindPlayer: true);
                    entry.BoundPlayer = rider;
                }

                // Keep network player root anchored to bike so overhead nameDisplay tracks the cyclist cleanly
                var rTf = rider.mTransform != null ? rider.mTransform : rider.transform;
                if (rTf != null)
                {
                    rTf.position = bikeTf.position;
                    rTf.rotation = Quaternion.Euler(0f, bikeTf.eulerAngles.y, 0f);
                }

                var profile = ProfileManager.ProfileType.Common;
                SyncPlayerModel? syncModel = null;
                SkinnedMeshRenderer? smr = null;
                Material? liveMat = null;
                bool riderVisibleLocally = true;
                try
                {
                    syncModel = rider.syncModel;
                    riderVisibleLocally = rider.IsVisibleForLocalPlayer();
                    if (syncModel != null)
                    {
                        profile = syncModel.currentProfile;
                        smr = syncModel.skinMeshRenderer;
                        if (!syncModel.visible || syncModel.currentLOD == CharacterModel.LOD.Culled)
                            riderVisibleLocally = false;
                    }
                    if (smr == null)
                        smr = rider.GetComponentInChildren<SkinnedMeshRenderer>(false);
                    if (smr != null && smr.sharedMaterials != null && smr.sharedMaterials.Length > 0)
                        liveMat = smr.sharedMaterials[0];
                }
                catch { }

                // Respect vanilla LOD/interior/Prison visibility: never render a ghost cyclist or trap SMR disabled!
                if (!riderVisibleLocally)
                {
                    ReleaseVanillaSmr(entry, unbindPlayer: false);
                    entry.Visual.SetVisible(false);
                    return;
                }

                if (entry.Visual.EnsureBuiltForProfile(profile, liveMat) && entry.Visual.IsReady)
                {
                    // Hide stiff Optimize-Game-Objects vanilla SMR while our real-head BIO_V9 cycling body is active.
                    // CRITICAL: Do NOT wipe entry.BoundPlayer when switching SMRs, and never cache a stale false enabled flag!
                    if (smr != null)
                    {
                        if (entry.HiddenVanillaSmr != smr)
                        {
                            ReleaseVanillaSmr(entry, unbindPlayer: false);
                            entry.HiddenVanillaSmr = smr;
                        }
                        if (smr.enabled)
                            smr.enabled = false;
                    }

                    float lookYawDeg = Mathf.Clamp(inst.NetTargetSteer * 0.55f, -25f, 25f);
                    entry.Visual.UpdatePoseAndSkin(
                        inst.Rig,
                        bikeTf,
                        inst.State.Stats.Quality,
                        inst.NetTargetSpeed,
                        inst.NetTargetSteer,
                        entry.PedalPhase,
                        pedaling,
                        freeLookRelYawDeg: lookYawDeg,
                        freeLookPitchDeg: 0f,
                        dt: dt);
                }
                else
                {
                    // Safe fallback: never leave remote player invisible if model asset is unavailable
                    ReleaseVanillaSmr(entry, unbindPlayer: false);
                    entry.Visual.SetVisible(false);
                }
            }
            catch { }
        }

        private static void ReleaseVanillaSmr(RemoteRiderEntry entry, bool unbindPlayer)
        {
            if (entry.HiddenVanillaSmr != null)
            {
                try
                {
                    // Restore based on LIVE SyncPlayerModel visibility/LOD (never a stale false flag captured at LOD 4!)
                    bool shouldShow = true;
                    var syncModel = entry.BoundPlayer != null ? entry.BoundPlayer.syncModel : null;
                    if (syncModel != null)
                    {
                        shouldShow = syncModel.visible && syncModel.currentLOD != CharacterModel.LOD.Culled;
                    }

                    entry.HiddenVanillaSmr.enabled = shouldShow;
                    if (shouldShow && syncModel != null && syncModel.visibility < 0.99f)
                    {
                        syncModel.FadeIn();
                    }
                }
                catch { }
                entry.HiddenVanillaSmr = null;
            }

            if (unbindPlayer)
                entry.BoundPlayer = null;
        }

        private static void RestoreAndDisposeEntry(RemoteRiderEntry entry)
        {
            ReleaseVanillaSmr(entry, unbindPlayer: true);
            try { entry.Visual?.Dispose(); } catch { }
        }

        public static UniversalNetworkPlayer? FindRemotePlayerByIdOrName(
            Il2CppSystem.Collections.Generic.List<UniversalNetworkPlayer>? list,
            string playerIdOrName)
        {
            if (list == null || string.IsNullOrEmpty(playerIdOrName))
                return null;

            for (int i = 0; i < list.Count; i++)
            {
                var p = list[i];
                if (p == null) continue;
                try
                {
                    string uid = HoboBike.Net.BikeNetworkTransport.ResolvePlayerId(p, i);
                    if (string.Equals(uid, playerIdOrName, StringComparison.Ordinal))
                        return p;
                    if (string.Equals(p.playerName, playerIdOrName, StringComparison.OrdinalIgnoreCase))
                        return p;
                }
                catch { }
            }
            return null;
        }
    }
}
