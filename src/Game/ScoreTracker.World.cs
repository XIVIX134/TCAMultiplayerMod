using System.Linq;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Game
{
    public partial class ScoreTracker
    {
        // Clients restore personal and team totals only from canonical world snapshots.
        private bool CanMutateScoreTotals => _session.IsHost;

        internal WorldScoreState CaptureWorldScores() => new WorldScoreState {
            Players = _session.Players.Values.OrderBy(p => p.PeerId).Select(p => new WorldScoreState.Player {
                Id = p.PeerId, Kills = p.Kills, Deaths = p.Deaths, Assists = p.Assists, Points = p.Points }).ToArray(),
            TeamKills = Enumerable.Range(1, 4).Select(t => GetTeamKills((Core.MultiplayerTeam)t)).ToArray(),
            TeamPoints = Enumerable.Range(1, 4).Select(t => GetTeamPoints((Core.MultiplayerTeam)t)).ToArray()
        };

        internal bool ApplyWorldScores(WorldScoreState state)
        {
            if (_disposed || _session.IsHost || state == null) return false;
            // Membership comes from the session roster. A score snapshot must not
            // recreate a departed pilot; retry while roster delivery catches up.
            if (state.Players.Any(entry => _session.GetPlayer(entry.Id) == null)) return false;
            if (WorldScoresMatch(state)) return true;
            foreach (var entry in state.Players)
            {
                var player = _session.GetPlayer(entry.Id);
                player.Kills = entry.Kills; player.Deaths = entry.Deaths; player.Assists = entry.Assists; player.Points = entry.Points;
            }
            _teamKills.Clear();
            _teamPoints.Clear();
            for (int i = 0; i < 4; i++)
            {
                var team = (Core.MultiplayerTeam)(i + 1);
                _teamKills[team] = state.TeamKills[i];
                _teamPoints[team] = state.TeamPoints[i];
            }
            OnScoresChanged?.Invoke();
            return WorldScoresMatch(state);
        }

        internal bool WorldScoresMatch(WorldScoreState state)
        {
            if (_disposed || state?.Players == null || state.TeamKills == null || state.TeamKills.Length != 4
                || state.TeamPoints == null || state.TeamPoints.Length != 4) return false;
            // A newer roster may include players absent from this snapshot. It
            // remains roster-owned; never remove them or invent missing members.
            foreach (var entry in state.Players)
            {
                var player = _session.GetPlayer(entry.Id);
                if (player == null || player.Kills != entry.Kills || player.Deaths != entry.Deaths
                    || player.Assists != entry.Assists || player.Points != entry.Points) return false;
            }
            for (int i = 0; i < 4; i++)
            {
                var team = (Core.MultiplayerTeam)(i + 1);
                if (GetTeamKills(team) != state.TeamKills[i] || GetTeamPoints(team) != state.TeamPoints[i]) return false;
            }
            return true;
        }
    }
}
