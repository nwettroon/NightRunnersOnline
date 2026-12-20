using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using NightRunnersOnline.Core;
using UnityEngine;
using UnityEngine.Rendering;

namespace NightRunnersOnline.Game
{
    public enum WeatherMode : byte
    {
        NightDefault = 0,
        RainyNight = 1,
        RainyMorning = 2
    }

    /// <summary>
    /// Leader-controlled synchronized weather system calibrated specifically for NIGHT-RUNNERS PROLOGUE:
    /// - NEVER touches RenderSettings.skybox, sun, ambient*, PostProcessVolume, or GodConstant so returning
    ///   to NightDefault ALWAYS restores the 100% pixel-identical original game lighting (zero black screen!).
    /// - RainyNight & RainyMorning BOTH feature:
    ///   * Wet reflective asphalt road materials (auto-applied to streamed city roads, cleanly restored!)
    ///   * Live car-following ReflectionProbe reflecting moving streetlights, neon, and skyscrapers
    ///   * Animated flat horizontal raindrop puddle ripples across the wet road around the car
    ///   * 3D diagonal rain streaks + soft looping rain ambience audio
    /// </summary>
    public static class WeatherManager
    {
        public static WeatherMode CurrentMode { get; private set; } = WeatherMode.NightDefault;

        public static string DisplayName(WeatherMode m) => m switch
        {
            WeatherMode.RainyNight => "RAINY NIGHT",
            WeatherMode.RainyMorning => "RAINY MORNING",
            _ => "NIGHT (DEFAULT)"
        };

        public static WeatherMode NextMode(WeatherMode m) => m switch
        {
            WeatherMode.NightDefault => WeatherMode.RainyNight,
            WeatherMode.RainyNight => WeatherMode.RainyMorning,
            _ => WeatherMode.NightDefault
        };

        private static bool _hasSnapshot;
        private static bool _origFog;
        private static FogMode _origFogMode;
        private static Color _origFogColor;
        private static float _origFogDensity;
        private static float _origFogStart;
        private static float _origFogEnd;
        private static float _origReflectionIntensity;

        private class SavedRoadMat
        {
            public Material Mat;
            public bool HasGloss; public float Gloss;
            public bool HasSmooth; public float Smooth;
            public bool HasGlossScale; public float GlossScale;
            public bool HasMetal; public float Metal;
            public bool HasShininess; public float Shininess;
            public bool HasColor; public Color Color;
            public bool HasSpecColor; public Color SpecColor;
        }
        private static readonly Dictionary<IntPtr, SavedRoadMat> _wetMaterials = new();
        private static readonly HashSet<IntPtr> _scannedRenderers = new();
        private static float _wetScanTimer;
        private static bool _loggedWetStats;

        private static GameObject _root;
        private static GameObject _cloudDome;
        private static Material _cloudMat;
        private static GameObject _rainGo;
        private static ParticleSystem _rainPs;
        private static GameObject _splashGo;
        private static GameObject _probeGo;
        private static ReflectionProbe _wetProbe;
        private static float _probeTimer;
        private static Light _morningSun;
        private static Light _morningFill;
        private static AudioSource _rainAudio;
        private static Texture2D _cloudTex;
        private static Texture2D _rainDropTex;
        private static Texture2D _rippleTex;
        private static AudioClip _rainClip;
        private static float _cloudScrollU;
        private static string _lastScene = "";
        private static WeatherMode _builtForMode = WeatherMode.NightDefault;

        private static readonly string[] RoadKeywords =
        {
            "road", "asphalt", "tarmac", "street", "highway", "pave", "ground",
            "curb", "floor", "bridge", "parking", "wangan", "express", "road_seamless", "dragroad"
        };
        private static readonly string[] ExcludeKeywords =
        {
            "gps", "minimap", "sky", "glass", "window", "sign", "light", "neon", "wheel", "tire", "rim", "nrp_weather", "nrp_rain", "nrp_cloud", "nrp_guide"
        };

