using System;
using NUnit.Framework;
using TCAMultiplayer.Game;

namespace TCAMultiplayer.Tests
{
    [TestFixture]
    public class MissionEventCleanupTests
    {
        private sealed class Receiver
        {
            public int Calls;
            public void Handle() => Calls++;
        }

        private static int _staticCalls;

        private static void StaticHandle() => _staticCalls++;

        [SetUp]
        public void SetUp()
        {
            _staticCalls = 0;
        }

        [Test]
        public void RemoveStaleInvocations_RemovesMatchingTargetsAndKeepsStaticHandlers()
        {
            var stale = new Receiver();
            var live = new Receiver();
            Action source = stale.Handle;
            source += live.Handle;
            source += StaticHandle;

            var cleaned = (Action)MissionEventCleanup.RemoveStaleInvocations(
                source,
                target => ReferenceEquals(target, stale));

            cleaned();

            Assert.AreEqual(0, stale.Calls);
            Assert.AreEqual(1, live.Calls);
            Assert.AreEqual(1, _staticCalls);
        }

        [Test]
        public void RemoveStaleInvocations_AllInstanceTargetsStale_ReturnsNull()
        {
            var stale = new Receiver();
            Action source = stale.Handle;

            var cleaned = MissionEventCleanup.RemoveStaleInvocations(source, target => true);

            Assert.IsNull(cleaned);
        }

        [Test]
        public void RemoveStaleInvocations_WhenNothingRemoved_ReturnsOriginalDelegate()
        {
            var live = new Receiver();
            Action source = live.Handle;

            var cleaned = MissionEventCleanup.RemoveStaleInvocations(source, target => false);

            Assert.AreSame(source, cleaned);
        }
    }
}
