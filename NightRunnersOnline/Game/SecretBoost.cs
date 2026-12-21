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

        // Flame visuals
        private static readonly List<ParticleSystem> _localFlames = new();
        private static readonly List<RCC_Exhaust> _localExhausts = new();
        private static Texture2D _flameTex;
        private static Material _flameMat;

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

            try
            {
                var exs = car.GetComponentsInChildren<RCC_Exhaust>(true);
                if (exs != null && exs.Length > 0)
                {
                    for (int i = 0; i < exs.Length; i++)
                    {
                        var ex = exs[i];
                        if (ex == null || !LocalCar.Alive(ex)) continue;
                        _localExhausts.Add(ex);
                        try
                        {
                            if (ex.flame != null)
                            {
                                var em = ex.flame.emission;
                                em.enabled = true;
                                ex.flame.Play();
                            }
                            if (ex.NOS_flame != null)
                            {
                                var em = ex.NOS_flame.emission;
                                em.enabled = true;
                                ex.NOS_flame.Play();
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }

            var tips = FindExhaustTipsLocal(car.gameObject);
            for (int i = 0; i < tips.Count; i++)
            {
                var ps = CreateFlameParticleSystem(car.gameObject, tips[i], $"NRP_BoostFlame_{i}");
                if (ps != null)
                {
                    var em = ps.emission;
                    em.enabled = true;
                    ps.Play();
                    _localFlames.Add(ps);
                }
            }
        }

        private static void KeepFlamesPlaying()
        {
            for (int i = 0; i < _localExhausts.Count; i++)
            {
                var ex = _localExhausts[i];
                if (!LocalCar.Alive(ex)) continue;
                try
                {
                    if (ex.flame != null && !ex.flame.isPlaying) ex.flame.Play();
                    if (ex.NOS_flame != null && !ex.NOS_flame.isPlaying) ex.NOS_flame.Play();
                }
                catch { }
            }
            for (int i = 0; i < _localFlames.Count; i++)
            {
                var ps = _localFlames[i];
                if (!LocalCar.Alive(ps)) continue;
                try
                {
                    var em = ps.emission;
                    if (!em.enabled) em.enabled = true;
                    if (!ps.isPlaying) ps.Play();
                }
                catch { }
            }
        }

        private static void StopAndDestroyLocalFlames()
        {
            for (int i = 0; i < _localExhausts.Count; i++)
            {
                var ex = _localExhausts[i];
                if (!LocalCar.Alive(ex)) continue;
                try
                {
                    if (ex.flame != null) ex.flame.Stop(false, ParticleSystemStopBehavior.StopEmitting);
                    if (ex.NOS_flame != null) ex.NOS_flame.Stop(false, ParticleSystemStopBehavior.StopEmitting);
                }
                catch { }
            }
            _localExhausts.Clear();

            for (int i = 0; i < _localFlames.Count; i++)
            {
                var ps = _localFlames[i];
                if (!LocalCar.Alive(ps)) continue;
                try { UnityEngine.Object.Destroy(ps.gameObject); } catch { }
            }
            _localFlames.Clear();
        }

        private static void AddUniqueTip(List<Vector3> tips, Vector3 lp)
        {
            if (lp.z >= -0.8f || lp.z <= -3.5f || lp.y <= 0.02f || lp.y >= 0.60f || Mathf.Abs(lp.x) > 1.25f)
                return;
            for (int i = 0; i < tips.Count; i++)
            {
                if ((tips[i] - lp).sqrMagnitude < 0.01f) return; // dedupe within 0.10m
            }
            tips.Add(lp);
        }

        public static List<Vector3> FindExhaustTipsLocal(GameObject carRoot)
        {
            var tips = new List<Vector3>(2);
            if (carRoot == null)
            {
                tips.Add(new Vector3(-0.46f, 0.24f, -2.20f));
                return tips;
            }
            var rootTr = carRoot.transform;

            // 1. CarLocalCustom.exhaustParticles (exact RCC_Exhaust list)
            try
            {
                var custom = carRoot.GetComponent<CarLocalCustom>();
                if (custom?.exhaustParticles != null)
                {
                    for (int i = 0; i < custom.exhaustParticles.Count; i++)
                    {
                        var ex = custom.exhaustParticles[i];
                        if (ex != null && ex.transform != null)
                            AddUniqueTip(tips, rootTr.InverseTransformPoint(ex.transform.position));
                    }
                }
            }
            catch { }

            // 2. Any RCC_Exhaust component under the car
            if (tips.Count == 0)
            {
                try
                {
                    var exs = carRoot.GetComponentsInChildren<RCC_Exhaust>(true);
                    if (exs != null)
                    {
                        for (int i = 0; i < exs.Length; i++)
                        {
                            var ex = exs[i];
                            if (ex != null && ex.transform != null)
                                AddUniqueTip(tips, rootTr.InverseTransformPoint(ex.transform.position));
                        }
                    }
                }
                catch { }
            }

            // 3. CarLocalCustom.exhaust_deafaultParticlesLocation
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

            // 4. CarPart.exhaustTipMeshes renderer rear-center bounds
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
                                    Vector3 rearTip = new Vector3(c.x, Mathf.Clamp(c.y, 0.14f, 0.42f), c.z - r.bounds.extents.z * 0.5f);
                                    AddUniqueTip(tips, rearTip);
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            // 5. Low rear-bumper fallback (NEVER matches mid-trunk/quarter-panel transforms!)
            if (tips.Count == 0)
                tips.Add(new Vector3(-0.46f, 0.24f, -2.20f));
            return tips;
        }

        private static void EnsureFlameMat()
        {
            if (_flameTex == null || !LocalCar.Alive(_flameTex))
            {
                const int s = 64;
                var tex = new Texture2D(s, s, TextureFormat.RGBA32, false);
                UnityEngine.Object.DontDestroyOnLoad(tex);
                for (int y = 0; y < s; y++)
                {
                    for (int x = 0; x < s; x++)
                    {
                        float dx = (x / (float)(s - 1)) * 2f - 1f;
                        float dy = (y / (float)(s - 1)) * 2f - 1f;
                        float d = Mathf.Sqrt(dx * dx + dy * dy);
                        float a = Mathf.Clamp01(1f - d);
                        a = a * a;
                        tex.SetPixel(x, y, new Color(1f, 1f, 1f, a));
                    }
                }
                tex.Apply();
                _flameTex = tex;
            }
            if (_flameMat == null || !LocalCar.Alive(_flameMat))
            {
                var shader = Shader.Find("Particles/Additive")
                          ?? Shader.Find("Legacy Shaders/Particles/Additive")
                          ?? Shader.Find("Particles/Alpha Blended")
                          ?? Shader.Find("Sprites/Default");
                _flameMat = new Material(shader);
                UnityEngine.Object.DontDestroyOnLoad(_flameMat);
                _flameMat.mainTexture = _flameTex;
                if (_flameMat.HasProperty("_TintColor"))
                    _flameMat.SetColor("_TintColor", new Color(1f, 0.72f, 0.28f, 0.95f));
                else
                    _flameMat.color = new Color(1f, 0.72f, 0.28f, 0.95f);
            }
        }

        public static ParticleSystem CreateFlameParticleSystem(GameObject parent, Vector3 localTip, string name)
        {
            if (parent == null) return null;
            try
            {
                EnsureFlameMat();
                var go = new GameObject(name);
                go.transform.SetParent(parent.transform, false);
                go.transform.localPosition = localTip;
                go.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);

                var ps = go.AddComponent<ParticleSystem>();
                var main = ps.main;
                main.loop = true;
                main.playOnAwake = false;
                main.simulationSpace = ParticleSystemSimulationSpace.Local;
                main.startLifetime = new ParticleSystem.MinMaxCurve(0.085f)
                {
                    mode = ParticleSystemCurveMode.TwoConstants,
                    constantMin = 0.06f,
                    constantMax = 0.11f
                };
                main.startSize = new ParticleSystem.MinMaxCurve(0.14f)
                {
                    mode = ParticleSystemCurveMode.TwoConstants,
                    constantMin = 0.10f,
                    constantMax = 0.18f
                };
                main.startSpeed = new ParticleSystem.MinMaxCurve(8.5f)
                {
                    mode = ParticleSystemCurveMode.TwoConstants,
                    constantMin = 6.5f,
                    constantMax = 10.5f
                };
                main.gravityModifier = 0f;
                main.maxParticles = 120;
                main.startColor = new ParticleSystem.MinMaxGradient(new Color(1f, 0.78f, 0.25f, 1f));

                var em = ps.emission;
                em.enabled = false;
                em.rateOverTime = 95f;

                var sh = ps.shape;
                sh.enabled = true;
                sh.shapeType = ParticleSystemShapeType.Cone;
                sh.angle = 4f;
                sh.radius = 0.025f;

                var colLife = ps.colorOverLifetime;
                colLife.enabled = true;
                var grad = new Gradient();
                grad.SetKeys(
                    new[]
                    {
                        new GradientColorKey(new Color(0.55f, 0.85f, 1.00f), 0.00f),
                        new GradientColorKey(new Color(1.00f, 0.90f, 0.30f), 0.18f),
                        new GradientColorKey(new Color(1.00f, 0.35f, 0.05f), 0.55f),
                        new GradientColorKey(new Color(0.65f, 0.08f, 0.02f), 1.00f)
                    },
                    new[]
                    {
                        new GradientAlphaKey(0.95f, 0.00f),
                        new GradientAlphaKey(1.00f, 0.20f),
                        new GradientAlphaKey(0.65f, 0.65f),
                        new GradientAlphaKey(0.00f, 1.00f)
                    });
                var mmg = colLife.color;
                mmg.mode = ParticleSystemGradientMode.Gradient;
                mmg.gradient = grad;
                colLife.color = mmg;

                var szLife = ps.sizeOverLifetime;
                szLife.enabled = true;
                var szCurve = szLife.size;
                szCurve.mode = ParticleSystemCurveMode.Curve;
                szCurve.curveMultiplier = 1f;
                szCurve.curve = new AnimationCurve(
                    new Keyframe(0.0f, 0.65f),
                    new Keyframe(0.3f, 1.25f),
                    new Keyframe(1.0f, 0.10f));
                szLife.size = szCurve;

                var pr = go.GetComponent<ParticleSystemRenderer>();
                if (pr != null)
                {
                    pr.sharedMaterial = _flameMat;
                    pr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    pr.receiveShadows = false;
                }

                ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                return ps;
            }
            catch { return null; }
        }
    }
}
