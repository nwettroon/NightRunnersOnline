using System;
using System.Collections.Generic;
using System.IO;
using NightRunnersOnline.Core;
using NightRunnersOnline.Net;
using UnityEngine;

namespace NightRunnersOnline.Game
{
    public enum ActiveGameMode : byte
    {
        None = 0,
        GroupRace = 1,
        DragRoll = 2,
        DriftBattle = 3,
        TagPursuit = 4
    }

    public class DriftEntry
    {
        public string Guid;
        public string Name;
        public int Score;
    }

    /// <summary>
    /// Competitive & social game modes:
    /// - Quick Chat / Emotes
    /// - Group Races (2–8 players with shared wager pot!)
    /// - Highway Drag & Roll Races (Standing or 60/80 km/h roll, live 0–100 / 100–200 / 400m splits!)
    /// - Drift Battle / Tandem Scoring (2x multiplier within 20m of another player!)
    /// - Cops & Robbers / Tag Pursuit (flashing red/blue siren lightbar synced across players!)
    /// - Custom Route Creator (saved to ModConfig)
    /// - Wangan / Time Attack Leaderboards
    /// </summary>
    public static class GameModes
    {
        public static readonly string[] QuickChatMessages =
        {
            "Let's Race!",
            "Follow Me!",
            "Nice Car!",
            "Car Meet!",
            "Wait — Garage",
            "Roll Race?",
            "Drift Time!",
            "GG!"
        };

        public static ActiveGameMode Current { get; private set; } = ActiveGameMode.None;
        public static string StatusLine { get; private set; } = "";
        public static float TimerRemaining { get; private set; }

        // Quick Chat
        public static void SendQuickChat(byte msgId)
        {
            if (msgId >= QuickChatMessages.Length) return;
            string txt = QuickChatMessages[msgId];
            UI.ModUI.PushCustomToast("CHAT • YOU", txt, "", new Color(0.12f, 0.86f, 1f), 4.0f);
            if (Session.InSession && Session.Players.Count > 1)
                Transport.SendFeature(FeatureOp.QuickChat, w => w.Write(msgId), reliable: true);
        }

        private static void OnQuickChat(string fromGuid, BinaryReader r)
        {
            byte id = r.ReadByte();
            if (id >= QuickChatMessages.Length) return;
            string name = Session.Players.TryGetValue(fromGuid, out var pi) ? pi.Name : "Player";
            UI.ModUI.PushCustomToast($"CHAT • {name.ToUpperInvariant()}", QuickChatMessages[id], "", new Color(0.12f, 0.86f, 1f), 5.0f);
        }

        // ---------------- Custom Route Creator ----------------
        public static bool IsRecordingRoute { get; private set; }
        public static readonly List<Vector3> RecordedRoutePoints = new();

        public static void StartRecordingRoute()
        {
            RecordedRoutePoints.Clear();
            IsRecordingRoute = true;
            DropCheckpoint();
            Session.Say("Recording route! Press [K] or DROP CP at each turn.", 5f);
        }

        public static void DropCheckpoint()
        {
            var car = LocalCar.Car;
            if (!LocalCar.IsDriving || !LocalCar.Alive(car)) return;
            RecordedRoutePoints.Add(LocalCar.ToNetworkPos(car.transform.position));
            Session.Say($"Checkpoint #{RecordedRoutePoints.Count} saved!", 2.2f);
        }

        public static void FinishAndSaveRoute(string name)
        {
            if (!IsRecordingRoute) return;
            if (RecordedRoutePoints.Count < 2) DropCheckpoint();
            IsRecordingRoute = false;
            if (RecordedRoutePoints.Count < 2)
            {
                Session.Fail("Need at least 2 checkpoints to save route.");
                return;
            }
            ModConfig.SaveCustomRoute(name, RecordedRoutePoints);
            RecordedRoutePoints.Clear();
            RaceManager.RefreshRoutes();
            Session.Say($"Custom route saved! Available in Race menu.", 4f);
        }

        public static void CancelRecordingRoute()
        {
            IsRecordingRoute = false;
            RecordedRoutePoints.Clear();
        }

