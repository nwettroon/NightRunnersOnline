using System;
using System.Collections.Generic;
using System.IO;
using NightRunnersOnline.Core;
using NightRunnersOnline.Net;
using UnityEngine;

namespace NightRunnersOnline.Game
{
    public class RemoteCarExtras
    {
        public bool HoodOpen;
        public bool TrunkOpen;
        public bool DoorsOpen;
        public byte SignalState; // 0=off, 1=right, 2=left, 3=hazards
        public bool FlashHighBeam;
        public bool HornOn;
        public float BackfireUntil;
        public float HoodBlend;
        public float TrunkBlend;
        public float DoorBlend;
    }

    /// <summary>
    /// Synchronizes Car Meet & street interactions across players:
    /// - Car Meet No-Collision toggle
    /// - Animated Hood / Trunk / Doors hinges
    /// - Turn signals (Left / Right / Hazards) + High-beam flash
    /// - Procedural dual-tone JDM horn (3D spatial on remote cars!)
    /// - Natural off-throttle exhaust backfire flame bursts + pops
    /// - Teleport to Player
    /// </summary>
    public static class CarExtrasSync
    {
        public static bool CarMeetNoCollision;
        public static bool HoodOpen { get; private set; }
        public static bool TrunkOpen { get; private set; }
        public static bool DoorsOpen { get; private set; }
        public static byte LocalSignal { get; private set; } // 0=off, 1=right, 2=left, 3=hazards
        public static bool FlashingBeam { get; private set; }
        public static bool HornPressed { get; private set; }

        private static float _localHoodBlend;
        private static float _localTrunkBlend;
        private static float _localDoorBlend;
        private static bool _localHingesActive;
        private static CarLocalCustom _cachedLocalCustom;
        private static IntPtr _cachedLocalCarPtr;
        private static float _flashTimer;
        private static float _hornTimer;
        private static float _lastGas;
        private static float _nextBackfireAllowed;
        private static float _sendTimer;
        private static string _lastSentSig = "";

        private static AudioClip _hornClip;
        private static AudioSource _localHornSrc;
        private static IntPtr _localHornCarPtr;

        private static readonly Dictionary<string, RemoteCarExtras> _remote = new();

        public static RemoteCarExtras GetRemote(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return null;
            if (!_remote.TryGetValue(guid, out var ex))
            {
                ex = new RemoteCarExtras();
                _remote[guid] = ex;
            }
            return ex;
        }

        public static void ClearRemote() => _remote.Clear();

        public static void SetCarMeetNoCollision(bool enabled, bool broadcast = true)
        {
            CarMeetNoCollision = enabled;
            Session.Say(enabled ? "Car Meet Mode: No Collision ON" : "Car Meet Mode: Collision ON", 3f);
            ModConfig.Save();
            if (broadcast && Session.IsLocalLeader && Session.InSession)
                BroadcastRoomSettings();
        }

        public static void BroadcastRoomSettings()
        {
            if (!Session.InSession || !Session.IsLocalLeader) return;
            Transport.SendFeature(FeatureOp.RoomSettings, w =>
            {
                w.Write(TrafficSync.TrafficEnabled);
                w.Write(CarMeetNoCollision);
            }, reliable: true);
        }

        public static void OnRoomSettings(string fromGuid, byte[] payload)
        {
            if (fromGuid != Session.LeaderGuid || payload == null || payload.Length < 2) return;
            using var ms = new MemoryStream(payload);
            using var r = new BinaryReader(ms);
            bool traffic = r.ReadBoolean();
            bool noCol = r.ReadBoolean();
            if (TrafficSync.TrafficEnabled != traffic)
                TrafficSync.SetTrafficEnabled(traffic, notify: true);
            if (CarMeetNoCollision != noCol)
            {
                CarMeetNoCollision = noCol;
                Session.Say(noCol ? "Leader enabled Car Meet Mode (No Collision)" : "Leader re-enabled car collisions", 3.5f);
            }
        }

        public static void ToggleHood() { HoodOpen = !HoodOpen; SendNow(); }
        public static void ToggleTrunk() { TrunkOpen = !TrunkOpen; SendNow(); }
        public static void ToggleDoors() { DoorsOpen = !DoorsOpen; SendNow(); }

