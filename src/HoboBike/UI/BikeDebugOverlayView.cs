using System;
using HoboBike.Core;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace HoboBike.UI
{
    public sealed class BikeDebugCallbacks
    {
        public Action OnToggleLockStats { get; init; } = null!;
        public Action OnRefillStats { get; init; } = null!;
        public Action OnAddCrowns { get; init; } = null!;
        public Action OnZeroCrowns { get; init; } = null!;
        public Action OnAddAntonRep { get; init; } = null!;
        public Action OnGiveBobbyPins { get; init; } = null!;
        public Action OnBoostSkills { get; init; } = null!;
        public Action OnToggleUnlockFreeRoam { get; init; } = null!;
        public Action<BikeQualityTier> OnSpawnBikeTier { get; init; } = null!;
        public Action OnDamageNearestBike { get; init; } = null!;
        public Action OnSummonPoliceNearby { get; init; } = null!;
        public Action OnTeleportToAnton { get; init; } = null!;
        public Action OnSimulateTheftAlert { get; init; } = null!;
        public Action OnCloseRequested { get; init; } = null!;
    }

    /// <summary>
    /// Temporary QA / Debug Testing Panel toggled by F9:
    /// provides one-click stat locking, Crowns, Anton reputation, bobbypins, skill boosts,
    /// instant 4-tier locked bike spawning, bike damaging, police summoning, teleport-to-Anton,
    /// and simulated unauthorized-theft alarm for full end-to-end testing on a fresh save.
    /// </summary>
    public sealed class BikeDebugOverlayView
    {
        private readonly GameObject _rootGo;
        private readonly RectTransform _rootRt;
        private readonly RectTransform _headerRt;
        private readonly RectTransform _closeRt;
        private readonly BikeUiTheme.DirectButtonList _buttons = new();
        private readonly TextMeshProUGUI _telemetryText;
        private readonly Image _lockBtnBg;
        private readonly TextMeshProUGUI _lockBtnLbl;
        private readonly Image _unlockBtnBg;
        private readonly TextMeshProUGUI _unlockBtnLbl;
        private readonly TextMeshProUGUI _resultText;

        private bool _dragging;
        private Vector2 _dragStartMouse;
        private Vector2 _dragStartPos;

        private static readonly Color BgActive = new(0.18f, 0.52f, 0.30f, 0.96f);
        private static readonly Color BgNormal = new(0.16f, 0.21f, 0.28f, 0.94f);
        private static readonly Color BgWarn = new(0.56f, 0.22f, 0.16f, 0.95f);
        private static readonly Color BgGold = new(0.54f, 0.40f, 0.12f, 0.95f);

        public bool IsOpen => _rootGo.activeSelf;

        public BikeDebugOverlayView(BikeUiTheme theme, Transform canvasParent, BikeDebugCallbacks cb)
        {
            var root = theme.CreatePanel("HoboBike_DebugPanel", canvasParent, BikeUiTheme.PanelBg, raycastTarget: true);
            _rootRt = root;
            _rootGo = root.gameObject;
            root.anchorMin = new Vector2(0f, 1f);
            root.anchorMax = new Vector2(0f, 1f);
            root.pivot = new Vector2(0f, 1f);
            root.anchoredPosition = new Vector2(22f, -22f);
#if HOBOBIKE_EN
            root.sizeDelta = new Vector2(440f, 540f);
#else
            root.sizeDelta = new Vector2(390f, 540f);
#endif
            theme.AddBorder(root, BikeUiTheme.AccentCyan, 1.8f);

            // Header (draggable!)
            var hdr = theme.CreatePanel("Header", root, new Color(0.04f, 0.07f, 0.11f, 0.98f));
            _headerRt = hdr;
            hdr.anchorMin = new Vector2(0, 1);
            hdr.anchorMax = new Vector2(1, 1);
            hdr.pivot = new Vector2(0.5f, 1);
            hdr.sizeDelta = new Vector2(0f, 38f);

#if HOBOBIKE_EN
            var title = theme.CreateText("Title", hdr, "HoboBike QA Debug Panel [F9 · Drag]", 13.5f, BikeUiTheme.AccentCyan, TextAlignmentOptions.MidlineLeft);
#else
            var title = theme.CreateText("Title", hdr, "🛠 HoboBike 测试调试面板 [F9 可拖动]", 14f, BikeUiTheme.AccentCyan, TextAlignmentOptions.MidlineLeft);
#endif
            title.fontStyle = FontStyles.Bold;
            title.rectTransform.anchorMin = new Vector2(0, 0);
            title.rectTransform.anchorMax = new Vector2(0.84f, 1);
            title.rectTransform.offsetMin = new Vector2(12f, 0f);
            title.rectTransform.offsetMax = Vector2.zero;

            var closeBtn = theme.CreateButton("Close", hdr, "×", 16f, BgWarn, Color.white, cb.OnCloseRequested, out var closeBg, out _);
            _buttons.Register(closeBtn, closeBg, cb.OnCloseRequested);
            var cRt = closeBtn.GetComponent<RectTransform>();
            _closeRt = cRt;
            cRt.anchorMin = new Vector2(1, 0.5f);
            cRt.anchorMax = new Vector2(1, 0.5f);
            cRt.anchoredPosition = new Vector2(-18f, 0f);
            cRt.sizeDelta = new Vector2(26f, 26f);

            // Telemetry status readout
            _telemetryText = theme.CreateText("Telemetry", root, "", 12f, BikeUiTheme.TextPrimary, TextAlignmentOptions.TopLeft, wordWrap: true);
            _telemetryText.rectTransform.anchorMin = new Vector2(0, 1);
            _telemetryText.rectTransform.anchorMax = new Vector2(1, 1);
            _telemetryText.rectTransform.pivot = new Vector2(0.5f, 1);
            _telemetryText.rectTransform.anchoredPosition = new Vector2(0f, -44f);
            _telemetryText.rectTransform.sizeDelta = new Vector2(-24f, 56f);

            float y = -106f;
#if HOBOBIKE_EN
            AddSectionHeader(theme, root, "1. Stats / Crowns / Trust / Items", ref y);
            CreateHalfBtn(theme, root, y, true, "Lock All Stats: OFF", BgNormal, cb.OnToggleLockStats, out _lockBtnBg, out _lockBtnLbl);
            CreateHalfBtn(theme, root, y, false, "Refill All Stats", BgNormal, cb.OnRefillStats, out _, out _);
            y -= 33f;
            AddButtonRow(theme, root, ref y,
                ("+2000 Crowns", BgGold, cb.OnAddCrowns),
                ("Zero Cash (Test Shortfall)", BgWarn, cb.OnZeroCrowns));
            AddButtonRow(theme, root, ref y,
                ("Anton Trust +30", BgGold, cb.OnAddAntonRep),
                ("+10 Lockpicks", BgNormal, cb.OnGiveBobbyPins));
            AddSingleButton(theme, root, ref y, "Lockpicking & Stealing +2 Lv", BgNormal, cb.OnBoostSkills);

            y -= 6f;
            AddSectionHeader(theme, root, "2. Free-Roam Unlock & Spawn Test Bikes", ref y);
            AddSingleButtonWithRefs(theme, root, ref y, "Free-Roam Theft: LOCKED (Click to Toggle)", BgNormal, cb.OnToggleUnlockFreeRoam, out _unlockBtnBg, out _unlockBtnLbl);
            AddButtonRow(theme, root, ref y,
                ("Spawn Rusty ★", BgNormal, () => cb.OnSpawnBikeTier(BikeQualityTier.Rusty)),
                ("Spawn Street ★★", BgNormal, () => cb.OnSpawnBikeTier(BikeQualityTier.Street)));
            AddButtonRow(theme, root, ref y,
                ("Spawn Sport ★★★", BgGold, () => cb.OnSpawnBikeTier(BikeQualityTier.Sport)),
                ("Spawn Luxury ★★★★", BgGold, () => cb.OnSpawnBikeTier(BikeQualityTier.Luxury)));
            AddSingleButton(theme, root, ref y, "Damage Nearest Bike to 15% (Test Repair)", BgWarn, cb.OnDamageNearestBike);

            y -= 6f;
            AddSectionHeader(theme, root, "3. Police / Anton / Co-op Theft Alarm", ref y);
            AddButtonRow(theme, root, ref y,
                ("Summon Patrol Cop (13m)", BgWarn, cb.OnSummonPoliceNearby),
                ("Teleport + Bike to Anton", BgActive, cb.OnTeleportToAnton));
            AddSingleButton(theme, root, ref y, "Simulate Thief Picking My Laundered Bike", BgWarn, cb.OnSimulateTheftAlert);

            _resultText = theme.CreateText("Result", root, "Press F9 anytime to hide this debug panel.", 12f, BikeUiTheme.AccentGold, TextAlignmentOptions.Center, wordWrap: true);
#else
            AddSectionHeader(theme, root, "1. 生存状态 / 金币 / 好感 / 道具", ref y);
            CreateHalfBtn(theme, root, y, true, "锁全部状态: 关", BgNormal, cb.OnToggleLockStats, out _lockBtnBg, out _lockBtnLbl);
            CreateHalfBtn(theme, root, y, false, "一键补满状态", BgNormal, cb.OnRefillStats, out _, out _);
            y -= 33f;
            AddButtonRow(theme, root, ref y,
                ("+2000 克朗", BgGold, cb.OnAddCrowns),
                ("清零现金(测欠款加刑)", BgWarn, cb.OnZeroCrowns));
            AddButtonRow(theme, root, ref y,
                ("安东好感 +30", BgGold, cb.OnAddAntonRep),
                ("+10 枚开锁器/发夹", BgNormal, cb.OnGiveBobbyPins));
            AddSingleButton(theme, root, ref y, "撬锁 & 偷窃技能各 +2 级", BgNormal, cb.OnBoostSkills);

            y -= 6f;
            AddSectionHeader(theme, root, "2. 自行车解锁与原地刷车测试", ref y);
            AddSingleButtonWithRefs(theme, root, ref y, "自由偷车解锁状态: 未解锁（点此切换）", BgNormal, cb.OnToggleUnlockFreeRoam, out _unlockBtnBg, out _unlockBtnLbl);
            AddButtonRow(theme, root, ref y,
                ("刷 破旧★ (拨盘锁)", BgNormal, () => cb.OnSpawnBikeTier(BikeQualityTier.Rusty)),
                ("刷 街头★★ (联动拨盘)", BgNormal, () => cb.OnSpawnBikeTier(BikeQualityTier.Street)));
            AddButtonRow(theme, root, ref y,
                ("刷 运动★★★ (U型锁)", BgGold, () => cb.OnSpawnBikeTier(BikeQualityTier.Sport)),
                ("刷 豪华★★★★ (防撬U锁)", BgGold, () => cb.OnSpawnBikeTier(BikeQualityTier.Luxury)));
            AddSingleButton(theme, root, ref y, "把附近车辆耐久打残至 15%（测抢修/修车）", BgWarn, cb.OnDamageNearestBike);

            y -= 6f;
            AddSectionHeader(theme, root, "3. 警察执法 / 安东洗白 / 联机报警模拟", ref y);
            AddButtonRow(theme, root, ref y,
                ("召最近巡警至 13m 外", BgWarn, cb.OnSummonPoliceNearby),
                ("带车传送至安东旁", BgActive, cb.OnTeleportToAnton));
            AddSingleButton(theme, root, ref y, "模拟联机：他人正在强撬我的洗白车（测警报与报警）", BgWarn, cb.OnSimulateTheftAlert);

            _resultText = theme.CreateText("Result", root, "按 F9 可随时收起本调试面板。", 12f, BikeUiTheme.AccentGold, TextAlignmentOptions.Center, wordWrap: true);
#endif
            _resultText.fontStyle = FontStyles.Bold;
            _resultText.rectTransform.anchorMin = new Vector2(0, 0);
            _resultText.rectTransform.anchorMax = new Vector2(1, 0);
            _resultText.rectTransform.pivot = new Vector2(0.5f, 0);
            _resultText.rectTransform.anchoredPosition = new Vector2(0f, 8f);
            _resultText.rectTransform.sizeDelta = new Vector2(-20f, 32f);

            _rootGo.SetActive(false);
        }

        public void SetOpen(bool open)
        {
            if (!open) _dragging = false;
            if (_rootGo.activeSelf != open)
                _rootGo.SetActive(open);
        }

        public void UpdatePointerInteraction()
        {
            _buttons.Update(IsOpen);
            if (!IsOpen)
            {
                _dragging = false;
                return;
            }

            Vector2 mp = Input.mousePosition;
            if (!_dragging && Input.GetMouseButtonDown(0))
            {
                bool overHdr = RectTransformUtility.RectangleContainsScreenPoint(_headerRt, mp, null);
                bool overClose = RectTransformUtility.RectangleContainsScreenPoint(_closeRt, mp, null);
                if (overHdr && !overClose)
                {
                    _dragging = true;
                    _dragStartMouse = mp;
                    _dragStartPos = _rootRt.anchoredPosition;
                }
            }
            else if (_dragging)
            {
                if (!Input.GetMouseButton(0))
                {
                    _dragging = false;
                }
                else
                {
                    float scale = _rootRt.lossyScale.x > 0.01f ? _rootRt.lossyScale.x : 1f;
                    Vector2 delta = (mp - _dragStartMouse) / scale;
                    _rootRt.anchoredPosition = _dragStartPos + delta;
                }
            }
        }

        public void ShowStatus(string message)
        {
            _resultText.text = message;
        }

        public void RefreshTelemetry(
            bool statsLocked,
            bool freeRoamUnlocked,
            int totalBikes,
            int activeCops,
            int antonRep,
            int cash,
            int pins,
            int lpSkill)
        {
            if (!IsOpen) return;

#if HOBOBIKE_EN
            _telemetryText.text =
                $"Cash: <color=#F2C247>{cash} cr</color>  |  Anton Trust: <color=#59D984>{antonRep}</color>  |  Picks: {pins}  |  Lockpick Lv.{lpSkill}\n" +
                $"World Bikes: {totalBikes}  |  Active Cops: {activeCops}  |  Free-Roam: {(freeRoamUnlocked ? "<color=#59D984>UNLOCKED</color>" : "<color=#E85555>LOCKED</color>")}";

            _buttons.SetBaseColor(_lockBtnBg, statsLocked ? BgActive : BgNormal);
            _lockBtnLbl.text = statsLocked ? "Lock All Stats: ON" : "Lock All Stats: OFF";

            _buttons.SetBaseColor(_unlockBtnBg, freeRoamUnlocked ? BgActive : BgNormal);
            _unlockBtnLbl.text = freeRoamUnlocked ? "Free-Roam Theft: UNLOCKED (Click to Lock)" : "Free-Roam Theft: LOCKED (Click to Unlock)";
#else
            _telemetryText.text =
                $"现金: <color=#F2C247>{cash} cr</color>  |  安东好感: <color=#59D984>{antonRep}</color>  |  发夹: {pins}  |  撬锁Lv.{lpSkill}\n" +
                $"世界自行车: {totalBikes} 辆  |  地图活跃巡警: {activeCops} 名  |  解锁: {(freeRoamUnlocked ? "<color=#59D984>已解锁</color>" : "<color=#E85555>未解锁</color>")}";

            _buttons.SetBaseColor(_lockBtnBg, statsLocked ? BgActive : BgNormal);
            _lockBtnLbl.text = statsLocked ? "✓ 锁全部状态: 开" : "锁全部状态: 关";

            _buttons.SetBaseColor(_unlockBtnBg, freeRoamUnlocked ? BgActive : BgNormal);
            _unlockBtnLbl.text = freeRoamUnlocked ? "✓ 自由偷车已解锁（点击锁定）" : "当前未解锁自由偷车（点此强制解锁）";
#endif
        }

        private static void AddSectionHeader(BikeUiTheme theme, RectTransform root, string text, ref float y)
        {
            var t = theme.CreateText($"Sec_{text}", root, text, 12f, BikeUiTheme.AccentCyan, TextAlignmentOptions.MidlineLeft);
            t.fontStyle = FontStyles.Bold;
            t.rectTransform.anchorMin = new Vector2(0, 1);
            t.rectTransform.anchorMax = new Vector2(1, 1);
            t.rectTransform.pivot = new Vector2(0.5f, 1);
            t.rectTransform.anchoredPosition = new Vector2(0f, y);
            t.rectTransform.sizeDelta = new Vector2(-24f, 18f);
            y -= 22f;
        }

        private void AddSingleButton(BikeUiTheme theme, RectTransform root, ref float y, string label, Color bg, Action onClick)
        {
            AddSingleButtonWithRefs(theme, root, ref y, label, bg, onClick, out _, out _);
        }

        private void AddSingleButtonWithRefs(
            BikeUiTheme theme, RectTransform root, ref float y, string label, Color bg, Action onClick,
            out Image bgImg, out TextMeshProUGUI lbl)
        {
            var btn = theme.CreateButton($"Btn_{label}", root, label, 12.2f, bg, Color.white, onClick, out bgImg, out lbl);
            _buttons.Register(btn, bgImg, onClick);
            lbl.fontStyle = FontStyles.Bold;
            var rt = btn.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0, 1);
            rt.anchorMax = new Vector2(1, 1);
            rt.pivot = new Vector2(0.5f, 1);
            rt.anchoredPosition = new Vector2(0f, y);
            rt.sizeDelta = new Vector2(-24f, 28f);
            y -= 33f;
        }

        private void AddButtonRow(
            BikeUiTheme theme, RectTransform root, ref float y,
            (string Label, Color Bg, Action Click) left,
            (string Label, Color Bg, Action Click) right)
        {
            CreateHalfBtn(theme, root, y, true, left.Label, left.Bg, left.Click, out _, out _);
            CreateHalfBtn(theme, root, y, false, right.Label, right.Bg, right.Click, out _, out _);
            y -= 33f;
        }

        private void CreateHalfBtn(
            BikeUiTheme theme, RectTransform root, float y, bool isLeft,
            string label, Color bg, Action onClick, out Image bgImg, out TextMeshProUGUI lbl)
        {
            var btn = theme.CreateButton($"HBtn_{label}", root, label, 12f, bg, Color.white, onClick, out bgImg, out lbl);
            _buttons.Register(btn, bgImg, onClick);
            lbl.fontStyle = FontStyles.Bold;
            var rt = btn.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(isLeft ? 0f : 0.51f, 1f);
            rt.anchorMax = new Vector2(isLeft ? 0.49f : 1f, 1f);
            rt.pivot = new Vector2(0.5f, 1f);
            rt.anchoredPosition = new Vector2(isLeft ? 6f : -6f, y);
            rt.sizeDelta = new Vector2(-12f, 28f);
        }
    }
}
