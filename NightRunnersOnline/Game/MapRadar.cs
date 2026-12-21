using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using NightRunnersOnline.Core;
using UnityEngine;

namespace NightRunnersOnline.Game
{
    /// <summary>Radar overlay: projects other players onto the game's actual mini-map and pause big map.</summary>
    public static class MapRadar
    {
        private static readonly Color[] Palette =
        {
            new Color(0.25f, 0.75f, 1f), new Color(1f, 0.35f, 0.35f), new Color(0.4f, 1f, 0.45f),
            new Color(1f, 0.85f, 0.2f), new Color(0.85f, 0.4f, 1f), new Color(1f, 0.55f, 0.15f),
            new Color(0.2f, 1f, 0.9f), new Color(1f, 0.4f, 0.75f)
        };

        private static readonly Dictionary<string, int> Colors = new();
        private static readonly Dictionary<string, GameObject> _nativeDots = new();
        private static Texture2D _dot;
        private static Texture2D _circle;
        private static Texture2D _outlinedCircleTex;
        private static Shader _dotShader;
        private static Camera _cachedMiniCam;
        private static float _miniCamNextScan;

        public static Color ColorFor(string guid)
        {
            if (Colors.TryGetValue(guid, out int idx)) return Palette[idx % Palette.Length];
            idx = Colors.Count + 1;
            Colors[guid] = idx;
            return Palette[idx % Palette.Length];
        }

        public static void Reset()
        {
            Colors.Clear();
            ClearNativeDots();
        }

        private static Texture2D EnsureOutlinedCircleTex()
        {
            if (_outlinedCircleTex != null && LocalCar.Alive(_outlinedCircleTex)) return _outlinedCircleTex;
            const int s = 64;
            var tex = new Texture2D(s, s, TextureFormat.RGBA32, false);
            UnityEngine.Object.DontDestroyOnLoad(tex);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            float center = (s - 1) * 0.5f;
            float maxR = s * 0.5f;
            for (int y = 0; y < s; y++)
            {
                for (int x = 0; x < s; x++)
                {
                    float r = Mathf.Sqrt((x - center) * (x - center) + (y - center) * (y - center)) / maxR;
                    if (r > 0.96f)
                    {
                        tex.SetPixel(x, y, new Color(0f, 0f, 0f, 0f));
                    }
                    else if (r > 0.78f)
                    {
                        float a = Mathf.Clamp01((0.96f - r) / 0.08f);
                        tex.SetPixel(x, y, new Color(0.06f, 0.06f, 0.06f, a));
                    }
                    else
                    {
                        tex.SetPixel(x, y, new Color(1f, 1f, 1f, 1f));
                    }
                }
            }
            tex.Apply();
            _outlinedCircleTex = tex;
            return _outlinedCircleTex;
        }

        private static readonly HashSet<string> _activeDotGuids = new();