        // ---------------- Wangan / Time Attack Leaderboards ----------------
        public static void OnTrackTimeCompleted(string routeId, float seconds, string driver)
        {
            if (string.IsNullOrEmpty(routeId) || seconds <= 0.1f) return;
            if (ModConfig.RecordBestTime(routeId, seconds, driver))
            {
                UI.ModUI.PushCustomToast("NEW RECORD!", $"{RaceManager.FormatTime(seconds)}", $"{driver} • {routeId}", new Color(1f, 0.78f, 0.18f), 5.5f);
                if (Session.InSession && Session.Players.Count > 1)
                {
                    Transport.SendFeature(FeatureOp.LeaderboardRecord, w =>
                    {
                        w.Write(routeId);
                        w.Write(seconds);
                        w.Write(driver ?? "Driver");
                    }, reliable: true);
                }
            }
        }

        private static void OnLeaderboardRecord(BinaryReader r)
        {
            string routeId = r.ReadString();
            float sec = r.ReadSingle();
            string driver = r.ReadString();
            if (ModConfig.RecordBestTime(routeId, sec, driver))
                UI.ModUI.PushCustomToast("SERVER RECORD!", $"{RaceManager.FormatTime(sec)}", $"{driver} • {routeId}", new Color(1f, 0.78f, 0.18f), 5.0f);
        }

        // ---------------- Drag / Roll Race (0–100 / 100–200 / 400m) ----------------
        private static bool _dragArmed;
        private static bool _dragStarted;
        private static float _dragRollTargetKmh;
        private static float _dragStartTime;
        private static Vector3 _dragStartPos;
        public static float Split0to100 { get; private set; } = -1f;
        public static float Split100to200 { get; private set; } = -1f;
        public static float Split400m { get; private set; } = -1f;
        public static float DragElapsed { get; private set; }
        private static float _hit100At = -1f;

        public static void StartDragRoll(float rollKmh)
        {
            var car = LocalCar.Car;
            if (!LocalCar.IsDriving || !LocalCar.Alive(car)) { Session.Fail("Enter your car first."); return; }
            StopActiveMode();
            Current = ActiveGameMode.DragRoll;
            _dragRollTargetKmh = rollKmh;
            _dragArmed = true;
            _dragStarted = false;
            Split0to100 = -1f;
            Split100to200 = -1f;
            Split400m = -1f;
            DragElapsed = 0f;
            _hit100At = -1f;
            StatusLine = rollKmh > 0 ? $"ROLL {rollKmh:0} KM/H — accelerate to launch!" : "STANDING 400M — hit gas to launch!";
            Session.Say(StatusLine, 4f);
        }

        private static void UpdateDragRoll()
        {
            var car = LocalCar.Car;
            if (!LocalCar.Alive(car) || car.rigid == null) return;
            float kmh = car.rigid.velocity.magnitude * 3.6f;

            if (_dragArmed && !_dragStarted)
            {
                bool trigger = _dragRollTargetKmh > 0 ? kmh >= _dragRollTargetKmh : (car.gasInput > 0.35f && kmh > 3f);
                if (trigger)
                {
                    _dragStarted = true;
                    _dragStartTime = Time.realtimeSinceStartup;
                    _dragStartPos = car.transform.position;
                    Session.Say("TIMING STARTED! GO!", 2f);
                }
                return;
            }

            if (!_dragStarted) return;
            DragElapsed = Time.realtimeSinceStartup - _dragStartTime;
            float dist = Vector3.Distance(_dragStartPos, car.transform.position);

            if (_dragRollTargetKmh <= 0f && Split0to100 < 0f && kmh >= 100f)
            {
                Split0to100 = DragElapsed;
                _hit100At = DragElapsed;
            }
            else if (_dragRollTargetKmh > 0f && _hit100At < 0f && kmh >= 100f)
            {
                _hit100At = DragElapsed;
            }
            if (Split100to200 < 0f && _hit100At >= 0f && kmh >= 200f)
            {
                Split100to200 = DragElapsed - _hit100At;
            }
            if (Split400m < 0f && dist >= 400f)
            {
                Split400m = DragElapsed;
                string summary = _dragRollTargetKmh > 0f
                    ? $"400m: {Split400m:F2}s | 100-200: {(Split100to200 > 0 ? $"{Split100to200:F2}s" : "--")}"
                    : $"0-100: {(Split0to100 > 0 ? $"{Split0to100:F2}s" : "--")} | 400m: {Split400m:F2}s";
                UI.ModUI.PushCustomToast("DRAG / ROLL RESULT", summary, _dragRollTargetKmh > 0 ? $"Roll {_dragRollTargetKmh:0} km/h" : "Standing Start", new Color(0.20f, 0.92f, 0.46f), 7f);
                OnTrackTimeCompleted(_dragRollTargetKmh > 0 ? $"roll_{_dragRollTargetKmh:0}" : "drag_400m", Split400m, Session.MyName);
                StopActiveMode();
            }
        }

