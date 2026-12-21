using System;
using Il2CppInterop.Runtime.Injection;
using NightRunnersOnline.Core;
using NightRunnersOnline.Game;
using NightRunnersOnline.Net;
using NightRunnersOnline.Voice;
using UnityEngine;

namespace NightRunnersOnline.UI
{
    /// <summary>Modern dark neon IMGUI menu (F8 / Start+Back) — clean English, zero Arabic BiDi glitches.</summary>
    public class ModUI : MonoBehaviour
    {
        public ModUI(IntPtr ptr) : base(ptr) { }

        public static bool Visible;
        private static Rect _window = new Rect(64, 64, 680, 588);
        private static string _codeField = "";
        private static string _hostPassword = "";
        private static string _joinPassword = "";
        private static bool _wantPublic;
        private static int _tab;
        private static int _sessionTab;
        private static string _customRouteName = "My Tokyo Route";
        private static int _groupWager = 100000;
        private static readonly System.Collections.Generic.List<string> _activeSpeakers = new();
        private static int _deviceIndex;
        private static float _browseAutoRefreshTimer;
        private static float _nameSaveAt = -1f;
        private static Vector2 _scroll;
        private static Vector2 _drag;
        private static bool _dragging;
        private static bool _wasInviteShowing;

        // Race challenge panel state (1v1 + 2–8 player Group Race!)
        private static bool _racePanelOpen;
        private static string _raceTargetGuid = "";
        private static string _raceTargetName = "";
        private static string _raceWagerField = "100000";
        private static int _raceRouteIdx;

        private static bool _groupRacePanelOpen;
        private static readonly System.Collections.Generic.HashSet<string> _groupSelectedGuids = new();
        private static string _groupWagerField = "100000";
        private static int _groupRouteIdx;
        private static Vector2 _groupPlayersScroll;

        // Donation / Gift panel state & right-side toast notifications
        private static bool _giftPanelOpen;
        private static string _giftTargetGuid = "";
        private static string _giftTargetName = "";
        private static string _giftAmountField = "50000";

        private class RightToast
        {
            public string Title;
            public string Amount;
            public string Subtitle;
            public Color Accent;
            public float CreatedAt;
            public float ExpiresAt;
        }
        private static readonly System.Collections.Generic.List<RightToast> _toasts = new();

        public static void OnDonationReceived(string fromGuid, int amount)
        {
            if (amount <= 0) return;
            RaceManager.ChangeMoney(amount);
            string fromName = Session.Players.TryGetValue(fromGuid, out var pi) ? pi.Name : "Player";
            Session.Log?.LogInfo($"Gift received: +¥{amount:N0} from {fromName}");
            PushToast("GIFT RECEIVED", $"+¥{amount:N0}", $"from {fromName}", ColGreen, 6.5f);
        }

        public static void PushCustomToast(string title, string main, string subtitle, Color accent, float seconds = 5.5f)
            => PushToast(title, main, subtitle, accent, seconds);

        private static void PushToast(string title, string amount, string subtitle, Color accent, float seconds = 6f)
        {
            float now = Time.realtimeSinceStartup;
            _toasts.Add(new RightToast
            {
                Title = title,
                Amount = amount,
                Subtitle = subtitle,
                Accent = accent,
                CreatedAt = now,
                ExpiresAt = now + seconds
            });
            if (_toasts.Count > 4) _toasts.RemoveAt(0);
        }

        // Cached radar scene references
        private float _menuFindTimer;
        private static pauseMenu _pause;
        private static drivingScene _driving;

        // Palette (NIGHT-RUNNERS midnight obsidian + neon cyan / amber / rose)
        private static readonly Color ColBg = new Color(0.05f, 0.06f, 0.10f, 0.94f);
        private static readonly Color ColHeader = new Color(0.08f, 0.10f, 0.17f, 0.98f);
        private static readonly Color ColCard = new Color(0.09f, 0.11f, 0.17f, 0.92f);
        private static readonly Color ColCardAlt = new Color(0.11f, 0.14f, 0.21f, 0.92f);
        private static readonly Color ColBorder = new Color(0.20f, 0.26f, 0.36f, 0.85f);
        private static readonly Color ColCyan = new Color(0.12f, 0.86f, 1.00f, 1.00f);
        private static readonly Color ColCyanDark = new Color(0.06f, 0.40f, 0.54f, 0.95f);
        private static readonly Color ColAmber = new Color(1.00f, 0.78f, 0.18f, 1.00f);
        private static readonly Color ColAmberDark = new Color(0.55f, 0.38f, 0.06f, 0.95f);
        private static readonly Color ColGreen = new Color(0.20f, 0.92f, 0.46f, 1.00f);
        private static readonly Color ColGreenDark = new Color(0.09f, 0.44f, 0.22f, 0.95f);
        private static readonly Color ColRed = new Color(1.00f, 0.30f, 0.34f, 1.00f);
        private static readonly Color ColRedDark = new Color(0.48f, 0.12f, 0.15f, 0.95f);
        private static readonly Color ColText = new Color(0.93f, 0.96f, 1.00f, 1.00f);
        private static readonly Color ColMuted = new Color(0.60f, 0.67f, 0.78f, 1.00f);

        private static Texture2D _white;
        private static Texture2D White
        {
            get
            {
                if (_white == null || !LocalCar.Alive(_white))
                {
                    _white = new Texture2D(1, 1);
                    _white.SetPixel(0, 0, Color.white);
                    _white.Apply();
                }
                return _white;
            }
        }

        private static GUIStyle _titleStyle, _labelStyle, _mutedStyle, _centerStyle, _fieldStyle;
        private static GUIStyle _badgeStyle, _ghostTagStyle, _noticeStyle;
        private static GUIStyle _raceTitleStyle, _raceSubStyle, _raceCpStyle, _countdownStyle;
        private static int _lastBadgePlayers = -1;
        private static int _lastBadgeMoney = -1;
        private static string _cachedBadgeText = "";
        private static void EnsureStyles()
        {
            if (_titleStyle != null && LocalCar.Alive(_titleStyle) &&
                _labelStyle != null && LocalCar.Alive(_labelStyle) &&
                _mutedStyle != null && LocalCar.Alive(_mutedStyle) &&
                _centerStyle != null && LocalCar.Alive(_centerStyle) &&
                _fieldStyle != null && LocalCar.Alive(_fieldStyle) &&
                _badgeStyle != null && LocalCar.Alive(_badgeStyle))
                return;
            if (GUI.skin == null) return;
            _titleStyle = new GUIStyle(GUI.skin.label) { fontSize = 17, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft };
            _titleStyle.normal.textColor = ColCyan;

            _labelStyle = new GUIStyle(GUI.skin.label) { fontSize = 13, alignment = TextAnchor.MiddleLeft };
            _labelStyle.normal.textColor = ColText;

            _mutedStyle = new GUIStyle(GUI.skin.label) { fontSize = 11, alignment = TextAnchor.MiddleLeft };
            _mutedStyle.normal.textColor = ColMuted;

            _centerStyle = new GUIStyle(GUI.skin.label) { fontSize = 14, alignment = TextAnchor.MiddleCenter };
            _centerStyle.normal.textColor = ColText;

            _fieldStyle = new GUIStyle(GUI.skin.textField) { fontSize = 13, alignment = TextAnchor.MiddleLeft };
            _fieldStyle.normal.textColor = ColText;
            _fieldStyle.focused.textColor = Color.white;

            _badgeStyle = new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            _badgeStyle.normal.textColor = ColCyan;

            _ghostTagStyle = new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };

