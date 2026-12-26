using System;
using System.Collections.Generic;
using System.IO;
using NightRunnersOnline.Core;
using NightRunnersOnline.Net;
using UnityEngine;

namespace NightRunnersOnline.Game
{
    /// <summary>
    /// Builds and animates remote player cars with:
    /// - Real car model + body kits + paint colors + rims + underglow neon
    /// - Solid chassis BoxCollider with low-friction physics material (no ghost pass-through!)
    /// - Smooth 30Hz sequence-ordered dead reckoning + wheel spin
    /// </summary>
    public class GhostManager : IDisposable
    {
        private readonly Dictionary<string, GhostCar> _ghosts = new();
        private readonly Dictionary<string, GameObject> _templates = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, GameObject> _customBuilt = new(); // playerGuid -> built custom car
        private readonly Dictionary<string, CarAppearance> _appearances = new();
        private readonly Dictionary<uint, Texture2D> _liveryCache = new();
        private readonly Dictionary<string, LiveryAssembly> _liveryBuffers = new();
        private readonly Dictionary<string, CarSaveBlob> _carSaves = new();
        private readonly Dictionary<string, CarSaveAssembly> _carSaveBuffers = new();
        private readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);

        private class LiveryAssembly
        {
            public uint Hash;
            public ushort TotalChunks;
            public int Received;
            public byte[][] Chunks;
        }

        private class CarSaveAssembly
        {
            public uint Hash;
            public ushort TotalChunks;
            public int Received;
            public byte[][] Chunks;
        }
        private class FailInfo { public int Count; public float RetryAt; }
        private readonly Dictionary<string, FailInfo> _failedCustom = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, float> _waitingSince = new();
        private const int MaxBuildTries = 3;
        private const float BuildTimeout = 25f;     // seconds without any result
        private const float SettleTime = 0.35f;     // let the new car's own scripts run once before freezing it
        private const float UnknownStateWait = 6f;  // used only when the game's build state cannot be read
        private SpawnJob _draining;                 // cancelled build the game is still working on
        private float _drainUntil;
        private RCC_CarControllerV3 _drainPlayerCar;
        private readonly Queue<SpawnJob> _spawnQueue = new();
        private readonly HashSet<string> _queuedKeys = new(StringComparer.OrdinalIgnoreCase);

        private Font _font;
        private SpawnJob _activeJob;
        private float _activeStartedAt;
        private IntPtr _lastBuiltPtr = IntPtr.Zero;
        private GameObject _spawnAnchor;
        private GameObject _owHolder;
        private List<string> _activeInjectedKeys;
        private GodConstant.OwnedCar_SaveElement _activeOwnedElem;
        private int _savedParentSaveId = -1;
        private int _savedGodSaveId = -1;
        private RCC_CarControllerV3 _savedPlayerCar;
        private RCC_CarControllerV3 _savedActiveVehicle;
        private bool _hasOwnedBackup;
        private PhysicMaterial _bodyPhysMat;
        private Texture2D _smokeTex;
        private Material _smokeMat;
        private AudioClip _cachedSkidClip;

        private enum JobStage
        {
            None,
            LoadingAssets,
            SpawningCar,
            SpawningOwnedCar
        }

        private class SpawnJob
        {
            public string CacheKey;      // model name OR "p:{guid}:{partsHash}" OR "save:{guid}:{hash}"
            public string PlayerGuid;    // non-null when building a player's customized car
            public string ModelKey;
            public CarAppearance Appearance;
            public CarSaveBlob SaveBlob;
            public JobStage Stage;
            public car_carOrigin Origin;
            public car_carOrigin.ModelType ModelType;
            public Il2CppSystem.Collections.IEnumerator Routine;
            public GameObject Result;
            public float ResultAt;
            public float DoneAt;
        }

        /// <summary>True while the game is building another player's car (or finishing a cancelled one).</summary>
        public bool IsBuilding => _activeJob != null || _draining != null;

        private bool IsFailed(string key)
            => _failedCustom.TryGetValue(key, out var f) && (f.Count >= MaxBuildTries || Time.realtimeSinceStartup < f.RetryAt);

        private void MarkFailed(string key)
        {
            if (!_failedCustom.TryGetValue(key, out var f)) _failedCustom[key] = f = new FailInfo();
            f.Count++;
            f.RetryAt = Time.realtimeSinceStartup + 12f * f.Count;
            Session.Log?.LogWarning($"Car build failed ({f.Count}/{MaxBuildTries}): {key}");
        }

        private bool IsPending(string guid)
        {
            if (_activeJob != null && _activeJob.PlayerGuid == guid) return true;
            foreach (var j in _spawnQueue) if (j.PlayerGuid == guid) return true;
            return false;
        }

        /// <summary>
        /// Reads the hidden state of the game's own build routine: true = finished, false = still working, null = unknown.
        /// (A C# iterator keeps -1 there between frames only after its last step.)
        /// </summary>
        private static unsafe bool? IsRoutineFinished(Il2CppSystem.Collections.IEnumerator routine)
        {
            try
            {
                if (routine == null) return null;
                IntPtr obj = routine.Pointer;
                if (obj == IntPtr.Zero) return null;
                IntPtr klass = Il2CppInterop.Runtime.IL2CPP.il2cpp_object_get_class(obj);
                IntPtr field = Il2CppInterop.Runtime.IL2CPP.GetIl2CppField(klass, "<>1__state");
                if (field == IntPtr.Zero) return null;
                int state = *(int*)(obj + (int)Il2CppInterop.Runtime.IL2CPP.il2cpp_field_get_offset(field));
                return state < 0;
            }
            catch { return null; }
        }

        private static GameObject ReadResult(CarParent parent, SpawnJob job)
        {
            GameObject go = null;
            try
            {
                if (job.Stage == JobStage.SpawningOwnedCar) go = parent.OwnedCarSpawn_result;
                else if (job.Appearance != null) go = parent.ShopCarSpawn_result ?? parent.playerOWSpawn_result;
                else go = parent.StockCarSpawn_result;
                if (go == null || !LocalCar.Alive(go)) return null;
                // Our cars are built far below the map. Anything else is a car the game made for itself.
                if (go.transform.position.y > -300f) return null;
            }
            catch { return null; }
            return go;
        }

        private static void ClearResults(CarParent parent)
        {
            try
            {
                parent.OwnedCarSpawn_result = null;
                parent.playerOWSpawn_result = null;
                parent.ShopCarSpawn_result = null;
                parent.StockCarSpawn_result = null;
            }
            catch { }
        }

        private static bool IsExpectedModel(SpawnJob job, GameObject built)
        {
            try
            {
                var origin = built.GetComponent<CarLocalCustom>()?.carOrigin;
                if (origin == null || origin.modelType == car_carOrigin.ModelType.null_type) return true;
                if (job.SaveBlob != null) return (int)origin.modelType == job.SaveBlob.ModelType;
                return !CarCatalog.TryGetModelType(job.ModelKey, out var want) || origin.modelType == want;
            }
            catch { return true; }
        }

        private void DestroyHolder()
        {
            if (_owHolder == null) return;
            try { UnityEngine.Object.Destroy(_owHolder); } catch { }
            _owHolder = null;
        }

        /// <summary>Stops waiting for a build. Whatever the game still delivers for it is thrown away, never given to another player.</summary>
        private void CancelActive(CarParent parent)
        {
            var job = _activeJob;
            if (job == null) return;
            _activeJob = null;
            bool wasOwned = job.Stage == JobStage.SpawningOwnedCar;
            if (IsRoutineFinished(job.Routine) != true)
            {
                _draining = job;
                _drainUntil = Time.realtimeSinceStartup + 30f;
                _drainPlayerCar = _savedPlayerCar ?? LocalCar.Car;
            }
            else if (LocalCar.Alive(job.Result))
            {
                try { UnityEngine.Object.Destroy(job.Result); } catch { }
            }
            DestroyHolder();
            if (wasOwned || _hasOwnedBackup) FinishOwnedSpawnCleanup(GodConstant.Instance, parent);
            else RestoreActivePlayerVehicle();
        }

        /// <summary>Runs every frame, also outside a session, until a cancelled build is really over.</summary>
        public void DrainTick()
        {
            if (_draining == null) return;
            var god = GodConstant.Instance;
            var parent = god != null ? god.carParent : null;
            bool over = parent == null || Time.realtimeSinceStartup > _drainUntil || IsRoutineFinished(_draining.Routine) == true;
            if (!over) return;
            var late = parent != null ? ReadResult(parent, _draining) : null;
            if (late != null)
            {
                try
                {
                    var rcc = late.GetComponent<RCC_CarControllerV3>();
                    if (rcc != null && god.playerCar != null && god.playerCar.Pointer == rcc.Pointer && LocalCar.Alive(_drainPlayerCar))
                        god.playerCar = _drainPlayerCar;
                    UnityEngine.Object.Destroy(late);
                }
                catch { }
                ClearResults(parent);
            }
            _draining = null;
            _drainPlayerCar = null;
            LocalCar.BuildGuardCar = null;
            RestoreActivePlayerVehicle();
        }

        /// <summary>Drops prepared cars of this player that are no longer shown, so memory does not grow during long sessions.</summary>
        private void PruneTemplates(string guid, string keepA, string keepB)
        {
            List<string> old = null;
            foreach (var key in _customBuilt.Keys)
            {
                if (key == keepA || key == keepB) continue;
                if (key.StartsWith($"save:{guid}:", StringComparison.Ordinal) || key.StartsWith($"p:{guid}:", StringComparison.Ordinal))
                    (old ??= new List<string>()).Add(key);
            }
            if (old == null) return;
            foreach (var key in old)
            {
                try { if (LocalCar.Alive(_customBuilt[key])) UnityEngine.Object.Destroy(_customBuilt[key]); } catch { }
                _customBuilt.Remove(key);
            }
            Session.Log?.LogInfo($"Removed {old.Count} old prepared car(s) of {guid}");
        }

        /// <summary>A player left: remove the car and everything prepared for it (the small data stays in case they return).</summary>
        public void ReleasePlayer(string guid)
        {
            Despawn(guid);
            PruneTemplates(guid, null, null);
            _waitingSince.Remove(guid);
            if (_activeJob != null && _activeJob.PlayerGuid == guid) CancelActive(GodConstant.Instance?.carParent);
            if (_spawnQueue.Count > 0)
            {
                var keep = new List<SpawnJob>();
                foreach (var j in _spawnQueue)
                {
                    if (j.PlayerGuid == guid) _queuedKeys.Remove(j.CacheKey);
                    else keep.Add(j);
                }
                _spawnQueue.Clear();
                foreach (var j in keep) _spawnQueue.Enqueue(j);
            }
        }

        /// <summary>The session ended: forget every player's data.</summary>
        public void ForgetAll()
        {
            Clear();
            CancelActive(GodConstant.Instance?.carParent);
            _spawnQueue.Clear();
            _queuedKeys.Clear();
            foreach (var go in _customBuilt.Values) { try { if (LocalCar.Alive(go)) UnityEngine.Object.Destroy(go); } catch { } }
            _customBuilt.Clear();
            _appearances.Clear();
            _carSaves.Clear();
            _carSaveBuffers.Clear();
            _liveryBuffers.Clear();
            foreach (var tex in _liveryCache.Values) { try { if (LocalCar.Alive(tex)) UnityEngine.Object.Destroy(tex); } catch { } }
            _liveryCache.Clear();
            _failedCustom.Clear();
            _waitingSince.Clear();
        }

        public int Count => _ghosts.Count;
        public IEnumerable<GhostCar> All => _ghosts.Values;

        public void GrantCollisionGrace(float seconds = 2.0f)
        {
            float until = Time.realtimeSinceStartup + seconds;
            foreach (var g in _ghosts.Values)
            {
                g.CollisionGraceUntil = Math.Max(g.CollisionGraceUntil, until);
                if (g.BodyCollider != null) g.BodyCollider.enabled = false;
            }
        }

