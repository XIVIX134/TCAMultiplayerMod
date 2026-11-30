using System;
using Falcon.Game2;
using Falcon.UniversalAircraft;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Patches;
using TCAMultiplayer.Sync;
using UnityEngine;
using GameState = TCAMultiplayer.Core.GameState;

namespace TCAMultiplayer
{
    public partial class PluginRunner
    {
        private const float LocalAircraftRepairTimeout = 15f;

        private sealed class LocalAircraftRepairOperation
        {
            internal GameSession Session;
            internal NativeWorldReplication World;
            internal SpawnManager Spawner;
            internal SpawnManager.LocalAircraftRepair Repair;
            internal FlightGame Flight;
            internal float Deadline;
            internal int CreatedFrame;
            internal ulong DamageId;
            internal bool InputWasBlocked, Failed, Attached;
        }

        private LocalAircraftRepairOperation _localAircraftRepair;

        // Parent gates world inputs and pose publication with this property.
        // Scope it by object identity as well as IDs: an old operation cannot
        // block/unblock another session or a newer host-issued aircraft life.
        private bool LocalAircraftRepairPending => OwnsLocalAircraftRepairScope(_localAircraftRepair);

        private bool OwnsLocalAircraftRepairScope(LocalAircraftRepairOperation operation)
        {
            if (operation == null || !ReferenceEquals(_localAircraftRepair, operation)
                || !ReferenceEquals(_activeSession, operation.Session) || !ReferenceEquals(_world, operation.World)
                || !ReferenceEquals(_spawnManager, operation.Spawner)) return false;
            var record = operation.Repair.Record;
            return record.Scope.Equals(new WorldScope(operation.Session.SessionId, operation.Session.MatchId))
                && operation.Session.GetLocalPlayer()?.LifeId == record.Life
                && operation.Session.StateMachine.CurrentState == GameState.InGame;
        }

        private bool ContinueLocalAircraftRepair(LocalAircraftRepairOperation operation, UniAircraft expected)
            => OwnsLocalAircraftRepairScope(operation) && !operation.Failed && operation.World.Active
                && SpawnManager.IsSameLifeRepairCurrent(operation.Session, operation.Repair.Record,
                    operation.World.GetLocalAircraftRecord(), operation.Repair.Continuity.Epoch)
                && operation.World.GetLocalAircraftRepairDamage(operation.Repair.Record)?.Id == operation.DamageId
                && operation.Spawner.OwnsLocalAircraftReference(operation.Repair.Record, expected)
                && ReferenceEquals(FlightGame.Instance, operation.Flight)
                && (operation.Flight.PlayerAircraft == null || ReferenceEquals(operation.Flight.PlayerAircraft, expected));

        // Called by a failed native observation. True means only that a bounded
        // request was queued. Strict world readback is the sole completion proof.
        private bool RequestLocalAircraftRepair(WorldRecord record, UniAircraft expectedRoot)
        {
            if (_localAircraftRepair != null) return false;
            var session = _activeSession;
            var world = _world;
            var spawner = _spawnManager;
            var flight = FlightGame.Instance;
            if (session == null || world == null || !world.Active || spawner == null || flight == null
                || !world.CanRepairLocalAircraft(record)
                || (!ReferenceEquals(flight.PlayerAircraft, expectedRoot) && flight.PlayerAircraft != null)
                || !SpawnManager.IsSameLifeRepairCurrent(session, record, world.GetLocalAircraftRecord(),
                    session.GetLocalPlayer()?.LoadoutEpoch ?? 0)
                || !spawner.OwnsLocalAircraftReference(record, expectedRoot)
                || !spawner.TryPrepareLocalAircraftRepair(record, expectedRoot, out var repair)) return false;
            var operation = new LocalAircraftRepairOperation {
                Session = session, World = world, Spawner = spawner, Repair = repair, Flight = flight,
                DamageId = world.GetLocalAircraftRepairDamage(record).Id,
                Deadline = Time.realtimeSinceStartup + LocalAircraftRepairTimeout,
                InputWasBlocked = flight.PlayerInput?.IsInputBlockedFromGame ?? true
            };
            _localAircraftRepair = operation;
            try
            {
                BlockLocalAircraftRepairInput(operation);
                // Reset held eject/fire latches while preserving the persistent
                // WeaponInput object's native callbacks and saved flight controls.
                operation.Flight.PlayerInput?.Reset();
                if (!spawner.HoldLocalAircraftForRepair(repair, root => ContinueLocalAircraftRepair(operation, root)))
                { FailLocalAircraftRepair(operation, "The native aircraft changed before repair could begin."); return false; }
                if (!ContinueLocalAircraftRepair(operation, expectedRoot)) return false;
                // FlightGame.Update dereferences gear/body on its player. Missing
                // components must not keep running that loop during reconstruction.
                if (ReferenceEquals(flight.PlayerAircraft, expectedRoot)) flight.PlayerAircraft = null;
            }
            catch (Exception ex)
            { FailLocalAircraftRepair(operation, "Could not suspend native aircraft repair: " + ex.Message); return false; }
            Log.Warning(Tag, $"Repairing local native aircraft actor={record.Id} life={record.Life} epoch={repair.Continuity.Epoch}");
            return true;
        }

