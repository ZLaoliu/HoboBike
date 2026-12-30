using System;
using System.Collections.Generic;

namespace HoboBike.Core
{
    /// <summary>
    /// Pure deterministic lifecycle rules for a player's multi-bike fleet (max 4 owned laundered bikes,
    /// max 3 custodied by Anton), unseen street theft of long-unused laundered bikes, and natural
    /// rotation / cap pruning of untouched wild locked bikes (BikeLegalStatus.StreetLocked).
    /// Zero UnityEngine dependencies.
    /// </summary>
    public static class FleetLifecycleRules
    {
        /// <summary>
        /// Safely initializes missing timestamps (<= 0f) on legacy saves using <paramref name="currentGameHours"/>
        /// so migrated bikes are neither immediately stolen nor instantaneously rotated on first load.
        /// Returns true if any bike was modified.
        /// </summary>
        public static bool EnsureLegacyTimestampsInitialized(
            IEnumerable<WorldBikeState>? allBikes,
            float currentGameHours)
        {
            if (allBikes == null || currentGameHours <= 0f)
                return false;

            bool changed = false;
            foreach (var b in allBikes)
            {
                if (b == null) continue;

                if (b.IsLaundered)
                {
                    if (b.LastTouchedGameTime <= 0f)
                    {
                        b.LastTouchedGameTime = currentGameHours;
                        changed = true;
                    }
                    if (b.LaunderedAtGameTime <= 0f)
                    {
                        b.LaunderedAtGameTime = b.LastTouchedGameTime > 0f ? b.LastTouchedGameTime : currentGameHours;
                        changed = true;
                    }
                }
                else if (b.LegalStatus == BikeLegalStatus.StreetLocked)
                {
                    if (b.SpawnedAtGameTime <= 0f)
                    {
                        b.SpawnedAtGameTime = b.LastTouchedGameTime > 0f ? b.LastTouchedGameTime : currentGameHours;
                        changed = true;
                    }
                }
            }

            return changed;
        }

        /// <summary>
        /// Returns all owned laundered bikes for <paramref name="ownerPlayerId"/> (both street-parked and
        /// Anton-stored), ordered deterministically by LaunderedAtGameTime ascending, then NetId ascending.
        /// </summary>
        public static List<WorldBikeState> GetOwnedLaunderedBikes(
            IEnumerable<WorldBikeState>? allBikes,
            string ownerPlayerId)
        {
            var owned = new List<WorldBikeState>();
            if (allBikes == null || string.IsNullOrEmpty(ownerPlayerId))
                return owned;

            foreach (var b in allBikes)
            {
                if (b != null && b.IsLaundered && string.Equals(b.OwnerPlayerId, ownerPlayerId, StringComparison.Ordinal))
                    owned.Add(b);
            }

            owned.Sort(CompareByLaunderedAgeAsc);
            return owned;
        }

        /// <summary>
        /// Counts how many owned laundered bikes belonging to <paramref name="ownerPlayerId"/> are currently
        /// custodied by Anton (IsStoredWithAnton == true).
        /// </summary>
        public static int CountStoredWithAnton(
            IEnumerable<WorldBikeState>? allBikes,
            string ownerPlayerId)
        {
            if (allBikes == null || string.IsNullOrEmpty(ownerPlayerId))
                return 0;

            int count = 0;
            foreach (var b in allBikes)
            {
                if (b != null && b.IsLaundered && b.IsStoredWithAnton &&
                    string.Equals(b.OwnerPlayerId, ownerPlayerId, StringComparison.Ordinal))
                {
                    count++;
                }
            }
            return count;
        }

