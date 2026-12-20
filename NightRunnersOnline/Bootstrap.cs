using System;
using System.Collections.Generic;
using NightRunnersOnline.Core;
using NightRunnersOnline.Game;
using NightRunnersOnline.Net;
using NightRunnersOnline.UI;
using NightRunnersOnline.Voice;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace NightRunnersOnline
{
    /// <summary>Main loop: pumps the network, sends local state and keeps ghosts in sync.</summary>
    public class Bootstrap : MonoBehaviour
    {
        public Bootstrap(IntPtr ptr) : base(ptr) { }

        private static Bootstrap _instance;
        private GhostManager _ghosts;
        private float _sendTimer;
        private float _spawnTimer;
        private float _sceneGhostClear = -1f;
        private string _lastScene = "";

        private void Awake()
        {
            _instance = this;
            _ghosts = new GhostManager();
            _ = CarCatalog.Resolve("warmup");
            NetEvents.PlayerAdded = OnPlayerAdded;
            NetEvents.PlayerRemoved = OnPlayerRemoved;
            NetEvents.StateReceived = (guid, state, time) => _ghosts.OnState(guid, state);
            NetEvents.VoiceReceived = (guid, data, len) => VoiceChat.OnPacket(guid, data, len);
            NetEvents.RaceReceived = (op, from, payload) => RaceManager.OnPacket(op, from, payload);
            NetEvents.AppearanceReceived = (guid, payload) => _ghosts.OnAppearance(guid, payload);
            NetEvents.DonateReceived = (guid, amount) => ModUI.OnDonationReceived(guid, amount);
            NetEvents.WeatherReceived = mode => WeatherManager.SetLocal((WeatherMode)mode, notify: true);
            NetEvents.SessionEnded = OnSessionEnded;
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode) => _sceneGhostClear = Time.realtimeSinceStartup;

        private void OnPlayerAdded(string guid, string name)
        {
            if (guid == Session.MyGuid) return;
            _lastLocalAppearanceHash = ""; // resend our car paint/body mods to the new player
            if (Session.IsLocalLeader && WeatherManager.CurrentMode != WeatherMode.NightDefault)
                Transport.SendWeather((byte)WeatherManager.CurrentMode);
            // Defer actual GameObject spawning to RespawnTick (avoids main-thread stalls inside Steam callbacks!)
        }

        private void TrySpawn(string guid, string name)
        {
            if (!LocalCar.IsDriving) return;
            if (Session.States.TryGetValue(guid, out var st) && st != null &&
                Time.realtimeSinceStartup - st.Time < 8.0)
                _ghosts.Spawn(guid, name, st.CarName);
        }

        private void OnPlayerRemoved(string guid)
        {
            _ghosts.Despawn(guid);
            VoiceChat.Remove(guid);
            RaceManager.OnPlayerLeft(guid);
        }

        private void OnSessionEnded()
        {
            _ghosts.Clear();
            VoiceChat.ClearAll();
            RaceManager.ResetToIdle();
            WeatherManager.SetLocal(WeatherMode.NightDefault, notify: false);
            Discovery.StopBrowsing();
        }

        private void WatchScene()
        {
            string scene;
            try { scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name; }
            catch { return; }
            if (scene == _lastScene) return;
            _lastScene = scene;
            _ghosts.Clear();
            CustomTrackBuilder.ResetCachedRoadLayer();
        }

        private bool _wasDriving;

        private float _dbgTimer;
        private float _sweepTimer;
        private float _appearanceTimer;
        private string _lastLocalAppearanceHash = "";
        private void SweepTick()
        {
            _sweepTimer += Time.deltaTime;
            if (_sweepTimer < 1.0f) return;
            _sweepTimer = 0f;
            if (_ghosts.Count == 0) return;

            double now = Time.realtimeSinceStartup;
            List<string> stale = null;
            foreach (var g in new List<GhostCar>(_ghosts.All))
            {
                if (g == null) continue;
                if (g.LastPacket <= 0)
                {
                    g.LastPacket = now;
                    continue;
                }
                if (now - g.LastPacket < 8.0) continue;
                (stale ??= new List<string>()).Add(g.Guid);
            }
            if (stale == null) return;
            foreach (string guid in stale)
            {
                // Keep player membership intact (owned by the network layer).
                // Only hide/despawn the car while they are paused, loading, or in garage.
                _ghosts.Despawn(guid);
            }
        }

        private string StateCarName(string guid)
            => Session.States.TryGetValue(guid, out var st) ? st.CarName : null;

        private void DebugTick()
        {
            if (!Session.InSession || !LocalCar.IsDriving) return;
            _dbgTimer += Time.deltaTime;
            if (_dbgTimer < 3f) return;
            _dbgTimer = 0f;
            var local = LocalCar.Car;
            string lp = LocalCar.Alive(local) ? local.transform.position.ToString() : "?";
            foreach (var g in _ghosts.All)
            {
                if (g.Root == null) continue;
                float d = Vector3.Distance(g.Root.transform.position, g.TargetPosition);
                Session.Log.LogDebug($"DBG local={lp} ghost={g.Root.transform.position} target={g.TargetPosition} dist={d:F1}");
                break;
            }
        }

        private void Update()
        {
            MainThread.Pump();
            Transport.Poll();
            VoiceChat.Update();
            RaceManager.Update();
            WeatherManager.Update();
            WatchScene();

            bool driving = LocalCar.IsDriving;
            if (driving != _wasDriving)
            {
                _wasDriving = driving;
                Session.Log.LogInfo(driving ? "اللاعب في السيارة الآن" : "خرج اللاعب من السيارة");
                if (driving)
                {
                    var car = LocalCar.Car;
                    if (LocalCar.Alive(car))
                    {
                        string raw = car.gameObject.name;
                        Session.Log.LogInfo("اسم سيارتي: " + raw + " -> " + (CarCatalog.Resolve(raw) ?? "؟"));
                    }
                }
            }

            if (_sceneGhostClear > 0 && Time.realtimeSinceStartup - _sceneGhostClear > 1f)
            {
                _sceneGhostClear = -1f;
                _ghosts.Clear();
            }

            if (Session.InSession)
            {
                VoiceChat.EnsureAutoStarted();
                SendTick();
                AppearanceTick();
                _ghosts.Tick(Time.deltaTime);
                RespawnTick();
                SweepTick();
                DebugTick();
            }
        }

        private void SendTick()
        {
            _sendTimer += Time.deltaTime;
            if (_sendTimer < 1f / Net.Const.TickRate) return;
            _sendTimer = 0f;
            if (!LocalCar.IsDriving) return;
            var state = LocalCar.ReadState();
            if (string.IsNullOrEmpty(state.CarName))
            {
                var lc = LocalCar.Car;
                if (LocalCar.Alive(lc)) Session.Log.LogInfo("اسم سيارتي الخام: " + lc.gameObject.name);
            }
            Transport.SendState(state);
        }

        private void AppearanceTick()
        {
            _appearanceTimer += Time.unscaledDeltaTime;
            if (_appearanceTimer < 2.0f) return;
            _appearanceTimer = 0f;
            if (!LocalCar.IsDriving) return;
            var app = CarAppearance.ReadFromLocal();
            if (app == null) return;
            string hash = app.FullHash();
            if (hash == _lastLocalAppearanceHash) return;
            _lastLocalAppearanceHash = hash;
            byte[] data = app.Serialize();
            if (data != null && data.Length > 0 && data.Length < 4096)
                Transport.SendAppearance(data);
        }

        private void RespawnTick()
        {
            _spawnTimer += Time.deltaTime;
            if (_spawnTimer < 1.5f) return;
            _spawnTimer = 0f;
            if (!LocalCar.IsDriving) return;
            foreach (var p in new List<PlayerInfo>(Session.Players.Values))
            {
                if (p == null || p.Guid == Session.MyGuid) continue;
                if (_ghosts.All is null) continue;
                bool exists = false;
                foreach (var ghost in _ghosts.All)
                    if (ghost.Guid == p.Guid && ghost.Root != null) { exists = true; break; }
                if (!exists)
                {
                    // Spawn ghost only if we actually have a recent state packet from them
                    if (Session.States.TryGetValue(p.Guid, out var recent) && recent != null &&
                        Time.realtimeSinceStartup - recent.Time < 8.0)
                    {
                        _ghosts.Spawn(p.Guid, p.Name, recent.CarName);
                    }
                    continue;
                }

                if (Session.States.TryGetValue(p.Guid, out var st) && !string.IsNullOrEmpty(st.CarName))
                {
                    string wanted = st.CarName;
                    foreach (var ghost in _ghosts.All)
                    {
                        if (ghost.Guid != p.Guid) continue;
                        if (!_ghosts.NeedsCustomRebuild(ghost, wanted)) break;
                        _ghosts.Despawn(p.Guid);
                        _ghosts.Spawn(p.Guid, p.Name, wanted);
                        break;
                    }
                }
            }

            // إزالة أي سيارة لاعب خرج أو انقطع بدون حدث
            foreach (var ghost in new List<GhostCar>(_ghosts.All))
                if (!Session.Players.ContainsKey(ghost.Guid)) _ghosts.Despawn(ghost.Guid);
        }

        private void OnDestroy()
        {
            _ghosts?.Dispose();
            NetHub.Instance?.Shutdown();
            Discovery.StopBrowsing();
            Discovery.StopPublishing();
            Upnp.Close();
            VoiceChat.StopMic();
            WeatherManager.Shutdown();
        }

        public static Bootstrap Instance => _instance;
        public static GhostManager Ghosts => _instance?._ghosts;
    }
}






