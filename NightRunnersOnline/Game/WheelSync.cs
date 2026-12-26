using System;
using System.Collections.Generic;
using System.IO;
using NightRunnersOnline.Core;
using NightRunnersOnline.Net;
using UnityEngine;

namespace NightRunnersOnline.Game
{
    /// <summary>
    /// Sends the REAL wheel position and camber of the local car (as it stands on the road), so remote cars
    /// show the same ride height, fitment and stance. Wheel order: front left, front right, rear left, rear right.
    /// </summary>
    public class WheelPose
    {
        public readonly Vector3[] Pos = new Vector3[4]; // in car space
        public readonly float[] Camber = new float[4];  // degrees, around the car's forward axis

        public bool Differs(WheelPose o)
        {
            if (o == null) return true;
            for (int i = 0; i < 4; i++)
                if ((Pos[i] - o.Pos[i]).sqrMagnitude > 0.012f * 0.012f || Mathf.Abs(Camber[i] - o.Camber[i]) > 0.8f) return true;
            return false;
        }

        public WheelPose Copy()
        {
            var c = new WheelPose();
            for (int i = 0; i < 4; i++) { c.Pos[i] = Pos[i]; c.Camber[i] = Camber[i]; }
            return c;
        }
    }

    public static class WheelSync
    {
        private const float SampleEvery = 0.1f;
        private const float MinSendGap = 2f;
        private const int SamplesNeeded = 10;

        private static readonly Dictionary<string, WheelPose> _remote = new();
        private static WheelPose _avg;
        private static WheelPose _sent;
        private static int _samples;
        private static float _nextSample;
        private static float _nextSend;
        private static IntPtr _carPtr = IntPtr.Zero;

        public static WheelPose GetRemote(string guid) => guid != null && _remote.TryGetValue(guid, out var p) ? p : null;

        public static void Forget(string guid) { if (guid != null) _remote.Remove(guid); }

        public static void ClearRemote() => _remote.Clear();

        /// <summary>Send again on the next chance (a player joined or the car changed).</summary>
        public static void Resend() => _sent = null;

        public static bool Read(RCC_CarControllerV3 car, WheelPose into)
        {
            var root = car.transform;
            for (int i = 0; i < 4; i++)
            {
                Transform w = i == 0 ? car.FrontLeftWheelTransform : i == 1 ? car.FrontRightWheelTransform
                            : i == 2 ? car.RearLeftWheelTransform : car.RearRightWheelTransform;
                if (w == null) return false;
                into.Pos[i] = root.InverseTransformPoint(w.position);
                // The axle direction does not change while the wheel spins, so camber can be read at any speed.
                Vector3 axle = root.InverseTransformDirection(w.right);
                if (axle.x < 0f) axle = -axle;
                into.Camber[i] = Mathf.Atan2(axle.y, Mathf.Max(0.05f, axle.x)) * Mathf.Rad2Deg;
            }
            return IsSane(into);
        }

        private static bool IsSane(WheelPose p)
        {
            for (int i = 0; i < 4; i++)
            {
                Vector3 v = p.Pos[i];
                float c = p.Camber[i];
                if (!(Mathf.Abs(v.x) < 2f && Mathf.Abs(v.y) < 1.5f && Mathf.Abs(v.z) < 4f)) return false; // also false for NaN
                if (!(Mathf.Abs(c) < 35f)) return false;
            }
            return true;
        }

        public static void Tick(bool building)
        {
            float now = Time.realtimeSinceStartup;
            if (building || now < _nextSample || !LocalCar.IsDriving) return;
            _nextSample = now + SampleEvery;
            try
            {
                var car = LocalCar.Car;
                if (!LocalCar.Alive(car)) return;
                if (car.Pointer != _carPtr)
                {
                    _carPtr = car.Pointer;
                    _avg = null;
                    _sent = null;
                    _samples = 0;
                }
                // Bumps, jumps and hard turns move the wheels; only calm driving shows the real stance.
                var rb = car.rigid;
                if (rb != null && (rb.angularVelocity.sqrMagnitude > 0.25f || Mathf.Abs(rb.velocity.y) > 1.2f)) return;
                if (Mathf.Abs(car.steerInput) > 0.5f) return;

                var cur = new WheelPose();
                if (!Read(car, cur)) return;
                if (_avg == null) _avg = cur;
                else
                {
                    for (int i = 0; i < 4; i++)
                    {
                        _avg.Pos[i] = Vector3.Lerp(_avg.Pos[i], cur.Pos[i], 0.12f);
                        _avg.Camber[i] = Mathf.Lerp(_avg.Camber[i], cur.Camber[i], 0.12f);
                    }
                }
                if (++_samples < SamplesNeeded || now < _nextSend || Session.Players.Count <= 1) return;
                if (!_avg.Differs(_sent)) return;
                _nextSend = now + MinSendGap;
                _sent = _avg.Copy();
                var p = _sent;
                Transport.SendFeature(FeatureOp.WheelPose, w => Write(w, p), reliable: true);
            }
            catch (Exception e) { Session.Log?.LogDebug("WheelSync: " + e.Message); }
        }

        public static void Write(BinaryWriter w, WheelPose p)
        {
            for (int i = 0; i < 4; i++)
            {
                w.Write(p.Pos[i].x); w.Write(p.Pos[i].y); w.Write(p.Pos[i].z);
                w.Write(p.Camber[i]);
            }
        }

        public static void OnPacket(string guid, byte[] payload)
        {
            if (string.IsNullOrEmpty(guid) || guid == Session.MyGuid || payload == null || payload.Length < 64) return;
            using var ms = new MemoryStream(payload);
            using var r = new BinaryReader(ms);
            var p = new WheelPose();
            for (int i = 0; i < 4; i++)
            {
                p.Pos[i] = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                p.Camber[i] = r.ReadSingle();
            }
            if (IsSane(p)) _remote[guid] = p;
        }
    }
}
