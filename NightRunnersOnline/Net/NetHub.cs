using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using NightRunnersOnline.Core;
using UnityEngine;

namespace NightRunnersOnline.Net
{
    public static class NetEvents
    {
        public static Action<string, string> PlayerAdded;      // guid, name
        public static Action<string> PlayerRemoved;
        public static Action<string> LeaderChanged;
        public static Action SessionEnded;
        public static Action<string, PlayerState, double> StateReceived;
        public static Action<string, byte[], int> VoiceReceived;
        public static Action<Op, string, byte[]> RaceReceived; // op, fromGuid, payload
        public static Action<string, byte[]> AppearanceReceived; // fromGuid, payload
        public static Action<string, uint, ushort, ushort, byte[]> LiveryChunkReceived; // fromGuid, hash, idx, total, chunk
        public static Action<string, int> DonateReceived; // fromGuid, amount
        public static Action<byte> WeatherReceived; // WeatherMode
        public static Action<byte[]> TrafficReceived; // host-authoritative NPC traffic
        public static Action<FeatureOp, string, byte[]> FeatureReceived; // subOp, fromGuid, payload
    }

    /// <summary>Owns LiteNetLib sockets for hosting and for joining a host.</summary>
    public class NetHub
    {
        private NetManager _hostNet;
        private EventBasedNetListener _hostListener;
        private readonly Dictionary<string, NetPeer> _peers = new();
        private readonly Dictionary<NetPeer, string> _peerGuids = new();
        private NetManager _clientNet;
        private NetPeer _hostPeer;
        private bool _migrating;
        private bool _suppressEndEvent;

        public static NetHub Instance { get; private set; }
        public static void Create() => Instance = new NetHub();

        // ---------------- hosting ----------------

        public bool StartHost(int port, string password, bool isPublic)
        {
            StopHostSocket();
            var listener = new EventBasedNetListener();
            var net = new NetManager(listener) { AutoRecycle = true, UpdateTime = 15, PingInterval = 500 };
            if (!net.Start(port))
            {
                Session.Fail($"Could not open port {port}");
                return false;
            }
            Session.HostPort = port;
            string key = "nrp:" + (password ?? "");

            listener.ConnectionRequestEvent += req =>
            {
                if (Session.Players.Count + 1 >= Const.MaxPlayers) { req.Reject(); return; }
                req.AcceptIfKey(key);
            };

            listener.PeerConnectedEvent += peer =>
            {
                _peerGuids[peer] = null;
                Session.Log.LogInfo($"اتصال خام من {peer.Address}:{peer.Port}");
            };

            listener.PeerDisconnectedEvent += (peer, info) =>
            {
                if (!_peerGuids.TryGetValue(peer, out string guid) || guid == null) return;
                _peers.Remove(guid);
                _peerGuids.Remove(peer);
                string name = Session.Players.TryGetValue(guid, out var pi) ? pi.Name : guid;
                if (Session.Players.Remove(guid))
                {
                    Session.States.Remove(guid);
                    Session.LastSeen.Remove(guid);
                    NetEvents.PlayerRemoved?.Invoke(guid);
                    BroadcastRemove(guid);
                    Session.Say($"{name} left");
                }
                if (Session.LeaderGuid == guid) PickNewLeaderOnHost();
            };

            listener.NetworkReceiveEvent += (peer, reader, channel, method) => OnHostReceive(peer, reader);
            listener.NetworkLatencyUpdateEvent += (peer, latency) =>
            {
                if (_peerGuids.TryGetValue(peer, out string guid) && guid != null &&
                    Session.Players.TryGetValue(guid, out var info)) info.Rtt = latency;
            };

            _hostListener = listener;
            _hostNet = net;
            _migrating = false;
            return true;
        }

        public void StopHostSocket()
        {
            if (_hostNet == null) return;
            _hostNet.Stop();
            _hostNet = null;
            _hostListener = null;
            _peers.Clear();
            _peerGuids.Clear();
        }

