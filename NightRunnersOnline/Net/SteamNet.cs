using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NightRunnersOnline.Core;
using Steamworks;
using UnityEngine;

namespace NightRunnersOnline.Net
{
    /// <summary>Steam lobby + P2P transport (no port forwarding needed).</summary>
    public class SteamNet
    {
        private const string ModTagKey = "mod";
        private const string ModTagValue = "nrp_online";

        public static bool Ready;
        public static SteamNet Instance;

        private ulong _lobby;
        private ulong _host;
        private bool _isHost;
        private bool _welcomed;
        private bool _migrating;
        private bool _publishedPingLoc;
        private readonly Dictionary<string, ulong> _peers = new();
        private readonly HashSet<string> _authenticated = new();
        private readonly HashSet<string> _rejected = new(); // players with a different mod version
        private readonly Dictionary<string, int> _peerRtts = new();
        private readonly Dictionary<string, long> _lastPingSent = new();
        private readonly HashSet<string> _seenControlIds = new();
        private readonly Queue<string> _seenControlQueue = new();
        private uint _controlSeq;

        // Keep strong references so GC never collects active callbacks/call results!
        private Callback<LobbyChatUpdate_t> _chatCb;
        private Callback<LobbyChatMsg_t> _msgCb;
        private Callback<P2PSessionRequest_t> _reqCb;
        private Callback<P2PSessionConnectFail_t> _failCb;
        private Callback<GameLobbyJoinRequested_t> _joinReqCb;
        private CallResult<LobbyCreated_t> _createResult;
        private CallResult<LobbyEnter_t> _enterResult;
        private CallResult<LobbyMatchList_t> _listResult;
        private CallResult<LobbyCreated_t> _migrateResult;

        private float _pingTimer;
        private float _memberTimer;
        private float _startAt;
        private float _helloTimer;
        private byte _pingSeq;
        private byte[] _recvBuf = new byte[4096];

        public static void Init()
        {
            try
            {
                if (!SteamAPI.IsSteamRunning()) { Session.Log.LogWarning("ستيم غير مشغّل، سيتم استخدام الاتصال المباشر"); return; }
                Ready = SteamAPI.Init();
                if (!Ready) { Session.Log.LogWarning("فشل تشغيل SteamAPI، سيتم استخدام الاتصال المباشر"); return; }
                Instance = new SteamNet();
                Session.MySteamId = SteamUser.GetSteamID().m_SteamID.ToString();
                Session.MyGuid = Session.MySteamId;
                try { SteamNetworkingUtils.InitRelayNetworkAccess(); } catch { }
                Instance.Hook();
                Session.Log.LogInfo("تم تفعيل الربط عبر ستيم");
            }
            catch (Exception e) { Session.Log.LogWarning("Steam: " + e.Message); }
        }

        private void Hook()
        {
            _reqCb = Callback<P2PSessionRequest_t>.Create(OnSessionRequest);
            _failCb = Callback<P2PSessionConnectFail_t>.Create(f =>
            {
                Session.Log.LogWarning("P2P fail: " + f.m_eP2PSessionError + " from " + f.m_steamIDRemote.m_SteamID);
            });
            _chatCb = Callback<LobbyChatUpdate_t>.Create(OnChatUpdate);
            _msgCb = Callback<LobbyChatMsg_t>.Create(OnChatMsg);
            _joinReqCb = Callback<GameLobbyJoinRequested_t>.Create(OnGameLobbyJoinRequested);
        }

        private void OnGameLobbyJoinRequested(GameLobbyJoinRequested_t req)
        {
            ulong lobbyId = req.m_steamIDLobby.m_SteamID;
            if (lobbyId == 0) return;
            Session.Log?.LogInfo($"Steam overlay invite accepted: lobby {lobbyId}");
            Join(lobbyId.ToString(), "");
        }

        public void OpenInviteOverlay()
        {
            if (_lobby == 0) return;
            try
            {
                SteamFriends.ActivateGameOverlayInviteDialog(new CSteamID(_lobby));
                Session.Say("Opening Steam friends invite...", 2.5f);
            }
            catch (Exception e) { Session.Log?.LogWarning("Steam invite overlay: " + e.Message); }
        }

        private bool IsLobbyMember(ulong steamId)
        {
            if (_lobby == 0 || steamId == 0) return false;
            try
            {
                var lobbyId = new CSteamID(_lobby);
                int count = SteamMatchmaking.GetNumLobbyMembers(lobbyId);
                for (int i = 0; i < count; i++)
                {
                    if (SteamMatchmaking.GetLobbyMemberByIndex(lobbyId, i).m_SteamID == steamId)
                        return true;
                }
            }
            catch { }
            return false;
        }

        private void OnSessionRequest(P2PSessionRequest_t req)
        {
            ulong remote = req.m_steamIDRemote.m_SteamID;
            if (remote == _host || _peers.ContainsValue(remote) || IsLobbyMember(remote))
            {
                SteamNetworking.AcceptP2PSessionWithUser(req.m_steamIDRemote);
            }
        }

        // ---------------- host ----------------

        public void Host(string password, bool isPublic)
        {
            Leave();
            _isHost = true;
            _host = SteamUser.GetSteamID().m_SteamID;
            _welcomed = true;
            _migrating = false;
            _publishedPingLoc = false;
            _authenticated.Clear();
            _authenticated.Add(Session.MyGuid);
            Session.Password = password ?? "";
            Session.IsPublic = isPublic;
            Session.State = SessionState.Hosting;
            Session.LeaderGuid = Session.MyGuid;
            Session.IsLeader = true;
            Session.Players.Clear();
            Session.States.Clear();
            Session.LastSeen.Clear();
            Session.Players[Session.MyGuid] = new PlayerInfo
            {
                Guid = Session.MyGuid,
                Name = Session.MyName,
                IsLeader = true,
                SteamId = _host
            };

            _createResult = CallResult<LobbyCreated_t>.Create(OnLobbyCreated);
            var handle = SteamMatchmaking.CreateLobby(
                isPublic ? ELobbyType.k_ELobbyTypePublic : ELobbyType.k_ELobbyTypeFriendsOnly,
                Const.MaxPlayers);
            _createResult.Set(handle);
        }

