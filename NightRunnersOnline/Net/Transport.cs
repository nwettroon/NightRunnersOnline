using System.Collections.Generic;
using NightRunnersOnline.Core;
using NightRunnersOnline.Voice;

namespace NightRunnersOnline.Net
{
    /// <summary>Chooses the transport: Steam P2P when available, otherwise direct UDP.</summary>
    public static class Transport
    {
        public static bool UseSteam => SteamNet.Ready;

        public static void Host(string password, bool isPublic)
        {
            if (UseSteam) SteamNet.Instance.Host(password, isPublic);
            else NetActions.HostDirect(password, isPublic);
        }

        public static void Join(string code, string password)
        {
            if (UseSteam) SteamNet.Instance.Join(code, password);
            else NetActions.JoinDirect(code, password);
        }

        public static void Leave()
        {
            SteamNet.Instance?.Leave();
            NetActions.Leave();
        }

        public static void SendState(PlayerState st)
        {
            if (UseSteam) SteamNet.Instance?.SendState(st);
            else NetHub.Instance?.SendState(st);
        }

        public static void SendVoice(int seq, byte[] data, int len)
        {
            if (UseSteam) SteamNet.Instance?.SendVoice(data, len);
            else NetHub.Instance?.SendVoice(seq, data, len);
        }

        public static void Kick(string guid)
        {
            if (UseSteam) SteamNet.Instance?.Kick(guid);
            else NetHub.Instance?.Kick(guid);
        }

        public static void TransferLeader(string guid)
        {
            if (UseSteam) SteamNet.Instance?.TransferLeader(guid);
            else NetHub.Instance?.SendLeaderTransfer(guid);
        }

        public static void Poll()
        {
            if (UseSteam) SteamNet.Instance?.Poll();
            NetHub.Instance?.Poll();
        }

        public static bool SupportsList => UseSteam;

        public static void RequestList()
        {
            if (UseSteam) SteamNet.Instance?.RequestList();
            else Discovery.StartBrowsing();
        }

        public static void SetPublic(bool isPublic)
        {
            Session.IsPublic = isPublic;
            if (UseSteam) SteamNet.Instance?.SetPublic(isPublic);
        }

        public static void SendRace(Op op, System.Action<System.IO.BinaryWriter> write, string to, bool reliable = true)
        {
            using var ms = new System.IO.MemoryStream(1024);
            using (var w = new System.IO.BinaryWriter(ms)) write?.Invoke(w);
            byte[] payload = ms.ToArray();
            if (UseSteam) SteamNet.Instance?.SendRace(op, payload, to, reliable);
            else NetHub.Instance?.SendRace(op, payload, to, reliable);
        }

        public static void SendAppearance(byte[] payload, string to = null)
        {
            if (UseSteam) SteamNet.Instance?.SendAppearance(payload, to);
            else NetHub.Instance?.SendAppearance(payload);
        }

        public static void SendLiveryChunk(uint liveryHash, ushort chunkIdx, ushort totalChunks, byte[] chunk, int offset, int count, string to = null)
        {
            if (UseSteam) SteamNet.Instance?.SendLiveryChunk(liveryHash, chunkIdx, totalChunks, chunk, offset, count, to);
            else NetHub.Instance?.SendLiveryChunk(liveryHash, chunkIdx, totalChunks, chunk, offset, count);
        }

        public static void SendDonate(string to, int amount)
        {
            if (UseSteam) SteamNet.Instance?.SendDonate(to, amount);
            else NetHub.Instance?.SendDonate(to, amount);
        }

        public static void SendWeather(byte mode)
        {
            if (UseSteam) SteamNet.Instance?.SendWeather(mode);
            else NetHub.Instance?.SendWeather(mode);
        }

        public static void SendTraffic(byte[] payload)
        {
            if (UseSteam) SteamNet.Instance?.SendTraffic(payload);
            else NetHub.Instance?.SendTraffic(payload);
        }

        public static void SendFeature(FeatureOp subOp, System.Action<System.IO.BinaryWriter> write, string to = null, bool reliable = true)
        {
            using var ms = new System.IO.MemoryStream(256);
            using (var w = new System.IO.BinaryWriter(ms)) write?.Invoke(w);
            byte[] payload = ms.ToArray();
            if (UseSteam) SteamNet.Instance?.SendFeature(subOp, payload, to, reliable);
            else NetHub.Instance?.SendFeature(subOp, payload, to, reliable);
        }

        public static bool CanOpenSteamInvite => UseSteam && SteamNet.Instance != null && Session.InSession;
        public static void OpenSteamInviteOverlay()
        {
            if (UseSteam) SteamNet.Instance?.OpenInviteOverlay();
        }
    }
}