        /// <summary>
        /// Evaluates whether <paramref name="ownerPlayerId"/> exceeds <paramref name="maxOwned"/> laundered
        /// bikes (counting BOTH street-parked and Anton-stored bikes) and returns the excess bikes to evict.
        ///
        /// Deterministic eviction priority (never evicts a bike currently being ridden):
        /// 1. Street-parked (!IsStoredWithAnton) bikes other than the single newest-laundered bike,
        ///    ordered by LaunderedAtGameTime ASC, then NetId ASC.
        ///    (Protects bikes locked inside Anton's custody whenever an older street bike can be stolen instead.)
        /// 2. Anton-stored (IsStoredWithAnton) bikes other than the single newest-laundered bike,
        ///    ordered by LaunderedAtGameTime ASC, then NetId ASC.
        ///    (Fallback only when all older bikes are stored in Anton's garage or currently being ridden.)
        /// 3. Last resort (e.g., maxOwned == 0): the newest-laundered bike itself if not currently ridden.
        /// </summary>
        public static List<WorldBikeState> FindOwnedBikesExceedingCap(
            IEnumerable<WorldBikeState>? allBikes,
            string ownerPlayerId,
            int maxOwned)
        {
            var result = new List<WorldBikeState>();
            if (allBikes == null || string.IsNullOrEmpty(ownerPlayerId))
                return result;

            int cap = Math.Max(0, maxOwned);
            var owned = GetOwnedLaunderedBikes(allBikes, ownerPlayerId);
            int excess = owned.Count - cap;
            if (excess <= 0)
                return result;

            // owned is sorted by (LaunderedAtGameTime ASC, NetId ASC), so owned[^1] is the newest-laundered bike
            uint newestNetId = owned[owned.Count - 1].NetId;

            var streetOlder = new List<WorldBikeState>();
            var storedOlder = new List<WorldBikeState>();
            WorldBikeState? newestCandidate = null;

            for (int i = 0; i < owned.Count; i++)
            {
                var b = owned[i];
                if (b.IsBeingRidden)
                    continue;

                if (b.NetId == newestNetId)
                {
                    newestCandidate = b;
                    continue;
                }

                if (b.IsStoredWithAnton)
                    storedOlder.Add(b);
                else
                    streetOlder.Add(b);
            }

            // Tier 1: oldest street-parked bikes first
            for (int i = 0; i < streetOlder.Count && result.Count < excess; i++)
                result.Add(streetOlder[i]);

            // Tier 2: fallback to oldest Anton-stored bikes only if all older street bikes are gone
            for (int i = 0; i < storedOlder.Count && result.Count < excess; i++)
                result.Add(storedOlder[i]);

            // Tier 3: last resort (e.g., cap == 0 or every other owned bike is currently ridden)
            if (result.Count < excess && newestCandidate != null)
                result.Add(newestCandidate);

            return result;
        }

        /// <summary>
        /// Finds street-parked laundered bikes left unused for at least <paramref name="unusedLimitHours"/>
        /// in-game hours so an unseen street thief steals them.
        /// Anton-stored bikes (IsStoredWithAnton), ridden bikes, and bikes currently being lockpicked are immune.
        /// Legacy laundered bikes with LastTouchedGameTime &lt;= 0f are safely initialized to
        /// <paramref name="currentGameHours"/> and spared on that tick.
        /// </summary>
        public static List<WorldBikeState> FindLongUnusedLaunderedBikes(
            IEnumerable<WorldBikeState>? allBikes,
            float currentGameHours,
            float unusedLimitHours)
        {
            var result = new List<WorldBikeState>();
            if (allBikes == null || unusedLimitHours <= 0f)
                return result;

            foreach (var b in allBikes)
            {
                if (b == null || !b.IsLaundered || b.IsStoredWithAnton || b.IsBeingRidden || b.IsBeingLockpicked)
                    continue;

                if (b.LastTouchedGameTime <= 0f)
                {
                    if (currentGameHours > 0f)
                        b.LastTouchedGameTime = currentGameHours;
                    continue;
                }

                float unusedHours = currentGameHours - b.LastTouchedGameTime;
                if (unusedHours >= unusedLimitHours)
                    result.Add(b);
            }

            result.Sort((a, b) =>
            {
                int cmp = a.LastTouchedGameTime.CompareTo(b.LastTouchedGameTime);
                return cmp != 0 ? cmp : a.NetId.CompareTo(b.NetId);
            });
            return result;
        }

