using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using NightRunnersOnline.Core;
using UnityEngine;

namespace NightRunnersOnline.Game
{
    public class BuiltTrack
    {
        public string Id;
        public string Name;
        public GameObject Root;
        public Vector3 StartPos;
        public Vector3 StartForward;
        public Vector3 StartLocalOffset;
        public Vector3 FinishPos;
        public Vector3 FinishForward;
        public float HalfWidth;
        public List<Vector3> Checkpoints = new();
        public List<Vector3> CheckpointsLocal = new();
    }

    /// <summary>
    /// Builds silky-smooth custom sky race tracks with:
    /// - Skyline Drag: ONE single continuous BoxCollider road + continuous guardrails (zero seams/bumps!)
    /// - Midnight Circuit & Neon Drift Touge: ONE single welded continuous ribbon Mesh + MeshCollider
    ///   with 20 spline samples per segment, verified upward normals, and RCCAsphaltPhysics PhysicMaterial
    ///   so driving feels glass-smooth with real tire smoke and skidmarks!
    /// </summary>
    public static class CustomTrackBuilder
    {
        public const string DragId = "custom_drag";
        public const string CircuitId = "custom_circuit";
        public const string TougeId = "custom_touge";
        public const string DownhillId = "custom_downhill";
        public const string ArenaId = "custom_arena";

        private const float SkyElevation = 360f;
        private static Vector3 GetTrackAnchor() => LocalCar.WorldOrigin + new Vector3(0f, SkyElevation, 0f);

        private static Texture2D _asphaltTex;
        private static Texture2D _checkerTex;
        private static Texture2D _wallTex;
        private static Texture2D _curbTex;
        private static int _cachedRoadLayer = -1;
        private static PhysicMaterial _cachedRoadPhysMat;
        private static string _cachedRoadTag;
        private static Material _cachedRoadVisualMat;
        private static PhysicMaterial _smoothWallPhysMat;
        private static bool _loggedRoadMiss;

        public static void ResetCachedRoadLayer()
        {
            _cachedRoadLayer = -1;
            _cachedRoadPhysMat = null;
            _cachedRoadTag = null;
            _cachedRoadVisualMat = null;
            _loggedRoadMiss = false;
        }

        public static bool IsCustomTrack(string routeId)
            => routeId == DragId || routeId == CircuitId || routeId == TougeId || routeId == DownhillId || routeId == ArenaId;

        public static List<RaceRouteOption> GetTrackOptions()
        {
            return new List<RaceRouteOption>
            {
                new RaceRouteOption { Id = DragId, DisplayName = "[SKY TRACK] Skyline Drag (2.5 km)", IsCustom = true },
                new RaceRouteOption { Id = CircuitId, DisplayName = "[SKY TRACK] Midnight Circuit (Loop)", IsCustom = true },
                new RaceRouteOption { Id = TougeId, DisplayName = "[SKY TRACK] Neon Drift Touge (S-Curves)", IsCustom = true },
                new RaceRouteOption { Id = DownhillId, DisplayName = "[SKY TRACK] Mount Akina Downhill (3D)", IsCustom = true },
                new RaceRouteOption { Id = ArenaId, DisplayName = "[SKY TRACK] Neon Drift Park & Stunt Arena", IsCustom = true }
            };
        }

        private static PhysicMaterial WallPhysMat
        {
            get
            {
                if (_smoothWallPhysMat != null) return _smoothWallPhysMat;
                _smoothWallPhysMat = new PhysicMaterial
                {
                    name = "NRP_SmoothWall",
                    dynamicFriction = 0.02f,
                    staticFriction = 0.02f,
                    bounciness = 0.05f,
                    frictionCombine = PhysicMaterialCombine.Minimum,
                    bounceCombine = PhysicMaterialCombine.Minimum
                };
                return _smoothWallPhysMat;
            }
        }

