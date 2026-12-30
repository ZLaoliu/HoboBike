using System;
using System.Collections.Generic;
using System.Reflection;
using Core.Input;
using Core.Net;
using Game;
using HarmonyLib;
using HoboBike.Core;
using Invector.vCamera;
using Rewired;
using UI;
using UnityEngine;

namespace HoboBike.GameBridge
{
    /// <summary>
    /// Strictly IL2CPP-safe Harmony hooks (ONLY non-virtual methods, ZERO ref-object parameters, ZERO string-return prefixes!).
    /// Connects HoboBike cleanly to:
    /// - Vanilla HBT_QPM_Bike props & Anton quest completion
    /// - Anton's native dialogue list & speech box via GUIConversationReactionManager + ConversationActive.SelectOption
    /// - Passerby click-to-talk blocking during lockpicking / rename modal
    /// - Clean cursor visibility via MouseController + Rewired map blocking
    /// - Clean vFirstPersonCamera & CameraFollower takeover during bicycle riding
    /// </summary>
    public static class BikeGameHooks
    {
        public static volatile bool ModModalOpen;
        public static volatile bool BlockVanillaHotkeys;
        public static volatile bool ConversationActive;
        public static volatile bool LocalPlayerRidingBike;
        public static volatile bool EscapeRequestedByGame;
        public static float SuppressEscapeMenuUntil;
        public static volatile int ActiveConversationArchetypeId = (int)NPCAttributes.Archetype.UNDEFINED;
        public static vFirstPersonCamera? ActiveFirstPersonCamera;
        public static Action? OnRidingLateUpdateSlot;

        public static event Action<string, bool>? OnQuestCompleted;
        public static Func<HBT_QPM_Bike, bool>? InterceptVanillaBikeAction;
        public static Action<ITalkable?>? OnForcedConversationStarting;
        public static Action<UniversalP2PManager>? OnP2PManagerEnabling;
        public static Action<UniversalNetworkMessage>? OnCustomNetworkMessage;
        public static AntonConversationBridge? ActiveAntonDialogue;

        private static bool _rewiredKbBlocked;
        private static bool _rewiredMouseBlocked;
        private static float _lastRidingLateUpdateErrorAt;
        private static readonly List<ControllerMap> _disabledKbMaps = new();
        private static readonly List<ControllerMap> _disabledMouseMaps = new();
        private static Il2CppSystem.Collections.Generic.List<ControllerMap>? _mapScratch;

