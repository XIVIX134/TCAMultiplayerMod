using System;
using System.Collections.Generic;
using System.Linq;
using Falcon.Game2;
using Falcon.Game2.Arena2;
using HarmonyLib;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Game
{
    public sealed partial class CampaignPvEManager
    {
        // Acceptance is an ordering watermark, not a native application receipt.
        // The caller retains the authoritative WorldRecord and retries this same
        // sequence when dependencies arrive or an already applied value drifts.
        internal bool EnsureWorldSnapshot(CampaignRuntimeSnapshotPacket packet)
        {
            if (_disposed || _session.IsHost || !_session.IsCampaignPvE || _runtime == null) return false;
            if (_hasAppliedSnapshot && packet.Sequence != _lastAppliedSnapshotSequence
                && !IsNewerSequence(packet.Sequence, _lastAppliedSnapshotSequence)) return false;
            bool accepted = !_hasAppliedSnapshot || packet.Sequence != _lastAppliedSnapshotSequence;
            _lastAppliedSnapshotSequence = packet.Sequence;
            _hasAppliedSnapshot = true;
            // Time is independently synchronized at its established cadence.
            // Reconciliation must never rewind the clock to an old snapshot.
            if (accepted) ApplySnapshotClock(packet);
            if (WorldSnapshotMatches(packet)) return true;

            var game = ArenaGame.Instance;
            if (game == null || _missionParams == null || !ReferenceEquals(_runtime.MissionData, _missionParams)) return false;
            if (!ReferenceEquals(game.Runtime, _runtime)) SetArenaGameProperty("Runtime", _runtime);
            _runtime.TicketsBlue = packet.TicketsBlue;
            _runtime.TicketsRed = packet.TicketsRed;
            _runtime.PilotsAvailable = packet.PilotsAvailable;
            EnsureObjectiveStates(packet.Objectives, true);
            foreach (var target in packet.StrategicTargets ?? Array.Empty<CampaignStrategicTargetState>())
                if (!StrategicTargetMatches(target)) ApplyStrategicTargetState(target);

            // These are state setters, not mission/end notifications. Never
            // invoke ApplyMissionComplete or replay OnMissionCompleted here.
            _runtime.CompletedReason = (ArenaMissionCompleteReason)packet.CompletionReason;
            if (_runtime.IsMissionComplete != packet.IsMissionComplete)
                Traverse.Create(_runtime).Property("IsMissionComplete").SetValue(packet.IsMissionComplete);
            if (game.IsArenaMissionComplete != packet.IsMissionComplete)
                SetArenaGameProperty("IsArenaMissionComplete", packet.IsMissionComplete);
            // Clients do not run strategic simulation, even during an active
            // mission. Repairing a false completion must not start client AI.
            if (StrategicTarget2.IsArenaRunning) StrategicTarget2.StopArenaLogic();
            bool matches = WorldSnapshotMatches(packet);
            if (matches) game.AttritionDisplay?.SyncWithCurrentState();
            return matches;
        }

        internal bool WorldSnapshotMatches(CampaignRuntimeSnapshotPacket packet)
        {
            var game = ArenaGame.Instance;
            if (_disposed || _runtime == null || game == null || _missionParams == null
                || !ReferenceEquals(_runtime.MissionData, _missionParams) || !ReferenceEquals(game.Runtime, _runtime)
                || _runtime.TicketsBlue != packet.TicketsBlue || _runtime.TicketsRed != packet.TicketsRed
                || _runtime.PilotsAvailable != packet.PilotsAvailable
                || _runtime.IsMissionComplete != packet.IsMissionComplete
                || game.IsArenaMissionComplete != packet.IsMissionComplete
                || (byte)_runtime.CompletedReason != packet.CompletionReason || StrategicTarget2.IsArenaRunning
                || !EnsureObjectiveStates(packet.Objectives, false)) return false;
            foreach (var target in packet.StrategicTargets ?? Array.Empty<CampaignStrategicTargetState>())
                if (!StrategicTargetMatches(target)) return false;
            return true;
        }

        private bool EnsureObjectiveStates(CampaignObjectiveState[] objectives, bool repair)
        {
            if (_runtime == null || _missionParams?.Arena == null || objectives == null) return false;
            var definitions = new HashSet<string>((_missionParams.Arena.Objectives ?? new List<ArenaObjective>()).Where(o => o != null).Select(o => o.Name));
            var names = new HashSet<string>();
            var expectedComplete = new HashSet<string>();
            var expectedFailed = new HashSet<string>();
            foreach (var objective in objectives)
            {
                if (string.IsNullOrEmpty(objective.ObjectiveName) || !names.Add(objective.ObjectiveName)
                    || !definitions.Contains(objective.ObjectiveName) || (objective.Completed && objective.Failed)) return false;
                if (objective.Completed) expectedComplete.Add(objective.ObjectiveName);
                if (objective.Failed) expectedFailed.Add(objective.ObjectiveName);
            }
            if (!definitions.SetEquals(names)) return false;
            var completed = Traverse.Create(_runtime).Field("CompletedObjectives").GetValue<HashSet<string>>();
            var failed = Traverse.Create(_runtime).Field("FailedObjectives").GetValue<HashSet<string>>();
            if (completed == null || failed == null)
            {
                if (!repair) return false;
                if (completed == null) Traverse.Create(_runtime).Field("CompletedObjectives").SetValue(new HashSet<string>());
                if (failed == null) Traverse.Create(_runtime).Field("FailedObjectives").SetValue(new HashSet<string>());
                completed = Traverse.Create(_runtime).Field("CompletedObjectives").GetValue<HashSet<string>>();
                failed = Traverse.Create(_runtime).Field("FailedObjectives").GetValue<HashSet<string>>();
                if (completed == null || failed == null) return false;
            }
            if (completed.SetEquals(expectedComplete) && failed.SetEquals(expectedFailed)) return true;
            if (!repair) return false;
            completed.Clear(); completed.UnionWith(expectedComplete);
            failed.Clear(); failed.UnionWith(expectedFailed);
            return completed.SetEquals(expectedComplete) && failed.SetEquals(expectedFailed);
        }

        private static bool StrategicTargetMatches(CampaignStrategicTargetState state)
        {
            if (string.IsNullOrWhiteSpace(state.TargetName)
                || !StrategicTarget2.AllLoadedTargetsByMapName.TryGetValue(state.TargetName, out var target)
                || target == null || !string.Equals(target.name, state.TargetName, StringComparison.Ordinal)
                || !target.IsTargetArenaActive) return false;
            return string.Equals(target.Faction?.Name ?? "", state.FactionName ?? "", StringComparison.Ordinal)
                && (byte)(target.Faction != null ? target.Coalition : Falcon.Factions.Coalition.Neutral) == state.Coalition && target.Strength == state.Strength
                && target.StrengthMax == state.StrengthMax && target.Supply == state.Supply
                && target.IsTargetDestroyed == state.IsDisabled && target.IsBeingCaptured == state.IsBeingCaptured;
        }
    }
}
