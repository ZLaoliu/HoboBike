using System;
using System.Collections.Generic;
using Game;
using HoboBike.Core;
using UI;
using UnityEngine;

namespace HoboBike.GameBridge
{
    public sealed class AntonDialogueCallbacks
    {
        public Func<bool> IsFreeRoamUnlocked { get; init; } = () => false;
        public Func<WorldBikeState?> GetNearbyServiceBike { get; init; } = () => null;
        public Func<bool> HasActiveAntonBikeQuest { get; init; } = () => false;
        public Func<BikeTuningConfig> GetConfig { get; init; } = () => new BikeTuningConfig();
        public Func<(bool Success, string AntonReply)> ExecuteLaunder { get; init; } = () => (false, string.Empty);
        public Func<(bool Success, string AntonReply)> ExecuteFenceSell { get; init; } = () => (false, string.Empty);
        public Func<(bool Success, string AntonReply)> ExecuteRepair { get; init; } = () => (false, string.Empty);

        // 3-level native [车辆管理] menu callbacks
        public Func<List<WorldBikeState>> GetOwnedLaunderedBikes { get; init; } = () => new List<WorldBikeState>();
        public Func<uint, WorldBikeState?> GetOwnedBikeByNetId { get; init; } = _ => null;
        public Func<uint, bool> IsBikeNearbyAnton { get; init; } = _ => false;
        public Func<uint, (bool Success, string AntonReply)> ExecuteStoreBike { get; init; } = _ => (false, string.Empty);
        public Func<uint, (bool Success, string AntonReply)> ExecuteRetrieveBike { get; init; } = _ => (false, string.Empty);
        public Func<uint, (bool Success, string AntonReply)> ExecuteSellOwnedBike { get; init; } = _ => (false, string.Empty);
    }

    /// <summary>
    /// 100% IL2CPP-safe native vanilla conversation injector for Anton (Specific_Anton):
    /// 1) Injects "[车辆管理]" directly on Anton's main dialogue hub (ID_1) with full 3-level sub-navigation:
    ///    - Level 1 (ID_1): [车辆管理]
    ///    - Level 2: Lists all owned laundered bikes with [已保管] / [未保管] suffix + [返回]
    ///    - Level 3: Bike summary + (未保管: 暂时保管 / 卖出 / [返回]; 已保管: 取出 / 卖出 / [返回])
    /// 2) Preserves black-bike launder / fence / repair options strictly inside Anton's "请求......" (ID_17).
    /// Zero duplicate injection on any other Anton reaction nodes; uses authentic terse Anton Chinese voice.
    /// </summary>
    public sealed class AntonConversationBridge
    {
        public const string OptionPrefix = "HoboBike_Opt_";
        public const string AntonMainReactionId = "ID_1";
        public const string AntonRequestsReactionId = "ID_17";
        public const string AntonRequestsOptionId = "ID_16";

        // ID_17 ("请求......") options
        public const string OptLaunder = "HoboBike_Opt_Launder";
        public const string OptFence = "HoboBike_Opt_Fence";
        public const string OptRepair = "HoboBike_Opt_Repair";
        public const string OptInfo = "HoboBike_Opt_Info";
        public const string OptBack = "HoboBike_Opt_Back";
        public const string OptLeave = "HoboBike_Opt_Leave";

        // ID_1 3-level [车辆管理] options
        public const string OptFleetMenu = "HoboBike_Opt_FleetMenu";
        public const string OptFleetBikePrefix = "HoboBike_Opt_FleetBike_";
        public const string OptFleetStore = "HoboBike_Opt_FleetStore";
        public const string OptFleetRetrieve = "HoboBike_Opt_FleetRetrieve";
        public const string OptFleetSell = "HoboBike_Opt_FleetSell";
        public const string OptFleetBackToMain = "HoboBike_Opt_FleetBackMain";
        public const string OptFleetBackToList = "HoboBike_Opt_FleetBackList";
        public const string OptFleetReplyBack = "HoboBike_Opt_FleetReplyBack";

        private enum CustomPageMode
        {
            None = 0,
            RequestsReply = 1,
            FleetList = 2,
            FleetBikeDetail = 3,
            FleetActionReply = 4
        }

        private readonly AntonDialogueCallbacks _cb;
        private readonly Dictionary<string, string> _optionDetails = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Color> _optionColors = new(StringComparer.Ordinal);
        private readonly Dictionary<string, uint> _optionBikeNetIds = new(StringComparer.Ordinal);
        private readonly List<FMC_Option> _savedId1VanillaOptions = new();
        private readonly List<FMC_Option> _savedId17VanillaOptions = new();

        private CustomPageMode _pageMode = CustomPageMode.None;
        private CustomPageMode _returnPageAfterReply = CustomPageMode.FleetList;
        private uint _selectedBikeNetId;
        private string? _savedId1SpeechText;
        private string? _savedId17SpeechText;
        private string? _activeSpeechOverride;
        private bool _restoringVanillaId1;
        private bool _restoringVanillaId17;
        private bool _restoreSpeechOnNextApply;
        private string _speechTextToRestore = string.Empty;
        private bool _loggedFirstMainInject;
        private bool _loggedFirstReqInject;

        public AntonConversationBridge(AntonDialogueCallbacks callbacks)
        {
            _cb = callbacks;
        }

        public void Reset()
        {
            _optionDetails.Clear();
            _optionColors.Clear();
            _optionBikeNetIds.Clear();
            _savedId1VanillaOptions.Clear();
            _savedId17VanillaOptions.Clear();
            _pageMode = CustomPageMode.None;
            _returnPageAfterReply = CustomPageMode.FleetList;
            _selectedBikeNetId = 0;
            _savedId1SpeechText = null;
            _savedId17SpeechText = null;
            _activeSpeechOverride = null;
            _restoringVanillaId1 = false;
            _restoringVanillaId17 = false;
            _restoreSpeechOnNextApply = false;
            _speechTextToRestore = string.Empty;
        }

        public bool TryGetOptionDetailText(string optionId, out string detail) =>
            _optionDetails.TryGetValue(optionId, out detail!);

