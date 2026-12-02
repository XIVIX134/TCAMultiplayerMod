using System;
using System.Collections.Generic;
using UnityEngine;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
// Protocol also declares a wire-level MultiplayerTeam; scoring uses the Core enum.
using MultiplayerTeam = TCAMultiplayer.Core.MultiplayerTeam;

namespace TCAMultiplayer.Game
{
    /// <summary>
    /// Tracks kills, deaths, assists per player and maintains a kill feed.
    /// Hosts accept victim death reports, then broadcast authoritative score events.
    /// </summary>
    public partial class ScoreTracker : IDisposable
    {
        private const string Tag = "SCORE";
        // Feed HISTORY kept by the tracker (oldest-newest). Deliberately more
        // than ScoreboardHUD.KillFeedVisibleSlots displays.
        private const int KillFeedHistorySize = 10;

        private readonly GameSession _session;
        private readonly ConnectionManager _connection;
        private readonly PacketRouter _router;
        private readonly List<KillFeedEntry> _killFeed = new List<KillFeedEntry>();
        private readonly HashSet<ulong> _legacyRecordedDeadVictims = new HashSet<ulong>();
        private readonly HashSet<DeathKey> _recordedDeathSequences = new HashSet<DeathKey>();
        private readonly Dictionary<ulong, ActiveDeath> _activeDeaths = new Dictionary<ulong, ActiveDeath>();
        private readonly HashSet<uint> _creditedCampaignKills = new HashSet<uint>();
        // Team kill & point tallies accumulate at credit time (not derived from the
        // current roster) so a team keeps its score after a member leaves.
        private readonly Dictionary<MultiplayerTeam, int> _teamKills = new Dictionary<MultiplayerTeam, int>();
        private readonly Dictionary<MultiplayerTeam, int> _teamPoints = new Dictionary<MultiplayerTeam, int>();
        private readonly HashSet<string> _awardedObjectives = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(ulong Attacker, ulong Target), float> _ffHitCooldowns = new Dictionary<(ulong, ulong), float>();
        private readonly HashSet<uint> _seenPointEventSeqs = new HashSet<uint>();
        private uint _nextPointEventSeq;
        private bool _missionVictoryAwarded;
        private readonly Func<float> _timeProvider;
        private bool _disposed;

        public event Action<KillFeedEntry> OnKillFeedUpdated;
        public event Action OnScoresChanged;
        public event Action<KillConfirmPacket> OnKillConfirmed;
        public event Action<AircraftDestroyedPacket> OnDeathConfirmed;
        public event Action<CampaignKillEvent> OnCampaignKillRecorded;
        public event Action<PointsFeedEvent> OnPointsEvent;

        public IReadOnlyList<KillFeedEntry> KillFeed => _killFeed;

        /// <summary>
        /// Total credited kills for a team (player and campaign entity kills).
        /// Persists after a team member leaves; cleared by <see cref="ResetScores"/>.
        /// </summary>
        public int GetTeamKills(MultiplayerTeam team)
        {
            return _teamKills.TryGetValue(team, out int kills) ? kills : 0;
        }

        /// <summary>
        /// Total credited points for a team (can be negative from friendly fire / penalties).
        /// Persists after a team member leaves; cleared by <see cref="ResetScores"/>.
        /// </summary>
        public int GetTeamPoints(MultiplayerTeam team)
        {
            return _teamPoints.TryGetValue(team, out int pts) ? pts : 0;
        }

        /// <summary>
        /// Start index of the newest-N window into a kill feed stored oldest→newest.
        /// Kept engine-free here so the HUD's window math is unit-testable.
        /// </summary>
        public static int GetKillFeedWindowStart(int feedCount, int visibleSlots)
        {
            if (feedCount <= 0) return 0;
            if (visibleSlots <= 0) return feedCount;
            return Math.Max(0, feedCount - visibleSlots);
        }

        private void CreditTeamKill(PlayerInfo killer)
        {
            if (!CanMutateScoreTotals || killer == null || killer.Team == MultiplayerTeam.None) return;
            _teamKills[killer.Team] = GetTeamKills(killer.Team) + 1;
        }

        private void CreditTeamPoints(PlayerInfo player, int delta)
        {
            if (!CanMutateScoreTotals || player == null || player.Team == MultiplayerTeam.None || delta == 0) return;
            _teamPoints[player.Team] = GetTeamPoints(player.Team) + delta;
        }

        private void ApplyPlayerPointsDelta(PlayerInfo player, int delta)
        {
            if (!CanMutateScoreTotals || player == null || delta == 0) return;
            player.Points += delta;
            CreditTeamPoints(player, delta);
        }

        // ── Constructor ─────────────────────────────────────────────

        public ScoreTracker(
            GameSession session,
            PacketRouter router,
            Func<float> timeProvider = null,
            ConnectionManager connection = null)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _router = router ?? throw new ArgumentNullException(nameof(router));
            _connection = connection;
            _timeProvider = timeProvider ?? (() => Time.time);

            _router.Register(PacketType.DeathReport, HandleDeathReportRaw);
            _router.Register(PacketType.ScoreEvent, HandleScoreEventRaw);
            _session.OnPlayerLeft += HandlePlayerLeft;
            Log.Info(Tag, "Initialized");
        }

        // ── Public API ──────────────────────────────────────────────

        public void MarkPlayerRespawned(ulong playerId)
        {
            if (_disposed) return;
            _legacyRecordedDeadVictims.Remove(playerId);
            _activeDeaths.Remove(playerId);
        }