            _noticeStyle = new GUIStyle(GUI.skin.label) { fontSize = 13, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            _noticeStyle.normal.textColor = ColText;

            _raceTitleStyle = new GUIStyle(GUI.skin.label) { fontSize = 16, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            _raceSubStyle = new GUIStyle(GUI.skin.label) { fontSize = 13, fontStyle = FontStyle.Normal, alignment = TextAnchor.MiddleCenter };
            _raceCpStyle = new GUIStyle(GUI.skin.label) { fontSize = 14, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            _countdownStyle = new GUIStyle(GUI.skin.label) { fontSize = 58, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
        }

        public static void Register() => ClassInjector.RegisterTypeInIl2Cpp<ModUI>();

        public static void Toggle()
        {
            Visible = !Visible;
            if (!Visible) { _racePanelOpen = false; _groupRacePanelOpen = false; _giftPanelOpen = false; }
            Session.Log.LogInfo("Menu: " + (Visible ? "open" : "closed"));
            try
            {
                Cursor.visible = Visible;
                Cursor.lockState = Visible ? CursorLockMode.None : CursorLockMode.Locked;
            }
            catch { }
        }

        private void Update()
        {
            bool padMenu = (Input.GetKeyDown(KeyCode.JoystickButton6) && Input.GetKey(KeyCode.JoystickButton7))
                        || (Input.GetKeyDown(KeyCode.JoystickButton7) && Input.GetKey(KeyCode.JoystickButton6))
                        || (Input.GetKeyDown(KeyCode.JoystickButton8) && Input.GetKey(KeyCode.JoystickButton9))
                        || (Input.GetKeyDown(KeyCode.JoystickButton9) && Input.GetKey(KeyCode.JoystickButton8));
            if (Input.GetKeyDown(KeyCode.F8) || (padMenu && !Visible)) Toggle();

            // Temporarily unlock mouse cursor while an unanswered race invite popup is active
            bool inviteShowing = RaceManager.Phase == RacePhase.IncomingInvite && !RaceManager.LocalAcceptedGroup;
            if (inviteShowing != _wasInviteShowing)
            {
                _wasInviteShowing = inviteShowing;
                try
                {
                    if (inviteShowing)
                    {
                        Cursor.visible = true;
                        Cursor.lockState = CursorLockMode.None;
                    }
                    else if (!Visible)
                    {
                        Cursor.lockState = CursorLockMode.Locked;
                    }
                }
                catch { }
            }

            if (_nameSaveAt > 0f && Time.realtimeSinceStartup >= _nameSaveAt)
            {
                _nameSaveAt = -1f;
                ModConfig.Save();
            }

            if (!Visible) return;

            if (!Session.InSession && _tab == 2)
            {
                _browseAutoRefreshTimer += Time.unscaledDeltaTime;
                if (_browseAutoRefreshTimer >= 10f)
                {
                    _browseAutoRefreshTimer = 0f;
                    Transport.RequestList();
                }
            }

            try
            {
                Cursor.visible = true;
                Cursor.lockState = CursorLockMode.None;
            }
            catch { }

            float hx = Input.GetAxisRaw("Horizontal");
            float vy = Input.GetAxisRaw("Vertical");
            if (Mathf.Abs(hx) > 0.15f || Mathf.Abs(vy) > 0.15f)
                MoveCursor(hx * 1100f * Time.unscaledDeltaTime, -vy * 1100f * Time.unscaledDeltaTime);

            if (Input.GetKeyDown(KeyCode.JoystickButton0)) ClickMouse();
            if (Input.GetKeyDown(KeyCode.JoystickButton1)) Toggle();
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetCursorPos(int x, int y);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, int extra);

        private static void MoveCursor(float dx, float dy)
        {
            try { SetCursorPos((int)(Input.mousePosition.x + dx), (int)(Screen.height - Input.mousePosition.y + dy)); }
            catch { }
        }

        private static void ClickMouse()
        {
            try
            {
                mouse_event(0x0002, 0, 0, 0, 0);
                mouse_event(0x0004, 0, 0, 0, 0);
            }
            catch { }
        }

        private float UiScale => Mathf.Clamp(Screen.height / 900f, 0.85f, 1.85f);
        private Vector2 MousePos => new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y) / UiScale;

        private void OnGUI()
        {
            try
            {
                if (!Visible && RaceManager.Phase != RacePhase.IncomingInvite && !GameModes.GroupInviteActive &&
                    Event.current != null && Event.current.type != EventType.Repaint)
                    return;
                if (GUI.skin == null) return;
                EnsureStyles();
                GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, Vector3.one * UiScale);
                if (PhotoMode.Active)
                {
                    DrawPhotoHint();
                    return;
                }
                if (Visible) DrawMenu();
                else DrawOverlay();
                DrawRaceHud();
                DrawGameModesHud();
                DrawVoiceSpeakersHud();
                DrawRightToasts();
                DrawRadar();
                DrawNotice();
            }
            catch (Exception e) { Session.Log.LogError("OnGUI: " + e.Message); }
        }

        private void DrawRadar()
        {
            try
            {
                var car = LocalCar.Car;
                if (!LocalCar.Alive(car)) return;
                _driving = LocalCar.DrivingScene;
                if (!LocalCar.Alive(_pause))
                {
                    _menuFindTimer += Time.unscaledDeltaTime;
                    if (_menuFindTimer > 2.5f)
                    {
                        _menuFindTimer = 0f;
                        try
                        {
                            var god = GodConstant.Instance;
                            if (god != null && LocalCar.Alive(god.spawnedUI)) _pause = god.spawnedUI;
                            else _pause = UnityEngine.Object.FindObjectOfType<pauseMenu>();
                        }
                        catch { _pause = null; }
                    }
                }
                bool big = false;
                try
                {
                    if (LocalCar.Alive(_pause) && _pause.pauseMenu_map1 != null && LocalCar.Alive(_pause.pauseMenu_map1))
                        big = _pause.pauseMenu_map1.activeInHierarchy;
                }
                catch { big = false; }

                var tr = car.transform;
                if (tr == null) return;
                MapRadar.Draw(tr.position, tr.rotation, big, LocalCar.Alive(_pause) ? _pause : null, LocalCar.Alive(_driving) ? _driving : null);
            }
            catch { }
        }

        // ---------------- Styling Helpers ----------------

        private static void Fill(Rect r, Color c)
        {
            GUI.color = c;
            GUI.DrawTexture(r, White);
            GUI.color = Color.white;
        }

        private static void DrawCard(Rect r, Color bg, Color border)
        {
            Fill(r, bg);
            // 1px neon/slate border
            Fill(new Rect(r.x, r.y, r.width, 1f), border);
            Fill(new Rect(r.x, r.yMax - 1f, r.width, 1f), border);
            Fill(new Rect(r.x, r.y, 1f, r.height), border);
            Fill(new Rect(r.xMax - 1f, r.y, 1f, r.height), border);
        }

        private static bool NeonButton(Rect r, string text, Color fill, Color accent, bool active = false, int fontSize = 12)
        {
            Fill(r, active ? accent : fill);
            // crisp bottom/top glow accent
            Fill(new Rect(r.x, r.yMax - 2f, r.width, 2f), accent);
            if (active) Fill(new Rect(r.x, r.y, r.width, 1f), Color.white);

            var s = new GUIStyle(GUI.skin.label)
            {
                fontSize = fontSize,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter
            };
            s.normal.textColor = active ? new Color(0.03f, 0.05f, 0.08f) : ColText;
            GUI.Label(r, text, s);

            return GUI.Button(r, "", GUIStyle.none);
        }

        private static string DarkTextField(Rect r, string val, int maxLen)
        {
            DrawCard(r, new Color(0.04f, 0.05f, 0.09f, 0.95f), ColBorder);
            return GUI.TextField(new Rect(r.x + 6, r.y + 1, r.width - 12, r.height - 2), val ?? "", maxLen, _fieldStyle);
        }

        private static string DarkPasswordField(Rect r, string val, int maxLen)
        {
            DrawCard(r, new Color(0.04f, 0.05f, 0.09f, 0.95f), ColBorder);
            return GUI.PasswordField(new Rect(r.x + 6, r.y + 1, r.width - 12, r.height - 2), val ?? "", '*', maxLen, _fieldStyle);
        }

        // ---------------- Main Menu ----------------

        private void DrawMenu()
        {
            DrawCard(_window, ColBg, ColCyan * 0.65f);

            // Header bar (draggable)
            var header = new Rect(_window.x, _window.y, _window.width, 46);
            Fill(header, ColHeader);
            Fill(new Rect(header.x, header.yMax - 2f, header.width, 2f), ColCyan);
            HandleDrag(header);

            GUI.Label(new Rect(header.x + 16, header.y + 6, 300, 26), "NIGHT-RUNNERS ONLINE", _titleStyle);
            var sub = new GUIStyle(_mutedStyle) { fontSize = 10 };
            GUI.Label(new Rect(header.x + 17, header.y + 27, 260, 14),
                $"TRANSPORT: {(SteamNet.Ready ? "STEAM P2P" : "DIRECT UDP")}   |   [F8 / START+BACK]", sub);

            // Cash badge on header right
            var cashRect = new Rect(header.xMax - 190, header.y + 10, 138, 26);
            DrawCard(cashRect, new Color(0.05f, 0.12f, 0.08f, 0.95f), ColGreen * 0.7f);
            var cashS = new GUIStyle(_centerStyle) { fontSize = 12, fontStyle = FontStyle.Bold };
            cashS.normal.textColor = ColGreen;
            GUI.Label(cashRect, $"¥{RaceManager.CurrentMoney:N0}", cashS);

            if (NeonButton(new Rect(header.xMax - 42, header.y + 10, 30, 26), "X", ColRedDark, ColRed, fontSize: 12))
                Toggle();

            float left = _window.x + 16;
            float width = _window.width - 32;
            float y = header.yMax + 12;

            // Player name bar
            DrawCard(new Rect(left, y, width, 36), ColCard, ColBorder);
            GUI.Label(new Rect(left + 12, y + 6, 80, 24), "DRIVER:", _mutedStyle);
            string newName = DarkTextField(new Rect(left + 72, y + 6, 230, 24), Session.MyName, 18);
            if (newName != Session.MyName)
            {
                Session.MyName = newName;
                _nameSaveAt = Time.realtimeSinceStartup + 1.5f;
            }
            var micStatus = VoiceChat.MicReady ? "MIC READY" : "MIC OFF";
            var micCol = VoiceChat.MicReady ? ColGreen : ColMuted;
            var msStyle = new GUIStyle(_labelStyle) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleRight };
            msStyle.normal.textColor = micCol;
            GUI.Label(new Rect(left + width - 250, y + 6, 238, 24), $"{micStatus}  •  PTT [{VoiceChat.PttKey}]", msStyle);
            y += 46;

            if (!Session.InSession)
            {
                // Sleek 5-tab bar (Weather & Extras completely separated from hosting!)
                float tw = (width - 24) / 5f;
                if (NeonButton(new Rect(left, y, tw, 30), "HOST", ColCard, ColCyan, _tab == 0, 11))
                {
                    _tab = 0; Discovery.StopBrowsing();
                }
                if (NeonButton(new Rect(left + tw + 6, y, tw, 30), "JOIN CODE", ColCard, ColCyan, _tab == 1, 10))
                {
                    _tab = 1; Discovery.StopBrowsing();
                }
                if (NeonButton(new Rect(left + (tw + 6) * 2, y, tw, 30), "BROWSE", ColCard, ColCyan, _tab == 2, 11))
                {
                    _tab = 2; _browseAutoRefreshTimer = 0f; Discovery.StartBrowsing(); Transport.RequestList();
                }
                if (NeonButton(new Rect(left + (tw + 6) * 3, y, tw, 30), "WEATHER", ColCard, ColAmber, _tab == 3, 11))
                {
                    _tab = 3; Discovery.StopBrowsing();
                }
                if (NeonButton(new Rect(left + (tw + 6) * 4, y, tw, 30), "EXTRAS", ColCard, ColGreen, _tab == 4, 11))
                {
                    _tab = 4; Discovery.StopBrowsing();
                }
                y += 40;

                if (_tab == 0) y = DrawHost(left, y, width);
                else if (_tab == 1) y = DrawJoin(left, y, width);
                else if (_tab == 2) DrawBrowse(left, y, width);
                else if (_tab == 3) DrawWeatherTab(left, y, width, inSession: false);
                else DrawModesTab(left, y, width, inSession: false);
            }
            else
            {
                if (!_racePanelOpen && !_giftPanelOpen)
                {
                    float tw = (width - 18) / 4f;
                    if (NeonButton(new Rect(left, y, tw, 30), "SESSION", ColCard, ColCyan, _sessionTab == 0, 11))
                        _sessionTab = 0;
                    if (NeonButton(new Rect(left + tw + 6, y, tw, 30), "MODES", ColCard, ColGreen, _sessionTab == 1, 11))
                        _sessionTab = 1;
                    if (NeonButton(new Rect(left + (tw + 6) * 2, y, tw, 30), "SOCIAL & CAR", ColCard, ColCyan, _sessionTab == 2, 10))
                        _sessionTab = 2;
                    if (NeonButton(new Rect(left + (tw + 6) * 3, y, tw, 30), "WEATHER", ColCard, ColAmber, _sessionTab == 3, 11))
                        _sessionTab = 3;
                    y += 38;
                }

                if (_racePanelOpen || _giftPanelOpen || _sessionTab == 0)
                    DrawSession(left, y, width);
                else if (_sessionTab == 1)
                    DrawModesTab(left, y, width, inSession: true);
                else if (_sessionTab == 2)
                    DrawSocialTab(left, y, width);
                else
                    DrawWeatherTab(left, y, width, inSession: true);
            }

            // Footer status bar
            var footer = new Rect(_window.x, _window.yMax - 30, _window.width, 30);
            Fill(footer, ColHeader);
            Fill(new Rect(footer.x, footer.y, footer.width, 1f), ColBorder);
            if (!string.IsNullOrEmpty(Session.LastError))
            {
                var errS = new GUIStyle(_mutedStyle) { fontSize = 11 };
                errS.normal.textColor = ColAmber;
                GUI.Label(new Rect(footer.x + 14, footer.y + 5, footer.width - 28, 20), Session.LastError, errS);
            }
            else
            {
                GUI.Label(new Rect(footer.x + 14, footer.y + 5, footer.width - 28, 20),
                    Session.InSession ? "Connected — challenge players to races or hit custom sky tracks!" : "Ready to connect.", _mutedStyle);
            }
        }

        private void HandleDrag(Rect title)
        {
            var m = MousePos;
            if (Input.GetMouseButtonDown(0) && title.Contains(m))
            {
                _dragging = true;
                _drag = m - _window.position;
            }
            if (_dragging && Input.GetMouseButton(0)) _window.position = m - _drag;
            if (Input.GetMouseButtonUp(0)) _dragging = false;
        }

        private float DrawHost(float left, float y, float width)
        {
            DrawCard(new Rect(left, y, width, 160), ColCard, ColBorder);
            float cy = y + 14;
            GUI.Label(new Rect(left + 16, cy, 300, 22), "HOST A NEW SESSION", _labelStyle);
            cy += 32;

            GUI.Label(new Rect(left + 16, cy, 170, 24), "Password (optional):", _mutedStyle);
            _hostPassword = DarkTextField(new Rect(left + 185, cy, 220, 26), _hostPassword, 24);
            cy += 38;

            if (NeonButton(new Rect(left + 16, cy, 260, 28),
                _wantPublic ? "VISIBILITY: PUBLIC LIST" : "VISIBILITY: FRIENDS ONLY",
                ColCardAlt, _wantPublic ? ColGreen : ColMuted, _wantPublic, 11))
                _wantPublic = !_wantPublic;

            cy += 42;
            if (NeonButton(new Rect(left + 16, cy, 240, 34), "START HOSTING", ColCyanDark, ColCyan, fontSize: 13))
                Transport.Host(_hostPassword, _wantPublic);

            return DrawVoice(left, y + 174, width);
        }

