using NUnit.Framework;
using TCAMultiplayer.Game;

namespace TCAMultiplayer.Tests
{
    public class CampaignEntityRecoveryTests
    {
        [Test]
        public void OlderAndDuplicateStates_AreRejected_NewerStateIsAccepted()
        {
            var state = new CampaignReplicaLifetime();
            Assert.IsTrue(state.TryReceive(10, true));
            Assert.IsFalse(state.TryReceive(9, true));
            Assert.IsFalse(state.TryReceive(10, true));
            Assert.IsTrue(state.TryReceive(11, true));
            Assert.AreEqual(11u, state.LastSequenceNumber);
        }

        [Test]
        public void ConfirmedEnd_NeverAcceptsDelayedLiveState()
        {
            var state = new CampaignReplicaLifetime();
            Assert.IsTrue(state.TryReceive(10, true));
            Assert.IsFalse(state.TryReceive(9, false), "An older death cannot end a newer life");
            Assert.IsTrue(state.TryReceive(11, false));
            Assert.IsFalse(state.TryReceive(12, true));
            Assert.IsTrue(state.IsEnded);
        }

        [Test]
        public void SequenceWrap_StillAcceptsNewerAndRejectsOldPackets()
        {
            var state = new CampaignReplicaLifetime();
            Assert.IsTrue(state.TryReceive(uint.MaxValue, true));
            Assert.IsTrue(state.TryReceive(0, true));
            Assert.IsFalse(state.TryReceive(uint.MaxValue, true));
        }
    }
}