        private void BlockLocalAircraftRepairInput(LocalAircraftRepairOperation operation)
        {
            if (!OwnsLocalAircraftRepairScope(operation) || !ReferenceEquals(FlightGame.Instance, operation.Flight)) return;
            if (operation.Flight.PlayerInput != null)
                operation.Flight.PlayerInput.IsInputBlockedFromGame = true;
        }

        // Called once by the parent before the shared native scheduler. Every
        // frame boundary is a yield: revalidate before doing anything to a root.
        private void TickLocalAircraftRepair()
        {
            var operation = _localAircraftRepair;
            if (operation == null)
            {
                if (_world?.Active == true)
                    _spawnManager?.RememberLocalAircraftContinuity(_world.GetLocalAircraftRecord());
                return;
            }
            if (operation.Failed && OwnsLocalAircraftRepairScope(operation)) return;
            var repair = operation.Repair;
            var expected = repair.Committed ? repair.Aircraft : repair.ExpectedRoot;
            if (!ContinueLocalAircraftRepair(operation, expected))
            {
                // A rearm/cancel/reference change within this living life cannot
                // release a partially restored aircraft. Death/new-life/lobby
                // cleanup stays entirely with its existing owner.
                if (OwnsLocalAircraftRepairScope(operation)
                    && operation.Session.IsCurrentLiveLife(operation.Session.LocalPeerId, repair.Record.Life))
                    FailLocalAircraftRepair(operation, "Aircraft repair was cancelled by a changed native or loadout state.");
                else
                {
                    operation.Spawner.DiscardUncommittedLocalAircraftRepair(repair);
                    if (ReferenceEquals(_localAircraftRepair, operation)) _localAircraftRepair = null;
                }
                return;
            }
            if (operation.Failed) return;
            BlockLocalAircraftRepairInput(operation);
            try
            {
                if (Time.realtimeSinceStartup >= operation.Deadline)
                {
                    FailLocalAircraftRepair(operation, "The current aircraft's native state could not be verified in time.");
                    return;
                }
                if (!repair.Committed)
                {
                    if (!ContinueLocalAircraftRepair(operation, repair.ExpectedRoot)) return;
                    if (!operation.World.InvalidateLocalNativeViewsForRepair(
                        operation.World.GetLocalAircraftRecord(), repair.ExpectedRoot)
                        || !ContinueLocalAircraftRepair(operation, repair.ExpectedRoot)
                        || !operation.Spawner.CreateLocalAircraftRepair(repair,
                            root => ContinueLocalAircraftRepair(operation, root)))
                    {
                        FailLocalAircraftRepair(operation, "The current aircraft's native replacement could not be created safely.");
                        return;
                    }
                    operation.CreatedFrame = Time.frameCount;
                    return;
                }
                if (Time.frameCount <= operation.CreatedFrame || !operation.World.EnsureLocalAircraftRestored()) return;
                if (!ContinueLocalAircraftRepair(operation, repair.Aircraft)) return;
                if (!operation.Attached)
                {
                    PlayerCameraSetup.PrepareViewable(repair.Aircraft);
                    if (!ContinueLocalAircraftRepair(operation, repair.Aircraft)) return;
                    operation.Flight.SetNewPlayerAircraft(repair.Aircraft);
                    operation.Attached = true;
                }
                if (!ContinueLocalAircraftRepair(operation, repair.Aircraft) || !operation.World.EnsureLocalAircraftRestored()) return;
                if (operation.Flight.FloatingOrigin != null)
                    operation.Flight.FloatingOrigin.ReferenceObject = repair.Aircraft.transform;
                if (!ContinueLocalAircraftRepair(operation, repair.Aircraft)) return;
                if (!operation.Spawner.CompleteLocalAircraftRepair(repair,
                    root => ContinueLocalAircraftRepair(operation, root)))
                {
                    FailLocalAircraftRepair(operation, "The current aircraft changed before controls could be restored.");
                    return;
                }
                // Same-life continuation retains the owner's controls, including
                // throttle/flaps. Do not call the fresh-spawn ResetPlayerFlightInput.
                if (!ContinueLocalAircraftRepair(operation, repair.Aircraft)) return;
                if (operation.Flight.PlayerInput != null)
                {
                    operation.Flight.PlayerInput.FlightInput = repair.Continuity.FlightInput;
                    operation.Flight.PlayerInput.IsInputBlockedFromGame = operation.InputWasBlocked;
                }
                Log.Info(Tag, $"Verified same-life native repair actor={repair.Record.Id} life={repair.Record.Life}");
                _localAircraftRepair = null;
            }
            catch (Exception ex)
            {
                FailLocalAircraftRepair(operation, "Native aircraft repair failed: " + ex.Message);
            }
        }

        private void FailLocalAircraftRepair(LocalAircraftRepairOperation operation, string reason)
        {
            if (!OwnsLocalAircraftRepairScope(operation) || operation.Failed) return;
            operation.Failed = true;
            BlockLocalAircraftRepairInput(operation);
            operation.Spawner.DiscardUncommittedLocalAircraftRepair(operation.Repair);
            Log.Error(Tag, reason);
            // Keep the operation gated until normal teardown; never give controls
            // to factory health/ammunition or invent a death/respawn to recover.
            _connection?.FailSession(reason + " Reconnect to restore the host's current aircraft state.");
        }
    }
}