        /// <summary>
        /// Record a kill: increment killer's kills, victim's deaths, add to kill feed.
        /// </summary>
        public void RecordKill(ulong killerId, ulong victimId, string weaponName)
        {
            if (_disposed) return;
            // Note: the victim's death is still recorded below; RecordKillInternal
            // skips only the killer's credit for friendly fire (it is not ignored).
            if (_session.ShouldTreatPlayerKillAsFriendly(killerId, victimId))
                Log.Debug(Tag, $"Friendly fire (no kill credit) killer={killerId} victim={victimId}");

            RecordKillInternal(killerId, victimId, weaponName, 0, countDeath: true, replaceUncreditedDeath: false);
            OnScoresChanged?.Invoke();
        }

        private void RecordKillInternal(
            ulong killerId,
            ulong victimId,
            string weaponName,
            uint deathSequence,
            bool countDeath,
            bool replaceUncreditedDeath,
            string reason = null)
        {
            var killer = _session.GetPlayer(killerId);
            var victim = _session.GetPlayer(victimId);
            bool isEjection = DeathReportPacket.IsEjectionReason(reason);

            bool friendlyKill = _session.ShouldTreatPlayerKillAsFriendly(killerId, victimId);
            int killerPts = 0;
            int victimPts = 0;
            if (killer != null && !friendlyKill)
            {
                if (CanMutateScoreTotals) killer.Kills++;
                CreditTeamKill(killer);
                killerPts = isEjection ? ScorePoints.ForcedEjection : ScorePoints.FullAirKill;
                ApplyPlayerPointsDelta(killer, killerPts);
                Log.Info(Tag, $"Kill: {killer.PlayerName} (kills={killer.Kills}, pts={killer.Points}, {(isEjection ? "forced-eject" : "air-kill")} {ScorePoints.FormatDelta(killerPts)})");
            }
            else if (killer != null && friendlyKill)
            {
                killerPts = ScorePoints.FriendlyFireKill;
                ApplyPlayerPointsDelta(killer, killerPts);
                Log.Info(Tag, $"FriendlyFire: {killer.PlayerName} ({ScorePoints.FormatDelta(killerPts)}, pts={killer.Points})");
            }

            if (countDeath)
                RecordDeathInternal(victimId, logFeed: false, reason: reason, deathSequence: deathSequence);

            if (isEjection && !friendlyKill && victim != null)
            {
                victimPts = ScorePoints.PilotSurvivedEjection;
                ApplyPlayerPointsDelta(victim, victimPts);
                Log.Info(Tag, $"PilotSurvived: {victim.PlayerName} ({ScorePoints.FormatDelta(victimPts)}, pts={victim.Points})");
            }

            string displayWeapon = string.IsNullOrEmpty(weaponName) ? "Unknown" : weaponName;
            if (isEjection && !friendlyKill)
                displayWeapon = displayWeapon + " · Ejected";

            var entry = new KillFeedEntry
            {
                KillerId = killerId,
                VictimId = victimId,
                DeathSequence = deathSequence,
                HasKillCredit = !friendlyKill,
                KillerName = friendlyKill ? "Friendly fire" : killer?.PlayerName ?? $"Player_{killerId}",
                VictimName = victim?.PlayerName ?? $"Player_{victimId}",
                WeaponName = displayWeapon,
                PointsDelta = killerPts,
                VictimPointsDelta = victimPts,
                Timestamp = _timeProvider()
            };

            if (replaceUncreditedDeath)
                ReplaceUncreditedDeathFeedEntry(entry);
            else
                AddKillFeedEntry(entry);

            if (killer != null && killerPts != 0)
                RaisePointsEvent(killerId, killer.PlayerName, killerPts,
                    friendlyKill ? "Friendly Fire" : (isEjection ? "Forced Ejection" : "Air Kill"));
            if (victim != null && victimPts != 0)
                RaisePointsEvent(victimId, victim.PlayerName, victimPts, "Pilot Survived");
        }

        /// <summary>
        /// Credit a destroyed campaign AI/entity kill to a player. Host calls
        /// this from native destruction (attributed via the fatal DamageSource);
        /// clients reach it through the sentinel ScoreEvent broadcast. Each
        /// campaign entity is credited at most once. Player-vs-player scoring
        /// (including friendly-fire suppression) is untouched — campaign kills
        /// never record a player death.
        /// </summary>
        /// <returns>True when the kill was newly credited.</returns>
        public bool RecordCampaignEntityKill(ulong killerId, uint entityId, string victimName, string weaponName, byte targetTypeCode)
        {
            if (_disposed) return false;
            if (killerId == 0 || entityId == 0)
            {
                Log.Warning(Tag, $"Invalid campaign kill killer={killerId} entity={entityId}, ignoring");
                return false;
            }

            if (!_creditedCampaignKills.Add(entityId))
            {
                Log.Debug(Tag, $"Duplicate campaign kill for entity {entityId}, ignoring");
                return false;
            }

            var killer = _session.GetPlayer(killerId);
            if (killer == null)
            {
                // Keep the entity marked as handled: a killer who already left
                // the session must not leave the entity open for a later,
                // wrongly-attributed retransmit.
                Log.Warning(Tag, $"Campaign kill names unknown killer {killerId} entity={entityId}, not credited");
                return false;
            }

            if (CanMutateScoreTotals) killer.Kills++;
            CreditTeamKill(killer);
            int aiPts = ScorePoints.ForCampaignTarget(targetTypeCode);
            ApplyPlayerPointsDelta(killer, aiPts);
            string displayName = string.IsNullOrEmpty(victimName) ? "Ground target" : victimName;
            Log.Info(Tag, $"Kill: {killer.PlayerName} destroyed {displayName} (kills={killer.Kills}, pts={killer.Points}, {ScorePoints.FormatDelta(aiPts)})");

            AddKillFeedEntry(new KillFeedEntry
            {
                KillerId = killerId,
                VictimId = ScoreEventPacket.CampaignVictimSentinelId,
                DeathSequence = entityId,
                HasKillCredit = true,
                KillerName = killer.PlayerName ?? $"Player_{killerId}",
                VictimName = displayName,
                WeaponName = string.IsNullOrEmpty(weaponName) ? "Unknown" : weaponName,
                PointsDelta = aiPts,
                Timestamp = _timeProvider()
            });

            RaisePointsEvent(killerId, killer.PlayerName, aiPts, displayName);

            OnCampaignKillRecorded?.Invoke(new CampaignKillEvent
            {
                KillerId = killerId,
                EntityId = entityId,
                VictimName = displayName,
                WeaponName = weaponName,
                TargetTypeCode = targetTypeCode
            });
            OnScoresChanged?.Invoke();

            if (_session.IsHost)
            {
                BroadcastScoreEvent(new ScoreEventPacket
                {
                    VictimId = ScoreEventPacket.CampaignVictimSentinelId,
                    KillerId = killerId,
                    LifeId = entityId,
                    WeaponName = weaponName,
                    Reason = ScoreEventPacket.EncodeCampaignReason(targetTypeCode, displayName)
                });
            }

            return true;
        }