        /// <summary>
        /// Runs right BEFORE GUIConversationReactionManager.Show() / UpdateReaction() renders options.
        /// Injects our native FMC_Option entries into activeConversation.currentOptions.
        /// </summary>
        public void PrepareReactionDisplay(GUIConversationReactionManager? reactMgr)
        {
            var guiConv = ResolveAntonConversation();
            if (guiConv == null)
                return;

            var conv = guiConv.activeConversation;
            if (conv == null || conv.currentOptions == null)
                return;

            var options = conv.currentOptions;
            var curReact = conv.currentReaction;
            if (curReact == null)
                return;

            var templateMap = ResolveTemplateMap(curReact, options);
            if (templateMap == null)
                return;

            bool isMainPage = string.Equals(curReact.id, AntonMainReactionId, StringComparison.Ordinal);
            bool isRequestsPage = string.Equals(curReact.id, AntonRequestsReactionId, StringComparison.Ordinal);

            // If vanilla navigated to any other Anton reaction node, strip custom options and clear custom sub-page state
            if (!isMainPage && !isRequestsPage)
            {
                StripCustomOptions(options);
                _pageMode = CustomPageMode.None;
                _activeSpeechOverride = null;
                _selectedBikeNetId = 0;
                _restoringVanillaId1 = false;
                _restoringVanillaId17 = false;
                return;
            }

            // Guard against stale page mode if user jumped between ID_1 and ID_17 via vanilla buttons
            if (isMainPage && _pageMode == CustomPageMode.RequestsReply)
            {
                _pageMode = CustomPageMode.None;
                _activeSpeechOverride = null;
            }
            else if (isRequestsPage && (_pageMode == CustomPageMode.FleetList ||
                                        _pageMode == CustomPageMode.FleetBikeDetail ||
                                        _pageMode == CustomPageMode.FleetActionReply))
            {
                _pageMode = CustomPageMode.None;
                _activeSpeechOverride = null;
                _selectedBikeNetId = 0;
            }

            // Custom sub-pages take full control of options list + Anton speech text
            switch (_pageMode)
            {
                case CustomPageMode.RequestsReply:
                    BuildRequestsReplyPage(reactMgr, options, templateMap, curReact);
                    EnsureNonEmptyOptionsFallback(options, templateMap, curReact, isMainPage, isRequestsPage);
                    return;

                case CustomPageMode.FleetList:
                    BuildFleetListPage(options, templateMap, curReact);
                    EnsureNonEmptyOptionsFallback(options, templateMap, curReact, isMainPage, isRequestsPage);
                    return;

                case CustomPageMode.FleetBikeDetail:
                    BuildFleetBikeDetailPage(options, templateMap, curReact);
                    EnsureNonEmptyOptionsFallback(options, templateMap, curReact, isMainPage, isRequestsPage);
                    return;

                case CustomPageMode.FleetActionReply:
                    BuildFleetActionReplyPage(options, templateMap, curReact);
                    EnsureNonEmptyOptionsFallback(options, templateMap, curReact, isMainPage, isRequestsPage);
                    return;
            }

            // Vanilla pages (None): always strip any stale HoboBike options first so repeated UpdateReaction never duplicates!
            StripCustomOptions(options);

            if (isMainPage)
            {
                PrepareMainHubPage(reactMgr, options, templateMap, curReact);
            }
            else if (isRequestsPage)
            {
                PrepareRequestsSubmenuPage(reactMgr, options, templateMap, curReact);
            }

            // Ironclad safety net: GUIConversationScrollListOptions.Load() throws ArgumentOutOfRangeException if options.Count == 0!
            EnsureNonEmptyOptionsFallback(options, templateMap, curReact, isMainPage, isRequestsPage);
        }

        /// <summary>
        /// Runs right AFTER GUIConversationReactionManager.UpdateReaction() updates Anton's speech box.
        /// Captures Anton's rendered vanilla greeting or applies our active custom speech override.
        /// </summary>
        public void ApplyReactionDisplay(GUIConversationReactionManager? reactMgr)
        {
            if (reactMgr == null)
                return;

            var guiConv = ResolveAntonConversation();
            if (guiConv == null)
                return;

            if (!string.IsNullOrEmpty(_activeSpeechOverride))
            {
                if (reactMgr.txtMessage != null)
                    reactMgr.txtMessage.text = _activeSpeechOverride;
                if (reactMgr.txtMessagePlus != null)
                    reactMgr.txtMessagePlus.text = string.Empty;
            }
            else if (_restoreSpeechOnNextApply)
            {
                _restoreSpeechOnNextApply = false;
                if (reactMgr.txtMessage != null && !string.IsNullOrEmpty(_speechTextToRestore))
                    reactMgr.txtMessage.text = _speechTextToRestore;
                if (reactMgr.txtMessagePlus != null)
                    reactMgr.txtMessagePlus.text = string.Empty;
            }
            else if (_pageMode == CustomPageMode.None &&
                     reactMgr.txtMessage != null &&
                     !string.IsNullOrEmpty(reactMgr.txtMessage.text))
            {
                // Capture Anton's real rendered vanilla speech text in POSTFIX (after vanilla Show/UpdateReaction writes it!)
                var conv = guiConv.activeConversation;
                var curReact = conv != null ? conv.currentReaction : null;
                if (curReact != null)
                {
                    if (string.Equals(curReact.id, AntonMainReactionId, StringComparison.Ordinal))
                        _savedId1SpeechText = reactMgr.txtMessage.text;
                    else if (string.Equals(curReact.id, AntonRequestsReactionId, StringComparison.Ordinal))
                        _savedId17SpeechText = reactMgr.txtMessage.text;
                }
            }

            ApplyOptionElementsDisplay(reactMgr);
        }

        /// <summary>
        /// Runs right AFTER GUIConversationManager.ShowReaction() finishes calling optionManager.Load()
        /// so our custom option text, accent tint, and mask height apply to the NEWLY loaded option elements!
        /// </summary>
        public void ApplyOptionElementsDisplay(GUIConversationReactionManager? reactMgr)
        {
            if (reactMgr == null)
                return;

            var guiConv = ResolveAntonConversation();
            if (guiConv == null)
                return;

            var optMgr = reactMgr.optionManager;
            if (optMgr == null)
                return;

            var elems = optMgr.elements;
            if (elems == null)
                return;

            bool updatedAny = false;
            for (int i = 0; i < elems.Count; i++)
            {
                var baseEl = elems[i];
                if (baseEl == null) continue;
                var el = baseEl.TryCast<GUIConversationScrollListOptionsElement>();
                if (el == null || el.myOption == null || string.IsNullOrEmpty(el.myOption.id)) continue;

                string oid = el.myOption.id;
                if (!oid.StartsWith(OptionPrefix, StringComparison.Ordinal))
                    continue;

                if (el.txtOptionText != null && !string.IsNullOrEmpty(el.myOption.t))
                    el.txtOptionText.text = el.myOption.t;

                if (_optionColors.TryGetValue(oid, out var col))
                {
                    el.defaultColor = col;
                    try { el.SetColor(); } catch { }
                }
                updatedAny = true;
            }

            if (updatedAny)
            {
                try { optMgr.ActualizeHeightMask(); } catch { }
            }
        }

