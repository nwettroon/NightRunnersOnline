using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NightRunnersOnline.Core;

namespace NightRunnersOnline.Net
{
    public class ListedServer
    {
        public string Name;
        public string Code;
        public string Address;
        public int Players;
        public bool HasPassword;
        public int Ping;
    }

    /// <summary>LAN broadcast discovery + optional HTTP master server listing.</summary>
    public static class Discovery
    {
        public static readonly List<ListedServer> Lan = new();
        public static readonly List<ListedServer> PublicList = new();
        public static readonly List<ListedServer> Steam = new();
        public static bool Browsing;
        private static UdpClient _udp;
        private static CancellationTokenSource _cts;
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };
        public static string MasterUrl = "";

        public static void StartBrowsing()
        {
            if (Browsing) return;
            Browsing = true;
            Lan.Clear();
            PublicList.Clear();
            _cts = new CancellationTokenSource();
            try
            {
                _udp = new UdpClient();
                _udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
                _udp.EnableBroadcast = true;
            }
            catch (Exception e) { Session.Log.LogWarning(e.Message); }
            _ = Task.Run(() => LanLoop(_cts.Token));
            _ = Task.Run(() => MasterLoop(_cts.Token));
        }

        public static void StopBrowsing()
        {
            Browsing = false;
            _cts?.Cancel();
            try { _udp?.Close(); } catch { }
            _udp = null;
        }

        private static async Task LanLoop(CancellationToken token)
        {
            var sender = new UdpClient { EnableBroadcast = true };
            try
            {
                while (!token.IsCancellationRequested)
                {
                    byte[] query = Encoding.UTF8.GetBytes("NRPO?");
                    var sw = Stopwatch.StartNew();
                    try { await sender.SendAsync(query, query.Length, new IPEndPoint(IPAddress.Broadcast, Const.LanQueryPort)); }
                    catch { }

                    var deadline = DateTime.UtcNow.AddSeconds(3);
                    while (!token.IsCancellationRequested && DateTime.UtcNow < deadline && _udp != null)
                    {
                        var recv = _udp.ReceiveAsync(token).AsTask();
                        if (await Task.WhenAny(recv, Task.Delay(250, token)) != recv) continue;
                        int pingMs = (int)Math.Clamp(sw.ElapsedMilliseconds, 1, 999);
                        string text = Encoding.UTF8.GetString(recv.Result.Buffer);
                        if (!text.StartsWith("NRPH|")) continue;
                        var parts = text.Split('|');
                        if (parts.Length < 6) continue;
                        var entry = new ListedServer
                        {
                            Name = parts[1],
                            Players = int.TryParse(parts[2], out int pl) ? pl : 0,
                            Address = parts[3],
                            HasPassword = parts[4] == "1",
                            Code = parts[5],
                            Ping = pingMs
                        };
                        var existing = Lan.Find(x => x.Code == entry.Code);
                        if (existing == null) Lan.Add(entry);
                        else { existing.Ping = pingMs; existing.Players = entry.Players; existing.Name = entry.Name; }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Session.Log.LogWarning("LAN: " + e.Message); }
            finally { try { sender.Close(); } catch { } }
        }

        private static async Task MasterLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                if (!string.IsNullOrWhiteSpace(MasterUrl))
                {
                    try
                    {
                        string json = await Http.GetStringAsync(MasterUrl.TrimEnd('/') + "/list", token);
                        var list = JsonSerializer.Deserialize<List<MasterEntry>>(json);
                        PublicList.Clear();
                        foreach (var e in list ?? new List<MasterEntry>())
                            PublicList.Add(new ListedServer
                            {
                                Name = e.name, Code = e.code, Players = e.players,
                                HasPassword = e.password, Ping = e.ping
                            });
                    }
                    catch (Exception e) { Session.Log.LogDebug("master list: " + e.Message); }
                }
                try { await Task.Delay(5000, token); } catch { return; }
            }
        }

        public class MasterEntry
        {
            public string name { get; set; }
            public string code { get; set; }
            public int players { get; set; }
            public bool password { get; set; }
            public int ping { get; set; }
        }

        // ---------------- host side ----------------

        private static CancellationTokenSource _publishCts;

        public static void StartPublishing(int port)
        {
            StopPublishing();
            _publishCts = new CancellationTokenSource();
            _ = Task.Run(() => LanResponder(port, _publishCts.Token));
            _ = Task.Run(() => PublishLoop(port, _publishCts.Token));
        }

        public static void StopPublishing()
        {
            _publishCts?.Cancel();
            _publishCts = null;
        }

        private static async Task LanResponder(int port, CancellationToken token)
        {
            UdpClient listener = null;
            try
            {
                listener = new UdpClient();
                listener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                listener.Client.Bind(new IPEndPoint(IPAddress.Any, Const.LanQueryPort));
                while (!token.IsCancellationRequested)
                {
                    var result = await listener.ReceiveAsync(token);
                    string text = Encoding.UTF8.GetString(result.Buffer);
                    if (!text.StartsWith("NRPO")) continue;
                    string ip = NetworkMigration.LocalIp();
                    string code = Session.EncodeCode(ip, port);
                    byte[] reply = Encoding.UTF8.GetBytes(
                        $"NRPH|{Session.MyName}|{Session.Players.Count}/{Const.MaxPlayers}|{ip}:{port}|{(Session.Password.Length > 0 ? 1 : 0)}|{code}");
                    await listener.SendAsync(reply, reply.Length, result.RemoteEndPoint);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Session.Log.LogDebug("LAN responder: " + e.Message); }
            finally { try { listener?.Close(); } catch { } }
        }

        private static async Task PublishLoop(int port, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                if (Session.IsPublic && !string.IsNullOrWhiteSpace(MasterUrl))
                {
                    try
                    {
                        string code = Session.EncodeCode(NetworkMigration.LocalIp(), port);
                        string json = JsonSerializer.Serialize(new
                        {
                            code,
                            name = Session.MyName,
                            players = Session.Players.Count,
                            password = Session.Password.Length > 0,
                            port
                        });
                        await Http.PostAsync(MasterUrl.TrimEnd('/') + "/publish",
                            new StringContent(json, Encoding.UTF8, "application/json"), token);
                        Session.Log.LogInfo("تم نشر السيرفر في القائمة العامة");
                    }
                    catch (Exception e) { Session.Log.LogDebug("publish: " + e.Message); }
                }
                try { await Task.Delay(6000, token); } catch { return; }
            }
        }
    }
}