        private bool RecordDeathInternal(ulong victimId, bool logFeed, string reason = null, uint deathSequence = 0, string weaponName = null)
        {
            // Native ejection semantics: the aircraft is lost (the life ends so
            // respawn/re-sortie requests stay valid) but the pilot survives, so
            // no death is counted.
            bool isEjection = DeathReportPacket.IsEjectionReason(reason);
            bool isHealthyEjection = DeathReportPacket.IsHealthyEjectionReason(reason);
            string aiKillerName = null;
            bool isAiKill = !isEjection && DeathReportPacket.TryDecodeAiKillReason(reason, out aiKillerName);
            bool isSelfCrash = !isEjection && !isAiKill
                && string.Equals(reason, "terrain/self", StringComparison.OrdinalIgnoreCase);

            var victim = _session.GetPlayer(victimId);
            int victimDelta = 0;
            string victimToast = null;
            if (victim != null)
            {
                if (!isEjection)
                    if (CanMutateScoreTotals) victim.Deaths++;
                _session.EndPlayerLife(victimId);

                if (logFeed)
                {
                    if (isHealthyEjection)
                    {
                        victimDelta = ScorePoints.HealthyJetBailout;
                        victimToast = "Healthy Jet Bailout";
                    }
                    else if (isEjection)
                    {
                        victimDelta = ScorePoints.PilotSurvivedEjection;
                        victimToast = "Pilot Survived";
                    }
                    else if (isSelfCrash)
                    {
                        victimDelta = ScorePoints.SelfCrash;
                        victimToast = "Crash";
                    }
                    if (victimDelta != 0)
                        ApplyPlayerPointsDelta(victim, victimDelta);
                }

                Log.Info(Tag, isEjection
                    ? $"Ejection: {victim.PlayerName} (aircraft lost, no death counted, pts={victim.Points})"
                    : $"Death: {victim.PlayerName} (deaths={victim.Deaths}, pts={victim.Points})");
            }

            if (!logFeed)
                return true;

            var entry = new KillFeedEntry
            {
                KillerId = 0,
                VictimId = victimId,
                DeathSequence = deathSequence,
                HasKillCredit = false,
                KillerName = isEjection ? "Ejected" : (isAiKill ? aiKillerName : reason ?? "Environment"),
                VictimName = victim?.PlayerName ?? $"Player_{victimId}",
                WeaponName = isHealthyEjection ? "Bailout"
                    : (isEjection ? "Ejection"
                    : (isAiKill && !string.IsNullOrEmpty(weaponName) ? weaponName : "Destroyed")),
                VictimPointsDelta = victimDelta,
                Timestamp = _timeProvider()
            };

            AddKillFeedEntry(entry);
            if (victim != null && victimDelta != 0 && !string.IsNullOrEmpty(victimToast))
                RaisePointsEvent(victimId, victim.PlayerName, victimDelta, victimToast);
            return true;
        }

        private void AddKillFeedEntry(KillFeedEntry entry)
        {
            _killFeed.Add(entry);
            if (_killFeed.Count > KillFeedHistorySize)
                _killFeed.RemoveAt(0);
            OnKillFeedUpdated?.Invoke(entry);
        }

        /// <summary>
        /// Host-authoritative standalone point award or penalty (e.g. Safe Landing,
        /// Damaged Return, Refuel & Rearm, Objective Completed, Friendly Fire Hit).
        /// Updates canonical player & team totals on Host and broadcasts a reliable
        /// point-event notification for HUD feedback without letting clients mutate totals.
        /// </summary>
        public bool AwardPoints(ulong peerId, int delta, string label, bool showInFeed = true)
        {
            if (_disposed || !_session.IsHost || peerId == 0 || delta == 0) return false;
            var player = _session.GetPlayer(peerId);
            if (player == null) return false;

            ApplyPlayerPointsDelta(player, delta);
            string cleanLabel = string.IsNullOrEmpty(label) ? (delta > 0 ? "Bonus" : "Penalty") : label;
            uint seq = ++_nextPointEventSeq;
            _seenPointEventSeqs.Add(seq);
            Log.Info(Tag, $"Points: {player.PlayerName} {ScorePoints.FormatDelta(delta)} ({cleanLabel}, pts={player.Points})");

            EmitPointNotification(peerId, player.PlayerName, delta, cleanLabel, showInFeed);
            OnScoresChanged?.Invoke();

            BroadcastScoreEvent(new ScoreEventPacket
            {
                VictimId = ScoreEventPacket.PointEventSentinelId,
                KillerId = peerId,
                LifeId = seq,
                WeaponName = showInFeed ? "feed" : "toast",
                Reason = ScoreEventPacket.EncodePointReason(delta, cleanLabel)
            });
            return true;
        }