        public bool HandleSelectOption(Game.ConversationActive conv, FMC_Option? option)
        {
            if (conv == null || option == null || string.IsNullOrEmpty(option.id))
                return false;

            if (!option.id.StartsWith(OptionPrefix, StringComparison.Ordinal))
                return false;

            var guiConv = ResolveAntonConversation();

            // Close conversation completely
            if (string.Equals(option.id, OptLeave, StringComparison.Ordinal))
            {
                Reset();
                if (guiConv != null)
                    guiConv.WantCloseConversation();
                return true;
            }

            // Return from ID_17 service reply -> back to ID_17 ("请求......")
            if (string.Equals(option.id, OptBack, StringComparison.Ordinal))
            {
                _pageMode = CustomPageMode.None;
                _activeSpeechOverride = null;
                _restoringVanillaId17 = true;
                _restoreSpeechOnNextApply = true;
#if HOBOBIKE_EN
                _speechTextToRestore = !string.IsNullOrEmpty(_savedId17SpeechText) ? _savedId17SpeechText : "Hm?";
#else
                _speechTextToRestore = !string.IsNullOrEmpty(_savedId17SpeechText) ? _savedId17SpeechText : "嗯？";
#endif
                RefreshConversationUi(guiConv);
                return true;
            }

            // Level 1 (ID_1) -> Level 2 ([车辆管理])
            if (string.Equals(option.id, OptFleetMenu, StringComparison.Ordinal))
            {
                // Belt-and-suspenders: if _savedId1VanillaOptions was ever empty, snapshot vanilla options right before clearing!
                if (_savedId1VanillaOptions.Count == 0 && conv.currentOptions != null)
                    SnapshotNonCustomOptions(conv.currentOptions, _savedId1VanillaOptions);

                _pageMode = CustomPageMode.FleetList;
                _selectedBikeNetId = 0;
                RefreshConversationUi(guiConv);
                return true;
            }

            // Level 2 ([车辆管理]) -> back to Level 1 (ID_1)
            if (string.Equals(option.id, OptFleetBackToMain, StringComparison.Ordinal))
            {
                _pageMode = CustomPageMode.None;
                _activeSpeechOverride = null;
                _selectedBikeNetId = 0;
                _restoringVanillaId1 = true;
                _restoreSpeechOnNextApply = true;
                _speechTextToRestore = _savedId1SpeechText ?? string.Empty;
                RefreshConversationUi(guiConv);
                return true;
            }

            // Level 2 -> Level 3 (specific owned bike selected)
            if (option.id.StartsWith(OptFleetBikePrefix, StringComparison.Ordinal) &&
                _optionBikeNetIds.TryGetValue(option.id, out uint bikeId))
            {
                _selectedBikeNetId = bikeId;
                _pageMode = CustomPageMode.FleetBikeDetail;
                RefreshConversationUi(guiConv);
                return true;
            }

            // Level 3 -> back to Level 2 ([车辆管理] list)
            if (string.Equals(option.id, OptFleetBackToList, StringComparison.Ordinal))
            {
                _pageMode = CustomPageMode.FleetList;
                _selectedBikeNetId = 0;
                RefreshConversationUi(guiConv);
                return true;
            }

            // Reply after Store / Retrieve / Sell -> return to Level 2 or Level 3
            if (string.Equals(option.id, OptFleetReplyBack, StringComparison.Ordinal))
            {
                _pageMode = _returnPageAfterReply;
                if (_pageMode == CustomPageMode.FleetList)
                    _selectedBikeNetId = 0;
                RefreshConversationUi(guiConv);
                return true;
            }

            // Level 3 actions: Store / Retrieve / Sell owned bike
            if (string.Equals(option.id, OptFleetStore, StringComparison.Ordinal))
            {
                var (ok, reply) = _cb.ExecuteStoreBike(_selectedBikeNetId);
                _activeSpeechOverride = reply;
                _returnPageAfterReply = ok ? CustomPageMode.FleetList : CustomPageMode.FleetBikeDetail;
                _pageMode = CustomPageMode.FleetActionReply;
                RefreshConversationUi(guiConv);
                return true;
            }

            if (string.Equals(option.id, OptFleetRetrieve, StringComparison.Ordinal))
            {
                var (ok, reply) = _cb.ExecuteRetrieveBike(_selectedBikeNetId);
                _activeSpeechOverride = reply;
                _returnPageAfterReply = ok ? CustomPageMode.FleetList : CustomPageMode.FleetBikeDetail;
                _pageMode = CustomPageMode.FleetActionReply;
                RefreshConversationUi(guiConv);
                return true;
            }

            if (string.Equals(option.id, OptFleetSell, StringComparison.Ordinal))
            {
                var (ok, reply) = _cb.ExecuteSellOwnedBike(_selectedBikeNetId);
                _activeSpeechOverride = reply;
                _returnPageAfterReply = CustomPageMode.FleetList;
                if (ok) _selectedBikeNetId = 0;
                _pageMode = CustomPageMode.FleetActionReply;
                RefreshConversationUi(guiConv);
                return true;
            }

            // ID_17 ("请求......") service actions
            if (_savedId17VanillaOptions.Count == 0 && conv.currentOptions != null)
                SnapshotNonCustomOptions(conv.currentOptions, _savedId17VanillaOptions);

            string reqReply;
            switch (option.id)
            {
                case OptLaunder:
                    reqReply = _cb.ExecuteLaunder().AntonReply;
                    break;
                case OptFence:
                    reqReply = _cb.ExecuteFenceSell().AntonReply;
                    break;
                case OptRepair:
                    reqReply = _cb.ExecuteRepair().AntonReply;
                    break;
                case OptInfo:
                default:
#if HOBOBIKE_EN
                    reqReply =
                        "Want to keep a stolen bike for yourself? Park it within fifteen steps outside and come talk to me.\n" +
                        "If you're reliable and have the crowns, I've got a guy who'll grind off the serial and respray the frame. Cops won't trace it. Or just sell it to me, or bring it by if it needs fixing.";
#else
                    reqReply =
                        "想留着自己骑？把车停到门外十五步以内再来找我。\n" +
                        "只要你够靠谱、出得起克朗，我可以找人磨掉车架号重喷，条子查不出来。不想留着也可以直接卖给我，坏了同样能找我修。";
#endif
                    break;
            }

            _activeSpeechOverride = reqReply;
            _pageMode = CustomPageMode.RequestsReply;
            RefreshConversationUi(guiConv);
            return true;
        }