        public static void SetLocal(WeatherMode mode, bool notify = true)
        {
            if (mode != WeatherMode.RainyNight && mode != WeatherMode.RainyMorning)
                mode = WeatherMode.NightDefault;

            bool changed = mode != CurrentMode;
            CurrentMode = mode;

            if (mode == WeatherMode.NightDefault)
            {
                DestroyWeatherObjects();
                RestoreWetRoadMaterials();
                RestoreSnapshot();
                if (notify && changed) Session.Say("Weather: Night (Default)", 4f);
                return;
            }

            CaptureSnapshotIfNeeded();

            if (_root == null || _builtForMode != mode)
            {
                DestroyWeatherObjects();
                BuildWeatherObjects(mode);
            }

            _wetScanTimer = 0f;
            ScanAndWetRoads();

            if (mode == WeatherMode.RainyNight)
            {
                ApplyRainyNight();
                if (notify && changed) Session.Say("Weather: Rainy Night", 4f);
            }
            else
            {
                ApplyRainyMorning();
                if (notify && changed) Session.Say("Weather: Rainy Morning", 4f);
            }
        }

        public static void Shutdown()
        {
            DestroyWeatherObjects();
            RestoreWetRoadMaterials();
            if (_hasSnapshot) RestoreSnapshot();
            CurrentMode = WeatherMode.NightDefault;
        }

        public static void Update()
        {
            string scene = "";
            try { scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? ""; } catch { }
            if (!string.IsNullOrEmpty(scene) && scene != _lastScene)
            {
                _lastScene = scene;
                _hasSnapshot = false;
                _wetMaterials.Clear();
                _scannedRenderers.Clear();
                _loggedWetStats = false;
                DestroyWeatherObjects();
                if (CurrentMode != WeatherMode.NightDefault)
                {
                    CaptureSnapshotIfNeeded();
                    BuildWeatherObjects(CurrentMode);
                    ScanAndWetRoads();
                    if (CurrentMode == WeatherMode.RainyNight) ApplyRainyNight();
                    else ApplyRainyMorning();
                }
            }

            if (CurrentMode == WeatherMode.NightDefault) return;

            if (_root == null || _builtForMode != CurrentMode)
            {
                DestroyWeatherObjects();
                BuildWeatherObjects(CurrentMode);
                ScanAndWetRoads();
            }

            // Periodically wet newly streamed Tokyo sceneZone highway tiles as you drive!
            _wetScanTimer += Time.unscaledDeltaTime;
            if (_wetScanTimer >= 2.5f)
            {
                _wetScanTimer = 0f;
                ScanAndWetRoads();
            }

            if (CurrentMode == WeatherMode.RainyMorning)
            {
                ApplyRainyMorning();
                if (_cloudMat != null)
                {
                    _cloudScrollU = (_cloudScrollU + Time.unscaledDeltaTime * 0.005f) % 1f;
                    try { _cloudMat.mainTextureOffset = new Vector2(_cloudScrollU, 0f); } catch { }
                }
            }
            else
            {
                ApplyRainyNight();
            }

            var cam = Camera.main;
            var car = LocalCar.Car;
            Vector3 anchorPos = cam != null ? cam.transform.position : Vector3.zero;
            Vector3 roadAnchor = LocalCar.Alive(car) ? car.transform.position : anchorPos;

            if (cam != null)
            {
                Vector3 fwd = cam.transform.forward;
                fwd.y = 0f;
                if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.forward;
                else fwd.Normalize();

                if (_cloudDome != null)
                {
                    _cloudDome.transform.position = anchorPos;
                    float safeRadius = Mathf.Clamp(cam.farClipPlane * 0.80f, 220f, 920f);
                    _cloudDome.transform.localScale = Vector3.one * safeRadius;
                }

                if (_rainGo != null)
                    _rainGo.transform.position = anchorPos + fwd * 10f + Vector3.up * 16f;
            }

            // Keep flat raindrop puddle ripples right on the wet road around the car
            if (_splashGo != null)
            {
                float groundY = roadAnchor.y + 0.05f;
                _splashGo.transform.position = new Vector3(roadAnchor.x, groundY, roadAnchor.z);
            }

            // Keep live ReflectionProbe hovering right over the car & refresh gently every 0.30s
            if (_probeGo != null && _wetProbe != null)
            {
                _probeGo.transform.position = roadAnchor + Vector3.up * 1.4f;
                _probeTimer += Time.unscaledDeltaTime;
                if (_probeTimer >= 0.30f)
                {
                    _probeTimer = 0f;
                    try { _wetProbe.RenderProbe(); } catch { }
                }
            }
        }

        // ---------------- Wet Road Materials ----------------

        private static bool ContainsAny(string haystack, string[] needles)
        {
            if (string.IsNullOrEmpty(haystack)) return false;
            for (int i = 0; i < needles.Length; i++)
                if (haystack.Contains(needles[i])) return true;
            return false;
        }