        private void OnLobbyCreated(LobbyCreated_t res, bool ioFail)
        {
            if (ioFail || res.m_eResult != EResult.k_EResultOK)
            {
                Session.Fail("Could not create Steam lobby.");
                Session.Reset();
                return;
            }
            _lobby = res.m_ulSteamIDLobby;
            ApplyLobbyMetadata(_lobby);
            Session.SessionCode = _lobby.ToString();
            Session.Say("Steam lobby ready! Code: " + Session.SessionCode, 12f);
        }

        private void ApplyLobbyMetadata(ulong lobbyId)
        {
            var id = new CSteamID(lobbyId);
            SteamMatchmaking.SetLobbyData(id, ModTagKey, ModTagValue);
            SteamMatchmaking.SetLobbyData(id, "ver", Const.ProtocolVersion.ToString());
            SteamMatchmaking.SetLobbyData(id, "name", Session.MyName);
            // Do NOT expose plaintext password in Steam lobby metadata!
            SteamMatchmaking.SetLobbyData(id, "has_pw", Session.Password.Length > 0 ? "1" : "0");
            SteamMatchmaking.SetLobbyType(id, Session.IsPublic ? ELobbyType.k_ELobbyTypePublic : ELobbyType.k_ELobbyTypeFriendsOnly);
            PublishPingLocation(lobbyId);
        }

        private void PublishPingLocation(ulong lobbyId)
        {
            if (lobbyId == 0 || !_isHost) return;
            try
            {
                float age = SteamNetworkingUtils.GetLocalPingLocation(out SteamNetworkPingLocation_t loc);
                if (age >= 0f)
                {
                    SteamNetworkingUtils.ConvertPingLocationToString(ref loc, out string locStr, 1024);
                    if (!string.IsNullOrEmpty(locStr))
                    {
                        SteamMatchmaking.SetLobbyData(new CSteamID(lobbyId), "ping_loc", locStr);
                        _publishedPingLoc = true;
                    }
                }
            }
            catch { }
        }

        public void SetPublic(bool isPublic)
        {
            Session.IsPublic = isPublic;
            if (_lobby != 0 && _isHost)
            {
                try
                {
                    SteamMatchmaking.SetLobbyType(
                        new CSteamID(_lobby),
                        isPublic ? ELobbyType.k_ELobbyTypePublic : ELobbyType.k_ELobbyTypeFriendsOnly);
                    Session.Say(isPublic ? "Lobby is now PUBLIC" : "Lobby is now FRIENDS ONLY", 3f);
                }
                catch (Exception e) { Session.Log.LogWarning("SetLobbyType: " + e.Message); }
            }
        }

        // ---------------- join ----------------

        public void Join(string code, string password)
        {
            if (string.IsNullOrWhiteSpace(code) || !ulong.TryParse(code.Trim(), out ulong id))
            {
                Session.Fail("Invalid Steam lobby code.");
                return;
            }
            Leave();
            _isHost = false;
            _welcomed = false;
            _migrating = false;
            Session.Password = password ?? "";
            Session.State = SessionState.Joining;
            Session.SessionCode = code.Trim();
            _enterResult = CallResult<LobbyEnter_t>.Create(OnLobbyEntered);
            _enterResult.Set(SteamMatchmaking.JoinLobby(new CSteamID(id)));
            _ = JoinTimeout();
        }

        private void SendHello()
        {
            SendControl(Op.Hello, w =>
            {
                w.Write(Const.ProtocolVersion);
                w.Write(Session.MyGuid);
                w.Write(Session.MyName);
                w.Write(Session.Password);
            }, to: _host != 0 ? _host.ToString() : null, useLobbyChat: true);
        }

        private async System.Threading.Tasks.Task JoinTimeout()
        {
            await System.Threading.Tasks.Task.Delay(6000);
            if (Session.State == SessionState.Joining)
                MainThread.Enqueue(() => Session.Fail("Steam join timed out."));
        }