        // =========================================================================
        // Page Builders
        // =========================================================================
        private void PrepareMainHubPage(
            GUIConversationReactionManager? reactMgr,
            Il2CppSystem.Collections.Generic.List<FMC_Option> options,
            FMC_Map templateMap,
            FMC_Reaction curReact)
        {
            if (_restoringVanillaId1 || options.Count == 0)
            {
                _restoringVanillaId1 = false;
                if (_savedId1VanillaOptions.Count > 0)
                {
                    options.Clear();
                    for (int i = 0; i < _savedId1VanillaOptions.Count; i++)
                        options.Add(_savedId1VanillaOptions[i]);
                }
            }

            if (options.Count == 0)
                return;

            // Snapshot genuine vanilla ID_1 options (speech text is captured in ApplyReactionDisplay postfix!)
            _savedId1VanillaOptions.Clear();
            int requestsOptIdx = -1;
            for (int i = 0; i < options.Count; i++)
            {
                var opt = options[i];
                if (opt != null)
                {
                    _savedId1VanillaOptions.Add(opt);
                    if (string.Equals(opt.id, AntonRequestsOptionId, StringComparison.Ordinal))
                        requestsOptIdx = i;
                }
            }

            var ownedBikes = _cb.GetOwnedLaunderedBikes();
            bool shouldShowFleetMenu = _cb.IsFreeRoamUnlocked() || requestsOptIdx >= 0 || ownedBikes.Count > 0;
            if (!shouldShowFleetMenu)
                return;

            _optionDetails.Clear();
            _optionColors.Clear();
            _optionBikeNetIds.Clear();

            var cfg = _cb.GetConfig();
            int storedCount = 0;
            for (int i = 0; i < ownedBikes.Count; i++)
            {
                if (ownedBikes[i].IsStoredWithAnton) storedCount++;
            }

#if HOBOBIKE_EN
            var fleetOpt = TryBuildSafeCustomOption(OptFleetMenu, "[Manage Bicycles]", "#E8D5A8", 100, templateMap, curReact);
            if (fleetOpt == null)
                return;

            _optionColors[OptFleetMenu] = new Color(0.91f, 0.84f, 0.66f, 1f);
            _optionDetails[OptFleetMenu] = ownedBikes.Count > 0
                ? $"Manage your laundered bikes ({ownedBikes.Count}/{cfg.MaxOwnedLaunderedBikes} owned · {storedCount}/{cfg.MaxAntonStoredBikes} stored with Anton)."
                : "View, store, retrieve, or sell your laundered bicycles.";
#else
            var fleetOpt = TryBuildSafeCustomOption(OptFleetMenu, "[车辆管理]", "#E8D5A8", 100, templateMap, curReact);
            if (fleetOpt == null)
                return;

            _optionColors[OptFleetMenu] = new Color(0.91f, 0.84f, 0.66f, 1f);
            _optionDetails[OptFleetMenu] = ownedBikes.Count > 0
                ? $"管理名下已洗白自行车（拥有 {ownedBikes.Count}/{cfg.MaxOwnedLaunderedBikes} 辆 · 安东保管 {storedCount}/{cfg.MaxAntonStoredBikes} 辆）。"
                : "查看、保管、取出或出售名下已洗白的自行车。";
#endif

            int insertIdx = requestsOptIdx >= 0
                ? Math.Min(options.Count, requestsOptIdx + 1)
                : (options.Count > 1 ? options.Count - 1 : options.Count);

            options.Insert(insertIdx, fleetOpt);
            ReindexOptions(options);

            if (!_loggedFirstMainInject)
            {
                _loggedFirstMainInject = true;
                BikePlugin.LogSource.LogInfo("[AntonDlg] Injected bicycle fleet menu on Anton main hub (ID_1).");
            }
        }

