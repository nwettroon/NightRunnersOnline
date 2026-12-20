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
        public static RCC_CarControllerV3 Car
        {
            get
            {
                try
                {
                    var mgr = RCC_SceneManager.Instance;
                    if (mgr == null) return null;
                    var car = mgr.activePlayerVehicle;
                    return car;
                }
                catch { return null; }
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

        public static drivingScene DrivingScene
        {
            get
            {
                if (Alive(_cachedDriving)) return _cachedDriving;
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
                    if (LocalCar.Alive(ds))
                    {
                        if (ds.floatingPoint_parent != null)
                        {
                            var p = ds.floatingPoint_parent.position;
                            if (p.x * p.x + p.z * p.z > 0.01f)
                                return new Vector3(p.x, 0f, p.z);
                        }
                        if (ds.roadColliders != null && ds.roadColliders.transform != null)
                        {
                            var p = ds.roadColliders.transform.position;
                            if (p.x * p.x + p.z * p.z > 0.01f)
                                return new Vector3(p.x, 0f, p.z);
                        }
                    }
                    var god = GodConstant.Instance;
                    if (god != null)
                    {
                        var off = god.floatingPoint_navMeshOffset;
                        if (off.x * off.x + off.z * off.z > 0.01f)
                            return new Vector3(off.x, 0f, off.z);
                    }
                }
                catch { }
                return Vector3.zero;
            }
        }

        public static Vector3 ToNetworkPos(Vector3 localUnityPos) => localUnityPos - WorldOrigin;
        public static Vector3 ToLocalPos(Vector3 networkPos) => networkPos + WorldOrigin;

        public static PlayerState ReadState()
        {
            var st = new PlayerState { Seq = ++_stateSeq };
            var car = Car;
            if (!Alive(car)) return st;
            try
            {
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
                if (car.handbrakeInput > 0.1f) st.Flags |= CarFlags.Handbrake;
                if (car.driftingNow) st.Flags |= CarFlags.Drift;
                try
                {
                    bool lightsOn = car.lowBeamHeadLightsOn || car.highBeamHeadLightsOn;
                    var custom = car.GetComponent<CarLocalCustom>();
                    if (!lightsOn && custom != null)
                    {
                        try
                        {
                            if (custom.hingeHeadlight != null &&
                                (custom.hingeHeadlight.hinge_state == CarLocalCustom.Hinge_state.opening ||
                                 (custom.hingeHeadlight.hinge_state == CarLocalCustom.Hinge_state.finished && custom.car_hasPopUps)))
                            {
                                // Fall through to front Light check below as well
                            }
                        }
                        catch { }
                    }
                    if (!lightsOn)
                    {
                        var lts = car.GetComponentsInChildren<Light>(false);
                        if (lts != null)
                        {
                            for (int i = 0; i < lts.Length; i++)
                            {
                                var lt = lts[i];
                                if (lt == null || !lt.enabled || !lt.gameObject.activeInHierarchy) continue;
                                if (lt.type != LightType.Spot) continue;
                                Vector3 lp = car.transform.InverseTransformPoint(lt.transform.position);
                                if (lp.z > 0.3f) { lightsOn = true; break; }
                            }
                        }
                    }
                    if (lightsOn) st.Flags |= CarFlags.Lights;
                }
                catch
                {
                    if (car.lowBeamHeadLightsOn || car.highBeamHeadLightsOn) st.Flags |= CarFlags.Lights;
                }
                try
                {
                    var custom = car.GetComponent<CarLocalCustom>();
                    if (custom != null && custom.carOrigin != null &&
                        custom.carOrigin.modelType != car_carOrigin.ModelType.null_type)
                    {
                        st.CarName = custom.carOrigin.modelType.ToString();
                    }
                }
                catch { }
                if (string.IsNullOrEmpty(st.CarName))
                    st.CarName = CarCatalog.Resolve(car.gameObject.name) ?? car.gameObject.name;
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
    }
}





