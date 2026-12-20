using System;
using NightRunnersOnline.Core;
using NightRunnersOnline.Voice;

namespace NightRunnersOnline.Net
{
    /// <summary>High level session actions shared by the UI and hotkeys.</summary>
    public static class NetActions
    {
        public static Action OnSessionChanged;

        public static void HostDirect(string password, bool isPublic)
        {
            if (Session.InSession) Leave();
            int port = FindFreePort();
            if (port <= 0) { Session.Fail("No free UDP port available."); return; }

            Session.Password = password ?? "";
            Session.IsPublic = isPublic;
            Session.Log.LogInfo($"استضافة: بورت {port} عام={isPublic} ماستر={(string.IsNullOrWhiteSpace(Discovery.MasterUrl) ? "لا" : Discovery.MasterUrl)}");
            Session.LeaderGuid = Session.MyGuid;
            Session.IsLeader = true;
            Session.Players.Clear();
            Session.States.Clear();
            Session.Players[Session.MyGuid] = new PlayerInfo { Guid = Session.MyGuid, Name = Session.MyName, IsLeader = true };

            if (!NetHub.Instance.StartHost(port, Session.Password, isPublic))
            {
                Session.Reset();
                return;
            }
            Session.State = SessionState.Hosting;
            Session.SessionCode = Session.EncodeCode(NetworkMigration.LocalIp(), port);
            Session.Say("Server running. Code: " + Session.SessionCode, 12f);
            PublicIp.Refresh(ip =>
            {
                if (Session.State != SessionState.Hosting) return;
                Session.SessionCode = Session.EncodeCode(ip, port);
                Session.Say("Public code: " + Session.SessionCode, 15f);
            });
            Upnp.Open(port);
            Discovery.StartPublishing(port);
            OnSessionChanged?.Invoke();
        }

        public static void Leave()
        {
            Discovery.StopPublishing();
            Upnp.Close();
            NetHub.Instance?.Shutdown();
            VoiceChat.ClearAll();
            Session.Reset();
            OnSessionChanged?.Invoke();
        }

        public static void JoinDirect(string code, string password)
        {
            if (!Session.DecodeCode(code, out string ip, out int port))
            {
                Session.Fail("Invalid code: " + code);
                return;
            }
            Session.Log.LogInfo($"محاولة اتصال {ip}:{port}");
            if (Session.InSession) Leave();
            Session.Password = password ?? "";
            try
            {
                NetHub.Instance.Join(ip, port, Session.Password, code);
            }
            catch (Exception e) { Session.Fail("Connection error: " + e.Message); }
            OnSessionChanged?.Invoke();
        }

        private static int FindFreePort()
        {
            for (int i = 0; i < Const.PortRange; i++)
            {
                int port = Const.DefaultPort + i;
                try
                {
                    var probe = new System.Net.Sockets.UdpClient(port);
                    probe.Close();
                    return port;
                }
                catch { }
            }
            return 0;
        }
    }
}