        private static bool IsRoadRenderer(MeshRenderer mr, Transform roadCollidersRoot)
        {
            if (mr == null || mr.gameObject == null) return false;
            if (!mr.enabled || !mr.gameObject.activeInHierarchy) return false;

            // Skip cars & remote ghosts
            try
            {
                if (mr.GetComponentInParent<CarLocalCustom>() != null) return false;
                if (mr.GetComponentInParent<RCC_CarControllerV3>() != null) return false;
                if (mr.GetComponentInParent<Canvas>() != null) return false;
                if (mr.GetComponent<TextMesh>() != null) return false;
            }
            catch { }

            string objName = (mr.gameObject.name ?? "").ToLowerInvariant();
            string parentName = (mr.transform.parent != null ? mr.transform.parent.name ?? "" : "").ToLowerInvariant();
            if (ContainsAny(objName, ExcludeKeywords) || ContainsAny(parentName, ExcludeKeywords)) return false;
            if (objName.StartsWith("nrp_") && !objName.Contains("road")) return false;

            if (roadCollidersRoot != null && mr.transform.IsChildOf(roadCollidersRoot)) return true;
            if (ContainsAny(objName, RoadKeywords) || ContainsAny(parentName, RoadKeywords)) return true;

            try
            {
                var mats = mr.sharedMaterials;
                if (mats != null)
                {
                    for (int i = 0; i < mats.Length; i++)
                    {
                        var m = mats[i];
                        if (m == null) continue;
                        string mn = (m.name ?? "").ToLowerInvariant();
                        if (ContainsAny(mn, ExcludeKeywords)) continue;
                        if (ContainsAny(mn, RoadKeywords)) return true;
                    }
                }
            }
            catch { }

            return false;
        }

        private static void ScanAndWetRoads()
        {
            try
            {
                Transform roadColRoot = null;
                try
                {
                    var ds = LocalCar.DrivingScene;
                    if (LocalCar.Alive(ds) && ds.roadColliders != null)
                        roadColRoot = ds.roadColliders.transform;
                }
                catch { }

                var renderers = UnityEngine.Object.FindObjectsOfType<MeshRenderer>();
                if (renderers == null) return;

                int newlyWet = 0;
                string sampleShader = "";
                for (int i = 0; i < renderers.Length; i++)
                {
                    var mr = renderers[i];
                    if (mr == null) continue;
                    if (!_scannedRenderers.Add(mr.Pointer)) continue;
                    if (!IsRoadRenderer(mr, roadColRoot)) continue;

                    var mats = mr.sharedMaterials;
                    if (mats == null) continue;
                    for (int m = 0; m < mats.Length; m++)
                    {
                        var mat = mats[m];
                        if (mat == null || _wetMaterials.ContainsKey(mat.Pointer)) continue;
                        if (sampleShader.Length == 0 && mat.shader != null) sampleShader = mat.shader.name ?? "";
                        ApplyWetToMaterial(mat);
                        newlyWet++;
                    }
                }

                if (!_loggedWetStats && newlyWet > 0)
                {
                    _loggedWetStats = true;
                    Session.Log?.LogInfo($"Wet roads applied: {_wetMaterials.Count} materials (sample shader='{sampleShader}')");
                }
            }
            catch (Exception e)
            {
                Session.Log?.LogWarning("ScanAndWetRoads: " + e.Message);
            }
        }

