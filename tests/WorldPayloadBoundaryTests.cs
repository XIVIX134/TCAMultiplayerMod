using System;
using System.Linq;
using NUnit.Framework;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Tests
{
    public class WorldPayloadBoundaryTests
    {
        private static WorldMotionState Motion() => new WorldMotionState { X = 1234.5, Y = 1000, Lifetime = 30, Source = 42 };

        [Test]
        public void EveryTruncatedReleaseAndMapPayloadIsRejectedWithoutThrowing()
        {
            var release = new WorldReleaseRequest { Station = 7, Type = "CBU87", Motion = Motion() }.Serialize();
            var building = new WorldMapState { Kind = 1, Key = new string('A', 64), Hp = 95, MaxHp = 100 }.Serialize();
            var crater = new WorldMapState { Kind = 2, Slot = 1022, X = 123456.75, Matrix = new float[16] }.Serialize();
            CheckAllPrefixes(release, bytes => WorldReleaseRequest.Deserialize(bytes));
            CheckAllPrefixes(building, bytes => WorldMapState.Deserialize(bytes));
            CheckAllPrefixes(crater, bytes => WorldMapState.Deserialize(bytes));
            Assert.AreEqual("CBU87", WorldReleaseRequest.Deserialize(release).Type);
            Assert.AreEqual(95, WorldMapState.Deserialize(building).Hp);
            Assert.AreEqual(1022, WorldMapState.Deserialize(crater).Slot);
        }

        private static void CheckAllPrefixes(byte[] valid, Func<byte[], object> decode)
        {
            Assert.IsNull(decode(null));
            for (int length = 0; length < valid.Length; length++)
                Assert.IsNull(decode(valid.Take(length).ToArray()), "Truncation at byte " + length);
            Assert.IsNull(decode(valid.Concat(new byte[] { 0 }).ToArray()), "Trailing bytes");
        }

        [TestCase(-1)]
        [TestCase(129)]
        public void ReleaseCannotAddressAStationOutsideTheSupportedHierarchy(int station)
        {
            Assert.IsNull(WorldReleaseRequest.Deserialize(new WorldReleaseRequest {
                Station = station, Type = "Mk82", Motion = Motion() }.Serialize()));
        }

        [TestCase(double.NaN)]
        [TestCase(double.PositiveInfinity)]
        [TestCase(1000000001d)]
        public void ReleaseRejectsNonPhysicalCoordinates(double x)
        {
            var motion = Motion(); motion.X = x;
            Assert.IsNull(WorldReleaseRequest.Deserialize(new WorldReleaseRequest { Station = 1, Type = "Mk82", Motion = motion }.Serialize()));
        }

        [TestCase(-1)]
        [TestCase(1023)]
        public void CraterCannotWriteOutsideTheNativePool(int slot)
        {
            Assert.IsNull(WorldMapState.Deserialize(new WorldMapState { Kind = 2, Slot = slot, Matrix = new float[16] }.Serialize()));
        }

        [Test]
        public void MapRejectsInvalidMatricesAndHostileStringLengthPrefixes()
        {
            var matrix = new float[16]; matrix[12] = float.NaN;
            Assert.IsNull(WorldMapState.Deserialize(new WorldMapState { Kind = 2, Matrix = matrix }.Serialize()));
            Assert.IsNull(WorldMapState.Deserialize(new byte[] { 1, 255, 255, 255, 255, 15 }));
            Assert.IsNull(WorldReleaseRequest.Deserialize(new byte[] { 1, 0, 0, 0, 255, 255, 255, 255, 15 }));
        }

        [Test]
        public void ActorRejectsAmbiguousStationsAndDamageRejectsOversizedHierarchy()
        {
            var actor = new WorldActorState { LoadoutEpoch = 1, Motion = new AircraftStatePacket { PlayerId = 2 },
                Stores = new[] { new WorldStoreSlot { Station = 1, Type = "AIM9L", Count = 1 }, new WorldStoreSlot { Station = 1, Type = "Mk82", Count = 1 } } };
            Assert.IsNull(WorldActorState.Deserialize(actor.Serialize()));
            var damage = new WorldDamageState { Actor = 1, Parts = Enumerable.Range(0, 257)
                .Select(i => new WorldDamageState.Part { Key = i.ToString(), Hp = 100 }).ToArray() };
            Assert.IsNull(WorldDamageState.Deserialize(damage.Serialize()));
        }
    }
}
