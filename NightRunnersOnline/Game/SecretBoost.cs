using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using NightRunnersOnline.Core;
using UnityEngine;

namespace NightRunnersOnline.Game
{
    /// <summary>
    /// Hidden overdrive cheat: Gas x2 -> Gamepad A x2 -> Gamepad D-Pad Left x2.
    /// Grants +100% engine torque & roaring exhaust flames for 20 seconds (synced to other players).
    /// </summary>
    public static class SecretBoost
    {
        private const float BoostDurationSec = 20.0f;
        private const float StepTimeoutSec = 2.8f;

        private const ushort XINPUT_GAMEPAD_DPAD_LEFT = 0x0004;
        private const ushort XINPUT_GAMEPAD_A = 0x1000;

        [StructLayout(LayoutKind.Sequential)]
        private struct XInputGamepad
        {
            public ushort Buttons;
            public byte LeftTrigger;
            public byte RightTrigger;
            public short ThumbLX;
            public short ThumbLY;
            public short ThumbRX;
            public short ThumbRY;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct XInputState
        {
            public uint PacketNumber;
            public XInputGamepad Gamepad;
        }

        [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
        private static extern uint XInputGetState14(uint dwUserIndex, out XInputState pState);

        [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
        private static extern uint XInputGetState910(uint dwUserIndex, out XInputState pState);

        private static bool _xinput14Failed;
        private static bool _xinput910Failed;

        // Sequence state machine (0..5)
        private static int _stage;
        private static float _stageDeadline;
        private static bool _prevGas;
        private static bool _prevA;
        private static bool _prevLeft;

        // Active boost state
        private static float _boostRemaining;
        private static IntPtr _origCarPtr;
        private static float _origTorque;
        private static float _origTorqueMax;
        private static float _origMaxSpeed;
        private static float _origOrgMaxSpeed;
        private static bool _origUseExhaustFlame;
        private static float[] _origMaxSpeedForGear;
        private static float[] _origTargetSpeedForGear;
        private static CarData _origCarData;
        private static float _origStaticTorque;
        private static float _origCdMaxSpeed;

        // Flame visuals (cloned directly from the car's own native RCC_Exhaust.NOS_flame!)
        private static readonly List<GameObject> _localFlameRoots = new();
        private static readonly List<ParticleSystem> _localFlames = new();

        public static bool IsActive => _boostRemaining > 0f;

        private static bool PollXInput(out ushort buttons, out byte rightTrigger)
        {
            buttons = 0;
            rightTrigger = 0;
            bool any = false;

            for (uint i = 0; i < 4; i++)
            {
                try
                {
                    uint res = 1;
                    XInputState st = default;
                    if (!_xinput14Failed)
                    {
                        try { res = XInputGetState14(i, out st); }
                        catch { _xinput14Failed = true; res = 1; }
                    }
                    if (_xinput14Failed && !_xinput910Failed)
                    {
                        try { res = XInputGetState910(i, out st); }
                        catch { _xinput910Failed = true; res = 1; }
                    }
                    if (res == 0)
                    {
                        any = true;
                        buttons |= st.Gamepad.Buttons;
                        if (st.Gamepad.RightTrigger > rightTrigger)
                            rightTrigger = st.Gamepad.RightTrigger;
                    }
                }
                catch { }
            }
            return any;
        }

        public static void Update()
        {
            var car = LocalCar.Car;
            if (!LocalCar.IsDriving || !LocalCar.Alive(car))
            {
                if (_boostRemaining > 0f) StopBoost(null);
                _stage = 0;
                _prevGas = false;
                _prevA = false;
                _prevLeft = false;
                return;
            }

            float now = Time.realtimeSinceStartup;
            float dt = Time.deltaTime;

            // Update active boost timer & keep power/flames blazing
            if (_boostRemaining > 0f)
            {
                if (car.Pointer != _origCarPtr)
                {
                    StopBoost(null);
                }
                else
                {
                    _boostRemaining -= dt;
                    if (_boostRemaining <= 0f)
                    {
                        StopBoost(car);
                    }
                    else
                    {
                        ApplyBoostValues(car);
                        KeepFlamesPlaying();
                    }
                }
            }

            // Read combo inputs (XInput + Unity fallback)
            PollXInput(out ushort xiButtons, out byte xiRt);
            bool gasNow = car.gasInput >= 0.45f || xiRt >= 100;
            bool aNow = (xiButtons & XINPUT_GAMEPAD_A) != 0 || Input.GetKey(KeyCode.JoystickButton0);
            bool leftNow = (xiButtons & XINPUT_GAMEPAD_DPAD_LEFT) != 0;

            bool gasTap = gasNow && !_prevGas;
            bool aTap = aNow && !_prevA;
            bool leftTap = leftNow && !_prevLeft;
            _prevGas = gasNow;
            _prevA = aNow;
            _prevLeft = leftNow;

            if (_stage > 0 && now > _stageDeadline)
                _stage = 0;

            if (gasTap)
            {
                if (_stage == 0) { _stage = 1; _stageDeadline = now + StepTimeoutSec; }
                else if (_stage == 1) { _stage = 2; _stageDeadline = now + StepTimeoutSec; }
                else if (_stage == 2) { _stageDeadline = now + StepTimeoutSec; } // allow natural revving
                else { _stage = 1; _stageDeadline = now + StepTimeoutSec; }
            }
            else if (aTap)
            {
                if (_stage == 2) { _stage = 3; _stageDeadline = now + StepTimeoutSec; }
                else if (_stage == 3) { _stage = 4; _stageDeadline = now + StepTimeoutSec; }
                else { _stage = 0; }
            }
            else if (leftTap)
            {
                if (_stage == 4) { _stage = 5; _stageDeadline = now + StepTimeoutSec; }
                else if (_stage == 5)
                {
                    _stage = 0;
                    ActivateBoost(car);
                }
                else { _stage = 0; }
            }
        }

        private static void ApplyBoostValues(RCC_CarControllerV3 car)
        {
            if (!LocalCar.Alive(car)) return;
            try
            {
                car.engineTorque = _origTorque * 2.0f;
                car.engineTorqueMax = _origTorqueMax * 2.0f;
                car.maxspeed = _origMaxSpeed * 2.0f;
                car.orgMaxSpeed = _origOrgMaxSpeed * 2.0f;
                car.useExhaustFlame = true;

                if (_origMaxSpeedForGear != null && car.maxSpeedForGear != null)
                {
                    int n = Math.Min(_origMaxSpeedForGear.Length, car.maxSpeedForGear.Length);
                    for (int i = 0; i < n; i++)
                        car.maxSpeedForGear[i] = _origMaxSpeedForGear[i] * 2.0f;
                }
                if (_origTargetSpeedForGear != null && car.targetSpeedForGear != null)
                {
                    int n = Math.Min(_origTargetSpeedForGear.Length, car.targetSpeedForGear.Length);
                    for (int i = 0; i < n; i++)
                        car.targetSpeedForGear[i] = _origTargetSpeedForGear[i] * 1.85f;
                }
                if (LocalCar.Alive(_origCarData))
                {
                    _origCarData.engineCustomizationStaticTorque = _origStaticTorque * 2.0f;
                    _origCarData.ogMaxSpeed = _origCdMaxSpeed * 2.0f;
                }
            }
            catch { }
        }

        public static void FixedUpdate()
        {
            if (_boostRemaining <= 0f || !LocalCar.IsDriving) return;
            var car = LocalCar.Car;
            if (!LocalCar.Alive(car) || car.Pointer != _origCarPtr) return;
            try
            {
                var rb = car.rigid;
                if (rb == null || rb.isKinematic) return;
                if (car.gasInput > 0.15f && car.brakeInput < 0.25f && car.transform.up.y > 0.5f && !car.NGear && car.direction >= 0)
                {
                    float speedKmh = rb.velocity.magnitude * 3.6f;
                    float capKmh = Mathf.Max(420f, _origMaxSpeed * 2.0f);
                    if (speedKmh < capKmh)
                    {
                        float taper = Mathf.Clamp01((capKmh - speedKmh) / 60f);
                        rb.AddForce(car.transform.forward * (car.gasInput * 12.5f * taper), ForceMode.Acceleration);
                        rb.AddForce(Vector3.down * (4.5f * car.gasInput), ForceMode.Acceleration);
                    }
                }
            }
            catch { }
        }

        private static void ActivateBoost(RCC_CarControllerV3 car)
        {
            if (!LocalCar.Alive(car)) return;
            try
            {
                if (_origCarPtr != car.Pointer || _boostRemaining <= 0f)
                {
                    _origCarPtr = car.Pointer;
                    _origTorque = car.engineTorque;
                    _origTorqueMax = car.engineTorqueMax;
                    _origMaxSpeed = car.maxspeed;
                    _origOrgMaxSpeed = car.orgMaxSpeed;
                    _origUseExhaustFlame = car.useExhaustFlame;

                    _origMaxSpeedForGear = null;
                    if (car.maxSpeedForGear != null && car.maxSpeedForGear.Length > 0)
                    {
                        _origMaxSpeedForGear = new float[car.maxSpeedForGear.Length];
                        for (int i = 0; i < car.maxSpeedForGear.Length; i++)
                            _origMaxSpeedForGear[i] = car.maxSpeedForGear[i];
                    }

                    _origTargetSpeedForGear = null;
                    if (car.targetSpeedForGear != null && car.targetSpeedForGear.Length > 0)
                    {
                        _origTargetSpeedForGear = new float[car.targetSpeedForGear.Length];
                        for (int i = 0; i < car.targetSpeedForGear.Length; i++)
                            _origTargetSpeedForGear[i] = car.targetSpeedForGear[i];
                    }

                    _origCarData = null;
                    try
                    {
                        var custom = car.GetComponent<CarLocalCustom>();
                        _origCarData = (custom != null && custom.carData != null) ? custom.carData : car.GetComponent<CarData>();
                        if (LocalCar.Alive(_origCarData))
                        {
                            _origStaticTorque = _origCarData.engineCustomizationStaticTorque;
                            _origCdMaxSpeed = _origCarData.ogMaxSpeed;
                        }
                    }
                    catch { _origCarData = null; }
                }

                _boostRemaining = BoostDurationSec;
                ApplyBoostValues(car);

                // Play exhaust backfire bang if available
                try
                {
                    var custom = car.GetComponent<CarLocalCustom>();
                    if (custom != null)
                    {
                        if (custom.exhaustSound_flameOnlyBang != null)
                            custom.exhaustSound_flameOnlyBang.Play();
                    }
                }
                catch { }

                AttachAndStartFlames(car);
            }
            catch (Exception e) { Session.Log?.LogWarning("SecretBoost activate: " + e.Message); }
        }

        private static void StopBoost(RCC_CarControllerV3 car)
        {
            _boostRemaining = 0f;
            if (car != null && LocalCar.Alive(car) && car.Pointer == _origCarPtr)
            {
                try
                {
                    car.engineTorque = _origTorque;
                    car.engineTorqueMax = _origTorqueMax;
                    car.maxspeed = _origMaxSpeed;
                    car.orgMaxSpeed = _origOrgMaxSpeed;
                    car.useExhaustFlame = _origUseExhaustFlame;

                    if (_origMaxSpeedForGear != null && car.maxSpeedForGear != null)
                    {
                        int n = Math.Min(_origMaxSpeedForGear.Length, car.maxSpeedForGear.Length);
                        for (int i = 0; i < n; i++)
                            car.maxSpeedForGear[i] = _origMaxSpeedForGear[i];
                    }
                    if (_origTargetSpeedForGear != null && car.targetSpeedForGear != null)
                    {
                        int n = Math.Min(_origTargetSpeedForGear.Length, car.targetSpeedForGear.Length);
                        for (int i = 0; i < n; i++)
                            car.targetSpeedForGear[i] = _origTargetSpeedForGear[i];
                    }
                }
                catch { }
            }
            if (LocalCar.Alive(_origCarData))
            {
                try
                {
                    _origCarData.engineCustomizationStaticTorque = _origStaticTorque;
                    _origCarData.ogMaxSpeed = _origCdMaxSpeed;
                }
                catch { }
            }
            _origCarData = null;
            _origMaxSpeedForGear = null;
            _origTargetSpeedForGear = null;
            _origCarPtr = IntPtr.Zero;
            StopAndDestroyLocalFlames();
        }

        public static void Reset()
        {
            var car = LocalCar.Car;
            StopBoost(LocalCar.Alive(car) ? car : null);
            _stage = 0;
            _prevGas = false;
            _prevA = false;
            _prevLeft = false;
        }

        private static void AttachAndStartFlames(RCC_CarControllerV3 car)
        {
            StopAndDestroyLocalFlames();
            if (!LocalCar.Alive(car)) return;

            CloneNativeNosFlames(car.gameObject, _localFlames, _localFlameRoots, fallbackToLocalCar: false);
            for (int i = 0; i < _localFlames.Count; i++)
            {
                var ps = _localFlames[i];
                if (!LocalCar.Alive(ps)) continue;
                try
                {
                    var em = ps.emission;
                    em.enabled = true;
                    ps.Play(true);
                }
                catch { }
            }
            Session.Log?.LogInfo($"SecretBoost: started {_localFlames.Count} native NOS_flame system(s).");
        }

        private static void KeepFlamesPlaying()
        {
            for (int i = 0; i < _localFlames.Count; i++)
            {
                var ps = _localFlames[i];
                if (!LocalCar.Alive(ps)) continue;
                try
                {
                    var em = ps.emission;
                    if (!em.enabled) em.enabled = true;
                    if (!ps.isPlaying) ps.Play(true);
                }
                catch { }
            }
        }

        private static void StopAndDestroyLocalFlames()
        {
            for (int i = 0; i < _localFlames.Count; i++)
            {
                var ps = _localFlames[i];
                if (!LocalCar.Alive(ps)) continue;
                try
                {
                    var em = ps.emission;
                    em.enabled = false;
                    ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                }
                catch { }
            }
            _localFlames.Clear();

            for (int i = 0; i < _localFlameRoots.Count; i++)
            {
                var go = _localFlameRoots[i];
                if (!LocalCar.Alive(go)) continue;
                try { UnityEngine.Object.Destroy(go); } catch { }
            }
            _localFlameRoots.Clear();
        }

        private static List<RCC_Exhaust> CollectExhausts(GameObject carRoot)
        {
            var list = new List<RCC_Exhaust>(4);
            var seen = new HashSet<IntPtr>();
            if (carRoot == null) return list;
            try
            {
                var custom = carRoot.GetComponent<CarLocalCustom>();
                if (custom?.exhaustParticles != null)
                {
                    for (int i = 0; i < custom.exhaustParticles.Count; i++)
                    {
                        var ex = custom.exhaustParticles[i];
                        if (LocalCar.Alive(ex) && seen.Add(ex.Pointer))
                            list.Add(ex);
                    }
                }
            }
            catch { }
            try
            {
                var all = carRoot.GetComponentsInChildren<RCC_Exhaust>(true);
                if (all != null)
                {
                    for (int i = 0; i < all.Length; i++)
                    {
                        var ex = all[i];
                        if (LocalCar.Alive(ex) && seen.Add(ex.Pointer))
                            list.Add(ex);
                    }
                }
            }
            catch { }
            return list;
        }

        private static ParticleSystem PickNativeFlameTemplate(RCC_Exhaust ex)
        {
            if (!LocalCar.Alive(ex)) return null;
            try { if (LocalCar.Alive(ex.NOS_flame)) return ex.NOS_flame; } catch { }
            try { if (LocalCar.Alive(ex.flame)) return ex.flame; } catch { }
            return null;
        }

        private static void PrepareClonedFlameObject(GameObject clone, List<ParticleSystem> outFlames)
        {
            if (clone == null) return;
            clone.name = "NRP_NativeNosFlame";
            clone.SetActive(true);
            try
            {
                var exs = clone.GetComponentsInChildren<RCC_Exhaust>(true);
                if (exs != null)
                    for (int i = 0; i < exs.Length; i++)
                        if (exs[i] != null) UnityEngine.Object.Destroy(exs[i]);
            }
            catch { }
            try
            {
                var flares = clone.GetComponentsInChildren<LensFlare>(true);
                if (flares != null)
                    for (int i = 0; i < flares.Length; i++)
                        if (flares[i] != null) flares[i].enabled = false;
            }
            catch { }
            try
            {
                var pss = clone.GetComponentsInChildren<ParticleSystem>(true);
                if (pss != null)
                {
                    for (int i = 0; i < pss.Length; i++)
                    {
                        var ps = pss[i];
                        if (!LocalCar.Alive(ps)) continue;
                        if (ps.gameObject != null && !ps.gameObject.activeSelf) ps.gameObject.SetActive(true);
                        var main = ps.main;
                        main.loop = true;
                        main.playOnAwake = false;
                        var em = ps.emission;
                        em.enabled = false;
                        ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                        outFlames.Add(ps);
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// Clones the car's own built-in game NOS_flame (or flame) ParticleSystem(s) directly at their exact
        /// transform, rotation, scale, shader, and gradient — zero fake orbs and exact exhaust-tip placement!
        /// </summary>
        public static void CloneNativeNosFlames(
            GameObject carRoot,
            List<ParticleSystem> outFlames,
            List<GameObject> outRoots = null,
            bool fallbackToLocalCar = true)
        {
            if (carRoot == null || outFlames == null) return;
            try
            {
                var exs = CollectExhausts(carRoot);
                var usedTemplates = new HashSet<IntPtr>();
                for (int i = 0; i < exs.Count; i++)
                {
                    var tpl = PickNativeFlameTemplate(exs[i]);
                    if (tpl == null || !usedTemplates.Add(tpl.Pointer)) continue;
                    var parent = tpl.transform.parent != null ? tpl.transform.parent : carRoot.transform;
                    var clone = UnityEngine.Object.Instantiate(tpl.gameObject, parent, false);
                    clone.transform.localPosition = tpl.transform.localPosition;
                    clone.transform.localRotation = tpl.transform.localRotation;
                    clone.transform.localScale = tpl.transform.localScale;
                    PrepareClonedFlameObject(clone, outFlames);
                    outRoots?.Add(clone);
                }

                // If a ghost/fallback car has no RCC_Exhaust NOS_flame yet, clone the local car's native NOS_flame
                // onto this car's exact exhaust tip(s) so it still looks 100% native!
                if (outFlames.Count == 0 && fallbackToLocalCar)
                {
                    var localCar = LocalCar.Car;
                    if (LocalCar.Alive(localCar))
                    {
                        ParticleSystem localTpl = null;
                        var localExs = CollectExhausts(localCar.gameObject);
                        for (int i = 0; i < localExs.Count; i++)
                        {
                            localTpl = PickNativeFlameTemplate(localExs[i]);
                            if (localTpl != null) break;
                        }
                        if (localTpl != null)
                        {
                            var tips = FindExhaustTipsLocal(carRoot);
                            for (int i = 0; i < tips.Count; i++)
                            {
                                var clone = UnityEngine.Object.Instantiate(localTpl.gameObject, carRoot.transform, false);
                                clone.transform.localPosition = tips[i];
                                clone.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
                                clone.transform.localScale = localTpl.transform.localScale;
                                PrepareClonedFlameObject(clone, outFlames);
                                outRoots?.Add(clone);
                            }
                        }
                    }
                }
            }
            catch (Exception e) { Session.Log?.LogWarning("CloneNativeNosFlames: " + e.Message); }
        }

        private static void AddUniqueTip(List<Vector3> tips, Vector3 lp)
        {
            if (lp.z >= -0.8f || lp.z <= -3.5f || lp.y <= 0.02f || lp.y >= 0.55f || Mathf.Abs(lp.x) > 1.25f)
                return;
            for (int i = 0; i < tips.Count; i++)
            {
                if ((tips[i] - lp).sqrMagnitude < 0.01f) return;
            }
            tips.Add(lp);
        }

        public static List<Vector3> FindExhaustTipsLocal(GameObject carRoot)
        {
            var tips = new List<Vector3>(2);
            if (carRoot == null)
            {
                tips.Add(new Vector3(-0.46f, 0.22f, -2.20f));
                return tips;
            }
            var rootTr = carRoot.transform;

            // 1. Prefer the actual NOS_flame / flame / smoke child particle transforms on RCC_Exhaust (exact pipe tips!)
            try
            {
                var exs = CollectExhausts(carRoot);
                for (int i = 0; i < exs.Count; i++)
                {
                    var ex = exs[i];
                    Transform t = null;
                    try { if (LocalCar.Alive(ex.NOS_flame)) t = ex.NOS_flame.transform; } catch { }
                    if (t == null) try { if (LocalCar.Alive(ex.flame)) t = ex.flame.transform; } catch { }
                    if (t == null) try { if (LocalCar.Alive(ex.smoke)) t = ex.smoke.transform; } catch { }
                    if (t == null) t = ex.transform;
                    if (t != null) AddUniqueTip(tips, rootTr.InverseTransformPoint(t.position));
                }
            }
            catch { }

            // 2. CarLocalCustom.exhaust_deafaultParticlesLocation
            if (tips.Count == 0)
            {
                try
                {
                    var custom = carRoot.GetComponent<CarLocalCustom>();
                    if (custom?.exhaust_deafaultParticlesLocation != null)
                    {
                        for (int i = 0; i < custom.exhaust_deafaultParticlesLocation.Count; i++)
                        {
                            var tr = custom.exhaust_deafaultParticlesLocation[i];
                            if (tr != null)
                                AddUniqueTip(tips, rootTr.InverseTransformPoint(tr.position));
                        }
                    }
                }
                catch { }
            }

            // 3. CarPart.exhaustTipMeshes renderer rear-bottom bounds
            if (tips.Count == 0)
            {
                try
                {
                    var parts = carRoot.GetComponentsInChildren<CarPart>(true);
                    if (parts != null)
                    {
                        for (int i = 0; i < parts.Length; i++)
                        {
                            var p = parts[i];
                            if (p?.exhaustTipMeshes == null) continue;
                            for (int j = 0; j < p.exhaustTipMeshes.Count; j++)
                            {
                                var go = p.exhaustTipMeshes[j];
                                if (go == null) continue;
                                var rends = go.GetComponentsInChildren<Renderer>(true);
                                if (rends == null || rends.Length == 0) continue;
                                var r = rends[0];
                                if (r == null) continue;
                                Vector3 c = rootTr.InverseTransformPoint(r.bounds.center);
                                if (c.z < -1.0f && c.y < 0.55f)
                                {
                                    Vector3 rearTip = new Vector3(c.x, Mathf.Clamp(c.y, 0.14f, 0.40f), c.z - r.bounds.extents.z * 0.5f);
                                    AddUniqueTip(tips, rearTip);
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            // 4. Low rear-bumper fallback
            if (tips.Count == 0)
                tips.Add(new Vector3(-0.46f, 0.22f, -2.20f));
            return tips;
        }
    }
}