        private static void ApplyWetToMaterial(Material mat)
        {
            try
            {
                var saved = new SavedRoadMat { Mat = mat };

                if (mat.HasProperty("_Glossiness"))
                {
                    saved.HasGloss = true;
                    saved.Gloss = mat.GetFloat("_Glossiness");
                    mat.SetFloat("_Glossiness", 0.90f);
                }
                if (mat.HasProperty("_Smoothness"))
                {
                    saved.HasSmooth = true;
                    saved.Smooth = mat.GetFloat("_Smoothness");
                    mat.SetFloat("_Smoothness", 0.90f);
                }
                if (mat.HasProperty("_GlossMapScale"))
                {
                    saved.HasGlossScale = true;
                    saved.GlossScale = mat.GetFloat("_GlossMapScale");
                    mat.SetFloat("_GlossMapScale", 0.92f);
                }
                if (mat.HasProperty("_Metallic"))
                {
                    saved.HasMetal = true;
                    saved.Metal = mat.GetFloat("_Metallic");
                    mat.SetFloat("_Metallic", Mathf.Max(saved.Metal, 0.28f));
                }
                if (mat.HasProperty("_Shininess"))
                {
                    saved.HasShininess = true;
                    saved.Shininess = mat.GetFloat("_Shininess");
                    mat.SetFloat("_Shininess", 0.92f);
                }
                if (mat.HasProperty("_SpecColor"))
                {
                    saved.HasSpecColor = true;
                    saved.SpecColor = mat.GetColor("_SpecColor");
                    mat.SetColor("_SpecColor", new Color(0.74f, 0.80f, 0.88f, 1f));
                }
                if (mat.HasProperty("_Color"))
                {
                    saved.HasColor = true;
                    saved.Color = mat.GetColor("_Color");
                    // Darken asphalt slightly so it looks genuinely rain-soaked!
                    mat.SetColor("_Color", new Color(saved.Color.r * 0.68f, saved.Color.g * 0.68f, saved.Color.b * 0.68f, saved.Color.a));
                }

                try { mat.EnableKeyword("_SPECULARHIGHLIGHTS_ON"); } catch { }
                try { mat.EnableKeyword("_GLOSSYREFLECTIONS_ON"); } catch { }

                _wetMaterials[mat.Pointer] = saved;
            }
            catch { }
        }

        private static void RestoreWetRoadMaterials()
        {
            foreach (var s in _wetMaterials.Values)
            {
                try
                {
                    var mat = s.Mat;
                    if (mat == null || !LocalCar.Alive(mat)) continue;
                    if (s.HasGloss) mat.SetFloat("_Glossiness", s.Gloss);
                    if (s.HasSmooth) mat.SetFloat("_Smoothness", s.Smooth);
                    if (s.HasGlossScale) mat.SetFloat("_GlossMapScale", s.GlossScale);
                    if (s.HasMetal) mat.SetFloat("_Metallic", s.Metal);
                    if (s.HasShininess) mat.SetFloat("_Shininess", s.Shininess);
                    if (s.HasSpecColor) mat.SetColor("_SpecColor", s.SpecColor);
                    if (s.HasColor) mat.SetColor("_Color", s.Color);
                }
                catch { }
            }
            _wetMaterials.Clear();
            _scannedRenderers.Clear();
            _loggedWetStats = false;
        }

        // ---------------- Snapshot / Atmosphere ----------------

        private static void CaptureSnapshotIfNeeded()
        {
            if (_hasSnapshot) return;
            try
            {
                _origFog = RenderSettings.fog;
                _origFogMode = RenderSettings.fogMode;
                _origFogColor = RenderSettings.fogColor;
                _origFogDensity = RenderSettings.fogDensity;
                _origFogStart = RenderSettings.fogStartDistance;
                _origFogEnd = RenderSettings.fogEndDistance;
                _origReflectionIntensity = RenderSettings.reflectionIntensity;
                _hasSnapshot = true;

                Session.Log?.LogInfo(
                    $"Weather snapshot: fog={_origFog} mode={_origFogMode} col={_origFogColor} " +
                    $"dens={_origFogDensity:F4} start={_origFogStart:F1} end={_origFogEnd:F1} refl={_origReflectionIntensity:F2}");
            }
            catch (Exception e)
            {
                Session.Log?.LogWarning("Weather capture snapshot: " + e.Message);
            }
        }

        private static void RestoreSnapshot()
        {
            if (!_hasSnapshot) return;
            try
            {
                RenderSettings.reflectionIntensity = _origReflectionIntensity;

                if (_origFog && _origFogMode == FogMode.Linear && _origFogEnd <= _origFogStart + 1f)
                {
                    RenderSettings.fog = false;
                }
                else
                {
                    RenderSettings.fog = _origFog;
                    RenderSettings.fogMode = _origFogMode;
                    RenderSettings.fogColor = _origFogColor;
                    RenderSettings.fogDensity = _origFogDensity;
                    if (_origFogEnd > _origFogStart + 1f)
                    {
                        RenderSettings.fogStartDistance = _origFogStart;
                        RenderSettings.fogEndDistance = _origFogEnd;
                    }
                }
            }
            catch (Exception e)
            {
                Session.Log?.LogWarning("Weather restore snapshot: " + e.Message);
            }
            _hasSnapshot = false;
        }