        public static void EnsureCarCollidesWithRoadLayer(RCC_CarControllerV3 car, int roadLayer)
        {
            if (!LocalCar.Alive(car) || roadLayer < 0) return;
            try
            {
                Physics.IgnoreLayerCollision(car.gameObject.layer, roadLayer, false);
                var wcs = car.GetComponentsInChildren<RCC_WheelCollider>(true);
                if (wcs != null)
                {
                    for (int i = 0; i < wcs.Length; i++)
                    {
                        if (wcs[i] != null && wcs[i].gameObject != null)
                            Physics.IgnoreLayerCollision(wcs[i].gameObject.layer, roadLayer, false);
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// Raycasts directly underneath the player's car (ignoring triggers & self) to find the EXACT
        /// solid physics layer and asphalt PhysicMaterial that RCC WheelColliders drive on.
        /// </summary>
        public static int GetRoadLayer()
        {
            if (_cachedRoadLayer >= 0) return _cachedRoadLayer;
            if (!LocalCar.IsDriving) return 0;

            int resolved = 0; // Default layer fallback
            bool foundHit = false;
            try
            {
                var car = LocalCar.Car;
                if (LocalCar.Alive(car))
                {
                    int carLayer = car.gameObject.layer;
                    Vector3 origin = car.transform.position + Vector3.up * 1.5f;
                    var hits = Physics.RaycastAll(origin, Vector3.down, 25f, ~0, QueryTriggerInteraction.Ignore);
                    if (hits != null && hits.Length > 0)
                    {
                        float bestDist = float.MaxValue;
                        for (int i = 0; i < hits.Length; i++)
                        {
                            var h = hits[i];
                            var col = h.collider;
                            if (col == null || col.isTrigger || col.gameObject == null) continue;
                            if (col.transform.IsChildOf(car.transform) || col.transform == car.transform) continue;
                            int layer = col.gameObject.layer;
                            if (Physics.GetIgnoreLayerCollision(carLayer, layer)) continue;
                            if (h.distance < bestDist)
                            {
                                bestDist = h.distance;
                                resolved = layer;
                                foundHit = true;
                                if (col.sharedMaterial != null) _cachedRoadPhysMat = col.sharedMaterial;
                                try
                                {
                                    string tg = col.gameObject.tag;
                                    if (!string.IsNullOrEmpty(tg) && tg != "Untagged") _cachedRoadTag = tg;
                                }
                                catch { }
                                try
                                {
                                    var mr = col.GetComponent<MeshRenderer>() ?? col.GetComponentInParent<MeshRenderer>();
                                    if (mr != null && IsUsableRoadMaterial(mr.sharedMaterial))
                                        _cachedRoadVisualMat = new Material(mr.sharedMaterial);
                                }
                                catch { }
                            }
                        }
                    }

                    // If collider itself had no visual MeshRenderer, grab the closest city road/asphalt material!
                    if (_cachedRoadVisualMat == null)
                    {
                        try
                        {
                            var ds = LocalCar.DrivingScene;
                            if (LocalCar.Alive(ds) && ds.roadColliders != null)
                            {
                                var mrs = ds.roadColliders.GetComponentsInChildren<MeshRenderer>(false);
                                if (mrs != null)
                                {
                                    for (int i = 0; i < mrs.Length; i++)
                                    {
                                        if (mrs[i] != null && IsUsableRoadMaterial(mrs[i].sharedMaterial))
                                        {
                                            _cachedRoadVisualMat = new Material(mrs[i].sharedMaterial);
                                            break;
                                        }
                                    }
                                }
                            }
                        }
                        catch { }
                    }
                    if (_cachedRoadVisualMat == null)
                    {
                        try
                        {
                            var mrs = UnityEngine.Object.FindObjectsOfType<MeshRenderer>();
                            if (mrs != null)
                            {
                                for (int i = 0; i < mrs.Length; i++)
                                {
                                    var mr = mrs[i];
                                    if (mr == null || !mr.enabled || !mr.gameObject.activeInHierarchy) continue;
                                    if (mr.GetComponentInParent<CarLocalCustom>() != null) continue;
                                    if (!IsUsableRoadMaterial(mr.sharedMaterial)) continue;
                                    string nm = (mr.gameObject.name ?? "").ToLowerInvariant();
                                    string mn = (mr.sharedMaterial.name ?? "").ToLowerInvariant();
                                    if (nm.Contains("road") || nm.Contains("asphalt") || nm.Contains("highway") ||
                                        mn.Contains("road") || mn.Contains("asphalt") || mn.Contains("highway"))
                                    {
                                        _cachedRoadVisualMat = new Material(mr.sharedMaterial);
                                        break;
                                    }
                                }
                            }
                        }
                        catch { }
                    }

                    if (_cachedRoadPhysMat == null)
                    {
                        try
                        {
                            var gm = RCC_GroundMaterials.Instance;
                            if (gm != null && gm.frictions != null && gm.frictions.Length > 0 && gm.frictions[0] != null)
                                _cachedRoadPhysMat = gm.frictions[0].groundMaterial;
                        }
                        catch { }
                    }

                    EnsureCarCollidesWithRoadLayer(car, resolved);

                    if (foundHit)
                    {
                        _cachedRoadLayer = resolved;
                        Session.Log?.LogInfo(
                            $"Road layer resolved: {resolved} ({LayerMask.LayerToName(resolved)}) tag={_cachedRoadTag ?? "none"} " +
                            $"physMat={(_cachedRoadPhysMat != null ? _cachedRoadPhysMat.name : "none")} " +
                            $"visMat={(_cachedRoadVisualMat != null ? _cachedRoadVisualMat.name : "procedural")}");
                    }
                    else if (!_loggedRoadMiss)
                    {
                        _loggedRoadMiss = true;
                        Session.Log?.LogWarning($"Road layer raycast missed (not caching); using fallback {resolved}");
                    }
                }
            }
            catch { }
            return resolved;
        }

        private static bool IsUsableRoadMaterial(Material m)
        {
            if (m == null || !LocalCar.Alive(m) || m.shader == null) return false;
            string sn = (m.shader.name ?? "").ToLowerInvariant();
            string mn = (m.name ?? "").ToLowerInvariant();
            if (sn.Contains("unlit") || sn.Contains("particle") || sn.Contains("sprite") || sn.Contains("ui")) return false;
            if (mn.Contains("neon") || mn.Contains("gps") || mn.Contains("minimap") || mn.Contains("sky") || mn.Contains("glass")) return false;
            return true;
        }

        public static BuiltTrack Build(string trackId)
        {
            EnsureTextures();
            // Resolve road layer & asphalt PhysicMaterial and always ensure current car collides with it
            int rl = GetRoadLayer();
            EnsureCarCollidesWithRoadLayer(LocalCar.Car, rl);

            var root = new GameObject("NRP_CustomTrack_" + trackId);
            UnityEngine.Object.DontDestroyOnLoad(root);

            var built = trackId switch
            {
                CircuitId => BuildCircuit(root),
                TougeId => BuildTouge(root),
                DownhillId => BuildDownhill(root),
                ArenaId => BuildArena(root),
                _ => BuildDrag(root)
            };
            built.Id = trackId;
            built.Root = root;
            built.StartLocalOffset = root.transform.InverseTransformPoint(built.StartPos);
            built.CheckpointsLocal.Clear();
            for (int i = 0; i < built.Checkpoints.Count; i++)
                built.CheckpointsLocal.Add(root.transform.InverseTransformPoint(built.Checkpoints[i]));

            try
            {
                var ds = LocalCar.DrivingScene;
                if (LocalCar.Alive(ds) && ds.floatingPoint_objects != null)
                    ds.floatingPoint_objects.Add(root);
            }
            catch { }

            Physics.SyncTransforms();
            Session.Log?.LogInfo($"Custom track ready: {built.Name} at {built.StartPos} layer={rl} ({built.Checkpoints.Count} CPs)");
            return built;
        }

        public static void Destroy(BuiltTrack track)
        {
            if (track?.Root == null) return;
            try
            {
                var ds = LocalCar.DrivingScene;
                if (LocalCar.Alive(ds) && ds.floatingPoint_objects != null)
                    ds.floatingPoint_objects.Remove(track.Root);
            }
            catch { }
            try { UnityEngine.Object.Destroy(track.Root); } catch { }
            track.Root = null;
        }

        public static GameObject CreateRaceGates(Vector3 startPos, Vector3 startFwd, Vector3 finishPos, Vector3 finishFwd, float halfWidth = 11f)
        {
            EnsureTextures();
            var root = new GameObject("NRP_RaceGates");
            UnityEngine.Object.DontDestroyOnLoad(root);

            AddCheckeredStrip(root, startPos, startFwd, halfWidth, 3.6f);
            AddGantry(root, startPos, startFwd, halfWidth + 0.6f, new Color(0.12f, 0.58f, 0.75f), 10.5f, false);

            AddCheckeredStrip(root, finishPos, finishFwd, halfWidth, 4.8f);
            AddGantry(root, finishPos, finishFwd, halfWidth + 0.6f, new Color(0.85f, 0.68f, 0.14f), 11.5f, false);
            try
            {
                var ds = LocalCar.DrivingScene;
                if (LocalCar.Alive(ds) && ds.floatingPoint_objects != null)
                    ds.floatingPoint_objects.Add(root);
            }
            catch { }
            return root;
        }

        // ---------------- Track Definitions ----------------

        private static BuiltTrack BuildDrag(GameObject root)
        {
            Vector3 anchor = GetTrackAnchor();
            const float raceLength = 2200f;
            const float runoffBack = 100f;
            const float runoffFront = 400f;
            const float halfWidth = 14f; // 28m wide seamless neon drag strip!
            const float slabThickness = 4.0f;

            float totalStart = -runoffBack;
            float totalEnd = raceLength + runoffFront;
            float totalLen = totalEnd - totalStart;
            float midZ = (totalStart + totalEnd) * 0.5f;

            Vector3 startPos = anchor;
            Vector3 finishPos = anchor + new Vector3(0f, 0f, raceLength);
            Color neonA = new Color(0.08f, 0.92f, 1f);
            Color neonB = new Color(1f, 0.18f, 0.72f);

            int roadLayer = GetRoadLayer();

            // ONE SINGLE seamless BoxCollider road spanning the entire 2700m strip — zero bumps, zero seams!
            var roadMat = MakeRoadMaterial(1f, 1f);
            var roadGo = new GameObject("DragRoad_Seamless");
            roadGo.layer = roadLayer;
            if (!string.IsNullOrEmpty(_cachedRoadTag)) { try { roadGo.tag = _cachedRoadTag; } catch { } }
            roadGo.transform.SetParent(root.transform, false);
            roadGo.transform.position = anchor + new Vector3(0f, 0f, midZ);
            var bc = roadGo.AddComponent<BoxCollider>();
            bc.center = new Vector3(0f, -slabThickness * 0.5f, 0f);
            bc.size = new Vector3(halfWidth * 2f, slabThickness, totalLen);
            if (_cachedRoadPhysMat != null) bc.sharedMaterial = _cachedRoadPhysMat;

            // Visual road ribbon (real game asphalt tiling or crisp fallback markings)
            var roadPts = new List<Vector3> { anchor + new Vector3(0f, 0f, totalStart), anchor + new Vector3(0f, 0f, totalEnd) };
            bool realRoad = _cachedRoadVisualMat != null && LocalCar.Alive(_cachedRoadVisualMat);
            CreateRibbonVisual(root, "DragRoadVisual", roadPts, false, -halfWidth, halfWidth, 0f, 0f, roadMat, realRoad ? 12f : 20f, realRoad ? 2f : 1f);

            // ONE SINGLE seamless Left & Right Guardrail BoxCollider with smooth low-friction wall material
            var wallMat = MakeWallMaterial(totalLen / 18f, 1f);
            CreateSolidWallCube(root, "WallL_Seamless", anchor + new Vector3(-halfWidth - 0.7f, 0.7f, midZ),
                Quaternion.identity, new Vector3(1.4f, 2.2f, totalLen), wallMat, roadLayer);
            CreateSolidWallCube(root, "WallR_Seamless", anchor + new Vector3(+halfWidth + 0.7f, 0.7f, midZ),
                Quaternion.identity, new Vector3(1.4f, 2.2f, totalLen), wallMat, roadLayer);

            // Continuous neon trim strips along walls & road edges (zero z-fighting)
            var neonAMat = MakeUnlitColor(neonA);
            var neonBMat = MakeUnlitColor(neonB);
            CreateDecorCube(root, anchor + new Vector3(-halfWidth - 0.2f, 1.85f, midZ), Quaternion.identity, new Vector3(0.42f, 0.28f, totalLen), neonAMat);
            CreateDecorCube(root, anchor + new Vector3(+halfWidth + 0.2f, 1.85f, midZ), Quaternion.identity, new Vector3(0.42f, 0.28f, totalLen), neonBMat);
            CreateDecorCube(root, anchor + new Vector3(-halfWidth + 0.20f, 0.03f, midZ), Quaternion.identity, new Vector3(0.32f, 0.02f, totalLen), neonAMat);
            CreateDecorCube(root, anchor + new Vector3(+halfWidth - 0.20f, 0.03f, midZ), Quaternion.identity, new Vector3(0.32f, 0.02f, totalLen), neonBMat);

            // End caps
            CreateSolidWallCube(root, "EndBack", anchor + new Vector3(0f, 1.5f, totalStart), Quaternion.identity, new Vector3(halfWidth * 2.2f, 3.5f, 2f), wallMat, roadLayer);
            CreateSolidWallCube(root, "EndFront", anchor + new Vector3(0f, 1.5f, totalEnd), Quaternion.identity, new Vector3(halfWidth * 2.2f, 3.5f, 2f), wallMat, roadLayer);

            int idx = 0;
            for (float z = 125f; z < raceLength; z += 125f)
            {
                Color c = (idx++ % 2 == 0) ? neonA : neonB;
                AddGantry(root, anchor + new Vector3(0f, 0f, z), Vector3.forward, halfWidth + 0.5f, c, 8.6f, idx % 2 == 1);
            }

            AddCheckeredStrip(root, startPos, Vector3.forward, halfWidth, 4.5f);
            AddCheckeredStrip(root, finishPos, Vector3.forward, halfWidth, 6.5f);
            AddGantry(root, startPos, Vector3.forward, halfWidth + 0.5f, neonA, 10f, true);
            AddGantry(root, finishPos, Vector3.forward, halfWidth + 0.5f, new Color(1f, 0.85f, 0.12f), 12f, true);
            AddLaneBox(root, startPos + new Vector3(-3.2f, 0.04f, 0f), neonA);
            AddLaneBox(root, startPos + new Vector3(+3.2f, 0.04f, 0f), neonB);

            var cps = new List<Vector3>();
            const int cpCount = 8;
            for (int i = 1; i <= cpCount; i++)
                cps.Add(anchor + new Vector3(0f, 0f, raceLength * i / cpCount));

            return new BuiltTrack
            {
                Name = "Skyline Drag (2.2 km)",
                StartPos = startPos,
                StartForward = Vector3.forward,
                FinishPos = finishPos,
                FinishForward = Vector3.forward,
                HalfWidth = halfWidth,
                Checkpoints = cps
            };
        }

        private static BuiltTrack BuildCircuit(GameObject root)
        {
            Vector3 anchor = GetTrackAnchor();
            var ctrl = new List<Vector3>
            {
                new Vector3(0f, 0f, -200f),
                new Vector3(0f, 0f, 320f),
                new Vector3(110f, 0f, 560f),
                new Vector3(330f, 0f, 640f),
                new Vector3(530f, 0f, 500f),
                new Vector3(570f, 0f, 220f),
                new Vector3(470f, 0f, -20f),
                new Vector3(570f, 0f, -260f),
                new Vector3(510f, 0f, -520f),
                new Vector3(260f, 0f, -620f),
                new Vector3(60f, 0f, -480f)
            };
            for (int i = 0; i < ctrl.Count; i++) ctrl[i] += anchor;

            var pts = SampleCatmullRom(ctrl, closed: true, samplesPerSegment: 36);
            const float halfWidth = 13.5f;
            Color neonA = new Color(0.12f, 0.94f, 1f);
            Color neonB = new Color(1f, 0.24f, 0.45f);

            BuildSeamlessMeshTrack(root, pts, closed: true, halfWidth, neonA, neonB, archEvery: 30, addCurbs: true, addEndCaps: false);

            Vector3 startPos = pts[0];
            Vector3 startFwd = (pts[1] - pts[0]); startFwd.y = 0f; startFwd.Normalize();
            AddCheckeredStrip(root, startPos, startFwd, halfWidth, 5.5f);
            AddGantry(root, startPos, startFwd, halfWidth + 0.5f, new Color(1f, 0.85f, 0.12f), 11f, true);
            Vector3 r0 = Vector3.Cross(Vector3.up, startFwd).normalized;
            AddLaneBox(root, startPos - r0 * 3.2f + Vector3.up * 0.04f, neonA);
            AddLaneBox(root, startPos + r0 * 3.2f + Vector3.up * 0.04f, neonB);

            var cps = new List<Vector3>();
            const int cpCount = 12;
            for (int i = 1; i < cpCount; i++)
                cps.Add(pts[pts.Count * i / cpCount]);
            cps.Add(startPos);

            return new BuiltTrack
            {
                Name = "Midnight Circuit (Loop)",
                StartPos = startPos,
                StartForward = startFwd,
                FinishPos = startPos,
                FinishForward = startFwd,
                HalfWidth = halfWidth,
                Checkpoints = cps
            };
        }

        private static BuiltTrack BuildTouge(GameObject root)
        {
            Vector3 anchor = GetTrackAnchor();
            var ctrl = new List<Vector3>
            {
                new Vector3(0f, 0f, -90f),
                new Vector3(0f, 0f, 120f),
                new Vector3(120f, 0f, 300f),
                new Vector3(260f, 0f, 440f),
                new Vector3(140f, 0f, 650f),
                new Vector3(-70f, 0f, 770f),
                new Vector3(-230f, 0f, 950f),
                new Vector3(-110f, 0f, 1180f),
                new Vector3(150f, 0f, 1340f),
                new Vector3(290f, 0f, 1580f),
                new Vector3(120f, 0f, 1840f),
                new Vector3(-60f, 0f, 2060f),
                new Vector3(-60f, 0f, 2320f)
            };
            for (int i = 0; i < ctrl.Count; i++) ctrl[i] += anchor;

            var pts = SampleCatmullRom(ctrl, closed: false, samplesPerSegment: 36);
            const float halfWidth = 12.5f;
            Color neonA = new Color(1f, 0.74f, 0.12f);
            Color neonB = new Color(1f, 0.16f, 0.68f);

            BuildSeamlessMeshTrack(root, pts, closed: false, halfWidth, neonA, neonB, archEvery: 30, addCurbs: true, addEndCaps: true);

            int startIdx = 12;
            int finishIdx = pts.Count - 20;
            Vector3 startPos = pts[startIdx];
            Vector3 startFwd = (pts[startIdx + 1] - pts[startIdx]); startFwd.y = 0f; startFwd.Normalize();
            Vector3 finishPos = pts[finishIdx];
            Vector3 finishFwd = (pts[finishIdx + 1] - pts[finishIdx]); finishFwd.y = 0f; finishFwd.Normalize();

            AddCheckeredStrip(root, startPos, startFwd, halfWidth, 4.5f);
            AddGantry(root, startPos, startFwd, halfWidth + 0.5f, neonA, 10f, true);
            AddCheckeredStrip(root, finishPos, finishFwd, halfWidth, 6f);
            AddGantry(root, finishPos, finishFwd, halfWidth + 0.5f, new Color(0.22f, 1f, 0.55f), 11.5f, true);
            Vector3 r0 = Vector3.Cross(Vector3.up, startFwd).normalized;
            AddLaneBox(root, startPos - r0 * 3.2f + Vector3.up * 0.04f, neonA);
            AddLaneBox(root, startPos + r0 * 3.2f + Vector3.up * 0.04f, neonB);

            var cps = new List<Vector3>();
            const int cpCount = 12;
            for (int i = 1; i <= cpCount; i++)
            {
                int idx = startIdx + (finishIdx - startIdx) * i / cpCount;
                cps.Add(pts[Math.Clamp(idx, startIdx + 1, finishIdx)]);
            }

            return new BuiltTrack
            {
                Name = "Neon Drift Touge",
                StartPos = startPos,
                StartForward = startFwd,
                FinishPos = finishPos,
                FinishForward = finishFwd,
                HalfWidth = halfWidth,
                Checkpoints = cps
            };
        }

        private static BuiltTrack BuildDownhill(GameObject root)
        {
            Vector3 anchor = GetTrackAnchor();
            var ctrl = new List<Vector3>
            {
                new Vector3(0f, 130f, -60f),
                new Vector3(0f, 126f, 140f),
                new Vector3(135f, 112f, 340f),
                new Vector3(260f, 96f, 520f),
                new Vector3(95f, 78f, 730f),
                new Vector3(-130f, 60f, 890f),
                new Vector3(-240f, 44f, 1080f),
                new Vector3(-70f, 28f, 1280f),
                new Vector3(180f, 12f, 1450f),
                new Vector3(270f, -2f, 1660f),
                new Vector3(85f, -14f, 1860f),
                new Vector3(-40f, -24f, 2060f),
                new Vector3(-40f, -28f, 2280f)
            };
            for (int i = 0; i < ctrl.Count; i++) ctrl[i] += anchor;

            var pts = SampleCatmullRom(ctrl, closed: false, samplesPerSegment: 36);
            const float halfWidth = 12.5f;
            Color neonA = new Color(0.18f, 0.90f, 1f);
            Color neonB = new Color(1f, 0.36f, 0.14f);

            BuildSeamlessMeshTrack(root, pts, closed: false, halfWidth, neonA, neonB, archEvery: 30, addCurbs: true, addEndCaps: true);

            int startIdx = 10;
            int finishIdx = pts.Count - 18;
            Vector3 startPos = pts[startIdx];
            Vector3 startFwd = pts[startIdx + 1] - pts[startIdx]; startFwd.y = 0f; startFwd.Normalize();
            Vector3 finishPos = pts[finishIdx];
            Vector3 finishFwd = pts[finishIdx + 1] - pts[finishIdx]; finishFwd.y = 0f; finishFwd.Normalize();

            AddCheckeredStrip(root, startPos, startFwd, halfWidth, 4.5f);
            AddGantry(root, startPos, startFwd, halfWidth + 0.5f, neonA, 10f, true);
            AddCheckeredStrip(root, finishPos, finishFwd, halfWidth, 6f);
            AddGantry(root, finishPos, finishFwd, halfWidth + 0.5f, new Color(1f, 0.85f, 0.12f), 11.5f, true);

            var cps = new List<Vector3>();
            const int cpCount = 12;
            for (int i = 1; i <= cpCount; i++)
            {
                int idx = startIdx + (finishIdx - startIdx) * i / cpCount;
                cps.Add(pts[Math.Clamp(idx, startIdx + 1, finishIdx)]);
            }

            return new BuiltTrack
            {
                Name = "Mount Akina Downhill",
                StartPos = startPos,
                StartForward = startFwd,
                FinishPos = finishPos,
                FinishForward = finishFwd,
                HalfWidth = halfWidth,
                Checkpoints = cps
            };
        }

        private static BuiltTrack BuildArena(GameObject root)
        {
            Vector3 anchor = GetTrackAnchor();
            const float half = 120f;
            const float thickness = 4f;
            int roadLayer = GetRoadLayer();

            var floor = new GameObject("ArenaFloor_Seamless");
            floor.layer = roadLayer;
            if (!string.IsNullOrEmpty(_cachedRoadTag)) { try { floor.tag = _cachedRoadTag; } catch { } }
            floor.transform.SetParent(root.transform, false);
            floor.transform.position = anchor;
            var bc = floor.AddComponent<BoxCollider>();
            bc.center = new Vector3(0f, -thickness * 0.5f, 0f);
            bc.size = new Vector3(half * 2f, thickness, half * 2f);
            if (_cachedRoadPhysMat != null) bc.sharedMaterial = _cachedRoadPhysMat;

            var vis = GameObject.CreatePrimitive(PrimitiveType.Cube);
            vis.name = "ArenaFloor_Visual";
            var vc = vis.GetComponent<Collider>();
            if (vc != null) UnityEngine.Object.Destroy(vc);
            vis.transform.SetParent(root.transform, false);
            vis.transform.position = anchor + new Vector3(0f, -0.15f, 0f);
            vis.transform.localScale = new Vector3(half * 2f, 0.3f, half * 2f);
            var mr = vis.GetComponent<Renderer>();
            if (mr != null) mr.sharedMaterial = MakeRoadMaterial(12f, 12f);

            var wallMat = MakeWallMaterial(16f, 1f);
            var neonA = MakeUnlitColor(new Color(0.08f, 0.92f, 1f));
            var neonB = MakeUnlitColor(new Color(1f, 0.22f, 0.68f));
            CreateSolidWallCube(root, "WallN", anchor + new Vector3(0f, 1.8f, half), Quaternion.identity, new Vector3(half * 2f, 3.6f, 2f), wallMat, roadLayer);
            CreateSolidWallCube(root, "WallS", anchor + new Vector3(0f, 1.8f, -half), Quaternion.identity, new Vector3(half * 2f, 3.6f, 2f), wallMat, roadLayer);
            CreateSolidWallCube(root, "WallE", anchor + new Vector3(half, 1.8f, 0f), Quaternion.identity, new Vector3(2f, 3.6f, half * 2f), wallMat, roadLayer);
            CreateSolidWallCube(root, "WallW", anchor + new Vector3(-half, 1.8f, 0f), Quaternion.identity, new Vector3(2f, 3.6f, half * 2f), wallMat, roadLayer);

            // 4 illuminated drift donut pillars
            Vector3[] pillars = { new Vector3(-42f, 0f, -42f), new Vector3(42f, 0f, -42f), new Vector3(-42f, 0f, 42f), new Vector3(42f, 0f, 42f) };
            for (int i = 0; i < pillars.Length; i++)
            {
                var pGo = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                pGo.name = $"DriftPillar_{i}";
                pGo.layer = roadLayer;
                pGo.transform.SetParent(root.transform, false);
                pGo.transform.position = anchor + pillars[i] + Vector3.up * 5f;
                pGo.transform.localScale = new Vector3(7f, 5f, 7f);
                var pmr = pGo.GetComponent<Renderer>();
                if (pmr != null) pmr.sharedMaterial = (i % 2 == 0) ? neonA : neonB;
            }

            // 2 smooth low-angle stunt launch ramps
            Vector3[] rampPos = { new Vector3(0f, 0.9f, -15f), new Vector3(0f, 0.9f, 65f) };
            for (int i = 0; i < rampPos.Length; i++)
            {
                CreateSolidWallCube(root, $"StuntRamp_{i}", anchor + rampPos[i], Quaternion.Euler(-11f, 0f, 0f), new Vector3(16f, 0.6f, 18f), wallMat, roadLayer);
            }

            Vector3 startPos = anchor + new Vector3(0f, 0f, -85f);
            AddCheckeredStrip(root, startPos, Vector3.forward, 14f, 4.5f);
            AddGantry(root, startPos, Vector3.forward, 15f, new Color(0.08f, 0.92f, 1f), 10f, true);

            var cps = new List<Vector3>
            {
                anchor + new Vector3(-70f, 0f, -40f),
                anchor + new Vector3(-70f, 0f, 40f),
                anchor + new Vector3(0f, 0f, 80f),
                anchor + new Vector3(70f, 0f, 40f),
                anchor + new Vector3(70f, 0f, -40f),
                startPos
            };

            return new BuiltTrack
            {
                Name = "Neon Drift Park & Stunt Arena",
                StartPos = startPos,
                StartForward = Vector3.forward,
                FinishPos = startPos,
                FinishForward = Vector3.forward,
                HalfWidth = 14f,
                Checkpoints = cps
            };
        }

        // ---------------- Welded Single-Mesh Seamless Builder ----------------

        private static void ComputeNormals(List<Vector3> pts, bool closed, out Vector3[] rights, out float[] dists)
        {
            int n = pts.Count;
            rights = new Vector3[n];
            dists = new float[n];
            float total = 0f;
            for (int i = 0; i < n; i++)
            {
                if (i > 0) total += Vector3.Distance(pts[i - 1], pts[i]);
                dists[i] = total;

                Vector3 prev = closed ? pts[(i - 1 + n) % n] : pts[Math.Max(0, i - 1)];
                Vector3 next = closed ? pts[(i + 1) % n] : pts[Math.Min(n - 1, i + 1)];
                Vector3 tangent = next - prev;
                tangent.y = 0f;
                if (tangent.sqrMagnitude < 0.0001f) tangent = Vector3.forward;
                else tangent.Normalize();
                rights[i] = Vector3.Cross(Vector3.up, tangent).normalized;
            }
        }

        private static void BuildSeamlessMeshTrack(
            GameObject root, List<Vector3> pts, bool closed, float halfWidth,
            Color neonA, Color neonB, int archEvery, bool addCurbs, bool addEndCaps)
        {
            int n = pts.Count;
            if (n < 2) return;

            int roadLayer = GetRoadLayer();
            var roadMat = MakeRoadMaterial(1f, 1f);
            var wallMat = MakeWallMaterial(1f, 1f);
            var curbMat = MakeCurbMaterial(1f, 1f);
            var neonAMat = MakeUnlitColor(neonA);
            var neonBMat = MakeUnlitColor(neonB);

            float curbOuter = addCurbs ? halfWidth + 1.4f : halfWidth;
            float railOffset = curbOuter + 0.55f;

            // 1. SINGLE welded continuous Mesh + MeshCollider for the entire drivable surface (zero seams!)
            bool realRoad = _cachedRoadVisualMat != null && LocalCar.Alive(_cachedRoadVisualMat);
            var roadGo = CreateRibbonMeshObject(root, "Road_Seamless", pts, closed, -curbOuter - 0.5f, curbOuter + 0.5f, 0f, 0f,
                roadMat, realRoad ? 12f : 18f, realRoad ? 2f : 1f, addCollider: true, roadLayer, _cachedRoadPhysMat, forceUpNormals: true);
            if (!string.IsNullOrEmpty(_cachedRoadTag)) { try { roadGo.tag = _cachedRoadTag; } catch { } }

            // 2. Flat non-colliding painted curb ribbons (visual only so wheels NEVER jolt on curbs!)
            if (addCurbs)
            {
                CreateRibbonVisual(root, "CurbL_Visual", pts, closed, -curbOuter, -halfWidth, 0.015f, 0.015f, curbMat, 6f, 1f);
                CreateRibbonVisual(root, "CurbR_Visual", pts, closed, halfWidth, curbOuter, 0.015f, 0.015f, curbMat, 6f, 1f);
            }

            // 3. SINGLE welded continuous vertical guardrail Mesh + MeshCollider on Left & Right (smooth wall PhysicMaterial!)
            CreateWallMeshObject(root, "WallL_Seamless", pts, closed, -railOffset, 0f, 2.2f, faceRight: true, wallMat, 14f, roadLayer, WallPhysMat);
            CreateWallMeshObject(root, "WallR_Seamless", pts, closed, +railOffset, 0f, 2.2f, faceRight: false, wallMat, 14f, roadLayer, WallPhysMat);

            // 4. Continuous neon trim ribbons atop both walls
            CreateRibbonVisual(root, "NeonL_Visual", pts, closed, -railOffset - 0.22f, -railOffset + 0.22f, 2.22f, 2.22f, neonAMat, 20f, 1f);
            CreateRibbonVisual(root, "NeonR_Visual", pts, closed, +railOffset - 0.22f, +railOffset + 0.22f, 2.22f, 2.22f, neonBMat, 20f, 1f);

            // 5. Gantry arches along the track
            for (int i = 2; i < n - 2; i++)
            {
                if (archEvery <= 0 || i % archEvery != 0) continue;
                Vector3 fwd = pts[(i + 1) % n] - pts[i];
                fwd.y = 0f;
                if (fwd.sqrMagnitude < 0.001f) continue;
                Color c = ((i / archEvery) % 2 == 0) ? neonA : neonB;
                AddGantry(root, pts[i], fwd.normalized, railOffset - 0.2f, c, 8.6f, ((i / archEvery) % 2 == 0));
            }

            if (addEndCaps)
            {
                Vector3 f0 = (pts[1] - pts[0]); f0.y = 0f; f0.Normalize();
                CreateSolidWallCube(root, "EndBack", pts[0] + Vector3.up * 1.5f, Quaternion.LookRotation(f0, Vector3.up),
                    new Vector3(railOffset * 2.2f, 3.5f, 2f), wallMat, roadLayer);
                Vector3 fE = (pts[n - 1] - pts[n - 2]); fE.y = 0f; fE.Normalize();
                CreateSolidWallCube(root, "EndFront", pts[n - 1] + Vector3.up * 1.5f, Quaternion.LookRotation(fE, Vector3.up),
                    new Vector3(railOffset * 2.2f, 3.5f, 2f), wallMat, roadLayer);
            }
        }

        private static GameObject CreateRibbonVisual(
            GameObject parent, string name, List<Vector3> pts, bool closed,
            float leftOffset, float rightOffset, float leftY, float rightY,
            Material mat, float uvLengthMeters, float uvWidth)
        {
            return CreateRibbonMeshObject(parent, name, pts, closed, leftOffset, rightOffset, leftY, rightY,
                mat, uvLengthMeters, uvWidth, addCollider: false, layer: 0, physMat: null, forceUpNormals: true);
        }

        private static GameObject CreateRibbonMeshObject(
            GameObject parent, string name, List<Vector3> pts, bool closed,
            float leftOffset, float rightOffset, float leftY, float rightY,
            Material mat, float uvLengthMeters, float uvWidth,
            bool addCollider, int layer, PhysicMaterial physMat, bool forceUpNormals)
        {
            ComputeNormals(pts, closed, out var rights, out var dists);
            int n = pts.Count;
            int ringCount = closed ? n + 1 : n;
            float closeDist = closed ? (dists[n - 1] + Vector3.Distance(pts[n - 1], pts[0])) : dists[n - 1];

            var verts = new Vector3[ringCount * 2];
            var uvs = new Vector2[ringCount * 2];
            var norms = new Vector3[ringCount * 2];
            var tris = new int[(ringCount - 1) * 6];

            for (int i = 0; i < ringCount; i++)
            {
                int src = closed ? (i % n) : i;
                Vector3 p = pts[src];
                Vector3 r = rights[src];
                float d = (i == n && closed) ? closeDist : dists[src];
                float v = d / Math.Max(0.1f, uvLengthMeters);

                verts[i * 2] = p + r * leftOffset + Vector3.up * leftY;
                verts[i * 2 + 1] = p + r * rightOffset + Vector3.up * rightY;
                uvs[i * 2] = new Vector2(0f, v);
                uvs[i * 2 + 1] = new Vector2(uvWidth, v);
                if (forceUpNormals)
                {
                    norms[i * 2] = Vector3.up;
                    norms[i * 2 + 1] = Vector3.up;
                }
            }

            for (int i = 0; i < ringCount - 1; i++)
            {
                int a = i * 2;
                int b = a + 1;
                int c = a + 2;
                int d = a + 3;
                int t = i * 6;
                // Unity left-handed: (c - a) x (d - a) = fwd x right = +Vector3.up
                tris[t + 0] = a;
                tris[t + 1] = c;
                tris[t + 2] = d;
                tris[t + 3] = a;
                tris[t + 4] = d;
                tris[t + 5] = b;
            }

            var mesh = new Mesh { name = name + "_Mesh" };
            mesh.vertices = new Il2CppStructArray<Vector3>(verts);
            mesh.uv = new Il2CppStructArray<Vector2>(uvs);
            mesh.triangles = new Il2CppStructArray<int>(tris);
            if (forceUpNormals) mesh.normals = new Il2CppStructArray<Vector3>(norms);
            else mesh.RecalculateNormals();
            mesh.RecalculateBounds();

            var go = new GameObject(name);
            go.layer = layer;
            go.transform.SetParent(parent.transform, false);
            var mf = go.AddComponent<MeshFilter>();
            mf.sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;

            if (addCollider)
            {
                var mc = go.AddComponent<MeshCollider>();
                mc.sharedMesh = mesh;
                mc.convex = false;
                if (physMat != null) mc.sharedMaterial = physMat;
            }
            return go;
        }

        private static GameObject CreateWallMeshObject(
            GameObject parent, string name, List<Vector3> pts, bool closed,
            float offset, float bottomY, float topY, bool faceRight,
            Material mat, float uvLengthMeters, int layer, PhysicMaterial physMat)
        {
            ComputeNormals(pts, closed, out var rights, out var dists);
            int n = pts.Count;
            int ringCount = closed ? n + 1 : n;
            float closeDist = closed ? (dists[n - 1] + Vector3.Distance(pts[n - 1], pts[0])) : dists[n - 1];

            var verts = new Vector3[ringCount * 2];
            var uvs = new Vector2[ringCount * 2];
            var tris = new int[(ringCount - 1) * 6];

            for (int i = 0; i < ringCount; i++)
            {
                int src = closed ? (i % n) : i;
                Vector3 p = pts[src] + rights[src] * offset;
                float d = (i == n && closed) ? closeDist : dists[src];
                float u = d / Math.Max(0.1f, uvLengthMeters);

                verts[i * 2] = p + Vector3.up * bottomY;
                verts[i * 2 + 1] = p + Vector3.up * topY;
                uvs[i * 2] = new Vector2(u, 0f);
                uvs[i * 2 + 1] = new Vector2(u, 1f);
            }

            for (int i = 0; i < ringCount - 1; i++)
            {
                int b0 = i * 2;
                int t0 = b0 + 1;
                int b1 = b0 + 2;
                int t1 = b0 + 3;
                int ti = i * 6;
                if (faceRight)
                {
                    tris[ti + 0] = b0; tris[ti + 1] = t0; tris[ti + 2] = t1;
                    tris[ti + 3] = b0; tris[ti + 4] = t1; tris[ti + 5] = b1;
                }
                else
                {
                    tris[ti + 0] = b0; tris[ti + 1] = t1; tris[ti + 2] = t0;
                    tris[ti + 3] = b0; tris[ti + 4] = b1; tris[ti + 5] = t1;
                }
            }

            var mesh = new Mesh { name = name + "_Mesh" };
            mesh.vertices = new Il2CppStructArray<Vector3>(verts);
            mesh.uv = new Il2CppStructArray<Vector2>(uvs);
            mesh.triangles = new Il2CppStructArray<int>(tris);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();

            var go = new GameObject(name);
            go.layer = layer;
            go.transform.SetParent(parent.transform, false);
            var mf = go.AddComponent<MeshFilter>();
            mf.sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;

            var mc = go.AddComponent<MeshCollider>();
            mc.sharedMesh = mesh;
            mc.convex = false;
            if (physMat != null) mc.sharedMaterial = physMat;
            return go;
        }

        // ---------------- Primitives ----------------

        private static GameObject CreateSolidWallCube(GameObject parent, string name, Vector3 pos, Quaternion rot, Vector3 scale, Material mat, int layer)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            go.layer = layer;
            var col = go.GetComponent<Collider>();
            if (col != null) col.sharedMaterial = WallPhysMat;
            go.transform.SetParent(parent.transform, false);
            go.transform.position = pos;
            go.transform.rotation = rot;
            go.transform.localScale = scale;
            var mr = go.GetComponent<Renderer>();
            if (mr != null) mr.sharedMaterial = mat;
            return go;
        }

        private static void CreateDecorCube(GameObject parent, Vector3 pos, Quaternion rot, Vector3 scale, Material mat)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var col = go.GetComponent<Collider>();
            if (col != null) UnityEngine.Object.Destroy(col);
            go.transform.SetParent(parent.transform, false);
            go.transform.position = pos;
            go.transform.rotation = rot;
            go.transform.localScale = scale;
            var mr = go.GetComponent<Renderer>();
            if (mr != null) mr.sharedMaterial = mat;
        }

        private static void AddGantry(GameObject parent, Vector3 pos, Vector3 fwd, float halfSpan, Color neonColor, float height, bool addLight)
        {
            var group = new GameObject("Gantry");
            group.transform.SetParent(parent.transform, false);
            group.transform.position = pos;
            var flatFwd = new Vector3(fwd.x, 0f, fwd.z);
            if (flatFwd.sqrMagnitude > 0.001f) group.transform.rotation = Quaternion.LookRotation(flatFwd.normalized, Vector3.up);

            var pillarMat = MakeUnlitColor(new Color(0.18f, 0.21f, 0.29f));
            var neonMat = MakeUnlitColor(neonColor);

            LocalDecor(group, new Vector3(-halfSpan, height * 0.5f, 0f), new Vector3(0.75f, height, 1.0f), pillarMat);
            LocalDecor(group, new Vector3(+halfSpan, height * 0.5f, 0f), new Vector3(0.75f, height, 1.0f), pillarMat);
            LocalDecor(group, new Vector3(0f, height, 0f), new Vector3(halfSpan * 2f + 1.0f, 0.85f, 1.1f), pillarMat);
            LocalDecor(group, new Vector3(0f, height - 0.5f, 0f), new Vector3(halfSpan * 2f - 0.3f, 0.38f, 0.55f), neonMat);
            LocalDecor(group, new Vector3(-halfSpan + 0.42f, height * 0.52f, 0f), new Vector3(0.24f, height * 0.88f, 0.38f), neonMat);
            LocalDecor(group, new Vector3(+halfSpan - 0.42f, height * 0.52f, 0f), new Vector3(0.24f, height * 0.88f, 0.38f), neonMat);

            if (addLight)
            {
                var lgo = new GameObject("ArchLight");
                lgo.transform.SetParent(group.transform, false);
                lgo.transform.localPosition = new Vector3(0f, height - 1.2f, 0f);
                var light = lgo.AddComponent<Light>();
                light.type = LightType.Point;
                light.color = neonColor;
                light.range = 24f;
                light.intensity = 0.85f;
            }
        }

        private static void LocalDecor(GameObject parent, Vector3 localPos, Vector3 scale, Material mat)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var col = go.GetComponent<Collider>();
            if (col != null) UnityEngine.Object.Destroy(col);
            go.transform.SetParent(parent.transform, false);
            go.transform.localPosition = localPos;
            go.transform.localScale = scale;
            var mr = go.GetComponent<Renderer>();
            if (mr != null) mr.sharedMaterial = mat;
        }

        private static void AddCheckeredStrip(GameObject parent, Vector3 pos, Vector3 fwd, float halfWidth, float depth)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = "CheckeredLine";
            var col = go.GetComponent<Collider>();
            if (col != null) UnityEngine.Object.Destroy(col);
            go.transform.SetParent(parent.transform, false);
            go.transform.position = pos + Vector3.up * 0.03f;
            var flatFwd = new Vector3(fwd.x, 0f, fwd.z);
            if (flatFwd.sqrMagnitude > 0.001f) go.transform.rotation = Quaternion.LookRotation(flatFwd.normalized, Vector3.up);
            go.transform.localScale = new Vector3(halfWidth * 1.98f, 0.02f, depth);
            var mr = go.GetComponent<Renderer>();
            if (mr != null) mr.sharedMaterial = MakeUnlitTextured(_checkerTex, 4f, 1f);
        }

