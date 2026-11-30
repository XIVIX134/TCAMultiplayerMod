using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using Falcon.Stores;
using Falcon.Weapons;
using NUnit.Framework;
using TCAMultiplayer.Combat;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Tests
{
    [TestFixture]
    public class AircraftNativeConsistencyTests
    {
        private static BulletData Round(string name)
        {
            var round = (BulletData)FormatterServices.GetUninitializedObject(typeof(BulletData));
            round.Name = name;
            return round;
        }

        [Test]
        public void ActualBeltSequenceAndSelectorMustAgreeWithoutAdvancingNativeCursor()
        {
            var ap = Round("AP"); var he = Round("HE");
            var expected = new AmmoBelt("Mixed", new[] { ap, he, ap });
            var actual = new AmmoBelt("Mixed", new[] { ap, he, ap });
            Assert.IsTrue(AmmoBeltState.TrySetCursor(expected, 2));
            Assert.IsTrue(AmmoBeltState.TrySetCursor(actual, 2));
            for (int i = 0; i < 5; i++) Assert.IsTrue(NativeWorldReplication.BeltsAgree(actual, expected, "Mixed"));
            Assert.IsTrue(AmmoBeltState.TryRead(actual, out _, out int cursor));
            Assert.AreEqual(2, cursor);
            Assert.IsFalse(NativeWorldReplication.BeltsAgree(actual, expected, "Other"));
            var wrongContents = new AmmoBelt("Mixed", new[] { he, he, ap });
            AmmoBeltState.TrySetCursor(wrongContents, 2);
            Assert.IsFalse(NativeWorldReplication.BeltsAgree(wrongContents, expected, "Mixed"), "same next round is insufficient");
            var wrongLength = new AmmoBelt("Mixed", new[] { ap, he, ap, he });
            AmmoBeltState.TrySetCursor(wrongLength, 2);
            Assert.IsFalse(NativeWorldReplication.BeltsAgree(wrongLength, expected, "Mixed"));
        }

        [Test]
        public void MatchingNamesDoNotHideAReplacedNativeProjectileDefinition()
        {
            var expected = new AmmoBelt("AP", new[] { Round("AP") });
            var replaced = new AmmoBelt("AP", new[] { Round("AP") });
            Assert.IsFalse(NativeWorldReplication.BeltsAgree(replaced, expected, "AP"));
        }

        [TestCase(7u, 3u, 7u, 3u, true)]
        [TestCase(6u, 3u, 7u, 3u, false)]
        [TestCase(7u, 2u, 7u, 3u, false)]
        [TestCase(7u, 4u, 7u, 3u, false)]
        [TestCase(0u, 3u, 0u, 3u, false)]
        [TestCase(7u, 0u, 7u, 0u, false)]
        public void OnlyExactAdmittedLifeAndEpochCanReduceCurrentAmmo(uint oldLife, uint oldEpoch, uint life, uint epoch, bool expected)
            => Assert.AreEqual(expected, NativeWorldReplication.PredictionUsesBudget(oldLife, oldEpoch, life, epoch));

        [TestCase(false), TestCase(true)]
        public void AcceptedRearmContinuesInputCoverageWithoutChangingQueuedAircraft(bool beltOnly)
        {
            var player = new PlayerInfo { PeerId = 2, LoadoutEpoch = 3, SelectedAircraft = "Next aircraft", SelectedLoadout = "Next loadout" };
            var actor = new WorldActorState { LoadoutEpoch = 3, Loadout = "Current", GunInputSequence = 700,
                CountermeasureInputSequence = 800, ReleaseInputSequence = 900 };
            NativeWorldReplication.ApplyAcceptedRearmSelection(player, "AV8B", actor,
                new AmmoBeltRearmRequest { BeltOnly = beltOnly, Loadout = "Current", Belt = "Mixed" });
            Assert.AreEqual(4, actor.LoadoutEpoch);
            Assert.AreEqual(700, actor.GunInputSequence); Assert.AreEqual(800, actor.CountermeasureInputSequence); Assert.AreEqual(900, actor.ReleaseInputSequence);
            Assert.AreEqual("Next aircraft", player.SelectedAircraft); Assert.AreEqual("Next loadout", player.SelectedLoadout);
        }

        [Test, NonParallelizable]
        public void NewAcceptedLockRemovesOlderPendingIntentBeforeNativeResolution()
        {
            using (var peer = new RadarRecoveryTests.Peer())
            {
                var old = RadarRecoveryTests.Lock(10);
                Assert.IsTrue(peer.Radar.TryAcceptRadarLock(2, old));
                var pending = (IDictionary)typeof(RadarSyncSystem).GetField("_pendingLocks", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(peer.Radar);
                pending[2UL] = old;
                var fresh = RadarRecoveryTests.Lock(11);
                Assert.IsTrue(peer.Radar.TryAcceptRadarLock(2, fresh));
                Assert.IsFalse(pending.Contains(2UL));
                Assert.IsFalse(peer.Radar.IsLatestAcceptedLock(old));
                Assert.IsTrue(peer.Radar.IsLatestAcceptedLock(fresh));
                Assert.IsFalse(peer.Radar.TryAcceptRadarLock(2, old));
                Assert.IsTrue(peer.Radar.IsLatestAcceptedLock(fresh));
                Assert.IsTrue(peer.Radar.TryAcceptRadarLock(2, RadarRecoveryTests.Lock(12, locked: false)));
                Assert.IsFalse(peer.Radar.IsLatestAcceptedLock(fresh));
            }
        }

        [Test, NonParallelizable]
        public void QueuedLockCannotSurviveStreamOrTargetLifeReplacement()
        {
            using (var peer = new RadarRecoveryTests.Peer())
            {
                var old = RadarRecoveryTests.Lock(9000);
                Assert.IsTrue(peer.Radar.TryAcceptRadarLock(2, old));
                peer.Stream = 8;
                Assert.IsFalse(peer.Radar.IsLatestAcceptedLock(old));
                var fresh = RadarRecoveryTests.Lock(1, 8);
                Assert.IsTrue(peer.Radar.TryAcceptRadarLock(2, fresh));
                Assert.IsTrue(peer.Radar.IsLatestAcceptedLock(fresh));
                peer.Session.GetPlayer(3).LifeId++;
                Assert.IsFalse(peer.Radar.IsLatestAcceptedLock(fresh));
            }
        }
    }
}