        public void OnAppearance(string guid, byte[] payload)
        {
            var app = CarAppearance.Deserialize(payload);
            if (app == null) return;
            _appearances[guid] = app;
            Session.Log?.LogInfo(
                $"Car appearance v4 from {guid}: {app.ModelName} ext={app.ExtSaveParts.Count} whl={app.WhlSaveParts.Count} " +
                $"int={app.IntSaveParts.Count} eng={app.EngSaveParts.Count} sub={app.SubParts.Count} liv={app.LiveryHash:X8} paint={app.MainPaint.ShortKey()}");

            Texture2D liv = (app.LiveryHash != 0 && _liveryCache.TryGetValue(app.LiveryHash, out var cachedLiv)) ? cachedLiv : null;

            // Update existing ghost paint/neon/tint/calipers/plate/subparts/livery immediately if already spawned
            if (_ghosts.TryGetValue(guid, out var ghost) && ghost.Root != null)
            {
                if (ghost.SaveHash != 0)
                {
                    if (SameModel(ghost.Source, app)) CarAppearance.CorrectPaint(ghost.Root, app);
                    if (liv != null) CarAppearance.ApplyLiveryOnly(ghost.Root, liv);
                }
                else
                {
                    if (SameModel(ghost.Source, app)) CarAppearance.ApplyPaintAndNeon(ghost.Root, app, liv);
                    string partsHash = app.PartsHash();
                    if (ghost.PartsHash == partsHash)
                    {
                        ghost.FullAppearanceHash = app.FullHash();
                    }
                    else
                    {
                        QueueCustomBuild(guid, app);
                    }
                }
            }
            else if (!_carSaves.ContainsKey(guid))
            {
                QueueCustomBuild(guid, app);
            }
        }

        private static bool SameModel(string source, CarAppearance app)
            => source != null && app != null && string.Equals(source, CarCatalog.Resolve(app.ModelName), StringComparison.OrdinalIgnoreCase);

        /// <summary>PNG size from its header, so a tiny file cannot unpack into a gigantic picture.</summary>
        private static bool IsReasonablePng(byte[] png)
        {
            if (png.Length < 33 || png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47) return false;
            int w = (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19];
            int h = (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23];
            return w > 0 && h > 0 && w <= 2048 && h <= 2048;
        }

        private static void DropOtherBuffers<T>(Dictionary<string, T> buffers, string guid)
        {
            foreach (var k in new List<string>(buffers.Keys))
                if (k.StartsWith(guid + ":", StringComparison.Ordinal)) buffers.Remove(k);
        }

        public void OnLiveryChunk(string guid, uint hash, ushort idx, ushort total, byte[] chunk)
        {
            if (hash == 0 || total == 0 || total > 512 || idx >= total || chunk == null) return;
            if (_liveryCache.TryGetValue(hash, out var already) && LocalCar.Alive(already))
            {
                ApplyLiveryToPlayer(guid, hash, already);
                return;
            }

            string key = $"{guid}:{hash:X8}";
            if (!_liveryBuffers.TryGetValue(key, out var asm) || asm.TotalChunks != total)
            {
                DropOtherBuffers(_liveryBuffers, guid);
                asm = new LiveryAssembly { Hash = hash, TotalChunks = total, Chunks = new byte[total][] };
                _liveryBuffers[key] = asm;
            }
            if (asm.Chunks[idx] != null) return;
            asm.Chunks[idx] = chunk;
            asm.Received++;
            if (asm.Received < asm.TotalChunks) return;

            _liveryBuffers.Remove(key);
            try
            {
                int totalLen = 0;
                for (int i = 0; i < asm.TotalChunks; i++) totalLen += asm.Chunks[i]?.Length ?? 0;
                if (totalLen <= 0 || totalLen > 450 * 1024) return;
                byte[] full = new byte[totalLen];
                int pos = 0;
                for (int i = 0; i < asm.TotalChunks; i++)
                {
                    var part = asm.Chunks[i];
                    if (part == null || part.Length == 0) continue;
                    Buffer.BlockCopy(part, 0, full, pos, part.Length);
                    pos += part.Length;
                }

                if (!IsReasonablePng(full)) { Session.Log?.LogWarning("Livery refused: not a normal picture."); return; }
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                tex.name = $"NRP_Livery_{hash:X8}";
                if (ImageConversion.LoadImage(tex, new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<byte>(full)))
                {
                    UnityEngine.Object.DontDestroyOnLoad(tex);
                    _liveryCache[hash] = tex;
                    Session.Log?.LogInfo($"Livery received & decoded from {guid}: hash={hash:X8} ({totalLen} bytes, {tex.width}x{tex.height})");
                    ApplyLiveryToPlayer(guid, hash, tex);
                }
                else
                {
                    UnityEngine.Object.Destroy(tex);
                }
            }
            catch (Exception e) { Session.Log?.LogWarning("OnLiveryChunk decode: " + e.Message); }
        }

        public void OnCarSaveChunk(string guid, byte[] payload)
        {
            if (string.IsNullOrEmpty(guid) || payload == null || payload.Length < 10) return;
            try
            {
                using var ms = new MemoryStream(payload);
                using var r = new BinaryReader(ms);
                uint hash = r.ReadUInt32();
                ushort idx = r.ReadUInt16();
                ushort total = r.ReadUInt16();
                ushort count = r.ReadUInt16();
                if (hash == 0 || total == 0 || total > 256 || idx >= total || count > 2048 || payload.Length < 10 + count)
                    return;

                string bufKey = $"{guid}:{hash:X8}";
                if (!_carSaveBuffers.TryGetValue(bufKey, out var asm) || asm.TotalChunks != total)
                {
                    DropOtherBuffers(_carSaveBuffers, guid);
                    asm = new CarSaveAssembly { Hash = hash, TotalChunks = total, Chunks = new byte[total][] };
                    _carSaveBuffers[bufKey] = asm;
                }
                if (asm.Chunks[idx] != null) return;
                asm.Chunks[idx] = r.ReadBytes(count);
                asm.Received++;
                if (asm.Received < asm.TotalChunks) return;

                _carSaveBuffers.Remove(bufKey);
                int totalLen = 0;
                for (int i = 0; i < asm.TotalChunks; i++) totalLen += asm.Chunks[i]?.Length ?? 0;
                if (totalLen <= 0 || totalLen > 120 * 1024) return;
                byte[] full = new byte[totalLen];
                int pos = 0;
                for (int i = 0; i < asm.TotalChunks; i++)
                {
                    var part = asm.Chunks[i];
                    if (part == null || part.Length == 0) continue;
                    Buffer.BlockCopy(part, 0, full, pos, part.Length);
                    pos += part.Length;
                }

                var blob = CarSaveSync.DeserializeBlob(full);
                if (blob == null) return;
                blob.Hash = hash;
                _carSaves[guid] = blob;
                Session.Log?.LogInfo($"CarSave received from {guid}: hash={hash:X8} model={blob.ModelType} keys={blob.Entries.Count} gz={totalLen}B");
                QueueSaveBuild(guid, blob);
            }
            catch (Exception e) { Session.Log?.LogWarning("OnCarSaveChunk: " + e.Message); }
        }

        private void QueueSaveBuild(string guid, CarSaveBlob blob)
        {
            if (blob == null || blob.Hash == 0) return;
            string jobKey = $"save:{guid}:{blob.Hash:X8}";
            if (IsFailed(jobKey) || _activeJob?.CacheKey == jobKey) return;
            if (_customBuilt.TryGetValue(jobKey, out var existing) && LocalCar.Alive(existing)) return;
            if (!_queuedKeys.Add(jobKey)) return;
            _spawnQueue.Enqueue(new SpawnJob
            {
                CacheKey = jobKey,
                PlayerGuid = guid,
                ModelKey = ((car_carOrigin.ModelType)blob.ModelType).ToString(),
                SaveBlob = blob
            });
        }

        private void ApplyLiveryToPlayer(string guid, uint hash, Texture2D tex)
        {
            if (!_appearances.TryGetValue(guid, out var app) || app == null || app.LiveryHash != hash) return;
            if (_ghosts.TryGetValue(guid, out var ghost) && LocalCar.Alive(ghost.Root))
            {
                if (ghost.SaveHash != 0) CarAppearance.ApplyLiveryOnly(ghost.Root, tex);
                else CarAppearance.ApplyPaintAndNeon(ghost.Root, app, tex);
            }
            if (_carSaves.TryGetValue(guid, out var sb) && sb != null)
            {
                string sk = $"save:{guid}:{sb.Hash:X8}";
                if (_customBuilt.TryGetValue(sk, out var savedGo) && LocalCar.Alive(savedGo))
                    CarAppearance.ApplyLiveryOnly(savedGo, tex);
            }
            string jobKey = $"p:{guid}:{app.PartsHash()}";
            if (_customBuilt.TryGetValue(jobKey, out var built) && LocalCar.Alive(built))
                CarAppearance.ApplyPaintAndNeon(built, app, tex);
        }

        private void QueueCustomBuild(string guid, CarAppearance app)
        {
            string modelKey = CarCatalog.Resolve(app.ModelName);
            if (string.IsNullOrEmpty(modelKey)) return;
            string jobKey = $"p:{guid}:{app.PartsHash()}";
            if (IsFailed(jobKey) || _activeJob?.CacheKey == jobKey) return;
            if (_customBuilt.TryGetValue(jobKey, out var existing) && LocalCar.Alive(existing)) return;
            if (!_queuedKeys.Add(jobKey)) return;
            _spawnQueue.Enqueue(new SpawnJob
            {
                CacheKey = jobKey,
                PlayerGuid = guid,
                ModelKey = modelKey,
                Appearance = app
            });
        }

        public void Spawn(string guid, string name, string carName = null)
        {
            if (_ghosts.TryGetValue(guid, out var existing))
            {
                if (LocalCar.Alive(existing?.Root)) return;
                _ghosts.Remove(guid);
            }
            var local = LocalCar.Car;
            if (!LocalCar.Alive(local)) return;

            _appearances.TryGetValue(guid, out var app);
            string resolvedKey = CarCatalog.Resolve(app != null && !string.IsNullOrEmpty(app.ModelName) ? app.ModelName : carName);

            GameObject source = null;
            string actualSource = null;
            string actualPartsHash = null;
            uint actualSaveHash = 0;

            // 0. HIGHEST PRIORITY: 1:1 exact ES3 car save clone built by CarParent.OwnedCarSpawn!
            if (_carSaves.TryGetValue(guid, out var saveBlob) && saveBlob != null)
            {
                string saveKey = $"save:{guid}:{saveBlob.Hash:X8}";
                if (_customBuilt.TryGetValue(saveKey, out var savedGo) && LocalCar.Alive(savedGo))
                {
                    source = savedGo;
                    actualSource = resolvedKey;
                    actualSaveHash = saveBlob.Hash;
                    actualPartsHash = $"save:{saveBlob.Hash:X8}";
                }
                else
                {
                    QueueSaveBuild(guid, saveBlob);
                }
            }

            // 1. Prefer player's customized car via ShopCarSpawn while OwnedCarSpawn builds (or as fallback)
            if (source == null && app != null)
            {
                string jobKey = $"p:{guid}:{app.PartsHash()}";
                if (_customBuilt.TryGetValue(jobKey, out var customGo) && LocalCar.Alive(customGo))
                {
                    source = customGo;
                    actualSource = resolvedKey;
                    actualPartsHash = app.PartsHash();
                }
                else if (actualSaveHash == 0 && (!_carSaves.ContainsKey(guid) || IsFailed($"save:{guid}:{_carSaves[guid].Hash:X8}")))
                {
                    QueueCustomBuild(guid, app);
                }
            }

            // 2. A plain car of the RIGHT model while the exact one is still being prepared
            if (source == null)
            {
                if (HasPrefab(resolvedKey)) source = TryPrefab(resolvedKey);
                else
                {
                    if (!_waitingSince.TryGetValue(guid, out float since)) _waitingSince[guid] = since = Time.realtimeSinceStartup;
                    if (!IsPending(guid) || Time.realtimeSinceStartup - since > 8f) source = TryPrefab(resolvedKey);
                }
                if (source != null) actualSource = resolvedKey;
            }

            // 3. Never show our own car in someone else's place: wait until their car is ready.
            //    Only when the game cannot build that model at all do we use ours, so they are not invisible in a race.
            if (source == null)
            {
                bool hopeless = resolvedKey == null || _failed.Contains(resolvedKey);
                if (!hopeless || IsPending(guid)) return;
                source = local.gameObject;
                Session.Log.LogWarning($"No car could be built for {name} ({carName}); using a stand-in.");
            }
            _waitingSince.Remove(guid);

            GameObject clone;
            try
            {
                clone = UnityEngine.Object.Instantiate(source);
                clone.SetActive(true);
                clone.name = "NRP_" + name;
                clone.transform.SetParent(null, true);
            }
            catch (Exception e) { Session.Log.LogError("spawn ghost: " + e); return; }

            var ghost = new GhostCar
            {
                Guid = guid,
                Name = name,
                Root = clone,
                Source = actualSource,
                PartsHash = actualPartsHash,
                SaveHash = actualSaveHash,
                FullAppearanceHash = app?.FullHash(),
                FailedSource = (resolvedKey != null && _failed.Contains(resolvedKey)) ? resolvedKey : null,
                LastPacket = Time.realtimeSinceStartup,
                CollisionGraceUntil = Time.realtimeSinceStartup + 2.0f
            };

            StripAndSetupGhost(clone, ghost, guid, name);
            if (app != null)
            {
                Texture2D liv = (app.LiveryHash != 0 && _liveryCache.TryGetValue(app.LiveryHash, out var cachedLiv)) ? cachedLiv : null;
                if (actualSaveHash != 0)
                {
                    if (SameModel(actualSource, app)) CarAppearance.CorrectPaint(clone, app);
                    if (liv != null) CarAppearance.ApplyLiveryOnly(clone, liv);
                }
                else if (SameModel(actualSource, app))
                {
                    CarAppearance.ApplyPaintAndNeon(clone, app, liv);
                }
            }

            ghost.TargetPosition = LocalCar.ToNetworkPos(clone.transform.position);
            ghost.TargetRotation = clone.transform.rotation;
            if (Session.States.TryGetValue(guid, out var first) && first != null)
            {
                ghost.TargetPosition = first.Position;
                ghost.TargetRotation = first.Rotation;
                ghost.Velocity = first.Velocity;
                ghost.SmoothVelocity = first.Velocity;
                if (first.Time > 0) ghost.LastPacket = first.Time;
                if (ghost.Plate != null && !string.IsNullOrEmpty(first.CarName))
                {
                    try { ghost.Plate.text = ghost.Name + "\n" + CarCatalog.DisplayName(first.CarName); } catch { }
                }
            }
            try
            {
                clone.transform.position = LocalCar.ToLocalPos(ghost.TargetPosition);
                clone.transform.rotation = ghost.TargetRotation;
            }
            catch { }
            ghost.Blend = 1f;
            ghost.RenderNetPos = ghost.TargetPosition;
            ghost.RenderRot = ghost.TargetRotation;
            ghost.RenderInit = true;
            ghost.Snapshots.Clear();
            ghost.Snapshots.Add(new GhostCar.StateSnap
            {
                Time = Time.realtimeSinceStartup,
                Pos = ghost.TargetPosition,
                Rot = ghost.TargetRotation,
                Vel = ghost.Velocity
            });
            _ghosts[guid] = ghost;
            PruneTemplates(guid,
                saveBlob != null ? $"save:{guid}:{saveBlob.Hash:X8}" : null,
                app != null ? $"p:{guid}:{app.PartsHash()}" : null);
            Session.Log.LogInfo($"Spawned {name} (model={ghost.Source ?? "fallback"}, ownedSave={actualSaveHash != 0}, custom={actualPartsHash != null}, total {_ghosts.Count})");

            RestoreActivePlayerVehicle();
        }

