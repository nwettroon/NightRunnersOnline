using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using NightRunnersOnline.Core;
using UnityEngine;

namespace NightRunnersOnline.Game
{
    public class CarSaveBlob
    {
        public uint Hash;
        public int ModelType;
        public readonly List<(string KeyTemplate, string RawJson)> Entries = new();
    }

    /// <summary>
    /// Full 1:1 car ES3 save cloning system.
    /// Exports every ES3 key belonging to the player's currently driven car, remaps saveID to "{ID}",
    /// GZip-compresses it (~2–6 KB), and injects it under an isolated temporary saveID on the receiver
    /// so CarParent.OwnedCarSpawn builds the exact pixel-identical car (doors, trunk glass, interior,
    /// engine, bodykits, stance, rims, paint, plate, subparts, everything!).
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

        private static void SkipWs(string s, ref int i)
        {
            while (i < s.Length)
            {
                char c = s[i];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n') i++;
                else break;
            }
        }

        private static string ReadJsonStringToken(string s, ref int i, out int startIdx, out int endIdx)
        {
            startIdx = i;
            endIdx = i;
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
                    endIdx = i;
                    return sb.ToString();
                }
                else
                {
                    sb.Append(c);
                }
            }
            endIdx = i;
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
            // number / bool / null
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

                string key = ReadJsonStringToken(json, ref i, out _, out _);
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
            // Never accidentally export our own temporary key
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

            // Replace every digit-bounded occurrence of idStr with "{ID}"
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

        private static string StripKeysContaining(string json, string needle)
        {
            var entries = ParseTopLevelEntries(json);
            if (entries.Count == 0) return json;
            var sb = new StringBuilder(json.Length);
            sb.Append('{');
            bool first = true;
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].Key.Contains(needle, StringComparison.Ordinal)) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append('"').Append(EscapeJsonString(entries[i].Key)).Append("\":").Append(entries[i].RawValue);
            }
            sb.Append('}');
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
                if (saveId < 0) return false;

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

                string rawJson = ES3.LoadRawString();
                if (string.IsNullOrEmpty(rawJson)) return false;
                string trimmed = rawJson.TrimStart();
                if (!trimmed.StartsWith("{", StringComparison.Ordinal))
                {
                    Session.Log?.LogWarning("CarSaveSync: ES3 save file is not plain JSON (cannot clone raw keys).");
                    return false;
                }

                var allEntries = ParseTopLevelEntries(rawJson);
                var matched = new List<(string Template, string RawVal)>();
                for (int i = 0; i < allEntries.Count; i++)
                {
                    if (KeyMatchesSaveId(allEntries[i].Key, saveId, out string tpl))
                        matched.Add((tpl, allEntries[i].RawValue));
                }
                if (matched.Count < 3) return false;

                // Deterministic serialization
                matched.Sort((a, b) => string.CompareOrdinal(a.Template, b.Template));
                byte[] rawBytes;
                using (var ms = new MemoryStream(8192))
                {
                    using (var w = new BinaryWriter(ms, Encoding.UTF8))
                    {
                        w.Write((byte)1);
                        w.Write(modelType);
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
                    Session.Log?.LogInfo($"CarSaveSync exported saveID={saveId} model={modelType} keys={matched.Count} raw={rawBytes.Length}B gz={gz.Length}B hash={hash:X8}");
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
                    gzip.CopyTo(outMs);
                    rawBytes = outMs.ToArray();
                }
                using var ms = new MemoryStream(rawBytes);
                using var r = new BinaryReader(ms, Encoding.UTF8);
                byte version = r.ReadByte();
                if (version != 1) return null;
                var blob = new CarSaveBlob
                {
                    Hash = Fnv1a(gzippedPayload),
                    ModelType = r.ReadInt32()
                };
                ushort count = r.ReadUInt16();
                if (count == 0 || count > 256) return null;
                for (int i = 0; i < count; i++)
                {
                    string tpl = r.ReadString();
                    string val = r.ReadString();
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
            try
            {
                string curJson = ES3.LoadRawString();
                if (string.IsNullOrEmpty(curJson)) return false;
                string trimmed = curJson.Trim();
                if (!trimmed.StartsWith("{", StringComparison.Ordinal) || !trimmed.EndsWith("}", StringComparison.Ordinal))
                    return false;

                string tempIdStr = TempSaveId.ToString();
                string baseJson = StripKeysContaining(trimmed, tempIdStr).Trim();
                if (!baseJson.StartsWith("{", StringComparison.Ordinal) || !baseJson.EndsWith("}", StringComparison.Ordinal))
                    return false;

                bool hasExisting = baseJson.Length > 2;
                var sb = new StringBuilder(baseJson.Length + 8192);
                sb.Append(baseJson, 0, baseJson.Length - 1);
                for (int i = 0; i < blob.Entries.Count; i++)
                {
                    string key = blob.Entries[i].KeyTemplate.Replace("{ID}", tempIdStr);
                    string val = blob.Entries[i].RawJson;
                    if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(val)) continue;
                    if (hasExisting || i > 0) sb.Append(',');
                    sb.Append('"').Append(EscapeJsonString(key)).Append("\":").Append(val);
                    injectedKeys.Add(key);
                }
                sb.Append('}');
                if (injectedKeys.Count == 0) return false;

                ES3.SaveRaw(sb.ToString());

                var god = GodConstant.Instance;
                if (god != null && god.allOwnedCars != null)
                {
                    // Remove any stale temp element first
                    for (int i = god.allOwnedCars.Count - 1; i >= 0; i--)
                    {
                        var el = god.allOwnedCars[i];
                        if (el != null && el.saveID == TempSaveId)
                            god.allOwnedCars.RemoveAt(i);
                    }
                    addedOwnedElem = new GodConstant.OwnedCar_SaveElement
                    {
                        modelType = (car_carOrigin.ModelType)blob.ModelType,
                        saveID = TempSaveId
                    };
                    god.allOwnedCars.Add(addedOwnedElem);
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

        public static void CleanupTempSave(List<string> injectedKeys, GodConstant.OwnedCar_SaveElement addedOwnedElem)
        {
            try
            {
                var god = GodConstant.Instance;
                if (god != null && god.allOwnedCars != null)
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

            string tempIdStr = TempSaveId.ToString();
            bool cleaned = false;
            try
            {
                string curJson = ES3.LoadRawString();
                if (!string.IsNullOrEmpty(curJson) && curJson.Contains(tempIdStr, StringComparison.Ordinal))
                {
                    string stripped = StripKeysContaining(curJson.Trim(), tempIdStr);
                    if (stripped.StartsWith("{", StringComparison.Ordinal) && stripped.EndsWith("}", StringComparison.Ordinal))
                    {
                        ES3.SaveRaw(stripped);
                        cleaned = true;
                    }
                }
                else
                {
                    cleaned = true;
                }
            }
            catch { }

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
                string tempIdStr = TempSaveId.ToString();
                bool found = false;
                var keys = ES3.GetKeys();
                if (keys != null)
                {
                    for (int i = 0; i < keys.Length; i++)
                    {
                        if (keys[i] != null && keys[i].Contains(tempIdStr, StringComparison.Ordinal))
                        {
                            found = true;
                            break;
                        }
                    }
                }
                if (found)
                {
                    CleanupTempSave(null, null);
                    Session.Log?.LogInfo("CarSaveSync: purged stale temp save keys.");
                }
            }
            catch { }
        }
    }
}