        private static void ApplyRainyNight()
        {
            try
            {
                RenderSettings.reflectionIntensity = 1.45f;
                if (_origFog && _origFogMode == FogMode.Linear && _origFogEnd <= _origFogStart + 1f)
                    RenderSettings.fog = false;
                else
                {
                    RenderSettings.fog = _origFog;
                    RenderSettings.fogMode = _origFogMode;
                    RenderSettings.fogColor = _origFogColor;
                    RenderSettings.fogDensity = _origFogDensity;
                    if (_origFogEnd > _origFogStart + 1f)
                    {
                        RenderSettings.fogStartDistance = _origFogStart;
                        RenderSettings.fogEndDistance = _origFogEnd;
                    }
                }
            }
            catch { }
        }

        private static void ApplyRainyMorning()
        {
            try
            {
                RenderSettings.fog = true;
                RenderSettings.fogMode = FogMode.Linear;
                RenderSettings.fogColor = new Color(0.38f, 0.44f, 0.52f, 1f);
                RenderSettings.fogStartDistance = 110f;
                RenderSettings.fogEndDistance = 720f;
                RenderSettings.reflectionIntensity = 1.50f;
            }
            catch { }
        }

        private static void BuildWeatherObjects(WeatherMode mode)
        {
            _builtForMode = mode;
            _root = new GameObject("NRP_WeatherRoot");
            UnityEngine.Object.DontDestroyOnLoad(_root);

            if (mode == WeatherMode.RainyMorning)
            {
                EnsureCloudTexture();

                _cloudDome = new GameObject("NRP_CloudDome");
                _cloudDome.transform.SetParent(_root.transform, false);
                var mf = _cloudDome.AddComponent<MeshFilter>();
                mf.sharedMesh = BuildInvertedSphereMesh(1f, 32, 18);
                var mr = _cloudDome.AddComponent<MeshRenderer>();
                var skyShader = Shader.Find("Sprites/Default") ?? Shader.Find("Particles/Alpha Blended") ?? Shader.Find("Unlit/Transparent");
                _cloudMat = new Material(skyShader)
                {
                    color = Color.white,
                    mainTexture = _cloudTex
                };
                mr.sharedMaterial = _cloudMat;
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;

                var sunGo = new GameObject("NRP_MorningSun");
                sunGo.transform.SetParent(_root.transform, false);
                sunGo.transform.rotation = Quaternion.Euler(52f, 135f, 0f);
                _morningSun = sunGo.AddComponent<Light>();
                _morningSun.type = LightType.Directional;
                _morningSun.color = new Color(0.74f, 0.83f, 0.96f, 1f);
                _morningSun.intensity = 0.58f;
                _morningSun.shadows = LightShadows.None;

                var fillGo = new GameObject("NRP_MorningFill");
                fillGo.transform.SetParent(_root.transform, false);
                fillGo.transform.rotation = Quaternion.Euler(22f, 315f, 0f);
                _morningFill = fillGo.AddComponent<Light>();
                _morningFill.type = LightType.Directional;
                _morningFill.color = new Color(0.62f, 0.72f, 0.86f, 1f);
                _morningFill.intensity = 0.24f;
                _morningFill.shadows = LightShadows.None;
            }

            // Live ReflectionProbe so wet streets reflect streetlights, neon, cars & skyscrapers in real time!
            try
            {
                _probeGo = new GameObject("NRP_WetRoadProbe");
                _probeGo.transform.SetParent(_root.transform, false);
                _wetProbe = _probeGo.AddComponent<ReflectionProbe>();
                _wetProbe.mode = ReflectionProbeMode.Realtime;
                _wetProbe.refreshMode = ReflectionProbeRefreshMode.ViaScripting;
                _wetProbe.timeSlicingMode = ReflectionProbeTimeSlicingMode.IndividualFaces;
                _wetProbe.resolution = 128;
                _wetProbe.size = new Vector3(140f, 50f, 140f);
                _wetProbe.intensity = mode == WeatherMode.RainyMorning ? 1.55f : 1.75f;
                _wetProbe.boxProjection = true;
                _probeTimer = 0.30f;
            }
            catch (Exception e) { Session.Log?.LogWarning("WetRoadProbe: " + e.Message); }

            // 3D Rain streaks
            EnsureRainDropTexture();
            _rainGo = new GameObject("NRP_RainParticles");
            _rainGo.transform.SetParent(_root.transform, false);
            _rainPs = _rainGo.AddComponent<ParticleSystem>();
            ConfigureRainParticles(_rainGo, _rainPs, mode == WeatherMode.RainyMorning);

            // Flat expanding raindrop puddle ripples across the wet road around the car
            EnsureRippleTexture();
            _splashGo = new GameObject("NRP_RainSplashes");
            _splashGo.transform.SetParent(_root.transform, false);
            var splashPs = _splashGo.AddComponent<ParticleSystem>();
            ConfigureSplashParticles(_splashGo, splashPs, mode == WeatherMode.RainyMorning);

            // Looping soft rain ambience audio
            try
            {
                EnsureRainAudioClip();
                _rainAudio = _root.AddComponent<AudioSource>();
                _rainAudio.clip = _rainClip;
                _rainAudio.loop = true;
                _rainAudio.spatialBlend = 0f;
                _rainAudio.volume = mode == WeatherMode.RainyMorning ? 0.16f : 0.13f;
                _rainAudio.Play();
            }
            catch { }

            Session.Log?.LogInfo($"Weather applied: {DisplayName(mode)} (wet roads + live probe + ripples + rain)");
        }

