using System;
using System.Collections.Generic;
using Core.Net;
using Epic.OnlineServices.P2P;
using HoboBike.Core;
using Il2CppInterop.Runtime.InteropTypes.Arrays;

namespace HoboBike.Net
{
    public readonly struct IncomingBikePacket
    {
        public UniversalId Sender { get; init; }
        public BikePacket Packet { get; init; }
    }

    /// <summary>
    /// Host-authoritative P2P transport layered over Hobo: Tough Life's native UniversalP2PManager
    /// using reserved msgType 220 + "HBBK" magic header.
    ///
    /// Critical IL2CPP & EOS thread-safety guarantees:
    /// 1. NEVER calls UniversalId.ToString() or ProductUserId.IsValid() on Unity's main thread!
    ///    (ProductUserId.ToString calls Epic.OnlineServices.Helper.TryMarshalAllocate on an UNLOCKED
    ///    static Dictionary s_Allocations shared with UniversalPlatformThread, which corrupts EOS
    ///    allocations and freezes/explodes logs to 1GB+!)
    /// 2. Registers msgType 220 strictly inside UniversalP2PManager.OnEnable PREFIX (before
    ///    UniversalPlatformThread starts reading msgHandlers), reusing vanilla MsgType.King's native
    ///    [MessageHandler(SafetyLevel.NotSafe)] delegate so UniversalP2PManager dispatches msgType 220
    ///    directly onto Unity's Main Thread with ZERO managed mod code running on the EOS background thread!
    /// 3. Uses a dedicated private UniversalNetworkWriter + reusable byte buffer (never mutating p2p.SyncNetWriter)
    ///    and enforces EOS's 1170-byte UniversalNetworkBuffer limit via chunked snapshots.
    /// </summary>
    public sealed class BikeNetworkTransport
    {
        private readonly object _queueLock = new();
        private readonly Queue<IncomingBikePacket> _incoming = new();
        private readonly Dictionary<string, UniversalId> _playerIdToPeer = new(StringComparer.Ordinal);
        private readonly List<string> _stalePeerKeysScratch = new();

        private UniversalP2PManager? _registeredManager;
        private UniversalNetworkWriter? _privateWriter;
        private Il2CppStructArray<byte>? _sendBufferScratch;
        private bool _initialSnapshotReceived;
        private float _nextHandshakeRetryAt;
        private float _readyAtUnscaledTime;

        public bool HasReceivedInitialSnapshot => _initialSnapshotReceived;

