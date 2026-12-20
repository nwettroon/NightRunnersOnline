using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using NightRunnersOnline.Core;

namespace NightRunnersOnline.Voice
{
    /// <summary>
    /// Native Windows winmm.dll WaveOut playback (48 kHz mono 16-bit PCM).
    /// Bypasses Unity IL2CPP AudioSource/AudioMixer issues so incoming voice is ALWAYS audible.
    /// </summary>
    public static class WaveOut
    {
        private const int Rate = 48000;
        private const int FrameSamples = 960; // 20 ms
        private const int BufferBytes = FrameSamples * 2;
        private const int PoolSize = 12;

        [StructLayout(LayoutKind.Sequential)]
        private struct WaveFormatEx
        {
            public ushort wFormatTag, nChannels;
            public uint nSamplesPerSec, nAvgBytesPerSec;
            public ushort nBlockAlign, wBitsPerSample, cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WaveHdr
        {
            public IntPtr lpData;
            public uint dwBufferLength, dwBytesRecorded;
            public IntPtr dwUser;
            public uint dwFlags, dwLoops;
            public IntPtr lpNext, reserved;
        }

        [DllImport("winmm.dll")] private static extern int waveOutOpen(out IntPtr handle, int deviceId, ref WaveFormatEx fmt, IntPtr callback, IntPtr instance, int flags);
        [DllImport("winmm.dll")] private static extern int waveOutPrepareHeader(IntPtr handle, IntPtr header, int size);
        [DllImport("winmm.dll")] private static extern int waveOutUnprepareHeader(IntPtr handle, IntPtr header, int size);
        [DllImport("winmm.dll")] private static extern int waveOutWrite(IntPtr handle, IntPtr header, int size);
        [DllImport("winmm.dll")] private static extern int waveOutReset(IntPtr handle);
        [DllImport("winmm.dll")] private static extern int waveOutClose(IntPtr handle);

        private static IntPtr _handle = IntPtr.Zero;
        private static IntPtr[] _headers;
        private static IntPtr[] _buffers;
        private static readonly object Gate = new();
        private static readonly Queue<short[]> MixQueue = new();

        public static bool Active => _handle != IntPtr.Zero;

        public static bool EnsureStarted()
        {
            if (_handle != IntPtr.Zero) return true;
            lock (Gate)
            {
                if (_handle != IntPtr.Zero) return true;
                try
                {
                    var fmt = new WaveFormatEx
                    {
                        wFormatTag = 1, // PCM
                        nChannels = 1,
                        nSamplesPerSec = Rate,
                        wBitsPerSample = 16,
                        nBlockAlign = 2,
                        nAvgBytesPerSec = Rate * 2,
                        cbSize = 0
                    };
                    // WAVE_MAPPER (-1) = Windows default speakers/headphones
                    int rc = waveOutOpen(out _handle, -1, ref fmt, IntPtr.Zero, IntPtr.Zero, 0);
                    if (rc != 0)
                    {
                        _handle = IntPtr.Zero;
                        Session.Log?.LogWarning("waveOutOpen failed: " + rc);
                        return false;
                    }

                    int hdrSize = Marshal.SizeOf<WaveHdr>();
                    _headers = new IntPtr[PoolSize];
                    _buffers = new IntPtr[PoolSize];
                    for (int i = 0; i < PoolSize; i++)
                    {
                        _buffers[i] = Marshal.AllocHGlobal(BufferBytes);
                        _headers[i] = Marshal.AllocHGlobal(hdrSize);
                        var hdr = new WaveHdr
                        {
                            lpData = _buffers[i],
                            dwBufferLength = BufferBytes,
                            dwFlags = 0
                        };
                        Marshal.StructureToPtr(hdr, _headers[i], false);
                        waveOutPrepareHeader(_handle, _headers[i], hdrSize);
                        // Mark initially available by setting WHDR_DONE (0x01)
                        hdr = Marshal.PtrToStructure<WaveHdr>(_headers[i]);
                        hdr.dwFlags |= 0x01u;
                        Marshal.StructureToPtr(hdr, _headers[i], false);
                    }
                    Session.Log?.LogInfo("WaveOut audio output started (48kHz mono)");
                    return true;
                }
                catch (Exception e)
                {
                    Session.Log?.LogWarning("WaveOut init: " + e.Message);
                    Stop();
                    return false;
                }
            }
        }

        public static void Submit(short[] pcm, int count, float gain = 1.15f)
        {
            if (pcm == null || count <= 0) return;
            if (!EnsureStarted()) return;

            var frame = new short[FrameSamples];
            int n = Math.Min(count, FrameSamples);
            for (int i = 0; i < n; i++)
            {
                int v = (int)(pcm[i] * gain);
                if (v > 32767) v = 32767;
                else if (v < -32768) v = -32768;
                frame[i] = (short)v;
            }

            lock (Gate)
            {
                if (MixQueue.Count > 16) MixQueue.Dequeue(); // cap latency to ~320 ms
                MixQueue.Enqueue(frame);
            }
            Pump();
        }

        public static void Pump()
        {
            if (_handle == IntPtr.Zero || _headers == null) return;
            lock (Gate)
            {
                if (_handle == IntPtr.Zero || MixQueue.Count == 0) return;
                int hdrSize = Marshal.SizeOf<WaveHdr>();
                for (int i = 0; i < _headers.Length && MixQueue.Count > 0; i++)
                {
                    var hdr = Marshal.PtrToStructure<WaveHdr>(_headers[i]);
                    // Buffer is free when WHDR_DONE (0x01) is set and WHDR_INQUEUE (0x10) is clear
                    if ((hdr.dwFlags & 0x01u) == 0 || (hdr.dwFlags & 0x10u) != 0) continue;

                    var frame = MixQueue.Dequeue();
                    Marshal.Copy(frame, 0, hdr.lpData, frame.Length);
                    hdr.dwBufferLength = (uint)(frame.Length * 2);
                    hdr.dwFlags &= ~0x01u; // clear WHDR_DONE, keep WHDR_PREPARED (0x02)
                    Marshal.StructureToPtr(hdr, _headers[i], false);
                    waveOutWrite(_handle, _headers[i], hdrSize);
                }
            }
        }

        public static void Stop()
        {
            lock (Gate)
            {
                MixQueue.Clear();
                if (_handle == IntPtr.Zero) return;
                int hdrSize = Marshal.SizeOf<WaveHdr>();
                try { waveOutReset(_handle); } catch { }
                if (_headers != null)
                    foreach (var h in _headers) { try { waveOutUnprepareHeader(_handle, h, hdrSize); } catch { } }
                try { waveOutClose(_handle); } catch { }
                if (_headers != null)
                    foreach (var h in _headers) { try { Marshal.FreeHGlobal(h); } catch { } }
                if (_buffers != null)
                    foreach (var b in _buffers) { try { Marshal.FreeHGlobal(b); } catch { } }
                _handle = IntPtr.Zero;
                _headers = null;
                _buffers = null;
            }
        }
    }
}