        private void OnHostReceive(NetPeer peer, NetDataReader reader)
        {
            if (!ReadOp(reader, out Op op)) return;
            Session.Log.LogDebug($"host recv {op} from {peer.Address}");
            switch (op)
            {
                case Op.Hello: HandleHello(peer, reader); break;
                case Op.State:
                    if (_peerGuids.TryGetValue(peer, out string g) && g != null)
                    {
                        try
                        {
                            var st = ReadState(reader);
                            if (st == null) return;
                            StoreState(g, st);
                            RelayState(g, reader);
                        }
                        catch (Exception e) { Session.Log.LogError("host state: " + e.Message); }
                    }
                    break;
                case Op.Voice:
                    if (_peerGuids.TryGetValue(peer, out string vg) && vg != null)
                    {
                        int seq = reader.GetInt();
                        int len = reader.GetUShort();
                        byte[] data = new byte[len];
                        reader.GetBytes(data, 0, len);
                        NetEvents.VoiceReceived?.Invoke(vg, data, len);
                        RelayVoice(vg, seq, data, len);
                    }
                    break;
                case Op.LeaderAction: HandleLeaderAction(reader); break;
                case Op.CarAppearance:
                    if (_peerGuids.TryGetValue(peer, out string ag) && ag != null)
                    {
                        int len = reader.GetUShort();
                        byte[] payload = new byte[len];
                        if (len > 0) reader.GetBytes(payload, 0, len);
                        NetEvents.AppearanceReceived?.Invoke(ag, payload);
                        RelayAppearance(ag, payload);
                    }
                    break;
                case Op.CarLiveryChunk:
                    if (_peerGuids.TryGetValue(peer, out string lg) && lg != null)
                    {
                        uint hash = reader.GetUInt();
                        ushort idx = reader.GetUShort();
                        ushort total = reader.GetUShort();
                        int len = reader.GetUShort();
                        byte[] chunk = new byte[len];
                        if (len > 0) reader.GetBytes(chunk, 0, len);
                        NetEvents.LiveryChunkReceived?.Invoke(lg, hash, idx, total, chunk);
                        RelayLiveryChunk(lg, hash, idx, total, chunk, 0, len);
                    }
                    break;
                case Op.Donate:
                    if (_peerGuids.TryGetValue(peer, out string dg) && dg != null)
                    {
                        string target = reader.GetString();
                        int amount = reader.GetInt();
                        if (target == Session.MyGuid)
                        {
                            NetEvents.DonateReceived?.Invoke(dg, amount);
                        }
                        else if (_peers.TryGetValue(target, out var dest))
                        {
                            var dw = new NetDataWriter();
                            dw.Put((byte)Op.Donate);
                            dw.Put(dg);
                            dw.Put(amount);
                            dest.Send(dw, DeliveryMethod.ReliableOrdered);
                        }
                    }
                    break;
                case Op.Weather:
                    if (_peerGuids.TryGetValue(peer, out string wg) && wg != null && wg == Session.LeaderGuid)
                    {
                        byte mode = reader.GetByte();
                        NetEvents.WeatherReceived?.Invoke(mode);
                        RelayWeather(wg, mode);
                    }
                    break;
                case Op.RaceInvite:
                case Op.RaceAccept:
                case Op.RaceDecline:
                case Op.RaceStart:
                case Op.RaceProgress:
                case Op.RaceFinish:
                case Op.RaceCancel:
                    if (_peerGuids.TryGetValue(peer, out string rg) && rg != null)
                    {
                        string target = reader.GetString();
                        int len = reader.GetUShort();
                        byte[] payload = new byte[len];
                        if (len > 0) reader.GetBytes(payload, 0, len);
                        var method = op == Op.RaceProgress ? DeliveryMethod.Unreliable : DeliveryMethod.ReliableOrdered;
                        if (string.IsNullOrEmpty(target) || target == Session.MyGuid)
                        {
                            NetEvents.RaceReceived?.Invoke(op, rg, payload);
                        }
                        if (string.IsNullOrEmpty(target))
                        {
                            RelayRace(op, rg, payload, method);
                        }
                        else if (target != Session.MyGuid && _peers.TryGetValue(target, out var dest))
                        {
                            SendRacePacket(dest, op, rg, payload, method);
                        }
                    }
                    break;
                case Op.FeatureMsg:
                    if (_peerGuids.TryGetValue(peer, out string fg) && fg != null)
                    {
                        var subOp = (FeatureOp)reader.GetByte();
                        string target = reader.GetString();
                        byte rel = reader.GetByte();
                        int len = reader.GetUShort();
                        byte[] payload = new byte[len];
                        if (len > 0) reader.GetBytes(payload, 0, len);
                        var method = rel != 0 ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable;
                        if (string.IsNullOrEmpty(target) || target == Session.MyGuid)
                            NetEvents.FeatureReceived?.Invoke(subOp, fg, payload);
                        if (string.IsNullOrEmpty(target))
                            RelayFeature(subOp, fg, payload, method);
                        else if (target != Session.MyGuid && _peers.TryGetValue(target, out var fdest))
                            SendFeaturePacket(fdest, subOp, fg, payload, method);
                    }
                    break;
            }
        }