        private void StripAndSetupGhost(GameObject clone, GhostCar ghost, string guid, string name)
        {
            try
            {
                foreach (var behaviour in clone.GetComponentsInChildren<Behaviour>(true))
                {
                    if (behaviour == null) continue;
                    behaviour.enabled = false;
                }
                foreach (var cam in clone.GetComponentsInChildren<Camera>(true)) cam.enabled = false;
                foreach (var listener in clone.GetComponentsInChildren<AudioListener>(true)) listener.enabled = false;
                foreach (var src in clone.GetComponentsInChildren<AudioSource>(true)) src.mute = true;
                // Disable all original wheel/mesh/trigger colliders (we add one clean solid chassis collider below!)
                foreach (var col in clone.GetComponentsInChildren<Collider>(true)) col.enabled = false;

                // Disable LOD culling & dynamic occlusion culling so remote cars NEVER blink out at high speed or distance!
                DisableCullingOnGhost(clone);

                // Collect headlights, pop-up joints, and brake light meshes so remote lights sync 1:1!
                try
                {
                    var allLights = clone.GetComponentsInChildren<Light>(true);
                    if (allLights != null)
                    {
                        for (int i = 0; i < allLights.Length; i++)
                        {
                            var lt = allLights[i];
                            if (lt == null) continue;
                            string ln = (lt.gameObject.name ?? "").ToLowerInvariant();
                            Vector3 lp = clone.transform.InverseTransformPoint(lt.transform.position);
                            bool isFront = lp.z > 0.2f || ln.Contains("head") || ln.Contains("low") || ln.Contains("high") || ln.Contains("beam") || ln.Contains("fog");
                            if (isFront && !ln.Contains("neon") && !ln.Contains("under") && !ln.Contains("flare") && !ln.Contains("corona") && !ln.Contains("halo"))
                            {
                                lt.enabled = false;
                                lt.intensity = Mathf.Min(lt.intensity, 2.2f);
                                lt.range = Mathf.Min(lt.range, 32f);
                                lt.shadows = LightShadows.None;
                                ghost.HeadLights.Add(lt);
                            }
                        }
                    }

                    // Kill oversized additive billboard LensFlares / coronas / halos on remote cars!
                    try
                    {
                        var lensFlares = clone.GetComponentsInChildren<LensFlare>(true);
                        if (lensFlares != null)
                        {
                            for (int i = 0; i < lensFlares.Length; i++)
                                if (lensFlares[i] != null) lensFlares[i].enabled = false;
                        }
                        var allTrs = clone.GetComponentsInChildren<Transform>(true);
                        if (allTrs != null)
                        {
                            for (int i = 0; i < allTrs.Length; i++)
                            {
                                var tr = allTrs[i];
                                if (tr == null || tr.gameObject == null) continue;
                                string tn = (tr.gameObject.name ?? "").ToLowerInvariant();
                                if (tn.Contains("flare") || tn.Contains("corona") || tn.Contains("halo"))
                                    tr.gameObject.SetActive(false);
                            }
                        }
                    }
                    catch { }

                    var custom = clone.GetComponent<CarLocalCustom>();
                    ghost.CachedCustom = custom;
                    if (custom != null)
                    {
                        ghost.HasPopUps = custom.car_hasPopUps;
                        ghost.HeadlightJoint = custom.HeadlightJoint != null
                            ? custom.HeadlightJoint.transform
                            : (custom.hingeHeadlight != null ? custom.hingeHeadlight.hingeTransform : null);
                        ghost.HeadlightClosedRot = custom.headlight_closedRotation;
                        ghost.HeadlightOpenRot = custom.headlight_openRotation;
                    }

                    var parts = clone.GetComponentsInChildren<CarPart>(true);
                    if (parts != null)
                    {
                        for (int i = 0; i < parts.Length; i++)
                        {
                            var p = parts[i];
                            if (p == null) continue;
                            if (p.headlightMesh != null)
                                for (int j = 0; j < p.headlightMesh.Count; j++)
                                    if (p.headlightMesh[j] != null) ghost.HeadLightMeshes.Add(p.headlightMesh[j].gameObject);
                            // NEVER toggle headlightFlares / brakeFlares — they render as giant blinding white pillars on remote cars!
                            if (p.headlightFlares != null)
                                for (int j = 0; j < p.headlightFlares.Count; j++)
                                    if (p.headlightFlares[j] != null) p.headlightFlares[j].gameObject.SetActive(false);
                            if (p.runningMesh != null) ghost.HeadLightMeshes.Add(p.runningMesh);
                            if (p.brakeMesh != null) ghost.BrakeLightMeshes.Add(p.brakeMesh);
                            if (p.brakeFlares != null)
                                for (int j = 0; j < p.brakeFlares.Count; j++)
                                    if (p.brakeFlares[j] != null) p.brakeFlares[j].gameObject.SetActive(false);
                        }
                    }
                    foreach (var go in ghost.HeadLightMeshes) if (go != null) go.SetActive(false);
                    foreach (var go in ghost.BrakeLightMeshes) if (go != null) go.SetActive(false);
                }
                catch { }

                var body = clone.GetComponent<Rigidbody>();
                if (body == null) body = clone.AddComponent<Rigidbody>();
                body.isKinematic = true;
                body.useGravity = false;

                // Add ONE clean, smooth low-friction chassis BoxCollider for solid car-to-car contact
                ghost.BodyCollider = AddSolidBodyCollider(clone);
                if (ghost.BodyCollider != null) ghost.BodyCollider.enabled = false; // enabled after grace period!

                var rcc = clone.GetComponent<RCC_CarControllerV3>();
                if (rcc != null)
                {
                    ghost.FrontLeft = rcc.FrontLeftWheelTransform;
                    ghost.FrontRight = rcc.FrontRightWheelTransform;
                    ghost.RearLeft = rcc.RearLeftWheelTransform;
                    ghost.RearRight = rcc.RearRightWheelTransform;
                    for (int i = 0; i < 4; i++)
                    {
                        var w = WheelOf(ghost, i);
                        var pivot = w != null ? w.parent : null;
                        if (pivot == null || pivot.name == null || !pivot.name.StartsWith("Pivot_", StringComparison.Ordinal)) continue;
                        ghost.WheelPivot[i] = pivot;
                        ghost.WheelCamber[i] = Mathf.DeltaAngle(0f, pivot.localEulerAngles.z);
                    }
                }

                // Real per-car RealisticEngineSound (zero synthetic hum!) + 3D tire drift/skid screech audio
                _appearances.TryGetValue(guid, out var appForAudio);
                ghost.EngineSound = SetupEngineAudio(clone, appForAudio);
                if (ghost.EngineSound != null)
                {
                    try { ghost.EngineAudioSources = ghost.EngineSound.GetComponentsInChildren<AudioSource>(true); } catch { }
                }
                ghost.LastEngineAudible = true;
                ghost.SkidAudio = CreateSkidAudio(clone);

                // Remote rear tire drift/burnout smoke + idle/rev exhaust smoke + native game NOS_flame!
                ghost.SmokeRL = CreateWheelSmoke(clone, "NRP_SmokeRL");
                ghost.SmokeRR = CreateWheelSmoke(clone, "NRP_SmokeRR");
                var tips = SecretBoost.FindExhaustTipsLocal(clone);
                ghost.ExhaustTipsLocal.Clear();
                ghost.ExhaustTipsLocal.AddRange(tips);
                ghost.ExhaustLocalPos = tips[0];
                ghost.ExhaustSmoke = CreateExhaustSmoke(clone, ghost.ExhaustLocalPos);
                ghost.BoostFlames.Clear();
                SecretBoost.CloneNativeNosFlames(clone, ghost.BoostFlames, null, fallbackToLocalCar: true);
                ghost.BoostFlame = ghost.BoostFlames.Count > 0 ? ghost.BoostFlames[0] : null;

                // 3D spatial JDM horn + compact amber turn-signal lights
                try
                {
                    var hGo = new GameObject("NRP_GhostHorn");
                    hGo.transform.SetParent(clone.transform, false);
                    ghost.HornAudio = hGo.AddComponent<AudioSource>();
                    ghost.HornAudio.spatialBlend = 1.0f;
                    ghost.HornAudio.minDistance = 6f;
                    ghost.HornAudio.maxDistance = 85f;
                    ghost.HornAudio.playOnAwake = false;

                    var lSigGo = new GameObject("NRP_SigL");
                    lSigGo.transform.SetParent(clone.transform, false);
                    lSigGo.transform.localPosition = new Vector3(-0.88f, 0.62f, 1.95f);
                    ghost.SignalLeft = lSigGo.AddComponent<Light>();
                    ghost.SignalLeft.type = LightType.Point;
                    ghost.SignalLeft.color = new Color(1f, 0.58f, 0.05f);
                    ghost.SignalLeft.range = 4.5f;
                    ghost.SignalLeft.intensity = 2.6f;
                    ghost.SignalLeft.shadows = LightShadows.None;
                    ghost.SignalLeft.enabled = false;

                    var rSigGo = new GameObject("NRP_SigR");
                    rSigGo.transform.SetParent(clone.transform, false);
                    rSigGo.transform.localPosition = new Vector3(0.88f, 0.62f, 1.95f);
                    ghost.SignalRight = rSigGo.AddComponent<Light>();
                    ghost.SignalRight.type = LightType.Point;
                    ghost.SignalRight.color = new Color(1f, 0.58f, 0.05f);
                    ghost.SignalRight.range = 4.5f;
                    ghost.SignalRight.intensity = 2.6f;
                    ghost.SignalRight.shadows = LightShadows.None;
                    ghost.SignalRight.enabled = false;
                }
                catch { }

                ghost.Plate = AddNameplate(name, clone.transform);
                if (ghost.Plate != null)
                {
                    ghost.Plate.color = MapRadar.ColorFor(guid);
                    ghost.PlateTransform = ghost.Plate.transform;
                    ghost.PlateRenderer = ghost.Plate.GetComponent<MeshRenderer>();
                }
            }
            catch (Exception e) { Session.Log.LogError("setup ghost: " + e); }
        }

