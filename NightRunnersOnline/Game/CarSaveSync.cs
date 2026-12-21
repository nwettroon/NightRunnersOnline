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

        private static ES3File OpenDefaultEs3File(out bool isCacheLocation)
        {
            isCacheLocation = false;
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

                matched.Sort((a, b) => string.CompareOrdinal(a.Template, b.Template));
                byte[] rawBytes;
                using (var ms = new MemoryStream(8192))
                {
                    using (var w = new BinaryWriter(ms, Encoding.UTF8))
                    {
                        w.Write((byte)2); // v2: includes allOwnedEngines + ownedParts metadata
                        w.Write(modelType);
                        w.Write(hasEng);
                        if (hasEng) { w.Write(engType); w.Write(engHealth); }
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
                    gzip.CopyTo(outMs);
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
                if (version >= 2)
                {
                    blob.HasEngineEntry = r.ReadBoolean();
                    if (blob.HasEngineEntry)
                    {
                        blob.EngineType = r.ReadInt32();
                        blob.EngineHealth = r.ReadSingle();
                    }
                    ushort opCount = r.ReadUInt16();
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
                string tempIdStr = TempSaveId.ToString();
                var sb = new StringBuilder(8192);
                sb.Append('{');
                int added = 0;
                for (int i = 0; i < blob.Entries.Count; i++)
                {
                    string key = blob.Entries[i].KeyTemplate.Replace("{ID}", tempIdStr);
                    string val = blob.Entries[i].RawJson;
                    if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(val)) continue;
                    if (added > 0) sb.Append(',');
                    sb.Append('"').Append(EscapeJsonString(key)).Append("\":").Append(val);
                    injectedKeys.Add(key);
                    added++;
                }
                sb.Append('}');
                if (added == 0) return false;

                // Parse temp-only JSON into native ES3Data entries using EasySave3's own parser,
                // then copy into the live ES3File.cache and Sync() with the game's EXACT AES settings!
                byte[] utf8 = Encoding.UTF8.GetBytes(sb.ToString());
                var tempFile = new ES3File(new Il2CppStructArray<byte>(utf8), ES3Settings.unencryptedUncompressedSettings);
                var dstFile = OpenDefaultEs3File(out bool isCacheLoc);
                if (dstFile == null || dstFile.cache == null || tempFile.cache == null) return false;

                // Remove any stale 987654 keys from dstFile.cache first
                RemoveTempKeysFromCache(dstFile, tempIdStr);

                var tempKeys = tempFile.GetKeys();
                if (tempKeys == null || tempKeys.Length == 0) return false;
                for (int i = 0; i < tempKeys.Length; i++)
                {
                    string k = tempKeys[i];
                    if (string.IsNullOrEmpty(k)) continue;
                    if (tempFile.cache.TryGetValue(k, out var data))
                        dstFile.cache[k] = data;
                }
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
            if (f == null || f.cache == null) return false;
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