        private void HandleHello(NetPeer peer, NetDataReader reader)
        {
            ushort ver = reader.GetUShort();
            if (ver != Const.ProtocolVersion)
            {
                peer.Disconnect(new[] { Const.KickReasonVersion });
                Session.Say("A player with a different mod version tried to join. They need to update.", 6f);
                return;
            }
            string guid = reader.GetString();
            string name = reader.GetString();
            string endpoint = $"{peer.Address}:{peer.Port}";

            _peerGuids[peer] = guid;
            _peers[guid] = peer;
            Session.Players[guid] = new PlayerInfo { Guid = guid, Name = name, Endpoint = endpoint };
            Session.Log.LogInfo($"انضم: {name} ({guid})");
            BroadcastJoin(guid, name);
            NetEvents.PlayerAdded?.Invoke(guid, name);

            var w = new NetDataWriter();
            w.Put((byte)Op.Welcome);
            w.Put(Session.MyGuid);
            w.Put(Session.LeaderGuid);
            w.Put((byte)Session.Players.Count);
            foreach (var p in Session.Players.Values)
            {
                w.Put(p.Guid);
                w.Put(p.Name);
                w.Put(p.Endpoint ?? "");
            }
            peer.Send(w, DeliveryMethod.ReliableOrdered);
        }

        private void HandleLeaderAction(NetDataReader reader)
        {
            var type = (LeaderActionType)reader.GetByte();
            string target = reader.GetString();
            if (type == LeaderActionType.Transfer && Session.Players.ContainsKey(target)) SetLeader(target);
        }

        public void Kick(string guid)
        {
            if (!_peers.TryGetValue(guid, out var peer)) return;
            var w = new NetDataWriter();
            w.Put((byte)Op.Kick);
            peer.Send(w, DeliveryMethod.ReliableOrdered);
            peer.Disconnect();
        }

        public void SetLeader(string guid)
        {
            if (!Session.Players.ContainsKey(guid)) return;
            Session.LeaderGuid = guid;
            Session.IsLeader = guid == Session.MyGuid;
            foreach (var p in Session.Players.Values) p.IsLeader = p.Guid == guid;
            var w = new NetDataWriter();
            w.Put((byte)Op.LeaderChanged);
            w.Put(guid);
            foreach (var peer in _peers.Values) peer.Send(w, DeliveryMethod.ReliableOrdered);
            NetEvents.LeaderChanged?.Invoke(guid);
        }

        private void PickNewLeaderOnHost()
        {
            if (Session.Players.Count == 0) { EndSessionLocally(); return; }
            string best = null;
            int bestPing = int.MaxValue;
            foreach (var p in Session.Players.Values)
                if (p.Rtt >= 0 && p.Rtt < bestPing) { bestPing = p.Rtt; best = p.Guid; }
            best ??= Session.Players.Keys.First();
            SetLeader(best);
        }

        // ---------------- client ----------------

