using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BepInEx;
using NightRunnersOnline.Game;
using NightRunnersOnline.Voice;
using UnityEngine;

namespace NightRunnersOnline.Core
{
    public class BestTimeEntry
    {
        public string RouteId;
        public float Seconds;
        public string Driver;
    }

    public class SavedCustomRoute
    {
        public string Name;
        public List<Vector3> Points = new();
    }

    /// <summary>
    /// Zero-dependency INI config persisted to BepInEx/config/NightRunnersOnline.ini
    /// (immune to IL2CPP reflection stripping). Stores player settings, Wangan best times, and custom routes.
    /// </summary>
    public static class ModConfig
    {
        private static string FilePath => Path.Combine(Paths.ConfigPath, "NightRunnersOnline.ini");

        public static string DriverName = "";
        public static int MicIndex = 0;
        public static bool VoiceEnabled = true;
        public static bool OpenMic = true;
        public static byte SavedWeatherMode = 0;
        public static bool WetFX = true;
        public static float SunGlare = 0.55f;
        public static bool TrafficEnabled = true;
        public static bool CarMeetNoCol = false;

        private static readonly Dictionary<string, BestTimeEntry> _bestTimes = new(StringComparer.OrdinalIgnoreCase);
        public static readonly List<SavedCustomRoute> CustomRoutes = new();
        private static bool _loaded;

        public static void Load()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                if (!File.Exists(FilePath)) return;
                string[] lines = File.ReadAllLines(FilePath);
                foreach (string raw in lines)
                {
                    if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith("#")) continue;
                    int eq = raw.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = raw.Substring(0, eq).Trim();
                    string val = raw.Substring(eq + 1).Trim();

                    if (key == "DriverName") DriverName = val;
                    else if (key == "MicIndex" && int.TryParse(val, out int mi)) MicIndex = Math.Max(0, mi);
                    else if (key == "VoiceEnabled" && bool.TryParse(val, out bool ve)) VoiceEnabled = ve;
                    else if (key == "OpenMic" && bool.TryParse(val, out bool om)) OpenMic = om;
                    else if (key == "WeatherMode" && byte.TryParse(val, out byte wm)) SavedWeatherMode = wm;
                    else if (key == "WetFX" && bool.TryParse(val, out bool wf)) WetFX = wf;
                    else if (key == "SunGlare" && float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float sg)) SunGlare = Mathf.Clamp01(sg);
                    else if (key == "TrafficEnabled" && bool.TryParse(val, out bool te)) TrafficEnabled = te;
                    else if (key == "CarMeetNoCol" && bool.TryParse(val, out bool cm)) CarMeetNoCol = cm;
                    else if (key.StartsWith("BestTime.", StringComparison.OrdinalIgnoreCase))
                    {
                        string routeId = key.Substring("BestTime.".Length);
                        int bar = val.IndexOf('|');
                        if (bar > 0 && float.TryParse(val.Substring(0, bar), NumberStyles.Float, CultureInfo.InvariantCulture, out float sec))
                        {
                            string drv = val.Substring(bar + 1);
                            _bestTimes[routeId] = new BestTimeEntry { RouteId = routeId, Seconds = sec, Driver = drv };
                        }
                    }
                    else if (key.StartsWith("CustomRoute.", StringComparison.OrdinalIgnoreCase))
                    {
                        int bar = val.IndexOf('|');
                        if (bar > 0)
                        {
                            var r = new SavedCustomRoute { Name = val.Substring(0, bar) };
                            string ptsRaw = val.Substring(bar + 1);
                            string[] chunks = ptsRaw.Split(';', StringSplitOptions.RemoveEmptyEntries);
                            foreach (string ch in chunks)
                            {
                                string[] xyz = ch.Split(',');
                                if (xyz.Length == 3 &&
                                    float.TryParse(xyz[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float px) &&
                                    float.TryParse(xyz[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float py) &&
                                    float.TryParse(xyz[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float pz))
                                {
                                    r.Points.Add(new Vector3(px, py, pz));
                                }
                            }
                            if (r.Points.Count >= 2) CustomRoutes.Add(r);
                        }
                    }
                }
            }
            catch (Exception e) { Session.Log?.LogWarning("ModConfig Load: " + e.Message); }

            // Apply loaded preferences cleanly
            if (!string.IsNullOrWhiteSpace(DriverName)) Session.MyName = DriverName;
            VoiceChat.Enabled = VoiceEnabled;
            VoiceChat.OpenMic = OpenMic;
            WeatherManager.ApplyConfigDefaults((WeatherMode)SavedWeatherMode, WetFX, SunGlare);
            CarExtrasSync.CarMeetNoCollision = CarMeetNoCol;
            TrafficSync.ApplyConfigDefault(TrafficEnabled);
        }