        public static void SetSignal(byte state)
        {
            LocalSignal = (LocalSignal == state) ? (byte)0 : state;
            try
            {
                var car = LocalCar.Car;
                if (LocalCar.Alive(car))
                    car.indicatorsOn = (RCC_CarControllerV3.IndicatorsOn)LocalSignal;
            }
            catch { }
            SendNow();
        }

        public static void TriggerHighBeamFlash()
        {
            _flashTimer = 0.35f;
            FlashingBeam = true;
            SendNow();
        }

        public static void TriggerHorn()
        {
            _hornTimer = 0.45f;
            HornPressed = true;
            PlayLocalHorn();
            SendNow();
        }

        public static void TeleportToPlayer(string guid)
        {
            var car = LocalCar.Car;
            if (!LocalCar.IsDriving || !LocalCar.Alive(car))
            {
                Session.Fail("Enter your car first.");
                return;
            }

            bool found = false;
            Vector3 targetPos = Vector3.zero;
            Quaternion targetRot = Quaternion.identity;

            var ghosts = Bootstrap.Ghosts;
            if (ghosts?.All != null)
            {
                foreach (var g in ghosts.All)
                {
                    if (g != null && g.Guid == guid && LocalCar.Alive(g.Root))
                    {
                        targetPos = g.Root.transform.position;
                        targetRot = g.Root.transform.rotation;
                        found = true;
                        break;
                    }
                }
            }
            if (!found && Session.States.TryGetValue(guid, out var st) && st != null)
            {
                targetPos = LocalCar.ToLocalPos(st.Position);
                targetRot = st.Rotation;
                found = true;
            }
            if (!found)
            {
                Session.Fail("Player location unavailable yet.");
                return;
            }

            Vector3 fwd = targetRot * Vector3.forward;
            fwd.y = 0f;
            if (fwd.sqrMagnitude < 0.01f) fwd = Vector3.forward;
            else fwd.Normalize();
            Vector3 right = Vector3.Cross(Vector3.up, fwd).normalized;
            Vector3 dest = targetPos + right * 3.8f;

            try
            {
                RaceManager.ForceLoadCityRoadCollidersNear(dest);
                var hits = Physics.RaycastAll(dest + Vector3.up * 12f, Vector3.down, 28f, ~0, QueryTriggerInteraction.Ignore);
                float best = float.MaxValue;
                if (hits != null)
                {
                    for (int i = 0; i < hits.Length; i++)
                    {
                        var col = hits[i].collider;
                        if (col == null || col.isTrigger) continue;
                        if (col.transform == car.transform || col.transform.IsChildOf(car.transform)) continue;
                        if (hits[i].distance < best) { best = hits[i].distance; dest.y = hits[i].point.y + 0.45f; }
                    }
                }
                if (best == float.MaxValue) dest.y = targetPos.y + 0.6f;

                car.transform.position = dest;
                car.transform.rotation = Quaternion.LookRotation(fwd, Vector3.up);
                var rb = car.rigid;
                if (rb != null)
                {
                    rb.velocity = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                }
                Physics.SyncTransforms();
                Bootstrap.Ghosts?.GrantCollisionGrace(3.0f);
                string pname = Session.Players.TryGetValue(guid, out var pi) ? pi.Name : "player";
                Session.Say($"Teleported to {pname}!", 3f);
            }
            catch (Exception e) { Session.Log?.LogWarning("TeleportToPlayer: " + e.Message); }
        }

        public static AudioClip EnsureHornClip()
        {
            if (_hornClip != null && LocalCar.Alive(_hornClip)) return _hornClip;
            const int sr = 22050;
            const int len = (int)(sr * 0.45f);
            var data = new float[len];
            for (int i = 0; i < len; i++)
            {
                float t = i / (float)sr;
                float env = t < 0.02f ? t / 0.02f : (t > 0.38f ? (0.45f - t) / 0.07f : 1f);
                // Classic JDM dual-tone horn (420 Hz + 520 Hz)
                float s = Mathf.Sin(2f * Mathf.PI * 420f * t) * 0.5f + Mathf.Sin(2f * Mathf.PI * 520f * t) * 0.5f;
                data[i] = Mathf.Clamp(s * env * 0.45f, -1f, 1f);
            }
            _hornClip = AudioClip.Create("NRP_Horn", len, 1, sr, false);
            _hornClip.SetData(data, 0);
            UnityEngine.Object.DontDestroyOnLoad(_hornClip);
            return _hornClip;
        }

