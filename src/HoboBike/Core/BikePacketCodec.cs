using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace HoboBike.Core
{
    public enum BikePacketOp : byte
    {
        HandshakeHello = 1,
        FullWorldSnapshot = 2,
        BikeUpsert = 3,
        BikeRemoved = 4,
        RiderTransformSync = 5,
        ReqStartLockpick = 6,
        LockpickAuthResult = 7,
        LockpickEnded = 8,
        OwnerTheftAlert = 9,
        ReqCallPoliceOnThief = 10,
        LockpickForceInterrupted = 11,
        ReqRideStateChange = 12,
        ReqToggleTeammatePerm = 13,
        ReqAntonService = 14,
        PoliceAlertBroadcast = 15,
        LockpickNoiseAlert = 16,
        ReqUnstickBike = 17,
        NotifyBikeArrestCommitted = 18
    }

    public enum BikeRemoveReason : byte
    {
        ConfiscatedByPolice = 0,
        AbandonedSweep = 1,
        SoldToAnton = 2,
        TradeInReplaced = 3,
        TakenToQuestInventory = 4,
        StolenByUnseenThief = 5,
        WildRotated = 6,
        StoredWithAnton = 7
    }

    public enum AntonServiceKind : byte
    {
        Launder = 0,
        Repair = 1,
        FenceSell = 2,
        StoreCustody = 3,
        RetrieveCustody = 4,
        SellOwned = 5
    }

    public enum PoliceBroadcastKind : byte
    {
        ChaseStarted = 0,
        ChaseEnded = 1,
        ImpoundTick = 2,
        ImpoundFinished = 3,
        PlayerArrested = 4,
        NoiseHeard = 5,
        OwnerCalledPolice = 6,
        ConfrontationStarted = 7
    }

    public sealed class BikePacket
    {
        public BikePacketOp Op { get; set; }

        // Common / identity fields
        public uint BikeNetId { get; set; }
        public uint SecondaryBikeNetId { get; set; }
        public string PlayerId { get; set; } = string.Empty;
        public string PlayerName { get; set; } = string.Empty;
        public string TargetPlayerId { get; set; } = string.Empty;
        public string TextMessage { get; set; } = string.Empty;

        // Flags & numeric payload
        public bool BoolFlag1 { get; set; }
        public bool BoolFlag2 { get; set; }
        public byte SubCode { get; set; }
        public int IntValue1 { get; set; }
        public int IntValue2 { get; set; }
        public uint UIntValue1 { get; set; }
        public float FloatValue1 { get; set; }
        public float FloatValue2 { get; set; }
        public float FloatValue3 { get; set; }
        public float FloatValue4 { get; set; }
        public Vec3 Position { get; set; }

        // Structured states
        public WorldBikeState? SingleBike { get; set; }
        public List<WorldBikeState>? SnapshotBikes { get; set; }
    }

    /// <summary>
    /// Compact binary codec with "HBBK" magic header and protocol version for UniversalP2PManager msgType 220.
    /// Enforces EOS P2P 1170-byte UniversalNetworkBuffer limits via chunked world snapshots.
    /// Zero reflection, allocation-light, 100% deterministic and unit-testable.
    /// </summary>
    public static class BikePacketCodec
    {
        public const byte CustomMsgType = 220;
        public const byte ProtocolVersion = 2;
        public const int MaxSafeChunkBytes = 880;
        public const int HardNetworkBufferPayloadLimit = 1100;
        public static readonly byte[] Magic = { (byte)'H', (byte)'B', (byte)'B', (byte)'K' };

        public static List<BikePacket> BuildChunkedSnapshots(
            uint snapshotGenId,
            bool freeRoamUnlocked,
            IReadOnlyList<WorldBikeState>? allBikes,
            int maxPacketBytes = MaxSafeChunkBytes)
        {
            int limit = Math.Clamp(maxPacketBytes, 240, HardNetworkBufferPayloadLimit);
            var chunks = new List<List<WorldBikeState>>();

            if (allBikes == null || allBikes.Count == 0)
            {
                chunks.Add(new List<WorldBikeState>());
            }
            else
            {
                // Header size: Magic(4) + Ver(1) + Op(1) + Bool(1) + GenId(4) + ChunkIdx(2) + TotalChunks(2) + Count(2) = 17 bytes
                const int headerBytes = 17;
                var current = new List<WorldBikeState>();
                int currentBytes = headerBytes;

                using var measureMs = new MemoryStream(256);
                using var measureBw = new BinaryWriter(measureMs, Encoding.UTF8, leaveOpen: true);

                for (int i = 0; i < allBikes.Count; i++)
                {
                    var bike = allBikes[i];
                    measureMs.SetLength(0);
                    measureMs.Position = 0;
                    WriteBikeState(measureBw, bike);
                    measureBw.Flush();
                    int bikeBytes = (int)measureMs.Length;

                    if (current.Count > 0 && currentBytes + bikeBytes > limit)
                    {
                        chunks.Add(current);
                        current = new List<WorldBikeState>();
                        currentBytes = headerBytes;
                    }

                    current.Add(bike);
                    currentBytes += bikeBytes;
                }

                if (current.Count > 0)
                    chunks.Add(current);
            }

            int total = chunks.Count;
            var packets = new List<BikePacket>(total);
            for (int i = 0; i < total; i++)
            {
                packets.Add(new BikePacket
                {
                    Op = BikePacketOp.FullWorldSnapshot,
                    BoolFlag1 = freeRoamUnlocked,
                    UIntValue1 = snapshotGenId,
                    IntValue1 = i,
                    IntValue2 = total,
                    SnapshotBikes = chunks[i]
                });
            }
            return packets;
        }

        public static bool IsLegacyEosHexPlayerId(string? id)
        {
            if (string.IsNullOrEmpty(id) || id.Length != 32)
                return false;
            for (int i = 0; i < id.Length; i++)
            {
                char c = id[i];
                bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex) return false;
            }
            return true;
        }

        public static byte[] Encode(BikePacket pkt)
        {
            using var ms = new MemoryStream(256);
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            bw.Write(Magic);
            bw.Write(ProtocolVersion);
            bw.Write((byte)pkt.Op);

            switch (pkt.Op)
            {
                case BikePacketOp.HandshakeHello:
                    WriteStr(bw, pkt.PlayerId);
                    WriteStr(bw, pkt.PlayerName);
                    bw.Write(pkt.IntValue1); // mod version code
                    break;

                case BikePacketOp.FullWorldSnapshot:
                    bw.Write(pkt.BoolFlag1); // FreeRoamUnlocked
                    bw.Write(pkt.UIntValue1); // SnapshotGenId
                    bw.Write((ushort)Math.Clamp(pkt.IntValue1, 0, ushort.MaxValue)); // ChunkIndex
                    bw.Write((ushort)Math.Clamp(Math.Max(1, pkt.IntValue2), 1, ushort.MaxValue)); // TotalChunks
                    var list = pkt.SnapshotBikes;
                    int count = list?.Count ?? 0;
                    bw.Write((ushort)Math.Min(count, ushort.MaxValue));
                    for (int i = 0; i < count && i < ushort.MaxValue; i++)
                        WriteBikeState(bw, list![i]);
                    break;

                case BikePacketOp.BikeUpsert:
                    WriteBikeState(bw, pkt.SingleBike ?? new WorldBikeState());
                    break;

                case BikePacketOp.BikeRemoved:
                    bw.Write(pkt.BikeNetId);
                    bw.Write(pkt.SubCode); // BikeRemoveReason
                    WriteStr(bw, pkt.TargetPlayerId);
                    break;

                case BikePacketOp.RiderTransformSync:
                    bw.Write(pkt.BikeNetId);
                    WriteVec3(bw, pkt.Position);
                    bw.Write(pkt.FloatValue1); // Yaw
                    bw.Write(pkt.FloatValue2); // Roll
                    bw.Write(pkt.FloatValue3); // SpeedMps
                    bw.Write(pkt.FloatValue4); // SteerAngle
                    break;

                case BikePacketOp.ReqStartLockpick:
                    bw.Write(pkt.BikeNetId);
                    WriteStr(bw, pkt.PlayerId);
                    WriteStr(bw, pkt.PlayerName);
                    break;

                case BikePacketOp.LockpickAuthResult:
                    bw.Write(pkt.BikeNetId);
                    bw.Write(pkt.BoolFlag1); // Approved
                    bw.Write(pkt.IntValue1); // LockSeed
                    WriteStr(bw, pkt.TextMessage);
                    break;

                case BikePacketOp.LockpickEnded:
                    bw.Write(pkt.BikeNetId);
                    WriteStr(bw, pkt.PlayerId);
                    bw.Write(pkt.BoolFlag1); // Success
                    bw.Write(pkt.BoolFlag2); // TakeToQuestInventory
                    break;

                case BikePacketOp.OwnerTheftAlert:
                    bw.Write(pkt.BikeNetId);
                    WriteStr(bw, pkt.TargetPlayerId); // ThiefId
                    WriteStr(bw, pkt.PlayerName);     // ThiefName
                    WriteVec3(bw, pkt.Position);
                    break;

                case BikePacketOp.ReqCallPoliceOnThief:
                    bw.Write(pkt.BikeNetId);
                    WriteStr(bw, pkt.PlayerId);       // OwnerId
                    WriteStr(bw, pkt.TargetPlayerId); // ThiefId
                    WriteVec3(bw, pkt.Position);      // OwnerPos
                    break;

                case BikePacketOp.LockpickForceInterrupted:
                    bw.Write(pkt.BikeNetId);
                    WriteStr(bw, pkt.TextMessage);
                    break;

                case BikePacketOp.ReqRideStateChange:
                    bw.Write(pkt.BikeNetId);
                    WriteStr(bw, pkt.PlayerId);
                    bw.Write(pkt.BoolFlag1); // true = mount, false = dismount
                    WriteVec3(bw, pkt.Position);
                    bw.Write(pkt.FloatValue1); // Yaw
                    bw.Write(pkt.FloatValue2); // Durability
                    break;

                case BikePacketOp.ReqToggleTeammatePerm:
                    bw.Write(pkt.BikeNetId);
                    WriteStr(bw, pkt.PlayerId);
                    break;

                case BikePacketOp.ReqAntonService:
                    bw.Write(pkt.BikeNetId);
                    bw.Write(pkt.SecondaryBikeNetId); // TradeIn old bike id
                    WriteStr(bw, pkt.PlayerId);
                    WriteStr(bw, pkt.PlayerName);
                    bw.Write(pkt.SubCode); // AntonServiceKind
                    bw.Write(pkt.UIntValue1); // NewPaintRgba
                    break;

                case BikePacketOp.PoliceAlertBroadcast:
                    bw.Write(pkt.IntValue1); // CopNetId
                    bw.Write(pkt.BikeNetId);
                    WriteStr(bw, pkt.TargetPlayerId);
                    bw.Write(pkt.SubCode); // PoliceBroadcastKind
                    bw.Write(pkt.FloatValue1); // Progress or distance
                    bw.Write(pkt.IntValue2); // Appraised value / fine reference
                    WriteStr(bw, pkt.TextMessage);
                    break;

                case BikePacketOp.LockpickNoiseAlert:
                    bw.Write(pkt.BikeNetId);
                    WriteStr(bw, pkt.PlayerId);
                    WriteVec3(bw, pkt.Position);
                    break;

                case BikePacketOp.ReqUnstickBike:
                    bw.Write(pkt.BikeNetId);
                    WriteStr(bw, pkt.PlayerId);
                    WriteVec3(bw, pkt.Position);
                    bw.Write(pkt.FloatValue1); // NewYaw
                    break;

                case BikePacketOp.NotifyBikeArrestCommitted:
                    bw.Write(pkt.BikeNetId);
                    WriteStr(bw, pkt.PlayerId);
                    break;
            }

            bw.Flush();
            return ms.ToArray();
        }

        public static bool TryDecode(byte[] buffer, int length, out BikePacket packet)
        {
            packet = new BikePacket();
            if (buffer == null || length < 6 || length > buffer.Length)
                return false;

            if (buffer[0] != Magic[0] || buffer[1] != Magic[1] || buffer[2] != Magic[2] || buffer[3] != Magic[3])
                return false;

            if (buffer[4] != ProtocolVersion)
                return false;

            try
            {
                using var ms = new MemoryStream(buffer, 5, length - 5, writable: false);
                using var br = new BinaryReader(ms, Encoding.UTF8);

                var op = (BikePacketOp)br.ReadByte();
                packet.Op = op;

                switch (op)
                {
                    case BikePacketOp.HandshakeHello:
                        packet.PlayerId = ReadStr(br);
                        packet.PlayerName = ReadStr(br);
                        packet.IntValue1 = br.ReadInt32();
                        return true;

                    case BikePacketOp.FullWorldSnapshot:
                        packet.BoolFlag1 = br.ReadBoolean();
                        packet.UIntValue1 = br.ReadUInt32();
                        packet.IntValue1 = br.ReadUInt16();
                        packet.IntValue2 = Math.Max(1, (int)br.ReadUInt16());
                        int count = br.ReadUInt16();
                        var bikes = new List<WorldBikeState>(count);
                        for (int i = 0; i < count; i++)
                            bikes.Add(ReadBikeState(br));
                        packet.SnapshotBikes = bikes;
                        return true;

                    case BikePacketOp.BikeUpsert:
                        packet.SingleBike = ReadBikeState(br);
                        return true;

                    case BikePacketOp.BikeRemoved:
                        packet.BikeNetId = br.ReadUInt32();
                        packet.SubCode = br.ReadByte();
                        packet.TargetPlayerId = ReadStr(br);
                        return true;

                    case BikePacketOp.RiderTransformSync:
                        packet.BikeNetId = br.ReadUInt32();
                        packet.Position = ReadVec3(br);
                        packet.FloatValue1 = br.ReadSingle();
                        packet.FloatValue2 = br.ReadSingle();
                        packet.FloatValue3 = br.ReadSingle();
                        packet.FloatValue4 = br.ReadSingle();
                        return true;

                    case BikePacketOp.ReqStartLockpick:
                        packet.BikeNetId = br.ReadUInt32();
                        packet.PlayerId = ReadStr(br);
                        packet.PlayerName = ReadStr(br);
                        return true;

                    case BikePacketOp.LockpickAuthResult:
                        packet.BikeNetId = br.ReadUInt32();
                        packet.BoolFlag1 = br.ReadBoolean();
                        packet.IntValue1 = br.ReadInt32();
                        packet.TextMessage = ReadStr(br);
                        return true;

                    case BikePacketOp.LockpickEnded:
                        packet.BikeNetId = br.ReadUInt32();
                        packet.PlayerId = ReadStr(br);
                        packet.BoolFlag1 = br.ReadBoolean();
                        packet.BoolFlag2 = br.ReadBoolean();
                        return true;

                    case BikePacketOp.OwnerTheftAlert:
                        packet.BikeNetId = br.ReadUInt32();
                        packet.TargetPlayerId = ReadStr(br);
                        packet.PlayerName = ReadStr(br);
                        packet.Position = ReadVec3(br);
                        return true;

                    case BikePacketOp.ReqCallPoliceOnThief:
                        packet.BikeNetId = br.ReadUInt32();
                        packet.PlayerId = ReadStr(br);
                        packet.TargetPlayerId = ReadStr(br);
                        packet.Position = ReadVec3(br);
                        return true;

                    case BikePacketOp.LockpickForceInterrupted:
                        packet.BikeNetId = br.ReadUInt32();
                        packet.TextMessage = ReadStr(br);
                        return true;

                    case BikePacketOp.ReqRideStateChange:
                        packet.BikeNetId = br.ReadUInt32();
                        packet.PlayerId = ReadStr(br);
                        packet.BoolFlag1 = br.ReadBoolean();
                        packet.Position = ReadVec3(br);
                        packet.FloatValue1 = br.ReadSingle();
                        packet.FloatValue2 = br.ReadSingle();
                        return true;

                    case BikePacketOp.ReqToggleTeammatePerm:
                        packet.BikeNetId = br.ReadUInt32();
                        packet.PlayerId = ReadStr(br);
                        return true;

                    case BikePacketOp.ReqAntonService:
                        packet.BikeNetId = br.ReadUInt32();
                        packet.SecondaryBikeNetId = br.ReadUInt32();
                        packet.PlayerId = ReadStr(br);
                        packet.PlayerName = ReadStr(br);
                        packet.SubCode = br.ReadByte();
                        packet.UIntValue1 = br.ReadUInt32();
                        return true;

                    case BikePacketOp.PoliceAlertBroadcast:
                        packet.IntValue1 = br.ReadInt32();
                        packet.BikeNetId = br.ReadUInt32();
                        packet.TargetPlayerId = ReadStr(br);
                        packet.SubCode = br.ReadByte();
                        packet.FloatValue1 = br.ReadSingle();
                        packet.IntValue2 = br.ReadInt32();
                        packet.TextMessage = ReadStr(br);
                        return true;

                    case BikePacketOp.LockpickNoiseAlert:
                        packet.BikeNetId = br.ReadUInt32();
                        packet.PlayerId = ReadStr(br);
                        packet.Position = ReadVec3(br);
                        return true;

                    case BikePacketOp.ReqUnstickBike:
                        packet.BikeNetId = br.ReadUInt32();
                        packet.PlayerId = ReadStr(br);
                        packet.Position = ReadVec3(br);
                        packet.FloatValue1 = br.ReadSingle();
                        return true;

                    case BikePacketOp.NotifyBikeArrestCommitted:
                        packet.BikeNetId = br.ReadUInt32();
                        packet.PlayerId = ReadStr(br);
                        return true;

                    default:
                        return false;
                }
            }
            catch
            {
                return false;
            }
        }

        private static void WriteBikeState(BinaryWriter bw, WorldBikeState b)
        {
            bw.Write(b.NetId);
            WriteStr(bw, b.SpawnSpotKey);
            bw.Write((byte)b.Stats.Quality);
            bw.Write((byte)b.Stats.ModelArchetype);
            bw.Write((byte)b.Stats.LockKind);
            bw.Write((byte)b.Stats.LockStars);
            bw.Write(b.Stats.TopSpeedMultiplier);
            bw.Write(b.Stats.AccelerationAndClimb);
            bw.Write(b.Stats.StaminaEfficiency);
            bw.Write(b.Stats.MaxDurability);
            bw.Write(b.Stats.AppraisedValue);
            bw.Write(b.Stats.DefaultPaintRgba);

            bw.Write(b.Durability);
            bw.Write((byte)b.LegalStatus);
            WriteStr(bw, b.OwnerPlayerId);
            WriteStr(bw, b.OwnerDisplayName);
            bw.Write(b.AllowTeammates);
            WriteStr(bw, b.LastRiderPlayerId);
            WriteStr(bw, b.CurrentRiderPlayerId);
            WriteStr(bw, b.ActiveLockpickerPlayerId);
            WriteStr(bw, b.ActiveLockpickerName);
            bw.Write(b.LockSeed);

            WriteVec3(bw, b.Position);
            bw.Write(b.YawDegrees);
            bw.Write(b.PaintRgba);
            bw.Write(b.SkinIndex);
            bw.Write(b.IsLaunderedPaint);
            bw.Write(b.LastTouchedGameTime);
            WriteStr(bw, b.CustomName);
            bw.Write(b.IsStoredWithAnton);
            bw.Write(b.LaunderedAtGameTime);
            bw.Write(b.SpawnedAtGameTime);
            bw.Write(b.PoliceImpoundProgress);
            bw.Write(b.InspectingCopNetId);
        }

        private static WorldBikeState ReadBikeState(BinaryReader br)
        {
            var b = new WorldBikeState
            {
                NetId = br.ReadUInt32(),
                SpawnSpotKey = ReadStr(br),
                Stats = new BikeStats
                {
                    Quality = (BikeQualityTier)br.ReadByte(),
                    ModelArchetype = (BikeModelArchetype)br.ReadByte(),
                    LockKind = (BikeLockKind)br.ReadByte(),
                    LockStars = br.ReadByte(),
                    TopSpeedMultiplier = br.ReadSingle(),
                    AccelerationAndClimb = br.ReadSingle(),
                    StaminaEfficiency = br.ReadSingle(),
                    MaxDurability = br.ReadSingle(),
                    AppraisedValue = br.ReadInt32(),
                    DefaultPaintRgba = br.ReadUInt32()
                },
                Durability = br.ReadSingle(),
                LegalStatus = (BikeLegalStatus)br.ReadByte(),
                OwnerPlayerId = ReadStr(br),
                OwnerDisplayName = ReadStr(br),
                AllowTeammates = br.ReadBoolean(),
                LastRiderPlayerId = ReadStr(br),
                CurrentRiderPlayerId = ReadStr(br),
                ActiveLockpickerPlayerId = ReadStr(br),
                ActiveLockpickerName = ReadStr(br),
                LockSeed = br.ReadInt32(),
                Position = ReadVec3(br),
                YawDegrees = br.ReadSingle(),
                PaintRgba = br.ReadUInt32(),
                SkinIndex = br.ReadByte(),
                IsLaunderedPaint = br.ReadBoolean(),
                LastTouchedGameTime = br.ReadSingle(),
                CustomName = ReadStr(br),
                IsStoredWithAnton = br.ReadBoolean(),
                LaunderedAtGameTime = br.ReadSingle(),
                SpawnedAtGameTime = br.ReadSingle(),
                PoliceImpoundProgress = br.ReadSingle(),
                InspectingCopNetId = br.ReadInt32()
            };
            return b;
        }

        private static void WriteVec3(BinaryWriter bw, Vec3 v)
        {
            bw.Write(v.X);
            bw.Write(v.Y);
            bw.Write(v.Z);
        }

        private static Vec3 ReadVec3(BinaryReader br) =>
            new(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());

        private static void WriteStr(BinaryWriter bw, string? s) => bw.Write(s ?? string.Empty);
        private static string ReadStr(BinaryReader br) => br.ReadString();
    }

    /// <summary>
    /// Reassembles multi-chunk FullWorldSnapshot frames delivered under EOS's 1170-byte packet limit.
    /// Drops stale snapshot generations and completes atomically once all TotalChunks have arrived.
    /// </summary>
    public sealed class SnapshotReassembler
    {
        private uint _activeGenId;
        private int _expectedTotalChunks;
        private bool _freeRoamUnlocked;
        private bool _activeGenCompleted;
        private readonly Dictionary<int, List<WorldBikeState>> _chunks = new();

        public void Reset()
        {
            _activeGenId = 0;
            _expectedTotalChunks = 0;
            _freeRoamUnlocked = false;
            _activeGenCompleted = false;
            _chunks.Clear();
        }

        public bool TryIngest(BikePacket pkt, out bool freeRoamUnlocked, out List<WorldBikeState> completeBikes)
        {
            freeRoamUnlocked = false;
            completeBikes = new List<WorldBikeState>();

            if (pkt == null || pkt.Op != BikePacketOp.FullWorldSnapshot)
                return false;

            int total = pkt.IntValue2;
            int idx = pkt.IntValue1;
            if (total <= 0 || idx < 0 || idx >= total)
                return false;

            uint gen = pkt.UIntValue1;
            if (gen == 0)
            {
                // Single-packet unnumbered snapshot compatibility
                if (total == 1)
                {
                    freeRoamUnlocked = pkt.BoolFlag1;
                    if (pkt.SnapshotBikes != null)
                        completeBikes.AddRange(pkt.SnapshotBikes);
                    return true;
                }
                return false;
            }

            if (gen < _activeGenId)
                return false;

            if (gen == _activeGenId && _activeGenCompleted)
                return false;

            if (gen > _activeGenId)
            {
                _activeGenId = gen;
                _expectedTotalChunks = total;
                _freeRoamUnlocked = pkt.BoolFlag1;
                _activeGenCompleted = false;
                _chunks.Clear();
            }

            _chunks[idx] = pkt.SnapshotBikes ?? new List<WorldBikeState>();
            if (_chunks.Count < _expectedTotalChunks)
                return false;

            for (int i = 0; i < _expectedTotalChunks; i++)
            {
                if (_chunks.TryGetValue(i, out var part) && part != null)
                    completeBikes.AddRange(part);
            }

            freeRoamUnlocked = _freeRoamUnlocked;
            _activeGenCompleted = true;
            _chunks.Clear();
            return true;
        }
    }
}
