using System;
using System.Collections.Generic;
using System.IO;
using NightRunnersOnline.Core;
using NightRunnersOnline.Net;
using UnityEngine;

namespace NightRunnersOnline.Game
{
    public enum RacePhase
    {
        Idle,
        WaitingAccept,
        IncomingInvite,
        Countdown,
        Racing,
        Finished
    }

    public class RaceRouteOption
    {
        public string Id;
        public string DisplayName;
        public bool IsSprint;
        public bool IsCustom;
        public float SprintLength;
        public List<Vector3> Checkpoints = new();
    }

    /// <summary>
    /// Player-vs-player street race & wagering manager integrated with the game's real money
    /// (GodConstant.player_Money) and real raceSpot routes (+ instant highway sprint fallback).
    /// </summary>
    public static class RaceManager
    {
        public const int MaxCheckpoints = 20;
        public const float CheckpointRadius = 14f;
        private const float InviteTimeoutSec = 20f;
        private const float CountdownSec = 3.2f;
        private const float ResultDisplaySec = 7f;
        private const float SkyLaneHalfWidth = 3.4f;
        private const float CityLaneHalfWidth = 1.45f; // fits safely on narrow Tokyo expressway bridges!

        public class RacerStanding
        {
            public string Guid;
            public string Name;
            public int Slot;
            public int Checkpoint;
            public float DistToNext = 9999f;
            public bool Finished;
            public int FinishMs;
            public bool Forfeited;
        }

        public static RacePhase Phase { get; private set; } = RacePhase.Idle;
        public static bool IsOnCustomTrack => _activeTrack != null;
        public static bool IsGroupRace { get; private set; }
        public static bool LocalAcceptedGroup { get; private set; }
        public static int ParticipantCount => IsGroupRace ? Math.Max(2, _participants.Count) : 2;
        public static int GroupAcceptedCount { get; private set; }
        public static int GroupInvitedTotal { get; private set; }
        public static int GroupPot => Wager * ParticipantCount;
        public static readonly List<RacerStanding> Standings = new();
        public static string RaceId { get; private set; } = "";
        public static string OpponentGuid { get; private set; } = "";
        public static string OpponentName { get; private set; } = "";
        public static string RouteName { get; private set; } = "";
        public static int Wager { get; private set; }
        public static bool IsChallenger { get; private set; }
        public static int CheckpointIndex { get; private set; }
        public static int TotalCheckpoints => _checkpoints.Count;
        public static float CountdownRemaining { get; private set; }
        public static float ElapsedTime { get; private set; }
        public static int Position { get; private set; } = 1; // 1 or 2
        public static float DistanceToNext { get; private set; }
        public static string ResultTitle { get; private set; } = "";
        public static string ResultDetail { get; private set; } = "";
        public static bool ResultWon { get; private set; }
        public static bool ResultRefunded { get; private set; }
        public static float ResultTimeLeft { get; private set; }
        public static float ResultProgress { get; private set; } // 0..1 animation progress
        public static float InviteSecondsLeft { get; private set; }

        public static readonly List<RaceRouteOption> Routes = new();

        private static readonly List<Vector3> _checkpoints = new();
        private static readonly List<Vector3> _routePathNet = new(); // dense curved path for GPS & 3D road chevrons
        private static readonly List<GameObject> _routeArrows = new();
        private static Material _arrowMat;
        private static GameObject _nativeGpsLineObj;
        private static LineRenderer _nativeGpsLine;
        private static GameObject _nativeGpsFinishObj;
        private static Material _gpsLineMat;
        private static Material _gpsFinishMat;
        private static bool _loggedGpsInfo;
        private static int _pendingRouteIdx;
        private static string _pendingRouteId = "";
        private static float _inviteDeadline;
        private static float _countdownEnd;
        private static float _raceStartTime;
        private static float _resultStartedAt;
        private static float _resultUntil;
        private static bool _slowMoActive;
        private static float _progressTimer;
        private static bool _wagerEscrowed;
        private static bool _payoutSettled;
        private static bool _frozenForCountdown;
        private static float _myLaneSign = -1f;
        private static int _myGridSlot;
        private static Vector3 _startPos;
        private static Vector3 _startFwd = Vector3.forward;
        private static Vector3 _countdownPinNetPos;
        private static Vector3 _countdownPinTrackLocal;
        private static bool _countdownRoadFound;
        private static float _countdownExtraWaitUntil;
        private static float _nextZoneRefreshAt;
        private static float _nextGpsVisualAt;

        // Multi-player Group Race state (2–8 players)
        private static readonly List<string> _invitedGuids = new();
        private static readonly List<string> _acceptedGuids = new();
        private static readonly HashSet<string> _declinedGuids = new();
        private static readonly List<RacerStanding> _participants = new();
        private static string _groupWinnerGuid = "";
        private static string _groupWinnerName = "";
        private static int _groupWinnerMs;
        private static float _groupFinishDeadline;

        // Opponent live race progress (1v1)
        private static int _oppCheckpoint;
        private static float _oppDistToNext = 9999f;

        // 3D checkpoint visual marker, start/finish gates, & active custom track
        private static GameObject _beacon;
        private static GameObject _finishBeacon;
        private static GameObject _raceGates;
        private static BuiltTrack _activeTrack;
        private static bool _hasSavedReturn;
        private static Vector3 _returnNetPos;
        private static Quaternion _returnRot = Quaternion.identity;
        private static bool _suppressedAutoReset;

        public static int WinnerBonus(int wager) => wager > 0 ? wager / 10 : 0;
        public static int WinnerNetProfit(int wager) => wager + WinnerBonus(wager);
        public static int WinnerTotalReturn(int wager) => wager * 2 + WinnerBonus(wager);
        public static int GroupWinnerTotalReturn(int wager, int count)
        {
            if (wager <= 0 || count < 2) return 0;
            int pot = wager * count;
            return pot + pot / 10;
        }
        public static int GroupWinnerNetProfit(int wager, int count)
        {
            if (wager <= 0 || count < 2) return 0;
            int pot = wager * count;
            return wager * (count - 1) + pot / 10;
        }

        public static bool IsBusy => Phase == RacePhase.WaitingAccept
                                  || Phase == RacePhase.IncomingInvite
                                  || Phase == RacePhase.Countdown
                                  || Phase == RacePhase.Racing;

        public static int CurrentMoney
        {
            get
            {
                try
                {
                    var god = GodConstant.Instance;
                    return god != null ? god.player_Money : 0;
                }
                catch { return 0; }
            }
        }

        public static void ChangeMoney(int delta)
        {
            if (delta == 0) return;
            try
            {
                var god = GodConstant.Instance;
                if (god == null) return;
                god.changeMoneyRep(delta, 0f, god.player_currentMeetspot, 0f, 0, 0);
            }
            catch
            {
                try
                {
                    var god = GodConstant.Instance;
                    if (god != null) god.player_Money = Math.Max(0, god.player_Money + delta);
                }
                catch { }
            }
        }

