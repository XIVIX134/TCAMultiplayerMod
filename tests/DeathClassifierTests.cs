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

        [Test]
        public void SpawnManager_NeverEndsLifePrematurelyOnCriticalBurn_AndRespectsCanonicalLossAuthority()
        {
            Assert.IsFalse(SpawnManager.ShouldCompleteLocalLossDirectly(AircraftLossKind.Undetermined, useCanonicalLossConfirmation: false));
            Assert.IsFalse(SpawnManager.ShouldCompleteLocalLossDirectly(AircraftLossKind.Undetermined, useCanonicalLossConfirmation: true));
            Assert.IsFalse(SpawnManager.ShouldCompleteLocalLossDirectly(AircraftLossKind.Ejection, useCanonicalLossConfirmation: true));
            Assert.IsFalse(SpawnManager.ShouldCompleteLocalLossDirectly(AircraftLossKind.PilotDeath, useCanonicalLossConfirmation: true));
            Assert.IsTrue(SpawnManager.ShouldCompleteLocalLossDirectly(AircraftLossKind.Ejection, useCanonicalLossConfirmation: false));
            Assert.IsTrue(SpawnManager.ShouldCompleteLocalLossDirectly(AircraftLossKind.PilotDeath, useCanonicalLossConfirmation: false));
        }

        [Test]
        public void AiKillReason_RoundTripsAndStaysDistinctFromEjectionAndTerrain()
        {
            string encoded = DeathReportPacket.EncodeAiKillReason("SA9");
            Assert.AreEqual("ai:SA9", encoded);
            Assert.IsTrue(DeathReportPacket.TryDecodeAiKillReason(encoded, out string decoded));
            Assert.AreEqual("SA9", decoded);
            Assert.IsFalse(DeathReportPacket.IsEjectionReason(encoded));

            string fallback = DeathReportPacket.EncodeAiKillReason("   ");
            Assert.IsTrue(DeathReportPacket.TryDecodeAiKillReason(fallback, out string decodedFallback));
            Assert.AreEqual("Enemy", decodedFallback);

            Assert.IsFalse(DeathReportPacket.TryDecodeAiKillReason("terrain/self", out _));
            Assert.IsFalse(DeathReportPacket.TryDecodeAiKillReason("killed", out _));
            Assert.IsFalse(DeathReportPacket.TryDecodeAiKillReason(null, out _));
        }

        [Test]
        public void PlayerDeathAttribution_AiCriticalBurnAndGroundImpact_CreditsAiNotSelfCrash()
        {
            // Live session life=2: ZSU57 S-68 starts critical burn, 15s later Fire finishes the hull.
            NativeWorldReplication.ResolvePlayerDeathAttribution(
                victimPeer: 1, rawDirectAttackerPeer: 0, directAttackerIsValidPlayer: false,
                sourceWeapon: "Fire", sourceIsWeapon: false, sourceAiName: "ZSU57",
                lastPlayerAttacker: 0, lastPlayerIsValid: false, lastPlayerWeapon: null, sinceLastPlayerHit: double.PositiveInfinity,
                hasAiHit: true, lastAiAttackerName: "ZSU57", lastAiWeapon: "S-68", sinceLastAiHit: 15.0,
                wasCriticallyDamaged: true,
                out ulong killer1, out string weapon1, out string reason1);
            Assert.AreEqual(0UL, killer1);
            Assert.AreEqual("S-68", weapon1);
            Assert.AreEqual("ai:ZSU57", reason1);

            // Live session life=3: SA9 9M31 starts critical burn, 15s later burning jet impacts ground (Source=null, Weapon=World).
            NativeWorldReplication.ResolvePlayerDeathAttribution(
                victimPeer: 1, rawDirectAttackerPeer: 0, directAttackerIsValidPlayer: false,
                sourceWeapon: "World", sourceIsWeapon: false, sourceAiName: null,
                lastPlayerAttacker: 0, lastPlayerIsValid: false, lastPlayerWeapon: null, sinceLastPlayerHit: double.PositiveInfinity,
                hasAiHit: true, lastAiAttackerName: "SA9", lastAiWeapon: "9M31", sinceLastAiHit: 15.0,
                wasCriticallyDamaged: true,
                out ulong killer2, out string weapon2, out string reason2);
            Assert.AreEqual(0UL, killer2);
            Assert.AreEqual("9M31", weapon2);
            Assert.AreEqual("ai:SA9", reason2);

            // Live session life=4: direct unhit terrain crash stays terrain/self.
            NativeWorldReplication.ResolvePlayerDeathAttribution(
                victimPeer: 1, rawDirectAttackerPeer: 0, directAttackerIsValidPlayer: false,
                sourceWeapon: "World", sourceIsWeapon: false, sourceAiName: null,
                lastPlayerAttacker: 0, lastPlayerIsValid: false, lastPlayerWeapon: null, sinceLastPlayerHit: double.PositiveInfinity,
                hasAiHit: false, lastAiAttackerName: null, lastAiWeapon: null, sinceLastAiHit: double.PositiveInfinity,
                wasCriticallyDamaged: false,
                out ulong killer3, out string weapon3, out string reason3);
            Assert.AreEqual(0UL, killer3);
            Assert.AreEqual("World", weapon3);
            Assert.AreEqual("terrain/self", reason3);

            // Self-bomb splash must remain terrain/self, never misattributed as an AI kill.
            NativeWorldReplication.ResolvePlayerDeathAttribution(
                victimPeer: 1, rawDirectAttackerPeer: 1, directAttackerIsValidPlayer: true,
                sourceWeapon: "Mk82", sourceIsWeapon: true, sourceAiName: null,
                lastPlayerAttacker: 0, lastPlayerIsValid: false, lastPlayerWeapon: null, sinceLastPlayerHit: double.PositiveInfinity,
                hasAiHit: false, lastAiAttackerName: null, lastAiWeapon: null, sinceLastAiHit: double.PositiveInfinity,
                wasCriticallyDamaged: false,
                out ulong killer4, out string weapon4, out string reason4);
            Assert.AreEqual(0UL, killer4);
            Assert.AreEqual("Mk82", weapon4);
            Assert.AreEqual("terrain/self", reason4);

            // Non-critical grazing AI hit 15s ago followed by pilot flying into mountain stays terrain/self.
            NativeWorldReplication.ResolvePlayerDeathAttribution(
                victimPeer: 1, rawDirectAttackerPeer: 0, directAttackerIsValidPlayer: false,
                sourceWeapon: "World", sourceIsWeapon: false, sourceAiName: null,
                lastPlayerAttacker: 0, lastPlayerIsValid: false, lastPlayerWeapon: null, sinceLastPlayerHit: double.PositiveInfinity,
                hasAiHit: true, lastAiAttackerName: "SA9", lastAiWeapon: "9M31", sinceLastAiHit: 15.0,
                wasCriticallyDamaged: false,
                out ulong killer5, out string weapon5, out string reason5);
            Assert.AreEqual(0UL, killer5);
            Assert.AreEqual("World", weapon5);
            Assert.AreEqual("terrain/self", reason5);

            // PvP critical burn > 8s followed by ground impact still credits the human attacker, not self-crash.
            NativeWorldReplication.ResolvePlayerDeathAttribution(
                victimPeer: 1, rawDirectAttackerPeer: 0, directAttackerIsValidPlayer: false,
                sourceWeapon: "World", sourceIsWeapon: false, sourceAiName: null,
                lastPlayerAttacker: 2, lastPlayerIsValid: true, lastPlayerWeapon: "AIM-9M-8", sinceLastPlayerHit: 14.0,
                hasAiHit: false, lastAiAttackerName: null, lastAiWeapon: null, sinceLastAiHit: double.PositiveInfinity,
                wasCriticallyDamaged: true,
                out ulong killer6, out string weapon6, out string reason6);
            Assert.AreEqual(2UL, killer6);
            Assert.AreEqual("AIM-9M-8", weapon6);
            Assert.AreEqual("killed", reason6);
        }
    }
}