        public static void Save()
        {
            try
            {
                string dir = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

                var sb = new StringBuilder();
                sb.AppendLine("# NIGHT-RUNNERS Online Configuration");
                sb.AppendLine($"DriverName={Session.MyName}");
                sb.AppendLine($"MicIndex={MicIndex}");
                sb.AppendLine($"VoiceEnabled={VoiceChat.Enabled}");
                sb.AppendLine($"OpenMic={VoiceChat.OpenMic}");
                sb.AppendLine($"WeatherMode={(byte)WeatherManager.CurrentMode}");
                sb.AppendLine($"WetFX={WeatherManager.WetEffectsEnabled}");
                sb.AppendLine($"SunGlare={WeatherManager.SunGlareLevel.ToString("F2", CultureInfo.InvariantCulture)}");
                sb.AppendLine($"TrafficEnabled={TrafficSync.TrafficEnabled}");
                sb.AppendLine($"CarMeetNoCol={CarExtrasSync.CarMeetNoCollision}");

                foreach (var kv in _bestTimes)
                {
                    var e = kv.Value;
                    if (e == null) continue;
                    sb.AppendLine($"BestTime.{e.RouteId}={e.Seconds.ToString("F3", CultureInfo.InvariantCulture)}|{e.Driver}");
                }

                for (int i = 0; i < CustomRoutes.Count; i++)
                {
                    var r = CustomRoutes[i];
                    if (r == null || r.Points.Count < 2) continue;
                    var ps = new StringBuilder();
                    for (int j = 0; j < r.Points.Count; j++)
                    {
                        if (j > 0) ps.Append(';');
                        var p = r.Points[j];
                        ps.Append(p.x.ToString("F1", CultureInfo.InvariantCulture)).Append(',')
                          .Append(p.y.ToString("F1", CultureInfo.InvariantCulture)).Append(',')
                          .Append(p.z.ToString("F1", CultureInfo.InvariantCulture));
                    }
                    sb.AppendLine($"CustomRoute.{i}={r.Name}|{ps}");
                }

                File.WriteAllText(FilePath, sb.ToString());
            }
            catch (Exception e) { Session.Log?.LogWarning("ModConfig Save: " + e.Message); }
        }

        public static bool RecordBestTime(string routeId, float seconds, string driver)
        {
            if (string.IsNullOrWhiteSpace(routeId) || seconds <= 0.1f) return false;
            if (_bestTimes.TryGetValue(routeId, out var existing) && existing != null && seconds >= existing.Seconds)
                return false;
            _bestTimes[routeId] = new BestTimeEntry
            {
                RouteId = routeId,
                Seconds = seconds,
                Driver = string.IsNullOrWhiteSpace(driver) ? "Driver" : driver
            };
            Save();
            return true;
        }

        public static List<BestTimeEntry> GetAllBestTimes()
        {
            var list = new List<BestTimeEntry>(_bestTimes.Values);
            list.Sort((a, b) => string.Compare(a.RouteId, b.RouteId, StringComparison.OrdinalIgnoreCase));
            return list;
        }

        public static void SaveCustomRoute(string name, List<Vector3> netPoints)
        {
            if (netPoints == null || netPoints.Count < 2) return;
            string cleanName = string.IsNullOrWhiteSpace(name) ? $"Route {CustomRoutes.Count + 1}" : name.Replace('|', ' ').Trim();
            CustomRoutes.Add(new SavedCustomRoute { Name = cleanName, Points = new List<Vector3>(netPoints) });
            Save();
        }

        public static void DeleteCustomRoute(int index)
        {
            if (index < 0 || index >= CustomRoutes.Count) return;
            CustomRoutes.RemoveAt(index);
            Save();
        }
    }
}
