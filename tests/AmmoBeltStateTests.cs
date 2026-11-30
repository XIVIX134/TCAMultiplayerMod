using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using Falcon.Stores;
using Falcon.Weapons;
using NUnit.Framework;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Tests
{
    public class AmmoBeltStateTests
    {
        // Real native managed AmmoBelt/Gun2 methods, with managed data only. No
        // Unity constructors, game process, personal files, or content installation.
        private static BulletData Bullet(string name, int damage, int penetration)
        {
            var bullet = (BulletData)FormatterServices.GetUninitializedObject(typeof(BulletData));
            bullet.Name = name; bullet.ImpactDamage = damage; bullet.ImpactPenetration = penetration;
            bullet.TimeToLive = 5;
            return bullet;
        }

        private sealed class Belts
        {
            internal readonly BulletData He = Bullet("HE", 70, 3), Ap = Bullet("AP", 20, 90), Tracer = Bullet("AP-T", 19, 89);
            internal readonly Dictionary<string, List<AmmoBeltSelection>> Catalogue = new Dictionary<string, List<AmmoBeltSelection>> {
                ["AV8B"] = new List<AmmoBeltSelection> {
                    new AmmoBeltSelection { Name = "Default", Ammo = new List<string> { "HE" } },
                    new AmmoBeltSelection { Name = "Anti-Armor", Ammo = new List<string> { "AP" } },
                    new AmmoBeltSelection { Name = "Mixed", Ammo = new List<string> { "AP", "HE", "AP", "AP-T" } },
                    new AmmoBeltSelection { Name = "PartlyMissing", Ammo = new List<string> { "AP", "missing", "HE" } },
                    new AmmoBeltSelection { Name = "Empty", Ammo = new List<string>() } },
                ["OtherAircraft"] = new List<AmmoBeltSelection> {
                    new AmmoBeltSelection { Name = "OtherOnly", Ammo = new List<string> { "AP" } } } };
            internal bool Create(string aircraft, string name, out AmmoBelt belt) => AmmoBeltState.TryCreate(aircraft, "HE", name,
                Catalogue, id => id == "HE" ? He : id == "AP" ? Ap : id == "AP-T" ? Tracer : null, out belt);
            internal AmmoBelt Create(string name)
            {
                Assert.IsTrue(Create("AV8B", name, out var belt)); return belt;
            }
        }

        private static WorldActorState Actor(string belt, int cursor, uint epoch = 1) => new WorldActorState {
            Motion = new AircraftStatePacket { PlayerId = 2, AircraftType = "AV8B", RotW = 1 },
            Alive = true, Loadout = "Clean", LoadoutEpoch = epoch, GunAmmo = 37,
            AmmoBelt = belt, AmmoBeltCursor = cursor };

        [Test]
        public void DefaultAndNondefaultSelectionsUseTheirNativeProjectileDamageAndPenetration()
        {
            var data = new Belts();
            var ordinary = data.Create("Default").GetNextBullet();
            var armor = data.Create("Anti-Armor").GetNextBullet();
            Assert.AreSame(data.He, ordinary); Assert.AreEqual(70, ordinary.ImpactDamage);
            Assert.AreSame(data.Ap, armor); Assert.AreEqual(90, armor.ImpactPenetration);
            Assert.AreNotEqual(ordinary.ImpactDamage, armor.ImpactDamage);
        }

        [TestCase("AV8B", "OtherOnly")]
        [TestCase("OtherAircraft", "Mixed")]
        [TestCase("AV8B", "mixed")]
        [TestCase("AV8B", "missing")]
        [TestCase("AV8B", "Empty")]
        [TestCase("AV8B", "")]
        [TestCase("MissingAircraft", "Default")]
        public void UnknownEmptyOrIncompatibleNamedBeltsAreRejected(string aircraft, string belt)
            => Assert.IsFalse(new Belts().Create(aircraft, belt, out _));

        [Test]
        public void AircraftWithoutNamedBeltsUsesOnlyItsNativeGunBullet()
        {
            var data = new Belts();
            Assert.IsTrue(data.Create("NoNamedBelts", "", out var belt));
            Assert.AreSame(data.He, belt.GetNextBullet()); Assert.AreSame(data.He, belt.GetNextBullet());
            Assert.IsFalse(data.Create("NoNamedBelts", "Mixed", out _));
        }

        [Test]
        public void MixedBeltSnapshotReconstructsTheExactNextNativeBulletIndependentOfAmmoCount()
        {
            var data = new Belts(); var native = data.Create("Mixed");
            for (int i = 0; i < 7; i++) native.GetNextBullet();
            Assert.IsTrue(AmmoBeltState.TryRead(native, out var name, out var cursor));
            Assert.AreEqual(3, cursor);
            var state = WorldActorState.Deserialize(Actor(name, cursor, 9).Serialize());
            Assert.AreEqual(37, state.GunAmmo);
            var restored = data.Create(state.AmmoBelt);
            Assert.IsTrue(AmmoBeltState.TrySetCursor(restored, state.AmmoBeltCursor));
            for (int i = 0; i < 13; i++) Assert.AreSame(native.GetNextBullet(), restored.GetNextBullet());
        }

        [Test]
        public void NativeReloadChangesAmmoWithoutResettingMixedBeltProgression()
        {
            var gun = (Gun2)FormatterServices.GetUninitializedObject(typeof(Gun2));
            gun.GunData = (GunData)FormatterServices.GetUninitializedObject(typeof(GunData));
            gun.GunData.AmmoCount = 300; gun.Ammo = 37; gun.AmmoBelt = new Belts().Create("Mixed");
            gun.AmmoBelt.GetNextBullet(); gun.AmmoBelt.GetNextBullet(); gun.AmmoBelt.GetNextBullet();
            gun.Reload();
            Assert.AreEqual(300, gun.Ammo);
            Assert.IsTrue(AmmoBeltState.TryRead(gun.AmmoBelt, out _, out var cursor));
            Assert.AreEqual(3, cursor);
            Assert.AreEqual(3, AmmoBeltState.RearmCursor(Actor("Mixed", cursor), "Mixed", false));
            Assert.AreEqual(0, AmmoBeltState.RearmCursor(Actor("Mixed", cursor), "Mixed", true));
            Assert.AreEqual(0, AmmoBeltState.RearmCursor(Actor("Mixed", cursor), "Default", false));
        }

        [Test]
        public void BeltOnlyEpochRetainsAmmoAndStoresInTheCanonicalWireSnapshot()
        {
            var actor = Actor("Mixed", 0, 2); actor.BeltOnlyEpoch = true;
            actor.Stores = new[] { new WorldStoreSlot { Station = 1, Type = "AIM9L", Count = 1 } };
            var restored = WorldActorState.Deserialize(actor.Serialize());
            Assert.IsTrue(restored.BeltOnlyEpoch); Assert.AreEqual(2, restored.LoadoutEpoch);
            Assert.AreEqual(37, restored.GunAmmo); Assert.AreEqual(1, restored.Stores.Single().Count);
        }

        [Test]
        public void NativeFilteringOfUnavailableRoundsDeterminesTheActualCursorPeriod()
        {
            var data = new Belts(); var belt = data.Create("PartlyMissing");
            Assert.IsTrue(AmmoBeltState.TrySetCursor(belt, 1));
            Assert.AreSame(data.He, belt.GetNextBullet()); Assert.AreSame(data.Ap, belt.GetNextBullet());
            Assert.IsFalse(AmmoBeltState.TrySetCursor(belt, 2));
        }

        [Test]
        public void PredictionOffsetsWrapAndSettledReconciliationRestoresCanonicalNextBullet()
        {
            var data = new Belts(); var belt = data.Create("Mixed");
            Assert.IsTrue(AmmoBeltState.TrySetCursor(belt, 3, 2));
            Assert.AreSame(data.He, belt.PeekNextBullet());
            Assert.IsTrue(AmmoBeltState.TrySetCursor(belt, 3));
            Assert.AreSame(data.Tracer, belt.PeekNextBullet());
            Assert.IsTrue(AmmoBeltState.PredictionMatches("AP-T", "AP-T"));
            Assert.IsFalse(AmmoBeltState.PredictionMatches("HE", "AP-T"));
            Assert.IsFalse(AmmoBeltState.PredictionMatches("ap-t", "AP-T"));
        }

        [TestCase(-1)]
        [TestCase(4)]
        [TestCase(int.MaxValue)]
        public void InvalidCursorCannotMutateTheNativeBelt(int cursor)
        {
            var belt = new Belts().Create("Mixed");
            Assert.IsTrue(AmmoBeltState.TrySetCursor(belt, 2));
            Assert.IsFalse(AmmoBeltState.TrySetCursor(belt, cursor));
            AmmoBeltState.TryRead(belt, out _, out int after); Assert.AreEqual(2, after);
        }

        [Test]
        public void EmptyNativeBeltsFailClosedInsteadOfClaimingSuccessfulReconstruction()
        {
            var empty = new AmmoBelt("Empty", Array.Empty<BulletData>());
            Assert.IsFalse(AmmoBeltState.TryRead(empty, out _, out _));
            Assert.IsFalse(AmmoBeltState.TrySetCursor(empty, 0));
        }

        [Test]
        public void CampaignRecommendedBeltResolvesStrictlyAgainstSpawnedAircraftCatalogue()
        {
            var data = new Belts();
            data.Catalogue["F-16C 50"] = new List<AmmoBeltSelection>
            {
                new AmmoBeltSelection { Name = "Standard", Ammo = new List<string> { "AP", "HE" } },
                new AmmoBeltSelection { Name = "SAPHEI", Ammo = new List<string> { "AP-T" } },
            };
            string DefaultResolver(string ac) => ac == "F-16C 50" ? "Standard" : ac == "AV8B" ? "Default" : "";

            // Matching belt on vanilla aircraft stays intact.
            Assert.AreEqual("Mixed", AmmoBeltState.ResolveBeltNameForAircraft("AV8B", "Mixed", data.Catalogue, DefaultResolver));

            // Incompatible mission belt ("High Explosive") on modded F-16C 50 falls back to its own default belt
            // instead of silently leaving Gun2 on an unnamed belt that InitializeAircraftAmmoBelt rejects.
            string moddedResolved = AmmoBeltState.ResolveBeltNameForAircraft("F-16C 50", "High Explosive", data.Catalogue, DefaultResolver);
            Assert.AreEqual("Standard", moddedResolved);
            Assert.IsTrue(data.Create("F-16C 50", moddedResolved, out var moddedBelt));
            Assert.AreSame(data.Ap, moddedBelt.GetNextBullet());

            // Aircraft without named belts never adopts another aircraft's recommended belt.
            string unnamedResolved = AmmoBeltState.ResolveBeltNameForAircraft("NoNamedBelts", "High Explosive", data.Catalogue, DefaultResolver);
            Assert.AreEqual("", unnamedResolved);
            Assert.IsTrue(data.Create("NoNamedBelts", unnamedResolved, out _));

            // Empty/malformed requested belt falls back to a usable belt rather than failing spawn sync.
            Assert.AreEqual("Default", AmmoBeltState.ResolveBeltNameForAircraft("AV8B", "Empty", data.Catalogue, DefaultResolver));
            Assert.AreEqual("OtherOnly", AmmoBeltState.ResolveBeltNameForAircraft("OtherAircraft", "High Explosive", data.Catalogue, _ => ""));
        }
    }
}