        private float DrawJoin(float left, float y, float width)
        {
            DrawCard(new Rect(left, y, width, 160), ColCard, ColBorder);
            float cy = y + 14;
            GUI.Label(new Rect(left + 16, cy, 300, 22), "JOIN BY SESSION CODE", _labelStyle);
            cy += 32;

            _codeField = DarkTextField(new Rect(left + 16, cy, width - 148, 28), _codeField, 64);
            if (NeonButton(new Rect(left + width - 122, cy, 106, 28), "PASTE", ColCardAlt, ColCyan, fontSize: 11))
            {
                string cb = GUIUtility.systemCopyBuffer;
                if (!string.IsNullOrWhiteSpace(cb)) _codeField = cb.Trim();
            }
            cy += 40;

            GUI.Label(new Rect(left + 16, cy, 110, 26), "Password:", _mutedStyle);
            _joinPassword = DarkPasswordField(new Rect(left + 115, cy, 220, 26), _joinPassword, 32);
            cy += 40;

            if (NeonButton(new Rect(left + 16, cy, 180, 34), "JOIN SESSION", ColGreenDark, ColGreen, fontSize: 13))
                Transport.Join(_codeField, _joinPassword);
            if (NeonButton(new Rect(left + 206, cy, 110, 34), "BACK", ColCardAlt, ColMuted, fontSize: 12))
            {
                _tab = 0; _codeField = "";
            }

            return DrawVoice(left, y + 174, width);
        }

        private void DrawBrowse(float left, float y, float width)
        {
            if (NeonButton(new Rect(left, y, 180, 30), "REFRESH LIST", ColCyanDark, ColCyan, fontSize: 12))
            {
                _browseAutoRefreshTimer = 0f;
                Transport.RequestList();
            }
            if (NeonButton(new Rect(left + 190, y, 110, 30), "BACK", ColCardAlt, ColMuted, fontSize: 12))
            {
                _tab = 0; Discovery.StopBrowsing();
            }
            y += 40;

            DrawCard(new Rect(left, y, width, 340), ColCard, ColBorder);
            var view = new Rect(left + 8, y + 8, width - 16, 324);
            var steamSnap = new System.Collections.Generic.List<ListedServer>(Discovery.Steam);
            var lanSnap = new System.Collections.Generic.List<ListedServer>(Discovery.Lan);
            var pubSnap = new System.Collections.Generic.List<ListedServer>(Discovery.PublicList);
            var content = new Rect(0, 0, view.width - 18,
                Mathf.Max(324, (steamSnap.Count + lanSnap.Count + pubSnap.Count) * 36 + 120));
            _scroll = GUI.BeginScrollView(view, _scroll, content);

            float cy = 4;
            cy = DrawServerGroup("PUBLIC (STEAM)", steamSnap, cy, content.width, "Scanning Steam lobbies... (auto-refreshes every 10s)");
            cy += 10;
            cy = DrawServerGroup("LOCAL NETWORK (LAN)", lanSnap, cy, content.width, "No LAN servers found.");
            cy += 10;
            cy = DrawServerGroup(string.IsNullOrWhiteSpace(Discovery.MasterUrl) ? "MASTER LIST (NOT CONFIGURED)" : "MASTER LIST",
                pubSnap, cy, content.width, "No master servers listed.");
            GUI.EndScrollView();
        }

        private float DrawServerGroup(string title, System.Collections.Generic.List<ListedServer> list, float cy, float width, string emptyText)
        {
            var hs = new GUIStyle(_mutedStyle) { fontSize = 11, fontStyle = FontStyle.Bold };
            hs.normal.textColor = ColCyan;
            GUI.Label(new Rect(4, cy, width, 20), title, hs);
            cy += 24;
            if (list.Count == 0)
            {
                GUI.Label(new Rect(10, cy, width, 22), emptyText, _mutedStyle);
                return cy + 28;
            }
            foreach (var s in list)
            {
                DrawCard(new Rect(0, cy, width - 4, 30), ColCardAlt, ColBorder);
                GUI.Label(new Rect(10, cy + 4, width - 165, 22),
                    $"{s.Name}   •   {s.Players}/{Const.MaxPlayers}{(s.HasPassword ? "   [LOCKED]" : "")}", _labelStyle);

                var pingS = new GUIStyle(_mutedStyle) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleRight };
                if (s.Ping > 0)
                {
                    pingS.normal.textColor = s.Ping < 80 ? ColGreen : (s.Ping < 160 ? ColAmber : ColRed);
                    GUI.Label(new Rect(width - 148, cy + 4, 62, 22), $"{s.Ping}ms", pingS);
                }
                else
                {
                    pingS.normal.textColor = ColMuted;
                    GUI.Label(new Rect(width - 148, cy + 4, 62, 22), "-- ms", pingS);
                }

                if (NeonButton(new Rect(width - 78, cy + 3, 70, 24), "JOIN", ColGreenDark, ColGreen, fontSize: 11))
                    Transport.Join(s.Code, "");
                cy += 34;
            }
            return cy;
        }

        private static void OpenGroupRaceSetup()
        {
            RaceManager.RefreshRoutes();
            _groupSelectedGuids.Clear();
            foreach (var kv in Session.Players)
            {
                if (kv.Key != Session.MyGuid) _groupSelectedGuids.Add(kv.Key);
            }
            _groupRouteIdx = Mathf.Clamp(_groupRouteIdx, 0, Mathf.Max(0, RaceManager.Routes.Count - 1));
            _racePanelOpen = false;
            _giftPanelOpen = false;
            _groupRacePanelOpen = true;
            _sessionTab = 0;
        }

        private void DrawSession(float left, float y, float width)
        {
            if (_groupRacePanelOpen)
            {
                DrawGroupRacePanel(left, y, width);
                return;
            }
            if (_racePanelOpen)
            {
                DrawRaceChallengePanel(left, y, width);
                return;
            }
            if (_giftPanelOpen)
            {
                DrawGiftPanel(left, y, width);
                return;
            }

            // Session code & summary card
            DrawCard(new Rect(left, y, width, 46), ColCard, ColBorder);
            GUI.Label(new Rect(left + 12, y + 4, 360, 20), $"CODE:  {Session.SessionCode}", _labelStyle);
            var roleText = Session.IsLocalLeader ? "HOST / LEADER" : (Session.State == SessionState.Hosting ? "HOSTING" : "CONNECTED");
            var roleS = new GUIStyle(_mutedStyle) { fontSize = 10, fontStyle = FontStyle.Bold };
            roleS.normal.textColor = Session.IsLocalLeader ? ColAmber : ColCyan;
            GUI.Label(new Rect(left + 12, y + 23, 360, 16),
                $"{roleText}   •   PLAYERS {Session.Players.Count}/{Const.MaxPlayers}", roleS);

            if (Transport.CanOpenSteamInvite)
            {
                if (NeonButton(new Rect(left + width - 246, y + 9, 120, 28), "STEAM INVITE", ColGreenDark, ColGreen, fontSize: 10))
                    Transport.OpenSteamInviteOverlay();
            }
            if (NeonButton(new Rect(left + width - 120, y + 9, 108, 28), "COPY CODE", ColCyanDark, ColCyan, fontSize: 11))
            {
                GUIUtility.systemCopyBuffer = Session.SessionCode;
                Session.Say("Session code copied!", 2.5f);
            }
            y += 56;

            // Player list card
            DrawCard(new Rect(left, y, width, 176), ColCard, ColBorder);
            var view = new Rect(left + 8, y + 8, width - 16, 160);
            var playersSnap = new System.Collections.Generic.List<PlayerInfo>(Session.Players.Values);
            var content = new Rect(0, 0, view.width - 18, Mathf.Max(160, playersSnap.Count * 36 + 8));
            _scroll = GUI.BeginScrollView(view, _scroll, content);
            float cy = 2;
            foreach (var p in playersSnap)
            {
                if (p == null) continue;
                DrawCard(new Rect(0, cy, content.width - 4, 32), ColCardAlt, ColBorder);
                // Color badge matching radar dot
                Fill(new Rect(8, cy + 10, 10, 12), MapRadar.ColorFor(p.Guid));

                string tag = p.IsLeader ? " [LEADER]" : "";
                GUI.Label(new Rect(24, cy + 5, 175, 22), $"{p.Name}{tag}", _labelStyle);

                // Ping color indicator
                var pingS = new GUIStyle(_mutedStyle) { fontSize = 11, fontStyle = FontStyle.Bold };
                pingS.normal.textColor = p.Rtt <= 0 ? ColMuted : (p.Rtt < 80 ? ColGreen : (p.Rtt < 160 ? ColAmber : ColRed));
                GUI.Label(new Rect(198, cy + 5, 52, 22), p.Guid == Session.MyGuid ? "YOU" : $"{p.Rtt}ms", pingS);

                if (p.Guid == Session.MyGuid)
                {
                    if (NeonButton(new Rect(content.width - 88, cy + 4, 78, 24), "LEAVE", ColRedDark, ColRed, fontSize: 11))
                        Transport.Leave();
                }
                else
                {
                    float bx = 248;
                    if (NeonButton(new Rect(bx, cy + 4, 34, 24), "TP", ColCyanDark, ColCyan, fontSize: 9))
                        CarExtrasSync.TeleportToPlayer(p.Guid);
                    bx += 38;
                    if (NeonButton(new Rect(bx, cy + 4, 52, 24), "RACE", ColAmberDark, ColAmber, fontSize: 9))
                    {
                        _raceTargetGuid = p.Guid;
                        _raceTargetName = p.Name;
                        _raceRouteIdx = 0;
                        RaceManager.RefreshRoutes();
                        _racePanelOpen = true;
                    }
                    bx += 56;
                    if (NeonButton(new Rect(bx, cy + 4, 48, 24), "GIFT", ColGreenDark, ColGreen, fontSize: 9))
                    {
                        _giftTargetGuid = p.Guid;
                        _giftTargetName = p.Name;
                        _giftPanelOpen = true;
                    }
                    bx += 52;
                    if (NeonButton(new Rect(bx, cy + 4, 54, 24), p.MutedByMe ? "UNMUTE" : "MUTE", ColCard, p.MutedByMe ? ColRed : ColMuted, fontSize: 9))
                        p.MutedByMe = !p.MutedByMe;
                    bx += 58;
                    if (Session.IsLocalLeader)
                    {
                        if (NeonButton(new Rect(bx, cy + 4, 48, 24), "LEAD", ColCyanDark, ColCyan, fontSize: 9))
                            Transport.TransferLeader(p.Guid);
                        bx += 52;
                        if (NeonButton(new Rect(bx, cy + 4, 46, 24), "KICK", ColRedDark, ColRed, fontSize: 9))
                            Transport.Kick(p.Guid);
                    }
                }
                cy += 36;
            }
            GUI.EndScrollView();
            y += 184;

            // Pure hosting/session controls row
            float btnX = left;
            if (NeonButton(new Rect(btnX, y, 108, 28), "GROUP RACE", ColAmberDark, ColAmber, fontSize: 10))
                OpenGroupRaceSetup();
            btnX += 114;
            if (Session.State == SessionState.Hosting)
            {
                if (NeonButton(new Rect(btnX, y, 100, 28),
                    Session.IsPublic ? "PUBLIC: ON" : "PUBLIC: OFF",
                    ColCardAlt, Session.IsPublic ? ColGreen : ColMuted, Session.IsPublic, 9))
                    Transport.SetPublic(!Session.IsPublic);
                btnX += 106;
            }
            if (Session.IsLocalLeader)
            {
                bool traf = TrafficSync.TrafficEnabled;
                if (NeonButton(new Rect(btnX, y, 102, 28), traf ? "TRAFFIC: ON" : "TRAFFIC: OFF",
                    ColCardAlt, traf ? ColCyan : ColAmber, traf, 9))
                {
                    TrafficSync.SetTrafficEnabled(!traf, notify: true);
                    CarExtrasSync.BroadcastRoomSettings();
                }
                btnX += 108;
            }
            bool meet = CarExtrasSync.CarMeetNoCollision;
            if (NeonButton(new Rect(btnX, y, 122, 28), meet ? "CAR MEET: GHOST" : "CAR MEET: SOLID",
                ColCardAlt, meet ? ColGreen : ColMuted, meet, 9))
            {
                CarExtrasSync.SetCarMeetNoCollision(!meet, broadcast: Session.IsLocalLeader);
            }
            btnX += 128;
            if (RaceManager.IsBusy)
            {
                float remW = Mathf.Max(82f, left + width - btnX);
                if (NeonButton(new Rect(btnX, y, remW, 28),
                    RaceManager.Phase == RacePhase.Racing ? "FORFEIT" : "CANCEL",
                    ColRedDark, ColRed, fontSize: 9))
                    RaceManager.CancelOrForfeit();
            }
            else
            {
                float remW = Mathf.Max(78f, left + width - btnX);
                if (NeonButton(new Rect(btnX, y, remW, 28), "LEAVE", ColRedDark, ColRed, fontSize: 10))
                    Transport.Leave();
            }
            y += 36;

            DrawVoice(left, y, width);
        }

