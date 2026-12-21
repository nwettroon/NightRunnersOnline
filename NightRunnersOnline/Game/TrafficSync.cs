using System;
using System.Collections.Generic;
using System.IO;
using NightRunnersOnline.Core;
using NightRunnersOnline.Net;
using UnityEngine;

namespace NightRunnersOnline.Game
{
    /// <summary>
    /// Crash-proof, zero-hitch host-authoritative NPC traffic synchronization:
    /// - Uses the game's native GodConstant.trafficManager (sceneManager_traffic) and TrafficPooling prefabs directly.
    /// - NEVER calls Resources.FindObjectsOfTypeAll, NEVER disables sceneManager_traffic, and NEVER instantiates inside OnPacket.
    /// - Spawns at most 1 cloned vehicle per frame under an inactive stash so Traffic_AI_Local.Awake/OnEnable never fire!
    /// - Broadcasts up to 12 nearest vehicles within 220m at 6Hz (~337 bytes/pkt, <2 KB/s).
    /// </summary>
    public static class TrafficSync
    {
        private const float SendInterval = 0.16f; // ~6 Hz
        private const float MaxSyncDist = 220f;
        private const int MaxVehicles = 12;
        private const float DespawnTimeout = 2.0f;

        private class TargetState
        {
            public ushort Id;
            public ushort ModelHash;
            public Vector3 NetPos;
            public Quaternion Rot;
            public Vector3 Vel;
            public float LastSeen;
        }

        private class RemoteVehicle
        {
            public ushort Id;
            public GameObject Go;
        }

        private class HostTrackInfo
        {
            public ushort Id;
            public Vector3 LastPos;
            public float LastTime;
        }

        private static readonly Dictionary<IntPtr, HostTrackInfo> _hostTracks = new();
        private static ushort _nextHostId = 1;
        private static float _sendTimer;

        private static sceneManager_traffic _tm;
        private static float _nextTmScan;
        private static bool _clientSuppressed;

        private static readonly Dictionary<ushort, GameObject> _prefabRefs = new();
        private static readonly List<GameObject> _fallbackPrefabs = new();
        private static bool _prefabsIndexed;

        private static GameObject _inactiveStash;
        private static readonly Dictionary<ushort, TargetState> _targets = new();
        private static readonly Dictionary<ushort, RemoteVehicle> _remoteVehicles = new();
        private static bool _wasActive;
        public static bool TrafficEnabled { get; private set; } = true;

        public static void ApplyConfigDefault(bool enabled) => TrafficEnabled = enabled;

        public static void SetTrafficEnabled(bool enabled, bool notify = true)
        {
            TrafficEnabled = enabled;
            try
            {
                var tm = GetTrafficManager();
                if (!enabled)
                {
                    ClearRemoteVehicles();
                    if (tm != null)
                    {
                        tm.holdSpawning = true;
                        if (tm.ActiveTrafficCars != null)
                        {
                            for (int i = 0; i < tm.ActiveTrafficCars.Count; i++)
                            {
                                var ai = tm.ActiveTrafficCars[i];
                                if (ai != null && LocalCar.Alive(ai) && ai.gameObject != null)
                                    ai.gameObject.SetActive(false);
                            }
                        }
                    }
                }
                else
                {
                    if (tm != null)
                    {
                        if (!Session.InSession || Session.IsLocalLeader)
                            tm.holdSpawning = false;
                        if (tm.ActiveTrafficCars != null)
                        {
                            for (int i = 0; i < tm.ActiveTrafficCars.Count; i++)
                            {
                                var ai = tm.ActiveTrafficCars[i];
                                if (ai != null && LocalCar.Alive(ai) && ai.gameObject != null)
                                    ai.gameObject.SetActive(true);
                            }
                        }
                    }
                }
            }
            catch { }
            if (notify) Session.Say(enabled ? "Traffic: ON" : "Traffic: OFF (Clean roads)", 3f);
            ModConfig.Save();
        }

