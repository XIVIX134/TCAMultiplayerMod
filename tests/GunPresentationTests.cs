using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using Falcon.Weapons;
using NUnit.Framework;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Tests
{
    public class GunPresentationTests
    {
        internal sealed class Effects
        {
            internal bool Alive = true;
            internal bool FailMuzzle, FailStart, FailStop, FailAvailability;
            internal int Muzzles, Starts, Stops, AvailabilityChecks;
        }

        internal sealed class Harness
        {
            internal readonly Dictionary<Barrel2, Effects> Barrels = new Dictionary<Barrel2, Effects>();
            internal readonly HashSet<Gun2> RemovedOwners = new HashSet<Gun2>();
            internal readonly List<string> Reports = new List<string>();
            internal readonly GunPresentation Presentation;
            internal bool FailReporting;
            internal Action OnStop;

            internal Harness()
            {
                Presentation = new GunPresentation(
                    (gun, barrel) =>
                    {
                        var effects = Barrels[barrel];
                        effects.AvailabilityChecks++;
                        if (effects.FailAvailability) throw new InvalidOperationException("destroyed presentation dependency");
                        return effects.Alive && !RemovedOwners.Contains(gun);
                    },
                    (gun, barrel) =>
                    {
                        var effects = Barrels[barrel];
                        effects.Muzzles++;
                        if (effects.FailMuzzle) throw new NullReferenceException("missing shell/muzzle/one-shot sound");
                    },
                    barrel =>
                    {
                        var effects = Barrels[barrel];
                        effects.Starts++;
                        if (effects.FailStart) throw new NullReferenceException("missing sound at start");
                    },
                    barrel =>
                    {
                        OnStop?.Invoke();
                        var effects = Barrels[barrel];
                        effects.Stops++;
                        if (effects.FailStop) throw new NullReferenceException("missing sound at stop");
                    },
                    (operation, ex) =>
                    {
                        Reports.Add(operation);
                        if (FailReporting) throw new InvalidOperationException("logger unavailable");
                    });
            }

            internal Gun2 Gun(int barrelCount = 1)
            {
                // Gun2/Barrel2 are managed classes. Skip constructors that look up
                // game data/create Unity effects; injected callbacks model only
                // cosmetic failures, so these tests require no Unity runtime.
                var gun = (Gun2)FormatterServices.GetUninitializedObject(typeof(Gun2));
                gun.Barrels = new List<Barrel2>();
                for (int i = 0; i < barrelCount; i++) gun.Barrels.Add(Barrel());
                return gun;
            }

            internal Barrel2 Barrel()
            {
                var barrel = (Barrel2)FormatterServices.GetUninitializedObject(typeof(Barrel2));
                Barrels.Add(barrel, new Effects());
                return barrel;
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MultiBarrelGun_StopsOnlyThePrimarySoundOwner(bool reset)
        {
            var h = new Harness();
            var gun = h.Gun(2);
            var primary = h.Barrels[gun.Barrels[0]];
            var secondary = h.Barrels[gun.Barrels[1]];
            secondary.FailStart = secondary.FailStop = true; // Native secondary has looping=true, Sound=null.

            h.Presentation.Play(gun, 0, 10);
            if (reset) h.Presentation.Reset();
            else h.Presentation.Update(10.21f);

            Assert.AreEqual(1, primary.Muzzles);
            Assert.AreEqual(1, primary.Starts);
            Assert.AreEqual(1, primary.Stops);
            Assert.AreEqual(0, secondary.Muzzles + secondary.Starts + secondary.Stops);
            Assert.AreEqual(0, h.Presentation.PlayingCount);
            Assert.IsEmpty(h.Reports);
        }

        [Test]
        public void RepeatedShots_RefreshExpiryWithoutLosingTheirStop()
        {
            var h = new Harness();
            var gun = h.Gun();
            var effects = h.Barrels[gun.Barrels[0]];
            h.Presentation.Play(gun, 0, 10);
            h.Presentation.Play(gun, 0, 10.15f);
            h.Presentation.Update(10.21f);
            Assert.AreEqual(1, h.Presentation.PlayingCount);
            Assert.AreEqual(0, effects.Stops);
            h.Presentation.Update(10.36f);
            Assert.AreEqual(1, effects.Stops);
            Assert.AreEqual(0, h.Presentation.PlayingCount);
        }

        [Test]
        public void ThrowingStop_RemovesWorkBeforeCallingNativeAndDoesNotStarveOtherGuns()
        {
            var h = new Harness();
            var broken = h.Gun();
            var healthy = h.Gun();
            var effects = h.Barrels[broken.Barrels[0]];
            effects.FailStop = true;
            h.Presentation.Play(broken, 0, 10);
            h.Presentation.Play(healthy, 0, 10);
            h.OnStop = () => Assert.Less(h.Presentation.PlayingCount, 2);

            Assert.DoesNotThrow(() => h.Presentation.Update(10.21f));
            h.Presentation.Update(11);
            h.Presentation.Reset();
            for (int i = 0; i < 100; i++) h.Presentation.Play(broken, 0, 12 + i);
            h.Presentation.Update(200);

            Assert.AreEqual(1, effects.Starts, "Broken audio is not restarted by subsequent accepted shots.");
            Assert.AreEqual(1, effects.Stops, "Failed cleanup is not retried every frame or reset.");
            Assert.AreEqual(101, effects.Muzzles, "Healthy muzzle presentation remains usable.");
            Assert.AreEqual(1, h.Barrels[healthy.Barrels[0]].Stops);
            Assert.AreEqual(0, h.Presentation.PlayingCount);
            CollectionAssert.AreEqual(new[] { "audio stop" }, h.Reports);
        }

        [Test]
        public void ThrowingStart_GetsOneCleanupAttemptWithoutRetryOrLogFlood()
        {
            var h = new Harness();
            var gun = h.Gun();
            var effects = h.Barrels[gun.Barrels[0]];
            effects.FailStart = effects.FailStop = true;
            for (int i = 0; i < 100; i++)
                Assert.DoesNotThrow(() => h.Presentation.Play(gun, 0, i));
            h.Presentation.Update(200);
            h.Presentation.Reset();
            h.Presentation.Play(gun, 0, 201);

            Assert.AreEqual(1, effects.Starts);
            Assert.AreEqual(1, effects.Stops, "A partially started emitter gets one cleanup attempt.");
            Assert.AreEqual(101, effects.Muzzles);
            Assert.AreEqual(0, h.Presentation.PlayingCount);
            CollectionAssert.AreEqual(new[] { "audio start" }, h.Reports);
        }

        [Test]
        public void ThrowingMuzzle_DoesNotCancelAudioOrRepeatBrokenCosmetics()
        {
            var h = new Harness();
            var gun = h.Gun();
            var effects = h.Barrels[gun.Barrels[0]];
            effects.FailMuzzle = true;
            for (int i = 0; i < 100; i++)
                Assert.DoesNotThrow(() => h.Presentation.Play(gun, 0, 10 + i * .01f));
            h.Presentation.Update(12);

            Assert.AreEqual(1, effects.Muzzles);
            Assert.AreEqual(100, effects.Starts);
            Assert.AreEqual(1, effects.Stops);
            Assert.AreEqual(0, h.Presentation.PlayingCount);
            CollectionAssert.AreEqual(new[] { "muzzle" }, h.Reports);
        }

        [Test]
        public void Reset_ClearsAllWorkBeforeCleanupAndContinuesPastOneBrokenGun()
        {
            var h = new Harness();
            var broken = h.Gun(2);
            var healthy = h.Gun();
            h.Barrels[broken.Barrels[0]].FailStop = true;
            h.Presentation.Play(broken, 0, 10);
            h.Presentation.Play(healthy, 0, 10);
            h.OnStop = () => Assert.AreEqual(0, h.Presentation.PlayingCount);

            Assert.DoesNotThrow(() => h.Presentation.Reset());
            h.Presentation.Reset();
            Assert.AreEqual(1, h.Barrels[broken.Barrels[0]].Stops);
            Assert.AreEqual(0, h.Barrels[broken.Barrels[1]].Stops);
            Assert.AreEqual(1, h.Barrels[healthy.Barrels[0]].Stops);
            Assert.AreEqual(0, h.Presentation.PlayingCount);
        }

        [TestCase("empty")]
        [TestCase("null")]
        [TestCase("destroyed")]
        [TestCase("owner removed")]
        public void RemovedNativeObjects_AreRetiredBeforeExpiryWithoutLookingUpALostBarrel(string removal)
        {
            var h = new Harness();
            var gun = h.Gun();
            var effects = h.Barrels[gun.Barrels[0]];
            h.Presentation.Play(gun, 0, 10);
            if (removal == "empty") gun.Barrels.Clear();
            if (removal == "null") gun.Barrels = null;
            if (removal == "destroyed") effects.Alive = false;
            if (removal == "owner removed") h.RemovedOwners.Add(gun);

            h.Presentation.Update(10.01f);
            h.Presentation.Play(gun, 0, 10.02f);
            h.Presentation.Reset();
            Assert.AreEqual(1, effects.Muzzles);
            Assert.AreEqual(1, effects.Starts);
            Assert.AreEqual(1, effects.Stops, "Cleanup uses the captured sound owner even when Gun2.CleanUp cleared Barrels.");
            Assert.AreEqual(0, h.Presentation.PlayingCount);
            Assert.IsEmpty(h.Reports);
        }

        [Test]
        public void ReplacedPrimary_StopsOldSoundAndAllowsNewNativeBarrelAfterAFault()
        {
            var h = new Harness();
            var gun = h.Gun(2);
            var old = h.Barrels[gun.Barrels[0]];
            h.Presentation.Play(gun, 0, 10);
            old.FailStop = true;
            var replacement = h.Barrel();
            gun.Barrels[0] = replacement;
            h.Presentation.Play(gun, 0, 10.01f);
            h.Presentation.Update(10.22f);

            Assert.AreEqual(1, old.Stops);
            Assert.AreEqual(1, h.Barrels[replacement].Muzzles);
            Assert.AreEqual(1, h.Barrels[replacement].Starts);
            Assert.AreEqual(1, h.Barrels[replacement].Stops);
            Assert.AreEqual(0, h.Barrels[gun.Barrels[1]].Stops);
            Assert.AreEqual(0, h.Presentation.PlayingCount);
        }

        [Test]
        public void ThrowingAvailability_IsQuarantinedAndDoesNotPreventCleanup()
        {
            var h = new Harness();
            var gun = h.Gun();
            var effects = h.Barrels[gun.Barrels[0]];
            h.Presentation.Play(gun, 0, 10);
            int previousChecks = effects.AvailabilityChecks;
            effects.FailAvailability = true;
            Assert.DoesNotThrow(() => h.Presentation.Update(10.01f));
            for (int i = 0; i < 100; i++) h.Presentation.Play(gun, 0, 11 + i);

            Assert.AreEqual(previousChecks + 1, effects.AvailabilityChecks);
            Assert.AreEqual(1, effects.Stops);
            Assert.AreEqual(0, h.Presentation.PlayingCount);
            CollectionAssert.AreEqual(new[] { "availability" }, h.Reports);
        }

        [Test]
        public void BrokenDiagnosticCallback_DoesNotEscapeOrRepeat()
        {
            var h = new Harness { FailReporting = true };
            var gun = h.Gun();
            var effects = h.Barrels[gun.Barrels[0]];
            effects.FailMuzzle = effects.FailStart = effects.FailStop = true;

            for (int i = 0; i < 100; i++)
                Assert.DoesNotThrow(() => h.Presentation.Play(gun, 0, i));
            Assert.DoesNotThrow(() => h.Presentation.Reset());
            Assert.AreEqual(1, h.Reports.Count);
            Assert.AreEqual(1, effects.Muzzles);
            Assert.AreEqual(1, effects.Starts);
            Assert.AreEqual(1, effects.Stops);
        }

        [Test]
        public void MissingGunOrPrimary_DoesNotStartCosmetics()
        {
            var h = new Harness();
            h.Presentation.Play(null, 0, 10);
            h.Presentation.Play(h.Gun(0), 0, 10);
            var gun = h.Gun();
            gun.Barrels[0] = null;
            h.Presentation.Play(gun, 0, 10);
            h.Presentation.Update(11);
            h.Presentation.Reset();
            Assert.AreEqual(0, h.Presentation.PlayingCount);
            Assert.IsEmpty(h.Reports);
        }
    }
}
