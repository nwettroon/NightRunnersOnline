using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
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

    /// <summary>Captures, serializes, and applies real 1:1 car paint, neon, body kits, wheels, removed parts, and full stance.</summary>
    public class CarAppearance
    {
        public string ModelName = "";
        public byte FrontEndChassis;
        public PaintSpec MainPaint;
        public PaintSpec SecondPaint;
        public PaintSpec RimFrontPaint;
        public PaintSpec RimRearPaint;
        public int NeonExt;

        public bool HasCompleteExtScan;
        public bool HasCompleteWhlScan;
        public readonly List<SavePartSpec> ExtSaveParts = new();
        public readonly List<SavePartSpec> WhlSaveParts = new();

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

        private static bool _loggedEs3Keys;
        private static bool _loggedEs3WheelKey;

        public string PartsHash()
        {
            var sb = new StringBuilder();
            sb.Append(ModelName).Append('|').Append(FrontEndChassis)
              .Append('|').Append(HasCompleteExtScan ? '1' : '0')
              .Append(HasCompleteWhlScan ? '1' : '0').Append('|');
            foreach (var p in ExtSaveParts)
                sb.Append(p.PartType).Append(':').Append(p.PartIndex).Append(':').Append(p.ChassisType).Append(',');
            sb.Append('|');
            foreach (var p in WhlSaveParts)
                sb.Append(p.PartType).Append(':').Append(p.PartIndex).Append(':').Append(p.ChassisType).Append(',');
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
            return $"{PartsHash()}#{MainPaint.ShortKey()}#{SecondPaint.ShortKey()}#{RimFrontPaint.ShortKey()}#{RimRearPaint.ShortKey()}#{NeonExt}";
        }

        public byte[] Serialize()
        {
            using var ms = new MemoryStream(512);
            using (var w = new BinaryWriter(ms))
            {
                w.Write((byte)3); // format version 3 (full 16-field WheelSuspension)
                w.Write(ModelName ?? "");
                w.Write(FrontEndChassis);
                MainPaint.Write(w);
                SecondPaint.Write(w);
                RimFrontPaint.Write(w);
                RimRearPaint.Write(w);
                w.Write(NeonExt);

                w.Write(HasCompleteExtScan);
                byte extCount = (byte)Math.Min(ExtSaveParts.Count, 48);
                w.Write(extCount);
                for (int i = 0; i < extCount; i++)
                {
                    w.Write(ExtSaveParts[i].PartType);
                    w.Write(ExtSaveParts[i].PartIndex);
                    w.Write(ExtSaveParts[i].ChassisType);
                }

                w.Write(HasCompleteWhlScan);
                byte whlCount = (byte)Math.Min(WhlSaveParts.Count, 24);
                w.Write(whlCount);
                for (int i = 0; i < whlCount; i++)
                {
                    w.Write(WhlSaveParts[i].PartType);
                    w.Write(WhlSaveParts[i].PartIndex);
                    w.Write(WhlSaveParts[i].ChassisType);
                }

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
                if (ver != 3) return null;

                var a = new CarAppearance
                {
                    ModelName = r.ReadString(),
                    FrontEndChassis = r.ReadByte(),
                    MainPaint = PaintSpec.Read(r),
                    SecondPaint = PaintSpec.Read(r),
                    RimFrontPaint = PaintSpec.Read(r),
                    RimRearPaint = PaintSpec.Read(r),
                    NeonExt = r.ReadInt32(),
                    HasCompleteExtScan = r.ReadBoolean()
                };

                int extCount = r.ReadByte();
                for (int i = 0; i < extCount; i++)
                {
                    a.ExtSaveParts.Add(new SavePartSpec
                    {
                        PartType = r.ReadByte(),
                        PartIndex = r.ReadInt32(),
                        ChassisType = r.ReadByte()
                    });
                }

                a.HasCompleteWhlScan = r.ReadBoolean();
                int whlCount = r.ReadByte();
                for (int i = 0; i < whlCount; i++)
                {
                    a.WhlSaveParts.Add(new SavePartSpec
                    {
                        PartType = r.ReadByte(),
                        PartIndex = r.ReadInt32(),
                        ChassisType = r.ReadByte()
                    });
                }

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
                catch (Exception e)
                {
                    if (!_loggedEs3Keys)
                        Session.Log?.LogDebug($"ES3 load attempt '{key}' failed: {e.Message}");
                }
            }
            return null;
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
                try
                {
                    if (ES3.KeyExists(key)) return ES3.Load<float>(key);
                }
                catch { }
            }
            return fallback;
        }

        private static void LogEs3KeyDiagnostics(int saveId)
        {
            if (_loggedEs3Keys) return;
            _loggedEs3Keys = true;
            try
            {
                var keys = ES3.GetKeys();
                if (keys == null) return;
                string sid = saveId.ToString();
                var hits = new List<string>();
                for (int i = 0; i < keys.Length && hits.Count < 40; i++)
                {
                    string k = keys[i];
                    if (string.IsNullOrEmpty(k)) continue;
                    if (k.Contains("exterior", StringComparison.OrdinalIgnoreCase)
                        || k.Contains("wheel", StringComparison.OrdinalIgnoreCase)
                        || k.Contains("Parts", StringComparison.OrdinalIgnoreCase)
                        || k.Contains("camber", StringComparison.OrdinalIgnoreCase)
                        || (sid.Length > 0 && k.Contains(sid)))
                    {
                        hits.Add(k);
                    }
                }
                Session.Log?.LogInfo($"ES3 key scan (saveId={saveId}, total={keys.Length}): " + string.Join(", ", hits));
            }
            catch (Exception e)
            {
                Session.Log?.LogWarning("ES3.GetKeys diagnostic failed: " + e.Message);
            }
        }

        public static CarAppearance ReadFromLocal()
        {
            var car = LocalCar.Car;
            if (!LocalCar.Alive(car)) return null;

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
                }

                if (string.IsNullOrEmpty(a.ModelName))
                    a.ModelName = CarCatalog.Resolve(car.gameObject.name) ?? car.gameObject.name;

                var god = GodConstant.Instance;
                int saveId = god != null ? god.player_currentDrivingCarSaveID : -1;

                if (saveId >= 0)
                {
                    a.CamberFront = TryLoadEs3Float(saveId, "camberFront", 0f);
                    a.CamberRear = TryLoadEs3Float(saveId, "camberRear", 0f);

                    var extList = TryLoadEs3PartList(saveId, "exteriorParts", out string extKey);
                    bool extFromEs3 = extList != null;
                    if (extList == null && god?.carParent?.exteriorParts != null)
                        extList = god.carParent.exteriorParts;

                    if (extList != null)
                    {
                        var seenExt = new HashSet<byte>();
                        for (int i = 0; i < extList.Count; i++)
                        {
                            var elem = extList[i];
                            if (elem == null || elem.partType == CarPart.PartType.null_part || elem.partIndex < 0) continue;
                            byte pt = (byte)elem.partType;
                            if (!seenExt.Add(pt)) continue;
                            a.ExtSaveParts.Add(new SavePartSpec
                            {
                                PartType = pt,
                                PartIndex = elem.partIndex,
                                ChassisType = (byte)elem.chassisType
                            });
                        }
                        a.HasCompleteExtScan = extFromEs3 || a.ExtSaveParts.Count >= 4;
                        if (!_loggedEs3Keys && extFromEs3)
                        {
                            Session.Log?.LogInfo($"ES3 exteriorParts matched '{extKey}' count={a.ExtSaveParts.Count}");
                            _loggedEs3Keys = true;
                        }
                    }

                    var whlList = TryLoadEs3PartList(saveId, "wheelParts", out string whlKey);
                    bool whlFromEs3 = whlList != null;
                    if (whlList != null)
                    {
                        var seenWhl = new HashSet<byte>();
                        for (int i = 0; i < whlList.Count; i++)
                        {
                            var elem = whlList[i];
                            if (elem == null || elem.partType == CarPart.PartType.null_part || elem.partIndex < 0) continue;
                            byte pt = (byte)elem.partType;
                            if (!seenWhl.Add(pt)) continue;
                            a.WhlSaveParts.Add(new SavePartSpec
                            {
                                PartType = pt,
                                PartIndex = elem.partIndex,
                                ChassisType = (byte)elem.chassisType
                            });
                        }
                        a.HasCompleteWhlScan = whlFromEs3 || a.WhlSaveParts.Count > 0;
                        if (whlFromEs3 && !_loggedEs3WheelKey)
                        {
                            _loggedEs3WheelKey = true;
                            Session.Log?.LogInfo($"ES3 wheelParts matched '{whlKey}' count={a.WhlSaveParts.Count}");
                        }
                    }

                    if (!extFromEs3 || !whlFromEs3)
                        LogEs3KeyDiagnostics(saveId);
                }
            }
            catch (Exception e) { Session.Log?.LogWarning("ReadFromLocal appearance: " + e.Message); }

            return a;
        }

        private static bool IsExteriorPart(CarPart.PartType pt)
            => pt >= CarPart.PartType.ext_headlights && pt <= CarPart.PartType.ext_doorR;

        public static void ApplyPaintAndNeon(GameObject carGo, CarAppearance a)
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

                try
                {
                    custom.car_neonExtColorInt = a.NeonExt;
                    custom.car_updateNeonColor(true, a.NeonExt, 0);
                }
                catch { }

                ApplyRemovedParts(carGo, a);
            }
            catch (Exception e) { Session.Log?.LogWarning("ApplyPaintAndNeon: " + e.Message); }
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

                var renderers = carGo.GetComponentsInChildren<Renderer>(true);
                if (renderers != null)
                {
                    for (int i = 0; i < renderers.Length; i++)
                    {
                        var r = renderers[i];
                        if (r == null) continue;
                        var mats = r.sharedMaterials;
                        if (mats == null) continue;
                        bool changed = false;
                        for (int m = 0; m < mats.Length; m++)
                        {
                            if (mats[m] != null && mats[m].Pointer == original.Pointer)
                            {
                                mats[m] = clone;
                                changed = true;
                            }
                        }
                        if (changed) r.sharedMaterials = mats;
                    }
                }
                return clone;
            }
            catch { return null; }
        }

        /// <summary>
        /// Hides exterior parts NOT in the authoritative equipped list.
        /// Keeps ext_doorR whenever ext_door is equipped (ES3 only stores ext_door for both doors!).
        /// </summary>
        public static void ApplyRemovedParts(GameObject carGo, CarAppearance a)
        {
            if (carGo == null || a == null || !a.HasCompleteExtScan) return;
            try
            {
                var equippedExt = new HashSet<byte>();
                foreach (var spec in a.ExtSaveParts) equippedExt.Add(spec.PartType);

                // ES3 only saves ext_door (15) which controls BOTH doors; never deactivate ext_doorR (16)!
                if (equippedExt.Contains((byte)CarPart.PartType.ext_door))
                    equippedExt.Add((byte)CarPart.PartType.ext_doorR);

                var parts = carGo.GetComponentsInChildren<CarPart>(true);
                if (parts == null) return;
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
            catch (Exception e) { Session.Log?.LogWarning("ApplyRemovedParts: " + e.Message); }
        }

        private static CarPart FindPartInSingleAsset(GameObject assetRoot, CarPart.PartType targetType, int partIndex, byte chassisByte)
        {
            if (assetRoot == null) return null;
            var targetChassis = (car_carOrigin.ChassisType)chassisByte;

            // 1. Exact CarPart.carPart_getIndex() scan (matches ES3 CarPart_SaveElement.partIndex directly!)
            try
            {
                var parts = assetRoot.GetComponentsInChildren<CarPart>(true);
                if (parts != null)
                {
                    CarPart looseMatch = null;
                    for (int i = 0; i < parts.Length; i++)
                    {
                        var p = parts[i];
                        if (p == null || p.partType != targetType) continue;
                        if (p.carPart_getIndex() == partIndex)
                        {
                            if (chassisByte == 0 || p.chassisType == targetChassis) return p;
                            looseMatch ??= p;
                        }
                    }
                    if (looseMatch != null) return looseMatch;
                }
            }
            catch { }

            // 2. Fallback: customization_partCategory list indexing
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

        private static CarPart FindPartInAsset(GameObject assetRoot, SavePartSpec spec, bool allowWheelFrontFallback)
        {
            if (assetRoot == null) return null;
            var targetType = (CarPart.PartType)spec.PartType;
            var hit = FindPartInSingleAsset(assetRoot, targetType, spec.PartIndex, spec.ChassisType);
            if (hit != null) return hit;

            // Rear rims/tires share the front rim/tire catalog in NIGHT-RUNNERS!
            if (allowWheelFrontFallback)
            {
                if (targetType == CarPart.PartType.whl_rimRear)
                    return FindPartInSingleAsset(assetRoot, CarPart.PartType.whl_rimFront, spec.PartIndex, spec.ChassisType);
                if (targetType == CarPart.PartType.whl_tireRear)
                    return FindPartInSingleAsset(assetRoot, CarPart.PartType.whl_tireFront, spec.PartIndex, spec.ChassisType);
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
            Il2CppSystem.Collections.Generic.List<car_overwrite.CarPart_referenceElement> outList,
            List<string> diagLog)
        {
            var addedTypes = new HashSet<byte>();
            foreach (var spec in specs)
            {
                try
                {
                    var specType = (CarPart.PartType)spec.PartType;
                    CarPart part = FindPartInAsset(primaryAsset, spec, isWheels)
                                ?? FindPartInAsset(secondaryAsset, spec, isWheels);

                    car_overwrite.CarPart_referenceElement elem = null;

                    if (part != null)
                    {
                        if (part.isFactoryStock)
                        {
                            // Prefer the exact game-authored stock CarPart_referenceElement!
                            elem = FindStockRef(stockRefs, specType);
                        }
                        if (elem == null)
                        {
                            // Keep part.partCarModelType VERBATIM (never overwrite null_type with mt —
                            // shared stock parts like hood & doors have ModelType.null_type!)
                            elem = CarParent.newCarPart_ref(part.partCarModelType, part.partName, part.partQuality, specType);
                        }
                        diagLog?.Add($"{spec.PartType}:{spec.PartIndex}->{part.partName}/{part.partQuality}/{part.partCarModelType}/stk={part.isFactoryStock}");
                    }
                    else if (isWheels)
                    {
                        // Never spawn a car missing rims/tires — fall back to stock wheel ref
                        elem = FindStockRef(stockRefs, specType);
                        diagLog?.Add($"{spec.PartType}:{spec.PartIndex}->STOCK_FALLBACK({elem != null})");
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

            // Guarantee all stock wheel slots exist if ES3 wheel list omitted any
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

        /// <summary>
        /// Builds a non-random car_overwrite (car_auction mode) from loaded CarParent customization assets
        /// so ShopCarSpawn creates the player's EXACT body kit, front-end swap, rims, tires, paint, neon, and stance.
        /// </summary>
        public static car_overwrite BuildOverwriteFromLoadedAssets(
            GameObject hostGo, CarParent parent, car_carOrigin origin, car_carOrigin.ModelType mt, CarAppearance a)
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
            ow.neon_interiorColorInt = 0;

            try
            {
                if (origin.carOrigin_engines != null && origin.carOrigin_engines.Count > 0)
                    ow.eng_base = origin.carOrigin_engines[0];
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
                catch
                {
                    try { ow.racer_wheelSuspension = origin.stock_wheelSuspension; } catch { }
                }
            }
            else
            {
                try { ow.racer_wheelSuspension = origin.stock_wheelSuspension; } catch { }
            }

            var extDiag = new List<string>();
            var extRefs = new Il2CppSystem.Collections.Generic.List<car_overwrite.CarPart_referenceElement>();
            if (a.HasCompleteExtScan)
            {
                AddPartRefsFromSpecs(a.ExtSaveParts, parent.extCustom, parent.extFrontCustom, origin.stockCarExterior_parts, false, extRefs, extDiag);
            }
            else if (origin.stockCarExterior_parts != null)
            {
                for (int i = 0; i < origin.stockCarExterior_parts.Length; i++)
                    if (origin.stockCarExterior_parts[i] != null) extRefs.Add(origin.stockCarExterior_parts[i]);
            }
            ow.ext_parts = extRefs;
            ow.ai_ext_parts = extRefs;

            var whlDiag = new List<string>();
            var whlRefs = new Il2CppSystem.Collections.Generic.List<car_overwrite.CarPart_referenceElement>();
            if (a.HasCompleteWhlScan)
            {
                AddPartRefsFromSpecs(a.WhlSaveParts, parent.whlCustom, parent.whlStockRims, origin.stockCarWheels_parts, true, whlRefs, whlDiag);
            }
            if (whlRefs.Count == 0 && origin.stockCarWheels_parts != null)
            {
                for (int i = 0; i < origin.stockCarWheels_parts.Length; i++)
                    if (origin.stockCarWheels_parts[i] != null) whlRefs.Add(origin.stockCarWheels_parts[i]);
            }
            ow.whl_parts = whlRefs;
            ow.ai_whl_parts = whlRefs;

            var emptyRefs = new Il2CppSystem.Collections.Generic.List<car_overwrite.CarPart_referenceElement>();
            ow.int_parts = emptyRefs;
            ow.ai_int_parts = emptyRefs;
            ow.eng_parts = emptyRefs;
            ow.ai_engPart = emptyRefs;
            ow.han_parts = new Il2CppSystem.Collections.Generic.List<CarPart_key>();
            ow._modifiedParts = new Il2CppSystem.Collections.Generic.List<car_overwrite.carAuction_modifiedParts>();

            // Read-only verification: how many parts does the game's own getCarParts resolve?
            int verifiedExt = -1;
            int verifiedWhl = -1;
            try
            {
                var vExt = parent.getCarParts(extRefs, CarParent.ParentType._ext);
                verifiedExt = vExt != null ? vExt.Count : 0;
            }
            catch { }
            try
            {
                var vWhl = parent.getCarParts(whlRefs, CarParent.ParentType._whl);
                verifiedWhl = vWhl != null ? vWhl.Count : 0;
            }
            catch { }

            Session.Log?.LogInfo($"BuildOverwrite ({mt}): extRefs={extRefs.Count}/{a.ExtSaveParts.Count} (resolved={verifiedExt}) whlRefs={whlRefs.Count}/{a.WhlSaveParts.Count} (resolved={verifiedWhl})");
            if (extDiag.Count > 0) Session.Log?.LogInfo("  EXT: " + string.Join(", ", extDiag));
            if (whlDiag.Count > 0) Session.Log?.LogInfo("  WHL: " + string.Join(", ", whlDiag));
            return ow;
        }
    }
}