        private void OnLobbyEntered(LobbyEnter_t res, bool ioFail)
        {
            Session.Log.LogInfo($"رد ستيم: {res.m_EChatRoomEnterResponse}");
            if (ioFail || res.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            {
                Session.Fail("Failed to enter lobby.");
                Session.Reset();
                return;
            }
            _lobby = res.m_ulSteamIDLobby;
            ulong myId = SteamUser.GetSteamID().m_SteamID;
            string roomVer = SteamMatchmaking.GetLobbyData(new CSteamID(_lobby), "ver");
            if (!string.IsNullOrEmpty(roomVer) && roomVer != Const.ProtocolVersion.ToString())
            {
                Session.Log.LogWarning($"Room uses protocol {roomVer}, this mod uses {Const.ProtocolVersion}");
                Leave();
                Session.Reset();
                Session.Fail(Const.UpdateMessage);
                return;
            }
            _host = SteamMatchmaking.GetLobbyOwner(new CSteamID(_lobby)).m_SteamID;
            Session.Players.Clear();
            Session.States.Clear();
            Session.LastSeen.Clear();
            _peers.Clear();
            _authenticated.Clear();
            _peerRtts.Clear();

            Session.Players[Session.MyGuid] = new PlayerInfo
            {
                Guid = Session.MyGuid,
                Name = Session.MyName,
                SteamId = myId
            };

            if (_host == myId)
            {
                _isHost = true;
                _welcomed = true;
                Session.LeaderGuid = Session.MyGuid;
                Session.IsLeader = true;
                Session.Players[Session.MyGuid].IsLeader = true;
                Session.State = SessionState.Hosting;
                ApplyLobbyMetadata(_lobby);
                _authenticated.Add(Session.MyGuid);
                return;
            }

            SteamNetworking.AcceptP2PSessionWithUser(new CSteamID(_host));
            Session.State = SessionState.Connected;
            string hostGuid = _host.ToString();
            _peers[hostGuid] = _host;
            Session.Players[hostGuid] = new PlayerInfo
            {
                Guid = hostGuid,
                Name = SafePersonaName(_host),
                SteamId = _host,
                IsLeader = true
            };
            Session.LeaderGuid = hostGuid;

            _startAt = Time.realtimeSinceStartup;
            _welcomed = false;
            _helloTimer = 0f;
            SendHello();
        }

        public void Leave()
        {
            if (_lobby != 0)
            {
                try { SteamMatchmaking.LeaveLobby(new CSteamID(_lobby)); } catch { }
            }
            foreach (var sid in _peers.Values.Distinct())
            {
                try { SteamNetworking.CloseP2PSessionWithUser(new CSteamID(sid)); } catch { }
            }
            _peers.Clear();
            _authenticated.Clear();
            _peerRtts.Clear();
            _lastPingSent.Clear();
            _seenControlIds.Clear();
            _seenControlQueue.Clear();
            _rejected.Clear();
            _lobby = 0;
            _host = 0;
            _isHost = false;
            _welcomed = false;
            _migrating = false;
            _publishedPingLoc = false;
        }

        // ---------------- send ----------------

        private byte[] BuildPacket(Op op, Action<BinaryWriter> write, string to = null, uint msgId = 0, int maxBytes = 1200)
        {
            using var ms = new MemoryStream(Math.Min(maxBytes, 4096));
            using (var w = new BinaryWriter(ms))
            {
                w.Write((byte)op);
                w.Write(Session.Instance);
                w.Write(to ?? "");
                w.Write(msgId);
                write?.Invoke(w);
            }
            byte[] data = ms.ToArray();
            return data.Length > maxBytes ? null : data;
        }

        /// <summary>Low-rate reliable control packets (deduplicated across P2P + LobbyChatMsg).</summary>
        private void SendControl(Op op, Action<BinaryWriter> write, string to = null, bool useLobbyChat = true)
        {
            if (_lobby == 0) return;
            uint msgId = ++_controlSeq;
            if (msgId == 0) msgId = ++_controlSeq;
            int maxBytes = useLobbyChat ? 1200 : 4096;
            byte[] data = BuildPacket(op, write, to, msgId, maxBytes);
            if (data == null) return;

            if (useLobbyChat)
            {
                try { SteamMatchmaking.SendLobbyChatMsg(new CSteamID(_lobby), data, data.Length); } catch { }
            }

            SendP2PToTargets(data, to, EP2PSend.k_EP2PSendReliable);
        }

        /// <summary>High-rate unreliable P2P packets (car state & voice). NEVER uses LobbyChatMsg!</summary>
        private void SendFast(Op op, Action<BinaryWriter> write, string to = null)
        {
            if (_lobby == 0) return;
            byte[] data = BuildPacket(op, write, to, 0);
            if (data == null) return;
            SendP2PToTargets(data, to, EP2PSend.k_EP2PSendUnreliableNoDelay);
        }

        private void SendP2PToTargets(byte[] data, string to, EP2PSend method)
        {
            if (!string.IsNullOrEmpty(to))
            {
                if (_peers.TryGetValue(to, out ulong targetSid))
                {
                    SendRaw(targetSid, data, method);
                }
                else if (ulong.TryParse(to, out ulong parsedSid))
                {
                    SendRaw(parsedSid, data, method);
                }
                else if (!_isHost && _host != 0)
                {
                    SendRaw(_host, data, method);
                }
                return;
            }

            ulong myId = SteamUser.GetSteamID().m_SteamID;
            var sent = new HashSet<ulong>();
            if (!_isHost && _host != 0 && _host != myId)
            {
                SendRaw(_host, data, method);
                sent.Add(_host);
            }
            foreach (var kv in _peers)
            {
                if (kv.Value == 0 || kv.Value == myId) continue;
                if (sent.Add(kv.Value))
                    SendRaw(kv.Value, data, method);
            }
        }

        private static void SendRaw(ulong steamId, byte[] data, EP2PSend send)
        {
            try { SteamNetworking.SendP2PPacket(new CSteamID(steamId), data, (uint)data.Length, send); }
            catch { }
        }

        public void SendState(PlayerState st) => SendFast(Op.State, w =>
        {
            w.Write(Session.MyGuid);
            w.Write(st.Seq);
            w.Write(st.Position.x); w.Write(st.Position.y); w.Write(st.Position.z);
            w.Write(st.Rotation.x); w.Write(st.Rotation.y); w.Write(st.Rotation.z); w.Write(st.Rotation.w);
            w.Write(st.Velocity.x); w.Write(st.Velocity.y); w.Write(st.Velocity.z);
            w.Write(st.Steer); w.Write(st.Gas); w.Write(st.Brake);
            w.Write(st.Gear); w.Write((ushort)Mathf.Clamp(st.Rpm, 0f, 60000f)); w.Write((byte)st.Flags);
            w.Write(st.CarName ?? "");
        });

        public void SendVoice(byte[] data, int len) => SendFast(Op.Voice, w =>
        {
            w.Write(Session.MyGuid);
            w.Write((ushort)len);
            w.Write(data, 0, len);
        });

        public void SendRace(Op op, byte[] payload, string to, bool reliable)
        {
            void Write(BinaryWriter w)
            {
                w.Write(Session.MyGuid);
                w.Write((ushort)payload.Length);
                if (payload.Length > 0) w.Write(payload, 0, payload.Length);
            }
            if (reliable) SendControl(op, Write, to, useLobbyChat: true);
            else SendFast(op, Write, to);
        }

        public void SendAppearance(byte[] payload, string to = null)
        {
            SendControl(Op.CarAppearance, w =>
            {
                w.Write(Session.MyGuid);
                w.Write((ushort)payload.Length);
                if (payload.Length > 0) w.Write(payload, 0, payload.Length);
            }, to, useLobbyChat: false);
        }

        public void SendLiveryChunk(uint liveryHash, ushort chunkIdx, ushort totalChunks, byte[] chunk, int offset, int count, string to = null)
        {
            SendControl(Op.CarLiveryChunk, w =>
            {
                w.Write(Session.MyGuid);
                w.Write(liveryHash);
                w.Write(chunkIdx);
                w.Write(totalChunks);
                w.Write((ushort)count);
                if (count > 0) w.Write(chunk, offset, count);
            }, to, useLobbyChat: false);
        }

        public void SendWeather(byte mode)
        {
            SendControl(Op.Weather, w => w.Write(mode), null, useLobbyChat: true);
        }

        public void SendTraffic(byte[] payload)
        {
            if (payload == null || payload.Length == 0) return;
            SendFast(Op.TrafficSync, w =>
            {
                w.Write((ushort)payload.Length);
                w.Write(payload, 0, payload.Length);
            });
        }

        public void SendFeature(FeatureOp subOp, byte[] payload, string to = null, bool reliable = true)
        {
            payload ??= Array.Empty<byte>();
            void Write(BinaryWriter w)
            {
                w.Write((byte)subOp);
                w.Write(Session.MyGuid);
                w.Write((ushort)payload.Length);
                if (payload.Length > 0) w.Write(payload, 0, payload.Length);
            }
            if (reliable) SendControl(Op.FeatureMsg, Write, to, useLobbyChat: payload.Length <= 900 && subOp != FeatureOp.CarSaveChunk);
            else SendFast(Op.FeatureMsg, Write, to);
        }

        public void SendDonate(string to, int amount)
        {
            SendControl(Op.Donate, w =>
            {
                w.Write(Session.MyGuid);
                w.Write(amount);
            }, to, useLobbyChat: true);
        }

        public void Kick(string guid)
        {
            if (!_isHost) return;
            SendControl(Op.Kick, w => w.Write(guid), guid, useLobbyChat: true);
            if (_peers.TryGetValue(guid, out ulong id))
            {
                try { SteamNetworking.CloseP2PSessionWithUser(new CSteamID(id)); } catch { }
            }
            RemovePlayer(guid, true);
        }

        public void TransferLeader(string guid)
        {
            if (string.IsNullOrEmpty(guid) || !Session.Players.ContainsKey(guid)) return;
            if (_isHost)
            {
                ApplyLeaderTransfer(guid);
            }
            else
            {
                SendControl(Op.LeaderAction, w =>
                {
                    w.Write((byte)LeaderActionType.Transfer);
                    w.Write(guid);
                }, to: _host.ToString(), useLobbyChat: true);
            }
        }

        private void ApplyLeaderTransfer(string targetGuid)
        {
            if (!ulong.TryParse(targetGuid, out ulong targetSid) || _lobby == 0) return;
            ulong myId = SteamUser.GetSteamID().m_SteamID;

            try
            {
                bool ok = SteamMatchmaking.SetLobbyOwner(new CSteamID(_lobby), new CSteamID(targetSid));
                Session.Log.LogInfo($"نقل ملكية غرفة ستيم إلى {targetGuid}: {ok}");
            }
            catch (Exception e) { Session.Log.LogWarning("SetLobbyOwner: " + e.Message); }

            _host = targetSid;
            _isHost = targetSid == myId;
            Session.State = _isHost ? SessionState.Hosting : SessionState.Connected;
            SetLeaderLocal(targetGuid);
            SendControl(Op.LeaderChanged, w => w.Write(targetGuid), null, useLobbyChat: true);
            if (_isHost) ApplyLobbyMetadata(_lobby);
        }

        private void SetLeaderLocal(string guid)
        {
            Session.LeaderGuid = guid;
            Session.IsLeader = guid == Session.MyGuid;
            if (ulong.TryParse(guid, out ulong sid))
            {
                _host = sid;
                ulong myId = SteamUser.GetSteamID().m_SteamID;
                _isHost = sid == myId;
                if (Session.InSession)
                    Session.State = _isHost ? SessionState.Hosting : SessionState.Connected;
            }
            foreach (var p in Session.Players.Values) p.IsLeader = p.Guid == guid;
            NetEvents.LeaderChanged?.Invoke(guid);
        }

        // ---------------- receive ----------------

        public void Poll()
        {
            SteamAPI.RunCallbacks();
            if (_lobby != 0) ReadPackets();

            if (_lobby != 0 && !_isHost && !_welcomed && Time.realtimeSinceStartup < _startAt + 20f)
            {
                _helloTimer += Time.unscaledDeltaTime;
                if (_helloTimer > 1.2f) { _helloTimer = 0f; SendHello(); }
            }

            _memberTimer += Time.unscaledDeltaTime;
            if (_memberTimer > 1.5f)
            {
                _memberTimer = 0f;
                SyncMembers();
            }

            _pingTimer += Time.unscaledDeltaTime;
            if (_pingTimer > 1.5f)
            {
                _pingTimer = 0f;
                PingPeers();
            }
        }

        private void ReadPackets()
        {
            int processed = 0;
            while (processed < 128 && SteamNetworking.IsP2PPacketAvailable(out uint size, 0))
            {
                processed++;
                if (size > _recvBuf.Length) _recvBuf = new byte[size];
                if (!SteamNetworking.ReadP2PPacket(_recvBuf, (uint)_recvBuf.Length, out uint read, out CSteamID from, 0)) break;
                HandlePacket(_recvBuf, read, from.m_SteamID);
            }
        }

        private void OnChatMsg(LobbyChatMsg_t msg)
        {
            if (msg.m_ulSteamIDLobby != _lobby) return;
            byte[] buffer = new byte[1200];
            int size = SteamMatchmaking.GetLobbyChatEntry(new CSteamID(_lobby), (int)msg.m_iChatID,
                out CSteamID _, buffer, buffer.Length, out EChatEntryType _);
            if (size <= 0) return;
            HandlePacket(buffer, (uint)size, msg.m_ulSteamIDUser);
        }

        private void HandlePacket(byte[] data, uint length, ulong from)
        {
            try
            {
                using var ms = new MemoryStream(data, 0, (int)length);
                using var r = new BinaryReader(ms);
                var op = (Op)r.ReadByte();
                string sender = r.ReadString();
                string to = r.ReadString();
                uint msgId = r.ReadUInt32();
                if (sender == Session.Instance) return;
                if (to.Length > 0 && to != Session.MyGuid && to != Session.MySteamId) return;

                // Deduplicate reliable control packets sent over both P2P and LobbyChatMsg!
                if (msgId != 0)
                {
                    string key = $"{sender}:{msgId}";
                    if (!_seenControlIds.Add(key)) return;
                    _seenControlQueue.Enqueue(key);
                    if (_seenControlQueue.Count > 512)
                        _seenControlIds.Remove(_seenControlQueue.Dequeue());
                }

                string fromGuid = from.ToString();
                if (from != 0 && from != SteamUser.GetSteamID().m_SteamID && !_peers.ContainsKey(fromGuid) && IsLobbyMember(from))
                {
                    _peers[fromGuid] = from;
                }

                switch (op)
                {
                    case Op.Hello: OnHello(r, from); break;
                    case Op.PingDirect:
                    {
                        byte seq = r.ReadByte();
                        long sentMs = ms.Position + 8 <= ms.Length ? r.ReadInt64() : Environment.TickCount64;
                        int reportedRtt = ms.Position + 4 <= ms.Length ? r.ReadInt32() : -1;
                        if (reportedRtt >= 0 && Session.Players.TryGetValue(fromGuid, out var pInfo))
                        {
                            // Keep peer's reported ping only if we don't have a direct sample
                            if (!_peerRtts.ContainsKey(fromGuid)) pInfo.Rtt = reportedRtt;
                        }
                        SendFast(Op.PongTo, w => { w.Write(seq); w.Write(sentMs); }, fromGuid);
                        break;
                    }
                    case Op.PongTo:
                    {
                        r.ReadByte(); // seq
                        if (ms.Position + 8 <= ms.Length)
                        {
                            long sentMs = r.ReadInt64();
                            int rtt = (int)Math.Clamp(Environment.TickCount64 - sentMs, 0, 9999);
                            _peerRtts[fromGuid] = rtt;
                            if (Session.Players.TryGetValue(fromGuid, out var pInfo))
                                pInfo.Rtt = pInfo.Rtt > 0 ? (pInfo.Rtt * 2 + rtt) / 3 : rtt;
                        }
                        break;
                    }
                    case Op.State:
                    {
                        string guid = r.ReadString();
                        uint seq = r.ReadUInt32();
                        var st = new PlayerState
                        {
                            Seq = seq,
                            Position = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
                            Rotation = new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
                            Velocity = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle())
                        };
                        st.Steer = r.ReadSingle(); st.Gas = r.ReadSingle(); st.Brake = r.ReadSingle();
                        st.Gear = r.ReadByte(); st.Rpm = r.ReadUInt16(); st.Flags = (CarFlags)r.ReadByte();
                        st.CarName = r.ReadString();
                        st.Time = Time.realtimeSinceStartup;
                        // Drop out-of-order unreliable packets so cars never jump backward
                        // (also accept if previous state is stale > 3s, e.g. after rejoin/restart)
                        if (Session.States.TryGetValue(guid, out var prev) && prev != null &&
                            prev.Seq != 0 && (st.Time - prev.Time) < 3.0 && (int)(st.Seq - prev.Seq) <= 0)
                            break;
                        Session.States[guid] = st;
                        Session.LastSeen[guid] = st.Time;
                        if (!Session.Players.ContainsKey(guid) && guid != Session.MyGuid && !_rejected.Contains(guid) && ulong.TryParse(guid, out ulong stSid) && IsLobbyMember(stSid))
                        {
                            _peers[guid] = stSid;
                            string n = SafePersonaName(stSid);
                            Session.Players[guid] = new PlayerInfo { Guid = guid, Name = n, SteamId = stSid };
                            NetEvents.PlayerAdded?.Invoke(guid, n);
                        }
                        NetEvents.StateReceived?.Invoke(guid, st, st.Time);
                        break;
                    }
                    case Op.Voice:
                    {
                        string guid = r.ReadString();
                        int len = r.ReadUInt16();
                        byte[] clip = r.ReadBytes(len);
                        NetEvents.VoiceReceived?.Invoke(guid, clip, len);
                        break;
                    }
                    case Op.CarAppearance:
                    {
                        string guid = r.ReadString();
                        int len = r.ReadUInt16();
                        byte[] payload = len > 0 ? r.ReadBytes(len) : Array.Empty<byte>();
                        NetEvents.AppearanceReceived?.Invoke(guid, payload);
                        break;
                    }
                    case Op.CarLiveryChunk:
                    {
                        string guid = r.ReadString();
                        uint hash = r.ReadUInt32();
                        ushort idx = r.ReadUInt16();
                        ushort total = r.ReadUInt16();
                        int len = r.ReadUInt16();
                        byte[] chunk = len > 0 ? r.ReadBytes(len) : Array.Empty<byte>();
                        NetEvents.LiveryChunkReceived?.Invoke(guid, hash, idx, total, chunk);
                        break;
                    }
                    case Op.Donate:
                    {
                        string guid = r.ReadString();
                        int amount = r.ReadInt32();
                        NetEvents.DonateReceived?.Invoke(guid, amount);
                        break;
                    }
                    case Op.Weather:
                        NetEvents.WeatherReceived?.Invoke(r.ReadByte());
                        break;
                    case Op.TrafficSync:
                    {
                        int len = r.ReadUInt16();
                        byte[] payload = len > 0 ? r.ReadBytes(len) : Array.Empty<byte>();
                        NetEvents.TrafficReceived?.Invoke(payload);
                        break;
                    }
                    case Op.FeatureMsg:
                    {
                        var subOp = (FeatureOp)r.ReadByte();
                        string guid = r.ReadString();
                        int len = r.ReadUInt16();
                        byte[] payload = len > 0 ? r.ReadBytes(len) : Array.Empty<byte>();
                        NetEvents.FeatureReceived?.Invoke(subOp, guid, payload);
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
                        string guid = r.ReadString();
                        int len = r.ReadUInt16();
                        byte[] payload = len > 0 ? r.ReadBytes(len) : Array.Empty<byte>();
                        NetEvents.RaceReceived?.Invoke(op, guid, payload);
                        break;
                    }
                    case Op.Welcome: OnWelcome(r); break;
                    case Op.PlayerJoined:
                    {
                        string g = r.ReadString(), n = r.ReadString();
                        if (g == Session.MyGuid) break;
                        ulong sid = ulong.TryParse(g, out ulong parsed) ? parsed : 0;
                        if (sid != 0) _peers[g] = sid;
                        if (Session.Players.TryGetValue(g, out var existing))
                        {
                            if (!string.IsNullOrWhiteSpace(n)) existing.Name = n;
                            if (sid != 0) existing.SteamId = sid;
                        }
                        else
                        {
                            Session.Players[g] = new PlayerInfo { Guid = g, Name = n, SteamId = sid, IsLeader = g == Session.LeaderGuid };
                            NetEvents.PlayerAdded?.Invoke(g, n);
                        }
                        break;
                    }
                    case Op.PlayerLeft:
                    {
                        string g = r.ReadString();
                        RemovePlayer(g, false);
                        break;
                    }
                    case Op.LeaderChanged:
                        SetLeaderLocal(r.ReadString());
                        break;
                    case Op.LeaderAction:
                    {
                        var type = (LeaderActionType)r.ReadByte();
                        string target = r.ReadString();
                        if (!_isHost) break;
                        if (type == LeaderActionType.Kick) Kick(target);
                        else ApplyLeaderTransfer(target);
                        break;
                    }
                    case Op.Kick:
                        if (Session.State == SessionState.Offline) break;
                    {
                        string reason = "You were kicked by the leader.";
                        try { r.ReadString(); if (ms.Position < ms.Length && r.ReadByte() == Const.KickReasonVersion) reason = Const.UpdateMessage; } catch { }
                        Session.Fail(reason);
                        Leave();
                        Session.Reset();
                        NetEvents.SessionEnded?.Invoke();
                        break;
                    }
                    case Op.Migrate:
                    {
                        string newLobby = r.ReadString();
                        if (ulong.TryParse(newLobby, out ulong newId) && newId != _lobby)
                        {
                            _host = 0;
                            _isHost = false;
                            _migrating = false;
                            Session.Players.Clear();
                            Session.States.Clear();
                            _enterResult = CallResult<LobbyEnter_t>.Create(OnLobbyEntered);
                            _enterResult.Set(SteamMatchmaking.JoinLobby(new CSteamID(newId)));
                        }
                        break;
                    }
                }
            }
            catch (Exception e) { Session.Log.LogWarning("steam recv: " + e.Message); }
        }

