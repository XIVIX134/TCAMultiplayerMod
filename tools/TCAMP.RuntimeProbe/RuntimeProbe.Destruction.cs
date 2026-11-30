using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Falcon.Damage;
using Falcon.UniversalAircraft;
using Newtonsoft.Json.Linq;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using UnityEngine;

namespace TCAMP.RuntimeProbe
{
    public sealed partial class RuntimeProbe
    {
        private UniAircraft _destructionAircraft;
        private Damageable _destructionPrimary;
        private ulong _destructionPeer;
        private uint _destructionLife;
        private int _destructionInstance;
        private readonly List<object> _destructionEvents = new List<object>();
        private sealed class DestructionFrame
        {
            internal byte[] Data;
            internal ulong From, Id;
            internal uint Life, Version;
            internal string Kind;
        }
        private readonly List<DestructionFrame> _destructionFrames = new List<DestructionFrame>();
        private readonly HashSet<string> _destructionHeldKinds = new HashSet<string>();
        private ulong _destructionHoldPeer;
        private float _destructionHoldUntil;
        private bool _destructionHolding, _destructionReplaying;
        private int _destructionHeldBytes, _destructionOverflow;
        private static readonly MethodInfo ReadDestructionRecord = typeof(GameSession).Assembly
            .GetType("TCAMultiplayer.Protocol.WorldCodec").GetMethod("ReadRecord", BindingFlags.Static | BindingFlags.NonPublic);

        private bool TryHoldDestructionRecord(ulong from, byte[] data)
        {
            if (!_destructionHolding || _destructionReplaying || from != 1 || data == null
                || data.Length == 0 || data[0] != (byte)PacketType.WorldState) return false;
            if (Time.realtimeSinceStartup > _destructionHoldUntil) { _destructionHolding = false; return false; }
            var session = Read(_runner, "_activeSession") as GameSession;
            if (session == null || session.IsHost) return false;
            var record = ReadDestructionRecord.Invoke(null, new object[] { data });
            if (record == null || (ulong)Read(record, "Owner") != _destructionHoldPeer) return false;
            string kind = Read(record, "Kind").ToString();
            if (!_destructionHeldKinds.Contains(kind)) return false;
            ulong id = (ulong)Read(record, "Id");
            var matching = _destructionFrames.Where(f => f.Id == id).ToArray();
            // Keep the first original and latest original for each identity.
            // Aircraft motion must not fill the bounded queue before the death.
            var replaced = matching.Length >= 2 ? matching[matching.Length - 1] : null;
            int retainedBytes = _destructionHeldBytes - (replaced?.Data.Length ?? 0);
            if ((replaced == null && _destructionFrames.Count >= 64) || data.Length > 2 * 1024 * 1024 - retainedBytes)
            { _destructionOverflow++; return true; }
            if (replaced != null) _destructionFrames.Remove(replaced);
            _destructionHeldBytes = retainedBytes;
            _destructionFrames.Add(new DestructionFrame { Data = (byte[])data.Clone(), From = from,
                Id = id, Life = (uint)Read(record, "Life"), Version = (uint)Read(record, "Version"), Kind = kind });
            _destructionHeldBytes += data.Length;
            return true;
        }

        private object HoldAircraftDestruction(GameSession session, JObject command)
        {
            if (session == null || session.IsHost) throw new InvalidOperationException("Requires the test client");
            string op = (string)command["op"] ?? "status";
            if (op == "arm")
            {
                _destructionFrames.Clear(); _destructionHeldKinds.Clear(); _destructionHeldBytes = _destructionOverflow = 0;
                foreach (string kind in command["kinds"].Values<string>())
                {
                    if (kind != "Aircraft" && kind != "Damage") throw new ArgumentException("Only owner actor/damage frames may be held");
                    _destructionHeldKinds.Add(kind);
                }
                _destructionHoldPeer = session.LocalPeerId;
                _destructionHoldUntil = Time.realtimeSinceStartup + 60;
                _destructionHolding = true;
            }
            else if (op == "release" || op == "replay")
            {
                _destructionHolding = false;
                var connection = Read(_runner, "_connection") as ConnectionManager;
                _destructionReplaying = true;
                try
                {
                    // Deliberately deliver newer versions before older originals.
                    foreach (var frame in _destructionFrames.OrderByDescending(f => f.Version))
                        connection.Router.Route(frame.From, (byte[])frame.Data.Clone());
                }
                finally { _destructionReplaying = false; }
            }
            else if (op == "clear")
            { _destructionHolding = false; _destructionFrames.Clear(); _destructionHeldBytes = _destructionOverflow = 0; }
            else if (op != "status") throw new ArgumentException("Unknown hold operation");
            return new { enabled = _destructionHolding, count = _destructionFrames.Count, bytes = _destructionHeldBytes,
                overflow = _destructionOverflow, frames = _destructionFrames.Select(f => new { f.Id, f.Life, f.Version, f.Kind }).ToArray(),
                boundary = "Original owner world frames held after ACK, bounded to 64 frames/2 MiB/60 seconds; not wire loss" };
        }

