using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using BepInEx;
using Core.Net;
using Game;
using HoboBike.Core;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace HoboBike.GameBridge
{
    public sealed class BikeSpawnSpot
    {
        public string SpotKey { get; init; } = string.Empty;
        public Vec3 Position { get; init; }
        public float YawDegrees { get; init; }
        public bool IsLuxurySpot { get; init; }
        public uint VanillaReceiveItemId { get; init; }
        public string VanillaQuestId { get; init; } = string.Empty;
        public HBT_QPM_Bike? VanillaBikeComponent { get; init; }
    }

    public sealed class WorldBikeInstance
    {
        public WorldBikeState State { get; set; } = null!;
        public GameObject RootGo { get; set; } = null!;
        public Transform VisualRoot { get; set; } = null!;
        public ArticulatedBikeRig? Rig { get; set; }
        public Transform? HandlebarPivot { get; set; }
        public Transform? FrontWheel { get; set; }
        public Transform? RearWheel { get; set; }
        public BoxCollider? PhysicsCollider { get; set; }
        public Renderer[] Renderers { get; set; } = Array.Empty<Renderer>();
        public Vector3 BaseVisualLocalPos { get; set; }
        public Quaternion BaseVisualLocalRot { get; set; }
        public float WheelSpinAngle { get; set; }
        public Vector3 NetTargetPos { get; set; }
        public float NetTargetYaw { get; set; }
        public float NetTargetRoll { get; set; }
        public float NetTargetSpeed { get; set; }
        public float NetTargetSteer { get; set; }
    }

    /// <summary>
    /// Discovers all 23 vanilla HBT_QPM_Bike spawn points & Anton bike QuestIDs, clones the real
    /// Normal/Luxury 3D bicycle meshes, tints frames via MaterialPropertyBlock, maintains the 8..12
    /// dynamic city population (host-authoritative), and persists world bikes to JSON.
    /// </summary>
    public sealed class BikeSpawnerService
    {
        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly int ColorId = Shader.PropertyToID("_Color");

        private readonly List<BikeSpawnSpot> _spots = new();
        private readonly HashSet<string> _antonBikeQuestIds = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<uint, WorldBikeInstance> _liveBikes = new();
        private readonly Dictionary<uint, WorldBikeState> _storedBikes = new();
        private readonly Dictionary<IntPtr, WorldBikeInstance> _colliderPtrToBike = new();
        private readonly Dictionary<string, float> _spotCooldownUntil = new(StringComparer.Ordinal);
        private readonly List<WorldBikeState> _stateScratch = new();
        private readonly Il2CppStructArray<RaycastHit> _raycastHitBuffer = new(24);
        private readonly Vector3[] _crosshairDirsScratch = new Vector3[4];
        private readonly object _saveWriteLock = new();

        private readonly GlbModelLoader _glbLoader = new();
        private GameObject? _normalTemplate;
        private GameObject? _luxuryTemplate;
        private GameObject? _containerRoot;
        private bool _indexed;
        private bool _saveLoaded;
        private bool _saveDirty;
        private string _activeWorldKey = string.Empty;
        private string _activeSavePath = string.Empty;
        private float _nextAutoSaveTime;
        private uint _nextBikeNetId = 1000;
        private readonly System.Random _rng = new();

        public bool IsIndexed => _indexed;
        public bool FreeRoamBikesUnlocked { get; private set; }
        public IReadOnlyList<BikeSpawnSpot> Spots => _spots;
        public IReadOnlyCollection<string> AntonBikeQuestIds => _antonBikeQuestIds;
        public IReadOnlyDictionary<uint, WorldBikeInstance> LiveBikes => _liveBikes;
        public IReadOnlyDictionary<uint, WorldBikeState> StoredBikes => _storedBikes;

        public uint DefaultNormalQuestItemId { get; private set; }
        public uint DefaultLuxuryQuestItemId { get; private set; }
        public uint AllocateNextNetId() => _nextBikeNetId++;

        public void Reset()
        {
            FlushSaveIfDirty(sync: true);

            foreach (var inst in _liveBikes.Values)
            {
                if (inst.RootGo != null)
                    UnityEngine.Object.Destroy(inst.RootGo);
            }
            _liveBikes.Clear();
            _storedBikes.Clear();
            _colliderPtrToBike.Clear();

            if (_normalTemplate != null) { UnityEngine.Object.Destroy(_normalTemplate); _normalTemplate = null; }
            if (_luxuryTemplate != null) { UnityEngine.Object.Destroy(_luxuryTemplate); _luxuryTemplate = null; }
            _glbLoader.Dispose();
            if (_containerRoot != null) { UnityEngine.Object.Destroy(_containerRoot); _containerRoot = null; }

            _spots.Clear();
            _antonBikeQuestIds.Clear();
            _spotCooldownUntil.Clear();
            _indexed = false;
            _saveLoaded = false;
            _saveDirty = false;
            FreeRoamBikesUnlocked = false;
            _activeWorldKey = string.Empty;
            _activeSavePath = string.Empty;
        }

        public bool EnsureIndexed()
        {
            if (_indexed)
                return true;

            var qdb = HBT_QuestDatabase.Instance;
            if (qdb == null || qdb.QuestProps == null || qdb.QuestProps.Length == 0)
                return false;

            _containerRoot = new GameObject("HoboBike_WorldContainer");
            UnityEngine.Object.DontDestroyOnLoad(_containerRoot);

            var props = qdb.QuestProps;
            var distinctPrices = new SortedSet<int>();
            var rawEntries = new List<(HBT_QPM_Bike Bike, HBT_QuestProp Prop, uint ItemId, string Title, int Price, int LockLvl)>();

            for (int i = 0; i < props.Length; i++)
            {
                var prop = props[i];
                if (prop == null || prop.propModels == null) continue;

                var models = prop.propModels;
                for (int j = 0; j < models.Length; j++)
                {
                    var qpm = models[j];
                    if (qpm == null) continue;
                    var bike = qpm.TryCast<HBT_QPM_Bike>();
                    if (bike == null) continue;

                    uint itemId = bike.receiveItemId;
                    string title = string.Empty;
                    int price = 0;
                    try
                    {
                        var item = ItemDatabase.GetItem(itemId);
                        if (item != null)
                        {
                            title = item.Title ?? string.Empty;
                            price = item.Price;
                            if (price > 0) distinctPrices.Add(price);
                        }
                    }
                    catch { }

                    int lockLvl = bike.myLockType switch
                    {
                        Lock.LockType.M => 1,
                        Lock.LockType.L => 2,
                        _ => 0
                    };

                    if (!string.IsNullOrWhiteSpace(prop.QuestID))
                        _antonBikeQuestIds.Add(prop.QuestID.Trim());

                    rawEntries.Add((bike, prop, itemId, title, price, lockLvl));
                }
            }

            if (rawEntries.Count == 0)
                return false;

            int luxuryThreshold = distinctPrices.Count >= 2 ? distinctPrices.Min + 1 : int.MaxValue;

            var bikeItemIds = new HashSet<uint>();
            var bikePropKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < rawEntries.Count; i++)
            {
                var (bike, prop, itemId, title, price, lockLvl) = rawEntries[i];
                bool isLux = IsLuxuryVanillaBike(title, prop.KeyName ?? string.Empty, price, luxuryThreshold, lockLvl);

                if (itemId != 0) bikeItemIds.Add(itemId);
                if (!string.IsNullOrWhiteSpace(prop.KeyName)) bikePropKeys.Add(prop.KeyName.Trim());
                if (isLux && DefaultLuxuryQuestItemId == 0 && itemId != 0) DefaultLuxuryQuestItemId = itemId;
                if (!isLux && DefaultNormalQuestItemId == 0 && itemId != 0) DefaultNormalQuestItemId = itemId;

                var pos = bike.transform.position;
                float yaw = bike.transform.eulerAngles.y;

                _spots.Add(new BikeSpawnSpot
                {
                    SpotKey = $"spot_{prop.KeyName}_{bike.bitMaskPosition}_{i}",
                    Position = new Vec3(pos.x, pos.y, pos.z),
                    YawDegrees = yaw,
                    IsLuxurySpot = isLux,
                    VanillaReceiveItemId = itemId,
                    VanillaQuestId = prop.QuestID ?? string.Empty,
                    VanillaBikeComponent = bike
                });

                if (!isLux && _normalTemplate == null)
                    _normalTemplate = ExtractPureVisualTemplate(bike.gameObject, "NormalTemplate");
                if (isLux && _luxuryTemplate == null)
                    _luxuryTemplate = ExtractPureVisualTemplate(bike.gameObject, "LuxuryTemplate");
            }

            // Seed verified vanilla Anton bike-stealing quest IDs ("Kolarina") so fresh saves recognize it immediately
            _antonBikeQuestIds.Add("Kolarina");

            // Dynamically discover Anton's bike quests via HBT_QuestDatabase.allQuests (even when HBT_QuestProp.QuestID is empty!)
            DiscoverAntonBikeQuestsFromDatabase(qdb, bikeItemIds, bikePropKeys);

            // Load all 4 external articulated Blender .glb templates & skin cache (instant reuse across all bikes)
            _glbLoader.EnsureLoaded();

            // Fallbacks if only one model type existed
            if (_normalTemplate == null) _normalTemplate = _luxuryTemplate;
            if (_luxuryTemplate == null) _luxuryTemplate = _normalTemplate;

            _indexed = true;
            BikePlugin.LogSource.LogInfo(
                $"[Spawner] Indexed {_spots.Count} bike spots, {_antonBikeQuestIds.Count} Anton bike quest IDs ({string.Join(", ", _antonBikeQuestIds)}), " +
                $"NormalMeshTpl={_normalTemplate != null}, LuxuryMeshTpl={_luxuryTemplate != null}.");
            return true;
        }

        public bool EnsureWorldLoaded(bool isAuthority, float currentGameHours, string localPlayerId = "")
        {
            if (!_indexed)
                return false;

            string worldKey = ResolveWorldKey();
            if (_saveLoaded && string.Equals(_activeWorldKey, worldKey, StringComparison.Ordinal))
                return true;

            _activeWorldKey = worldKey;
            _activeSavePath = Path.Combine(Paths.ConfigPath, "HoboBike", "saves", $"{BikeSaveSerializer.SanitizeFileKey(worldKey)}.json");

            if (isAuthority && BikeSaveSerializer.LoadFromFile(_activeSavePath, out var saved))
            {
                FreeRoamBikesUnlocked = saved.FreeRoamBikesUnlocked;
                _nextBikeNetId = Math.Max(1000u, saved.NextBikeNetId);

                // Detect & migrate legacy saves written when GameTime.RawTime (in-game minutes) was saved directly as hours
                bool isLegacyMinuteScale = false;
                foreach (var kv in saved.SpotRespawnReadyGameTime)
                {
                    if (kv.Value > currentGameHours + 100f)
                    {
                        isLegacyMinuteScale = true;
                        break;
                    }
                }
                if (!isLegacyMinuteScale)
                {
                    for (int i = 0; i < saved.Bikes.Count; i++)
                    {
                        var b = saved.Bikes[i];
                        if (b.LastTouchedGameTime > currentGameHours + 12f ||
                            b.LaunderedAtGameTime > currentGameHours + 12f ||
                            b.SpawnedAtGameTime > currentGameHours + 12f)
                        {
                            isLegacyMinuteScale = true;
                            break;
                        }
                    }
                }

                // Detect single-owner legacy 32-hex EOS ProductUserId saved before the thread-safe UserPlatformId switch,
                // and migrate ownership seamlessly to the host's new thread-safe localPlayerId so existing owned bikes remain owned!
                string? legacySingleHostOwnerId = null;
                if (!string.IsNullOrEmpty(localPlayerId) &&
                    !string.Equals(localPlayerId, "local_player", StringComparison.Ordinal) &&
                    !BikePacketCodec.IsLegacyEosHexPlayerId(localPlayerId))
                {
                    var legacyHexOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < saved.Bikes.Count; i++)
                    {
                        string oid = saved.Bikes[i].OwnerPlayerId;
                        if (BikePacketCodec.IsLegacyEosHexPlayerId(oid))
                            legacyHexOwners.Add(oid);
                    }
                    if (legacyHexOwners.Count == 1)
                    {
                        foreach (var only in legacyHexOwners)
                            legacySingleHostOwnerId = only;
                    }
                }

                _spotCooldownUntil.Clear();
                foreach (var kv in saved.SpotRespawnReadyGameTime)
                {
                    _spotCooldownUntil[kv.Key] = (isLegacyMinuteScale && kv.Value > 0f) ? (kv.Value / 60f) : kv.Value;
                }

                int migratedOwnerBikes = 0;
                for (int i = 0; i < saved.Bikes.Count; i++)
                {
                    var b = saved.Bikes[i];
                    if (isLegacyMinuteScale)
                    {
                        if (b.LastTouchedGameTime > 0f) b.LastTouchedGameTime /= 60f;
                        if (b.LaunderedAtGameTime > 0f) b.LaunderedAtGameTime /= 60f;
                        if (b.SpawnedAtGameTime > 0f) b.SpawnedAtGameTime /= 60f;
                    }
                    if (legacySingleHostOwnerId != null)
                    {
                        if (string.Equals(b.OwnerPlayerId, legacySingleHostOwnerId, StringComparison.OrdinalIgnoreCase))
                        {
                            b.OwnerPlayerId = localPlayerId;
                            migratedOwnerBikes++;
                        }
                        if (string.Equals(b.LastRiderPlayerId, legacySingleHostOwnerId, StringComparison.OrdinalIgnoreCase))
                        {
                            b.LastRiderPlayerId = localPlayerId;
                        }
                    }
                    StoreOrUpsertState(b, markDirty: false);
                }

                if (isLegacyMinuteScale)
                {
                    MarkSaveDirty();
                    BikePlugin.LogSource.LogInfo(
                        $"[Save] Migrated legacy minute-scale timestamps -> hours (currentGameHours={currentGameHours:F2}).");
                }

                if (migratedOwnerBikes > 0)
                {
                    MarkSaveDirty();
                    BikePlugin.LogSource.LogInfo(
                        $"[Save] Migrated {migratedOwnerBikes} legacy EOS-ID owned bike(s) -> thread-safe playerId '{localPlayerId}'.");
                }

                BikePlugin.LogSource.LogInfo(
                    $"[Save] Loaded {saved.Bikes.Count} persisted bikes (live={_liveBikes.Count}, stored={_storedBikes.Count}, unlocked={FreeRoamBikesUnlocked}) from '{Path.GetFileName(_activeSavePath)}'.");
            }

            RefreshUnlockStateFromVanillaQuests();
            _saveLoaded = true;
            _nextAutoSaveTime = Time.unscaledTime + 15f;
            return true;
        }

        public void DebugSetUnlocked(bool unlocked)
        {
            FreeRoamBikesUnlocked = unlocked;
            MarkSaveDirty();
        }

        public WorldBikeInstance DebugSpawnStreetBike(Vec3 position, float yawDeg, BikeQualityTier forcedTier, float currentGameHours)
        {
            int seed = _rng.Next(1, int.MaxValue);
            var stats = BikeStatGenerator.Generate(seed, forcedTier: forcedTier);
            var state = new WorldBikeState
            {
                NetId = _nextBikeNetId++,
                SpawnSpotKey = string.Empty,
                Stats = stats,
                Durability = stats.MaxDurability,
                LegalStatus = BikeLegalStatus.StreetLocked,
                LockSeed = _rng.Next(1, int.MaxValue),
                Position = position,
                YawDegrees = yawDeg,
                PaintRgba = stats.DefaultPaintRgba,
                SkinIndex = (byte)_rng.Next(0, 3),
                IsLaunderedPaint = false,
                LastTouchedGameTime = currentGameHours,
                SpawnedAtGameTime = currentGameHours
            };
            var inst = UpsertBikeFromState(state);
            MarkSaveDirty();
            return inst;
        }

        public bool RefreshUnlockStateFromVanillaQuests()
        {
            if (FreeRoamBikesUnlocked)
                return true;

            if (BikePlugin.Settings.UnlockWithoutAntonQuest.Value)
            {
                FreeRoamBikesUnlocked = true;
                MarkSaveDirty();
                return true;
            }

            try
            {
                // 1. Direct lookup for discovered Anton bike quest IDs
                foreach (var qid in _antonBikeQuestIds)
                {
                    if (HBT_QuestManager.TryGetQuest(qid, out var info) && info != null && info.isDone && info.isSuccess)
                    {
                        FreeRoamBikesUnlocked = true;
                        MarkSaveDirty();
                        BikePlugin.LogSource.LogInfo($"[Unlock] Detected completed Anton bike quest '{qid}'. Free-roam bikes unlocked!");
                        return true;
                    }
                }

                // 2. Fallback scan of HBT_QuestManager.quests for any completed Anton quest referencing bike/kolo
                var qList = HBT_QuestManager.quests;
                if (qList != null)
                {
                    for (int i = 0; i < qList.Count; i++)
                    {
                        var qi = qList[i];
                        if (qi == null || !qi.isDone || !qi.isSuccess || qi.myQuest == null) continue;
                        string qid = qi.myQuest.QuestID ?? string.Empty;
                        if (_antonBikeQuestIds.Contains(qid) || LooksLikeBikeQuestId(qid, qi.myQuest.QuestTitle ?? string.Empty))
                        {
                            _antonBikeQuestIds.Add(qid);
                            FreeRoamBikesUnlocked = true;
                            MarkSaveDirty();
                            BikePlugin.LogSource.LogInfo($"[Unlock] Detected completed bike quest from active save: '{qid}'. Free-roam bikes unlocked!");
                            return true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogWarning($"[Unlock] Quest check warning: {ex.Message}");
            }

            return FreeRoamBikesUnlocked;
        }

        private void DiscoverAntonBikeQuestsFromDatabase(HBT_QuestDatabase qdb, HashSet<uint> bikeItemIds, HashSet<string> bikePropKeys)
        {
            try
            {
                var all = qdb.allQuests;
                if (all == null)
                {
                    BikePlugin.LogSource.LogInfo($"[Spawner] allQuests is null; bikeItemIds=[{string.Join(",", bikeItemIds)}], propKeys=[{string.Join(",", bikePropKeys)}]");
                    return;
                }
                BikePlugin.LogSource.LogInfo($"[Spawner] Scanning {all.Count} quests for bikeItemIds=[{string.Join(",", bikeItemIds)}]...");

                foreach (var kv in all)
                {
                    string qid = kv.Key ?? string.Empty;
                    var map = kv.Value;
                    if (map == null || string.IsNullOrEmpty(qid)) continue;

                    bool matched = LooksLikeBikeQuestId(qid, map.QuestTitle ?? string.Empty);
                    bool touchesAnton = false;
                    bool touchesBikeItemOrProp = false;

                    var nodes = map.AllNodes;
                    if (nodes != null)
                    {
                        foreach (var nodeKv in nodes)
                        {
                            var node = nodeKv.Value;
                            if (node == null) continue;

                            try
                            {
                                if (node.ActionConv != null && node.ActionConv.SourceArchetype == NPCAttributes.Archetype.Specific_Anton)
                                    touchesAnton = true;

                                var aw = node.ActionWait;
                                if (aw?.ItemIDs != null)
                                {
                                    for (int k = 0; k < aw.ItemIDs.Count; k++)
                                    {
                                        if (bikeItemIds.Contains(aw.ItemIDs[k]))
                                            touchesBikeItemOrProp = true;
                                    }
                                }

                                var an = node.ActionNow;
                                if (an?.Parameters != null)
                                {
                                    for (int k = 0; k < an.Parameters.Count; k++)
                                    {
                                        string par = an.Parameters[k] ?? string.Empty;
                                        if (bikePropKeys.Contains(par) ||
                                            par.IndexOf("bike", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                            par.IndexOf("kolo", StringComparison.OrdinalIgnoreCase) >= 0)
                                        {
                                            touchesBikeItemOrProp = true;
                                        }
                                    }
                                }
                            }
                            catch { }
                        }
                    }

                    if (matched || touchesBikeItemOrProp || (touchesAnton && qid.IndexOf("anton", StringComparison.OrdinalIgnoreCase) >= 0 && touchesBikeItemOrProp))
                    {
                        _antonBikeQuestIds.Add(qid);
                    }
                }
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogWarning($"[Spawner] DiscoverAntonBikeQuests warning: {ex.Message}");
            }
        }

        private static bool LooksLikeBikeQuestId(string questId, string title)
        {
            string combined = $"{questId} {title}".ToLowerInvariant();
            return combined.Contains("bike") || combined.Contains("bicycle") ||
                   combined.Contains("kolo") || combined.Contains("kola") ||
                   combined.Contains("自行车") || combined.Contains("单车");
        }

        public bool HandleQuestCompleted(string questId, bool isSuccess)
        {
            if (!isSuccess || string.IsNullOrEmpty(questId))
                return false;

            if (_antonBikeQuestIds.Contains(questId) && !FreeRoamBikesUnlocked)
            {
                FreeRoamBikesUnlocked = true;
                MarkSaveDirty();
                BikePlugin.LogSource.LogInfo($"[Unlock] Anton bike quest '{questId}' just completed! Free-roam city bikes unlocked.");
                return true;
            }
            return false;
        }

        public bool HasActiveAntonBikeQuest(out uint preferredReceiveItemId)
        {
            preferredReceiveItemId = DefaultNormalQuestItemId;
            try
            {
                foreach (var qid in _antonBikeQuestIds)
                {
                    if (HBT_QuestManager.TryGetQuest(qid, out var info) && info != null && !info.isDone)
                    {
                        for (int i = 0; i < _spots.Count; i++)
                        {
                            if (string.Equals(_spots[i].VanillaQuestId, qid, StringComparison.OrdinalIgnoreCase) && _spots[i].VanillaReceiveItemId != 0)
                            {
                                preferredReceiveItemId = _spots[i].VanillaReceiveItemId;
                                break;
                            }
                        }
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Host-authoritative population maintainer: keeps 8..12 locked bikes spawned across the 23 city spots,
        /// avoiding popping in right in front of players and respecting respawn cooldowns.
        /// Returns newly spawned bikes so the host can broadcast BikeUpsert packets.
        /// </summary>
        public List<WorldBikeState> MaintainCityPopulation(
            float currentGameHours,
            BikeTuningConfig cfg,
            Func<Vec3, bool> isAnyPlayerWithin25m)
        {
            var spawned = new List<WorldBikeState>();
            if (!FreeRoamBikesUnlocked || _spots.Count == 0)
                return spawned;

            // Count currently active StreetLocked bikes & occupied spots
            var occupiedSpots = new HashSet<string>(StringComparer.Ordinal);
            int streetCount = 0;
            foreach (var inst in _liveBikes.Values)
            {
                if (inst.State.LegalStatus == BikeLegalStatus.StreetLocked)
                {
                    streetCount++;
                    if (!string.IsNullOrEmpty(inst.State.SpawnSpotKey))
                        occupiedSpots.Add(inst.State.SpawnSpotKey);
                }
            }

            int targetMin = Math.Clamp(cfg.MinActiveStreetBikes, 1, _spots.Count);
            int targetMax = Math.Clamp(cfg.MaxActiveStreetBikes, targetMin, _spots.Count);
            if (streetCount >= targetMax)
                return spawned;

            // Collect eligible spots (not occupied, not overlapping an active vanilla quest prop, cooldown ready, away from players)
            var candidates = new List<BikeSpawnSpot>();
            for (int i = 0; i < _spots.Count; i++)
            {
                var spot = _spots[i];
                if (occupiedSpots.Contains(spot.SpotKey)) continue;
                if (IsVanillaBikeActiveAtSpot(spot)) continue;
                if (_spotCooldownUntil.TryGetValue(spot.SpotKey, out float readyAt) && currentGameHours < readyAt) continue;
                if (isAnyPlayerWithin25m(spot.Position)) continue;
                candidates.Add(spot);
            }

            if (candidates.Count == 0)
                return spawned;

            // Shuffle candidates
            for (int i = candidates.Count - 1; i > 0; i--)
            {
                int j = _rng.Next(i + 1);
                (candidates[i], candidates[j]) = (candidates[j], candidates[i]);
            }

            int desiredCount = streetCount < targetMin ? targetMin : Math.Min(targetMax, streetCount + 1);
            int toSpawn = Math.Min(candidates.Count, desiredCount - streetCount);

            for (int i = 0; i < toSpawn; i++)
            {
                var spot = candidates[i];
                int seed = _rng.Next(1, int.MaxValue);
                var stats = BikeStatGenerator.Generate(seed, forcedTier: null, preferLuxurySpot: spot.IsLuxurySpot);

                var state = new WorldBikeState
                {
                    NetId = _nextBikeNetId++,
                    SpawnSpotKey = spot.SpotKey,
                    Stats = stats,
                    Durability = stats.MaxDurability,
                    LegalStatus = BikeLegalStatus.StreetLocked,
                    LockSeed = _rng.Next(1, int.MaxValue),
                    Position = spot.Position,
                    YawDegrees = spot.YawDegrees,
                    PaintRgba = stats.DefaultPaintRgba,
                    SkinIndex = (byte)_rng.Next(0, 3),
                    IsLaunderedPaint = false,
                    LastTouchedGameTime = currentGameHours,
                    SpawnedAtGameTime = currentGameHours
                };

                UpsertBikeFromState(state);
                spawned.Add(state);
            }

            if (spawned.Count > 0)
                MarkSaveDirty();

            return spawned;
        }

        public void SetSpotRespawnCooldown(string spotKey, float currentGameHours, BikeTuningConfig cfg)
        {
            if (string.IsNullOrEmpty(spotKey))
                return;
            float span = MathF.Max(0.5f, cfg.RespawnCooldownMaxHours - cfg.RespawnCooldownMinHours);
            float cd = cfg.RespawnCooldownMinHours + (float)_rng.NextDouble() * span;
            _spotCooldownUntil[spotKey] = currentGameHours + cd;
            MarkSaveDirty();
        }

        /// <summary>
        /// Routes a persisted or replicated bike state cleanly into either Anton's 0-GameObject custody table
        /// (_storedBikes) or the active 3D scene (_liveBikes).
        /// </summary>
        public void StoreOrUpsertState(WorldBikeState state, bool markDirty = true)
        {
            if (state.IsStoredWithAnton)
            {
                if (_liveBikes.TryGetValue(state.NetId, out var live))
                {
                    _liveBikes.Remove(state.NetId);
                    if (live.PhysicsCollider != null)
                        _colliderPtrToBike.Remove(live.PhysicsCollider.Pointer);
                    if (live.RootGo != null)
                        UnityEngine.Object.Destroy(live.RootGo);
                }

                state.CurrentRiderPlayerId = string.Empty;
                state.ActiveLockpickerPlayerId = string.Empty;
                state.ActiveLockpickerName = string.Empty;
                state.SpeedMps = 0f;
                state.RollDegrees = 0f;
                state.SteerAngleDegrees = 0f;
                state.PoliceImpoundProgress = 0f;
                state.InspectingCopNetId = -1;

                _storedBikes[state.NetId] = state;
                if (markDirty) MarkSaveDirty();
                return;
            }

            _storedBikes.Remove(state.NetId);
            UpsertBikeFromState(state);
        }

        public bool TryStoreBikeWithAnton(uint netId, out WorldBikeState? storedState)
        {
            storedState = null;
            if (!_liveBikes.TryGetValue(netId, out var inst))
                return false;
            if (inst.State.IsBeingRidden)
                return false;

            var st = inst.State;
            st.IsStoredWithAnton = true;
            StoreOrUpsertState(st, markDirty: true);
            storedState = st;
            return true;
        }

        public WorldBikeInstance? RetrieveStoredBikeFromAnton(
            uint netId,
            Vec3 spawnPos,
            float yawDeg,
            float currentGameHours)
        {
            if (!_storedBikes.TryGetValue(netId, out var state))
                return null;

            _storedBikes.Remove(netId);
            state.IsStoredWithAnton = false;
            state.Position = spawnPos;
            state.YawDegrees = yawDeg;
            state.RollDegrees = 0f;
            state.SpeedMps = 0f;
            state.SteerAngleDegrees = 0f;
            state.CurrentRiderPlayerId = string.Empty;
            state.ActiveLockpickerPlayerId = string.Empty;
            state.ActiveLockpickerName = string.Empty;
            state.PoliceImpoundProgress = 0f;
            state.InspectingCopNetId = -1;
            state.LastTouchedGameTime = currentGameHours;

            var inst = UpsertBikeFromState(state);
            MarkSaveDirty();
            return inst;
        }

        public bool TryGetAnyBikeState(uint netId, out WorldBikeState state)
        {
            if (_liveBikes.TryGetValue(netId, out var live))
            {
                state = live.State;
                return true;
            }
            if (_storedBikes.TryGetValue(netId, out var stored))
            {
                state = stored;
                return true;
            }
            state = null!;
            return false;
        }

        public WorldBikeInstance UpsertBikeFromState(WorldBikeState state)
        {
            _storedBikes.Remove(state.NetId);

            if (_liveBikes.TryGetValue(state.NetId, out var existing))
            {
                if (existing.RootGo == null)
                {
                    _liveBikes.Remove(state.NetId);
                    if (existing.PhysicsCollider != null)
                        _colliderPtrToBike.Remove(existing.PhysicsCollider.Pointer);
                    return CreateWorldBikeInstance(state);
                }

                bool modelChanged = existing.State.Stats.Quality != state.Stats.Quality ||
                                    existing.State.Stats.ModelArchetype != state.Stats.ModelArchetype;
                existing.State = state;
                if (modelChanged)
                {
                    RemoveBike(state.NetId);
                    return CreateWorldBikeInstance(state);
                }

                if (existing.Rig != null && existing.Rig.HasArticulatedRig)
                {
                    byte skinIdx = (byte)Math.Clamp((int)state.SkinIndex, 0, 3);
                    existing.Rig.ApplySkinMaterial(_glbLoader.GetOrLoadSkinMaterial(state.Stats.Quality, skinIdx));
                }
                else
                {
                    ApplyPaint(existing, state.PaintRgba);
                }
                existing.NetTargetPos = new Vector3(state.Position.X, state.Position.Y, state.Position.Z);
                existing.NetTargetYaw = state.YawDegrees;
                existing.NetTargetRoll = state.RollDegrees;
                existing.NetTargetSpeed = state.SpeedMps;
                existing.NetTargetSteer = state.SteerAngleDegrees;

                if (!state.IsBeingRidden && existing.RootGo != null)
                {
                    existing.RootGo.transform.position = existing.NetTargetPos;
                    existing.RootGo.transform.rotation = Quaternion.Euler(0f, state.YawDegrees, 0f);
                }

                if (existing.PhysicsCollider != null)
                    existing.PhysicsCollider.enabled = !state.IsBeingRidden;

                return existing;
            }

            return CreateWorldBikeInstance(state);
        }

        public bool RemoveBike(uint netId)
        {
            bool removed = false;
            if (_liveBikes.TryGetValue(netId, out var inst))
            {
                _liveBikes.Remove(netId);
                if (inst.PhysicsCollider != null)
                    _colliderPtrToBike.Remove(inst.PhysicsCollider.Pointer);
                if (inst.RootGo != null)
                    UnityEngine.Object.Destroy(inst.RootGo);
                removed = true;
            }

            if (_storedBikes.Remove(netId))
                removed = true;

            if (removed)
                MarkSaveDirty();

            return removed;
        }

        public void ApplyFullWorldSnapshot(bool unlocked, List<WorldBikeState> bikes)
        {
            FreeRoamBikesUnlocked = unlocked;
            var keepIds = new HashSet<uint>();
            for (int i = 0; i < bikes.Count; i++)
            {
                keepIds.Add(bikes[i].NetId);
                StoreOrUpsertState(bikes[i], markDirty: false);
            }

            var toDelete = new List<uint>();
            foreach (var id in _liveBikes.Keys)
            {
                if (!keepIds.Contains(id))
                    toDelete.Add(id);
            }
            foreach (var id in _storedBikes.Keys)
            {
                if (!keepIds.Contains(id))
                    toDelete.Add(id);
            }
            for (int i = 0; i < toDelete.Count; i++)
                RemoveBike(toDelete[i]);
        }

        public void CollectAllStatesNonAlloc(List<WorldBikeState> destination)
        {
            destination.Clear();
            foreach (var inst in _liveBikes.Values)
                destination.Add(inst.State);
            foreach (var st in _storedBikes.Values)
                destination.Add(st);
        }

        public List<WorldBikeState> CollectAllStates()
        {
            CollectAllStatesNonAlloc(_stateScratch);
            return new List<WorldBikeState>(_stateScratch);
        }

        public void SetUnlockedFromNetwork(bool unlocked)
        {
            FreeRoamBikesUnlocked = unlocked;
        }

        public void MarkSaveDirty() => _saveDirty = true;

        public void TickAutoSave(bool isAuthority)
        {
            if (!isAuthority || !_saveLoaded || !_saveDirty)
                return;

            if (Time.unscaledTime >= _nextAutoSaveTime)
            {
                _nextAutoSaveTime = Time.unscaledTime + 15f;
                FlushSaveIfDirty(sync: false);
            }
        }

        public void FlushSaveIfDirty(bool sync = false)
        {
            if (!_saveLoaded || !_saveDirty || string.IsNullOrEmpty(_activeSavePath))
                return;

            var data = new BikeWorldSaveData
            {
                WorldKey = _activeWorldKey,
                FreeRoamBikesUnlocked = FreeRoamBikesUnlocked,
                NextBikeNetId = _nextBikeNetId,
                SpotRespawnReadyGameTime = new Dictionary<string, float>(_spotCooldownUntil, StringComparer.Ordinal),
                Bikes = CollectAllStates()
            };

            string json = BikeSaveSerializer.Serialize(data);
            string targetPath = _activeSavePath;
            _saveDirty = false;
            _nextAutoSaveTime = Time.unscaledTime + 15f;

            if (sync)
            {
                WriteSaveJsonAtomically(targetPath, json);
            }
            else
            {
                Task.Run(() => WriteSaveJsonAtomically(targetPath, json));
            }
        }

        private void WriteSaveJsonAtomically(string path, string json)
        {
            lock (_saveWriteLock)
            {
                try
                {
                    string? dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);

                    string tmp = path + ".tmp";
                    File.WriteAllText(tmp, json, Encoding.UTF8);
                    File.Move(tmp, path, overwrite: true);
                }
                catch (Exception ex)
                {
                    BikePlugin.LogSource.LogWarning($"[Save] Atomic write failed for '{path}': {ex.Message}");
                }
            }
        }

        public WorldBikeInstance? FindNearestBike(Vec3 pos, float maxRadius, Predicate<WorldBikeState>? predicate = null)
        {
            WorldBikeInstance? best = null;
            float bestDist = maxRadius;
            foreach (var inst in _liveBikes.Values)
            {
                if (predicate != null && !predicate(inst.State))
                    continue;
                float d = pos.HorizontalDistanceTo(inst.State.Position);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = inst;
                }
            }
            return best;
        }

        /// <summary>
        /// Strict crosshair-aim lookup using verified unstripped Physics.RaycastNonAlloc (0 allocs/frame!)
        /// with O(N) sqr-distance pre-check and O(1) collider-pointer lookup table.
        /// Returns the bicycle ONLY if the player's crosshair is aimed at its fitted collider with no solid wall obstructing it.
        /// </summary>
        public WorldBikeInstance? FindCrosshairAimedBike(
            Camera? cam,
            float maxDistance = 3.6f,
            Predicate<WorldBikeState>? predicate = null)
        {
            if (cam == null || _liveBikes.Count == 0)
                return null;

            Transform camTf = cam.transform;
            Vector3 origin = camTf.position;

            // Fast O(N) sqr-distance pre-check: skip ALL physics raycasts when no live bike is nearby!
            float nearRadius = maxDistance + 2.2f;
            float nearRadiusSq = nearRadius * nearRadius;
            bool anyBikeClose = false;
            foreach (var inst in _liveBikes.Values)
            {
                var bp = inst.State.Position;
                float dx = bp.X - origin.x;
                float dy = bp.Y - origin.y;
                float dz = bp.Z - origin.z;
                if (dx * dx + dy * dy + dz * dz <= nearRadiusSq)
                {
                    anyBikeClose = true;
                    break;
                }
            }
            if (!anyBikeClose)
                return null;

            Vector3 forward = camTf.forward;
            Vector3 right = camTf.right;
            Vector3 up = camTf.up;
            var pm = PlayerManager.Instance;
            Transform? playerTf = (pm != null && pm.Controller != null) ? pm.Controller.transform : null;

            // 1. Exact center crosshair ray first (also determines nearest solid wall distance)
            var direct = CastSingleRayForBike(origin, forward, maxDistance, playerTf, predicate, out float centerWallDist);
            if (direct != null)
                return direct;

            // 2. Tiny 4-point crosshair tolerance (~0.07 rad) using pre-allocated buffer (zero per-frame array alloc)
            const float spread = 0.032f;
            _crosshairDirsScratch[0] = (forward + up * spread).normalized;
            _crosshairDirsScratch[1] = (forward - up * spread).normalized;
            _crosshairDirsScratch[2] = (forward + right * spread).normalized;
            _crosshairDirsScratch[3] = (forward - right * spread).normalized;

            float sideMaxDist = Mathf.Min(maxDistance, centerWallDist + 0.12f);
            for (int i = 0; i < 4; i++)
            {
                var hitBike = CastSingleRayForBike(origin, _crosshairDirsScratch[i], sideMaxDist, playerTf, predicate, out _);
                if (hitBike != null)
                    return hitBike;
            }

            return null;
        }

        private WorldBikeInstance? CastSingleRayForBike(
            Vector3 origin,
            Vector3 direction,
            float maxDistance,
            Transform? playerTf,
            Predicate<WorldBikeState>? predicate,
            out float nearestWallDist)
        {
            nearestWallDist = maxDistance;
            int hitCount = Physics.RaycastNonAlloc(
                origin, direction, _raycastHitBuffer, maxDistance,
                Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
            if (hitCount <= 0)
                return null;

            int clampedCount = Math.Min(hitCount, _raycastHitBuffer.Length);
            WorldBikeInstance? bestBike = null;
            float bestBikeDist = maxDistance + 1f;

            for (int i = 0; i < clampedCount; i++)
            {
                var hit = _raycastHitBuffer[i];
                var col = hit.collider;
                if (col == null || col.isTrigger) continue;

                float d = hit.distance;
                if (_colliderPtrToBike.TryGetValue(col.Pointer, out var bike))
                {
                    if ((predicate == null || predicate(bike.State)) && d < bestBikeDist)
                    {
                        bestBikeDist = d;
                        bestBike = bike;
                    }
                    continue;
                }

                if (playerTf != null && col.transform.IsChildOf(playerTf))
                    continue;

                if (d < nearestWallDist)
                {
                    nearestWallDist = d;
                }
            }

            if (bestBike != null && bestBikeDist <= nearestWallDist + 0.15f)
                return bestBike;

            return null;
        }

        public BikeSpawnSpot? FindSpotByVanillaBike(HBT_QPM_Bike vanillaBike)
        {
            if (vanillaBike == null) return null;
            for (int i = 0; i < _spots.Count; i++)
            {
                var c = _spots[i].VanillaBikeComponent;
                if (c != null && c.Pointer == vanillaBike.Pointer)
                    return _spots[i];
            }
            return null;
        }

        private WorldBikeInstance CreateWorldBikeInstance(WorldBikeState state)
        {
            var root = new GameObject($"HoboBike_{state.NetId}");
            if (_containerRoot != null)
                root.transform.SetParent(_containerRoot.transform, false);

            var pos = new Vector3(state.Position.X, state.Position.Y, state.Position.Z);
            root.transform.position = pos;
            root.transform.rotation = Quaternion.Euler(0f, state.YawDegrees, 0f);

            GameObject? visualGo = _glbLoader.InstantiateTierVisual(state.Stats.Quality, root.transform);
            ArticulatedBikeRig? rig = null;

            if (visualGo != null)
            {
                rig = ArticulatedBikeRig.Bind(visualGo.transform, state.Stats.Quality);
                byte skinIdx = (byte)Math.Clamp((int)state.SkinIndex, 0, 3);
                rig.ApplySkinMaterial(_glbLoader.GetOrLoadSkinMaterial(state.Stats.Quality, skinIdx));
                if (!state.IsBeingRidden)
                    rig.ResetToParkedPose();
            }
            else
            {
                var template = state.Stats.ModelArchetype == BikeModelArchetype.Luxury ? _luxuryTemplate : _normalTemplate;
                if (template != null)
                {
                    visualGo = UnityEngine.Object.Instantiate(template, root.transform);
                    visualGo.name = "Visual";
                    visualGo.SetActive(true);
                    visualGo.transform.localPosition = Vector3.zero;
                    visualGo.transform.localRotation = Quaternion.identity;
                }
                else
                {
                    visualGo = BuildFallbackProceduralBikeVisual(root.transform);
                }
            }

            // Detect separable handlebar / wheel sub-transforms (prefer exact ArticulatedBikeRig pivots)
            Transform? handlebar = rig?.SteeringPivot ?? FindChildByKeyword(visualGo.transform, "handle", "steer", "fork", "riditk");
            Transform? frontWheel = rig?.FrontWheelPivot ?? FindChildByKeyword(visualGo.transform, "frontwheel", "wheel_f", "predni");
            Transform? rearWheel = rig?.RearWheelPivot ?? FindChildByKeyword(visualGo.transform, "rearwheel", "backwheel", "wheel_r", "zadni");

            var renderers = visualGo.GetComponentsInChildren<Renderer>(true);
            var arr = new Renderer[renderers.Length];
            for (int i = 0; i < renderers.Length; i++)
                arr[i] = renderers[i];

            // Fit a solid BoxCollider tightly around the actual 3D bike mesh so:
            // (a) Players on foot collide physically with parked bikes (no walking through parked bikes!)
            // (b) Crosshair raycasts accurately detect when aiming at the bicycle!
            var hitboxGo = new GameObject("BikeHitbox");
            hitboxGo.layer = 0; // Default layer (solid + raycastable)
            hitboxGo.transform.SetParent(root.transform, false);
            var boxCol = hitboxGo.AddComponent<BoxCollider>();
            FitColliderToVisuals(root.transform, visualGo, boxCol);
            boxCol.isTrigger = false;
            boxCol.enabled = !state.IsBeingRidden;

            var inst = new WorldBikeInstance
            {
                State = state,
                RootGo = root,
                VisualRoot = visualGo.transform,
                Rig = rig,
                HandlebarPivot = handlebar,
                FrontWheel = frontWheel,
                RearWheel = rearWheel,
                PhysicsCollider = boxCol,
                Renderers = arr,
                BaseVisualLocalPos = visualGo.transform.localPosition,
                BaseVisualLocalRot = visualGo.transform.localRotation,
                NetTargetPos = pos,
                NetTargetYaw = state.YawDegrees,
                NetTargetRoll = state.RollDegrees
            };

            if (rig == null || !rig.HasArticulatedRig)
                ApplyPaint(inst, state.PaintRgba);
            _liveBikes[state.NetId] = inst;
            _colliderPtrToBike[boxCol.Pointer] = inst;
            return inst;
        }

        private static void FitColliderToVisuals(Transform rootTf, GameObject visualGo, BoxCollider box)
        {
            try
            {
                var filters = visualGo.GetComponentsInChildren<MeshFilter>(true);
                bool hasBounds = false;
                Vector3 min = Vector3.zero;
                Vector3 max = Vector3.zero;

                for (int i = 0; i < filters.Length; i++)
                {
                    var mf = filters[i];
                    if (mf == null || mf.sharedMesh == null) continue;
                    var b = mf.sharedMesh.bounds;
                    Vector3 c = b.center;
                    Vector3 e = b.extents;

                    for (int sx = -1; sx <= 1; sx += 2)
                    for (int sy = -1; sy <= 1; sy += 2)
                    for (int sz = -1; sz <= 1; sz += 2)
                    {
                        Vector3 worldPt = mf.transform.TransformPoint(new Vector3(c.x + sx * e.x, c.y + sy * e.y, c.z + sz * e.z));
                        Vector3 localPt = rootTf.InverseTransformPoint(worldPt);
                        if (!hasBounds)
                        {
                            min = max = localPt;
                            hasBounds = true;
                        }
                        else
                        {
                            min = Vector3.Min(min, localPt);
                            max = Vector3.Max(max, localPt);
                        }
                    }
                }

                if (hasBounds)
                {
                    Vector3 size = max - min;
                    Vector3 center = (min + max) * 0.5f;
                    // Clamp to sensible physical bicycle hull at 1.30x world scale
                    size.x = Mathf.Clamp(size.x, 0.48f, 2.40f);
                    size.y = Mathf.Clamp(size.y, 0.90f, 1.75f);
                    size.z = Mathf.Clamp(size.z, 0.48f, 2.40f);
                    box.center = center;
                    box.size = size;
                    return;
                }
            }
            catch { }

            box.center = new Vector3(0f, 0.56f, 0f);
            box.size = new Vector3(0.55f, 1.05f, 1.75f);
        }

        /// <summary>
        /// Safely extracts ONLY pure MeshFilter + MeshRenderer geometry from a vanilla HBT_QPM_Bike
        /// without Instantiate/Destroy-ing live quest scripts (zero side effects on vanilla quest props!).
        /// Returns null if the inactive prop has no attached MeshFilter so the detailed 3D bicycle builder takes over.
        /// </summary>
        private GameObject? ExtractPureVisualTemplate(GameObject sourceGo, string name)
        {
            try
            {
                var filters = sourceGo.GetComponentsInChildren<MeshFilter>(true);
                int copied = 0;

                var root = new GameObject($"HoboBike_{name}");
                UnityEngine.Object.DontDestroyOnLoad(root);
                root.SetActive(false);

                for (int i = 0; i < filters.Length; i++)
                {
                    var mf = filters[i];
                    if (mf == null || mf.sharedMesh == null) continue;
                    var mr = mf.GetComponent<MeshRenderer>();
                    if (mr == null) continue;

                    var part = new GameObject($"Mesh_{copied}_{mf.gameObject.name}");
                    part.transform.SetParent(root.transform, false);
                    part.transform.localPosition = sourceGo.transform.InverseTransformPoint(mf.transform.position);
                    part.transform.localRotation = Quaternion.Inverse(sourceGo.transform.rotation) * mf.transform.rotation;
                    part.transform.localScale = mf.transform.lossyScale;

                    var dstMf = part.AddComponent<MeshFilter>();
                    dstMf.sharedMesh = mf.sharedMesh;
                    var dstMr = part.AddComponent<MeshRenderer>();
                    dstMr.sharedMaterials = mr.sharedMaterials;
                    copied++;
                }

                if (copied > 0)
                {
                    BikePlugin.LogSource.LogInfo($"[Spawner] Extracted {copied} pure vanilla mesh part(s) for {name}.");
                    return root;
                }

                UnityEngine.Object.Destroy(root);
                BikePlugin.LogSource.LogInfo($"[Spawner] Vanilla prop {sourceGo.name} had 0 preloaded meshes; using detailed 3D procedural bicycle model for {name}.");
                return null;
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogWarning($"[Spawner] ExtractPureVisualTemplate({name}) warning: {ex.Message}");
                return null;
            }
        }

        private static void ApplyPaint(WorldBikeInstance inst, uint rgba)
        {
            var c = UnpackRgba(rgba);
            var mpb = new MaterialPropertyBlock();
            for (int i = 0; i < inst.Renderers.Length; i++)
            {
                var r = inst.Renderers[i];
                if (r == null) continue;
                try
                {
                    r.GetPropertyBlock(mpb);
                    // Blend gently with white so metallic highlights and dark tires keep natural contrast
                    var tint = Color.Lerp(Color.white, c, 0.72f);
                    mpb.SetColor(BaseColorId, tint);
                    mpb.SetColor(ColorId, tint);
                    r.SetPropertyBlock(mpb);
                }
                catch { }
            }
        }

        public static Color UnpackRgba(uint rgba)
        {
            float r = ((rgba >> 24) & 0xFF) / 255f;
            float g = ((rgba >> 16) & 0xFF) / 255f;
            float b = ((rgba >> 8) & 0xFF) / 255f;
            float a = (rgba & 0xFF) / 255f;
            return new Color(r, g, b, a);
        }

        private static Transform? FindChildByKeyword(Transform root, params string[] keywords)
        {
            var all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                string n = all[i].name.ToLowerInvariant();
                for (int k = 0; k < keywords.Length; k++)
                {
                    if (n.Contains(keywords[k]))
                        return all[i];
                }
            }
            return null;
        }

        /// <summary>
        /// Clean multi-part 3D bicycle model (front/rear wheels with tires & hubs, diamond frame tubes,
        /// steering front fork & handlebars, saddle, pedals) with separable FrontWheel, RearWheel, and Handlebar nodes.
        /// </summary>
        private static GameObject BuildFallbackProceduralBikeVisual(Transform parent)
        {
            var root = new GameObject("ProceduralBicycle");
            root.transform.SetParent(parent, false);

            var frameMat = CreateBasicMat(new Color(0.75f, 0.75f, 0.78f, 1f));
            var tireMat = CreateBasicMat(new Color(0.10f, 0.10f, 0.11f, 1f));
            var seatMat = CreateBasicMat(new Color(0.16f, 0.13f, 0.12f, 1f));

            // Rear Wheel (spin pivot)
            var rearWheel = new GameObject("RearWheel");
            rearWheel.transform.SetParent(root.transform, false);
            rearWheel.transform.localPosition = new Vector3(0f, 0.34f, -0.56f);
            AddPrim("RearTire", rearWheel.transform, PrimitiveType.Cylinder, Vector3.zero, Quaternion.Euler(0f, 0f, 90f), new Vector3(0.66f, 0.042f, 0.66f), tireMat);
            AddPrim("RearSpokeA", rearWheel.transform, PrimitiveType.Cube, Vector3.zero, Quaternion.identity, new Vector3(0.055f, 0.56f, 0.03f), frameMat);
            AddPrim("RearSpokeB", rearWheel.transform, PrimitiveType.Cube, Vector3.zero, Quaternion.Euler(90f, 0f, 0f), new Vector3(0.055f, 0.56f, 0.03f), frameMat);

            // Handlebar / Front Fork Pivot
            var handlebar = new GameObject("Handlebar");
            handlebar.transform.SetParent(root.transform, false);
            handlebar.transform.localPosition = new Vector3(0f, 0.86f, 0.44f);
            AddPrim("ForkTube", handlebar.transform, PrimitiveType.Cylinder, new Vector3(0f, -0.26f, 0.06f), Quaternion.Euler(14f, 0f, 0f), new Vector3(0.045f, 0.28f, 0.045f), frameMat);
            AddPrim("CrossBar", handlebar.transform, PrimitiveType.Cylinder, new Vector3(0f, 0.14f, -0.02f), Quaternion.Euler(0f, 0f, 90f), new Vector3(0.034f, 0.30f, 0.034f), tireMat);

            // Front Wheel under fork
            var frontWheel = new GameObject("FrontWheel");
            frontWheel.transform.SetParent(handlebar.transform, false);
            frontWheel.transform.localPosition = new Vector3(0f, -0.52f, 0.12f);
            AddPrim("FrontTire", frontWheel.transform, PrimitiveType.Cylinder, Vector3.zero, Quaternion.Euler(0f, 0f, 90f), new Vector3(0.66f, 0.042f, 0.66f), tireMat);
            AddPrim("FrontSpokeA", frontWheel.transform, PrimitiveType.Cube, Vector3.zero, Quaternion.identity, new Vector3(0.055f, 0.56f, 0.03f), frameMat);
            AddPrim("FrontSpokeB", frontWheel.transform, PrimitiveType.Cube, Vector3.zero, Quaternion.Euler(90f, 0f, 0f), new Vector3(0.055f, 0.56f, 0.03f), frameMat);

            // Diamond Frame Tubes
            AddPrim("TopTube", root.transform, PrimitiveType.Cylinder, new Vector3(0f, 0.80f, 0.06f), Quaternion.Euler(86f, 0f, 0f), new Vector3(0.042f, 0.36f, 0.042f), frameMat);
            AddPrim("DownTube", root.transform, PrimitiveType.Cylinder, new Vector3(0f, 0.58f, 0.14f), Quaternion.Euler(46f, 0f, 0f), new Vector3(0.046f, 0.38f, 0.046f), frameMat);
            AddPrim("SeatTube", root.transform, PrimitiveType.Cylinder, new Vector3(0f, 0.64f, -0.22f), Quaternion.Euler(-16f, 0f, 0f), new Vector3(0.044f, 0.32f, 0.044f), frameMat);
            AddPrim("ChainStay", root.transform, PrimitiveType.Cylinder, new Vector3(0f, 0.36f, -0.36f), Quaternion.Euler(90f, 0f, 0f), new Vector3(0.032f, 0.22f, 0.032f), frameMat);
            AddPrim("SeatStay", root.transform, PrimitiveType.Cylinder, new Vector3(0f, 0.58f, -0.40f), Quaternion.Euler(36f, 0f, 0f), new Vector3(0.028f, 0.28f, 0.028f), frameMat);

            // Saddle & Crank
            AddPrim("Saddle", root.transform, PrimitiveType.Cube, new Vector3(0f, 0.96f, -0.27f), Quaternion.identity, new Vector3(0.14f, 0.06f, 0.26f), seatMat);
            AddPrim("CrankHub", root.transform, PrimitiveType.Cylinder, new Vector3(0f, 0.35f, -0.14f), Quaternion.Euler(0f, 0f, 90f), new Vector3(0.15f, 0.05f, 0.15f), tireMat);

            return root;

            static Material CreateBasicMat(Color c)
            {
                var sh = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard") ?? Shader.Find("Sprites/Default");
                var m = new Material(sh);
                m.color = c;
                if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
                return m;
            }

            static void AddPrim(string n, Transform p, PrimitiveType t, Vector3 pos, Quaternion rot, Vector3 scale, Material mat)
            {
                var g = GameObject.CreatePrimitive(t);
                g.name = n;
                var col = g.GetComponent<Collider>();
                if (col != null) UnityEngine.Object.Destroy(col);
                g.transform.SetParent(p, false);
                g.transform.localPosition = pos;
                g.transform.localRotation = rot;
                g.transform.localScale = scale;
                var r = g.GetComponent<Renderer>();
                if (r != null) r.sharedMaterial = mat;
            }
        }

        private static bool IsVanillaBikeActiveAtSpot(BikeSpawnSpot spot)
        {
            var bike = spot.VanillaBikeComponent;
            if (bike == null || bike.gameObject == null) return false;
            if (!bike.gameObject.activeInHierarchy) return false;
            var parentProp = bike.parent;
            return parentProp == null || (parentProp.IsActive() && (parentProp.ActiveMask & (1 << bike.bitMaskPosition)) != 0);
        }

        private static bool IsLuxuryVanillaBike(string title, string propKey, int price, int luxuryThreshold, int lockLevel)
        {
            string combined = $"{title} {propKey}".ToLowerInvariant();
            if (combined.Contains("豪华") || combined.Contains("奢华") || combined.Contains("高级") ||
                combined.Contains("lux") || combined.Contains("expens") || combined.Contains("drah") ||
                combined.Contains("sport") || combined.Contains("premium"))
                return true;

            return price >= luxuryThreshold || lockLevel >= 2;
        }

        private static string ResolveWorldKey()
        {
            try
            {
                var ugm = UniversalGameManager.Instance;
                var world = ugm != null ? ugm.CurrentWorld : null;
                var data = world != null ? world.Data : null;
                if (data != null)
                {
                    string wid = data.WorldId.ToString();
                    if (!string.IsNullOrWhiteSpace(wid) && wid != Guid.Empty.ToString())
                        return wid;
                    if (!string.IsNullOrWhiteSpace(data.WorldName))
                        return $"name_{data.WorldName}";
                }
            }
            catch { }
            return "world_default";
        }
    }
}