        public bool Join(string ip, int port, string password, string code)
        {
            DisconnectClient();
            var listener = new EventBasedNetListener();
            var net = new NetManager(listener) { AutoRecycle = true, UpdateTime = 15, PingInterval = 500 };
            if (!net.Start()) { Session.Fail("Could not start network."); return false; }

            listener.PeerConnectedEvent += peer =>
            {
                _hostPeer = peer;
                Session.Log.LogInfo($"متصل بالسيرفر {peer.Address}:{peer.Port}، إرسال الترحيب");
                var w = new NetDataWriter();
                w.Put((byte)Op.Hello);
                w.Put(Const.ProtocolVersion);
                w.Put(Session.MyGuid);
                w.Put(Session.MyName);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
                Session.State = SessionState.Connected;
                Session.SessionCode = code ?? Session.EncodeCode(ip, port);
            };

            listener.PeerDisconnectedEvent += (peer, info) =>
            {
                _hostPeer = null;
                Session.Log.LogInfo("انقطع الاتصال: " + info.Reason);
                if (_suppressEndEvent) return;
                bool wrongVersion = false;
                try { wrongVersion = info.AdditionalData != null && info.AdditionalData.AvailableBytes > 0 && info.AdditionalData.GetByte() == Const.KickReasonVersion; } catch { }
                if (wrongVersion)
                {
                    Session.Fail(Const.UpdateMessage);
                    Session.Reset();
                    NetEvents.SessionEnded?.Invoke();
                }
                else if (Session.State == SessionState.Joining)
                {
                    Session.Fail("Connection failed: " + info.Reason);
                    Session.Reset();
                    NetEvents.SessionEnded?.Invoke();
                }
                else BeginMigration();
            };

            listener.NetworkReceiveEvent += (peer, reader, channel, method) =>
            {
                try { OnClientReceive(reader); }
                catch (Exception e) { Session.Log.LogError("client recv: " + e.Message); }
            };

            _clientNet = net;
            Session.State = SessionState.Joining;
            net.Connect(ip, port, "nrp:" + (password ?? ""));
            return true;
        }

        private void OnClientReceive(NetDataReader reader)
        {
            if (!ReadOp(reader, out Op op)) return;
            Session.Log.LogDebug("recv " + op);
            switch (op)
            {
                case Op.Welcome: HandleWelcome(reader); break;
                case Op.PlayerJoined:
                {
                    string g = reader.GetString(), n = reader.GetString();
                    if (g == Session.MyGuid) break;
                    Session.Players[g] = new PlayerInfo { Guid = g, Name = n };
                    NetEvents.PlayerAdded?.Invoke(g, n);
                    break;
                }
                case Op.PlayerLeft:
                {
                    string g = reader.GetString();
                    Session.Players.Remove(g);
                    Session.States.Remove(g);
                    NetEvents.PlayerRemoved?.Invoke(g);
                    break;
                }
                case Op.LeaderChanged:
                {
                    string g = reader.GetString();
                    Session.LeaderGuid = g;
                    Session.IsLeader = g == Session.MyGuid;
                    foreach (var p in Session.Players.Values) p.IsLeader = p.Guid == g;
                    NetEvents.LeaderChanged?.Invoke(g);
                    break;
                }
                case Op.State:
                {
                    string g = reader.GetString();
                    var st = ReadState(reader);
                    if (st != null) StoreState(g, st);
                    break;
                }
                case Op.Voice:
                {
                    string g = reader.GetString();
                    reader.GetInt();
                    int len = reader.GetUShort();
                    byte[] data = new byte[len];
                    reader.GetBytes(data, 0, len);
                    NetEvents.VoiceReceived?.Invoke(g, data, len);
                    break;
                }
                case Op.Kick:
                    Session.Fail("You were kicked by the leader.");
                    _suppressEndEvent = true;
                    DisconnectClient();
                    _suppressEndEvent = false;
                    Session.Reset();
                    NetEvents.SessionEnded?.Invoke();
                    break;
                case Op.Migrate:
                    NetworkMigration.ReceivedAnnounce(reader.GetString(), reader.GetUShort());
                    break;
                case Op.CarAppearance:
                {
                    string from = reader.GetString();
                    int len = reader.GetUShort();
                    byte[] payload = new byte[len];
                    if (len > 0) reader.GetBytes(payload, 0, len);
                    NetEvents.AppearanceReceived?.Invoke(from, payload);
                    break;
                }
                case Op.CarLiveryChunk:
                {
                    string from = reader.GetString();
                    uint hash = reader.GetUInt();
                    ushort idx = reader.GetUShort();
                    ushort total = reader.GetUShort();
                    int len = reader.GetUShort();
                    byte[] chunk = new byte[len];
                    if (len > 0) reader.GetBytes(chunk, 0, len);
                    NetEvents.LiveryChunkReceived?.Invoke(from, hash, idx, total, chunk);
                    break;
                }
                case Op.FeatureMsg:
                {
                    var subOp = (FeatureOp)reader.GetByte();
                    string from = reader.GetString();
                    int len = reader.GetUShort();
                    byte[] payload = new byte[len];
                    if (len > 0) reader.GetBytes(payload, 0, len);
                    NetEvents.FeatureReceived?.Invoke(subOp, from, payload);
                    break;
                }
                case Op.Donate:
                {
                    string from = reader.GetString();
                    int amount = reader.GetInt();
                    NetEvents.DonateReceived?.Invoke(from, amount);
                    break;
                }
                case Op.Weather:
                    NetEvents.WeatherReceived?.Invoke(reader.GetByte());
                    break;
                case Op.TrafficSync:
                {
                    int len = reader.GetUShort();
                    byte[] payload = len > 0 ? new byte[len] : Array.Empty<byte>();
                    if (len > 0) reader.GetBytes(payload, 0, len);
                    NetEvents.TrafficReceived?.Invoke(payload);
                    break;
                }
                case Op.RaceInvite:
                case Op.RaceAccept:
                case Op.RaceDecline:
                case Op.RaceStart:
                case Op.RaceProgress:
                case Op.RaceFinish:
                case Op.RaceCancel:
                {
                    string from = reader.GetString();
                    int len = reader.GetUShort();
                    byte[] payload = new byte[len];
                    if (len > 0) reader.GetBytes(payload, 0, len);
                    NetEvents.RaceReceived?.Invoke(op, from, payload);
                    break;
                }
            }
        }