        private static void ConfigureRainParticles(GameObject go, ParticleSystem ps, bool morning)
        {
            var main = ps.main;
            main.loop = true;
            main.playOnAwake = true;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.startLifetime = 0.90f;
            main.startSpeed = 0f;
            main.startSize = morning ? 0.052f : 0.048f;
            main.maxParticles = morning ? 1600 : 1400;
            main.startColor = new ParticleSystem.MinMaxGradient(
                morning ? new Color(0.76f, 0.84f, 0.94f, 0.42f) : new Color(0.76f, 0.85f, 0.96f, 0.38f));

            var emission = ps.emission;
            emission.enabled = true;
            emission.rateOverTime = morning ? 950f : 780f;

            var shape = ps.shape;
            shape.enabled = true;
            shape.shapeType = ParticleSystemShapeType.Box;
            shape.scale = new Vector3(44f, 2f, 44f);

            var vel = ps.velocityOverLifetime;
            vel.enabled = true;
            vel.space = ParticleSystemSimulationSpace.World;
            vel.x = new ParticleSystem.MinMaxCurve(morning ? -4.0f : -2.5f);
            vel.y = new ParticleSystem.MinMaxCurve(-36f);
            vel.z = new ParticleSystem.MinMaxCurve(-2.0f);

            var pr = go.GetComponent<ParticleSystemRenderer>();
            if (pr != null)
            {
                pr.renderMode = ParticleSystemRenderMode.Stretch;
                pr.lengthScale = morning ? 7.0f : 6.5f;
                pr.velocityScale = 0.08f;
                var shader = Shader.Find("Particles/Alpha Blended")
                          ?? Shader.Find("Legacy Shaders/Particles/Alpha Blended")
                          ?? Shader.Find("Sprites/Default");
                var mat = new Material(shader);
                mat.mainTexture = _rainDropTex;
                mat.color = morning ? new Color(0.80f, 0.88f, 0.96f, 0.48f) : new Color(0.82f, 0.90f, 1f, 0.55f);
                pr.sharedMaterial = mat;
                pr.shadowCastingMode = ShadowCastingMode.Off;
                pr.receiveShadows = false;
            }

            ps.Play();
        }

        private static void ConfigureSplashParticles(GameObject go, ParticleSystem ps, bool morning)
        {
            var main = ps.main;
            main.loop = true;
            main.playOnAwake = true;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.startLifetime = 0.35f;
            main.startSpeed = 0f;
            main.startSize = 0.36f;
            main.maxParticles = 240;
            main.startColor = new ParticleSystem.MinMaxGradient(
                morning ? new Color(0.70f, 0.78f, 0.88f, 0.42f) : new Color(0.55f, 0.65f, 0.78f, 0.46f));

            var em = ps.emission;
            em.enabled = true;
            em.rateOverTime = 180f;

            var sh = ps.shape;
            sh.enabled = true;
            sh.shapeType = ParticleSystemShapeType.Box;
            sh.scale = new Vector3(26f, 0.05f, 26f);

            var szLife = ps.sizeOverLifetime;
            szLife.enabled = true;
            var szCurve = szLife.size;
            szCurve.mode = ParticleSystemCurveMode.Curve;
            szCurve.curveMultiplier = 1f;
            szCurve.curve = new AnimationCurve(new Keyframe(0f, 0.16f), new Keyframe(1f, 1.0f));
            szLife.size = szCurve;

            var colLife = ps.colorOverLifetime;
            colLife.enabled = true;
            var grad = new Gradient();
            grad.SetKeys(
                new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                new[] { new GradientAlphaKey(0.85f, 0f), new GradientAlphaKey(0.45f, 0.45f), new GradientAlphaKey(0f, 1f) });
            var mmg = colLife.color;
            mmg.mode = ParticleSystemGradientMode.Gradient;
            mmg.gradient = grad;
            colLife.color = mmg;

            var pr = go.GetComponent<ParticleSystemRenderer>();
            if (pr != null)
            {
                pr.renderMode = ParticleSystemRenderMode.HorizontalBillboard;
                var shader = Shader.Find("Particles/Alpha Blended")
                          ?? Shader.Find("Legacy Shaders/Particles/Alpha Blended")
                          ?? Shader.Find("Sprites/Default");
                var mat = new Material(shader);
                mat.mainTexture = _rippleTex;
                mat.color = morning ? new Color(0.75f, 0.83f, 0.92f, 0.50f) : new Color(0.60f, 0.72f, 0.86f, 0.55f);
                pr.sharedMaterial = mat;
                pr.shadowCastingMode = ShadowCastingMode.Off;
                pr.receiveShadows = false;
            }

            ps.Play();
        }