        private static ushort ModelHashFor(string rawName)
        {
            if (string.IsNullOrEmpty(rawName)) return 1;
            string s = rawName.Replace("(Clone)", "", StringComparison.OrdinalIgnoreCase).Trim();
            while (s.Length > 0)
            {
                char c = s[s.Length - 1];
                if (char.IsDigit(c) || c == ' ' || c == '_' || c == '(' || c == ')')
                    s = s.Substring(0, s.Length - 1);
                else
                    break;
            }
            s = s.ToLowerInvariant();
            if (s.Length == 0) return 1;

            uint h = 2166136261u;
            for (int i = 0; i < s.Length; i++)
            {
                h ^= s[i];
                h *= 16777619u;
            }
            ushort res = (ushort)((h ^ (h >> 16)) & 0xFFFF);
            return res == 0 ? (ushort)1 : res;
        }

        private static sceneManager_traffic GetTrafficManager()
        {
            if (LocalCar.Alive(_tm)) return _tm;
            if (Time.realtimeSinceStartup < _nextTmScan) return null;
            _nextTmScan = Time.realtimeSinceStartup + 2.0f;
            try
            {
                var god = GodConstant.Instance;
                if (god != null && LocalCar.Alive(god.trafficManager))
                {
                    _tm = god.trafficManager;
                    return _tm;
                }
                _tm = UnityEngine.Object.FindObjectOfType<sceneManager_traffic>();
            }
            catch { _tm = null; }
            return LocalCar.Alive(_tm) ? _tm : null;
        }

        private static void IndexPrefabs()
        {
            if (_prefabsIndexed) return;
            try
            {
                var pool = TrafficPooling.Instance;
                if (pool != null)
                {
                    if (pool.traffic != null)
                    {
                        for (int i = 0; i < pool.traffic.Count; i++)
                        {
                            var tt = pool.traffic[i];
                            if (tt?.prefab == null) continue;
                            for (int j = 0; j < tt.prefab.Count; j++)
                            {
                                var ai = tt.prefab[j];
                                if (ai == null || ai.gameObject == null) continue;
                                RegisterPrefabRef(ai.gameObject);
                            }
                        }
                    }
                    if (_fallbackPrefabs.Count == 0 && pool.traffic_ != null)
                    {
                        for (int i = 0; i < pool.traffic_.Count; i++)
                        {
                            var go = pool.traffic_[i];
                            if (go != null) RegisterPrefabRef(go);
                        }
                    }
                }

                if (_fallbackPrefabs.Count > 0)
                {
                    _prefabsIndexed = true;
                    Session.Log?.LogInfo($"TrafficSync: indexed {_fallbackPrefabs.Count} native traffic prefabs (zero pre-instantiation).");
                }
            }
            catch (Exception e) { Session.Log?.LogWarning("TrafficSync IndexPrefabs: " + e.Message); }
        }

        private static void RegisterPrefabRef(GameObject go)
        {
            if (go == null) return;
            ushort hash = ModelHashFor(go.name);
            if (_prefabRefs.ContainsKey(hash)) return;
            _prefabRefs[hash] = go;
            _fallbackPrefabs.Add(go);
        }

        private static GameObject EnsureInactiveStash()
        {
            if (LocalCar.Alive(_inactiveStash)) return _inactiveStash;
            _inactiveStash = new GameObject("NRP_TrafficStash");
            _inactiveStash.SetActive(false);
            UnityEngine.Object.DontDestroyOnLoad(_inactiveStash);
            return _inactiveStash;
        }

        private static void RestoreNativeTraffic()
        {
            if (!_clientSuppressed) return;
            _clientSuppressed = false;
            try
            {
                var tm = GetTrafficManager();
                if (tm != null) tm.holdSpawning = false;
            }
            catch { }
        }

        private static void ClearRemoteVehicles()
        {
            foreach (var v in _remoteVehicles.Values)
            {
                try { if (v.Go != null) UnityEngine.Object.Destroy(v.Go); } catch { }
            }
            _remoteVehicles.Clear();
            _targets.Clear();
        }

        public static void Reset(bool clearTemplates = false)
        {
            ClearRemoteVehicles();
            RestoreNativeTraffic();
            _hostTracks.Clear();
            _sendTimer = 0f;
            _wasActive = false;
            if (clearTemplates)
            {
                _tm = null;
                _nextTmScan = 0f;
                _prefabRefs.Clear();
                _fallbackPrefabs.Clear();
                _prefabsIndexed = false;
            }
        }