        private void PingPeers()
        {
            if (_lobby == 0) return;
            byte seq = _pingSeq++;
            long nowMs = Environment.TickCount64;
            ulong myId = SteamUser.GetSteamID().m_SteamID;
            int myAvg = _peerRtts.Count > 0 ? (int)_peerRtts.Values.Average() : -1;

            foreach (var kv in _peers)
            {
                if (kv.Value == 0 || kv.Value == myId) continue;
                _lastPingSent[kv.Key] = nowMs;
                SendFast(Op.PingDirect, w =>
                {
                    w.Write(seq);
                    w.Write(nowMs);
                    w.Write(myAvg);
                }, kv.Key);
            }
        }

        // ---------------- session logic ----------------

        public void RequestList()
        {
            try
            {
                SteamMatchmaking.AddRequestLobbyListStringFilter(ModTagKey, ModTagValue, ELobbyComparison.k_ELobbyComparisonEqual);
                SteamMatchmaking.AddRequestLobbyListStringFilter("ver", Const.ProtocolVersion.ToString(), ELobbyComparison.k_ELobbyComparisonEqual);
                SteamMatchmaking.AddRequestLobbyListFilterSlotsAvailable(1);
                SteamMatchmaking.AddRequestLobbyListDistanceFilter(ELobbyDistanceFilter.k_ELobbyDistanceFilterWorldwide);
                _listResult = CallResult<LobbyMatchList_t>.Create(OnLobbyList);
                _listResult.Set(SteamMatchmaking.RequestLobbyList());
            }
            catch (Exception e) { Session.Log.LogWarning("lobby list: " + e.Message); }
        }

