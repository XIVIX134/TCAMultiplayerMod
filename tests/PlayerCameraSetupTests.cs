using NUnit.Framework;
using TCAMultiplayer.Patches;
using UnityEngine;

namespace TCAMultiplayer.Tests
{
    [TestFixture]
    public class PlayerCameraSetupTests
    {
        [Test]
        public void FreshNativeViewCacheNeedsStatsBeforeSynchronousCameraAttachment()
        {
            Assert.IsTrue(PlayerCameraSetup.NeedsInitialStats(default(Vector3), default(Vector3)));
        }

        [TestCase(0, 0, 1, 0, 1, 0)]
        [TestCase(1, 0, 0, 0, 1, 0)]
        [TestCase(0, -1, 0, 0, 0, 1)]
        public void InitializedCacheKeepsNativeHeadingAndRoll(float fx, float fy, float fz, float ux, float uy, float uz)
        {
            Assert.IsFalse(PlayerCameraSetup.NeedsInitialStats(new Vector3(fx, fy, fz), new Vector3(ux, uy, uz)));
        }

        [Test]
        public void PartiallyPopulatedOrInvalidCacheDoesNotBecomeASpawnFallback()
        {
            Assert.IsFalse(PlayerCameraSetup.NeedsInitialStats(Vector3.forward, Vector3.zero));
            Assert.IsFalse(PlayerCameraSetup.NeedsInitialStats(Vector3.zero, Vector3.up));
            Assert.IsFalse(PlayerCameraSetup.NeedsInitialStats(new Vector3(float.NaN, 0, 0), Vector3.zero));
            Assert.IsFalse(PlayerCameraSetup.NeedsInitialStats(new Vector3(float.PositiveInfinity, 0, 0), Vector3.zero));
        }
    }
}