        private void PrepareRequestsSubmenuPage(
            GUIConversationReactionManager? reactMgr,
            Il2CppSystem.Collections.Generic.List<FMC_Option> options,
            FMC_Map templateMap,
            FMC_Reaction curReact)
        {
            if (_restoringVanillaId17 || options.Count == 0)
            {
                _restoringVanillaId17 = false;
                if (_savedId17VanillaOptions.Count > 0)
                {
                    options.Clear();
                    for (int i = 0; i < _savedId17VanillaOptions.Count; i++)
                        options.Add(_savedId17VanillaOptions[i]);
                }
            }

            if (options.Count == 0)
                return;

            _savedId17VanillaOptions.Clear();
            for (int i = 0; i < options.Count; i++)
            {
                if (options[i] != null)
                    _savedId17VanillaOptions.Add(options[i]);
            }

            _optionDetails.Clear();
            _optionColors.Clear();
            _optionBikeNetIds.Clear();

            var nearbyBike = _cb.GetNearbyServiceBike();
            var ownedBikes = _cb.GetOwnedLaunderedBikes();
            var cfg = _cb.GetConfig();
            int rep = AntonBridge.GetAntonReputation();
            int cash = AntonBridge.GetPlayerCash();
            bool hasQuest = _cb.HasActiveAntonBikeQuest();
            bool unlocked = _cb.IsFreeRoamUnlocked();

            var toInject = new List<FMC_Option>();

            if (nearbyBike != null)
            {
                var st = nearbyBike.Stats;
                // Pass existingOwnedLaunderedBike: null so players can accumulate up to 4 laundered bikes (no forced 1-bike trade-in!)
                var launder = AntonServiceCalculator.EvaluateLaunder(nearbyBike, null, rep, cash, cfg);
                var fence = AntonServiceCalculator.EvaluateFenceSell(nearbyBike, hasQuest, cfg);
                var repair = AntonServiceCalculator.EvaluateRepair(nearbyBike, cash);

                if (launder.IsEligibleBike)
                {
#if HOBOBIKE_EN
                    string lbl = $"Could you clean up that {BikeLocale.BikeNounWithTierLower(st.Quality)} outside? [pay {launder.FinalCost} cr]";
                    string hex = launder.CanExecute ? "#E8D5A8" : "#A69B8C";
                    _optionColors[OptLaunder] = launder.CanExecute
                        ? new Color(0.91f, 0.84f, 0.66f, 1f)
                        : new Color(0.65f, 0.61f, 0.55f, 1f);

                    string capNote = ownedBikes.Count >= cfg.MaxOwnedLaunderedBikes
                        ? $"You already own {cfg.MaxOwnedLaunderedBikes} bikes — laundering another will cost your oldest street bike to thieves."
                        : "Grind off the serial, respray the frame, and write a clean receipt so cops leave you alone.";
                    string statusLine = launder.CanExecute
                        ? capNote
                        : $"Requirement not met: {launder.BlockReason}";

                    _optionDetails[OptLaunder] =
                        $"{BikeLocale.BikeNounWithTier(st.Quality)} · Value {st.AppraisedValue} cr | Needs Trust {launder.RequiredReputation} (Have {rep})\n{statusLine}";
#else
                    string lbl = $"能帮我把外面那辆{st.TierDisplayName}自行车洗白吗？[支付 {launder.FinalCost} 克朗]";
                    string hex = launder.CanExecute ? "#E8D5A8" : "#A69B8C";
                    _optionColors[OptLaunder] = launder.CanExecute
                        ? new Color(0.91f, 0.84f, 0.66f, 1f)
                        : new Color(0.65f, 0.61f, 0.55f, 1f);

                    string capNote = ownedBikes.Count >= cfg.MaxOwnedLaunderedBikes
                        ? $"名下已满 {cfg.MaxOwnedLaunderedBikes} 辆，继续洗白时最早洗白的旧车会被撬走。"
                        : "改号重喷并开具二手票据，条子不会再追捕。";
                    string statusLine = launder.CanExecute
                        ? capNote
                        : $"条件未满足：{launder.BlockReason}";

                    _optionDetails[OptLaunder] =
                        $"{st.TierDisplayName}自行车 · 估值 {st.AppraisedValue} 克朗 | 需要信任值 {launder.RequiredReputation}（当前 {rep}）\n{statusLine}";
#endif
                    var o = TryBuildSafeCustomOption(OptLaunder, lbl, hex, 100, templateMap, curReact);
                    if (o != null) toInject.Add(o);
                }

                if (fence.CanSell)
                {
#if HOBOBIKE_EN
                    string lbl = fence.CanTurnInActiveQuest
                        ? $"I've got a {BikeLocale.BikeNounWithTierLower(st.Quality)} for you right outside. [sell +{fence.PayoutCrowns} cr]"
                        : $"I have a {BikeLocale.BikeNounWithTierLower(st.Quality)} for sale outside. [sell +{fence.PayoutCrowns} cr]";
                    _optionColors[OptFence] = new Color(0.91f, 0.84f, 0.66f, 1f);
                    _optionDetails[OptFence] = fence.CanTurnInActiveQuest
                        ? $"Fence under your active job for {fence.PayoutCrowns} crowns."
                        : $"Fence at 42% appraised value for {fence.PayoutCrowns} crowns.";
#else
                    string lbl = fence.CanTurnInActiveQuest
                        ? $"我给你搞来了一辆{st.TierDisplayName}自行车，就停在外面。[出售 +{fence.PayoutCrowns} 克朗]"
                        : $"外面有辆{st.TierDisplayName}自行车要出售。[出售 +{fence.PayoutCrowns} 克朗]";
                    _optionColors[OptFence] = new Color(0.91f, 0.84f, 0.66f, 1f);
                    _optionDetails[OptFence] = fence.CanTurnInActiveQuest
                        ? $"按当前合同收货并支付 {fence.PayoutCrowns} 克朗。"
                        : $"按估值 42% 收货，支付 {fence.PayoutCrowns} 克朗。";
#endif
                    var o = TryBuildSafeCustomOption(OptFence, lbl, "#E8D5A8", 101, templateMap, curReact);
                    if (o != null) toInject.Add(o);
                }

                if (repair.NeedsRepair)
                {
#if HOBOBIKE_EN
                    string lbl = $"Could your guys patch up that {BikeLocale.BikeNounWithTierLower(st.Quality)} outside? [pay {repair.Cost} cr]";
                    string hex = repair.CanExecute ? "#EDE4D3" : "#A69B8C";
                    _optionColors[OptRepair] = repair.CanExecute
                        ? new Color(0.93f, 0.89f, 0.83f, 1f)
                        : new Color(0.65f, 0.61f, 0.55f, 1f);
                    _optionDetails[OptRepair] = $"Durability {nearbyBike.Durability:0}/{st.MaxDurability:0} -> 100% | Cost {repair.Cost} cr (Have {cash})";
#else
                    string lbl = $"能找人修一下外面那辆{st.TierDisplayName}自行车吗？[支付 {repair.Cost} 克朗]";
                    string hex = repair.CanExecute ? "#EDE4D3" : "#A69B8C";
                    _optionColors[OptRepair] = repair.CanExecute
                        ? new Color(0.93f, 0.89f, 0.83f, 1f)
                        : new Color(0.65f, 0.61f, 0.55f, 1f);
                    _optionDetails[OptRepair] = $"耐久 {nearbyBike.Durability:0}/{st.MaxDurability:0} → 100% | 需要 {repair.Cost} 克朗（持有 {cash}）";
#endif
                    var o = TryBuildSafeCustomOption(OptRepair, lbl, hex, 102, templateMap, curReact);
                    if (o != null) toInject.Add(o);
                }
            }
            else if (unlocked)
            {
                _optionColors[OptInfo] = new Color(0.93f, 0.89f, 0.83f, 1f);
#if HOBOBIKE_EN
                _optionDetails[OptInfo] = "No bike parked within 15m. Park a bike right outside to launder, fence, or repair it.";
                var o = TryBuildSafeCustomOption(OptInfo, "What can you do for me with stolen bikes?", "#EDE4D3", 103, templateMap, curReact);
#else
                _optionDetails[OptInfo] = "附近 15 米内未停放自行车。把车骑停在门外即可办理洗白、出售或维修。";
                var o = TryBuildSafeCustomOption(OptInfo, "关于偷来的自行车，你能帮上什么忙？", "#EDE4D3", 103, templateMap, curReact);
#endif
                if (o != null) toInject.Add(o);
            }

            if (toInject.Count == 0)
                return;

            // Insert cleanly right above the vanilla "[Back]" option at the bottom of ID_17
            int insertIdx = Math.Max(0, options.Count - 1);
            for (int i = 0; i < toInject.Count; i++)
                options.Insert(insertIdx + i, toInject[i]);

            ReindexOptions(options);

            if (!_loggedFirstReqInject)
            {
                _loggedFirstReqInject = true;
                BikePlugin.LogSource.LogInfo($"[AntonDlg] Injected {toInject.Count} native bike option(s) under Anton Request (ID_17).");
            }
        }