        // ---------------- Drift Battle / Tandem Scoring ----------------
        public static int MyDriftScore { get; private set; }
        public static int CurrentDriftCombo { get; private set; }
        public static bool IsTandem { get; private set; }
        private static float _driftSyncTimer;
        private static int _driftWager;
        public static readonly Dictionary<string, DriftEntry> DriftScores = new();

        public static void StartDriftBattle(float durationSec = 60f, int wager = 0)
        {
            StopActiveMode();
            Current = ActiveGameMode.DriftBattle;
            TimerRemaining = durationSec;
            MyDriftScore = 0;
            CurrentDriftCombo = 0;
            IsTandem = false;
            _driftWager = wager;
            DriftScores.Clear();
            DriftScores[Session.MyGuid] = new DriftEntry { Guid = Session.MyGuid, Name = Session.MyName, Score = 0 };
            Session.Say($"DRIFT BATTLE ({durationSec:0}s) STARTED! Get close for 2x TANDEM!", 4.5f);
            if (Session.InSession && Session.Players.Count > 1)
            {
                Transport.SendFeature(FeatureOp.DriftScore, w =>
                {
                    w.Write((byte)1); // start signal
                    w.Write(durationSec);
                    w.Write(0);
                }, reliable: true);
            }
        }

        private static void OnDriftPacket(string fromGuid, BinaryReader r)
        {
            byte kind = r.ReadByte();
            float dur = r.ReadSingle();
            int score = r.ReadInt32();
            string name = Session.Players.TryGetValue(fromGuid, out var pi) ? pi.Name : "Player";
            if (kind == 1 && Current != ActiveGameMode.DriftBattle)
            {
                Current = ActiveGameMode.DriftBattle;
                TimerRemaining = dur;
                MyDriftScore = 0;
                DriftScores.Clear();
                DriftScores[Session.MyGuid] = new DriftEntry { Guid = Session.MyGuid, Name = Session.MyName, Score = 0 };
                Session.Say($"{name} started a DRIFT BATTLE ({dur:0}s)!", 4f);
            }
            DriftScores[fromGuid] = new DriftEntry { Guid = fromGuid, Name = name, Score = score };
        }

