using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NightRunnersOnline.Core;

namespace NightRunnersOnline.Net
{
    /// <summary>
    /// Keeps the session alive when the leader disappears: remaining players ping each other
    /// directly and the one with the best latency takes over automatically.
    /// </summary>
    public static class NetworkMigration
    {
        private const int AnnouncePort = 27101;
        private const int NewHostPort = 27102;
        private const int ProbeCount = 4;
        private static UdpClient _udp;
        private static bool _running;
        private static string _takenIp;
        private static int _takenPort;
        private static readonly Dictionary<string, int> Sums = new();

        public static void Begin(NetHub hub)
        {
            if (_running) return;
            _running = true;
            _takenIp = null;
            Sums.Clear();
            try
            {
                _udp = new UdpClient { EnableBroadcast = true };
                _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _udp.Client.Bind(new IPEndPoint(IPAddress.Any, AnnouncePort));
            }
            catch (Exception e)
            {
                Session.Log.LogWarning("تعذر بدء الاستماع للترحيل: " + e.Message);
                _udp = null;
            }
            _ = Task.Run(() => Run(hub));
        }

        private static async Task Run(NetHub hub)
        {
            try
            {
                var candidates = Session.Players.Values
                    .Where(p => p.Guid != Session.MyGuid && !string.IsNullOrEmpty(p.Endpoint))
                    .Select(p => p.Endpoint).ToList();

                int sum = 0;
                using var cts = new CancellationTokenSource();
                if (_udp != null) _ = Task.Run(() => Listen(hub, cts.Token));

                foreach (string ep in candidates)
                {
                    if (_takenIp != null) break;
                    int rtt = await ProbeAsync(ep, cts.Token);
                    sum += rtt == int.MaxValue ? 3000 : rtt;
                }
                if (_takenIp != null) { cts.Cancel(); return; }

                // share our total so every peer can compare fairly
                byte[] mine = Encoding.UTF8.GetBytes($"SUM|{Session.MyGuid}|{sum}");
                foreach (string ep in candidates)
                {
                    if (!TrySplit(ep, out string pip, out _)) continue;
                    try { await _udp.SendAsync(mine, mine.Length, new IPEndPoint(IPAddress.Parse(pip), AnnouncePort)); }
                    catch { }
                }

                await Task.Delay(900);
                if (_takenIp != null) { cts.Cancel(); return; }

                bool iAmBest = !Sums.Any(kv =>
                    kv.Value < sum || (kv.Value == sum && string.CompareOrdinal(kv.Key, Session.MyGuid) < 0));

                if (!iAmBest)
                {
                    await Task.Delay(4000);
                    cts.Cancel();
                    if (_takenIp == null)
                        MainThread.Enqueue(() => Session.Fail("تعذر الترحيل، أعد الاتصال يدويًا"));
                    return;
                }

                cts.Cancel();
                MainThread.Enqueue(() => BecomeHost(hub, candidates));
            }
            catch (Exception e) { Session.Log.LogError(e); }
            finally { _running = false; }
        }

        private static async Task Listen(NetHub hub, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var result = await _udp.ReceiveAsync(token);
                    string text = Encoding.UTF8.GetString(result.Buffer);
                    if (text.StartsWith("SUM|"))
                    {
                        string[] p = text.Split('|');
                        if (p.Length >= 3 && int.TryParse(p[2], out int value)) Sums[p[1]] = value;
                        continue;
                    }
                    if (!text.StartsWith("MIG|")) continue;
                    string[] mig = text.Split('|');
                    if (mig.Length < 3) continue;
                    int port = int.TryParse(mig[2], out int prt) ? prt : NewHostPort;
                    string ip = mig[1];
                    MainThread.Enqueue(() => hub.FinishMigration(ip, port));
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Session.Log.LogWarning("ترحيل: " + e.Message); }
        }

        private static async Task<int> ProbeAsync(string endpoint, CancellationToken token)
        {
            if (!TrySplit(endpoint, out string ip, out _)) return int.MaxValue;
            int best = int.MaxValue;
            try
            {
                using var sock = new UdpClient();
                var target = new IPEndPoint(IPAddress.Parse(ip), AnnouncePort);
                byte[] probe = Encoding.UTF8.GetBytes("PING|" + Session.MyGuid);
                for (int i = 0; i < ProbeCount; i++)
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    await sock.SendAsync(probe, probe.Length, target);
                    var recv = sock.ReceiveAsync();
                    if (await Task.WhenAny(recv, Task.Delay(700, token)) == recv)
                        best = Math.Min(best, (int)sw.ElapsedMilliseconds);
                }
            }
            catch { }
            return best;
        }

        private static async void BecomeHost(NetHub hub, List<string> peers)
        {
            try { _udp?.Close(); } catch { }
            _udp = null;

            Session.Players.Clear();
            Session.States.Clear();
            Session.State = SessionState.Hosting;
            Session.HostPort = NewHostPort;
            Session.LeaderGuid = Session.MyGuid;
            Session.IsLeader = true;
            Session.Players[Session.MyGuid] = new PlayerInfo { Guid = Session.MyGuid, Name = Session.MyName, IsLeader = true };

            if (!hub.StartHost(NewHostPort, Session.Password, Session.IsPublic))
            {
                Session.Fail("تعذر الاستضافة البديلة");
                return;
            }
            Session.Say("أنت الليدر الجديد", 6f);

            string ip = LocalIp();
            byte[] msg = Encoding.UTF8.GetBytes($"MIG|{ip}|{NewHostPort}");
            foreach (string ep in peers)
            {
                if (!TrySplit(ep, out string pip, out _)) continue;
                try
                {
                    using var sock = new UdpClient();
                    await sock.SendAsync(msg, msg.Length, new IPEndPoint(IPAddress.Parse(pip), AnnouncePort));
                }
                catch { }
            }
        }

        public static void ReceivedAnnounce(string ip, int port) { _takenIp = ip; _takenPort = port; }

        public static string LocalIp()
        {
            try
            {
                using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                sock.Connect("8.8.8.8", 65530);
                return (sock.LocalEndPoint as IPEndPoint)?.Address.ToString() ?? "127.0.0.1";
            }
            catch { return "127.0.0.1"; }
        }

        private static bool TrySplit(string endpoint, out string ip, out int port)
        {
            ip = null; port = 0;
            if (string.IsNullOrEmpty(endpoint)) return false;
            int idx = endpoint.LastIndexOf(':');
            if (idx <= 0) return false;
            ip = endpoint.Substring(0, idx);
            return int.TryParse(endpoint.Substring(idx + 1), out port);
        }
    }
}