        private void BuildFleetListPage(
            Il2CppSystem.Collections.Generic.List<FMC_Option> options,
            FMC_Map templateMap,
            FMC_Reaction curReact)
        {
            options.Clear();
            _optionDetails.Clear();
            _optionColors.Clear();
            _optionBikeNetIds.Clear();

            var owned = _cb.GetOwnedLaunderedBikes();
            var cfg = _cb.GetConfig();

            if (owned.Count == 0)
            {
#if HOBOBIKE_EN
                _activeSpeechOverride = "You don't have any clean bikes to your name yet. Get one laundered first, then we'll talk.";
                AddFleetOption(options, OptFleetBackToMain, "[Back]", "#BFB5A4",
                    new Color(0.76f, 0.72f, 0.65f, 1f), "Return to main dialogue.", 0, templateMap, curReact);
#else
                _activeSpeechOverride = "你名下还没洗白过的车。先弄辆车洗白了再说。";
                AddFleetOption(options, OptFleetBackToMain, "[返回]", "#BFB5A4",
                    new Color(0.76f, 0.72f, 0.65f, 1f), "返回主对话。", 0, templateMap, curReact);
#endif
                return;
            }

            int storedCount = 0;
            for (int i = 0; i < owned.Count; i++)
            {
                if (owned[i].IsStoredWithAnton) storedCount++;
            }

#if HOBOBIKE_EN
            _activeSpeechOverride = storedCount > 0
                ? $"You've got {owned.Count}/{cfg.MaxOwnedLaunderedBikes} bikes to your name, and I'm holding {storedCount}/{cfg.MaxAntonStoredBikes} of them in the back. Which one?"
                : $"You've got {owned.Count}/{cfg.MaxOwnedLaunderedBikes} clean bikes out on the streets. Which one do you want to deal with?";
#else
            _activeSpeechOverride = storedCount > 0
                ? $"你名下现在有 {owned.Count}/{cfg.MaxOwnedLaunderedBikes} 辆车，我这儿替你押着 {storedCount}/{cfg.MaxAntonStoredBikes} 辆。要动哪一辆？"
                : $"你名下现在有 {owned.Count}/{cfg.MaxOwnedLaunderedBikes} 辆洗白过的车，都停在外面。要动哪一辆？";
#endif

            int idx = 0;
            for (int i = 0; i < owned.Count; i++)
            {
                var b = owned[i];
                string oid = $"{OptFleetBikePrefix}{b.NetId}";
#if HOBOBIKE_EN
                string statusTag = b.IsStoredWithAnton ? "[Stored]" : "[Not Stored]";
#else
                string statusTag = b.IsStoredWithAnton ? "[已保管]" : "[未保管]";
#endif
                string label = $"{FormatBikeListName(b)} {statusTag}";
                string hex = b.IsStoredWithAnton ? "#E8D5A8" : "#EDE4D3";
                Color col = b.IsStoredWithAnton
                    ? new Color(0.91f, 0.84f, 0.66f, 1f)
                    : new Color(0.93f, 0.89f, 0.83f, 1f);

#if HOBOBIKE_EN
                string stateHint = b.IsStoredWithAnton
                    ? "Safely held in Anton's back room, safe from street thieves."
                    : (b.IsBeingRidden ? "Currently being ridden." : "Parked on the street; unattended bikes eventually get stolen.");
                string detail =
                    $"{BikeLocale.BikeNounWithTier(b.Stats.Quality)} · Speed {b.Stats.TopSpeedMultiplier:0.00}x · Durability {b.Durability:0}/{b.Stats.MaxDurability:0} · Value {b.Stats.AppraisedValue} cr\n{stateHint}";
#else
                string stateHint = b.IsStoredWithAnton
                    ? "当前由安东代为保管，免遭街头撬走。"
                    : (b.IsBeingRidden ? "当前正在骑行中。" : "当前停放在城中街头，长期未骑会被撬走。");
                string detail =
                    $"{b.Stats.TierDisplayName}自行车 · 极速 {b.Stats.TopSpeedMultiplier:0.00}x · 耐久 {b.Durability:0}/{b.Stats.MaxDurability:0} · 估值 {b.Stats.AppraisedValue} 克朗\n{stateHint}";
#endif

                if (AddFleetOption(options, oid, label, hex, col, detail, idx, templateMap, curReact))
                {
                    _optionBikeNetIds[oid] = b.NetId;
                    idx++;
                }
            }

#if HOBOBIKE_EN
            AddFleetOption(options, OptFleetBackToMain, "[Back]", "#BFB5A4",
                new Color(0.76f, 0.72f, 0.65f, 1f), "Return to main dialogue.", idx, templateMap, curReact);
#else
            AddFleetOption(options, OptFleetBackToMain, "[返回]", "#BFB5A4",
                new Color(0.76f, 0.72f, 0.65f, 1f), "返回主对话。", idx, templateMap, curReact);
#endif
        }