        private static void UpdateDriftBattle(float dt)
        {
            TimerRemaining -= Time.unscaledDeltaTime;
            var car = LocalCar.Car;
            if (LocalCar.Alive(car) && car.rigid != null)
            {
                Vector3 vel = car.rigid.velocity;
                float spd = vel.magnitude;
                bool sliding = spd > 5f && Vector3.Angle(car.transform.forward, vel.normalized) > 14f;
                if (sliding)
                {
                    float angle = Mathf.Clamp(Vector3.Angle(car.transform.forward, vel.normalized), 14f, 75f);
                    IsTandem = false;
                    var ghosts = Bootstrap.Ghosts;
                    if (ghosts?.All != null)
                    {
                        foreach (var g in ghosts.All)
                        {
                            if (g != null && LocalCar.Alive(g.Root) && Vector3.Distance(car.transform.position, g.Root.transform.position) <= 20f)
                            {
                                IsTandem = true;
                                break;
                            }
                        }
                    }
                    float mult = IsTandem ? 2.0f : 1.0f;
                    int pts = Mathf.RoundToInt(angle * spd * mult * dt * 1.4f);
                    CurrentDriftCombo += pts;
                    MyDriftScore += pts;
                }
                else
                {
                    CurrentDriftCombo = 0;
                    IsTandem = false;
                }
            }
            DriftScores[Session.MyGuid] = new DriftEntry { Guid = Session.MyGuid, Name = Session.MyName, Score = MyDriftScore };

            _driftSyncTimer += Time.unscaledDeltaTime;
            if (_driftSyncTimer >= 0.5f && Session.InSession && Session.Players.Count > 1)
            {
                _driftSyncTimer = 0f;
                Transport.SendFeature(FeatureOp.DriftScore, w =>
                {
                    w.Write((byte)0);
                    w.Write(TimerRemaining);
                    w.Write(MyDriftScore);
                }, reliable: false);
            }

            if (TimerRemaining <= 0f)
            {
                DriftEntry winner = null;
                foreach (var e in DriftScores.Values)
                    if (winner == null || e.Score > winner.Score) winner = e;
                if (winner != null)
                {
                    bool iWon = winner.Guid == Session.MyGuid;
                    if (iWon && _driftWager > 0) RaceManager.ChangeMoney(RaceManager.WinnerNetProfit(_driftWager));
                    UI.ModUI.PushCustomToast(iWon ? "DRIFT WINNER!" : "DRIFT BATTLE OVER",
                        $"{winner.Name} ({winner.Score:N0} pts)", "", iWon ? new Color(0.20f, 0.92f, 0.46f) : new Color(1f, 0.78f, 0.18f), 7f);
                }
                StopActiveMode();
            }
        }

        // ---------------- Cops & Robbers / Tag Pursuit ----------------
        public static string CopGuid { get; private set; } = "";
        private static float _tagCooldownUntil;
        private static GameObject _localSirenGo;
        private static Light _localRedLight;
        private static Light _localBlueLight;

        public static bool IsPlayerCop(string guid) => Current == ActiveGameMode.TagPursuit && CopGuid == guid;

        public static void StartTagMode(float durationSec = 120f)
        {
            StopActiveMode();
            Current = ActiveGameMode.TagPursuit;
            TimerRemaining = durationSec;
            CopGuid = Session.MyGuid;
            _tagCooldownUntil = Time.realtimeSinceStartup + 3f;
            BroadcastTagState();
            Session.Say("COPS & ROBBERS STARTED! YOU ARE THE COP — tag a player!", 5f);
        }

        private static void BroadcastTagState()
        {
            if (!Session.InSession || Session.Players.Count <= 1) return;
            Transport.SendFeature(FeatureOp.TagState, w =>
            {
                w.Write(CopGuid ?? "");
                w.Write(TimerRemaining);
            }, reliable: true);
        }

        private static void OnTagPacket(BinaryReader r)
        {
            string cop = r.ReadString();
            float rem = r.ReadSingle();
            if (rem <= 0f) { StopActiveMode(); return; }
            bool changed = CopGuid != cop;
            Current = ActiveGameMode.TagPursuit;
            CopGuid = cop;
            TimerRemaining = rem;
            _tagCooldownUntil = Time.realtimeSinceStartup + 3f;
            if (changed)
            {
                string nm = cop == Session.MyGuid ? "YOU" : (Session.Players.TryGetValue(cop, out var pi) ? pi.Name : "Player");
                UI.ModUI.PushCustomToast("TAG! NEW COP", $"{nm} IS THE COP", "Run away before time runs out!", new Color(1f, 0.30f, 0.34f), 4.5f);
            }
        }