        public static void UpdateNativeDots()
        {
            if (Session.Players.Count <= 1 && _nativeDots.Count == 0) return;

            if (!Session.InSession || !LocalCar.IsDriving)
            {
                foreach (var kv in _nativeDots)
                    if (LocalCar.Alive(kv.Value) && kv.Value.activeSelf) kv.Value.SetActive(false);
                return;
            }

            var ds = LocalCar.DrivingScene;
            if (!LocalCar.Alive(ds)) return;

            int gpsLayer = 25;
            float gpsY = 7f;
            try
            {
                if (ds.miniMap_gpsRoad != null)
                {
                    gpsLayer = ds.miniMap_gpsRoad.layer;
                    gpsY = ds.miniMap_gpsRoad.transform.position.y + 8f;
                }
                else if (ds.scene_GPSmesh != null)
                {
                    gpsLayer = ds.scene_GPSmesh.layer;
                    gpsY = ds.scene_GPSmesh.transform.position.y + 8f;
                }
                else if (ds.miniMap_lineRenderer != null && ds.miniMap_lineRenderer.gameObject != null)
                {
                    gpsLayer = ds.miniMap_lineRenderer.gameObject.layer;
                    var lc = LocalCar.Car;
                    if (LocalCar.Alive(lc)) gpsY = lc.transform.position.y + 8f;
                }
            }
            catch { }

            double now = Time.realtimeSinceStartup;
            var ghosts = Bootstrap.Ghosts;
            _activeDotGuids.Clear();

            foreach (var kvp in Session.Players)
            {
                var p = kvp.Value;
                if (p == null || p.Guid == Session.MyGuid) continue;
                _activeDotGuids.Add(p.Guid);

                bool hasPos = false;
                Vector3 worldPos = Vector3.zero;

                if (ghosts != null && ghosts.All != null)
                {
                    foreach (var g in ghosts.All)
                    {
                        if (g != null && g.Guid == p.Guid && LocalCar.Alive(g.Root))
                        {
                            worldPos = g.Root.transform.position;
                            hasPos = true;
                            break;
                        }
                    }
                }

                if (!hasPos && Session.States.TryGetValue(p.Guid, out var st) && st != null && (now - st.Time) < 8.0)
                {
                    worldPos = LocalCar.ToLocalPos(st.Position);
                    hasPos = true;
                }

                if (!hasPos)
                {
                    if (_nativeDots.TryGetValue(p.Guid, out var hiddenDot) && LocalCar.Alive(hiddenDot) && hiddenDot.activeSelf)
                        hiddenDot.SetActive(false);
                    continue;
                }

                if (!_nativeDots.TryGetValue(p.Guid, out var dot) || !LocalCar.Alive(dot))
                {
                    try
                    {
                        dot = GameObject.CreatePrimitive(PrimitiveType.Quad);
                        dot.name = $"NRP_GpsDot_{p.Guid}";
                        UnityEngine.Object.DontDestroyOnLoad(dot);
                        var col = dot.GetComponent<Collider>();
                        if (col != null) UnityEngine.Object.Destroy(col);
                        dot.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
                        dot.transform.localScale = new Vector3(22f, 22f, 1f);
                        _dotShader ??= Shader.Find("Sprites/Default")
                                    ?? Shader.Find("Unlit/Transparent")
                                    ?? Shader.Find("Particles/Alpha Blended");
                        var mat = new Material(_dotShader)
                        {
                            mainTexture = EnsureOutlinedCircleTex(),
                            color = ColorFor(p.Guid)
                        };
                        var mr = dot.GetComponent<Renderer>();
                        if (mr != null)
                        {
                            mr.sharedMaterial = mat;
                            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                            mr.receiveShadows = false;
                        }
                        _nativeDots[p.Guid] = dot;
                    }
                    catch { continue; }
                }

                dot.layer = gpsLayer;
                dot.transform.position = new Vector3(worldPos.x, gpsY, worldPos.z);
                if (!dot.activeSelf) dot.SetActive(true);
            }

            List<string> stale = null;
            foreach (var kv in _nativeDots)
            {
                if (!_activeDotGuids.Contains(kv.Key))
                    (stale ??= new List<string>()).Add(kv.Key);
            }
            if (stale != null)
            {
                for (int i = 0; i < stale.Count; i++)
                {
                    string guid = stale[i];
                    if (_nativeDots.TryGetValue(guid, out var go) && LocalCar.Alive(go))
                        try { UnityEngine.Object.Destroy(go); } catch { }
                    _nativeDots.Remove(guid);
                }
            }
        }

        public static void ClearNativeDots()
        {
            foreach (var kv in _nativeDots)
            {
                try { if (LocalCar.Alive(kv.Value)) UnityEngine.Object.Destroy(kv.Value); } catch { }
            }
            _nativeDots.Clear();
        }

        private static Texture2D Dot
        {
            get
            {
                if (_dot != null && LocalCar.Alive(_dot)) return _dot;
                _dot = new Texture2D(1, 1);
                _dot.SetPixel(0, 0, Color.white);
                _dot.Apply();
                return _dot;
            }
        }

        private static Texture2D Circle
        {
            get
            {
                if (_circle != null && LocalCar.Alive(_circle)) return _circle;
                const int s = 32;
                var tex = new Texture2D(s, s, TextureFormat.RGBA32, false);
                tex.wrapMode = TextureWrapMode.Clamp;
                tex.filterMode = FilterMode.Bilinear;
                float center = (s - 1) * 0.5f;
                float radius = s * 0.44f;
                for (int y = 0; y < s; y++)
                {
                    for (int x = 0; x < s; x++)
                    {
                        float d = Mathf.Sqrt((x - center) * (x - center) + (y - center) * (y - center));
                        float a = Mathf.Clamp01((radius + 0.75f - d) / 1.5f);
                        tex.SetPixel(x, y, new Color(1f, 1f, 1f, a));
                    }
                }
                tex.Apply();
                _circle = tex;
                return _circle;
            }
        }