        public bool RecordAssist(ulong assistantId, ulong victimId, string victimName, int points = ScorePoints.PlayerKillAssist, string label = "Kill Assist")
        {
            if (_disposed || !_session.IsHost || assistantId == 0 || assistantId == victimId) return false;
            var assistant = _session.GetPlayer(assistantId);
            if (assistant == null) return false;
            if (CanMutateScoreTotals) assistant.Assists++;
            string fullLabel = string.IsNullOrEmpty(victimName) ? label : $"{label} ({victimName})";
            return AwardPoints(assistantId, points, fullLabel, showInFeed: true);
        }

        public bool RecordFriendlyFireHit(ulong attackerId, ulong targetKey)
        {
            if (_disposed || !_session.IsHost || attackerId == 0) return false;
            float now = _timeProvider();
            var key = (attackerId, targetKey);
            if (_ffHitCooldowns.TryGetValue(key, out float lastAt)
                && now - lastAt < ScorePoints.FriendlyFireHitCooldownSeconds)
                return false;
            _ffHitCooldowns[key] = now;
            return AwardPoints(attackerId, ScorePoints.FriendlyFireHit, "Friendly Fire Hit", showInFeed: true);
        }

        public bool RecordFriendlyAiKill(ulong attackerId, uint entityId, string victimName)
        {
            if (_disposed || !_session.IsHost || attackerId == 0 || entityId == 0) return false;
            if (!_creditedCampaignKills.Add(entityId)) return false;
            string displayName = string.IsNullOrEmpty(victimName) ? "Friendly unit" : victimName;
            return AwardPoints(attackerId, ScorePoints.FriendlyFireKill, $"Friendly Fire ({displayName})", showInFeed: true);
        }

        public int RecordObjectiveCompleted(string objectiveName, bool isPrimary, string displayLabel = null)
        {
            if (_disposed || !_session.IsHost || string.IsNullOrWhiteSpace(objectiveName)) return 0;
            if (!_awardedObjectives.Add(objectiveName)) return 0;
            int pts = isPrimary ? ScorePoints.PrimaryObjective : ScorePoints.SecondaryObjective;
            string lbl = !string.IsNullOrEmpty(displayLabel)
                ? (isPrimary ? $"Primary Objective: {displayLabel}" : $"Secondary Objective: {displayLabel}")
                : (isPrimary ? "Primary Objective" : "Secondary Objective");
            int awarded = 0;
            foreach (var p in _session.Players.Values)
            {
                if (!p.IsConnected) continue;
                if (AwardPoints(p.PeerId, pts, lbl, showInFeed: true)) awarded++;
            }
            return awarded;
        }

        public int RecordMissionVictory()
        {
            if (_disposed || !_session.IsHost || _missionVictoryAwarded) return 0;
            _missionVictoryAwarded = true;
            int awarded = 0;
            foreach (var p in _session.Players.Values)
            {
                if (!p.IsConnected) continue;
                if (AwardPoints(p.PeerId, ScorePoints.MissionVictory, "Mission Victory", showInFeed: true)) awarded++;
            }
            return awarded;
        }

        private void EmitPointNotification(ulong peerId, string playerName, int delta, string label, bool showInFeed)
        {
            string name = string.IsNullOrEmpty(playerName) ? $"Player_{peerId}" : playerName;
            if (showInFeed)
            {
                AddKillFeedEntry(new KillFeedEntry
                {
                    KillerId = peerId,
                    VictimId = ScoreEventPacket.PointEventSentinelId,
                    HasKillCredit = false,
                    IsSystemMessage = true,
                    IsPointEvent = true,
                    KillerName = name,
                    PointsDelta = delta,
                    Message = $"{name}  {ScorePoints.FormatDelta(delta)} pts  ({label})",
                    Timestamp = _timeProvider()
                });
            }
            RaisePointsEvent(peerId, name, delta, label);
        }

        private void RaisePointsEvent(ulong peerId, string playerName, int delta, string label)
        {
            OnPointsEvent?.Invoke(new PointsFeedEvent
            {
                PeerId = peerId,
                PlayerName = string.IsNullOrEmpty(playerName) ? $"Player_{peerId}" : playerName,
                PointsDelta = delta,
                Label = label ?? string.Empty,
                Timestamp = _timeProvider()
            });
        }

        /// <summary>
        /// Add a plain informational line (join/leave etc.) to the kill feed.
        /// </summary>
        public void RecordSystemMessage(string message)
        {
            if (_disposed || string.IsNullOrEmpty(message)) return;

            AddKillFeedEntry(new KillFeedEntry
            {
                IsSystemMessage = true,
                Message = message,
                Timestamp = _timeProvider()
            });
            Log.Info(Tag, $"Feed message: {message}");
        }

        private void HandlePlayerLeft(PlayerInfo player)
        {
            if (_disposed || player == null) return;
            if (player.PeerId == _session.LocalPeerId) return;

            RecordSystemMessage($"{player.PlayerName ?? $"Player_{player.PeerId}"} left the session");
        }

        private void ReplaceUncreditedDeathFeedEntry(KillFeedEntry entry)
        {
            for (int i = _killFeed.Count - 1; i >= 0; i--)
            {
                var existing = _killFeed[i];
                if (existing.VictimId == entry.VictimId && !existing.HasKillCredit)
                {
                    _killFeed[i] = entry;
                    OnKillFeedUpdated?.Invoke(entry);
                    return;
                }
            }

            AddKillFeedEntry(entry);
        }