        private BoxCollider AddSolidBodyCollider(GameObject car)
        {
            try
            {
                if (_bodyPhysMat == null)
                {
                    _bodyPhysMat = new PhysicMaterial
                    {
                        name = "NRP_CarBump",
                        dynamicFriction = 0.08f,
                        staticFriction = 0.08f,
                        bounciness = 0.12f,
                        frictionCombine = PhysicMaterialCombine.Minimum,
                        bounceCombine = PhysicMaterialCombine.Minimum
                    };
                }

                // Compute tight bounding box in car local space
                var renderers = car.GetComponentsInChildren<MeshRenderer>(true);
                bool hasBounds = false;
                Bounds localBounds = new Bounds(new Vector3(0f, 0.7f, 0f), new Vector3(1.85f, 1.25f, 4.3f));
                Quaternion invRot = Quaternion.Inverse(car.transform.rotation);
                Vector3 origin = car.transform.position;

                if (renderers != null)
                {
                    foreach (var mr in renderers)
                    {
                        if (mr == null || mr.name == "nameplate") continue;
                        var b = mr.bounds;
                        if (b.size.sqrMagnitude < 0.01f || b.size.magnitude > 12f) continue;
                        Vector3 localCenter = invRot * (b.center - origin);
                        if (!hasBounds)
                        {
                            localBounds = new Bounds(localCenter, b.size);
                            hasBounds = true;
                        }
                        else
                        {
                            localBounds.Encapsulate(localCenter);
                        }
                    }
                }

                var colGo = new GameObject("NRP_BodyCol");
                colGo.transform.SetParent(car.transform, false);
                // Put solid body collider on the game's road/wall layer so local car ALWAYS collides with it!
                int solidLayer = CustomTrackBuilder.GetRoadLayer();
                colGo.layer = solidLayer;
                try
                {
                    var lc = LocalCar.Car;
                    if (LocalCar.Alive(lc))
                        Physics.IgnoreLayerCollision(lc.gameObject.layer, solidLayer, false);
                }
                catch { }
                var box = colGo.AddComponent<BoxCollider>();
                box.isTrigger = false;
                box.material = _bodyPhysMat;

                // Keep solid, slightly forgiving chassis box (won't scrape road or explode on side-by-side contact)
                Vector3 size = localBounds.size;
                float w = Mathf.Clamp(size.x * 0.88f, 1.65f, 2.05f);
                float h = Mathf.Clamp(size.y * 0.82f, 0.95f, 1.35f);
                float l = Mathf.Clamp(size.z * 0.88f, 3.8f, 4.6f);
                box.size = new Vector3(w, h, l);
                box.center = new Vector3(localBounds.center.x, Mathf.Max(0.72f, localBounds.center.y), localBounds.center.z);
                return box;
            }
            catch (Exception e)
            {
                Session.Log?.LogWarning("AddSolidBodyCollider: " + e.Message);
                return null;
            }
        }

        private void EnsureSmokeMat()
        {
            if (_smokeTex == null)
            {
                const int s = 64;
                var tex = new Texture2D(s, s, TextureFormat.RGBA32, false);
                for (int y = 0; y < s; y++)
                {
                    for (int x = 0; x < s; x++)
                    {
                        float dx = (x / (float)(s - 1)) * 2f - 1f;
                        float dy = (y / (float)(s - 1)) * 2f - 1f;
                        float d = Mathf.Sqrt(dx * dx + dy * dy);
                        float a = Mathf.Clamp01(1f - d);
                        a = a * a;
                        tex.SetPixel(x, y, new Color(0.92f, 0.93f, 0.96f, a));
                    }
                }
                tex.Apply();
                _smokeTex = tex;
            }
            if (_smokeMat == null)
            {
                var shader = Shader.Find("Particles/Alpha Blended")
                          ?? Shader.Find("Legacy Shaders/Particles/Alpha Blended")
                          ?? Shader.Find("Sprites/Default");
                _smokeMat = new Material(shader);
                _smokeMat.mainTexture = _smokeTex;
                _smokeMat.color = new Color(0.92f, 0.94f, 0.97f, 0.60f);
            }
        }

        private static RealisticEngineSound SetupEngineAudio(GameObject clone, CarAppearance app)
        {
            if (clone == null) return null;
            try
            {
                RealisticEngineSound res = null;
                var custom = clone.GetComponent<CarLocalCustom>();
                if (custom != null && LocalCar.Alive(custom.MainEngineSounds))
                    res = custom.MainEngineSounds;
                if (res == null)
                    res = clone.GetComponentInChildren<RealisticEngineSound>(true);

                // If ShopCarSpawn didn't attach RealisticEngineSound, instantiate the car's exact CarEngine.engineSound prefab!
                if (res == null && app != null && !string.IsNullOrEmpty(app.ModelName))
                {
                    try
                    {
                        var origin = CarCatalog.FindOrigin(app.ModelName);
                        RealisticEngineSound srcPrefab = null;
                        if (origin?.carOrigin_engines != null)
                        {
                            for (int i = 0; i < origin.carOrigin_engines.Count; i++)
                            {
                                var ce = origin.carOrigin_engines[i];
                                if (ce != null && (byte)ce.engineType == app.EngineType && ce.engineSound != null)
                                {
                                    srcPrefab = ce.engineSound;
                                    break;
                                }
                            }
                            if (srcPrefab == null && origin.carOrigin_engines.Count > 0)
                                srcPrefab = origin.carOrigin_engines[0]?.engineSound;
                        }
                        if (srcPrefab != null)
                        {
                            var go = UnityEngine.Object.Instantiate(srcPrefab.gameObject, clone.transform, false);
                            go.name = "NRP_EngineSound";
                            go.transform.localPosition = new Vector3(0f, 0.55f, 0.6f);
                            res = go.GetComponent<RealisticEngineSound>() ?? go.GetComponentInChildren<RealisticEngineSound>(true);
                        }
                    }
                    catch { }
                }

                // Last-resort: clone local car's RealisticEngineSound (real audio, never synthetic sine hum!)
                if (res == null)
                {
                    try
                    {
                        var localRes = LocalCar.Car?.GetComponent<CarLocalCustom>()?.MainEngineSounds
                                    ?? LocalCar.Car?.gameObject?.GetComponentInChildren<RealisticEngineSound>(true);
                        if (localRes != null)
                        {
                            var go = UnityEngine.Object.Instantiate(localRes.gameObject, clone.transform, false);
                            go.name = "NRP_EngineSound_Clone";
                            go.transform.localPosition = new Vector3(0f, 0.55f, 0.6f);
                            res = go.GetComponent<RealisticEngineSound>() ?? go.GetComponentInChildren<RealisticEngineSound>(true);
                        }
                    }
                    catch { }
                }

                if (res == null) return null;

                // Disable any RCC coupling scripts so ONLY GhostManager.Tick drives RPM & throttle!
                try
                {
                    var couplers = res.GetComponentsInChildren<SetRPMFromCarRCC_V3>(true);
                    if (couplers != null)
                        for (int i = 0; i < couplers.Length; i++)
                            if (couplers[i] != null) couplers[i].enabled = false;
                }
                catch { }

                try
                {
                    // The game's own sound code reads its car every frame (without one it only throws errors and stays silent),
                    // so give it the remote car, set up like an AI racer: RPM and throttle come from us, not from local input.
                    var soundCar = clone.GetComponent<RCC_CarControllerV3>();
                    if (soundCar != null)
                    {
                        soundCar.isStillCar = false;
                        soundCar.isShopCar = false;
                        soundCar.externalController = true;
                        soundCar.racer_soundMode = (RCC_CarControllerV3.racer_SoundMode)1;
                        soundCar.engineRunning = true;
                        if (!(soundCar.ogMaxRPM > 1000f)) soundCar.ogMaxRPM = Mathf.Max(soundCar.maxEngineRPM, 7000f);
                    }
                    res.thisCar = soundCar;
                    res.spatialBlend = 1.0f;
                    res.dopplerLevel = 0.65f;
                    res.local_engineVolume = 0.52f;
                    res.engineVolume = 0.52f;
                    res.useRPMLimit = true;
                    res.enableReverseGear = false;
                    res.engineCurrentRPM = 900f;
                    res.gasPedalValue = 0f;
                    res.gameObject.SetActive(true);
                    res.enabled = true;

                    var childSrcs = res.GetComponentsInChildren<AudioSource>(true);
                    if (childSrcs != null)
                    {
                        for (int i = 0; i < childSrcs.Length; i++)
                        {
                            var s = childSrcs[i];
                            if (s == null) continue;
                            s.mute = false;
                            s.spatialBlend = 1.0f;
                            s.rolloffMode = AudioRolloffMode.Logarithmic;
                            s.minDistance = 5.0f;
                            s.maxDistance = 95.0f;
                            s.dopplerLevel = 0.65f;
                        }
                    }

                    Session.Log?.LogInfo($"Ghost engine audio attached: {res.name}");
                }
                catch { }

                return res;
            }
            catch { return null; }
        }