        private static void DrawCircleDot(Vector2 pos, Color color, float size)
        {
            float outSz = size + 2f;
            GUI.color = new Color(0f, 0f, 0f, 0.85f);
            GUI.DrawTexture(new Rect(pos.x - outSz * 0.5f, pos.y - outSz * 0.5f, outSz, outSz), Circle);
            GUI.color = color;
            GUI.DrawTexture(new Rect(pos.x - size * 0.5f, pos.y - size * 0.5f, size, size), Circle);
            GUI.color = Color.white;
        }

        public static void Draw(Vector3 myPos, Quaternion myRot, bool big, pauseMenu pause = null, drivingScene driving = null)
        {
            if (!Session.InSession) return;
            // Mini-map player dots & race route now render natively on SAT GPS v2.0.1 Layer 25 (zero misalignment!).
            if (!big) return;

            var style = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                alignment = TextAnchor.MiddleCenter
            };
            var old = GUI.matrix;
            GUI.matrix = Matrix4x4.identity;

            DrawBigMap(myPos, pause, driving, style);

            GUI.matrix = old;
            GUI.color = Color.white;
        }

        /// <summary>
        /// Dedicated, always-visible heading-up Race GPS Radar (top-right) so players ALWAYS
        /// see the exact road direction, opponent position, checkpoints, and finish line!
        /// </summary>
        private static void DrawDedicatedRaceRadar(Vector3 myPos, Quaternion myRot, GUIStyle style)
        {
            var cps = RaceManager.GetRemainingRoutePathLocal();
            if (cps.Count == 0) return;

            const float size = 190f;
            const float radius = 82f;
            const float range = 450f;
            var box = new Rect(Screen.width - size - 18f, 18f, size, size + 22f);
            Vector2 center = new Vector2(box.x + size * 0.5f, box.y + 22f + size * 0.5f);

            // Dark translucent radar card with cyan neon header
            GUI.color = new Color(0.04f, 0.06f, 0.11f, 0.86f);
            GUI.DrawTexture(box, Dot);
            GUI.color = new Color(0.12f, 0.86f, 1f, 0.85f);
            GUI.DrawTexture(new Rect(box.x, box.y, box.width, 2f), Dot);
            GUI.DrawTexture(new Rect(box.x, box.yMax - 1f, box.width, 1f), Dot);
            GUI.DrawTexture(new Rect(box.x, box.y, 1f, box.height), Dot);
            GUI.DrawTexture(new Rect(box.xMax - 1f, box.y, 1f, box.height), Dot);
            GUI.color = Color.white;

            var hdr = new GUIStyle(style) { fontSize = 10, fontStyle = FontStyle.Bold };
            hdr.normal.textColor = new Color(0.12f, 0.86f, 1f);
            GUI.Label(new Rect(box.x, box.y + 3f, box.width, 18f), "RACE GPS (HEADING UP)", hdr);

            // Heading-up rotation: forward is ALWAYS UP on the radar!
            float yawRad = myRot.eulerAngles.y * Mathf.Deg2Rad;
            float cs = Mathf.Cos(yawRad), sn = Mathf.Sin(yawRad);

            Vector2 ToRadar(Vector3 worldPos)
            {
                Vector3 d = worldPos - myPos;
                // Rotate by player's yaw so car forward = (0, -1) on screen (UP)
                float rx = d.x * cs - d.z * sn;
                float rz = d.x * sn + d.z * cs;
                Vector2 off = Vector2.ClampMagnitude(new Vector2(rx, -rz) / range * radius, radius);
                return center + off;
            }

            // Draw full remaining race route line
            Vector2 prev = center;
            for (int i = 0; i < cps.Count; i++)
            {
                Vector2 pt = ToRadar(cps[i]);
                bool isFin = i == cps.Count - 1;
                DrawLine(prev, pt, isFin ? new Color(1f, 0.85f, 0.15f, 0.95f) : new Color(0.15f, 0.92f, 1f, 0.85f), 2.6f);
                if (i == 0 || isFin)
                {
                    float sz = isFin ? 9f : 7f;
                    GUI.color = isFin ? new Color(1f, 0.85f, 0.12f) : new Color(0.15f, 0.92f, 1f);
                    GUI.DrawTexture(new Rect(pt.x - sz * 0.5f, pt.y - sz * 0.5f, sz, sz), Dot);
                    GUI.color = Color.white;
                    if (isFin)
                    {
                        var fs = new GUIStyle(style) { fontSize = 9, fontStyle = FontStyle.Bold };
                        fs.normal.textColor = new Color(1f, 0.88f, 0.2f);
                        GUI.Label(new Rect(pt.x - 28f, pt.y + 5f, 56f, 14f), "FINISH", fs);
                    }
                }
                prev = pt;
            }

            // Draw opponent car dot (clean circle, smaller than player marker)
            foreach (var p in new List<PlayerInfo>(Session.Players.Values))
            {
                if (p == null || p.Guid == Session.MyGuid) continue;
                if (!Session.States.TryGetValue(p.Guid, out var st) || st == null) continue;
                Vector2 pt = ToRadar(LocalCar.ToLocalPos(st.Position));
                DrawCircleDot(pt, ColorFor(p.Guid), 7f);
            }

            // Draw YOU at center (white arrow)
            var youS = new GUIStyle(style) { fontSize = 13, fontStyle = FontStyle.Bold };
            youS.normal.textColor = Color.white;
            GUI.Label(new Rect(center.x - 10f, center.y - 10f, 20f, 20f), "▲", youS);
        }