        public void HandleLocalDeathReport(DeathReportPacket packet)
        {
            if (_disposed) return;
            packet.SessionId = _session.SessionId; packet.MatchId = _session.MatchId;
            if (_session.IsHost)
            {
                AcceptDeathReport(packet);
                return;
            }

            SendDeathReportToHost(packet);
        }

        public void HandleScoreEvent(ScoreEventPacket packet)
        {
            HandleScoreEventPacket(packet);
        }

        /// <summary>
        /// Returns players sorted by points descending, then kills descending, then deaths ascending.
        /// </summary>
        public List<PlayerInfo> GetSortedScoreboard()
        {
            var players = new List<PlayerInfo>();
            foreach (var kvp in _session.Players)
            {
                players.Add(kvp.Value);
            }

            players.Sort((a, b) =>
            {
                int ptsCompare = b.Points.CompareTo(a.Points);
                if (ptsCompare != 0) return ptsCompare;
                int killCompare = b.Kills.CompareTo(a.Kills);
                if (killCompare != 0) return killCompare;
                return a.Deaths.CompareTo(b.Deaths);
            });

            return players;
        }

        /// <summary>
        /// Reset all player scores and clear the kill feed.
        /// </summary>
        public void ResetScores()
        {
            if (_disposed) return;

            foreach (var kvp in _session.Players)
            {
                var p = kvp.Value;
                p.Kills = 0;
                p.Deaths = 0;
                p.Assists = 0;
                p.Points = 0;
            }

            _legacyRecordedDeadVictims.Clear();
            _recordedDeathSequences.Clear();
            _activeDeaths.Clear();
            _creditedCampaignKills.Clear();
            _teamKills.Clear();
            _teamPoints.Clear();
            _awardedObjectives.Clear();
            _ffHitCooldowns.Clear();
            _seenPointEventSeqs.Clear();
            _nextPointEventSeq = 0;
            _missionVictoryAwarded = false;
            _killFeed.Clear();
            OnScoresChanged?.Invoke();
            Log.Info(Tag, "Scores reset");
        }

        public void ResetCampaignKillDedupe()
        {
            if (_disposed) return;
            _creditedCampaignKills.Clear();
            Log.Debug(Tag, "Campaign kill dedupe reset");
        }

        // ── Inbound: host-authoritative score packets ────────────────

        private void HandleDeathReportRaw(ulong fromPeerId, byte[] data)
        {
            if (_disposed) return;
            if (!_session.IsHost)
                return;

            var (_, payload) = PacketSerializer.Deserialize(data);
            if (payload == null)
            {
                Log.Warning(Tag, $"Null DeathReport payload from peer {fromPeerId}");
                return;
            }

            var packet = PacketSerializer.DeserializeDeathReport(payload);
            if (packet.SessionId == 0 || packet.SessionId != _session.SessionId || packet.MatchId == 0 || packet.MatchId != _session.MatchId) return;
            if (packet.VictimId != fromPeerId && fromPeerId != _session.LocalPeerId)
            {
                Log.Warning(Tag, $"DeathReport victim mismatch from peer {fromPeerId}: victim={packet.VictimId}");
                return;
            }

            if (RemoteDeathReported != null) RemoteDeathReported(packet);
            else AcceptDeathReport(packet);
        }

        internal Action<DeathReportPacket> RemoteDeathReported;

        private void HandleScoreEventRaw(ulong fromPeerId, byte[] data)
        {
            if (_disposed || fromPeerId != 1) return;
            if (_session.IsHost)
                return;

            var (_, payload) = PacketSerializer.Deserialize(data);
            if (payload == null)
            {
                Log.Warning(Tag, $"Null ScoreEvent payload from peer {fromPeerId}");
                return;
            }

            var packet = PacketSerializer.DeserializeScoreEvent(payload);
            if (packet.SessionId == 0 || packet.SessionId != _session.SessionId || packet.MatchId == 0 || packet.MatchId != _session.MatchId) return;
            HandleScoreEventPacket(packet);
        }

        private void AcceptDeathReport(DeathReportPacket report)
        {
            ulong friendlyOffenderId = (report.KillerId != 0
                && report.KillerId != report.VictimId
                && _session.ShouldTreatPlayerKillAsFriendly(report.KillerId, report.VictimId))
                ? report.KillerId : 0;

            report = NormalizeFriendlyDeathReport(report);
            if (!ValidateDeathReport(report))
                return;

            var scoreEvent = new ScoreEventPacket
            {
                VictimId = report.VictimId,
                KillerId = report.KillerId,
                LifeId = report.LifeId,
                WeaponName = report.WeaponName,
                Reason = report.Reason
            };

            if (!HandleScoreEventPacket(scoreEvent))
                return;

            BroadcastScoreEvent(scoreEvent);

            if (friendlyOffenderId != 0)
            {
                var victimName = _session.GetPlayer(report.VictimId)?.PlayerName ?? $"Player_{report.VictimId}";
                AwardPoints(friendlyOffenderId, ScorePoints.FriendlyFireKill, $"Friendly Fire ({victimName})", showInFeed: false);
            }
        }