        /// <summary>
        /// Pure-managed zero-EOS-allocation peer validity check (reads InnerHandle pointer directly,
        /// never invokes Epic.OnlineServices.Helper!).
        /// </summary>
        public static bool IsPeerValid(UniversalId? id)
        {
            if (id == null) return false;
            try
            {
                var puid = id.Value;
                return puid != null && puid.InnerHandle != IntPtr.Zero;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Pure-managed zero-EOS-allocation stable player ID resolver.
        /// Uses UniversalUser.UserPlatformId (SteamID64, synced identically across host & all clients),
        /// never calling UniversalId.ToString()!
        /// </summary>
        public static string ResolvePlayerId(UniversalNetworkPlayer? player, int fallbackIndex = -1)
        {
            if (player == null)
                return fallbackIndex >= 0 ? $"remote_{fallbackIndex}" : "local_player";

            try
            {
                var idComp = player.GetComponent<UniversalNetworkIdentity>();
                if (idComp != null)
                {
                    var owner = idComp.Owner;
                    if (owner != null)
                    {
                        if (owner.UserPlatformId != 0UL)
                            return $"p_{owner.UserPlatformId}";
                        if (!string.IsNullOrWhiteSpace(owner.UserName))
                            return $"n_{owner.UserName.Trim()}";
                    }
                    if (idComp.netId.Value != 0u)
                        return $"net_{idComp.netId.Value}";
                }
                if (!string.IsNullOrWhiteSpace(player.playerName))
                    return $"n_{player.playerName.Trim()}";
            }
            catch { }

            return fallbackIndex >= 0 ? $"remote_{fallbackIndex}" : "local_player";
        }

        public static string ResolveLocalPlayerId()
        {
            try
            {
                var p2p = UniversalP2PManager.activeManager;
                var lp = p2p != null ? p2p.LocalPlayer : null;
                if (lp != null)
                {
                    string pid = ResolvePlayerId(lp);
                    if (!string.Equals(pid, "local_player", StringComparison.Ordinal))
                        return pid;
                }

                var mainMgr = global::Core.MainManager.Instance;
                var uMgr = mainMgr != null ? mainMgr.UniversalManager : null;
                var localUser = uMgr != null ? uMgr.LocalUser : null;
                if (localUser != null)
                {
                    if (localUser.UserPlatformId != 0UL)
                        return $"p_{localUser.UserPlatformId}";
                    if (!string.IsNullOrWhiteSpace(localUser.UserName))
                        return $"n_{localUser.UserName.Trim()}";
                }
            }
            catch { }
            return "local_player";
        }

        public bool IsMultiplayerActive
        {
            get
            {
                var p2p = UniversalP2PManager.activeManager;
                if (p2p == null) return false;
                try
                {
                    if (!UniversalP2PManager.isServer) return true;
                    return (p2p.NonLocalPlayers != null && p2p.NonLocalPlayers.Count > 0) ||
                           (p2p.Peers != null && p2p.Peers.Count > 0);
                }
                catch { return false; }
            }
        }

        public bool IsHostAuthority
        {
            get
            {
                var p2p = UniversalP2PManager.activeManager;
                return p2p == null || UniversalP2PManager.isServer;
            }
        }

        /// <summary>
        /// Called strictly from BikeGameHooks.Prefix_P2POnEnable BEFORE UniversalP2PManager.OnEnable
        /// subscribes AsyncUpdate to UniversalPlatformThread -> ZERO dictionary race on msgHandlers!
        /// </summary>
        public void NotifyP2PManagerEnabling(UniversalP2PManager p2p)
        {
            _registeredManager = p2p;
            _playerIdToPeer.Clear();
            _initialSnapshotReceived = false;
            _nextHandshakeRetryAt = 0f;
            _readyAtUnscaledTime = 0f;
            lock (_queueLock) _incoming.Clear();
        }

        public void MarkInitialSnapshotReceived()
        {
            _initialSnapshotReceived = true;
        }

        /// <summary>
        /// Drives client HandshakeHello with automatic 2.0s retry until the host's FullWorldSnapshot arrives.
        /// Never mutates UniversalP2PManager.msgHandlers during live gameplay!
        /// </summary>
        public void TickHandshakeAndSession(string localPlayerId, string localPlayerName)
        {
            var p2p = UniversalP2PManager.activeManager;
            if (p2p == null)
            {
                _registeredManager = null;
                _initialSnapshotReceived = false;
                _nextHandshakeRetryAt = 0f;
                _readyAtUnscaledTime = 0f;
                return;
            }

            if (_registeredManager == null || _registeredManager.Pointer != p2p.Pointer)
            {
                _registeredManager = p2p;
                _playerIdToPeer.Clear();
                _initialSnapshotReceived = false;
                _nextHandshakeRetryAt = 0f;
                _readyAtUnscaledTime = UnityEngine.Time.unscaledTime + 1.0f;
            }

            if (UniversalP2PManager.isServer)
                return;

            if (_initialSnapshotReceived)
                return;

            float now = UnityEngine.Time.unscaledTime;
            if (_readyAtUnscaledTime <= 0f)
                _readyAtUnscaledTime = now + 1.0f;

            if (now < _readyAtUnscaledTime || now < _nextHandshakeRetryAt)
                return;

            if (!IsPeerValid(UniversalP2PManager.serverID))
                return;

            _nextHandshakeRetryAt = now + 2.0f;
            SendHandshakeToHost(localPlayerId, localPlayerName);
        }

        public void Reset()
        {
            // NEVER call UnRegisterHandler from the Main Thread while UniversalPlatformThread may be draining!
            // UniversalP2PManager.OnDisable() clears msgHandlers safely on session teardown.
            _registeredManager = null;
            _initialSnapshotReceived = false;
            _nextHandshakeRetryAt = 0f;
            _readyAtUnscaledTime = 0f;
            _playerIdToPeer.Clear();
            lock (_queueLock) _incoming.Clear();
        }

        public void RegisterModPeer(string playerId, UniversalId peerId)
        {
            if (string.IsNullOrEmpty(playerId) || !IsPeerValid(peerId))
                return;

            _playerIdToPeer[playerId] = peerId;
        }

        public bool TryGetPeerForPlayer(string playerId, out UniversalId peerId)
        {
            if (_playerIdToPeer.TryGetValue(playerId, out var found) && IsPeerValid(found))
            {
                peerId = found;
                return true;
            }
            peerId = default!;
            return false;
        }

        public bool TryDequeue(out IncomingBikePacket item)
        {
            lock (_queueLock)
            {
                if (_incoming.Count > 0)
                {
                    item = _incoming.Dequeue();
                    return true;
                }
            }
            item = default;
            return false;
        }

        public void SendToHost(BikePacket packet, bool reliable = true)
        {
            var p2p = UniversalP2PManager.activeManager;
            if (p2p == null || UniversalP2PManager.isServer || !IsPeerValid(UniversalP2PManager.serverID))
                return;

            SendToPeer(UniversalP2PManager.serverID, packet, reliable);
        }

        public void SendChunkedSnapshotToPeer(
            UniversalId peerId,
            uint snapshotGenId,
            bool freeRoamUnlocked,
            IReadOnlyList<WorldBikeState> allBikes)
        {
            var chunks = BikePacketCodec.BuildChunkedSnapshots(snapshotGenId, freeRoamUnlocked, allBikes);
            for (int i = 0; i < chunks.Count; i++)
                SendToPeer(peerId, chunks[i], reliable: true);

            BikePlugin.LogSource.LogInfo(
                $"[Net] Sent chunked world snapshot gen={snapshotGenId}: {allBikes.Count} bike(s) across {chunks.Count} packet(s).");
        }

        public void BroadcastChunkedSnapshot(
            uint snapshotGenId,
            bool freeRoamUnlocked,
            IReadOnlyList<WorldBikeState> allBikes)
        {
            if (!UniversalP2PManager.isServer || _playerIdToPeer.Count == 0)
                return;

            var chunks = BikePacketCodec.BuildChunkedSnapshots(snapshotGenId, freeRoamUnlocked, allBikes);
            for (int i = 0; i < chunks.Count; i++)
                BroadcastToModPeers(chunks[i], reliable: true);
        }

        public void SendToPeer(UniversalId peerId, BikePacket packet, bool reliable = true)
        {
            var p2p = UniversalP2PManager.activeManager;
            if (p2p == null || !IsPeerValid(peerId))
                return;

            try
            {
                byte[] payload = BikePacketCodec.Encode(packet);
                if (payload.Length > BikePacketCodec.HardNetworkBufferPayloadLimit)
                {
                    BikePlugin.LogSource.LogWarning(
                        $"[Net] Dropped oversized packet {packet.Op} ({payload.Length}B > {BikePacketCodec.HardNetworkBufferPayloadLimit}B EOS MTU).");
                    return;
                }

                // Always use our own private UniversalNetworkWriter (NEVER touch shared p2p.SyncNetWriter!)
                _privateWriter ??= new UniversalNetworkWriter();
                _sendBufferScratch ??= new Il2CppStructArray<byte>(BikePacketCodec.HardNetworkBufferPayloadLimit);

                payload.AsSpan().CopyTo(_sendBufferScratch.AsSpan());

                _privateWriter.StartMessage(BikePacketCodec.CustomMsgType);
                _privateWriter.Write((uint)payload.Length);
                _privateWriter.Write(_sendBufferScratch, payload.Length);

                var rel = reliable ? PacketReliability.ReliableOrdered : PacketReliability.UnreliableUnordered;
                p2p.SendWriter(peerId, _privateWriter, rel);
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogWarning($"[Net] SendToPeer({packet.Op}) failed: {ex.Message}");
            }
        }

        public void BroadcastToModPeers(BikePacket packet, bool reliable = true, string? excludePlayerId = null)
        {
            var p2p = UniversalP2PManager.activeManager;
            if (p2p == null || !UniversalP2PManager.isServer || _playerIdToPeer.Count == 0)
                return;

            _stalePeerKeysScratch.Clear();
            var activePeers = p2p.Peers;

            foreach (var kv in _playerIdToPeer)
            {
                if (!IsPeerValid(kv.Value) || (activePeers != null && !activePeers.ContainsKey(kv.Value)))
                {
                    _stalePeerKeysScratch.Add(kv.Key);
                    continue;
                }

                if (!string.IsNullOrEmpty(excludePlayerId) &&
                    string.Equals(kv.Key, excludePlayerId, StringComparison.Ordinal))
                {
                    continue;
                }

                SendToPeer(kv.Value, packet, reliable);
            }

            for (int i = 0; i < _stalePeerKeysScratch.Count; i++)
                _playerIdToPeer.Remove(_stalePeerKeysScratch[i]);
        }

        private void SendHandshakeToHost(string localPlayerId, string localPlayerName)
        {
            BikePlugin.LogSource.LogInfo($"[Net] Sending HandshakeHello to host as '{localPlayerName}' ({localPlayerId})...");
            SendToHost(new BikePacket
            {
                Op = BikePacketOp.HandshakeHello,
                PlayerId = localPlayerId,
                PlayerName = localPlayerName,
                IntValue1 = 200
            }, reliable: true);
        }

        /// <summary>
        /// Invoked strictly on Unity's Main Thread via UniversalP2PManager.Update() ->
        /// NetSyncManagerKing.OnServerKingMsg / OnClientKingMsg Prefix when netMsg.msgType == 220!
        /// </summary>
        public void HandleMainThreadPacket(UniversalNetworkMessage msg)
        {
            try
            {
                if (msg == null || msg.reader == null)
                    return;

                uint len = msg.reader.ReadUInt32();
                if (len < 6 || len > BikePacketCodec.HardNetworkBufferPayloadLimit)
                    return;

                var buf = new byte[len];
                for (uint i = 0; i < len; i++)
                    buf[i] = msg.reader.ReadByte();

                if (!BikePacketCodec.TryDecode(buf, (int)len, out var pkt))
                    return;

                var sender = msg.sender;
                lock (_queueLock)
                {
                    if (_incoming.Count < 512)
                        _incoming.Enqueue(new IncomingBikePacket { Sender = sender, Packet = pkt });
                }
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogWarning($"[Net] HandleMainThreadPacket decode error: {ex.Message}");
            }
        }
    }
}