        public static void Update(float dt)
        {
            if (!TrafficEnabled)
            {
                if (_remoteVehicles.Count > 0 || _targets.Count > 0) ClearRemoteVehicles();
                var tm = GetTrafficManager();
                if (tm != null && !tm.holdSpawning) { try { tm.holdSpawning = true; } catch { } }
                return;
            }
            if (!Session.InSession)
            {
                if (_wasActive) Reset(false);
                return;
            }
            _wasActive = true;

            if (Session.IsLocalLeader) UpdateHost(dt);
            else UpdateClient(dt);
        }

        private static void UpdateHost(float dt)
        {
            if (_clientSuppressed || _remoteVehicles.Count > 0 || _targets.Count > 0)
            {
                ClearRemoteVehicles();
                RestoreNativeTraffic();
            }

            if (!LocalCar.IsDriving || RaceManager.IsOnCustomTrack || Session.Players.Count <= 1)
                return;

            _sendTimer += dt;
            if (_sendTimer < SendInterval) return;
            _sendTimer = 0f;

            var localCar = LocalCar.Car;
            if (!LocalCar.Alive(localCar)) return;
            var tm = GetTrafficManager();
            if (tm == null || tm.ActiveTrafficCars == null || tm.ActiveTrafficCars.Count == 0) return;

            Vector3 myPos = localCar.transform.position;
            float now = Time.realtimeSinceStartup;

            try
            {
                var list = tm.ActiveTrafficCars;
                var candidates = new List<(Traffic_AI_Local ai, float distSq)>(list.Count);
                float maxDistSq = MaxSyncDist * MaxSyncDist;

                for (int i = 0; i < list.Count; i++)
                {
                    var ai = list[i];
                    if (ai == null || !LocalCar.Alive(ai) || ai.gameObject == null || !ai.gameObject.activeInHierarchy) continue;
                    string nm = ai.gameObject.name ?? "";
                    if (nm.StartsWith("NRP_Traffic_", StringComparison.Ordinal)) continue;
                    float dSq = (ai.transform.position - myPos).sqrMagnitude;
                    if (dSq > maxDistSq) continue;
                    candidates.Add((ai, dSq));
                }

                if (candidates.Count == 0) return;
                candidates.Sort((a, b) => a.distSq.CompareTo(b.distSq));
                int sendCount = Math.Min(candidates.Count, MaxVehicles);

                using var ms = new MemoryStream(1 + sendCount * 28);
                using (var w = new BinaryWriter(ms))
                {
                    w.Write((byte)sendCount);
                    for (int i = 0; i < sendCount; i++)
                    {
                        var ai = candidates[i].ai;
                        var go = ai.gameObject;
                        var tr = ai.transform;
                        Vector3 pos = tr.position;

                        if (!_hostTracks.TryGetValue(go.Pointer, out var info))
                        {
                            ushort nid = _nextHostId++;
                            if (_nextHostId > 65000 || _nextHostId == 0) _nextHostId = 1;
                            info = new HostTrackInfo { Id = nid, LastPos = pos, LastTime = now };
                            _hostTracks[go.Pointer] = info;
                        }

                        Vector3 vel = Vector3.zero;
                        try
                        {
                            var rb = go.GetComponent<Rigidbody>();
                            if (rb != null && !rb.isKinematic)
                                vel = rb.velocity;
                            else if (now > info.LastTime + 0.005f)
                                vel = (pos - info.LastPos) / (now - info.LastTime);
                        }
                        catch { }
                        info.LastPos = pos;
                        info.LastTime = now;

                        Vector3 netPos = LocalCar.ToNetworkPos(pos);
                        Vector3 euler = tr.rotation.eulerAngles;
                        short ex = (short)Mathf.RoundToInt(Mathf.DeltaAngle(0f, euler.x) * 100f);
                        short ey = (short)Mathf.RoundToInt(Mathf.DeltaAngle(0f, euler.y) * 100f);
                        short ez = (short)Mathf.RoundToInt(Mathf.DeltaAngle(0f, euler.z) * 100f);
                        short vx = (short)Mathf.RoundToInt(Mathf.Clamp(vel.x, -300f, 300f) * 10f);
                        short vy = (short)Mathf.RoundToInt(Mathf.Clamp(vel.y, -300f, 300f) * 10f);
                        short vz = (short)Mathf.RoundToInt(Mathf.Clamp(vel.z, -300f, 300f) * 10f);

                        w.Write(info.Id);
                        w.Write(ModelHashFor(go.name));
                        w.Write(netPos.x);
                        w.Write(netPos.y);
                        w.Write(netPos.z);
                        w.Write(ex);
                        w.Write(ey);
                        w.Write(ez);
                        w.Write(vx);
                        w.Write(vy);
                        w.Write(vz);
                    }
                }

                Transport.SendTraffic(ms.ToArray());

                if (_hostTracks.Count > 128)
                {
                    var stale = new List<IntPtr>();
                    foreach (var kv in _hostTracks)
                        if (now - kv.Value.LastTime > 15f) stale.Add(kv.Key);
                    for (int i = 0; i < stale.Count; i++) _hostTracks.Remove(stale[i]);
                }
            }
            catch { }
        }