        private bool HandleScoreEventPacket(ScoreEventPacket packet)
        {
            // Campaign AI/entity kills and standalone point events ride the existing
            // ScoreEvent packet with sentinel victim IDs.
            if (packet.VictimId == ScoreEventPacket.CampaignVictimSentinelId)
                return HandleCampaignScoreEvent(packet);
            if (packet.VictimId == ScoreEventPacket.PointEventSentinelId)
                return HandlePointScoreEvent(packet);

            packet = NormalizeFriendlyScoreEvent(packet);
            if (!ValidateScoreEvent(packet))
                return false;

            ClearActiveDeathIfPlayerRespawned(packet.VictimId);
            ClearStaleActiveDeathForNewerLife(packet.VictimId, packet.LifeId);
            if (_activeDeaths.TryGetValue(packet.VictimId, out var activeDeath))
            {
                if (activeDeath.DeathSequence != 0 && activeDeath.DeathSequence != packet.LifeId)
                {
                    Log.Warning(Tag, $"Contradictory ScoreEvent for active victim {packet.VictimId}: activeLife={activeDeath.DeathSequence} incomingLife={packet.LifeId}");
                    return false;
                }

                bool hasKillCredit = packet.KillerId != 0 && packet.KillerId != packet.VictimId;
                if (activeDeath.HasKillCredit || !hasKillCredit)
                {
                    Log.Debug(Tag, $"Duplicate ScoreEvent for active victim {packet.VictimId} life={packet.LifeId}, ignoring");
                    return false;
                }

                RecordKillInternal(
                    packet.KillerId,
                    packet.VictimId,
                    packet.WeaponName,
                    packet.LifeId,
                    countDeath: false,
                    replaceUncreditedDeath: true,
                    reason: packet.Reason);

                _activeDeaths[packet.VictimId] = new ActiveDeath(packet.LifeId, hasKillCredit: true);
                RecordDeathSequence(packet.VictimId, packet.LifeId);
                OnKillConfirmed?.Invoke(ToKillConfirm(packet));
                OnScoresChanged?.Invoke();
                return true;
            }

            if (IsDuplicateDeath(packet.VictimId, packet.LifeId))
            {
                Log.Debug(Tag, $"Duplicate ScoreEvent for victim {packet.VictimId} life={packet.LifeId}, ignoring");
                return false;
            }

            if (packet.KillerId != 0 && packet.KillerId != packet.VictimId)
            {
                RecordKillInternal(
                    packet.KillerId,
                    packet.VictimId,
                    packet.WeaponName,
                    packet.LifeId,
                    countDeath: true,
                    replaceUncreditedDeath: false,
                    reason: packet.Reason);
                _activeDeaths[packet.VictimId] = new ActiveDeath(packet.LifeId, hasKillCredit: true);
                RecordDeathSequence(packet.VictimId, packet.LifeId);
                OnKillConfirmed?.Invoke(ToKillConfirm(packet));
            }
            else
            {
                RecordDeathInternal(
                    packet.VictimId,
                    logFeed: true,
                    reason: string.IsNullOrEmpty(packet.Reason) ? "terrain/self" : packet.Reason,
                    deathSequence: packet.LifeId,
                    weaponName: packet.WeaponName);
                _activeDeaths[packet.VictimId] = new ActiveDeath(packet.LifeId, hasKillCredit: false);
                RecordDeathSequence(packet.VictimId, packet.LifeId);
                OnDeathConfirmed?.Invoke(ToAircraftDestroyed(packet));
            }

            OnScoresChanged?.Invoke();
            return true;
        }

        private bool HandleCampaignScoreEvent(ScoreEventPacket packet)
        {
            ScoreEventPacket.TryDecodeCampaignReason(packet.Reason, out byte targetTypeCode, out string victimName);
            return RecordCampaignEntityKill(packet.KillerId, packet.LifeId, victimName, packet.WeaponName, targetTypeCode);
        }

        private bool HandlePointScoreEvent(ScoreEventPacket packet)
        {
            if (packet.KillerId == 0 || packet.LifeId == 0) return false;
            if (!_seenPointEventSeqs.Add(packet.LifeId)) return false;
            if (!ScoreEventPacket.TryDecodePointReason(packet.Reason, out int delta, out string label) || delta == 0)
                return false;
            var player = _session.GetPlayer(packet.KillerId);
            if (player == null) return false;
            bool showInFeed = !string.Equals(packet.WeaponName, "toast", StringComparison.OrdinalIgnoreCase);
            EmitPointNotification(packet.KillerId, player.PlayerName, delta, label, showInFeed);
            return true;
        }

        private DeathReportPacket NormalizeFriendlyDeathReport(DeathReportPacket report)
        {
            if (report.KillerId != 0
                && report.KillerId != report.VictimId
                && _session.ShouldTreatPlayerKillAsFriendly(report.KillerId, report.VictimId))
            {
                Log.Debug(Tag, $"DeathReport friendly fire converted to uncredited death killer={report.KillerId} victim={report.VictimId}");
                report.KillerId = 0;
                report.Reason = "friendly-fire";
                if (string.IsNullOrEmpty(report.WeaponName))
                    report.WeaponName = "Friendly fire";
            }

            return report;
        }

        private ScoreEventPacket NormalizeFriendlyScoreEvent(ScoreEventPacket packet)
        {
            if (packet.KillerId != 0
                && packet.KillerId != packet.VictimId
                && _session.ShouldTreatPlayerKillAsFriendly(packet.KillerId, packet.VictimId))
            {
                Log.Debug(Tag, $"ScoreEvent friendly fire converted to uncredited death killer={packet.KillerId} victim={packet.VictimId}");
                packet.KillerId = 0;
                packet.Reason = "friendly-fire";
                if (string.IsNullOrEmpty(packet.WeaponName))
                    packet.WeaponName = "Friendly fire";
            }

            return packet;
        }