        private static void DestroyWeatherObjects()
        {
            if (_root != null)
            {
                try { UnityEngine.Object.Destroy(_root); } catch { }
            }
            _root = null;
            _cloudDome = null;
            _rainGo = null;
            _rainPs = null;
            _splashGo = null;
            _probeGo = null;
            _wetProbe = null;
            _morningSun = null;
            _morningFill = null;
            _rainAudio = null;
            _cloudMat = null;
        }

        // ---------------- Procedural Textures & Audio ----------------

        private static Mesh BuildInvertedSphereMesh(float radius, int lonSegs, int latSegs)
        {
            int vertCount = (lonSegs + 1) * (latSegs + 1);
            var verts = new Vector3[vertCount];
            var uvs = new Vector2[vertCount];
            var tris = new int[lonSegs * latSegs * 6];

            int vi = 0;
            for (int y = 0; y <= latSegs; y++)
            {
                float v = y / (float)latSegs;
                float phi = v * Mathf.PI;
                for (int x = 0; x <= lonSegs; x++)
                {
                    float u = x / (float)lonSegs;
                    float theta = u * Mathf.PI * 2f;
                    float sx = Mathf.Sin(phi) * Mathf.Cos(theta);
                    float sy = Mathf.Cos(phi);
                    float sz = Mathf.Sin(phi) * Mathf.Sin(theta);
                    verts[vi] = new Vector3(sx, sy, sz) * radius;
                    uvs[vi] = new Vector2(u, 1f - v);
                    vi++;
                }
            }

            int ti = 0;
            int stride = lonSegs + 1;
            for (int y = 0; y < latSegs; y++)
            {
                for (int x = 0; x < lonSegs; x++)
                {
                    int a = y * stride + x;
                    int b = a + 1;
                    int c = a + stride;
                    int d = c + 1;
                    tris[ti++] = a; tris[ti++] = d; tris[ti++] = c;
                    tris[ti++] = a; tris[ti++] = b; tris[ti++] = d;
                }
            }

            var mesh = new Mesh { name = "NRP_InvertedSkySphere" };
            mesh.vertices = new Il2CppStructArray<Vector3>(verts);
            mesh.uv = new Il2CppStructArray<Vector2>(uvs);
            mesh.triangles = new Il2CppStructArray<int>(tris);
            mesh.RecalculateBounds();
            return mesh;
        }

