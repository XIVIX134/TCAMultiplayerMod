using System;
using System.Collections.Generic;
using System.Linq;

namespace TCAMultiplayer.Sync
{
    internal readonly struct WorldScope : IEquatable<WorldScope>
    {
        public readonly ulong Session;
        public readonly uint Match;
        public WorldScope(ulong session, uint match) { Session = session; Match = match; }
        public bool IsValid => Session != 0 && Match != 0;
        public bool Equals(WorldScope other) => Session == other.Session && Match == other.Match;
        public override bool Equals(object other) => other is WorldScope scope && Equals(scope);
        public override int GetHashCode() => Session.GetHashCode() ^ Match.GetHashCode();
    }

    internal enum WorldObjectKind : byte
    {
        Aircraft = 1, CampaignAircraft = 2, Vehicle = 3, Munition = 4,
        Countermeasure = 5, Damage = 6, MapChange = 7, Bullet = 8, Bomblet = 9, CampaignState = 10, Scores = 11
    }

    internal sealed class WorldRecord
    {
        public WorldScope Scope { get; }
        public ulong Id { get; }
        public uint Version { get; }
        public WorldObjectKind Kind { get; }
        public ulong Owner { get; }
        public uint Life { get; }
        public string Archetype { get; }
        public byte[] Payload { get; }
        public double CapturedAt { get; }
        // Optional immutable parsed representation attached by internal producer/consumer
        // paths so hot audit and broadcast loops never repeatedly deserialize unchanged bytes.
        internal object CachedParsed;

        public WorldRecord(WorldScope scope, ulong id, uint version, WorldObjectKind kind,
            ulong owner, uint life, string archetype, byte[] payload, double capturedAt = 0)
            : this(scope, id, version, kind, owner, life, archetype, payload, capturedAt, clonePayload: true, cachedParsed: null)
        {
        }

        private WorldRecord(WorldScope scope, ulong id, uint version, WorldObjectKind kind,
            ulong owner, uint life, string archetype, byte[] payload, double capturedAt, bool clonePayload, object cachedParsed)
        {
            if (!scope.IsValid || id == 0 || version == 0)
                throw new ArgumentException("World record requires a session, match, object ID and version");
            if (kind < WorldObjectKind.Aircraft || kind > WorldObjectKind.Scores)
                throw new ArgumentOutOfRangeException(nameof(kind));
            if (payload == null || payload.Length > MaxPayloadBytes)
                throw new ArgumentException("Invalid world payload", nameof(payload));
            if ((archetype?.Length ?? 0) > MaxArchetypeChars)
                throw new ArgumentException("World archetype is too long", nameof(archetype));
            if (double.IsNaN(capturedAt) || double.IsInfinity(capturedAt) || capturedAt < 0)
                throw new ArgumentException("Invalid world capture time", nameof(capturedAt));
            Scope = scope; Id = id; Version = version; Kind = kind;
            Owner = owner; Life = life; Archetype = archetype ?? "";
            Payload = clonePayload ? (byte[])payload.Clone() : payload;
            CapturedAt = capturedAt;
            CachedParsed = cachedParsed;
        }

        internal static WorldRecord CreateOwned(WorldScope scope, ulong id, uint version, WorldObjectKind kind,
            ulong owner, uint life, string archetype, byte[] ownedPayload, double capturedAt = 0, object cachedParsed = null)
            => new WorldRecord(scope, id, version, kind, owner, life, archetype, ownedPayload, capturedAt, clonePayload: false, cachedParsed: cachedParsed);

        internal const int MaxPayloadBytes = 32 * 1024;
        internal const int MaxArchetypeChars = 256;
    }

    internal readonly struct WorldVersion
    {
        public readonly ulong Id;
        public readonly uint Version;
        public WorldVersion(ulong id, uint version) { Id = id; Version = version; }
    }

    internal sealed class WorldInventory
    {
        public WorldScope Scope;
        public uint Sequence;
        public ulong HighWater;
        public WorldVersion[] Objects;
    }

    // Unity adapters materialize this state. Transport receipt and native application
    // are separate: an adapter may retry a record whose dependencies are not ready.
    internal sealed class ReplicatedWorld
    {
        internal const int MaxInventoryObjects = 32768;
        private readonly bool _isHost;
        private readonly Func<double> _clock;
        private readonly Dictionary<ulong, WorldRecord> _objects = new Dictionary<ulong, WorldRecord>();
        private readonly HashSet<ulong> _ended = new HashSet<ulong>();
        private HashSet<ulong> _expected = new HashSet<ulong>();
        private ulong _highWater;
        private uint _inventorySequence;
        private bool _hasInventory;

        public WorldScope Scope { get; private set; }
        public IReadOnlyDictionary<ulong, WorldRecord> Objects => _objects;
        public event Action<WorldRecord> Changed;
        public event Action<ulong> Removed;

        public ReplicatedWorld(bool isHost, WorldScope scope, Func<double> clock = null)
        {
            _isHost = isHost;
            Scope = scope;
            _clock = clock ?? (() => 0);
        }

        public void Reset(WorldScope scope)
        {
            var old = _objects.Keys.ToArray();
            _objects.Clear(); _ended.Clear(); _expected.Clear();
            _highWater = 0; _inventorySequence = 0; _hasInventory = false;
            Scope = scope;
            foreach (ulong id in old) Removed?.Invoke(id);
        }