        private static void UpdateTagMode()
        {
            TimerRemaining -= Time.unscaledDeltaTime;
            bool iAmCop = CopGuid == Session.MyGuid;
            UpdateLocalSiren(iAmCop);

            if (iAmCop && Time.realtimeSinceStartup >= _tagCooldownUntil)
            {
                var car = LocalCar.Car;
                var ghosts = Bootstrap.Ghosts;
                if (LocalCar.Alive(car) && ghosts?.All != null)
                {
                    foreach (var g in ghosts.All)
                    {
                        if (g == null || !LocalCar.Alive(g.Root)) continue;
                        if (Vector3.Distance(car.transform.position, g.Root.transform.position) <= 4.5f)
                        {
                            CopGuid = g.Guid;
                            _tagCooldownUntil = Time.realtimeSinceStartup + 3f;
                            BroadcastTagState();
                            UI.ModUI.PushCustomToast("TAGGED!", $"{g.Name} IS NOW THE COP", "ESCAPE!", new Color(0.20f, 0.92f, 0.46f), 4.5f);
                            break;
                        }
                    }
                }
            }

            if (TimerRemaining <= 0f)
            {
                string nm = CopGuid == Session.MyGuid ? "YOU" : (Session.Players.TryGetValue(CopGuid, out var pi) ? pi.Name : "Cop");
                UI.ModUI.PushCustomToast("CHASE OVER", $"Runners win! ({nm} caught last)", "", new Color(0.12f, 0.86f, 1f), 6f);
                StopActiveMode();
            }
        }

        private static void UpdateLocalSiren(bool active)
        {
            if (!active)
            {
                if (_localSirenGo != null) { try { UnityEngine.Object.Destroy(_localSirenGo); } catch { } _localSirenGo = null; _localRedLight = null; _localBlueLight = null; }
                return;
            }
            var car = LocalCar.Car;
            if (!LocalCar.Alive(car)) return;
            if (_localSirenGo == null)
            {
                _localSirenGo = CreatePoliceLightbar(car.gameObject, out _localRedLight, out _localBlueLight);
            }
            PulsePoliceLights(_localRedLight, _localBlueLight);
        }

        public static GameObject CreatePoliceLightbar(GameObject carRoot, out Light red, out Light blue)
        {
            red = null; blue = null;
            if (carRoot == null) return null;
            var root = new GameObject("NRP_PoliceSiren");
            root.transform.SetParent(carRoot.transform, false);
            root.transform.localPosition = new Vector3(0f, 1.48f, -0.05f);

            var rGo = new GameObject("SirenR");
            rGo.transform.SetParent(root.transform, false);
            rGo.transform.localPosition = new Vector3(-0.35f, 0f, 0f);
            red = rGo.AddComponent<Light>();
            red.type = LightType.Point; red.color = new Color(1f, 0.08f, 0.08f); red.range = 18f; red.intensity = 5f; red.shadows = LightShadows.None;

            var bGo = new GameObject("SirenB");
            bGo.transform.SetParent(root.transform, false);
            bGo.transform.localPosition = new Vector3(0.35f, 0f, 0f);
            blue = bGo.AddComponent<Light>();
            blue.type = LightType.Point; blue.color = new Color(0.08f, 0.45f, 1f); blue.range = 18f; blue.intensity = 5f; blue.shadows = LightShadows.None;

            return root;
        }

        public static void PulsePoliceLights(Light red, Light blue)
        {
            bool redOn = ((int)(Time.realtimeSinceStartup * 7f) % 2) == 0;
            if (red != null) red.enabled = redOn;
            if (blue != null) blue.enabled = !redOn;
        }

        // ---------------- Group Race (2–8 Players) ----------------
        public static bool GroupInviteActive { get; private set; }
        public static string GroupInviteHost { get; private set; } = "";
        public static string GroupInviteRoute { get; private set; } = "";
        public static int GroupInviteWager { get; private set; }
        private static readonly HashSet<string> _groupJoined = new();

        public static void HostGroupRace(string routeId, int wager)
        {
            if (!Session.InSession || Session.Players.Count < 2)
            {
                Session.Fail("Need at least 2 players for a Group Race.");
                return;
            }
            _groupJoined.Clear();
            _groupJoined.Add(Session.MyGuid);
            GroupInviteRoute = routeId;
            GroupInviteWager = wager;
            Transport.SendFeature(FeatureOp.GroupRaceInvite, w =>
            {
                w.Write(routeId ?? CustomTrackBuilder.DragId);
                w.Write(wager);
            }, reliable: true);
            Session.Say($"Group Race invite sent to all players! (¥{wager:N0})", 5f);
        }

