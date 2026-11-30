using System;
using System.IO;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Protocol
{
    internal sealed class WorldRepairRequest
    {
        public WorldScope Scope;
        public ulong[] Ids;
    }

    internal sealed class WorldRemoval
    {
        public WorldScope Scope;
        public ulong Id;
    }

    internal enum WorldBatchEntryKind : byte
    {
        FullRecord = 1,
        AircraftDelta = 2,
        CampaignDelta = 3,
        Remove = 4
    }

    internal struct WorldAircraftDelta
    {
        public ulong Id;
        public uint Version;
        public uint BaseMetaVersion;
        public uint Life;
        public double CapturedAt;
        public uint StreamSeq;
        public AircraftStatePacket Motion;
    }

    internal struct WorldCampaignDelta
    {
        public ulong Id;
        public uint Version;
        public uint BaseMetaVersion;
        public double CapturedAt;
        public uint SequenceNumber;
        public double PosX, PosY, PosZ;
        public bool HasBasePos;
        public double BasePosX, BasePosY, BasePosZ;
        public bool IsRelativePos;
        public float RotX, RotY, RotZ, RotW;
        public bool ReuseRot;
        public float VelX, VelY, VelZ;
        public float AngVelX, AngVelY, AngVelZ;
        public byte Flags;
        public bool ReuseFlags;
        public float Timestamp;
        public ulong RadarTargetId;
        public TurretAimState[] Turrets;
        public bool ReuseTurrets;
    }

    internal struct WorldBatchEntry
    {
        public WorldBatchEntryKind Kind;
        public WorldRecord Record;
        public WorldAircraftDelta AircraftDelta;
        public WorldCampaignDelta CampaignDelta;
        public ulong RemoveId;
    }

    internal sealed class WorldBatch
    {
        public WorldScope Scope;
        public WorldBatchEntry[] Entries;
    }

    internal sealed class WorldPoseInputFrame
    {
        public WorldInput Input;
        public AircraftStatePacket Motion;
        public string Belt;
    }

    internal static class WorldCodec
    {
        internal const int MaxRepairIds = 64;
        private const int MaxFrameBytes = 512 * 1024;

        internal static byte[] Record(WorldRecord record)
        {
            var w = Begin(PacketType.WorldState, record.Scope);
            w.Write(record.Id); w.Write(record.Version); w.Write((byte)record.Kind);
            w.Write(record.Owner); w.Write(record.Life); w.Write(record.Archetype);
            w.Write(record.CapturedAt);
            w.Write(record.Payload.Length); w.Write(record.Payload);
            return w.ToArray();
        }

        internal static WorldRecord ReadRecord(byte[] frame) => Read(frame, PacketType.WorldState, (r, scope) =>
        {
            ulong id = r.ReadUInt64(); uint version = r.ReadUInt32();
            var kind = (WorldObjectKind)r.ReadByte();
            ulong owner = r.ReadUInt64(); uint life = r.ReadUInt32();
            string archetype = r.ReadString();
            double capturedAt = r.ReadDouble();
            int length = r.ReadInt32();
            if (length < 0 || length > WorldRecord.MaxPayloadBytes || length > r.Length - r.Position)
                throw new InvalidDataException("Invalid world payload length");
            return new WorldRecord(scope, id, version, kind, owner, life, archetype, r.ReadBytes(length), capturedAt);
        });

        private const byte InventoryEncodingRaw = 0;
        private const byte InventoryEncodingRuns = 1;
        private const byte InventoryEncodingVarRuns = 2;

        private static int VarUInt64Size(ulong value)
        {
            int n = 1;
            while (value >= 0x80ul) { value >>= 7; n++; }
            return n;
        }

        private static int VarUInt32Size(uint value)
        {
            int n = 1;
            while (value >= 0x80u) { value >>= 7; n++; }
            return n;
        }

        internal static byte[] Inventory(WorldInventory inventory)
        {
            if (inventory.Objects == null || inventory.Objects.Length > ReplicatedWorld.MaxInventoryObjects)
                throw new ArgumentException("Invalid world inventory");
            var objects = inventory.Objects;
            int count = objects.Length;

            // Count consecutive-ID same-version runs and check if IDs are monotonic
            // (production World.Inventory() always sorts ascending). Pick delta-varint
            // run encoding whenever strictly smaller than raw 12-byte entries (~70% smaller
            // than fixed 14-byte runs on active campaign maps).
            int runCount = 0;
            bool monotonic = true;
            ulong prevEndId = 0;
            int varRunsPayloadBytes = 0;
            for (int i = 0; i < count; )
            {
                ulong startId = objects[i].Id;
                uint version = objects[i].Version;
                int runLen = 1;
                while (i + runLen < count && runLen < ushort.MaxValue
                    && objects[i + runLen].Version == version
                    && objects[i + runLen].Id == unchecked(startId + (ulong)runLen))
                {
                    runLen++;
                }
                if (runCount > 0 && startId < prevEndId)
                    monotonic = false;
                if (monotonic)
                {
                    ulong gap = runCount == 0 ? startId : startId - prevEndId;
                    varRunsPayloadBytes += VarUInt64Size(gap) + VarUInt32Size(version) + VarUInt32Size((uint)runLen);
                    if (startId > ulong.MaxValue - (ulong)runLen) monotonic = false;
                    else prevEndId = startId + (ulong)runLen;
                }
                runCount++;
                i += runLen;
            }
            varRunsPayloadBytes += VarUInt32Size((uint)runCount);

            int rawBytes = count * 12;
            bool useVarRuns = count > 0 && monotonic && varRunsPayloadBytes < rawBytes;
            bool useRuns = !useVarRuns && count > 0 && (4 + runCount * 14) < rawBytes;
            var w = Begin(PacketType.WorldInventory, inventory.Scope);
            w.Write(inventory.Sequence); w.Write(inventory.HighWater); w.Write(count);
            if (useVarRuns)
            {
                w.Write(InventoryEncodingVarRuns);
                w.WriteVarUInt32((uint)runCount);
                ulong cursorId = 0;
                for (int i = 0; i < count; )
                {
                    ulong startId = objects[i].Id;
                    uint version = objects[i].Version;
                    int runLen = 1;
                    while (i + runLen < count && runLen < ushort.MaxValue
                        && objects[i + runLen].Version == version
                        && objects[i + runLen].Id == unchecked(startId + (ulong)runLen))
                    {
                        runLen++;
                    }
                    ulong gap = i == 0 ? startId : startId - cursorId;
                    w.WriteVarUInt64(gap);
                    w.WriteVarUInt32(version);
                    w.WriteVarUInt32((uint)runLen);
                    cursorId = unchecked(startId + (ulong)runLen);
                    i += runLen;
                }
                return w.ToArray();
            }
            if (!useRuns)
            {
                w.Write(InventoryEncodingRaw);
                foreach (var entry in objects) { w.Write(entry.Id); w.Write(entry.Version); }
                return w.ToArray();
            }

            w.Write(InventoryEncodingRuns);
            w.Write(runCount);
            for (int i = 0; i < count; )
            {
                ulong startId = objects[i].Id;
                uint version = objects[i].Version;
                int runLen = 1;
                while (i + runLen < count && runLen < ushort.MaxValue
                    && objects[i + runLen].Version == version
                    && objects[i + runLen].Id == unchecked(startId + (ulong)runLen))
                {
                    runLen++;
                }
                w.Write(startId);
                w.Write(version);
                w.Write((ushort)runLen);
                i += runLen;
            }
            return w.ToArray();
        }

        internal static WorldInventory ReadInventory(byte[] frame) => Read(frame, PacketType.WorldInventory, (r, scope) =>
        {
            uint sequence = r.ReadUInt32(); ulong highWater = r.ReadUInt64();
            int count = r.ReadInt32();
            if (sequence == 0 || count < 0 || count > ReplicatedWorld.MaxInventoryObjects)
                throw new InvalidDataException("Invalid world inventory count");
            byte encoding = r.ReadByte();
            var entries = new WorldVersion[count];
            if (encoding == InventoryEncodingRaw)
            {
                if (count > (r.Length - r.Position) / 12)
                    throw new InvalidDataException("Invalid world inventory raw count");
                for (int i = 0; i < count; i++) entries[i] = new WorldVersion(r.ReadUInt64(), r.ReadUInt32());
                return new WorldInventory { Scope = scope, Sequence = sequence, HighWater = highWater, Objects = entries };
            }
            if (encoding == InventoryEncodingRuns)
            {
                int runCount = r.ReadInt32();
                if (runCount < 0 || runCount > count || runCount > (r.Length - r.Position) / 14)
                    throw new InvalidDataException("Invalid world inventory run count");
                int index = 0;
                for (int run = 0; run < runCount; run++)
                {
                    ulong startId = r.ReadUInt64();
                    uint version = r.ReadUInt32();
                    int runLen = r.ReadUInt16();
                    if (runLen == 0 || runLen > count - index)
                        throw new InvalidDataException("Invalid world inventory run length");
                    if (startId > ulong.MaxValue - (ulong)(runLen - 1))
                        throw new InvalidDataException("World inventory run ID overflow");
                    for (int k = 0; k < runLen; k++)
                        entries[index++] = new WorldVersion(startId + (ulong)k, version);
                }
                if (index != count)
                    throw new InvalidDataException("World inventory run total mismatch");
                return new WorldInventory { Scope = scope, Sequence = sequence, HighWater = highWater, Objects = entries };
            }
            if (encoding == InventoryEncodingVarRuns)
            {
                uint runCountU = r.ReadVarUInt32();
                if (runCountU > (uint)count || runCountU > (uint)((r.Length - r.Position) / 3))
                    throw new InvalidDataException("Invalid world inventory varint run count");
                int runCount = (int)runCountU;
                int index = 0;
                ulong cursorId = 0;
                for (int run = 0; run < runCount; run++)
                {
                    ulong gap = r.ReadVarUInt64();
                    if (gap > ulong.MaxValue - cursorId)
                        throw new InvalidDataException("World inventory varint ID overflow");
                    ulong startId = cursorId + gap;
                    uint version = r.ReadVarUInt32();
                    uint runLenU = r.ReadVarUInt32();
                    if (runLenU == 0 || runLenU > (uint)(count - index))
                        throw new InvalidDataException("Invalid world inventory varint run length");
                    if (startId > ulong.MaxValue - (ulong)(runLenU - 1))
                        throw new InvalidDataException("World inventory varint run ID overflow");
                    for (uint k = 0; k < runLenU; k++)
                        entries[index++] = new WorldVersion(startId + k, version);
                    if (run + 1 < runCount && startId > ulong.MaxValue - runLenU)
                        throw new InvalidDataException("World inventory varint cursor overflow");
                    cursorId = unchecked(startId + runLenU);
                }
                if (index != count)
                    throw new InvalidDataException("World inventory varint run total mismatch");
                return new WorldInventory { Scope = scope, Sequence = sequence, HighWater = highWater, Objects = entries };
            }
            throw new InvalidDataException("Unknown world inventory encoding");
        });

        internal static byte[] Request(WorldScope scope, ulong[] ids)
        {
            if (ids == null || ids.Length == 0 || ids.Length > MaxRepairIds)
                throw new ArgumentException("Invalid world repair request");
            var w = Begin(PacketType.WorldRepairRequest, scope);
            w.Write((byte)ids.Length);
            foreach (ulong id in ids) w.Write(id);
            return w.ToArray();
        }

        internal static WorldRepairRequest ReadRequest(byte[] frame) => Read(frame, PacketType.WorldRepairRequest, (r, scope) =>
        {
            int count = r.ReadByte();
            if (count == 0 || count > MaxRepairIds || count > (r.Length - r.Position) / 8)
                throw new InvalidDataException("Invalid world repair request count");
            var ids = new ulong[count];
            for (int i = 0; i < count; i++)
            {
                ids[i] = r.ReadUInt64();
                if (ids[i] == 0) throw new InvalidDataException("World object ID is zero");
            }
            return new WorldRepairRequest { Scope = scope, Ids = ids };
        });

        internal static byte[] Remove(WorldScope scope, ulong id)
        {
            var w = Begin(PacketType.WorldRemove, scope);
            w.Write(id);
            return w.ToArray();
        }

        internal static WorldRemoval ReadRemoval(byte[] frame) => Read(frame, PacketType.WorldRemove, (r, scope) =>
        {
            ulong id = r.ReadUInt64();
            if (id == 0) throw new InvalidDataException("World object ID is zero");
            return new WorldRemoval { Scope = scope, Id = id };
        });

        internal static byte[] Input(WorldInput input)
        {
            if (input.Payload == null || input.Payload.Length > WorldRecord.MaxPayloadBytes)
                throw new ArgumentException("Invalid world input payload");
            var w = Begin(PacketType.WorldInput, input.Scope);
            w.Write(input.Life); w.Write(input.LoadoutEpoch); w.Write((byte)input.Kind);
            w.Write(input.Sequence); w.Write(input.HostTime);
            w.Write(input.Payload.Length); w.Write(input.Payload);
            return w.ToArray();
        }

        internal static WorldInput ReadInput(byte[] frame) => Read(frame, PacketType.WorldInput, (r, scope) =>
        {
            var input = new WorldInput
            {
                Scope = scope, Life = r.ReadUInt32(), LoadoutEpoch = r.ReadUInt32(),
                Kind = (WorldInputKind)r.ReadByte(), Sequence = r.ReadUInt32(), HostTime = r.ReadDouble()
            };
            int length = r.ReadInt32();
            if (length < 0 || length > WorldRecord.MaxPayloadBytes || length > r.Length - r.Position)
                throw new InvalidDataException("Invalid world input length");
            input.Payload = r.ReadBytes(length);
            return input;
        });

        internal static byte[] Clock(WorldClockExchange exchange, bool reply)
        {
            var w = Begin(reply ? PacketType.WorldClockReply : PacketType.WorldClockRequest, exchange.Scope);
            w.Write(exchange.Id); w.Write(exchange.ClientTime);
            if (reply) w.Write(exchange.HostTime);
            return w.ToArray();
        }

        internal static WorldClockExchange ReadClock(byte[] frame, bool reply) => Read(frame,
            reply ? PacketType.WorldClockReply : PacketType.WorldClockRequest, (r, scope) =>
            {
                var result = new WorldClockExchange { Scope = scope, Id = r.ReadUInt32(), ClientTime = r.ReadDouble() };
                if (reply) result.HostTime = r.ReadDouble();
                if (result.Id == 0 || double.IsNaN(result.ClientTime) || double.IsInfinity(result.ClientTime)
                    || double.IsNaN(result.HostTime) || double.IsInfinity(result.HostTime))
                    throw new InvalidDataException("Invalid clock exchange");
                return result;
            });

        internal static byte[] InputResult(WorldInputResult result)
        {
            var w = Begin(PacketType.WorldInputResult, result.Scope);
            w.Write(result.Life); w.Write(result.LoadoutEpoch); w.Write((byte)result.Kind);
            w.Write(result.Sequence); w.Write((byte)result.Reason);
            return w.ToArray();
        }

        internal static WorldInputResult ReadInputResult(byte[] frame) => Read(frame, PacketType.WorldInputResult, (r, scope) =>
            new WorldInputResult { Scope = scope, Life = r.ReadUInt32(), LoadoutEpoch = r.ReadUInt32(),
                Kind = (WorldInputKind)r.ReadByte(), Sequence = r.ReadUInt32(), Reason = (WorldInputRejection)r.ReadByte() });

        private const byte BatchFlagHasBaseTime        = 0x01;
        private const byte BatchFlagCompactBaseTime    = 0x02;
        private const byte BatchKnownFlags             = 0x03;
        private const long MaxDeltaTenthsMs            = 36_000_000L; // ±3600 s at 0.1 ms
        private const long ExactDoubleTimeSentinel     = 36_000_001L;

        private const byte CampaignDeltaHasAngVel      = 0x01;
        private const byte CampaignDeltaHasRadarTarget = 0x02;
        private const byte CampaignDeltaHasTurrets     = 0x04;
        private const byte CampaignDeltaHasVel         = 0x08;
        private const byte CampaignDeltaReuseTurrets   = 0x10;
        private const byte CampaignDeltaRelPosMM       = 0x20;
        private const byte CampaignDeltaHasRot         = 0x40;
        private const byte CampaignDeltaHasFlags       = 0x80;

        private const byte PoseInputHasBelt            = 0x01;
        private const byte PoseInputHasAircraftType    = 0x02;
        private const byte PoseInputHasEpoch           = 0x04;
        private const byte PoseInputCompactTime        = 0x08;
        private const byte PoseInputKnownFlags         = 0x0F;

        internal const int BatchHeaderBytes = 23; // type(1) + session(8) + match(4) + count(1) + flags(1) + baseTime(<=8)

        internal static int EstimateBatchEntryBytes(in WorldBatchEntry entry)
        {
            switch (entry.Kind)
            {
                case WorldBatchEntryKind.FullRecord:
                    return 24 + (entry.Record.Archetype?.Length ?? 0) * 3 + (entry.Record.Payload?.Length ?? 0);
                case WorldBatchEntryKind.AircraftDelta:
                    return 56;
                case WorldBatchEntryKind.CampaignDelta:
                    int turretBytes = 0;
                    if (!entry.CampaignDelta.ReuseTurrets && entry.CampaignDelta.Turrets != null)
                        turretBytes = 1 + entry.CampaignDelta.Turrets.Length * 32;
                    return (entry.CampaignDelta.HasBasePos ? 48 : 66) + turretBytes;
                case WorldBatchEntryKind.Remove:
                    return 11;
                default:
                    return 16;
            }
        }

        internal static byte[] Batch(WorldScope scope, System.Collections.Generic.IList<WorldBatchEntry> entries)
        {
            if (entries == null || entries.Count == 0 || entries.Count > byte.MaxValue)
                throw new ArgumentException("Invalid world batch count");

            bool hasBaseTime = false;
            bool hasFullRecord = false;
            double baseTime = 0.0;
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (entry.Kind == WorldBatchEntryKind.Remove) continue;
                if (entry.Kind == WorldBatchEntryKind.FullRecord) hasFullRecord = true;
                if (!hasBaseTime)
                {
                    hasBaseTime = true;
                    baseTime = entry.Kind == WorldBatchEntryKind.FullRecord ? entry.Record.CapturedAt
                        : entry.Kind == WorldBatchEntryKind.AircraftDelta ? entry.AircraftDelta.CapturedAt
                        : entry.CampaignDelta.CapturedAt;
                }
            }

            bool compactBaseTime = hasBaseTime && !hasFullRecord && PacketWriter.CanPackCompactTime(baseTime);
            byte batchFlags = 0;
            if (hasBaseTime) batchFlags |= BatchFlagHasBaseTime;
            if (compactBaseTime)
            {
                batchFlags |= BatchFlagCompactBaseTime;
                baseTime = Math.Round(baseTime * 10000.0) * 0.0001;
            }

            var w = Begin(PacketType.WorldStateBatch, scope);
            w.Write((byte)entries.Count);
            w.Write(batchFlags);
            if (hasBaseTime)
            {
                if (compactBaseTime) w.WriteCompactTime(baseTime);
                else w.Write(baseTime);
            }

            bool wroteBaseEntry = false;
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                w.Write((byte)entry.Kind);
                switch (entry.Kind)
                {
                    case WorldBatchEntryKind.FullRecord:
                        WriteCompactRecordBody(w, entry.Record, baseTime, isFirstTimeEntry: !wroteBaseEntry);
                        wroteBaseEntry = true;
                        break;
                    case WorldBatchEntryKind.AircraftDelta:
                        WriteAircraftDeltaBody(w, entry.AircraftDelta, baseTime, isFirstTimeEntry: !wroteBaseEntry);
                        wroteBaseEntry = true;
                        break;
                    case WorldBatchEntryKind.CampaignDelta:
                        WriteCampaignDeltaBody(w, entry.CampaignDelta, baseTime, isFirstTimeEntry: !wroteBaseEntry);
                        wroteBaseEntry = true;
                        break;
                    case WorldBatchEntryKind.Remove:
                        w.WriteVarUInt64(entry.RemoveId);
                        break;
                    default:
                        throw new ArgumentException("Unknown world batch entry kind");
                }
            }
            return w.ToArray();
        }

        internal static WorldBatch ReadBatch(byte[] frame) => Read(frame, PacketType.WorldStateBatch, (r, scope) =>
        {
            int count = r.ReadByte();
            if (count == 0)
                throw new InvalidDataException("Empty world batch");
            byte batchFlags = r.ReadByte();
            if ((batchFlags & ~BatchKnownFlags) != 0)
                throw new InvalidDataException("Unknown world batch flags");
            bool hasBaseTime = (batchFlags & BatchFlagHasBaseTime) != 0;
            bool compactBaseTime = (batchFlags & BatchFlagCompactBaseTime) != 0;
            if (compactBaseTime && !hasBaseTime)
                throw new InvalidDataException("Compact batch time without base time");
            double baseTime = 0.0;
            if (hasBaseTime)
            {
                baseTime = compactBaseTime ? r.ReadCompactTime() : r.ReadDouble();
                if (double.IsNaN(baseTime) || double.IsInfinity(baseTime) || baseTime < 0.0)
                    throw new InvalidDataException("Invalid world batch base time");
            }

            var entries = new WorldBatchEntry[count];
            bool readBaseEntry = false;
            for (int i = 0; i < count; i++)
            {
                var kind = (WorldBatchEntryKind)r.ReadByte();
                switch (kind)
                {
                    case WorldBatchEntryKind.FullRecord:
                        if (!hasBaseTime) throw new InvalidDataException("FullRecord without batch base time");
                        entries[i] = new WorldBatchEntry
                        {
                            Kind = kind,
                            Record = ReadCompactRecordBody(r, scope, baseTime, isFirstTimeEntry: !readBaseEntry)
                        };
                        readBaseEntry = true;
                        break;
                    case WorldBatchEntryKind.AircraftDelta:
                        if (!hasBaseTime) throw new InvalidDataException("AircraftDelta without batch base time");
                        entries[i] = new WorldBatchEntry
                        {
                            Kind = kind,
                            AircraftDelta = ReadAircraftDeltaBody(r, baseTime, isFirstTimeEntry: !readBaseEntry)
                        };
                        readBaseEntry = true;
                        break;
                    case WorldBatchEntryKind.CampaignDelta:
                        if (!hasBaseTime) throw new InvalidDataException("CampaignDelta without batch base time");
                        entries[i] = new WorldBatchEntry
                        {
                            Kind = kind,
                            CampaignDelta = ReadCampaignDeltaBody(r, baseTime, isFirstTimeEntry: !readBaseEntry)
                        };
                        readBaseEntry = true;
                        break;
                    case WorldBatchEntryKind.Remove:
                        ulong removeId = r.ReadVarUInt64();
                        if (removeId == 0) throw new InvalidDataException("World remove ID is zero");
                        entries[i] = new WorldBatchEntry { Kind = kind, RemoveId = removeId };
                        break;
                    default:
                        throw new InvalidDataException("Unknown world batch entry kind");
                }
            }
            return new WorldBatch { Scope = scope, Entries = entries };
        });

        private static void WriteBatchDeltaTime(PacketWriter w, double capturedAt, double baseTime)
        {
            double diff = capturedAt - baseTime;
            if (!double.IsNaN(diff) && !double.IsInfinity(diff) && Math.Abs(diff) <= 3600.0)
            {
                long tenths = (long)Math.Round(diff * 10000.0);
                if (Math.Abs(tenths) <= MaxDeltaTenthsMs)
                {
                    w.WriteZigZagVarInt64(tenths);
                    return;
                }
            }
            w.WriteZigZagVarInt64(ExactDoubleTimeSentinel);
            w.Write(capturedAt);
        }

        private static double ReadBatchDeltaTime(PacketReader r, double baseTime)
        {
            long tenths = r.ReadZigZagVarInt64();
            if (tenths == ExactDoubleTimeSentinel)
            {
                double exact = r.ReadDouble();
                if (double.IsNaN(exact) || double.IsInfinity(exact) || exact < 0.0)
                    throw new InvalidDataException("Invalid exact batch entry time");
                return exact;
            }
            if (tenths < -MaxDeltaTenthsMs || tenths > MaxDeltaTenthsMs)
                throw new InvalidDataException("Out-of-range batch delta time");
            double value = baseTime + tenths * 0.0001;
            return value < 0.0 ? 0.0 : value;
        }

        private static void WriteCompactRecordBody(PacketWriter w, WorldRecord record, double baseTime, bool isFirstTimeEntry)
        {
            w.WriteVarUInt64(record.Id);
            w.WriteVarUInt32(record.Version);
            w.Write((byte)record.Kind);
            w.WriteVarUInt64(record.Owner);
            w.WriteVarUInt32(record.Life);
            w.Write(record.Archetype ?? "");
            if (!isFirstTimeEntry)
            {
                bool same = record.CapturedAt == baseTime;
                w.Write(same);
                if (!same) w.Write(record.CapturedAt);
            }
            w.WriteVarUInt32((uint)record.Payload.Length);
            w.Write(record.Payload);
        }

        private static WorldRecord ReadCompactRecordBody(PacketReader r, WorldScope scope, double baseTime, bool isFirstTimeEntry)
        {
            ulong id = r.ReadVarUInt64();
            uint version = r.ReadVarUInt32();
            var kind = (WorldObjectKind)r.ReadByte();
            ulong owner = r.ReadVarUInt64();
            uint life = r.ReadVarUInt32();
            string archetype = r.ReadString();
            double capturedAt = isFirstTimeEntry || r.ReadBoolean() ? baseTime : r.ReadDouble();
            uint lengthU = r.ReadVarUInt32();
            if (lengthU > WorldRecord.MaxPayloadBytes || (int)lengthU > r.Length - r.Position)
                throw new InvalidDataException("Invalid compact world payload length");
            return WorldRecord.CreateOwned(scope, id, version, kind, owner, life, archetype, r.ReadBytesExact((int)lengthU), capturedAt);
        }

        private static void WriteAircraftDeltaBody(PacketWriter w, in WorldAircraftDelta d, double baseTime, bool isFirstTimeEntry)
        {
            w.WriteVarUInt64(d.Id);
            w.WriteVarUInt32(d.Version);
            w.WriteVarUInt32(d.BaseMetaVersion);
            w.WriteVarUInt32(d.Life);
            if (!isFirstTimeEntry) WriteBatchDeltaTime(w, d.CapturedAt, baseTime);
            w.WriteVarUInt32(d.StreamSeq);
            WorldActorState.WriteCompactMotion(w, d.Motion);
        }

        private static WorldAircraftDelta ReadAircraftDeltaBody(PacketReader r, double baseTime, bool isFirstTimeEntry)
        {
            ulong id = r.ReadVarUInt64();
            uint version = r.ReadVarUInt32();
            uint baseMeta = r.ReadVarUInt32();
            uint life = r.ReadVarUInt32();
            double capturedAt = isFirstTimeEntry ? baseTime : ReadBatchDeltaTime(r, baseTime);
            uint streamSeq = r.ReadVarUInt32();
            if (id == 0 || version == 0 || baseMeta == 0 || life == 0 || double.IsNaN(capturedAt) || double.IsInfinity(capturedAt))
                throw new InvalidDataException("Invalid aircraft delta header");
            var motion = WorldActorState.ReadCompactMotion(r, 0, streamSeq, null);
            return new WorldAircraftDelta
            {
                Id = id, Version = version, BaseMetaVersion = baseMeta,
                Life = life, CapturedAt = capturedAt, StreamSeq = streamSeq, Motion = motion
            };
        }

        private static void WriteCampaignDeltaBody(PacketWriter w, in WorldCampaignDelta d, double baseTime, bool isFirstTimeEntry)
        {
            w.WriteVarUInt64(d.Id);
            w.WriteVarUInt32(d.Version);
            w.WriteVarUInt32(d.BaseMetaVersion);
            if (!isFirstTimeEntry) WriteBatchDeltaTime(w, d.CapturedAt, baseTime);
            w.WriteVarUInt32(d.SequenceNumber);

            double relX = d.PosX - d.BasePosX;
            double relY = d.PosY - d.BasePosY;
            double relZ = d.PosZ - d.BasePosZ;
            bool relPosMM = d.HasBasePos && PacketWriter.CanPackMillimeters(relX, relY, relZ);

            byte deltaFlags = 0;
            if (d.VelX != 0f || d.VelY != 0f || d.VelZ != 0f) deltaFlags |= CampaignDeltaHasVel;
            if (d.AngVelX != 0f || d.AngVelY != 0f || d.AngVelZ != 0f) deltaFlags |= CampaignDeltaHasAngVel;
            if (d.RadarTargetId != 0) deltaFlags |= CampaignDeltaHasRadarTarget;
            if (d.ReuseTurrets) deltaFlags |= CampaignDeltaReuseTurrets;
            else if (d.Turrets != null && d.Turrets.Length > 0) deltaFlags |= CampaignDeltaHasTurrets;
            if (relPosMM) deltaFlags |= CampaignDeltaRelPosMM;
            if (!d.ReuseRot) deltaFlags |= CampaignDeltaHasRot;
            if (!d.ReuseFlags) deltaFlags |= CampaignDeltaHasFlags;

            w.Write(deltaFlags);
            if ((deltaFlags & CampaignDeltaHasFlags) != 0) w.Write(d.Flags);
            w.Write(d.Timestamp);
            if (relPosMM)
            {
                w.WriteZigZagVarInt64((long)Math.Round(relX * 1000.0));
                w.WriteZigZagVarInt64((long)Math.Round(relY * 1000.0));
                w.WriteZigZagVarInt64((long)Math.Round(relZ * 1000.0));
            }
            else
            {
                w.Write(d.PosX);
                w.Write(d.PosY);
                w.Write(d.PosZ);
            }
            if ((deltaFlags & CampaignDeltaHasRot) != 0)
                w.WriteCompactQuaternion(d.RotX, d.RotY, d.RotZ, d.RotW);
            if ((deltaFlags & CampaignDeltaHasVel) != 0)
            {
                w.Write(PacketSerializer.QuantizeVelocity(d.VelX));
                w.Write(PacketSerializer.QuantizeVelocity(d.VelY));
                w.Write(PacketSerializer.QuantizeVelocity(d.VelZ));
            }
            if ((deltaFlags & CampaignDeltaHasAngVel) != 0)
            {
                w.Write(PacketSerializer.QuantizeAngularVelocity(d.AngVelX));
                w.Write(PacketSerializer.QuantizeAngularVelocity(d.AngVelY));
                w.Write(PacketSerializer.QuantizeAngularVelocity(d.AngVelZ));
            }
            if ((deltaFlags & CampaignDeltaHasRadarTarget) != 0)
                w.WriteVarUInt64(d.RadarTargetId);
            if ((deltaFlags & CampaignDeltaHasTurrets) != 0)
            {
                int count = Math.Min(d.Turrets.Length, 32);
                w.Write((byte)count);
                for (int i = 0; i < count; i++)
                {
                    var t = d.Turrets[i];
                    w.Write(t.Flags);
                    if ((t.Flags & TurretAimState.FlagLauncherState) != 0)
                        w.WriteVarUInt32(t.LauncherMissiles);
                    if ((t.Flags & TurretAimState.FlagRadarState) != 0)
                    {
                        w.Write(t.RadarActive);
                        w.WriteVarUInt64(t.RadarTargetId);
                    }
                    if (!t.IsEngaged) continue;
                    w.Write(t.AimOffsetX);
                    w.Write(t.AimOffsetY);
                    w.Write(t.AimOffsetZ);
                    w.Write(PacketSerializer.QuantizeVelocity(t.AimVelX));
                    w.Write(PacketSerializer.QuantizeVelocity(t.AimVelY));
                    w.Write(PacketSerializer.QuantizeVelocity(t.AimVelZ));
                }
            }
        }

        private static WorldCampaignDelta ReadCampaignDeltaBody(PacketReader r, double baseTime, bool isFirstTimeEntry)
        {
            ulong id = r.ReadVarUInt64();
            uint version = r.ReadVarUInt32();
            uint baseMeta = r.ReadVarUInt32();
            double capturedAt = isFirstTimeEntry ? baseTime : ReadBatchDeltaTime(r, baseTime);
            uint seq = r.ReadVarUInt32();
            if (id == 0 || version == 0 || baseMeta == 0 || double.IsNaN(capturedAt) || double.IsInfinity(capturedAt))
                throw new InvalidDataException("Invalid campaign delta header");

            byte deltaFlags = r.ReadByte();
            bool hasTurrets = (deltaFlags & CampaignDeltaHasTurrets) != 0;
            bool reuseTurrets = (deltaFlags & CampaignDeltaReuseTurrets) != 0;
            if (hasTurrets && reuseTurrets)
                throw new InvalidDataException("Conflicting campaign delta turret flags");

            bool relPosMM = (deltaFlags & CampaignDeltaRelPosMM) != 0;
            bool hasRot = (deltaFlags & CampaignDeltaHasRot) != 0;
            bool hasFlags = (deltaFlags & CampaignDeltaHasFlags) != 0;

            var d = new WorldCampaignDelta
            {
                Id = id, Version = version, BaseMetaVersion = baseMeta,
                CapturedAt = capturedAt, SequenceNumber = seq,
                IsRelativePos = relPosMM,
                ReuseRot = !hasRot,
                ReuseFlags = !hasFlags,
                ReuseTurrets = reuseTurrets,
                Flags = hasFlags ? r.ReadByte() : (byte)0,
                Timestamp = r.ReadSingle()
            };
            if (relPosMM)
            {
                d.PosX = r.ReadZigZagVarInt64() * 0.001;
                d.PosY = r.ReadZigZagVarInt64() * 0.001;
                d.PosZ = r.ReadZigZagVarInt64() * 0.001;
            }
            else
            {
                d.PosX = r.ReadDouble(); d.PosY = r.ReadDouble(); d.PosZ = r.ReadDouble();
            }
            if (hasRot)
                r.ReadCompactQuaternion(out d.RotX, out d.RotY, out d.RotZ, out d.RotW);
            else
                d.RotW = 1f;
            if ((deltaFlags & CampaignDeltaHasVel) != 0)
            {
                d.VelX = PacketSerializer.DequantizeVelocity(r.ReadInt16());
                d.VelY = PacketSerializer.DequantizeVelocity(r.ReadInt16());
                d.VelZ = PacketSerializer.DequantizeVelocity(r.ReadInt16());
            }
            if ((deltaFlags & CampaignDeltaHasAngVel) != 0)
            {
                d.AngVelX = PacketSerializer.DequantizeAngularVelocity(r.ReadInt16());
                d.AngVelY = PacketSerializer.DequantizeAngularVelocity(r.ReadInt16());
                d.AngVelZ = PacketSerializer.DequantizeAngularVelocity(r.ReadInt16());
            }
            if ((deltaFlags & CampaignDeltaHasRadarTarget) != 0)
                d.RadarTargetId = r.ReadVarUInt64();
            if (hasTurrets)
            {
                int count = r.ReadByte();
                if (count == 0 || count > 32)
                    throw new InvalidDataException("Invalid campaign delta turret count");
                d.Turrets = new TurretAimState[count];
                for (int i = 0; i < count; i++)
                {
                    var t = new TurretAimState { Flags = r.ReadByte() };
                    if ((t.Flags & TurretAimState.FlagLauncherState) != 0)
                    {
                        uint m = r.ReadVarUInt32();
                        if (m > ushort.MaxValue) throw new InvalidDataException("Invalid launcher missile count");
                        t.LauncherMissiles = (ushort)m;
                    }
                    if ((t.Flags & TurretAimState.FlagRadarState) != 0)
                    {
                        t.RadarActive = r.ReadBoolean();
                        t.RadarTargetId = r.ReadVarUInt64();
                    }
                    if (t.IsEngaged)
                    {
                        t.AimOffsetX = r.ReadSingle();
                        t.AimOffsetY = r.ReadSingle();
                        t.AimOffsetZ = r.ReadSingle();
                        t.AimVelX = PacketSerializer.DequantizeVelocity(r.ReadInt16());
                        t.AimVelY = PacketSerializer.DequantizeVelocity(r.ReadInt16());
                        t.AimVelZ = PacketSerializer.DequantizeVelocity(r.ReadInt16());
                    }
                    d.Turrets[i] = t;
                }
            }
            return d;
        }

        internal static byte[] PoseInput(WorldScope scope, uint life, uint loadoutEpoch, uint sequence,
            double hostTime, AircraftStatePacket motion, string belt, bool includeIdentity)
        {
            byte flags = 0;
            bool hasBelt = includeIdentity && !string.IsNullOrEmpty(belt);
            bool hasType = includeIdentity && !string.IsNullOrEmpty(motion.AircraftType);
            bool compactTime = PacketWriter.CanPackCompactTime(hostTime);
            if (hasBelt) flags |= PoseInputHasBelt;
            if (hasType) flags |= PoseInputHasAircraftType;
            if (loadoutEpoch != 0) flags |= PoseInputHasEpoch;
            if (compactTime) flags |= PoseInputCompactTime;

            var w = Begin(PacketType.WorldPoseInput, scope);
            w.Write(flags);
            w.WriteVarUInt32(life);
            if ((flags & PoseInputHasEpoch) != 0) w.WriteVarUInt32(loadoutEpoch);
            w.WriteVarUInt32(sequence);
            if (compactTime) w.WriteCompactTime(hostTime);
            else w.Write(hostTime);
            if (hasBelt) w.Write(belt);
            if (hasType) w.Write(motion.AircraftType);
            WorldActorState.WriteCompactMotion(w, motion);
            return w.ToArray();
        }

        internal static WorldPoseInputFrame ReadPoseInput(byte[] frame, ulong senderPeerId) => Read(frame, PacketType.WorldPoseInput, (r, scope) =>
        {
            byte flags = r.ReadByte();
            if ((flags & ~PoseInputKnownFlags) != 0)
                throw new InvalidDataException("Unknown pose input flags");
            uint life = r.ReadVarUInt32();
            uint epoch = (flags & PoseInputHasEpoch) != 0 ? r.ReadVarUInt32() : 0u;
            uint seq = r.ReadVarUInt32();
            double hostTime = (flags & PoseInputCompactTime) != 0 ? r.ReadCompactTime() : r.ReadDouble();
            string belt = (flags & PoseInputHasBelt) != 0 ? r.ReadString() : "";
            string type = (flags & PoseInputHasAircraftType) != 0 ? r.ReadString() : null;
            if (belt.Length > 256 || (type != null && type.Length > 256))
                throw new InvalidDataException("Oversized pose input identity");
            var motion = WorldActorState.ReadCompactMotion(r, senderPeerId, seq, type);
            var input = new WorldInput
            {
                Scope = scope,
                Life = life,
                LoadoutEpoch = epoch,
                Kind = WorldInputKind.AircraftPose,
                Sequence = seq,
                HostTime = hostTime,
                Payload = Array.Empty<byte>()
            };
            return new WorldPoseInputFrame { Input = input, Motion = motion, Belt = belt };
        });

        private static PacketWriter Begin(PacketType type, WorldScope scope)
        {
            if (!scope.IsValid) throw new ArgumentException("Inactive world scope");
            var w = PacketWriter.Acquire();
            w.Write((byte)type); w.Write(scope.Session); w.Write(scope.Match);
            return w;
        }

        private static T Read<T>(byte[] frame, PacketType expected, Func<PacketReader, WorldScope, T> decode) where T : class
        {
            if (frame == null || frame.Length < 13 || frame.Length > MaxFrameBytes || frame[0] != (byte)expected)
                return null;
            var r = PacketReader.Acquire(frame);
            try
            {
                r.ReadByte();
                var scope = new WorldScope(r.ReadUInt64(), r.ReadUInt32());
                if (!scope.IsValid) return null;
                T result = decode(r, scope);
                return r.Position == r.Length ? result : null;
            }
            catch (InvalidDataException) { return null; }
            catch (IOException) { return null; }
            catch (ArgumentException) { return null; }
            catch (FormatException) { return null; }
            finally { r.Release(); }
        }
    }
}
