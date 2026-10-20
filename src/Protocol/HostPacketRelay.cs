using System;
using System.Collections.Generic;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Protocol
{
    /// <summary>
    /// Host-side packet fanout for the star topology. Clients only send to the
    /// host, so client-origin gameplay packets must be relayed to other clients.
    /// </summary>
    public sealed class HostPacketRelay : IDisposable
    {
        private static readonly HashSet<PacketType> RelayedPacketTypes = new HashSet<PacketType>
        {
            PacketType.AircraftState,
            PacketType.GunFiring,
            PacketType.GunStopped,
            PacketType.MissileLaunch,
            PacketType.RadarLock,
            PacketType.RadarLockLost,
            PacketType.BombDrop,
            PacketType.CraterSpawn,
            PacketType.BuildingDestroy,
            PacketType.MissileUpdate,
            PacketType.DamageDealt,
            PacketType.PartDestroyed,
            PacketType.AircraftChanged,
            PacketType.ExplosionSync,
            PacketType.AircraftDestructionVfx,
            PacketType.MissilePositionSync,
            PacketType.CampaignEndSortie
        };

        private const string Tag = "HOST-RELAY";
        private readonly GameSession _session;
        private readonly ConnectionManager _connection;
        private readonly PacketRouter _router;
        private bool _disposed;

        public HostPacketRelay(GameSession session, ConnectionManager connection, PacketRouter router)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _router = router ?? throw new ArgumentNullException(nameof(router));

            foreach (var type in RelayedPacketTypes)
                _router.Register(type, RelayIfNeeded);
        }

        private void RelayIfNeeded(ulong fromPeerId, byte[] data)
        {
            if (_disposed || !_session.IsHost || fromPeerId == _session.LocalPeerId)
                return;
            if (data == null || data.Length == 0)
                return;

            var packetType = (PacketType)data[0];
            if (!RelayedPacketTypes.Contains(packetType))
                return;
            if (data.Length < 1 + MinimumPayloadLength(packetType))
            {
                Log.Warning(Tag, $"Rejected runt {packetType} frame ({data.Length} bytes) from {fromPeerId}");
                return;
            }
            if (!PacketBelongsToSender(packetType, fromPeerId, data))
            {
                Log.Warning(Tag, $"Rejected spoofed {packetType} from {fromPeerId}");
                return;
            }

            if (IsReliable(packetType))
                _connection.BroadcastReliable(data, except: fromPeerId);
            else
                _connection.BroadcastUnreliable(data, except: fromPeerId);

            if (Log.DebugEnabled)
                Log.Debug(Tag, $"Relayed {packetType} from {fromPeerId}");
        }

        private static bool IsReliable(PacketType type)
        {
            return type != PacketType.AircraftState
                && type != PacketType.MissilePositionSync;
        }

        /// <summary>
        /// Spoof defense via peek-don't-parse: the sender-identity ulong is read
        /// straight out of the frame at a fixed offset instead of paying for a
        /// full packet deserialize on the host relay hot path. Downstream
        /// consumers (e.g. Plugin.HandleAircraftStateRaw) remain the single
        /// place each packet is actually deserialized.
        ///
        /// Frame layout is [PacketType byte][payload…], so payload offset N is
        /// frame offset N + 1. The payload offsets below MUST stay in sync with
        /// the field write order in PacketSerializer.Serialize* methods.
        /// Truncated frames fail closed (identity unreadable → rejected), which
        /// matches the previous behavior where SafeRead returned a zeroed
        /// packet whose identity could never equal a real peer id.
        /// </summary>
        private static bool PacketBelongsToSender(PacketType type, ulong fromPeerId, byte[] data)
        {
            switch (type)
            {
                // Identity is the first ulong of the payload:
                //   AircraftState.PlayerId, WeaponFire.PlayerId, GunStopped (raw ulong),
                //   MissileLaunch.ShooterId, RadarLock.LockerId, BombDrop.ShooterId,
                //   MissileUpdate.ShooterId, AircraftChanged.PlayerId,
                //   ExplosionSync.ShooterId, AircraftDestructionVfx.VictimId,
                //   CampaignEndSortie (raw ulong).
                case PacketType.AircraftState:
                case PacketType.GunFiring:
                case PacketType.GunStopped:
                case PacketType.RadarLock:
                case PacketType.RadarLockLost:
                case PacketType.BombDrop:
                case PacketType.MissileUpdate:
                case PacketType.AircraftChanged:
                case PacketType.ExplosionSync:
                case PacketType.AircraftDestructionVfx:
                case PacketType.CampaignEndSortie:
                    return TryReadIdentity(data, payloadOffset: 0, out ulong senderId)
                        && senderId == fromPeerId;

                // Launches carry a variable-length type name before their owner identity.
                case PacketType.MissileLaunch:
                    var (_, launchPayload) = PacketSerializer.Deserialize(data);
                    return launchPayload != null
                        && PacketSerializer.DeserializeMissileLaunch(launchPayload).IsOwnedBy(fromPeerId);

                // DamagePacket: AttackerId follows VictimId(8).
                case PacketType.DamageDealt:
                    return TryReadIdentity(data, payloadOffset: 8, out ulong attackerId)
                        && attackerId == fromPeerId;

                // MissilePositionSyncPacket: ShooterId follows
                // InstanceId(4) + Pos(24) + Vel(12) + IsActive(1) + RemovalReason(1) + MotorActive(1) = 43.
                case PacketType.MissilePositionSync:
                    return TryReadIdentity(data, payloadOffset: 43, out ulong shooterId)
                        && shooterId == fromPeerId;

                case PacketType.CraterSpawn:
                case PacketType.BuildingDestroy:
                    return true;

                default:
                    return false;
            }
        }

        /// <summary>
        /// Cheap per-type minimum payload length so runt frames that happen to
        /// carry a correct identity ulong are not fanned out to other clients.
        /// Values mirror the SafeRead floors in PacketSerializer.Deserialize*
        /// (the fixed-field prefix plus one byte per variable-length string),
        /// so no frame a downstream deserializer would accept is ever rejected
        /// here, and valid packet wire format is unchanged. Keep these in sync
        /// with PacketSerializer if a packet's fixed prefix ever changes.
        /// </summary>
        private static int MinimumPayloadLength(PacketType type)
        {
            switch (type)
            {
                case PacketType.AircraftState: return 64;         // PlayerId(8) + Seq(4) + WireFlags(1)
                                                                  // + fixed compact fields(51); see
                                                                  // PacketSerializer.AircraftStateMinBytes
                case PacketType.GunFiring: return 18;             // WeaponFirePacket fixed layout
                case PacketType.GunStopped: return 8;             // raw sender ulong
                case PacketType.MissileLaunch: return 55;         // fixed fields + string(1+)
                case PacketType.RadarLock:
                case PacketType.RadarLockLost: return 18;         // RadarLockPacket fixed layout
                case PacketType.BombDrop: return 49;              // fixed fields + string(1+)
                case PacketType.CraterSpawn: return 25;           // CraterSpawnPacket fixed layout
                case PacketType.BuildingDestroy: return 28;       // fixed fields + string(1+)
                case PacketType.MissileUpdate: return 21;         // MissileUpdatePacket fixed layout
                case PacketType.DamageDealt: return 50;           // fixed fields + WeaponName(1+)
                case PacketType.PartDestroyed: return 9;          // VictimId(8) + string(1+)
                case PacketType.AircraftChanged: return 10;       // PlayerId(8) + string(1+) + IsAlive(1)
                case PacketType.ExplosionSync: return 44;         // ExplosionSyncPacket fixed layout
                case PacketType.AircraftDestructionVfx: return 49;// fixed fields + string(1+)
                case PacketType.MissilePositionSync: return 41;   // deserializer floor; the relay
                                                                  // identity check additionally
                                                                  // requires ShooterId at offset 43
                case PacketType.CampaignEndSortie: return 8;      // raw sender ulong
                default: return 0;                                // unknown → identity check decides
            }
        }

        /// <summary>Reads the identity ulong at a fixed payload offset. Fails closed on truncated frames.</summary>
        private static bool TryReadIdentity(byte[] data, int payloadOffset, out ulong identity)
        {
            int frameOffset = 1 + payloadOffset; // +1 skips the PacketType byte
            if (data == null || data.Length < frameOffset + sizeof(ulong))
            {
                identity = 0;
                return false;
            }

            identity = BitConverter.ToUInt64(data, frameOffset);
            return true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var type in RelayedPacketTypes)
                _router.Unregister(type, RelayIfNeeded);
        }
    }
}
