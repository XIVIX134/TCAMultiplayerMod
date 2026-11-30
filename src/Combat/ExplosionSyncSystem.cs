using System;
using UnityEngine;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Combat
{
    /// <summary>
    /// Presents host-published pilot ejections on remote aircraft replicas.
    /// Explosions, craters, map damage and final aircraft destruction come from
    /// canonical world records; this receiver never starts a native death path.
    /// Created per GameSession, disposed with it.
    /// </summary>
    public class ExplosionSyncSystem : IDisposable
    {
        private const string Tag = "EXPLOSION-SYNC";

        private readonly GameSession _session;
        private readonly PacketRouter _router;
        private readonly FloatingOriginService _originService;
        private readonly RemoteAircraftManager _remoteManager;
        private bool _disposed;

        public ExplosionSyncSystem(
            GameSession session,
            ConnectionManager connection,
            PacketRouter router,
            FloatingOriginService originService,
            RemoteAircraftManager remoteManager)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            if (connection == null) throw new ArgumentNullException(nameof(connection));
            _router = router ?? throw new ArgumentNullException(nameof(router));
            _originService = originService ?? throw new ArgumentNullException(nameof(originService));
            _remoteManager = remoteManager ?? throw new ArgumentNullException(nameof(remoteManager));

            _router.Register(PacketType.AircraftDestructionVfx, HandleAircraftDestructionVfxRaw);
            Log.Info(Tag, "Initialized");
        }

        private void HandleAircraftDestructionVfxRaw(ulong fromPeerId, byte[] rawData)
        {
            if (_session.IsHost || fromPeerId != 1) return;
            var (_, payload) = PacketSerializer.Deserialize(rawData);
            if (payload == null) return;

            var packet = PacketSerializer.DeserializeAircraftDestructionVfx(payload);
            if (packet.VictimId == _session.LocalPeerId) return;
            if (packet.SessionId == 0 || packet.SessionId != _session.SessionId
                || packet.MatchId != _session.MatchId || packet.LifeId == 0 || packet.LifeId != _session.GetPlayer(packet.VictimId)?.LifeId) return;
            // Final destruction comes only from canonical primary damage. A
            // final/critical VFX must not start a second native death path.
            // Ejection remains separate presentation and cannot destroy the hull.
            if (packet.DestructionReason != AircraftDestructionVfxPacket.ReasonPilotsEjected) return;
            // A delayed ejection can follow canonical lethal damage while
            // Object.Destroy is still pending. Leave that dismantled hull
            // alone; the primary flag is already the shared terminal guard.
            var aircraft = _remoteManager.GetAircraft(packet.VictimId);
            if (aircraft != null && !ReferenceEquals(aircraft.Damage, null) && aircraft.Damage.IsDestroyed) return;
            var localPos = _originService.AbsoluteToLocal(packet.PosX, packet.PosY, packet.PosZ);
            var rotation = new Quaternion(packet.RotX, packet.RotY, packet.RotZ, packet.RotW);
            var velocity = new Vector3(packet.VelX, packet.VelY, packet.VelZ);
            _remoteManager.PlayPeerDeath(packet.VictimId, localPos, rotation, packet.DestructionReason, velocity);
            if (Log.DebugEnabled)
                Log.Debug(Tag, $"Ejection VFX for {packet.VictimId} from {fromPeerId}");
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _router.Unregister(PacketType.AircraftDestructionVfx, HandleAircraftDestructionVfxRaw);
            Log.Info(Tag, "Disposed");
        }
    }
}
