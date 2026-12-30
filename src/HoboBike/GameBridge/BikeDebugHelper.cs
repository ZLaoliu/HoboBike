using System;
using Game;
using Game.AI;
using HoboBike.Core;
using UI;
using UnityEngine;

namespace HoboBike.GameBridge
{
    /// <summary>
    /// Temporary testing & QA helper utilities: locks all survival stats, grants Crowns / Anton rep /
    /// bobbypins / skills, locates & teleports to Anton (bringing nearby bike), and simulates events.
    /// </summary>
    public sealed class BikeDebugHelper
    {
        public bool LockAllStatsEnabled { get; set; }
        private float _nextLockTick;

        public void TickStatLock()
        {
            if (!LockAllStatsEnabled)
                return;

            if (Time.unscaledTime < _nextLockTick)
                return;
            _nextLockTick = Time.unscaledTime + 0.25f;

            RefillAllSurvivalStats();
        }

        public static void RefillAllSurvivalStats()
        {
            var ch = Character.Instance;
            if (ch == null) return;

            try
            {
                // Positive stats -> 100% (including Grit/Willpower!)
                SetParamToMax(ch.Health);
                SetParamToMax(ch.Food);
                SetParamToMax(ch.Morale);
                SetParamToMax(ch.Freshness);
                SetParamToMax(ch.Warm);
                SetParamToMax(ch.Stamina);
                SetParamToMax(ch.Grit);

                // Negative / risk stats -> 0%
                SetParamToZero(ch.Wet);
                SetParamToZero(ch.Alcohol);
                SetParamToZero(ch.Toxicity);
                SetParamToZero(ch.Illness);
                SetParamToZero(ch.Greatneed);
                SetParamToZero(ch.Smell);
            }
            catch { }
        }

        public static string AddCrowns(int amount)
        {
#if HOBOBIKE_EN
            if (AntonBridge.TryChangePlayerCash(amount))
                return $"Added +{amount} cr (Now {AntonBridge.GetPlayerCash()} cr)";
            return "Failed to modify crowns";
#else
            if (AntonBridge.TryChangePlayerCash(amount))
                return $"已获得 +{amount} cr（当前 {AntonBridge.GetPlayerCash()} cr）";
            return "修改克朗失败";
#endif
        }

        public static string ZeroCrowns()
        {
            int cur = AntonBridge.GetPlayerCash();
            if (cur > 0)
                AntonBridge.TryChangePlayerCash(-cur);
#if HOBOBIKE_EN
            return "Cash cleared to 0 cr (test shortfall extra jail time & Morale hit)";
#else
            return "已清零现金（用于测试罚款克朗不足触发加刑与士气打击）";
#endif
        }

        public static string AddAntonReputation(int delta)
        {
            try
            {
                Character.ChangeReputation(NPCAttributes.Archetype.Specific_Anton, delta);
                int now = AntonBridge.GetAntonReputation();
#if HOBOBIKE_EN
                return $"Anton Trust +{delta} (Now {now})";
#else
                return $"安东好感度 +{delta}（当前 {now}）";
#endif
            }
            catch (Exception ex)
            {
#if HOBOBIKE_EN
                return $"Failed to add Anton Trust: {ex.Message}";
#else
                return $"增加安东好感失败: {ex.Message}";
#endif
            }
        }

        public static string GiveBobbyPins(int count)
        {
            try
            {
                var ch = Character.Instance;
#if HOBOBIKE_EN
                if (ch == null) return "Character not ready";

                uint pinId = GUILockManager.BOBBYPIN_ITEMID;
                var item = ItemDatabase.GetItem(pinId);
                if (item == null) return $"Lockpick item not found (id={pinId})";

                int added = 0;
                for (int i = 0; i < count; i++)
                {
                    if (ch.AddItemToInventory(item, true, false))
                        added++;
                }
                return $"Added {added} Lockpicks (Total: {AntonBridge.GetBobbyPinCount()})";
#else
                if (ch == null) return "角色未就绪";

                uint pinId = GUILockManager.BOBBYPIN_ITEMID;
                var item = ItemDatabase.GetItem(pinId);
                if (item == null) return $"未找到发夹物品 (id={pinId})";

                int added = 0;
                for (int i = 0; i < count; i++)
                {
                    if (ch.AddItemToInventory(item, true, false))
                        added++;
                }
                return $"已添加 {added} 枚发夹/开锁器（当前共 {AntonBridge.GetBobbyPinCount()} 枚）";
#endif
            }
            catch (Exception ex)
            {
#if HOBOBIKE_EN
                return $"Failed to add Lockpicks: {ex.Message}";
#else
                return $"添加发夹失败: {ex.Message}";
#endif
            }
        }