        private void OnLobbyList(LobbyMatchList_t res, bool fail)
        {
            Discovery.Steam.Clear();
            if (fail) return;
            for (int i = 0; i < res.m_nLobbiesMatching; i++)
            {
                var lobby = SteamMatchmaking.GetLobbyByIndex(i);
                if (lobby.m_SteamID == _lobby) continue;
                string mod = SteamMatchmaking.GetLobbyData(lobby, ModTagKey);
                if (mod != ModTagValue) continue;
                int estPing = -1;
                try
                {
                    string locStr = SteamMatchmaking.GetLobbyData(lobby, "ping_loc");
                    if (!string.IsNullOrEmpty(locStr) &&
                        SteamNetworkingUtils.ParsePingLocationString(locStr, out SteamNetworkPingLocation_t remoteLoc))
                    {
                        int ms = SteamNetworkingUtils.EstimatePingTimeFromLocalHost(ref remoteLoc);
                        if (ms >= 0 && ms < 2000) estPing = ms;
                    }
                }
                catch { }
                Discovery.Steam.Add(new ListedServer
                {
                    Code = lobby.m_SteamID.ToString(),
                    Name = SteamMatchmaking.GetLobbyData(lobby, "name") ?? "Server",
                    Players = SteamMatchmaking.GetNumLobbyMembers(lobby),
                    HasPassword = SteamMatchmaking.GetLobbyData(lobby, "has_pw") == "1",
                    Ping = estPing
                });
            }
        }