        private static void AddLaneBox(GameObject parent, Vector3 pos, Color color)
        {
            var mat = MakeUnlitColor(color);
            CreateDecorCube(parent, pos + new Vector3(-1.45f, 0f, 0f), Quaternion.identity, new Vector3(0.20f, 0.02f, 5.4f), mat);
            CreateDecorCube(parent, pos + new Vector3(+1.45f, 0f, 0f), Quaternion.identity, new Vector3(0.20f, 0.02f, 5.4f), mat);
            CreateDecorCube(parent, pos + new Vector3(0f, 0f, 2.7f), Quaternion.identity, new Vector3(3.1f, 0.02f, 0.22f), mat);
        }

        // ---------------- Spline Math ----------------

        private static List<Vector3> SampleCatmullRom(List<Vector3> ctrl, bool closed, int samplesPerSegment)
        {
            var result = new List<Vector3>();
            int count = ctrl.Count;
            int segs = closed ? count : count - 1;
            for (int i = 0; i < segs; i++)
            {
                Vector3 p0 = ctrl[closed ? (i - 1 + count) % count : Math.Max(0, i - 1)];
                Vector3 p1 = ctrl[i];
                Vector3 p2 = ctrl[closed ? (i + 1) % count : Math.Min(count - 1, i + 1)];
                Vector3 p3 = ctrl[closed ? (i + 2) % count : Math.Min(count - 1, i + 2)];

                for (int s = 0; s < samplesPerSegment; s++)
                    result.Add(CatmullRom(p0, p1, p2, p3, s / (float)samplesPerSegment));
            }
            if (!closed) result.Add(ctrl[count - 1]);
            return result;
        }