        private static void PlayLocalHorn()
        {
            var car = LocalCar.Car;
            if (!LocalCar.Alive(car)) return;
            try
            {
                if (!LocalCar.Alive(_localHornSrc) || _localHornCarPtr != car.Pointer)
                {
                    _localHornCarPtr = car.Pointer;
                    var go = new GameObject("NRP_LocalHorn");
                    go.transform.SetParent(car.transform, false);
                    _localHornSrc = go.AddComponent<AudioSource>();
                    _localHornSrc.spatialBlend = 0.2f;
                    _localHornSrc.playOnAwake = false;
                }
                _localHornSrc.PlayOneShot(EnsureHornClip(), 0.7f);
            }
            catch { }
        }

        public static void OnPacket(string fromGuid, byte[] payload)
        {
            if (payload == null || payload.Length < 2) return;
            using var ms = new MemoryStream(payload);
            using var r = new BinaryReader(ms);
            byte bits = r.ReadByte();
            byte sig = r.ReadByte();
            var ex = GetRemote(fromGuid);
            if (ex == null) return;
            ex.HoodOpen = (bits & 1) != 0;
            ex.TrunkOpen = (bits & 2) != 0;
            ex.DoorsOpen = (bits & 4) != 0;
            ex.FlashHighBeam = (bits & 8) != 0;
            ex.HornOn = (bits & 16) != 0;
            bool backfire = (bits & 32) != 0;
            if (backfire) ex.BackfireUntil = Time.realtimeSinceStartup + 0.24f;
            ex.SignalState = sig;
        }

        private static void SendNow(bool backfirePulse = false)
        {
            if (!Session.InSession || Session.Players.Count <= 1) return;
            byte bits = 0;
            if (HoodOpen) bits |= 1;
            if (TrunkOpen) bits |= 2;
            if (DoorsOpen) bits |= 4;
            if (FlashingBeam) bits |= 8;
            if (HornPressed) bits |= 16;
            if (backfirePulse) bits |= 32;
            Transport.SendFeature(FeatureOp.CarInteract, w =>
            {
                w.Write(bits);
                w.Write(LocalSignal);
            }, reliable: !backfirePulse);
        }

        public static void Update()
        {
            float dt = Time.deltaTime;
            float now = Time.realtimeSinceStartup;

            if (_flashTimer > 0f)
            {
                _flashTimer -= Time.unscaledDeltaTime;
                if (_flashTimer <= 0f) FlashingBeam = false;
            }
            if (_hornTimer > 0f)
            {
                _hornTimer -= Time.unscaledDeltaTime;
                if (_hornTimer <= 0f) HornPressed = false;
            }

            var car = LocalCar.Car;
            if (!LocalCar.IsDriving || !LocalCar.Alive(car)) return;

            // Optional hotkeys when menu is closed & not in Photo Mode
            if (!UI.ModUI.Visible && !PhotoMode.Active && !GameModes.IsRecordingRoute)
            {
                if (Input.GetKeyDown(KeyCode.H)) TriggerHorn();
                if (Input.GetKeyDown(KeyCode.J)) TriggerHighBeamFlash();
            }

            // Animate local hood/trunk/door hinges smoothly (cached CarLocalCustom, zero per-frame GetComponent!)
            if (car.Pointer != _cachedLocalCarPtr)
            {
                _cachedLocalCarPtr = car.Pointer;
                try { _cachedLocalCustom = car.GetComponent<CarLocalCustom>(); } catch { _cachedLocalCustom = null; }
            }
            _localHoodBlend = Mathf.Lerp(_localHoodBlend, HoodOpen ? 1f : 0f, 1f - Mathf.Exp(-6f * dt));
            _localTrunkBlend = Mathf.Lerp(_localTrunkBlend, TrunkOpen ? 1f : 0f, 1f - Mathf.Exp(-6f * dt));
            _localDoorBlend = Mathf.Lerp(_localDoorBlend, DoorsOpen ? 1f : 0f, 1f - Mathf.Exp(-6f * dt));
            ApplyHingesToCar(car.gameObject, _cachedLocalCustom, _localHoodBlend, _localTrunkBlend, _localDoorBlend, ref _localHingesActive);

            // Detect natural off-throttle exhaust backfire
            bool backfire = false;
            if (car.engineRPM > 4200f && _lastGas > 0.65f && car.gasInput < 0.2f && now >= _nextBackfireAllowed)
            {
                backfire = true;
                _nextBackfireAllowed = now + 0.65f;
            }
            _lastGas = car.gasInput;

            byte curSig = LocalSignal;
            try
            {
                if (car.indicatorsOn != RCC_CarControllerV3.IndicatorsOn.Off && LocalSignal == 0)
                    curSig = (byte)car.indicatorsOn;
            }
            catch { }

            string key = $"{HoodOpen}{TrunkOpen}{DoorsOpen}{FlashingBeam}{HornPressed}{curSig}";
            _sendTimer += Time.unscaledDeltaTime;
            if (backfire || key != _lastSentSig || _sendTimer >= 1.5f)
            {
                _sendTimer = 0f;
                _lastSentSig = key;
                SendNow(backfire);
            }
        }

