using System;
using System.Collections.Generic;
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
        private readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _failedCustom = new(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<SpawnJob> _spawnQueue = new();
        private readonly HashSet<string> _queuedKeys = new(StringComparer.OrdinalIgnoreCase);

        private Font _font;
        private SpawnJob _activeJob;
        private float _activeStartedAt;
        private IntPtr _lastBuiltPtr = IntPtr.Zero;
        private GameObject _spawnAnchor;
        private GameObject _owHolder;
        private PhysicMaterial _bodyPhysMat;
        private Texture2D _smokeTex;
        private Material _smokeMat;

        private enum JobStage
        {
            None,
            LoadingAssets,
            SpawningCar
        }

        private class SpawnJob
        {
            public string CacheKey;      // model name OR "p:{guid}:{partsHash}"
            public string PlayerGuid;    // non-null when building a player's customized car
            public string ModelKey;
            public CarAppearance Appearance;
            public JobStage Stage;
            public car_carOrigin Origin;
            public car_carOrigin.ModelType ModelType;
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
            Session.Log?.LogInfo($"Car appearance received from {guid}: {app.ModelName} ext={app.ExtSaveParts.Count}(full={app.HasCompleteExtScan}) whl={app.WhlSaveParts.Count}(full={app.HasCompleteWhlScan}) paint={app.MainPaint.ShortKey()}");

            // Update existing ghost paint/neon/removed parts immediately if already spawned
            if (_ghosts.TryGetValue(guid, out var ghost) && ghost.Root != null)
            {
                CarAppearance.ApplyPaintAndNeon(ghost.Root, app);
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
            else
            {
                QueueCustomBuild(guid, app);
            }
        }

        private void QueueCustomBuild(string guid, CarAppearance app)
        {
            string modelKey = CarCatalog.Resolve(app.ModelName);
            if (string.IsNullOrEmpty(modelKey)) return;
            string jobKey = $"p:{guid}:{app.PartsHash()}";
            if (_failedCustom.Contains(jobKey)) return;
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
            if (_ghosts.ContainsKey(guid)) return;
            var local = LocalCar.Car;
            if (!LocalCar.Alive(local)) return;

            _appearances.TryGetValue(guid, out var app);
            string resolvedKey = CarCatalog.Resolve(app != null && !string.IsNullOrEmpty(app.ModelName) ? app.ModelName : carName);

            GameObject source = null;
            string actualSource = null;
            string actualPartsHash = null;

            // 1. Prefer player's exact customized car (body mods + paint + rims + neon!)
            if (app != null)
            {
                string jobKey = $"p:{guid}:{app.PartsHash()}";
                if (_customBuilt.TryGetValue(jobKey, out var customGo) && LocalCar.Alive(customGo))
                {
                    source = customGo;
                    actualSource = resolvedKey;
                    actualPartsHash = app.PartsHash();
                }
                else
                {
                    QueueCustomBuild(guid, app);
                }
            }

            // 2. Fallback to stock model prefab cache while custom build finishes
            if (source == null)
            {
                source = TryPrefab(resolvedKey);
                if (source != null) actualSource = resolvedKey;
            }

            // 3. Last-resort temporary fallback to local car mesh
            if (source == null) source = local.gameObject;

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
                FullAppearanceHash = app?.FullHash(),
                FailedSource = (resolvedKey != null && _failed.Contains(resolvedKey)) ? resolvedKey : null,
                LastPacket = Time.realtimeSinceStartup,
                CollisionGraceUntil = Time.realtimeSinceStartup + 2.0f
            };

            StripAndSetupGhost(clone, ghost, guid, name);
            if (app != null) CarAppearance.ApplyPaintAndNeon(clone, app);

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
            _ghosts[guid] = ghost;
            Session.Log.LogInfo($"Spawned {name} (model={ghost.Source ?? "fallback"}, custom={actualPartsHash != null}, total {_ghosts.Count})");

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
                            if (isFront && !ln.Contains("neon") && !ln.Contains("under"))
                            {
                                lt.enabled = false;
                                ghost.HeadLights.Add(lt);
                            }
                        }
                    }

                    var custom = clone.GetComponent<CarLocalCustom>();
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
                            if (p.headlightFlares != null)
                                for (int j = 0; j < p.headlightFlares.Count; j++)
                                    if (p.headlightFlares[j] != null) ghost.HeadLightMeshes.Add(p.headlightFlares[j].gameObject);
                            if (p.runningMesh != null) ghost.HeadLightMeshes.Add(p.runningMesh);
                            if (p.brakeMesh != null) ghost.BrakeLightMeshes.Add(p.brakeMesh);
                            if (p.brakeFlares != null)
                                for (int j = 0; j < p.brakeFlares.Count; j++)
                                    if (p.brakeFlares[j] != null) ghost.BrakeLightMeshes.Add(p.brakeFlares[j].gameObject);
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
                }

                // Remote rear tire drift/burnout smoke emitters
                ghost.SmokeRL = CreateWheelSmoke(clone, "NRP_SmokeRL");
                ghost.SmokeRR = CreateWheelSmoke(clone, "NRP_SmokeRR");

                ghost.Plate = AddNameplate(name, clone.transform);
                if (ghost.Plate != null)
                {
                    ghost.Plate.color = MapRadar.ColorFor(guid);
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

        private ParticleSystem CreateWheelSmoke(GameObject carRoot, string name)
        {
            try
            {
                // 1. Try cloning the game's real asphalt tire smoke prefab first!
                try
                {
                    var gm = RCC_GroundMaterials.Instance;
                    if (gm != null && gm.frictions != null && gm.frictions.Length > 0 && gm.frictions[0]?.groundParticles != null)
                    {
                        var cloned = UnityEngine.Object.Instantiate(gm.frictions[0].groundParticles);
                        cloned.name = name;
                        cloned.transform.SetParent(carRoot.transform, false);
                        var cps = cloned.GetComponent<ParticleSystem>() ?? cloned.GetComponentInChildren<ParticleSystem>();
                        if (cps != null)
                        {
                            var cm = cps.main;
                            cm.loop = true;
                            cm.playOnAwake = false;
                            cm.simulationSpace = ParticleSystemSimulationSpace.World;
                            var ce = cps.emission;
                            ce.enabled = false;
                            cps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                            cloned.SetActive(true);
                            return cps;
                        }
                        UnityEngine.Object.Destroy(cloned);
                    }
                }
                catch { }

                // 2. Fallback: crisp procedural volumetric soft-grey tire smoke ParticleSystem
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
                            tex.SetPixel(x, y, new Color(0.92f, 0.93f, 0.95f, a));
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
                    _smokeMat.color = new Color(0.90f, 0.92f, 0.95f, 0.55f);
                }

                var go = new GameObject(name);
                go.transform.SetParent(carRoot.transform, false);
                var ps = go.AddComponent<ParticleSystem>();
                var main = ps.main;
                main.loop = true;
                main.playOnAwake = false;
                main.simulationSpace = ParticleSystemSimulationSpace.World;
                main.startLifetime = new ParticleSystem.MinMaxCurve(1.4f) { mode = ParticleSystemCurveMode.TwoConstants, constantMin = 1.1f, constantMax = 1.7f };
                main.startSize = new ParticleSystem.MinMaxCurve(1.4f) { mode = ParticleSystemCurveMode.TwoConstants, constantMin = 0.85f, constantMax = 2.0f };
                main.startSpeed = new ParticleSystem.MinMaxCurve(1.6f) { mode = ParticleSystemCurveMode.TwoConstants, constantMin = 1.0f, constantMax = 2.4f };
                main.gravityModifier = -0.14f;
                main.maxParticles = 240;
                main.startColor = new ParticleSystem.MinMaxGradient(new Color(0.88f, 0.90f, 0.94f, 0.42f));

                var em = ps.emission;
                em.enabled = false;
                em.rateOverTime = 48f;

                var sh = ps.shape;
                sh.enabled = true;
                sh.shapeType = ParticleSystemShapeType.Sphere;
                sh.radius = 0.25f;

                var colLife = ps.colorOverLifetime;
                colLife.enabled = true;
                var grad = new Gradient();
                grad.SetKeys(
                    new[] { new GradientColorKey(new Color(0.92f, 0.93f, 0.96f), 0f), new GradientColorKey(new Color(0.75f, 0.78f, 0.82f), 1f) },
                    new[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(0.45f, 0.15f), new GradientAlphaKey(0f, 1f) });
                var mmg = colLife.color;
                mmg.mode = ParticleSystemGradientMode.Gradient;
                mmg.gradient = grad;
                colLife.color = mmg;

                var szLife = ps.sizeOverLifetime;
                szLife.enabled = true;
                var szCurve = szLife.size;
                szCurve.mode = ParticleSystemCurveMode.Curve;
                szCurve.curveMultiplier = 1f;
                szCurve.curve = new AnimationCurve(new Keyframe(0f, 0.55f), new Keyframe(1f, 2.1f));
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
                var local = LocalCar.Car;
                if (mgr != null && LocalCar.Alive(local))
                    mgr.activePlayerVehicle = local;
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

            if (_failed.Contains(key)) return null;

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

        public bool NeedsCustomRebuild(GhostCar ghost, string carName)
        {
            if (ghost == null) return false;
            if (_appearances.TryGetValue(ghost.Guid, out var app))
            {
                string partsHash = app.PartsHash();
                if (ghost.PartsHash != partsHash)
                {
                    string jobKey = $"p:{ghost.Guid}:{partsHash}";
                    if (_customBuilt.TryGetValue(jobKey, out var built) && LocalCar.Alive(built)) return true;
                    QueueCustomBuild(ghost.Guid, app);
                }
                return false;
            }
            string wanted = CarCatalog.Resolve(carName);
            return !string.IsNullOrEmpty(wanted) && ghost.Source != wanted && ghost.FailedSource != wanted && HasPrefab(wanted);
        }

        private void PollCarSpawns()
        {
            var god = GodConstant.Instance;
            var parent = god != null ? god.carParent : null;
            if (parent == null) return;

            if (_activeJob != null)
            {
                if (_activeJob.Stage == JobStage.LoadingAssets)
                {
                    bool busy = false;
                    try { busy = parent.loading_custom; } catch { }
                    if (!busy && (Time.realtimeSinceStartup - _activeStartedAt) > 0.15f)
                    {
                        try
                        {
                            if (_owHolder != null) { try { UnityEngine.Object.Destroy(_owHolder); } catch { } _owHolder = null; }
                            _owHolder = new GameObject("NRP_OverwriteHolder");
                            UnityEngine.Object.DontDestroyOnLoad(_owHolder);
                            var ow = CarAppearance.BuildOverwriteFromLoadedAssets(
                                _owHolder, parent, _activeJob.Origin, _activeJob.ModelType, _activeJob.Appearance);
                            parent.ShopCarSpawn_result = null;
                            var routine = parent.ShopCarSpawn(ow, CarParent.CarSetupType.working_hinges, _spawnAnchor.transform, true, false);
                            if (routine != null)
                            {
                                _activeJob.Stage = JobStage.SpawningCar;
                                _activeStartedAt = Time.realtimeSinceStartup;
                                parent.StartCoroutine(routine);
                                return;
                            }
                        }
                        catch (Exception e)
                        {
                            Session.Log?.LogWarning("Custom ShopCarSpawn start failed: " + e.Message);
                        }
                        _failedCustom.Add(_activeJob.CacheKey);
                        if (_owHolder != null) { try { UnityEngine.Object.Destroy(_owHolder); } catch { } _owHolder = null; }
                        _activeJob = null;
                        RestoreActivePlayerVehicle();
                        return;
                    }
                    if (Time.realtimeSinceStartup - _activeStartedAt > 14f)
                    {
                        Session.Log?.LogWarning("load_customization timeout: " + _activeJob.CacheKey);
                        _failedCustom.Add(_activeJob.CacheKey);
                        _activeJob = null;
                        RestoreActivePlayerVehicle();
                    }
                    return;
                }

                GameObject built = null;
                try
                {
                    built = _activeJob.Appearance != null
                        ? (parent.ShopCarSpawn_result ?? parent.playerOWSpawn_result)
                        : parent.StockCarSpawn_result;
                }
                catch { }

                if (built != null && built.Pointer != _lastBuiltPtr)
                {
                    _lastBuiltPtr = built.Pointer;
                    CacheTemplate(_activeJob, built);
                    try
                    {
                        parent.playerOWSpawn_result = null;
                        parent.ShopCarSpawn_result = null;
                        parent.StockCarSpawn_result = null;
                    }
                    catch { }
                    if (_owHolder != null) { try { UnityEngine.Object.Destroy(_owHolder); } catch { } _owHolder = null; }
                    _activeJob = null;
                    RestoreActivePlayerVehicle();
                    return;
                }

                if (Time.realtimeSinceStartup - _activeStartedAt > 14f)
                {
                    Session.Log.LogWarning("Car build timeout: " + _activeJob.CacheKey);
                    if (_activeJob.Appearance != null)
                    {
                        _failedCustom.Add(_activeJob.CacheKey);
                        _activeJob = null;
                        if (_owHolder != null) { try { UnityEngine.Object.Destroy(_owHolder); } catch { } _owHolder = null; }
                    }
                    else
                    {
                        var origin = CarCatalog.FindOrigin(_activeJob.ModelKey);
                        if (origin != null && origin.carOrigin_chassis != null)
                            _templates[_activeJob.ModelKey] = origin.carOrigin_chassis.gameObject;
                        else
                            _failed.Add(_activeJob.ModelKey);
                        _activeJob = null;
                    }
                    RestoreActivePlayerVehicle();
                }
                return;
            }

            if (_spawnQueue.Count == 0) return;
            try { if (parent.loading_custom) return; } catch { }

            var job = _spawnQueue.Dequeue();
            _queuedKeys.Remove(job.CacheKey);

            // Prevent rebuilding/spamming already-cached templates!
            if (job.Appearance != null)
            {
                if (_customBuilt.TryGetValue(job.CacheKey, out var exCustom) && LocalCar.Alive(exCustom)) return;
            }
            else
            {
                if (_templates.TryGetValue(job.ModelKey, out var exStock) && LocalCar.Alive(exStock)) return;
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
                if (job.Appearance != null && (job.Appearance.HasCompleteExtScan || job.Appearance.HasCompleteWhlScan))
                {
                    var origin = CarCatalog.FindOrigin(job.ModelKey);
                    if (origin != null)
                    {
                        job.Origin = origin;
                        job.ModelType = mt;
                        var frontEnd = job.Appearance.FrontEndChassis != 0
                            ? (car_carOrigin.ChassisType)job.Appearance.FrontEndChassis
                            : origin.chassisType;
                        var engType = default(CarEngine.EngineType);
                        try
                        {
                            if (origin.carOrigin_engines != null && origin.carOrigin_engines.Count > 0 && origin.carOrigin_engines[0] != null)
                                engType = origin.carOrigin_engines[0].engineType;
                        }
                        catch { }

                        var loadRoutine = parent.load_customization(origin, frontEnd, engType, CarParent.ParentType._all);
                        if (loadRoutine != null)
                        {
                            job.Stage = JobStage.LoadingAssets;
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
                job.Appearance = null;
                if (_templates.TryGetValue(job.ModelKey, out var alreadyStock) && LocalCar.Alive(alreadyStock))
                    return;
                var routine = parent.StockCarSpawn(mt, CarParent.CarSetupType.working_hinges, _spawnAnchor.transform, true, false, false);

                if (routine != null)
                {
                    job.Stage = JobStage.SpawningCar;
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
                if (_owHolder != null) { try { UnityEngine.Object.Destroy(_owHolder); } catch { } _owHolder = null; }
                _activeJob = null;
            }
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

                built.name = "NRP_Template_" + job.CacheKey;
                built.transform.SetParent(null, true);
                built.transform.position = new Vector3(0f, -500f, 0f);
                built.SetActive(false);
                UnityEngine.Object.DontDestroyOnLoad(built);

                if (job.Appearance != null)
                {
                    CarAppearance.ApplyPaintAndNeon(built, job.Appearance);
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
                _failed.Add(job.ModelKey);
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

            ghost.LastSeq = st.Seq;
            ghost.HasSeq = true;
            ghost.TargetPosition = st.Position;
            ghost.TargetRotation = st.Rotation;
            ghost.Velocity = st.Velocity;
            ghost.SmoothVelocity = ghost.SmoothVelocity.sqrMagnitude < 0.01f
                ? st.Velocity
                : Vector3.Lerp(ghost.SmoothVelocity, st.Velocity, 0.55f);
            ghost.TargetSteer = st.Steer;
            ghost.LightsOn = (st.Flags & CarFlags.Lights) != 0;
            ghost.Braking = st.Brake > 0.1f;
            ghost.Drifting = (st.Flags & CarFlags.Drift) != 0 || ((st.Flags & CarFlags.Handbrake) != 0 && st.Velocity.magnitude > 4f);
            ghost.GasInput = st.Gas;
            ghost.LastPacket = now;
            if (ghost.Plate != null && !string.IsNullOrEmpty(st.CarName))
            {
                try { ghost.Plate.text = ghost.Name + "\n" + CarCatalog.DisplayName(st.CarName); } catch { }
            }
        }

        public void Tick(float dt)
        {
            PollCarSpawns();
            if (_ghosts.Count == 0) return;
            if (!LocalCar.IsDriving) return;
            dt = Mathf.Clamp(dt, 0.001f, 0.05f);
            var cam = Camera.main;
            var localCar = LocalCar.Car;
            Vector3 localPos = LocalCar.Alive(localCar) ? localCar.transform.position : Vector3.zero;
            float now = Time.realtimeSinceStartup;

            foreach (var ghost in _ghosts.Values)
            {
                if (ghost == null || !LocalCar.Alive(ghost.Root)) continue;
                // Tight dead-reckoning (max 0.08s at 30Hz) so cars NEVER overshoot into walls on fast highway curves!
                float age = Mathf.Clamp((float)(now - ghost.LastPacket), 0f, 0.08f);
                // Convert map-invariant network position to local Unity space (immune to floatingPoint_correction!)
                Vector3 predicted = LocalCar.ToLocalPos(ghost.TargetPosition + ghost.SmoothVelocity * (age * 0.7f));

                var root = ghost.Root.transform;
                float dist = Vector3.Distance(root.position, predicted);
                float speed = ghost.SmoothVelocity.magnitude;

                if (dist > 35f)
                {
                    root.position = predicted;
                    root.rotation = ghost.TargetRotation;
                    ghost.CollisionGraceUntil = Math.Max(ghost.CollisionGraceUntil, now + 1.5f);
                }
                else
                {
                    float posStiff = Mathf.Lerp(10f, 18f, Mathf.Clamp01(speed / 55f));
                    float rotStiff = Mathf.Lerp(12f, 20f, Mathf.Clamp01(speed / 55f));
                    root.position = Vector3.Lerp(root.position, predicted, 1f - Mathf.Exp(-posStiff * dt));
                    root.rotation = Quaternion.Slerp(root.rotation, ghost.TargetRotation, 1f - Mathf.Exp(-rotStiff * dt));
                }

                // Enable solid chassis collider once grace period expires and cars aren't overlapping
                if (ghost.BodyCollider != null)
                {
                    bool shouldCollide = now >= ghost.CollisionGraceUntil;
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
                Quaternion frontRot = Quaternion.Euler(ghost.WheelSpin, ghost.SmoothSteer * 30f, 0f);
                Quaternion rearRot = Quaternion.Euler(ghost.WheelSpin, 0f, 0f);

                if (ghost.FrontLeft != null) ghost.FrontLeft.localRotation = frontRot;
                if (ghost.FrontRight != null) ghost.FrontRight.localRotation = frontRot;
                if (ghost.RearLeft != null) ghost.RearLeft.localRotation = rearRot;
                if (ghost.RearRight != null) ghost.RearRight.localRotation = rearRot;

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

                // Remote rear tire drift / handbrake / burnout smoke
                float lateral = Mathf.Abs(Vector3.Dot(ghost.SmoothVelocity, root.right));
                bool burnout = ghost.GasInput > 0.65f && speed > 0.4f && speed < 8f;
                bool smoking = ghost.Drifting || (lateral > 2.6f && speed > 5.5f) || burnout;
                Vector3 rlPos = ghost.RearLeft != null ? ghost.RearLeft.position - Vector3.up * 0.22f : root.TransformPoint(new Vector3(-0.82f, 0.15f, -1.35f));
                Vector3 rrPos = ghost.RearRight != null ? ghost.RearRight.position - Vector3.up * 0.22f : root.TransformPoint(new Vector3(0.82f, 0.15f, -1.35f));
                UpdateWheelSmoke(ghost.SmokeRL, rlPos, smoking);
                UpdateWheelSmoke(ghost.SmokeRR, rrPos, smoking);

                var plate = root.Find("nameplate");
                if (plate != null && cam != null)
                {
                    plate.rotation = Quaternion.LookRotation(plate.position - cam.transform.position);
                    if (ghost.PlateRenderer != null)
                    {
                        Vector3 toPlate = plate.position - cam.transform.position;
                        bool inFront = Vector3.Dot(cam.transform.forward, toPlate) > 0f;
                        ghost.PlateRenderer.enabled = inFront && toPlate.magnitude < 140f;
                    }
                }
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
            try { if (_spawnAnchor != null) UnityEngine.Object.Destroy(_spawnAnchor); } catch { }
            try { if (_owHolder != null) UnityEngine.Object.Destroy(_owHolder); } catch { }
            _spawnAnchor = null;
            _owHolder = null;
        }
    }
}
