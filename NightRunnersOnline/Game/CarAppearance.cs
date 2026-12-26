using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using NightRunnersOnline.Core;
using UnityEngine;

namespace NightRunnersOnline.Game
{
    public struct PaintSpec
    {
        public bool Valid;
        public Color Main;
        public Color Pearl;
        public byte PaintType;

        public car_carOrigin.Car_Paint ToGamePaint()
        {
            return new car_carOrigin.Car_Paint
            {
                main_colour = Main,
                pearl_colour = Pearl,
                paint_paintType = (GodConstant.PaintTypeCar)PaintType
            };
        }

        public static PaintSpec FromGame(car_carOrigin.Car_Paint p)
        {
            if (p == null) return default;
            return new PaintSpec
            {
                Valid = true,
                Main = p.main_colour,
                Pearl = p.pearl_colour,
                PaintType = (byte)p.paint_paintType
            };
        }

        public static PaintSpec FromMaterial(Material m)
        {
            if (m == null) return default;
            return new PaintSpec
            {
                Valid = true,
                Main = m.color,
                Pearl = m.color,
                PaintType = 0
            };
        }

        public void Write(BinaryWriter w)
        {
            w.Write(Valid);
            if (!Valid) return;
            w.Write(Main.r); w.Write(Main.g); w.Write(Main.b); w.Write(Main.a);
            w.Write(Pearl.r); w.Write(Pearl.g); w.Write(Pearl.b); w.Write(Pearl.a);
            w.Write(PaintType);
        }

