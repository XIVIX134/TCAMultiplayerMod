using TCAMultiplayer.Core;

namespace TCAMultiplayer.Api
{
    public enum SyncScope : byte { Session, Match, AircraftLife, Loadout }
    public enum Authority : byte { Host, Owner }

    // Session is already carried by the enclosing channel/property packet.
    // For an aircraft, peer is always the client end of a channel or the
    // authenticated owner of a player property. It never comes from a payload.
    internal readonly struct ModScopeStamp
    {
        internal readonly SyncScope Scope;
        internal readonly ulong Subject;
        internal readonly uint Match, Life, Epoch;

        internal ModScopeStamp(SyncScope scope, uint match, uint life, uint epoch, ulong subject = 0)
        { Scope = scope; Match = match; Life = life; Epoch = epoch; Subject = subject; }

        internal static bool TryCapture(GameSession session, SyncScope scope, ulong peer, out ModScopeStamp stamp)
        {
            stamp = default;
            if (session == null || session.SessionId == 0 || scope > SyncScope.Loadout) return false;
            if (scope == SyncScope.Session) return true;
            uint match = session.MatchId;
            if (match == 0 || TcampApi.MapPhase(session.StateMachine.CurrentState) <= TcampPhase.Lobby) return false;
            uint life = 0, epoch = 0;
            if (scope >= SyncScope.AircraftLife)
            {
                if (peer == 0 || session.StateMachine.CurrentState == GameState.Loading) return false;
                var player = session.GetPlayer(peer);
                if (player == null || !player.IsConnected || !player.IsAlive || player.IsAwaitingRespawn
                    || (life = player.LifeId) == 0) return false;
                if (scope == SyncScope.Loadout && (epoch = player.LoadoutEpoch) == 0) return false;
            }
            stamp = new ModScopeStamp(scope, match, life, epoch, life == 0 ? 0 : peer);
            return true;
        }

        internal bool SameAs(ModScopeStamp other) => Scope == other.Scope && Match == other.Match
            && Life == other.Life && Epoch == other.Epoch && Subject == other.Subject;

        internal string Prefix => Scope == SyncScope.Session ? "" : Scope == SyncScope.Match ? $"{Match:x8}:" :
            Scope == SyncScope.AircraftLife ? $"{Match:x8}{Life:x8}:" : $"{Match:x8}{Life:x8}{Epoch:x8}:";
    }
}