        public WorldRecord Create(WorldObjectKind kind, ulong owner, uint life, string archetype, byte[] payload, double? capturedAt = null)
        {
            RequireHost();
            if (_highWater == ulong.MaxValue || _objects.Count >= MaxInventoryObjects)
                throw new InvalidOperationException("World object capacity exhausted");
            var record = new WorldRecord(Scope, ++_highWater, 1, kind, owner, life, archetype, payload, capturedAt ?? _clock());
            _objects.Add(record.Id, record);
            Changed?.Invoke(record);
            return record;
        }

        internal WorldRecord CreateOwned(WorldObjectKind kind, ulong owner, uint life, string archetype,
            byte[] ownedPayload, double? capturedAt = null, object cachedParsed = null)
        {
            RequireHost();
            if (_highWater == ulong.MaxValue || _objects.Count >= MaxInventoryObjects)
                throw new InvalidOperationException("World object capacity exhausted");
            var record = WorldRecord.CreateOwned(Scope, ++_highWater, 1, kind, owner, life, archetype, ownedPayload, capturedAt ?? _clock(), cachedParsed);
            _objects.Add(record.Id, record);
            Changed?.Invoke(record);
            return record;
        }

        public WorldRecord Update(ulong id, byte[] payload, double? capturedAt = null)
        {
            RequireHost();
            if (!_objects.TryGetValue(id, out var old))
                throw new InvalidOperationException("Cannot update a retired world object");
            uint version = unchecked(old.Version + 1);
            if (version == 0) version = 1;
            var record = new WorldRecord(Scope, id, version, old.Kind, old.Owner, old.Life, old.Archetype, payload, capturedAt ?? _clock());
            _objects[id] = record;
            Changed?.Invoke(record);
            return record;
        }

        internal WorldRecord UpdateOwned(ulong id, byte[] ownedPayload, double? capturedAt = null, object cachedParsed = null)
        {
            RequireHost();
            if (!_objects.TryGetValue(id, out var old))
                throw new InvalidOperationException("Cannot update a retired world object");
            uint version = unchecked(old.Version + 1);
            if (version == 0) version = 1;
            var record = WorldRecord.CreateOwned(Scope, id, version, old.Kind, old.Owner, old.Life, old.Archetype, ownedPayload, capturedAt ?? _clock(), cachedParsed);
            _objects[id] = record;
            Changed?.Invoke(record);
            return record;
        }

        public bool Accept(WorldRecord record)
        {
            if (_isHost || record == null || !Scope.IsValid || !Scope.Equals(record.Scope) || IsRetired(record.Id))
                return false;
            if (_objects.TryGetValue(record.Id, out var old))
            {
                if (!Newer(record.Version, old.Version)) return false;
                // An ID never changes its owner, life, type or archetype. A new life gets a new ID.
                if (old.Owner != record.Owner || old.Life != record.Life || old.Kind != record.Kind
                    || old.Archetype != record.Archetype) return false;
            }
            else if (_objects.Count >= MaxInventoryObjects) return false;
            _objects[record.Id] = record;
            Changed?.Invoke(record);
            return true;
        }

        public bool Remove(WorldScope scope, ulong id)
        {
            if (!Scope.IsValid || !Scope.Equals(scope) || id == 0) return false;
            if (!_isHost) _ended.Add(id);
            if (!_objects.Remove(id)) return false;
            Removed?.Invoke(id);
            return true;
        }

        public WorldInventory Inventory()
        {
            RequireHost();
            if (++_inventorySequence == 0) _inventorySequence = 1;
            return new WorldInventory
            {
                Scope = Scope, Sequence = _inventorySequence, HighWater = _highWater,
                Objects = _objects.Values.OrderBy(v => v.Id).Select(v => new WorldVersion(v.Id, v.Version)).ToArray()
            };
        }

        public ulong[] AcceptInventory(WorldInventory inventory)
        {
            if (_isHost || inventory == null || !Scope.IsValid || !Scope.Equals(inventory.Scope)
                || inventory.Sequence == 0 || inventory.Objects == null
                || inventory.Objects.Length > MaxInventoryObjects
                || (_hasInventory && (!Newer(inventory.Sequence, _inventorySequence) || inventory.HighWater < _highWater)))
                return Array.Empty<ulong>();

            var expected = new HashSet<ulong>();
            foreach (var entry in inventory.Objects)
                if (entry.Id == 0 || entry.Id > inventory.HighWater || entry.Version == 0 || !expected.Add(entry.Id))
                    return Array.Empty<ulong>(); // Validate the complete inventory before changing live state.

            _hasInventory = true;
            _inventorySequence = inventory.Sequence;
            _highWater = inventory.HighWater;
            _expected = expected;
            foreach (ulong id in _objects.Keys.Where(id => id <= _highWater && !expected.Contains(id)).ToArray())
            {
                _objects.Remove(id);
                Removed?.Invoke(id);
            }
            // The complete inventory now remembers these deaths through its high-water mark.
            _ended.RemoveWhere(id => id <= _highWater && !expected.Contains(id));

            var missing = new List<ulong>();
            foreach (var entry in inventory.Objects)
                if (!_ended.Contains(entry.Id) && (!_objects.TryGetValue(entry.Id, out var local)
                    || Newer(entry.Version, local.Version))) missing.Add(entry.Id);
            return missing.ToArray();
        }

        internal bool IsRetired(ulong id) => _ended.Contains(id)
            || (_hasInventory && id <= _highWater && !_expected.Contains(id) && !_objects.ContainsKey(id));

        internal static bool Newer(uint incoming, uint current)
        {
            uint delta = unchecked(incoming - current);
            return delta != 0 && delta < 0x80000000u;
        }

        private void RequireHost()
        {
            if (!_isHost || !Scope.IsValid) throw new InvalidOperationException("Only an active host world can publish state");
        }
    }
}