        public static void ApplyAll(Harmony harmony)
        {
            // 1. Proven-safe vanilla bike props & quest completion
            TryPatch(harmony, typeof(HBT_QPM_Bike), nameof(HBT_QPM_Bike.OnAction),
                prefix: nameof(Prefix_VanillaBikeOnAction));
            TryPatch(harmony, typeof(HBT_QuestManager), nameof(HBT_QuestManager.QuestFinal_MakeItDone),
                postfix: nameof(Postfix_QuestFinalMakeItDone));

            // 2. Block passerby click-to-talk during lockpicking / mod modals (non-virtual, void)
            TryPatch(harmony, typeof(GUIManager), nameof(GUIManager.CreateGUIConversation),
                prefix: nameof(Prefix_BlockCreateConversation));

            // 3. Native Anton dialogue injection (ALL non-virtual, zero ref params, zero string returns!)
            //    CRITICAL: Reset Anton dialogue state in StartConversation PREFIX (BEFORE vanilla calls ShowReaction
            //    and snapshots ID_1 vanilla options!), NEVER in Postfix (which would wipe _savedId1VanillaOptions!).
            TryPatch(harmony, typeof(GUIConversationManager), nameof(GUIConversationManager.StartConversation),
                prefix: nameof(Prefix_StartConversation),
                postfix: nameof(Postfix_StartConversation));
            TryPatch(harmony, typeof(GUIConversationManager), nameof(GUIConversationManager.ShowReaction),
                postfix: nameof(Postfix_ShowReaction));
            TryPatch(harmony, typeof(GUIConversationManager), nameof(GUIConversationManager.CloseGUI),
                postfix: nameof(Postfix_CloseConversation));
            TryPatch(harmony, typeof(GUIConversationManager), nameof(GUIConversationManager.PermanentCloseGUI),
                postfix: nameof(Postfix_CloseConversation));
            TryPatch(harmony, typeof(GUIConversationReactionManager), nameof(GUIConversationReactionManager.Show),
                prefix: nameof(Prefix_ReactionDisplay),
                postfix: nameof(Postfix_ReactionDisplay));
            TryPatch(harmony, typeof(GUIConversationReactionManager), nameof(GUIConversationReactionManager.UpdateReaction),
                prefix: nameof(Prefix_ReactionDisplay),
                postfix: nameof(Postfix_ReactionDisplay));
            TryPatch(harmony, typeof(Game.ConversationActive), nameof(Game.ConversationActive.SelectOption),
                prefix: nameof(Prefix_SelectOption));
            // Prefix intercepts HoboBike_Opt_* directly before vanilla reads uninitialized FMC_Condition / qInf fields!
            TryPatch(harmony, typeof(GUIConversationOptionDetail), nameof(GUIConversationOptionDetail.ShowDetailOption),
                prefix: nameof(Prefix_ShowDetailOption));

            // 4. Cursor & Escape-menu guard ONLY when a mod modal is actively open.
            //    NOTE: NEVER patch HInputManager.GetKeyDown! In HoboRPG's GameAssembly.dll (MSVC /OPT:ICF),
            //    HInputManager.GetKeyDown and UnityEngine.Input.GetKeyDown share the EXACT SAME native address
            //    (RefRange 129466..129477), so blocking HInputManager.GetKeyDown breaks UnityEngine.Input.GetKeyDown globally!
            //    Rewired map disabling + OnCreateEscape + Interacto/Movement disabling already block all vanilla hotkeys cleanly.
            TryPatch(harmony, typeof(GUIManager), nameof(GUIManager.CheckCursor),
                postfix: nameof(Postfix_CheckCursor));
            TryPatch(harmony, typeof(GUIMenuManager), nameof(GUIMenuManager.OnCreateEscape),
                prefix: nameof(Prefix_BlockCreateEscape));

            // 5. Clean camera authority while riding (non-virtual, zero-param void LateUpdate!)
            TryPatch(harmony, typeof(vFirstPersonCamera), nameof(vFirstPersonCamera.LateUpdate),
                prefix: nameof(Prefix_FirstPersonCameraLateUpdate));
            TryPatch(harmony, typeof(CameraFollower), nameof(CameraFollower.LateUpdate),
                prefix: nameof(Prefix_CameraFollowerLateUpdate));

            // 6. Thread-safe, zero-background-code P2P registration & Main-Thread packet dispatch!
            //    - UniversalP2PManager.OnEnable (non-virtual void): runs AFTER OnAwake populated vanilla handlers
            //      and BEFORE OnEnable subscribes AsyncUpdate to UniversalPlatformThread -> ZERO Dictionary race!
            //    - NetSyncManagerKing.OnServerKingMsg / OnClientKingMsg (static, non-virtual, [MessageHandler(NotSafe)]):
            //      UniversalP2PManager itself marshals msgType 220 packets onto syncOperationsQueue (Unity Main Thread)!
            TryPatch(harmony, typeof(UniversalP2PManager), nameof(UniversalP2PManager.OnEnable),
                prefix: nameof(Prefix_P2POnEnable));
            TryPatch(harmony, typeof(NetSyncManagerKing), nameof(NetSyncManagerKing.OnServerKingMsg),
                prefix: nameof(Prefix_KingMessageIntercept));
            TryPatch(harmony, typeof(NetSyncManagerKing), nameof(NetSyncManagerKing.OnClientKingMsg),
                prefix: nameof(Prefix_KingMessageIntercept));
        }

        public static void ResetTransientState()
        {
            ModModalOpen = false;
            BlockVanillaHotkeys = false;
            ConversationActive = false;
            LocalPlayerRidingBike = false;
            EscapeRequestedByGame = false;
            SuppressEscapeMenuUntil = 0f;
            ActiveFirstPersonCamera = null;
            OnRidingLateUpdateSlot = null;
            ActiveConversationArchetypeId = (int)NPCAttributes.Archetype.UNDEFINED;
            ActiveAntonDialogue?.Reset();
            SetRewiredInputBlocked(blockKeyboard: false, blockMouse: false);
        }

