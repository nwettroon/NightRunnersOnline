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
        RainyMorning = 2,
        MidnightFog = 3,
        SunsetGolden = 4,
        Thunderstorm = 5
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
        public static bool WetEffectsEnabled { get; private set; } = true;
        /// <summary>User-adjustable sun reflection / road glare intensity (0.0 to 1.0).</summary>
        public static float SunGlareLevel { get; private set; } = 0.55f;
        /// <summary>When false (DEFAULT), each player chooses their own weather freely. Leader can toggle ON to force sync for everyone.</summary>
        public static bool LeaderSyncWeather { get; private set; }
        public static bool IsRainyMode(WeatherMode m) => m == WeatherMode.RainyNight || m == WeatherMode.RainyMorning || m == WeatherMode.Thunderstorm;

        public static void ApplyConfigDefaults(WeatherMode mode, bool wetFx, float glare)
        {
            WetEffectsEnabled = wetFx;
            SunGlareLevel = Mathf.Clamp01(glare);
            CurrentMode = (byte)mode <= 5 ? mode : WeatherMode.NightDefault;
        }

        public static void SetSunGlare(float level, bool notify = false)
        {
            SunGlareLevel = Mathf.Clamp01((float)Math.Round(level, 2));
            _probeDirty = true;
            try
            {
                if (_morningSun != null && LocalCar.Alive(_morningSun))
                    _morningSun.intensity = Mathf.Lerp(0.14f, 0.56f, SunGlareLevel);
                if (_wetProbe != null && LocalCar.Alive(_wetProbe))
                    _wetProbe.intensity = CurrentMode == WeatherMode.RainyMorning
                        ? Mathf.Lerp(0.40f, 1.75f, SunGlareLevel)
                        : Mathf.Lerp(0.55f, 1.95f, SunGlareLevel);
                if (CurrentMode != WeatherMode.NightDefault && WetEffectsEnabled)
                {
                    RenderSettings.reflectionIntensity = CurrentMode == WeatherMode.RainyMorning
                        ? Mathf.Lerp(0.45f, 1.45f, SunGlareLevel)
                        : Mathf.Lerp(0.55f, 1.65f, SunGlareLevel);
                }
                foreach (var s in _wetMaterials.Values)
                    ApplyGlareToSavedRoadMat(s);
            }
            catch { }
            if (notify) Session.Say($"Sun Reflection: {Mathf.RoundToInt(SunGlareLevel * 100f)}%", 2.5f);
            ModConfig.Save();
        }

        private static void ApplyGlareToSavedRoadMat(SavedRoadMat s)
        {
            if (s == null || s.Mat == null || !LocalCar.Alive(s.Mat)) return;
            try
            {
                float g = SunGlareLevel;
                float gloss = Mathf.Lerp(0.42f, 0.92f, g);
                float glossScale = Mathf.Lerp(0.40f, 0.94f, g);
                float metal = Mathf.Lerp(0.06f, 0.34f, g);
                float bumpMul = Mathf.Lerp(0.90f, 0.35f, g);
                Color spec = Color.Lerp(new Color(0.14f, 0.16f, 0.20f, 1f), new Color(0.70f, 0.76f, 0.85f, 1f), g);

                if (s.HasGloss) s.Mat.SetFloat("_Glossiness", gloss);
                if (s.HasSmooth) s.Mat.SetFloat("_Smoothness", gloss);
                if (s.HasGlossScale) s.Mat.SetFloat("_GlossMapScale", glossScale);
                if (s.HasMetal) s.Mat.SetFloat("_Metallic", metal);
                if (s.HasBumpScale) s.Mat.SetFloat("_BumpScale", s.BumpScale * bumpMul);
                if (s.HasShininess) s.Mat.SetFloat("_Shininess", gloss);
                if (s.HasSpecColor) s.Mat.SetColor("_SpecColor", spec);
            }
            catch { }
        }

        public static byte PackNetworkWeather(WeatherMode mode, bool forceAll)
            => (byte)(((byte)mode & 0x7F) | (forceAll ? 0x80 : 0x00));

        public static void SetLeaderSyncWeather(bool enabled)
        {
            LeaderSyncWeather = enabled;
            Session.Say(enabled
                ? $"Weather sync ON — forcing {DisplayName(CurrentMode)} for everyone"
                : "Weather sync OFF — players choose freely", 4f);
        }

        public static void OnNetworkWeather(byte packed)
        {
            bool forced = (packed & 0x80) != 0;
            var mode = (WeatherMode)(packed & 0x7F);
            bool wasForced = LeaderSyncWeather;
            LeaderSyncWeather = forced;

            if (forced)
            {
                SetLocal(mode, notify: true);
            }
            else if (wasForced)
            {
                Session.Say("Weather unlocked — each player can choose freely.", 4f);
            }
        }

        public static void OnSessionReset()
        {
            LeaderSyncWeather = false;
        }

        public static void SetWetEffects(bool enabled)
        {
            if (WetEffectsEnabled == enabled) return;
            WetEffectsEnabled = enabled;

            if (CurrentMode == WeatherMode.NightDefault)
            {
                Session.Say(enabled ? "Wet Road FX: ON (active in rain)" : "Wet Road FX: OFF", 3f);
                return;
            }

            if (enabled)
            {
                _wetScanTimer = 0f;
                ScanAndWetRoads();
                ApplyWetToCars();
                EnsureWetSubObjects(CurrentMode);
                if (CurrentMode == WeatherMode.RainyMorning) ApplyRainyMorning();
                else ApplyRainyNight();
                Session.Say("Wet FX: ON", 3f);
            }
            else
            {
                RestoreWetRoadMaterials();
                RestoreWetCarMaterials();
                DestroyWetSubObjects();
                try { if (_hasSnapshot) RenderSettings.reflectionIntensity = _origReflectionIntensity; } catch { }
                Session.Say("Wet FX: OFF", 3f);
            }
            ModConfig.Save();
        }

        public static string DisplayName(WeatherMode m) => m switch
        {
            WeatherMode.RainyNight => "RAINY NIGHT",
            WeatherMode.RainyMorning => "RAINY MORNING",
            WeatherMode.MidnightFog => "MIDNIGHT FOG",
            WeatherMode.SunsetGolden => "SUNSET GOLD",
            WeatherMode.Thunderstorm => "THUNDERSTORM",
            _ => "NIGHT (DEFAULT)"
        };

        public static WeatherMode NextMode(WeatherMode m) => m switch
        {
            WeatherMode.NightDefault => WeatherMode.RainyNight,
            WeatherMode.RainyNight => WeatherMode.RainyMorning,
            WeatherMode.RainyMorning => WeatherMode.MidnightFog,
            WeatherMode.MidnightFog => WeatherMode.SunsetGolden,
            WeatherMode.SunsetGolden => WeatherMode.Thunderstorm,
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
            public bool HasMetalMap; public Texture MetalMap;
            public bool HadMetalMapKeyword;
            public bool HasBumpScale; public float BumpScale;
            public bool HasShininess; public float Shininess;
            public bool HasColor; public Color Color;
            public bool HasSpecColor; public Color SpecColor;
        }
        private static readonly Dictionary<IntPtr, SavedRoadMat> _wetMaterials = new();
        private static readonly HashSet<IntPtr> _scannedRenderers = new();
        private static float _wetScanTimer;
        private static float _carWetScanTimer;
        private static Vector3 _lastWetScanPos = new Vector3(99999f, 0f, 99999f);
        private static bool _loggedWetStats;

        private class SavedCarMat
        {
            public Material Mat;
            public bool IsGlass;

            public bool AppliedClearCoatNormal;
            public Texture ClearCoatNormal;
            public Vector2 ClearCoatScale;
            public Vector2 ClearCoatOffset;
            public bool HasClearCoatScale; public float ClearCoatNormalScale;
            public bool HasClearCoatSmooth; public float ClearCoatSmooth;

            public bool AppliedDetailNormal;
            public Texture DetailNormal;
            public Vector2 DetailScale;
            public Vector2 DetailOffset;
            public bool HasDetailNormalScale; public float DetailNormalScale;
            public bool HadDetailKeyword;

            public bool AppliedBump;
            public Texture BumpMap;
            public Vector2 BumpScaleVec;
            public Vector2 BumpOffset;
            public bool HasBumpScale; public float BumpScale;
            public bool HadNormalKeyword;

            public bool AppliedDecal2;
            public Texture Decal2;
            public Vector2 Decal2Scale;
            public Vector2 Decal2Offset;
            public bool HasDecal2Color; public Color Decal2Color;
            public bool HadDecalsKeyword;

            public bool HasGloss; public float Gloss;
            public bool HasSmooth; public float Smooth;
        }
        private static readonly Dictionary<IntPtr, SavedCarMat> _wetCarMaterials = new();
        private static bool _loggedCarWetStats;
        private static float _carDropScrollY;

        private static GameObject _root;
        private static GameObject _cloudDome;
        private static Material _cloudMat;
        private static GameObject _rainGo;
        private static ParticleSystem _rainPs;
        private static GameObject _splashGo;
        private static ParticleSystem _splashPs;
        private static float _rainEmissionBase = 380f;
        private static float _splashEmissionBase = 120f;
        private static bool _isSheltered;
        private static bool _wasIndoors;
        private static float _shelterCheckTimer;
        private static GameObject _probeGo;
        private static ReflectionProbe _wetProbe;
        private static float _probeTimer;
        private static Vector3 _lastProbePos = new Vector3(99999f, 0f, 99999f);
        private static bool _probeDirty = true;
        private static Light _morningSun;
        private static Light _morningFill;
        private static Light _lightningLight;
        private static AudioSource _thunderAudio;
        private static AudioClip _thunderClip;
        private static float _nextLightningAt;
        private static float _lightningFlashTimer;
        private static Texture2D _cloudTex;
        private static Texture2D _sunsetTex;
        private static Texture2D _rainDropTex;
        private static Texture2D _rippleTex;
        private static Texture2D _puddleMapTex;
        private static Texture2D _carRainNormalTex;
        private static Texture2D _carRainBeadTex;
        private static float _cloudScrollU;
        private static string _lastScene = "";
        private static float _sceneCheckTimer;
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
            if ((byte)mode > 5)
                mode = WeatherMode.NightDefault;

            bool changed = mode != CurrentMode;
            CurrentMode = mode;

            if (mode == WeatherMode.NightDefault)
            {
                DestroyWeatherObjects();
                RestoreWetRoadMaterials();
                RestoreWetCarMaterials();
                RestoreSnapshot();
                if (notify && changed) Session.Say("Weather: Night (Default)", 4f);
                ModConfig.Save();
                return;
            }

            CaptureSnapshotIfNeeded();

            if (_root == null || _builtForMode != mode)
            {
                DestroyWeatherObjects();
                BuildWeatherObjects(mode);
            }

            if (WetEffectsEnabled && IsRainyMode(mode))
            {
                _wetScanTimer = 0f;
                ScanAndWetRoads();
                ApplyWetToCars();
                EnsureWetSubObjects(mode);
            }
            else
            {
                RestoreWetRoadMaterials();
                RestoreWetCarMaterials();
                DestroyWetSubObjects();
            }

            ApplyModeLighting(mode);
            if (notify && changed) Session.Say($"Weather: {DisplayName(mode)}", 4f);
            ModConfig.Save();
        }

        private static void ApplyModeLighting(WeatherMode mode)
        {
            switch (mode)
            {
                case WeatherMode.RainyNight:
                case WeatherMode.Thunderstorm:
                    ApplyRainyNight();
                    break;
                case WeatherMode.RainyMorning:
                    ApplyRainyMorning();
                    break;
                case WeatherMode.MidnightFog:
                    ApplyMidnightFog();
                    break;
                case WeatherMode.SunsetGolden:
                    ApplySunsetGolden();
                    break;
            }
        }

        private static void ApplyMidnightFog()
        {
            try
            {
                RenderSettings.fog = true;
                RenderSettings.fogMode = FogMode.Linear;
                RenderSettings.fogColor = new Color(0.08f, 0.11f, 0.19f, 1f);
                RenderSettings.fogStartDistance = 18f;
                RenderSettings.fogEndDistance = 195f;
                RenderSettings.reflectionIntensity = _origReflectionIntensity;
            }
            catch { }
        }

        private static void ApplySunsetGolden()
        {
            try
            {
                RenderSettings.fog = true;
                RenderSettings.fogMode = FogMode.Linear;
                RenderSettings.fogColor = new Color(0.36f, 0.22f, 0.28f, 1f);
                RenderSettings.fogStartDistance = 90f;
                RenderSettings.fogEndDistance = 680f;
                RenderSettings.reflectionIntensity = Mathf.Lerp(0.45f, 1.35f, SunGlareLevel);
            }
            catch { }
        }

        public static void Shutdown()
        {
            DestroyWeatherObjects();
            RestoreWetRoadMaterials();
            RestoreWetCarMaterials();
            if (_hasSnapshot) RestoreSnapshot();
            CurrentMode = WeatherMode.NightDefault;
            LeaderSyncWeather = false;
        }

        private static bool IsIndoors(string sceneName)
        {
            if (!LocalCar.IsDriving) return true;
            if (string.IsNullOrEmpty(sceneName)) return false;
            string s = sceneName.ToLowerInvariant();
            return s.Contains("garage") || s.Contains("safehouse") || s.Contains("shop")
                || s.Contains("interior") || s.Contains("auction") || s.Contains("menu")
                || s.Contains("title") || s.Contains("dealer");
        }

        private static bool HitOverhead(Vector3 origin, Transform ignoreRoot)
        {
            bool CheckHits(Il2CppStructArray<RaycastHit> hits)
            {
                if (hits == null) return false;
                for (int i = 0; i < hits.Length; i++)
                {
                    var col = hits[i].collider;
                    if (col == null || col.isTrigger || col.gameObject == null) continue;
                    if (ignoreRoot != null && (col.transform == ignoreRoot || col.transform.IsChildOf(ignoreRoot))) continue;
                    string nm = (col.gameObject.name ?? "").ToLowerInvariant();
                    if (nm.StartsWith("nrp_") && !nm.Contains("road")) continue;
                    if (nm.Contains("gantry") || nm.Contains("checker") || nm.Contains("archlight")) continue;
                    return true;
                }
                return false;
            }

            try
            {
                // Upward ray catches solid roofs/tunnels/overpasses facing down
                var upHits = Physics.RaycastAll(origin, Vector3.up, 42f, ~0, QueryTriggerInteraction.Ignore);
                if (CheckHits(upHits)) return true;

                // Downward ray catches single-sided ceiling meshes whose collider normals only face upward!
                var downHits = Physics.RaycastAll(origin + Vector3.up * 32f, Vector3.down, 30.5f, ~0, QueryTriggerInteraction.Ignore);
                if (CheckHits(downHits)) return true;
            }
            catch { }
            return false;
        }

        private static bool IsUnderRoof(Vector3 carPos, Vector3 camPos, Transform carTransform)
        {
            if (HitOverhead(carPos + Vector3.up * 1.5f, carTransform)) return true;
            if (HitOverhead(camPos + Vector3.up * 0.4f, carTransform)) return true;
            return false;
        }

        public static void Update()
        {
            _sceneCheckTimer += Time.unscaledDeltaTime;
            if (_sceneCheckTimer >= 0.5f)
            {
                _sceneCheckTimer = 0f;
                string scene = "";
                try { scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? ""; } catch { }
                if (!string.IsNullOrEmpty(scene) && scene != _lastScene)
                {
                    _lastScene = scene;
                    _hasSnapshot = false;
                    _wetMaterials.Clear();
                    _scannedRenderers.Clear();
                    _loggedWetStats = false;
                    _wetCarMaterials.Clear();
                    _loggedCarWetStats = false;
                    DestroyWeatherObjects();
                    if (CurrentMode != WeatherMode.NightDefault)
                    {
                        CaptureSnapshotIfNeeded();
                        BuildWeatherObjects(CurrentMode);
                        if (WetEffectsEnabled && IsRainyMode(CurrentMode))
                        {
                            ScanAndWetRoads();
                            ApplyWetToCars();
                            EnsureWetSubObjects(CurrentMode);
                        }
                        ApplyModeLighting(CurrentMode);
                    }
                }
            }

            if (CurrentMode == WeatherMode.NightDefault) return;

            if (_root == null || _builtForMode != CurrentMode)
            {
                CaptureSnapshotIfNeeded();
                DestroyWeatherObjects();
                BuildWeatherObjects(CurrentMode);
                if (WetEffectsEnabled && IsRainyMode(CurrentMode))
                {
                    ScanAndWetRoads();
                    ApplyWetToCars();
                    EnsureWetSubObjects(CurrentMode);
                }
                ApplyModeLighting(CurrentMode);
            }

            if (CurrentMode == WeatherMode.RainyMorning || CurrentMode == WeatherMode.SunsetGolden)
            {
                if (_cloudMat != null)
                {
                    _cloudScrollU = (_cloudScrollU + Time.unscaledDeltaTime * 0.004f) % 1f;
                    try { _cloudMat.mainTextureOffset = new Vector2(_cloudScrollU, 0f); } catch { }
                }
            }

            // Thunderstorm lightning double-flicker + procedural thunder rumble
            if (CurrentMode == WeatherMode.Thunderstorm && _lightningLight != null)
            {
                float now = Time.realtimeSinceStartup;
                if (_lightningFlashTimer > 0f)
                {
                    _lightningFlashTimer -= Time.unscaledDeltaTime;
                    float f = _lightningFlashTimer;
                    float pulse = (f > 0.22f || (f > 0.08f && f < 0.14f)) ? 1.85f : 0f;
                    _lightningLight.intensity = pulse;
                    if (f <= 0f)
                    {
                        _lightningLight.intensity = 0f;
                        _nextLightningAt = now + UnityEngine.Random.Range(6.5f, 14.5f);
                    }
                }
                else if (now >= _nextLightningAt)
                {
                    _lightningFlashTimer = 0.30f;
                    if (_thunderAudio != null && _thunderClip != null)
                    {
                        try { _thunderAudio.PlayOneShot(_thunderClip, 0.35f); } catch { }
                    }
                }
            }

            var cam = LocalCar.MainCam;
            var car = LocalCar.Car;
            Vector3 anchorPos = cam != null ? cam.transform.position : Vector3.zero;
            Vector3 roadAnchor = LocalCar.Alive(car) ? car.transform.position : anchorPos;

            // Periodically wet newly streamed Tokyo sceneZone highway tiles (skip during active racing & require >150m travel!)
            if (WetEffectsEnabled && IsRainyMode(CurrentMode))
            {
                if (RaceManager.Phase != RacePhase.Racing)
                {
                    _wetScanTimer += Time.unscaledDeltaTime;
                    if (_wetScanTimer >= 8.0f && (roadAnchor - _lastWetScanPos).sqrMagnitude > 22500f)
                    {
                        _wetScanTimer = 0f;
                        _lastWetScanPos = roadAnchor;
                        ScanAndWetRoads();
                    }
                }
                _carWetScanTimer += Time.unscaledDeltaTime;
                if (_carWetScanTimer >= 6.0f)
                {
                    _carWetScanTimer = 0f;
                    ApplyWetToCars();
                }
            }

            // 3-layer shelter occlusion: block rain inside garages/interiors, tunnels, and under overpasses!
            bool indoors = IsIndoors(_lastScene);
            if (!indoors)
            {
                var ds = LocalCar.DrivingScene;
                if (LocalCar.Alive(ds) && ds.player_inTunnel)
                {
                    _isSheltered = true;
                }
                else
                {
                    _shelterCheckTimer += Time.unscaledDeltaTime;
                    if (_shelterCheckTimer >= 0.25f)
                    {
                        _shelterCheckTimer = 0f;
                        _isSheltered = IsUnderRoof(roadAnchor, anchorPos, LocalCar.Alive(car) ? car.transform : null);
                    }
                }
            }
            else
            {
                _isSheltered = true;
            }

            if (_cloudDome != null && _cloudDome.activeSelf == indoors) _cloudDome.SetActive(!indoors);
            if (_morningSun != null && _morningSun.gameObject.activeSelf == indoors) _morningSun.gameObject.SetActive(!indoors);
            if (_morningFill != null && _morningFill.gameObject.activeSelf == indoors) _morningFill.gameObject.SetActive(!indoors);

            bool shouldRain = !indoors && !_isSheltered;
            bool enteredShelter = (indoors && !_wasIndoors) || (_isSheltered && !shouldRain);
            _wasIndoors = indoors;

            if (_rainPs != null)
            {
                try
                {
                    var rem = _rainPs.emission;
                    float targetRate = shouldRain ? _rainEmissionBase : 0f;
                    rem.rateOverTime = targetRate;
                    if (indoors && enteredShelter)
                        _rainPs.Clear(true);
                    else if (shouldRain && !_rainPs.isPlaying)
                        _rainPs.Play();
                }
                catch { }
            }
            if (_splashPs != null)
            {
                try
                {
                    var sem = _splashPs.emission;
                    float targetRate = shouldRain ? _splashEmissionBase : 0f;
                    sem.rateOverTime = targetRate;
                    if (indoors && enteredShelter)
                        _splashPs.Clear(true);
                    else if (shouldRain && !_splashPs.isPlaying)
                        _splashPs.Play();
                }
                catch { }
            }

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

            // Gently glide surface-mapped water droplets along car bodywork & windows
            if (WetEffectsEnabled && _wetCarMaterials.Count > 0)
            {
                float speedKmh = 0f;
                try
                {
                    if (LocalCar.Alive(car))
                    {
                        var rb = car.rigid;
                        if (rb != null) speedKmh = rb.velocity.magnitude * 3.6f;
                    }
                }
                catch { }
                _carDropScrollY = (_carDropScrollY + Time.unscaledDeltaTime * (0.015f + Mathf.Clamp(speedKmh / 180f, 0f, 0.14f))) % 1f;
                var off = new Vector2(0f, _carDropScrollY);
                foreach (var s in _wetCarMaterials.Values)
                {
                    try
                    {
                        var mat = s.Mat;
                        if (mat == null || !LocalCar.Alive(mat)) continue;
                        if (s.AppliedClearCoatNormal) mat.SetTextureOffset("_ClearCoatNormal", off);
                        if (s.AppliedDetailNormal) mat.SetTextureOffset("_DetailNormalMap", off);
                        if (s.AppliedBump) mat.SetTextureOffset("_BumpMap", off);
                        if (s.AppliedDecal2) mat.SetTextureOffset("_2Decal", off);
                    }
                    catch { }
                }
            }

            // Keep live ReflectionProbe hovering over the car & refresh only when dirty or moved >20m every 1.5s
            if (_probeGo != null && _wetProbe != null)
            {
                _probeGo.transform.position = roadAnchor + Vector3.up * 1.4f;
                _probeTimer += Time.unscaledDeltaTime;
                if (_probeDirty || (_probeTimer >= 1.5f && (roadAnchor - _lastProbePos).sqrMagnitude > 400f))
                {
                    _probeTimer = 0f;
                    _probeDirty = false;
                    _lastProbePos = roadAnchor;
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

            string objName = (mr.gameObject.name ?? "").ToLowerInvariant();
            string parentName = (mr.transform.parent != null ? mr.transform.parent.name ?? "" : "").ToLowerInvariant();
            if (ContainsAny(objName, ExcludeKeywords) || ContainsAny(parentName, ExcludeKeywords)) return false;
            if (objName.StartsWith("nrp_") && !objName.Contains("road")) return false;

            // Skip cars & remote ghosts (checked AFTER cheap name filters!)
            try
            {
                if (mr.GetComponentInParent<CarLocalCustom>() != null) return false;
                if (mr.GetComponentInParent<RCC_CarControllerV3>() != null) return false;
                if (mr.GetComponentInParent<Canvas>() != null) return false;
                if (mr.GetComponent<TextMesh>() != null) return false;
            }
            catch { }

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
                EnsurePuddleMapTexture();
                var saved = new SavedRoadMat { Mat = mat };

                // Unity's Standard shader ignores _Glossiness whenever _MetallicGlossMap != null and reads smoothness from its alpha!
                if (mat.HasProperty("_MetallicGlossMap"))
                {
                    saved.HasMetalMap = true;
                    try { saved.MetalMap = mat.GetTexture("_MetallicGlossMap"); } catch { }
                    try { saved.HadMetalMapKeyword = mat.IsKeywordEnabled("_METALLICGLOSSMAP"); } catch { }
                    mat.SetTexture("_MetallicGlossMap", _puddleMapTex);
                    try { mat.EnableKeyword("_METALLICGLOSSMAP"); } catch { }
                }
                if (mat.HasProperty("_Glossiness"))
                {
                    saved.HasGloss = true;
                    saved.Gloss = mat.GetFloat("_Glossiness");
                }
                if (mat.HasProperty("_Smoothness"))
                {
                    saved.HasSmooth = true;
                    saved.Smooth = mat.GetFloat("_Smoothness");
                }
                if (mat.HasProperty("_GlossMapScale"))
                {
                    saved.HasGlossScale = true;
                    saved.GlossScale = mat.GetFloat("_GlossMapScale");
                }
                if (mat.HasProperty("_Metallic"))
                {
                    saved.HasMetal = true;
                    saved.Metal = mat.GetFloat("_Metallic");
                }
                if (mat.HasProperty("_BumpScale"))
                {
                    saved.HasBumpScale = true;
                    saved.BumpScale = mat.GetFloat("_BumpScale");
                }
                if (mat.HasProperty("_Shininess"))
                {
                    saved.HasShininess = true;
                    saved.Shininess = mat.GetFloat("_Shininess");
                }
                if (mat.HasProperty("_SpecColor"))
                {
                    saved.HasSpecColor = true;
                    saved.SpecColor = mat.GetColor("_SpecColor");
                }
                if (mat.HasProperty("_Color"))
                {
                    saved.HasColor = true;
                    saved.Color = mat.GetColor("_Color");
                    // Darken asphalt so it looks genuinely rain-soaked and makes reflections pop!
                    mat.SetColor("_Color", new Color(saved.Color.r * 0.56f, saved.Color.g * 0.56f, saved.Color.b * 0.56f, saved.Color.a));
                }

                ApplyGlareToSavedRoadMat(saved);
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
                    if (s.HasMetalMap)
                    {
                        mat.SetTexture("_MetallicGlossMap", s.MetalMap);
                        try
                        {
                            if (s.HadMetalMapKeyword && s.MetalMap != null) mat.EnableKeyword("_METALLICGLOSSMAP");
                            else mat.DisableKeyword("_METALLICGLOSSMAP");
                        }
                        catch { }
                    }
                    if (s.HasGloss) mat.SetFloat("_Glossiness", s.Gloss);
                    if (s.HasSmooth) mat.SetFloat("_Smoothness", s.Smooth);
                    if (s.HasGlossScale) mat.SetFloat("_GlossMapScale", s.GlossScale);
                    if (s.HasMetal) mat.SetFloat("_Metallic", s.Metal);
                    if (s.HasBumpScale) mat.SetFloat("_BumpScale", s.BumpScale);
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

        // ---------------- Wet Car Paint & Window Droplets ----------------

        private static void ApplyWetToCars()
        {
            if (!WetEffectsEnabled || CurrentMode == WeatherMode.NightDefault) return;
            try
            {
                EnsureCarRainTextures();
                var local = LocalCar.Car;
                if (LocalCar.Alive(local))
                {
                    var lc = local.GetComponent<CarLocalCustom>();
                    if (lc != null) ApplyWetToCarCustom(lc, "local");
                }

                var ghosts = Bootstrap.Ghosts?.All;
                if (ghosts != null)
                {
                    var snap = new List<GhostCar>(ghosts);
                    for (int i = 0; i < snap.Count; i++)
                    {
                        var g = snap[i];
                        if (g == null || !LocalCar.Alive(g.Root)) continue;
                        var gc = g.Root.GetComponent<CarLocalCustom>();
                        if (gc != null) ApplyWetToCarCustom(gc, "ghost");
                    }
                }
            }
            catch (Exception e)
            {
                Session.Log?.LogWarning("ApplyWetToCars: " + e.Message);
            }
        }

        private static void ApplyWetToCarCustom(CarLocalCustom custom, string tag)
        {
            if (custom == null) return;
            try { if (custom.carPaint_cache != null) ApplyWetToCarMaterial(custom.carPaint_cache, false, tag); } catch { }
            try { if (custom.carPaint_secondCache != null) ApplyWetToCarMaterial(custom.carPaint_secondCache, false, tag); } catch { }
            try { if (custom.glassMat_cache != null) ApplyWetToCarMaterial(custom.glassMat_cache, true, tag); } catch { }
        }

        private static void ApplyWetToCarMaterial(Material mat, bool isGlass, string tag)
        {
            if (mat == null || !LocalCar.Alive(mat)) return;
            if (_wetCarMaterials.ContainsKey(mat.Pointer)) return;

            var saved = new SavedCarMat { Mat = mat, IsGlass = isGlass };
            var appliedProps = new List<string>();
            var scale = isGlass ? new Vector2(7f, 7f) : new Vector2(10f, 10f);
            var off = new Vector2(0f, _carDropScrollY);

            if (!isGlass)
            {
                if (mat.HasProperty("_ClearCoatNormal"))
                {
                    try
                    {
                        saved.ClearCoatNormal = mat.GetTexture("_ClearCoatNormal");
                        saved.ClearCoatScale = mat.GetTextureScale("_ClearCoatNormal");
                        saved.ClearCoatOffset = mat.GetTextureOffset("_ClearCoatNormal");
                        mat.SetTexture("_ClearCoatNormal", _carRainNormalTex);
                        mat.SetTextureScale("_ClearCoatNormal", scale);
                        mat.SetTextureOffset("_ClearCoatNormal", off);
                        saved.AppliedClearCoatNormal = true;
                        appliedProps.Add("_ClearCoatNormal");
                    }
                    catch { }
                    if (mat.HasProperty("_ClearCoatNormalScale"))
                    {
                        try
                        {
                            saved.HasClearCoatScale = true;
                            saved.ClearCoatNormalScale = mat.GetFloat("_ClearCoatNormalScale");
                            mat.SetFloat("_ClearCoatNormalScale", 2.0f);
                        }
                        catch { }
                    }
                    if (mat.HasProperty("_ClearCoatSmoothness"))
                    {
                        try
                        {
                            saved.HasClearCoatSmooth = true;
                            saved.ClearCoatSmooth = mat.GetFloat("_ClearCoatSmoothness");
                            mat.SetFloat("_ClearCoatSmoothness", 0.99f);
                        }
                        catch { }
                    }
                }

                if (mat.HasProperty("_DetailNormalMap"))
                {
                    try
                    {
                        saved.DetailNormal = mat.GetTexture("_DetailNormalMap");
                        saved.DetailScale = mat.GetTextureScale("_DetailNormalMap");
                        saved.DetailOffset = mat.GetTextureOffset("_DetailNormalMap");
                        try { saved.HadDetailKeyword = mat.IsKeywordEnabled("_DETAIL_MULX2"); } catch { }
                        mat.SetTexture("_DetailNormalMap", _carRainNormalTex);
                        mat.SetTextureScale("_DetailNormalMap", scale);
                        mat.SetTextureOffset("_DetailNormalMap", off);
                        try { mat.EnableKeyword("_DETAIL_MULX2"); } catch { }
                        saved.AppliedDetailNormal = true;
                        appliedProps.Add("_DetailNormalMap");
                    }
                    catch { }
                    if (mat.HasProperty("_DetailNormalMapScale"))
                    {
                        try
                        {
                            saved.HasDetailNormalScale = true;
                            saved.DetailNormalScale = mat.GetFloat("_DetailNormalMapScale");
                            mat.SetFloat("_DetailNormalMapScale", 1.6f);
                        }
                        catch { }
                    }
                }

                if (mat.HasProperty("_BumpMap"))
                {
                    try
                    {
                        var origBump = mat.GetTexture("_BumpMap");
                        if (origBump == null)
                        {
                            saved.BumpMap = null;
                            saved.BumpScaleVec = mat.GetTextureScale("_BumpMap");
                            saved.BumpOffset = mat.GetTextureOffset("_BumpMap");
                            try { saved.HadNormalKeyword = mat.IsKeywordEnabled("_NORMALMAP"); } catch { }
                            mat.SetTexture("_BumpMap", _carRainNormalTex);
                            mat.SetTextureScale("_BumpMap", scale);
                            mat.SetTextureOffset("_BumpMap", off);
                            try { mat.EnableKeyword("_NORMALMAP"); } catch { }
                            saved.AppliedBump = true;
                            appliedProps.Add("_BumpMap");
                            if (mat.HasProperty("_BumpScale"))
                            {
                                saved.HasBumpScale = true;
                                saved.BumpScale = mat.GetFloat("_BumpScale");
                                mat.SetFloat("_BumpScale", 1.35f);
                            }
                        }
                    }
                    catch { }
                }

                // Subtle wet droplet bead overlay on _2Decal ONLY if unused (never touches _1Decal livery!)
                if (mat.HasProperty("_2Decal"))
                {
                    try
                    {
                        var origDecal2 = mat.GetTexture("_2Decal");
                        if (origDecal2 == null)
                        {
                            saved.Decal2 = null;
                            saved.Decal2Scale = mat.GetTextureScale("_2Decal");
                            saved.Decal2Offset = mat.GetTextureOffset("_2Decal");
                            try { saved.HadDecalsKeyword = mat.IsKeywordEnabled("DECALS"); } catch { }
                            mat.SetTexture("_2Decal", _carRainBeadTex);
                            mat.SetTextureScale("_2Decal", scale);
                            mat.SetTextureOffset("_2Decal", off);
                            try { mat.EnableKeyword("DECALS"); } catch { }
                            saved.AppliedDecal2 = true;
                            appliedProps.Add("_2Decal");
                            if (mat.HasProperty("_2DecalColor"))
                            {
                                saved.HasDecal2Color = true;
                                saved.Decal2Color = mat.GetColor("_2DecalColor");
                                mat.SetColor("_2DecalColor", new Color(0.62f, 0.68f, 0.76f, 0.55f));
                            }
                        }
                    }
                    catch { }
                }
            }
            else
            {
                if (mat.HasProperty("_BumpMap"))
                {
                    try
                    {
                        saved.BumpMap = mat.GetTexture("_BumpMap");
                        saved.BumpScaleVec = mat.GetTextureScale("_BumpMap");
                        saved.BumpOffset = mat.GetTextureOffset("_BumpMap");
                        try { saved.HadNormalKeyword = mat.IsKeywordEnabled("_NORMALMAP"); } catch { }
                        mat.SetTexture("_BumpMap", _carRainNormalTex);
                        mat.SetTextureScale("_BumpMap", scale);
                        mat.SetTextureOffset("_BumpMap", off);
                        try { mat.EnableKeyword("_NORMALMAP"); } catch { }
                        saved.AppliedBump = true;
                        appliedProps.Add("_BumpMap");
                        if (mat.HasProperty("_BumpScale"))
                        {
                            saved.HasBumpScale = true;
                            saved.BumpScale = mat.GetFloat("_BumpScale");
                            mat.SetFloat("_BumpScale", 2.2f);
                        }
                    }
                    catch { }
                }
            }

            float targetSmooth = isGlass ? 0.98f : 0.97f;
            if (mat.HasProperty("_Glossiness"))
            {
                try
                {
                    saved.HasGloss = true;
                    saved.Gloss = mat.GetFloat("_Glossiness");
                    mat.SetFloat("_Glossiness", targetSmooth);
                }
                catch { }
            }
            if (mat.HasProperty("_Smoothness"))
            {
                try
                {
                    saved.HasSmooth = true;
                    saved.Smooth = mat.GetFloat("_Smoothness");
                    mat.SetFloat("_Smoothness", targetSmooth);
                }
                catch { }
            }

            _wetCarMaterials[mat.Pointer] = saved;

            if (!_loggedCarWetStats && appliedProps.Count > 0)
            {
                string shaderName = "";
                try { shaderName = mat.shader != null ? mat.shader.name ?? "" : ""; } catch { }
                Session.Log?.LogInfo(
                    $"Wet car droplets applied ({tag}, {(isGlass ? "glass" : "paint")}, shader='{shaderName}'): {string.Join(", ", appliedProps)}");
                if (isGlass || !string.IsNullOrEmpty(shaderName))
                    _loggedCarWetStats = true;
            }
        }

        private static void RestoreWetCarMaterials()
        {
            foreach (var s in _wetCarMaterials.Values)
            {
                try
                {
                    var mat = s.Mat;
                    if (mat == null || !LocalCar.Alive(mat)) continue;

                    if (s.AppliedClearCoatNormal)
                    {
                        mat.SetTexture("_ClearCoatNormal", s.ClearCoatNormal);
                        mat.SetTextureScale("_ClearCoatNormal", s.ClearCoatScale);
                        mat.SetTextureOffset("_ClearCoatNormal", s.ClearCoatOffset);
                    }
                    if (s.HasClearCoatScale) mat.SetFloat("_ClearCoatNormalScale", s.ClearCoatNormalScale);
                    if (s.HasClearCoatSmooth) mat.SetFloat("_ClearCoatSmoothness", s.ClearCoatSmooth);

                    if (s.AppliedDetailNormal)
                    {
                        mat.SetTexture("_DetailNormalMap", s.DetailNormal);
                        mat.SetTextureScale("_DetailNormalMap", s.DetailScale);
                        mat.SetTextureOffset("_DetailNormalMap", s.DetailOffset);
                        try
                        {
                            if (s.HadDetailKeyword && s.DetailNormal != null) mat.EnableKeyword("_DETAIL_MULX2");
                            else mat.DisableKeyword("_DETAIL_MULX2");
                        }
                        catch { }
                    }
                    if (s.HasDetailNormalScale) mat.SetFloat("_DetailNormalMapScale", s.DetailNormalScale);

                    if (s.AppliedBump)
                    {
                        mat.SetTexture("_BumpMap", s.BumpMap);
                        mat.SetTextureScale("_BumpMap", s.BumpScaleVec);
                        mat.SetTextureOffset("_BumpMap", s.BumpOffset);
                        try
                        {
                            if (s.HadNormalKeyword && s.BumpMap != null) mat.EnableKeyword("_NORMALMAP");
                            else mat.DisableKeyword("_NORMALMAP");
                        }
                        catch { }
                    }
                    if (s.HasBumpScale) mat.SetFloat("_BumpScale", s.BumpScale);

                    if (s.AppliedDecal2)
                    {
                        mat.SetTexture("_2Decal", s.Decal2);
                        mat.SetTextureScale("_2Decal", s.Decal2Scale);
                        mat.SetTextureOffset("_2Decal", s.Decal2Offset);
                        try
                        {
                            if (!s.HadDecalsKeyword) mat.DisableKeyword("DECALS");
                        }
                        catch { }
                    }
                    if (s.HasDecal2Color) mat.SetColor("_2DecalColor", s.Decal2Color);

                    if (s.HasGloss) mat.SetFloat("_Glossiness", s.Gloss);
                    if (s.HasSmooth) mat.SetFloat("_Smoothness", s.Smooth);
                }
                catch { }
            }
            _wetCarMaterials.Clear();
            _loggedCarWetStats = false;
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
                RenderSettings.reflectionIntensity = WetEffectsEnabled ? Mathf.Lerp(0.55f, 1.65f, SunGlareLevel) : _origReflectionIntensity;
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
                RenderSettings.reflectionIntensity = WetEffectsEnabled ? Mathf.Lerp(0.45f, 1.45f, SunGlareLevel) : _origReflectionIntensity;
            }
            catch { }
        }

        private static void BuildWeatherObjects(WeatherMode mode)
        {
            _builtForMode = mode;
            _root = new GameObject("NRP_WeatherRoot");
            UnityEngine.Object.DontDestroyOnLoad(_root);

            if (mode == WeatherMode.RainyMorning || mode == WeatherMode.SunsetGolden)
            {
                bool sunset = mode == WeatherMode.SunsetGolden;
                if (sunset) EnsureSunsetTexture();
                else EnsureCloudTexture();

                _cloudDome = new GameObject("NRP_CloudDome");
                _cloudDome.transform.SetParent(_root.transform, false);
                var mf = _cloudDome.AddComponent<MeshFilter>();
                mf.sharedMesh = BuildInvertedSphereMesh(1f, 32, 18);
                var mr = _cloudDome.AddComponent<MeshRenderer>();
                var skyShader = Shader.Find("Sprites/Default") ?? Shader.Find("Particles/Alpha Blended") ?? Shader.Find("Unlit/Transparent");
                _cloudMat = new Material(skyShader)
                {
                    color = Color.white,
                    mainTexture = sunset ? _sunsetTex : _cloudTex
                };
                mr.sharedMaterial = _cloudMat;
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;

                var sunGo = new GameObject("NRP_MorningSun");
                sunGo.transform.SetParent(_root.transform, false);
                sunGo.transform.rotation = sunset ? Quaternion.Euler(18f, 220f, 0f) : Quaternion.Euler(52f, 135f, 0f);
                _morningSun = sunGo.AddComponent<Light>();
                _morningSun.type = LightType.Directional;
                _morningSun.color = sunset ? new Color(1.00f, 0.56f, 0.26f, 1f) : new Color(0.74f, 0.83f, 0.96f, 1f);
                _morningSun.intensity = Mathf.Lerp(0.14f, sunset ? 0.62f : 0.56f, SunGlareLevel);
                _morningSun.shadows = LightShadows.None;

                var fillGo = new GameObject("NRP_MorningFill");
                fillGo.transform.SetParent(_root.transform, false);
                fillGo.transform.rotation = Quaternion.Euler(22f, 315f, 0f);
                _morningFill = fillGo.AddComponent<Light>();
                _morningFill.type = LightType.Directional;
                _morningFill.color = sunset ? new Color(0.56f, 0.30f, 0.62f, 1f) : new Color(0.62f, 0.72f, 0.86f, 1f);
                _morningFill.intensity = sunset ? 0.24f : 0.28f;
                _morningFill.shadows = LightShadows.None;
            }
            else if (mode == WeatherMode.MidnightFog)
            {
                var fillGo = new GameObject("NRP_MorningFill");
                fillGo.transform.SetParent(_root.transform, false);
                fillGo.transform.rotation = Quaternion.Euler(35f, 180f, 0f);
                _morningFill = fillGo.AddComponent<Light>();
                _morningFill.type = LightType.Directional;
                _morningFill.color = new Color(0.32f, 0.44f, 0.68f, 1f);
                _morningFill.intensity = 0.16f;
                _morningFill.shadows = LightShadows.None;
            }
            else if (mode == WeatherMode.Thunderstorm)
            {
                var lGo = new GameObject("NRP_Lightning");
                lGo.transform.SetParent(_root.transform, false);
                lGo.transform.rotation = Quaternion.Euler(58f, 200f, 0f);
                _lightningLight = lGo.AddComponent<Light>();
                _lightningLight.type = LightType.Directional;
                _lightningLight.color = new Color(0.76f, 0.86f, 1.00f, 1f);
                _lightningLight.intensity = 0f;
                _lightningLight.shadows = LightShadows.None;
                _nextLightningAt = Time.realtimeSinceStartup + 4.0f;
                _lightningFlashTimer = 0f;
                EnsureThunderAudio();
                _thunderAudio = lGo.AddComponent<AudioSource>();
                _thunderAudio.spatialBlend = 0f;
                _thunderAudio.playOnAwake = false;
                _thunderAudio.volume = 0.35f;
            }

            if (IsRainyMode(mode))
            {
                // 3D Rain streaks
                EnsureRainDropTexture();
                _rainGo = new GameObject("NRP_RainParticles");
                _rainGo.transform.SetParent(_root.transform, false);
                _rainPs = _rainGo.AddComponent<ParticleSystem>();
                ConfigureRainParticles(_rainGo, _rainPs, mode == WeatherMode.RainyMorning);

                if (WetEffectsEnabled)
                    EnsureWetSubObjects(mode);
            }

            Session.Log?.LogInfo($"Weather applied: {DisplayName(mode)} (wetFX={WetEffectsEnabled})");
        }

        private static void EnsureWetSubObjects(WeatherMode mode)
        {
            if (_root == null) return;
            bool morning = mode == WeatherMode.RainyMorning;

            if (_probeGo == null)
            {
                // Live ReflectionProbe so wet puddles reflect streetlights, neon, cars & skyscrapers in real time!
                try
                {
                    _probeGo = new GameObject("NRP_WetRoadProbe");
                    _probeGo.transform.SetParent(_root.transform, false);
                    _wetProbe = _probeGo.AddComponent<ReflectionProbe>();
                    _wetProbe.mode = ReflectionProbeMode.Realtime;
                    _wetProbe.refreshMode = ReflectionProbeRefreshMode.ViaScripting;
                    _wetProbe.timeSlicingMode = ReflectionProbeTimeSlicingMode.IndividualFaces;
                    _wetProbe.resolution = 64;
                    _wetProbe.farClipPlane = 85f;
                    _wetProbe.shadowDistance = 0f;
                    _wetProbe.size = new Vector3(140f, 50f, 140f);
                    _wetProbe.intensity = morning ? Mathf.Lerp(0.40f, 1.75f, SunGlareLevel) : Mathf.Lerp(0.55f, 1.95f, SunGlareLevel);
                    _wetProbe.boxProjection = true;
                    _probeTimer = 1.5f;
                    _probeDirty = true;
                }
                catch (Exception e) { Session.Log?.LogWarning("WetRoadProbe: " + e.Message); }
            }

            if (_splashGo == null)
            {
                EnsureRippleTexture();
                _splashGo = new GameObject("NRP_RainSplashes");
                _splashGo.transform.SetParent(_root.transform, false);
                _splashPs = _splashGo.AddComponent<ParticleSystem>();
                ConfigureSplashParticles(_splashGo, _splashPs, morning);
            }
        }

        private static void DestroyWetSubObjects()
        {
            if (_splashGo != null) { try { UnityEngine.Object.Destroy(_splashGo); } catch { } _splashGo = null; _splashPs = null; }
            if (_probeGo != null) { try { UnityEngine.Object.Destroy(_probeGo); } catch { } _probeGo = null; }
            _wetProbe = null;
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
            main.maxParticles = morning ? 700 : 600;
            main.startColor = new ParticleSystem.MinMaxGradient(
                morning ? new Color(0.76f, 0.84f, 0.94f, 0.42f) : new Color(0.76f, 0.85f, 0.96f, 0.38f));

            _rainEmissionBase = morning ? 460f : 380f;
            var emission = ps.emission;
            emission.enabled = true;
            emission.rateOverTime = _rainEmissionBase;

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

            // World 3D particle collision kills raindrops hitting roofs, tunnels, bridges & buildings immediately!
            try
            {
                var coll = ps.collision;
                coll.enabled = true;
                coll.type = ParticleSystemCollisionType.World;
                coll.mode = ParticleSystemCollisionMode.Collision3D;
                coll.quality = ParticleSystemCollisionQuality.Low;
                coll.voxelSize = 1.5f;
                coll.maxCollisionShapes = 48;
                coll.lifetimeLoss = 1.0f;
                coll.dampen = 1.0f;
                coll.bounce = 0f;
                coll.sendCollisionMessages = false;
            }
            catch { }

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
                morning ? new Color(0.70f, 0.78f, 0.88f, 0.30f) : new Color(0.55f, 0.65f, 0.78f, 0.34f));

            _splashEmissionBase = 180f;
            var em = ps.emission;
            em.enabled = true;
            em.rateOverTime = _splashEmissionBase;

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
                mat.color = morning ? new Color(0.75f, 0.83f, 0.92f, 0.32f) : new Color(0.60f, 0.72f, 0.86f, 0.36f);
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
            _splashPs = null;
            _probeGo = null;
            _wetProbe = null;
            _morningSun = null;
            _morningFill = null;
            _lightningLight = null;
            _thunderAudio = null;
            _lightningFlashTimer = 0f;
            _cloudMat = null;
        }

        private static void EnsureSunsetTexture()
        {
            if (_sunsetTex != null && LocalCar.Alive(_sunsetTex)) return;
            const int w = 128, h = 64;
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            UnityEngine.Object.DontDestroyOnLoad(tex);
            tex.wrapMode = TextureWrapMode.Repeat;
            tex.filterMode = FilterMode.Bilinear;
            Color zenith = new Color(0.16f, 0.12f, 0.34f, 0.68f);
            Color mid = new Color(0.68f, 0.26f, 0.38f, 0.56f);
            Color horizon = new Color(1.00f, 0.58f, 0.22f, 0.42f);
            for (int y = 0; y < h; y++)
            {
                float v = y / (float)(h - 1);
                Color baseCol = v < 0.45f ? Color.Lerp(horizon, mid, v / 0.45f) : Color.Lerp(mid, zenith, (v - 0.45f) / 0.55f);
                for (int x = 0; x < w; x++)
                {
                    float wisp = Mathf.Sin(x * 0.24f + y * 0.18f) * 0.06f + Mathf.Cos(x * 0.47f - y * 0.31f) * 0.04f;
                    var c = new Color(Mathf.Clamp01(baseCol.r + wisp), Mathf.Clamp01(baseCol.g + wisp * 0.6f), Mathf.Clamp01(baseCol.b + wisp * 0.8f), baseCol.a);
                    tex.SetPixel(x, y, c);
                }
            }
            tex.Apply();
            _sunsetTex = tex;
        }

        private static void EnsureThunderAudio()
        {
            if (_thunderClip != null && LocalCar.Alive(_thunderClip)) return;
            try
            {
                const int sr = 22050;
                const int len = sr * 2;
                var samples = new float[len];
                var rng = new System.Random(1337);
                float lp = 0f;
                for (int i = 0; i < len; i++)
                {
                    float t = i / (float)len;
                    float env = t < 0.08f ? t / 0.08f : Mathf.Pow(1f - t, 1.8f);
                    float noise = (float)(rng.NextDouble() * 2.0 - 1.0);
                    lp = lp * 0.94f + noise * 0.06f;
                    samples[i] = Mathf.Clamp(lp * env * 3.8f, -1f, 1f);
                }
                _thunderClip = AudioClip.Create("NRP_Thunder", len, 1, sr, false);
                _thunderClip.SetData(samples, 0);
                UnityEngine.Object.DontDestroyOnLoad(_thunderClip);
            }
            catch { }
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

        private static void EnsurePuddleMapTexture()
        {
            if (_puddleMapTex != null) return;
            const int s = 256;
            var tex = new Texture2D(s, s, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Repeat;
            tex.filterMode = FilterMode.Bilinear;

            float twoPi = Mathf.PI * 2f;
            for (int y = 0; y < s; y++)
            {
                float v = y / (float)s;
                float cy = Mathf.Cos(v * twoPi);
                float sy = Mathf.Sin(v * twoPi);
                for (int x = 0; x < s; x++)
                {
                    float u = x / (float)s;
                    float cx = Mathf.Cos(u * twoPi);
                    float sx = Mathf.Sin(u * twoPi);

                    // Seamless periodic multi-octave puddle noise (zero tiling seams on highways!)
                    float n1 = Mathf.PerlinNoise(cx * 1.45f + 3.1f, cy * 1.45f + sy * 0.65f + 5.7f);
                    float n2 = Mathf.PerlinNoise(sx * 1.85f + 8.3f, cy * 1.85f + cx * 0.55f + 2.4f);
                    float n3 = Mathf.PerlinNoise(cx * 3.4f + sx * 1.1f + 11.2f, sy * 3.4f + cy * 1.1f + 6.8f);
                    float val = n1 * 0.45f + n2 * 0.35f + n3 * 0.20f;

                    float puddle = Mathf.SmoothStep(0.46f, 0.59f, val);
                    // Damp asphalt: smooth=0.64, metal=0.12  |  Standing puddles: smooth=0.86, metal=0.30
                    float smooth = Mathf.Lerp(0.64f, 0.86f, puddle);
                    float metal = Mathf.Lerp(0.12f, 0.30f, puddle);
                    tex.SetPixel(x, y, new Color(metal, metal, metal, smooth));
                }
            }
            tex.Apply();
            _puddleMapTex = tex;
        }

        private static void EnsureCarRainTextures()
        {
            if (_carRainNormalTex != null && _carRainBeadTex != null) return;

            const int s = 256;
            var heights = new float[s * s];
            var beadMask = new float[s * s];
            var beadHi = new float[s * s];
            var rng = new System.Random(1997);

            void StampDrop(float cx, float cy, float rx, float ry, float strength)
            {
                int minX = Mathf.FloorToInt(cx - rx - 1f);
                int maxX = Mathf.CeilToInt(cx + rx + 1f);
                int minY = Mathf.FloorToInt(cy - ry - 1f);
                int maxY = Mathf.CeilToInt(cy + ry + 1f);

                for (int iy = minY; iy <= maxY; iy++)
                {
                    int py = ((iy % s) + s) % s;
                    float dy = (iy - cy) / ry;
                    for (int ix = minX; ix <= maxX; ix++)
                    {
                        int px = ((ix % s) + s) % s;
                        float dx = (ix - cx) / rx;
                        float r2 = dx * dx + dy * dy;
                        if (r2 >= 1f) continue;

                        int idx = py * s + px;
                        float h = Mathf.Sqrt(1f - r2) * strength;
                        if (h > heights[idx]) heights[idx] = h;

                        float m = Mathf.Clamp01(1f - r2);
                        if (m > beadMask[idx]) beadMask[idx] = m;

                        // Muted cool specular glint strictly below VHS bloom threshold
                        float hdx = dx + 0.28f;
                        float hdy = dy - 0.30f;
                        float hi = Mathf.Exp(-(hdx * hdx + hdy * hdy) * 10f);
                        if (hi > beadHi[idx]) beadHi[idx] = hi;
                    }
                }
            }

            // ~160 circular hemispherical water droplets (varying radii 2..7 px)
            for (int i = 0; i < 160; i++)
            {
                float cx = (float)(rng.NextDouble() * s);
                float cy = (float)(rng.NextDouble() * s);
                float r = 2.0f + (float)(rng.NextDouble() * 5.0);
                StampDrop(cx, cy, r, r, 1.0f + (r / 7f) * 0.6f);
            }

            // ~25 subtle elongated downward raindrop streaks
            for (int i = 0; i < 25; i++)
            {
                float cx = (float)(rng.NextDouble() * s);
                float cy = (float)(rng.NextDouble() * s);
                float rx = 1.6f + (float)(rng.NextDouble() * 1.4);
                float ry = 7.0f + (float)(rng.NextDouble() * 12.0);
                StampDrop(cx, cy, rx, ry, 0.85f);
            }

            var normTex = new Texture2D(s, s, TextureFormat.RGBA32, true, true);
            normTex.wrapMode = TextureWrapMode.Repeat;
            normTex.filterMode = FilterMode.Bilinear;
            normTex.anisoLevel = 4;

            var beadTex = new Texture2D(s, s, TextureFormat.RGBA32, true, false);
            beadTex.wrapMode = TextureWrapMode.Repeat;
            beadTex.filterMode = FilterMode.Bilinear;

            var normPixels = new Color[s * s];
            var beadPixels = new Color[s * s];

            for (int y = 0; y < s; y++)
            {
                int ym = (y - 1 + s) % s;
                int yp = (y + 1) % s;
                for (int x = 0; x < s; x++)
                {
                    int xm = (x - 1 + s) % s;
                    int xp = (x + 1) % s;
                    int idx = y * s + x;

                    float dX = (heights[y * s + xp] - heights[y * s + xm]) * 2.2f;
                    float dY = (heights[yp * s + x] - heights[ym * s + x]) * 2.2f;
                    Vector3 n = new Vector3(-dX, -dY, 1f).normalized;

                    // Dual-packed tangent normal: works for BOTH Unity DXT5nm (A,G) and standard RGB (R,G,B)!
                    float rx = n.x * 0.5f + 0.5f;
                    float gy = n.y * 0.5f + 0.5f;
                    float bz = n.z * 0.5f + 0.5f;
                    normPixels[idx] = new Color(rx, gy, bz, rx);

                    float m = beadMask[idx];
                    if (m <= 0.001f)
                    {
                        beadPixels[idx] = new Color(0f, 0f, 0f, 0f);
                    }
                    else
                    {
                        // Subtle dark wet contact rim + muted cool specular glint (no bloom/purple artifacts!)
                        float edge = Mathf.Clamp01((1f - m) * 1.8f) * Mathf.Clamp01(m * 4.0f);
                        float hi = beadHi[idx] * m;
                        float rCol = Mathf.Lerp(0.04f, 0.45f, hi);
                        float gCol = Mathf.Lerp(0.05f, 0.52f, hi);
                        float bCol = Mathf.Lerp(0.07f, 0.60f, hi);
                        float aCol = Mathf.Clamp01(edge * 0.34f + hi * 0.36f);
                        beadPixels[idx] = new Color(rCol, gCol, bCol, aCol);
                    }
                }
            }

            normTex.SetPixels(normPixels);
            normTex.Apply(true);
            beadTex.SetPixels(beadPixels);
            beadTex.Apply(true);

            _carRainNormalTex = normTex;
            _carRainBeadTex = beadTex;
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
    }
}
