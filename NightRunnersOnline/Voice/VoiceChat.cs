using System;
using System.Collections.Generic;
using Concentus.Enums;
using Concentus.Structs;
using Il2CppInterop.Runtime.Injection;
using NightRunnersOnline.Core;
using NightRunnersOnline.Net;
using UnityEngine;

namespace NightRunnersOnline.Voice
{
    /// <summary>Push-to-talk / open-mic voice chat: Opus encoded, 20 ms frames, 48 kHz mono.</summary>
    public static class VoiceChat
    {
        private const int FrameSamples = 960;
        public static bool Enabled = true;
        public static bool OpenMic = true;
        public static KeyCode PttKey = KeyCode.V;
        public static bool IsTransmitting { get; private set; }

        private static readonly Dictionary<string, DecoderState> Decoders = new();
        private static readonly Dictionary<string, float> _lastSpokeAt = new();

        public static void FillActiveSpeakers(List<string> outNames)
        {
            outNames.Clear();
            float now = Time.realtimeSinceStartup;
            if (IsTransmitting && MicLevel > 0.04f)
                outNames.Add("YOU");
            foreach (var kv in _lastSpokeAt)
            {
                if (now - kv.Value > 0.45f) continue;
                string name = Session.Players.TryGetValue(kv.Key, out var pi) ? pi.Name : "Player";
                if (!outNames.Contains(name)) outNames.Add(name);
            }
        }
        private static OpusEncoder _encoder;
        private static AudioClip _micClip;
        private static string _device;
        private static string _activeMicName = "";
        private static int _readPos;
        private static int _seq;
        private static bool _useWave;
        private static bool _autoStarted;
        private static readonly short[] Pcm = new short[FrameSamples];
        private static readonly float[] FloatBuf = new float[FrameSamples];
        private static readonly byte[] Encoded = new byte[1024];

        public static bool MicReady => _micClip != null || (_useWave && WaveIn.Active);
        public static string ActiveMicName => MicReady ? _activeMicName : "";
        public static float MicLevel;

