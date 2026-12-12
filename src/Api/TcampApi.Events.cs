using System;
using System.Collections.Generic;
using TCAMultiplayer.Compatibility;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Api
{
    public static partial class TcampApi
    {
        public static event Action<uint> OnMatchEnded;
        public static event Action<ulong> OnPeerDisconnected;
        public static event Action<ulong> OnPeerReconnected;
        public static event Action<TcampPlayerSnapshot> OnAircraftLifeStarted;
        public static event Action<TcampPlayerSnapshot> OnAircraftRespawned;
        public static event Action<TcampPlayerSnapshot> OnAircraftRearmed;
        public static event Action<ModTransferProgress> OnModTransferChanged;
        public static ModTransferProgress ModTransfer => _modSync?.Progress ?? default;

        private static ModManifestCollector _modSync;
        private static readonly Queue<ModTransferProgress> PendingProgress = new Queue<ModTransferProgress>();
        private static readonly List<PlayerInfo> Roster = new List<PlayerInfo>(16);
        // Last notifications only. All validation and writes consult GameSession and the world.
        private struct Observation
        {
            internal bool Connected, Flying;
            internal uint LastLife, LastEpoch;
        }
        private static readonly Dictionary<ulong, Observation> Observed = new Dictionary<ulong, Observation>();
        private static bool _notifiedReturn;

        private static void QueueProgress(ModTransferProgress progress)
        {
            if (OnModTransferChanged != null) PendingProgress.Enqueue(progress);
        }

        private static void ObserveSession(GameSession session)
        {
            while (PendingProgress.Count > 0)
                InvokeSafe(OnModTransferChanged, PendingProgress.Dequeue(), nameof(OnModTransferChanged));
            if (session != _session || session.SessionId == 0) return;
            uint mid = Phase > TcampPhase.Lobby ? session.MatchId : 0;
            if (mid != _notifiedMatchId)
            {
                uint ended = _notifiedMatchId;
                _notifiedMatchId = mid;
                Observed.Clear();
                ScopeChanged?.Invoke();
                if (ended != 0) InvokeSafe(OnMatchEnded, ended, nameof(OnMatchEnded));
                if (mid != 0)
                {
                    InvokeSafe(OnMatchChanged, mid, nameof(OnMatchChanged));
                    if (IsHost) SelectedRuleSet?.Started(mid);
                }
            }
            if (session != _session) return;
            session.CopyRosterTo(Roster);
            bool flight = mid != 0 && Phase != TcampPhase.Loading;
            for (int i = 0; i < Roster.Count; ++i)
            {
                var info = Roster[i];
                ulong peer = info.PeerId;
                bool seen = Observed.TryGetValue(peer, out var old);
                bool flying = flight && info.IsConnected && info.IsAlive && !info.IsAwaitingRespawn && info.LifeId != 0;
                bool started = flying && old.LastLife != info.LifeId;
                bool rearmed = flying && !started && old.LastEpoch != 0 && info.LoadoutEpoch != 0
                    && old.LastEpoch != info.LoadoutEpoch;
                if (seen && old.Connected == info.IsConnected && old.Flying == flying
                    && (!flying || (!started && old.LastEpoch == info.LoadoutEpoch))) continue;

                Observed[peer] = new Observation {
                    Connected = info.IsConnected, Flying = flying,
                    LastLife = flying ? info.LifeId : old.LastLife, LastEpoch = flying ? info.LoadoutEpoch : old.LastEpoch
                };
                var next = ToSnapshot(info, session.LocalPeerId);
                if (next.IsLocal) ScopeChanged?.Invoke();
                if (seen && old.Connected != next.IsConnected)
                {
                    if (next.IsConnected) InvokeSafe(OnPeerReconnected, peer, nameof(OnPeerReconnected));
                    else InvokeSafe(OnPeerDisconnected, peer, nameof(OnPeerDisconnected));
                }
                if (started)
                {
                    InvokeSafe(OnAircraftLifeStarted, next, nameof(OnAircraftLifeStarted));
                    if (old.LastLife != 0) InvokeSafe(OnAircraftRespawned, next, nameof(OnAircraftRespawned));
                }
                else if (rearmed) InvokeSafe(OnAircraftRearmed, next, nameof(OnAircraftRearmed));
            }
            if (session.IsReturningPlayer && !_notifiedReturn && session.LocalPeerId != 0)
            {
                _notifiedReturn = true;
                InvokeSafe(OnPeerReconnected, session.LocalPeerId, nameof(OnPeerReconnected));
            }
        }

        private static void DetachObservers()
        {
            if (_modSync != null) _modSync.TransferChanged -= QueueProgress;
            _modSync = null;
            PendingProgress.Clear();
            Roster.Clear();
            Observed.Clear();
            _notifiedReturn = false;
            ScopeChanged?.Invoke();
            if (_notifiedMatchId != 0) InvokeSafe(OnMatchEnded, _notifiedMatchId, nameof(OnMatchEnded));
        }

        private static void ClearObserversForTests()
        {
            ClearRuleSets();
            OnMatchEnded = null;
            OnPeerDisconnected = OnPeerReconnected = null;
            OnAircraftLifeStarted = OnAircraftRespawned = OnAircraftRearmed = null;
            OnModTransferChanged = null;
            ScopeChanged = null;
            Values.Clear();
        }
    }
}