        public static void SetRewiredInputBlocked(bool blockKeyboard, bool blockMouse)
        {
            ToggleRewiredControllerMaps(ControllerType.Keyboard, blockKeyboard, ref _rewiredKbBlocked, _disabledKbMaps);
            ToggleRewiredControllerMaps(ControllerType.Mouse, blockMouse, ref _rewiredMouseBlocked, _disabledMouseMaps);
        }

        private static void ToggleRewiredControllerMaps(
            ControllerType controllerType,
            bool block,
            ref bool isBlockedFlag,
            List<ControllerMap> disabledList)
        {
            if (isBlockedFlag == block)
                return;

            try
            {
                var inputMgr = HInputManager.Instance;
                var player = inputMgr != null ? inputMgr.Player : null;
                var maps = player?.controllers?.maps;

                if (block)
                {
                    if (maps == null) return;
                    disabledList.Clear();
                    _mapScratch ??= new Il2CppSystem.Collections.Generic.List<ControllerMap>();
                    _mapScratch.Clear();
                    maps.GetAllMaps(controllerType, _mapScratch);

                    for (int i = 0; i < _mapScratch.Count; i++)
                    {
                        var map = _mapScratch[i];
                        if (map != null && map.enabled)
                        {
                            map.enabled = false;
                            disabledList.Add(map);
                        }
                    }
                    isBlockedFlag = true;
                }
                else
                {
                    for (int i = 0; i < disabledList.Count; i++)
                    {
                        var map = disabledList[i];
                        if (map != null)
                        {
                            try { map.enabled = true; } catch { }
                        }
                    }
                    disabledList.Clear();
                    isBlockedFlag = false;
                }
            }
            catch (Exception ex)
            {
                disabledList.Clear();
                isBlockedFlag = false;
                BikePlugin.LogSource.LogWarning($"[Input] Rewired {controllerType} toggle warning: {ex.Message}");
            }
        }