        public static void Init()
        {
            try
            {
                _encoder = OpusEncoder.Create(Const.VoiceRate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
                _encoder.Bitrate = 32000;
            }
            catch (Exception e) { Session.Log.LogWarning("Opus init: " + e.Message); }
        }

        public static void EnsureAutoStarted()
        {
            if (_autoStarted || !Enabled || MicReady) return;
            _autoStarted = true;
            var devices = Devices();
            string first = devices.Length > 0 ? devices[0] : null;
            StartMic(first, 0);
        }

        public static string[] Devices()
        {
            // Prefer WaveIn device list so indices match native Windows capture cleanly
            int n = WaveIn.Count;
            if (n > 0)
            {
                var names = new string[n];
                for (int i = 0; i < n; i++) names[i] = WaveIn.NameAt(i);
                return names;
            }
            try
            {
                var list = Microphone.devices;
                if (list != null && list.Length > 0) return list;
            }
            catch { }
            return Array.Empty<string>();
        }

        private static bool _loggedFirstSend;
        private static bool _loggedFirstRecv;

        public static void StartMic(string device, int deviceIndex = 0)
        {
            StopMic();
            _useWave = false;
            try
            {
                var devices = Devices();
                int idx = Mathf.Clamp(deviceIndex, 0, Math.Max(0, WaveIn.Count - 1));

                // Prefer native Windows WaveIn first (reliable on USB headsets in Unity 2018.4 IL2CPP!)
                if (WaveIn.Count > 0 && WaveIn.Start(idx))
                {
                    _useWave = true;
                    _activeMicName = WaveIn.NameAt(idx);
                    Session.Log.LogInfo($"Mic started (WaveIn): {_activeMicName}");
                    return;
                }

                // Fallback to Unity Microphone API
                string resolvedName = !string.IsNullOrEmpty(device)
                    ? device
                    : (devices.Length > 0 ? devices[Mathf.Clamp(deviceIndex, 0, devices.Length - 1)] : "Default");

                _device = string.IsNullOrEmpty(device) ? null : device;
                try
                {
                    _micClip = Microphone.Start(_device, true, 1, Const.VoiceRate);
                }
                catch { _micClip = null; }
                _readPos = 0;

                if (_micClip == null)
                {
                    _activeMicName = "";
                    Session.Fail("Mic failed to open — try another device or check Windows mic permissions.");
                    return;
                }

                _activeMicName = resolvedName;
                Session.Log.LogInfo($"Mic started (Unity): {_activeMicName} | devices: {devices.Length}");
            }
            catch (Exception e) { Session.Log.LogWarning("mic: " + e.Message); }
        }

        public static void StopMic()
        {
            try { if (_micClip != null) Microphone.End(_device); } catch { }
            try { WaveIn.Stop(); } catch { }
            _useWave = false;
            _device = null;
            _micClip = null;
            _activeMicName = "";
            MicLevel = 0f;
        }

        public static void Update()
        {
            if (Session.InSession && Decoders.Count > 0)
                WaveOut.Pump();
            bool hasPeers = Session.InSession && Session.Players.Count > 1;
            bool transmitting = Enabled && hasPeers && _encoder != null && (OpenMic || Input.GetKey(PttKey));
            IsTransmitting = transmitting && MicReady;

            if (_useWave)
            {
                if (!WaveIn.Active)
                {
                    _useWave = false;
                    MicLevel = 0f;
                    return;
                }
                WaveIn.Pump();
                bool needLevel = UI.ModUI.Visible || transmitting;
                while (WaveIn.Take(FloatBuf, FrameSamples))
                {
                    if (needLevel) Level(FloatBuf);
                    if (transmitting) Encode(FloatBuf);
                }
                return;
            }
            if (_micClip == null)
            {
                MicLevel = Mathf.Lerp(MicLevel, 0f, 0.25f);
                return;
            }

            int pos = Microphone.GetPosition(_device);
            if (pos < 0) return;
            int available = pos - _readPos;
            if (available < 0) available += _micClip.samples;
            while (available >= FrameSamples)
            {
                _micClip.GetData(FloatBuf, _readPos % _micClip.samples);
                _readPos = (_readPos + FrameSamples) % _micClip.samples;
                Level(FloatBuf);
                if (transmitting) Encode(FloatBuf);
                available -= FrameSamples;
            }
        }

        private static void Level(float[] source)
        {
            float sum = 0f;
            for (int i = 0; i < FrameSamples; i++) sum += source[i] * source[i];
            float rms = Mathf.Sqrt(sum / FrameSamples);
            MicLevel = Mathf.Lerp(MicLevel, Mathf.Clamp01(rms * 6f), 0.5f);
            if (!MicReady) MicLevel = 0f;
        }

        private static void Encode(float[] source)
        {
            for (int i = 0; i < FrameSamples; i++)
                Pcm[i] = (short)Mathf.Clamp(source[i] * 32767f, -32768f, 32767f);

            try
            {
                int len = _encoder.Encode(Pcm, 0, FrameSamples, Encoded, 0, Encoded.Length);
                if (!_loggedFirstSend)
                {
                    _loggedFirstSend = true;
                    Session.Log?.LogInfo($"Voice TX started (len={len}, level={MicLevel:F2})");
                }
                Transport.SendVoice(_seq++, Encoded, len);
            }
            catch { }
        }

        public static void OnPacket(string from, byte[] data, int length)
        {
            if (!Enabled) return;
            if (Session.Players.TryGetValue(from, out var info) && info.MutedByMe)
            {
                if (Decoders.TryGetValue(from, out var mutedState)) mutedState.Player?.Clear();
                return;
            }
            try
            {
                if (!Decoders.TryGetValue(from, out var state))
                {
                    state = CreateDecoder(from);
                    if (state == null) return;
                }
                state.LastPacket = Time.realtimeSinceStartup;
                _lastSpokeAt[from] = state.LastPacket;

                var decoded = new short[FrameSamples];
                int samples = state.Decoder.Decode(data, 0, length, decoded, 0, FrameSamples);
                int usable = Mathf.Min(samples, FrameSamples);
                if (!_loggedFirstRecv)
                {
                    _loggedFirstRecv = true;
                    Session.Log?.LogInfo($"Voice RX started from {from} (samples={usable})");
                }
                // Play directly through native Windows WaveOut (100% audible in IL2CPP!)
                if (WaveOut.EnsureStarted())
                {
                    WaveOut.Submit(decoded, usable);
                }
                else
                {
                    for (int i = 0; i < usable; i++)
                        state.Player?.Push(decoded[i] / 32768f);
                }
            }
            catch { }
        }

        private static DecoderState CreateDecoder(string guid)
        {
            try
            {
                var go = new GameObject("voice_" + guid);
                go.SetActive(true);
                UnityEngine.Object.DontDestroyOnLoad(go);
                var src = go.AddComponent<AudioSource>();
                src.enabled = true;
                src.loop = true;
                src.spatialBlend = 0f;
                src.mute = false;
                src.volume = 1f;
                src.playOnAwake = false;

                var clip = AudioClip.Create("voice_clip_" + guid, Const.VoiceRate, 1, Const.VoiceRate, false);
                var player = go.AddComponent<VoicePlayer>();
                player.Volume = 1f;
                player.Init(src, clip);

                var state = new DecoderState
                {
                    Decoder = OpusDecoder.Create(Const.VoiceRate, 1),
                    Object = go,
                    Clip = clip,
                    Player = player,
                    LastPacket = Time.realtimeSinceStartup
                };
                Decoders[guid] = state;
                return state;
            }
            catch (Exception e) { Session.Log.LogWarning("decoder: " + e.Message); return null; }
        }

        public static void Remove(string guid)
        {
            if (!Decoders.TryGetValue(guid, out var state)) return;
            try
            {
                if (state.Clip != null) UnityEngine.Object.Destroy(state.Clip);
                if (state.Object != null) UnityEngine.Object.Destroy(state.Object);
            }
            catch { }
            Decoders.Remove(guid);
        }

        public static void ClearAll()
        {
            foreach (var guid in new List<string>(Decoders.Keys)) Remove(guid);
            WaveOut.Stop();
            _loggedFirstSend = false;
            _loggedFirstRecv = false;
        }

        public static void Register()
        {
            ClassInjector.RegisterTypeInIl2Cpp<VoicePlayer>();
        }
    }
}
