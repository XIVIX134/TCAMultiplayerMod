using System;
using System.Collections.Generic;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Sync
{
    internal sealed class WorldSyncChannel : IDisposable
    {
        private sealed class PendingPeer
        {
            internal readonly Queue<ulong> PriorityOrder = new Queue<ulong>();
            internal readonly Queue<ulong> RegularOrder = new Queue<ulong>();
            internal readonly Dictionary<ulong, WorldRecord> States = new Dictionary<ulong, WorldRecord>();
            internal readonly HashSet<ulong> Reliable = new HashSet<ulong>();
            internal readonly Queue<ulong> Removals = new Queue<ulong>();
            internal readonly List<WorldBatchEntry> UnreliableBatch = new List<WorldBatchEntry>(32);
            internal readonly List<WorldBatchEntry> ReliableBatch = new List<WorldBatchEntry>(32);
            internal int UnreliableBatchBytes = WorldCodec.BatchHeaderBytes;
            internal int ReliableBatchBytes = WorldCodec.BatchHeaderBytes;
            internal bool HasQueued => PriorityOrder.Count > 0 || RegularOrder.Count > 0;
            internal ulong DequeueNext() => PriorityOrder.Count > 0 ? PriorityOrder.Dequeue() : RegularOrder.Dequeue();
        }

        private sealed class EntityMeta
        {
            internal uint Version;
            internal uint Life;
            internal WorldObjectKind Kind;
            internal WorldActorState Actor;
            internal CampaignEntityStatePacket Campaign;
            internal bool HasCampaign;
        }

        private struct DeferredRepair
        {
            internal uint Version;
            internal float DueAt;
        }

        private const float StreamingAircraftDeferSeconds = 0.25f;
        private const uint StreamingAircraftMaxVersionLag = 8;
        // Keep coalesced batches safely under Ethernet/UDP MTU so neither unreliable
        // nor reliable batches trigger IP fragmentation; oversized single records
        // auto-promote directly to reliable fragmentation.
        private const int MaxBatchPayloadBytes = 1120;
        private const int MaxBatchEntries = 128;
        // Per-peer repair request token bucket: allows a full join/map baseline burst
        // while preventing a buggy or flooded peer from starving other clients.
        private const float MaxRepairTokensPerPeer = 512f;
        private const float RepairTokensPerSecond = 512f;
        private const int MaxDrainRecordsPerUpdate = 256;
        private const float MaxQuantizableSpeed = 990f;

        private readonly GameSession _session;
        private readonly ConnectionManager _connection;
        private readonly Dictionary<ulong, PendingPeer> _pending = new Dictionary<ulong, PendingPeer>();
        private readonly Dictionary<ulong, float> _repairTokens = new Dictionary<ulong, float>();
        private readonly Dictionary<ulong, WorldRecord> _lastOwnerAircraftQueued = new Dictionary<ulong, WorldRecord>();
        private readonly Dictionary<ulong, EntityMeta> _hostMeta = new Dictionary<ulong, EntityMeta>();
        private readonly Dictionary<(ulong Peer, ulong Id), EntityMeta> _peerMeta = new Dictionary<(ulong, ulong), EntityMeta>();
        private readonly Dictionary<ulong, EntityMeta> _clientMeta = new Dictionary<ulong, EntityMeta>();
        private readonly Dictionary<ulong, float> _lastAircraftAcceptedAt = new Dictionary<ulong, float>();
        private readonly Dictionary<ulong, int> _aircraftAcceptedCount = new Dictionary<ulong, int>();
        private readonly Dictionary<ulong, DeferredRepair> _deferredRepairs = new Dictionary<ulong, DeferredRepair>();
        private readonly List<ulong> _peers = new List<ulong>();
        private readonly List<ulong> _dueRepairs = new List<ulong>();
        private readonly List<(ulong Peer, ulong Id)> _peerMetaRemoveScratch = new List<(ulong, ulong)>();
        private readonly WorldBatchEntry[] _singleEntryScratch = new WorldBatchEntry[1];
        private float _inventoryElapsed = 2;
        private float _clientElapsed;
        private bool _clientUpdating;
        private int _nextPeer;
        private bool _disposed;
        private bool _resetting;
        internal ReplicatedWorld World { get; }
        internal long RecordsSent { get; private set; }
        internal long DeltasSent { get; private set; }
        internal long BatchesSent { get; private set; }
        internal long RepairRecordsRequested { get; private set; }
        internal long RejectedFrames { get; private set; }
        internal long RateLimitedRepairIds { get; private set; }

        internal WorldSyncChannel(GameSession session, ConnectionManager connection, WorldScope scope, Func<double> clock = null)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            World = new ReplicatedWorld(session.IsHost, scope, clock);
            World.Changed += OnChanged;
            World.Removed += OnRemoved;
            connection.Router.Register(PacketType.WorldState, OnState);
            connection.Router.Register(PacketType.WorldStateBatch, OnBatch);
            connection.Router.Register(PacketType.WorldInventory, OnInventory);
            connection.Router.Register(PacketType.WorldRepairRequest, OnRequest);
            connection.Router.Register(PacketType.WorldRemove, OnRemove);
            connection.OnPeerLeft += OnPeerLeft;
        }

        internal void Reset(WorldScope scope)
        {
            _resetting = true;
            try { World.Reset(scope); }
            finally { _resetting = false; }
            _pending.Clear();
            _repairTokens.Clear();
            _lastOwnerAircraftQueued.Clear();
            _hostMeta.Clear();
            _peerMeta.Clear();
            _clientMeta.Clear();
            _lastAircraftAcceptedAt.Clear();
            _aircraftAcceptedCount.Clear();
            _deferredRepairs.Clear();
            _inventoryElapsed = 2;
            _clientElapsed = 0;
            _clientUpdating = false;
        }

        internal byte[] CaptureJoinBaseline(ulong peer)
        {
            if (!_session.IsHost || !World.Scope.IsValid) return null;
            var inventory = World.Inventory();
            foreach (var record in World.Objects.Values) Queue(peer, record, true);
            return WorldCodec.Inventory(inventory);
        }

        internal void AcceptJoinBaseline(byte[] inventory) => OnInventory(1, inventory);

        internal void SendRecordReliably(WorldRecord record, ulong? peer = null)
        {
            if (!_session.IsHost || _disposed) return;
            if (peer.HasValue) Queue(peer.Value, record, true);
            else foreach (ulong recipient in _connection.ConnectedPeers) Queue(recipient, record, true);
        }

        internal void Update(float deltaTime)
        {
            if (_disposed || !World.Scope.IsValid) return;
            if (float.IsNaN(deltaTime) || float.IsInfinity(deltaTime) || deltaTime < 0) return;
            if (!_session.IsHost)
            {
                _clientUpdating = true;
                _clientElapsed += deltaTime;
                FlushDueDeferredRepairs();
                return;
            }
            _peers.Clear(); _peers.AddRange(_connection.ConnectedPeers);
            if (_peers.Count == 0) return;

            if (deltaTime > 0f)
            {
                for (int i = 0; i < _peers.Count; i++)
                {
                    ulong peer = _peers[i];
                    if (_repairTokens.TryGetValue(peer, out float tokens))
                        _repairTokens[peer] = Math.Min(MaxRepairTokensPerPeer, tokens + deltaTime * RepairTokensPerSecond);
                }
            }

            // Drain queued object removals first (tiny 2-11 B entries, coalesced into
            // reliable batches so retiring bullets/flares don't flood individual datagrams).
            for (int i = 0; i < _peers.Count; i++)
            {
                ulong peer = _peers[i];
                if (!_pending.TryGetValue(peer, out var pending) || pending.Removals.Count == 0) continue;
                while (pending.Removals.Count > 0)
                {
                    ulong removeId = pending.Removals.Dequeue();
                    AppendToBatch(peer, pending, new WorldBatchEntry
                    {
                        Kind = WorldBatchEntryKind.Remove,
                        RemoveId = removeId
                    }, reliable: true);
                }
            }

            int bytesLeft = 32 * 1024, idlePeers = 0, sent = 0;
            // Only count actual transmitted records against the per-frame slot cap so
            // idle peers and tombstoned entries cannot collapse drain throughput.
            while (_peers.Count > 0 && bytesLeft > 0 && idlePeers < _peers.Count && sent < MaxDrainRecordsPerUpdate)
            {
                if (_nextPeer >= _peers.Count) _nextPeer = 0;
                ulong peer = _peers[_nextPeer++];
                if (!_pending.TryGetValue(peer, out var pending) || !pending.HasQueued)
                { idlePeers++; continue; }

                WorldRecord record = null;
                bool reliable = false;
                while (pending.HasQueued)
                {
                    ulong id = pending.DequeueNext();
                    reliable = pending.Reliable.Remove(id);
                    if (!pending.States.TryGetValue(id, out var candidate)) continue;
                    pending.States.Remove(id);
                    if (!candidate.Scope.Equals(World.Scope) || !World.Objects.ContainsKey(id)) continue;
                    record = candidate;
                    break;
                }
                if (record == null)
                { idlePeers++; continue; }

                idlePeers = 0;
                var entry = BuildOutgoingEntry(peer, record, reliable);
                int est = WorldCodec.EstimateBatchEntryBytes(entry);
                if (entry.Kind == WorldBatchEntryKind.FullRecord
                    && WorldCodec.BatchHeaderBytes + est > MaxBatchPayloadBytes)
                {
                    // Oversized record: flush directly via reliable fragmentation so MTU is never exceeded.
                    var bytes = WorldCodec.Record(record);
                    _connection.SendReliable(peer, bytes);
                    RecordReliablePeerMeta(peer, record);
                    bytesLeft -= bytes.Length;
                }
                else
                {
                    AppendToBatch(peer, pending, entry, reliable);
                    bytesLeft -= est;
                }
                if (entry.Kind == WorldBatchEntryKind.AircraftDelta || entry.Kind == WorldBatchEntryKind.CampaignDelta)
                    DeltasSent++;
                sent++;
                RecordsSent++;
            }

            // Flush all remaining coalesced batches on this exact frame (zero added latency).
            for (int i = 0; i < _peers.Count; i++)
            {
                ulong peer = _peers[i];
                if (!_pending.TryGetValue(peer, out var pending)) continue;
                FlushBatch(peer, pending, reliable: true);
                FlushBatch(peer, pending, reliable: false);
            }

            _inventoryElapsed += deltaTime;
            if (_inventoryElapsed >= 2f && !HasPendingReliableBirths())
            {
                _inventoryElapsed = 0;
                FlushOwnerAircraftHeartbeats();
                _connection.BroadcastReliable(WorldCodec.Inventory(World.Inventory()));
            }
        }

        private WorldBatchEntry BuildOutgoingEntry(ulong peer, WorldRecord record, bool reliable)
        {
            if (!reliable && _peerMeta.TryGetValue((peer, record.Id), out var peerMeta)
                && _hostMeta.TryGetValue(record.Id, out var hostMeta))
            {
                if (record.Kind == WorldObjectKind.Aircraft
                    && peerMeta.Kind == WorldObjectKind.Aircraft
                    && peerMeta.Life == record.Life
                    && peerMeta.Actor != null && hostMeta.Actor != null
                    && peerMeta.Actor.HasSameAuthoritativeMetadata(hostMeta.Actor))
                {
                    return new WorldBatchEntry
                    {
                        Kind = WorldBatchEntryKind.AircraftDelta,
                        AircraftDelta = new WorldAircraftDelta
                        {
                            Id = record.Id,
                            Version = record.Version,
                            BaseMetaVersion = peerMeta.Version,
                            Life = record.Life,
                            CapturedAt = record.CapturedAt,
                            StreamSeq = hostMeta.Actor.Motion.SequenceNumber,
                            Motion = hostMeta.Actor.Motion
                        }
                    };
                }
                if ((record.Kind == WorldObjectKind.Vehicle || record.Kind == WorldObjectKind.CampaignAircraft)
                    && peerMeta.Kind == record.Kind
                    && peerMeta.HasCampaign && hostMeta.HasCampaign
                    && SameStaticCampaignMeta(peerMeta.Campaign, hostMeta.Campaign)
                    && CanQuantizeCampaignVelocity(hostMeta.Campaign))
                {
                    var b = peerMeta.Campaign;
                    var c = hostMeta.Campaign;
                    bool reuseRot = SameRotation(b, c);
                    bool reuseFlags = b.Flags == c.Flags;
                    bool reuseTurrets = SameTurrets(b.Turrets, c.Turrets);
                    return new WorldBatchEntry
                    {
                        Kind = WorldBatchEntryKind.CampaignDelta,
                        CampaignDelta = new WorldCampaignDelta
                        {
                            Id = record.Id,
                            Version = record.Version,
                            BaseMetaVersion = peerMeta.Version,
                            CapturedAt = record.CapturedAt,
                            SequenceNumber = c.SequenceNumber,
                            PosX = c.PosX, PosY = c.PosY, PosZ = c.PosZ,
                            HasBasePos = true,
                            BasePosX = b.PosX, BasePosY = b.PosY, BasePosZ = b.PosZ,
                            RotX = c.RotX, RotY = c.RotY, RotZ = c.RotZ, RotW = c.RotW,
                            ReuseRot = reuseRot,
                            VelX = c.VelX, VelY = c.VelY, VelZ = c.VelZ,
                            AngVelX = c.AngVelX, AngVelY = c.AngVelY, AngVelZ = c.AngVelZ,
                            Flags = c.Flags,
                            ReuseFlags = reuseFlags,
                            Timestamp = c.Timestamp,
                            RadarTargetId = c.RadarTargetId,
                            Turrets = reuseTurrets ? null : c.Turrets,
                            ReuseTurrets = reuseTurrets
                        }
                    };
                }
            }
            return new WorldBatchEntry { Kind = WorldBatchEntryKind.FullRecord, Record = record };
        }

        private static bool SameRotation(in CampaignEntityStatePacket a, in CampaignEntityStatePacket b)
            => a.RotX == b.RotX && a.RotY == b.RotY && a.RotZ == b.RotZ && a.RotW == b.RotW;

        private static bool SameTurrets(TurretAimState[] a, TurretAimState[] b)
        {
            int lenA = a?.Length ?? 0;
            int lenB = b?.Length ?? 0;
            if (lenA != lenB) return false;
            for (int i = 0; i < lenA; i++)
            {
                var x = a[i]; var y = b[i];
                if (x.Flags != y.Flags
                    || x.LauncherMissiles != y.LauncherMissiles
                    || x.RadarActive != y.RadarActive
                    || x.RadarTargetId != y.RadarTargetId)
                    return false;
                if (x.IsEngaged && (x.AimOffsetX != y.AimOffsetX || x.AimOffsetY != y.AimOffsetY || x.AimOffsetZ != y.AimOffsetZ
                    || x.AimVelX != y.AimVelX || x.AimVelY != y.AimVelY || x.AimVelZ != y.AimVelZ))
                    return false;
            }
            return true;
        }

        private static WorldActorState ReadCachedActor(WorldRecord record)
        {
            if (record.CachedParsed is WorldActorState cached) return cached;
            var parsed = WorldActorState.Deserialize(record.Payload);
            if (parsed != null) record.CachedParsed = parsed;
            return parsed;
        }

        private static CampaignEntityStatePacket ReadCachedCampaign(WorldRecord record)
        {
            if (record.CachedParsed is CampaignEntityStatePacket cached) return cached;
            var parsed = PacketSerializer.DeserializeCampaignEntityState(record.Payload);
            if (parsed.EntityId != 0) record.CachedParsed = parsed;
            return parsed;
        }

        private static void StoreActorMeta<TKey>(Dictionary<TKey, EntityMeta> map, TKey key, uint version, uint life, WorldActorState actor)
        {
            if (!map.TryGetValue(key, out var meta))
                map[key] = meta = new EntityMeta();
            meta.Version = version;
            meta.Life = life;
            meta.Kind = WorldObjectKind.Aircraft;
            meta.Actor = actor;
            meta.HasCampaign = false;
            meta.Campaign = default;
        }

        private static void StoreCampaignMeta<TKey>(Dictionary<TKey, EntityMeta> map, TKey key, uint version, WorldObjectKind kind, in CampaignEntityStatePacket camp)
        {
            if (!map.TryGetValue(key, out var meta))
                map[key] = meta = new EntityMeta();
            meta.Version = version;
            meta.Life = 0;
            meta.Kind = kind;
            meta.Actor = null;
            meta.Campaign = camp;
            meta.HasCampaign = true;
        }

        private void AppendToBatch(ulong peer, PendingPeer pending, in WorldBatchEntry entry, bool reliable)
        {
            var list = reliable ? pending.ReliableBatch : pending.UnreliableBatch;
            int currentBytes = reliable ? pending.ReliableBatchBytes : pending.UnreliableBatchBytes;
            int est = WorldCodec.EstimateBatchEntryBytes(entry);
            if (list.Count > 0 && (currentBytes + est > MaxBatchPayloadBytes || list.Count >= MaxBatchEntries))
            {
                FlushBatch(peer, pending, reliable);
                currentBytes = WorldCodec.BatchHeaderBytes;
            }
            list.Add(entry);
            if (reliable) pending.ReliableBatchBytes = currentBytes + est;
            else pending.UnreliableBatchBytes = currentBytes + est;
        }

        private void FlushBatch(ulong peer, PendingPeer pending, bool reliable)
        {
            var list = reliable ? pending.ReliableBatch : pending.UnreliableBatch;
            if (list.Count == 0) return;
            byte[] frame = WorldCodec.Batch(World.Scope, list);
            if (reliable)
            {
                _connection.SendReliable(peer, frame);
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].Kind == WorldBatchEntryKind.FullRecord)
                        RecordReliablePeerMeta(peer, list[i].Record);
                }
                pending.ReliableBatchBytes = WorldCodec.BatchHeaderBytes;
            }
            else
            {
                if (frame.Length > MaxBatchPayloadBytes + 80) _connection.SendReliable(peer, frame);
                else _connection.SendUnreliable(peer, frame);
                pending.UnreliableBatchBytes = WorldCodec.BatchHeaderBytes;
            }
            list.Clear();
            BatchesSent++;
        }

        private void RecordReliablePeerMeta(ulong peer, WorldRecord record)
        {
            if (record == null) return;
            if (record.Kind == WorldObjectKind.Aircraft)
            {
                var actor = (_hostMeta.TryGetValue(record.Id, out var hm) && hm.Version == record.Version && hm.Actor != null)
                    ? hm.Actor
                    : ReadCachedActor(record);
                if (actor != null)
                    StoreActorMeta(_peerMeta, (peer, record.Id), record.Version, record.Life, actor);
            }
            else if (record.Kind == WorldObjectKind.Vehicle || record.Kind == WorldObjectKind.CampaignAircraft)
            {
                bool hasCamp = _hostMeta.TryGetValue(record.Id, out var hm) && hm.Version == record.Version && hm.HasCampaign;
                CampaignEntityStatePacket camp = hasCamp ? hm.Campaign : ReadCachedCampaign(record);
                if (camp.EntityId != 0)
                    StoreCampaignMeta(_peerMeta, (peer, record.Id), record.Version, record.Kind, camp);
            }
        }

        private static bool SameStaticCampaignMeta(in CampaignEntityStatePacket a, in CampaignEntityStatePacket b)
            => a.EntityId == b.EntityId
                && a.EntityType == b.EntityType
                && a.Coalition == b.Coalition
                && a.IsAlive == b.IsAlive
                && a.Destroyed == b.Destroyed
                && string.Equals(a.DataName ?? "", b.DataName ?? "", StringComparison.Ordinal)
                && string.Equals(a.FactionName ?? "", b.FactionName ?? "", StringComparison.Ordinal)
                && string.Equals(a.AirDefenseFormation ?? "", b.AirDefenseFormation ?? "", StringComparison.Ordinal);

        private static bool CanQuantizeCampaignVelocity(in CampaignEntityStatePacket c)
        {
            if (Math.Abs(c.VelX) > MaxQuantizableSpeed || Math.Abs(c.VelY) > MaxQuantizableSpeed || Math.Abs(c.VelZ) > MaxQuantizableSpeed)
                return false;
            if (Math.Abs(c.AngVelX) > 30f || Math.Abs(c.AngVelY) > 30f || Math.Abs(c.AngVelZ) > 30f)
                return false;
            if (c.Turrets != null)
            {
                if (c.Turrets.Length > 32) return false;
                for (int i = 0; i < c.Turrets.Length; i++)
                {
                    var t = c.Turrets[i];
                    if (t.IsEngaged && (Math.Abs(t.AimVelX) > MaxQuantizableSpeed || Math.Abs(t.AimVelY) > MaxQuantizableSpeed || Math.Abs(t.AimVelZ) > MaxQuantizableSpeed))
                        return false;
                }
            }
            return true;
        }

        private bool HasPendingReliableBirths()
        {
            foreach (ulong peer in _peers)
            {
                if (_pending.TryGetValue(peer, out var pending)
                    && (pending.Reliable.Count > 0 || pending.Removals.Count > 0))
                    return true;
            }
            return false;
        }

        private void FlushOwnerAircraftHeartbeats()
        {
            // Keep each connected client's own Aircraft record fresh ahead of the
            // periodic WorldInventory without bouncing its 60 Hz pose back every frame.
            // Use a compact AircraftDelta when static metadata matches _peerMeta.
            foreach (var record in World.Objects.Values)
            {
                if (record.Kind != WorldObjectKind.Aircraft || record.Owner == _session.LocalPeerId) continue;
                if (!_lastOwnerAircraftQueued.TryGetValue(record.Owner, out var last)
                    || last.Id != record.Id || last.Version != record.Version)
                {
                    if (_peers.Contains(record.Owner))
                    {
                        if (_pending.TryGetValue(record.Owner, out var pending))
                        {
                            pending.States.Remove(record.Id);
                            pending.Reliable.Remove(record.Id);
                        }
                        _lastOwnerAircraftQueued[record.Owner] = record;
                        var entry = BuildOutgoingEntry(record.Owner, record, reliable: false);
                        _singleEntryScratch[0] = entry;
                        _connection.SendReliable(record.Owner, WorldCodec.Batch(World.Scope, _singleEntryScratch));
                        if (entry.Kind == WorldBatchEntryKind.FullRecord)
                            RecordReliablePeerMeta(record.Owner, record);
                        else if (entry.Kind == WorldBatchEntryKind.AircraftDelta)
                            DeltasSent++;
                        RecordsSent++;
                        BatchesSent++;
                    }
                }
            }
        }

        private void OnChanged(WorldRecord record)
        {
            if (!_session.IsHost || _disposed) return;
            bool reliable = record.Version == 1 || record.Kind == WorldObjectKind.Damage || record.Kind == WorldObjectKind.MapChange
                || record.Kind == WorldObjectKind.CampaignState || record.Kind == WorldObjectKind.Scores;

            bool ownerPurePose = false;
            if (record.Kind == WorldObjectKind.Aircraft)
            {
                var parsed = ReadCachedActor(record);
                if (parsed != null)
                {
                    bool metaChanged = !_hostMeta.TryGetValue(record.Id, out var prev)
                        || prev.Life != record.Life || prev.Actor == null
                        || !prev.Actor.HasSameAuthoritativeMetadata(parsed);
                    if (metaChanged)
                        reliable = true;
                    StoreActorMeta(_hostMeta, record.Id, record.Version, record.Life, parsed);
                    if (!reliable && _lastOwnerAircraftQueued.TryGetValue(record.Owner, out var lastOwner)
                        && lastOwner.Id == record.Id && lastOwner.Life == record.Life)
                    {
                        var lastOwnerActor = _peerMeta.TryGetValue((record.Owner, record.Id), out var pm)
                            && pm.Version == lastOwner.Version && pm.Actor != null
                            ? pm.Actor : ReadCachedActor(lastOwner);
                        ownerPurePose = lastOwnerActor != null && lastOwnerActor.HasSameAuthoritativeMetadata(parsed);
                    }
                }
            }
            else if (record.Kind == WorldObjectKind.Vehicle || record.Kind == WorldObjectKind.CampaignAircraft)
            {
                var parsed = ReadCachedCampaign(record);
                if (parsed.EntityId != 0)
                {
                    bool metaChanged = !parsed.IsAlive || parsed.Destroyed
                        || !_hostMeta.TryGetValue(record.Id, out var prev)
                        || !prev.HasCampaign || !SameStaticCampaignMeta(prev.Campaign, parsed);
                    if (metaChanged)
                        reliable = true;
                    StoreCampaignMeta(_hostMeta, record.Id, record.Version, record.Kind, parsed);
                }
            }

            foreach (ulong peer in _connection.ConnectedPeers)
            {
                if (!reliable && record.Kind == WorldObjectKind.Aircraft && peer == record.Owner && ownerPurePose)
                    continue;
                Queue(peer, record, reliable);
            }
        }

        private void Queue(ulong peer, WorldRecord record, bool reliable)
        {
            if (!_pending.TryGetValue(peer, out var pending)) _pending[peer] = pending = new PendingPeer();
            if (!pending.States.ContainsKey(record.Id))
            {
                if (record.Kind == WorldObjectKind.Aircraft || record.Kind == WorldObjectKind.Munition)
                    pending.PriorityOrder.Enqueue(record.Id);
                else pending.RegularOrder.Enqueue(record.Id);
            }
            pending.States[record.Id] = record;
            if (reliable) pending.Reliable.Add(record.Id);
            if (record.Kind == WorldObjectKind.Aircraft && peer == record.Owner)
                _lastOwnerAircraftQueued[peer] = record;
        }

        private void OnRemoved(ulong id)
        {
            _hostMeta.Remove(id);
            _clientMeta.Remove(id);
            _lastAircraftAcceptedAt.Remove(id);
            _aircraftAcceptedCount.Remove(id);
            _deferredRepairs.Remove(id);
            if (_peerMeta.Count > 0)
            {
                _peerMetaRemoveScratch.Clear();
                foreach (var key in _peerMeta.Keys)
                    if (key.Id == id) _peerMetaRemoveScratch.Add(key);
                for (int i = 0; i < _peerMetaRemoveScratch.Count; i++)
                    _peerMeta.Remove(_peerMetaRemoveScratch[i]);
            }
            if (!_session.IsHost || _disposed || _resetting || !World.Scope.IsValid) return;
            foreach (ulong peer in _connection.ConnectedPeers)
            {
                if (!_pending.TryGetValue(peer, out var pending)) _pending[peer] = pending = new PendingPeer();
                pending.States.Remove(id);
                pending.Reliable.Remove(id);
                pending.Removals.Enqueue(id);
            }
        }

        private void OnState(ulong from, byte[] data)
        {
            if (_disposed) return;
            if (_session.IsHost || from != 1) { RejectedFrames++; return; }
            var record = WorldCodec.ReadRecord(data);
            if (record == null || !record.Scope.Equals(World.Scope)) { RejectedFrames++; return; }
            AcceptFullRecord(record);
        }

        private void OnBatch(ulong from, byte[] data)
        {
            if (_disposed) return;
            if (_session.IsHost || from != 1) { RejectedFrames++; return; }
            var batch = WorldCodec.ReadBatch(data);
            if (batch == null || !batch.Scope.Equals(World.Scope)) { RejectedFrames++; return; }
            for (int i = 0; i < batch.Entries.Length; i++)
            {
                var entry = batch.Entries[i];
                switch (entry.Kind)
                {
                    case WorldBatchEntryKind.FullRecord:
                        AcceptFullRecord(entry.Record);
                        break;
                    case WorldBatchEntryKind.AircraftDelta:
                        AcceptAircraftDelta(batch.Scope, entry.AircraftDelta);
                        break;
                    case WorldBatchEntryKind.CampaignDelta:
                        AcceptCampaignDelta(batch.Scope, entry.CampaignDelta);
                        break;
                    case WorldBatchEntryKind.Remove:
                        World.Remove(batch.Scope, entry.RemoveId);
                        break;
                }
            }
        }

        private void AcceptFullRecord(WorldRecord record)
        {
            if (!World.Accept(record)) return;
            if (record.Kind == WorldObjectKind.Aircraft)
            {
                var actor = ReadCachedActor(record);
                if (actor != null)
                    StoreActorMeta(_clientMeta, record.Id, record.Version, record.Life, actor);
                MarkAircraftAccepted(record.Id, record.Version);
            }
            else if (record.Kind == WorldObjectKind.Vehicle || record.Kind == WorldObjectKind.CampaignAircraft)
            {
                var camp = ReadCachedCampaign(record);
                if (camp.EntityId != 0)
                    StoreCampaignMeta(_clientMeta, record.Id, record.Version, record.Kind, camp);
            }
        }

        private void AcceptAircraftDelta(WorldScope scope, in WorldAircraftDelta d)
        {
            if (!World.Objects.TryGetValue(d.Id, out var existing)
                || existing.Kind != WorldObjectKind.Aircraft
                || existing.Life != d.Life
                || !ReplicatedWorld.Newer(d.Version, existing.Version))
                return;
            if (!_clientMeta.TryGetValue(d.Id, out var meta)
                || meta.Kind != WorldObjectKind.Aircraft
                || meta.Life != d.Life
                || meta.Version != d.BaseMetaVersion
                || meta.Actor == null)
                return;

            var motion = d.Motion;
            motion.PlayerId = existing.Owner;
            motion.SequenceNumber = d.StreamSeq;
            motion.AircraftType = existing.Archetype;
            var a = meta.Actor;
            var reconstructedActor = new WorldActorState
            {
                Alive = a.Alive,
                LoadoutEpoch = a.LoadoutEpoch,
                Loadout = a.Loadout,
                GunAmmo = a.GunAmmo,
                Flares = a.Flares,
                Chaff = a.Chaff,
                AmmoBelt = a.AmmoBelt,
                AmmoBeltCursor = a.AmmoBeltCursor,
                BeltOnlyEpoch = a.BeltOnlyEpoch,
                GunInputSequence = a.GunInputSequence,
                CountermeasureInputSequence = a.CountermeasureInputSequence,
                ReleaseInputSequence = a.ReleaseInputSequence,
                Stores = a.Stores,
                RadarActive = a.RadarActive,
                RadarTarget = a.RadarTarget,
                Motion = motion
            };
            var record = WorldRecord.CreateOwned(scope, d.Id, d.Version, WorldObjectKind.Aircraft,
                existing.Owner, existing.Life, existing.Archetype,
                reconstructedActor.Serialize(), d.CapturedAt, reconstructedActor);
            if (World.Accept(record))
                MarkAircraftAccepted(record.Id, record.Version);
        }

        private void AcceptCampaignDelta(WorldScope scope, in WorldCampaignDelta d)
        {
            if (!World.Objects.TryGetValue(d.Id, out var existing)
                || (existing.Kind != WorldObjectKind.Vehicle && existing.Kind != WorldObjectKind.CampaignAircraft)
                || !ReplicatedWorld.Newer(d.Version, existing.Version))
                return;
            if (!_clientMeta.TryGetValue(d.Id, out var meta)
                || meta.Kind != existing.Kind
                || meta.Version != d.BaseMetaVersion
                || !meta.HasCampaign)
                return;

            var baseCamp = meta.Campaign;
            var pkt = new CampaignEntityStatePacket
            {
                EntityId = baseCamp.EntityId,
                EntityType = baseCamp.EntityType,
                SequenceNumber = d.SequenceNumber,
                DataName = baseCamp.DataName,
                FactionName = baseCamp.FactionName,
                Coalition = baseCamp.Coalition,
                PosX = d.IsRelativePos ? baseCamp.PosX + d.PosX : d.PosX,
                PosY = d.IsRelativePos ? baseCamp.PosY + d.PosY : d.PosY,
                PosZ = d.IsRelativePos ? baseCamp.PosZ + d.PosZ : d.PosZ,
                RotX = d.ReuseRot ? baseCamp.RotX : d.RotX,
                RotY = d.ReuseRot ? baseCamp.RotY : d.RotY,
                RotZ = d.ReuseRot ? baseCamp.RotZ : d.RotZ,
                RotW = d.ReuseRot ? baseCamp.RotW : d.RotW,
                VelX = d.VelX, VelY = d.VelY, VelZ = d.VelZ,
                AngVelX = d.AngVelX, AngVelY = d.AngVelY, AngVelZ = d.AngVelZ,
                Flags = d.ReuseFlags ? baseCamp.Flags : d.Flags,
                Timestamp = d.Timestamp,
                IsAlive = baseCamp.IsAlive,
                Destroyed = baseCamp.Destroyed,
                Turrets = d.ReuseTurrets ? baseCamp.Turrets : d.Turrets,
                AirDefenseFormation = baseCamp.AirDefenseFormation,
                RadarTargetId = d.RadarTargetId
            };
            var record = WorldRecord.CreateOwned(scope, d.Id, d.Version, existing.Kind,
                existing.Owner, existing.Life, existing.Archetype,
                PacketSerializer.SerializeCampaignEntityState(pkt), d.CapturedAt, pkt);
            World.Accept(record);
        }

        private void MarkAircraftAccepted(ulong id, uint version)
        {
            _lastAircraftAcceptedAt[id] = _clientElapsed;
            _aircraftAcceptedCount[id] = _aircraftAcceptedCount.TryGetValue(id, out int c) ? c + 1 : 1;
            if (_deferredRepairs.TryGetValue(id, out var deferred)
                && !ReplicatedWorld.Newer(deferred.Version, version))
                _deferredRepairs.Remove(id);
        }

        private void OnInventory(ulong from, byte[] data)
        {
            if (_disposed) return;
            if (_session.IsHost || from != 1) { RejectedFrames++; return; }
            var inventory = WorldCodec.ReadInventory(data);
            if (inventory == null || !inventory.Scope.Equals(World.Scope)) { RejectedFrames++; return; }
            var ids = World.AcceptInventory(inventory);
            if (ids.Length == 0) return;

            var immediate = new List<ulong>(ids.Length);
            Dictionary<ulong, uint> inventoryVersions = null;
            for (int i = 0; i < ids.Length; i++)
            {
                ulong id = ids[i];
                if (TryDeferStreamingAircraftRepair(id, inventory, ref inventoryVersions))
                    continue;
                _deferredRepairs.Remove(id);
                immediate.Add(id);
            }
            SendRepairRequests(immediate);
        }

        private bool TryDeferStreamingAircraftRepair(ulong id, WorldInventory inventory, ref Dictionary<ulong, uint> versions)
        {
            if (!_clientUpdating) return false;
            if (!World.Objects.TryGetValue(id, out var local) || local.Kind != WorldObjectKind.Aircraft)
                return false;
            if (!_aircraftAcceptedCount.TryGetValue(id, out int count) || count < 2)
                return false;
            if (!_lastAircraftAcceptedAt.TryGetValue(id, out float acceptedAt)
                || _clientElapsed - acceptedAt > StreamingAircraftDeferSeconds)
                return false;
            if (versions == null)
            {
                versions = new Dictionary<ulong, uint>(inventory.Objects.Length);
                foreach (var entry in inventory.Objects) versions[entry.Id] = entry.Version;
            }
            if (!versions.TryGetValue(id, out uint targetVersion)) return false;
            uint delta = unchecked(targetVersion - local.Version);
            if (delta == 0 || delta > StreamingAircraftMaxVersionLag) return false;

            if (_deferredRepairs.TryGetValue(id, out var existing))
            {
                if (ReplicatedWorld.Newer(targetVersion, existing.Version))
                    existing.Version = targetVersion;
                _deferredRepairs[id] = existing;
            }
            else
            {
                _deferredRepairs[id] = new DeferredRepair
                {
                    Version = targetVersion,
                    DueAt = _clientElapsed + StreamingAircraftDeferSeconds
                };
            }
            return true;
        }

        private void FlushDueDeferredRepairs()
        {
            if (_deferredRepairs.Count == 0) return;
            _dueRepairs.Clear();
            List<ulong> completed = null;
            foreach (var pair in _deferredRepairs)
            {
                ulong id = pair.Key;
                var deferred = pair.Value;
                if (World.IsRetired(id)
                    || (World.Objects.TryGetValue(id, out var current)
                        && !ReplicatedWorld.Newer(deferred.Version, current.Version)))
                {
                    (completed ?? (completed = new List<ulong>())).Add(id);
                    continue;
                }
                if (_clientElapsed >= deferred.DueAt)
                {
                    _dueRepairs.Add(id);
                    (completed ?? (completed = new List<ulong>())).Add(id);
                }
            }
            if (completed != null)
                foreach (ulong id in completed) _deferredRepairs.Remove(id);
            SendRepairRequests(_dueRepairs);
        }

        private void SendRepairRequests(List<ulong> ids)
        {
            if (ids == null || ids.Count == 0) return;
            RepairRecordsRequested += ids.Count;
            for (int offset = 0; offset < ids.Count; offset += WorldCodec.MaxRepairIds)
            {
                int batchLen = Math.Min(WorldCodec.MaxRepairIds, ids.Count - offset);
                var batch = new ulong[batchLen];
                ids.CopyTo(offset, batch, 0, batchLen);
                _connection.SendReliable(1, WorldCodec.Request(World.Scope, batch));
            }
        }

        private void OnRequest(ulong from, byte[] data)
        {
            if (_disposed) return;
            if (!_session.IsHost || from == _session.LocalPeerId || _session.GetPlayer(from) == null)
            { RejectedFrames++; return; }
            var request = WorldCodec.ReadRequest(data);
            if (request == null || !request.Scope.Equals(World.Scope)) { RejectedFrames++; return; }
            if (!_repairTokens.TryGetValue(from, out float tokens)) tokens = MaxRepairTokensPerPeer;
            foreach (ulong id in request.Ids)
            {
                if (tokens < 1f)
                {
                    RateLimitedRepairIds++;
                    continue;
                }
                if (World.Objects.TryGetValue(id, out var record))
                {
                    tokens -= 1f;
                    Queue(from, record, true);
                }
                // Objects retired while this request was in flight disappear in the next inventory.
            }
            _repairTokens[from] = tokens;
        }

        private void OnRemove(ulong from, byte[] data)
        {
            if (_disposed) return;
            if (_session.IsHost || from != 1) { RejectedFrames++; return; }
            var removal = WorldCodec.ReadRemoval(data);
            if (removal == null || !removal.Scope.Equals(World.Scope)) { RejectedFrames++; return; }
            World.Remove(removal.Scope, removal.Id);
        }

        private void OnPeerLeft(ulong peer)
        {
            _pending.Remove(peer);
            _repairTokens.Remove(peer);
            _lastOwnerAircraftQueued.Remove(peer);
            if (_peerMeta.Count > 0)
            {
                _peerMetaRemoveScratch.Clear();
                foreach (var key in _peerMeta.Keys)
                    if (key.Peer == peer) _peerMetaRemoveScratch.Add(key);
                for (int i = 0; i < _peerMetaRemoveScratch.Count; i++)
                    _peerMeta.Remove(_peerMetaRemoveScratch[i]);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            World.Changed -= OnChanged; World.Removed -= OnRemoved;
            _connection.Router.Unregister(PacketType.WorldState, OnState);
            _connection.Router.Unregister(PacketType.WorldStateBatch, OnBatch);
            _connection.Router.Unregister(PacketType.WorldInventory, OnInventory);
            _connection.Router.Unregister(PacketType.WorldRepairRequest, OnRequest);
            _connection.Router.Unregister(PacketType.WorldRemove, OnRemove);
            _connection.OnPeerLeft -= OnPeerLeft;
            _pending.Clear();
            _repairTokens.Clear();
            _lastOwnerAircraftQueued.Clear();
            _hostMeta.Clear();
            _peerMeta.Clear();
            _clientMeta.Clear();
            _lastAircraftAcceptedAt.Clear();
            _aircraftAcceptedCount.Clear();
            _deferredRepairs.Clear();
            World.Reset(default);
        }
    }
}