        public static void RefreshRoutes()
        {
            Routes.Clear();
            // Custom procedural neon sky tracks (completely separate from the game's map!)
            Routes.AddRange(CustomTrackBuilder.GetTrackOptions());

            // Player-recorded custom routes saved in ModConfig
            for (int i = 0; i < ModConfig.CustomRoutes.Count; i++)
            {
                var cr = ModConfig.CustomRoutes[i];
                if (cr == null || cr.Points.Count < 2) continue;
                var localCps = new List<Vector3>(cr.Points.Count);
                for (int j = 0; j < cr.Points.Count; j++)
                    localCps.Add(LocalCar.ToLocalPos(cr.Points[j]));
                Routes.Add(new RaceRouteOption
                {
                    Id = $"user_route_{i}",
                    DisplayName = $"[CUSTOM] {cr.Name} ({localCps.Count} CPs)",
                    IsSprint = false,
                    IsCustom = false,
                    Checkpoints = localCps
                });
            }

            // Always provide instant sprints that work anywhere on the map
            Routes.Add(new RaceRouteOption
            {
                Id = "sprint_1000",
                DisplayName = "Quick Sprint (1 km)",
                IsSprint = true,
                SprintLength = 1000f
            });
            Routes.Add(new RaceRouteOption
            {
                Id = "sprint_2000",
                DisplayName = "Long Sprint (2 km)",
                IsSprint = true,
                SprintLength = 2000f
            });

            // Scan loaded real game raceSpots
            try
            {
                var spots = UnityEngine.Object.FindObjectsOfType<raceSpot>();
                if (spots != null)
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < spots.Length; i++)
                    {
                        var sp = spots[i];
                        if (sp == null) continue;
                        var list = sp.race_checkpoints;
                        if (list == null || list.Count < 2) continue;

                        string name = !string.IsNullOrWhiteSpace(sp.race_name)
                            ? sp.race_name.Trim()
                            : sp.gameObject.name;
                        if (!seen.Add(name)) continue;

                        var rawPoints = new List<Vector3>();
                        for (int c = 0; c < list.Count; c++)
                        {
                            var cp = list[c];
                            if (cp != null && cp.transform != null)
                                rawPoints.Add(cp.transform.position);
                        }
                        if (rawPoints.Count < 2) continue;

                        Routes.Add(new RaceRouteOption
                        {
                            Id = "spot_" + name,
                            DisplayName = $"{name} ({rawPoints.Count} CPs)",
                            IsSprint = false,
                            Checkpoints = SampleCheckpoints(rawPoints, MaxCheckpoints)
                        });
                    }
                }
            }
            catch (Exception e) { Session.Log?.LogWarning("RefreshRoutes: " + e.Message); }
        }

        private static List<Vector3> SampleCheckpoints(List<Vector3> source, int maxCount)
        {
            if (source.Count <= maxCount) return source;
            var result = new List<Vector3>(maxCount);
            result.Add(source[0]);
            for (int i = 1; i < maxCount - 1; i++)
            {
                int idx = (int)Math.Round(i * (source.Count - 1.0) / (maxCount - 1.0));
                result.Add(source[Math.Clamp(idx, 1, source.Count - 2)]);
            }
            result.Add(source[source.Count - 1]);
            return result;
        }

        private static List<Vector3> BuildSprintCheckpoints(Vector3 start, Vector3 fwd, float length, out List<Vector3> densePath)
        {
            densePath = new List<Vector3>();
            // Follow the game's REAL highway waypoint graph (RCC_AIWaypointsContainer) so sprints
            // follow actual expressway curves, ramps, and tunnels instead of cutting through buildings!
            try
            {
                var ds = LocalCar.DrivingScene;
                if (LocalCar.Alive(ds) && ds.closest_wpcontainer_stateCache != null)
                {
                    var container = ds.closest_wpcontainer_stateCache;
                    int idx = Math.Max(0, ds.closest_wp_stateCache);
                    var visited = new HashSet<IntPtr>();
                    var raw = new List<Vector3>();
                    Vector3 last = start;
                    float accum = 0f;
                    int safety = 0;

                    while (container != null && accum < length && safety++ < 250)
                    {
                        var wps = container.waypoints;
                        if (wps == null || wps.Count == 0) break;

                        while (idx < wps.Count && accum < length)
                        {
                            var tr = wps[idx++];
                            if (tr == null) continue;
                            Vector3 wp = tr.position;
                            float step = Vector3.Distance(last, wp);
                            if (step < 8f) continue;
                            accum += step;
                            raw.Add(wp);
                            last = wp;
                        }

                        if (accum >= length) break;
                        visited.Add(container.Pointer);
                        RCC_AIWaypointsContainer next = null;
                        var nexts = container.nextContainer;
                        if (nexts != null)
                        {
                            for (int i = 0; i < nexts.Count; i++)
                            {
                                var cand = nexts[i];
                                if (cand != null && !visited.Contains(cand.Pointer))
                                {
                                    next = cand;
                                    break;
                                }
                            }
                        }
                        container = next;
                        idx = 0;
                    }

                    if (raw.Count >= 3)
                    {
                        densePath.AddRange(SampleDensePath(raw, 25f, 100));
                        return SampleCheckpoints(raw, Math.Min(12, MaxCheckpoints));
                    }
                }
            }
            catch (Exception e) { Session.Log?.LogWarning("Waypoint sprint fallback: " + e.Message); }

            // Fallback straight sprint if no waypoint graph is loaded
            var flat = new Vector3(fwd.x, 0f, fwd.z);
            if (flat.sqrMagnitude < 0.001f) flat = Vector3.forward;
            flat.Normalize();

            int count = length > 1500f ? 6 : 4;
            var pts = new List<Vector3>(count);
            for (int i = 1; i <= count; i++)
                pts.Add(start + flat * (length * i / count));
            densePath.AddRange(SampleDensePath(pts, 40f, 60));
            return pts;
        }

        private static List<Vector3> SampleDensePath(List<Vector3> source, float minSpacing, int maxPoints)
        {
            var result = new List<Vector3>();
            if (source == null || source.Count == 0) return result;
            result.Add(source[0]);
            Vector3 last = source[0];
            for (int i = 1; i < source.Count - 1; i++)
            {
                if (Vector3.Distance(last, source[i]) >= minSpacing)
                {
                    result.Add(source[i]);
                    last = source[i];
                    if (result.Count >= maxPoints - 1) break;
                }
            }
            if (source.Count > 1) result.Add(source[source.Count - 1]);
            return result;
        }

        // ---------------- Player 1: challenge ----------------

        public static void SendInvite(string targetGuid, string targetName, int wager, int routeIndex)
        {
            if (!Session.InSession) { Session.Fail("Not in a session."); return; }
            if (IsBusy) { Session.Fail("Already in a race or pending invite."); return; }
            if (!LocalCar.IsDriving) { Session.Fail("Enter your car first."); return; }
            if (wager < 0) wager = 0;
            if (wager > 0 && CurrentMoney < wager)
            {
                Session.Fail($"Insufficient funds (¥{CurrentMoney:N0})");
                return;
            }
            if (Routes.Count == 0) RefreshRoutes();
            if (routeIndex < 0 || routeIndex >= Routes.Count) routeIndex = 0;
            var route = Routes[routeIndex];

            RaceId = Guid.NewGuid().ToString("N").Substring(0, 8);
            IsGroupRace = false;
            LocalAcceptedGroup = false;
            _invitedGuids.Clear();
            _acceptedGuids.Clear();
            _declinedGuids.Clear();
            _participants.Clear();
            Standings.Clear();
            OpponentGuid = targetGuid;
            OpponentName = string.IsNullOrEmpty(targetName) ? "Player" : targetName;
            RouteName = route.DisplayName;
            Wager = wager;
            IsChallenger = true;
            _pendingRouteIdx = routeIndex;
            _pendingRouteId = route.Id;
            _wagerEscrowed = false;
            _payoutSettled = false;
            _inviteDeadline = Time.realtimeSinceStartup + InviteTimeoutSec;
            Phase = RacePhase.WaitingAccept;

            Transport.SendRace(Op.RaceInvite, w =>
            {
                w.Write(RaceId);
                w.Write(Wager);
                w.Write(RouteName);
                w.Write(_pendingRouteId);
                w.Write(false); // 1v1
                w.Write((byte)2);
            }, OpponentGuid, reliable: true);

            Session.Say($"Race invite sent to {OpponentName} (¥{Wager:N0})", 5f);
        }

        // ---------------- Host: Group Race (2–8 players, 20s accept window) ----------------

        public static void SendGroupInvite(List<string> targetGuids, int wager, int routeIndex)
        {
            if (!Session.InSession) { Session.Fail("Not in a session."); return; }
            if (IsBusy) { Session.Fail("Already in a race or pending invite."); return; }
            if (!LocalCar.IsDriving) { Session.Fail("Enter your car first."); return; }
            if (targetGuids == null || targetGuids.Count == 0) { Session.Fail("Select at least 1 player to invite."); return; }
            if (wager < 0) wager = 0;
            if (wager > 0 && CurrentMoney < wager)
            {
                Session.Fail($"Insufficient funds (¥{CurrentMoney:N0})");
                return;
            }
            if (Routes.Count == 0) RefreshRoutes();
            if (routeIndex < 0 || routeIndex >= Routes.Count) routeIndex = 0;
            var route = Routes[routeIndex];

            var uniqueTargets = new List<string>();
            for (int i = 0; i < targetGuids.Count && uniqueTargets.Count < Const.MaxPlayers - 1; i++)
            {
                string g = targetGuids[i];
                if (string.IsNullOrEmpty(g) || g == Session.MyGuid) continue;
                if (!Session.Players.ContainsKey(g) || uniqueTargets.Contains(g)) continue;
                uniqueTargets.Add(g);
            }
            if (uniqueTargets.Count == 0) { Session.Fail("No valid players selected."); return; }

            RaceId = Guid.NewGuid().ToString("N").Substring(0, 8);
            IsGroupRace = true;
            LocalAcceptedGroup = true;
            OpponentGuid = Session.MyGuid;
            OpponentName = Session.MyName;
            RouteName = route.DisplayName;
            Wager = wager;
            IsChallenger = true;
            _pendingRouteIdx = routeIndex;
            _pendingRouteId = route.Id;
            _wagerEscrowed = false;
            _payoutSettled = false;
            _groupWinnerGuid = "";
            _groupWinnerName = "";
            _groupWinnerMs = 0;
            _groupFinishDeadline = 0f;

            _invitedGuids.Clear();
            _invitedGuids.AddRange(uniqueTargets);
            _acceptedGuids.Clear();
            _acceptedGuids.Add(Session.MyGuid);
            _declinedGuids.Clear();
            _participants.Clear();
            Standings.Clear();

            GroupAcceptedCount = 1;
            GroupInvitedTotal = _invitedGuids.Count + 1;
            _inviteDeadline = Time.realtimeSinceStartup + InviteTimeoutSec;
            Phase = RacePhase.WaitingAccept;

            for (int i = 0; i < _invitedGuids.Count; i++)
            {
                string dest = _invitedGuids[i];
                Transport.SendRace(Op.RaceInvite, w =>
                {
                    w.Write(RaceId);
                    w.Write(Wager);
                    w.Write(RouteName);
                    w.Write(_pendingRouteId);
                    w.Write(true); // group race!
                    w.Write((byte)GroupInvitedTotal);
                }, dest, reliable: true);
            }

            Session.Say($"Group Race invite sent to {_invitedGuids.Count} player(s)! (20s window)", 5f);
        }

        public static void OnGroupLobbyStatus(string raceId, byte acceptedCount, byte totalInvited)
        {
            if (!IsGroupRace || raceId != RaceId) return;
            if (Phase != RacePhase.IncomingInvite && Phase != RacePhase.WaitingAccept) return;
            GroupAcceptedCount = acceptedCount;
            GroupInvitedTotal = totalInvited;
        }

        private static void BroadcastGroupLobbyStatus()
        {
            if (!IsGroupRace || !IsChallenger) return;
            GroupAcceptedCount = _acceptedGuids.Count;
            GroupInvitedTotal = _invitedGuids.Count + 1;
            string rid = RaceId;
            byte acc = (byte)Mathf.Clamp(GroupAcceptedCount, 1, 8);
            byte tot = (byte)Mathf.Clamp(GroupInvitedTotal, 2, 8);
            Transport.SendFeature(FeatureOp.GroupRaceJoin, w =>
            {
                w.Write(rid);
                w.Write(acc);
                w.Write(tot);
            }, reliable: true);
        }

        public static void ForceLaunchGroupNow()
        {
            if (!IsGroupRace || !IsChallenger || Phase != RacePhase.WaitingAccept) return;
            if (_acceptedGuids.Count < 2)
            {
                Session.Fail("Wait for at least 1 player to accept.");
                return;
            }
            LaunchGroupRace();
        }

        private static void LaunchGroupRace()
        {
            if (!IsGroupRace || !IsChallenger || Phase != RacePhase.WaitingAccept) return;
            if (!LocalCar.IsDriving)
            {
                BroadcastGroupCancel("no_car");
                ResetToIdle();
                Session.Fail("You are not in a car — group race cancelled.");
                return;
            }
            if (Wager > 0 && CurrentMoney < Wager)
            {
                BroadcastGroupCancel("no_money");
                ResetToIdle();
                Session.Fail("Insufficient funds for wager.");
                return;
            }
            // Filter out anyone who disconnected during the 20s wait
            for (int i = _acceptedGuids.Count - 1; i >= 0; i--)
            {
                string g = _acceptedGuids[i];
                if (g != Session.MyGuid && !Session.Players.ContainsKey(g))
                    _acceptedGuids.RemoveAt(i);
            }
            if (_acceptedGuids.Count < 2)
            {
                BroadcastGroupCancel("cancelled");
                ResetToIdle();
                Session.Say("Not enough players accepted — group race cancelled.", 4f);
                return;
            }

            // Build authoritative track / start / checkpoints
            var local = LocalCar.Car;
            Vector3 localStartPos = local.transform.position;
            Vector3 startFwd = local.transform.forward;
            List<Vector3> localCps;
            List<Vector3> localDense;

            var route = (_pendingRouteIdx >= 0 && _pendingRouteIdx < Routes.Count && Routes[_pendingRouteIdx].Id == _pendingRouteId)
                ? Routes[_pendingRouteIdx]
                : Routes.Find(x => x.Id == _pendingRouteId);

            SaveReturnPosition();

            if (route != null && (route.IsCustom || CustomTrackBuilder.IsCustomTrack(_pendingRouteId)))
            {
                string customId = route.IsCustom ? route.Id : _pendingRouteId;
                DestroyActiveTrack();
                _activeTrack = CustomTrackBuilder.Build(customId);
                localStartPos = _activeTrack.StartPos;
                startFwd = _activeTrack.StartForward;
                localCps = new List<Vector3>(_activeTrack.Checkpoints);
                localDense = new List<Vector3>(_activeTrack.Checkpoints);
            }
            else if (route != null && !route.IsSprint && route.Checkpoints.Count >= 2)
            {
                localStartPos = route.Checkpoints[0];
                Vector3 dir = route.Checkpoints[1] - route.Checkpoints[0];
                dir.y = 0f;
                startFwd = dir.sqrMagnitude > 0.01f ? dir.normalized : local.transform.forward;
                localCps = route.Checkpoints.GetRange(1, route.Checkpoints.Count - 1);
                localDense = new List<Vector3>(localCps);
            }
            else
            {
                float len = (route != null && route.IsSprint) ? route.SprintLength : 1000f;
                localCps = BuildSprintCheckpoints(localStartPos, startFwd, len, out localDense);
            }

            Vector3 netStartPos = LocalCar.ToNetworkPos(localStartPos);
            var netCps = new List<Vector3>(localCps.Count);
            foreach (var p in localCps) netCps.Add(LocalCar.ToNetworkPos(p));
            var netDense = new List<Vector3>(localDense.Count);
            foreach (var p in localDense) netDense.Add(LocalCar.ToNetworkPos(p));

            // Build 2x4 grid roster (slots 0..7)
            _participants.Clear();
            for (int i = 0; i < _acceptedGuids.Count && i < Const.MaxPlayers; i++)
            {
                string g = _acceptedGuids[i];
                string nm = g == Session.MyGuid
                    ? Session.MyName
                    : (Session.Players.TryGetValue(g, out var pi) ? pi.Name : "Player");
                _participants.Add(new RacerStanding { Guid = g, Name = nm, Slot = i });
            }

            // Escrow host wager
            if (Wager > 0)
            {
                ChangeMoney(-Wager);
                _wagerEscrowed = true;
            }

            // Send RaceStart to EVERY accepted participant with the full grid roster!
            for (int i = 0; i < _participants.Count; i++)
            {
                string dest = _participants[i].Guid;
                if (dest == Session.MyGuid) continue;
                Transport.SendRace(Op.RaceStart, w =>
                {
                    w.Write(RaceId);
                    w.Write(Wager);
                    w.Write(RouteName ?? "Group Race");
                    w.Write(_pendingRouteId ?? "");
                    w.Write(netStartPos.x); w.Write(netStartPos.y); w.Write(netStartPos.z);
                    w.Write(startFwd.x); w.Write(startFwd.y); w.Write(startFwd.z);
                    w.Write((byte)netCps.Count);
                    foreach (var p in netCps)
                    {
                        w.Write(p.x); w.Write(p.y); w.Write(p.z);
                    }
                    // Trailing group roster (backward-compatible!)
                    w.Write(true);
                    w.Write((byte)_participants.Count);
                    for (int k = 0; k < _participants.Count; k++)
                    {
                        w.Write(_participants[k].Guid);
                        w.Write(_participants[k].Name ?? "Player");
                        w.Write((byte)_participants[k].Slot);
                    }
                }, dest, reliable: true);
            }

            // Dismiss any non-accepted invitees cleanly
            for (int i = 0; i < _invitedGuids.Count; i++)
            {
                string g = _invitedGuids[i];
                if (!_acceptedGuids.Contains(g))
                    Transport.SendRace(Op.RaceDecline, w => { w.Write(RaceId); w.Write("started"); }, g, reliable: true);
            }

            Session.Say($"GROUP RACE STARTING! ({_participants.Count} racers • Pot ¥{GroupPot:N0})", 4f);
            BeginCountdown(netStartPos, startFwd, netCps, netDense, gridSlot: 0);
        }

        private static void BroadcastGroupCancel(string reason)
        {
            string rid = RaceId;
            if (string.IsNullOrEmpty(rid)) return;
            var targets = new HashSet<string>();
            for (int i = 0; i < _invitedGuids.Count; i++) targets.Add(_invitedGuids[i]);
            for (int i = 0; i < _participants.Count; i++) targets.Add(_participants[i].Guid);
            targets.Remove(Session.MyGuid);
            foreach (var g in targets)
                Transport.SendRace(Op.RaceCancel, w => { w.Write(rid); w.Write(reason ?? "cancel"); }, g, reliable: true);
        }

        // ---------------- Player 2: accept / decline ----------------

        public static void AcceptInvite()
        {
            if (Phase != RacePhase.IncomingInvite) return;
            if (IsGroupRace && LocalAcceptedGroup) return;
            if (!LocalCar.IsDriving) { Session.Fail("Enter your car first."); return; }
            if (Wager > 0 && CurrentMoney < Wager)
            {
                Session.Fail($"Insufficient funds (¥{CurrentMoney:N0})");
                DeclineInvite("no_money");
                return;
            }

            Transport.SendRace(Op.RaceAccept, w =>
            {
                w.Write(RaceId);
            }, OpponentGuid, reliable: true);

            if (IsGroupRace)
            {
                LocalAcceptedGroup = true;
                // Keep waiting until host's 20s window ends and sends RaceStart!
                _inviteDeadline = Math.Max(_inviteDeadline + 6f, Time.realtimeSinceStartup + 26f);
                Session.Say("Accepted Group Race! Waiting for start...", 4f);
            }
            else
            {
                _inviteDeadline = Time.realtimeSinceStartup + 10f;
                Session.Say("Challenge accepted! Starting...", 4f);
            }
        }

        public static void DeclineInvite(string reason = "declined")
        {
            if (Phase != RacePhase.IncomingInvite && Phase != RacePhase.WaitingAccept) return;
            bool wasGroup = IsGroupRace;
            bool wasHost = IsChallenger;
            string opp = OpponentGuid;
            string id = RaceId;
            if (wasGroup && wasHost)
            {
                BroadcastGroupCancel(reason ?? "cancelled");
                ResetToIdle();
                Session.Say("Group Race cancelled.", 3f);
                return;
            }
            ResetToIdle();
            if (!string.IsNullOrEmpty(opp))
            {
                Transport.SendRace(Op.RaceDecline, w =>
                {
                    w.Write(id);
                    w.Write(reason ?? "declined");
                }, opp, reliable: true);
            }
            if (reason == "declined") Session.Say("Race declined.", 3f);
        }

        public static void CancelOrForfeit()
        {
            if (!IsBusy) return;
            bool wasGroup = IsGroupRace;
            string opp = OpponentGuid;
            string id = RaceId;
            var oldPhase = Phase;

            if (oldPhase == RacePhase.WaitingAccept || oldPhase == RacePhase.IncomingInvite)
            {
                DeclineInvite("cancelled");
                return;
            }

            if (oldPhase == RacePhase.Countdown)
            {
                RefundIfEscrowed();
                if (wasGroup)
                    Transport.SendRace(Op.RaceCancel, w => { w.Write(id); w.Write("cancel"); }, null, reliable: true);
                else
                    Transport.SendRace(Op.RaceCancel, w => { w.Write(id); w.Write("cancel"); }, opp, reliable: true);
                ShowResult(false, true, "RACE CANCELLED", "Wager refunded");
                return;
            }

            if (oldPhase == RacePhase.Racing)
            {
                // Forfeit during live race gives up wager
                _payoutSettled = true;
                if (wasGroup)
                    Transport.SendRace(Op.RaceCancel, w => { w.Write(id); w.Write("forfeit"); }, null, reliable: true);
                else
                    Transport.SendRace(Op.RaceCancel, w => { w.Write(id); w.Write("forfeit"); }, opp, reliable: true);
                ShowResult(false, false, "FORFEITED", Wager > 0 ? $"-¥{Wager:N0}" : "No wager");
            }
        }

        // ---------------- network receive ----------------

        public static void OnPacket(Op op, string fromGuid, byte[] payload)
        {
            try
            {
                using var ms = new MemoryStream(payload);
                using var r = new BinaryReader(ms);
                switch (op)
                {
                    case Op.RaceInvite: HandleInvite(fromGuid, r); break;
                    case Op.RaceAccept: HandleAccept(fromGuid, r); break;
                    case Op.RaceDecline: HandleDecline(fromGuid, r); break;
                    case Op.RaceStart: HandleStart(fromGuid, r); break;
                    case Op.RaceProgress: HandleProgress(fromGuid, r); break;
                    case Op.RaceFinish: HandleFinish(fromGuid, r); break;
                    case Op.RaceCancel: HandleCancel(fromGuid, r); break;
                }
            }
            catch (Exception e) { Session.Log?.LogWarning("RaceManager recv: " + e.Message); }
        }

        private static void HandleInvite(string fromGuid, BinaryReader r)
        {
            string raceId = r.ReadString();
            int wager = r.ReadInt32();
            string routeName = r.ReadString();
            string routeId = r.ReadString();
            bool isGroup = false;
            byte totalInvited = 2;
            if (r.BaseStream.Position < r.BaseStream.Length)
            {
                isGroup = r.ReadBoolean();
                if (r.BaseStream.Position < r.BaseStream.Length)
                    totalInvited = r.ReadByte();
            }

            // Silently ignore duplicate deliveries of the exact same invite
            if (raceId == RaceId && (Phase == RacePhase.IncomingInvite || Phase == RacePhase.Countdown || Phase == RacePhase.Racing))
                return;

            if (IsBusy)
            {
                Transport.SendRace(Op.RaceDecline, w =>
                {
                    w.Write(raceId);
                    w.Write("busy");
                }, fromGuid, reliable: true);
                return;
            }

            RaceId = raceId;
            IsGroupRace = isGroup;
            LocalAcceptedGroup = false;
            GroupAcceptedCount = 1;
            GroupInvitedTotal = Math.Max(2, (int)totalInvited);
            OpponentGuid = fromGuid;
            OpponentName = Session.Players.TryGetValue(fromGuid, out var pi) ? pi.Name : "Player";
            Wager = Math.Max(0, wager);
            RouteName = routeName;
            _pendingRouteId = routeId;
            IsChallenger = false;
            _wagerEscrowed = false;
            _payoutSettled = false;
            _inviteDeadline = Time.realtimeSinceStartup + InviteTimeoutSec;
            Phase = RacePhase.IncomingInvite;
            Session.Log?.LogInfo($"RaceInvite received from {OpponentName} ({raceId}) group={isGroup} ¥{Wager:N0} route={routeId}");
            Session.Say(isGroup
                ? $"{OpponentName} invited you to a GROUP RACE (¥{Wager:N0})!"
                : $"{OpponentName} challenged you for ¥{Wager:N0}!", 6f);
        }

        private static void HandleAccept(string fromGuid, BinaryReader r)
        {
            string raceId = r.ReadString();
            Session.Log?.LogInfo($"RaceAccept received for {raceId} from {fromGuid} (phase={Phase}, cur={RaceId}, group={IsGroupRace})");
            if (raceId == RaceId && (Phase == RacePhase.Countdown || Phase == RacePhase.Racing)) return;
            if (Phase != RacePhase.WaitingAccept || raceId != RaceId) return;

            if (IsGroupRace)
            {
                if (!_invitedGuids.Contains(fromGuid)) return;
                if (!_acceptedGuids.Contains(fromGuid))
                {
                    _acceptedGuids.Add(fromGuid);
                    _declinedGuids.Remove(fromGuid);
                    string pname = Session.Players.TryGetValue(fromGuid, out var pi) ? pi.Name : "Player";
                    Session.Say($"{pname} accepted! ({_acceptedGuids.Count}/{_invitedGuids.Count + 1} ready)", 3.5f);
                    BroadcastGroupLobbyStatus();
                }
                // Auto-start immediately once EVERY invited player has responded!
                int responded = (_acceptedGuids.Count - 1) + _declinedGuids.Count;
                if (responded >= _invitedGuids.Count && _acceptedGuids.Count >= 2)
                    LaunchGroupRace();
                return;
            }

            if (fromGuid != OpponentGuid) return;
            if (!LocalCar.IsDriving)
            {
                Transport.SendRace(Op.RaceCancel, w => { w.Write(raceId); w.Write("no_car"); }, fromGuid, reliable: true);
                ResetToIdle();
                Session.Fail("You are not in a car — race cancelled.");
                return;
            }
            if (Wager > 0 && CurrentMoney < Wager)
            {
                Transport.SendRace(Op.RaceCancel, w => { w.Write(raceId); w.Write("no_money"); }, fromGuid, reliable: true);
                ResetToIdle();
                Session.Fail("Insufficient funds for wager.");
                return;
            }

            // Build authoritative start position & checkpoints (converted to map-invariant network coords!)
            var local = LocalCar.Car;
            Vector3 localStartPos = local.transform.position;
            Vector3 startFwd = local.transform.forward;
            List<Vector3> localCps;
            List<Vector3> localDense;

            var route = (_pendingRouteIdx >= 0 && _pendingRouteIdx < Routes.Count && Routes[_pendingRouteIdx].Id == _pendingRouteId)
                ? Routes[_pendingRouteIdx]
                : Routes.Find(x => x.Id == _pendingRouteId);

            SaveReturnPosition();

            if (route != null && (route.IsCustom || CustomTrackBuilder.IsCustomTrack(_pendingRouteId)))
            {
                string customId = route.IsCustom ? route.Id : _pendingRouteId;
                DestroyActiveTrack();
                _activeTrack = CustomTrackBuilder.Build(customId);
                localStartPos = _activeTrack.StartPos;
                startFwd = _activeTrack.StartForward;
                localCps = new List<Vector3>(_activeTrack.Checkpoints);
                localDense = new List<Vector3>(_activeTrack.Checkpoints);
            }
            else if (route != null && !route.IsSprint && route.Checkpoints.Count >= 2)
            {
                localStartPos = route.Checkpoints[0];
                Vector3 dir = route.Checkpoints[1] - route.Checkpoints[0];
                dir.y = 0f;
                startFwd = dir.sqrMagnitude > 0.01f ? dir.normalized : local.transform.forward;
                localCps = route.Checkpoints.GetRange(1, route.Checkpoints.Count - 1);
                localDense = new List<Vector3>(localCps);
            }
            else
            {
                float len = (route != null && route.IsSprint) ? route.SprintLength : 1000f;
                localCps = BuildSprintCheckpoints(localStartPos, startFwd, len, out localDense);
            }

            Vector3 netStartPos = LocalCar.ToNetworkPos(localStartPos);
            var netCps = new List<Vector3>(localCps.Count);
            foreach (var p in localCps) netCps.Add(LocalCar.ToNetworkPos(p));
            var netDense = new List<Vector3>(localDense.Count);
            foreach (var p in localDense) netDense.Add(LocalCar.ToNetworkPos(p));

            // Escrow challenger's wager
            if (Wager > 0)
            {
                ChangeMoney(-Wager);
                _wagerEscrowed = true;
            }

            // Send RaceStart to opponent (map-invariant network coords!)
            Transport.SendRace(Op.RaceStart, w =>
            {
                w.Write(RaceId);
                w.Write(Wager);
                w.Write(RouteName ?? "Race");
                w.Write(_pendingRouteId ?? "");
                w.Write(netStartPos.x); w.Write(netStartPos.y); w.Write(netStartPos.z);
                w.Write(startFwd.x); w.Write(startFwd.y); w.Write(startFwd.z);
                w.Write((byte)netCps.Count);
                foreach (var p in netCps)
                {
                    w.Write(p.x); w.Write(p.y); w.Write(p.z);
                }
            }, OpponentGuid, reliable: true);

            BeginCountdown(netStartPos, startFwd, netCps, netDense, gridSlot: 0);
        }

        private static void HandleDecline(string fromGuid, BinaryReader r)
        {
            string raceId = r.ReadString();
            string reason = r.ReadString();
            if (raceId != RaceId) return;

            if (Phase == RacePhase.IncomingInvite && IsGroupRace && fromGuid == OpponentGuid)
            {
                ResetToIdle();
                Session.Say(reason == "started" ? "Group Race started without you." : "Host cancelled Group Race.", 4f);
                return;
            }

            if (Phase != RacePhase.WaitingAccept) return;

            if (IsGroupRace)
            {
                if (!_invitedGuids.Contains(fromGuid)) return;
                _acceptedGuids.Remove(fromGuid);
                _declinedGuids.Add(fromGuid);
                string pname = Session.Players.TryGetValue(fromGuid, out var pi) ? pi.Name : "Player";
                Session.Say($"{pname} declined ({reason}).", 3f);
                BroadcastGroupLobbyStatus();

                int responded = (_acceptedGuids.Count - 1) + _declinedGuids.Count;
                if (responded >= _invitedGuids.Count)
                {
                    if (_acceptedGuids.Count >= 2)
                        LaunchGroupRace();
                    else
                    {
                        ResetToIdle();
                        Session.Say("All invited players declined the Group Race.", 4f);
                    }
                }
                return;
            }

            string name = OpponentName;
            ResetToIdle();
            string msg = reason switch
            {
                "busy" => $"{name} is busy in another race.",
                "no_money" => $"{name} doesn't have enough cash.",
                "cancelled" => $"{name} cancelled the challenge.",
                _ => $"{name} declined the race."
            };
            Session.Say(msg, 5f);
        }

        private static void HandleStart(string fromGuid, BinaryReader r)
        {
            string raceId = r.ReadString();
            if (Phase != RacePhase.IncomingInvite || raceId != RaceId || fromGuid != OpponentGuid) return;
            int wager = r.ReadInt32();
            string routeName = r.ReadString();
            string routeId = r.ReadString();
            Vector3 startPos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            Vector3 startFwd = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            int count = r.ReadByte();
            var cps = new List<Vector3>(count);
            for (int i = 0; i < count; i++)
                cps.Add(new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()));

            bool isGroup = false;
            int mySlot = 1;
            _participants.Clear();
            if (r.BaseStream.Position < r.BaseStream.Length)
            {
                isGroup = r.ReadBoolean();
                if (isGroup && r.BaseStream.Position < r.BaseStream.Length)
                {
                    int pCount = r.ReadByte();
                    for (int i = 0; i < pCount; i++)
                    {
                        string pg = r.ReadString();
                        string pn = r.ReadString();
                        int sl = r.ReadByte();
                        _participants.Add(new RacerStanding { Guid = pg, Name = pn, Slot = sl });
                        if (pg == Session.MyGuid) mySlot = sl;
                    }
                }
            }
            IsGroupRace = isGroup && _participants.Count >= 2;

            if (wager > 0 && CurrentMoney < wager)
            {
                Transport.SendRace(Op.RaceCancel, w => { w.Write(raceId); w.Write("no_money"); }, IsGroupRace ? null : fromGuid, reliable: true);
                ResetToIdle();
                Session.Fail("Insufficient funds for wager.");
                return;
            }

            SaveReturnPosition();

            if (CustomTrackBuilder.IsCustomTrack(routeId))
            {
                DestroyActiveTrack();
                _activeTrack = CustomTrackBuilder.Build(routeId);
                startPos = LocalCar.ToNetworkPos(_activeTrack.StartPos);
                startFwd = _activeTrack.StartForward;
                cps = new List<Vector3>(_activeTrack.Checkpoints.Count);
                foreach (var p in _activeTrack.Checkpoints) cps.Add(LocalCar.ToNetworkPos(p));
            }

            Wager = wager;
            RouteName = routeName;
            _pendingRouteId = routeId;
            if (Wager > 0)
            {
                ChangeMoney(-Wager);
                _wagerEscrowed = true;
            }

            BeginCountdown(startPos, startFwd, cps, cps, gridSlot: mySlot);
        }

        private static void HandleProgress(string fromGuid, BinaryReader r)
        {
            if (Phase != RacePhase.Racing && Phase != RacePhase.Countdown) return;
            string raceId = r.ReadString();
            if (raceId != RaceId) return;
            int cp = r.ReadByte();
            float dist = r.ReadSingle();

            if (IsGroupRace)
            {
                for (int i = 0; i < _participants.Count; i++)
                {
                    if (_participants[i].Guid == fromGuid)
                    {
                        _participants[i].Checkpoint = cp;
                        _participants[i].DistToNext = dist;
                        break;
                    }
                }
                return;
            }

            if (fromGuid != OpponentGuid) return;
            _oppCheckpoint = cp;
            _oppDistToNext = dist;
        }

        private static void HandleFinish(string fromGuid, BinaryReader r)
        {
            string raceId = r.ReadString();
            int oppMs = r.ReadInt32();
            if ((Phase != RacePhase.Racing && Phase != RacePhase.Countdown) || raceId != RaceId) return;

            if (IsGroupRace)
            {
                RacerStanding st = null;
                for (int i = 0; i < _participants.Count; i++)
                    if (_participants[i].Guid == fromGuid) { st = _participants[i]; break; }
                if (st == null) return;
                st.Finished = true;
                st.FinishMs = oppMs;
                st.Checkpoint = _checkpoints.Count;
                st.DistToNext = 0f;
                UpdateStandings();

                if (string.IsNullOrEmpty(_groupWinnerGuid))
                {
                    _groupWinnerGuid = fromGuid;
                    _groupWinnerName = st.Name;
                    _groupWinnerMs = oppMs;
                    _groupFinishDeadline = Time.realtimeSinceStartup + 10f;
                    UI.ModUI.PushCustomToast("1ST PLACE FINISHED!", $"{st.Name} ({FormatTime(oppMs / 1000f)})", "10s left to cross finish line!", new Color(1f, 0.78f, 0.18f), 5f);
                }
                return;
            }

            if (fromGuid != OpponentGuid || _payoutSettled) return;
            _payoutSettled = true;
            UnfreezeLocalCar();
            DestroyBeacons();
            ShowResult(false, false, "YOU LOSE",
                Wager > 0 ? $"{OpponentName} won ({FormatTime(oppMs / 1000f)})  |  -¥{Wager:N0}" : $"{OpponentName} won ({FormatTime(oppMs / 1000f)})");
        }

        private static void HandleCancel(string fromGuid, BinaryReader r)
        {
            string raceId = r.ReadString();
            string reason = r.ReadString();
            if (!IsBusy || raceId != RaceId) return;

            if (IsGroupRace)
            {
                if (Phase == RacePhase.IncomingInvite && fromGuid == OpponentGuid)
                {
                    ResetToIdle();
                    Session.Say("Host cancelled Group Race.", 4f);
                    return;
                }
                if (Phase == RacePhase.Countdown || Phase == RacePhase.Racing)
                {
                    for (int i = 0; i < _participants.Count; i++)
                        if (_participants[i].Guid == fromGuid) _participants[i].Forfeited = true;
                    CheckGroupRemainingRacers(reason == "forfeit");
                }
                return;
            }

            if (fromGuid != OpponentGuid) return;

            if (reason == "forfeit" && Phase == RacePhase.Racing && !_payoutSettled)
            {
                _payoutSettled = true;
                if (Wager > 0 && _wagerEscrowed) ChangeMoney(WinnerTotalReturn(Wager));
                ShowResult(true, false, "YOU WIN! (FORFEIT)",
                    Wager > 0 ? $"+¥{WinnerNetProfit(Wager):N0} (+10% bonus)" : "No wager");
                return;
            }

            RefundIfEscrowed();
            ShowResult(false, true, "RACE CANCELLED",
                reason == "no_money" ? "Opponent out of funds — refunded" : "Wager refunded");
        }

        private static void CheckGroupRemainingRacers(bool wasForfeit)
        {
            if (!IsGroupRace || _payoutSettled) return;
            int activeOthers = 0;
            for (int i = 0; i < _participants.Count; i++)
            {
                var p = _participants[i];
                if (p.Guid == Session.MyGuid) continue;
                if (!p.Forfeited) activeOthers++;
            }
            if (activeOthers > 0) return;

            if (wasForfeit && Phase == RacePhase.Racing)
            {
                _payoutSettled = true;
                int ret = GroupWinnerTotalReturn(Wager, ParticipantCount);
                if (ret > 0 && _wagerEscrowed) ChangeMoney(ret);
                ShowResult(true, false, "YOU WIN! (LAST RACER)",
                    Wager > 0 ? $"+¥{GroupWinnerNetProfit(Wager, ParticipantCount):N0} (+10% bonus)" : "All rivals forfeited");
            }
            else
            {
                RefundIfEscrowed();
                ShowResult(false, true, "RACE CANCELLED", "All other racers left — refunded");
            }
        }

        public static void OnPlayerLeft(string guid)
        {
            if (!IsBusy) return;
            if (IsGroupRace)
            {
                if (Phase == RacePhase.WaitingAccept && IsChallenger)
                {
                    _invitedGuids.Remove(guid);
                    _acceptedGuids.Remove(guid);
                    _declinedGuids.Remove(guid);
                    BroadcastGroupLobbyStatus();
                    if (_invitedGuids.Count == 0) { ResetToIdle(); Session.Say("Invited players left.", 4f); }
                    return;
                }
                if (Phase == RacePhase.IncomingInvite && guid == OpponentGuid)
                {
                    ResetToIdle();
                    Session.Say("Group Race host disconnected.", 4f);
                    return;
                }
                if (Phase == RacePhase.Countdown || Phase == RacePhase.Racing)
                {
                    bool wasIn = false;
                    for (int i = 0; i < _participants.Count; i++)
                        if (_participants[i].Guid == guid) { _participants[i].Forfeited = true; wasIn = true; }
                    if (wasIn) CheckGroupRemainingRacers(false);
                }
                return;
            }

            if (guid != OpponentGuid) return;
            if (Phase == RacePhase.Countdown || Phase == RacePhase.Racing)
            {
                RefundIfEscrowed();
                ShowResult(false, true, "OPPONENT LEFT", Wager > 0 ? "Wager refunded" : "");
            }
            else
            {
                ResetToIdle();
                Session.Say("Opponent left before race start.", 4f);
            }
        }

        // ---------------- lifecycle ----------------

        private static void BeginCountdown(Vector3 startPos, Vector3 startFwd, List<Vector3> checkpoints, List<Vector3> densePath, int gridSlot)
        {
            _checkpoints.Clear();
            _checkpoints.AddRange(checkpoints);
            _routePathNet.Clear();
            if (densePath != null && densePath.Count > 0) _routePathNet.AddRange(densePath);
            else _routePathNet.AddRange(checkpoints);
            _startPos = startPos;
            _startFwd = startFwd.sqrMagnitude > 0.001f ? startFwd.normalized : Vector3.forward;
            _myGridSlot = Math.Max(0, gridSlot);
            _myLaneSign = (_myGridSlot % 2 == 0) ? -1f : +1f;
            CheckpointIndex = 0;
            _oppCheckpoint = 0;
            _oppDistToNext = 9999f;
            _groupWinnerGuid = "";
            _groupWinnerName = "";
            _groupWinnerMs = 0;
            _groupFinishDeadline = 0f;
            ElapsedTime = 0f;
            Position = 1;
            _payoutSettled = false;
            UpdateStandings();

            // Suppress game auto-reset while on custom sky tracks so fallThroughMap_safeguard never warps you to garage!
            SetAutoResetSuppressed(_activeTrack != null);

            // Ensure non-custom races also have glowing Start & Finish gates!
            DestroyGates();
            if (_activeTrack == null && cpsCountPositive(checkpoints))
            {
                Vector3 localStart = LocalCar.ToLocalPos(_startPos);
                Vector3 localFinish = LocalCar.ToLocalPos(checkpoints[checkpoints.Count - 1]);
                Vector3 finishFwd = checkpoints.Count >= 2 ? (checkpoints[checkpoints.Count - 1] - checkpoints[checkpoints.Count - 2]) : _startFwd;
                finishFwd.y = 0f;
                if (finishFwd.sqrMagnitude < 0.001f) finishFwd = _startFwd;
                _raceGates = CustomTrackBuilder.CreateRaceGates(localStart, _startFwd, localFinish, finishFwd.normalized, 10f);
            }

            TeleportToStart(_myGridSlot);
            Bootstrap.Ghosts?.GrantCollisionGrace(4.0f);
            FreezeLocalCar();
            UpdateBeacons();

            _countdownEnd = Time.realtimeSinceStartup + CountdownSec;
            CountdownRemaining = CountdownSec;
            _nextGpsVisualAt = 0f;
            Phase = RacePhase.Countdown;
        }

        private static bool cpsCountPositive(List<Vector3> cps) => cps != null && cps.Count > 0;

        private static bool TryHitSolidRoad(Vector3 candidate, Transform ignoreRoot, out RaycastHit bestHit)
        {
            bestHit = default;
            var hits = Physics.RaycastAll(candidate + Vector3.up * 8f, Vector3.down, 24f, ~0, QueryTriggerInteraction.Ignore);
            if (hits == null || hits.Length == 0) return false;
            float bestDist = float.MaxValue;
            bool found = false;
            for (int i = 0; i < hits.Length; i++)
            {
                var h = hits[i];
                var col = h.collider;
                if (col == null || col.isTrigger) continue;
                if (ignoreRoot != null && (col.transform == ignoreRoot || col.transform.IsChildOf(ignoreRoot))) continue;
                if (h.distance < bestDist)
                {
                    bestDist = h.distance;
                    bestHit = h;
                    found = true;
                }
            }
            return found;
        }

        internal static void ForceLoadCityRoadCollidersNear(Vector3 localPos)
        {
            var ds = LocalCar.DrivingScene;
            if (!LocalCar.Alive(ds)) return;
            try { ds.refreshSceneZones(); } catch { }
            try
            {
                var zones = ds.sceneZones_all;
                if (zones == null) return;
                for (int i = 0; i < zones.Length; i++)
                {
                    var sz = zones[i];
                    if (!LocalCar.Alive(sz) || sz.transform == null) continue;
                    if (Vector3.Distance(sz.transform.position, localPos) >= 750f) continue;
                    if (!sz.chunkIsLoaded_COLLIDERS && !sz.startedLoad_COLLIDERS)
                    {
                        try { sz.StartLoadChunk_localCall_COLLIDERS(0); } catch { }
                    }
                }
            }
            catch { }
        }

        private static void TeleportToStart(int gridSlot)
        {
            var car = LocalCar.Car;
            if (!LocalCar.Alive(car)) return;
            try
            {
                CustomTrackBuilder.EnsureCarCollidesWithRoadLayer(car, CustomTrackBuilder.GetRoadLayer());
                Vector3 right = Vector3.Cross(Vector3.up, _startFwd).normalized;
                Vector3 localStart = LocalCar.ToLocalPos(_startPos);
                int row = gridSlot / 2;
                float laneSign = (gridSlot % 2 == 0) ? -1f : +1f;
                Vector3 lanePos;
                bool keepKinematic = false;

                if (_activeTrack != null && LocalCar.Alive(_activeTrack.Root))
                {
                    // Sky tracks are 25m-28m wide: clean 2-column x 4-row F1 starting grid (up to 8 cars!)
                    localStart = _activeTrack.Root.transform.TransformPoint(_activeTrack.StartLocalOffset);
                    lanePos = localStart + right * (SkyLaneHalfWidth * laneSign) - _startFwd * (row * 7.0f) + Vector3.up * 0.65f;
                    _countdownPinTrackLocal = _activeTrack.Root.transform.InverseTransformPoint(lanePos);
                    _countdownRoadFound = true;
                }
                else
                {
                    ForceLoadCityRoadCollidersNear(localStart);

                    Vector3 rowCenter = localStart - _startFwd * (row * 6.5f);
                    bool hasCenter = TryHitSolidRoad(rowCenter, car.transform, out RaycastHit centerHit);
                    Vector3 sideCandidate = rowCenter + right * (CityLaneHalfWidth * laneSign);
                    bool hasSide = TryHitSolidRoad(sideCandidate, car.transform, out RaycastHit sideHit);

                    if (!hasCenter && !hasSide)
                    {
                        // Streamed city road colliders haven't loaded yet — hold kinematic in air instead of dropping into void!
                        _countdownRoadFound = false;
                        _countdownExtraWaitUntil = Time.realtimeSinceStartup + CountdownSec + 4.5f;
                        _nextZoneRefreshAt = Time.realtimeSinceStartup + 0.35f;
                        float backOffset = -gridSlot * 6.5f;
                        lanePos = localStart + _startFwd * backOffset + Vector3.up * 1.2f;
                        keepKinematic = true;
                    }
                    else
                    {
                        _countdownRoadFound = true;
                        bool bridgeTooNarrow = !hasSide || (hasCenter && sideHit.point.y < centerHit.point.y - 2.5f);
                        if (bridgeTooNarrow)
                        {
                            // Single-file staggered start so no car falls off a narrow overpass!
                            Vector3 linePos = localStart - _startFwd * (gridSlot * 6.5f);
                            float y = TryHitSolidRoad(linePos, car.transform, out RaycastHit lineHit)
                                ? lineHit.point.y + 0.35f
                                : (hasCenter ? centerHit.point.y + 0.35f : localStart.y + 0.45f);
                            lanePos = new Vector3(linePos.x, y, linePos.z);
                        }
                        else
                        {
                            lanePos = new Vector3(sideCandidate.x, sideHit.point.y + 0.35f, sideCandidate.z);
                        }
                    }
                }

                _countdownPinNetPos = LocalCar.ToNetworkPos(lanePos);
                car.transform.position = lanePos;
                car.transform.rotation = Quaternion.LookRotation(_startFwd, Vector3.up);
                var rb = car.rigid;
                if (rb != null)
                {
                    rb.isKinematic = keepKinematic;
                    rb.velocity = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                    if (!keepKinematic) rb.WakeUp();
                }
                Physics.SyncTransforms();
                if (keepKinematic) ForceLoadCityRoadCollidersNear(lanePos);
            }
            catch (Exception e) { Session.Log?.LogWarning("TeleportToStart: " + e.Message); }
        }

        private static void FreezeLocalCar()
        {
            // Keep rb.isKinematic = false so gravity settles the car onto its 4 tires ON TOP of the road!
            // Horizontal movement is held in Update() during the 3-second countdown.
            _frozenForCountdown = true;
        }

        private static void UnfreezeLocalCar()
        {
            if (!_frozenForCountdown) return;
            _frozenForCountdown = false;
            var car = LocalCar.Car;
            if (!LocalCar.Alive(car)) return;
            try
            {
                var rb = car.rigid;
                if (rb != null)
                {
                    rb.isKinematic = false;
                    rb.WakeUp();
                }
            }
            catch { }
        }

        private static void RefundIfEscrowed()
        {
            if (_wagerEscrowed && !_payoutSettled && Wager > 0)
            {
                ChangeMoney(Wager);
                _wagerEscrowed = false;
                _payoutSettled = true;
            }
        }

        private static void ShowResult(bool won, bool refunded, string title, string detail)
        {
            UnfreezeLocalCar();
            DestroyBeacons();
            ResultWon = won;
            ResultRefunded = refunded;
            ResultTitle = title;
            ResultDetail = detail;
            _resultStartedAt = Time.realtimeSinceStartup;
            _resultUntil = _resultStartedAt + ResultDisplaySec;
            ResultTimeLeft = ResultDisplaySec;
            ResultProgress = 0f;
            Phase = RacePhase.Finished;
            if (!refunded)
            {
                try { Time.timeScale = 0.45f; _slowMoActive = true; } catch { }
            }
            Session.Say($"{title} {detail}".Trim(), 6f);
        }

        public static void ResetToIdle()
        {
            if (_slowMoActive)
            {
                _slowMoActive = false;
                try { Time.timeScale = 1f; } catch { }
            }
            SetAutoResetSuppressed(false);
            ClearNativeMiniMapLine();
            UnfreezeLocalCar();
            DestroyBeacons();
            DestroyGates();
            RestoreReturnPosition();
            DestroyActiveTrack();
            Phase = RacePhase.Idle;
            IsGroupRace = false;
            LocalAcceptedGroup = false;
            GroupAcceptedCount = 0;
            GroupInvitedTotal = 0;
            _invitedGuids.Clear();
            _acceptedGuids.Clear();
            _declinedGuids.Clear();
            _participants.Clear();
            Standings.Clear();
            _groupWinnerGuid = "";
            _groupWinnerName = "";
            _groupWinnerMs = 0;
            _groupFinishDeadline = 0f;
            RaceId = "";
            OpponentGuid = "";
            OpponentName = "";
            RouteName = "";
            Wager = 0;
            CheckpointIndex = 0;
            _checkpoints.Clear();
            _routePathNet.Clear();
            _wagerEscrowed = false;
            _payoutSettled = false;
            ResultTitle = "";
            ResultDetail = "";
            ResultTimeLeft = 0f;
            ResultProgress = 0f;
        }

        private static void SetAutoResetSuppressed(bool suppress)
        {
            if (_suppressedAutoReset == suppress) return;
            _suppressedAutoReset = suppress;
            try
            {
                var ds = LocalCar.DrivingScene;
                if (LocalCar.Alive(ds)) ds.playerNoReset = suppress;
            }
            catch { }
        }

        private static void DestroyGates()
        {
            if (_raceGates == null) return;
            try
            {
                var ds = LocalCar.DrivingScene;
                if (LocalCar.Alive(ds) && ds.floatingPoint_objects != null)
                    ds.floatingPoint_objects.Remove(_raceGates);
            }
            catch { }
            try { UnityEngine.Object.Destroy(_raceGates); } catch { }
            _raceGates = null;
        }

        private static void SaveReturnPosition()
        {
            var car = LocalCar.Car;
            if (!LocalCar.Alive(car)) return;
            try
            {
                _returnNetPos = LocalCar.ToNetworkPos(car.transform.position);
                _returnRot = car.transform.rotation;
                _hasSavedReturn = true;
            }
            catch { }
        }

        private static void RestoreReturnPosition()
        {
            if (!_hasSavedReturn) return;
            _hasSavedReturn = false;
            var car = LocalCar.Car;
            if (!LocalCar.Alive(car)) return;
            try
            {
                Vector3 retPos = LocalCar.ToLocalPos(_returnNetPos);
                ForceLoadCityRoadCollidersNear(retPos);
                float y = TryHitSolidRoad(retPos, car.transform, out RaycastHit hit) ? hit.point.y + 0.4f : retPos.y + 0.5f;
                car.transform.position = new Vector3(retPos.x, y, retPos.z);
                car.transform.rotation = _returnRot;
                var rb = car.rigid;
                if (rb != null)
                {
                    rb.isKinematic = false;
                    rb.velocity = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                }
                Physics.SyncTransforms();
            }
            catch { }
        }

        private static void DestroyActiveTrack()
        {
            if (_activeTrack == null) return;
            CustomTrackBuilder.Destroy(_activeTrack);
            _activeTrack = null;
        }

        // ---------------- update loop ----------------

        public static void Update()
        {
            if (!Session.InSession)
            {
                if (Phase != RacePhase.Idle)
                {
                    RefundIfEscrowed();
                    ResetToIdle();
                }
                return;
            }

            float now = Time.realtimeSinceStartup;

            if (Phase == RacePhase.WaitingAccept || Phase == RacePhase.IncomingInvite)
            {
                InviteSecondsLeft = Mathf.Max(0f, _inviteDeadline - now);
                if (Phase == RacePhase.IncomingInvite && !LocalAcceptedGroup)
                {
                    if (Input.GetKeyDown(KeyCode.Y)) AcceptInvite();
                    else if (Input.GetKeyDown(KeyCode.N)) DeclineInvite("declined");
                }
                else if (Phase == RacePhase.WaitingAccept && IsGroupRace && IsChallenger && !UI.ModUI.Visible)
                {
                    if (_acceptedGuids.Count >= 2 && Input.GetKeyDown(KeyCode.Return))
                        LaunchGroupRace();
                    else if (Input.GetKeyDown(KeyCode.Backspace))
                        DeclineInvite("cancelled");
                }
                if (now >= _inviteDeadline)
                {
                    if (Phase == RacePhase.WaitingAccept && IsGroupRace && IsChallenger)
                    {
                        if (_acceptedGuids.Count >= 2)
                            LaunchGroupRace();
                        else
                        {
                            BroadcastGroupCancel("expired");
                            ResetToIdle();
                            Session.Say("No players accepted the Group Race.", 4f);
                        }
                    }
                    else
                    {
                        string was = Phase == RacePhase.IncomingInvite ? "Race invite expired." : "No response to race invite.";
                        ResetToIdle();
                        Session.Say(was, 4f);
                    }
                }
                return;
            }

            if (Phase == RacePhase.Countdown)
            {
                // Hold car in its start lane (X/Z pinned) while letting gravity settle wheels onto road!
                var car = LocalCar.Car;
                if (LocalCar.Alive(car))
                {
                    try
                    {
                        bool onSky = _activeTrack != null && LocalCar.Alive(_activeTrack.Root);
                        Vector3 pinLocal = onSky
                            ? _activeTrack.Root.transform.TransformPoint(_countdownPinTrackLocal)
                            : LocalCar.ToLocalPos(_countdownPinNetPos);
                        var rb = car.rigid;

                        if (!onSky && !_countdownRoadFound)
                        {
                            if (rb != null)
                            {
                                rb.isKinematic = true;
                                rb.velocity = Vector3.zero;
                                rb.angularVelocity = Vector3.zero;
                            }
                            car.transform.position = pinLocal;
                            car.transform.rotation = Quaternion.LookRotation(_startFwd, Vector3.up);
                            Physics.SyncTransforms();

                            if (now >= _nextZoneRefreshAt)
                            {
                                _nextZoneRefreshAt = now + 0.35f;
                                ForceLoadCityRoadCollidersNear(pinLocal);
                            }

                            if (TryHitSolidRoad(pinLocal + Vector3.up * 10f, car.transform, out RaycastHit hit))
                            {
                                pinLocal.y = hit.point.y + 0.35f;
                                _countdownPinNetPos = LocalCar.ToNetworkPos(pinLocal);
                                _countdownRoadFound = true;
                                car.transform.position = pinLocal;
                                if (rb != null)
                                {
                                    rb.isKinematic = false;
                                    rb.velocity = Vector3.zero;
                                    rb.angularVelocity = Vector3.zero;
                                    rb.WakeUp();
                                }
                                Physics.SyncTransforms();
                            }
                        }
                        else
                        {
                            Vector3 cur = car.transform.position;
                            float minY = onSky
                                ? _activeTrack.Root.transform.TransformPoint(_activeTrack.StartLocalOffset).y + 0.25f
                                : LocalCar.ToLocalPos(_startPos).y + 0.25f;
                            car.transform.position = new Vector3(pinLocal.x, Mathf.Max(cur.y, minY), pinLocal.z);
                            car.transform.rotation = Quaternion.LookRotation(_startFwd, Vector3.up);
                            if (rb != null)
                            {
                                rb.isKinematic = false;
                                rb.velocity = new Vector3(0f, Mathf.Clamp(rb.velocity.y, -4f, 0f), 0f);
                                rb.angularVelocity = Vector3.zero;
                            }
                        }
                    }
                    catch { }
                }
                if (now >= _nextGpsVisualAt)
                {
                    _nextGpsVisualAt = now + 0.10f;
                    UpdateNativeMiniMapLine();
                    UpdateRouteArrows();
                }

                CountdownRemaining = _countdownEnd - now;
                if (CountdownRemaining <= 0f)
                {
                    if ((_activeTrack == null) && !_countdownRoadFound && now < _countdownExtraWaitUntil)
                    {
                        CountdownRemaining = 0.1f;
                        return;
                    }
                    UnfreezeLocalCar();
                    _raceStartTime = now;
                    ElapsedTime = 0f;
                    Phase = RacePhase.Racing;
                    Session.Say("GO!", 2.0f);
                }
                return;
            }

            if (Phase == RacePhase.Racing)
            {
                ElapsedTime = now - _raceStartTime;
                var car = LocalCar.Car;
                if (!LocalCar.Alive(car) || CheckpointIndex >= _checkpoints.Count) return;

                bool onSky = _activeTrack != null && LocalCar.Alive(_activeTrack.Root);

                // Safety net: keep lane offset & compare against track deck height (immune to floating-point shift!)
                if (onSky)
                {
                    float deckY = _activeTrack.Root.transform.TransformPoint(_activeTrack.StartLocalOffset).y;
                    if (car.transform.position.y < deckY - 25f)
                    {
                        Vector3 right = Vector3.Cross(Vector3.up, _startFwd).normalized;
                        Vector3 safeBase = (CheckpointIndex > 0 && CheckpointIndex - 1 < _activeTrack.CheckpointsLocal.Count)
                            ? _activeTrack.Root.transform.TransformPoint(_activeTrack.CheckpointsLocal[CheckpointIndex - 1])
                            : _activeTrack.Root.transform.TransformPoint(_activeTrack.StartLocalOffset);
                        car.transform.position = safeBase + right * (SkyLaneHalfWidth * _myLaneSign) + Vector3.up * 1.0f;
                        car.transform.rotation = Quaternion.LookRotation(_startFwd, Vector3.up);
                        var rb = car.rigid;
                        if (rb != null) { rb.velocity = Vector3.zero; rb.angularVelocity = Vector3.zero; }
                        Physics.SyncTransforms();
                    }
                }
                else if (car.transform.position.y < LocalCar.ToLocalPos(_startPos).y - 45f)
                {
                    // City fall-through safety rescue
                    ForceLoadCityRoadCollidersNear(car.transform.position);
                    Vector3 rescueBase = LocalCar.ToLocalPos(CheckpointIndex > 0 ? _checkpoints[CheckpointIndex - 1] : _startPos);
                    ForceLoadCityRoadCollidersNear(rescueBase);
                    Vector3 rayOrigin = new Vector3(car.transform.position.x, rescueBase.y + 120f, car.transform.position.z);
                    float y = rescueBase.y + 1.0f;
                    Vector3 rxz = rescueBase;
                    var hits = Physics.RaycastAll(rayOrigin, Vector3.down, 240f, ~0, QueryTriggerInteraction.Ignore);
                    bool found = false;
                    float bestD = float.MaxValue;
                    if (hits != null)
                    {
                        for (int i = 0; i < hits.Length; i++)
                        {
                            var col = hits[i].collider;
                            if (col == null || col.isTrigger) continue;
                            if (col.transform == car.transform || col.transform.IsChildOf(car.transform)) continue;
                            if (hits[i].distance < bestD) { bestD = hits[i].distance; y = hits[i].point.y + 0.6f; rxz = car.transform.position; found = true; }
                        }
                    }
                    if (!found && TryHitSolidRoad(rescueBase + Vector3.up * 10f, car.transform, out RaycastHit rHit))
                        y = rHit.point.y + 0.6f;
                    car.transform.position = new Vector3(rxz.x, y, rxz.z);
                    car.transform.rotation = Quaternion.LookRotation(_startFwd, Vector3.up);
                    var rb = car.rigid;
                    if (rb != null) { rb.velocity = Vector3.zero; rb.angularVelocity = Vector3.zero; }
                    Physics.SyncTransforms();
                }

                Vector3 myPos = car.transform.position;
                Vector3 nextCp = (onSky && CheckpointIndex < _activeTrack.CheckpointsLocal.Count)
                    ? _activeTrack.Root.transform.TransformPoint(_activeTrack.CheckpointsLocal[CheckpointIndex])
                    : LocalCar.ToLocalPos(_checkpoints[CheckpointIndex]);
                // Keep beacon locked to local coordinates even after any floating-point shift
                if (_beacon != null) _beacon.transform.position = nextCp + Vector3.up * 8.0f;
                if (_finishBeacon != null && _checkpoints.Count > 0)
                {
                    Vector3 finishLocal = (onSky && _activeTrack.CheckpointsLocal.Count > 0)
                        ? _activeTrack.Root.transform.TransformPoint(_activeTrack.CheckpointsLocal[_activeTrack.CheckpointsLocal.Count - 1])
                        : LocalCar.ToLocalPos(_checkpoints[_checkpoints.Count - 1]);
                    _finishBeacon.transform.position = finishLocal + Vector3.up * 13.0f;
                }
                Vector3 delta = myPos - nextCp;
                float flatDist = Mathf.Sqrt(delta.x * delta.x + delta.z * delta.z);
                DistanceToNext = flatDist;

                bool isFinalCp = CheckpointIndex == _checkpoints.Count - 1;
                Vector3 segFwd;
                if (isFinalCp && onSky && _activeTrack.FinishForward.sqrMagnitude > 0.01f)
                {
                    segFwd = _activeTrack.FinishForward;
                }
                else if (CheckpointIndex > 0)
                {
                    Vector3 prevCp = (onSky && CheckpointIndex - 1 < _activeTrack.CheckpointsLocal.Count)
                        ? _activeTrack.Root.transform.TransformPoint(_activeTrack.CheckpointsLocal[CheckpointIndex - 1])
                        : LocalCar.ToLocalPos(_checkpoints[CheckpointIndex - 1]);
                    segFwd = nextCp - prevCp;
                }
                else
                {
                    segFwd = _startFwd;
                }
                segFwd.y = 0f;
                if (segFwd.sqrMagnitude > 0.001f) segFwd.Normalize();
                else segFwd = _startFwd;

                Vector3 deltaFlat = new Vector3(delta.x, 0f, delta.z);
                float alongDot = Vector3.Dot(deltaFlat, segFwd);
                Vector3 segRight = Vector3.Cross(Vector3.up, segFwd).normalized;
                float lateral = Mathf.Abs(Vector3.Dot(deltaFlat, segRight));

                bool crossed;
                if (isFinalCp)
                {
                    float finishHalfW = _activeTrack != null ? _activeTrack.HalfWidth + 1.5f : 14f;
                    // Strictly require reaching/crossing the checkered finish line!
                    crossed = flatDist <= 7f || (flatDist <= 22f && lateral <= finishHalfW && alongDot >= -1.0f);
                }
                else
                {
                    crossed = flatDist <= CheckpointRadius || (flatDist <= 22f && alongDot >= 0f);
                }

                if (crossed)
                {
                    CheckpointIndex++;
                    if (CheckpointIndex >= _checkpoints.Count)
                    {
                        CompleteRaceWin();
                        return;
                    }
                    UpdateBeacons();
                    _nextGpsVisualAt = 0f;
                }

                // Keep game's native mini-map GPS LineRenderer synced with remaining race route (10 Hz to avoid FPS drops)!
                if (now >= _nextGpsVisualAt)
                {
                    _nextGpsVisualAt = now + 0.10f;
                    UpdateNativeMiniMapLine();
                    UpdateRouteArrows();
                }

                // Update live race position (1v1 or 2–8 player Group Race!)
                if (IsGroupRace)
                {
                    UpdateStandings();
                    if (!string.IsNullOrEmpty(_groupWinnerGuid) && _groupFinishDeadline > 0f && now >= _groupFinishDeadline)
                    {
                        _payoutSettled = true;
                        ShowResult(false, false, $"FINISHED P{Position}/{ParticipantCount}",
                            Wager > 0
                                ? $"Winner: {_groupWinnerName} ({FormatTime(_groupWinnerMs / 1000f)})  |  -¥{Wager:N0}"
                                : $"Winner: {_groupWinnerName} ({FormatTime(_groupWinnerMs / 1000f)})");
                        return;
                    }
                }
                else
                {
                    if (CheckpointIndex > _oppCheckpoint) Position = 1;
                    else if (CheckpointIndex < _oppCheckpoint) Position = 2;
                    else Position = DistanceToNext <= _oppDistToNext ? 1 : 2;
                }

                _progressTimer += Time.unscaledDeltaTime;
                if (_progressTimer >= 0.25f)
                {
                    _progressTimer = 0f;
                    Transport.SendRace(Op.RaceProgress, w =>
                    {
                        w.Write(RaceId);
                        w.Write((byte)CheckpointIndex);
                        w.Write(DistanceToNext);
                    }, IsGroupRace ? null : OpponentGuid, reliable: false);
                }
                return;
            }

            if (Phase == RacePhase.Finished)
            {
                float elapsed = now - _resultStartedAt;
                ResultProgress = Mathf.Clamp01(elapsed / ResultDisplaySec);
                ResultTimeLeft = Mathf.Max(0f, _resultUntil - now);
                if (_slowMoActive && elapsed >= 1.15f)
                {
                    _slowMoActive = false;
                    try { Time.timeScale = 1f; } catch { }
                }
                if (now >= _resultUntil)
                {
                    ResetToIdle();
                }
            }
        }

        private static void UpdateStandings()
        {
            if (!IsGroupRace || _participants.Count == 0) return;
            for (int i = 0; i < _participants.Count; i++)
            {
                if (_participants[i].Guid == Session.MyGuid)
                {
                    _participants[i].Checkpoint = CheckpointIndex;
                    _participants[i].DistToNext = DistanceToNext;
                    break;
                }
            }
            Standings.Clear();
            Standings.AddRange(_participants);
            Standings.Sort((a, b) =>
            {
                if (a.Forfeited != b.Forfeited) return a.Forfeited ? 1 : -1;
                if (a.Finished != b.Finished) return a.Finished ? -1 : 1;
                if (a.Finished && b.Finished) return a.FinishMs.CompareTo(b.FinishMs);
                if (a.Checkpoint != b.Checkpoint) return b.Checkpoint.CompareTo(a.Checkpoint);
                return a.DistToNext.CompareTo(b.DistToNext);
            });
            for (int i = 0; i < Standings.Count; i++)
            {
                if (Standings[i].Guid == Session.MyGuid) { Position = i + 1; break; }
            }
        }

        private static string Ordinal(int rank) => rank switch
        {
            1 => "1ST",
            2 => "2ND",
            3 => "3RD",
            _ => $"{rank}TH"
        };

        private static void CompleteRaceWin()
        {
            if (_payoutSettled) return;
            _payoutSettled = true;
            int ms = (int)(ElapsedTime * 1000f);

            Transport.SendRace(Op.RaceFinish, w =>
            {
                w.Write(RaceId);
                w.Write(ms);
            }, IsGroupRace ? null : OpponentGuid, reliable: true);

            GameModes.OnTrackTimeCompleted(string.IsNullOrEmpty(_pendingRouteId) ? RouteName : _pendingRouteId, ElapsedTime, Session.MyName);

            if (IsGroupRace)
            {
                for (int i = 0; i < _participants.Count; i++)
                {
                    if (_participants[i].Guid == Session.MyGuid)
                    {
                        _participants[i].Finished = true;
                        _participants[i].FinishMs = ms;
                        _participants[i].Checkpoint = _checkpoints.Count;
                        _participants[i].DistToNext = 0f;
                        break;
                    }
                }
                UpdateStandings();

                if (string.IsNullOrEmpty(_groupWinnerGuid))
                {
                    _groupWinnerGuid = Session.MyGuid;
                    _groupWinnerName = Session.MyName;
                    _groupWinnerMs = ms;
                    int ret = GroupWinnerTotalReturn(Wager, ParticipantCount);
                    if (ret > 0 && _wagerEscrowed) ChangeMoney(ret);
                    ShowResult(true, false, $"1ST PLACE — VICTORY!",
                        Wager > 0
                            ? $"Time {FormatTime(ElapsedTime)}  |  +¥{GroupWinnerNetProfit(Wager, ParticipantCount):N0} (+10% pot bonus!)"
                            : $"Time {FormatTime(ElapsedTime)}  ({ParticipantCount} racers)");
                }
                else
                {
                    ShowResult(false, false, $"{Ordinal(Position)} PLACE",
                        Wager > 0
                            ? $"Time {FormatTime(ElapsedTime)}  |  1st: {_groupWinnerName}  |  -¥{Wager:N0}"
                            : $"Time {FormatTime(ElapsedTime)}  |  1st: {_groupWinnerName}");
                }
                return;
            }

            if (Wager > 0 && _wagerEscrowed)
                ChangeMoney(WinnerTotalReturn(Wager));

            ShowResult(true, false, "VICTORY!",
                Wager > 0
                    ? $"Time {FormatTime(ElapsedTime)}  |  +¥{WinnerNetProfit(Wager):N0} (+10% bonus!)"
                    : $"Time {FormatTime(ElapsedTime)}");
        }

        public static bool TryGetNextCheckpoint(out Vector3 pos, out bool isFinish)
        {
            pos = Vector3.zero;
            isFinish = false;
            if ((Phase != RacePhase.Racing && Phase != RacePhase.Countdown) || CheckpointIndex >= _checkpoints.Count)
                return false;
            pos = LocalCar.ToLocalPos(_checkpoints[CheckpointIndex]);
            isFinish = CheckpointIndex == _checkpoints.Count - 1;
            return true;
        }

        public static List<Vector3> GetRemainingCheckpointsLocal()
        {
            var list = new List<Vector3>();
            if (Phase != RacePhase.Racing && Phase != RacePhase.Countdown) return list;
            for (int i = CheckpointIndex; i < _checkpoints.Count; i++)
                list.Add(LocalCar.ToLocalPos(_checkpoints[i]));
            return list;
        }

        public static List<Vector3> GetRemainingRoutePathLocal()
        {
            var list = new List<Vector3>();
            if (Phase != RacePhase.Racing && Phase != RacePhase.Countdown) return list;
            var src = _routePathNet.Count > 0 ? _routePathNet : _checkpoints;
            if (src.Count == 0) return list;

            var car = LocalCar.Car;
            int startIdx = 0;
            if (LocalCar.Alive(car))
            {
                Vector3 myPos = car.transform.position;
                float bestDist = float.MaxValue;
                for (int i = 0; i < src.Count; i++)
                {
                    float d = Vector3.Distance(myPos, LocalCar.ToLocalPos(src[i]));
                    if (d < bestDist)
                    {
                        bestDist = d;
                        startIdx = i;
                    }
                }
                // Advance past the closest point if we're already close so the line leads forward
                if (startIdx < src.Count - 1 && bestDist < 18f) startIdx++;
            }

            for (int i = startIdx; i < src.Count; i++)
                list.Add(LocalCar.ToLocalPos(src[i]));
            return list;
        }

        public static string FormatTime(float seconds)
        {
            if (seconds < 0f) seconds = 0f;
            int m = (int)(seconds / 60f);
            float s = seconds - m * 60f;
            return $"{m:00}:{s:00.0}";
        }

        // ---------------- 3D checkpoint beacons ----------------

        private static void UpdateBeacons()
        {
            try
            {
                if (CheckpointIndex >= _checkpoints.Count) { DestroyBeacons(); return; }
                Vector3 nextPos = LocalCar.ToLocalPos(_checkpoints[CheckpointIndex]);
                bool isFinal = CheckpointIndex == _checkpoints.Count - 1;

                if (_beacon == null)
                    _beacon = CreateBeacon("NRP_RaceCheckpoint", new Color(0.12f, 0.52f, 0.68f, 0.45f), 1.1f, 16f);

                _beacon.transform.position = nextPos + Vector3.up * 8.0f;
                var mr = _beacon.GetComponent<Renderer>();
                if (mr != null && mr.material != null)
                    mr.material.color = isFinal ? new Color(0.82f, 0.66f, 0.14f, 0.55f) : new Color(0.12f, 0.52f, 0.68f, 0.45f);

                // Show finish pillar gently ahead without blinding bloom
                if (!isFinal && _checkpoints.Count > 0)
                {
                    if (_finishBeacon == null)
                        _finishBeacon = CreateBeacon("NRP_RaceFinish", new Color(0.82f, 0.66f, 0.14f, 0.40f), 1.6f, 26f);
                    _finishBeacon.transform.position = LocalCar.ToLocalPos(_checkpoints[_checkpoints.Count - 1]) + Vector3.up * 13.0f;
                }
                else if (_finishBeacon != null)
                {
                    UnityEngine.Object.Destroy(_finishBeacon);
                    _finishBeacon = null;
                }
            }
            catch { }
        }

        private static GameObject CreateBeacon(string name, Color color, float radius, float height)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            go.name = name;
            var col = go.GetComponent<Collider>();
            if (col != null) UnityEngine.Object.Destroy(col);
            go.transform.localScale = new Vector3(radius, height * 0.5f, radius);
            var mr = go.GetComponent<Renderer>();
            if (mr != null && mr.material != null)
            {
                mr.material.color = color;
            }
            return go;
        }

        private static void UpdateNativeMiniMapLine()
        {
            try
            {
                var ds = LocalCar.DrivingScene;
                var car = LocalCar.Car;
                if (!LocalCar.Alive(ds) || !LocalCar.Alive(car)) return;

                var path = GetRemainingRoutePathLocal();
                if (path.Count == 0) return;

                // Match the EXACT layer & Y elevation of the game's native SAT GPS v2.0.1 road mesh!
                int gpsLayer = 0;
                float gpsY = car.transform.position.y + 6f;
                try
                {
                    if (ds.miniMap_gpsRoad != null)
                    {
                        gpsLayer = ds.miniMap_gpsRoad.layer;
                        gpsY = ds.miniMap_gpsRoad.transform.position.y + 6f;
                    }
                    else if (ds.scene_GPSmesh != null)
                    {
                        gpsLayer = ds.scene_GPSmesh.layer;
                        gpsY = ds.scene_GPSmesh.transform.position.y + 6f;
                    }
                    else if (ds.miniMap_lineRenderer != null && ds.miniMap_lineRenderer.gameObject != null)
                    {
                        gpsLayer = ds.miniMap_lineRenderer.gameObject.layer;
                    }
                }
                catch { }

                if (!_loggedGpsInfo)
                {
                    _loggedGpsInfo = true;
                    Session.Log?.LogInfo($"Native GPS info: gpsRoadLayer={ds.miniMap_gpsRoad?.layer ?? -1} gpsRoadY={ds.miniMap_gpsRoad?.transform.position.y ?? -999f:F1} lineRendererLayer={ds.miniMap_lineRenderer?.gameObject?.layer ?? -1} chosenLayer={gpsLayer}");
                }

                // 1. Dedicated high-contrast route LineRenderer on SAT GPS layer (vivid red-orange on beige LCD!)
                if (_nativeGpsLineObj == null)
                {
                    _nativeGpsLineObj = new GameObject("NRP_NativeGpsRoute");
                    UnityEngine.Object.DontDestroyOnLoad(_nativeGpsLineObj);
                    _nativeGpsLine = _nativeGpsLineObj.AddComponent<LineRenderer>();
                    var shader = Shader.Find("Unlit/Color") ?? Shader.Find("Sprites/Default") ?? Shader.Find("Standard");
                    _gpsLineMat = new Material(shader);
                    _gpsLineMat.color = new Color(1f, 0.22f, 0.12f, 1f);
                    _nativeGpsLine.sharedMaterial = _gpsLineMat;
                    _nativeGpsLine.useWorldSpace = true;
                    _nativeGpsLine.startWidth = 18f;
                    _nativeGpsLine.endWidth = 18f;
                    _nativeGpsLine.numCornerVertices = 4;
                    _nativeGpsLine.numCapVertices = 4;
                    _nativeGpsLine.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    _nativeGpsLine.receiveShadows = false;
                }
                _nativeGpsLineObj.layer = gpsLayer;
                _nativeGpsLineObj.SetActive(true);
                _nativeGpsLine.enabled = true;
                _nativeGpsLine.positionCount = path.Count + 1;
                _nativeGpsLine.SetPosition(0, new Vector3(car.transform.position.x, gpsY, car.transform.position.z));
                for (int i = 0; i < path.Count; i++)
                    _nativeGpsLine.SetPosition(i + 1, new Vector3(path[i].x, gpsY, path[i].z));

                // 2. High-contrast FINISH square marker on SAT GPS layer
                if (_nativeGpsFinishObj == null)
                {
                    _nativeGpsFinishObj = GameObject.CreatePrimitive(PrimitiveType.Cube);
                    _nativeGpsFinishObj.name = "NRP_NativeGpsFinish";
                    UnityEngine.Object.DontDestroyOnLoad(_nativeGpsFinishObj);
                    var col = _nativeGpsFinishObj.GetComponent<Collider>();
                    if (col != null) UnityEngine.Object.Destroy(col);
                    var shader = Shader.Find("Unlit/Color") ?? Shader.Find("Standard");
                    _gpsFinishMat = new Material(shader);
                    _gpsFinishMat.color = new Color(1f, 0.80f, 0.05f, 1f);
                    var mr = _nativeGpsFinishObj.GetComponent<Renderer>();
                    if (mr != null)
                    {
                        mr.sharedMaterial = _gpsFinishMat;
                        mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                        mr.receiveShadows = false;
                    }
                    _nativeGpsFinishObj.transform.localScale = new Vector3(32f, 2f, 32f);
                }
                Vector3 fin = path[path.Count - 1];
                _nativeGpsFinishObj.layer = gpsLayer;
                _nativeGpsFinishObj.SetActive(true);
                _nativeGpsFinishObj.transform.position = new Vector3(fin.x, gpsY + 1f, fin.z);

                // 3. Also drive the game's own miniMap_lineRenderer directly
                var lr = ds.miniMap_lineRenderer;
                if (lr != null)
                {
                    if (!lr.gameObject.activeSelf) lr.gameObject.SetActive(true);
                    lr.gameObject.layer = gpsLayer;
                    lr.enabled = true;
                    lr.useWorldSpace = true;
                    lr.startWidth = 14f;
                    lr.endWidth = 14f;
                    lr.positionCount = path.Count + 1;
                    lr.SetPosition(0, new Vector3(car.transform.position.x, gpsY, car.transform.position.z));
                    for (int i = 0; i < path.Count; i++)
                        lr.SetPosition(i + 1, new Vector3(path[i].x, gpsY, path[i].z));
                }
            }
            catch { }
        }

        private static void UpdateRouteArrows()
        {
            try
            {
                var path = GetRemainingRoutePathLocal();
                var car = LocalCar.Car;
                if (path.Count < 2 || !LocalCar.Alive(car))
                {
                    foreach (var a in _routeArrows) if (a != null) a.SetActive(false);
                    return;
                }

                if (_arrowMat == null)
                {
                    var shader = Shader.Find("Unlit/Color") ?? Shader.Find("Standard");
                    _arrowMat = new Material(shader);
                    _arrowMat.color = new Color(0.08f, 0.85f, 1f, 0.9f);
                }

                const int maxArrows = 10;
                while (_routeArrows.Count < maxArrows)
                    _routeArrows.Add(CreateChevronArrow(_routeArrows.Count));

                Vector3 myPos = car.transform.position;
                int placed = 0;
                for (int i = 0; i < path.Count - 1 && placed < maxArrows; i++)
                {
                    Vector3 p = path[i];
                    float dist = Vector3.Distance(myPos, p);
                    if (dist < 14f || dist > 260f) continue;

                    Vector3 dir = path[i + 1] - p;
                    dir.y = 0f;
                    if (dir.sqrMagnitude < 0.1f) continue;

                    var arrow = _routeArrows[placed++];
                    if (arrow == null) continue;
                    arrow.SetActive(true);
                    arrow.transform.position = p + Vector3.up * 1.2f;
                    arrow.transform.rotation = Quaternion.LookRotation(dir.normalized, Vector3.up);
                }
                for (int i = placed; i < _routeArrows.Count; i++)
                    if (_routeArrows[i] != null) _routeArrows[i].SetActive(false);
            }
            catch { }
        }

        private static GameObject CreateChevronArrow(int index)
        {
            var root = new GameObject($"NRP_GuideArrow_{index}");
            UnityEngine.Object.DontDestroyOnLoad(root);

            // Clean V-shaped road chevron made of two slender angled unlit bars
            for (int side = -1; side <= 1; side += 2)
            {
                var bar = GameObject.CreatePrimitive(PrimitiveType.Cube);
                var col = bar.GetComponent<Collider>();
                if (col != null) UnityEngine.Object.Destroy(col);
                bar.transform.SetParent(root.transform, false);
                bar.transform.localPosition = new Vector3(side * 0.9f, 0f, -0.45f);
                bar.transform.localRotation = Quaternion.Euler(0f, side * -38f, 0f);
                bar.transform.localScale = new Vector3(0.32f, 0.12f, 2.3f);
                var mr = bar.GetComponent<Renderer>();
                if (mr != null && _arrowMat != null) mr.sharedMaterial = _arrowMat;
            }
            return root;
        }

        private static void ClearNativeMiniMapLine()
        {
            try
            {
                var ds = LocalCar.DrivingScene;
                var lr = LocalCar.Alive(ds) ? ds.miniMap_lineRenderer : null;
                if (lr != null) lr.positionCount = 0;
            }
            catch { }
            try { if (_nativeGpsLineObj != null) UnityEngine.Object.Destroy(_nativeGpsLineObj); } catch { }
            try { if (_nativeGpsFinishObj != null) UnityEngine.Object.Destroy(_nativeGpsFinishObj); } catch { }
            _nativeGpsLineObj = null;
            _nativeGpsLine = null;
            _nativeGpsFinishObj = null;
            _loggedGpsInfo = false;
        }

        private static void DestroyBeacons()
        {
            try { if (_beacon != null) UnityEngine.Object.Destroy(_beacon); } catch { }
            try { if (_finishBeacon != null) UnityEngine.Object.Destroy(_finishBeacon); } catch { }
            _beacon = null;
            _finishBeacon = null;
            foreach (var a in _routeArrows)
            {
                try { if (a != null) UnityEngine.Object.Destroy(a); } catch { }
            }
            _routeArrows.Clear();
        }
    }
}