        private void DrawModesTab(float left, float y, float width, bool inSession)
        {
            DrawCard(new Rect(left, y, width, 404), ColCard, ColGreen * 0.65f);
            float x = left + 16;
            float w = width - 32;
            float cy = y + 12;

            var hdrS = new GUIStyle(_titleStyle) { fontSize = 15 };
            hdrS.normal.textColor = ColGreen;
            GUI.Label(new Rect(x, cy, 340, 24), inSession ? "GAME MODES, ROUTES & RECORDS" : "SOLO EXTRAS, ROUTES & RECORDS", hdrS);
            if (NeonButton(new Rect(x + w - 124, cy, 124, 24), PhotoMode.Active ? "EXIT PHOTO [F9]" : "PHOTO CAM [F9]", ColCyanDark, ColCyan, PhotoMode.Active, 10))
                PhotoMode.Toggle();
            cy += 34;

            // Row 1: Drag / Roll / Drift / Tag / Stop
            float bw5 = (w - 24) / 4f;
            if (NeonButton(new Rect(x, cy, bw5, 32), "DRAG 400M", ColCardAlt, ColAmber, GameModes.Current == ActiveGameMode.DragRoll, 10))
                GameModes.StartDragRoll(0f);
            if (NeonButton(new Rect(x + bw5 + 8, cy, bw5, 32), "ROLL 80 KM/H", ColCardAlt, ColCyan, false, 10))
                GameModes.StartDragRoll(80f);
            if (NeonButton(new Rect(x + (bw5 + 8) * 2, cy, bw5, 32), "DRIFT BATTLE (60s)", ColCardAlt, ColGreen, GameModes.Current == ActiveGameMode.DriftBattle, 9))
                GameModes.StartDriftBattle(60f, inSession ? _groupWager : 0);
            if (NeonButton(new Rect(x + (bw5 + 8) * 3, cy, bw5, 32), "COPS & ROBBERS", ColCardAlt, ColRed, GameModes.Current == ActiveGameMode.TagPursuit, 9))
                GameModes.StartTagMode(120f);
            cy += 40;

            if (inSession)
            {
                float gw = (w - 8) / 2f;
                if (NeonButton(new Rect(x, cy, gw, 28), "SETUP GROUP RACE (2–8 PLAYERS)", ColAmberDark, ColAmber, fontSize: 10))
                    OpenGroupRaceSetup();
                if (NeonButton(new Rect(x + gw + 8, cy, gw, 28), "STOP ACTIVE MODE", ColRedDark, ColRed, fontSize: 10))
                    GameModes.StopActiveMode();
                cy += 36;
            }
            else if (GameModes.Current != ActiveGameMode.None)
            {
                if (NeonButton(new Rect(x, cy, 180, 28), "STOP ACTIVE MODE", ColRedDark, ColRed, fontSize: 10))
                    GameModes.StopActiveMode();
                cy += 36;
            }

            // Custom Route Creator
            Fill(new Rect(x, cy, w, 1f), ColBorder);
            cy += 10;
            GUI.Label(new Rect(x, cy, 260, 20), "CUSTOM ROUTE CREATOR:", _mutedStyle);
            cy += 22;
            _customRouteName = DarkTextField(new Rect(x, cy, 210, 26), _customRouteName, 24);
            if (!GameModes.IsRecordingRoute)
            {
                if (NeonButton(new Rect(x + 218, cy, 140, 26), "START RECORD", ColCyanDark, ColCyan, fontSize: 10))
                    GameModes.StartRecordingRoute();
            }
            else
            {
                if (NeonButton(new Rect(x + 218, cy, 110, 26), $"DROP CP ({GameModes.RecordedRoutePoints.Count}) [K]", ColAmberDark, ColAmber, fontSize: 9))
                    GameModes.DropCheckpoint();
                if (NeonButton(new Rect(x + 334, cy, 96, 26), "SAVE ROUTE", ColGreenDark, ColGreen, fontSize: 9))
                    GameModes.FinishAndSaveRoute(_customRouteName);
                if (NeonButton(new Rect(x + 436, cy, 72, 26), "CANCEL", ColRedDark, ColRed, fontSize: 9))
                    GameModes.CancelRecordingRoute();
            }
            cy += 38;

            // Offline Traffic Toggle
            if (!inSession)
            {
                bool traf = TrafficSync.TrafficEnabled;
                if (NeonButton(new Rect(x, cy, 190, 26), traf ? "TRAFFIC: ON" : "TRAFFIC: OFF", ColCardAlt, traf ? ColCyan : ColAmber, traf, 10))
                    TrafficSync.SetTrafficEnabled(!traf, notify: true);
                cy += 34;
            }

            // Best Times Leaderboard
            Fill(new Rect(x, cy, w, 1f), ColBorder);
            cy += 10;
            GUI.Label(new Rect(x, cy, 300, 20), "BEST TIMES LEADERBOARD (SAVED):", _mutedStyle);
            cy += 22;
            var records = ModConfig.GetAllBestTimes();
            float remH = Mathf.Max(80f, (y + 404f) - cy - 12f);
            var view = new Rect(x, cy, w, remH);
            var content = new Rect(0, 0, w - 18, Mathf.Max(remH, records.Count * 24 + 6));
            _scroll = GUI.BeginScrollView(view, _scroll, content);
            if (records.Count == 0)
            {
                GUI.Label(new Rect(6, 4, w - 24, 22), "No times recorded yet — win a race or run Drag/Roll 400m!", _mutedStyle);
            }
            else
            {
                for (int i = 0; i < records.Count; i++)
                {
                    var rec = records[i];
                    GUI.Label(new Rect(4, i * 24, w - 26, 22),
                        $"{rec.RouteId}   •   {RaceManager.FormatTime(rec.Seconds)}   —   {rec.Driver}", _labelStyle);
                }
            }
            GUI.EndScrollView();
        }

        private void DrawSocialTab(float left, float y, float width)
        {
            DrawCard(new Rect(left, y, width, 404), ColCard, ColCyan * 0.65f);
            float x = left + 16;
            float w = width - 32;
            float cy = y + 12;

            var hdrS = new GUIStyle(_titleStyle) { fontSize = 15 };
            hdrS.normal.textColor = ColCyan;
            GUI.Label(new Rect(x, cy, 300, 24), "QUICK CHAT & CAR CONTROLS", hdrS);
            if (NeonButton(new Rect(x + w - 134, cy, 134, 24), PhotoMode.Active ? "EXIT PHOTO [F9]" : "PHOTO CAM [F9]", ColCyanDark, ColCyan, PhotoMode.Active, 10))
                PhotoMode.Toggle();
            cy += 34;

            GUI.Label(new Rect(x, cy, w, 18), "QUICK CHAT (CLICK TO BROADCAST):", _mutedStyle);
            cy += 22;
            float qbw = (w - 18) / 4f;
            for (int i = 0; i < GameModes.QuickChatMessages.Length; i++)
            {
                int row = i / 4;
                int col = i % 4;
                if (NeonButton(new Rect(x + col * (qbw + 6), cy + row * 34, qbw, 28), GameModes.QuickChatMessages[i], ColCardAlt, ColCyan, fontSize: 10))
                    GameModes.SendQuickChat((byte)i);
            }
            cy += 80;

            Fill(new Rect(x, cy, w, 1f), ColBorder);
            cy += 12;
            GUI.Label(new Rect(x, cy, w, 18), "CAR MEET BODY PANELS (SYNCED LIVE):", _mutedStyle);
            cy += 22;
            float hbw = (w - 16) / 3f;
            if (NeonButton(new Rect(x, cy, hbw, 34), CarExtrasSync.HoodOpen ? "HOOD: OPEN" : "HOOD: CLOSED", ColCardAlt, ColAmber, CarExtrasSync.HoodOpen, 11))
                CarExtrasSync.ToggleHood();
            if (NeonButton(new Rect(x + hbw + 8, cy, hbw, 34), CarExtrasSync.TrunkOpen ? "TRUNK: OPEN" : "TRUNK: CLOSED", ColCardAlt, ColAmber, CarExtrasSync.TrunkOpen, 11))
                CarExtrasSync.ToggleTrunk();
            if (NeonButton(new Rect(x + (hbw + 8) * 2, cy, hbw, 34), CarExtrasSync.DoorsOpen ? "DOORS: OPEN" : "DOORS: CLOSED", ColCardAlt, ColAmber, CarExtrasSync.DoorsOpen, 11))
                CarExtrasSync.ToggleDoors();
            cy += 50;

            Fill(new Rect(x, cy, w, 1f), ColBorder);
            cy += 12;
            GUI.Label(new Rect(x, cy, w, 18), "SIGNALS, FLASH & HORN (HOTKEYS: [H] HORN • [J] FLASH):", _mutedStyle);
            cy += 22;
            float sbw = (w - 24) / 5f;
            if (NeonButton(new Rect(x, cy, sbw, 34), "◀ LEFT", ColCardAlt, ColAmber, CarExtrasSync.LocalSignal == 2, 10))
                CarExtrasSync.SetSignal(2);
            if (NeonButton(new Rect(x + sbw + 6, cy, sbw, 34), "▲ HAZARDS", ColCardAlt, ColRed, CarExtrasSync.LocalSignal == 3, 10))
                CarExtrasSync.SetSignal(3);
            if (NeonButton(new Rect(x + (sbw + 6) * 2, cy, sbw, 34), "RIGHT ▶", ColCardAlt, ColAmber, CarExtrasSync.LocalSignal == 1, 10))
                CarExtrasSync.SetSignal(1);
            if (NeonButton(new Rect(x + (sbw + 6) * 3, cy, sbw, 34), "FLASH [J]", ColCyanDark, ColCyan, CarExtrasSync.FlashingBeam, 10))
                CarExtrasSync.TriggerHighBeamFlash();
            if (NeonButton(new Rect(x + (sbw + 6) * 4, cy, sbw, 34), "HORN [H]", ColGreenDark, ColGreen, CarExtrasSync.HornPressed, 10))
                CarExtrasSync.TriggerHorn();
            cy += 52;

            bool meet = CarExtrasSync.CarMeetNoCollision;
            if (NeonButton(new Rect(x, cy, 260, 32), meet ? "CAR MEET NO-COLLISION: ON" : "CAR MEET NO-COLLISION: OFF", ColCardAlt, meet ? ColGreen : ColMuted, meet, 10))
                CarExtrasSync.SetCarMeetNoCollision(!meet, broadcast: Session.IsLocalLeader);
        }