        private static void DrawBigMap(Vector3 myPos, pauseMenu pause, drivingScene driving, GUIStyle style)
        {
            Camera topCam = null;
            RectTransform mapRect = null;
            try
            {
                if (pause != null)
                {
                    if (pause.GPS_mapTopDownCamera != null)
                        topCam = pause.GPS_mapTopDownCamera.GetComponent<Camera>()
                              ?? pause.GPS_mapTopDownCamera.GetComponentInChildren<Camera>();
                    mapRect = pause.mapSceneBody != null ? pause.mapSceneBody : pause.mapSceneBody_parent;
                }
            }
            catch { }

            Rect screenBounds = default;
            bool hasBounds = TryGetGuiRect(mapRect, out screenBounds);

            foreach (var p in new List<PlayerInfo>(Session.Players.Values))
            {
                if (p == null || p.Guid == Session.MyGuid) continue;
                if (!Session.States.TryGetValue(p.Guid, out var st) || st == null) continue;
                Vector3 remotePos = LocalCar.ToLocalPos(st.Position);

                Vector2 pos = default;
                bool valid = false;

                if (topCam != null && topCam.enabled)
                {
                    valid = TryProjectCamera(topCam, remotePos, hasBounds, screenBounds, out pos);
                }

                if (!valid)
                {
                    // Fallback: project relative to mapSceneBody center or screen center
                    Vector2 center = hasBounds ? screenBounds.center : new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
                    float radius = hasBounds
                        ? Mathf.Min(screenBounds.width, screenBounds.height) * 0.45f
                        : Mathf.Min(Screen.width, Screen.height) * 0.32f;
                    const float worldRange = 1600f;

                    Vector3 delta = remotePos - myPos;
                    Vector2 offset = new Vector2(delta.x, -delta.z) / worldRange * radius;
                    if (offset.magnitude > radius) continue;
                    pos = center + offset;
                }

                if (hasBounds && !screenBounds.Contains(pos)) continue;

                var color = ColorFor(p.Guid);
                DrawDotAndLabel(pos, color, p.Name, true, style);
            }

            // Draw FULL remaining dense race route + glowing FINISH marker on big map!
            var remCps = RaceManager.GetRemainingRoutePathLocal();
            if (remCps.Count > 0)
            {
                Vector2 center = hasBounds ? screenBounds.center : new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
                float radius = hasBounds ? Mathf.Min(screenBounds.width, screenBounds.height) * 0.45f : Mathf.Min(Screen.width, Screen.height) * 0.32f;

                bool ProjectBig(Vector3 wp, out Vector2 pt)
                {
                    if (topCam != null && topCam.enabled && TryProjectCamera(topCam, wp, hasBounds, screenBounds, out pt))
                        return true;
                    Vector3 d = wp - myPos;
                    Vector2 off = Vector2.ClampMagnitude(new Vector2(d.x, -d.z) / 1600f * radius, radius);
                    pt = center + off;
                    return true;
                }

                Vector2 prevPt;
                ProjectBig(myPos, out prevPt);
                for (int i = 0; i < remCps.Count; i++)
                {
                    if (!ProjectBig(remCps[i], out Vector2 curPt)) continue;
                    bool isFin = i == remCps.Count - 1;
                    DrawLine(prevPt, curPt, isFin ? new Color(1f, 0.85f, 0.15f, 0.9f) : new Color(0.15f, 0.92f, 1f, 0.8f), 3f);
                    DrawDotAndLabel(curPt,
                        isFin ? new Color(1f, 0.85f, 0.12f) : new Color(0.15f, 0.92f, 1f),
                        isFin ? "★ FINISH" : (i == 0 ? "NEXT" : ""), true, style);
                    prevPt = curPt;
                }
            }
        }