        private bool ValidateDeathReport(DeathReportPacket report)
        {
            if (report.VictimId == 0 || report.LifeId == 0)
            {
                Log.Warning(Tag, $"Invalid DeathReport victim={report.VictimId} life={report.LifeId}");
                return false;
            }

            var victim = _session.GetPlayer(report.VictimId);
            if (victim == null)
            {
                Log.Warning(Tag, $"DeathReport for unknown victim {report.VictimId}");
                return false;
            }

            if (victim.LifeId != 0 && victim.LifeId != report.LifeId)
            {
                Log.Warning(Tag, $"DeathReport stale/future life for victim {report.VictimId}: current={victim.LifeId} incoming={report.LifeId}");
                return false;
            }

            // Match the other inbound death paths: once the victim is alive
            // again, any lingering ledger entry belongs to a previous life and
            // must not veto reports for the new one.
            ClearActiveDeathIfPlayerRespawned(report.VictimId);

            // The victim's new life may have started outside the respawn path
            // (e.g. EnsurePeerLifeStarted from inbound state), leaving the
            // ledger holding the previous death. Drop the stale entry and keep
            // validating the newer report.
            ClearStaleActiveDeathForNewerLife(report.VictimId, report.LifeId);

            if (_activeDeaths.TryGetValue(report.VictimId, out var activeDeath)
                && activeDeath.DeathSequence != 0
                && activeDeath.DeathSequence != report.LifeId)
            {
                Log.Warning(Tag, $"DeathReport contradicts active death for victim {report.VictimId}: activeLife={activeDeath.DeathSequence} incomingLife={report.LifeId}");
                return false;
            }

            if (IsDuplicateDeath(report.VictimId, report.LifeId)
                && (!_activeDeaths.TryGetValue(report.VictimId, out activeDeath)
                    || activeDeath.HasKillCredit
                    || report.KillerId == 0
                    || report.KillerId == report.VictimId))
            {
                Log.Debug(Tag, $"Duplicate DeathReport for victim {report.VictimId} life={report.LifeId}, ignoring");
                return false;
            }

            if (report.KillerId == 0 || report.KillerId == report.VictimId)
                return true;

            if (_session.ShouldTreatPlayerKillAsFriendly(report.KillerId, report.VictimId))
            {
                Log.Warning(Tag, $"DeathReport friendly kill ignored killer={report.KillerId} victim={report.VictimId}");
                return false;
            }

            var killer = _session.GetPlayer(report.KillerId);
            if (killer == null)
            {
                Log.Warning(Tag, $"DeathReport for victim {report.VictimId} names unknown killer {report.KillerId}");
                return false;
            }

            return true;
        }

        private bool ValidateScoreEvent(ScoreEventPacket packet)
        {
            if (packet.VictimId == 0 || packet.LifeId == 0)
            {
                Log.Warning(Tag, $"Invalid ScoreEvent victim={packet.VictimId} life={packet.LifeId}");
                return false;
            }

            var victim = _session.GetPlayer(packet.VictimId);
            if (victim == null)
            {
                Log.Warning(Tag, $"ScoreEvent for unknown victim {packet.VictimId}");
                return false;
            }

            // A score notification is also a terminal lifecycle signal. Feed
            // deduplication is not proof that this host-issued life is current:
            // a fresh/rejoining receiver may never have seen the older death.
            if (victim.LifeId != packet.LifeId)
            {
                Log.Debug(Tag, $"ScoreEvent stale/future life for victim {packet.VictimId}: current={victim.LifeId} incoming={packet.LifeId}");
                return false;
            }

            if (packet.KillerId == 0 || packet.KillerId == packet.VictimId)
                return true;

            if (_session.ShouldTreatPlayerKillAsFriendly(packet.KillerId, packet.VictimId))
            {
                Log.Warning(Tag, $"ScoreEvent friendly kill ignored killer={packet.KillerId} victim={packet.VictimId}");
                return false;
            }

            var killer = _session.GetPlayer(packet.KillerId);
            if (killer == null)
            {
                Log.Warning(Tag, $"ScoreEvent for victim {packet.VictimId} names unknown killer {packet.KillerId}");
                return false;
            }

            return true;
        }

        private void SendDeathReportToHost(DeathReportPacket packet)
        {
            if (_connection == null)
            {
                Log.Warning(Tag, "Cannot send DeathReport: no connection manager");
                return;
            }

            var payload = PacketSerializer.SerializeDeathReport(packet);
            var data = PacketSerializer.Serialize(PacketType.DeathReport, payload);
            _connection.BroadcastReliable(data);
            Log.Info(Tag, $"DeathReport: victim={packet.VictimId} killer={packet.KillerId} life={packet.LifeId} weapon={packet.WeaponName}");
        }

        private void BroadcastScoreEvent(ScoreEventPacket packet)
        {
            if (_connection == null)
                return;

            packet.SessionId = _session.SessionId; packet.MatchId = _session.MatchId;
            var payload = PacketSerializer.SerializeScoreEvent(packet);
            var data = PacketSerializer.Serialize(PacketType.ScoreEvent, payload);
            _connection.BroadcastReliable(data);
            Log.Info(Tag, $"ScoreEvent: victim={packet.VictimId} killer={packet.KillerId} life={packet.LifeId} weapon={packet.WeaponName}");
        }

        private static KillConfirmPacket ToKillConfirm(ScoreEventPacket packet)
        {
            return new KillConfirmPacket
            {
                KillerId = packet.KillerId,
                VictimId = packet.VictimId,
                DeathSequence = packet.LifeId,
                WeaponName = packet.WeaponName
            };
        }

        private static AircraftDestroyedPacket ToAircraftDestroyed(ScoreEventPacket packet)
        {
            return new AircraftDestroyedPacket
            {
                VictimId = packet.VictimId,
                DeathSequence = packet.LifeId,
                Reason = packet.Reason
            };
        }

