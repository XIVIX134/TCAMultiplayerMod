using NUnit.Framework;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Tests
{
    public class CampaignTurretCadenceTests
    {
        [TestCase(false, 0f, 5)]
        [TestCase(true, 16000000f, 10)]
        [TestCase(true, 100f, 50)]
        public void AimCadence_PreservesElapsedSlewTime(bool engaged, float distanceSquared, int expected)
        {
            var cadence = new CampaignTurretCadence();
            int updates = 0;
            float totalSlewTime = 0;
            for (int i = 0; i < 50; i++)
                if (cadence.Step(0.02f, false, false, engaged, distanceSquared, out float dt))
                {
                    updates++;
                    totalSlewTime += dt;
                }
            Assert.AreEqual(expected, updates);
            Assert.AreEqual(1f, totalSlewTime, 0.00001f);
        }

        [Test]
        public void FireAndStateTransitions_AreImmediateEvenAtDistance()
        {
            var cadence = new CampaignTurretCadence();
            Assert.IsFalse(cadence.Step(0.02f, false, false, false, 16000000f, out _));
            Assert.IsTrue(cadence.Step(0.02f, false, true, true, 16000000f, out float firingDt));
            Assert.AreEqual(0.04f, firingDt, 0.00001f);
            Assert.IsTrue(cadence.Step(0.02f, true, false, false, 16000000f, out float stoppedDt));
            Assert.AreEqual(0.02f, stoppedDt, 0.00001f);
        }
    }
}