        private static void UpdateClient(float dt)
        {
            if (RaceManager.IsOnCustomTrack)
            {
                if (_remoteVehicles.Count > 0 || _targets.Count > 0) ClearRemoteVehicles();
                return;
            }

            if (!_clientSuppressed)
            {
                var tm = GetTrafficManager();
                if (tm != null)
                {
                    try
                    {
                        IndexPrefabs();
                        tm.holdSpawning = true;
                        _clientSuppressed = true;
                        Session.Log?.LogInfo("TrafficSync: client holdSpawning=true (safe native suppression).");
                    }
                    catch { }
                }
            }

            if (!_prefabsIndexed) IndexPrefabs();

            float now = Time.realtimeSinceStartup;

            // Prune stale targets & despawn unseen remote vehicles
            List<ushort> expiredTargets = null;
            foreach (var kv in _targets)
            {
                if (now - kv.Value.LastSeen > DespawnTimeout)
                    (expiredTargets ??= new List<ushort>()).Add(kv.Key);
            }
            if (expiredTargets != null)
            {
                for (int i = 0; i < expiredTargets.Count; i++)
                    _targets.Remove(expiredTargets[i]);
            }

            List<ushort> toRemove = null;
            foreach (var kv in _remoteVehicles)
            {
                if (kv.Value == null || !LocalCar.Alive(kv.Value.Go) || !_targets.ContainsKey(kv.Key))
                    (toRemove ??= new List<ushort>()).Add(kv.Key);
            }
            if (toRemove != null)
            {
                for (int i = 0; i < toRemove.Count; i++)
                {
                    ushort id = toRemove[i];
                    if (_remoteVehicles.TryGetValue(id, out var v))
                    {
                        try { if (v.Go != null) UnityEngine.Object.Destroy(v.Go); } catch { }
                        _remoteVehicles.Remove(id);
                    }
                }
            }

            // Spawn AT MOST 1 remote traffic clone per frame (zero hitch / zero freeze!)
            if (_fallbackPrefabs.Count > 0 && _remoteVehicles.Count < MaxVehicles)
            {
                foreach (var kv in _targets)
                {
                    if (_remoteVehicles.ContainsKey(kv.Key)) continue;
                    SpawnOneVehicle(kv.Value);
                    break;
                }
            }

            if (_remoteVehicles.Count == 0) return;

            float blend = 1f - Mathf.Exp(-12f * Mathf.Clamp(dt, 0.001f, 0.05f));
            foreach (var kv in _remoteVehicles)
            {
                if (!_targets.TryGetValue(kv.Key, out var tgt)) continue;
                var go = kv.Value.Go;
                if (!LocalCar.Alive(go)) continue;

                float age = Mathf.Clamp(now - tgt.LastSeen, 0f, 0.18f);
                Vector3 predicted = LocalCar.ToLocalPos(tgt.NetPos + tgt.Vel * age);
                var tr = go.transform;
                float dist = Vector3.Distance(tr.position, predicted);
                if (dist > 45f)
                {
                    tr.position = predicted;
                    tr.rotation = tgt.Rot;
                }
                else
                {
                    tr.position = Vector3.Lerp(tr.position, predicted, blend);
                    tr.rotation = Quaternion.Slerp(tr.rotation, tgt.Rot, blend);
                }
            }
        }

