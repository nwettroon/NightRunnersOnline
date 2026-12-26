using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using NightRunnersOnline.Core;
using UnityEngine;

namespace NightRunnersOnline.Game
{
    public struct OwnedPartCloneSpec
    {
        public int PartIndex;
        public byte PartType;
        public byte ChassisType;
    }

    public class CarSaveBlob
    {
        public uint Hash;
        public int ModelType;
        public bool HasEngineEntry;
        public int EngineType;
        public float EngineHealth;
        public readonly List<OwnedPartCloneSpec> OwnedParts = new();
        public readonly List<(string KeyTemplate, string RawJson)> Entries = new();
    }

    /// <summary>
    /// Full 1:1 car ES3 save cloning system powered by native EasySave3 (ES3File) API:
    /// - Automatically handles AES encryption, GZip compression, and File/Cache locations.
    /// - Exports every ES3 key belonging to the player's currently driven car + matching GodConstant
    ///   allOwnedCars / allOwnedEngines / ownedParts metadata.
    /// - Receiver injects remapped keys under TempSaveId (987654) via ES3File.cache (never touching
    ///   or re-parsing any of the receiver's own keys!), spawns via CarParent.OwnedCarSpawn, and
    ///   immediately deletes all temp keys & metadata.
    /// </summary>
    public static class CarSaveSync
    {
        public const int TempSaveId = 987654;
        private const int MaxCompressedBytes = 120 * 1024;

        private static readonly string[] GlobalKeyExcludes =
        {
            "player_", "settings", "audio", "volume", "graphics", "video",
            "tutorial", "chapter", "mission", "boss", "crew", "story",
            "saveversion", "profile", "allownedcars", "allshopcars", "owned_homegarages"
        };

        private static readonly string[] CarDomainTokens =
        {
            "part", "car", "ext", "int", "whl", "wheel", "eng", "paint", "rim",
            "colour", "color", "tint", "glass", "neon", "plate", "camber", "susp",
            "sunroof", "door", "exhaust", "brake", "subpart", "turbo", "bov", "induct",
            "drive", "odometer", "dirt", "mileage", "livery", "gauge", "handling",
            "perf", "chassis", "origin", "model", "front", "rear", "wing", "hood",
            "trunk", "bumper", "fender", "light", "seat", "steer", "roll", "nitro",
            "nos", "fuel", "oil", "gear", "swap", "custom", "body", "kit"
        };

        private static uint _lastLoggedExportHash;

        // ---------------- Safety limits for data that comes from OTHER players ----------------
        private const int MaxRawBytes = 1024 * 1024;     // decompressed size (stops "zip bombs")
        private const int MaxEntryBytes = 64 * 1024;
        private const int MaxOwnedParts = 256;
        private const int MaxBackups = 3;
        private static bool _backupDone;

        private static readonly HashSet<string> SafeTypeNames = new(StringComparer.Ordinal)
        {
            "bool", "byte", "sbyte", "char", "short", "ushort", "int", "uint", "long", "ulong",
            "float", "double", "decimal", "string", "enum",
            "System.Boolean", "System.Byte", "System.SByte", "System.Char", "System.Int16", "System.UInt16",
            "System.Int32", "System.UInt32", "System.Int64", "System.UInt64", "System.Single", "System.Double",
            "System.Decimal", "System.String",
            "UnityEngine.Color", "UnityEngine.Color32", "UnityEngine.Vector2", "UnityEngine.Vector3",
            "UnityEngine.Vector4", "UnityEngine.Quaternion"
        };

        private static readonly string[] SafeGamePrefixes =
            { "GodConstant+", "CarPart+", "CarLocalCustom+", "CarData+", "CarEngine+", "car_carOrigin+", "car_numberPlate+", "car_overwrite+" };