        private void BuildFleetBikeDetailPage(
            Il2CppSystem.Collections.Generic.List<FMC_Option> options,
            FMC_Map templateMap,
            FMC_Reaction curReact)
        {
            var bike = _cb.GetOwnedBikeByNetId(_selectedBikeNetId);
            if (bike == null || !bike.IsLaundered)
            {
                _pageMode = CustomPageMode.FleetList;
                _selectedBikeNetId = 0;
                BuildFleetListPage(options, templateMap, curReact);
                return;
            }

            options.Clear();
            _optionDetails.Clear();
            _optionColors.Clear();
            _optionBikeNetIds.Clear();

            var cfg = _cb.GetConfig();
            var st = bike.Stats;
            int rep = AntonBridge.GetAntonReputation();
            int cash = AntonBridge.GetPlayerCash();
            int sellPrice = AntonServiceCalculator.CalculateOwnedSellPrice(bike, rep);
            int custodyFee = AntonServiceCalculator.CalculateCustodyFee(st, rep);

            var owned = _cb.GetOwnedLaunderedBikes();
            int storedCount = 0;
            for (int i = 0; i < owned.Count; i++)
            {
                if (owned[i].IsStoredWithAnton) storedCount++;
            }

            bool isNearby = !bike.IsStoredWithAnton && _cb.IsBikeNearbyAnton(bike.NetId);
#if HOBOBIKE_EN
            string statusLine = bike.IsStoredWithAnton
                ? "Stored (safely kept by Anton)"
                : (isNearby ? "Not Stored (parked nearby)" : "Not Stored (parked elsewhere in town)");

            _activeSpeechOverride =
                $"{FormatBikeListName(bike)}.\n" +
                $"Tier: {st.TierDisplayName} | Speed: {st.TopSpeedMultiplier:0.00}x | Durability: {bike.Durability:0}/{st.MaxDurability:0} | Value: {st.AppraisedValue} cr\n" +
                $"Status: {statusLine}. What's the plan?";

            int idx = 0;
            if (!bike.IsStoredWithAnton)
            {
                bool canStore = isNearby && !bike.IsBeingRidden && storedCount < cfg.MaxAntonStoredBikes && cash >= custodyFee;
                string storeHex = canStore ? "#E8D5A8" : "#A69B8C";
                Color storeCol = canStore
                    ? new Color(0.91f, 0.84f, 0.66f, 1f)
                    : new Color(0.65f, 0.61f, 0.55f, 1f);

                string storeDetail;
                if (storedCount >= cfg.MaxAntonStoredBikes)
                    storeDetail = $"Storage full ({storedCount}/{cfg.MaxAntonStoredBikes}). Retrieve or sell one first.";
                else if (bike.IsBeingRidden)
                    storeDetail = "Cannot store while someone is riding this bike.";
                else if (!isNearby)
                    storeDetail = "Park this bike within 18m of Anton to store it.";
                else if (cash < custodyFee)
                    storeDetail = $"Not enough crowns (need {custodyFee} cr, have {cash} cr).";
                else
                    storeDetail = $"Pay {custodyFee} cr for Anton to store this bike ({storedCount}/{cfg.MaxAntonStoredBikes}), keeping it safe from thieves.";

                if (AddFleetOption(options, OptFleetStore, $"Store Bike ({custodyFee} cr)", storeHex, storeCol, storeDetail, idx, templateMap, curReact))
                    idx++;

                if (AddFleetOption(options, OptFleetSell, $"Sell Bike (+{sellPrice} cr)", "#E8D5A8",
                    new Color(0.91f, 0.84f, 0.66f, 1f),
                    $"Sell this legal bicycle to Anton for {sellPrice} crowns.", idx, templateMap, curReact))
                    idx++;
            }
            else
            {
                if (AddFleetOption(options, OptFleetRetrieve, "Retrieve Bike", "#E8D5A8",
                    new Color(0.91f, 0.84f, 0.66f, 1f),
                    "Bring this bike back outside Anton's spot with all stats, paint, durability, and name intact.", idx, templateMap, curReact))
                    idx++;

                if (AddFleetOption(options, OptFleetSell, $"Sell Bike (+{sellPrice} cr)", "#E8D5A8",
                    new Color(0.91f, 0.84f, 0.66f, 1f),
                    $"Sell this stored bicycle directly to Anton for {sellPrice} crowns.", idx, templateMap, curReact))
                    idx++;
            }

            AddFleetOption(options, OptFleetBackToList, "[Back]", "#BFB5A4",
                new Color(0.76f, 0.72f, 0.65f, 1f), "Return to bike list.", idx, templateMap, curReact);
#else
            string statusLine = bike.IsStoredWithAnton
                ? "已保管（安全停放于安东处）"
                : (isNearby ? "未保管（停在附近）" : "未保管（停在城中他处）");

            _activeSpeechOverride =
                $"{FormatBikeListName(bike)}。\n" +
                $"档次：{st.TierDisplayName} | 极速：{st.TopSpeedMultiplier:0.00}x | 耐久：{bike.Durability:0}/{st.MaxDurability:0} | 估值：{st.AppraisedValue} 克朗\n" +
                $"状态：{statusLine}。打算怎么处理？";

            int idx = 0;
            if (!bike.IsStoredWithAnton)
            {
                bool canStore = isNearby && !bike.IsBeingRidden && storedCount < cfg.MaxAntonStoredBikes && cash >= custodyFee;
                string storeHex = canStore ? "#E8D5A8" : "#A69B8C";
                Color storeCol = canStore
                    ? new Color(0.91f, 0.84f, 0.66f, 1f)
                    : new Color(0.65f, 0.61f, 0.55f, 1f);

                string storeDetail;
                if (storedCount >= cfg.MaxAntonStoredBikes)
                    storeDetail = $"保管位已满（{storedCount}/{cfg.MaxAntonStoredBikes}）。需先取走或卖掉一辆。";
                else if (bike.IsBeingRidden)
                    storeDetail = "车辆正在骑行中，无法保管。";
                else if (!isNearby)
                    storeDetail = "需将此车骑停到安东附近 18 米以内才可办理保管。";
                else if (cash < custodyFee)
                    storeDetail = $"克朗不足（需要 {custodyFee} 克朗，当前持有 {cash} 克朗）。";
                else
                    storeDetail = $"支付 {custodyFee} 克朗交由安东代为保管（{storedCount}/{cfg.MaxAntonStoredBikes}），免遭街头撬窃。";

                if (AddFleetOption(options, OptFleetStore, $"暂时保管（{custodyFee} 克朗）", storeHex, storeCol, storeDetail, idx, templateMap, curReact))
                    idx++;

                if (AddFleetOption(options, OptFleetSell, $"卖出（+{sellPrice} 克朗）", "#E8D5A8",
                    new Color(0.91f, 0.84f, 0.66f, 1f),
                    $"直接将此合法自行车卖给安东，立即获得 {sellPrice} 克朗并移出名下。", idx, templateMap, curReact))
                    idx++;
            }
            else
            {
                if (AddFleetOption(options, OptFleetRetrieve, "取出", "#E8D5A8",
                    new Color(0.91f, 0.84f, 0.66f, 1f),
                    "在安东门外取回此车，完整保留全部属性、涂装、耐久与名称。", idx, templateMap, curReact))
                    idx++;

                if (AddFleetOption(options, OptFleetSell, $"卖出（+{sellPrice} 克朗）", "#E8D5A8",
                    new Color(0.91f, 0.84f, 0.66f, 1f),
                    $"直接将保管中的此车卖给安东，立即获得 {sellPrice} 克朗。", idx, templateMap, curReact))
                    idx++;
            }

            AddFleetOption(options, OptFleetBackToList, "[返回]", "#BFB5A4",
                new Color(0.76f, 0.72f, 0.65f, 1f), "返回车辆列表。", idx, templateMap, curReact);
#endif
        }

        private void BuildFleetActionReplyPage(
            Il2CppSystem.Collections.Generic.List<FMC_Option> options,
            FMC_Map templateMap,
            FMC_Reaction curReact)
        {
            options.Clear();
            _optionDetails.Clear();
            _optionColors.Clear();
            _optionBikeNetIds.Clear();

#if HOBOBIKE_EN
            AddFleetOption(options, OptFleetReplyBack, "Okay.", "#EDE4D3",
                new Color(0.93f, 0.89f, 0.83f, 1f), "Return to bicycle management.", 0, templateMap, curReact);
            AddFleetOption(options, OptLeave, "Thanks. Later then.", "#BFB5A4",
                new Color(0.76f, 0.72f, 0.65f, 1f), "End conversation.", 1, templateMap, curReact);
#else
            AddFleetOption(options, OptFleetReplyBack, "好的。", "#EDE4D3",
                new Color(0.93f, 0.89f, 0.83f, 1f), "返回车辆管理。", 0, templateMap, curReact);
            AddFleetOption(options, OptLeave, "谢了。再会。", "#BFB5A4",
                new Color(0.76f, 0.72f, 0.65f, 1f), "结束对话。", 1, templateMap, curReact);
#endif
        }

        private void BuildRequestsReplyPage(
            GUIConversationReactionManager? reactMgr,
            Il2CppSystem.Collections.Generic.List<FMC_Option> options,
            FMC_Map templateMap,
            FMC_Reaction curReact)
        {
            options.Clear();
            _optionDetails.Clear();
            _optionColors.Clear();
            _optionBikeNetIds.Clear();

#if HOBOBIKE_EN
            var backOpt = TryBuildSafeCustomOption(OptBack, "Okay.", "#EDE4D3", 0, templateMap, curReact);
            if (backOpt != null)
            {
                _optionDetails[OptBack] = "Return to Request menu.";
                _optionColors[OptBack] = new Color(0.93f, 0.89f, 0.83f, 1f);
                options.Add(backOpt);

                var leaveOpt = TryBuildSafeCustomOption(OptLeave, "Thanks. Later then.", "#BFB5A4", 1, templateMap, curReact);
                if (leaveOpt != null)
                {
                    _optionDetails[OptLeave] = "End conversation.";
                    _optionColors[OptLeave] = new Color(0.76f, 0.72f, 0.65f, 1f);
                    options.Add(leaveOpt);
                }
            }
#else
            var backOpt = TryBuildSafeCustomOption(OptBack, "好的。", "#EDE4D3", 0, templateMap, curReact);
            if (backOpt != null)
            {
                _optionDetails[OptBack] = "返回请求列表。";
                _optionColors[OptBack] = new Color(0.93f, 0.89f, 0.83f, 1f);
                options.Add(backOpt);

                var leaveOpt = TryBuildSafeCustomOption(OptLeave, "谢了。再会。", "#BFB5A4", 1, templateMap, curReact);
                if (leaveOpt != null)
                {
                    _optionDetails[OptLeave] = "结束对话。";
                    _optionColors[OptLeave] = new Color(0.76f, 0.72f, 0.65f, 1f);
                    options.Add(leaveOpt);
                }
            }
#endif
            else
            {
                _pageMode = CustomPageMode.None;
                _activeSpeechOverride = null;
            }
        }