        public static PaintSpec Read(BinaryReader r)
        {
            var s = new PaintSpec { Valid = r.ReadBoolean() };
            if (!s.Valid) return s;
            s.Main = new Color(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            s.Pearl = new Color(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            s.PaintType = r.ReadByte();
            return s;
        }

        public string ShortKey()
        {
            if (!Valid) return "-";
            Color32 m = Main, p = Pearl;
            return $"{m.r:X2}{m.g:X2}{m.b:X2}/{p.r:X2}{p.g:X2}{p.b:X2}/{PaintType}";
        }
    }

    public struct SavePartSpec
    {
        public byte PartType;
        public int PartIndex;
        public byte ChassisType;
    }

    public struct SubPartMaskSpec
    {
        public byte PartType;
        public uint ActiveMask;
    }

    public struct PlateSpec
    {
        public bool Valid;
        public int PlateIndex;
        public byte PlateType;
        public int KanjiLeft;
        public int KanjiTop;
        public int NumTop1, NumTop2, NumTop3;
        public int NumBig1, NumBig2, NumBig3, NumBig4;

        public void Write(BinaryWriter w)
        {
            w.Write(Valid);
            if (!Valid) return;
            w.Write(PlateIndex);
            w.Write(PlateType);
            w.Write(KanjiLeft);
            w.Write(KanjiTop);
            w.Write(NumTop1); w.Write(NumTop2); w.Write(NumTop3);
            w.Write(NumBig1); w.Write(NumBig2); w.Write(NumBig3); w.Write(NumBig4);
        }

        public static PlateSpec Read(BinaryReader r)
        {
            var p = new PlateSpec { Valid = r.ReadBoolean() };
            if (!p.Valid) return p;
            p.PlateIndex = r.ReadInt32();
            p.PlateType = r.ReadByte();
            p.KanjiLeft = r.ReadInt32();
            p.KanjiTop = r.ReadInt32();
            p.NumTop1 = r.ReadInt32(); p.NumTop2 = r.ReadInt32(); p.NumTop3 = r.ReadInt32();
            p.NumBig1 = r.ReadInt32(); p.NumBig2 = r.ReadInt32(); p.NumBig3 = r.ReadInt32(); p.NumBig4 = r.ReadInt32();
            return p;
        }

        public car_numberPlate.numberPlateInfo ToGamePlate()
        {
            return new car_numberPlate.numberPlateInfo
            {
                plateType = (car_numberPlate.NumberPlateType)PlateType,
                kanji_left = KanjiLeft,
                kanji_top = KanjiTop,
                number_top_1 = NumTop1,
                number_top_2 = NumTop2,
                number_top_3 = NumTop3,
                number_big_1 = NumBig1,
                number_big_2 = NumBig2,
                number_big_3 = NumBig3,
                number_big_4 = NumBig4
            };
        }

        public string ShortKey()
        {
            if (!Valid) return "-";
            return $"{PlateIndex}:{PlateType}:{KanjiLeft}:{KanjiTop}:{NumTop1}{NumTop2}{NumTop3}:{NumBig1}{NumBig2}{NumBig3}{NumBig4}";
        }
    }

    /// <summary>
    /// Full 1:1 car customization snapshot (v4):
    /// Exterior kits, front-end swap, removed parts, sub-parts (canards/trim),
    /// interior parts & tint, engine bay parts & swap, wheels/rims & full 16-field stance,
    /// paint/pearl/secondary/rim paints, exterior & interior neon, window tint,
    /// brake caliper color, number plate text/type, sunroof, door type, exhaust exit, and custom liveries!
    /// </summary>
    public class CarAppearance
    {
        public string ModelName = "";
        public byte FrontEndChassis;
        public PaintSpec MainPaint;
        public PaintSpec SecondPaint;
        public PaintSpec RimFrontPaint;
        public PaintSpec RimRearPaint;
        public int NeonExt;
        public int NeonInt;

        public bool HasCompleteExtScan;
        public bool HasCompleteWhlScan;
        public bool HasCompleteIntScan;
        public bool HasCompleteEngScan;
        public readonly List<SavePartSpec> ExtSaveParts = new();
        public readonly List<SavePartSpec> WhlSaveParts = new();
        public readonly List<SavePartSpec> IntSaveParts = new();
        public readonly List<SavePartSpec> EngSaveParts = new();
        public readonly List<SubPartMaskSpec> SubParts = new();

        public int InteriorColorIndex;
        public bool HasWindowTint;
        public Color WindowTint;

        public byte EngineType;
        public byte InductionType;

        public PlateSpec Plate;
        public int BrakeCaliperColorIndex;
        public bool HasBrakeCaliperColor;
        public Color BrakeCaliperColor;
        public int SunroofIndex = -1;
        public byte DoorType;
        public byte ExhaustExitLocation;

        public uint LiveryHash;

        public bool HasSuspension;
        public float RideHeightLevel;
        public float RideHeightRake;
        public float FrontFitmentLevel;
        public float RearFitmentLevel;
        public float FrontRimSize;
        public float RearRimSize;
        public float FrontWheelThickness;
        public float RearWheelThickness;
        public float FrontTireProfile;
        public float RearTireProfile;
        public byte FrontTireSidewallType;
        public byte RearTireSidewallType;
        public int FrontTireProfileIndex;
        public int RearTireProfileIndex;
        public int FrontTireMeshIndex;
        public int RearTireMeshIndex;
        public float CamberFront;
        public float CamberRear;

        private static bool _loggedExtKey;
        private static bool _loggedWhlKey;
        private static bool _loggedIntKey;
        private static bool _loggedEngKey;
        private static string _lastLoggedLocalParts = "";
        private static readonly HashSet<string> _loggedDoorVerify = new();

        // Local livery cache for chunked network sending
        private static uint _cachedLocalLiveryHash;
        private static byte[] _cachedLocalLiveryPng;
        private static string _cachedLocalLiverySourceKey = "";

        public static byte[] GetCachedLocalLiveryPng(uint hash)
            => (hash != 0 && hash == _cachedLocalLiveryHash) ? _cachedLocalLiveryPng : null;

        public string PartsHash()
        {
            var sb = new StringBuilder();
            sb.Append(ModelName).Append('|').Append(FrontEndChassis)
              .Append('|').Append(EngineType).Append(':').Append(InductionType)
              .Append('|').Append(HasCompleteExtScan ? '1' : '0')
              .Append(HasCompleteWhlScan ? '1' : '0')
              .Append(HasCompleteIntScan ? '1' : '0')
              .Append(HasCompleteEngScan ? '1' : '0').Append('|');
            foreach (var p in ExtSaveParts)
                sb.Append(p.PartType).Append(':').Append(p.PartIndex).Append(':').Append(p.ChassisType).Append(',');
            sb.Append('|');
            foreach (var p in WhlSaveParts)
                sb.Append(p.PartType).Append(':').Append(p.PartIndex).Append(':').Append(p.ChassisType).Append(',');
            sb.Append('|');
            foreach (var p in IntSaveParts)
                sb.Append(p.PartType).Append(':').Append(p.PartIndex).Append(':').Append(p.ChassisType).Append(',');
            sb.Append('|');
            foreach (var p in EngSaveParts)
                sb.Append(p.PartType).Append(':').Append(p.PartIndex).Append(':').Append(p.ChassisType).Append(',');
            sb.Append('|').Append(SunroofIndex).Append(':').Append(DoorType).Append(':').Append(ExhaustExitLocation);
            if (HasSuspension)
            {
                sb.Append('|')
                  .Append(Mathf.RoundToInt(RideHeightLevel * 100)).Append(',')
                  .Append(Mathf.RoundToInt(RideHeightRake * 100)).Append(',')
                  .Append(Mathf.RoundToInt(FrontFitmentLevel * 100)).Append(',')
                  .Append(Mathf.RoundToInt(RearFitmentLevel * 100)).Append(',')
                  .Append(Mathf.RoundToInt(FrontRimSize * 100)).Append(',')
                  .Append(Mathf.RoundToInt(RearRimSize * 100)).Append(',')
                  .Append(FrontTireSidewallType).Append(',')
                  .Append(RearTireSidewallType).Append(',')
                  .Append(FrontTireProfileIndex).Append(',')
                  .Append(RearTireProfileIndex).Append(',')
                  .Append(FrontTireMeshIndex).Append(',')
                  .Append(RearTireMeshIndex).Append(',')
                  .Append(Mathf.RoundToInt(CamberFront * 100)).Append(',')
                  .Append(Mathf.RoundToInt(CamberRear * 100));
            }
            return sb.ToString();
        }

        public string FullHash()
        {
            var sb = new StringBuilder();
            sb.Append(PartsHash())
              .Append('#').Append(MainPaint.ShortKey())
              .Append('#').Append(SecondPaint.ShortKey())
              .Append('#').Append(RimFrontPaint.ShortKey())
              .Append('#').Append(RimRearPaint.ShortKey())
              .Append('#').Append(NeonExt).Append(':').Append(NeonInt)
              .Append('#').Append(InteriorColorIndex)
              .Append('#').Append(HasWindowTint ? ((Color32)WindowTint).ToString() : "-")
              .Append('#').Append(BrakeCaliperColorIndex).Append(':').Append(HasBrakeCaliperColor ? ((Color32)BrakeCaliperColor).ToString() : "-")
              .Append('#').Append(Plate.ShortKey())
              .Append('#').Append(LiveryHash.ToString("X8")).Append('#');
            foreach (var sp in SubParts)
                sb.Append(sp.PartType).Append('=').Append(sp.ActiveMask.ToString("X")).Append(',');
            return sb.ToString();
        }

        private static void WritePartList(BinaryWriter w, bool complete, List<SavePartSpec> list, int max)
        {
            w.Write(complete);
            byte count = (byte)Math.Min(list.Count, max);
            w.Write(count);
            for (int i = 0; i < count; i++)
            {
                w.Write(list[i].PartType);
                w.Write(list[i].PartIndex);
                w.Write(list[i].ChassisType);
            }
        }

        private static void ReadPartList(BinaryReader r, out bool complete, List<SavePartSpec> list)
        {
            complete = r.ReadBoolean();
            int count = r.ReadByte();
            for (int i = 0; i < count; i++)
            {
                list.Add(new SavePartSpec
                {
                    PartType = r.ReadByte(),
                    PartIndex = r.ReadInt32(),
                    ChassisType = r.ReadByte()
                });
            }
        }

        public byte[] Serialize()
        {
            using var ms = new MemoryStream(1024);
            using (var w = new BinaryWriter(ms))
            {
                w.Write((byte)4); // format version 4 (full 1:1 car sync!)
                w.Write(ModelName ?? "");
                w.Write(FrontEndChassis);
                MainPaint.Write(w);
                SecondPaint.Write(w);
                RimFrontPaint.Write(w);
                RimRearPaint.Write(w);
                w.Write(NeonExt);
                w.Write(NeonInt);

                WritePartList(w, HasCompleteExtScan, ExtSaveParts, 48);
                WritePartList(w, HasCompleteWhlScan, WhlSaveParts, 24);
                WritePartList(w, HasCompleteIntScan, IntSaveParts, 48);
                WritePartList(w, HasCompleteEngScan, EngSaveParts, 48);

                byte subCount = (byte)Math.Min(SubParts.Count, 32);
                w.Write(subCount);
                for (int i = 0; i < subCount; i++)
                {
                    w.Write(SubParts[i].PartType);
                    w.Write(SubParts[i].ActiveMask);
                }

                w.Write(InteriorColorIndex);
                w.Write(HasWindowTint);
                if (HasWindowTint)
                {
                    w.Write(WindowTint.r); w.Write(WindowTint.g); w.Write(WindowTint.b); w.Write(WindowTint.a);
                }

                w.Write(EngineType);
                w.Write(InductionType);

                Plate.Write(w);
                w.Write(BrakeCaliperColorIndex);
                w.Write(HasBrakeCaliperColor);
                if (HasBrakeCaliperColor)
                {
                    w.Write(BrakeCaliperColor.r); w.Write(BrakeCaliperColor.g); w.Write(BrakeCaliperColor.b); w.Write(BrakeCaliperColor.a);
                }
                w.Write(SunroofIndex);
                w.Write(DoorType);
                w.Write(ExhaustExitLocation);
                w.Write(LiveryHash);

                w.Write(HasSuspension);
                if (HasSuspension)
                {
                    w.Write(RideHeightLevel);
                    w.Write(RideHeightRake);
                    w.Write(FrontFitmentLevel);
                    w.Write(RearFitmentLevel);
                    w.Write(FrontRimSize);
                    w.Write(RearRimSize);
                    w.Write(FrontWheelThickness);
                    w.Write(RearWheelThickness);
                    w.Write(FrontTireProfile);
                    w.Write(RearTireProfile);
                    w.Write(FrontTireSidewallType);
                    w.Write(RearTireSidewallType);
                    w.Write(FrontTireProfileIndex);
                    w.Write(RearTireProfileIndex);
                    w.Write(FrontTireMeshIndex);
                    w.Write(RearTireMeshIndex);
                    w.Write(CamberFront);
                    w.Write(CamberRear);
                }
            }
            return ms.ToArray();
        }

        public static CarAppearance Deserialize(byte[] data)
        {
            if (data == null || data.Length < 4) return null;
            try
            {
                using var ms = new MemoryStream(data);
                using var r = new BinaryReader(ms);
                byte ver = r.ReadByte();
                if (ver != 4) return null;

                var a = new CarAppearance
                {
                    ModelName = r.ReadString(),
                    FrontEndChassis = r.ReadByte(),
                    MainPaint = PaintSpec.Read(r),
                    SecondPaint = PaintSpec.Read(r),
                    RimFrontPaint = PaintSpec.Read(r),
                    RimRearPaint = PaintSpec.Read(r),
                    NeonExt = r.ReadInt32(),
                    NeonInt = r.ReadInt32()
                };

                ReadPartList(r, out a.HasCompleteExtScan, a.ExtSaveParts);
                ReadPartList(r, out a.HasCompleteWhlScan, a.WhlSaveParts);
                ReadPartList(r, out a.HasCompleteIntScan, a.IntSaveParts);
                ReadPartList(r, out a.HasCompleteEngScan, a.EngSaveParts);

                int subCount = r.ReadByte();
                for (int i = 0; i < subCount; i++)
                {
                    a.SubParts.Add(new SubPartMaskSpec
                    {
                        PartType = r.ReadByte(),
                        ActiveMask = r.ReadUInt32()
                    });
                }

                a.InteriorColorIndex = r.ReadInt32();
                a.HasWindowTint = r.ReadBoolean();
                if (a.HasWindowTint)
                    a.WindowTint = new Color(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

                a.EngineType = r.ReadByte();
                a.InductionType = r.ReadByte();

                a.Plate = PlateSpec.Read(r);
                a.BrakeCaliperColorIndex = r.ReadInt32();
                a.HasBrakeCaliperColor = r.ReadBoolean();
                if (a.HasBrakeCaliperColor)
                    a.BrakeCaliperColor = new Color(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                a.SunroofIndex = r.ReadInt32();
                a.DoorType = r.ReadByte();
                a.ExhaustExitLocation = r.ReadByte();
                a.LiveryHash = r.ReadUInt32();

                a.HasSuspension = r.ReadBoolean();
                if (a.HasSuspension)
                {
                    a.RideHeightLevel = r.ReadSingle();
                    a.RideHeightRake = r.ReadSingle();
                    a.FrontFitmentLevel = r.ReadSingle();
                    a.RearFitmentLevel = r.ReadSingle();
                    a.FrontRimSize = r.ReadSingle();
                    a.RearRimSize = r.ReadSingle();
                    a.FrontWheelThickness = r.ReadSingle();
                    a.RearWheelThickness = r.ReadSingle();
                    a.FrontTireProfile = r.ReadSingle();
                    a.RearTireProfile = r.ReadSingle();
                    a.FrontTireSidewallType = r.ReadByte();
                    a.RearTireSidewallType = r.ReadByte();
                    a.FrontTireProfileIndex = r.ReadInt32();
                    a.RearTireProfileIndex = r.ReadInt32();
                    a.FrontTireMeshIndex = r.ReadInt32();
                    a.RearTireMeshIndex = r.ReadInt32();
                    a.CamberFront = r.ReadSingle();
                    a.CamberRear = r.ReadSingle();
                }

                return a;
            }
            catch (Exception e)
            {
                Session.Log?.LogWarning("CarAppearance decode: " + e.Message);
                return null;
            }
        }

        // ---------------- ES3 Helpers ----------------

        private static Il2CppSystem.Collections.Generic.List<GodConstant.CarPart_SaveElement> TryLoadEs3PartList(
            int saveId, string baseName, out string matchedKey)
        {
            matchedKey = null;
            string[] candidates =
            {
                $"{saveId}{baseName}",
                $"{baseName}{saveId}",
                $"{saveId}_{baseName}",
                $"{baseName}_{saveId}"
            };

            foreach (var key in candidates)
            {
                try
                {
                    if (!ES3.KeyExists(key)) continue;
                    var list = ES3.Load<Il2CppSystem.Collections.Generic.List<GodConstant.CarPart_SaveElement>>(key);
                    if (list != null)
                    {
                        matchedKey = key;
                        return list;
                    }
                }
                catch { }
            }
            return null;
        }

        private static void PopulateSaveParts(
            Il2CppSystem.Collections.Generic.List<GodConstant.CarPart_SaveElement> source,
            List<SavePartSpec> target)
        {
            if (source == null) return;
            var seen = new HashSet<byte>();
            for (int i = 0; i < source.Count; i++)
            {
                var elem = source[i];
                if (elem == null || elem.partType == CarPart.PartType.null_part || elem.partIndex < 0) continue;
                byte pt = (byte)elem.partType;
                if (!seen.Add(pt)) continue;
                target.Add(new SavePartSpec
                {
                    PartType = pt,
                    PartIndex = elem.partIndex,
                    ChassisType = (byte)elem.chassisType
                });
            }
        }

        private static float TryLoadEs3Float(int saveId, string baseName, float fallback = 0f)
        {
            string[] candidates =
            {
                $"{saveId}{baseName}",
                $"{baseName}{saveId}",
                $"{saveId}_{baseName}",
                $"{baseName}_{saveId}"
            };
            foreach (var key in candidates)
            {
                try { if (ES3.KeyExists(key)) return ES3.Load<float>(key); }
                catch { }
            }
            return fallback;
        }

        private static int TryLoadEs3Int(int saveId, string baseName, int fallback = 0)
        {
            string[] candidates =
            {
                $"{saveId}{baseName}",
                $"{baseName}{saveId}",
                $"{saveId}_{baseName}",
                $"{baseName}_{saveId}"
            };
            foreach (var key in candidates)
            {
                try { if (ES3.KeyExists(key)) return ES3.Load<int>(key); }
                catch { }
            }
            return fallback;
        }

        // ---------------- Livery Capture (PNG downsampled <= 180 KB) ----------------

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

        private static byte[] EncodeTextureResizedPng(Texture src, int size)
        {
            RenderTexture rt = null;
            RenderTexture prev = RenderTexture.active;
            Texture2D readable = null;
            try
            {
                rt = RenderTexture.GetTemporary(size, size, 0, RenderTextureFormat.ARGB32);
                Graphics.Blit(src, rt);
                RenderTexture.active = rt;
                readable = new Texture2D(size, size, TextureFormat.RGBA32, false);
                readable.ReadPixels(new Rect(0, 0, size, size), 0, 0);
                readable.Apply();
                var il2cppBytes = ImageConversion.EncodeToPNG(readable);
                if (il2cppBytes == null || il2cppBytes.Length == 0) return null;
                byte[] managed = new byte[il2cppBytes.Length];
                for (int i = 0; i < il2cppBytes.Length; i++) managed[i] = il2cppBytes[i];
                return managed;
            }
            catch { return null; }
            finally
            {
                try { RenderTexture.active = prev; } catch { }
                try { if (rt != null) RenderTexture.ReleaseTemporary(rt); } catch { }
                try { if (readable != null) UnityEngine.Object.Destroy(readable); } catch { }
            }
        }

        private static uint CaptureLocalLivery(CarLocalCustom custom)
        {
            try
            {
                bool hasLivery = false;
                try { hasLivery = custom != null && custom.carPaint_hasLiveryEquipped; } catch { }

                // Also check GodConstant.carParent.liveryElement
                string liveryPath = null;
                try
                {
                    var le = GodConstant.Instance?.carParent?.liveryElement;
                    if (le != null && le.isEquipped && !string.IsNullOrWhiteSpace(le.filePath))
                    {
                        hasLivery = true;
                        liveryPath = le.filePath;
                    }
                }
                catch { }

                Texture paintDecal = null;
                if (custom?.carPaint_cache != null)
                {
                    foreach (var prop in new[] { "_1Decal", "_DecalTex", "_2Decal" })
                    {
                        try
                        {
                            if (custom.carPaint_cache.HasProperty(prop))
                            {
                                var t = custom.carPaint_cache.GetTexture(prop);
                                if (t != null) { paintDecal = t; hasLivery = true; break; }
                            }
                        }
                        catch { }
                    }
                }

                if (!hasLivery || (string.IsNullOrEmpty(liveryPath) && paintDecal == null))
                {
                    _cachedLocalLiveryHash = 0;
                    _cachedLocalLiveryPng = null;
                    _cachedLocalLiverySourceKey = "";
                    return 0;
                }

                string srcKey = $"{liveryPath}|{paintDecal?.Pointer ?? IntPtr.Zero}";
                if (srcKey == _cachedLocalLiverySourceKey && _cachedLocalLiveryHash != 0)
                    return _cachedLocalLiveryHash;

                Texture srcTex = paintDecal;
                Texture2D loadedFromDisk = null;
                if (srcTex == null && !string.IsNullOrEmpty(liveryPath) && File.Exists(liveryPath))
                {
                    try
                    {
                        byte[] raw = File.ReadAllBytes(liveryPath);
                        loadedFromDisk = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                        if (ImageConversion.LoadImage(loadedFromDisk, new Il2CppStructArray<byte>(raw)))
                            srcTex = loadedFromDisk;
                    }
                    catch { }
                }

                if (srcTex == null) return 0;

                // Downsample to crisp 512x512 PNG (drop to 384x384 if > 180KB so transfer finishes fast!)
                byte[] png = EncodeTextureResizedPng(srcTex, 512);
                if (png != null && png.Length > 180 * 1024)
                    png = EncodeTextureResizedPng(srcTex, 384);
                if (png != null && png.Length > 220 * 1024)
                    png = EncodeTextureResizedPng(srcTex, 256);

                if (loadedFromDisk != null)
                {
                    try { UnityEngine.Object.Destroy(loadedFromDisk); } catch { }
                }

                if (png == null || png.Length == 0 || png.Length > 350 * 1024) return 0;

                _cachedLocalLiveryHash = Fnv1a(png);
                _cachedLocalLiveryPng = png;
                _cachedLocalLiverySourceKey = srcKey;
                Session.Log?.LogInfo($"Captured local livery PNG: hash={_cachedLocalLiveryHash:X8} size={png.Length} bytes");
                return _cachedLocalLiveryHash;
            }
            catch (Exception e)
            {
                Session.Log?.LogWarning("CaptureLocalLivery: " + e.Message);
                return 0;
            }
        }

        // ---------------- Read Local Car ----------------

        public static CarAppearance ReadFromLocal()
        {
            var car = LocalCar.Car;
            if (!LocalCar.Alive(car)) return null;
            // While another player's car is being built the game's "current car" id is theirs, not ours.
            try { if (GodConstant.Instance != null && GodConstant.Instance.player_currentDrivingCarSaveID == CarSaveSync.TempSaveId) return null; } catch { }

            var a = new CarAppearance();
            try
            {
                var custom = car.GetComponent<CarLocalCustom>();
                if (custom != null)
                {
                    if (custom.carOrigin != null && custom.carOrigin.modelType != car_carOrigin.ModelType.null_type)
                        a.ModelName = custom.carOrigin.modelType.ToString();
                    a.FrontEndChassis = (byte)custom.frontEndSwap_chassisType;

                    a.MainPaint = custom.carPaint != null
                        ? PaintSpec.FromGame(custom.carPaint)
                        : PaintSpec.FromMaterial(custom.carPaint_cache);
                    a.SecondPaint = custom.carPaint_secondColour != null
                        ? PaintSpec.FromGame(custom.carPaint_secondColour)
                        : PaintSpec.FromMaterial(custom.carPaint_secondCache);
                    a.RimFrontPaint = custom.rimPaint_front != null
                        ? PaintSpec.FromGame(custom.rimPaint_front)
                        : PaintSpec.FromMaterial(custom.rimPaint_frontCache);
                    a.RimRearPaint = custom.rimPaint_rear != null
                        ? PaintSpec.FromGame(custom.rimPaint_rear)
                        : PaintSpec.FromMaterial(custom.rimPaint_rearCache);
                    a.NeonExt = custom.car_neonExtColorInt;
                    a.NeonInt = custom.car_neonIntColorInt;

                    // Window tint
                    a.InteriorColorIndex = custom.interiorTint_index;
                    try
                    {
                        if (custom.glassMat_cache != null)
                        {
                            Color gc = custom.glassMat_cache.HasProperty("_Color")
                                ? custom.glassMat_cache.GetColor("_Color")
                                : custom.glassMat_cache.color;
                            a.HasWindowTint = true;
                            a.WindowTint = gc;
                        }
                    }
                    catch { }

                    // Brake caliper color (index + actual rendered material color!)
                    a.BrakeCaliperColorIndex = custom.carBrakes_caliperColourIndex;
                    try
                    {
                        if (custom.brakeCalipers != null && custom.brakeCalipers.Count > 0)
                        {
                            for (int i = 0; i < custom.brakeCalipers.Count; i++)
                            {
                                var tr = custom.brakeCalipers[i];
                                if (tr == null) continue;
                                var r = tr.GetComponentInChildren<Renderer>();
                                if (r != null && r.sharedMaterial != null)
                                {
                                    a.HasBrakeCaliperColor = true;
                                    a.BrakeCaliperColor = r.sharedMaterial.HasProperty("_Color")
                                        ? r.sharedMaterial.GetColor("_Color")
                                        : r.sharedMaterial.color;
                                    break;
                                }
                            }
                        }
                    }
                    catch { }

                    // Sunroof, door type, exhaust exit
                    try { a.SunroofIndex = custom.sunroof_partIndex; } catch { }
                    try { a.DoorType = (byte)custom.doorType; } catch { }
                    try { a.ExhaustExitLocation = (byte)custom.car_exhaustExitLocation; } catch { }

                    // Number plate info
                    try
                    {
                        var pi = custom.localPlateInfo;
                        if (pi != null)
                        {
                            a.Plate = new PlateSpec
                            {
                                Valid = true,
                                PlateIndex = custom.numberPlateIndex,
                                PlateType = (byte)pi.plateType,
                                KanjiLeft = pi.kanji_left,
                                KanjiTop = pi.kanji_top,
                                NumTop1 = pi.number_top_1,
                                NumTop2 = pi.number_top_2,
                                NumTop3 = pi.number_top_3,
                                NumBig1 = pi.number_big_1,
                                NumBig2 = pi.number_big_2,
                                NumBig3 = pi.number_big_3,
                                NumBig4 = pi.number_big_4
                            };
                        }
                    }
                    catch { }

                    // Engine type & induction type
                    try
                    {
                        if (custom.engineSaveElement_cache != null)
                            a.EngineType = (byte)custom.engineSaveElement_cache.engineType;
                        else if (custom.carData != null && custom.carData.carEngine != null)
                            a.EngineType = (byte)custom.carData.carEngine.engineType;
                    }
                    catch { }
                    try
                    {
                        if (custom.carData != null)
                            a.InductionType = (byte)custom.carData.inductionType;
                    }
                    catch { }

                    // Full 16-field wheelSuspension snapshot
                    var ws = custom.wheelSuspension;
                    if (ws != null)
                    {
                        a.HasSuspension = true;
                        a.RideHeightLevel = ws.rideHeightLevel;
                        a.RideHeightRake = ws.rideHeightRake;
                        a.FrontFitmentLevel = ws.frontFitmentLevel;
                        a.RearFitmentLevel = ws.rearFitmentLevel;
                        a.FrontRimSize = ws.frontRimSize;
                        a.RearRimSize = ws.rearRimSize;
                        a.FrontWheelThickness = ws.frontWheelThickness;
                        a.RearWheelThickness = ws.rearWheelThickness;
                        a.FrontTireProfile = ws.frontTireProfile;
                        a.RearTireProfile = ws.rearTireProfile;
                        a.FrontTireSidewallType = (byte)ws.front_TireSidewallType;
                        a.RearTireSidewallType = (byte)ws.rear_TireSidewallType;
                        a.FrontTireProfileIndex = ws.front_TireProfileIndex;
                        a.RearTireProfileIndex = ws.rear_TireProfileIndex;
                        a.FrontTireMeshIndex = ws.front_TireMeshIndex;
                        a.RearTireMeshIndex = ws.rear_TireMeshIndex;
                    }

                    // Custom Livery PNG
                    a.LiveryHash = CaptureLocalLivery(custom);
                }

                // Sub-parts bitmasks (canards, splitters, diffusers, extra trim)
                try
                {
                    var parts = car.GetComponentsInChildren<CarPart>(true);
                    if (parts != null)
                    {
                        var seenSub = new HashSet<byte>();
                        // Mounted parts first: a hidden spare part of the same type must not describe the car.
                        for (int n = 0; n < parts.Length * 2; n++)
                        {
                            var p = parts[n % parts.Length];
                            if (p == null || p.subParts == null || p.subParts.Count == 0) continue;
                            if (n < parts.Length && !p.gameObject.activeInHierarchy) continue;
                            byte pt = (byte)p.partType;
                            if (!seenSub.Add(pt)) continue;
                            uint mask = 0;
                            int lim = Math.Min(p.subParts.Count, 32);
                            for (int j = 0; j < lim; j++)
                            {
                                var sp = p.subParts[j];
                                if (sp == null) continue;
                                bool on = sp.isBeingUsed || (sp.subPart_transform != null && sp.subPart_transform.gameObject.activeSelf);
                                if (on) mask |= (1u << j);
                            }
                            a.SubParts.Add(new SubPartMaskSpec { PartType = pt, ActiveMask = mask });
                        }
                    }
                }
                catch { }

                if (string.IsNullOrEmpty(a.ModelName))
                    a.ModelName = CarCatalog.Resolve(car.gameObject.name) ?? car.gameObject.name;

                var god = GodConstant.Instance;
                int saveId = god != null ? god.player_currentDrivingCarSaveID : -1;

                if (saveId >= 0)
                {
                    a.CamberFront = TryLoadEs3Float(saveId, "camberFront", 0f);
                    a.CamberRear = TryLoadEs3Float(saveId, "camberRear", 0f);
                    if (a.BrakeCaliperColorIndex == 0)
                        a.BrakeCaliperColorIndex = TryLoadEs3Int(saveId, "brakeColourIndex", 0);

                    var extList = TryLoadEs3PartList(saveId, "exteriorParts", out string extKey);
                    bool extFromEs3 = extList != null;
                    if (extList == null && god?.carParent?.exteriorParts != null)
                        extList = god.carParent.exteriorParts;
                    if (extList != null)
                    {
                        PopulateSaveParts(extList, a.ExtSaveParts);
                        a.HasCompleteExtScan = extFromEs3 || a.ExtSaveParts.Count >= 4;
                        if (!_loggedExtKey && extFromEs3) { _loggedExtKey = true; Session.Log?.LogInfo($"ES3 exteriorParts matched '{extKey}' count={a.ExtSaveParts.Count}"); }
                    }

                    // Safeguard: when interior doorcards are removed, ES3 can omit ext_door even though exterior doors are still mounted!
                    EnsurePhysicalDoorsPresent(car, custom, a);

                    var whlList = TryLoadEs3PartList(saveId, "wheelParts", out string whlKey);
                    if (whlList != null)
                    {
                        PopulateSaveParts(whlList, a.WhlSaveParts);
                        a.HasCompleteWhlScan = true;
                        if (!_loggedWhlKey) { _loggedWhlKey = true; Session.Log?.LogInfo($"ES3 wheelParts matched '{whlKey}' count={a.WhlSaveParts.Count}"); }
                    }

                    var intList = TryLoadEs3PartList(saveId, "interiorParts", out string intKey);
                    if (intList != null)
                    {
                        PopulateSaveParts(intList, a.IntSaveParts);
                        a.HasCompleteIntScan = true;
                        if (!_loggedIntKey) { _loggedIntKey = true; Session.Log?.LogInfo($"ES3 interiorParts matched '{intKey}' count={a.IntSaveParts.Count}"); }
                    }

                    var engList = TryLoadEs3PartList(saveId, "engineParts", out string engKey);
                    if (engList == null && god?.carParent?.engineParts != null)
                        engList = god.carParent.engineParts;
                    if (engList != null)
                    {
                        PopulateSaveParts(engList, a.EngSaveParts);
                        a.HasCompleteEngScan = true;
                        if (!_loggedEngKey && engKey != null) { _loggedEngKey = true; Session.Log?.LogInfo($"ES3 engineParts matched '{engKey}' count={a.EngSaveParts.Count}"); }
                    }

                    // 1-time diagnostic log whenever local part list changes
                    try
                    {
                        var extSum = new StringBuilder();
                        for (int i = 0; i < a.ExtSaveParts.Count; i++)
                        {
                            if (i > 0) extSum.Append(',');
                            extSum.Append(a.ExtSaveParts[i].PartType).Append(':').Append(a.ExtSaveParts[i].PartIndex);
                        }
                        var intSum = new StringBuilder();
                        for (int i = 0; i < a.IntSaveParts.Count; i++)
                        {
                            if (i > 0) intSum.Append(',');
                            intSum.Append(a.IntSaveParts[i].PartType).Append(':').Append(a.IntSaveParts[i].PartIndex);
                        }
                        string summary = $"Local parts ({a.ModelName}): ext=[{extSum}] int=[{intSum}]";
                        if (summary != _lastLoggedLocalParts)
                        {
                            _lastLoggedLocalParts = summary;
                            Session.Log?.LogInfo(summary);
                        }
                    }
                    catch { }
                }
            }
            catch (Exception e) { Session.Log?.LogWarning("ReadFromLocal appearance: " + e.Message); }

            return a;
        }

        private static bool HasActiveDoorMesh(Transform t)
        {
            if (t == null || t.gameObject == null || !t.gameObject.activeInHierarchy) return false;
            try
            {
                var mrs = t.GetComponentsInChildren<MeshRenderer>(false);
                if (mrs != null)
                {
                    for (int i = 0; i < mrs.Length; i++)
                    {
                        var mr = mrs[i];
                        if (mr != null && mr.enabled && mr.gameObject != null && mr.gameObject.activeInHierarchy)
                            return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static void EnsurePhysicalDoorsPresent(RCC_CarControllerV3 car, CarLocalCustom custom, CarAppearance a)
        {
            if (car == null || a == null) return;
            for (int i = 0; i < a.ExtSaveParts.Count; i++)
            {
                var pt = (CarPart.PartType)a.ExtSaveParts[i].PartType;
                if (pt == CarPart.PartType.ext_door || pt == CarPart.PartType.ext_doorR)
                    return;
            }

            try
            {
                CarPart activeDoor = null;
                bool hasDoorMesh = false;

                if (custom != null)
                {
                    try
                    {
                        if (custom.currentDoorsPart != null && custom.currentDoorsPart.gameObject != null && custom.currentDoorsPart.gameObject.activeInHierarchy)
                            activeDoor = custom.currentDoorsPart;
                    }
                    catch { }

                    if (activeDoor == null)
                    {
                        try
                        {
                            var fl = custom.hingeDoor_FL?.hinge_part;
                            if (fl != null && fl.gameObject != null && fl.gameObject.activeInHierarchy)
                                activeDoor = fl;
                        }
                        catch { }
                    }

                    if (activeDoor == null)
                    {
                        try
                        {
                            var fr = custom.hingeDoor_FR?.hinge_part;
                            if (fr != null && fr.gameObject != null && fr.gameObject.activeInHierarchy)
                                activeDoor = fr;
                        }
                        catch { }
                    }
                }

                if (activeDoor == null)
                {
                    var parts = car.GetComponentsInChildren<CarPart>(true);
                    if (parts != null)
                    {
                        for (int i = 0; i < parts.Length; i++)
                        {
                            var p = parts[i];
                            if (p == null || p.gameObject == null) continue;
                            if (p.partType != CarPart.PartType.ext_door && p.partType != CarPart.PartType.ext_doorR) continue;
                            if (p.gameObject.activeInHierarchy)
                            {
                                activeDoor = p;
                                break;
                            }
                        }
                    }
                }

                // Fallback: inspect door hinge transforms and active exterior door MeshRenderers (excluding doorcards!)
                if (activeDoor == null && custom != null)
                {
                    try { if (HasActiveDoorMesh(custom.hingeDoor_FL?.hingeTransform)) hasDoorMesh = true; } catch { }
                    try { if (!hasDoorMesh && HasActiveDoorMesh(custom.hingeDoor_FR?.hingeTransform)) hasDoorMesh = true; } catch { }
                }

                if (activeDoor == null && !hasDoorMesh)
                {
                    try
                    {
                        var mrs = car.GetComponentsInChildren<MeshRenderer>(false);
                        if (mrs != null)
                        {
                            for (int i = 0; i < mrs.Length; i++)
                            {
                                var mr = mrs[i];
                                if (mr == null || !mr.enabled || mr.gameObject == null || !mr.gameObject.activeInHierarchy) continue;
                                string nm = (mr.gameObject.name ?? "").ToLowerInvariant();
                                string pnm = mr.transform.parent != null ? (mr.transform.parent.name ?? "").ToLowerInvariant() : "";
                                if ((nm.Contains("door") && !nm.Contains("doorcard")) ||
                                    (pnm.Contains("door") && !pnm.Contains("doorcard")))
                                {
                                    hasDoorMesh = true;
                                    break;
                                }
                            }
                        }
                    }
                    catch { }
                }

                if (activeDoor != null || hasDoorMesh)
                {
                    int idx = 0;
                    byte chassis = 0;
                    if (activeDoor != null)
                    {
                        try { idx = Math.Max(0, activeDoor.carPart_getIndex()); } catch { }
                        try { chassis = (byte)activeDoor.chassisType; } catch { }
                    }
                    else if (custom != null)
                    {
                        try { chassis = (byte)custom.frontEndSwap_chassisType; } catch { }
                    }
                    a.ExtSaveParts.Add(new SavePartSpec
                    {
                        PartType = (byte)CarPart.PartType.ext_door,
                        PartIndex = idx,
                        ChassisType = chassis
                    });
                    Session.Log?.LogInfo(
                        $"Door safeguard: restored missing ext_door (idx={idx}, chassis={chassis}, src={(activeDoor != null ? "CarPart" : "MeshRenderer")}) because exterior doors are physically active.");
                }
            }
            catch (Exception e) { Session.Log?.LogWarning("EnsurePhysicalDoorsPresent: " + e.Message); }
        }

        private static bool IsExteriorPart(CarPart.PartType pt)
            => pt >= CarPart.PartType.ext_headlights && pt <= CarPart.PartType.ext_doorR;

        // ---------------- Apply Live Materials, Liveries, Sub-Parts, Tint, Calipers, Plates ----------------

        public static void ApplyLiveryOnly(GameObject carGo, Texture2D liveryTex)
        {
            if (carGo == null || liveryTex == null) return;
            try
            {
                var custom = carGo.GetComponent<CarLocalCustom>();
                if (custom == null || custom.carPaint_cache == null) return;
                var mat = custom.carPaint_cache;
                if (mat.HasProperty("_1Decal")) mat.SetTexture("_1Decal", liveryTex);
                if (mat.HasProperty("_1DecalColor")) mat.SetColor("_1DecalColor", Color.white);
                if (mat.HasProperty("_DecalsEnabled")) mat.SetFloat("_DecalsEnabled", 1f);
                try { mat.EnableKeyword("DECALS_Over"); } catch { }
                custom.carPaint_hasLiveryEquipped = true;
            }
            catch { }
        }

        /// <summary>
        /// The exact copy is read from the save file. When the live car was repainted since that save, fix only the paint that differs.
        /// </summary>
        public static bool CorrectPaint(GameObject carGo, CarAppearance a)
        {
            if (carGo == null || a == null) return false;
            bool changed = false;
            try
            {
                var custom = carGo.GetComponent<CarLocalCustom>();
                if (custom == null) return false;
                bool Differs(car_carOrigin.Car_Paint now, PaintSpec want)
                    => want.Valid && now != null && PaintSpec.FromGame(now).ShortKey() != want.ShortKey();

                if (Differs(custom.carPaint, a.MainPaint) && custom.carPaint_cache != null)
                {
                    var m = CloneAndTintMaterial(carGo, custom.carPaint_cache, a.MainPaint);
                    if (m != null) { custom.carPaint_cache = m; custom.carPaint = a.MainPaint.ToGamePaint(); changed = true; }
                }
                if (Differs(custom.carPaint_secondColour, a.SecondPaint) && custom.carPaint_secondCache != null)
                {
                    var m = CloneAndTintMaterial(carGo, custom.carPaint_secondCache, a.SecondPaint);
                    if (m != null) { custom.carPaint_secondCache = m; custom.carPaint_secondColour = a.SecondPaint.ToGamePaint(); changed = true; }
                }
                if (Differs(custom.rimPaint_front, a.RimFrontPaint) && custom.rimPaint_frontCache != null)
                {
                    var m = CloneAndTintMaterial(carGo, custom.rimPaint_frontCache, a.RimFrontPaint);
                    if (m != null) { custom.rimPaint_frontCache = m; custom.rimPaint_front = a.RimFrontPaint.ToGamePaint(); changed = true; }
                }
                if (Differs(custom.rimPaint_rear, a.RimRearPaint) && custom.rimPaint_rearCache != null)
                {
                    var m = CloneAndTintMaterial(carGo, custom.rimPaint_rearCache, a.RimRearPaint);
                    if (m != null) { custom.rimPaint_rearCache = m; custom.rimPaint_rear = a.RimRearPaint.ToGamePaint(); changed = true; }
                }
            }
            catch (Exception e) { Session.Log?.LogWarning("CorrectPaint: " + e.Message); }
            return changed;
        }

        public static void ApplyPaintAndNeon(GameObject carGo, CarAppearance a, Texture2D liveryTex = null)
        {
            if (carGo == null || a == null) return;
            try
            {
                var custom = carGo.GetComponent<CarLocalCustom>();
                if (custom == null) return;

                // Always CLONE materials before modifying so we NEVER bleed paint onto the local car!
                if (a.MainPaint.Valid && custom.carPaint_cache != null)
                {
                    var cloned = CloneAndTintMaterial(carGo, custom.carPaint_cache, a.MainPaint);
                    if (cloned != null) custom.carPaint_cache = cloned;
                }

                // Apply custom livery texture onto the cloned car paint material!
                if (liveryTex != null && custom.carPaint_cache != null)
                {
                    try
                    {
                        var mat = custom.carPaint_cache;
                        if (mat.HasProperty("_1Decal")) mat.SetTexture("_1Decal", liveryTex);
                        if (mat.HasProperty("_1DecalColor")) mat.SetColor("_1DecalColor", Color.white);
                        if (mat.HasProperty("_DecalsEnabled")) mat.SetFloat("_DecalsEnabled", 1f);
                        try { mat.EnableKeyword("DECALS_Over"); } catch { }
                        custom.carPaint_hasLiveryEquipped = true;
                    }
                    catch { }
                }

                if (a.SecondPaint.Valid && custom.carPaint_secondCache != null)
                {
                    var cloned = CloneAndTintMaterial(carGo, custom.carPaint_secondCache, a.SecondPaint);
                    if (cloned != null) custom.carPaint_secondCache = cloned;
                }

                if (a.RimFrontPaint.Valid && custom.rimPaint_frontCache != null)
                {
                    var cloned = CloneAndTintMaterial(carGo, custom.rimPaint_frontCache, a.RimFrontPaint);
                    if (cloned != null) custom.rimPaint_frontCache = cloned;
                }

                if (a.RimRearPaint.Valid && custom.rimPaint_rearCache != null)
                {
                    var cloned = CloneAndTintMaterial(carGo, custom.rimPaint_rearCache, a.RimRearPaint);
                    if (cloned != null) custom.rimPaint_rearCache = cloned;
                }

                // Window tint (clone glass material cleanly!)
                if (a.HasWindowTint && custom.glassMat_cache != null)
                {
                    try
                    {
                        var clonedGlass = CloneAndSetColor(carGo, custom.glassMat_cache, a.WindowTint);
                        if (clonedGlass != null) custom.glassMat_cache = clonedGlass;
                    }
                    catch { }
                }

                // Exterior + interior neon
                try
                {
                    custom.car_neonExtColorInt = a.NeonExt;
                    custom.car_neonIntColorInt = a.NeonInt;
                    custom.car_updateNeonColor(true, a.NeonExt, a.NeonInt);
                }
                catch { }

                // Brake caliper color
                try
                {
                    custom.carBrakes_caliperColourIndex = a.BrakeCaliperColorIndex;
                    if (a.HasBrakeCaliperColor && custom.brakeCalipers != null)
                    {
                        Material calClone = null;
                        for (int i = 0; i < custom.brakeCalipers.Count; i++)
                        {
                            var tr = custom.brakeCalipers[i];
                            if (tr == null) continue;
                            var rs = tr.GetComponentsInChildren<Renderer>(true);
                            if (rs == null) continue;
                            for (int ri = 0; ri < rs.Length; ri++)
                            {
                                var r = rs[ri];
                                if (r == null || r.sharedMaterial == null) continue;
                                if (calClone == null)
                                {
                                    calClone = new Material(r.sharedMaterial);
                                    if (calClone.HasProperty("_Color")) calClone.SetColor("_Color", a.BrakeCaliperColor);
                                    else calClone.color = a.BrakeCaliperColor;
                                }
                                r.sharedMaterial = calClone;
                            }
                        }
                    }
                }
                catch { }

                // Sunroof variant
                try
                {
                    if (custom.sunroof_parts != null && a.SunroofIndex >= 0 && a.SunroofIndex < custom.sunroof_parts.Length)
                    {
                        for (int i = 0; i < custom.sunroof_parts.Length; i++)
                        {
                            var sr = custom.sunroof_parts[i];
                            if (sr != null) sr.SetActive(i == a.SunroofIndex);
                        }
                    }
                }
                catch { }

                // Number plate metadata only — ShopCarSpawn already mounts & scales plates via ow.car_numberPlate!
                // Calling numberPlate_start() a second time here detached/rescaled the plate to giant world scale.
                if (a.Plate.Valid)
                {
                    try
                    {
                        custom.localPlateInfo = a.Plate.ToGamePlate();
                        custom.numberPlateIndex = a.Plate.PlateIndex;
                    }
                    catch { }
                }

                // Sub-parts (canards, splitters, diffusers, etc.)
                ApplySubParts(carGo, a);

                // Removed exterior parts (guarded by HasCompleteExtScan!)
                ApplyRemovedParts(carGo, a);
            }
            catch (Exception e) { Session.Log?.LogWarning("ApplyPaintAndNeon: " + e.Message); }
        }

        private static void ApplySubParts(GameObject carGo, CarAppearance a)
        {
            if (a.SubParts.Count == 0) return;
            try
            {
                var lookup = new Dictionary<byte, uint>();
                foreach (var sp in a.SubParts) lookup[sp.PartType] = sp.ActiveMask;

                var parts = carGo.GetComponentsInChildren<CarPart>(true);
                if (parts == null) return;
                for (int i = 0; i < parts.Length; i++)
                {
                    var p = parts[i];
                    if (p == null || p.subParts == null || p.subParts.Count == 0) continue;
                    if (!lookup.TryGetValue((byte)p.partType, out uint mask)) continue;
                    int lim = Math.Min(p.subParts.Count, 32);
                    for (int j = 0; j < lim; j++)
                    {
                        var sub = p.subParts[j];
                        if (sub == null) continue;
                        bool on = (mask & (1u << j)) != 0;
                        try { sub.isBeingUsed = on; } catch { }
                        try { if (sub.subPart_transform != null) sub.subPart_transform.gameObject.SetActive(on); } catch { }
                    }
                }
            }
            catch { }
        }

        private static Material CloneAndSetColor(GameObject carGo, Material original, Color color)
        {
            try
            {
                var clone = new Material(original);
                if (clone.HasProperty("_Color")) clone.SetColor("_Color", color);
                else clone.color = color;
                SwapMaterialPointer(carGo, original.Pointer, clone);
                return clone;
            }
            catch { return null; }
        }

        private static Material CloneAndTintMaterial(GameObject carGo, Material original, PaintSpec spec)
        {
            try
            {
                var clone = new Material(original);
                var gp = spec.ToGamePaint();
                var god = GodConstant.Instance;
                try { if (god != null) god.carPaint_assignValues(gp, clone); } catch { }
                try { clone.color = spec.Main; } catch { }
                SwapMaterialPointer(carGo, original.Pointer, clone);
                return clone;
            }
            catch { return null; }
        }

        private static void SwapMaterialPointer(GameObject carGo, IntPtr origPtr, Material clone)
        {
            var renderers = carGo.GetComponentsInChildren<Renderer>(true);
            if (renderers == null) return;
            for (int i = 0; i < renderers.Length; i++)
            {
                var r = renderers[i];
                if (r == null) continue;
                var mats = r.sharedMaterials;
                if (mats == null) continue;
                bool changed = false;
                for (int m = 0; m < mats.Length; m++)
                {
                    if (mats[m] != null && mats[m].Pointer == origPtr)
                    {
                        mats[m] = clone;
                        changed = true;
                    }
                }
                if (changed) r.sharedMaterials = mats;
            }
        }

        public static void ApplyRemovedParts(GameObject carGo, CarAppearance a)
        {
            if (carGo == null || a == null || !a.HasCompleteExtScan) return;
            try
            {
                var equippedExt = new HashSet<byte>();
                foreach (var spec in a.ExtSaveParts) equippedExt.Add(spec.PartType);

                // ES3 only saves ext_door (15) which controls BOTH doors; keep BOTH active if either is present!
                bool hasDoors = equippedExt.Contains((byte)CarPart.PartType.ext_door) || equippedExt.Contains((byte)CarPart.PartType.ext_doorR);
                if (hasDoors)
                {
                    equippedExt.Add((byte)CarPart.PartType.ext_door);
                    equippedExt.Add((byte)CarPart.PartType.ext_doorR);
                }

                var parts = carGo.GetComponentsInChildren<CarPart>(true);
                if (parts != null)
                {
                    for (int i = 0; i < parts.Length; i++)
                    {
                        var p = parts[i];
                        if (p == null || p.gameObject == null) continue;
                        var pt = p.partType;
                        if (!IsExteriorPart(pt)) continue;
                        bool shouldShow = equippedExt.Contains((byte)pt);
                        try { p.gameObject.SetActive(shouldShow); } catch { }
                    }
                }

                if (hasDoors)
                {
                    var custom = carGo.GetComponent<CarLocalCustom>();
                    if (custom != null)
                    {
                        var flT = custom.hingeDoor_FL?.hingeTransform;
                        var frT = custom.hingeDoor_FR?.hingeTransform;
                        if (flT != null) ForceShowDoorSubtree(flT);
                        if (frT != null) ForceShowDoorSubtree(frT);

                        // Also force-show any ext_door / ext_doorR CarPart meshes (excluding doorcards!)
                        if (parts != null)
                        {
                            for (int i = 0; i < parts.Length; i++)
                            {
                                var p = parts[i];
                                if (p == null || p.gameObject == null) continue;
                                if (p.partType != CarPart.PartType.ext_door && p.partType != CarPart.PartType.ext_doorR) continue;
                                ForceShowDoorSubtree(p.transform);
                                if (p.door_Left != null) ForceShowDoorSubtree(p.door_Left);
                                if (p.door_Right != null) ForceShowDoorSubtree(p.door_Right);
                            }
                        }

                        bool flHasBody = HasDoorBodyPanel(flT);
                        bool frHasBody = HasDoorBodyPanel(frT);
                        if ((!flHasBody || !frHasBody) && parts != null)
                        {
                            for (int i = 0; i < parts.Length; i++)
                            {
                                var p = parts[i];
                                if (p == null || p.gameObject == null) continue;
                                if (p.partType != CarPart.PartType.ext_door && p.partType != CarPart.PartType.ext_doorR) continue;
                                if (!flHasBody && p.door_Left != null && HasDoorBodyPanel(p.door_Left)) flHasBody = true;
                                if (!frHasBody && p.door_Right != null && HasDoorBodyPanel(p.door_Right)) frHasBody = true;
                                if (!flHasBody && p.partType == CarPart.PartType.ext_door && p.door_Left == null && HasDoorBodyPanel(p.transform)) flHasBody = true;
                                if (!frHasBody && p.partType == CarPart.PartType.ext_doorR && p.door_Right == null && HasDoorBodyPanel(p.transform)) frHasBody = true;
                            }
                        }

                        bool usedFallback = false;
                        // Self-healing fallback: if door hinge only has mirrors / no actual door skin panel, clone stock door_Left / door_Right!
                        if (!flHasBody || !frHasBody)
                        {
                            try
                            {
                                var extAsset = GodConstant.Instance?.carParent?.extCustom;
                                car_carOrigin.ModelType targetModel = car_carOrigin.ModelType.null_type;
                                CarCatalog.TryGetModelType(a.ModelName, out targetModel);
                                if (!flHasBody && flT != null)
                                {
                                    flHasBody = TryAttachFallbackDoor(flT, true, targetModel, extAsset, custom.carPaint_cache) > 0;
                                    if (flHasBody) usedFallback = true;
                                }
                                if (!frHasBody && frT != null)
                                {
                                    frHasBody = TryAttachFallbackDoor(frT, false, targetModel, extAsset, custom.carPaint_cache) > 0;
                                    if (frHasBody) usedFallback = true;
                                }
                            }
                            catch { }
                        }

                        string verifyKey = $"{a.ModelName}:{flHasBody}:{frHasBody}:{usedFallback}";
                        if (_loggedDoorVerify.Add(verifyKey))
                            Session.Log?.LogInfo($"Ghost door verify ({a.ModelName}): FL_body={flHasBody} FR_body={frHasBody} (fallback={usedFallback})");
                    }
                }
            }
            catch (Exception e) { Session.Log?.LogWarning("ApplyRemovedParts: " + e.Message); }
        }

        private static bool HasDoorBodyPanel(Transform t)
        {
            if (t == null || t.gameObject == null) return false;
            try
            {
                var mrs = t.GetComponentsInChildren<MeshRenderer>(true);
                if (mrs == null) return false;
                for (int i = 0; i < mrs.Length; i++)
                {
                    var mr = mrs[i];
                    if (mr == null || mr.gameObject == null) continue;
                    string nm = (mr.gameObject.name ?? "").ToLowerInvariant();
                    if (nm.Contains("mirror") || nm.Contains("doorcard") || nm.Contains("int_") ||
                        nm.Contains("handle") || nm.Contains("bolt") || nm.Contains("flare"))
                        continue;

                    if (nm.Contains("door") || nm.Contains("panel") || nm.Contains("body"))
                        return true;

                    float mag = mr.bounds.size.magnitude;
                    if (mag < 0.01f)
                    {
                        var mf = mr.GetComponent<MeshFilter>();
                        if (mf != null && mf.sharedMesh != null)
                            mag = mf.sharedMesh.bounds.size.magnitude;
                    }
                    if (mag >= 0.45f) return true;
                }
            }
            catch { }
            return false;
        }

        private static int ForceShowDoorSubtree(Transform root)
        {
            if (root == null || root.gameObject == null) return 0;
            int activeMeshes = 0;
            try
            {
                root.gameObject.SetActive(true);
                var trs = root.GetComponentsInChildren<Transform>(true);
                if (trs != null)
                {
                    for (int i = 0; i < trs.Length; i++)
                    {
                        var t = trs[i];
                        if (t == null || t.gameObject == null) continue;
                        string nm = (t.gameObject.name ?? "").ToLowerInvariant();
                        // Keep removed interior doorcards hidden while ensuring outer door skin is visible!
                        if (nm.Contains("doorcard") || nm.Contains("int_")) continue;
                        t.gameObject.SetActive(true);
                        var mr = t.GetComponent<MeshRenderer>();
                        if (mr != null)
                        {
                            mr.enabled = true;
                            if (t.gameObject.activeInHierarchy) activeMeshes++;
                        }
                    }
                }
            }
            catch { }
            return activeMeshes;
        }

        private static int TryAttachFallbackDoor(
            Transform hingeTarget, bool isLeft, car_carOrigin.ModelType targetModel, GameObject extAsset, Material paintMat)
        {
            if (hingeTarget == null || extAsset == null) return 0;
            try
            {
                Transform srcSide = null;
                Transform modelFallback = null;
                Transform anyFallback = null;

                var parts = extAsset.GetComponentsInChildren<CarPart>(true);
                if (parts != null)
                {
                    for (int i = 0; i < parts.Length; i++)
                    {
                        var p = parts[i];
                        if (p == null || p.partType != CarPart.PartType.ext_door) continue;
                        Transform side = isLeft ? p.door_Left : p.door_Right;
                        if (side == null || !HasDoorBodyPanel(side)) continue;

                        if (p.partCarModelType == targetModel && p.carPart_getIndex() == 0)
                        {
                            srcSide = side;
                            break;
                        }
                        if (p.partCarModelType == targetModel && modelFallback == null)
                            modelFallback = side;
                        if (anyFallback == null)
                            anyFallback = side;
                    }
                }

                srcSide ??= modelFallback ?? anyFallback;
                if (srcSide == null) return 0;

                var clone = UnityEngine.Object.Instantiate(srcSide.gameObject, hingeTarget, false);
                clone.name = isLeft ? "NRP_FallbackDoor_FL" : "NRP_FallbackDoor_FR";
                clone.transform.localPosition = Vector3.zero;
                clone.transform.localRotation = Quaternion.identity;
                clone.transform.localScale = Vector3.one;
                if (paintMat != null)
                {
                    var mrs = clone.GetComponentsInChildren<MeshRenderer>(true);
                    if (mrs != null)
                    {
                        for (int i = 0; i < mrs.Length; i++)
                        {
                            var mr = mrs[i];
                            if (mr == null || mr.sharedMaterial == null) continue;
                            string mn = (mr.sharedMaterial.name ?? "").ToLowerInvariant();
                            string on = (mr.gameObject.name ?? "").ToLowerInvariant();
                            if ((mn.Contains("paint") || mn.Contains("body") || on.Contains("door")) &&
                                !mn.Contains("glass") && !mn.Contains("int") && !mn.Contains("trim"))
                            {
                                mr.sharedMaterial = paintMat;
                            }
                        }
                    }
                }
                return ForceShowDoorSubtree(clone.transform);
            }
            catch { return 0; }
        }

        // ---------------- Part Resolution & car_overwrite Builder ----------------

        private static CarPart FindPartInSingleAsset(
            GameObject assetRoot, CarPart.PartType targetType, int partIndex, byte chassisByte, car_carOrigin.ModelType targetModel)
        {
            if (assetRoot == null) return null;
            var targetChassis = (car_carOrigin.ChassisType)chassisByte;

            try
            {
                var parts = assetRoot.GetComponentsInChildren<CarPart>(true);
                if (parts != null)
                {
                    CarPart modelNullMatch = null;
                    CarPart chassisMatch = null;
                    CarPart looseMatch = null;
                    for (int i = 0; i < parts.Length; i++)
                    {
                        var p = parts[i];
                        if (p == null || p.partType != targetType) continue;
                        if (p.carPart_getIndex() != partIndex) continue;

                        bool chassisOk = chassisByte == 0 || p.chassisType == targetChassis;
                        if (p.partCarModelType == targetModel && chassisOk)
                            return p;
                        if (p.partCarModelType == car_carOrigin.ModelType.null_type && chassisOk)
                            modelNullMatch ??= p;
                        else if (chassisOk)
                            chassisMatch ??= p;
                        else
                            looseMatch ??= p;
                    }
                    if (modelNullMatch != null) return modelNullMatch;
                    if (chassisMatch != null) return chassisMatch;
                    if (looseMatch != null) return looseMatch;
                }
            }
            catch { }

            try
            {
                var cats = assetRoot.GetComponentsInChildren<customization_partCategory>(true);
                if (cats != null)
                {
                    for (int i = 0; i < cats.Length; i++)
                    {
                        var cat = cats[i];
                        if (cat == null || cat.partType != targetType || cat.partList == null) continue;
                        if (partIndex >= 0 && partIndex < cat.partList.Count)
                        {
                            var cand = cat.partList[partIndex];
                            if (cand != null) return cand;
                        }
                    }
                }
            }
            catch { }

            return null;
        }

        private static CarPart FindPartInAsset(
            GameObject assetRoot, SavePartSpec spec, bool allowWheelFrontFallback, car_carOrigin.ModelType targetModel)
        {
            if (assetRoot == null) return null;
            var targetType = (CarPart.PartType)spec.PartType;
            var hit = FindPartInSingleAsset(assetRoot, targetType, spec.PartIndex, spec.ChassisType, targetModel);
            if (hit != null) return hit;

            if (allowWheelFrontFallback)
            {
                if (targetType == CarPart.PartType.whl_rimRear)
                    return FindPartInSingleAsset(assetRoot, CarPart.PartType.whl_rimFront, spec.PartIndex, spec.ChassisType, targetModel);
                if (targetType == CarPart.PartType.whl_tireRear)
                    return FindPartInSingleAsset(assetRoot, CarPart.PartType.whl_tireFront, spec.PartIndex, spec.ChassisType, targetModel);
            }
            return null;
        }

        private static car_overwrite.CarPart_referenceElement FindStockRef(
            Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<car_overwrite.CarPart_referenceElement> stockRefs,
            CarPart.PartType pt)
        {
            if (stockRefs == null) return null;
            for (int i = 0; i < stockRefs.Length; i++)
            {
                var s = stockRefs[i];
                if (s != null && s.partType == pt) return s;
            }
            return null;
        }

        private static void AddPartRefsFromSpecs(
            List<SavePartSpec> specs,
            GameObject primaryAsset,
            GameObject secondaryAsset,
            Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<car_overwrite.CarPart_referenceElement> stockRefs,
            bool isWheels,
            car_carOrigin.ModelType targetModel,
            Il2CppSystem.Collections.Generic.List<car_overwrite.CarPart_referenceElement> outList,
            List<string> diagLog)
        {
            var addedTypes = new HashSet<byte>();
            foreach (var spec in specs)
            {
                try
                {
                    var specType = (CarPart.PartType)spec.PartType;
                    CarPart part = FindPartInAsset(primaryAsset, spec, isWheels, targetModel)
                                ?? FindPartInAsset(secondaryAsset, spec, isWheels, targetModel);

                    car_overwrite.CarPart_referenceElement elem = null;

                    if (part != null)
                    {
                        bool isNullName = string.Equals(part.partName.ToString(), "null_part", StringComparison.Ordinal);
                        bool preferStock = part.isFactoryStock ||
                                           (spec.PartIndex == 0 && isNullName) ||
                                           (specType == CarPart.PartType.ext_door && isNullName);
                        if (preferStock)
                            elem = FindStockRef(stockRefs, specType);
                        if (elem == null)
                            elem = CarParent.newCarPart_ref(part.partCarModelType, part.partName, part.partQuality, specType);
                        diagLog?.Add($"{spec.PartType}:{spec.PartIndex}->{part.partName}/{part.partQuality}/{part.partCarModelType}/stk={part.isFactoryStock}{(preferStock && elem != null ? "/PREF_STK" : "")}");
                    }
                    else if (stockRefs != null)
                    {
                        elem = FindStockRef(stockRefs, specType);
                        diagLog?.Add(elem != null
                            ? $"{spec.PartType}:{spec.PartIndex}->STOCK_FALLBACK(True)"
                            : $"{spec.PartType}:{spec.PartIndex}->MISS");
                    }
                    else
                    {
                        diagLog?.Add($"{spec.PartType}:{spec.PartIndex}->MISS");
                    }

                    if (elem != null)
                    {
                        outList.Add(elem);
                        addedTypes.Add(spec.PartType);
                    }
                }
                catch { }
            }

            if (isWheels && stockRefs != null)
            {
                for (int i = 0; i < stockRefs.Length; i++)
                {
                    var sr = stockRefs[i];
                    if (sr == null) continue;
                    byte spt = (byte)sr.partType;
                    if (!addedTypes.Contains(spt))
                    {
                        outList.Add(sr);
                        addedTypes.Add(spt);
                        diagLog?.Add($"autoFill:{sr.partType}");
                    }
                }
            }
        }

        public static car_overwrite BuildOverwriteFromLoadedAssets(
            GameObject hostGo, CarParent parent, car_carOrigin origin, car_carOrigin.ModelType mt, CarAppearance a, Texture2D liveryTex = null)
        {
            var ow = hostGo.AddComponent<car_overwrite>();
            // CRITICAL: ALWAYS use car_auction so CarParent NEVER randomizes missing slots like ai_car!
            ow.car_overwritetype = car_overwrite.car_overwriteType.car_auction;
            ow.carOrigin = origin;
            ow.frontEndType = a.FrontEndChassis != 0
                ? (car_carOrigin.ChassisType)a.FrontEndChassis
                : origin.chassisType;

            var fallbackPaint = new car_carOrigin.Car_Paint
            {
                main_colour = Color.white,
                pearl_colour = Color.white,
                paint_paintType = 0
            };
            ow.paint_package = new car_carOrigin.Car_PaintPackage
            {
                carPaint_main = a.MainPaint.Valid ? a.MainPaint.ToGamePaint() : fallbackPaint,
                carPaint_secondary = a.SecondPaint.Valid ? a.SecondPaint.ToGamePaint() : (a.MainPaint.Valid ? a.MainPaint.ToGamePaint() : fallbackPaint),
                rimPaint = a.RimFrontPaint.Valid ? a.RimFrontPaint.ToGamePaint() : fallbackPaint
            };
            ow.neon_exteriorColorInt = a.NeonExt;
            ow.neon_interiorColorInt = a.NeonInt;
            ow.car_interiorColorIndex = a.InteriorColorIndex;
            ow.exhaustExitLocation = (CarLocalCustom.Car_ExhaustExitLocation)a.ExhaustExitLocation;
            if (a.Plate.Valid) ow.car_numberPlate = a.Plate.ToGamePlate();
            if (liveryTex != null) ow.car_livery = liveryTex;

            // Exact engine base & induction type
            try
            {
                CarEngine matchedEng = null;
                if (origin.carOrigin_engines != null)
                {
                    for (int i = 0; i < origin.carOrigin_engines.Count; i++)
                    {
                        var eng = origin.carOrigin_engines[i];
                        if (eng != null && (byte)eng.engineType == a.EngineType) { matchedEng = eng; break; }
                    }
                    if (matchedEng == null && origin.carOrigin_engines.Count > 0)
                        matchedEng = origin.carOrigin_engines[0];
                }
                if (matchedEng != null)
                {
                    ow.eng_base = matchedEng;
                    ow.ai_engType = matchedEng.engineType;
                }
                ow.inductionType = (CarData.InductionType)a.InductionType;
            }
            catch { }

            if (a.HasSuspension)
            {
                try
                {
                    ow.racer_wheelSuspension = new CarLocalCustom.WheelSuspension
                    {
                        rideHeightLevel = a.RideHeightLevel,
                        rideHeightRake = a.RideHeightRake,
                        frontFitmentLevel = a.FrontFitmentLevel,
                        rearFitmentLevel = a.RearFitmentLevel,
                        frontRimSize = a.FrontRimSize,
                        rearRimSize = a.RearRimSize,
                        frontWheelThickness = a.FrontWheelThickness,
                        rearWheelThickness = a.RearWheelThickness,
                        frontTireProfile = a.FrontTireProfile,
                        rearTireProfile = a.RearTireProfile,
                        front_TireSidewallType = (CarLocalCustom.TireSidewallType)a.FrontTireSidewallType,
                        rear_TireSidewallType = (CarLocalCustom.TireSidewallType)a.RearTireSidewallType,
                        front_TireProfileIndex = a.FrontTireProfileIndex,
                        rear_TireProfileIndex = a.RearTireProfileIndex,
                        front_TireMeshIndex = a.FrontTireMeshIndex,
                        rear_TireMeshIndex = a.RearTireMeshIndex
                    };
                    ow.racer_camberFront = a.CamberFront;
                    ow.racer_camberRear = a.CamberRear;
                }
                catch { try { ow.racer_wheelSuspension = origin.stock_wheelSuspension; } catch { } }
            }
            else
            {
                try { ow.racer_wheelSuspension = origin.stock_wheelSuspension; } catch { }
            }

            var extDiag = new List<string>();
            var extRefs = new Il2CppSystem.Collections.Generic.List<car_overwrite.CarPart_referenceElement>();
            if (a.HasCompleteExtScan)
                AddPartRefsFromSpecs(a.ExtSaveParts, parent.extCustom, parent.extFrontCustom, origin.stockCarExterior_parts, false, mt, extRefs, extDiag);
            else if (origin.stockCarExterior_parts != null)
                for (int i = 0; i < origin.stockCarExterior_parts.Length; i++)
                    if (origin.stockCarExterior_parts[i] != null) extRefs.Add(origin.stockCarExterior_parts[i]);

            // Post-resolution guarantee: if ext_door/ext_doorR is expected, make sure getCarParts actually resolves it!
            bool expectsDoor = false;
            for (int i = 0; i < a.ExtSaveParts.Count; i++)
            {
                var pt = (CarPart.PartType)a.ExtSaveParts[i].PartType;
                if (pt == CarPart.PartType.ext_door || pt == CarPart.PartType.ext_doorR) { expectsDoor = true; break; }
            }
            if (expectsDoor)
            {
                try
                {
                    var resolvedExtParts = parent.getCarParts(extRefs, CarParent.ParentType._ext);
                    bool resolvedHasDoor = false;
                    if (resolvedExtParts != null)
                    {
                        for (int i = 0; i < resolvedExtParts.Count; i++)
                        {
                            var rp = resolvedExtParts[i];
                            if (rp != null && (rp.partType == CarPart.PartType.ext_door || rp.partType == CarPart.PartType.ext_doorR))
                            {
                                bool bothPanels = (rp.door_Left != null && HasDoorBodyPanel(rp.door_Left) &&
                                                   rp.door_Right != null && HasDoorBodyPanel(rp.door_Right)) ||
                                                  (rp.door_Left == null && rp.door_Right == null && HasDoorBodyPanel(rp.transform));
                                if (bothPanels)
                                {
                                    resolvedHasDoor = true;
                                    break;
                                }
                            }
                        }
                    }
                    if (!resolvedHasDoor)
                    {
                        var stockDoor = FindStockRef(origin.stockCarExterior_parts, CarPart.PartType.ext_door);
                        if (stockDoor != null)
                        {
                            for (int i = extRefs.Count - 1; i >= 0; i--)
                            {
                                var er = extRefs[i];
                                if (er != null && (er.partType == CarPart.PartType.ext_door || er.partType == CarPart.PartType.ext_doorR))
                                    extRefs.RemoveAt(i);
                            }
                            extRefs.Add(stockDoor);
                            Session.Log?.LogInfo($"Door ref fallback: replaced empty/unresolved ext_door with origin stockCarExterior_parts entry ({mt}).");
                        }
                    }
                }
                catch { }
            }

            ow.ext_parts = extRefs;
            ow.ai_ext_parts = extRefs;

            var whlDiag = new List<string>();
            var whlRefs = new Il2CppSystem.Collections.Generic.List<car_overwrite.CarPart_referenceElement>();
            if (a.HasCompleteWhlScan)
                AddPartRefsFromSpecs(a.WhlSaveParts, parent.whlCustom, parent.whlStockRims, origin.stockCarWheels_parts, true, mt, whlRefs, whlDiag);
            if (whlRefs.Count == 0 && origin.stockCarWheels_parts != null)
                for (int i = 0; i < origin.stockCarWheels_parts.Length; i++)
                    if (origin.stockCarWheels_parts[i] != null) whlRefs.Add(origin.stockCarWheels_parts[i]);
            ow.whl_parts = whlRefs;
            ow.ai_whl_parts = whlRefs;

            var intDiag = new List<string>();
            var intRefs = new Il2CppSystem.Collections.Generic.List<car_overwrite.CarPart_referenceElement>();
            if (a.HasCompleteIntScan)
                AddPartRefsFromSpecs(a.IntSaveParts, parent.intCustom, null, origin.stockCarInterior_parts, false, mt, intRefs, intDiag);
            else if (origin.stockCarInterior_parts != null)
                for (int i = 0; i < origin.stockCarInterior_parts.Length; i++)
                    if (origin.stockCarInterior_parts[i] != null) intRefs.Add(origin.stockCarInterior_parts[i]);
            ow.int_parts = intRefs;
            ow.ai_int_parts = intRefs;

            var engDiag = new List<string>();
            var engRefs = new Il2CppSystem.Collections.Generic.List<car_overwrite.CarPart_referenceElement>();
            if (a.HasCompleteEngScan)
                AddPartRefsFromSpecs(a.EngSaveParts, parent.engCustom, parent.performance_customParts, null, false, mt, engRefs, engDiag);
            ow.eng_parts = engRefs;
            ow.ai_engPart = engRefs;

            ow.han_parts = new Il2CppSystem.Collections.Generic.List<CarPart_key>();
            ow._modifiedParts = new Il2CppSystem.Collections.Generic.List<car_overwrite.carAuction_modifiedParts>();

            int verifiedExt = -1, verifiedWhl = -1;
            try { verifiedExt = parent.getCarParts(extRefs, CarParent.ParentType._ext)?.Count ?? 0; } catch { }
            try { verifiedWhl = parent.getCarParts(whlRefs, CarParent.ParentType._whl)?.Count ?? 0; } catch { }

            Session.Log?.LogInfo(
                $"BuildOverwrite v4 ({mt}): ext={extRefs.Count}/{a.ExtSaveParts.Count}(res={verifiedExt}) " +
                $"whl={whlRefs.Count}/{a.WhlSaveParts.Count}(res={verifiedWhl}) " +
                $"int={intRefs.Count}/{a.IntSaveParts.Count} eng={engRefs.Count}/{a.EngSaveParts.Count} " +
                $"sub={a.SubParts.Count} plate={a.Plate.Valid} liv={liveryTex != null}");
            if (extDiag.Count > 0) Session.Log?.LogInfo("  EXT: " + string.Join(", ", extDiag));
            if (whlDiag.Count > 0) Session.Log?.LogInfo("  WHL: " + string.Join(", ", whlDiag));
            return ow;
        }
    }
}