        /// <summary>Only plain data types may be rebuilt from another player's packet - never arbitrary classes.</summary>
        internal static bool IsSafeTypeName(string typeName)
        {
            if (string.IsNullOrEmpty(typeName) || typeName.Length > 600) return false;
            // "List`1[[GodConstant+X, Assembly-CSharp, Version=..., Culture=neutral, PublicKeyToken=null]], mscorlib"
            foreach (string piece in typeName.Split('[', ']', ','))
            {
                string s = piece.Trim();
                if (s.Length == 0) continue;
                if (s == "mscorlib" || s == "Assembly-CSharp" || s == "Assembly-CSharp-firstpass" ||
                    s == "UnityEngine" || s == "UnityEngine.CoreModule" || s == "System" || s == "System.Core" || s == "netstandard") continue;
                if (s.StartsWith("Version=", StringComparison.Ordinal) || s.StartsWith("Culture=", StringComparison.Ordinal) ||
                    s.StartsWith("PublicKeyToken=", StringComparison.Ordinal)) continue;
                if (s == "System.Collections.Generic.List`1" || s == "System.Collections.Generic.Dictionary`2") continue;
                if (SafeTypeNames.Contains(s)) continue;
                bool ok = false;
                for (int i = 0; i < SafeGamePrefixes.Length; i++)
                    if (s.StartsWith(SafeGamePrefixes[i], StringComparison.Ordinal)) { ok = true; break; }
                if (!ok) return false;
            }
            return true;
        }

        /// <summary>Strict check: the text is exactly ONE complete JSON value and only names safe types.</summary>
        internal static bool IsSafeJsonValue(string s, out string why)
        {
            why = null;
            if (string.IsNullOrEmpty(s) || s.Length > MaxEntryBytes) { why = "size"; return false; }
            int i = 0;
            if (!CheckJson(s, ref i, 0, ref why)) { why ??= "json"; return false; }
            SkipWs(s, ref i);
            if (i != s.Length) { why = "extra data after value"; return false; }
            return true;
        }

