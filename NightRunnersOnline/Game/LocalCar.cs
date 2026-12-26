using System;
using System.Collections.Generic;
using BepInEx.Logging;
using NightRunnersOnline.Core;
using NightRunnersOnline.Net;
using UnityEngine;

namespace NightRunnersOnline.Game
{
    /// <summary>Reads/writes the local player's car.</summary>
    public static class LocalCar
    {
        private static bool IsValidLocalCar(RCC_CarControllerV3 car, bool requireActive)
        {
            if (!Alive(car)) return false;
            try
            {
                var go = car.gameObject;
                if (go == null) return false;
                if (requireActive && !go.activeInHierarchy) return false;
                string nm = go.name ?? "";
                if (nm.StartsWith("NRP_", StringComparison.Ordinal)) return false;
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// Set while another player's car is being built: the game may briefly call that car "the player car",
        /// and nothing of it may be read or sent as ours.
        /// </summary>
        internal static RCC_CarControllerV3 BuildGuardCar;

        public static RCC_CarControllerV3 Car
        {
            get
            {
                if (BuildGuardCar != null && IsValidLocalCar(BuildGuardCar, requireActive: true)) return BuildGuardCar;
                try
                {
                    var god = GodConstant.Instance;
                    if (god != null && IsValidLocalCar(god.playerCar, requireActive: true))
                        return god.playerCar;
                }
                catch { }
                try
                {
                    var ds = DrivingScene;
                    if (Alive(ds) && IsValidLocalCar(ds.playerCar, requireActive: true))
                        return ds.playerCar;
                }
                catch { }
                try
                {
                    var mgr = RCC_SceneManager.Instance;
                    if (mgr != null && IsValidLocalCar(mgr.activePlayerVehicle, requireActive: false))
                        return mgr.activePlayerVehicle;
                }
                catch { }
                return null;
            }
        }

        public static bool Alive(Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase obj)
        {
            try
            {
                return obj != null && obj.Pointer != IntPtr.Zero && !obj.WasCollected;
            }
            catch { return false; }
        }

        public static bool IsDriving
        {
            get
            {
                var car = Car;
                if (!Alive(car)) return false;
                try { return car.gameObject != null && car.gameObject.activeInHierarchy; }
                catch { return false; }
            }
        }

        private static uint _stateSeq;
        private static drivingScene _cachedDriving;
        private static float _nextDrivingScan;
        private static Vector3 _lastStableWorldOrigin;
        private static Camera _cachedMainCam;
        private static float _nextCamScan;
        private static IntPtr _cachedCarPtr;
        private static CarLocalCustom _cachedLocalCustom;
        private static Light[] _cachedFrontSpotLights;
        private static string _cachedCarModelName;

        public static void ResetCaches()
        {
            _cachedDriving = null;
            _nextDrivingScan = 0f;
            _lastStableWorldOrigin = Vector3.zero;
            _cachedMainCam = null;
            _nextCamScan = 0f;
            _cachedCarPtr = IntPtr.Zero;
            _cachedLocalCustom = null;
            _cachedFrontSpotLights = null;
            _cachedCarModelName = null;
        }

        public static bool IsFloatingPointShifting
        {
            get
            {
                try
                {
                    var ds = DrivingScene;
                    return Alive(ds) && (ds.waitForFloatingPoint || ds.floatingPoint_waitForSetup);
                }
                catch { return false; }
            }
        }

        /// <summary>Cached Camera.main — Unity 2018.4 scans all scene tags on every Camera.main call!</summary>
        public static Camera MainCam
        {
            get
            {
                try
                {
                    if (Alive(_cachedMainCam) && _cachedMainCam.isActiveAndEnabled)
                        return _cachedMainCam;
                }
                catch { _cachedMainCam = null; }
                if (Time.realtimeSinceStartup < _nextCamScan) return null;
                _nextCamScan = Time.realtimeSinceStartup + 0.5f;
                try { _cachedMainCam = Camera.main; }
                catch { _cachedMainCam = null; }
                return _cachedMainCam;
            }
        }

        public static drivingScene DrivingScene
        {
            get
            {
                try
                {
                    var god = GodConstant.Instance;
                    var fpDs = god != null ? god.floatingPoint_drivingScene : null;
                    if (Alive(fpDs) && fpDs.isActiveAndEnabled)
                    {
                        _cachedDriving = fpDs;
                        return fpDs;
                    }
                }
                catch { }
                try
                {
                    if (Alive(_cachedDriving) && _cachedDriving.isActiveAndEnabled)
                        return _cachedDriving;
                }
                catch { _cachedDriving = null; }
                if (Time.realtimeSinceStartup < _nextDrivingScan) return null;
                _nextDrivingScan = Time.realtimeSinceStartup + 1.0f;
                try { _cachedDriving = UnityEngine.Object.FindObjectOfType<drivingScene>(); }
                catch { _cachedDriving = null; }
                return _cachedDriving;
            }
        }

        /// <summary>
        /// Current horizontal (X, Z) floating-point origin shift of the city map.
        /// Y is kept at 0 so remote cars never float in the air due to Y-offset mismatches!
        /// </summary>
        public static Vector3 WorldOrigin
        {
            get
            {
                try
                {
                    var ds = DrivingScene;
                    if (Alive(ds))
                    {
                        if (ds.waitForFloatingPoint || ds.floatingPoint_waitForSetup)
                            return _lastStableWorldOrigin;

                        if (ds.floatingPoint_parent != null)
                        {
                            var p = ds.floatingPoint_parent.position;
                            if (p.x * p.x + p.z * p.z > 0.01f)
                            {
                                _lastStableWorldOrigin = new Vector3(p.x, 0f, p.z);
                                return _lastStableWorldOrigin;
                            }
                        }
                        if (ds.roadColliders != null && ds.roadColliders.transform != null)
                        {
                            var p = ds.roadColliders.transform.position;
                            if (p.x * p.x + p.z * p.z > 0.01f)
                            {
                                _lastStableWorldOrigin = new Vector3(p.x, 0f, p.z);
                                return _lastStableWorldOrigin;
                            }
                        }
                        if (ds.floatingPoint_navMeshParent != null)
                        {
                            var p = ds.floatingPoint_navMeshParent.position;
                            if (p.x * p.x + p.z * p.z > 0.01f)
                            {
                                _lastStableWorldOrigin = new Vector3(p.x, 0f, p.z);
                                return _lastStableWorldOrigin;
                            }
                        }
                        // Active drivingScene with zeroed origin transforms means origin IS (0,0,0).
                        // Never fall back to GodConstant.floatingPoint_navMeshOffset (persists stale pre-garage offset!).
                        _lastStableWorldOrigin = Vector3.zero;
                        return Vector3.zero;
                    }
                    var god = GodConstant.Instance;
                    if (god != null)
                    {
                        var off = god.floatingPoint_navMeshOffset;
                        if (off.x * off.x + off.z * off.z > 0.01f)
                        {
                            _lastStableWorldOrigin = new Vector3(off.x, 0f, off.z);
                            return _lastStableWorldOrigin;
                        }
                    }
                }
                catch { }
                return _lastStableWorldOrigin;
            }
        }

        private static string FmtVec(Vector3 v) => $"({v.x:F1},{v.y:F1},{v.z:F1})";

        public static string DebugOriginSummary()
        {
            try
            {
                var ds = DrivingScene;
                string fpStr = (Alive(ds) && ds.floatingPoint_parent != null) ? FmtVec(ds.floatingPoint_parent.position) : "null";
                string rcStr = (Alive(ds) && ds.roadColliders != null && ds.roadColliders.transform != null) ? FmtVec(ds.roadColliders.transform.position) : "null";
                string godStr = GodConstant.Instance != null ? FmtVec(GodConstant.Instance.floatingPoint_navMeshOffset) : "null";
                return $"Origin={FmtVec(WorldOrigin)} (ds={(Alive(ds) ? "ok" : "null")} fp={fpStr} rc={rcStr} godOff={godStr})";
            }
            catch (Exception e) { return "Origin=err:" + e.Message; }
        }

        public static Vector3 ToNetworkPos(Vector3 localUnityPos) => localUnityPos - WorldOrigin;
        public static Vector3 ToLocalPos(Vector3 networkPos) => networkPos + WorldOrigin;

        private static void EnsureLocalCarCache(RCC_CarControllerV3 car)
        {
            if (car.Pointer == _cachedCarPtr && _cachedCarModelName != null) return;
            _cachedCarPtr = car.Pointer;
            _cachedLocalCustom = null;
            _cachedFrontSpotLights = Array.Empty<Light>();
            _cachedCarModelName = "";
            try
            {
                _cachedLocalCustom = car.GetComponent<CarLocalCustom>();
                if (_cachedLocalCustom != null && _cachedLocalCustom.carOrigin != null &&
                    _cachedLocalCustom.carOrigin.modelType != car_carOrigin.ModelType.null_type)
                {
                    _cachedCarModelName = _cachedLocalCustom.carOrigin.modelType.ToString();
                }
            }
            catch { }
            if (string.IsNullOrEmpty(_cachedCarModelName))
                _cachedCarModelName = CarCatalog.Resolve(car.gameObject.name) ?? car.gameObject.name;

            try
            {
                var lts = car.GetComponentsInChildren<Light>(true);
                if (lts != null && lts.Length > 0)
                {
                    var front = new List<Light>();
                    for (int i = 0; i < lts.Length; i++)
                    {
                        var lt = lts[i];
                        if (lt == null || lt.type != LightType.Spot) continue;
                        Vector3 lp = car.transform.InverseTransformPoint(lt.transform.position);
                        if (lp.z > 0.3f) front.Add(lt);
                    }
                    _cachedFrontSpotLights = front.ToArray();
                }
            }
            catch { }
        }

        public static PlayerState ReadState()
        {
            var st = new PlayerState { Seq = ++_stateSeq };
            var car = Car;
            if (!Alive(car)) return st;
            try
            {
                EnsureLocalCarCache(car);
                var rb = car.rigid;
                var tr = car.transform;
                st.Position = ToNetworkPos(tr.position);
                st.Rotation = tr.rotation;
                if (rb != null)
                {
                    st.Velocity = rb.velocity;
                    st.AngularVelocity = rb.angularVelocity;
                }
                st.Steer = car.steerInput;
                st.Gas = car.gasInput;
                st.Brake = car.brakeInput;
                st.Gear = (byte)Mathf.Clamp(car.currentGear, 0, 255);
                st.Rpm = car.engineRPM;
                float speed = rb != null ? rb.velocity.magnitude : 0f;
                if (car.handbrakeInput > 0.1f) st.Flags |= CarFlags.Handbrake;
                bool wheelSpin = car.driftingNow
                              || (car.handbrakeInput > 0.1f && speed > 2f)
                              || (car.gasInput > 0.65f && car.brakeInput > 0.25f)
                              || (car.gasInput > 0.7f && car.engineRPM > 4200f && speed < 10f);
                if (wheelSpin) st.Flags |= CarFlags.Drift;
                bool lightsOn = car.lowBeamHeadLightsOn || car.highBeamHeadLightsOn;
                if (!lightsOn && _cachedFrontSpotLights != null)
                {
                    for (int i = 0; i < _cachedFrontSpotLights.Length; i++)
                    {
                        var lt = _cachedFrontSpotLights[i];
                        if (lt != null && lt.enabled && lt.gameObject.activeInHierarchy)
                        {
                            lightsOn = true;
                            break;
                        }
                    }
                }
                if (lightsOn) st.Flags |= CarFlags.Lights;
                if (SecretBoost.IsActive) st.Flags |= CarFlags.BoostFlame;
                st.CarName = _cachedCarModelName;
            }
            catch { }
            return st;
        }
    }

    public class GhostCar
    {
        public string Guid;
        public string Name;
        public GameObject Root;
        public Transform FrontLeft;
        public Transform FrontRight;
        public Transform RearLeft;
        public Transform RearRight;
        public Vector3 TargetPosition;
        public Quaternion TargetRotation = Quaternion.identity;
        public Vector3 Velocity;
        public Vector3 SmoothVelocity;
        public float TargetSteer;
        public float SmoothSteer;
        public float WheelSpin;
        public uint LastSeq;
        public bool HasSeq;
        public double LastPacket;
        public float Blend;
        public TextMesh Plate;
        public MeshRenderer PlateRenderer;
        public string Source;
        public string FailedSource;
        public string PartsHash;
        public string FullAppearanceHash;
        public uint SaveHash;
        public WheelPose AppliedWheelPose;
        public readonly float[] WheelCamber = new float[4];
        public readonly Transform[] WheelPivot = new Transform[4]; // steers and tilts (carries the brake caliper); the wheel inside it only spins
        public CarLocalCustom CachedCustom;
        public bool HingesActive;
        public bool LastAppliedFlash;
        public BoxCollider BodyCollider;
        public float CollisionGraceUntil;
        public bool LightsOn;
        public bool AppliedLightsOn;
        public bool LightsInitialized;
        public bool Braking;
        public readonly List<Light> HeadLights = new();
        public readonly List<GameObject> HeadLightMeshes = new();
        public readonly List<GameObject> BrakeLightMeshes = new();
        public Transform HeadlightJoint;
        public Vector3 HeadlightClosedRot;
        public Vector3 HeadlightOpenRot;
        public bool HasPopUps;
        public float PopUpBlend;
        public bool Drifting;
        public float GasInput;
        public ParticleSystem SmokeRL;
        public ParticleSystem SmokeRR;
        public Vector3 RenderNetPos;
        public Quaternion RenderRot = Quaternion.identity;
        public bool RenderInit;
        public float TargetRpm = 900f;
        public float SmoothRpm = 900f;
        public bool Reversing;
        public RealisticEngineSound EngineSound;
        public AudioSource SkidAudio;
        public ParticleSystem ExhaustSmoke;
        public bool BoostFlaming;
        public ParticleSystem BoostFlame;
        public struct StateSnap
        {
            public double Time;
            public Vector3 Pos;
            public Quaternion Rot;
            public Vector3 Vel;
        }
        public readonly List<StateSnap> Snapshots = new(16);
        public float InterpDelay = 0.085f;
        public float AvgPktInterval = 0.025f;
        public float AvgJitter = 0.008f;
        public Vector3 PendingWarpPos;
        public int PendingWarpCount;
        public double PendingWarpTime;
        public Transform PlateTransform;
        public AudioSource[] EngineAudioSources;
        public bool LastEngineAudible;
        public AudioSource HornAudio;
        public bool LastHornState;
        public Light SignalLeft;
        public Light SignalRight;
        public GameObject SirenGo;
        public Light SirenRed;
        public Light SirenBlue;
        public Vector3 ExhaustLocalPos = new Vector3(-0.46f, 0.24f, -2.20f);
        public readonly List<Vector3> ExhaustTipsLocal = new();
        public readonly List<ParticleSystem> BoostFlames = new();
    }
}





