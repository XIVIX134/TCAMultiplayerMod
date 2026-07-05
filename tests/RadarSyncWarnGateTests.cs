using NUnit.Framework;
using TCAMultiplayer.Combat;

namespace TCAMultiplayer.Tests
{
    /// <summary>
    /// Tests the pure warn gate behind the "No aircraft for peer" warning in
    /// RadarSyncSystem.SetupRemoteRadar: an alive peer with a missing clone
    /// stays quiet during the grace period, warns once, then repeats only at
    /// the long throttle interval. (Dead/awaiting-respawn peers never reach
    /// this gate — they are filtered out before it by session state.)
    /// </summary>
    [TestFixture]
    public class RadarSyncWarnGateTests
    {
        private const float Grace = RadarSyncSystem.NoAircraftWarnGraceSeconds;
        private const float Repeat = RadarSyncSystem.NoAircraftWarnRepeatSeconds;

        [Test]
        public void StaysQuietDuringGracePeriod()
        {
            const float firstMissing = 100f;
            Assert.IsFalse(RadarSyncSystem.ShouldWarnMissingAircraft(firstMissing, firstMissing, 0f));
            Assert.IsFalse(RadarSyncSystem.ShouldWarnMissingAircraft(firstMissing + Grace - 0.1f, firstMissing, 0f));
        }

        [Test]
        public void WarnsOnceAfterGraceElapses()
        {
            const float firstMissing = 100f;
            Assert.IsTrue(RadarSyncSystem.ShouldWarnMissingAircraft(firstMissing + Grace, firstMissing, 0f));
        }

        [Test]
        public void ThrottlesRepeatWarnings()
        {
            const float firstMissing = 100f;
            float firstWarn = firstMissing + Grace;

            // Shortly after the first warning: quiet.
            Assert.IsFalse(RadarSyncSystem.ShouldWarnMissingAircraft(
                firstWarn + 1f, firstMissing, firstWarn));
            Assert.IsFalse(RadarSyncSystem.ShouldWarnMissingAircraft(
                firstWarn + Repeat - 0.1f, firstMissing, firstWarn));

            // Once the long throttle elapses: warn again.
            Assert.IsTrue(RadarSyncSystem.ShouldWarnMissingAircraft(
                firstWarn + Repeat, firstMissing, firstWarn));
        }

        [Test]
        public void ZeroLastWarnTimeMeansNeverWarned()
        {
            const float firstMissing = 0f;
            // Peer went missing at t=0 (LastWarnTime default 0 must not be read
            // as "warned at t=0"): the first post-grace attempt still warns.
            Assert.IsTrue(RadarSyncSystem.ShouldWarnMissingAircraft(Grace, firstMissing, 0f));
        }
    }

    /// <summary>
    /// Tests the pure gate behind the FindLocalRadar "fallback ActiveRadars scan"
    /// warning. Brief fallback windows (spawn ordering / scene transitions) stay
    /// quiet during the grace period; a persistent fallback warns once, then
    /// repeats only at the long throttle interval. The gate resets whenever the
    /// aircraft's own radar is resolved again (firstTime returns to 0 in the
    /// caller, restarting the grace period for the next stretch).
    /// </summary>
    [TestFixture]
    public class RadarSyncFallbackWarnGateTests
    {
        private const float Grace = RadarSyncSystem.FallbackRadarWarnGraceSeconds;
        private const float Repeat = RadarSyncSystem.FallbackRadarWarnRepeatSeconds;

        private static bool Gate(float now, float first, float lastWarn)
            => RadarSyncSystem.ShouldWarnAfterGrace(now, first, lastWarn, Grace, Repeat);

        [Test]
        public void StaysQuietDuringGracePeriod()
        {
            const float first = 200f;
            Assert.IsFalse(Gate(first, first, 0f));
            Assert.IsFalse(Gate(first + Grace - 0.1f, first, 0f));
        }

        [Test]
        public void WarnsOnceAfterGraceElapses()
        {
            const float first = 200f;
            Assert.IsTrue(Gate(first + Grace, first, 0f));
        }

        [Test]
        public void ThrottlesRepeatWarnings()
        {
            const float first = 200f;
            float firstWarn = first + Grace;

            // A 10 Hz scan tick shortly after the first warning: quiet.
            Assert.IsFalse(Gate(firstWarn + 0.1f, first, firstWarn));
            Assert.IsFalse(Gate(firstWarn + Repeat - 0.1f, first, firstWarn));

            // Once the long throttle elapses: warn again.
            Assert.IsTrue(Gate(firstWarn + Repeat, first, firstWarn));
        }

        [Test]
        public void ZeroLastWarnTimeMeansNeverWarned()
        {
            // Fallback started at t=0: the first post-grace attempt still warns.
            Assert.IsTrue(Gate(Grace, 0f, 0f));
        }

        [Test]
        public void MissingAircraftGateDelegatesToGenericGate()
        {
            const float first = 300f;
            float grace = RadarSyncSystem.NoAircraftWarnGraceSeconds;
            float repeat = RadarSyncSystem.NoAircraftWarnRepeatSeconds;

            Assert.AreEqual(
                RadarSyncSystem.ShouldWarnMissingAircraft(first + grace, first, 0f),
                RadarSyncSystem.ShouldWarnAfterGrace(first + grace, first, 0f, grace, repeat));
            Assert.AreEqual(
                RadarSyncSystem.ShouldWarnMissingAircraft(first + grace + 1f, first, first + grace),
                RadarSyncSystem.ShouldWarnAfterGrace(first + grace + 1f, first, first + grace, grace, repeat));
        }
    }
}