        private static void TryPatch(Harmony harmony, Type targetType, string methodName, string? prefix = null, string? postfix = null)
        {
            try
            {
                MethodInfo? target = null;
                foreach (var m in targetType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                {
                    if (m.Name == methodName && !m.IsGenericMethod && !m.IsAbstract)
                    {
                        target = m;
                        break;
                    }
                }

                if (target == null)
                {
                    BikePlugin.LogSource.LogWarning($"[Hooks] Method not found: {targetType.FullName}.{methodName}");
                    return;
                }

                var pre = prefix != null ? new HarmonyMethod(typeof(BikeGameHooks).GetMethod(prefix, BindingFlags.Static | BindingFlags.NonPublic)) : null;
                var post = postfix != null ? new HarmonyMethod(typeof(BikeGameHooks).GetMethod(postfix, BindingFlags.Static | BindingFlags.NonPublic)) : null;
                harmony.Patch(target, prefix: pre, postfix: post);
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogWarning($"[Hooks] Failed patching {targetType.FullName}.{methodName}: {ex.Message}");
            }
        }

        private static bool Prefix_VanillaBikeOnAction(HBT_QPM_Bike __instance)
        {
            try
            {
                if (__instance != null && InterceptVanillaBikeAction != null && InterceptVanillaBikeAction(__instance))
                    return false;
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogWarning($"[Hooks] Prefix_VanillaBikeOnAction warning: {ex.Message}");
            }
            return true;
        }

        private static void Postfix_QuestFinalMakeItDone(HBT_QuestInfo hBT_QuestInfo, bool _isSuccess)
        {
            try
            {
                if (hBT_QuestInfo != null && hBT_QuestInfo.myQuest != null)
                {
                    string qid = hBT_QuestInfo.myQuest.QuestID ?? string.Empty;
                    if (!string.IsNullOrEmpty(qid))
                        OnQuestCompleted?.Invoke(qid, _isSuccess);
                }
            }
            catch { }
        }

        private static bool Prefix_BlockCreateConversation(ITalkable npc, bool isForceConversation)
        {
            if (isForceConversation)
            {
                // Vanilla police / civilian forced confrontation (from lockpicking witness OR illegal-bike pursuit):
                // Immediately close any open mod lockpick/rename UI and dismount if riding so the vanilla dialogue takes over cleanly!
                try
                {
                    OnForcedConversationStarting?.Invoke(npc);
                }
                catch (Exception ex)
                {
                    BikePlugin.LogSource.LogWarning($"[Hooks] OnForcedConversationStarting warning: {ex.Message}");
                }
                return true;
            }

            if (ModModalOpen || BlockVanillaHotkeys)
                return false;
            return true;
        }

        private static void Prefix_StartConversation()
        {
            try
            {
                // Reset BEFORE StartConversation -> ShowReaction -> UpdateReaction snapshots ID_1 vanilla options!
                ActiveAntonDialogue?.Reset();
            }
            catch { }
        }

        private static void Postfix_StartConversation(GUIConversationManager __instance)
        {
            try
            {
                if (__instance == null) return;
                ConversationActive = true;
                ActiveConversationArchetypeId = (int)__instance.myArchetype;
            }
            catch { }
        }

        private static void Postfix_ShowReaction(GUIConversationManager __instance)
        {
            try
            {
                if (__instance != null && __instance.reactionManager != null)
                    ActiveAntonDialogue?.ApplyOptionElementsDisplay(__instance.reactionManager);
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogWarning($"[AntonDlg] Postfix_ShowReaction warning: {ex.Message}");
            }
        }

        private static void Postfix_CloseConversation()
        {
            try
            {
                ConversationActive = false;
                ActiveConversationArchetypeId = (int)NPCAttributes.Archetype.UNDEFINED;
                ActiveAntonDialogue?.Reset();
            }
            catch { }
        }

        private static void Prefix_ReactionDisplay(GUIConversationReactionManager __instance)
        {
            try { ActiveAntonDialogue?.PrepareReactionDisplay(__instance); }
            catch (Exception ex) { BikePlugin.LogSource.LogWarning($"[AntonDlg] PrepareReaction warning: {ex.Message}"); }
        }

        private static void Postfix_ReactionDisplay(GUIConversationReactionManager __instance)
        {
            try { ActiveAntonDialogue?.ApplyReactionDisplay(__instance); }
            catch (Exception ex) { BikePlugin.LogSource.LogWarning($"[AntonDlg] ApplyReaction warning: {ex.Message}"); }
        }

        private static bool Prefix_SelectOption(Game.ConversationActive __instance, FMC_Option myOption)
        {
            bool isCustomOption = myOption != null &&
                                  !string.IsNullOrEmpty(myOption.id) &&
                                  myOption.id.StartsWith(AntonConversationBridge.OptionPrefix, StringComparison.Ordinal);
            try
            {
                if (ActiveAntonDialogue != null && ActiveAntonDialogue.HandleSelectOption(__instance, myOption))
                    return false;
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogWarning($"[AntonDlg] SelectOption warning: {ex.Message}");
                // NEVER fall through into vanilla ConversationActive.SelectOption for synthetic HoboBike_Opt_* options!
                if (isCustomOption)
                    return false;
            }
            return !isCustomOption;
        }

        private static bool Prefix_ShowDetailOption(GUIConversationOptionDetail __instance, FMC_Option option)
        {
            try
            {
                if (option == null || string.IsNullOrEmpty(option.id))
                    return true;

                if (!option.id.StartsWith(AntonConversationBridge.OptionPrefix, StringComparison.Ordinal))
                    return true;

                if (__instance != null && ActiveAntonDialogue != null &&
                    ActiveAntonDialogue.TryGetOptionDetailText(option.id, out string detail) &&
                    !string.IsNullOrEmpty(detail))
                {
                    if (__instance.tmp_ConditionText != null)
                        __instance.tmp_ConditionText.text = detail;
                    if (__instance.gameObject != null)
                        __instance.gameObject.SetActive(true);
                }
                else if (__instance != null && __instance.gameObject != null)
                {
                    __instance.gameObject.SetActive(false);
                }

                // Skip vanilla ShowDetailOption so synthetic HoboBike_Opt_* options never dereference null qInf/FMC_Condition fields
                return false;
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogWarning($"[AntonDlg] ShowDetailOption warning: {ex.Message}");
                return false;
            }
        }

        private static void Postfix_CheckCursor()
        {
            if (!ModModalOpen)
                return;

            try
            {
                var ugm = global::Core.Net.UniversalGameManager.Instance;
                if (ugm != null && ugm.IsInGame())
                {
                    var mc = MouseController.Instance;
                    if (mc != null && !mc.isVisible)
                    {
                        try { mc.SetVisibility(true); } catch { }
                        mc.isVisible = true;
                    }
                    if (!Cursor.visible) Cursor.visible = true;
                    var desiredLock = Application.isFocused ? CursorLockMode.Confined : CursorLockMode.None;
                    if (Cursor.lockState != desiredLock) Cursor.lockState = desiredLock;

                    var pm = PlayerManager.Instance;
                    if (pm != null && pm.MovementState == PlayerManager.Movement.Enabled)
                    {
                        pm.MovementState = PlayerManager.Movement.InputDisabled;
                    }
                }
            }
            catch { }
        }

        private static bool Prefix_BlockCreateEscape()
        {
            if (ModModalOpen)
            {
                EscapeRequestedByGame = true;
                SuppressEscapeMenuUntil = Time.unscaledTime + 0.35f;
                return false;
            }
            if (Time.unscaledTime < SuppressEscapeMenuUntil)
                return false;
            return true;
        }

        private static bool Prefix_FirstPersonCameraLateUpdate(vFirstPersonCamera __instance)
        {
            if (__instance != null)
                ActiveFirstPersonCamera = __instance;
            else if (ActiveFirstPersonCamera == null)
                ActiveFirstPersonCamera = null;

            if (LocalPlayerRidingBike)
            {
                // Execute our 2-Bone IK + seated camera right in vFirstPersonCamera's LateUpdate slot
                // (strictly AFTER Animator & scene LateUpdates, and strictly BEFORE Unity SkinnedMeshRenderer skinning!)
                try
                {
                    OnRidingLateUpdateSlot?.Invoke();
                }
                catch (Exception ex)
                {
                    if (Time.unscaledTime - _lastRidingLateUpdateErrorAt >= 5f)
                    {
                        _lastRidingLateUpdateErrorAt = Time.unscaledTime;
                        BikePlugin.LogSource.LogWarning($"[Hooks] OnRidingLateUpdateSlot warning: {ex.GetType().Name}: {ex.Message}");
                    }
                }
                return false;
            }
            return true;
        }

        private static bool Prefix_CameraFollowerLateUpdate()
        {
            return !LocalPlayerRidingBike;
        }

        private static void Prefix_P2POnEnable(UniversalP2PManager __instance)
        {
            if (__instance == null)
                return;

            try
            {
                var handlers = __instance.msgHandlers;
                if (handlers != null &&
                    handlers.TryGetValue(global::Core.MsgType.King, out var kingHandler) &&
                    kingHandler != null)
                {
                    __instance.RegisterHandler(BikePacketCodec.CustomMsgType, kingHandler);
                    BikePlugin.LogSource.LogInfo(
                        $"[Net] Registered native main-thread P2P handler on msgType={BikePacketCodec.CustomMsgType} (reusing MsgType.King NotSafe delegate, isServer={UniversalP2PManager.isServer}).");
                }
                else
                {
                    BikePlugin.LogSource.LogWarning("[Net] Prefix_P2POnEnable: MsgType.King handler was not found in msgHandlers.");
                }

                OnP2PManagerEnabling?.Invoke(__instance);
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogWarning($"[Net] Prefix_P2POnEnable warning: {ex.Message}");
            }
        }

        private static bool Prefix_KingMessageIntercept(UniversalNetworkMessage msg)
        {
            if (msg != null && msg.msgType == BikePacketCodec.CustomMsgType)
            {
                try
                {
                    OnCustomNetworkMessage?.Invoke(msg);
                }
                catch (Exception ex)
                {
                    BikePlugin.LogSource.LogWarning($"[Net] Prefix_KingMessageIntercept warning: {ex.Message}");
                }
                return false;
            }
            return true;
        }
    }
}