        private void HandleWelcome(NetDataReader reader)
        {
            reader.GetString(); // host's own guid (identity stays local)
            Session.LeaderGuid = reader.GetString();
            int count = reader.GetByte();
            for (int i = 0; i < count; i++)
            {
                string g = reader.GetString();
                string n = reader.GetString();
                string ep = reader.GetString();
                if (g == Session.MyGuid) continue;
                Session.Players[g] = new PlayerInfo { Guid = g, Name = n, Endpoint = ep };
                NetEvents.PlayerAdded?.Invoke(g, n);
            }
            Session.IsLeader = Session.LeaderGuid == Session.MyGuid;
            Session.State = SessionState.Connected;
            NetEvents.LeaderChanged?.Invoke(Session.LeaderGuid);
        }

        public void DisconnectClient()
        {
            if (_clientNet == null) return;
            _clientNet.Stop();
            _clientNet = null;
            _hostPeer = null;
        }

        private void EndSessionLocally()
        {
            Session.Reset();
            NetEvents.SessionEnded?.Invoke();
        }

        // ---------------- relay helpers (host only) ----------------

        private void BroadcastJoin(string guid, string name)
        {
            var w = new NetDataWriter();
            w.Put((byte)Op.PlayerJoined);
            w.Put(guid);
            w.Put(name);
            foreach (var kv in _peers)
                if (kv.Key != guid) kv.Value.Send(w, DeliveryMethod.ReliableOrdered);
        }

        private void BroadcastRemove(string guid)
        {
            var w = new NetDataWriter();
            w.Put((byte)Op.PlayerLeft);
            w.Put(guid);
            foreach (var peer in _peers.Values) peer.Send(w, DeliveryMethod.ReliableOrdered);
        }

        private void RelayState(string from, NetDataReader source)
        {
            var w = new NetDataWriter();
            w.Put((byte)Op.State);
            w.Put(from);
            int len = source.RawDataSize - source.Position;
            if (len > 0) w.Put(source.RawData, source.Position, len);
            foreach (var kv in _peers)
                if (kv.Key != from) kv.Value.Send(w, DeliveryMethod.Sequenced);
        }

        private void RelayVoice(string from, int seq, byte[] data, int len)
        {
            var w = new NetDataWriter();
            w.Put((byte)Op.Voice);
            w.Put(from);
            w.Put(seq);
            w.Put((ushort)len);
            w.Put(data, 0, len);
            foreach (var kv in _peers)
                if (kv.Key != from) kv.Value.Send(w, DeliveryMethod.Unreliable);
        }