        private static string SafePersonaName(ulong steamId)
        {
            try
            {
                string persona = SteamFriends.GetFriendPersonaName(new CSteamID(steamId));
                if (!string.IsNullOrWhiteSpace(persona)) return persona;
            }
            catch { }
            return "Player";
        }

        private void SyncMembers()
        {
            if (_lobby == 0) return;
            if (_isHost && !_publishedPingLoc) PublishPingLocation(_lobby);
            var lobbyId = new CSteamID(_lobby);
            ulong myId = SteamUser.GetSteamID().m_SteamID;

            // Detect lobby owner changes (Steam auto-promotes on host crash/disconnect)
            ulong currentOwner = 0;
            try { currentOwner = SteamMatchmaking.GetLobbyOwner(lobbyId).m_SteamID; } catch { }
            if (currentOwner != 0 && currentOwner != _host)
            {
                _host = currentOwner;
                string ownerGuid = currentOwner.ToString();
                if (currentOwner == myId && !_isHost)
                {
                    _isHost = true;
                    Session.State = SessionState.Hosting;
                    OnBecameLobbyOwner();
                }
                else
                {
                    SetLeaderLocal(ownerGuid);
                }
            }

            // Build current lobby member set
            int count = SteamMatchmaking.GetNumLobbyMembers(lobbyId);
            var present = new HashSet<string>();
            for (int i = 0; i < count; i++)
            {
                ulong sid = SteamMatchmaking.GetLobbyMemberByIndex(lobbyId, i).m_SteamID;
                string guid = sid.ToString();
                present.Add(guid);
                if (sid == myId) continue;

                // Keep SteamId & name synced on existing players
                if (Session.Players.TryGetValue(guid, out var info))
                {
                    info.SteamId = sid;
                    if (string.IsNullOrWhiteSpace(info.Name) || info.Name == "Player")
                        info.Name = SafePersonaName(sid);
                    if (!_peers.ContainsKey(guid)) _peers[guid] = sid;
                    continue;
                }

                if (!_isHost || _rejected.Contains(guid)) continue;
                // Do NOT bypass password protection in SyncMembers; wait for Op.Hello!
                if (Session.Password.Length > 0 && !_authenticated.Contains(guid)) continue;
                if (Session.Players.Count >= Const.MaxPlayers) continue;

                AddPeer(guid, sid, SafePersonaName(sid));
            }

            // Remove members that left the Steam lobby (in case LobbyChatUpdate was missed)
            foreach (var guid in new List<string>(Session.Players.Keys))
            {
                if (guid == Session.MyGuid) continue;
                if (!present.Contains(guid)) RemovePlayer(guid, _isHost);
            }
        }

