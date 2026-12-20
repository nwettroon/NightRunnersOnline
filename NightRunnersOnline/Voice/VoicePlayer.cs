using System;
using Concentus.Structs;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using NightRunnersOnline.Core;
using NightRunnersOnline.Net;
using UnityEngine;

namespace NightRunnersOnline.Voice
{
    /// <summary>
    /// IL2CPP-safe looping AudioClip voice player (uses AudioClip.SetData on the main thread
    /// instead of OnAudioFilterRead, which is unreliable/silent in Unity IL2CPP without a clip).
    /// </summary>
    public class VoicePlayer : MonoBehaviour
    {
        public VoicePlayer(IntPtr ptr) : base(ptr) { }

        private const int ClipSamples = Const.VoiceRate; // 1 second circular clip
        private const int RingSize = Const.VoiceRate * 2;
        private const int LeadSamples = 2880; // ~60 ms jitter lead
        private const int SilenceLookahead = 9600; // ~200 ms silence padding when idle
        private const int MaxChunk = 4800;

        private readonly object _gate = new();
        private readonly float[] _ring = new float[RingSize];
        private int _read;
        private int _write;
        private int _queued;

        private AudioSource _source;
        private AudioClip _clip;
        private int _clipWritePos;
        private bool _playingSpeech;
        private Il2CppStructArray<float> _scratch;
        private Il2CppStructArray<float> _silence;

        public float Volume = 1f;

        public void Init(AudioSource source, AudioClip clip)
        {
            _source = source;
            _clip = clip;
            _clipWritePos = 0;
            _scratch = new Il2CppStructArray<float>(MaxChunk);
            _silence = new Il2CppStructArray<float>(MaxChunk);
            if (_clip != null)
            {
                // Pre-fill entire clip with silence so nothing garbled ever plays
                var zeros = new Il2CppStructArray<float>(ClipSamples);
                try { _clip.SetData(zeros, 0); } catch { }
            }
            if (_source != null)
            {
                _source.gameObject.SetActive(true);
                _source.enabled = true;
                _source.clip = _clip;
                _source.loop = true;
                _source.mute = false;
                _source.spatialBlend = 0f;
                _source.volume = Volume;
                if (_source.enabled && _source.gameObject.activeInHierarchy && !_source.isPlaying)
                    _source.Play();
            }
        }

        public void Push(float sample)
        {
            lock (_gate)
            {
                if (_queued >= RingSize)
                {
                    // Drop oldest sample on overflow
                    _read = (_read + 1) % RingSize;
                    _queued--;
                }
                _ring[_write] = sample;
                _write = (_write + 1) % RingSize;
                _queued++;
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _read = 0;
                _write = 0;
                _queued = 0;
            }
            _playingSpeech = false;
        }

        private void Update()
        {
            if (_source == null || _clip == null) return;
            try
            {
                if (!_source.gameObject.activeInHierarchy) return;
                if (!_source.enabled) _source.enabled = true;
                if (!_source.isPlaying) _source.Play();
                _source.volume = Volume;

                int playPos = _source.timeSamples;
                if (playPos < 0 || playPos >= ClipSamples) playPos = 0;

                int queued;
                lock (_gate) queued = _queued;

                if (queued > 0)
                {
                    int ahead = (_clipWritePos - playPos + ClipSamples) % ClipSamples;
                    // Reset write head if we underran or drifted too far behind/ahead
                    if (!_playingSpeech || ahead > ClipSamples / 2 || ahead < 960)
                    {
                        _clipWritePos = (playPos + LeadSamples) % ClipSamples;
                        _playingSpeech = true;
                    }

                    int toWrite = Math.Min(queued, MaxChunk);
                    WriteFromRing(toWrite);
                }
                else
                {
                    // Keep silence written ahead of the playhead so old audio never loops
                    int ahead = (_clipWritePos - playPos + ClipSamples) % ClipSamples;
                    if (ahead > ClipSamples / 2 || ahead < SilenceLookahead / 2)
                    {
                        if (ahead > ClipSamples / 2) _clipWritePos = (playPos + 480) % ClipSamples;
                        int need = (playPos + SilenceLookahead - _clipWritePos + ClipSamples) % ClipSamples;
                        if (need > 0 && need <= MaxChunk) WriteSilence(need);
                    }
                    _playingSpeech = false;
                }
            }
            catch { }
        }

        private void WriteFromRing(int count)
        {
            int firstPart = Math.Min(count, ClipSamples - _clipWritePos);
            int secondPart = count - firstPart;

            if (firstPart > 0)
            {
                var buf = firstPart == MaxChunk ? _scratch : new Il2CppStructArray<float>(firstPart);
                lock (_gate)
                {
                    for (int i = 0; i < firstPart; i++)
                    {
                        buf[i] = Mathf.Clamp(_ring[_read] * Volume, -1f, 1f);
                        _read = (_read + 1) % RingSize;
                        _queued--;
                    }
                }
                _clip.SetData(buf, _clipWritePos);
                _clipWritePos = (_clipWritePos + firstPart) % ClipSamples;
            }

            if (secondPart > 0)
            {
                var buf = new Il2CppStructArray<float>(secondPart);
                lock (_gate)
                {
                    for (int i = 0; i < secondPart; i++)
                    {
                        buf[i] = Mathf.Clamp(_ring[_read] * Volume, -1f, 1f);
                        _read = (_read + 1) % RingSize;
                        _queued--;
                    }
                }
                _clip.SetData(buf, 0);
                _clipWritePos = secondPart;
            }
        }

        private void WriteSilence(int count)
        {
            int firstPart = Math.Min(count, ClipSamples - _clipWritePos);
            int secondPart = count - firstPart;

            if (firstPart > 0)
            {
                var buf = firstPart == MaxChunk ? _silence : new Il2CppStructArray<float>(firstPart);
                _clip.SetData(buf, _clipWritePos);
                _clipWritePos = (_clipWritePos + firstPart) % ClipSamples;
            }
            if (secondPart > 0)
            {
                var buf = new Il2CppStructArray<float>(secondPart);
                _clip.SetData(buf, 0);
                _clipWritePos = secondPart;
            }
        }
    }

    internal class DecoderState
    {
        public OpusDecoder Decoder;
        public float LastPacket;
        public GameObject Object;
        public AudioClip Clip;
        public VoicePlayer Player;
    }
}