        private static void EnsureCloudTexture()
        {
            if (_cloudTex != null) return;
            const int w = 512;
            const int h = 256;
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Repeat;
            tex.filterMode = FilterMode.Bilinear;

            Color blueZenith = new Color(0.20f, 0.40f, 0.66f, 1f);
            Color blueMid = new Color(0.28f, 0.47f, 0.69f, 1f);
            Color horizonMist = new Color(0.42f, 0.48f, 0.56f, 1f);
            Color cloudBase = new Color(0.34f, 0.39f, 0.46f, 1f);
            Color cloudBright = new Color(0.58f, 0.63f, 0.70f, 1f);

            for (int y = 0; y < h; y++)
            {
                float v = y / (float)(h - 1);
                for (int x = 0; x < w; x++)
                {
                    float u = x / (float)w;
                    float ang = u * Mathf.PI * 2f;

                    if (v < 0.46f)
                    {
                        tex.SetPixel(x, y, new Color(0f, 0f, 0f, 0f));
                        continue;
                    }

                    float alpha = Mathf.SmoothStep(0.46f, 0.53f, v);
                    float st = Mathf.Clamp01((v - 0.46f) / 0.54f);
                    Color col = st < 0.38f
                        ? Color.Lerp(horizonMist, blueMid, st / 0.38f)
                        : Color.Lerp(blueMid, blueZenith, (st - 0.38f) / 0.62f);

                    float n1 = Mathf.PerlinNoise(Mathf.Cos(ang) * 2.0f + 5.2f, Mathf.Sin(ang) * 2.0f + v * 4.5f);
                    float n2 = Mathf.PerlinNoise(Mathf.Cos(ang) * 4.8f + 11.7f, Mathf.Sin(ang) * 4.8f + v * 9.5f);
                    float cloud = Mathf.Clamp01(n1 * 0.66f + n2 * 0.34f);

                    float horizonBias = Mathf.Lerp(0.30f, -0.06f, Mathf.Clamp01((v - 0.48f) / 0.42f));
                    float density = Mathf.SmoothStep(0.38f, 0.72f, cloud + horizonBias);

                    float shade = Mathf.SmoothStep(0.46f, 0.78f, v) * 0.65f + (n2 * 0.35f);
                    Color cColor = Color.Lerp(cloudBase, cloudBright, shade);

                    col = Color.Lerp(col, cColor, density * 0.88f);
                    col.a = alpha;
                    tex.SetPixel(x, y, col);
                }
            }
            tex.Apply();
            _cloudTex = tex;
        }

        private static void EnsureRippleTexture()
        {
            if (_rippleTex != null) return;
            const int s = 64;
            var tex = new Texture2D(s, s, TextureFormat.RGBA32, false);
            for (int y = 0; y < s; y++)
            {
                for (int x = 0; x < s; x++)
                {
                    float dx = (x / (float)(s - 1)) * 2f - 1f;
                    float dy = (y / (float)(s - 1)) * 2f - 1f;
                    float d = Mathf.Sqrt(dx * dx + dy * dy);
                    // Crisp circular puddle ripple ring
                    float ring = Mathf.Exp(-Mathf.Pow((d - 0.74f) / 0.13f, 2f));
                    float center = Mathf.Exp(-Mathf.Pow(d / 0.16f, 2f)) * 0.45f;
                    float a = Mathf.Clamp01(ring + center);
                    if (d > 0.98f) a = 0f;
                    tex.SetPixel(x, y, new Color(1f, 1f, 1f, a));
                }
            }
            tex.Apply();
            _rippleTex = tex;
        }

        private static void EnsureRainDropTexture()
        {
            if (_rainDropTex != null) return;
            const int w = 8;
            const int h = 32;
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            for (int y = 0; y < h; y++)
            {
                float vy = y / (float)(h - 1);
                float alphaY = Mathf.Sin(vy * Mathf.PI);
                for (int x = 0; x < w; x++)
                {
                    float vx = (x / (float)(w - 1)) * 2f - 1f;
                    float alphaX = Mathf.Clamp01(1f - vx * vx);
                    tex.SetPixel(x, y, new Color(1f, 1f, 1f, alphaX * alphaY));
                }
            }
            tex.Apply();
            _rainDropTex = tex;
        }

        private static void EnsureRainAudioClip()
        {
            if (_rainClip != null) return;
            const int rate = 22050;
            const int len = rate * 2;
            var samples = new float[len];
            var rng = new System.Random(2026);
            float b0 = 0f, b1 = 0f, b2 = 0f;
            for (int i = 0; i < len; i++)
            {
                float white = (float)(rng.NextDouble() * 2.0 - 1.0);
                b0 = 0.997f * b0 + white * 0.029f;
                b1 = 0.985f * b1 + white * 0.032f;
                b2 = 0.950f * b2 + white * 0.048f;
                float s = (b0 + b1 + b2 + white * 0.08f) * 0.25f;
                samples[i] = Mathf.Clamp(s, -0.5f, 0.5f);
            }
            const int fade = 2048;
            for (int i = 0; i < fade; i++)
            {
                float t = i / (float)fade;
                samples[i] = Mathf.Lerp(samples[len - fade + i], samples[i], t);
            }
            _rainClip = AudioClip.Create("NRP_RainAmbience", len, 1, rate, false);
            _rainClip.SetData(samples, 0);
        }
    }
}