        private static void DrawMiniMap(Vector3 myPos, Quaternion myRot, drivingScene driving, GUIStyle style)
        {
            RectTransform body = null;
            Transform mapRot = null;
            try
            {
                if (driving != null)
                {
                    body = driving.scene_mapBody;
                    mapRot = driving.pause_mapRotation;
                }
            }
            catch { }

            Camera miniCam = FindMiniMapCamera(body);
            Rect screenBounds = default;
            bool hasBounds = TryGetGuiRect(body, out screenBounds);

            float radius = hasBounds
                ? Mathf.Min(screenBounds.width, screenBounds.height) * 0.46f
                : 92f;
            Vector2 center = hasBounds
                ? screenBounds.center
                : new Vector2(126f, Screen.height - 150f);
            const float worldRange = 220f;

            // If scene_mapBody rotates with heading, match it; otherwise use player yaw or north-up
            bool rotateWithMap = false;
            float mapYaw = 0f;
            try
            {
                if (mapRot != null)
                {
                    mapYaw = mapRot.eulerAngles.y;
                    rotateWithMap = Mathf.Abs(Mathf.DeltaAngle(mapYaw, 0f)) > 0.1f;
                }
            }
            catch { }

            foreach (var p in new List<PlayerInfo>(Session.Players.Values))
            {
                if (p == null || p.Guid == Session.MyGuid) continue;
                if (!Session.States.TryGetValue(p.Guid, out var st) || st == null) continue;
                Vector3 remotePos = LocalCar.ToLocalPos(st.Position);

                Vector2 pos = default;
                bool valid = false;

                if (miniCam != null && miniCam.enabled)
                {
                    valid = TryProjectCamera(miniCam, remotePos, hasBounds, screenBounds, out pos);
                }

                if (!valid)
                {
                    Vector3 delta = remotePos - myPos;
                    Vector2 flat = new Vector2(delta.x, delta.z);
                    float dist = flat.magnitude;
                    if (dist > worldRange) continue;

                    if (rotateWithMap)
                    {
                        float rad = -mapYaw * Mathf.Deg2Rad;
                        float cs = Mathf.Cos(rad), sn = Mathf.Sin(rad);
                        flat = new Vector2(flat.x * cs - flat.y * sn, flat.x * sn + flat.y * cs);
                    }

                    // Screen Y grows downward while world +Z is forward/north (up)
                    Vector2 offset = new Vector2(flat.x, -flat.y) / worldRange * radius;
                    pos = center + offset;
                }

                if (hasBounds && !screenBounds.Contains(pos)) continue;

                // Mini-map: clean colored circular dot ONLY (no name label, smaller than local player arrow)
                DrawCircleDot(pos, ColorFor(p.Guid), 6f);
            }

            // Draw remaining dense race route + glowing FINISH marker on mini-map (clamped to rim so direction is ALWAYS visible!)
            var remCps = RaceManager.GetRemainingRoutePathLocal();
            if (remCps.Count > 0)
            {
                Vector2 ProjectMini(Vector3 wp)
                {
                    if (miniCam != null && miniCam.enabled && TryProjectCamera(miniCam, wp, hasBounds, screenBounds, out Vector2 camPt))
                        return camPt;
                    Vector3 d = wp - myPos;
                    Vector2 flat = new Vector2(d.x, d.z);
                    if (rotateWithMap)
                    {
                        float rad = -mapYaw * Mathf.Deg2Rad;
                        float cs = Mathf.Cos(rad), sn = Mathf.Sin(rad);
                        flat = new Vector2(flat.x * cs - flat.y * sn, flat.x * sn + flat.y * cs);
                    }
                    Vector2 off = Vector2.ClampMagnitude(new Vector2(flat.x, -flat.y) / worldRange * radius, radius);
                    return center + off;
                }

                Vector2 prevPt = center;
                for (int i = 0; i < remCps.Count; i++)
                {
                    Vector2 curPt = ProjectMini(remCps[i]);
                    bool isFin = i == remCps.Count - 1;
                    DrawLine(prevPt, curPt, isFin ? new Color(1f, 0.85f, 0.15f, 0.9f) : new Color(0.15f, 0.92f, 1f, 0.8f), 2.5f);
                    if (i == 0 || isFin)
                        DrawDotAndLabel(curPt,
                            isFin ? new Color(1f, 0.85f, 0.12f) : new Color(0.15f, 0.92f, 1f),
                            isFin ? "★ FIN" : "◆ CP", false, style);
                    prevPt = curPt;
                }
            }
        }

