using System;
using System.Collections.Generic;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Sync
{
    internal enum WorldInputKind : byte
    {
        AircraftPose = 1, GunShot = 2, MunitionRelease = 3, Countermeasure = 4,
        Rearm = 5, EnvironmentalHit = 6, EndSortie = 7, AirfieldRepair = 8
    }

    internal sealed class WorldInput
    {
        public WorldScope Scope;
        public uint Life, LoadoutEpoch, Sequence;
        public WorldInputKind Kind;
        public double HostTime;
        public byte[] Payload;
    }

    internal enum WorldInputRejection : byte
    {
        None, Duplicate, Scope, Phase, Life, Loadout, Time, Invalid, NativeFailure, NoAmmo, NotReady
    }

    internal sealed class WorldInputResult
    {
        public WorldScope Scope;
        public uint Life, LoadoutEpoch, Sequence;
        public WorldInputKind Kind;
        public WorldInputRejection Reason;
    }

    internal sealed class WorldClockExchange
    {
        public WorldScope Scope;
        public uint Id;
        public double ClientTime, HostTime;
    }

    internal sealed class WorldInputGate
    {
        private sealed class Stream
        {
            public uint Newest, Completed;
            public readonly HashSet<uint> Seen = new HashSet<uint>();
            public readonly HashSet<uint> Executing = new HashSet<uint>();
            public readonly Dictionary<uint, double> Finished = new Dictionary<uint, double>();
        }
        private readonly GameSession _session;
        private readonly Dictionary<(ulong Peer, WorldInputKind Kind), Stream> _streams =
            new Dictionary<(ulong Peer, WorldInputKind Kind), Stream>();
        private readonly Dictionary<ulong, uint> _lives = new Dictionary<ulong, uint>();
        public WorldScope Scope { get; private set; }
        internal const double MaximumInputAge = 1.0;
        internal const uint SequenceWindow = 2048;
        // A hole gets the full admissible lifetime, including positive clock skew,
        // after a later request finishes. Expiring it also closes admission forever.
        internal const double CompletionWait = MaximumInputAge + .15;

        public WorldInputGate(GameSession session, WorldScope scope) { _session = session; Scope = scope; }
        public void Reset(WorldScope scope) { Scope = scope; _streams.Clear(); _lives.Clear(); }
        internal void ResetPeer(ulong peer)
        {
            // Returning motion has a new owner clock, but weapons retain their
            // current life/epoch and may still have authoritative objects in flight.
            foreach (WorldInputKind kind in Enum.GetValues(typeof(WorldInputKind)))
                if (!HasBudget(kind)) _streams.Remove((peer, kind));
        }

        public WorldInputRejection Accept(ulong peer, WorldInput input, double now)
        {
            if (!_session.IsHost || input == null || !Scope.IsValid || !Scope.Equals(input.Scope))
                return WorldInputRejection.Scope;
            var state = _session.StateMachine.CurrentState;
            if (state != GameState.Spawning && state != GameState.InGame && state != GameState.Respawning)
                return WorldInputRejection.Phase;
            var player = _session.GetPlayer(peer);
            if (player != null && (!player.IsConnected || player.IsJoiningMission)) return WorldInputRejection.NotReady;
            if (input.Sequence == 0 || input.Kind < WorldInputKind.AircraftPose || input.Kind > WorldInputKind.AirfieldRepair
                || input.Payload == null || input.Payload.Length > WorldRecord.MaxPayloadBytes)
                return WorldInputRejection.Invalid;
            if (player == null || input.Life == 0 || input.Life != player.LifeId)
                return WorldInputRejection.Life;
            if ((!player.IsAlive || player.IsAwaitingRespawn)
                && input.Kind != WorldInputKind.EndSortie && input.Kind != WorldInputKind.EnvironmentalHit)
                return WorldInputRejection.Life;
            if (UsesLoadout(input.Kind) && (input.LoadoutEpoch == 0 || input.LoadoutEpoch != player.LoadoutEpoch))
                return WorldInputRejection.Loadout;
            if (double.IsNaN(input.HostTime) || double.IsInfinity(input.HostTime)
                || input.HostTime > now + .15 || (input.Kind != WorldInputKind.EndSortie && now - input.HostTime > MaximumInputAge))
                return WorldInputRejection.Time;

            if (!_lives.TryGetValue(peer, out uint life) || life != input.Life)
            {
                foreach (WorldInputKind kind in Enum.GetValues(typeof(WorldInputKind))) _streams.Remove((peer, kind));
                _lives[peer] = input.Life;
            }
            var key = (peer, input.Kind);
            if (!_streams.TryGetValue(key, out var stream))
                _streams[key] = stream = new Stream { Newest = input.Sequence };
            else if (input.Kind == WorldInputKind.AircraftPose)
            {
                if (!ReplicatedWorld.Newer(input.Sequence, stream.Newest)) return WorldInputRejection.Duplicate;
                stream.Newest = input.Sequence;
                return WorldInputRejection.None;
            }
            if (HasBudget(input.Kind) && stream.Completed != 0 && !ReplicatedWorld.Newer(input.Sequence, stream.Completed))
                return WorldInputRejection.Duplicate;
            TrackNewest(stream, input.Sequence, HasBudget(input.Kind));
            if (unchecked(stream.Newest - input.Sequence) >= SequenceWindow || !stream.Seen.Add(input.Sequence))
                return WorldInputRejection.Duplicate;
            if (input.Kind == WorldInputKind.Rearm || input.Kind == WorldInputKind.AirfieldRepair)
                foreach (var pair in _streams)
                    if (pair.Key.Peer == peer && HasBudget(pair.Key.Kind) && pair.Value.Executing.Count != 0)
                        return WorldInputRejection.NotReady; // reserved above: this refusal cannot replay later
            if (HasBudget(input.Kind)) stream.Executing.Add(input.Sequence);
            return WorldInputRejection.None;
        }

        internal static bool HasBudget(WorldInputKind kind) => kind == WorldInputKind.GunShot
            || kind == WorldInputKind.Countermeasure || kind == WorldInputKind.MunitionRelease;

        internal static uint NextSequence(uint sequence) => sequence == uint.MaxValue ? 1u : sequence + 1u;

        private static void TrackNewest(Stream stream, uint sequence, bool budget)
        {
            if (stream.Newest == 0 || ReplicatedWorld.Newer(sequence, stream.Newest)) stream.Newest = sequence;
            if (budget)
            {
                ulong distance = stream.Newest >= stream.Completed ? stream.Newest - stream.Completed
                    : (ulong)uint.MaxValue - stream.Completed + stream.Newest;
                if (distance >= SequenceWindow && stream.Executing.Count == 0)
                {
                    uint floor = stream.Newest > SequenceWindow ? stream.Newest - SequenceWindow
                        : uint.MaxValue - SequenceWindow + stream.Newest;
                    // Zero is the initial prefix, never a request. At the first
                    // window boundary the floor is still zero, not uint.MaxValue.
                    if (stream.Completed == 0 && stream.Newest == SequenceWindow) floor = 0;
                    AdvanceCompleted(stream, floor);
                }
            }
            stream.Seen.RemoveWhere(value => unchecked(stream.Newest - value) >= SequenceWindow);
            var expired = new List<uint>();
            foreach (uint value in stream.Finished.Keys)
                if (unchecked(stream.Newest - value) >= SequenceWindow) expired.Add(value);
            foreach (uint value in expired) stream.Finished.Remove(value);
        }

        private static void AdvanceCompleted(Stream stream, uint sequence)
        {
            stream.Completed = sequence;
            stream.Seen.RemoveWhere(value => !ReplicatedWorld.Newer(value, sequence));
            var remove = new List<uint>();
            foreach (uint value in stream.Finished.Keys)
                if (!ReplicatedWorld.Newer(value, sequence)) remove.Add(value);
            foreach (uint value in remove) stream.Finished.Remove(value);
        }

        private static void DrainCompleted(Stream stream)
        {
            uint next = NextSequence(stream.Completed);
            while (stream.Finished.Remove(next))
            {
                stream.Seen.Remove(next);
                stream.Completed = next;
                next = NextSequence(next);
            }
        }

        // Called after the handler, or after a gate-level refusal. A refusal with
        // the current identity is terminal too: replaying it cannot later fire.
        internal bool Complete(ulong peer, WorldInput input, double now, bool executed)
        {
            var player = _session.GetPlayer(peer);
            if (!_session.IsHost || input == null || !Scope.IsValid || !Scope.Equals(input.Scope)
                || !HasBudget(input.Kind) || input.Sequence == 0 || player == null || input.Life == 0
                || input.Life != player.LifeId)
                return false;
            // An admitted handler owns this execution marker even if a native
            // callback changes the epoch before it unwinds. Never strand it.
            if (executed && _lives.TryGetValue(peer, out uint admittedLife) && admittedLife == input.Life
                && _streams.TryGetValue((peer, input.Kind), out var admitted)) admitted.Executing.Remove(input.Sequence);
            if (input.LoadoutEpoch == 0 || input.LoadoutEpoch != player.LoadoutEpoch) return false;
            if (!_lives.TryGetValue(peer, out uint life) || life != input.Life)
            {
                foreach (WorldInputKind kind in Enum.GetValues(typeof(WorldInputKind))) _streams.Remove((peer, kind));
                _lives[peer] = input.Life;
            }
            var key = (peer, input.Kind);
            if (!_streams.TryGetValue(key, out var stream)) _streams[key] = stream = new Stream();
            if (!executed && stream.Executing.Contains(input.Sequence)) return false;
            stream.Executing.Remove(input.Sequence);
            if (stream.Completed != 0 && !ReplicatedWorld.Newer(input.Sequence, stream.Completed)) return false;
            TrackNewest(stream, input.Sequence, true);
            if (unchecked(stream.Newest - input.Sequence) >= SequenceWindow || stream.Finished.ContainsKey(input.Sequence)) return false;
            stream.Seen.Add(input.Sequence);
            stream.Finished.Add(input.Sequence, now);
            DrainCompleted(stream);
            return true;
        }

        internal uint CompletedSequence(ulong peer, uint life, WorldInputKind kind)
            => _lives.TryGetValue(peer, out uint current) && current == life
                && _streams.TryGetValue((peer, kind), out var stream) ? stream.Completed : 0;

        // Sealing is a final decision about missing requests, not an assertion
        // that they fired. The same Completed barrier is checked by Accept.
        internal void Seal(double now, Action<ulong, WorldInput> changed, ulong? peer = null)
        {
            if (_streams.Count == 0) return;
            List<(ulong Peer, WorldInput Input)> notifications = null;
            foreach (var pair in _streams)
            {
                if (!HasBudget(pair.Key.Kind) || (peer.HasValue && pair.Key.Peer != peer.Value)
                    || !_lives.TryGetValue(pair.Key.Peer, out uint life)) continue;
                var player = _session.GetPlayer(pair.Key.Peer);
                if (player == null || player.LifeId != life) continue;
                var stream = pair.Value;
                if (stream.Executing.Count != 0 || stream.Finished.Count == 0) continue;
                uint through = stream.Completed;
                foreach (var finished in stream.Finished)
                    if ((peer.HasValue || now - finished.Value > CompletionWait)
                        && (through == 0 || ReplicatedWorld.Newer(finished.Key, through))) through = finished.Key;
                if (through == stream.Completed) continue;
                AdvanceCompleted(stream, through);
                DrainCompleted(stream);
                (notifications ?? (notifications = new List<(ulong, WorldInput)>())).Add((pair.Key.Peer, new WorldInput { Scope = Scope, Life = life,
                    LoadoutEpoch = player.LoadoutEpoch, Kind = pair.Key.Kind, Sequence = stream.Completed }));
            }
            // Native publication may reenter world code; never invoke it while
            // enumerating the gate's mutable stream collection.
            if (notifications != null)
                for (int i = 0; i < notifications.Count; i++)
                    changed?.Invoke(notifications[i].Peer, notifications[i].Input);
        }

        internal static bool UsesLoadout(WorldInputKind kind) => kind == WorldInputKind.GunShot
            || kind == WorldInputKind.MunitionRelease || kind == WorldInputKind.Countermeasure
            || kind == WorldInputKind.Rearm || kind == WorldInputKind.AirfieldRepair;
    }
}
