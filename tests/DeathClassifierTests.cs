using NUnit.Framework;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;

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

        [Test]
        public void CriticalBurnFireTick_PreservesRealKillerWeaponName()
        {
            // Missile or gun puts jet into critical burn, then 3s later native
            // DamageEffectsByHP finishes the hull with Weapon="Fire".
            Assert.AreEqual("AIM-9M-8", NativeWorldReplication.ResolveTrackedWeapon(
                previousAttacker: 2, previousWeapon: "AIM-9M-8", secondsSincePreviousHit: 3.2,
                newAttacker: 2, newWeapon: "Fire"));
            Assert.AreEqual("M61A1C", NativeWorldReplication.ResolveTrackedWeapon(
                previousAttacker: 1, previousWeapon: "M61A1C", secondsSincePreviousHit: 3.8,
                newAttacker: 0, newWeapon: "Fire"));
            // A real newer weapon from the same or different attacker still updates normally.
            Assert.AreEqual("AIM-120C", NativeWorldReplication.ResolveTrackedWeapon(
                previousAttacker: 2, previousWeapon: "M61A1C", secondsSincePreviousHit: 1.5,
                newAttacker: 2, newWeapon: "AIM-120C"));
            Assert.AreEqual("AIM-9L", NativeWorldReplication.ResolveTrackedWeapon(
                previousAttacker: 2, previousWeapon: "M61A1C", secondsSincePreviousHit: 1.5,
                newAttacker: 3, newWeapon: "AIM-9L"));
            // After the 8s attribution window expires, Fire is no longer attributed to the old hit.
            Assert.AreEqual("Fire", NativeWorldReplication.ResolveTrackedWeapon(
                previousAttacker: 2, previousWeapon: "AIM-9M-8", secondsSincePreviousHit: 9.5,
                newAttacker: 2, newWeapon: "Fire"));
            // Different attacker's Fire tick does not steal the prior attacker's weapon.
            Assert.AreEqual("Fire", NativeWorldReplication.ResolveTrackedWeapon(
                previousAttacker: 2, previousWeapon: "AIM-9M-8", secondsSincePreviousHit: 2.0,
                newAttacker: 3, newWeapon: "Fire"));
        }
    }
}
