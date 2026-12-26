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
            ModConfig.Load();
            CarSaveSync.PurgeStaleTempKeys();
            _ghosts = new GhostManager();
            _ = CarCatalog.Resolve("warmup");
            NetEvents.PlayerAdded = OnPlayerAdded;
            NetEvents.PlayerRemoved = OnPlayerRemoved;
            NetEvents.StateReceived = (guid, state, time) => _ghosts.OnState(guid, state);
            NetEvents.VoiceReceived = (guid, data, len) => VoiceChat.OnPacket(guid, data, len);
            NetEvents.RaceReceived = (op, from, payload) => RaceManager.OnPacket(op, from, payload);
            NetEvents.AppearanceReceived = (guid, payload) => _ghosts.OnAppearance(guid, payload);
            NetEvents.LiveryChunkReceived = (guid, hash, idx, total, chunk) => _ghosts.OnLiveryChunk(guid, hash, idx, total, chunk);
            NetEvents.DonateReceived = (guid, amount) => ModUI.OnDonationReceived(guid, amount);
            NetEvents.WeatherReceived = WeatherManager.OnNetworkWeather;
            NetEvents.TrafficReceived = TrafficSync.OnPacket;
            NetEvents.FeatureReceived = GameModes.OnFeaturePacket;
            NetEvents.SessionEnded = OnSessionEnded;
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode) => _sceneGhostClear = Time.realtimeSinceStartup;

        private void OnPlayerAdded(string guid, string name)
        {
            if (guid == Session.MyGuid) return;
            WheelSync.Resend();
            // Re-send cached appearance packet immediately without touching ES3 disk!
            if (_cachedAppearanceData != null && _cachedAppearanceData.Length > 0)
            {
                Transport.SendAppearance(_cachedAppearanceData);
                if (_cachedAppearanceLiveryHash != 0)
                    QueueLiverySend(_cachedAppearanceLiveryHash);
            }
            else
            {
                _appearanceDirty = true;
                _appearanceReadsRemaining = Math.Max(_appearanceReadsRemaining, 1);
            }
            if (_cachedCarSaveGzip != null && _cachedCarSaveGzip.Length > 0)
                QueueCarSaveSend(_cachedCarSaveGzip, _cachedCarSaveHash);
            if (Session.IsLocalLeader && WeatherManager.LeaderSyncWeather)
                Transport.SendWeather(WeatherManager.PackNetworkWeather(WeatherManager.CurrentMode, true));
            if (Session.IsLocalLeader)
                CarExtrasSync.BroadcastRoomSettings();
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
            _ghosts.ReleasePlayer(guid);
            VoiceChat.Remove(guid);
            RaceManager.OnPlayerLeft(guid);
        }

        private float _freeAssetsAt;

        private void OnSessionEnded()
        {
            _freeAssetsAt = Time.realtimeSinceStartup + 1f;
            _ghosts.ForgetAll();
            WheelSync.ClearRemote();
            VoiceChat.ClearAll();
            RaceManager.ResetToIdle();
            WeatherManager.OnSessionReset();
            TrafficSync.Reset(false);
            CarExtrasSync.ClearRemote();
            GameModes.StopActiveMode();
            MapRadar.ClearNativeDots();
            Discovery.StopBrowsing();
        }

        private void WatchScene()
        {
            _sceneCheckTimer += Time.unscaledDeltaTime;
            if (_sceneCheckTimer < 0.5f) return;
            _sceneCheckTimer = 0f;
            string scene;
            try { scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name; }
            catch { return; }
            if (scene == _lastScene) return;
            _lastScene = scene;
            _ghosts.AbortActiveJob();
            _ghosts.Clear();
            LocalCar.ResetCaches();
            TrafficSync.Reset(true);
            MapRadar.ClearNativeDots();
            CustomTrackBuilder.ResetCachedRoadLayer();
            SecretBoost.Reset();
        }

        private bool _wasDriving;
        private bool _wasInSession;
        private float _sceneCheckTimer;

        private float _dbgTimer;
        private float _sweepTimer;
        private float _appearanceTimer;
        private string _lastLocalAppearanceHash = "";
        private byte[] _cachedAppearanceData;
        private uint _cachedAppearanceLiveryHash;
        private bool _appearanceDirty = true;
        private int _appearanceReadsRemaining = 2;
        private uint _lastSentLiveryHash;
        private bool _resendLiveryPending;
        private byte[] _outgoingLiveryPng;
        private uint _outgoingLiveryHash;
        private ushort _outgoingLiveryNextIdx;
        private ushort _outgoingLiveryTotal;
        private const int LiveryChunkSize = 900;

        private byte[] _cachedCarSaveGzip;
        private uint _cachedCarSaveHash;
        private uint _lastSentCarSaveHash;
        private bool _resendCarSavePending;
        private byte[] _outgoingCarSaveGz;
        private uint _outgoingCarSaveHash;
        private ushort _outgoingCarSaveNextIdx;
        private ushort _outgoingCarSaveTotal;
        private const int CarSaveChunkSize = 900;
        private void SweepTick()
        {
            _sweepTimer += Time.deltaTime;
            if (_sweepTimer < 1.0f) return;
            _sweepTimer = 0f;
            if (_ghosts.Count == 0) return;

            double timeoutSec = (RaceManager.Phase == RacePhase.Racing || RaceManager.Phase == RacePhase.Countdown) ? 20.0 : 12.0;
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
                if (now - g.LastPacket < timeoutSec) continue;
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
            SecretBoost.Update();
            CarExtrasSync.Update();
            GameModes.Update();
            PhotoMode.Update();
            TrafficSync.Update(Time.deltaTime);
            WatchScene();

            _ghosts.DrainTick();
            if (_freeAssetsAt > 0f && Time.realtimeSinceStartup > _freeAssetsAt && !_ghosts.IsBuilding)
            {
                // Remote cars leave their merged meshes and paint copies behind; Unity only drops those on request.
                _freeAssetsAt = 0f;
                Resources.UnloadUnusedAssets();
            }

            bool driving = LocalCar.IsDriving;
            if (driving != _wasDriving)
            {
                _wasDriving = driving;
                Session.Log.LogInfo(driving ? "اللاعب في السيارة الآن" : "خرج اللاعب من السيارة");
                if (driving)
                {
                    LocalCar.ResetCaches();
                    CustomTrackBuilder.ResetCachedRoadLayer();
                    _lastLocalAppearanceHash = "";
                    _cachedAppearanceData = null;
                    _cachedAppearanceLiveryHash = 0;
                    _cachedCarSaveGzip = null;
                    _cachedCarSaveHash = 0;
                    _appearanceDirty = true;
                    _appearanceReadsRemaining = 2;
                    _resendLiveryPending = true;
                    _resendCarSavePending = true;
                    _appearanceTimer = 1.5f;
                    _spawnTimer = 1.5f;
                    _sendTimer = 1.0f;
                    var car = LocalCar.Car;
                    if (LocalCar.Alive(car))
                    {
                        string raw = car.gameObject.name;
                        Session.Log.LogInfo("اسم سيارتي: " + raw + " -> " + (CarCatalog.Resolve(raw) ?? "؟"));
                        // Warm-export local car ES3 save once on car enter (cached for instant send when joining!)
                        if (CarSaveSync.ExportLocalCarSave(out byte[] gz, out uint sh) && gz != null && gz.Length > 0)
                        {
                            _cachedCarSaveGzip = gz;
                            _cachedCarSaveHash = sh;
                        }
                    }
                    Session.Log.LogInfo(LocalCar.DebugOriginSummary());
                }
                else
                {
                    _ghosts.AbortActiveJob();
                    _lastLocalAppearanceHash = "";
                    _cachedAppearanceData = null;
                    _cachedAppearanceLiveryHash = 0;
                    _cachedCarSaveGzip = null;
                    _cachedCarSaveHash = 0;
                    _appearanceDirty = false;
                    _appearanceReadsRemaining = 0;
                    _resendLiveryPending = true;
                    _resendCarSavePending = true;
                }
            }

            if (_sceneGhostClear > 0 && Time.realtimeSinceStartup - _sceneGhostClear > 1f)
            {
                _sceneGhostClear = -1f;
                _ghosts.Clear();
            }

            bool inSession = Session.InSession;
            if (inSession && !_wasInSession)
            {
                if (_cachedAppearanceData != null && _cachedAppearanceData.Length > 0)
                {
                    Transport.SendAppearance(_cachedAppearanceData);
                    if (_cachedAppearanceLiveryHash != 0) QueueLiverySend(_cachedAppearanceLiveryHash);
                }
                else
                {
                    _appearanceDirty = true;
                    _appearanceReadsRemaining = 2;
                    _appearanceTimer = 1.5f;
                }
                if (_cachedCarSaveGzip != null && _cachedCarSaveGzip.Length > 0)
                    QueueCarSaveSend(_cachedCarSaveGzip, _cachedCarSaveHash);
            }
            _wasInSession = inSession;

            if (inSession)
            {
                VoiceChat.EnsureAutoStarted();
                SendTick();
                AppearanceTick();
                PumpOutgoingLiveryChunks();
                PumpOutgoingCarSaveChunks();
                WheelSync.Tick(_ghosts.IsBuilding);
                _ghosts.Tick(Time.deltaTime);
                RespawnTick();
                SweepTick();
                DebugTick();
            }
        }

        private void FixedUpdate()
        {
            SecretBoost.FixedUpdate();
        }

        private void LateUpdate()
        {
            if (Session.InSession)
            {
                _ghosts?.LateTick(Time.deltaTime);
                MapRadar.UpdateNativeDots();
            }
        }

        private void SendTick()
        {
            float interval = 1f / Net.Const.TickRate;
            _sendTimer += Time.unscaledDeltaTime;
            if (_sendTimer < interval) return;
            _sendTimer = Mathf.Min(_sendTimer - interval, interval);
            if (!LocalCar.IsDriving || Session.Players.Count <= 1) return;
            if (LocalCar.IsFloatingPointShifting) return;
            var state = LocalCar.ReadState();
            if (string.IsNullOrEmpty(state.CarName))
            {
                var lc = LocalCar.Car;
                if (LocalCar.Alive(lc)) Session.Log.LogInfo("اسم سيارتي الخام: " + lc.gameObject.name);
            }
            Transport.SendState(state);
        }

        private void QueueLiverySend(uint hash)
        {
            var png = CarAppearance.GetCachedLocalLiveryPng(hash);
            if (png == null || png.Length == 0) return;
            _lastSentLiveryHash = hash;
            _resendLiveryPending = false;
            _outgoingLiveryPng = png;
            _outgoingLiveryHash = hash;
            _outgoingLiveryNextIdx = 0;
            _outgoingLiveryTotal = (ushort)((png.Length + LiveryChunkSize - 1) / LiveryChunkSize);
            Session.Log?.LogInfo($"Queued livery send: hash={hash:X8} ({png.Length} bytes, {_outgoingLiveryTotal} chunks)");
        }

        private void AppearanceTick()
        {
            // Only read ES3 save files right after entering/exiting garage (max 2 reads), NEVER periodically while driving!
            if (!_appearanceDirty && _appearanceReadsRemaining <= 0) return;
            if (_ghosts.IsBuilding) return; // never read our car while the game is busy with someone else's
            _appearanceTimer += Time.unscaledDeltaTime;
            if (_appearanceTimer < 2.0f) return;
            _appearanceTimer = 0f;
            if (!LocalCar.IsDriving) return;

            _appearanceDirty = false;
            if (_appearanceReadsRemaining > 0) _appearanceReadsRemaining--;

            var app = CarAppearance.ReadFromLocal();
            if (app == null) return;
            _cachedAppearanceLiveryHash = app.LiveryHash;
            string hash = app.FullHash();
            if (hash == _lastLocalAppearanceHash && _cachedAppearanceData != null) return;
            _lastLocalAppearanceHash = hash;
            byte[] data = app.Serialize();
            if (data != null && data.Length > 0 && data.Length < 3900)
            {
                _cachedAppearanceData = data;
                if (Session.Players.Count > 1)
                    Transport.SendAppearance(data);
            }

            // Queue chunked custom livery PNG transfer when livery changes or a new player joins
            if (app.LiveryHash != 0 && (app.LiveryHash != _lastSentLiveryHash || _resendLiveryPending) && Session.Players.Count > 1)
                QueueLiverySend(app.LiveryHash);

            // Export & queue full 1:1 ES3 car save blob (runs only after garage exit, never periodically!)
            if (CarSaveSync.ExportLocalCarSave(out byte[] gz, out uint saveHash) && gz != null && gz.Length > 0)
            {
                _cachedCarSaveGzip = gz;
                _cachedCarSaveHash = saveHash;
                if (Session.Players.Count > 1 && (saveHash != _lastSentCarSaveHash || _resendCarSavePending))
                    QueueCarSaveSend(gz, saveHash);
            }
        }

        [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
        private void QueueCarSaveSend(byte[] gz, uint hash)
        {
            if (gz == null || gz.Length == 0 || hash == 0) return;
            _lastSentCarSaveHash = hash;
            _resendCarSavePending = false;
            _outgoingCarSaveGz = gz;
            _outgoingCarSaveHash = hash;
            _outgoingCarSaveNextIdx = 0;
            _outgoingCarSaveTotal = (ushort)((gz.Length + CarSaveChunkSize - 1) / CarSaveChunkSize);
            Session.Log?.LogInfo($"Queued CarSave send: hash={hash:X8} ({gz.Length} bytes, {_outgoingCarSaveTotal} chunks)");
        }

        private void PumpOutgoingCarSaveChunks()
        {
            if (_outgoingCarSaveGz == null || _outgoingCarSaveNextIdx >= _outgoingCarSaveTotal) return;
            const int chunksPerFrame = 6;
            for (int n = 0; n < chunksPerFrame && _outgoingCarSaveNextIdx < _outgoingCarSaveTotal; n++)
            {
                ushort idx = _outgoingCarSaveNextIdx++;
                int offset = idx * CarSaveChunkSize;
                int count = Math.Min(CarSaveChunkSize, _outgoingCarSaveGz.Length - offset);
                uint hash = _outgoingCarSaveHash;
                ushort total = _outgoingCarSaveTotal;
                byte[] src = _outgoingCarSaveGz;
                Transport.SendFeature(FeatureOp.CarSaveChunk, w =>
                {
                    w.Write(hash);
                    w.Write(idx);
                    w.Write(total);
                    w.Write((ushort)count);
                    if (count > 0) w.Write(src, offset, count);
                }, reliable: true);
            }
            if (_outgoingCarSaveNextIdx >= _outgoingCarSaveTotal)
                _outgoingCarSaveGz = null;
        }

        private void PumpOutgoingLiveryChunks()
        {
            if (_outgoingLiveryPng == null || _outgoingLiveryNextIdx >= _outgoingLiveryTotal) return;
            const int chunksPerFrame = 6;
            for (int n = 0; n < chunksPerFrame && _outgoingLiveryNextIdx < _outgoingLiveryTotal; n++)
            {
                ushort idx = _outgoingLiveryNextIdx++;
                int offset = idx * LiveryChunkSize;
                int count = Math.Min(LiveryChunkSize, _outgoingLiveryPng.Length - offset);
                Transport.SendLiveryChunk(_outgoingLiveryHash, idx, _outgoingLiveryTotal, _outgoingLiveryPng, offset, count);
            }
            if (_outgoingLiveryNextIdx >= _outgoingLiveryTotal)
                _outgoingLiveryPng = null;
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
                    if (ghost.Guid == p.Guid && LocalCar.Alive(ghost.Root)) { exists = true; break; }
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
                    // NEVER destroy/rebuild an opponent car during countdown or active racing!
                    if (RaceManager.Phase == RacePhase.Countdown || RaceManager.Phase == RacePhase.Racing)
                        continue;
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
            SecretBoost.Reset();
            PhotoMode.Exit();
            GameModes.StopActiveMode();
            CarExtrasSync.ClearRemote();
            CarSaveSync.PurgeStaleTempKeys();
            ModConfig.Save();
            MapRadar.ClearNativeDots();
        }

        public static Bootstrap Instance => _instance;
        public static GhostManager Ghosts => _instance?._ghosts;
    }
}