        private void ClearActiveDeathIfPlayerRespawned(ulong victimId)
        {
            var victim = _session.GetPlayer(victimId);
            if (victim != null && victim.IsAlive)
                _activeDeaths.Remove(victimId);
        }

        /// <summary>
        /// Drops a stale active-death ledger entry when the incoming life id is
        /// provably newer than the recorded death and the session has already
        /// seen that newer life begin (e.g. via EnsurePeerLifeStarted from
        /// inbound state before the respawn became visible). True duplicates
        /// (incoming life older or equal) are left intact, and sequences beyond
        /// the victim's known life keep being treated as duplicates of the
        /// active death. Returns true when a stale entry was cleared.
        /// </summary>
        private bool ClearStaleActiveDeathForNewerLife(ulong victimId, uint incomingLifeId)
        {
            if (incomingLifeId == 0)
                return false;

            if (!_activeDeaths.TryGetValue(victimId, out var activeDeath))
                return false;

            if (activeDeath.DeathSequence == 0 || !IsNewerLife(incomingLifeId, activeDeath.DeathSequence))
                return false;

            var victim = _session.GetPlayer(victimId);
            if (victim == null)
                return false;

            // Only trust the newer life once the session has actually seen it
            // begin; otherwise a reordered/early sequence while the victim is
            // still dead must keep deferring to the active death.
            if (victim.LifeId != 0 && IsNewerLife(incomingLifeId, victim.LifeId))
                return false;

            Log.Debug(Tag, $"Clearing stale active death for victim {victimId}: activeLife={activeDeath.DeathSequence} incomingLife={incomingLifeId}");
            _activeDeaths.Remove(victimId);
            return true;
        }

        /// <summary>Wrap-aware life-id comparison: true when <paramref name="incoming"/> is newer than <paramref name="existing"/>.</summary>
        private static bool IsNewerLife(uint incoming, uint existing)
        {
            uint delta = unchecked(incoming - existing);
            return delta != 0u && delta < 0x80000000u;
        }

        private bool IsDuplicateDeath(ulong victimId, uint deathSequence)
        {
            if (deathSequence == 0)
                return _legacyRecordedDeadVictims.Contains(victimId);
            return _recordedDeathSequences.Contains(new DeathKey(victimId, deathSequence));
        }

        private void RecordDeathSequence(ulong victimId, uint deathSequence)
        {
            if (deathSequence == 0)
                _legacyRecordedDeadVictims.Add(victimId);
            else
                _recordedDeathSequences.Add(new DeathKey(victimId, deathSequence));
        }

        // ── Dispose ─────────────────────────────────────────────────

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _router.Unregister(PacketType.DeathReport, HandleDeathReportRaw);
            _router.Unregister(PacketType.ScoreEvent, HandleScoreEventRaw);
            _session.OnPlayerLeft -= HandlePlayerLeft;

            OnKillFeedUpdated = null;
            OnScoresChanged = null;
            OnKillConfirmed = null;
            OnDeathConfirmed = null;
            OnCampaignKillRecorded = null;
            OnPointsEvent = null;
            _legacyRecordedDeadVictims.Clear();
            _recordedDeathSequences.Clear();
            _activeDeaths.Clear();
            _creditedCampaignKills.Clear();
            _teamKills.Clear();
            _teamPoints.Clear();
            _awardedObjectives.Clear();
            _ffHitCooldowns.Clear();
            _seenPointEventSeqs.Clear();
            _killFeed.Clear();

            Log.Info(Tag, "Disposed");
        }
    }

    public struct DeathKey : IEquatable<DeathKey>
    {
        public readonly ulong VictimId;
        public readonly uint DeathSequence;

        public DeathKey(ulong victimId, uint deathSequence)
        {
            VictimId = victimId;
            DeathSequence = deathSequence;
        }

        public bool Equals(DeathKey other)
        {
            return VictimId == other.VictimId && DeathSequence == other.DeathSequence;
        }

        public override bool Equals(object obj)
        {
            return obj is DeathKey other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                return (VictimId.GetHashCode() * 397) ^ DeathSequence.GetHashCode();
            }
        }
    }

    /// <summary>
    /// A credited campaign AI/entity kill. TargetTypeCode is the numeric value
    /// of the native Falcon.Targeting.TargetType (kept as a byte so this type
    /// stays engine-free for tests); consumers cast it back for native kill logs.
    /// </summary>
    public struct CampaignKillEvent
    {
        public ulong KillerId;
        public uint EntityId;
        public string VictimName;
        public string WeaponName;
        public byte TargetTypeCode;
    }

    public struct ActiveDeath
    {
        public readonly uint DeathSequence;
        public readonly bool HasKillCredit;

        public ActiveDeath(uint deathSequence, bool hasKillCredit)
        {
            DeathSequence = deathSequence;
            HasKillCredit = hasKillCredit;
        }
    }

    public struct PointsFeedEvent
    {
        public ulong PeerId;
        public string PlayerName;
        public int PointsDelta;
        public string Label;
        public float Timestamp;
    }

    /// <summary>
    /// Single entry in the kill feed display.
    /// </summary>
    public struct KillFeedEntry
    {
        public ulong KillerId;
        public ulong VictimId;
        public uint DeathSequence;
        public bool HasKillCredit;
        public string KillerName;
        public string VictimName;
        public string WeaponName;
        public int PointsDelta;
        public int VictimPointsDelta;
        public float Timestamp;
        public bool IsSystemMessage;    // renders Message as a plain feed line
        public bool IsPointEvent;       // point bonus/penalty feed line
        public string Message;
    }
}