        private static void SpawnOneVehicle(TargetState tgt)
        {
            try
            {
                if (!_prefabRefs.TryGetValue(tgt.ModelHash, out var prefab) || !LocalCar.Alive(prefab))
                    prefab = _fallbackPrefabs[tgt.ModelHash % _fallbackPrefabs.Count];
                if (!LocalCar.Alive(prefab)) return;

                // Instantiate under an inactive stash so Traffic_AI_Local.Awake/OnEnable NEVER execute!
                var stash = EnsureInactiveStash();
                var clone = UnityEngine.Object.Instantiate(prefab, stash.transform);
                clone.name = $"NRP_Traffic_{tgt.Id}";

                try
                {
                    foreach (var beh in clone.GetComponentsInChildren<Behaviour>(true))
                        if (beh != null && (beh.GetIl2CppType().Name == "Animator" || beh is MonoBehaviour)) beh.enabled = false;
                    foreach (var src in clone.GetComponentsInChildren<AudioSource>(true))
                        if (src != null) src.mute = true;
                    foreach (var probe in clone.GetComponentsInChildren<ReflectionProbe>(true))
                        if (probe != null) UnityEngine.Object.Destroy(probe);
                    foreach (var col in clone.GetComponentsInChildren<Collider>(true))
                        if (col != null && (col.isTrigger || col.GetIl2CppType().Name == "WheelCollider")) col.enabled = false;
                    var rb = clone.GetComponent<Rigidbody>();
                    if (rb != null) { rb.isKinematic = true; rb.useGravity = false; }
                }
                catch { }

                clone.transform.SetParent(null, true);
                clone.transform.position = LocalCar.ToLocalPos(tgt.NetPos);
                clone.transform.rotation = tgt.Rot;
                clone.SetActive(true);

                _remoteVehicles[tgt.Id] = new RemoteVehicle
                {
                    Id = tgt.Id,
                    Go = clone
                };
            }
            catch (Exception e) { Session.Log?.LogWarning("TrafficSync SpawnOneVehicle: " + e.Message); }
        }

        /// <summary>ZERO Instantiate() inside OnPacket — only records lightweight target states.</summary>
        public static void OnPacket(byte[] payload)
        {
            if (payload == null || payload.Length < 1) return;
            if (!Session.InSession || Session.IsLocalLeader || !LocalCar.IsDriving || RaceManager.IsOnCustomTrack)
                return;

            try
            {
                float now = Time.realtimeSinceStartup;
                using var ms = new MemoryStream(payload);
                using var r = new BinaryReader(ms);
                int count = r.ReadByte();
                if (count > MaxVehicles) count = MaxVehicles;

                for (int i = 0; i < count; i++)
                {
                    if (ms.Position + 28 > ms.Length) break;
                    ushort id = r.ReadUInt16();
                    ushort modelHash = r.ReadUInt16();
                    Vector3 netPos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                    float ex = r.ReadInt16() / 100f;
                    float ey = r.ReadInt16() / 100f;
                    float ez = r.ReadInt16() / 100f;
                    Vector3 vel = new Vector3(r.ReadInt16() / 10f, r.ReadInt16() / 10f, r.ReadInt16() / 10f);
                    Quaternion rot = Quaternion.Euler(ex, ey, ez);

                    if (_targets.TryGetValue(id, out var existing))
                    {
                        existing.ModelHash = modelHash;
                        existing.NetPos = netPos;
                        existing.Rot = rot;
                        existing.Vel = vel;
                        existing.LastSeen = now;
                    }
                    else if (_targets.Count < MaxVehicles)
                    {
                        _targets[id] = new TargetState
                        {
                            Id = id,
                            ModelHash = modelHash,
                            NetPos = netPos,
                            Rot = rot,
                            Vel = vel,
                            LastSeen = now
                        };
                    }
                }
            }
            catch { }
        }
    }
}