        private static Vector3 CatmullRom(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float t)
        {
            float t2 = t * t;
            float t3 = t2 * t;
            return 0.5f * ((2f * p1)
                + (-p0 + p2) * t
                + (2f * p0 - 5f * p1 + 4f * p2 - p3) * t2
                + (-p0 + 3f * p1 - 3f * p2 + p3) * t3);
        }

        // ---------------- Bright Self-Lit Textures & Materials ----------------

        private static void EnsureTextures()
        {
            if (_asphaltTex == null)
            {
                const int s = 256;
                var tex = new Texture2D(s, s, TextureFormat.RGBA32, true);
                tex.wrapMode = TextureWrapMode.Repeat;
                tex.filterMode = FilterMode.Bilinear;
                var rng = new System.Random(1337);
                for (int y = 0; y < s; y++)
                {
                    bool dash = (y % 64) < 34;
                    for (int x = 0; x < s; x++)
                    {
                        float g = (float)(rng.NextDouble() * 0.06 - 0.03);
                        Color c = new Color(0.20f + g, 0.22f + g, 0.27f + g, 1f);
                        if ((x > 38 && x < 76) || (x > 180 && x < 218)) c *= 0.80f;
                        if (x < 10 || x >= s - 10) c = new Color(0.25f, 0.92f, 1.0f, 1f);
                        else if (dash && x >= s / 2 - 5 && x <= s / 2 + 5) c = new Color(1.0f, 0.84f, 0.18f, 1f);
                        c.a = 1f;
                        tex.SetPixel(x, y, c);
                    }
                }
                tex.Apply();
                _asphaltTex = tex;
            }

            if (_curbTex == null)
            {
                const int s = 64;
                var tex = new Texture2D(s, s, TextureFormat.RGBA32, true);
                tex.wrapMode = TextureWrapMode.Repeat;
                for (int y = 0; y < s; y++)
                {
                    Color c = y < s / 2 ? new Color(1f, 0.18f, 0.18f, 1f) : new Color(0.95f, 0.95f, 0.98f, 1f);
                    for (int x = 0; x < s; x++) tex.SetPixel(x, y, c);
                }
                tex.Apply();
                _curbTex = tex;
            }

            if (_checkerTex == null)
            {
                const int s = 128;
                var tex = new Texture2D(s, s, TextureFormat.RGBA32, true);
                tex.wrapMode = TextureWrapMode.Repeat;
                for (int y = 0; y < s; y++)
                    for (int x = 0; x < s; x++)
                        tex.SetPixel(x, y, (((x / 16) + (y / 16)) % 2 == 0) ? Color.white : new Color(0.08f, 0.08f, 0.10f, 1f));
                tex.Apply();
                _checkerTex = tex;
            }

            if (_wallTex == null)
            {
                const int s = 64;
                var tex = new Texture2D(s, s, TextureFormat.RGBA32, true);
                tex.wrapMode = TextureWrapMode.Repeat;
                for (int y = 0; y < s; y++)
                {
                    for (int x = 0; x < s; x++)
                    {
                        bool stripe = y > 22 && y < 40 && ((x + y) % 24) < 12;
                        Color c = stripe ? new Color(0.98f, 0.72f, 0.12f, 1f) : new Color(0.20f, 0.23f, 0.30f, 1f);
                        tex.SetPixel(x, y, c);
                    }
                }
                tex.Apply();
                _wallTex = tex;
            }
        }

