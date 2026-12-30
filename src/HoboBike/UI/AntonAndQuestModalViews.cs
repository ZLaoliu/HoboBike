using System;
using HoboBike.Core;
using TMPro;
using UnityEngine;

namespace HoboBike.UI
{
    /// <summary>
    /// Hobo-native charred-parchment choice modal shown ONLY when cracking a street bike while
    /// an Anton bike-stealing contract is active: [装入背包交差] or [直接骑走].
    /// </summary>
    public sealed class QuestOrRideModalView
    {
        private readonly GameObject _rootGo;
        private readonly BikeUiTheme.DirectButtonList _buttons = new();
        private readonly TextMeshProUGUI _descText;
        private Action<bool>? _onChosen;

        public bool IsOpen => _rootGo.activeSelf;

        public QuestOrRideModalView(BikeUiTheme theme, Transform canvasParent)
        {
            var cardImg = theme.CreateImage("HoboBike_QuestOrRideModal", canvasParent,
                theme.ParchmentPanelSprite ?? theme.WhiteSprite,
                theme.ParchmentPanelSprite != null ? Color.white : new Color(0.14f, 0.12f, 0.10f, 0.94f));
            _rootGo = cardImg.gameObject;
            var panel = cardImg.rectTransform;
            panel.anchorMin = new Vector2(0.5f, 0.5f);
            panel.anchorMax = new Vector2(0.5f, 0.5f);
            panel.pivot = new Vector2(0.5f, 0.5f);
            panel.sizeDelta = new Vector2(580f, 290f);

            bool hasParchment = theme.ParchmentPanelSprite != null;
            Color inkPrimary = hasParchment ? BikeUiTheme.InkDark : BikeUiTheme.Parchment;
            Color inkSub = hasParchment ? BikeUiTheme.InkSecondary : BikeUiTheme.TextMuted;

#if HOBOBIKE_EN
            var title = theme.CreateText("Title", panel, "Lock Cracked · Bike Contract Active", 20f, inkPrimary,
#else
            var title = theme.CreateText("Title", panel, "开锁成功 · 自行车合同进行中", 21f, inkPrimary,
#endif
                TextAlignmentOptions.Center, addOutlineShadow: !hasParchment);
            title.fontStyle = FontStyles.Bold;
            title.rectTransform.anchorMin = new Vector2(0, 1);
            title.rectTransform.anchorMax = new Vector2(1, 1);
            title.rectTransform.anchoredPosition = new Vector2(0f, -44f);
            title.rectTransform.sizeDelta = new Vector2(-60f, 32f);

            _descText = theme.CreateText("Desc", panel, "", 16.5f, inkSub,
                TextAlignmentOptions.Center, wordWrap: true, addOutlineShadow: !hasParchment);
            _descText.fontStyle = FontStyles.Bold;
            _descText.rectTransform.anchorMin = new Vector2(0, 0.5f);
            _descText.rectTransform.anchorMax = new Vector2(1, 0.5f);
            _descText.rectTransform.anchoredPosition = new Vector2(0f, 12f);
            _descText.rectTransform.sizeDelta = new Vector2(-76f, 72f);

#if HOBOBIKE_EN
            var btnBag = theme.CreateInkButton("BtnBag", panel, "Stash in Bag (Quest)", 15f,
#else
            var btnBag = theme.CreateInkButton("BtnBag", panel, "装入背包交差", 16f,
#endif
                new Color(1.0f, 0.95f, 0.85f, 0.96f), BikeUiTheme.Parchment, () => Choose(true), out var bg1, out _);
            _buttons.Register(btnBag, bg1, () => Choose(true));
            var r1 = btnBag.GetComponent<RectTransform>();
            r1.anchorMin = new Vector2(0, 0);
            r1.anchorMax = new Vector2(0.49f, 0);
            r1.pivot = new Vector2(0.5f, 0);
            r1.anchoredPosition = new Vector2(22f, 38f);
            r1.sizeDelta = new Vector2(-52f, 50f);

#if HOBOBIKE_EN
            var btnRide = theme.CreateInkButton("BtnRide", panel, "Hop On & Ride", 15f,
#else
            var btnRide = theme.CreateInkButton("BtnRide", panel, "直接跨上骑走", 16f,
#endif
                new Color(0.92f, 1.0f, 0.90f, 0.96f), BikeUiTheme.Parchment, () => Choose(false), out var bg2, out _);
            _buttons.Register(btnRide, bg2, () => Choose(false));
            var r2 = btnRide.GetComponent<RectTransform>();
            r2.anchorMin = new Vector2(0.51f, 0);
            r2.anchorMax = new Vector2(1f, 0);
            r2.pivot = new Vector2(0.5f, 0);
            r2.anchoredPosition = new Vector2(-22f, 38f);
            r2.sizeDelta = new Vector2(-52f, 50f);

            _rootGo.SetActive(false);
        }

        public void UpdatePointerInteraction() => _buttons.Update(IsOpen);

        public void Open(BikeStats stats, Action<bool> onChosen)
        {
            _onChosen = onChosen;
#if HOBOBIKE_EN
            _descText.text =
                $"{BikeLocale.BikeNounWithTier(stats.Quality)}  ·  Value {stats.AppraisedValue} cr  ·  Speed {stats.TopSpeedMultiplier:0.00}x\n" +
                $"Stash in your inventory for Anton, or ride off on it?";
#else
            _descText.text =
                $"{stats.TierDisplayName}自行车  ·  估值 {stats.AppraisedValue} 克朗  ·  极速 {stats.TopSpeedMultiplier:0.00}x\n" +
                $"装入背包交差，或直接骑走？";
#endif
            _rootGo.SetActive(true);
        }

        public void Close()
        {
            _onChosen = null;
            _rootGo.SetActive(false);
        }

        private void Choose(bool takeToInventory)
        {
            var cb = _onChosen;
            Close();
            cb?.Invoke(takeToInventory);
        }
    }
}
