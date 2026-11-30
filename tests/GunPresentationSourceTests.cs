using System;
using System.Linq;
using Falcon.Weapons;
using NUnit.Framework;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Tests
{
    public class GunPresentationSourceTests
    {
        private static readonly WorldScope Scope = new WorldScope(51, 4);

        private static WorldRecord Record(WorldObjectKind kind, ulong id, ulong owner = 1, uint life = 7,
            WorldScope? scope = null) => new WorldRecord(scope ?? Scope, id, 1, kind, owner, life, "test", Array.Empty<byte>());

        private static WorldMotionState Shot(int gun = 0, int barrel = 1) => new WorldMotionState {
            Source = 41, GunIndex = gun, BarrelIndex = barrel, Lifetime = 30, Request = 909, Epoch = 3 };

        [TestCase((int)WorldObjectKind.Vehicle, 2)]
        [TestCase((int)WorldObjectKind.CampaignAircraft, 0)]
        public void CampaignShot_PresentsItsWorldSourceAndGunWhileHostPlayerIsIdle(int kindValue, int gunIndex)
        {
            var h = new GunPresentationTests.Harness();
            var hostPlayerGun = h.Gun(2);
            var emittingGun = h.Gun(2);
            var source = Record((WorldObjectKind)kindValue, 41); // Host owns publication of both player and campaign actors.
            WorldRecord resolved = null;
            int resolvedIndex = -1;
            h.Presentation.PlaySource(Record(WorldObjectKind.Bullet, 99), Shot(gunIndex), 2,
                id => id == source.Id ? source : null,
                (actor, index) => { resolved = actor; resolvedIndex = index; return emittingGun; }, 10);
            h.Presentation.Update(10.21f);

            Assert.AreSame(source, resolved);
            Assert.AreEqual(gunIndex, resolvedIndex);
            Assert.AreEqual(0, h.Barrels[hostPlayerGun.Barrels[0]].Muzzles + h.Barrels[hostPlayerGun.Barrels[0]].Starts);
            Assert.AreEqual(0, h.Barrels[emittingGun.Barrels[0]].Muzzles);
            Assert.AreEqual(1, h.Barrels[emittingGun.Barrels[1]].Muzzles);
            Assert.AreEqual(1, h.Barrels[emittingGun.Barrels[0]].Starts);
            Assert.AreEqual(1, h.Barrels[emittingGun.Barrels[0]].Stops);
            Assert.AreEqual(0, h.Barrels[emittingGun.Barrels[1]].Starts + h.Barrels[emittingGun.Barrels[1]].Stops);
            Assert.IsEmpty(h.Reports);
        }

        [Test]
        public void CampaignSource_DoesNotDependOnAPublishingPlayersAircraftOrLocalOwnership()
        {
            var h = new GunPresentationTests.Harness();
            var turretGun = h.Gun(2);
            var source = Record(WorldObjectKind.Vehicle, 41, owner: 2);
            h.Presentation.PlaySource(Record(WorldObjectKind.Bullet, 99, owner: 2), Shot(3), 2,
                id => source, (actor, index) => index == 3 ? turretGun : null, 10);
            h.Presentation.Reset();
            Assert.AreEqual(1, h.Barrels[turretGun.Barrels[1]].Muzzles);
            Assert.AreEqual(1, h.Barrels[turretGun.Barrels[0]].Stops);
            Assert.IsEmpty(h.Reports);
        }

        [Test]
        public void LocalPlayerSource_DoesNotReplayAlreadyPredictedMuzzleAndSound()
        {
            var h = new GunPresentationTests.Harness();
            var localGun = h.Gun(2);
            int resolutions = 0;
            var source = Record(WorldObjectKind.Aircraft, 41, owner: 2);
            h.Presentation.PlaySource(Record(WorldObjectKind.Bullet, 99), Shot(), 2,
                id => source, (actor, index) => { resolutions++; return localGun; }, 10);
            Assert.AreEqual(0, resolutions);
            Assert.AreEqual(0, h.Barrels[localGun.Barrels[1]].Muzzles);
            Assert.AreEqual(0, h.Barrels[localGun.Barrels[0]].Starts);
        }

        [Test]
        public void SequentialShots_AnimateTheirNamedBarrelsAndShareOnlyPrimaryLoopAudio()
        {
            var h = new GunPresentationTests.Harness();
            var gun = h.Gun(2);
            h.Presentation.Play(gun, 1, 10);
            h.Presentation.Play(gun, 0, 10.1f);
            h.Presentation.Update(10.31f);
            Assert.AreEqual(1, h.Barrels[gun.Barrels[0]].Muzzles);
            Assert.AreEqual(1, h.Barrels[gun.Barrels[1]].Muzzles);
            Assert.AreEqual(2, h.Barrels[gun.Barrels[0]].Starts);
            Assert.AreEqual(1, h.Barrels[gun.Barrels[0]].Stops);
            Assert.AreEqual(0, h.Barrels[gun.Barrels[1]].Starts + h.Barrels[gun.Barrels[1]].Stops);
        }

        [Test]
        public void SimultaneousShots_AnimateEachBarrelOnceWithoutSecondaryLoopAudio()
        {
            var h = new GunPresentationTests.Harness();
            var gun = h.Gun(2);
            h.Presentation.Play(gun, 0, 10);
            h.Presentation.Play(gun, 1, 10);
            h.Presentation.Reset();
            Assert.AreEqual(1, h.Barrels[gun.Barrels[0]].Muzzles);
            Assert.AreEqual(1, h.Barrels[gun.Barrels[1]].Muzzles);
            Assert.AreEqual(2, h.Barrels[gun.Barrels[0]].Starts);
            Assert.AreEqual(1, h.Barrels[gun.Barrels[0]].Stops);
            Assert.AreEqual(0, h.Barrels[gun.Barrels[1]].Starts + h.Barrels[gun.Barrels[1]].Stops);
        }

        [Test]
        public void BrokenSecondaryMuzzle_DoesNotDisablePrimaryAudioOrAnotherBarrelsMuzzle()
        {
            var h = new GunPresentationTests.Harness();
            var gun = h.Gun(2);
            h.Barrels[gun.Barrels[1]].FailMuzzle = true;
            h.Presentation.Play(gun, 1, 10);
            h.Presentation.Play(gun, 1, 10.05f);
            h.Presentation.Play(gun, 0, 10.1f);
            h.Presentation.Update(10.31f);
            Assert.AreEqual(1, h.Barrels[gun.Barrels[1]].Muzzles);
            Assert.AreEqual(1, h.Barrels[gun.Barrels[0]].Muzzles);
            Assert.AreEqual(3, h.Barrels[gun.Barrels[0]].Starts);
            Assert.AreEqual(1, h.Barrels[gun.Barrels[0]].Stops);
            Assert.AreEqual(0, h.Barrels[gun.Barrels[1]].Starts + h.Barrels[gun.Barrels[1]].Stops);
            CollectionAssert.AreEqual(new[] { "muzzle" }, h.Reports);
        }

        [TestCase("missing")]
        [TestCase("scope")]
        [TestCase("life")]
        [TestCase("identity")]
        [TestCase("kind")]
        public void MissingOrStaleWorldSource_NeverFallsBackToThePublishingPlayersGun(string fault)
        {
            var h = new GunPresentationTests.Harness();
            int resolutions = 0;
            WorldRecord source = fault == "missing" ? null : Record(
                fault == "kind" ? WorldObjectKind.Munition : WorldObjectKind.Vehicle,
                fault == "identity" ? 42ul : 41ul,
                life: fault == "life" ? 8u : 7u,
                scope: fault == "scope" ? new WorldScope(51, 5) : Scope);
            h.Presentation.PlaySource(Record(WorldObjectKind.Bullet, 99), Shot(), 2,
                id => source, (actor, index) => { resolutions++; return h.Gun(); }, 10);
            Assert.AreEqual(0, resolutions);
            Assert.AreEqual(0, h.Presentation.PlayingCount);
            Assert.IsEmpty(h.Reports);
        }

        [TestCase(-1)]
        [TestCase(2)]
        public void UnknownOrUnavailableBarrel_DoesNotGuessPrimaryMuzzle(int index)
        {
            var h = new GunPresentationTests.Harness();
            var gun = h.Gun(2);
            h.Presentation.Play(gun, index, 10);
            Assert.AreEqual(0, h.Barrels[gun.Barrels[0]].Muzzles + h.Barrels[gun.Barrels[1]].Muzzles);
            Assert.AreEqual(0, h.Barrels[gun.Barrels[0]].Starts);
        }

        [Test]
        public void MissingNativeSourceGun_IsSkippedWithoutFallingBackOrFailingTheBullet()
        {
            var h = new GunPresentationTests.Harness();
            Assert.DoesNotThrow(() => h.Presentation.PlaySource(Record(WorldObjectKind.Bullet, 99), Shot(), 2,
                id => Record(WorldObjectKind.Vehicle, 41), (actor, index) => null, 10));
            Assert.AreEqual(0, h.Presentation.PlayingCount);
            Assert.IsEmpty(h.Reports);
        }

        [Test]
        public void ThrowingNativeSourceLookup_IsContainedWithBoundedDiagnostics()
        {
            var h = new GunPresentationTests.Harness();
            for (int i = 0; i < 100; i++)
                Assert.DoesNotThrow(() => h.Presentation.PlaySource(Record(WorldObjectKind.Bullet, 99), Shot(), 2,
                    id => Record(WorldObjectKind.Vehicle, 41),
                    (actor, index) => throw new InvalidOperationException("removed native source"), 10));
            Assert.AreEqual(0, h.Presentation.PlayingCount);
            CollectionAssert.AreEqual(new[] { "source lookup" }, h.Reports);
        }

        [Test]
        public void NativeFiringContext_TracksSimultaneousBarrelsEvenAtCoincidentMuzzles()
        {
            var gun = new GunPresentationTests.Harness().Gun(2);
            // Both uninitialized native barrels have identical/null pose data.
            // The native loop order still identifies the actual barrel exactly.
            var previous = GunFiringContext.Begin(gun, 0, false);
            try
            {
                Assert.AreEqual(0, GunFiringContext.Take(gun));
                Assert.AreEqual(1, GunFiringContext.Take(gun));
                Assert.AreEqual(-1, GunFiringContext.Take(gun));
            }
            finally { GunFiringContext.End(previous); }
            Assert.AreEqual(-1, GunFiringContext.Take(gun));
        }

        [Test]
        public void NativeFiringContext_UsesSequentialActiveBarrelAndRestoresNestedCalls()
        {
            var h = new GunPresentationTests.Harness();
            var outer = h.Gun(3);
            var nested = h.Gun(3);
            var previous = GunFiringContext.Begin(outer, 0, false);
            try
            {
                Assert.AreEqual(0, GunFiringContext.Take(outer));
                var parent = GunFiringContext.Begin(nested, 2, true);
                try
                {
                    Assert.AreEqual(-1, GunFiringContext.Take(outer));
                    Assert.AreEqual(2, GunFiringContext.Take(nested));
                    Assert.AreEqual(-1, GunFiringContext.Take(nested));
                }
                finally { GunFiringContext.End(parent); }
                Assert.AreEqual(1, GunFiringContext.Take(outer));
            }
            finally { GunFiringContext.End(previous); }
            Assert.AreEqual(-1, GunFiringContext.Take(outer));
        }

        [TestCase(-1, -1)]
        [TestCase(0, 0)]
        [TestCase(2, 3)]
        [TestCase(65535, 65535)]
        public void GunAndBarrelIndices_RoundTripWithoutChangingShotAuthority(int gun, int barrel)
        {
            var shot = Shot(gun, barrel);
            shot.Target = 72; shot.Event = 4; shot.Effect = "impact";
            var decoded = WorldMotionState.Deserialize(shot.Serialize());
            Assert.IsNotNull(decoded);
            Assert.AreEqual(gun, decoded.GunIndex);
            Assert.AreEqual(barrel, decoded.BarrelIndex);
            Assert.AreEqual(41ul, decoded.Source);
            Assert.AreEqual(72ul, decoded.Target);
            Assert.AreEqual(909u, decoded.Request);
            Assert.AreEqual(3u, decoded.Epoch);
            Assert.AreEqual(4u, decoded.Event);
            Assert.AreEqual("impact", decoded.Effect);
        }

        [TestCase(-2, 0)]
        [TestCase(65536, 0)]
        [TestCase(0, -2)]
        [TestCase(0, 65536)]
        public void GunAndBarrelIndices_RejectOutOfBoundsWireValues(int gun, int barrel)
        {
            Assert.IsNull(WorldMotionState.Deserialize(Shot(gun, barrel).Serialize()));
        }

        [Test]
        public void GunAndBarrelWireFields_RejectEveryTruncationAndTrailingData()
        {
            byte[] bytes = Shot(2, 3).Serialize();
            for (int length = 0; length < bytes.Length; length++)
                Assert.IsNull(WorldMotionState.Deserialize(bytes.Take(length).ToArray()), "Truncated at byte " + length);
            Assert.IsNull(WorldMotionState.Deserialize(bytes.Concat(new byte[] { 0 }).ToArray()));
        }
    }
}