        private static Material MakeUnlitColor(Color color)
        {
            var shader = Shader.Find("Unlit/Color") ?? Shader.Find("Standard") ?? Shader.Find("Diffuse");
            var mat = new Material(shader);
            Color soft = color * 0.72f;
            soft.a = 1f;
            mat.color = soft;
            try
            {
                mat.EnableKeyword("_EMISSION");
                mat.SetColor("_EmissionColor", soft * 0.45f);
            }
            catch { }
            return mat;
        }

        private static Material MakeUnlitTextured(Texture2D tex, float scaleX, float scaleY)
        {
            var shader = Shader.Find("Unlit/Texture") ?? Shader.Find("Standard") ?? Shader.Find("Diffuse");
            var mat = new Material(shader);
            mat.color = Color.white;
            mat.mainTexture = tex;
            mat.mainTextureScale = new Vector2(scaleX, scaleY);
            return mat;
        }

        private static Material MakeRoadMaterial(float sx, float sy)
        {
            if (_cachedRoadVisualMat != null && LocalCar.Alive(_cachedRoadVisualMat))
            {
                try
                {
                    var clone = new Material(_cachedRoadVisualMat);
                    clone.mainTextureScale = new Vector2(sx, sy);
                    return clone;
                }
                catch { }
            }
            return MakeUnlitTextured(_asphaltTex, sx, sy);
        }
        private static Material MakeCurbMaterial(float sx, float sy) => MakeUnlitTextured(_curbTex, sx, sy);
        private static Material MakeWallMaterial(float sx, float sy) => MakeUnlitTextured(_wallTex, sx, sy);
    }
}
