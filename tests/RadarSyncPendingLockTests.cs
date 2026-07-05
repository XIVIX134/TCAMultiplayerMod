using System.Collections.Generic;
using NUnit.Framework;
using TCAMultiplayer.Combat;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Tests
{
    /// <summary>
    /// Tests the pure pending-lock purge used by RadarSyncSystem.HandlePeerDeath:
    /// when a peer's life ends, pending locks TARGETING that peer must be dropped
    /// too (the locker-keyed entry is removed separately by the caller). Stale
    /// entries would otherwise resolve against the peer's NEXT clone after
    /// respawn and apply a lock the locker never re-sent.
    /// </summary>
    [TestFixture]
    public class RadarSyncPendingLockTests
    {
        private static RadarLockPacket Lock(ulong lockerId, ulong targetId)
        {
            return new RadarLockPacket
            {
                LockerId = lockerId,
                TargetId = targetId,
                IsLocked = true,
                LockType = 0
            };
        }

        [Test]
        public void RemovesAllLocksTargetingDeadPeer()
        {
            var pending = new Dictionary<ulong, RadarLockPacket>
            {
                [2] = Lock(2, 7),   // targets dead peer
                [3] = Lock(3, 7),   // targets dead peer
                [4] = Lock(4, 9),   // targets someone else — must survive
            };
            var scratch = new List<ulong>();

            int removed = RadarSyncSystem.RemovePendingLocksTargeting(pending, 7, scratch);

            Assert.AreEqual(2, removed);
            Assert.AreEqual(1, pending.Count);
            Assert.IsTrue(pending.ContainsKey(4));
        }

        [Test]
        public void LeavesUnrelatedLocksUntouched()
        {
            var pending = new Dictionary<ulong, RadarLockPacket>
            {
                [2] = Lock(2, 5),
                [3] = Lock(3, 6),
            };
            var scratch = new List<ulong>();

            int removed = RadarSyncSystem.RemovePendingLocksTargeting(pending, 7, scratch);

            Assert.AreEqual(0, removed);
            Assert.AreEqual(2, pending.Count);
        }

        [Test]
        public void EmptyDictionaryIsNoOp()
        {
            var pending = new Dictionary<ulong, RadarLockPacket>();
            var scratch = new List<ulong>();

            Assert.AreEqual(0, RadarSyncSystem.RemovePendingLocksTargeting(pending, 7, scratch));
            Assert.AreEqual(0, pending.Count);
        }

        [Test]
        public void DoesNotRemoveLockKeyedByDeadPeerUnlessItTargetsItself()
        {
            // The locker-keyed entry (locks the dead peer OWNS) is the caller's
            // job; this helper only matches on TargetId.
            var pending = new Dictionary<ulong, RadarLockPacket>
            {
                [7] = Lock(7, 3),   // owned by dead peer, targets peer 3 — helper leaves it
                [2] = Lock(2, 7),   // targets dead peer — helper removes it
            };
            var scratch = new List<ulong>();

            int removed = RadarSyncSystem.RemovePendingLocksTargeting(pending, 7, scratch);

            Assert.AreEqual(1, removed);
            Assert.IsTrue(pending.ContainsKey(7));
            Assert.IsFalse(pending.ContainsKey(2));
        }

        [Test]
        public void ScratchListIsClearedAfterUse()
        {
            var pending = new Dictionary<ulong, RadarLockPacket> { [2] = Lock(2, 7) };
            var scratch = new List<ulong> { 999 }; // pre-existing junk must not leak

            int removed = RadarSyncSystem.RemovePendingLocksTargeting(pending, 7, scratch);

            Assert.AreEqual(1, removed);
            Assert.AreEqual(0, scratch.Count);
            Assert.AreEqual(0, pending.Count);
        }
    }
}
