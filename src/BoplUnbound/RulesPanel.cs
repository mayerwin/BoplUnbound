using System;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace BoplUnbound
{
    /// <summary>
    /// The rules, top right, wherever players choose their abilities: both character select screens, and the
    /// screen between two rounds. A canvas of our own in the game's font and colours, worked with the mouse;
    /// clicks on it are kept from the game underneath.
    /// </summary>
    internal class RulesPanel : MonoBehaviour
    {
        private const float Width = 372f, RowHeight = 46f, Top = 44f, Pad = 18f;

        private static readonly Color Fill = new Color32(33, 153, 240, 255), Border = new Color32(21, 88, 138, 255),
            Ink = new Color32(18, 78, 124, 255), Orange = new Color32(214, 98, 62, 255), White = Color.white;

        private static RulesPanel _panel;
        private static bool _inLobby, _onlineLobby;

        private RectTransform _box;
        private TextMeshProUGUI _title, _note, _reset;
        private readonly TextMeshProUGUI[] _labels = new TextMeshProUGUI[RuleSet.Count], _values = new TextMeshProUGUI[RuleSet.Count];
        private readonly Image[] _less = new Image[RuleSet.Count], _more = new Image[RuleSet.Count];
        private RuleSet _drawn;
        private string _drawnNote;
        private bool _drawnMayChange, _online;

        static RulesPanel()
        {
            SceneManager.sceneLoaded += (scene, mode) => { if (mode == LoadSceneMode.Single) Entered(scene.name); };
            Entered(SceneManager.GetActiveScene().name);
        }

        private static void Entered(string scene)
        {
            _onlineLobby = scene == "ChSelect_online";
            _inLobby = _onlineLobby || scene == "CharacterSelect";
            if (_inLobby || scene == "MainMenu") Rules.BackInMenus();
        }

        /// <summary>Every frame: is this a moment to show it?</summary>
        internal static void Tick()
        {
            bool show = _inLobby || BetweenRounds();
            if (_panel == null)
            {
                if (!show || !Plugin.ShowPanel.Value) return;
                var font = FindFont();
                if (font == null) return;   // the scene isn't up yet
                var go = new GameObject("BoplUnboundRules", typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
                DontDestroyOnLoad(go);
                _panel = go.AddComponent<RulesPanel>();
                _panel.Build(font);
            }
            if (_panel.gameObject.activeSelf != show) _panel.gameObject.SetActive(show);
        }

        private static bool BetweenRounds()
        {
            if (!GameSessionHandler.GameIsPaused || GameLobby.isPlayingAReplay) return false;
            var results = WinnerTriangleCanvas.instance;
            return results != null && results.charStatsList != null && results.charStatsList.isActiveAndEnabled;
        }

        private static TMP_FontAsset FindFont()
        {
            foreach (var t in FindObjectsOfType<TextMeshProUGUI>())
                if (t.font != null && !t.font.name.StartsWith("LiberationSans")) return t.font;
            return null;
        }

        // ---------------------------------------------------------------- building it

        private void Build(TMP_FontAsset font)
        {
            var canvas = GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 500;
            var scaler = GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920, 1080);
            scaler.matchWidthOrHeight = 1f;

            var round = Rounded(26, 5);
            var plain = Rounded(14, 0);
            _box = Child("Box", transform);
            _box.anchorMin = _box.anchorMax = _box.pivot = Vector2.one;
            _box.anchoredPosition = new Vector2(-24f, -64f);
            var back = _box.gameObject.AddComponent<Image>();
            back.sprite = round;
            back.type = Image.Type.Sliced;

            _title = Text(font, _box, "rules", 27f, TextAlignmentOptions.Left, Pad, 8f, 200f, 32f);
            _reset = Text(font, _box, "reset", 20f, TextAlignmentOptions.Right, Width - Pad - 90f, 10f, 90f, 30f);
            for (int i = 0; i < RuleSet.Count; i++)
            {
                float y = Top + i * RowHeight;
                _labels[i] = Text(font, _box, Rules.All[i].Label, 24f, TextAlignmentOptions.Left, Pad, y, 150f, RowHeight);
                _less[i] = Button(font, plain, "less " + Rules.All[i].Label, "-", 176f, y);
                _values[i] = Text(font, _box, "", 24f, TextAlignmentOptions.Center, 218f, y, 92f, RowHeight);
                _more[i] = Button(font, plain, "more " + Rules.All[i].Label, "+", 312f, y);
            }
            _note = Text(font, _box, "", 17f, TextAlignmentOptions.TopLeft, Pad, Top + RuleSet.Count * RowHeight + 4f, Width - 2 * Pad, 60f);
            _note.enableWordWrapping = true;
            Draw(RuleSet.Normal, true, "");
        }

        private static RectTransform Child(string name, Transform parent)
        {
            var rt = new GameObject(name, typeof(RectTransform)).GetComponent<RectTransform>();
            rt.SetParent(parent, false);
            return rt;
        }

        private static void Place(RectTransform rt, float x, float y, float w, float h)
        {
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(x, -y);
            rt.sizeDelta = new Vector2(w, h);
        }

        private static TextMeshProUGUI Text(TMP_FontAsset font, Transform parent, string text, float size, TextAlignmentOptions align, float x, float y, float w, float h)
        {
            var rt = Child(text, parent);
            Place(rt, x, y, w, h);
            var t = rt.gameObject.AddComponent<TextMeshProUGUI>();
            t.font = font;
            t.fontSize = size;
            t.alignment = align;
            t.enableWordWrapping = false;
            t.raycastTarget = false;
            t.color = Ink;
            t.text = text;
            return t;
        }

        private Image Button(TMP_FontAsset font, Sprite sprite, string name, string sign, float x, float y)
        {
            var rt = Child(name, _box);
            Place(rt, x, y + 4f, 40f, RowHeight - 8f);
            var image = rt.gameObject.AddComponent<Image>();
            image.sprite = sprite;
            image.type = Image.Type.Sliced;
            var t = Text(font, rt, sign, 28f, TextAlignmentOptions.Center, 0f, 0f, 40f, RowHeight - 8f);
            t.color = White;
            return image;
        }

        /// <summary>A white rounded square (coloured fill and border if it has one), stretchable.</summary>
        private static Sprite Rounded(int radius, int border)
        {
            int n = radius * 2 + 4;
            var tex = new Texture2D(n, n, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            float mid = (n - 1) / 2f, half = n / 2f;
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float dx = Mathf.Max(0f, Mathf.Abs(x - mid) - (half - radius)), dy = Mathf.Max(0f, Mathf.Abs(y - mid) - (half - radius));
                    float edge = radius - Mathf.Sqrt(dx * dx + dy * dy);   // how far inside
                    var c = border == 0 ? White : Color.Lerp(Border, Fill, edge - border);
                    c.a = Mathf.Clamp01(edge);
                    tex.SetPixel(x, y, c);
                }
            tex.Apply();
            var s = Sprite.Create(tex, new Rect(0, 0, n, n), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, Vector4.one * (radius + 1));
            s.hideFlags = HideFlags.HideAndDontSave;
            return s;
        }

        // ---------------------------------------------------------------- every frame

        private void Update()
        {
            _online = _inLobby ? _onlineLobby : GameLobby.isOnlineGame;
            var rules = RulesLink.Shown(_online, out bool mayChange, out string note);
            if (!rules.Equals(_drawn) || mayChange != _drawnMayChange || note != _drawnNote) Draw(rules, mayChange, note);

            var mouse = Mouse.current;
            if (mouse == null) return;
            Vector2 at = mouse.position.ReadValue();
            bool click = mouse.leftButton.wasPressedThisFrame;
            for (int i = 0; i < RuleSet.Count; i++)
            {
                Handle(_less[i], i, -1, rules, mayChange, at, click);
                Handle(_more[i], i, +1, rules, mayChange, at, click);
            }
            bool overReset = _reset.gameObject.activeSelf && Over(_reset.rectTransform, at);
            _reset.color = overReset ? White : Ink;
            if (!overReset || !click) return;
            Click();
            for (int i = 0; i < RuleSet.Count; i++) if (rules[i] != 100) RulesLink.Change(_online, i, 100);
        }

        private void Handle(Image button, int rule, int direction, RuleSet rules, bool mayChange, Vector2 at, bool click)
        {
            int next = Rules.All[rule].Next(rules[rule], direction);
            bool can = mayChange && next != rules[rule];
            bool over = can && Over(button.rectTransform, at);
            button.color = over ? Orange : can ? Border : new Color(Border.r, Border.g, Border.b, 0.3f);
            if (!over || !click) return;
            Click();
            RulesLink.Change(_online, rule, next);
        }

        private static bool Over(RectTransform rt, Vector2 at) => RectTransformUtility.RectangleContainsScreenPoint(rt, at, null);

        private static void Click() { try { AudioManager.Get()?.Play("accept"); } catch (Exception e) { Plugin.Log.LogDebug(e.Message); } }

        private void Draw(RuleSet rules, bool mayChange, string note)
        {
            _drawn = rules; _drawnMayChange = mayChange; _drawnNote = note;
            for (int i = 0; i < RuleSet.Count; i++)
            {
                _values[i].text = Rules.Text(rules[i]);
                _values[i].color = _labels[i].color = rules[i] == 100 ? Ink : White;
            }
            _reset.gameObject.SetActive(mayChange && !rules.IsNormal);
            _note.text = note;
            float h = Top + RuleSet.Count * RowHeight + 12f;
            if (note != "") h += _note.GetPreferredValues(note, Width - 2 * Pad, 0f).y + 10f;
            _box.sizeDelta = new Vector2(Width, h);
        }
    }
}