        private void DrawWeatherTab(float left, float y, float width, bool inSession)
        {
            bool syncAll = WeatherManager.LeaderSyncWeather;
            bool lockedByLeader = inSession && syncAll && !Session.IsLocalLeader;
            float cardH = (inSession && Session.IsLocalLeader) ? 396f : 322f;
            DrawCard(new Rect(left, y, width, cardH), ColCard, ColAmber * 0.65f);

            float x = left + 18;
            float w = width - 36;
            float cy = y + 16;

            var hdrS = new GUIStyle(_titleStyle) { fontSize = 15 };
            hdrS.normal.textColor = ColAmber;
            GUI.Label(new Rect(x, cy, 320, 24), "WEATHER & VISUAL FX", hdrS);

            var subS = new GUIStyle(_mutedStyle) { fontSize = 10, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleRight };
            subS.normal.textColor = lockedByLeader ? ColAmber : ColGreen;
            GUI.Label(new Rect(x + w - 260, cy + 2, 260, 20),
                lockedByLeader ? "LOCKED BY ROOM LEADER" : "INDEPENDENT LOCAL SETTINGS", subS);
            cy += 34;

            GUI.Label(new Rect(x, cy, w, 18), "WEATHER PRESET:", _mutedStyle);
            cy += 22;

            var wMode = WeatherManager.CurrentMode;
            float bw = (w - 16) / 3f;
            WeatherMode[] modes =
            {
                WeatherMode.NightDefault, WeatherMode.RainyNight, WeatherMode.RainyMorning,
                WeatherMode.MidnightFog, WeatherMode.SunsetGolden, WeatherMode.Thunderstorm
            };
            Color[] accents = { ColMuted, ColAmber, ColCyan, new Color(0.55f, 0.72f, 1f), new Color(1f, 0.56f, 0.24f), new Color(0.75f, 0.85f, 1f) };
            for (int i = 0; i < modes.Length; i++)
            {
                int row = i / 3;
                int col = i % 3;
                bool active = wMode == modes[i];
                var mr = new Rect(x + col * (bw + 8), cy + row * 40, bw, 34);
                if (!lockedByLeader)
                {
                    if (NeonButton(mr, WeatherManager.DisplayName(modes[i]), ColCardAlt, accents[i], active, 10))
                    {
                        WeatherManager.SetLocal(modes[i], notify: true);
                        if (inSession && Session.IsLocalLeader && syncAll)
                            Transport.SendWeather(WeatherManager.PackNetworkWeather(modes[i], true));
                    }
                }
                else
                {
                    DrawCard(mr, ColCardAlt, active ? accents[i] : ColBorder);
                    var ls = new GUIStyle(_centerStyle) { fontSize = 10, fontStyle = FontStyle.Bold };
                    ls.normal.textColor = active ? accents[i] : ColMuted;
                    GUI.Label(mr, WeatherManager.DisplayName(modes[i]), ls);
                }
            }
            cy += 88;

            bool wetOn = WeatherManager.WetEffectsEnabled;
            bool wActive = wMode != WeatherMode.NightDefault;
            if (NeonButton(new Rect(x, cy, 240, 32),
                wetOn ? "WET ROAD & CAR FX: ON" : "WET ROAD & CAR FX: OFF",
                ColCardAlt, wetOn ? ColCyan : ColMuted, wetOn && wActive, 11))
            {
                WeatherManager.SetWetEffects(!wetOn);
            }
            GUI.Label(new Rect(x + 252, cy + 6, w - 252, 20), "Puddle reflections & car droplets in rain", _mutedStyle);
            cy += 48;

            GUI.Label(new Rect(x, cy, w, 18), "SUN GLARE / ROAD REFLECTION INTENSITY:", _mutedStyle);
            cy += 22;

            float glare = WeatherManager.SunGlareLevel;
            float rx = x;
            if (NeonButton(new Rect(rx, cy, 34, 30), "-", ColCardAlt, ColCyan, fontSize: 15))
                WeatherManager.SetSunGlare(glare - 0.10f);
            rx += 40;

            var barRect = new Rect(rx, cy, 224, 30);
            DrawCard(barRect, new Color(0.04f, 0.05f, 0.09f, 0.95f), ColBorder);
            float fillW = Mathf.Max(0f, (barRect.width - 4f) * glare);
            if (fillW > 1f)
                Fill(new Rect(barRect.x + 2f, barRect.y + 2f, fillW, barRect.height - 4f),
                    wMode == WeatherMode.RainyMorning ? ColCyan * 0.78f : ColAmber * 0.78f);
            var barTxtS = new GUIStyle(_centerStyle) { fontSize = 11, fontStyle = FontStyle.Bold };
            barTxtS.normal.textColor = ColText;
            GUI.Label(barRect, $"{Mathf.RoundToInt(glare * 100f)}%", barTxtS);
            rx += 230;

            if (NeonButton(new Rect(rx, cy, 34, 30), "+", ColCardAlt, ColCyan, fontSize: 15))
                WeatherManager.SetSunGlare(glare + 0.10f);
            rx += 44;

            float[] gPresets = { 0.00f, 0.35f, 0.65f, 1.00f };
            string[] gLabels = { "0%", "35%", "65%", "100%" };
            float pw = (w - (rx - x) - 18) / 4f;
            for (int i = 0; i < gPresets.Length; i++)
            {
                bool active = Mathf.Abs(glare - gPresets[i]) <= 0.03f;
                if (NeonButton(new Rect(rx + i * (pw + 6), cy, pw, 30), gLabels[i], ColCardAlt, ColCyan, active, 10))
                    WeatherManager.SetSunGlare(gPresets[i], notify: true);
            }
            cy += 48;

            if (inSession && Session.IsLocalLeader)
            {
                Fill(new Rect(x, cy, w, 1f), ColBorder);
                cy += 14;
                GUI.Label(new Rect(x, cy, w, 18), "ROOM WEATHER SYNC (LEADER ONLY):", _mutedStyle);
                cy += 22;
                if (NeonButton(new Rect(x, cy, 240, 32),
                    syncAll ? "SYNC ALL PLAYERS: ON" : "SYNC ALL PLAYERS: OFF",
                    ColCardAlt, syncAll ? ColAmber : ColMuted, syncAll, 11))
                {
                    bool nextSync = !syncAll;
                    WeatherManager.SetLeaderSyncWeather(nextSync);
                    Transport.SendWeather(WeatherManager.PackNetworkWeather(WeatherManager.CurrentMode, nextSync));
                }
                GUI.Label(new Rect(x + 252, cy + 6, w - 252, 20),
                    syncAll ? "Forcing your weather for everyone" : "Players pick their own weather", _mutedStyle);
            }
        }

        private void DrawGroupRacePanel(float left, float y, float width)
        {
            DrawCard(new Rect(left, y, width, 404), ColCard, ColAmber * 0.85f);
            float x = left + 16;
            float w = width - 32;
            float cy = y + 10;

            var hs = new GUIStyle(_titleStyle) { fontSize = 14 };
            hs.normal.textColor = ColAmber;
            GUI.Label(new Rect(x, cy, 340, 22), "GROUP RACE SETUP (2–8 PLAYERS • 20s INVITE)", hs);

            if (NeonButton(new Rect(x + w - 156, cy, 74, 22), "ALL", ColCyanDark, ColCyan, fontSize: 10))
            {
                _groupSelectedGuids.Clear();
                foreach (var kv in Session.Players)
                    if (kv.Key != Session.MyGuid) _groupSelectedGuids.Add(kv.Key);
            }
            if (NeonButton(new Rect(x + w - 76, cy, 76, 22), "CLEAR", ColCardAlt, ColMuted, fontSize: 10))
                _groupSelectedGuids.Clear();
            cy += 28;

            // Step 1: Select Players (2-column checkboxes)
            var others = new System.Collections.Generic.List<PlayerInfo>();
            foreach (var p in Session.Players.Values)
                if (p != null && p.Guid != Session.MyGuid) others.Add(p);

            // Prune disconnected players from selection
            _groupSelectedGuids.RemoveWhere(g => !Session.Players.ContainsKey(g) || g == Session.MyGuid);

            GUI.Label(new Rect(x, cy, w, 18), $"1. SELECT PLAYERS ({_groupSelectedGuids.Count} SELECTED  •  TOTAL WITH YOU: {_groupSelectedGuids.Count + 1}/8):", _mutedStyle);
            cy += 20;

            var pView = new Rect(x, cy, w, 74);
            DrawCard(pView, new Color(0.05f, 0.06f, 0.10f, 0.85f), ColBorder);
            if (others.Count == 0)
            {
                GUI.Label(new Rect(pView.x + 12, pView.y + 26, pView.width - 24, 22), "No other players in room yet — invite friends first!", _mutedStyle);
            }
            else
            {
                int rows = (others.Count + 1) / 2;
                var pContent = new Rect(0, 0, pView.width - 22, Mathf.Max(pView.height - 6, rows * 32 + 6));
                _groupPlayersScroll = GUI.BeginScrollView(new Rect(pView.x + 4, pView.y + 4, pView.width - 8, pView.height - 8), _groupPlayersScroll, pContent);
                float colW = (pContent.width - 8) / 2f;
                for (int i = 0; i < others.Count; i++)
                {
                    var p = others[i];
                    int r = i / 2;
                    int c = i % 2;
                    bool sel = _groupSelectedGuids.Contains(p.Guid);
                    string mark = sel ? "[✓] " : "[  ] ";
                    if (NeonButton(new Rect(c * (colW + 6), r * 32, colW, 28), $"{mark}{p.Name}", ColCardAlt, sel ? ColGreen : ColMuted, sel, 10))
                    {
                        if (sel) _groupSelectedGuids.Remove(p.Guid);
                        else _groupSelectedGuids.Add(p.Guid);
                    }
                }
                GUI.EndScrollView();
            }
            cy += 80;

            // Step 2: Wager per player + Pot preview
            int.TryParse((_groupWagerField ?? "0").Replace(",", "").Replace(" ", ""), out int curWager);
            if (curWager < 0) curWager = 0;
            int totalRacers = Math.Max(2, _groupSelectedGuids.Count + 1);
            GUI.Label(new Rect(x, cy, 110, 24), "2. WAGER (¥):", _mutedStyle);
            _groupWagerField = DarkTextField(new Rect(x + 96, cy, 130, 24), _groupWagerField, 12);
            var potS = new GUIStyle(_labelStyle) { fontSize = 11, alignment = TextAnchor.MiddleRight };
            potS.normal.textColor = ColGreen;
            GUI.Label(new Rect(x + 232, cy, w - 232, 24),
                $"POT: ¥{curWager * totalRacers:N0}  |  1ST WIN: +¥{RaceManager.GroupWinnerNetProfit(curWager, totalRacers):N0} (+10%)", potS);
            cy += 30;

            int[] presets = { 0, 50000, 100000, 250000, 500000, 1000000 };
            string[] labels = { "¥0", "¥50K", "¥100K", "¥250K", "¥500K", "¥1M" };
            float pw = (w - 30) / 6f;
            for (int i = 0; i < presets.Length; i++)
            {
                bool sel = _groupWagerField == presets[i].ToString();
                if (NeonButton(new Rect(x + i * (pw + 6), cy, pw, 24), labels[i], ColCardAlt, ColAmber, sel, 10))
                    _groupWagerField = presets[i].ToString();
            }
            cy += 30;

            // Step 3: Select Track / Map
            GUI.Label(new Rect(x, cy, 240, 20), "3. SELECT TRACK / MAP:", _mutedStyle);
            if (NeonButton(new Rect(x + w - 116, cy, 116, 20), "REFRESH", ColCardAlt, ColCyan, fontSize: 9))
                RaceManager.RefreshRoutes();
            cy += 24;

            var routes = RaceManager.Routes;
            var view = new Rect(x, cy, w, 114);
            var content = new Rect(0, 0, w - 18, Mathf.Max(114, routes.Count * 30 + 6));
            _scroll = GUI.BeginScrollView(view, _scroll, content);
            for (int i = 0; i < routes.Count; i++)
            {
                bool selected = i == _groupRouteIdx;
                Color acc = routes[i].IsCustom ? ColCyan : ColAmber;
                if (NeonButton(new Rect(0, i * 30, content.width - 4, 26), routes[i].DisplayName, ColCardAlt, acc, selected, 10))
                    _groupRouteIdx = i;
            }
            GUI.EndScrollView();
            cy = view.yMax + 10;

            // Step 4: Send Invite (20s)
            if (NeonButton(new Rect(x, cy, 260, 34), $"SEND GROUP INVITE ({_groupSelectedGuids.Count} PLAYERS)", ColAmberDark, ColAmber, fontSize: 12))
            {
                var list = new System.Collections.Generic.List<string>(_groupSelectedGuids);
                RaceManager.SendGroupInvite(list, curWager, _groupRouteIdx);
                if (RaceManager.Phase == RacePhase.WaitingAccept)
                {
                    _groupRacePanelOpen = false;
                    Visible = false;
                    try { Cursor.lockState = CursorLockMode.Locked; } catch { }
                }
            }
            if (NeonButton(new Rect(x + 272, cy, 110, 34), "BACK", ColCardAlt, ColMuted, fontSize: 11))
                _groupRacePanelOpen = false;
        }

