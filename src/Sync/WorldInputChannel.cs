using System;
using System.Collections.Generic;
using System.Diagnostics;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Sync
{
    internal sealed class WorldInputChannel : IDisposable
    {
        private readonly GameSession _session;
        private readonly ConnectionManager _connection;
        private readonly Func<double> _now;
        private readonly WorldInputGate _gate;
        private readonly Dictionary<WorldInputKind, uint> _sequences = new Dictionary<WorldInputKind, uint>();
        private readonly Dictionary<uint, double> _pendingClocks = new Dictionary<uint, double>();
        private readonly List<uint> _expiredClocks = new List<uint>();
        private readonly Dictionary<(ulong Peer, WorldInputKind Kind), WorldInput> _pendingCoverage =
            new Dictionary<(ulong Peer, WorldInputKind Kind), WorldInput>();
        private uint _submittedLife, _nextClock;
        private double _lastClockRequest = double.NegativeInfinity, _lastClockReply;
        private double _offset, _lastEstimate, _bestRoundTrip = double.PositiveInfinity;
        private bool _clockKnown, _disposed;
        internal WorldScope Scope => _gate.Scope;
        internal void ResetPeer(ulong peer) => _gate.ResetPeer(peer);
        internal bool HasClock => _session.IsHost || (_clockKnown && _now() - _lastClockReply < 5);
        internal double RoundTripSeconds { get; private set; }
        internal long AcceptedInputs { get; private set; }
        internal long RejectedInputs { get; private set; }
        internal event Action<ulong, WorldInput> Command;
        internal event Action<ulong, WorldInput, AircraftStatePacket, string> PoseCommand;
        internal event Action<ulong, WorldInput> CoverageChanged;
        internal event Action<WorldInputResult> Accepted;
        internal event Action<WorldInputResult> Rejected;
        internal Func<bool> LocalSubmissionBlocked;

        internal double HostTime
        {
            get
            {
                if (_session.IsHost) return _now();
                if (!_clockKnown) return 0;
                return _lastEstimate = Math.Max(_lastEstimate, _now() + _offset);
            }
        }

        internal WorldInputChannel(GameSession session, ConnectionManager connection, WorldScope scope, Func<double> now = null)
        {
            _session = session;
            _connection = connection;
            if (now == null) { var clock = Stopwatch.StartNew(); now = () => clock.Elapsed.TotalSeconds; }
            _now = now;
            _gate = new WorldInputGate(session, scope);
            connection.Router.Register(PacketType.WorldInput, OnInput);
            connection.Router.Register(PacketType.WorldPoseInput, OnPoseInput);
            connection.Router.Register(PacketType.WorldClockRequest, OnClockRequest);
            connection.Router.Register(PacketType.WorldClockReply, OnClockReply);
            connection.Router.Register(PacketType.WorldInputResult, OnInputResult);
        }

        internal void Reset(WorldScope scope)
        {
            _gate.Reset(scope); _sequences.Clear(); _pendingClocks.Clear(); _pendingCoverage.Clear();
            _submittedLife = 0; _clockKnown = false; _lastEstimate = 0; _bestRoundTrip = double.PositiveInfinity;
            _lastClockRequest = double.NegativeInfinity;
        }

        internal void Update()
        {
            if (_disposed || !Scope.IsValid) return;
            if (_session.IsHost) { _gate.Seal(_now(), QueueCoverage); FlushCoverage(); return; }
            if (!_connection.IsConnected) return;
            double now = _now();
            _expiredClocks.Clear();
            foreach (var clock in _pendingClocks) if (now - clock.Value > 2) _expiredClocks.Add(clock.Key);
            foreach (uint id in _expiredClocks) _pendingClocks.Remove(id);
            if (now - _lastClockRequest < (HasClock ? 1 : .25) || _pendingClocks.Count >= 4) return;
            _lastClockRequest = now;
            if (++_nextClock == 0) _nextClock = 1;
            _pendingClocks[_nextClock] = now;
            _connection.SendUnreliable(1, WorldCodec.Clock(new WorldClockExchange
            { Scope = Scope, Id = _nextClock, ClientTime = now }, false));
        }

        internal uint Submit(WorldInputKind kind, byte[] payload)
        {
            var player = _session.GetLocalPlayer();
            if (kind != WorldInputKind.EndSortie && LocalSubmissionBlocked?.Invoke() == true) return 0;
            if (_disposed || !Scope.IsValid || (!HasClock && kind != WorldInputKind.EndSortie) || player == null || player.LifeId == 0) return 0;
            if (_submittedLife != player.LifeId)
            {
                _submittedLife = player.LifeId;
                _sequences.Clear();
            }
            _sequences.TryGetValue(kind, out uint sequence);
            sequence = WorldInputGate.NextSequence(sequence);
            _sequences[kind] = sequence;
            var input = new WorldInput
            {
                Scope = Scope, Life = player.LifeId, LoadoutEpoch = player.LoadoutEpoch,
                Kind = kind, Sequence = sequence, HostTime = HostTime, Payload = payload
            };
            if (_session.IsHost) ProcessInput(_session.LocalPeerId, input);
            else if (kind == WorldInputKind.AircraftPose) _connection.SendUnreliable(1, WorldCodec.Input(input));
            else _connection.SendReliable(1, WorldCodec.Input(input));
            return sequence;
        }

        internal uint SubmitAircraftPose(AircraftStatePacket motion, string belt, bool includeIdentity)
        {
            var player = _session.GetLocalPlayer();
            if (LocalSubmissionBlocked?.Invoke() == true) return 0;
            if (_disposed || !Scope.IsValid || !HasClock || player == null || player.LifeId == 0) return 0;
            if (_submittedLife != player.LifeId)
            {
                _submittedLife = player.LifeId;
                _sequences.Clear();
            }
            _sequences.TryGetValue(WorldInputKind.AircraftPose, out uint sequence);
            sequence = WorldInputGate.NextSequence(sequence);
            _sequences[WorldInputKind.AircraftPose] = sequence;
            double hostTime = HostTime;
            if (_session.IsHost)
            {
                var input = new WorldInput
                {
                    Scope = Scope, Life = player.LifeId, LoadoutEpoch = player.LoadoutEpoch,
                    Kind = WorldInputKind.AircraftPose, Sequence = sequence, HostTime = hostTime,
                    Payload = Array.Empty<byte>()
                };
                ProcessPoseInput(_session.LocalPeerId, input, motion, belt ?? "");
            }
            else
            {
                _connection.SendUnreliable(1, WorldCodec.PoseInput(
                    Scope, player.LifeId, player.LoadoutEpoch, sequence, hostTime, motion, belt, includeIdentity));
            }
            return sequence;
        }

        private void OnInput(ulong from, byte[] data)
        {
            if (_disposed) return;
            if (!_session.IsHost || from == _session.LocalPeerId) { RejectedInputs++; return; }
            var input = WorldCodec.ReadInput(data);
            if (input == null) { RejectedInputs++; return; }
            ProcessInput(from, input);
        }

        private void OnPoseInput(ulong from, byte[] data)
        {
            if (_disposed) return;
            if (!_session.IsHost || from == _session.LocalPeerId) { RejectedInputs++; return; }
            var frame = WorldCodec.ReadPoseInput(data, from);
            if (frame == null) { RejectedInputs++; return; }
            ProcessPoseInput(from, frame.Input, frame.Motion, frame.Belt);
        }

        private void ProcessPoseInput(ulong from, WorldInput input, AircraftStatePacket motion, string belt)
        {
            var reason = _gate.Accept(from, input, _now());
            if (reason != WorldInputRejection.None)
            {
                RejectedInputs++;
                if (reason != WorldInputRejection.Duplicate && Scope.Equals(input.Scope)) Reject(from, input, reason);
                return;
            }
            AcceptedInputs++;
            PoseCommand?.Invoke(from, input, motion, belt);
        }

        private void ProcessInput(ulong from, WorldInput input)
        {
            var reason = _gate.Accept(from, input, _now());
            try
            {
                if (reason != WorldInputRejection.None)
                {
                    RejectedInputs++;
                    if (reason != WorldInputRejection.Duplicate && Scope.Equals(input.Scope)) Reject(from, input, reason);
                    return;
                }
                AcceptedInputs++;
                Command?.Invoke(from, input);
            }
            finally
            {
                if (reason != WorldInputRejection.Duplicate
                    && _gate.Complete(from, input, _now(), reason == WorldInputRejection.None)) NotifyCoverage(from, input);
                // A successful rearm ends the previous epoch's outstanding gaps;
                // its sequence progression remains part of this aircraft life.
                if (reason == WorldInputRejection.None && input.Kind == WorldInputKind.Rearm
                    && _session.GetPlayer(from)?.LoadoutEpoch != input.LoadoutEpoch) SealPeer(from);
            }
        }

        private void NotifyCoverage(ulong peer, WorldInput input)
        {
            QueueCoverage(peer, input);
            CoverageChanged?.Invoke(peer, input);
        }

        private void QueueCoverage(ulong peer, WorldInput input)
        {
            if (CoverageChanged == null) return;
            _pendingCoverage[(peer, input.Kind)] = input;
        }

        private void FlushCoverage(ulong? onlyPeer = null)
        {
            if (_pendingCoverage.Count == 0) return;
            Exception failure = null;
            foreach (var pair in new List<KeyValuePair<(ulong Peer, WorldInputKind Kind), WorldInput>>(_pendingCoverage))
            {
                if (onlyPeer.HasValue && pair.Key.Peer != onlyPeer.Value) continue;
                var player = _session.GetPlayer(pair.Key.Peer);
                var input = pair.Value;
                if (!Scope.Equals(input.Scope) || player == null || player.LifeId != input.Life)
                { _pendingCoverage.Remove(pair.Key); continue; }
                if (input.LoadoutEpoch != player.LoadoutEpoch)
                {
                    input = new WorldInput { Scope = input.Scope, Life = input.Life,
                        LoadoutEpoch = player.LoadoutEpoch, Kind = input.Kind, Sequence = input.Sequence };
                    _pendingCoverage[pair.Key] = input;
                }
                try { CoverageChanged?.Invoke(pair.Key.Peer, input); }
                catch (Exception error) { if (failure == null) failure = error; }
            }
            // Keep every failed item queued, but never let one native publisher
            // erase or starve another stream's already-sealed decision.
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }

        internal void CoveragePublished(ulong peer, WorldInput input)
        {
            var key = (peer, input.Kind);
            if (_pendingCoverage.TryGetValue(key, out var pending) && ReferenceEquals(pending, input))
                _pendingCoverage.Remove(key);
        }

        internal uint CompletedSequence(ulong peer, uint life, WorldInputKind kind)
            => _gate.CompletedSequence(peer, life, kind);

        // Called before capturing the returning player's canonical baseline and
        // on committed entry. Old route packets cannot reopen these sealed gaps.
        internal void SealPeer(ulong peer)
        {
            if (_disposed || !_session.IsHost || !Scope.IsValid) return;
            _gate.Seal(_now(), QueueCoverage, peer);
            FlushCoverage(peer);
        }

        internal void ContinueSequences(WorldScope scope, uint life, WorldActorState actor)
        {
            if (!scope.Equals(Scope) || actor == null || !actor.Alive || life == 0
                || actor.Motion.PlayerId != _session.LocalPeerId || _session.GetLocalPlayer()?.LifeId != life) return;
            if (_submittedLife != life) { _submittedLife = life; _sequences.Clear(); }
            ContinueSequence(WorldInputKind.GunShot, actor.GunInputSequence);
            ContinueSequence(WorldInputKind.Countermeasure, actor.CountermeasureInputSequence);
            ContinueSequence(WorldInputKind.MunitionRelease, actor.ReleaseInputSequence);
        }

        private void ContinueSequence(WorldInputKind kind, uint completed)
        {
            if (completed != 0 && (!_sequences.TryGetValue(kind, out uint previous)
                || previous == 0 || ReplicatedWorld.Newer(completed, previous))) _sequences[kind] = completed;
        }

        internal void Acknowledge(ulong peer, WorldInput input)
        {
            if (_disposed || !_session.IsHost) return;
            var result = new WorldInputResult
            {
                Scope = input.Scope, Life = input.Life, LoadoutEpoch = input.LoadoutEpoch,
                Kind = input.Kind, Sequence = input.Sequence, Reason = WorldInputRejection.None
            };
            if (peer == _session.LocalPeerId) Accepted?.Invoke(result);
            else _connection.SendReliable(peer, WorldCodec.InputResult(result));
        }

        internal void Reject(ulong peer, WorldInput input, WorldInputRejection reason)
        {
            if (_disposed || !_session.IsHost) return;
            var result = new WorldInputResult
            {
                Scope = input.Scope, Life = input.Life, LoadoutEpoch = input.LoadoutEpoch,
                Kind = input.Kind, Sequence = input.Sequence, Reason = reason
            };
            if (peer == _session.LocalPeerId) Rejected?.Invoke(result);
            else _connection.SendReliable(peer, WorldCodec.InputResult(result));
        }

        private void OnInputResult(ulong from, byte[] data)
        {
            if (_disposed || _session.IsHost || from != 1) return;
            var result = WorldCodec.ReadInputResult(data);
            var player = _session.GetLocalPlayer();
            if (result == null || !Scope.Equals(result.Scope) || result.Life != player?.LifeId)
                return;
            if (result.Kind == WorldInputKind.AirfieldRepair && (result.LoadoutEpoch != player.LoadoutEpoch
                || !player.IsAlive || player.IsAwaitingRespawn || result.Sequence == 0)) return;
            if (result.Reason == WorldInputRejection.None)
                Accepted?.Invoke(result);
            else if (result.Reason <= WorldInputRejection.NotReady)
                Rejected?.Invoke(result);
        }

        private void OnClockRequest(ulong from, byte[] data)
        {
            if (_disposed || !_session.IsHost || _session.GetPlayer(from) == null || from == _session.LocalPeerId) return;
            var request = WorldCodec.ReadClock(data, false);
            if (request == null || !Scope.Equals(request.Scope)) return;
            request.HostTime = _now();
            _connection.SendUnreliable(from, WorldCodec.Clock(request, true));
        }

        private void OnClockReply(ulong from, byte[] data)
        {
            if (_disposed || _session.IsHost || from != 1) return;
            var reply = WorldCodec.ReadClock(data, true);
            if (reply == null || !Scope.Equals(reply.Scope) || !_pendingClocks.TryGetValue(reply.Id, out double sent)
                || sent != reply.ClientTime) return;
            _pendingClocks.Remove(reply.Id);
            double now = _now(), rtt = now - sent;
            if (rtt < 0 || rtt > 2) return;
            double offset = reply.HostTime - (sent + now) * .5;
            // A reply delayed by a host or client hitch is biased by about half its
            // extra round trip. A clearly faster exchange replaces such a seed, and
            // slow outliers are ignored, so one stalled exchange cannot hold inputs
            // outside the host's admission window. The bound relaxes slowly for real
            // latency increases.
            if (!_clockKnown || rtt < _bestRoundTrip * .5)
            {
                _offset = offset;
                // A stalled initial seed can push _lastEstimate into the future;
                // reset it when a clearly faster exchange replaces that seed.
                _lastEstimate = now + _offset;
            }
            else if (rtt <= _bestRoundTrip * 2 + .05)
            {
                double weight = rtt + .04 < _bestRoundTrip ? .25 : .1;
                _offset += (offset - _offset) * weight;
                // Allow recovery if a transient spike previously nudged _lastEstimate ahead.
                double target = now + _offset;
                if (_lastEstimate - target > .035) _lastEstimate = target;
            }
            _bestRoundTrip = _clockKnown ? Math.Min(rtt, _bestRoundTrip + .01) : rtt;
            _clockKnown = true; _lastClockReply = now; RoundTripSeconds = rtt;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _connection.Router.Unregister(PacketType.WorldInput, OnInput);
            _connection.Router.Unregister(PacketType.WorldPoseInput, OnPoseInput);
            _connection.Router.Unregister(PacketType.WorldClockRequest, OnClockRequest);
            _connection.Router.Unregister(PacketType.WorldClockReply, OnClockReply);
            _connection.Router.Unregister(PacketType.WorldInputResult, OnInputResult);
            Command = null; PoseCommand = null; Accepted = null; Rejected = null; CoverageChanged = null;
            _pendingClocks.Clear(); _sequences.Clear(); _pendingCoverage.Clear();
        }
    }
}