        private void AddPeer(string guid, ulong sid, string name)
        {
            _peers[guid] = sid;
            _authenticated.Add(guid);
            Session.Players[guid] = new PlayerInfo
            {
                Guid = guid,
                Name = string.IsNullOrWhiteSpace(name) ? SafePersonaName(sid) : name,
                SteamId = sid,
                IsLeader = guid == Session.LeaderGuid
            };
            Session.Log.LogInfo($"انضم عبر ستيم: {Session.Players[guid].Name}");
            SendControl(Op.PlayerJoined, w => { w.Write(guid); w.Write(Session.Players[guid].Name); }, null, useLobbyChat: true);
            NetEvents.PlayerAdded?.Invoke(guid, Session.Players[guid].Name);
            SendWelcomeTo(guid);
        }

        private void SendWelcomeTo(string guid)
        {
            SendControl(Op.Welcome, w =>
            {
                w.Write(Session.MyGuid);
                w.Write(Session.LeaderGuid);
                w.Write((byte)Session.Players.Count);
                foreach (var p in Session.Players.Values)
                {
                    w.Write(p.Guid);
                    w.Write(p.Name ?? "Player");
                    w.Write("");
                }
            }, guid, useLobbyChat: true);
        }

        private void OnHello(BinaryReader r, ulong from)
        {
            if (!_isHost) return;
            ushort ver = r.ReadUInt16();
            string guid = r.ReadString();
            string name = r.ReadString();
            string pw = r.ReadString();
            string canonicalGuid = from.ToString();

            if (ver != Const.ProtocolVersion)
            {
                SendControl(Op.Kick, w => { w.Write(canonicalGuid); w.Write(Const.KickReasonVersion); }, canonicalGuid, useLobbyChat: true);
                if (_rejected.Add(canonicalGuid))
                    Session.Say($"{name} has a different mod version and needs to update.", 6f);
                RemovePlayer(canonicalGuid, true);
                return;
            }
            _rejected.Remove(canonicalGuid);
            if (Session.Password.Length > 0 && pw != Session.Password)
            {
                SendControl(Op.Kick, w => w.Write(canonicalGuid), canonicalGuid, useLobbyChat: true);
                try { SteamNetworking.CloseP2PSessionWithUser(new CSteamID(from)); } catch { }
                return;
            }
            if (_authenticated.Contains(canonicalGuid) && Session.Players.ContainsKey(canonicalGuid))
            {
                // Update name and resend Welcome in case the first Welcome was lost
                if (!string.IsNullOrWhiteSpace(name)) Session.Players[canonicalGuid].Name = name;
                SendWelcomeTo(canonicalGuid);
                return;
            }
            if (Session.Players.Count >= Const.MaxPlayers)
            {
                SendControl(Op.Kick, w => w.Write(canonicalGuid), canonicalGuid, useLobbyChat: true);
                return;
            }
            AddPeer(canonicalGuid, from, name);
        }

        private void OnWelcome(BinaryReader r)
        {
            _welcomed = true;
            r.ReadString(); // host guid
            Session.LeaderGuid = r.ReadString();
            int count = r.ReadByte();
            for (int i = 0; i < count; i++)
            {
                string g = r.ReadString();
                string n = r.ReadString();
                r.ReadString();
                if (g == Session.MyGuid) continue;
                ulong sid = ulong.TryParse(g, out ulong parsed) ? parsed : 0;
                if (sid != 0) _peers[g] = sid;
                if (Session.Players.TryGetValue(g, out var existing))
                {
                    existing.Name = n;
                    existing.SteamId = sid;
                    existing.IsLeader = g == Session.LeaderGuid;
                }
                else
                {
                    Session.Players[g] = new PlayerInfo { Guid = g, Name = n, SteamId = sid, IsLeader = g == Session.LeaderGuid };
                    NetEvents.PlayerAdded?.Invoke(g, n);
                }
            }
            Session.IsLeader = Session.LeaderGuid == Session.MyGuid;
            NetEvents.LeaderChanged?.Invoke(Session.LeaderGuid);
        }

        private void RemovePlayer(string guid, bool broadcast)
        {
            bool wasHost = (Session.Players.TryGetValue(guid, out var info) && info.SteamId == _host)
                        || guid == _host.ToString()
                        || guid == Session.LeaderGuid;
            _peers.Remove(guid);
            _authenticated.Remove(guid);
            _peerRtts.Remove(guid);
            _lastPingSent.Remove(guid);
            if (Session.Players.Remove(guid))
            {
                Session.States.Remove(guid);
                Session.LastSeen.Remove(guid);
                NetEvents.PlayerRemoved?.Invoke(guid);
                if (broadcast && _isHost) SendControl(Op.PlayerLeft, w => w.Write(guid), null, useLobbyChat: true);
            }
            if (wasHost && !_isHost && _lobby != 0)
            {
                HandleHostLeft();
            }
        }