        private void DrawRaceChallengePanel(float left, float y, float width)
        {
            DrawCard(new Rect(left, y, width, 390), ColCard, ColAmber * 0.8f);
            float x = left + 16;
            float w = width - 32;
            float cy = y + 14;

            var hs = new GUIStyle(_titleStyle) { fontSize = 15 };
            hs.normal.textColor = ColAmber;
            GUI.Label(new Rect(x, cy, w, 24), $"RACE CHALLENGE  VS  {_raceTargetName.ToUpperInvariant()}", hs);
            cy += 32;

            GUI.Label(new Rect(x, cy, 120, 26), "WAGER (¥):", _mutedStyle);
            _raceWagerField = DarkTextField(new Rect(x + 95, cy, 170, 26), _raceWagerField, 12);
            var balS = new GUIStyle(_labelStyle) { fontSize = 11, alignment = TextAnchor.MiddleRight };
            balS.normal.textColor = ColGreen;
            int.TryParse((_raceWagerField ?? "0").Replace(",", "").Replace(" ", ""), out int curWager);
            GUI.Label(new Rect(x + 275, cy, w - 275, 26),
                $"WIN: +¥{RaceManager.WinnerNetProfit(Math.Max(0, curWager)):N0} (+10%)  |  BAL: ¥{RaceManager.CurrentMoney:N0}", balS);
            cy += 36;

            int[] presets = { 0, 50000, 100000, 250000, 500000, 1000000 };
            string[] labels = { "¥0", "¥50K", "¥100K", "¥250K", "¥500K", "¥1M" };
            float pw = (w - 30) / 6f;
            for (int i = 0; i < presets.Length; i++)
            {
                bool sel = _raceWagerField == presets[i].ToString();
                if (NeonButton(new Rect(x + i * (pw + 6), cy, pw, 26), labels[i], ColCardAlt, ColAmber, sel, 11))
                    _raceWagerField = presets[i].ToString();
            }
            cy += 38;

            GUI.Label(new Rect(x, cy, 220, 22), "SELECT TRACK / ROUTE:", _mutedStyle);
            if (NeonButton(new Rect(x + w - 120, cy, 120, 22), "REFRESH ROUTES", ColCardAlt, ColCyan, fontSize: 10))
                RaceManager.RefreshRoutes();
            cy += 28;

            var routes = RaceManager.Routes;
            var view = new Rect(x, cy, w, 170);
            var content = new Rect(0, 0, w - 18, Mathf.Max(170, routes.Count * 32 + 6));
            _scroll = GUI.BeginScrollView(view, _scroll, content);
            for (int i = 0; i < routes.Count; i++)
            {
                bool selected = i == _raceRouteIdx;
                Color acc = routes[i].IsCustom ? ColCyan : ColAmber;
                if (NeonButton(new Rect(0, i * 32, content.width - 4, 28), routes[i].DisplayName, ColCardAlt, acc, selected, 11))
                    _raceRouteIdx = i;
            }
            GUI.EndScrollView();
            cy = view.yMax + 14;

            if (NeonButton(new Rect(x, cy, 220, 36), "SEND CHALLENGE", ColAmberDark, ColAmber, fontSize: 13))
            {
                int wager = 0;
                int.TryParse((_raceWagerField ?? "0").Replace(",", "").Replace(" ", ""), out wager);
                if (wager < 0) wager = 0;
                RaceManager.SendInvite(_raceTargetGuid, _raceTargetName, wager, _raceRouteIdx);
                _racePanelOpen = false;
                Visible = false;
                try { Cursor.lockState = CursorLockMode.Locked; } catch { }
            }
            if (NeonButton(new Rect(x + 232, cy, 120, 36), "BACK", ColCardAlt, ColMuted, fontSize: 12))
            {
                _racePanelOpen = false;
            }
        }

        private void DrawGiftPanel(float left, float y, float width)
        {
            DrawCard(new Rect(left, y, width, 240), ColCard, ColGreen * 0.85f);
            float x = left + 16;
            float w = width - 32;
            float cy = y + 16;

            var hs = new GUIStyle(_titleStyle) { fontSize = 15 };
            hs.normal.textColor = ColGreen;
            GUI.Label(new Rect(x, cy, w, 24), $"SEND GIFT TO  {_giftTargetName.ToUpperInvariant()}", hs);
            cy += 36;

            GUI.Label(new Rect(x, cy, 120, 26), "AMOUNT (¥):", _mutedStyle);
            _giftAmountField = DarkTextField(new Rect(x + 100, cy, 190, 26), _giftAmountField, 12);
            var balS = new GUIStyle(_labelStyle) { fontSize = 12, alignment = TextAnchor.MiddleRight };
            balS.normal.textColor = ColGreen;
            GUI.Label(new Rect(x + 295, cy, w - 295, 26), $"BALANCE: ¥{RaceManager.CurrentMoney:N0}", balS);
            cy += 42;

            int[] presets = { 10000, 50000, 100000, 250000, 500000, 1000000 };
            string[] labels = { "¥10K", "¥50K", "¥100K", "¥250K", "¥500K", "¥1M" };
            float pw = (w - 30) / 6f;
            for (int i = 0; i < presets.Length; i++)
            {
                bool sel = _giftAmountField == presets[i].ToString();
                if (NeonButton(new Rect(x + i * (pw + 6), cy, pw, 28), labels[i], ColCardAlt, ColGreen, sel, 11))
                    _giftAmountField = presets[i].ToString();
            }
            cy += 52;

            if (NeonButton(new Rect(x, cy, 220, 38), "SEND MONEY", ColGreenDark, ColGreen, fontSize: 13))
            {
                int amt = 0;
                int.TryParse((_giftAmountField ?? "0").Replace(",", "").Replace(" ", ""), out amt);
                if (amt <= 0)
                {
                    Session.Fail("Enter a valid gift amount.");
                }
                else if (RaceManager.CurrentMoney < amt)
                {
                    Session.Fail($"Insufficient funds (¥{RaceManager.CurrentMoney:N0}).");
                }
                else
                {
                    RaceManager.ChangeMoney(-amt);
                    Transport.SendDonate(_giftTargetGuid, amt);
                    PushToast("GIFT SENT", $"-¥{amt:N0}", $"to {_giftTargetName}", ColCyan, 5.0f);
                    _giftPanelOpen = false;
                }
            }
            if (NeonButton(new Rect(x + 234, cy, 120, 38), "BACK", ColCardAlt, ColMuted, fontSize: 12))
            {
                _giftPanelOpen = false;
            }
        }

        private void DrawRightToasts()
        {
            if (_toasts.Count == 0) return;
            float now = Time.realtimeSinceStartup;
            var old = GUI.matrix;
            GUI.matrix = Matrix4x4.identity;

            float y = 80f;
            for (int i = _toasts.Count - 1; i >= 0; i--)
            {
                var t = _toasts[i];
                if (now >= t.ExpiresAt)
                {
                    _toasts.RemoveAt(i);
                    continue;
                }
                float age = now - t.CreatedAt;
                float left = t.ExpiresAt - now;
                float slideIn = Mathf.Clamp01(age / 0.25f);
                float slideOut = Mathf.Clamp01(left / 0.35f);
                float alpha = Mathf.Min(slideIn, slideOut);
                float eased = 1f - (1f - slideIn) * (1f - slideIn);

                float cardW = 260f;
                float cardH = 74f;
                float x = Screen.width - 18f - cardW * eased + (1f - slideOut) * 140f;

                var bg = ColBg; bg.a *= alpha;
                var acc = t.Accent; acc.a *= alpha;
                var card = new Rect(x, y, cardW, cardH);
                DrawCard(card, bg, acc);
                Fill(new Rect(card.x, card.y, 4f, card.height), acc);

                var ts = new GUIStyle(_mutedStyle) { fontSize = 10, fontStyle = FontStyle.Bold };
                ts.normal.textColor = acc;
                GUI.Label(new Rect(card.x + 14, card.y + 8, card.width - 20, 16), t.Title, ts);

                var ams = new GUIStyle(_labelStyle) { fontSize = 19, fontStyle = FontStyle.Bold };
                ams.normal.textColor = new Color(1f, 1f, 1f, alpha);
                GUI.Label(new Rect(card.x + 14, card.y + 24, card.width - 20, 26), t.Amount, ams);

                var ss = new GUIStyle(_mutedStyle) { fontSize = 11 };
                ss.normal.textColor = new Color(0.8f, 0.85f, 0.95f, alpha);
                GUI.Label(new Rect(card.x + 14, card.y + 50, card.width - 20, 18), t.Subtitle, ss);

                y += cardH + 10f;
            }

            GUI.matrix = old;
            GUI.color = Color.white;
        }

        private float DrawVoice(float left, float y, float width)
        {
            DrawCard(new Rect(left, y, width, 108), ColCard, ColBorder);
            float x = left + 14;
            float w = width - 28;
            float cy = y + 10;

            if (NeonButton(new Rect(x, cy, 150, 26),
                VoiceChat.Enabled ? "VOICE: ON" : "VOICE: OFF",
                ColCardAlt, VoiceChat.Enabled ? ColGreen : ColMuted, VoiceChat.Enabled, 11))
                VoiceChat.Enabled = !VoiceChat.Enabled;

            if (NeonButton(new Rect(x + 158, cy, 180, 26),
                VoiceChat.OpenMic ? "MODE: OPEN MIC" : $"MODE: PTT [{VoiceChat.PttKey}]",
                ColCardAlt, VoiceChat.OpenMic ? ColCyan : ColAmber, false, 11))
                VoiceChat.OpenMic = !VoiceChat.OpenMic;

            var devices = VoiceChat.Devices();
            GUI.Label(new Rect(x + 350, cy + 2, 160, 22), $"Devices: {devices.Length}", _mutedStyle);
            cy += 34;

            string micLabel = "Default (auto)";
            if (devices.Length > 0)
            {
                _deviceIndex = Mathf.Clamp(_deviceIndex, 0, devices.Length - 1);
                string dn = devices[_deviceIndex] ?? ("Mic " + _deviceIndex);
                micLabel = dn.Length > 28 ? dn.Substring(0, 28) + "..." : dn;
            }
            else if (!string.IsNullOrEmpty(VoiceChat.ActiveMicName))
            {
                string dn = VoiceChat.ActiveMicName;
                micLabel = dn.Length > 28 ? dn.Substring(0, 28) + "..." : dn;
            }

            if (NeonButton(new Rect(x, cy, w - 130, 26), $"MIC: {micLabel}", ColCardAlt, ColCyan, fontSize: 11))
            {
                if (devices.Length > 0)
                {
                    _deviceIndex = (_deviceIndex + 1) % devices.Length;
                    if (VoiceChat.MicReady) VoiceChat.StartMic(devices[_deviceIndex], _deviceIndex);
                }
            }
            if (NeonButton(new Rect(x + w - 120, cy, 120, 26),
                VoiceChat.MicReady ? "STOP MIC" : "START MIC",
                VoiceChat.MicReady ? ColRedDark : ColGreenDark,
                VoiceChat.MicReady ? ColRed : ColGreen, fontSize: 11))
            {
                if (VoiceChat.MicReady) VoiceChat.StopMic();
                else VoiceChat.StartMic(devices.Length > 0 ? devices[Mathf.Clamp(_deviceIndex, 0, devices.Length - 1)] : null, _deviceIndex);
            }
            cy += 34;

            // Smooth mic level meter + live TX indicator
            var bar = new Rect(x, cy, w - 108, 12);
            DrawCard(bar, new Color(0.03f, 0.04f, 0.07f, 0.95f), ColBorder);
            float level = VoiceChat.MicReady ? Mathf.Clamp01(VoiceChat.MicLevel) : 0f;
            if (level > 0.01f)
                Fill(new Rect(bar.x + 1, bar.y + 1, (bar.width - 2) * level, bar.height - 2), Color.Lerp(ColGreen, ColRed, level));
            var txS = new GUIStyle(_mutedStyle) { fontSize = 11, fontStyle = FontStyle.Bold };
            txS.normal.textColor = VoiceChat.IsTransmitting ? ColGreen : ColMuted;
            GUI.Label(new Rect(x + w - 98, cy - 3, 98, 18),
                $"{(int)(level * 100)}% {(VoiceChat.IsTransmitting ? "[TX]" : "")}", txS);

            return y + 116;
        }