        private static bool CheckJsonString(string s, ref int i, out string text)
        {
            text = null;
            if (i >= s.Length || s[i] != '"') return false;
            int start = ++i;
            bool escaped = false;
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == '"')
                {
                    text = escaped ? null : s.Substring(start, i - 1 - start);
                    return true;
                }
                if (c == '\\')
                {
                    escaped = true;
                    if (i >= s.Length) return false;
                    i++;
                }
            }
            return false;
        }

        private static bool CheckJson(string s, ref int i, int depth, ref string why)
        {
            if (depth > 24) { why = "too deep"; return false; }
            SkipWs(s, ref i);
            if (i >= s.Length) return false;
            char c = s[i];
            if (c == '"') return CheckJsonString(s, ref i, out _);
            if (c == '{')
            {
                i++;
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == '}') { i++; return true; }
                while (true)
                {
                    SkipWs(s, ref i);
                    // An escaped property name could hide "__type", so it is refused.
                    if (!CheckJsonString(s, ref i, out string name) || name == null) return false;
                    SkipWs(s, ref i);
                    if (i >= s.Length || s[i] != ':') return false;
                    i++;
                    SkipWs(s, ref i);
                    if (name == "__type")
                    {
                        if (!CheckJsonString(s, ref i, out string type) || !IsSafeTypeName(type)) { why = "type " + type; return false; }
                    }
                    else if (!CheckJson(s, ref i, depth + 1, ref why)) return false;
                    SkipWs(s, ref i);
                    if (i >= s.Length) return false;
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] == '}') { i++; return true; }
                    return false;
                }
            }
            if (c == '[')
            {
                i++;
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == ']') { i++; return true; }
                while (true)
                {
                    if (!CheckJson(s, ref i, depth + 1, ref why)) return false;
                    SkipWs(s, ref i);
                    if (i >= s.Length) return false;
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] == ']') { i++; return true; }
                    return false;
                }
            }
            int start = i;
            while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '-' || s[i] == '+' || s[i] == '.')) i++;
            string tok = s.Substring(start, i - start);
            return tok == "true" || tok == "false" || tok == "null" ||
                   double.TryParse(tok, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _);
        }

        /// <summary>A key is accepted only when it carries the temp id, so it can never overwrite one of the player's own keys.</summary>
        internal static bool IsSafeKeyTemplate(string tpl)
        {
            if (string.IsNullOrEmpty(tpl) || tpl.Length > 96 || !tpl.Contains("{ID}", StringComparison.Ordinal)) return false;
            string rest = tpl.Replace("{ID}", "");
            for (int i = 0; i < rest.Length; i++)
            {
                char c = rest[i];
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || IsDigit(c) || c == '_')) return false;
            }
            string lower = rest.ToLowerInvariant();
            bool hasDomain = false;
            for (int i = 0; i < CarDomainTokens.Length; i++)
                if (lower.Contains(CarDomainTokens[i])) { hasDomain = true; break; }
            return hasDomain && KeyMatchesSaveId(tpl.Replace("{ID}", "765432"), 765432, out _);
        }

        /// <summary>Keeps the last three copies of the save file, made before the mod touches it for the first time in a session.</summary>
        private static bool EnsureBackup()
        {
            if (_backupDone) return true;
            try
            {
                var def = ES3Settings.defaultSettings;
                string path = def?.FullPath;
                if (string.IsNullOrEmpty(path)) return false;
                if (!File.Exists(path)) { _backupDone = true; return true; }
                for (int i = MaxBackups - 1; i >= 1; i--)
                    if (File.Exists($"{path}.nro-backup{i}"))
                        File.Copy($"{path}.nro-backup{i}", $"{path}.nro-backup{i + 1}", true);
                File.Copy(path, $"{path}.nro-backup1", true);
                _backupDone = true;
                Session.Log?.LogInfo("CarSaveSync: save file backed up (" + Path.GetFileName(path) + ".nro-backup1)");
                return true;
            }
            catch (Exception e)
            {
                Session.Log?.LogWarning("CarSaveSync: backup failed, exact car copy is off: " + e.Message);
                return false;
            }
        }

        // ---------------- Values that change while driving (they must not cause a rebuild) ----------------
        private static readonly System.Text.RegularExpressions.Regex NumberValue =
            new("(\"value\"\\s*:\\s*)(-?[0-9.]+(?:[eE][-+]?[0-9]+)?)");

        private static readonly System.Text.RegularExpressions.Regex PartOwner = new("(\"car_saveID\"\\s*:\\s*)-?[0-9]+");

        private static bool TryReadNumber(string raw, out double v)
        {
            var m = NumberValue.Match(raw);
            return double.TryParse(m.Success ? m.Groups[2].Value : raw, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out v);
        }

        private static string WithNumber(string raw, long v)
        {
            string n = v.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return NumberValue.IsMatch(raw) ? NumberValue.Replace(raw, "${1}" + n, 1) : n;
        }

        private static void StabilizeEntries(List<(string Template, string RawVal)> list)
        {
            double dirtStart = 0;
            for (int i = 0; i < list.Count; i++)
                if (list[i].Template.StartsWith("car_dirtStartMilage", StringComparison.Ordinal)) TryReadNumber(list[i].RawVal, out dirtStart);
            for (int i = 0; i < list.Count; i++)
            {
                var (tpl, raw) = list[i];
                if (!TryReadNumber(raw, out double v)) continue;
                long? fixedValue = null;
                // Keep the DISTANCE since the last wash (it drives the dirt look), not the exact odometer.
                if (tpl.StartsWith("carOdometerTarget", StringComparison.Ordinal))
                    fixedValue = (long)(Math.Round(Math.Max(0, v - dirtStart) / 25.0) * 25);
                else if (tpl.StartsWith("car_dirtStartMilage", StringComparison.Ordinal) ||
                         tpl.StartsWith("odometerAtLastOilChange", StringComparison.Ordinal) ||
                         tpl.Contains("carRaceRecord", StringComparison.Ordinal) ||
                         tpl.Contains("raceEarnings", StringComparison.Ordinal))
                    fixedValue = 0;
                else if (tpl.StartsWith("fuelTank", StringComparison.Ordinal))
                    fixedValue = (long)(Math.Ceiling(v / 10.0) * 10);
                if (fixedValue.HasValue) list[i] = (tpl, WithNumber(raw, fixedValue.Value));
            }
        }

        private static uint Fnv1a(byte[] data)
        {
            uint h = 2166136261u;
            for (int i = 0; i < data.Length; i++)
            {
                h ^= data[i];
                h *= 16777619u;
            }
            return h == 0 ? 1u : h;
        }

        // The game keeps its save in memory (GodConstant.es3_settings, location = Cache) and only writes it to disk when it
        // saves. The car builder reads that memory copy, so everything here must use it too - not the file on disk.
        private static ES3File OpenDefaultEs3File(out bool isCacheLocation)
        {
            isCacheLocation = false;
            try
            {
                var game = GodConstant.Instance?.es3_settings;
                if (game != null && game._location == ES3.Location.Cache)
                {
                    var cached = ES3File.GetOrCreateCachedFile(game);
                    if (cached != null) { isCacheLocation = true; return cached; }
                }
            }
            catch (Exception e) { Session.Log?.LogWarning("CarSaveSync game save cache: " + e.Message); }
            try
            {
                var def = ES3Settings.defaultSettings;
                if (def != null && def.location == ES3.Location.Cache)
                {
                    isCacheLocation = true;
                    return ES3File.GetOrCreateCachedFile(def);
                }
            }
            catch { }
            return new ES3File(true);
        }

        private static string ReadDecryptedSaveJson()
        {
            // 1. Native ES3File: ALWAYS decrypts AES & decompresses GZip and outputs clean JSON!
            try
            {
                var f = OpenDefaultEs3File(out _);
                if (f != null)
                {
                    string s = f.LoadRawString(ES3Settings.unencryptedUncompressedSettings);
                    if (!string.IsNullOrEmpty(s) && s.TrimStart().StartsWith("{", StringComparison.Ordinal))
                        return s;
                }
            }
            catch (Exception e) { Session.Log?.LogWarning("CarSaveSync ES3File read: " + e.Message); }

            // 2. Fallback: ES3.LoadRawString()
            try
            {
                string s = ES3.LoadRawString();
                if (!string.IsNullOrEmpty(s) && s.TrimStart().StartsWith("{", StringComparison.Ordinal))
                    return s;
            }
            catch { }
            return null;
        }

        private static void SkipWs(string s, ref int i)
        {
            while (i < s.Length)
            {
                char c = s[i];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n') i++;
                else break;
            }
        }

        private static string ReadJsonStringToken(string s, ref int i)
        {
            if (i >= s.Length || s[i] != '"') return null;
            i++;
            var sb = new StringBuilder();
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == '\\' && i < s.Length)
                {
                    char n = s[i++];
                    sb.Append(n switch
                    {
                        '"' => '"',
                        '\\' => '\\',
                        '/' => '/',
                        'b' => '\b',
                        'f' => '\f',
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        _ => n
                    });
                }
                else if (c == '"')
                {
                    return sb.ToString();
                }
                else
                {
                    sb.Append(c);
                }
            }
            return null;
        }

        private static int FindJsonValueEnd(string s, int start)
        {
            int i = start;
            SkipWs(s, ref i);
            if (i >= s.Length) return s.Length;
            char first = s[i];
            if (first == '"')
            {
                i++;
                while (i < s.Length)
                {
                    char c = s[i++];
                    if (c == '\\' && i < s.Length) i++;
                    else if (c == '"') return i;
                }
                return s.Length;
            }
            if (first == '{' || first == '[')
            {
                int depth = 0;
                bool inStr = false;
                while (i < s.Length)
                {
                    char c = s[i++];
                    if (inStr)
                    {
                        if (c == '\\' && i < s.Length) i++;
                        else if (c == '"') inStr = false;
                    }
                    else
                    {
                        if (c == '"') inStr = true;
                        else if (c == '{' || c == '[') depth++;
                        else if (c == '}' || c == ']')
                        {
                            depth--;
                            if (depth == 0) return i;
                        }
                    }
                }
                return s.Length;
            }
            while (i < s.Length)
            {
                char c = s[i];
                if (c == ',' || c == '}' || c == ']' || c == ' ' || c == '\t' || c == '\r' || c == '\n')
                    break;
                i++;
            }
            return i;
        }

        public static List<(string Key, string RawValue)> ParseTopLevelEntries(string json)
        {
            var result = new List<(string, string)>();
            if (string.IsNullOrEmpty(json)) return result;
            int i = 0;
            SkipWs(json, ref i);
            if (i >= json.Length || json[i] != '{') return result;
            i++;

            while (i < json.Length)
            {
                SkipWs(json, ref i);
                if (i >= json.Length || json[i] == '}') break;
                if (json[i] == ',') { i++; continue; }
                if (json[i] != '"') break;

                string key = ReadJsonStringToken(json, ref i);
                if (key == null) break;

                SkipWs(json, ref i);
                if (i >= json.Length || json[i] != ':') break;
                i++;
                SkipWs(json, ref i);

                int valStart = i;
                int valEnd = FindJsonValueEnd(json, valStart);
                if (valEnd <= valStart) break;
                string rawVal = json.Substring(valStart, valEnd - valStart);
                result.Add((key, rawVal));
                i = valEnd;
            }
            return result;
        }

        private static bool IsDigit(char c) => c >= '0' && c <= '9';

        private static int FindDigitBoundedToken(string key, string idStr)
        {
            int pos = 0;
            while ((pos = key.IndexOf(idStr, pos, StringComparison.Ordinal)) >= 0)
            {
                bool leftOk = pos == 0 || !IsDigit(key[pos - 1]);
                int end = pos + idStr.Length;
                bool rightOk = end >= key.Length || !IsDigit(key[end]);
                if (leftOk && rightOk) return pos;
                pos++;
            }
            return -1;
        }

        private static bool KeyMatchesSaveId(string key, int saveId, out string keyTemplate)
        {
            keyTemplate = null;
            if (string.IsNullOrEmpty(key) || saveId < 0) return false;
            string idStr = saveId.ToString();
            int idx = FindDigitBoundedToken(key, idStr);
            if (idx < 0) return false;

            string lower = key.ToLowerInvariant();
            for (int i = 0; i < GlobalKeyExcludes.Length; i++)
            {
                if (lower.StartsWith(GlobalKeyExcludes[i], StringComparison.Ordinal))
                    return false;
            }
            if (key.Contains(TempSaveId.ToString(), StringComparison.Ordinal))
                return false;

            if (saveId < 10)
            {
                bool hasDomain = false;
                for (int i = 0; i < CarDomainTokens.Length; i++)
                {
                    if (lower.Contains(CarDomainTokens[i])) { hasDomain = true; break; }
                }
                if (!hasDomain) return false;
            }

            var sb = new StringBuilder(key.Length + 8);
            int cur = 0;
            while (cur < key.Length)
            {
                int hit = key.IndexOf(idStr, cur, StringComparison.Ordinal);
                if (hit < 0)
                {
                    sb.Append(key, cur, key.Length - cur);
                    break;
                }
                bool leftOk = hit == 0 || !IsDigit(key[hit - 1]);
                int end = hit + idStr.Length;
                bool rightOk = end >= key.Length || !IsDigit(key[end]);
                if (leftOk && rightOk)
                {
                    sb.Append(key, cur, hit - cur);
                    sb.Append("{ID}");
                    cur = end;
                }
                else
                {
                    sb.Append(key, cur, hit - cur + 1);
                    cur = hit + 1;
                }
            }
            keyTemplate = sb.ToString();
            return true;
        }

        private static string EscapeJsonString(string s)
        {
            var sb = new StringBuilder(s.Length + 4);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        public static bool ExportLocalCarSave(out byte[] gzippedPayload, out uint hash)
        {
            gzippedPayload = null;
            hash = 0;
            try
            {
                var god = GodConstant.Instance;
                if (god == null) return false;
                int saveId = god.player_currentDrivingCarSaveID;
                if (saveId < 0 || saveId == TempSaveId) return false;

                int modelType = 0;
                try
                {
                    if (god.allOwnedCars != null)
                    {
                        for (int i = 0; i < god.allOwnedCars.Count; i++)
                        {
                            var elem = god.allOwnedCars[i];
                            if (elem != null && elem.saveID == saveId)
                            {
                                modelType = (int)elem.modelType;
                                break;
                            }
                        }
                    }
                }
                catch { }
                if (modelType == 0)
                {
                    try
                    {
                        var custom = LocalCar.Car?.GetComponent<CarLocalCustom>();
                        if (custom != null && custom.carOrigin != null)
                            modelType = (int)custom.carOrigin.modelType;
                    }
                    catch { }
                }

                // Capture matching Engine_SaveElement from GodConstant.allOwnedEngines
                bool hasEng = false;
                int engType = 0;
                float engHealth = 100f;
                try
                {
                    if (god.allOwnedEngines != null)
                    {
                        for (int i = 0; i < god.allOwnedEngines.Count; i++)
                        {
                            var ee = god.allOwnedEngines[i];
                            if (ee != null && ee.engine_carsaveID == saveId)
                            {
                                hasEng = true;
                                engType = (int)ee.engineType;
                                engHealth = ee.engine_health;
                                break;
                            }
                        }
                    }
                }
                catch { }

                // Capture matching CarPart_SaveElement entries from GodConstant.ownedParts
                var ownedParts = new List<OwnedPartCloneSpec>();
                try
                {
                    if (god.ownedParts != null)
                    {
                        for (int i = 0; i < god.ownedParts.Count; i++)
                        {
                            var pe = god.ownedParts[i];
                            if (pe != null && pe.car_saveID == saveId)
                            {
                                ownedParts.Add(new OwnedPartCloneSpec
                                {
                                    PartIndex = pe.partIndex,
                                    PartType = (byte)pe.partType,
                                    ChassisType = (byte)pe.chassisType
                                });
                            }
                        }
                    }
                }
                catch { }

                string rawJson = ReadDecryptedSaveJson();
                if (string.IsNullOrEmpty(rawJson))
                {
                    Session.Log?.LogWarning("CarSaveSync: could not read decrypted ES3 JSON.");
                    return false;
                }

                var allEntries = ParseTopLevelEntries(rawJson);
                var matched = new List<(string Template, string RawVal)>();
                for (int i = 0; i < allEntries.Count; i++)
                {
                    if (KeyMatchesSaveId(allEntries[i].Key, saveId, out string tpl))
                        matched.Add((tpl, allEntries[i].RawValue));
                }
                if (matched.Count < 3)
                {
                    Session.Log?.LogWarning($"CarSaveSync: only {matched.Count} ES3 keys matched saveID={saveId} (totalKeys={allEntries.Count}).");
                    return false;
                }

                StabilizeEntries(matched);
                matched.Sort((a, b) => string.CompareOrdinal(a.Template, b.Template));
                byte[] rawBytes;
                using (var ms = new MemoryStream(8192))
                {
                    using (var w = new BinaryWriter(ms, Encoding.UTF8))
                    {
                        w.Write((byte)2); // v2: includes allOwnedEngines + ownedParts metadata
                        w.Write(modelType);
                        w.Write(hasEng);
                        if (hasEng) { w.Write(engType); w.Write(100f); }
                        ushort opCount = (ushort)Math.Min(ownedParts.Count, 256);
                        w.Write(opCount);
                        for (int i = 0; i < opCount; i++)
                        {
                            w.Write(ownedParts[i].PartIndex);
                            w.Write(ownedParts[i].PartType);
                            w.Write(ownedParts[i].ChassisType);
                        }
                        ushort count = (ushort)Math.Min(matched.Count, 256);
                        w.Write(count);
                        for (int i = 0; i < count; i++)
                        {
                            w.Write(matched[i].Template);
                            w.Write(matched[i].RawVal);
                        }
                    }
                    rawBytes = ms.ToArray();
                }

                byte[] gz;
                using (var outMs = new MemoryStream())
                {
                    using (var gzip = new GZipStream(outMs, System.IO.Compression.CompressionLevel.Optimal, true))
                        gzip.Write(rawBytes, 0, rawBytes.Length);
                    gz = outMs.ToArray();
                }

                if (gz.Length == 0 || gz.Length > MaxCompressedBytes)
                {
                    Session.Log?.LogWarning($"CarSaveSync: compressed save too large ({gz.Length} bytes), skipping.");
                    return false;
                }

                hash = Fnv1a(gz);
                gzippedPayload = gz;
                if (hash != _lastLoggedExportHash)
                {
                    _lastLoggedExportHash = hash;
                    var names = new List<string>(matched.Count);
                    for (int i = 0; i < matched.Count; i++) names.Add(matched[i].Template);
                    Session.Log?.LogInfo(
                        $"CarSaveSync exported saveID={saveId} model={(car_carOrigin.ModelType)modelType} " +
                        $"keys={matched.Count} eng={hasEng}({engType}) ownedParts={ownedParts.Count} " +
                        $"raw={rawBytes.Length}B gz={gz.Length}B hash={hash:X8} [{string.Join(", ", names)}]");
                }
                return true;
            }
            catch (Exception e)
            {
                Session.Log?.LogWarning("CarSaveSync ExportLocalCarSave: " + e.Message);
                return false;
            }
        }

        public static CarSaveBlob DeserializeBlob(byte[] gzippedPayload)
        {
            if (gzippedPayload == null || gzippedPayload.Length == 0 || gzippedPayload.Length > MaxCompressedBytes)
                return null;
            try
            {
                byte[] rawBytes;
                using (var inMs = new MemoryStream(gzippedPayload))
                using (var gzip = new GZipStream(inMs, CompressionMode.Decompress))
                using (var outMs = new MemoryStream())
                {
                    var buf = new byte[16384];
                    int got;
                    while ((got = gzip.Read(buf, 0, buf.Length)) > 0)
                    {
                        if (outMs.Length + got > MaxRawBytes) { Session.Log?.LogWarning("CarSaveSync: refused an oversized car packet."); return null; }
                        outMs.Write(buf, 0, got);
                    }
                    rawBytes = outMs.ToArray();
                }
                using var ms = new MemoryStream(rawBytes);
                using var r = new BinaryReader(ms, Encoding.UTF8);
                byte version = r.ReadByte();
                if (version != 1 && version != 2) return null;
                var blob = new CarSaveBlob
                {
                    Hash = Fnv1a(gzippedPayload),
                    ModelType = r.ReadInt32()
                };
                if (blob.ModelType == 0 || !Enum.IsDefined(typeof(car_carOrigin.ModelType), (car_carOrigin.ModelType)blob.ModelType))
                {
                    Session.Log?.LogWarning("CarSaveSync: refused a car packet with an unknown model.");
                    return null;
                }
                if (version >= 2)
                {
                    blob.HasEngineEntry = r.ReadBoolean();
                    if (blob.HasEngineEntry)
                    {
                        blob.EngineType = r.ReadInt32();
                        blob.EngineHealth = r.ReadSingle();
                        if (!(blob.EngineHealth >= 0f && blob.EngineHealth <= 100f)) blob.EngineHealth = 100f;
                    }
                    ushort opCount = r.ReadUInt16();
                    if (opCount > MaxOwnedParts) return null;
                    for (int i = 0; i < opCount; i++)
                    {
                        blob.OwnedParts.Add(new OwnedPartCloneSpec
                        {
                            PartIndex = r.ReadInt32(),
                            PartType = r.ReadByte(),
                            ChassisType = r.ReadByte()
                        });
                    }
                }
                ushort count = r.ReadUInt16();
                if (count == 0 || count > 256) return null;
                for (int i = 0; i < count; i++)
                {
                    string tpl = r.ReadString();
                    string val = r.ReadString();
                    string why = "key";
                    if (!IsSafeKeyTemplate(tpl) || !IsSafeJsonValue(val, out why))
                    {
                        // One bad entry means the whole packet cannot be trusted.
                        Session.Log?.LogWarning($"CarSaveSync: refused a car packet ({why}).");
                        return null;
                    }
                    blob.Entries.Add((tpl, val));
                }
                return blob;
            }
            catch (Exception e)
            {
                Session.Log?.LogWarning("CarSaveSync DeserializeBlob: " + e.Message);
                return null;
            }
        }

        public static bool InjectTempSave(
            CarSaveBlob blob,
            out List<string> injectedKeys,
            out GodConstant.OwnedCar_SaveElement addedOwnedElem)
        {
            injectedKeys = new List<string>();
            addedOwnedElem = null;
            if (blob == null || blob.Entries.Count == 0) return false;
            if (!EnsureBackup()) return false;
            try
            {
                string tempIdStr = TempSaveId.ToString();
                var sb = new StringBuilder(8192);
                sb.Append('{');
                int added = 0;
                for (int i = 0; i < blob.Entries.Count; i++)
                {
                    string key = blob.Entries[i].KeyTemplate.Replace("{ID}", tempIdStr);
                    string val = blob.Entries[i].RawJson;
                    // Part lists also carry the sender's own car number inside them.
                    if (val != null) val = PartOwner.Replace(val, "${1}" + tempIdStr);
                    if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(val)) continue;
                    if (added > 0) sb.Append(',');
                    sb.Append('"').Append(EscapeJsonString(key)).Append("\":").Append(val);
                    injectedKeys.Add(key);
                    added++;
                }
                sb.Append('}');
                if (added == 0) return false;

                // EasySave3 parses and stores the entries itself. NEVER copy its ES3Data values from C#: it is a native
                // struct, and passing it through the wrapper corrupted memory and crashed the game (mod v2 and v3).
                byte[] utf8 = Encoding.UTF8.GetBytes(sb.ToString());
                var dstFile = OpenDefaultEs3File(out bool isCacheLoc);
                if (dstFile == null) return false;

                // Remove any stale 987654 keys from dstFile.cache first
                RemoveTempKeysFromCache(dstFile, tempIdStr);

                dstFile.AppendRaw(new Il2CppStructArray<byte>(utf8), ES3Settings.unencryptedUncompressedSettings);
                for (int i = 0; i < injectedKeys.Count; i++)
                    if (!dstFile.KeyExists(injectedKeys[i])) { Session.Log?.LogWarning("CarSaveSync: key not stored: " + injectedKeys[i]); return false; }
                if (!isCacheLoc) dstFile.Sync();

                // Register temporary car, engine, and owned parts metadata in GodConstant
                var god = GodConstant.Instance;
                if (god != null)
                {
                    RemoveTempMetadataFromGod(god, null);
                    if (god.allOwnedCars != null)
                    {
                        addedOwnedElem = new GodConstant.OwnedCar_SaveElement
                        {
                            modelType = (car_carOrigin.ModelType)blob.ModelType,
                            saveID = TempSaveId
                        };
                        god.allOwnedCars.Add(addedOwnedElem);
                    }
                    if (blob.HasEngineEntry && god.allOwnedEngines != null)
                    {
                        god.allOwnedEngines.Add(new GodConstant.Engine_SaveElement
                        {
                            engineType = (CarEngine.EngineType)blob.EngineType,
                            engine_health = blob.EngineHealth,
                            engine_carsaveID = TempSaveId
                        });
                    }
                    if (blob.OwnedParts.Count > 0 && god.ownedParts != null)
                    {
                        for (int i = 0; i < blob.OwnedParts.Count; i++)
                        {
                            var p = blob.OwnedParts[i];
                            god.ownedParts.Add(new GodConstant.CarPart_SaveElement
                            {
                                partIndex = p.PartIndex,
                                partType = (CarPart.PartType)p.PartType,
                                chassisType = (car_carOrigin.ChassisType)p.ChassisType,
                                car_saveID = TempSaveId
                            });
                        }
                    }
                }
                return true;
            }
            catch (Exception e)
            {
                Session.Log?.LogWarning("CarSaveSync InjectTempSave: " + e.Message);
                CleanupTempSave(injectedKeys, addedOwnedElem);
                addedOwnedElem = null;
                return false;
            }
        }

        private static bool RemoveTempKeysFromCache(ES3File f, string tempIdStr)
        {
            if (f == null) return false;
            var toDel = new List<string>();
            var keys = f.GetKeys();
            if (keys != null)
            {
                for (int i = 0; i < keys.Length; i++)
                {
                    if (keys[i] != null && keys[i].Contains(tempIdStr, StringComparison.Ordinal))
                        toDel.Add(keys[i]);
                }
            }
            for (int i = 0; i < toDel.Count; i++)
                f.DeleteKey(toDel[i]);
            return toDel.Count > 0;
        }

        private static void RemoveTempMetadataFromGod(GodConstant god, GodConstant.OwnedCar_SaveElement addedOwnedElem)
        {
            if (god == null) return;
            try
            {
                if (god.allOwnedCars != null)
                {
                    for (int i = god.allOwnedCars.Count - 1; i >= 0; i--)
                    {
                        var el = god.allOwnedCars[i];
                        if (el != null && (el.saveID == TempSaveId || (addedOwnedElem != null && el.Pointer == addedOwnedElem.Pointer)))
                            god.allOwnedCars.RemoveAt(i);
                    }
                }
            }
            catch { }
            try
            {
                if (god.allOwnedEngines != null)
                {
                    for (int i = god.allOwnedEngines.Count - 1; i >= 0; i--)
                    {
                        var ee = god.allOwnedEngines[i];
                        if (ee != null && ee.engine_carsaveID == TempSaveId)
                            god.allOwnedEngines.RemoveAt(i);
                    }
                }
            }
            catch { }
            try
            {
                if (god.ownedParts != null)
                {
                    for (int i = god.ownedParts.Count - 1; i >= 0; i--)
                    {
                        var pe = god.ownedParts[i];
                        if (pe != null && pe.car_saveID == TempSaveId)
                            god.ownedParts.RemoveAt(i);
                    }
                }
            }
            catch { }
        }

        public static void CleanupTempSave(List<string> injectedKeys, GodConstant.OwnedCar_SaveElement addedOwnedElem)
        {
            RemoveTempMetadataFromGod(GodConstant.Instance, addedOwnedElem);

            string tempIdStr = TempSaveId.ToString();
            bool cleaned = false;
            try
            {
                var f = OpenDefaultEs3File(out bool isCacheLoc);
                if (f != null)
                {
                    bool removedAny = RemoveTempKeysFromCache(f, tempIdStr);
                    if (removedAny && !isCacheLoc) f.Sync();
                    cleaned = true;
                }
            }
            catch (Exception e) { Session.Log?.LogWarning("CarSaveSync Cleanup ES3File: " + e.Message); }

            if (!cleaned && injectedKeys != null)
            {
                for (int i = 0; i < injectedKeys.Count; i++)
                {
                    try { if (ES3.KeyExists(injectedKeys[i])) ES3.DeleteKey(injectedKeys[i]); } catch { }
                }
            }
        }

        public static void PurgeStaleTempKeys()
        {
            try
            {
                RemoveTempMetadataFromGod(GodConstant.Instance, null);
                string tempIdStr = TempSaveId.ToString();
                var f = OpenDefaultEs3File(out bool isCacheLoc);
                if (f != null && RemoveTempKeysFromCache(f, tempIdStr))
                {
                    if (!isCacheLoc) f.Sync();
                    Session.Log?.LogInfo("CarSaveSync: purged stale temp save keys.");
                }
            }
            catch { }
        }
    }
}