        private AudioClip FindSkidClip()
        {
            if (LocalCar.Alive(_cachedSkidClip)) return _cachedSkidClip;
            try
            {
                var gm = RCC_GroundMaterials.Instance;
                if (gm?.frictions != null && gm.frictions.Length > 0 && gm.frictions[0]?.groundSound != null)
                {
                    _cachedSkidClip = gm.frictions[0].groundSound;
                    return _cachedSkidClip;
                }
            }
            catch { }
            try
            {
                var lc = LocalCar.Car;
                if (LocalCar.Alive(lc))
                {
                    var srcs = lc.GetComponentsInChildren<AudioSource>(true);
                    if (srcs != null)
                    {
                        for (int i = 0; i < srcs.Length; i++)
                        {
                            var c = srcs[i]?.clip;
                            if (c == null) continue;
                            string nm = (c.name ?? "").ToLowerInvariant();
                            if (nm.Contains("skid") || nm.Contains("tire") || nm.Contains("drift") || nm.Contains("screech"))
                            {
                                _cachedSkidClip = c;
                                return _cachedSkidClip;
                            }
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private AudioSource CreateSkidAudio(GameObject carRoot)
        {
            var clip = FindSkidClip();
            if (carRoot == null || clip == null) return null;
            try
            {
                var go = new GameObject("NRP_SkidAudio");
                go.transform.SetParent(carRoot.transform, false);
                go.transform.localPosition = new Vector3(0f, 0.2f, -1.25f);
                var src = go.AddComponent<AudioSource>();
                src.clip = clip;
                src.loop = true;
                src.playOnAwake = false;
                src.spatialBlend = 1.0f;
                src.rolloffMode = AudioRolloffMode.Logarithmic;
                src.minDistance = 5.0f;
                src.maxDistance = 85.0f;
                src.dopplerLevel = 0.4f;
                src.volume = 0f;
                src.pitch = 1.0f;
                return src;
            }
            catch { return null; }
        }

        private static Vector3 FindExhaustTipLocalPos(GameObject carRoot)
        {
            Vector3 fallback = new Vector3(-0.48f, 0.26f, -2.18f);
            if (carRoot == null) return fallback;
            try
            {
                var trs = carRoot.GetComponentsInChildren<Transform>(true);
                if (trs != null)
                {
                    for (int i = 0; i < trs.Length; i++)
                    {
                        var tr = trs[i];
                        if (tr == null) continue;
                        string nm = (tr.name ?? "").ToLowerInvariant();
                        if (nm.Contains("exhaust") || nm.Contains("muffler") || nm.Contains("pipe"))
                        {
                            Vector3 lp = carRoot.transform.InverseTransformPoint(tr.position);
                            if (lp.z < -1.2f && lp.z > -3.5f && lp.y > 0.05f && lp.y < 0.9f)
                                return lp;
                        }
                    }
                }
            }
            catch { }
            return fallback;
        }

        private ParticleSystem CreateWheelSmoke(GameObject carRoot, string name)
        {
            try
            {
                EnsureSmokeMat();

                var go = new GameObject(name);
                go.transform.SetParent(carRoot.transform, false);
                var ps = go.AddComponent<ParticleSystem>();
                var main = ps.main;
                main.loop = true;
                main.playOnAwake = false;
                main.simulationSpace = ParticleSystemSimulationSpace.World;
                main.startLifetime = new ParticleSystem.MinMaxCurve(1.4f) { mode = ParticleSystemCurveMode.TwoConstants, constantMin = 1.1f, constantMax = 1.8f };
                main.startSize = new ParticleSystem.MinMaxCurve(1.5f) { mode = ParticleSystemCurveMode.TwoConstants, constantMin = 0.9f, constantMax = 2.1f };
                main.startSpeed = new ParticleSystem.MinMaxCurve(1.6f) { mode = ParticleSystemCurveMode.TwoConstants, constantMin = 1.0f, constantMax = 2.4f };
                main.gravityModifier = -0.14f;
                main.maxParticles = 260;
                main.startColor = new ParticleSystem.MinMaxGradient(new Color(0.90f, 0.92f, 0.96f, 0.52f));

                var em = ps.emission;
                em.enabled = false;
                em.rateOverTime = 55f;

                var sh = ps.shape;
                sh.enabled = true;
                sh.shapeType = ParticleSystemShapeType.Sphere;
                sh.radius = 0.28f;

                var colLife = ps.colorOverLifetime;
                colLife.enabled = true;
                var grad = new Gradient();
                grad.SetKeys(
                    new[] { new GradientColorKey(new Color(0.94f, 0.95f, 0.98f), 0f), new GradientColorKey(new Color(0.76f, 0.79f, 0.84f), 1f) },
                    new[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(0.55f, 0.14f), new GradientAlphaKey(0f, 1f) });
                var mmg = colLife.color;
                mmg.mode = ParticleSystemGradientMode.Gradient;
                mmg.gradient = grad;
                colLife.color = mmg;

                var szLife = ps.sizeOverLifetime;
                szLife.enabled = true;
                var szCurve = szLife.size;
                szCurve.mode = ParticleSystemCurveMode.Curve;
                szCurve.curveMultiplier = 1f;
                szCurve.curve = new AnimationCurve(new Keyframe(0f, 0.55f), new Keyframe(1f, 2.2f));
                szLife.size = szCurve;

                var pr = go.GetComponent<ParticleSystemRenderer>();
                if (pr != null)
                {
                    pr.sharedMaterial = _smokeMat;
                    pr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    pr.receiveShadows = false;
                }

                ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                return ps;
            }
            catch { return null; }
        }

        private ParticleSystem CreateExhaustSmoke(GameObject carRoot, Vector3 localTip)
        {
            try
            {
                EnsureSmokeMat();

                var go = new GameObject("NRP_ExhaustSmoke");
                go.transform.SetParent(carRoot.transform, false);
                go.transform.localPosition = localTip;
                go.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
                var ps = go.AddComponent<ParticleSystem>();
                var main = ps.main;
                main.loop = true;
                main.playOnAwake = true;
                main.simulationSpace = ParticleSystemSimulationSpace.World;
                main.startLifetime = new ParticleSystem.MinMaxCurve(0.85f) { mode = ParticleSystemCurveMode.TwoConstants, constantMin = 0.65f, constantMax = 1.05f };
                main.startSize = new ParticleSystem.MinMaxCurve(0.32f) { mode = ParticleSystemCurveMode.TwoConstants, constantMin = 0.22f, constantMax = 0.46f };
                main.startSpeed = new ParticleSystem.MinMaxCurve(1.5f) { mode = ParticleSystemCurveMode.TwoConstants, constantMin = 1.0f, constantMax = 2.2f };
                main.gravityModifier = -0.18f;
                main.maxParticles = 90;
                main.startColor = new ParticleSystem.MinMaxGradient(new Color(0.85f, 0.88f, 0.92f, 0.34f));

                var em = ps.emission;
                em.enabled = true;
                em.rateOverTime = 16f;

                var sh = ps.shape;
                sh.enabled = true;
                sh.shapeType = ParticleSystemShapeType.Cone;
                sh.angle = 12f;
                sh.radius = 0.05f;

                var colLife = ps.colorOverLifetime;
                colLife.enabled = true;
                var grad = new Gradient();
                grad.SetKeys(
                    new[] { new GradientColorKey(new Color(0.86f, 0.89f, 0.93f), 0f), new GradientColorKey(new Color(0.75f, 0.78f, 0.84f), 1f) },
                    new[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(0.42f, 0.18f), new GradientAlphaKey(0f, 1f) });
                var mmg = colLife.color;
                mmg.mode = ParticleSystemGradientMode.Gradient;
                mmg.gradient = grad;
                colLife.color = mmg;

                var szLife = ps.sizeOverLifetime;
                szLife.enabled = true;
                var szCurve = szLife.size;
                szCurve.mode = ParticleSystemCurveMode.Curve;
                szCurve.curveMultiplier = 1f;
                szCurve.curve = new AnimationCurve(new Keyframe(0f, 0.45f), new Keyframe(1f, 2.0f));
                szLife.size = szCurve;

                var pr = go.GetComponent<ParticleSystemRenderer>();
                if (pr != null)
                {
                    pr.sharedMaterial = _smokeMat;
                    pr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    pr.receiveShadows = false;
                }

                ps.Play();
                return ps;
            }
            catch { return null; }
        }

        private static void UpdateWheelSmoke(ParticleSystem ps, Vector3 worldPos, bool emit)
        {
            if (ps == null) return;
            try
            {
                ps.transform.position = worldPos;
                var em = ps.emission;
                if (em.enabled != emit) em.enabled = emit;
                if (emit && !ps.isPlaying) ps.Play();
                else if (!emit && ps.isPlaying) ps.Stop(false, ParticleSystemStopBehavior.StopEmitting);
            }
            catch { }
        }

        private static void RestoreActivePlayerVehicle()
        {
            try
            {
                var mgr = RCC_SceneManager.Instance;
                if (mgr == null) return;
                RCC_CarControllerV3 target = null;
                var god = GodConstant.Instance;
                if (god != null && LocalCar.Alive(god.playerCar) &&
                    god.playerCar.gameObject != null && !(god.playerCar.gameObject.name ?? "").StartsWith("NRP_", StringComparison.Ordinal))
                {
                    target = god.playerCar;
                }
                else
                {
                    var ds = LocalCar.DrivingScene;
                    if (LocalCar.Alive(ds) && LocalCar.Alive(ds.playerCar) &&
                        ds.playerCar.gameObject != null && !(ds.playerCar.gameObject.name ?? "").StartsWith("NRP_", StringComparison.Ordinal))
                        target = ds.playerCar;
                }
                if (target != null) mgr.activePlayerVehicle = target;
            }
            catch { }
        }

        private TextMesh AddNameplate(string name, Transform parent)
        {
            try
            {
                var go = new GameObject("nameplate");
                go.transform.SetParent(parent, false);
                go.transform.localPosition = new Vector3(0f, 2.2f, 0f);
                var text = go.AddComponent<TextMesh>();
                _font ??= Font.CreateDynamicFontFromOSFont("Segoe UI", 48);
                var renderer = go.GetComponent<MeshRenderer>();
                if (renderer != null && _font != null) renderer.material = _font.material;
                text.font = _font;
                text.text = name;
                text.fontSize = 48;
                text.characterSize = 0.08f;
                text.anchor = TextAnchor.MiddleCenter;
                text.color = new Color(1f, 0.75f, 0.2f);
                return text;
            }
            catch (Exception e) { Session.Log.LogDebug("nameplate: " + e.Message); return null; }
        }

        public GameObject TryPrefab(string carName)
        {
            if (string.IsNullOrWhiteSpace(carName)) return null;
            string key = CarCatalog.Resolve(carName);
            if (string.IsNullOrEmpty(key)) return null;

            if (_templates.TryGetValue(key, out var cached))
            {
                if (LocalCar.Alive(cached)) return cached;
                _templates.Remove(key);
            }

            if (_failed.Contains(key) || _activeJob?.CacheKey == key) return null;

            if (_queuedKeys.Add(key))
            {
                _spawnQueue.Enqueue(new SpawnJob
                {
                    CacheKey = key,
                    PlayerGuid = null,
                    ModelKey = key,
                    Appearance = null
                });
            }
            return null;
        }

        public bool HasPrefab(string carName)
        {
            string key = CarCatalog.Resolve(carName);
            return !string.IsNullOrEmpty(key) && _templates.TryGetValue(key, out var p) && LocalCar.Alive(p);
        }

        private static void DisableCullingOnGhost(GameObject go)
        {
            if (go == null) return;
            try
            {
                var lods = go.GetComponentsInChildren<LODGroup>(true);
                if (lods != null)
                {
                    for (int i = 0; i < lods.Length; i++)
                    {
                        var lg = lods[i];
                        if (lg == null) continue;
                        try { lg.ForceLOD(0); } catch { }
                        lg.enabled = false;
                    }
                }
            }
            catch { }
            try
            {
                var rends = go.GetComponentsInChildren<Renderer>(true);
                if (rends != null)
                {
                    for (int i = 0; i < rends.Length; i++)
                    {
                        var r = rends[i];
                        if (r == null) continue;
                        try { r.allowOcclusionWhenDynamic = false; } catch { }
                    }
                }
            }
            catch { }
            try
            {
                var smrs = go.GetComponentsInChildren<SkinnedMeshRenderer>(true);
                if (smrs != null)
                {
                    for (int i = 0; i < smrs.Length; i++)
                    {
                        var smr = smrs[i];
                        if (smr != null) smr.updateWhenOffscreen = true;
                    }
                }
            }
            catch { }
        }

        private void FinishOwnedSpawnCleanup(GodConstant god, CarParent parent)
        {
            try { CarSaveSync.CleanupTempSave(_activeInjectedKeys, _activeOwnedElem); } catch { }
            _activeInjectedKeys = null;
            _activeOwnedElem = null;
            if (_draining == null) LocalCar.BuildGuardCar = null;
            if (_hasOwnedBackup)
            {
                _hasOwnedBackup = false;
                try { if (parent != null) parent.car_saveID = _savedParentSaveId; } catch { }
                try { if (god != null) god.player_currentDrivingCarSaveID = _savedGodSaveId; } catch { }
                try { if (god != null && LocalCar.Alive(_savedPlayerCar)) god.playerCar = _savedPlayerCar; } catch { }
                try
                {
                    var mgr = RCC_SceneManager.Instance;
                    if (mgr != null && LocalCar.Alive(_savedActiveVehicle))
                        mgr.activePlayerVehicle = _savedActiveVehicle;
                }
                catch { }
                _savedPlayerCar = null;
                _savedActiveVehicle = null;
            }
            RestoreActivePlayerVehicle();
        }

        public bool NeedsCustomRebuild(GhostCar ghost, string carName)
        {
            if (ghost == null) return false;
            // Upgrade to exact 1:1 OwnedCarSpawn save clone as soon as it finishes building!
            if (_carSaves.TryGetValue(ghost.Guid, out var sb) && sb != null && sb.Hash != 0)
            {
                string saveKey = $"save:{ghost.Guid}:{sb.Hash:X8}";
                if (ghost.SaveHash != sb.Hash)
                {
                    if (_customBuilt.TryGetValue(saveKey, out var savedGo) && LocalCar.Alive(savedGo)) return true;
                    QueueSaveBuild(ghost.Guid, sb);
                    if (ghost.SaveHash != 0 && !IsFailed(saveKey)) return false;
                }
                else
                {
                    return false;
                }
            }
            if (_appearances.TryGetValue(ghost.Guid, out var app))
            {
                string partsHash = app.PartsHash();
                if (ghost.PartsHash != partsHash)
                {
                    string jobKey = $"p:{ghost.Guid}:{partsHash}";
                    if (_customBuilt.TryGetValue(jobKey, out var built) && LocalCar.Alive(built)) return true;
                    QueueCustomBuild(ghost.Guid, app);
                    // The exact build failed: at least show the right model.
                    string model = CarCatalog.Resolve(app.ModelName);
                    if (model != null && ghost.Source != model && (ghost.Source == null || IsFailed(jobKey)))
                    {
                        if (HasPrefab(model)) return true;
                        TryPrefab(model);
                    }
                }
                return false;
            }
            string wanted = CarCatalog.Resolve(carName);
            return !string.IsNullOrEmpty(wanted) && ghost.Source != wanted && ghost.FailedSource != wanted && HasPrefab(wanted);
        }

        public void AbortActiveJob()
        {
            if (_activeJob == null) return;
            CancelActive(GodConstant.Instance?.carParent);
        }

        private void PollCarSpawns()
        {
            if (!LocalCar.IsDriving) return;
            var god = GodConstant.Instance;
            var parent = god != null ? god.carParent : null;
            if (parent == null || _draining != null) return;

            if (_activeJob != null)
            {
                // The game's own timers stand still while it is paused; ours must too.
                if (Time.timeScale < 0.01f) _activeStartedAt += Time.unscaledDeltaTime;
                if (_activeJob.Stage == JobStage.LoadingAssets)
                {
                    bool busy = false;
                    try { busy = parent.loading_custom; } catch { }
                    if (IsRoutineFinished(_activeJob.Routine) == false) busy = true;
                    if (!busy && (Time.realtimeSinceStartup - _activeStartedAt) > 0.15f)
                    {
                        try
                        {
                            if (_owHolder != null) { try { UnityEngine.Object.Destroy(_owHolder); } catch { } _owHolder = null; }
                            _owHolder = new GameObject("NRP_OverwriteHolder");
                            UnityEngine.Object.DontDestroyOnLoad(_owHolder);
                            Texture2D liv = (_activeJob.Appearance.LiveryHash != 0 && _liveryCache.TryGetValue(_activeJob.Appearance.LiveryHash, out var cachedLiv)) ? cachedLiv : null;
                            var ow = CarAppearance.BuildOverwriteFromLoadedAssets(
                                _owHolder, parent, _activeJob.Origin, _activeJob.ModelType, _activeJob.Appearance, liv);
                            parent.ShopCarSpawn_result = null;
                            var routine = parent.ShopCarSpawn(ow, CarParent.CarSetupType.working_hinges, _spawnAnchor.transform, true, false);
                            if (routine != null)
                            {
                                _activeJob.Stage = JobStage.SpawningCar;
                                _activeJob.Routine = routine;
                                _activeStartedAt = Time.realtimeSinceStartup;
                                parent.StartCoroutine(routine);
                                return;
                            }
                        }
                        catch (Exception e)
                        {
                            Session.Log?.LogWarning("Custom ShopCarSpawn start failed: " + e.Message);
                        }
                        MarkFailed(_activeJob.CacheKey);
                        CancelActive(parent);
                        return;
                    }
                    if (Time.realtimeSinceStartup - _activeStartedAt > BuildTimeout)
                    {
                        MarkFailed(_activeJob.CacheKey);
                        CancelActive(parent);
                    }
                    return;
                }

                PollRunningBuild(god, parent);
                return;
            }

            if (_spawnQueue.Count == 0) return;
            try { if (parent.loading_custom) return; } catch { }

            var job = _spawnQueue.Dequeue();
            _queuedKeys.Remove(job.CacheKey);
            if (IsFailed(job.CacheKey)) return;

            // Prevent rebuilding/spamming already-cached templates!
            if (job.SaveBlob != null || job.Appearance != null)
            {
                if (_customBuilt.TryGetValue(job.CacheKey, out var exCustom) && LocalCar.Alive(exCustom)) return;
            }
            else
            {
                if (_templates.TryGetValue(job.ModelKey, out var exStock) && LocalCar.Alive(exStock)) return;
            }

            // HIGHEST PRIORITY: 1:1 exact ES3 car save spawn via CarParent.OwnedCarSpawn!
            if (job.SaveBlob != null)
            {
                try
                {
                    if (_spawnAnchor == null)
                    {
                        _spawnAnchor = new GameObject("NRP_SpawnAnchor");
                        UnityEngine.Object.DontDestroyOnLoad(_spawnAnchor);
                        _spawnAnchor.transform.position = new Vector3(0f, -500f, 0f);
                    }

                    _savedParentSaveId = parent.car_saveID;
                    _savedGodSaveId = god.player_currentDrivingCarSaveID;
                    _savedPlayerCar = god.playerCar;
                    try { _savedActiveVehicle = RCC_SceneManager.Instance?.activePlayerVehicle; } catch { _savedActiveVehicle = null; }
                    _hasOwnedBackup = true;
                    LocalCar.BuildGuardCar = LocalCar.Car;

                    if (CarSaveSync.InjectTempSave(job.SaveBlob, out _activeInjectedKeys, out _activeOwnedElem))
                    {
                        parent.OwnedCarSpawn_result = null;
                        var ownedRoutine = parent.OwnedCarSpawn(
                            CarSaveSync.TempSaveId,
                            CarParent.CarSetupType.working_hinges,
                            _spawnAnchor.transform,
                            true, false, false, false);
                        if (ownedRoutine != null)
                        {
                            job.Stage = JobStage.SpawningOwnedCar;
                            job.Routine = ownedRoutine;
                            _activeJob = job;
                            _activeStartedAt = Time.realtimeSinceStartup;
                            parent.StartCoroutine(ownedRoutine);
                            Session.Log?.LogInfo($"OwnedCarSpawn started for {job.CacheKey} (keys={job.SaveBlob.Entries.Count})");
                            return;
                        }
                    }
                }
                catch (Exception e)
                {
                    Session.Log?.LogWarning("OwnedCarSpawn start failed: " + e.Message);
                }

                FinishOwnedSpawnCleanup(god, parent);
                FailJob(job);
                return;
            }

            if (!CarCatalog.TryGetModelType(job.ModelKey, out var mt))
            {
                _failed.Add(job.ModelKey);
                return;
            }

            try
            {
                if (_spawnAnchor == null)
                {
                    _spawnAnchor = new GameObject("NRP_SpawnAnchor");
                    UnityEngine.Object.DontDestroyOnLoad(_spawnAnchor);
                    _spawnAnchor.transform.position = new Vector3(0f, -500f, 0f);
                }

                parent.playerOWSpawn_result = null;
                parent.StockCarSpawn_result = null;
                parent.ShopCarSpawn_result = null;

                // 2-phase exact custom car build via ShopCarSpawn(car_auction) when we have authoritative part data!
                if (job.Appearance != null && (job.Appearance.HasCompleteExtScan || job.Appearance.HasCompleteWhlScan || job.Appearance.HasCompleteIntScan || job.Appearance.HasCompleteEngScan))
                {
                    var origin = CarCatalog.FindOrigin(job.ModelKey);
                    if (origin != null)
                    {
                        job.Origin = origin;
                        job.ModelType = mt;
                        var frontEnd = job.Appearance.FrontEndChassis != 0
                            ? (car_carOrigin.ChassisType)job.Appearance.FrontEndChassis
                            : origin.chassisType;
                        var engType = (CarEngine.EngineType)job.Appearance.EngineType;
                        try
                        {
                            if (job.Appearance.EngineType == 0 && origin.carOrigin_engines != null && origin.carOrigin_engines.Count > 0 && origin.carOrigin_engines[0] != null)
                                engType = origin.carOrigin_engines[0].engineType;
                        }
                        catch { }

                        var loadRoutine = parent.load_customization(origin, frontEnd, engType, CarParent.ParentType._all);
                        if (loadRoutine != null)
                        {
                            job.Stage = JobStage.LoadingAssets;
                            job.Routine = loadRoutine;
                            _activeJob = job;
                            _activeStartedAt = Time.realtimeSinceStartup;
                            parent.StartCoroutine(loadRoutine);
                            return;
                        }
                    }
                    else
                    {
                        Session.Log?.LogWarning($"FindOrigin returned null for {job.ModelKey} — cannot build custom parts, falling back to stock");
                    }
                }

                // Fallback: clean StockCarSpawn (zero random AI parts), then apply exact paint/neon (+ guarded removed parts)
                if (job.Appearance != null) MarkFailed(job.CacheKey);
                job.Appearance = null;
                job.PlayerGuid = null;
                job.CacheKey = job.ModelKey;
                if (_templates.TryGetValue(job.ModelKey, out var alreadyStock) && LocalCar.Alive(alreadyStock))
                    return;
                var routine = parent.StockCarSpawn(mt, CarParent.CarSetupType.working_hinges, _spawnAnchor.transform, true, false, false);

                if (routine != null)
                {
                    job.Stage = JobStage.SpawningCar;
                    job.Routine = routine;
                    parent.StartCoroutine(routine);
                    _activeJob = job;
                    _activeStartedAt = Time.realtimeSinceStartup;
                }
                else
                {
                    _failed.Add(job.ModelKey);
                }
            }
            catch (Exception e)
            {
                Session.Log.LogWarning("SpawnJob (" + job.CacheKey + "): " + e.Message);
                DestroyHolder();
                _activeJob = null;
                FailJob(job);
            }
        }

        private void PollRunningBuild(GodConstant god, CarParent parent)
        {
            var job = _activeJob;
            float now = Time.realtimeSinceStartup;
            var built = ReadResult(parent, job);
            if (built != null && built.Pointer != _lastBuiltPtr && (job.Result == null || job.Result.Pointer != built.Pointer))
            {
                job.Result = built;
                job.ResultAt = now;
            }

            // The game hands out the car object BEFORE its parts, paint and wheels are all in place.
            // So wait for its build routine to end, then a moment more for the car's own scripts.
            bool? finished = IsRoutineFinished(job.Routine);
            if (finished == true && job.DoneAt <= 0f)
            {
                job.DoneAt = now;
                try { var body = job.Result?.GetComponent<Rigidbody>(); if (body != null) body.isKinematic = true; } catch { }
            }
            bool hasCar = job.Result != null && LocalCar.Alive(job.Result);
            bool ready = hasCar && (finished == true ? now - job.DoneAt >= SettleTime
                                  : finished == null && now - job.ResultAt >= UnknownStateWait);

            if (ready)
            {
                bool wasOwned = job.Stage == JobStage.SpawningOwnedCar;
                _lastBuiltPtr = job.Result.Pointer;
                ClearResults(parent);
                DestroyHolder();
                _activeJob = null;
                if (IsExpectedModel(job, job.Result)) CacheTemplate(job, job.Result);
                else
                {
                    Session.Log?.LogWarning("Built car is a different model, thrown away: " + job.CacheKey);
                    try { UnityEngine.Object.Destroy(job.Result); } catch { }
                    FailJob(job);
                }
                if (wasOwned) FinishOwnedSpawnCleanup(god, parent);
                else RestoreActivePlayerVehicle();
                return;
            }

            bool endedEmpty = finished == true && !hasCar && now - job.DoneAt > 1.5f;
            if (endedEmpty || now - _activeStartedAt > BuildTimeout)
            {
                CancelActive(parent);
                FailJob(job);
            }
        }

        private void FailJob(SpawnJob job)
        {
            if (job.PlayerGuid != null && (job.SaveBlob != null || job.Appearance != null))
            {
                MarkFailed(job.CacheKey);
                if (job.SaveBlob != null && _appearances.TryGetValue(job.PlayerGuid, out var app)) QueueCustomBuild(job.PlayerGuid, app);
                return;
            }
            var origin = CarCatalog.FindOrigin(job.ModelKey);
            if (origin != null && origin.carOrigin_chassis != null) _templates[job.ModelKey] = origin.carOrigin_chassis.gameObject;
            else _failed.Add(job.ModelKey);
        }

        private void CacheTemplate(SpawnJob job, GameObject built)
        {
            try
            {
                foreach (var behaviour in built.GetComponentsInChildren<Behaviour>(true))
                    if (behaviour != null) behaviour.enabled = false;
                foreach (var cam in built.GetComponentsInChildren<Camera>(true)) cam.enabled = false;
                foreach (var listener in built.GetComponentsInChildren<AudioListener>(true)) listener.enabled = false;
                foreach (var src in built.GetComponentsInChildren<AudioSource>(true)) src.mute = true;
                foreach (var col in built.GetComponentsInChildren<Collider>(true)) col.enabled = false;
                var body = built.GetComponent<Rigidbody>();
                if (body != null) { body.isKinematic = true; body.useGravity = false; }

                DisableCullingOnGhost(built);

                built.name = "NRP_Template_" + job.CacheKey;
                built.transform.SetParent(null, true);
                built.transform.position = new Vector3(0f, -500f, 0f);
                built.SetActive(false);
                UnityEngine.Object.DontDestroyOnLoad(built);

                if (job.SaveBlob != null)
                {
                    if (job.PlayerGuid != null && _appearances.TryGetValue(job.PlayerGuid, out var appForLiv) && appForLiv.LiveryHash != 0 &&
                        _liveryCache.TryGetValue(appForLiv.LiveryHash, out var cachedLiv))
                    {
                        CarAppearance.ApplyLiveryOnly(built, cachedLiv);
                    }
                    _customBuilt[job.CacheKey] = built;
                    Session.Log.LogInfo("1:1 OwnedCarSpawn template ready: " + job.CacheKey);
                }
                else if (job.Appearance != null)
                {
                    Texture2D liv = (job.Appearance.LiveryHash != 0 && _liveryCache.TryGetValue(job.Appearance.LiveryHash, out var cachedLiv)) ? cachedLiv : null;
                    CarAppearance.ApplyPaintAndNeon(built, job.Appearance, liv);
                    _customBuilt[job.CacheKey] = built;
                    Session.Log.LogInfo("Custom car ready: " + job.CacheKey);
                }
                else
                {
                    _templates[job.ModelKey] = built;
                    Session.Log.LogInfo("Stock car ready: " + job.ModelKey);
                }
            }
            catch (Exception e)
            {
                Session.Log.LogWarning("CacheTemplate: " + e.Message);
                FailJob(job);
            }
        }

        public void Despawn(string guid)
        {
            if (_ghosts.TryGetValue(guid, out var ghost))
            {
                try { if (ghost.Root != null) UnityEngine.Object.Destroy(ghost.Root); } catch { }
                _ghosts.Remove(guid);
            }
        }

        public void Clear()
        {
            foreach (var guid in new List<string>(_ghosts.Keys)) Despawn(guid);
        }

        public void OnState(string guid, PlayerState st)
        {
            if (!_ghosts.TryGetValue(guid, out var ghost)) return;
            double now = Time.realtimeSinceStartup;
            if (ghost.HasSeq && st.Seq != 0 && (now - ghost.LastPacket) < 3.0 && (int)(st.Seq - ghost.LastSeq) <= 0) return;

            double dtPkt = ghost.LastPacket > 0 ? (now - ghost.LastPacket) : 0.025;
            if (dtPkt > 0.004 && dtPkt < 0.25)
            {
                float clamped = Mathf.Clamp((float)dtPkt, 0.015f, 0.14f);
                float err = Mathf.Abs(clamped - ghost.AvgPktInterval);
                ghost.AvgPktInterval = Mathf.Lerp(ghost.AvgPktInterval, clamped, 0.12f);
                ghost.AvgJitter = Mathf.Lerp(ghost.AvgJitter, err, 0.12f);
            }

            if (ghost.Snapshots.Count > 0)
            {
                var lastSnap = ghost.Snapshots[ghost.Snapshots.Count - 1];
                float jumpSq = (st.Position - lastSnap.Pos).sqrMagnitude;
                double gap = now - lastSnap.Time;
                if (gap <= 1.2 && jumpSq > 2500f) // >50m jump inside 1.2s: guard against single-packet origin-shift spikes!
                {
                    if (ghost.PendingWarpCount > 0 && (now - ghost.PendingWarpTime) < 0.8 && (st.Position - ghost.PendingWarpPos).sqrMagnitude < 900f)
                    {
                        ghost.PendingWarpCount = 0;
                        ghost.Snapshots.Clear();
                    }
                    else
                    {
                        ghost.PendingWarpPos = st.Position;
                        ghost.PendingWarpCount = 1;
                        ghost.PendingWarpTime = now;
                        ghost.LastPacket = now;
                        return;
                    }
                }
                else
                {
                    ghost.PendingWarpCount = 0;
                    if (gap > 0.8) ghost.Snapshots.Clear();
                }
            }
            ghost.Snapshots.Add(new GhostCar.StateSnap
            {
                Time = now,
                Pos = st.Position,
                Rot = st.Rotation,
                Vel = st.Velocity
            });
            if (ghost.Snapshots.Count > 16) ghost.Snapshots.RemoveAt(0);

            ghost.LastSeq = st.Seq;
            ghost.HasSeq = true;
            ghost.TargetPosition = st.Position;
            ghost.TargetRotation = st.Rotation;
            ghost.Velocity = st.Velocity;
            ghost.SmoothVelocity = ghost.SmoothVelocity.sqrMagnitude < 0.01f
                ? st.Velocity
                : Vector3.Lerp(ghost.SmoothVelocity, st.Velocity, 0.70f);
            ghost.TargetSteer = st.Steer;
            ghost.TargetRpm = Mathf.Clamp(st.Rpm, 750f, 9500f);
            ghost.LightsOn = (st.Flags & CarFlags.Lights) != 0;
            ghost.BoostFlaming = (st.Flags & CarFlags.BoostFlame) != 0;
            ghost.Reversing = (st.Flags & CarFlags.Reverse) != 0;
            ghost.Braking = st.Brake > 0.1f;
            ghost.Drifting = (st.Flags & CarFlags.Drift) != 0 || ((st.Flags & CarFlags.Handbrake) != 0 && st.Velocity.magnitude > 4f);
            ghost.GasInput = st.Gas;
            ghost.LastPacket = now;
            if (ghost.Plate != null && !string.IsNullOrEmpty(st.CarName))
            {
                try { ghost.Plate.text = ghost.Name + "\n" + CarCatalog.DisplayName(st.CarName); } catch { }
            }
        }

        private static Transform WheelOf(GhostCar g, int i) => i == 0 ? g.FrontLeft : i == 1 ? g.FrontRight : i == 2 ? g.RearLeft : g.RearRight;

        /// <summary>Same as the game does: the pivot tilts and steers, the wheel spins, right-hand wheels are turned to face out.</summary>
        private static void TurnWheel(GhostCar ghost, int i, float steer)
        {
            var w = WheelOf(ghost, i);
            if (w == null) return;
            var stance = Quaternion.AngleAxis(ghost.WheelCamber[i], Vector3.forward) * Quaternion.AngleAxis(steer, Vector3.up);
            var spin = Quaternion.AngleAxis(ghost.WheelSpin, Vector3.right);
            if ((i & 1) == 1) spin *= Quaternion.AngleAxis(180f, Vector3.up);
            var pivot = ghost.WheelPivot[i];
            if (pivot != null)
            {
                pivot.localRotation = stance;
                w.localRotation = spin;
            }
            else w.localRotation = stance * spin;
        }

        /// <summary>Puts the wheels where they really are on the other player's screen (ride height, fitment, camber).</summary>
        private static void ApplyWheelPose(GhostCar ghost, Transform root)
        {
            var pose = WheelSync.GetRemote(ghost.Guid);
            if (pose == null || pose == ghost.AppliedWheelPose) return;
            ghost.AppliedWheelPose = pose;
            for (int i = 0; i < 4; i++)
            {
                var w = WheelOf(ghost, i);
                if (w == null) continue;
                // A pose far from this wheel belongs to another car (they just switched); the next pose will fit.
                if ((root.InverseTransformPoint(w.position) - pose.Pos[i]).sqrMagnitude > 0.6f * 0.6f) continue;
                var mover = ghost.WheelPivot[i] ?? w;
                mover.position += root.TransformPoint(pose.Pos[i]) - w.position;
                ghost.WheelCamber[i] = pose.Camber[i];
            }
        }

        public void Tick(float dt)
        {
            PollCarSpawns();
            if (_ghosts.Count == 0) return;
            if (!LocalCar.IsDriving) return;
            dt = Mathf.Clamp(dt, 0.001f, 0.05f);
            var localCar = LocalCar.Car;
            Vector3 localPos = LocalCar.Alive(localCar) ? localCar.transform.position : Vector3.zero;
            float now = Time.realtimeSinceStartup;

            List<string> deadGuids = null;
            foreach (var ghost in _ghosts.Values)
            {
                if (ghost == null || !LocalCar.Alive(ghost.Root))
                {
                    if (ghost != null) (deadGuids ??= new List<string>()).Add(ghost.Guid);
                    continue;
                }
                var root = ghost.Root.transform;
                float speed = ghost.SmoothVelocity.magnitude;

                // Enable solid chassis collider once grace period expires (disabled in Car Meet No-Collision mode!)
                if (ghost.BodyCollider != null)
                {
                    bool shouldCollide = !CarExtrasSync.CarMeetNoCollision && now >= ghost.CollisionGraceUntil;
                    if (shouldCollide && !ghost.BodyCollider.enabled && LocalCar.Alive(localCar))
                    {
                        float sep = Vector3.Distance(root.position, localPos);
                        if (sep < 2.1f) shouldCollide = false;
                    }
                    ghost.BodyCollider.enabled = shouldCollide;
                }

                // Smooth steering & realistic wheel spin
                ghost.SmoothSteer = Mathf.Lerp(ghost.SmoothSteer, ghost.TargetSteer, 1f - Mathf.Exp(-14f * dt));
                float forwardSpeed = Vector3.Dot(ghost.SmoothVelocity, root.forward);
                ghost.WheelSpin = (ghost.WheelSpin + forwardSpeed / 0.33f * Mathf.Rad2Deg * dt) % 360f;
                ApplyWheelPose(ghost, root);
                for (int i = 0; i < 4; i++) TurnWheel(ghost, i, i < 2 ? ghost.SmoothSteer * 30f : 0f);

                // Sync remote headlights, pop-up headlights, and brake lights
                if (!ghost.LightsInitialized || ghost.LightsOn != ghost.AppliedLightsOn)
                {
                    ghost.LightsInitialized = true;
                    ghost.AppliedLightsOn = ghost.LightsOn;
                    for (int i = 0; i < ghost.HeadLights.Count; i++)
                    {
                        var lt = ghost.HeadLights[i];
                        if (lt != null) lt.enabled = ghost.LightsOn;
                    }
                    for (int i = 0; i < ghost.HeadLightMeshes.Count; i++)
                    {
                        var go = ghost.HeadLightMeshes[i];
                        if (go != null) go.SetActive(ghost.LightsOn);
                    }
                }
                if (ghost.HasPopUps && ghost.HeadlightJoint != null)
                {
                    float targetPop = ghost.LightsOn ? 1f : 0f;
                    ghost.PopUpBlend = Mathf.Lerp(ghost.PopUpBlend, targetPop, 1f - Mathf.Exp(-8f * dt));
                    ghost.HeadlightJoint.localRotation = Quaternion.Euler(
                        Vector3.Lerp(ghost.HeadlightClosedRot, ghost.HeadlightOpenRot, ghost.PopUpBlend));
                }
                for (int i = 0; i < ghost.BrakeLightMeshes.Count; i++)
                {
                    var go = ghost.BrakeLightMeshes[i];
                    if (go != null && go.activeSelf != ghost.Braking) go.SetActive(ghost.Braking);
                }

                // Real per-car RealisticEngineSound synced to RPM & throttle
                float distToLocal = Vector3.Distance(root.position, localPos);
                ghost.SmoothRpm = Mathf.Lerp(ghost.SmoothRpm, ghost.TargetRpm, 1f - Mathf.Exp(-10f * dt));
                if (LocalCar.Alive(ghost.EngineSound))
                {
                    try
                    {
                        var res = ghost.EngineSound;
                        bool audible = Time.timeScale > 0.01f && distToLocal < 95f;
                        res.engineCurrentRPM = ghost.SmoothRpm;
                        var soundCar = res.thisCar;
                        if (soundCar != null)
                        {
                            soundCar.engineRPM = ghost.SmoothRpm;
                            soundCar.speed = speed * 3.6f;
                        }
                        res.gasPedalValue = Mathf.Clamp01(ghost.GasInput);
                        res.isReversing = ghost.Reversing;
                        res.local_engineVolume = audible ? 0.52f : 0f;
                        res.engineVolume = audible ? 0.52f : 0f;
                        res.spatialBlend = 1.0f;
                        if (audible != ghost.LastEngineAudible && ghost.EngineAudioSources != null)
                        {
                            ghost.LastEngineAudible = audible;
                            for (int i = 0; i < ghost.EngineAudioSources.Length; i++)
                            {
                                var s = ghost.EngineAudioSources[i];
                                if (s == null) continue;
                                s.mute = !audible;
                                s.spatialBlend = 1.0f;
                            }
                        }
                    }
                    catch { }
                }

                // Remote rear tire drift / handbrake / burnout smoke
                float lateral = Mathf.Abs(Vector3.Dot(ghost.SmoothVelocity, root.right));
                bool smoking = ghost.Drifting
                            || (lateral > 1.8f && speed > 4f)
                            || (ghost.GasInput > 0.6f && ghost.TargetRpm > 4000f && speed < 14f)
                            || (ghost.Braking && speed > 12f && ghost.GasInput > 0.35f);
                Vector3 rlPos = ghost.RearLeft != null ? ghost.RearLeft.position - Vector3.up * 0.22f : root.TransformPoint(new Vector3(-0.82f, 0.15f, -1.35f));
                Vector3 rrPos = ghost.RearRight != null ? ghost.RearRight.position - Vector3.up * 0.22f : root.TransformPoint(new Vector3(0.82f, 0.15f, -1.35f));
                UpdateWheelSmoke(ghost.SmokeRL, rlPos, smoking);
                UpdateWheelSmoke(ghost.SmokeRR, rrPos, smoking);

                // 3D spatial remote tire screech / drift audio
                if (LocalCar.Alive(ghost.SkidAudio))
                {
                    try
                    {
                        bool skidAudible = smoking && Time.timeScale > 0.01f && distToLocal < 85f;
                        float targetVol = skidAudible
                            ? Mathf.Lerp(0.28f, 0.62f, Mathf.Clamp01(speed / 35f * 0.6f + ghost.GasInput * 0.4f))
                            : 0f;
                        ghost.SkidAudio.volume = Mathf.MoveTowards(ghost.SkidAudio.volume, targetVol, dt * (skidAudible ? 4.0f : 3.0f));
                        ghost.SkidAudio.pitch = Mathf.Lerp(0.88f, 1.18f, Mathf.Clamp01(speed / 40f));
                        if (ghost.SkidAudio.volume > 0.02f && !ghost.SkidAudio.isPlaying)
                            ghost.SkidAudio.Play();
                        else if (ghost.SkidAudio.volume <= 0.01f && ghost.SkidAudio.isPlaying)
                            ghost.SkidAudio.Pause();
                    }
                    catch { }
                }

                // Idle & revving exhaust pipe smoke
                if (LocalCar.Alive(ghost.ExhaustSmoke))
                {
                    ghost.ExhaustSmoke.transform.position = root.TransformPoint(ghost.ExhaustLocalPos);
                    ghost.ExhaustSmoke.transform.rotation = Quaternion.LookRotation(-root.forward, Vector3.up);
                    bool exhaustOn = speed < 28f;
                    var exEm = ghost.ExhaustSmoke.emission;
                    if (exEm.enabled != exhaustOn) exEm.enabled = exhaustOn;
                    if (exhaustOn)
                    {
                        exEm.rateOverTime = Mathf.Lerp(14f, 34f, ghost.GasInput);
                        if (!ghost.ExhaustSmoke.isPlaying) ghost.ExhaustSmoke.Play();
                    }
                    else if (ghost.ExhaustSmoke.isPlaying)
                    {
                        ghost.ExhaustSmoke.Stop(false, ParticleSystemStopBehavior.StopEmitting);
                    }
                }

                // Sync remote Car Meet hinges, turn signals, high-beam flash, horn, and police siren!
                var ex = CarExtrasSync.GetRemote(ghost.Guid);
                if (ex != null)
                {
                    ex.HoodBlend = Mathf.Lerp(ex.HoodBlend, ex.HoodOpen ? 1f : 0f, 1f - Mathf.Exp(-6f * dt));
                    ex.TrunkBlend = Mathf.Lerp(ex.TrunkBlend, ex.TrunkOpen ? 1f : 0f, 1f - Mathf.Exp(-6f * dt));
                    ex.DoorBlend = Mathf.Lerp(ex.DoorBlend, ex.DoorsOpen ? 1f : 0f, 1f - Mathf.Exp(-6f * dt));
                    CarExtrasSync.ApplyHingesToCar(ghost.Root, ghost.CachedCustom, ex.HoodBlend, ex.TrunkBlend, ex.DoorBlend, ref ghost.HingesActive);

                    bool blink = ((int)(now * 2.2f) % 2) == 0;
                    if (ghost.SignalLeft != null)
                        ghost.SignalLeft.enabled = blink && (ex.SignalState == 2 || ex.SignalState == 3);
                    if (ghost.SignalRight != null)
                        ghost.SignalRight.enabled = blink && (ex.SignalState == 1 || ex.SignalState == 3);

                    if (ex.FlashHighBeam != ghost.LastAppliedFlash)
                    {
                        ghost.LastAppliedFlash = ex.FlashHighBeam;
                        bool wantOn = ex.FlashHighBeam || ghost.LightsOn;
                        for (int i = 0; i < ghost.HeadLights.Count; i++)
                            if (ghost.HeadLights[i] != null) ghost.HeadLights[i].enabled = wantOn;
                        for (int i = 0; i < ghost.HeadLightMeshes.Count; i++)
                            if (ghost.HeadLightMeshes[i] != null) ghost.HeadLightMeshes[i].SetActive(wantOn);
                    }

                    if (ex.HornOn && !ghost.LastHornState && LocalCar.Alive(ghost.HornAudio))
                    {
                        try { ghost.HornAudio.PlayOneShot(CarExtrasSync.EnsureHornClip(), 0.7f); } catch { }
                    }
                    ghost.LastHornState = ex.HornOn;
                }

                // Remote police siren lightbar during Cops & Robbers Tag mode
                bool isCop = GameModes.IsPlayerCop(ghost.Guid);
                if (isCop)
                {
                    if (!LocalCar.Alive(ghost.SirenGo))
                        ghost.SirenGo = GameModes.CreatePoliceLightbar(ghost.Root, out ghost.SirenRed, out ghost.SirenBlue);
                    GameModes.PulsePoliceLights(ghost.SirenRed, ghost.SirenBlue);
                }
                else if (LocalCar.Alive(ghost.SirenGo))
                {
                    try { UnityEngine.Object.Destroy(ghost.SirenGo); } catch { }
                    ghost.SirenGo = null; ghost.SirenRed = null; ghost.SirenBlue = null;
                }

                // Remote overdrive & natural off-throttle backfire exhaust flames (local-space locked to exact pipe tips!)
                bool flameOn = ghost.BoostFlaming || (ex != null && now < ex.BackfireUntil);
                for (int fi = 0; fi < ghost.BoostFlames.Count; fi++)
                {
                    var fps = ghost.BoostFlames[fi];
                    if (!LocalCar.Alive(fps)) continue;
                    var bfEm = fps.emission;
                    if (flameOn)
                    {
                        if (!bfEm.enabled) bfEm.enabled = true;
                        if (!fps.isPlaying) fps.Play();
                    }
                    else if (fps.isPlaying || bfEm.enabled)
                    {
                        bfEm.enabled = false;
                        fps.Stop(false, ParticleSystemStopBehavior.StopEmitting);
                    }
                }

            }
            if (deadGuids != null)
            {
                for (int i = 0; i < deadGuids.Count; i++)
                    _ghosts.Remove(deadGuids[i]);
            }
        }

        /// <summary>
        /// Runs in LateUpdate() right alongside RCC_Camera so remote cars glide smoothly at full monitor FPS
        /// using Forza-style 65ms Hermite cubic snapshot interpolation (zero stutter at 300+ km/h!).
        /// </summary>
        public void LateTick(float dt)
        {
            if (_ghosts.Count == 0 || !LocalCar.IsDriving) return;
            dt = Mathf.Clamp(dt, 0.001f, 0.05f);
            double now = Time.realtimeSinceStartup;
            var cam = LocalCar.MainCam;

            foreach (var ghost in _ghosts.Values)
            {
                if (ghost == null || !LocalCar.Alive(ghost.Root)) continue;
                var root = ghost.Root.transform;

                float targetDelay = Mathf.Clamp(ghost.AvgPktInterval * 2.5f + ghost.AvgJitter * 2.5f, 0.075f, 0.165f);
                ghost.InterpDelay = Mathf.MoveTowards(ghost.InterpDelay, targetDelay, dt * 0.08f);
                double renderTime = now - ghost.InterpDelay;
                Vector3 desiredNetPos = ghost.TargetPosition;
                Quaternion desiredRot = ghost.TargetRotation;

                var snaps = ghost.Snapshots;
                int count = snaps.Count;
                if (count >= 2)
                {
                    bool found = false;
                    for (int i = count - 2; i >= 0; i--)
                    {
                        var a = snaps[i];
                        var b = snaps[i + 1];
                        if (a.Time <= renderTime && renderTime <= b.Time)
                        {
                            float segDt = Mathf.Max(0.001f, (float)(b.Time - a.Time));
                            float u = Mathf.Clamp01((float)((renderTime - a.Time) / segDt));
                            float u2 = u * u;
                            float u3 = u2 * u;
                            float h00 = 2f * u3 - 3f * u2 + 1f;
                            float h10 = u3 - 2f * u2 + u;
                            float h01 = -2f * u3 + 3f * u2;
                            float h11 = u3 - u2;
                            desiredNetPos = h00 * a.Pos + h10 * (a.Vel * segDt) + h01 * b.Pos + h11 * (b.Vel * segDt);
                            desiredRot = Quaternion.Slerp(a.Rot, b.Rot, u);
                            found = true;
                            break;
                        }
                    }
                    if (!found)
                    {
                        var newest = snaps[count - 1];
                        if (renderTime > newest.Time)
                        {
                            float extra = Mathf.Clamp((float)(renderTime - newest.Time), 0f, 0.22f);
                            float damp = 1f - Mathf.Clamp01(extra * 0.35f);
                            desiredNetPos = newest.Pos + newest.Vel * (extra * damp);
                            desiredRot = newest.Rot;
                        }
                        else
                        {
                            var oldest = snaps[0];
                            desiredNetPos = oldest.Pos;
                            desiredRot = oldest.Rot;
                        }
                    }
                }
                else if (count == 1)
                {
                    var only = snaps[0];
                    float extra = Mathf.Clamp((float)(renderTime - only.Time), 0f, 0.22f);
                    desiredNetPos = only.Pos + only.Vel * extra;
                    desiredRot = only.Rot;
                }

                if (!ghost.RenderInit || (ghost.RenderNetPos - desiredNetPos).sqrMagnitude > 2025f)
                {
                    ghost.RenderNetPos = desiredNetPos;
                    ghost.RenderRot = desiredRot;
                    ghost.RenderInit = true;
                    if (count > 0) ghost.CollisionGraceUntil = Math.Max(ghost.CollisionGraceUntil, (float)now + 1.5f);
                }
                else
                {
                    float alpha = 1f - Mathf.Exp(-18f * dt);
                    ghost.RenderNetPos = Vector3.Lerp(ghost.RenderNetPos, desiredNetPos, alpha);
                    ghost.RenderRot = Quaternion.Slerp(ghost.RenderRot, desiredRot, alpha);
                }

                root.position = LocalCar.ToLocalPos(ghost.RenderNetPos);
                root.rotation = ghost.RenderRot;

                // Hide legacy 3D TextMesh nameplate so there is never a big floating sign blocking the road!
                if (ghost.PlateRenderer != null && ghost.PlateRenderer.enabled)
                    ghost.PlateRenderer.enabled = false;
            }
        }

        public void Dispose()
        {
            Clear();
            foreach (var go in _templates.Values) { try { if (go != null) UnityEngine.Object.Destroy(go); } catch { } }
            foreach (var go in _customBuilt.Values) { try { if (go != null) UnityEngine.Object.Destroy(go); } catch { } }
            _templates.Clear();
            _customBuilt.Clear();
            _appearances.Clear();
            foreach (var tex in _liveryCache.Values) { try { if (tex != null) UnityEngine.Object.Destroy(tex); } catch { } }
            _liveryCache.Clear();
            _liveryBuffers.Clear();
            _carSaves.Clear();
            _carSaveBuffers.Clear();
            try { if (_spawnAnchor != null) UnityEngine.Object.Destroy(_spawnAnchor); } catch { }
            try { if (_owHolder != null) UnityEngine.Object.Destroy(_owHolder); } catch { }
            _spawnAnchor = null;
            _owHolder = null;
        }
    }
}