        /// <summary>
        /// Finds untouched wild locked bikes (BikeLegalStatus.StreetLocked) to despawn for two duties:
        /// (a) Hard-cap excess pruning: when total wild count exceeds cfg.MaxActiveStreetBikes (12),
        ///     prunes the oldest eligible excess bikes so stale saves shrink smoothly back to &lt;= 12.
        /// (b) Natural rotation: any eligible wild bike with SpawnedAtGameTime &gt; 0 and
        ///     (currentGameHours - SpawnedAtGameTime) &gt;= cfg.WildBikeRotationHours is returned to despawn
        ///     so the spawner can rotate fresh bikes onto other spots.
        ///
        /// Eligibility: never despawns a bike currently being lockpicked, ridden, stored,
        /// or horizontally closer than cfg.WildBikeDespawnMinPlayerDist (35m) to any player.
        /// </summary>
        public static List<WorldBikeState> FindWildBikesToRotateOrPrune(
            IEnumerable<WorldBikeState>? allBikes,
            IReadOnlyList<Vec3>? playerPositions,
            float currentGameHours,
            BikeTuningConfig cfg)
        {
            var result = new List<WorldBikeState>();
            if (allBikes == null || cfg == null)
                return result;

            float minDist = MathF.Max(0f, cfg.WildBikeDespawnMinPlayerDist);
            int maxWild = Math.Max(0, cfg.MaxActiveStreetBikes);
            float rotationHours = cfg.WildBikeRotationHours;

            var allWild = new List<WorldBikeState>();
            var eligible = new List<WorldBikeState>();

            foreach (var b in allBikes)
            {
                if (b == null || b.LegalStatus != BikeLegalStatus.StreetLocked || b.IsStoredWithAnton)
                    continue;

                allWild.Add(b);

                if (b.IsBeingLockpicked || b.IsBeingRidden)
                    continue;

                if (IsWithinHorizontalDistanceOfAny(b.Position, playerPositions, minDist))
                    continue;

                eligible.Add(b);
            }

            if (eligible.Count == 0)
                return result;

            eligible.Sort(CompareWildByAgeAsc);

            var pickedIds = new HashSet<uint>();

            // (a) Hard-cap excess wild bikes (> MaxActiveStreetBikes, default 12)
            int excess = allWild.Count - maxWild;
            if (excess > 0)
            {
                for (int i = 0; i < eligible.Count && result.Count < excess; i++)
                {
                    var b = eligible[i];
                    if (pickedIds.Add(b.NetId))
                        result.Add(b);
                }
            }

            // (b) Natural rotation for untouched wild bikes older than WildBikeRotationHours
            if (rotationHours > 0f)
            {
                for (int i = 0; i < eligible.Count; i++)
                {
                    var b = eligible[i];
                    if (pickedIds.Contains(b.NetId))
                        continue;

                    if (b.SpawnedAtGameTime <= 0f)
                    {
                        // Initialize legacy wild bike timestamp cleanly so it begins its rotation window
                        if (currentGameHours > 0f)
                            b.SpawnedAtGameTime = currentGameHours;
                        continue;
                    }

                    if ((currentGameHours - b.SpawnedAtGameTime) >= rotationHours)
                    {
                        if (pickedIds.Add(b.NetId))
                            result.Add(b);
                    }
                }
            }

            return result;
        }

        private static bool IsWithinHorizontalDistanceOfAny(
            Vec3 pos,
            IReadOnlyList<Vec3>? playerPositions,
            float minDist)
        {
            if (playerPositions == null || playerPositions.Count == 0 || minDist <= 0f)
                return false;

            for (int i = 0; i < playerPositions.Count; i++)
            {
                if (pos.HorizontalDistanceTo(playerPositions[i]) < minDist)
                    return true;
            }
            return false;
        }

        private static int CompareByLaunderedAgeAsc(WorldBikeState a, WorldBikeState b)
        {
            int cmp = a.LaunderedAtGameTime.CompareTo(b.LaunderedAtGameTime);
            return cmp != 0 ? cmp : a.NetId.CompareTo(b.NetId);
        }

        private static int CompareWildByAgeAsc(WorldBikeState a, WorldBikeState b)
        {
            float ageA = a.SpawnedAtGameTime > 0f ? a.SpawnedAtGameTime : a.LastTouchedGameTime;
            float ageB = b.SpawnedAtGameTime > 0f ? b.SpawnedAtGameTime : b.LastTouchedGameTime;
            int cmp = ageA.CompareTo(ageB);
            return cmp != 0 ? cmp : a.NetId.CompareTo(b.NetId);
        }
    }
}