        private static void DrawLine(Vector2 a, Vector2 b, Color color, float thickness)
        {
            Vector2 d = b - a;
            float len = d.magnitude;
            if (len < 1f) return;
            float angle = Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg;
            var saved = GUI.matrix;
            GUIUtility.RotateAroundPivot(angle, a);
            GUI.color = color;
            GUI.DrawTexture(new Rect(a.x, a.y - thickness * 0.5f, len, thickness), Dot);
            GUI.color = Color.white;
            GUI.matrix = saved;
        }

        private static bool TryProjectCamera(Camera cam, Vector3 worldPos, bool hasBounds, Rect bounds, out Vector2 guiPos)
        {
            guiPos = default;
            try
            {
                if (cam.targetTexture != null && hasBounds)
                {
                    Vector3 vp = cam.WorldToViewportPoint(worldPos);
                    if (vp.z <= 0f || vp.x < 0f || vp.x > 1f || vp.y < 0f || vp.y > 1f) return false;
                    guiPos = new Vector2(
                        bounds.x + vp.x * bounds.width,
                        bounds.y + (1f - vp.y) * bounds.height);
                    return true;
                }
                else
                {
                    Vector3 sp = cam.WorldToScreenPoint(worldPos);
                    if (sp.z <= 0f) return false;
                    guiPos = new Vector2(sp.x, Screen.height - sp.y);
                    return true;
                }
            }
            catch { return false; }
        }

        private static bool TryGetGuiRect(RectTransform rt, out Rect guiRect)
        {
            guiRect = default;
            if (rt == null) return false;
            try
            {
                var corners = new Il2CppStructArray<Vector3>(4);
                rt.GetWorldCorners(corners);
                // If canvas is screen-space overlay, world corners are already screen coordinates
                var canvas = rt.GetComponentInParent<Canvas>();
                Camera uiCam = (canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay)
                    ? canvas.worldCamera
                    : null;

                float minX = float.MaxValue, maxX = float.MinValue;
                float minY = float.MaxValue, maxY = float.MinValue;
                for (int i = 0; i < 4; i++)
                {
                    Vector2 sp = RectTransformUtility.WorldToScreenPoint(uiCam, corners[i]);
                    float gx = sp.x;
                    float gy = Screen.height - sp.y;
                    if (gx < minX) minX = gx;
                    if (gx > maxX) maxX = gx;
                    if (gy < minY) minY = gy;
                    if (gy > maxY) maxY = gy;
                }

                float w = maxX - minX;
                float h = maxY - minY;
                if (w < 20f || h < 20f || w > Screen.width * 1.5f || h > Screen.height * 1.5f) return false;
                guiRect = new Rect(minX, minY, w, h);
                return true;
            }
            catch { return false; }
        }

        private static Camera FindMiniMapCamera(RectTransform body)
        {
            if (Time.realtimeSinceStartup < _miniCamNextScan) return _cachedMiniCam;
            _miniCamNextScan = Time.realtimeSinceStartup + 2.0f;

            try
            {
                if (body != null)
                {
                    var local = body.GetComponentInChildren<Camera>();
                    if (local != null) { _cachedMiniCam = local; return local; }
                }
                foreach (var c in Camera.allCameras)
                {
                    if (c == null || !c.orthographic) continue;
                    string n = (c.name ?? "").ToLowerInvariant();
                    if (n.Contains("minimap") || n.Contains("gps") || n.Contains("map"))
                    {
                        _cachedMiniCam = c;
                        return c;
                    }
                }
            }
            catch { }
            _cachedMiniCam = null;
            return null;
        }

        private static void DrawDotAndLabel(Vector2 pos, Color color, string name, bool big, GUIStyle style)
        {
            float size = big ? 10f : 6f;
            DrawCircleDot(pos, color, size);

            if (!string.IsNullOrEmpty(name))
            {
                float w = big ? 140f : 96f;
                float h = big ? 18f : 14f;
                var nameRect = new Rect(pos.x - w * 0.5f, pos.y + size * 0.5f + 2f, w, h);
                GUI.color = new Color(0f, 0f, 0f, 0.55f);
                GUI.DrawTexture(nameRect, Dot);
                GUI.color = Color.white;
                style.normal.textColor = color;
                GUI.Label(nameRect, name, style);
            }
        }
    }
}