        private void RelayAppearance(string from, byte[] payload)
        {
            var w = new NetDataWriter();
            w.Put((byte)Op.CarAppearance);
            w.Put(from);
            w.Put((ushort)payload.Length);
            if (payload.Length > 0) w.Put(payload, 0, payload.Length);
            foreach (var kv in _peers)
                if (kv.Key != from) kv.Value.Send(w, DeliveryMethod.ReliableOrdered);
        }

        public void SendAppearance(byte[] payload)
        {
            if (!Session.InSession) return;
            if (Session.State == SessionState.Connected)
            {
                var w = new NetDataWriter();
                w.Put((byte)Op.CarAppearance);
                w.Put((ushort)payload.Length);
                if (payload.Length > 0) w.Put(payload, 0, payload.Length);
                _hostPeer?.Send(w, DeliveryMethod.ReliableOrdered);
                return;
            }
            RelayAppearance(Session.MyGuid, payload);
        }

        private void RelayLiveryChunk(string from, uint hash, ushort idx, ushort total, byte[] chunk, int offset, int count)
        {
            var w = new NetDataWriter();
            w.Put((byte)Op.CarLiveryChunk);
            w.Put(from);
            w.Put(hash);
            w.Put(idx);
            w.Put(total);
            w.Put((ushort)count);
            if (count > 0) w.Put(chunk, offset, count);
            foreach (var kv in _peers)
                if (kv.Key != from) kv.Value.Send(w, DeliveryMethod.ReliableOrdered);
        }

        public void SendLiveryChunk(uint hash, ushort idx, ushort total, byte[] chunk, int offset, int count)
        {
            if (!Session.InSession) return;
            if (Session.State == SessionState.Connected)
            {
                var w = new NetDataWriter();
                w.Put((byte)Op.CarLiveryChunk);
                w.Put(hash);
                w.Put(idx);
                w.Put(total);
                w.Put((ushort)count);
                if (count > 0) w.Put(chunk, offset, count);
                _hostPeer?.Send(w, DeliveryMethod.ReliableOrdered);
                return;
            }
            RelayLiveryChunk(Session.MyGuid, hash, idx, total, chunk, offset, count);
        }

        private void RelayWeather(string from, byte mode)
        {
            var w = new NetDataWriter();
            w.Put((byte)Op.Weather);
            w.Put(mode);
            foreach (var kv in _peers)
                if (kv.Key != from) kv.Value.Send(w, DeliveryMethod.ReliableOrdered);
        }

        private static void SendFeaturePacket(NetPeer dest, FeatureOp subOp, string from, byte[] payload, DeliveryMethod method)
        {
            var w = new NetDataWriter();
            w.Put((byte)Op.FeatureMsg);
            w.Put((byte)subOp);
            w.Put(from);
            w.Put((ushort)payload.Length);
            if (payload.Length > 0) w.Put(payload, 0, payload.Length);
            dest.Send(w, method);
        }

        private void RelayFeature(FeatureOp subOp, string from, byte[] payload, DeliveryMethod method)
        {
            var w = new NetDataWriter();
            w.Put((byte)Op.FeatureMsg);
            w.Put((byte)subOp);
            w.Put(from);
            w.Put((ushort)payload.Length);
            if (payload.Length > 0) w.Put(payload, 0, payload.Length);
            foreach (var kv in _peers)
                if (kv.Key != from) kv.Value.Send(w, method);
        }

        public void SendFeature(FeatureOp subOp, byte[] payload, string to = null, bool reliable = true)
        {
            if (!Session.InSession) return;
            payload ??= Array.Empty<byte>();
            var method = reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable;
            if (Session.State == SessionState.Connected)
            {
                var w = new NetDataWriter();
                w.Put((byte)Op.FeatureMsg);
                w.Put((byte)subOp);
                w.Put(to ?? "");
                w.Put((byte)(reliable ? 1 : 0));
                w.Put((ushort)payload.Length);
                if (payload.Length > 0) w.Put(payload, 0, payload.Length);
                _hostPeer?.Send(w, method);
                return;
            }
            if (!string.IsNullOrEmpty(to))
            {
                if (_peers.TryGetValue(to, out var dest))
                    SendFeaturePacket(dest, subOp, Session.MyGuid, payload, method);
            }
            else
            {
                RelayFeature(subOp, Session.MyGuid, payload, method);
            }
        }