        public static void JoinGroupRace()
        {
            if (!GroupInviteActive) return;
            GroupInviteActive = false;
            Transport.SendFeature(FeatureOp.GroupRaceJoin, w => w.Write(Session.MyName), to: GroupInviteHost, reliable: true);
            Session.Say("Joined Group Race! Waiting for host...", 4f);
        }

        public static void DismissGroupInvite() => GroupInviteActive = false;

        public static void LaunchGroupRaceNow()
        {
            if (_groupJoined.Count < 2) { Session.Fail("Wait for at least 1 player to join."); return; }
            string firstOpp = "";
            foreach (var g in _groupJoined) if (g != Session.MyGuid) { firstOpp = g; break; }
            RaceManager.RefreshRoutes();
            int idx = RaceManager.Routes.FindIndex(r => r.Id == GroupInviteRoute);
            if (idx < 0) idx = 0;
            string oppName = Session.Players.TryGetValue(firstOpp, out var opi) ? opi.Name : "Player";
            RaceManager.SendInvite(firstOpp, oppName, GroupInviteWager, idx);
            Transport.SendFeature(FeatureOp.GroupRaceStart, w => w.Write(GroupInviteRoute ?? CustomTrackBuilder.DragId), reliable: true);
            _groupJoined.Clear();
        }

        // ---------------- Lifecycle & Packet Router ----------------
        public static void StopActiveMode()
        {
            Current = ActiveGameMode.None;
            TimerRemaining = 0f;
            _dragArmed = false;
            _dragStarted = false;
            CopGuid = "";
            UpdateLocalSiren(false);
        }

        public static void OnFeaturePacket(FeatureOp subOp, string fromGuid, byte[] payload)
        {
            try
            {
                using var ms = new MemoryStream(payload ?? Array.Empty<byte>());
                using var r = new BinaryReader(ms);
                switch (subOp)
                {
                    case FeatureOp.QuickChat: OnQuickChat(fromGuid, r); break;
                    case FeatureOp.CarInteract: CarExtrasSync.OnPacket(fromGuid, payload); break;
                    case FeatureOp.RoomSettings: CarExtrasSync.OnRoomSettings(fromGuid, payload); break;
                    case FeatureOp.DriftScore: OnDriftPacket(fromGuid, r); break;
                    case FeatureOp.TagState: OnTagPacket(r); break;
                    case FeatureOp.LeaderboardRecord: OnLeaderboardRecord(r); break;
                    case FeatureOp.CarSaveChunk: Bootstrap.Ghosts?.OnCarSaveChunk(fromGuid, payload); break;
                    case FeatureOp.WheelPose: WheelSync.OnPacket(fromGuid, payload); break;
                    case FeatureOp.GroupRaceInvite:
                        GroupInviteActive = true;
                        GroupInviteHost = fromGuid;
                        GroupInviteRoute = r.ReadString();
                        GroupInviteWager = r.ReadInt32();
                        Session.Say($"Group Race invite! ¥{GroupInviteWager:N0}", 6f);
                        break;
                    case FeatureOp.GroupRaceJoin:
                        {
                            string rid = r.ReadString();
                            byte acc = r.ReadByte();
                            byte tot = r.ReadByte();
                            RaceManager.OnGroupLobbyStatus(rid, acc, tot);
                        }
                        break;
                    case FeatureOp.GroupRaceStart:
                        GroupInviteActive = false;
                        break;
                }
            }
            catch (Exception e) { Session.Log?.LogWarning("GameModes recv: " + e.Message); }
        }

        public static void Update()
        {
            if (IsRecordingRoute && Input.GetKeyDown(KeyCode.K) && !UI.ModUI.Visible)
                DropCheckpoint();

            if (Current == ActiveGameMode.DragRoll) UpdateDragRoll();
            else if (Current == ActiveGameMode.DriftBattle) UpdateDriftBattle(Time.deltaTime);
            else if (Current == ActiveGameMode.TagPursuit) UpdateTagMode();
        }
    }
}