        // ---------------- Race HUD ----------------

        private void DrawRaceHud()
        {
            if (!Session.InSession || RaceManager.Phase == RacePhase.Idle) return;

            var old = GUI.matrix;
            GUI.matrix = Matrix4x4.identity;
            float sw = Screen.width;
            float sh = Screen.height;

            if (RaceManager.Phase == RacePhase.WaitingAccept)
            {
                bool isGrp = RaceManager.IsGroupRace;
                var box = new Rect(sw * 0.5f - 240, 32, 480, isGrp ? 98 : 74);
                DrawCard(box, ColBg, ColAmber);
                Fill(new Rect(box.x, box.y, box.width, 3), ColAmber);
                var st = new GUIStyle(_centerStyle) { fontSize = 15, fontStyle = FontStyle.Bold };
                st.normal.textColor = ColAmber;
                if (isGrp)
                {
                    GUI.Label(new Rect(box.x, box.y + 8, box.width, 24),
                        $"GROUP RACE INVITE  —  {RaceManager.GroupAcceptedCount}/{RaceManager.GroupInvitedTotal} ACCEPTED", st);
                    st.fontSize = 12; st.fontStyle = FontStyle.Normal; st.normal.textColor = ColText;
                    GUI.Label(new Rect(box.x, box.y + 34, box.width, 22),
                        $"¥{RaceManager.Wager:N0}/player   •   {RaceManager.RouteName}   •   AUTO-START IN {RaceManager.InviteSecondsLeft:0}s", st);
                    st.fontSize = 11; st.fontStyle = FontStyle.Bold;
                    st.normal.textColor = RaceManager.GroupAcceptedCount >= 2 ? ColGreen : ColMuted;
                    GUI.Label(new Rect(box.x, box.y + 62, box.width, 22),
                        RaceManager.GroupAcceptedCount >= 2
                            ? "[ENTER] LAUNCH NOW   •   [BACKSPACE] CANCEL"
                            : "Waiting for players to accept...   •   [BACKSPACE] CANCEL", st);
                }
                else
                {
                    GUI.Label(new Rect(box.x, box.y + 10, box.width, 26), $"WAITING FOR {RaceManager.OpponentName.ToUpperInvariant()}...", st);
                    st.fontSize = 12; st.fontStyle = FontStyle.Normal; st.normal.textColor = ColText;
                    GUI.Label(new Rect(box.x, box.y + 38, box.width, 24),
                        $"¥{RaceManager.Wager:N0}   •   {RaceManager.RouteName}   •   {RaceManager.InviteSecondsLeft:0}s", st);
                }
            }
            else if (RaceManager.Phase == RacePhase.IncomingInvite)
            {
                if (RaceManager.IsGroupRace && RaceManager.LocalAcceptedGroup)
                {
                    var box = new Rect(sw * 0.5f - 230, 32, 460, 72);
                    DrawCard(box, ColBg, ColGreen);
                    Fill(new Rect(box.x, box.y, box.width, 3), ColGreen);
                    var st = new GUIStyle(_centerStyle) { fontSize = 15, fontStyle = FontStyle.Bold };
                    st.normal.textColor = ColGreen;
                    GUI.Label(new Rect(box.x, box.y + 10, box.width, 24),
                        $"GROUP RACE ACCEPTED! ({RaceManager.GroupAcceptedCount}/{RaceManager.GroupInvitedTotal} READY)", st);
                    st.fontSize = 12; st.fontStyle = FontStyle.Normal; st.normal.textColor = ColText;
                    GUI.Label(new Rect(box.x, box.y + 38, box.width, 22),
                        $"Teleporting to {RaceManager.RouteName} when timer ends...", st);
                }
                else
                {
                    var box = new Rect(sw * 0.5f - 260, sh * 0.19f, 520, 158);
                    DrawCard(box, ColBg, ColAmber);
                    Fill(new Rect(box.x, box.y, box.width, 4), ColAmber);
                    var st = new GUIStyle(_centerStyle) { fontSize = 18, fontStyle = FontStyle.Bold };
                    st.normal.textColor = ColAmber;
                    GUI.Label(new Rect(box.x, box.y + 12, box.width, 28),
                        RaceManager.IsGroupRace
                            ? $"GROUP RACE INVITE FROM {RaceManager.OpponentName.ToUpperInvariant()}"
                            : $"RACE CHALLENGE FROM {RaceManager.OpponentName.ToUpperInvariant()}", st);

                    st.fontSize = 14; st.normal.textColor = ColGreen;
                    if (RaceManager.IsGroupRace)
                    {
                        int pot = RaceManager.Wager * Math.Max(2, RaceManager.GroupInvitedTotal);
                        GUI.Label(new Rect(box.x, box.y + 44, box.width, 24),
                            $"WAGER: ¥{RaceManager.Wager:N0}   •   UP TO ¥{pot:N0} POT (+10% BONUS)", st);
                    }
                    else
                    {
                        GUI.Label(new Rect(box.x, box.y + 44, box.width, 24),
                            $"WAGER: ¥{RaceManager.Wager:N0}   •   WIN: +¥{RaceManager.WinnerNetProfit(RaceManager.Wager):N0} (+10%)", st);
                    }

                    st.fontSize = 12; st.fontStyle = FontStyle.Normal; st.normal.textColor = ColCyan;
                    string extra = RaceManager.IsGroupRace
                        ? $"   •   READY {RaceManager.GroupAcceptedCount}/{RaceManager.GroupInvitedTotal}"
                        : "";
                    GUI.Label(new Rect(box.x, box.y + 72, box.width, 22),
                        $"{RaceManager.RouteName}{extra}   •   {RaceManager.InviteSecondsLeft:0}s LEFT", st);

                    if (NeonButton(new Rect(box.x + 30, box.y + 106, 220, 36), "[Y] ACCEPT RACE", ColGreenDark, ColGreen, fontSize: 13))
                        RaceManager.AcceptInvite();
                    if (NeonButton(new Rect(box.x + 270, box.y + 106, 220, 36), "[N] DECLINE", ColRedDark, ColRed, fontSize: 13))
                        RaceManager.DeclineInvite("declined");
                }
            }
            else if (RaceManager.Phase == RacePhase.Countdown)
            {
                int sec = Mathf.CeilToInt(RaceManager.CountdownRemaining);
                string txt = sec > 0 ? sec.ToString() : "GO!";
                var box = new Rect(sw * 0.5f - 115, sh * 0.28f, 230, 114);
                DrawCard(box, new Color(0.03f, 0.04f, 0.07f, 0.78f), sec > 0 ? ColAmber : ColGreen);
                _countdownStyle.normal.textColor = sec > 0 ? ColAmber : ColGreen;
                GUI.Label(box, txt, _countdownStyle);
            }
            else if (RaceManager.Phase == RacePhase.Racing)
            {
                var box = new Rect(sw * 0.5f - 200, 14, 400, 70);
                DrawCard(box, new Color(0.04f, 0.05f, 0.09f, 0.88f), RaceManager.Position == 1 ? ColAmber : ColCyan);
                Fill(new Rect(box.x, box.y, box.width, 3), RaceManager.Position == 1 ? ColAmber : ColCyan);

                _raceTitleStyle.normal.textColor = RaceManager.Position == 1 ? ColAmber : ColText;
                string potTxt = RaceManager.IsGroupRace ? $"POT ¥{RaceManager.GroupPot:N0}" : $"¥{RaceManager.Wager:N0}";
                GUI.Label(new Rect(box.x, box.y + 8, box.width, 26),
                    $"P{RaceManager.Position}/{RaceManager.ParticipantCount}    |    {RaceManager.FormatTime(RaceManager.ElapsedTime)}    |    {potTxt}", _raceTitleStyle);

                string dirHint = "";
                if (RaceManager.TryGetNextCheckpoint(out Vector3 cpPos, out bool isFinish))
                {
                    var local = LocalCar.Car;
                    if (LocalCar.Alive(local))
                    {
                        Vector3 toCp = cpPos - local.transform.position;
                        toCp.y = 0f;
                        if (toCp.sqrMagnitude > 1f)
                        {
                            float signed = Vector3.SignedAngle(local.transform.forward, toCp.normalized, Vector3.up);
                            dirHint = Mathf.Abs(signed) < 20f ? "▲ STRAIGHT"
                                    : (signed > 125f || signed < -125f ? "▼ TURN AROUND"
                                    : (signed > 0f ? "▶ RIGHT" : "◀ LEFT"));
                        }
                    }

                    _raceSubStyle.normal.textColor = ColCyan;
                    GUI.Label(new Rect(box.x, box.y + 38, box.width, 24),
                        $"CP {Mathf.Min(RaceManager.CheckpointIndex + 1, RaceManager.TotalCheckpoints)}/{RaceManager.TotalCheckpoints}   •   {RaceManager.DistanceToNext:0}m   •   {dirHint}", _raceSubStyle);
                }
                else
                {
                    _raceSubStyle.normal.textColor = ColCyan;
                    GUI.Label(new Rect(box.x, box.y + 38, box.width, 24),
                        $"CP {Mathf.Min(RaceManager.CheckpointIndex + 1, RaceManager.TotalCheckpoints)}/{RaceManager.TotalCheckpoints}   •   NEXT: {RaceManager.DistanceToNext:0}m", _raceSubStyle);
                }

                // Live multi-player standings card on the right during 2–8 player Group Races!
                if (RaceManager.IsGroupRace && RaceManager.Standings.Count > 0)
                {
                    int n = Math.Min(8, RaceManager.Standings.Count);
                    float lbW = 224f;
                    float lbH = 28f + n * 22f;
                    var lb = new Rect(sw - lbW - 16f, 150f, lbW, lbH);
                    DrawCard(lb, new Color(0.04f, 0.05f, 0.09f, 0.86f), ColAmber * 0.75f);
                    var hdr = new GUIStyle(_badgeStyle) { fontSize = 10, alignment = TextAnchor.MiddleLeft };
                    hdr.normal.textColor = ColAmber;
                    GUI.Label(new Rect(lb.x + 10, lb.y + 4, lbW - 20, 18), "LIVE STANDINGS", hdr);
                    var rowS = new GUIStyle(_labelStyle) { fontSize = 11 };
                    for (int i = 0; i < n; i++)
                    {
                        var stEntry = RaceManager.Standings[i];
                        bool isMe = stEntry.Guid == Session.MyGuid;
                        rowS.fontStyle = isMe ? FontStyle.Bold : FontStyle.Normal;
                        rowS.normal.textColor = stEntry.Forfeited ? ColMuted
                            : (stEntry.Finished ? ColGreen : (isMe ? ColCyan : (i == 0 ? ColAmber : ColText)));
                        string rightTag = stEntry.Forfeited ? "DNF"
                            : (stEntry.Finished ? RaceManager.FormatTime(stEntry.FinishMs / 1000f) : $"CP {stEntry.Checkpoint}");
                        string nm = stEntry.Name ?? "Player";
                        if (nm.Length > 13) nm = nm.Substring(0, 13);
                        GUI.Label(new Rect(lb.x + 10, lb.y + 24 + i * 22, lbW - 70, 20), $"{i + 1}. {nm}", rowS);
                        var rS = new GUIStyle(rowS) { alignment = TextAnchor.MiddleRight };
                        GUI.Label(new Rect(lb.x + lbW - 64, lb.y + 24 + i * 22, 54, 20), rightTag, rS);
                    }
                }
            }
            else if (RaceManager.Phase == RacePhase.Finished)
            {
                Color c = RaceManager.ResultRefunded ? ColCyan : (RaceManager.ResultWon ? ColGreen : ColRed);
                float p = RaceManager.ResultProgress;
                float enter = Mathf.Clamp01(p / 0.10f);
                float eased = 1f - Mathf.Pow(1f - enter, 3f);
                float pulse = 0.85f + 0.15f * Mathf.Sin(Time.realtimeSinceStartup * 7f);

                // Victory neon confetti sparks across screen!
                if (RaceManager.ResultWon && !RaceManager.ResultRefunded)
                {
                    Color[] confetti = { ColAmber, ColGreen, ColCyan, new Color(1f, 0.25f, 0.72f), Color.white };
                    for (int i = 0; i < 28; i++)
                    {
                        float seed = (i * 73.17f) % 100f / 100f;
                        float cx = sw * seed + Mathf.Sin(p * 10f + i) * 38f;
                        float cy = ((p * 1.4f + (i * 0.037f)) % 1.0f) * sh;
                        float sz = 6f + (i % 4) * 3f;
                        var cc = confetti[i % confetti.Length];
                        cc.a = (1f - p * 0.45f) * 0.9f;
                        Fill(new Rect(cx, cy, sz, sz * 0.6f), cc);
                    }
                }

                float bw = 480f + (1f - eased) * 140f;
                float bh = 128f;
                float by = Mathf.Lerp(-120f, sh * 0.22f, eased);
                var box = new Rect(sw * 0.5f - bw * 0.5f, by, bw, bh);
                DrawCard(box, new Color(0.04f, 0.05f, 0.09f, 0.94f), c * pulse);
                Fill(new Rect(box.x, box.y, box.width, 5), c);
                Fill(new Rect(box.x, box.yMax - 4, box.width * (1f - p), 4), c);

                var st = new GUIStyle(_centerStyle) { fontSize = Mathf.RoundToInt(32f * (0.94f + 0.06f * pulse)), fontStyle = FontStyle.Bold };
                st.normal.textColor = c;
                GUI.Label(new Rect(box.x, box.y + 14, box.width, 40), RaceManager.ResultTitle, st);

                st.fontSize = 15; st.fontStyle = FontStyle.Bold; st.normal.textColor = ColText;
                GUI.Label(new Rect(box.x, box.y + 56, box.width, 26), RaceManager.ResultDetail, st);

                st.fontSize = 11; st.fontStyle = FontStyle.Normal; st.normal.textColor = ColMuted;
                GUI.Label(new Rect(box.x, box.y + 88, box.width, 22),
                    $"Returning to original map location in {Mathf.CeilToInt(RaceManager.ResultTimeLeft)}s...", st);
            }

            GUI.matrix = old;
            GUI.color = Color.white;
        }