        // =========================================================================
        // Helpers
        // =========================================================================
        private static void SnapshotNonCustomOptions(
            Il2CppSystem.Collections.Generic.List<FMC_Option> source,
            List<FMC_Option> dest)
        {
            dest.Clear();
            for (int i = 0; i < source.Count; i++)
            {
                var o = source[i];
                if (o != null && (string.IsNullOrEmpty(o.id) || !o.id.StartsWith(OptionPrefix, StringComparison.Ordinal)))
                    dest.Add(o);
            }
        }

        /// <summary>
        /// Ironclad soft-lock guard: GUIConversationScrollListOptions.Load() indexes elements[0] and throws
        /// ArgumentOutOfRangeException if currentOptions is ever empty. Always guarantee at least one valid
        /// recovery/exit option so the player can NEVER get trapped in Anton's dialogue screen!
        /// </summary>
        private void EnsureNonEmptyOptionsFallback(
            Il2CppSystem.Collections.Generic.List<FMC_Option> options,
            FMC_Map templateMap,
            FMC_Reaction curReact,
            bool isMainPage,
            bool isRequestsPage)
        {
            if (options.Count > 0)
                return;

            var saved = isMainPage ? _savedId1VanillaOptions : (isRequestsPage ? _savedId17VanillaOptions : null);
            if (saved != null && saved.Count > 0)
            {
                for (int i = 0; i < saved.Count; i++)
                    options.Add(saved[i]);
                ReindexOptions(options);
                return;
            }

            BikePlugin.LogSource.LogWarning($"[AntonDlg] Options list was unexpectedly empty on {curReact.id} (mode={_pageMode}); injecting safe exit fallback.");
#if HOBOBIKE_EN
            AddFleetOption(options, OptLeave, "[Leave]", "#BFB5A4",
                new Color(0.76f, 0.72f, 0.65f, 1f), "End conversation.", 0, templateMap, curReact);
#else
            AddFleetOption(options, OptLeave, "再会。", "#BFB5A4",
                new Color(0.76f, 0.72f, 0.65f, 1f), "结束对话。", 0, templateMap, curReact);
#endif
            ReindexOptions(options);
        }

        private bool AddFleetOption(
            Il2CppSystem.Collections.Generic.List<FMC_Option> options,
            string id,
            string label,
            string hex,
            Color color,
            string detail,
            int index,
            FMC_Map templateMap,
            FMC_Reaction curReact)
        {
            var opt = TryBuildSafeCustomOption(id, label, hex, index, templateMap, curReact);
            if (opt == null)
                return false;

            _optionColors[id] = color;
            _optionDetails[id] = detail;
            options.Add(opt);
            return true;
        }

        private static string FormatBikeListName(WorldBikeState bike)
        {
            if (!string.IsNullOrWhiteSpace(bike.CustomName))
                return BikeLocale.NamedBikeWithTier(bike.CustomName, bike.Stats.Quality);
            return bike.GetDisplayName();
        }

        private static GUIConversationManager? ResolveAntonConversation()
        {
            var uiMgr = UIManager.Instance;
            if (uiMgr == null) return null;
            var guiMgr = uiMgr.GUIManager;
            if (guiMgr == null) return null;
            var guiConv = guiMgr.GUIConversation;
            if (guiConv == null || guiConv.myArchetype != NPCAttributes.Archetype.Specific_Anton)
                return null;
            return guiConv;
        }

        private static FMC_Map? ResolveTemplateMap(FMC_Reaction curReact, Il2CppSystem.Collections.Generic.List<FMC_Option> options)
        {
            FMC_Map? templateMap = curReact.fmc_Map;
            if (templateMap == null)
            {
                for (int i = 0; i < options.Count; i++)
                {
                    var o = options[i];
                    if (o != null && o.fmc_Map != null)
                    {
                        templateMap = o.fmc_Map;
                        break;
                    }
                }
            }
            if (templateMap == null)
                templateMap = ConversationManager.actualConversationTree;
            return templateMap;
        }

        private static void StripCustomOptions(Il2CppSystem.Collections.Generic.List<FMC_Option> options)
        {
            for (int i = options.Count - 1; i >= 0; i--)
            {
                var existing = options[i];
                if (existing != null && !string.IsNullOrEmpty(existing.id) &&
                    existing.id.StartsWith(OptionPrefix, StringComparison.Ordinal))
                {
                    options.RemoveAt(i);
                }
            }
        }

        private static void ReindexOptions(Il2CppSystem.Collections.Generic.List<FMC_Option> options)
        {
            for (int i = 0; i < options.Count; i++)
            {
                if (options[i] != null)
                    options[i].index = i;
            }
        }

        private static void RefreshConversationUi(GUIConversationManager? guiConv)
        {
            if (guiConv != null)
            {
                guiConv.isInAnimation = false;
                guiConv.ShowReaction(false);
            }
        }

        private static FMC_Option? TryBuildSafeCustomOption(
            string id,
            string label,
            string hexColor,
            int index,
            FMC_Map templateMap,
            FMC_Reaction parentReaction)
        {
            try
            {
                var opt = new FMC_Option(label, _isPlusOption: false, _hasPriority: true);
                opt.id = id;
                opt.t = label;
                opt.c = string.Empty;
                opt.modName = string.Empty;
                opt.col2 = hexColor;
                opt.nType = FMC_Node.NodeType.Option;
                opt.index = index;
                opt.fmc_Map = templateMap;
                opt.parentNode = parentReaction;
                opt.isInit = true;
                opt.conIsInit = true;
                opt.con = new FMC_Condition(string.Empty, false);
                opt.nextIndxs = new Il2CppSystem.Collections.Generic.List<int>();
                opt.rews = new Il2CppSystem.Collections.Generic.List<string>();
                opt.cc = new Il2CppSystem.Collections.Generic.List<string>();
                opt.clickCons = new Il2CppSystem.Collections.Generic.List<FMC_Condition>();
                opt.reacts = new Il2CppSystem.Collections.Generic.List<FMC_Reaction>();

                // Dry-run the EXACT vanilla ConversationManager.GetText + ActualizeText + MeetsClickableCondition
                // BEFORE exposing to vanilla UI so Anton's dialog can NEVER throw NRE or freeze!
                _ = ConversationManager.GetText(opt.id, opt.t, opt, string.Empty);
                _ = opt.ActualizeText();
                _ = opt.MeetsClickableCondition(true);
                return opt;
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogWarning($"[AntonDlg] Skipping option '{id}' after self-test failed: {ex.Message}");
                return null;
            }
        }
    }
}
