using System;
using System.Text;
using HoboBike.Core;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace HoboBike.UI
{
    /// <summary>
    /// Distilled Hobo-native charred-parchment bike naming dialog.
    /// Uses 100% verified unstripped UnityEngine.Input APIs (Input.inputString + Input.compositionString +
    /// Input.imeCompositionMode + Input.compositionCursorPos) paired with BikeUiTheme.DirectButtonList so
    /// Chinese/English IME typing and clicks are completely immune to Rewired blocking, EventSystem focus loss,
    /// and vanilla MouseController.mouseBarier raycast interception.
    /// </summary>
    public sealed class BikeRenameModalView
    {
        public const int MaxNameLength = 16;

        private readonly GameObject _rootGo;
        private readonly BikeUiTheme.DirectButtonList _buttons = new();
        private readonly RectTransform _inputBoxRt;
        private readonly Image _inputBoxBg;
        private readonly TextMeshProUGUI _subtitleText;
        private readonly TextMeshProUGUI _inputDisplayText;
        private readonly TextMeshProUGUI _charCountText;
        private readonly Il2CppStructArray<Vector3> _cornersBuffer = new(4);
        private readonly StringBuilder _renderSb = new(64);

        private string _buffer = string.Empty;
        private int _caretIndex;
        private bool _selectAllActive;
        private int _openedFrame = -1;
        private bool _wasComposingLastFrame;
        private float _imeCommitGraceUntil;
        private float _keyRepeatTimer;
        private KeyCode _repeatingKey = KeyCode.None;

        private bool _confirmClicked;
        private bool _clearClicked;
        private bool _cancelClicked;

        // Dirty-check cache so TMP only rebuilds mesh when content/caret/IME actually changes
        private string _lastRenderedDisplay = string.Empty;
        private int _lastRenderedCount = -1;
        private bool _lastSelectVisual;
        private int _lastScreenW = -1;
        private int _lastScreenH = -1;

        public bool IsOpen { get; private set; }
        public uint TargetBikeNetId { get; private set; }
        public bool IsImeComposing { get; private set; }

        public BikeRenameModalView(BikeUiTheme theme, Transform canvasParent)
        {
            var cardImg = theme.CreateImage("HoboBike_RenameModal", canvasParent,
                theme.ParchmentPanelSprite ?? theme.WhiteSprite,
                theme.ParchmentPanelSprite != null ? Color.white : new Color(0.14f, 0.12f, 0.10f, 0.95f));
            _rootGo = cardImg.gameObject;
            var panel = cardImg.rectTransform;
            panel.anchorMin = new Vector2(0.5f, 0.5f);
            panel.anchorMax = new Vector2(0.5f, 0.5f);
            panel.pivot = new Vector2(0.5f, 0.5f);
            panel.sizeDelta = new Vector2(560f, 304f);

            bool hasParchment = theme.ParchmentPanelSprite != null;
            Color inkPrimary = hasParchment ? BikeUiTheme.InkDark : BikeUiTheme.Parchment;
            Color inkSub = hasParchment ? BikeUiTheme.InkSecondary : BikeUiTheme.TextMuted;

            // Title
#if HOBOBIKE_EN
            var title = theme.CreateText("Title", panel, "Rename Bicycle", 22f, inkPrimary,
#else
            var title = theme.CreateText("Title", panel, "给自行车命名", 22f, inkPrimary,
#endif
                TextAlignmentOptions.Center, addOutlineShadow: !hasParchment);
            title.fontStyle = FontStyles.Bold;
            title.rectTransform.anchorMin = new Vector2(0, 1);
            title.rectTransform.anchorMax = new Vector2(1, 1);
            title.rectTransform.pivot = new Vector2(0.5f, 1);
            title.rectTransform.anchoredPosition = new Vector2(0f, -34f);
            title.rectTransform.sizeDelta = new Vector2(-64f, 32f);

            // Original bike subtitle
            _subtitleText = theme.CreateText("Subtitle", panel, "", 14.5f, inkSub,
                TextAlignmentOptions.Center, addOutlineShadow: !hasParchment);
            _subtitleText.fontStyle = FontStyles.Bold;
            _subtitleText.rectTransform.anchorMin = new Vector2(0, 1);
            _subtitleText.rectTransform.anchorMax = new Vector2(1, 1);
            _subtitleText.rectTransform.pivot = new Vector2(0.5f, 1);
            _subtitleText.rectTransform.anchoredPosition = new Vector2(0f, -68f);
            _subtitleText.rectTransform.sizeDelta = new Vector2(-72f, 24f);

            // Single-line charred-iron input well (high contrast, zero nested cards)
            _inputBoxRt = theme.CreatePanel("InputBox", panel, new Color(0.10f, 0.08f, 0.07f, 0.90f), raycastTarget: true);
            _inputBoxBg = _inputBoxRt.GetComponent<Image>();
            _inputBoxRt.anchorMin = new Vector2(0.5f, 0.5f);
            _inputBoxRt.anchorMax = new Vector2(0.5f, 0.5f);
            _inputBoxRt.pivot = new Vector2(0.5f, 0.5f);
            _inputBoxRt.anchoredPosition = new Vector2(0f, 8f);
            _inputBoxRt.sizeDelta = new Vector2(448f, 52f);
            theme.AddBorder(_inputBoxRt, new Color(0.74f, 0.58f, 0.30f, 0.85f), 1.6f);

            _inputDisplayText = theme.CreateText("InputText", _inputBoxRt, "", 20f, BikeUiTheme.Parchment,
                TextAlignmentOptions.MidlineLeft, wordWrap: false, addOutlineShadow: false);
            _inputDisplayText.fontStyle = FontStyles.Bold;
            BikeUiTheme.StretchFill(_inputDisplayText.rectTransform, 14f, 2f, 64f, 2f);

            _charCountText = theme.CreateText("CharCount", _inputBoxRt, $"0/{MaxNameLength}", 13.5f, BikeUiTheme.TextMuted,
                TextAlignmentOptions.MidlineRight, wordWrap: false, addOutlineShadow: false);
            _charCountText.fontStyle = FontStyles.Bold;
            _charCountText.rectTransform.anchorMin = new Vector2(1, 0);
            _charCountText.rectTransform.anchorMax = new Vector2(1, 1);
            _charCountText.rectTransform.pivot = new Vector2(1, 0.5f);
            _charCountText.rectTransform.anchoredPosition = new Vector2(-12f, 0f);
            _charCountText.rectTransform.sizeDelta = new Vector2(54f, 0f);

            // Bottom action strip: strictly 3 controls (1 Primary CTA + Clear + Cancel)
#if HOBOBIKE_EN
            var btnConfirm = theme.CreateInkButton("BtnConfirm", panel, "Confirm", 16f,
#else
            var btnConfirm = theme.CreateInkButton("BtnConfirm", panel, "确认命名", 16f,
#endif
                new Color(1.0f, 0.95f, 0.82f, 0.98f), BikeUiTheme.AccentGold, () => _confirmClicked = true, out var bgConfirm, out _);
            _buttons.Register(btnConfirm, bgConfirm, () => _confirmClicked = true);
            var rConfirm = btnConfirm.GetComponent<RectTransform>();
            rConfirm.anchorMin = new Vector2(0.5f, 0);
            rConfirm.anchorMax = new Vector2(0.5f, 0);
            rConfirm.pivot = new Vector2(0.5f, 0);
            rConfirm.anchoredPosition = new Vector2(-150f, 36f);
            rConfirm.sizeDelta = new Vector2(150f, 48f);

#if HOBOBIKE_EN
            var btnClear = theme.CreateInkButton("BtnClear", panel, "Clear", 15f,
#else
            var btnClear = theme.CreateInkButton("BtnClear", panel, "清除名称", 15f,
#endif
                new Color(0.92f, 0.90f, 0.86f, 0.94f), BikeUiTheme.Parchment, () => _clearClicked = true, out var bgClear, out _);
            _buttons.Register(btnClear, bgClear, () => _clearClicked = true);
            var rClear = btnClear.GetComponent<RectTransform>();
            rClear.anchorMin = new Vector2(0.5f, 0);
            rClear.anchorMax = new Vector2(0.5f, 0);
            rClear.pivot = new Vector2(0.5f, 0);
            rClear.anchoredPosition = new Vector2(4f, 36f);
            rClear.sizeDelta = new Vector2(134f, 48f);

#if HOBOBIKE_EN
            var btnCancel = theme.CreateInkButton("BtnCancel", panel, "Cancel [Esc]", 15f,
#else
            var btnCancel = theme.CreateInkButton("BtnCancel", panel, "取消 [Esc]", 15f,
#endif
                new Color(1.0f, 0.84f, 0.80f, 0.95f), BikeUiTheme.Parchment, () => _cancelClicked = true, out var bgCancel, out _);
            _buttons.Register(btnCancel, bgCancel, () => _cancelClicked = true);
            var rCancel = btnCancel.GetComponent<RectTransform>();
            rCancel.anchorMin = new Vector2(0.5f, 0);
            rCancel.anchorMax = new Vector2(0.5f, 0);
            rCancel.pivot = new Vector2(0.5f, 0);
            rCancel.anchoredPosition = new Vector2(152f, 36f);
            rCancel.sizeDelta = new Vector2(138f, 48f);

            _rootGo.SetActive(false);
        }

        public void Open(uint bikeNetId, string currentName, string fallbackTitle)
        {
            TargetBikeNetId = bikeNetId;
            _buffer = SanitizeInput(currentName);
            _caretIndex = _buffer.Length;
            _selectAllActive = _buffer.Length > 0;
            _openedFrame = Time.frameCount;
            _wasComposingLastFrame = false;
            _imeCommitGraceUntil = 0f;
            _keyRepeatTimer = 0f;
            _repeatingKey = KeyCode.None;
            _confirmClicked = false;
            _clearClicked = false;
            _cancelClicked = false;
            IsImeComposing = false;

            _subtitleText.text = string.IsNullOrWhiteSpace(fallbackTitle) ? string.Empty : fallbackTitle;
            _lastRenderedDisplay = string.Empty;
            _lastRenderedCount = -1;
            _lastSelectVisual = !_selectAllActive;

            IsOpen = true;
            _rootGo.SetActive(true);

            try { Input.imeCompositionMode = IMECompositionMode.On; } catch { }
            _lastScreenW = Screen.width;
            _lastScreenH = Screen.height;
            UpdateImeCursorPosition();
            RefreshDisplay(string.Empty);
        }

        public void Close()
        {
            if (!IsOpen && !_rootGo.activeSelf)
                return;

            IsOpen = false;
            IsImeComposing = false;
            TargetBikeNetId = 0;
            _confirmClicked = false;
            _clearClicked = false;
            _cancelClicked = false;
            _buttons.Update(false);
            _rootGo.SetActive(false);

            try { Input.imeCompositionMode = IMECompositionMode.Auto; } catch { }
        }

        /// <summary>
        /// Ticks button clicks, Chinese/English IME input, and caret navigation.
        /// Returns 0 while open, +1 when confirmed (committedName set, empty string clears custom name),
        /// or -1 when cancelled.
        /// </summary>
        public int TickAndHandleInput(out string committedName) =>
            TickAndHandleInput(out committedName, externalEscPressed: false);

        public int TickAndHandleInput(out string committedName, bool externalEscPressed)
        {
            committedName = string.Empty;
            if (!IsOpen)
                return 0;

            try
            {
                if (Input.imeCompositionMode != IMECompositionMode.On)
                    Input.imeCompositionMode = IMECompositionMode.On;
            }
            catch { }

            int sw = Screen.width;
            int sh = Screen.height;
            if (sw != _lastScreenW || sh != _lastScreenH)
            {
                _lastScreenW = sw;
                _lastScreenH = sh;
                UpdateImeCursorPosition();
            }
            _buttons.Update(true);

            if (_confirmClicked)
            {
                committedName = SanitizeInput(_buffer);
                Close();
                return +1;
            }

            if (_clearClicked)
            {
                committedName = string.Empty;
                Close();
                return +1;
            }

            if (_cancelClicked)
            {
                Close();
                return -1;
            }

            // Clicking inside the input box cancels select-all highlight and keeps caret at end
            if (Input.GetMouseButtonDown(0) &&
                RectTransformUtility.RectangleContainsScreenPoint(_inputBoxRt, Input.mousePosition, null))
            {
                _selectAllActive = false;
                _caretIndex = _buffer.Length;
            }

            string comp = string.Empty;
            try { comp = Input.compositionString ?? string.Empty; } catch { }
            bool composingNow = comp.Length > 0;
            IsImeComposing = composingNow;

            bool justEndedComposition = _wasComposingLastFrame && !composingNow;
            if (justEndedComposition)
                _imeCommitGraceUntil = Time.unscaledTime + 0.14f;

            bool confirmRequested = false;

            // Ignore inputString on the exact frame the rename key ([N]) opened this dialog
            if (Time.frameCount > _openedFrame)
            {
                string typed = string.Empty;
                try { typed = Input.inputString ?? string.Empty; } catch { }

                if (typed.Length > 0)
                {
                    for (int i = 0; i < typed.Length; i++)
                    {
                        char ch = typed[i];
                        if (ch == '\b')
                        {
                            if (!composingNow)
                                HandleBackspace();
                        }
                        else if (ch == '\r' || ch == '\n')
                        {
                            if (!composingNow && !justEndedComposition && Time.unscaledTime >= _imeCommitGraceUntil)
                                confirmRequested = true;
                        }
                        else if (IsAllowedChar(ch))
                        {
                            InsertChar(ch);
                        }
                    }
                }

                if (!composingNow && !justEndedComposition)
                {
                    bool ctrlHeld = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
                    if (ctrlHeld && Input.GetKeyDown(KeyCode.A))
                    {
                        _selectAllActive = _buffer.Length > 0;
                        _caretIndex = _buffer.Length;
                    }
                    else if (externalEscPressed || Input.GetKeyDown(KeyCode.Escape))
                    {
                        if (Time.unscaledTime >= _imeCommitGraceUntil)
                        {
                            _wasComposingLastFrame = false;
                            Close();
                            return -1;
                        }
                    }
                    else if (Time.unscaledTime >= _imeCommitGraceUntil &&
                             (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter)))
                    {
                        confirmRequested = true;
                    }
                    else
                    {
                        TickNavigationKeys();
                    }
                }
            }

            _wasComposingLastFrame = composingNow;

            if (confirmRequested)
            {
                committedName = SanitizeInput(_buffer);
                Close();
                return +1;
            }

            RefreshDisplay(comp);
            return 0;
        }

        private void TickNavigationKeys()
        {
            if (PollRepeatableKey(KeyCode.LeftArrow))
            {
                _selectAllActive = false;
                if (_caretIndex > 0) _caretIndex--;
            }
            else if (PollRepeatableKey(KeyCode.RightArrow))
            {
                _selectAllActive = false;
                if (_caretIndex < _buffer.Length) _caretIndex++;
            }
            else if (PollRepeatableKey(KeyCode.Delete))
            {
                if (_selectAllActive)
                {
                    _buffer = string.Empty;
                    _caretIndex = 0;
                    _selectAllActive = false;
                }
                else if (_caretIndex < _buffer.Length)
                {
                    _buffer = _buffer.Remove(_caretIndex, 1);
                }
            }
            else if (Input.GetKeyDown(KeyCode.Home))
            {
                _selectAllActive = false;
                _caretIndex = 0;
            }
            else if (Input.GetKeyDown(KeyCode.End))
            {
                _selectAllActive = false;
                _caretIndex = _buffer.Length;
            }
            else if (_repeatingKey != KeyCode.None && !Input.GetKey(_repeatingKey))
            {
                _repeatingKey = KeyCode.None;
            }
        }

        private bool PollRepeatableKey(KeyCode key)
        {
            if (Input.GetKeyDown(key))
            {
                _repeatingKey = key;
                _keyRepeatTimer = Time.unscaledTime + 0.36f;
                return true;
            }

            if (_repeatingKey == key && Input.GetKey(key) && Time.unscaledTime >= _keyRepeatTimer)
            {
                _keyRepeatTimer = Time.unscaledTime + 0.055f;
                return true;
            }

            return false;
        }

        private void HandleBackspace()
        {
            if (_selectAllActive)
            {
                _buffer = string.Empty;
                _caretIndex = 0;
                _selectAllActive = false;
                return;
            }

            if (_caretIndex > 0 && _buffer.Length > 0)
            {
                _buffer = _buffer.Remove(_caretIndex - 1, 1);
                _caretIndex--;
            }
        }

        private void InsertChar(char ch)
        {
            if (_selectAllActive)
            {
                _buffer = string.Empty;
                _caretIndex = 0;
                _selectAllActive = false;
            }

            if (_buffer.Length >= MaxNameLength)
                return;

            _caretIndex = Mathf.Clamp(_caretIndex, 0, _buffer.Length);
            _buffer = _buffer.Insert(_caretIndex, ch.ToString());
            _caretIndex++;
        }

        private static bool IsAllowedChar(char ch)
        {
            if (char.IsControl(ch)) return false;
            if (ch == '<' || ch == '>') return false; // Prevent TMP rich-text tag injection
            return true;
        }

        private static string SanitizeInput(string? raw)
        {
            string s = WorldBikeState.SanitizeCustomName(raw, MaxNameLength);
            if (s.IndexOf('<') >= 0 || s.IndexOf('>') >= 0)
                s = s.Replace("<", string.Empty).Replace(">", string.Empty).Trim();
            if (s.Length > MaxNameLength)
                s = s.Substring(0, MaxNameLength).Trim();
            return s;
        }

        private void UpdateImeCursorPosition()
        {
            try
            {
                _inputBoxRt.GetWorldCorners(_cornersBuffer);
                Vector3 bl = _cornersBuffer[0];
                // Input.compositionCursorPos uses top-left screen coordinates
                Input.compositionCursorPos = new Vector2(bl.x + 14f, Screen.height - bl.y + 6f);
            }
            catch { }
        }

        private void RefreshDisplay(string composition)
        {
            if (_lastSelectVisual != _selectAllActive)
            {
                _lastSelectVisual = _selectAllActive;
                _inputBoxBg.color = _selectAllActive
                    ? new Color(0.18f, 0.14f, 0.09f, 0.94f)
                    : new Color(0.10f, 0.08f, 0.07f, 0.90f);
            }

            int totalCount = _buffer.Length;
            if (_lastRenderedCount != totalCount)
            {
                _lastRenderedCount = totalCount;
                _charCountText.text = $"{totalCount}/{MaxNameLength}";
                _charCountText.color = totalCount >= MaxNameLength ? BikeUiTheme.AccentOrange : BikeUiTheme.TextMuted;
            }

            bool caretVisible = composition.Length > 0 || (((int)(Time.unscaledTime * 2.1f)) & 1) == 0;
            _renderSb.Clear();

            if (_buffer.Length == 0 && composition.Length == 0)
            {
                if (caretVisible)
                    _renderSb.Append("<color=#D6A64F>|</color>");
#if HOBOBIKE_EN
                _renderSb.Append("<color=#8C8274>Enter bike name (max 16 chars)...</color>");
#else
                _renderSb.Append("<color=#8C8274>输入中英文车名（最多16字）...</color>");
#endif
            }
            else
            {
                int split = Mathf.Clamp(_caretIndex, 0, _buffer.Length);
                if (_selectAllActive && composition.Length == 0)
                {
                    _renderSb.Append("<color=#F2D492>");
                    _renderSb.Append(_buffer);
                    _renderSb.Append("</color>");
                }
                else
                {
                    if (split > 0)
                        _renderSb.Append(_buffer, 0, split);
                    if (composition.Length > 0)
                    {
                        _renderSb.Append("<color=#E8C478><u>");
                        for (int i = 0; i < composition.Length; i++)
                        {
                            char c = composition[i];
                            if (c != '<' && c != '>') _renderSb.Append(c);
                        }
                        _renderSb.Append("</u></color>");
                    }
                    if (caretVisible)
                        _renderSb.Append("<color=#D6A64F>|</color>");
                    if (split < _buffer.Length)
                        _renderSb.Append(_buffer, split, _buffer.Length - split);
                }
            }

            string rendered = _renderSb.ToString();
            if (!string.Equals(_lastRenderedDisplay, rendered, StringComparison.Ordinal))
            {
                _lastRenderedDisplay = rendered;
                _inputDisplayText.text = rendered;
            }
        }
    }
}