        private object ObserveAircraftDestruction(GameSession session, JObject command)
        {
            if (session == null) throw new InvalidOperationException("Requires an active test session");
            if ((string)command["op"] == "reason")
            {
                if (!session.IsHost || _destructionAircraft == null
                    || session.GetPlayer(_destructionPeer)?.LifeId != _destructionLife)
                    throw new InvalidOperationException("Requires the captured current host-authority aircraft");
                var field = typeof(UniAircraft).GetField("destroyedBy", Members);
                if (field == null) throw new MissingFieldException("Native destroyedBy field missing");
                var reason = Enum.Parse(field.FieldType, (string)command["reason"]);
                if (!Enum.IsDefined(field.FieldType, reason)) throw new ArgumentException("Unknown native reason");
                field.SetValue(_destructionAircraft, reason);
            }
            if ((string)command["op"] == "capture")
            {
                if (!ReferenceEquals(_destructionAircraft, null))
                    _destructionAircraft.OnAircraftDestroyed -= ObserveNativeAircraftDestruction;
                _destructionPeer = (ulong)command["peer"];
                _destructionAircraft = Aircraft(session, _destructionPeer);
                if (_destructionAircraft == null) throw new InvalidOperationException("Capture requires the living native aircraft");
                _destructionPrimary = _destructionAircraft.Damage;
                _destructionLife = session.GetPlayer(_destructionPeer).LifeId;
                _destructionInstance = _destructionAircraft.GetInstanceID();
                _destructionEvents.Clear();
                _destructionAircraft.OnAircraftDestroyed += ObserveNativeAircraftDestruction;
            }
            var spawn = Read(_runner, "_spawnManager");
            return new
            {
                peer = _destructionPeer, life = _destructionLife, capturedInstance = _destructionInstance,
                native = DestructionNativeState(_destructionAircraft, _destructionPrimary),
                events = _destructionEvents.ToArray(), sessionState = session.StateMachine.CurrentState.ToString(),
                currentLife = session.GetPlayer(_destructionPeer)?.LifeId,
                alive = session.GetPlayer(_destructionPeer)?.IsAlive,
                localAircraftRetained = ReferenceEquals(Read(spawn, "LocalAircraft"), _destructionAircraft),
                deadHuskRetained = ReferenceEquals(Read(spawn, "_deadHusk"), _destructionAircraft),
                playerAircraftRetained = ReferenceEquals(UniAircraft.Player, _destructionAircraft)
            };
        }

        private void ObserveNativeAircraftDestruction(UniAircraft aircraft)
        {
            if (_destructionEvents.Count >= 16) return;
            _destructionEvents.Add(new { frame = Time.frameCount, realtime = Time.realtimeSinceStartup,
                state = DestructionNativeState(aircraft, _destructionPrimary) });
        }

        private static object DestructionNativeState(UniAircraft aircraft, Damageable primary)
        {
            return new
            {
                exists = aircraft != null, referenceExists = !ReferenceEquals(aircraft, null),
                primaryExists = primary != null,
                hp = primary != null ? (int?)primary.HitPoints : null,
                destroyed = primary != null ? (bool?)primary.IsDestroyed : null,
                critical = aircraft != null ? (bool?)aircraft.IsCriticallyDamaged : null,
                reason = aircraft != null ? aircraft.DestroyedBy.ToString() : null
            };
        }
    }
}