        public void SendWeather(byte mode)
        {
            if (!Session.InSession) return;
            var w = new NetDataWriter();
            w.Put((byte)Op.Weather);
            w.Put(mode);
            if (Session.State == SessionState.Connected)
            {
                _hostPeer?.Send(w, DeliveryMethod.ReliableOrdered);
                return;
            }
            foreach (var peer in _peers.Values)
                peer.Send(w, DeliveryMethod.ReliableOrdered);
        }

        public void SendTraffic(byte[] payload)
        {
            if (!Session.InSession || !Session.IsLocalLeader || payload == null || payload.Length == 0) return;
            var w = new NetDataWriter();
            w.Put((byte)Op.TrafficSync);
            w.Put((ushort)payload.Length);
            w.Put(payload, 0, payload.Length);
            foreach (var peer in _peers.Values)
                peer.Send(w, DeliveryMethod.Unreliable);
        }

        public void SendDonate(string to, int amount)
        {
            if (!Session.InSession || string.IsNullOrEmpty(to) || amount <= 0) return;
            if (Session.State == SessionState.Connected)
            {
                var w = new NetDataWriter();
                w.Put((byte)Op.Donate);
                w.Put(to);
                w.Put(amount);
                _hostPeer?.Send(w, DeliveryMethod.ReliableOrdered);
                return;
            }
            if (_peers.TryGetValue(to, out var peer))
            {
                var w = new NetDataWriter();
                w.Put((byte)Op.Donate);
                w.Put(Session.MyGuid);
                w.Put(amount);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
        }

        private void RelayRace(Op op, string from, byte[] payload, DeliveryMethod method)
        {
            foreach (var kv in _peers)
            {
                if (kv.Key == from) continue;
                SendRacePacket(kv.Value, op, from, payload, method);
            }
        }

        private static void SendRacePacket(NetPeer peer, Op op, string from, byte[] payload, DeliveryMethod method)
        {
            var w = new NetDataWriter();
            w.Put((byte)op);
            w.Put(from);
            w.Put((ushort)payload.Length);
            if (payload.Length > 0) w.Put(payload, 0, payload.Length);
            peer.Send(w, method);
        }

        public void SendRace(Op op, byte[] payload, string to, bool reliable)
        {
            if (!Session.InSession) return;
            var method = reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable;
            if (Session.State == SessionState.Connected)
            {
                var w = new NetDataWriter();
                w.Put((byte)op);
                w.Put(to ?? "");
                w.Put((ushort)payload.Length);
                if (payload.Length > 0) w.Put(payload, 0, payload.Length);
                _hostPeer?.Send(w, method);
                return;
            }
            if (!string.IsNullOrEmpty(to))
            {
                if (_peers.TryGetValue(to, out var peer))
                    SendRacePacket(peer, op, Session.MyGuid, payload, method);
                return;
            }
            foreach (var peer in _peers.Values)
                SendRacePacket(peer, op, Session.MyGuid, payload, method);
        }

        private void StoreState(string guid, PlayerState st)
        {
            double now = Time.realtimeSinceStartup;
            if (st.Seq != 0 && Session.States.TryGetValue(guid, out var prev) && prev != null &&
                prev.Seq != 0 && (now - prev.Time) < 3.0 && (int)(st.Seq - prev.Seq) <= 0)
                return;
            st.Time = now;
            Session.States[guid] = st;
            Session.LastSeen[guid] = st.Time;
            NetEvents.StateReceived?.Invoke(guid, st, st.Time);
        }

        // ---------------- outbound ----------------

        public void SendState(PlayerState st)
        {
            if (!Session.InSession) return;
            if (Session.State == SessionState.Connected)
            {
                var w = new NetDataWriter();
                w.Put((byte)Op.State);
                WriteStateBody(w, st);
                _hostPeer?.Send(w, DeliveryMethod.Sequenced);
                return;
            }
            var bodyW = new NetDataWriter();
            WriteStateBody(bodyW, st);
            byte[] body = bodyW.CopyData();
            var msg = new NetDataWriter();
            msg.Put((byte)Op.State);
            msg.Put(Session.MyGuid);
            msg.Put(body, 0, body.Length);
            foreach (var peer in _peers.Values) peer.Send(msg, DeliveryMethod.Sequenced);
            StoreState(Session.MyGuid, st);
        }

        public void SendVoice(int seq, byte[] data, int len)
        {
            if (!Session.InSession) return;
            var w = new NetDataWriter();
            w.Put((byte)Op.Voice);
            w.Put(seq);
            w.Put((ushort)len);
            w.Put(data, 0, len);
            if (Session.State == SessionState.Connected) _hostPeer?.Send(w, DeliveryMethod.Unreliable);
            else
            {
                var msg = new NetDataWriter();
                msg.Put((byte)Op.Voice);
                msg.Put(Session.MyGuid);
                msg.Put(seq);
                msg.Put((ushort)len);
                msg.Put(data, 0, len);
                foreach (var peer in _peers.Values) peer.Send(msg, DeliveryMethod.Unreliable);
            }
        }

        public void SendLeaderTransfer(string targetGuid)
        {
            if (!Session.IsLocalLeader) return;
            if (Session.State == SessionState.Hosting) { SetLeader(targetGuid); return; }
            var w = new NetDataWriter();
            w.Put((byte)Op.LeaderAction);
            w.Put((byte)LeaderActionType.Transfer);
            w.Put(targetGuid);
            _hostPeer?.Send(w, DeliveryMethod.ReliableOrdered);
        }

        // ---------------- update ----------------

        public void Poll()
        {
            _hostNet?.PollEvents();
            _clientNet?.PollEvents();
        }

        public bool Migrating => _migrating;
        internal void BeginMigration()
        {
            if (_migrating || Session.State != SessionState.Connected) return;
            _migrating = true;
            Session.Say("Leader left — electing new leader...", 10f);
            NetworkMigration.Begin(this);
        }

        internal void FinishMigration(string ip, int port)
        {
            _migrating = false;
            _suppressEndEvent = true;
            DisconnectClient();
            _suppressEndEvent = false;
            foreach (var guid in new List<string>(Session.Players.Keys))
                NetEvents.PlayerRemoved?.Invoke(guid);
            Session.Players.Clear();
            Session.States.Clear();
            Join(ip, port, Session.Password, Session.SessionCode);
        }

        internal void Shutdown()
        {
            _suppressEndEvent = true;
            StopHostSocket();
            DisconnectClient();
            _suppressEndEvent = false;
        }

        // ---------------- serialization ----------------

        private static bool ReadOp(NetDataReader r, out Op op)
        {
            op = Op.State;
            if (r.AvailableBytes < 1) return false;
            op = (Op)r.GetByte();
            return true;
        }

        private static void WriteStateBody(NetDataWriter w, PlayerState st)
        {
            w.Put(st.Seq);
            w.Put(st.Position.x); w.Put(st.Position.y); w.Put(st.Position.z);
            w.Put(st.Rotation.x); w.Put(st.Rotation.y); w.Put(st.Rotation.z); w.Put(st.Rotation.w);
            w.Put(st.Velocity.x); w.Put(st.Velocity.y); w.Put(st.Velocity.z);
            w.Put(st.Steer); w.Put(st.Gas); w.Put(st.Brake);
            w.Put(st.Gear);
            w.Put((ushort)Mathf.Clamp(st.Rpm, 0f, 60000f));
            w.Put((byte)st.Flags);
            w.Put(st.CarName ?? "");
        }

        private static PlayerState ReadState(NetDataReader r)
        {
            try
            {
                var st = new PlayerState
                {
                    Seq = r.GetUInt(),
                    Position = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()),
                    Rotation = new Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat()),
                    Velocity = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat())
                };
                st.Steer = r.GetFloat(); st.Gas = r.GetFloat(); st.Brake = r.GetFloat();
                st.Gear = r.GetByte();
                st.Rpm = r.GetUShort();
                st.Flags = (CarFlags)r.GetByte();
                st.CarName = r.GetString();
                return st;
            }
            catch { return null; }
        }
    }
}
