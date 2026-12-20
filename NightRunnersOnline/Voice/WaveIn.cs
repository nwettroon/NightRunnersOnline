using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using NightRunnersOnline.Core;

namespace NightRunnersOnline.Voice
{
    /// <summary>Native WaveIn capture used when Unity's Microphone sees no devices.</summary>
    public static class WaveIn
    {
        private const int Rate = 48000;
        private const int Samples = 960;
        private const int BufferBytes = Samples * 2;
        private const int BufferCount = 6;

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

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WaveInCaps
        {
            public ushort wMid, wPid;
            public uint vDriverVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szPname;
            public uint dwFormats;
            public ushort wChannels, wReserved1;
        }

        [DllImport("winmm.dll")] private static extern int waveInGetNumDevs();
        [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern int waveInGetDevCaps(IntPtr id, ref WaveInCaps caps, int size);
        [DllImport("winmm.dll")] private static extern int waveInOpen(out IntPtr handle, int deviceId, ref WaveFormatEx fmt, IntPtr callback, IntPtr instance, int flags);
        [DllImport("winmm.dll")] private static extern int waveInPrepareHeader(IntPtr handle, IntPtr header, int size);
        [DllImport("winmm.dll")] private static extern int waveInUnprepareHeader(IntPtr handle, IntPtr header, int size);
        [DllImport("winmm.dll")] private static extern int waveInAddBuffer(IntPtr handle, IntPtr header, int size);
        [DllImport("winmm.dll")] private static extern int waveInStart(IntPtr handle);
        [DllImport("winmm.dll")] private static extern int waveInStop(IntPtr handle);
        [DllImport("winmm.dll")] private static extern int waveInReset(IntPtr handle);
        [DllImport("winmm.dll")] private static extern int waveInClose(IntPtr handle);

        private static IntPtr _handle = IntPtr.Zero;
        private static IntPtr[] _headers;
        private static IntPtr[] _buffers;
        private static readonly List<short> Pending = new();
        private static readonly object Gate = new();

        public static bool Active => _handle != IntPtr.Zero;

        public static int Count
        {
            get { try { return waveInGetNumDevs(); } catch { return 0; } }
        }
        public static string NameAt(int index)
        {
            try
            {
                var caps = new WaveInCaps();
                if (waveInGetDevCaps((IntPtr)index, ref caps, Marshal.SizeOf<WaveInCaps>()) == 0)
                    return caps.szPname ?? ("Mic " + index);
            }
            catch { }
            return "Mic " + index;
        }

        public static bool Start(int deviceIndex)
        {
            Stop();
            try
            {
                var fmt = new WaveFormatEx
                {
                    wFormatTag = 1, nChannels = 1, nSamplesPerSec = Rate,
                    wBitsPerSample = 16, nBlockAlign = 2, nAvgBytesPerSec = Rate * 2, cbSize = 0
                };
                int rc = waveInOpen(out _handle, deviceIndex, ref fmt, IntPtr.Zero, IntPtr.Zero, 0);
                if (rc != 0)
                {
                    // Try WAVE_MAPPER (-1) as fallback for default recording device
                    rc = waveInOpen(out _handle, -1, ref fmt, IntPtr.Zero, IntPtr.Zero, 0);
                }
                if (rc != 0) { _handle = IntPtr.Zero; Session.Log.LogWarning("waveInOpen failed: " + rc); return false; }

                int headerSize = Marshal.SizeOf<WaveHdr>();
                _headers = new IntPtr[BufferCount];
                _buffers = new IntPtr[BufferCount];
                for (int i = 0; i < BufferCount; i++)
                {
                    _buffers[i] = Marshal.AllocHGlobal(BufferBytes);
                    _headers[i] = Marshal.AllocHGlobal(headerSize);
                    var hdr = new WaveHdr { lpData = _buffers[i], dwBufferLength = BufferBytes };
                    Marshal.StructureToPtr(hdr, _headers[i], false);
                    waveInPrepareHeader(_handle, _headers[i], headerSize);
                    waveInAddBuffer(_handle, _headers[i], headerSize);
                }
                int startRc = waveInStart(_handle);
                if (startRc != 0) { Session.Log.LogWarning("waveInStart failed: " + startRc); Stop(); return false; }
                Session.Log.LogInfo($"WaveIn started: device {deviceIndex} ({NameAt(deviceIndex)})");
                return true;
            }
            catch (Exception e) { Session.Log.LogWarning("waveIn: " + e.Message); return false; }
        }

        public static void Stop()
        {
            if (_handle == IntPtr.Zero) return;
            int headerSize = Marshal.SizeOf<WaveHdr>();
            try { waveInStop(_handle); waveInReset(_handle); } catch { }
            if (_headers != null)
                foreach (var h in _headers) { try { waveInUnprepareHeader(_handle, h, headerSize); } catch { } }
            try { waveInClose(_handle); } catch { }
            if (_headers != null)
                foreach (var h in _headers) { try { Marshal.FreeHGlobal(h); } catch { } }
            if (_buffers != null)
                foreach (var b in _buffers) { try { Marshal.FreeHGlobal(b); } catch { } }
            _handle = IntPtr.Zero;
            _headers = null;
            _buffers = null;
            lock (Gate) Pending.Clear();
        }

        public static void Pump()
        {
            if (_handle == IntPtr.Zero || _headers == null) return;
            int headerSize = Marshal.SizeOf<WaveHdr>();
            for (int i = 0; i < _headers.Length; i++)
            {
                var hdr = Marshal.PtrToStructure<WaveHdr>(_headers[i]);
                // WHDR_DONE = 0x01 (was mistakenly checking 0x10 WHDR_INQUEUE!)
                if ((hdr.dwFlags & 0x01) == 0) continue;
                int bytes = (int)hdr.dwBytesRecorded;
                if (bytes > 0)
                {
                    var tmp = new short[bytes / 2];
                    Marshal.Copy(hdr.lpData, tmp, 0, tmp.Length);
                    lock (Gate) Pending.AddRange(tmp);
                }
                hdr.dwFlags &= ~0x01u; // clear WHDR_DONE, keep WHDR_PREPARED (0x02)
                hdr.dwBytesRecorded = 0;
                Marshal.StructureToPtr(hdr, _headers[i], false);
                waveInAddBuffer(_handle, _headers[i], headerSize);
            }
        }

        public static bool Take(float[] dst, int count)
        {
            lock (Gate)
            {
                if (Pending.Count < count) return false;
                for (int i = 0; i < count; i++) dst[i] = Pending[i] / 32768f;
                Pending.RemoveRange(0, count);
                return true;
            }
        }
    }
}
