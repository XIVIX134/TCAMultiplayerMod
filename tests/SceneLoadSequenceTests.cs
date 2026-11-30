using System.Threading.Tasks;
using NUnit.Framework;
using TCAMultiplayer.Game;

namespace TCAMultiplayer.Tests
{
    public class SceneLoadSequenceTests
    {
        [Test]
        public async Task RestartWaitsForAbandonedLoadCleanup()
        {
            var sequence = new SceneLoadSequence();
            var old = sequence.Begin();
            Assert.IsTrue(old.IsCurrent);
            sequence.Invalidate();
            var next = sequence.Begin();
            Assert.IsFalse(old.IsCurrent);
            Assert.IsFalse(next.Previous.IsCompleted, "The old Unity operation still owns the scene");
            Assert.IsFalse(sequence.WhenIdle.IsCompleted);
            old.Complete();
            await next.Previous;
            Assert.IsTrue(next.IsCurrent);
            Assert.IsFalse(sequence.WhenIdle.IsCompleted, "The new request now owns loading");
            next.Complete();
            await sequence.WhenIdle;
        }

        [Test]
        public async Task SeveralQueuedStarts_OnlyTheLatestCanCommit()
        {
            var sequence = new SceneLoadSequence();
            var first = sequence.Begin();
            var skipped = sequence.Begin();
            var newest = sequence.Begin();
            first.Complete();
            await skipped.Previous;
            Assert.IsFalse(skipped.IsCurrent);
            Assert.IsFalse(newest.Previous.IsCompleted);
            skipped.Complete();
            await newest.Previous;
            Assert.IsTrue(newest.IsCurrent);
            sequence.Invalidate();
            Assert.IsFalse(newest.IsCurrent, "Disconnect invalidates even the newest pending load");
            newest.Complete();
            await sequence.WhenIdle;
        }
    }
}
