// Playcast Unlimited Playable wrapper for Unity (v0.4, adapted from the connector reference).
//
// Generic session shell for a highlight-reel playable:
//   - session timer (developer's choice of length) and a score line
//   - beat / score / input events written as REEL_EVENT lines (Android log tag REEL)
//   - a banner + cut-flash helper for scripted beats
//   - an end card with a call-to-action and Play Again
//
// Changes from the connector's 0.3 reference, learned on Boss Room:
//   - gameplayScene may be empty: games that load scenes through their own networking
//     or state machine start the session themselves (BeginPlaying()).
//   - simulateMouseWithTouches is a setting: games with tap-to-move UI need it ON.
//   - touch buttons are optional (empty array = use the game's own touch UI).
//   - the end card does not slow time by default (networked games must keep ticking).

using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Playcast
{
    public class PlaycastPlayable : MonoBehaviour
    {
        public static PlaycastPlayable Instance { get; private set; }

        // Reel clock: wall-clock seconds normally, a fixed step per frame when recording,
        // so timers, banners and beat waits match the captured video exactly.
        public static float Clock { get; private set; }
        public static float ClockStepOverride = 0f;
        public static IEnumerator WaitClock(float seconds)
        {
            float end = Clock + seconds;
            while (Clock < end) yield return null;
        }

        [Header("Settings")]
        public float sessionSeconds = 240f;
        public string gameTitle = "GAME TITLE";
        public string scoreLabel = "SCORE";
        public string ctaText = "GET THE FULL GAME";
        public string ctaUrl = "https://example.com/get-the-game";
        [TextArea] public string credits = "";
        public string gameplayScene = "";             // empty: the subclass starts the session itself
        public string[] touchButtons = new string[0]; // empty: the game's own touch UI is used
        public bool simulateMouseWithTouches = true;

        public enum State { Loading, Playing, Ended }
        public State CurrentState { get; protected set; } = State.Loading;
        public int Score { get; protected set; }
        public float TimeLeft { get; protected set; }
        public float Elapsed { get; protected set; }
        public Vector2 MoveInput { get; private set; }
        public bool FirstInputDone { get; private set; }

        readonly HashSet<string> heldButtons = new HashSet<string>();
        readonly Dictionary<int, string> buttonFingers = new Dictionary<int, string>();
        int stickFinger = -1;
        Vector2 stickOrigin;
        protected bool touchMode;

        string bannerText; float bannerUntil; float bannerShownAt;
        float flashAlpha;
        protected string endHeadline = "";
        protected string endDetail = "";
        protected string loadingText = "";

        static Texture2D s_White;
        protected static Texture2D White
        {
            get
            {
                if (s_White == null) { s_White = new Texture2D(1, 1); s_White.SetPixel(0, 0, Color.white); s_White.Apply(); }
                return s_White;
            }
        }

        protected virtual void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(gameObject); return; }
            Instance = this;
            DontDestroyOnLoad(gameObject);
            touchMode = Input.touchSupported || Application.isMobilePlatform;
            Input.backButtonLeavesApp = false;
            Input.simulateMouseWithTouches = simulateMouseWithTouches;
        }

        protected virtual void Start()
        {
            if (!string.IsNullOrEmpty(gameplayScene)) StartCoroutine(LoadAndPlay());
        }

        IEnumerator LoadAndPlay()
        {
            CurrentState = State.Loading;
            var load = SceneManager.LoadSceneAsync(gameplayScene, LoadSceneMode.Single);
            while (!load.isDone) yield return null;
            BeginPlaying();
        }

        // Starts the timer. Call once the player can act.
        public void BeginPlaying()
        {
            Score = 0; Elapsed = 0f; TimeLeft = sessionSeconds; FirstInputDone = false;
            endHeadline = ""; endDetail = "";
            CurrentState = State.Playing;
            ReportEvent("session_start", $"length={sessionSeconds:F0}");
        }

        public void AddScore(int amount = 1, string eventName = "kill")
        {
            if (CurrentState != State.Playing) return;
            Score += amount;
            ReportEvent(eventName, $"total={Score} t={Elapsed:F1}");
        }

        public void StartBeat(string beatName, string banner = null)
        {
            if (CurrentState == State.Playing) ReportEvent("beat", $"name={beatName} t={Elapsed:F1}");
            if (!string.IsNullOrEmpty(banner)) ShowBanner(banner, 2.6f);
        }

        public void MarkFirstInput()
        {
            if (FirstInputDone || CurrentState != State.Playing) return;
            FirstInputDone = true;
            ReportEvent("first_input", $"t={Elapsed:F1}");
        }

        public void ShowBanner(string text, float seconds)
        {
            bannerText = text; bannerShownAt = Clock; bannerUntil = Clock + seconds;
        }

        public void CutFlash() { flashAlpha = 1f; }

        public bool IsButtonHeld(string label) => heldButtons.Contains(label);

        public void ReportEvent(string name, string extra = "")
        {
            string line = "REEL_EVENT " + name + (string.IsNullOrEmpty(extra) ? "" : " " + extra);
            Debug.Log(line);
#if UNITY_ANDROID && !UNITY_EDITOR
            try { using (var log = new AndroidJavaClass("android.util.Log")) { log.CallStatic<int>("i", "REEL", line); } }
            catch (System.Exception) { }
#endif
        }

        protected void EndSession(string headline, string detail)
        {
            if (CurrentState == State.Ended) return;
            endHeadline = headline; endDetail = detail;
            CurrentState = State.Ended;
            heldButtons.Clear(); buttonFingers.Clear(); MoveInput = Vector2.zero; stickFinger = -1;
            OnSessionEnded();
            ReportEvent("session_end", $"score={Score} t={Elapsed:F1}");
        }

        protected virtual void OnSessionEnded() { }
        protected virtual void OnTimeUp() { EndSession("TIME'S UP", ""); }
        protected virtual void OnReplay() { }

        protected virtual void Update()
        {
            float dt = ClockStepOverride > 0f ? ClockStepOverride : Time.unscaledDeltaTime;
            Clock += dt;
            flashAlpha = Mathf.Max(0f, flashAlpha - dt * 2.2f);
            if (CurrentState != State.Playing) return;
            TimeLeft -= dt; Elapsed += dt;
            if (!FirstInputDone && (Input.anyKeyDown || Input.touchCount > 0 || Input.GetMouseButtonDown(0))) MarkFirstInput();
            if (touchMode && touchButtons.Length > 0) ReadTouches();
            if (TimeLeft <= 0f) OnTimeUp();
        }

        Vector2 ButtonCenter(int i) => new Vector2(Screen.width - 230f - i * 200f, 230f + i * 120f);
        float ButtonRadius(int i) => i == 0 ? 105f : 70f;

        void ReadTouches()
        {
            foreach (var t in Input.touches)
            {
                if (t.phase == TouchPhase.Began)
                {
                    bool onButton = false;
                    for (int i = 0; i < touchButtons.Length; i++)
                        if (Vector2.Distance(t.position, ButtonCenter(i)) <= ButtonRadius(i) * 1.25f)
                        { buttonFingers[t.fingerId] = touchButtons[i]; heldButtons.Add(touchButtons[i]); onButton = true; break; }
                    if (!onButton && t.position.x < Screen.width * 0.45f && stickFinger < 0) { stickFinger = t.fingerId; stickOrigin = t.position; }
                }
                else if (t.phase == TouchPhase.Moved || t.phase == TouchPhase.Stationary)
                {
                    if (t.fingerId == stickFinger) MoveInput = Vector2.ClampMagnitude((t.position - stickOrigin) / 130f, 1f);
                }
                else if (t.phase == TouchPhase.Ended || t.phase == TouchPhase.Canceled)
                {
                    if (t.fingerId == stickFinger) { stickFinger = -1; MoveInput = Vector2.zero; }
                    else if (buttonFingers.TryGetValue(t.fingerId, out var label)) { heldButtons.Remove(label); buttonFingers.Remove(t.fingerId); }
                }
            }
        }

        protected float UiScale => Screen.height / 1080f;

        protected GUIStyle Style(int size, TextAnchor anchor, FontStyle fs = FontStyle.Bold, Color? color = null)
        {
            var st = new GUIStyle(GUI.skin.label) { fontSize = Mathf.Max(8, (int)(size * UiScale)), alignment = anchor, fontStyle = fs, wordWrap = true };
            st.normal.textColor = color ?? Color.white;
            return st;
        }

        protected void Fill(Rect r, Color c)
        {
            var old = GUI.color; GUI.color = c; GUI.DrawTexture(r, White); GUI.color = old;
        }

        protected void ShadowLabel(Rect r, string text, GUIStyle st)
        {
            var shadow = new GUIStyle(st); shadow.normal.textColor = new Color(0, 0, 0, 0.75f);
            float o = Mathf.Max(2f, 3f * UiScale);
            GUI.Label(new Rect(r.x + o, r.y + o, r.width, r.height), text, shadow);
            GUI.Label(r, text, st);
        }

        protected virtual void OnGUI()
        {
            GUI.depth = -1000;
            float s = UiScale;
            if (CurrentState == State.Playing)
            {
                int sec = Mathf.CeilToInt(Mathf.Max(TimeLeft, 0));
                ShadowLabel(new Rect(0, 22 * s, Screen.width, 80 * s), $"{sec / 60}:{sec % 60:00}", Style(58, TextAnchor.UpperCenter));
                ShadowLabel(new Rect(0, 88 * s, Screen.width, 50 * s), $"{scoreLabel}  {Score}", Style(36, TextAnchor.UpperCenter, FontStyle.Bold, new Color(1f, 0.85f, 0.45f)));
                if (touchMode)
                    for (int i = 0; i < touchButtons.Length; i++)
                    {
                        var c = ButtonCenter(i); float r = ButtonRadius(i);
                        GUI.Box(new Rect(c.x - r, Screen.height - c.y - r, r * 2, r * 2), touchButtons[i]);
                    }
            }

            if (!string.IsNullOrEmpty(bannerText) && Clock < bannerUntil)
            {
                float t = Clock - bannerShownAt, left = bannerUntil - Clock;
                float a = Mathf.Clamp01(Mathf.Min(t / 0.18f, left / 0.35f));
                float h = 150 * s, y = Screen.height * 0.30f;
                Fill(new Rect(0, y, Screen.width, h), new Color(0.05f, 0.02f, 0.10f, 0.62f * a));
                Fill(new Rect(0, y, Screen.width, 4 * s), new Color(1f, 0.72f, 0.2f, a));
                Fill(new Rect(0, y + h - 4 * s, Screen.width, 4 * s), new Color(1f, 0.72f, 0.2f, a));
                float zoom = 1f + 0.25f * Mathf.Clamp01(1f - t / 0.2f);
                var st = Style((int)(78 * zoom), TextAnchor.MiddleCenter, FontStyle.Bold, new Color(1f, 0.93f, 0.75f, a));
                ShadowLabel(new Rect(0, y, Screen.width, h), bannerText, st);
            }

            if (flashAlpha > 0f) Fill(new Rect(0, 0, Screen.width, Screen.height), new Color(1, 1, 1, flashAlpha));

            if (CurrentState == State.Loading && !string.IsNullOrEmpty(loadingText))
            {
                Fill(new Rect(0, 0, Screen.width, Screen.height), new Color(0.03f, 0.02f, 0.06f, 1f));
                ShadowLabel(new Rect(0, Screen.height * 0.36f, Screen.width, 110 * s), gameTitle, Style(84, TextAnchor.MiddleCenter));
                ShadowLabel(new Rect(0, Screen.height * 0.50f, Screen.width, 70 * s), loadingText, Style(36, TextAnchor.MiddleCenter, FontStyle.Normal, new Color(1f, 0.85f, 0.6f)));
            }

            if (CurrentState == State.Ended) DrawEndCard();
        }

        protected virtual void DrawEndCard()
        {
            float s = UiScale;
            Fill(new Rect(0, 0, Screen.width, Screen.height), new Color(0.03f, 0.02f, 0.06f, 0.86f));
            ShadowLabel(new Rect(0, Screen.height * 0.16f, Screen.width, 110 * s), endHeadline, Style(92, TextAnchor.MiddleCenter, FontStyle.Bold, new Color(1f, 0.82f, 0.35f)));
            ShadowLabel(new Rect(0, Screen.height * 0.30f, Screen.width, 70 * s), endDetail, Style(40, TextAnchor.MiddleCenter, FontStyle.Normal));
            ShadowLabel(new Rect(0, Screen.height * 0.37f, Screen.width, 60 * s), gameTitle, Style(34, TextAnchor.MiddleCenter, FontStyle.Normal, new Color(0.8f, 0.8f, 0.9f)));
            var btn = new GUIStyle(GUI.skin.button) { fontSize = (int)(48 * s), fontStyle = FontStyle.Bold };
            if (GUI.Button(new Rect(Screen.width * 0.3f, Screen.height * 0.50f, Screen.width * 0.4f, 120 * s), ctaText, btn))
            { ReportEvent("cta_click", "url=" + ctaUrl); Application.OpenURL(ctaUrl); }
            if (GUI.Button(new Rect(Screen.width * 0.38f, Screen.height * 0.66f, Screen.width * 0.24f, 84 * s), "PLAY AGAIN", btn))
            { ReportEvent("replay"); CurrentState = State.Loading; OnReplay(); }
            if (!string.IsNullOrEmpty(credits))
                GUI.Label(new Rect(80 * s, Screen.height - 80 * s, Screen.width - 160 * s, 60 * s), credits, Style(18, TextAnchor.UpperCenter, FontStyle.Normal, new Color(0.75f, 0.75f, 0.8f)));
        }
    }
}