        public static void ApplyHingesToCar(GameObject carGo, CarLocalCustom cachedCustom, float hood, float trunk, float doors, ref bool hingesActive)
        {
            if (carGo == null) return;
            bool anyOpen = hood >= 0.005f || trunk >= 0.005f || doors >= 0.005f;
            if (!anyOpen && !hingesActive) return;
            try
            {
                var custom = cachedCustom != null ? cachedCustom : carGo.GetComponent<CarLocalCustom>();
                if (custom == null) return;
                if (!anyOpen)
                {
                    if (custom.hingeHood?.hingeTransform != null) custom.hingeHood.hingeTransform.localRotation = Quaternion.identity;
                    if (custom.hingeTrunk?.hingeTransform != null) custom.hingeTrunk.hingeTransform.localRotation = Quaternion.identity;
                    if (custom.hingeDoor_FL?.hingeTransform != null) custom.hingeDoor_FL.hingeTransform.localRotation = Quaternion.identity;
                    if (custom.hingeDoor_FR?.hingeTransform != null) custom.hingeDoor_FR.hingeTransform.localRotation = Quaternion.identity;
                    hingesActive = false;
                    return;
                }
                hingesActive = true;
                if (custom.hingeHood?.hingeTransform != null)
                {
                    Vector3 openRot = custom.hood_maxRotation.sqrMagnitude > 1f ? custom.hood_maxRotation : new Vector3(-52f, 0f, 0f);
                    custom.hingeHood.hingeTransform.localRotation = Quaternion.Euler(Vector3.Lerp(Vector3.zero, openRot, hood < 0.005f ? 0f : hood));
                }
                if (custom.hingeTrunk?.hingeTransform != null)
                    custom.hingeTrunk.hingeTransform.localRotation = Quaternion.Euler(Vector3.Lerp(Vector3.zero, new Vector3(58f, 0f, 0f), trunk < 0.005f ? 0f : trunk));
                if (custom.hingeDoor_FL?.hingeTransform != null || custom.hingeDoor_FR?.hingeTransform != null)
                {
                    Vector3 maxL = custom.frontDoor_maxRotationStock.sqrMagnitude > 1f ? custom.frontDoor_maxRotationStock : new Vector3(0f, -62f, 0f);
                    float d = doors < 0.005f ? 0f : doors;
                    if (custom.hingeDoor_FL?.hingeTransform != null)
                        custom.hingeDoor_FL.hingeTransform.localRotation = Quaternion.Euler(Vector3.Lerp(Vector3.zero, maxL, d));
                    if (custom.hingeDoor_FR?.hingeTransform != null)
                        custom.hingeDoor_FR.hingeTransform.localRotation = Quaternion.Euler(Vector3.Lerp(Vector3.zero, new Vector3(maxL.x, -maxL.y, maxL.z), d));
                }
            }
            catch { }
        }

        public static void ApplyHingesToCar(GameObject carGo, float hood, float trunk, float doors)
        {
            bool dummy = true;
            ApplyHingesToCar(carGo, null, hood, trunk, doors, ref dummy);
        }
    }
}
