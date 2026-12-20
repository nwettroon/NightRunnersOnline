using System;
using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;

namespace NightRunnersOnline.Core
{
    public enum SessionState { Offline, Hosting, Joining, Connected }

    public class PlayerInfo
    {
        public string Guid;
        public string Name;
        public string Endpoint;     // ip:port for leader migration
        public int Rtt;
        public bool MutedByMe;
        public bool IsLeader;
        public ulong SteamId;
    }

    public class PlayerState
    {
        public Vector3 Position;
        public Quaternion Rotation = Quaternion.identity;
        public Vector3 Velocity;
        public Vector3 AngularVelocity;
        public float Steer;
        public float Gas;
        public float Brake;
        public byte Gear;
        public float Rpm;
        public Net.CarFlags Flags;
        public string CarName;
        public uint Seq;
        public double Time;
    }

    /// <summary>Shared, main-thread-owned session state.</summary>
    public static class Session
    {
        public static ManualLogSource Log;
        public static string MyGuid = Guid.NewGuid().ToString("N");
        public static readonly string Instance = Guid.NewGuid().ToString("N");
        public static string MyName = "Driver";
        public static string MySteamId = "";

        public static SessionState State = SessionState.Offline;
        public static string SessionCode = "";
        public static string Password = "";
        public static bool IsPublic;
        public static bool IsLeader;
        public static string LeaderGuid = "";
        public static int HostPort;
        public static readonly Dictionary<string, PlayerInfo> Players = new();
        public static readonly Dictionary<string, PlayerState> States = new();
        public static readonly Dictionary<string, double> LastSeen = new();
        public static string LastError = "";
        public static string Notice = "";
        public static double NoticeUntil;

        public static bool InSession => State == SessionState.Hosting || State == SessionState.Connected;

        public static bool IsLocalLeader => IsLeader && MyGuid == LeaderGuid;

        public static void Reset()
        {
            State = SessionState.Offline;
            SessionCode = "";
            IsLeader = false;
            LeaderGuid = "";
            Players.Clear();
            States.Clear();
            LastSeen.Clear();
            IsPublic = false;
            Password = "";
        }

        public static void Say(string msg, float seconds = 4f)
        {
            Notice = msg;
            NoticeUntil = Time.realtimeSinceStartup + seconds;
            Log?.LogInfo(msg);
        }

        public static void Fail(string msg)
        {
            LastError = msg;
            Say(msg, 6f);
        }

        public static string EncodeCode(string ip, int port)
        {
            byte[] bytes = System.Text.Encoding.ASCII.GetBytes(ip + ":" + port);
            return Base32.Encode(bytes);
        }

        public static bool DecodeCode(string code, out string ip, out int port)
        {
            ip = null; port = 0;
            if (string.IsNullOrWhiteSpace(code)) return false;
            code = code.Trim().Replace(" ", "").ToUpperInvariant();
            try
            {
                string raw = System.Text.Encoding.ASCII.GetString(Base32.Decode(code));
                int idx = raw.LastIndexOf(':');
                if (idx <= 0) return false;
                ip = raw.Substring(0, idx);
                return int.TryParse(raw.Substring(idx + 1), out port) && port > 0;
            }
            catch { return false; }
        }
    }

    public static class Base32
    {
        private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

        public static string Encode(byte[] data)
        {
            var sb = new System.Text.StringBuilder();
            int bits = 0, value = 0;
            foreach (byte b in data)
            {
                value = (value << 8) | b;
                bits += 8;
                while (bits >= 5)
                {
                    sb.Append(Alphabet[(value >> (bits - 5)) & 31]);
                    bits -= 5;
                }
            }
            if (bits > 0) sb.Append(Alphabet[(value << (5 - bits)) & 31]);
            return sb.ToString();
        }

        public static byte[] Decode(string text)
        {
            var output = new List<byte>();
            int bits = 0, value = 0;
            foreach (char c in text)
            {
                int idx = Alphabet.IndexOf(c);
                if (idx < 0) continue;
                value = (value << 5) | idx;
                bits += 5;
                if (bits >= 8)
                {
                    output.Add((byte)((value >> (bits - 8)) & 255));
                    bits -= 8;
                }
            }
            return output.ToArray();
        }
    }
}


