using NUnit.Framework;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Tests
{
    /// <summary>
    /// Pure truth-table tests for the deferred native-destruction classifier.
    /// The one-frame Unity defer itself (DeathEventCoordinator) can't run
    /// headless; these tests pin down every post-defer decision instead.
    /// </summary>
    [TestFixture]
    public class DeathClassifierTests
    {
        [Test]
        public void Ejection_WinsOverEverything()
        {
            // EjectPilots() raises OnAircraftDestroyed before the flag is set;
            // after the defer the flag decides — regardless of hull state or
            // which event path triggered the classification.
            Assert.AreEqual(AircraftLossKind.Ejection,
                DeathClassifier.Classify(pilotsEjected: true, aircraftAlive: true, hullDestroyed: false, finalDestroyEvent: false));
            Assert.AreEqual(AircraftLossKind.Ejection,
                DeathClassifier.Classify(pilotsEjected: true, aircraftAlive: true, hullDestroyed: true, finalDestroyEvent: false));
            Assert.AreEqual(AircraftLossKind.Ejection,
                DeathClassifier.Classify(pilotsEjected: true, aircraftAlive: true, hullDestroyed: false, finalDestroyEvent: true));
            Assert.AreEqual(AircraftLossKind.Ejection,
                DeathClassifier.Classify(pilotsEjected: true, aircraftAlive: true, hullDestroyed: true, finalDestroyEvent: true));
        }

        [Test]
        public void CriticalBurn_IsUndetermined_NoPrematureDeathReport()
        {
            // Aircraft still exists with an intact hull: the pilot may still
            // eject, so nothing is reported yet.
            Assert.AreEqual(AircraftLossKind.Undetermined,
                DeathClassifier.Classify(pilotsEjected: false, aircraftAlive: true, hullDestroyed: false, finalDestroyEvent: false));
        }

        [Test]
        public void FinalDestroyEvent_WithoutEjection_IsPilotDeath()
        {
            // Damageable.OnAnythingDestroyed for the hull is unambiguous.
            Assert.AreEqual(AircraftLossKind.PilotDeath,
                DeathClassifier.Classify(pilotsEjected: false, aircraftAlive: true, hullDestroyed: true, finalDestroyEvent: true));
            Assert.AreEqual(AircraftLossKind.PilotDeath,
                DeathClassifier.Classify(pilotsEjected: false, aircraftAlive: false, hullDestroyed: true, finalDestroyEvent: true));
        }

        [Test]
        public void AircraftGoneAfterDefer_WithoutEjection_IsPilotDeath()
        {
            // FinalDestroyAircraft destroyed the GameObject within the same
            // frame (instant kill, no critical phase) — the pilot went down.
            Assert.AreEqual(AircraftLossKind.PilotDeath,
                DeathClassifier.Classify(pilotsEjected: false, aircraftAlive: false, hullDestroyed: true, finalDestroyEvent: false));
        }

        [Test]
        public void HullDestroyedOnCriticalPath_WithoutEjection_IsPilotDeath()
        {
            // The critical event's deferred check found the hull already dead.
            Assert.AreEqual(AircraftLossKind.PilotDeath,
                DeathClassifier.Classify(pilotsEjected: false, aircraftAlive: true, hullDestroyed: true, finalDestroyEvent: false));
        }

        [Test]
        public void EjectionReason_RoundTripsThroughReasonString()
        {
            Assert.IsTrue(DeathReportPacket.IsEjectionReason(DeathReportPacket.ReasonEjected));
            Assert.IsTrue(DeathReportPacket.IsEjectionReason("Ejected"));
            Assert.IsFalse(DeathReportPacket.IsEjectionReason("killed"));
            Assert.IsFalse(DeathReportPacket.IsEjectionReason("terrain/self"));
            Assert.IsFalse(DeathReportPacket.IsEjectionReason("friendly-fire"));
            Assert.IsFalse(DeathReportPacket.IsEjectionReason(null));
            Assert.IsFalse(DeathReportPacket.IsEjectionReason(""));
        }
    }
}