        // ---------------- Overlay (when menu closed) ----------------

        private void DrawOverlay()
        {
            if (!Session.InSession) return;
            GUI.matrix = Matrix4x4.identity;

            int pCount = Session.Players.Count;
            int money = RaceManager.CurrentMoney;
            if (pCount != _lastBadgePlayers || money != _lastBadgeMoney)
            {
                _lastBadgePlayers = pCount;
                _lastBadgeMoney = money;
                _cachedBadgeText = $"[F8] ONLINE  {pCount}/{Const.MaxPlayers}   •   ¥{money:N0}";
            }

            var badge = new Rect(14, 14, 230, 28);
            DrawCard(badge, new Color(0.05f, 0.06f, 0.10f, 0.80f), ColCyan * 0.65f);
            GUI.Label(badge, _cachedBadgeText, _badgeStyle);

            var gm = Bootstrap.Ghosts;
            if (gm == null || gm.Count == 0) return;

            var cam = LocalCar.MainCam;
            var local = LocalCar.Car;
            if (cam == null || !LocalCar.Alive(local)) return;
            Vector3 me = local.transform.position;
            Vector3 camPos = cam.transform.position;
            Vector3 camFwd = cam.transform.forward;

            bool inRace = RaceManager.Phase == RacePhase.Racing || RaceManager.Phase == RacePhase.Countdown;
            float maxTagDist = inRace ? 100f : 140f;
            float yOffset = inRace ? 2.45f : 2.25f;

            foreach (var ghost in gm.All)
            {
                if (ghost == null || !LocalCar.Alive(ghost.Root)) continue;
                Vector3 target = ghost.Root.transform.position + Vector3.up * yOffset;
                Vector3 toTarget = target - camPos;
                if (Vector3.Dot(camFwd, toTarget) <= 0f) continue;

                float dist = Vector3.Distance(me, ghost.Root.transform.position);
                if (dist > maxTagDist) continue;

                Vector3 world = cam.WorldToScreenPoint(target);
                bool onScreen = world.z > 0f && world.x >= 0f && world.x <= Screen.width &&
                                world.y >= 0f && world.y <= Screen.height;
                if (!onScreen) continue;

                Vector2 point = new Vector2(world.x, Screen.height - world.y);
                var tc = MapRadar.ColorFor(ghost.Guid);
                tc.a = inRace ? 0.78f : 0.85f;
                _ghostTagStyle.normal.textColor = tc;
                GUI.Label(new Rect(point.x - 90, point.y - 10, 180, 20), $"{ghost.Name}  {dist:0}m", _ghostTagStyle);
            }
        }

        private void DrawNotice()
        {
            if (Session.NoticeUntil <= Time.realtimeSinceStartup || string.IsNullOrEmpty(Session.Notice)) return;
            var old = GUI.matrix;
            GUI.matrix = Matrix4x4.identity;
            var rect = new Rect(Screen.width * 0.5f - 280, Screen.height - 90, 560, 34);
            DrawCard(rect, new Color(0.05f, 0.07f, 0.12f, 0.90f), ColCyan * 0.8f);
            GUI.Label(rect, Session.Notice, _noticeStyle);
            GUI.matrix = old;
        }

        private void DrawPhotoHint()
        {
            var old = GUI.matrix;
            GUI.matrix = Matrix4x4.identity;
            var rect = new Rect(14, Screen.height - 44, 480, 30);
            DrawCard(rect, new Color(0.04f, 0.05f, 0.09f, 0.78f), ColCyan * 0.6f);
            GUI.Label(rect, "PHOTO CAM  |  WASD Move • Q/E Height • RMB Look • Scroll FOV • F9 Exit", _noticeStyle);
            GUI.matrix = old;
        }

        private void DrawVoiceSpeakersHud()
        {
            if (!Session.InSession) return;
            VoiceChat.FillActiveSpeakers(_activeSpeakers);
            if (_activeSpeakers.Count == 0) return;

            var old = GUI.matrix;
            GUI.matrix = Matrix4x4.identity;
            float y = 16f;
            for (int i = 0; i < _activeSpeakers.Count && i < 4; i++)
            {
                var r = new Rect(Screen.width - 214, y, 198, 26);
                DrawCard(r, new Color(0.04f, 0.10f, 0.07f, 0.88f), ColGreen);
                _badgeStyle.normal.textColor = ColGreen;
                GUI.Label(r, $"MIC • {_activeSpeakers[i]}", _badgeStyle);
                y += 30f;
            }
            _badgeStyle.normal.textColor = ColCyan;
            GUI.matrix = old;
        }

        private void DrawGameModesHud()
        {
            var old = GUI.matrix;
            GUI.matrix = Matrix4x4.identity;
            float sw = Screen.width;

            if (GameModes.Current == ActiveGameMode.DriftBattle)
            {
                var box = new Rect(sw * 0.5f - 190, 14, 380, 68);
                DrawCard(box, new Color(0.04f, 0.05f, 0.09f, 0.88f), GameModes.IsTandem ? ColAmber : ColGreen);
                _raceTitleStyle.normal.textColor = GameModes.IsTandem ? ColAmber : ColGreen;
                string tandem = GameModes.IsTandem ? "  •  2x TANDEM!" : "";
                GUI.Label(new Rect(box.x, box.y + 8, box.width, 26), $"DRIFT {GameModes.MyDriftScore:N0} PTS{tandem}", _raceTitleStyle);
                _raceSubStyle.normal.textColor = ColText;
                GUI.Label(new Rect(box.x, box.y + 38, box.width, 22), $"TIME: {Mathf.Max(0f, GameModes.TimerRemaining):0.0}s   •   COMBO: +{GameModes.CurrentDriftCombo:N0}", _raceSubStyle);
            }
            else if (GameModes.Current == ActiveGameMode.DragRoll)
            {
                var box = new Rect(sw * 0.5f - 210, 14, 420, 64);
                DrawCard(box, new Color(0.04f, 0.05f, 0.09f, 0.88f), ColCyan);
                _raceTitleStyle.normal.textColor = ColCyan;
                GUI.Label(new Rect(box.x, box.y + 8, box.width, 24), $"DRAG / ROLL  •  {GameModes.DragElapsed:F2}s", _raceTitleStyle);
                _raceSubStyle.normal.textColor = ColText;
                string s0 = GameModes.Split0to100 > 0 ? $"{GameModes.Split0to100:F2}s" : "--";
                string s1 = GameModes.Split100to200 > 0 ? $"{GameModes.Split100to200:F2}s" : "--";
                string s4 = GameModes.Split400m > 0 ? $"{GameModes.Split400m:F2}s" : "--";
                GUI.Label(new Rect(box.x, box.y + 36, box.width, 20), $"0-100: {s0}  |  100-200: {s1}  |  400m: {s4}", _raceSubStyle);
            }
            else if (GameModes.Current == ActiveGameMode.TagPursuit)
            {
                bool iAmCop = GameModes.CopGuid == Session.MyGuid;
                var box = new Rect(sw * 0.5f - 190, 14, 380, 60);
                DrawCard(box, new Color(0.04f, 0.05f, 0.09f, 0.88f), iAmCop ? ColRed : ColCyan);
                _raceTitleStyle.normal.textColor = iAmCop ? ColRed : ColCyan;
                GUI.Label(new Rect(box.x, box.y + 8, box.width, 24), iAmCop ? "YOU ARE THE COP — TAG!" : "ESCAPE THE COP!", _raceTitleStyle);
                _raceSubStyle.normal.textColor = ColText;
                GUI.Label(new Rect(box.x, box.y + 34, box.width, 20), $"TIME LEFT: {Mathf.Max(0f, GameModes.TimerRemaining):0}s", _raceSubStyle);
            }
            else if (GameModes.IsRecordingRoute)
            {
                var box = new Rect(sw * 0.5f - 180, 52, 360, 32);
                DrawCard(box, new Color(0.04f, 0.05f, 0.09f, 0.88f), ColAmber);
                _raceSubStyle.normal.textColor = ColAmber;
                GUI.Label(box, $"RECORDING ROUTE: {GameModes.RecordedRoutePoints.Count} CPs  •  Press [K] to drop CP", _raceSubStyle);
            }

            GUI.matrix = old;
        }
    }
}