        public static string BoostLockAndStealSkills(int addLevels)
        {
            try
            {
                var ch = Character.Instance;
#if HOBOBIKE_EN
                if (ch == null) return "Character not ready";
#else
                if (ch == null) return "角色未就绪";
#endif

                var lp = ch.GetSkill(Skill.Type.LockPicking);
                if (lp != null) lp.SetActualLvl(Mathf.Min(10, lp.ActualLvl + addLevels));
                var st = ch.GetSkill(Skill.Type.Stealing);
                if (st != null) st.SetActualLvl(Mathf.Min(10, st.ActualLvl + addLevels));

                int lpNow = lp != null ? lp.ActualLvl : 0;
                int stNow = st != null ? st.ActualLvl : 0;
#if HOBOBIKE_EN
                return $"Skills boosted: Lockpicking Lv.{lpNow} · Stealing Lv.{stNow}";
#else
                return $"技能已提升：撬锁 Lv.{lpNow} · 偷窃 Lv.{stNow}";
#endif
            }
            catch (Exception ex)
            {
#if HOBOBIKE_EN
                return $"Failed to boost skills: {ex.Message}";
#else
                return $"提升技能失败: {ex.Message}";
#endif
            }
        }

        public static bool TryFindAntonPosition(out Vector3 worldPos)
        {
            worldPos = Vector3.zero;
            const NPCAttributes.Archetype anton = NPCAttributes.Archetype.Specific_Anton;

            // 1. Live outdoor HoboBehavior array
            try
            {
                var hobos = AIManagerMaster.Instance?.Hobos;
                if (hobos != null)
                {
                    for (int i = 0; i < hobos.Length; i++)
                    {
                        var h = hobos[i];
                        if (h == null) continue;
                        if (h.Archetype() == anton)
                        {
                            worldPos = h.transform.position;
                            if (worldPos.sqrMagnitude > 1f) return true;
                        }
                    }
                }
            }
            catch { }

            // 2. Indoor buildings hosting Anton
            try
            {
                var insides = GameManager.Instance?.PropsManager?.allInsides;
                if (insides != null)
                {
                    for (int i = 0; i < insides.Length; i++)
                    {
                        var ins = insides[i];
                        if (ins?.Archetypes != null && ins.Archetypes.Contains(anton))
                        {
                            worldPos = ins.ActualPosition;
                            if (worldPos.sqrMagnitude > 1f) return true;
                        }
                    }
                }
            }
            catch { }

            // 3. OrganizerManager world X/Z fallback + ground raycast
            try
            {
                var org = OrganizerManager.Instance;
                if (org?.dictArchetypes_OrganizerItems != null &&
                    OrganizerManager.dictItems != null &&
                    org.dictArchetypes_OrganizerItems.ContainsKey(anton))
                {
                    string oid = org.dictArchetypes_OrganizerItems[anton];
                    if (!string.IsNullOrEmpty(oid) && OrganizerManager.dictItems.ContainsKey(oid))
                    {
                        var item = OrganizerManager.dictItems[oid];
                        if (item != null)
                        {
                            float y = 2f;
                            if (Physics.Raycast(new Vector3(item.posX, 80f, item.posY), Vector3.down, out var hit, 160f))
                                y = hit.point.y + 0.1f;
                            worldPos = new Vector3(item.posX, y, item.posY);
                            return true;
                        }
                    }
                }
            }
            catch { }

            return false;
        }

        public static bool TeleportPlayerAndBike(Vector3 targetPos, WorldBikeInstance? companionBike)
        {
            var pm = PlayerManager.Instance;
            if (pm?.Controller == null)
                return false;

            try
            {
                // If teleporting out of Prison (or any indoor MapLocation), cleanly reset PlayerManager.Location back to
                // outdoor NULL so subsequent police arrests ALWAYS fire MapLocation_Prison.OnEnter properly!
                if (pm.Location != MapLocation.Location.NULL)
                {
                    try
                    {
                        var ch = Character.Instance;
                        if (ch != null) ch.currentCrimeType = Character.CrimeType.None;
                        pm.TriggerCrimeBehavior(false);
                        pm.ChangeLocation(MapLocation.Location.NULL, false);
                    }
                    catch { }
                }

                Vector3 safePlayerPos = targetPos + new Vector3(2.2f, 0.25f, 2.2f);
                if (Physics.Raycast(new Vector3(safePlayerPos.x, safePlayerPos.y + 8f, safePlayerPos.z), Vector3.down, out var hit, 24f))
                    safePlayerPos.y = hit.point.y + 0.15f;

                var ctrlTf = pm.Controller.transform;
                var cc = pm.Controller.CharacterController;
                if (cc != null) cc.enabled = false;
                ctrlTf.position = safePlayerPos;
                if (cc != null) cc.enabled = true;

                if (companionBike != null && companionBike.RootGo != null)
                {
                    Vector3 bikePos = safePlayerPos + new Vector3(1.8f, 0f, -1.2f);
                    if (Physics.Raycast(new Vector3(bikePos.x, bikePos.y + 6f, bikePos.z), Vector3.down, out var bHit, 18f))
                        bikePos.y = bHit.point.y;

                    companionBike.RootGo.transform.position = bikePos;
                    companionBike.State.Position = new Vec3(bikePos.x, bikePos.y, bikePos.z);
                    companionBike.NetTargetPos = bikePos;
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void SetParamToMax(ParameterRange? param)
        {
            if (param == null) return;
            float max = param.GetMax();
            if (max <= 0.01f) max = 100f;
            float diff = max - param.GetValue();
            if (diff > 0.5f)
                param.ChangeBaseValue(diff, false, false);
        }

        private static void SetParamToZero(ParameterRange? param)
        {
            if (param == null) return;
            float cur = param.GetValue();
            if (cur > 0.5f)
                param.ChangeBaseValue(-cur, false, false);
        }
    }
}
