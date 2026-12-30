using System;
using System.Collections.Generic;
using Game;
using HoboBike.Core;
using UI;
using UnityEngine;

namespace HoboBike.GameBridge
{
    /// <summary>
    /// Connects Anton's (Specific_Anton) conversation state, reputation, cash transactions,
    /// and nearby parked bike lookup to AntonServiceCalculator.
    /// </summary>
    public sealed class AntonBridge
    {
        public const float AntonServiceRadius = 15.0f;

        public static bool IsTalkingToAnton()
        {
            try
            {
                var guiConv = UIManager.Instance?.GUIManager?.GUIConversation;
                if (guiConv != null && guiConv.gameObject.activeInHierarchy)
                {
                    return guiConv.myArchetype == NPCAttributes.Archetype.Specific_Anton;
                }
            }
            catch { }

            return BikeGameHooks.ConversationActive &&
                   BikeGameHooks.ActiveConversationArchetypeId == (int)NPCAttributes.Archetype.Specific_Anton;
        }

        public static int GetAntonReputation()
        {
            try
            {
                if (Character.GetReputation(NPCAttributes.Archetype.Specific_Anton, out int rep))
                    return rep;
            }
            catch { }
            return 0;
        }

        public static int GetPlayerCash()
        {
            try
            {
                var ch = Character.Instance;
                if (ch != null)
                    return Mathf.Max(0, ch.cash);
            }
            catch { }
            return 0;
        }

        public static bool TryChangePlayerCash(int delta)
        {
            if (delta == 0) return true;
            try
            {
                var ch = Character.Instance;
                if (ch == null) return false;
                if (delta < 0 && ch.cash < -delta)
                    return false;

                ch.cash = Mathf.Max(0, ch.cash + delta);
                try { HUDManager.Instance?.HudMainManager?.OnSetCash(ch.cash); } catch { }
                try { HUDManager.Instance?.NotifManager?.ChangeCash(delta); } catch { }
                return true;
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogError($"[Anton] Cash change ({delta}) failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Finds the player's closest parked bike within 15m of their conversation spot with Anton
        /// (prioritizes an unlaundered illegal bike ready to launder/fence, then falls back to their owned laundered bike for repair).
        /// </summary>
        public static WorldBikeInstance? FindNearbyServiceBike(
            IReadOnlyDictionary<uint, WorldBikeInstance> liveBikes,
            Vec3 playerPos,
            string localPlayerId)
        {
            WorldBikeInstance? bestIllegal = null;
            float bestIllegalDist = AntonServiceRadius;
            WorldBikeInstance? bestOwned = null;
            float bestOwnedDist = AntonServiceRadius;

            foreach (var inst in liveBikes.Values)
            {
                var st = inst.State;
                if (st.IsBeingRidden || st.LegalStatus == BikeLegalStatus.StreetLocked)
                    continue;

                float d = playerPos.HorizontalDistanceTo(st.Position);
                if (d > AntonServiceRadius)
                    continue;

                if (st.LegalStatus == BikeLegalStatus.StolenIllegal && d < bestIllegalDist)
                {
                    bestIllegalDist = d;
                    bestIllegal = inst;
                }
                else if (st.IsLaundered &&
                         string.Equals(st.OwnerPlayerId, localPlayerId, StringComparison.Ordinal) &&
                         d < bestOwnedDist)
                {
                    bestOwnedDist = d;
                    bestOwned = inst;
                }
            }

            return bestIllegal ?? bestOwned;
        }

        public static bool TryGrantVanillaQuestBikeItem(uint receiveItemId)
        {
            if (receiveItemId == 0)
                return false;

            try
            {
                var ch = Character.Instance;
                var item = ItemDatabase.GetItem(receiveItemId);
                if (ch == null || item == null)
                    return false;

                return ch.AddItemToInventory(item, wantAddWeight: true, wantHandlerForQuest: true);
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogWarning($"[Anton] Grant vanilla quest bike item {receiveItemId} failed: {ex.Message}");
                return false;
            }
        }

        public static int GetLocalSkillLevel(Skill.Type skillType)
        {
            try
            {
                var skill = Character.Instance?.GetSkill(skillType);
                if (skill != null)
                    return Mathf.Max(0, skill.ActualLvl);
            }
            catch { }
            return 0;
        }

        public static void AwardLockpickSkillExp(int lockStars)
        {
            try
            {
                var ch = Character.Instance;
                if (ch == null) return;
                int xp = lockStars switch
                {
                    1 => 15,
                    2 => 28,
                    3 => 48,
                    _ => 75
                };
                ch.GetSkill(Skill.Type.LockPicking)?.AddExp(xp, true);
                ch.GetSkill(Skill.Type.Stealing)?.AddExp(Mathf.Max(10, xp / 2), true);
            }
            catch { }
        }

        public static int GetBobbyPinCount()
        {
            try { return Character.Instance != null ? Character.Instance.GetCountPins() : 0; }
            catch { return 0; }
        }

        public static void ConsumeOneBobbyPin()
        {
            try { Character.Instance?.RemovePin(); } catch { }
        }

        /// <summary>
        /// Vanilla-aligned Grit/Willpower (毅力) direct force-unlock costs per lock difficulty star
        /// (vanilla goldenConfig: Easy=2, Medium=4, Hard=6, VeryHard=8 -> bicycle locks: 2 / 3 / 5 / 7).
        /// </summary>
        public static int GetRequiredGritForLockStars(int lockStars) => lockStars switch
        {
            1 => 2,
            2 => 3,
            3 => 5,
            _ => 7
        };

        public static int GetPlayerGrit()
        {
            try
            {
                var ch = Character.Instance;
                if (ch == null) return 0;
                if (ch.Grit != null)
                    return Mathf.Max(0, Mathf.FloorToInt(ch.Grit.GetValue() + 0.01f));
                return Mathf.Max(0, ch.actualGrit);
            }
            catch { return 0; }
        }

        public static bool TrySpendPlayerGrit(int cost)
        {
            if (cost <= 0) return true;
            try
            {
                var ch = Character.Instance;
                if (ch == null || ch.Grit == null) return false;
                int cur = Mathf.FloorToInt(ch.Grit.GetValue() + 0.01f);
                if (cur < cost) return false;
                ch.Grit.ChangeBaseValue(-cost, true, false);
                return true;
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogWarning($"[Grit] Spend ({cost}) warning: {ex.Message}");
                return false;
            }
        }
    }
}