        private void OnChatUpdate(LobbyChatUpdate_t cb)
        {
            if (cb.m_ulSteamIDLobby != _lobby) return;
            ulong other = cb.m_ulSteamIDUserChanged;
            if (other == SteamUser.GetSteamID().m_SteamID) return;
            var change = (EChatMemberStateChange)cb.m_rgfChatMemberStateChange;
            bool left = (change & (EChatMemberStateChange.k_EChatMemberStateChangeLeft
                                 | EChatMemberStateChange.k_EChatMemberStateChangeDisconnected
                                 | EChatMemberStateChange.k_EChatMemberStateChangeKicked
                                 | EChatMemberStateChange.k_EChatMemberStateChangeBanned)) != 0;
            if (!left) return;

            string guid = other.ToString();
            if (!Session.Players.ContainsKey(guid))
            {
                foreach (var p in Session.Players.Values)
                    if (p.SteamId == other) { guid = p.Guid; break; }
            }
            RemovePlayer(guid, true);
        }

        // ---------------- leader election & migration ----------------

        private void HandleHostLeft()
        {
            if (_isHost || _migrating || _lobby == 0) return;

            var candidates = Session.Players.Values.ToList();
            if (candidates.Count == 0)
            {
                Leave();
                Session.Reset();
                NetEvents.SessionEnded?.Invoke();
                return;
            }

            // Pick the remaining player with the lowest RTT (tie-break deterministically by Guid)
            string bestGuid = PickBestLeader(candidates);
            ulong myId = SteamUser.GetSteamID().m_SteamID;
            ulong steamOwner = 0;
            try { steamOwner = SteamMatchmaking.GetLobbyOwner(new CSteamID(_lobby)).m_SteamID; } catch { }

            if (steamOwner == myId)
            {
                // Steam promoted us to lobby owner; either keep ownership if we're best, or hand it to the best-ping player.
                if (bestGuid != Session.MyGuid && ulong.TryParse(bestGuid, out ulong bestSid))
                {
                    _isHost = true;
                    ApplyLeaderTransfer(bestGuid);
                    Session.Say("Leader transferred to lowest ping.", 5f);
                }
                else
                {
                    _isHost = true;
                    _host = myId;
                    Session.State = SessionState.Hosting;
                    OnBecameLobbyOwner();
                }
            }
            else if (bestGuid == Session.MyGuid)
            {
                _migrating = true;
                Session.Say("Leader left — taking over...", 6f);
                _ = WaitOrFallbackMigrate();
            }
            else
            {
                Session.Say("Leader left — electing new leader...", 6f);
                if (steamOwner != 0)
                {
                    _host = steamOwner;
                    SetLeaderLocal(steamOwner.ToString());
                }
            }
        }

        private string PickBestLeader(List<PlayerInfo> candidates)
        {
            string bestGuid = null;
            int bestRtt = int.MaxValue;
            foreach (var p in candidates)
            {
                int rtt = p.Rtt > 0 ? p.Rtt : int.MaxValue / 2;
                if (p.Guid == Session.MyGuid && _peerRtts.Count > 0)
                    rtt = (int)_peerRtts.Values.Average();

                if (bestGuid == null
                    || rtt < bestRtt
                    || (rtt == bestRtt && string.CompareOrdinal(p.Guid, bestGuid) < 0))
                {
                    bestRtt = rtt;
                    bestGuid = p.Guid;
                }
            }
            return bestGuid ?? Session.MyGuid;
        }

        private void OnBecameLobbyOwner()
        {
            _migrating = false;
            _authenticated.Add(Session.MyGuid);
            foreach (var k in Session.Players.Keys) _authenticated.Add(k);
            SetLeaderLocal(Session.MyGuid);
            ApplyLobbyMetadata(_lobby);
            SendControl(Op.LeaderChanged, w => w.Write(Session.MyGuid), null, useLobbyChat: true);
            Session.Say("You are the new leader.", 6f);
        }

        private async System.Threading.Tasks.Task WaitOrFallbackMigrate()
        {
            await System.Threading.Tasks.Task.Delay(3500);
            MainThread.Enqueue(() =>
            {
                if (!_migrating || _lobby == 0) return;
                ulong myId = SteamUser.GetSteamID().m_SteamID;
                ulong currentOwner = 0;
                try { currentOwner = SteamMatchmaking.GetLobbyOwner(new CSteamID(_lobby)).m_SteamID; } catch { }
                if (currentOwner == myId)
                {
                    _isHost = true;
                    _host = myId;
                    Session.State = SessionState.Hosting;
                    OnBecameLobbyOwner();
                }
                else if (currentOwner == 0)
                {
                    // Lobby disappeared completely: recreate a new one
                    ulong oldLobby = _lobby;
                    _migrateResult = CallResult<LobbyCreated_t>.Create((res, fail) =>
                    {
                        if (fail || res.m_eResult != EResult.k_EResultOK)
                        {
                            Session.Fail("Lobby migration failed.");
                            _migrating = false;
                            return;
                        }
                        ulong newLobby = res.m_ulSteamIDLobby;
                        if (oldLobby != 0) { try { SteamMatchmaking.LeaveLobby(new CSteamID(oldLobby)); } catch { } }
                        _lobby = newLobby;
                        _isHost = true;
                        _host = myId;
                        Session.State = SessionState.Hosting;
                        ApplyLobbyMetadata(newLobby);
                        SetLeaderLocal(Session.MyGuid);
                        Session.SessionCode = newLobby.ToString();
                        SendControl(Op.Migrate, w => w.Write(newLobby.ToString()), null, useLobbyChat: false);
                        Session.Say("You are the new leader.", 6f);
                        _migrating = false;
                    });
                    _migrateResult.Set(SteamMatchmaking.CreateLobby(
                        Session.IsPublic ? ELobbyType.k_ELobbyTypePublic : ELobbyType.k_ELobbyTypeFriendsOnly,
                        Const.MaxPlayers));
                }
                else
                {
                    _migrating = false;
                }
            });
        }
    }
}
