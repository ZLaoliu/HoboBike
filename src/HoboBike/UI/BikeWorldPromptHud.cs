using System;
using HoboBike.Core;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace HoboBike.UI
{
    /// <summary>
    /// Distilled, Hobo-native borderless world HUD (zero black boxes, zero modern emojis, zero verbose bloat):
    /// 1) Bottom-center parked bike inspection & action prompt
    /// 2) Bottom-right compact riding telemetry (speed km/h, status, durability bar, key strip)
    /// 3) Top-center chase warning & transient toast
    /// </summary>
    public sealed class BikeWorldPromptHud
    {
        private readonly GameObject _promptRoot;
        private readonly TextMeshProUGUI _promptTitle;
        private readonly TextMeshProUGUI _promptBody;
        private readonly TextMeshProUGUI _promptActions;
        private readonly GameObject _impoundBarRoot;
        private readonly RectTransform _impoundBarFill;
        private readonly TextMeshProUGUI _impoundBarLabel;

        private readonly GameObject _rideRoot;
        private readonly TextMeshProUGUI _rideSpeedText;
        private readonly TextMeshProUGUI _rideStatusBadge;
        private readonly RectTransform _rideDurFill;
        private readonly Image _rideDurImg;
        private readonly TextMeshProUGUI _rideKeysHint;
        private readonly GameObject _chaseBannerRoot;
        private readonly TextMeshProUGUI _chaseBannerText;

        private readonly GameObject _toastRoot;
        private readonly TextMeshProUGUI _toastText;
        private float _toastHideAt;

        // Dirty-check caches to prevent per-frame TMP + Outline/Shadow Canvas mesh rebuilds and string GC!
        private string _lastPromptTitle = string.Empty;
        private string _lastPromptBody = string.Empty;
        private string _lastPromptActions = string.Empty;
        private string _lastImpoundLabel = string.Empty;
        private Color _lastPromptTitleColor = Color.clear;
        private Color _lastPromptActionsColor = Color.clear;
        private float _lastImpoundFill = -1f;

        // Parked bike snapshot cache so steady aiming allocates ZERO strings per frame!
        private bool _hasPromptBikeCache;
        private uint _cachedBikeNetId;
        private BikeLegalStatus _cachedBikeLegal;
        private bool _cachedBikeAllowTeammates;
        private bool _cachedBikeBusy;
        private bool _cachedBikeIsOwner;
        private int _cachedBikeDurInt;
        private int _cachedBobbyPins;
        private RideAccessResult _cachedAccess;
        private string _cachedBikeCustomName = string.Empty;
        private string _cachedBikeOwnerName = string.Empty;
        private int _cachedImpoundPct = -1;
        private bool _hasCatchThiefCache;
        private string _cachedThiefName = string.Empty;
        private string _cachedThiefBikeName = string.Empty;

        private int _lastRideSpeedKmh = -1;
        private bool _lastRideSprint;
        private bool _lastRideBroken;
        private string _lastRideStatus = string.Empty;
        private Color _lastRideStatusColor = Color.clear;
        private float _lastRideDurRatio = -1f;
        private Color _lastRideDurColor = Color.clear;
        private uint _lastRideBikeNetId;
        private bool _lastRideLaundered;
        private string _lastRideCustomName = string.Empty;
        private string _lastRideOwnerName = string.Empty;
        private int _lastEscapeTenths = -2;
        private string _lastChaseText = string.Empty;

        public BikeWorldPromptHud(BikeUiTheme theme, Transform canvasParent)
        {
            // 1. Borderless world interaction prompt
            var promptPanel = theme.CreatePanel("HoboBike_WorldPrompt", canvasParent, Color.clear);
            _promptRoot = promptPanel.gameObject;
            promptPanel.anchorMin = new Vector2(0.5f, 0f);
            promptPanel.anchorMax = new Vector2(0.5f, 0f);
            promptPanel.pivot = new Vector2(0.5f, 0f);
            promptPanel.anchoredPosition = new Vector2(0f, 128f);
#if HOBOBIKE_EN
            promptPanel.sizeDelta = new Vector2(740f, 140f);
#else
            promptPanel.sizeDelta = new Vector2(620f, 140f);
#endif

            _promptTitle = theme.CreateText("Title", promptPanel, "", 20f, BikeUiTheme.AccentGold, TextAlignmentOptions.Center);
            _promptTitle.fontStyle = FontStyles.Bold;
            _promptTitle.rectTransform.anchorMin = new Vector2(0, 1);
            _promptTitle.rectTransform.anchorMax = new Vector2(1, 1);
            _promptTitle.rectTransform.pivot = new Vector2(0.5f, 1);
            _promptTitle.rectTransform.anchoredPosition = new Vector2(0f, -2f);
            _promptTitle.rectTransform.sizeDelta = new Vector2(0f, 28f);

            _promptBody = theme.CreateText("Body", promptPanel, "", 15.5f, BikeUiTheme.Parchment, TextAlignmentOptions.Center, wordWrap: true);
            _promptBody.fontStyle = FontStyles.Bold;
            _promptBody.rectTransform.anchorMin = new Vector2(0, 1);
            _promptBody.rectTransform.anchorMax = new Vector2(1, 1);
            _promptBody.rectTransform.pivot = new Vector2(0.5f, 1);
            _promptBody.rectTransform.anchoredPosition = new Vector2(0f, -34f);
            _promptBody.rectTransform.sizeDelta = new Vector2(0f, 44f);

            _promptActions = theme.CreateText("Actions", promptPanel, "", 17f, BikeUiTheme.Parchment, TextAlignmentOptions.Center);
            _promptActions.fontStyle = FontStyles.Bold;
            _promptActions.rectTransform.anchorMin = new Vector2(0, 0);
            _promptActions.rectTransform.anchorMax = new Vector2(1, 0);
            _promptActions.rectTransform.pivot = new Vector2(0.5f, 0);
            _promptActions.rectTransform.anchoredPosition = new Vector2(0f, 6f);
            _promptActions.rectTransform.sizeDelta = new Vector2(0f, 26f);

            var impTrack = theme.CreatePanel("ImpoundTrack", promptPanel, new Color(0.16f, 0.04f, 0.04f, 0.72f));
            _impoundBarRoot = impTrack.gameObject;
            impTrack.anchorMin = new Vector2(0.14f, 0);
            impTrack.anchorMax = new Vector2(0.86f, 0);
            impTrack.pivot = new Vector2(0.5f, 0);
            impTrack.anchoredPosition = new Vector2(0f, 36f);
            impTrack.sizeDelta = new Vector2(0f, 20f);
            theme.AddBorder(impTrack, new Color(0.65f, 0.25f, 0.20f, 0.60f), 1.5f);

            var impFillImg = theme.CreateImage("Fill", impTrack, theme.WhiteSprite, BikeUiTheme.AccentRed);
            _impoundBarFill = impFillImg.rectTransform;
            _impoundBarFill.anchorMin = Vector2.zero;
            _impoundBarFill.anchorMax = new Vector2(0f, 1f);
            _impoundBarFill.offsetMin = Vector2.zero;
            _impoundBarFill.offsetMax = Vector2.zero;

            _impoundBarLabel = theme.CreateText("ImpLbl", impTrack, "", 13f, BikeUiTheme.Parchment, TextAlignmentOptions.Center);
            _impoundBarLabel.fontStyle = FontStyles.Bold;
            BikeUiTheme.StretchFill(_impoundBarLabel.rectTransform);
            _impoundBarRoot.SetActive(false);
            _promptRoot.SetActive(false);

            // 2. Borderless riding telemetry (bottom-right)
            var ridePanel = theme.CreatePanel("HoboBike_RideHud", canvasParent, Color.clear);
            _rideRoot = ridePanel.gameObject;
            ridePanel.anchorMin = new Vector2(1f, 0f);
            ridePanel.anchorMax = new Vector2(1f, 0f);
            ridePanel.pivot = new Vector2(1f, 0f);
            ridePanel.anchoredPosition = new Vector2(-28f, 74f);
#if HOBOBIKE_EN
            ridePanel.sizeDelta = new Vector2(480f, 114f);
#else
            ridePanel.sizeDelta = new Vector2(390f, 114f);
#endif

            _rideSpeedText = theme.CreateText("Speed", ridePanel, "0 km/h", 29f, BikeUiTheme.Parchment, TextAlignmentOptions.MidlineRight);
            _rideSpeedText.fontStyle = FontStyles.Bold;
            _rideSpeedText.rectTransform.anchorMin = new Vector2(0, 1);
            _rideSpeedText.rectTransform.anchorMax = new Vector2(1f, 1);
            _rideSpeedText.rectTransform.pivot = new Vector2(1, 1);
            _rideSpeedText.rectTransform.anchoredPosition = new Vector2(0f, -2f);
            _rideSpeedText.rectTransform.sizeDelta = new Vector2(0f, 38f);

            _rideStatusBadge = theme.CreateText("Legal", ridePanel, "", 15.5f, BikeUiTheme.AccentRed, TextAlignmentOptions.MidlineRight);
            _rideStatusBadge.fontStyle = FontStyles.Bold;
            _rideStatusBadge.rectTransform.anchorMin = new Vector2(0f, 1);
            _rideStatusBadge.rectTransform.anchorMax = new Vector2(1f, 1);
            _rideStatusBadge.rectTransform.pivot = new Vector2(1, 1);
            _rideStatusBadge.rectTransform.anchoredPosition = new Vector2(0f, -40f);
            _rideStatusBadge.rectTransform.sizeDelta = new Vector2(0f, 24f);

            var durTrack = theme.CreatePanel("DurTrack", ridePanel, new Color(0.06f, 0.05f, 0.04f, 0.62f));
            durTrack.anchorMin = new Vector2(0.32f, 0);
            durTrack.anchorMax = new Vector2(1f, 0);
            durTrack.anchoredPosition = new Vector2(0f, 34f);
            durTrack.sizeDelta = new Vector2(0f, 9f);
            theme.AddBorder(durTrack, new Color(0.55f, 0.46f, 0.34f, 0.40f), 1f);

            _rideDurImg = theme.CreateImage("DurFill", durTrack, theme.WhiteSprite, BikeUiTheme.AccentGreen);
            _rideDurFill = _rideDurImg.rectTransform;
            _rideDurFill.anchorMin = Vector2.zero;
            _rideDurFill.anchorMax = new Vector2(1f, 1f);
            _rideDurFill.offsetMin = Vector2.zero;
            _rideDurFill.offsetMax = Vector2.zero;

            _rideKeysHint = theme.CreateText("Keys", ridePanel,
#if HOBOBIKE_EN
                "Shift Sprint · Space Brake · B Bell · F Light · E Dismount",
                13.5f, BikeUiTheme.Parchment, TextAlignmentOptions.MidlineRight);
#else
                "Shift 冲刺 · Space 刹车 · B 铃 · F 灯 · E 下车",
                14f, BikeUiTheme.Parchment, TextAlignmentOptions.MidlineRight);
#endif
            _rideKeysHint.fontStyle = FontStyles.Bold;
            _rideKeysHint.rectTransform.anchorMin = new Vector2(0, 0);
            _rideKeysHint.rectTransform.anchorMax = new Vector2(1, 0);
            _rideKeysHint.rectTransform.anchoredPosition = new Vector2(0f, 8f);
            _rideKeysHint.rectTransform.sizeDelta = new Vector2(0f, 22f);

            // Top-center police chase warning
            var chasePanel = theme.CreatePanel("ChaseBanner", canvasParent, Color.clear);
            _chaseBannerRoot = chasePanel.gameObject;
            chasePanel.anchorMin = new Vector2(0.5f, 1f);
            chasePanel.anchorMax = new Vector2(0.5f, 1f);
            chasePanel.pivot = new Vector2(0.5f, 1f);
            chasePanel.anchoredPosition = new Vector2(0f, -18f);
            chasePanel.sizeDelta = new Vector2(680f, 40f);

            _chaseBannerText = theme.CreateText("ChaseText", chasePanel, "", 20f, BikeUiTheme.AccentRed, TextAlignmentOptions.Center);
            _chaseBannerText.fontStyle = FontStyles.Bold;
            BikeUiTheme.StretchFill(_chaseBannerText.rectTransform);
            _chaseBannerRoot.SetActive(false);
            _rideRoot.SetActive(false);

            // 3. Top-center transient toast
            var toastPanel = theme.CreatePanel("HoboBike_Toast", canvasParent, Color.clear);
            _toastRoot = toastPanel.gameObject;
            toastPanel.anchorMin = new Vector2(0.5f, 1f);
            toastPanel.anchorMax = new Vector2(0.5f, 1f);
            toastPanel.pivot = new Vector2(0.5f, 1f);
            toastPanel.anchoredPosition = new Vector2(0f, -64f);
            toastPanel.sizeDelta = new Vector2(780f, 52f);

            _toastText = theme.CreateText("ToastText", toastPanel, "", 18f, BikeUiTheme.AccentGold, TextAlignmentOptions.Center, wordWrap: true);
            _toastText.fontStyle = FontStyles.Bold;
            BikeUiTheme.StretchFill(_toastText.rectTransform);
            _toastRoot.SetActive(false);
        }

        public void ShowToast(string message, float durationSec = 4.0f, bool isUrgentRed = false)
        {
            _toastText.text = message;
            _toastText.color = isUrgentRed ? BikeUiTheme.AccentRed : BikeUiTheme.AccentGold;
            _toastHideAt = Time.unscaledTime + durationSec;
            _toastRoot.SetActive(true);
        }

        public void TickToast()
        {
            if (_toastRoot.activeSelf && Time.unscaledTime >= _toastHideAt)
                _toastRoot.SetActive(false);
        }

        public void HidePrompt()
        {
            if (_promptRoot.activeSelf)
                _promptRoot.SetActive(false);
            _hasPromptBikeCache = false;
            _hasCatchThiefCache = false;
        }

        private static void SetTextIfChanged(TextMeshProUGUI tmp, ref string cache, string value)
        {
            if (string.Equals(cache, value, StringComparison.Ordinal))
                return;
            cache = value;
            tmp.text = value;
        }

        private static void SetColorIfChanged(Graphic graphic, ref Color cache, Color value)
        {
            if (cache == value)
                return;
            cache = value;
            graphic.color = value;
        }

        public void ShowCatchThiefPrompt(string thiefName, string bikeName)
        {
            _hasPromptBikeCache = false;
            if (!_promptRoot.activeSelf) _promptRoot.SetActive(true);
            if (_impoundBarRoot.activeSelf) _impoundBarRoot.SetActive(false);

            string safeThief = thiefName ?? string.Empty;
            string safeBike = bikeName ?? string.Empty;
            if (_hasCatchThiefCache &&
                string.Equals(_cachedThiefName, safeThief, StringComparison.Ordinal) &&
                string.Equals(_cachedThiefBikeName, safeBike, StringComparison.Ordinal))
            {
                return;
            }

            _hasCatchThiefCache = true;
            _cachedThiefName = safeThief;
            _cachedThiefBikeName = safeBike;

#if HOBOBIKE_EN
            SetTextIfChanged(_promptTitle, ref _lastPromptTitle, $"THEFT IN PROGRESS · {safeThief}");
            SetColorIfChanged(_promptTitle, ref _lastPromptTitleColor, BikeUiTheme.AccentRed);
            SetTextIfChanged(_promptBody, ref _lastPromptBody, $"Picking the lock on your \"{safeBike}\"");
            SetTextIfChanged(_promptActions, ref _lastPromptActions, $"[{BikePlugin.Settings.InteractBikeKey.Value}] Call Police");
#else
            SetTextIfChanged(_promptTitle, ref _lastPromptTitle, $"盗车现行 · {safeThief}");
            SetColorIfChanged(_promptTitle, ref _lastPromptTitleColor, BikeUiTheme.AccentRed);
            SetTextIfChanged(_promptBody, ref _lastPromptBody, $"正在撬你的「{safeBike}」");
            SetTextIfChanged(_promptActions, ref _lastPromptActions, $"[{BikePlugin.Settings.InteractBikeKey.Value}] 呼叫巡警抓捕");
#endif
            SetColorIfChanged(_promptActions, ref _lastPromptActionsColor, BikeUiTheme.AccentGold);
        }

        public void ShowBikePrompt(WorldBikeState bike, string localPlayerId, RideAccessResult access, int bobbyPinCount)
        {
            _hasCatchThiefCache = false;
            if (bike == null)
            {
                HidePrompt();
                return;
            }

            if (!_promptRoot.activeSelf) _promptRoot.SetActive(true);

            int durInt = Mathf.RoundToInt(bike.Durability);
            int impoundPct = (!bike.IsLaundered && bike.PoliceImpoundProgress > 0.01f)
                ? Mathf.Clamp(Mathf.RoundToInt(bike.PoliceImpoundProgress * 100f), 0, 100)
                : -1;
            string customName = bike.CustomName ?? string.Empty;
            string ownerName = bike.OwnerDisplayName ?? string.Empty;
            bool isBusy = bike.IsBeingLockpicked || bike.IsBeingRidden;
            bool isOwnerNow = bike.IsLaundered && string.Equals(bike.OwnerPlayerId, localPlayerId, StringComparison.Ordinal);

            // Skip all string formatting when aiming at the exact same unchanged bike state!
            if (_hasPromptBikeCache &&
                _cachedBikeNetId == bike.NetId &&
                _cachedBikeLegal == bike.LegalStatus &&
                _cachedBikeAllowTeammates == bike.AllowTeammates &&
                _cachedBikeBusy == isBusy &&
                _cachedBikeIsOwner == isOwnerNow &&
                _cachedBikeDurInt == durInt &&
                _cachedBobbyPins == bobbyPinCount &&
                _cachedAccess == access &&
                _cachedImpoundPct == impoundPct &&
                string.Equals(_cachedBikeCustomName, customName, StringComparison.Ordinal) &&
                string.Equals(_cachedBikeOwnerName, ownerName, StringComparison.Ordinal))
            {
                return;
            }

            _hasPromptBikeCache = true;
            _cachedBikeNetId = bike.NetId;
            _cachedBikeLegal = bike.LegalStatus;
            _cachedBikeAllowTeammates = bike.AllowTeammates;
            _cachedBikeBusy = isBusy;
            _cachedBikeIsOwner = isOwnerNow;
            _cachedBikeDurInt = durInt;
            _cachedBobbyPins = bobbyPinCount;
            _cachedAccess = access;
            _cachedBikeCustomName = customName;
            _cachedBikeOwnerName = ownerName;
            _cachedImpoundPct = impoundPct;

            var st = bike.Stats;
            var kInt = BikePlugin.Settings.InteractBikeKey.Value;
            var kPerm = BikePlugin.Settings.ToggleTeammatePermKey.Value;
            var kRename = BikePlugin.Settings.RenameBikeKey.Value;
            var kUnstick = BikePlugin.Settings.UnstickBikeKey.Value;
            var kRepair = BikePlugin.Settings.EmergencyRepairKey.Value;

            if (bike.LegalStatus == BikeLegalStatus.StreetLocked)
            {
#if HOBOBIKE_EN
                SetTextIfChanged(_promptTitle, ref _lastPromptTitle, $"{BikeLocale.BikeNounWithTier(st.Quality)}  ·  {st.LockDisplayName} {st.LockStarsString}");
                SetColorIfChanged(_promptTitle, ref _lastPromptTitleColor, BikeUiTheme.AccentGold);
                string toolInfo = st.LockKind == BikeLockKind.HeavyULock
                    ? $"Needs Lockpick (Have {bobbyPinCount})"
                    : "Bare-hand Dial";
                SetTextIfChanged(_promptBody, ref _lastPromptBody, $"Est. Value {st.EstimatedValueBand}  ·  {toolInfo}");
                SetTextIfChanged(_promptActions, ref _lastPromptActions, $"[{kInt}] Pick Lock");
#else
                SetTextIfChanged(_promptTitle, ref _lastPromptTitle, $"{st.TierDisplayName}自行车  ·  {st.LockDisplayName} {st.LockStarsString}");
                SetColorIfChanged(_promptTitle, ref _lastPromptTitleColor, BikeUiTheme.AccentGold);
                string toolInfo = st.LockKind == BikeLockKind.HeavyULock
                    ? $"需发夹（持有 {bobbyPinCount}）"
                    : "徒手拨盘";
                SetTextIfChanged(_promptBody, ref _lastPromptBody, $"估值 {st.EstimatedValueBand}  ·  {toolInfo}");
                SetTextIfChanged(_promptActions, ref _lastPromptActions, $"[{kInt}] 撬锁");
#endif
                SetColorIfChanged(_promptActions, ref _lastPromptActionsColor, BikeUiTheme.Parchment);
                if (_impoundBarRoot.activeSelf) _impoundBarRoot.SetActive(false);
                return;
            }

            bool isLaundered = bike.IsLaundered;
            bool isOwner = isLaundered && string.Equals(bike.OwnerPlayerId, localPlayerId, StringComparison.Ordinal);

            SetColorIfChanged(_promptTitle, ref _lastPromptTitleColor, isLaundered ? BikeUiTheme.AccentGreen : BikeUiTheme.AccentOrange);
#if HOBOBIKE_EN
            string legalTag = isLaundered
                ? $"Legal · {ownerName}{(bike.AllowTeammates ? " · Shared" : "")}"
                : "Hot Stolen Bike";

            string bikeTitleName = !string.IsNullOrWhiteSpace(customName)
                ? BikeLocale.NamedBikeWithTier(customName, st.Quality)
                : BikeLocale.BikeNounWithTier(st.Quality);

            SetTextIfChanged(_promptTitle, ref _lastPromptTitle, $"{bikeTitleName}  ·  {st.AppraisedValue} cr  [{legalTag}]");
            SetTextIfChanged(_promptBody, ref _lastPromptBody, $"Speed {st.TopSpeedMultiplier:0.00}x  ·  Climb {st.AccelerationAndClimb:0.00}  ·  Efficiency {st.StaminaEfficiency:0.00}  ·  Durability {durInt}/{st.MaxDurability:0}");
#else
            string legalTag = isLaundered
                ? $"合法 · {ownerName}{(bike.AllowTeammates ? " · 可借骑" : "")}"
                : "非法黑车";

            string bikeTitleName = !string.IsNullOrWhiteSpace(customName)
                ? $"{customName.Trim()}（{st.TierDisplayName}）"
                : $"{st.TierDisplayName}自行车";

            SetTextIfChanged(_promptTitle, ref _lastPromptTitle, $"{bikeTitleName}  ·  {st.AppraisedValue} 克朗  [{legalTag}]");
            SetTextIfChanged(_promptBody, ref _lastPromptBody, $"极速 {st.TopSpeedMultiplier:0.00}x  ·  爬坡 {st.AccelerationAndClimb:0.00}  ·  省力 {st.StaminaEfficiency:0.00}  ·  耐久 {durInt}/{st.MaxDurability:0}");
#endif

            if (impoundPct >= 0)
            {
                if (!_impoundBarRoot.activeSelf) _impoundBarRoot.SetActive(true);
                float fill = Mathf.Clamp01(bike.PoliceImpoundProgress);
                if (Mathf.Abs(fill - _lastImpoundFill) > 0.003f)
                {
                    _lastImpoundFill = fill;
                    _impoundBarFill.anchorMax = new Vector2(fill, 1f);
                }
#if HOBOBIKE_EN
                SetTextIfChanged(_impoundBarLabel, ref _lastImpoundLabel, $"Police Impounding {impoundPct}%");
#else
                SetTextIfChanged(_impoundBarLabel, ref _lastImpoundLabel, $"巡警没收中 {impoundPct}%");
#endif
            }
            else if (_impoundBarRoot.activeSelf)
            {
                _impoundBarRoot.SetActive(false);
                _lastImpoundFill = -1f;
            }

#if HOBOBIKE_EN
            string extra = $"   [{kUnstick}] Unstick";
            if (bike.DurabilityRatio < 0.30f)
                extra += $"   [{kRepair}] Patch Chain (5 cr)";

            if (access == RideAccessResult.RequiresLockpickOwned)
            {
                SetTextIfChanged(_promptActions, ref _lastPromptActions, $"[{kInt}] Break Lock ({st.LockStarsString}){extra}");
                SetColorIfChanged(_promptActions, ref _lastPromptActionsColor, BikeUiTheme.AccentRed);
            }
            else if (access == RideAccessResult.OccupiedOrBusy)
            {
                SetTextIfChanged(_promptActions, ref _lastPromptActions, bike.IsBeingLockpicked
                    ? $"{bike.ActiveLockpickerName} is picking the lock"
                    : "In Use");
                SetColorIfChanged(_promptActions, ref _lastPromptActionsColor, BikeUiTheme.TextMuted);
            }
            else if (isOwner)
            {
                SetTextIfChanged(_promptActions, ref _lastPromptActions, $"[{kInt}] Ride   [{kRename}] Rename   [{kPerm}] Teammates{extra}");
                SetColorIfChanged(_promptActions, ref _lastPromptActionsColor, BikeUiTheme.AccentGreen);
            }
            else
            {
                SetTextIfChanged(_promptActions, ref _lastPromptActions, $"[{kInt}] Ride{extra}");
                SetColorIfChanged(_promptActions, ref _lastPromptActionsColor, isLaundered ? BikeUiTheme.AccentGreen : BikeUiTheme.AccentGold);
            }
#else
            string extra = $"   [{kUnstick}] 扶正";
            if (bike.DurabilityRatio < 0.30f)
                extra += $"   [{kRepair}] 应急修链(5克朗)";

            if (access == RideAccessResult.RequiresLockpickOwned)
            {
                SetTextIfChanged(_promptActions, ref _lastPromptActions, $"[{kInt}] 强撬 ({st.LockStarsString}){extra}");
                SetColorIfChanged(_promptActions, ref _lastPromptActionsColor, BikeUiTheme.AccentRed);
            }
            else if (access == RideAccessResult.OccupiedOrBusy)
            {
                SetTextIfChanged(_promptActions, ref _lastPromptActions, bike.IsBeingLockpicked
                    ? $"{bike.ActiveLockpickerName} 正在撬锁"
                    : "使用中");
                SetColorIfChanged(_promptActions, ref _lastPromptActionsColor, BikeUiTheme.TextMuted);
            }
            else if (isOwner)
            {
                SetTextIfChanged(_promptActions, ref _lastPromptActions, $"[{kInt}] 骑乘   [{kRename}] 命名   [{kPerm}] 队友权限{extra}");
                SetColorIfChanged(_promptActions, ref _lastPromptActionsColor, BikeUiTheme.AccentGreen);
            }
            else
            {
                SetTextIfChanged(_promptActions, ref _lastPromptActions, $"[{kInt}] 骑乘{extra}");
                SetColorIfChanged(_promptActions, ref _lastPromptActionsColor, isLaundered ? BikeUiTheme.AccentGreen : BikeUiTheme.AccentGold);
            }
#endif
        }

        public void UpdateRidingTelemetry(
            bool isRiding,
            WorldBikeState? bike,
            BikeKinematicsState kin,
            bool isChasedByPolice,
            float escapeSecondsLeft)
        {
            bool showRide = isRiding && bike != null;
            if (_rideRoot.activeSelf != showRide)
                _rideRoot.SetActive(showRide);

            if (showRide && bike != null)
            {
                int kmh = Mathf.RoundToInt(Mathf.Abs(kin.SpeedMps) * 3.6f);
                bool broken = bike.Durability <= 0.01f;
                if (kmh != _lastRideSpeedKmh || kin.IsSprintingActive != _lastRideSprint || broken != _lastRideBroken)
                {
                    _lastRideSpeedKmh = kmh;
                    _lastRideSprint = kin.IsSprintingActive;
                    _lastRideBroken = broken;
#if HOBOBIKE_EN
                    string sprintTag = kin.IsSprintingActive ? " <color=#D4A44C>[SPRINT]</color>" : "";
                    string brokenTag = broken ? " <color=#C43E32>[BROKEN]</color>" : "";
#else
                    string sprintTag = kin.IsSprintingActive ? " <color=#D4A44C>[冲刺]</color>" : "";
                    string brokenTag = broken ? " <color=#C43E32>[断链]</color>" : "";
#endif
                    _rideSpeedText.text = $"{kmh} km/h{sprintTag}{brokenTag}";
                }

                string customName = bike.CustomName ?? string.Empty;
                string ownerName = bike.OwnerDisplayName ?? string.Empty;
                if (_lastRideBikeNetId != bike.NetId ||
                    _lastRideLaundered != bike.IsLaundered ||
                    !string.Equals(_lastRideCustomName, customName, StringComparison.Ordinal) ||
                    !string.Equals(_lastRideOwnerName, ownerName, StringComparison.Ordinal))
                {
                    _lastRideBikeNetId = bike.NetId;
                    _lastRideLaundered = bike.IsLaundered;
                    _lastRideCustomName = customName;
                    _lastRideOwnerName = ownerName;

                    if (bike.IsLaundered)
                    {
#if HOBOBIKE_EN
                        string badge = !string.IsNullOrWhiteSpace(customName)
                            ? $"{customName.Trim()} · Legal"
                            : $"Legal · {ownerName}";
#else
                        string badge = !string.IsNullOrWhiteSpace(customName)
                            ? $"{customName.Trim()} · 合法"
                            : $"合法 · {ownerName}";
#endif
                        SetTextIfChanged(_rideStatusBadge, ref _lastRideStatus, badge);
                        SetColorIfChanged(_rideStatusBadge, ref _lastRideStatusColor, BikeUiTheme.AccentGreen);
                    }
                    else
                    {
#if HOBOBIKE_EN
                        SetTextIfChanged(_rideStatusBadge, ref _lastRideStatus, "Hot Stolen Bike");
#else
                        SetTextIfChanged(_rideStatusBadge, ref _lastRideStatus, "非法黑车");
#endif
                        SetColorIfChanged(_rideStatusBadge, ref _lastRideStatusColor, BikeUiTheme.AccentRed);
                    }
                }

                float durRatio = bike.DurabilityRatio;
                if (Mathf.Abs(durRatio - _lastRideDurRatio) > 0.002f)
                {
                    _lastRideDurRatio = durRatio;
                    _rideDurFill.anchorMax = new Vector2(durRatio, 1f);
                    Color durCol = durRatio > 0.45f ? BikeUiTheme.AccentGreen : (durRatio > 0.20f ? BikeUiTheme.AccentOrange : BikeUiTheme.AccentRed);
                    SetColorIfChanged(_rideDurImg, ref _lastRideDurColor, durCol);
                }
            }

            if (isChasedByPolice)
            {
                if (!_chaseBannerRoot.activeSelf) _chaseBannerRoot.SetActive(true);
                int tenths = escapeSecondsLeft > 0.1f ? Mathf.RoundToInt(escapeSecondsLeft * 10f) : -1;
                if (tenths != _lastEscapeTenths)
                {
                    _lastEscapeTenths = tenths;
#if HOBOBIKE_EN
                    string chaseMsg = tenths > 0
                        ? $"POLICE CHASE · Escaping {tenths * 0.1f:0.0}s"
                        : "POLICE CHASE · Break Line of Sight!";
#else
                    string chaseMsg = tenths > 0
                        ? $"巡警追捕中 · 脱战 {tenths * 0.1f:0.0}s"
                        : "巡警追捕中 · 甩开视线";
#endif
                    SetTextIfChanged(_chaseBannerText, ref _lastChaseText, chaseMsg);
                }
            }
            else if (_chaseBannerRoot.activeSelf)
            {
                _chaseBannerRoot.SetActive(false);
                _lastEscapeTenths = -2;
            }
        }
    }
}
