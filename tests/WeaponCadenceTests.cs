using NUnit.Framework;
using TCAMultiplayer.Combat;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Tests
{
    public class WeaponCadenceTests
    {
        [Test]
        public void ValidReorderedDeploymentsAreAccepted_FastDuplicateAndExpiredOnesAreNot()
        {
            var cadence = new WeaponCadence();
            Assert.IsTrue(cadence.TryTake(10.4, 10.5, .2));
            Assert.IsTrue(cadence.TryTake(10.2, 10.5, .2));
            Assert.IsTrue(cadence.TryTake(10, 10.5, .2));
            Assert.IsFalse(cadence.TryTake(10.21, 10.5, .2));
            Assert.IsFalse(cadence.TryTake(10.4, 10.5, .2));
            Assert.IsFalse(cadence.TryTake(8, 10.5, .2));
        }

        [Test]
        public void MultiBarrelWeaponsPermitExactlyTheirSimultaneousShotCount()
        {
            var cadence = new WeaponCadence();
            Assert.IsTrue(cadence.TryTake(10, 10, .1, 2));
            Assert.IsTrue(cadence.TryTake(10, 10, .1, 2));
            Assert.IsFalse(cadence.TryTake(10, 10, .1, 2));
            Assert.IsTrue(cadence.TryTake(10.1, 10.1, .1, 2));
        }

        [Test]
        public void TransientStateRejectsCorruptNativeMotionAndKeepsRequestIdentity()
        {
            var state = new WorldMotionState { X = 100000, Vx = 200, Lifetime = 15, Age = 4,
                Source = 12, Target = 17, Request = 909, Epoch = 3 };
            var parsed = WorldMotionState.Deserialize(state.Serialize());
            Assert.AreEqual(909, parsed.Request);
            Assert.AreEqual(3, parsed.Epoch);
            Assert.AreEqual(100000, parsed.X);
            state.Vz = float.NaN;
            Assert.IsNull(WorldMotionState.Deserialize(state.Serialize()));
            Assert.IsNull(WorldMotionState.Deserialize(new byte[4]));
            state.Vz = 0; state.Qw = 0;
            Assert.IsNull(WorldMotionState.Deserialize(state.Serialize()));
        }
    }
}
