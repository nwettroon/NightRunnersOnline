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
        private static Rect _window = new Rect(64, 64, 660, 560);
        private static string _codeField = "";
        private static string _hostPassword = "";
        private static string _joinPassword = "";
        private static bool _wantPublic;
        private static int _tab;
        private static int _deviceIndex;
        private static Vector2 _scroll;
        private static Vector2 _drag;
        private static bool _dragging;
        private static bool _wasInviteShowing;

        // Race challenge panel state
        private static bool _racePanelOpen;
        private static string _raceTargetGuid = "";
        private static string _raceTargetName = "";
        private static string _raceWagerField = "100000";
        private static int _raceRouteIdx;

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
        private static void EnsureStyles()
        {
            if (_titleStyle != null && LocalCar.Alive(_titleStyle) &&
                _labelStyle != null && LocalCar.Alive(_labelStyle) &&
                _mutedStyle != null && LocalCar.Alive(_mutedStyle) &&
                _centerStyle != null && LocalCar.Alive(_centerStyle) &&
                _fieldStyle != null && LocalCar.Alive(_fieldStyle))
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
        }

        public static void Register() => ClassInjector.RegisterTypeInIl2Cpp<ModUI>();

        public static void Toggle()
        {
            Visible = !Visible;
            if (!Visible) { _racePanelOpen = false; _giftPanelOpen = false; }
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

            // Temporarily unlock mouse cursor while a race invite popup is active
            bool inviteShowing = RaceManager.Phase == RacePhase.IncomingInvite;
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

            if (!Visible) return;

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
                if (GUI.skin == null) return;
                EnsureStyles();
                GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, Vector3.one * UiScale);
                if (Visible) DrawMenu();
                else DrawOverlay();
                DrawRaceHud();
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
                _menuFindTimer += Time.unscaledDeltaTime;
                if (_menuFindTimer > 0.6f)
                {
                    _menuFindTimer = 0f;
                    try { _pause = UnityEngine.Object.FindObjectOfType<pauseMenu>(); } catch { _pause = null; }
                    try { _driving = UnityEngine.Object.FindObjectOfType<drivingScene>(); } catch { _driving = null; }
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
            Session.MyName = DarkTextField(new Rect(left + 72, y + 6, 230, 24), Session.MyName, 18);
            var micStatus = VoiceChat.MicReady ? "MIC READY" : "MIC OFF";
            var micCol = VoiceChat.MicReady ? ColGreen : ColMuted;
            var msStyle = new GUIStyle(_labelStyle) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleRight };
            msStyle.normal.textColor = micCol;
            GUI.Label(new Rect(left + width - 250, y + 6, 238, 24), $"{micStatus}  •  PTT [{VoiceChat.PttKey}]", msStyle);
            y += 46;

            if (!Session.InSession)
            {
                // Sleek tab bar
                float tw = (width - 12) / 3f;
                if (NeonButton(new Rect(left, y, tw, 30), "HOST SESSION", ColCard, ColCyan, _tab == 0)) _tab = 0;
                if (NeonButton(new Rect(left + tw + 6, y, tw, 30), "JOIN BY CODE", ColCard, ColCyan, _tab == 1)) _tab = 1;
                if (NeonButton(new Rect(left + (tw + 6) * 2, y, tw, 30), "BROWSE SERVERS", ColCard, ColCyan, _tab == 2)) _tab = 2;
                y += 40;

                if (_tab == 0) y = DrawHost(left, y, width);
                else if (_tab == 1) y = DrawJoin(left, y, width);
                else DrawBrowse(left, y, width);
            }
            else
            {
                DrawSession(left, y, width);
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
                Transport.RequestList();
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
            cy = DrawServerGroup("PUBLIC (STEAM)", steamSnap, cy, content.width, "Click Refresh List to scan Steam lobbies.");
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
                GUI.Label(new Rect(10, cy + 4, width - 100, 22),
                    $"{s.Name}   •   {s.Players}/{Const.MaxPlayers}{(s.HasPassword ? "   [LOCKED]" : "")}", _labelStyle);
                if (NeonButton(new Rect(width - 78, cy + 3, 70, 24), "JOIN", ColGreenDark, ColGreen, fontSize: 11))
                    Transport.Join(s.Code, "");
                cy += 34;
            }
            return cy;
        }

        private void DrawSession(float left, float y, float width)
        {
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

            if (NeonButton(new Rect(left + width - 122, y + 9, 110, 28), "COPY CODE", ColCyanDark, ColCyan, fontSize: 11))
            {
                GUIUtility.systemCopyBuffer = Session.SessionCode;
                Session.Say("Session code copied!", 2.5f);
            }
            y += 56;

            // Player list card
            DrawCard(new Rect(left, y, width, 210), ColCard, ColBorder);
            var view = new Rect(left + 8, y + 8, width - 16, 194);
            var playersSnap = new System.Collections.Generic.List<PlayerInfo>(Session.Players.Values);
            var content = new Rect(0, 0, view.width - 18, Mathf.Max(194, playersSnap.Count * 36 + 8));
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
                    float bx = 252;
                    if (NeonButton(new Rect(bx, cy + 4, 58, 24), "RACE", ColAmberDark, ColAmber, fontSize: 10))
                    {
                        _raceTargetGuid = p.Guid;
                        _raceTargetName = p.Name;
                        _raceRouteIdx = 0;
                        RaceManager.RefreshRoutes();
                        _racePanelOpen = true;
                    }
                    bx += 63;
                    if (NeonButton(new Rect(bx, cy + 4, 56, 24), "GIFT", ColGreenDark, ColGreen, fontSize: 10))
                    {
                        _giftTargetGuid = p.Guid;
                        _giftTargetName = p.Name;
                        _giftPanelOpen = true;
                    }
                    bx += 61;
                    if (NeonButton(new Rect(bx, cy + 4, 58, 24), p.MutedByMe ? "UNMUTE" : "MUTE", ColCard, p.MutedByMe ? ColRed : ColMuted, fontSize: 9))
                        p.MutedByMe = !p.MutedByMe;
                    bx += 63;
                    if (Session.IsLocalLeader)
                    {
                        if (NeonButton(new Rect(bx, cy + 4, 52, 24), "LEAD", ColCyanDark, ColCyan, fontSize: 9))
                            Transport.TransferLeader(p.Guid);
                        bx += 57;
                        if (NeonButton(new Rect(bx, cy + 4, 50, 24), "KICK", ColRedDark, ColRed, fontSize: 9))
                            Transport.Kick(p.Guid);
                    }
                }
                cy += 36;
            }
            GUI.EndScrollView();
            y += 220;

            // Session controls row (cleanly sized to fit within 628px)
            float btnX = left;
            if (NeonButton(new Rect(btnX, y, 114, 28), "LEAVE", ColRedDark, ColRed, fontSize: 11))
                Transport.Leave();
            btnX += 120;
            if (Session.State == SessionState.Hosting)
            {
                if (NeonButton(new Rect(btnX, y, 128, 28),
                    Session.IsPublic ? "PUBLIC: ON" : "PUBLIC: OFF",
                    ColCardAlt, Session.IsPublic ? ColGreen : ColMuted, Session.IsPublic, 10))
                    Transport.SetPublic(!Session.IsPublic);
                btnX += 134;
            }
            var wMode = WeatherManager.CurrentMode;
            bool wActive = wMode != WeatherMode.NightDefault;
            Color wAccent = wMode == WeatherMode.RainyMorning ? ColCyan : (wMode == WeatherMode.RainyNight ? ColAmber : ColMuted);
            string wLabel = $"WEATHER: {WeatherManager.DisplayName(wMode)}";
            if (Session.IsLocalLeader)
            {
                if (NeonButton(new Rect(btnX, y, 224, 28), wLabel, ColCardAlt, wAccent, wActive, 10))
                {
                    var next = WeatherManager.NextMode(wMode);
                    WeatherManager.SetLocal(next, notify: true);
                    Transport.SendWeather((byte)next);
                }
                btnX += 230;
            }
            else
            {
                var wRect = new Rect(btnX, y, 210, 28);
                DrawCard(wRect, ColCardAlt, wActive ? wAccent * 0.7f : ColBorder);
                var ws = new GUIStyle(_centerStyle) { fontSize = 10, fontStyle = FontStyle.Bold };
                ws.normal.textColor = wActive ? wAccent : ColMuted;
                GUI.Label(wRect, wLabel, ws);
                btnX += 216;
            }
            if (RaceManager.IsBusy)
            {
                float remW = Mathf.Max(100f, left + width - btnX);
                if (NeonButton(new Rect(btnX, y, remW, 28),
                    RaceManager.Phase == RacePhase.Racing ? "FORFEIT" : "CANCEL RACE",
                    ColAmberDark, ColAmber, fontSize: 10))
                    RaceManager.CancelOrForfeit();
            }
            y += 38;

            DrawVoice(left, y, width);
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
                var box = new Rect(sw * 0.5f - 220, 36, 440, 74);
                DrawCard(box, ColBg, ColAmber);
                Fill(new Rect(box.x, box.y, box.width, 3), ColAmber);
                var st = new GUIStyle(_centerStyle) { fontSize = 15, fontStyle = FontStyle.Bold };
                st.normal.textColor = ColAmber;
                GUI.Label(new Rect(box.x, box.y + 10, box.width, 26), $"WAITING FOR {RaceManager.OpponentName.ToUpperInvariant()}...", st);
                st.fontSize = 12; st.fontStyle = FontStyle.Normal; st.normal.textColor = ColText;
                GUI.Label(new Rect(box.x, box.y + 38, box.width, 24),
                    $"¥{RaceManager.Wager:N0}   •   {RaceManager.RouteName}   •   {RaceManager.InviteSecondsLeft:0}s", st);
            }
            else if (RaceManager.Phase == RacePhase.IncomingInvite)
            {
                var box = new Rect(sw * 0.5f - 250, sh * 0.20f, 500, 152);
                DrawCard(box, ColBg, ColAmber);
                Fill(new Rect(box.x, box.y, box.width, 4), ColAmber);
                var st = new GUIStyle(_centerStyle) { fontSize = 19, fontStyle = FontStyle.Bold };
                st.normal.textColor = ColAmber;
                GUI.Label(new Rect(box.x, box.y + 12, box.width, 28),
                    $"RACE CHALLENGE FROM {RaceManager.OpponentName.ToUpperInvariant()}", st);

                st.fontSize = 15; st.normal.textColor = ColGreen;
                GUI.Label(new Rect(box.x, box.y + 44, box.width, 24),
                    $"WAGER: ¥{RaceManager.Wager:N0}   •   WIN: +¥{RaceManager.WinnerNetProfit(RaceManager.Wager):N0} (+10%)", st);

                st.fontSize = 12; st.fontStyle = FontStyle.Normal; st.normal.textColor = ColCyan;
                GUI.Label(new Rect(box.x, box.y + 70, box.width, 22),
                    $"{RaceManager.RouteName}    •    {RaceManager.InviteSecondsLeft:0}s LEFT", st);

                if (NeonButton(new Rect(box.x + 28, box.y + 102, 210, 36), "[Y] ACCEPT RACE", ColGreenDark, ColGreen, fontSize: 13))
                    RaceManager.AcceptInvite();
                if (NeonButton(new Rect(box.x + 262, box.y + 102, 210, 36), "[N] DECLINE", ColRedDark, ColRed, fontSize: 13))
                    RaceManager.DeclineInvite("declined");
            }
            else if (RaceManager.Phase == RacePhase.Countdown)
            {
                int sec = Mathf.CeilToInt(RaceManager.CountdownRemaining);
                string txt = sec > 0 ? sec.ToString() : "GO!";
                var box = new Rect(sw * 0.5f - 115, sh * 0.28f, 230, 114);
                DrawCard(box, new Color(0.03f, 0.04f, 0.07f, 0.78f), sec > 0 ? ColAmber : ColGreen);
                var st = new GUIStyle(_centerStyle) { fontSize = 58, fontStyle = FontStyle.Bold };
                st.normal.textColor = sec > 0 ? ColAmber : ColGreen;
                GUI.Label(box, txt, st);
            }
            else if (RaceManager.Phase == RacePhase.Racing)
            {
                var box = new Rect(sw * 0.5f - 200, 14, 400, 70);
                DrawCard(box, new Color(0.04f, 0.05f, 0.09f, 0.88f), RaceManager.Position == 1 ? ColAmber : ColCyan);
                Fill(new Rect(box.x, box.y, box.width, 3), RaceManager.Position == 1 ? ColAmber : ColCyan);

                var st = new GUIStyle(_centerStyle) { fontSize = 16, fontStyle = FontStyle.Bold };
                st.normal.textColor = RaceManager.Position == 1 ? ColAmber : ColText;
                GUI.Label(new Rect(box.x, box.y + 8, box.width, 26),
                    $"P{RaceManager.Position}/2    |    {RaceManager.FormatTime(RaceManager.ElapsedTime)}    |    ¥{RaceManager.Wager:N0}", st);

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

                    st.fontSize = 13; st.fontStyle = FontStyle.Normal; st.normal.textColor = ColCyan;
                    GUI.Label(new Rect(box.x, box.y + 38, box.width, 24),
                        $"CP {Mathf.Min(RaceManager.CheckpointIndex + 1, RaceManager.TotalCheckpoints)}/{RaceManager.TotalCheckpoints}   •   {RaceManager.DistanceToNext:0}m   •   {dirHint}", st);

                    var cam = Camera.main;
                    if (cam != null)
                    {
                        Vector3 sp = cam.WorldToScreenPoint(cpPos + Vector3.up * 4f);
                        if (sp.z > 0f)
                        {
                            float gx = Mathf.Clamp(sp.x, 50f, sw - 50f);
                            float gy = Mathf.Clamp(sh - sp.y, 92f, sh - 40f);
                            var cs = new GUIStyle(_centerStyle) { fontSize = 14, fontStyle = FontStyle.Bold };
                            cs.normal.textColor = isFinish ? ColAmber : ColCyan;
                            GUI.Label(new Rect(gx - 80, gy - 14, 160, 28),
                                isFinish ? $"★ FINISH {RaceManager.DistanceToNext:0}m" : $"◆ CP {RaceManager.DistanceToNext:0}m", cs);
                        }
                    }
                }
                else
                {
                    st.fontSize = 13; st.fontStyle = FontStyle.Normal; st.normal.textColor = ColCyan;
                    GUI.Label(new Rect(box.x, box.y + 38, box.width, 24),
                        $"CP {Mathf.Min(RaceManager.CheckpointIndex + 1, RaceManager.TotalCheckpoints)}/{RaceManager.TotalCheckpoints}   •   NEXT: {RaceManager.DistanceToNext:0}m", st);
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

            var badge = new Rect(14, 14, 230, 28);
            DrawCard(badge, new Color(0.05f, 0.06f, 0.10f, 0.80f), ColCyan * 0.65f);
            var bs = new GUIStyle(_labelStyle) { fontSize = 11, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            bs.normal.textColor = ColCyan;
            GUI.Label(badge, $"[F8] ONLINE  {Session.Players.Count}/{Const.MaxPlayers}   •   ¥{RaceManager.CurrentMoney:N0}", bs);

            var cam = Camera.main;
            var local = LocalCar.Car;
            if (cam == null || !LocalCar.Alive(local)) return;
            Vector3 me = local.transform.position;

            var ghostSnap = Bootstrap.Ghosts?.All != null
                ? new System.Collections.Generic.List<GhostCar>(Bootstrap.Ghosts.All)
                : null;
            if (ghostSnap == null) return;
            foreach (var ghost in ghostSnap)
            {
                if (ghost == null || !LocalCar.Alive(ghost.Root)) continue;
                Vector3 target = ghost.Root.transform.position;
                Vector3 toTarget = target - cam.transform.position;
                if (Vector3.Dot(cam.transform.forward, toTarget) <= 0f) continue;

                float dist = Vector3.Distance(me, target);
                if (dist > 140f) continue;

                Vector3 world = cam.WorldToScreenPoint(target);
                bool onScreen = world.z > 0f && world.x >= 0f && world.x <= Screen.width &&
                                world.y >= 0f && world.y <= Screen.height;
                if (!onScreen) continue;

                Vector2 point = new Vector2(world.x, Screen.height - world.y);
                var style = new GUIStyle(_centerStyle) { fontSize = 13, fontStyle = FontStyle.Bold };
                style.normal.textColor = MapRadar.ColorFor(ghost.Guid);
                GUI.Label(new Rect(point.x - 90, point.y - 12, 180, 22), $"{ghost.Name}  {dist:0}m", style);
            }
        }

        private void DrawNotice()
        {
            if (Session.NoticeUntil <= Time.realtimeSinceStartup || string.IsNullOrEmpty(Session.Notice)) return;
            var old = GUI.matrix;
            GUI.matrix = Matrix4x4.identity;
            var rect = new Rect(Screen.width * 0.5f - 280, Screen.height - 90, 560, 34);
            DrawCard(rect, new Color(0.05f, 0.07f, 0.12f, 0.90f), ColCyan * 0.8f);
            var s = new GUIStyle(_centerStyle) { fontSize = 13, fontStyle = FontStyle.Bold };
            s.normal.textColor = ColText;
            GUI.Label(rect, Session.Notice, s);
            GUI.matrix = old;
        }
    }
}
