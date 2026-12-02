using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using Falcon.Game2.Cameras;
using Falcon.Vehicles;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Patches;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using TCAMultiplayer.Tests.TestDoubles;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class CameraAndRespawnRecoveryTests
    {
        [SetUp]
        public void Setup()
        {
            if (!Log.IsInitialized)
                Log.Init(new ManualLogSource("CameraAndRespawnRecovery"));
        }

        // ── CameraLifecyclePatch pure decision helpers ──────────────────────

        [Test]
        public void CameraTextGuard_SkipsMissingTargetOrUnownedMunition()
        {
            // Ejected PilotProxy / targetless viewable: Target == null -> skip native dereference.
            Assert.IsTrue(CameraLifecyclePatch.ShouldSkipCameraText(
                hasViewTarget: true, isMunition: false, hasMunitionOwnship: false, hasTarget: false));
            // Remote or orphaned Munition: Munition.Ownship == null -> skip native dereference.
            Assert.IsTrue(CameraLifecyclePatch.ShouldSkipCameraText(
                hasViewTarget: true, isMunition: true, hasMunitionOwnship: false, hasTarget: false));
            // Valid aircraft/vehicle target -> allow native faction text.
            Assert.IsFalse(CameraLifecyclePatch.ShouldSkipCameraText(
                hasViewTarget: true, isMunition: false, hasMunitionOwnship: false, hasTarget: true));
            // Valid owned munition -> allow native faction text.
            Assert.IsFalse(CameraLifecyclePatch.ShouldSkipCameraText(
                hasViewTarget: true, isMunition: true, hasMunitionOwnship: true, hasTarget: false));
            // Null ViewTarget -> native already handles Free Camera / ActiveType label.
            Assert.IsFalse(CameraLifecyclePatch.ShouldSkipCameraText(
                hasViewTarget: false, isMunition: false, hasMunitionOwnship: false, hasTarget: false));
        }

        [Test]
        public void PadlockAndWeaponCameraGuards_PreventPostEjectionNres()
        {
            // Stale Padlock after aircraft despawn/ejection must reset before Radar dereference.
            Assert.IsTrue(CameraLifecyclePatch.ShouldResetPadlock(
                isMultiplayer: true, padlockEnabled: true, hasPlayerAircraft: false, hasRadar: false));
            Assert.IsTrue(CameraLifecyclePatch.ShouldResetPadlock(
                isMultiplayer: true, padlockEnabled: true, hasPlayerAircraft: true, hasRadar: false));
            Assert.IsFalse(CameraLifecyclePatch.ShouldResetPadlock(
                isMultiplayer: true, padlockEnabled: true, hasPlayerAircraft: true, hasRadar: true));
            Assert.IsFalse(CameraLifecyclePatch.ShouldResetPadlock(
                isMultiplayer: false, padlockEnabled: true, hasPlayerAircraft: false, hasRadar: false));

            // Padlock switch hotkey must be blocked once ejected or without radar.
            Assert.IsTrue(CameraLifecyclePatch.ShouldBlockPadlockSwitch(
                isMultiplayer: true, hasPlayerAircraft: true, pilotsEjected: true, hasRadar: true));
            Assert.IsTrue(CameraLifecyclePatch.ShouldBlockPadlockSwitch(
                isMultiplayer: true, hasPlayerAircraft: false, pilotsEjected: false, hasRadar: false));
            Assert.IsTrue(CameraLifecyclePatch.ShouldBlockPadlockSwitch(
                isMultiplayer: true, hasPlayerAircraft: true, pilotsEjected: false, hasRadar: false));
            Assert.IsFalse(CameraLifecyclePatch.ShouldBlockPadlockSwitch(
                isMultiplayer: true, hasPlayerAircraft: true, pilotsEjected: false, hasRadar: true));

            // Weapon camera FixedUpdate skips Mounted state when ViewedMunition vanished.
            Assert.IsTrue(CameraLifecyclePatch.ShouldSkipWeaponCameraTick(
                isMultiplayer: true, isMountedState: true, hasViewedMunition: false));
            Assert.IsFalse(CameraLifecyclePatch.ShouldSkipWeaponCameraTick(
                isMultiplayer: true, isMountedState: true, hasViewedMunition: true));
            Assert.IsFalse(CameraLifecyclePatch.ShouldSkipWeaponCameraTick(
                isMultiplayer: true, isMountedState: false, hasViewedMunition: false));

            // OnOwnshipEjected safely skips missing pilot proxy / viewable.
            Assert.IsTrue(CameraLifecyclePatch.ShouldSkipOwnshipEjected(
                isMultiplayer: true, hasPilotProxy: false, hasPilotViewable: false));
            Assert.IsTrue(CameraLifecyclePatch.ShouldSkipOwnshipEjected(
                isMultiplayer: true, hasPilotProxy: true, hasPilotViewable: false));
            Assert.IsFalse(CameraLifecyclePatch.ShouldSkipOwnshipEjected(
                isMultiplayer: true, hasPilotProxy: true, hasPilotViewable: true));
        }

        [Test]
        public void CameraHotkeyGuard_BlocksPlayerKeysOnMenu_AllowsProgrammaticTransitions()
        {
            // Real Rewired hotkey (actionId != 0) while menu open -> blocked.
            Assert.IsTrue(CameraLifecyclePatch.ShouldBlockHotkey(
                isMultiplayer: true, blockHotkeys: true, actionId: 13));
            // Programmatic native calls (SetNewOwnship, OnOwnshipEjected, StopPhotoMode)
            // pass default(InputActionEventData) where actionId == 0 -> NEVER blocked.
            Assert.IsFalse(CameraLifecyclePatch.ShouldBlockHotkey(
                isMultiplayer: true, blockHotkeys: true, actionId: 0));
            // Normal flight (menu closed) -> player hotkeys allowed.
            Assert.IsFalse(CameraLifecyclePatch.ShouldBlockHotkey(
                isMultiplayer: true, blockHotkeys: false, actionId: 13));
            // Single-player -> never blocked.
            Assert.IsFalse(CameraLifecyclePatch.ShouldBlockHotkey(
                isMultiplayer: false, blockHotkeys: true, actionId: 13));
        }

        [Test]
        public void CameraLifecyclePatch_AllNativeTargetMethodsExist()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Assert.IsNotNull(typeof(FalconCameraController).GetMethod("UpdateCameraText", flags));
            Assert.IsNotNull(typeof(FalconCameraController).GetMethod("Update", flags));
            Assert.IsNotNull(typeof(FalconCameraController).GetMethod("OnOwnshipEjected", flags, null, new[] { typeof(PilotProxy) }, null));
            Assert.IsNotNull(typeof(FalconWeaponCamera).GetMethod("FixedUpdate", flags));
            Assert.IsNotNull(typeof(FalconChaseCam).GetMethod("SetChaseTarget", flags, null, new[] { typeof(Falcon.Viewable) }, null));

            string[] hotkeys =
            {
                "SwitchToCockpit", "SwitchToPadlockCockpit", "SwitchToFreeCamera",
                "SwitchToExternal", "SwitchToChase", "SwitchToFlybyStatic",
                "SwitchToFlybyFollow", "SwitchToWeapon", "SwitchToVehicle",
                "SwitchToVehicleBack", "SwitchToAircraft", "SwitchToAircraftBack"
            };
            foreach (string name in hotkeys)
            {
                var method = typeof(FalconCameraController)
                    .GetMethods(flags)
                    .FirstOrDefault(m => m.Name == name
                        && m.GetParameters().Length == 1
                        && m.GetParameters()[0].ParameterType.Name == "InputActionEventData");
                Assert.IsNotNull(method, $"Missing native camera hotkey method {name}(InputActionEventData)");
            }
        }

        // ── RespawnManager timeout & zero-pilot recovery ────────────────────

        [Test]
        public void ClientRespawnRequest_TimesOutAndRestoresUiWhenHostNeverReplies()
        {
            float clock = 10f;
            var harness = new FakeNetworkHarness();
            using (var session = new GameSession(false) { SessionId = 71, MatchId = 4, LocalPeerId = 2 })
            using (var connection = new ConnectionManager(harness.CreateClient(2)))
            using (var origin = new FloatingOriginService())
            using (var spawner = new AircraftSpawner(origin))
            using (var remotes = new RemoteAircraftManager(session, spawner, origin))
            using (var respawn = new RespawnManager(session, connection, connection.Router, remotes, () => clock))
            {
                var p = session.AddPlayer(2, "Client");
                session.ApplyHostLife(2, 1);
                session.EndPlayerLife(2);
                foreach (var phase in new[] { GameState.ClientLobby, GameState.Loading, GameState.Spawning, GameState.InGame, GameState.Respawning })
                    Assert.IsTrue(session.StateMachine.TryTransition(phase));

                var denials = new List<string>();
                respawn.OnRespawnDenied += reason => denials.Add(reason);

                respawn.RequestRespawn();

                clock = 15.5f;
                respawn.Update();
                Assert.AreEqual(0, denials.Count, "Must not time out before the 6s watchdog elapses");

                clock = 16.1f;
                respawn.Update();
                Assert.AreEqual(1, denials.Count, "Unanswered respawn request must fire OnRespawnDenied to restore UI");
                StringAssert.Contains("timed out", denials[0]);

                // Watchdog fires once per request until the player retries.
                clock = 30f;
                respawn.Update();
                Assert.AreEqual(1, denials.Count);
            }
        }

        [Test]
        public void ClientRespawnRequest_TimeoutCancelledByHostApprovalOrDenial()
        {
            float clock = 10f;
            var harness = new FakeNetworkHarness();
            using (var session = new GameSession(false) { SessionId = 72, MatchId = 5, LocalPeerId = 2 })
            using (var connection = new ConnectionManager(harness.CreateClient(2)))
            using (var origin = new FloatingOriginService())
            using (var spawner = new AircraftSpawner(origin))
            using (var remotes = new RemoteAircraftManager(session, spawner, origin))
            using (var respawn = new RespawnManager(session, connection, connection.Router, remotes, () => clock))
            {
                var p = session.AddPlayer(2, "Client");
                session.ApplyHostLife(2, 1);
                session.EndPlayerLife(2);
                foreach (var phase in new[] { GameState.ClientLobby, GameState.Loading, GameState.Spawning, GameState.InGame, GameState.Respawning })
                    Assert.IsTrue(session.StateMachine.TryTransition(phase));

                var denials = new List<string>();
                respawn.OnRespawnDenied += reason => denials.Add(reason);

                // First request denied by host at t=11 -> later t=20 must NOT fire a duplicate timeout denial.
                respawn.RequestRespawn();
                clock = 11f;
                var deniedPayload = PacketSerializer.SerializeRespawnDenied(new RespawnDeniedPacket
                {
                    SessionId = 72, MatchId = 5, LifeId = 1, PeerId = 2, Reason = "Wait a moment"
                });
                connection.Router.Route(1, PacketSerializer.Serialize(PacketType.RespawnDenied, deniedPayload));
                Assert.AreEqual(1, denials.Count);
                Assert.AreEqual("Wait a moment", denials[0]);

                clock = 20f;
                respawn.Update();
                Assert.AreEqual(1, denials.Count, "Host RespawnDenied must cancel pending timeout watchdog");

                // Second request approved by host at t=21 -> later t=35 must NOT fire a spurious denial.
                respawn.RequestRespawn();
                clock = 21f;
                var grantedPayload = PacketSerializer.SerializeAircraftChanged(new AircraftChangedPacket
                {
                    SessionId = 72, MatchId = 5, LifeId = 2, PlayerId = 2,
                    AircraftType = "F-16C", LoadoutName = "Clean", IsAlive = true
                });
                connection.Router.Route(1, PacketSerializer.Serialize(PacketType.Respawned, grantedPayload));
                Assert.AreEqual(GameState.InGame, session.StateMachine.CurrentState);

                clock = 35f;
                respawn.Update();
                Assert.AreEqual(1, denials.Count, "Host Respawned grant must cancel pending timeout watchdog");
            }
        }

        [Test]
        public void CampaignRequestRespawn_ZeroPilotsFiresDeniedSoBriefingRestores()
        {
            float clock = 5f;
            var harness = new FakeNetworkHarness();
            using (var session = new GameSession(false) { SessionId = 73, MatchId = 6, LocalPeerId = 2, GameMode = Core.MultiplayerGameMode.CampaignPvE })
            using (var connection = new ConnectionManager(harness.CreateClient(2)))
            using (var origin = new FloatingOriginService())
            using (var spawner = new AircraftSpawner(origin))
            using (var remotes = new RemoteAircraftManager(session, spawner, origin))
            using (var respawn = new RespawnManager(session, connection, connection.Router, remotes, () => clock))
            {
                session.AddPlayer(2, "Client");
                session.ApplyHostLife(2, 1);
                session.EndPlayerLife(2);
                foreach (var phase in new[] { GameState.ClientLobby, GameState.Loading, GameState.Spawning, GameState.InGame, GameState.Respawning })
                    Assert.IsTrue(session.StateMachine.TryTransition(phase));

                respawn.CampaignRespawnAllowed = () => false;
                var denials = new List<string>();
                respawn.OnRespawnDenied += reason => denials.Add(reason);

                respawn.RequestRespawn();
                Assert.AreEqual(1, denials.Count, "Zero-pilot CampaignPvE RequestRespawn must notify UI instead of silently dropping");
                StringAssert.Contains("No pilots", denials[0]);
            }
        }

        // ── NativeWorldDamage unbound-body ejection confirmation ────────────

        [Test]
        public void HostRemoteDeathReport_BeforeDamageBodyBound_ConfirmsLossWithoutTrustingClientKiller()
        {
            var harness = new FakeNetworkHarness();
            using (var session = new GameSession(true) { SessionId = 80, MatchId = 7, LocalPeerId = 1 })
            using (var connection = new ConnectionManager(harness.CreateHost()))
            using (var origin = new FloatingOriginService())
            using (var spawner = new AircraftSpawner(origin))
            using (var remotes = new RemoteAircraftManager(session, spawner, origin))
            using (var campaignEntities = new CampaignEntityStateManager(session, spawner, origin))
            using (var campaignRuntime = new CampaignPvEManager(session, connection, connection.Router))
            using (var world = new NativeWorldReplication(session, connection, remotes, campaignEntities, origin, () => null, campaignRuntime))
            {
                session.AddPlayer(1, "Host");
                session.AddPlayer(2, "Client");
                session.AddPlayer(3, "Client2");
                session.ApplyHostLife(1, 1);
                session.ApplyHostLife(2, 3);
                session.ApplyHostLife(3, 4);
                foreach (var phase in new[] { GameState.HostingLobby, GameState.Loading, GameState.Spawning, GameState.InGame })
                    Assert.IsTrue(session.StateMachine.TryTransition(phase));
                world.OnStateChanged(GameState.Loading);
                world.OnStateChanged(GameState.InGame);

                var deaths = new List<DeathReportPacket>();
                world.AuthoritativeDeath += report => deaths.Add(report);

                // Stale life must still be rejected.
                world.HandleRemoteDeathReport(new DeathReportPacket
                {
                    VictimId = 2, KillerId = 1, LifeId = 2, WeaponName = "Ejection", Reason = DeathReportPacket.ReasonEjected
                });
                Assert.AreEqual(0, deaths.Count);
                Assert.IsFalse(world.IsLossConfirmed(2, 2));

                // Current life ejection arrives before host replica/damage body bound:
                // must confirm loss cleanly and never trust client-supplied KillerId.
                world.HandleRemoteDeathReport(new DeathReportPacket
                {
                    VictimId = 2, KillerId = 99, LifeId = 3, WeaponName = "Ejection", Reason = DeathReportPacket.ReasonEjected
                });
                Assert.AreEqual(1, deaths.Count);
                Assert.IsTrue(world.IsLossConfirmed(2, 3), "Ejection loss must be confirmed so host allows respawn");
                Assert.AreEqual(2UL, deaths[0].VictimId);
                Assert.AreEqual(0UL, deaths[0].KillerId, "Host must never trust client-claimed killer");
                Assert.AreEqual(3u, deaths[0].LifeId);
                Assert.AreEqual(DeathReportPacket.ReasonHealthyEjected, deaths[0].Reason);

                // Duplicate report for the same life must be ignored.
                world.HandleRemoteDeathReport(new DeathReportPacket
                {
                    VictimId = 2, KillerId = 1, LifeId = 3, WeaponName = "Ejection", Reason = DeathReportPacket.ReasonEjected
                });
                Assert.AreEqual(1, deaths.Count);

                // Non-ejection loss before body is bound also confirms loss without trusting killer.
                world.HandleRemoteDeathReport(new DeathReportPacket
                {
                    VictimId = 3, KillerId = 1, LifeId = 4, WeaponName = "AIM-9M", Reason = "killed"
                });
                Assert.AreEqual(2, deaths.Count);
                Assert.IsTrue(world.IsLossConfirmed(3, 4));
                Assert.AreEqual(0UL, deaths[1].KillerId, "Unbound non-ejection loss must not accept client-claimed killer");
                Assert.AreEqual("terrain/self", deaths[1].Reason);
            }
        }
    }
}
