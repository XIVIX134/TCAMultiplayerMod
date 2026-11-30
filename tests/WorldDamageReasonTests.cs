using System;
using System.Linq;
using NUnit.Framework;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Tests
{
    public class WorldDamageReasonTests
    {
        private static WorldDamageState State(byte reason = WorldDamageState.NoAircraftDestructionReason)
            => new WorldDamageState { Actor = 82, Attacker = 4, AttackerPeer = 2, Weapon = "Gun",
                AircraftDestructionReason = reason, Parts = new[] {
                    new WorldDamageState.Part { Key = "#0", Hp = -23, Destroyed = true },
                    new WorldDamageState.Part { Key = "Wing[21]#0", Hp = 17, Detached = true },
                    new WorldDamageState.Part { Key = "Wing[22]#0", Hp = 64 } } };

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(255)]
        public void NativeReasonOrSentinelRoundTripsWithExactDamage(int reason)
        {
            var restored = WorldDamageState.Deserialize(State((byte)reason).Serialize());
            Assert.NotNull(restored);
            Assert.AreEqual(reason, restored.AircraftDestructionReason);
            Assert.AreEqual(82, restored.Actor);
            Assert.AreEqual(4, restored.Attacker);
            Assert.AreEqual(2, restored.AttackerPeer);
            Assert.AreEqual("Gun", restored.Weapon);
            CollectionAssert.AreEqual(new[] { -23, 17, 64 }, restored.Parts.Select(p => p.Hp));
            CollectionAssert.AreEqual(new[] { true, false, false }, restored.Parts.Select(p => p.Destroyed));
            CollectionAssert.AreEqual(new[] { false, true, false }, restored.Parts.Select(p => p.Detached));
        }

        [Test]
        public void DefaultIsSentinelAndEveryUnsupportedReasonIsRejected()
        {
            Assert.AreEqual(255, new WorldDamageState().AircraftDestructionReason);
            for (int reason = 4; reason < 255; reason++)
                Assert.IsNull(WorldDamageState.Deserialize(State((byte)reason).Serialize()), "reason=" + reason);
        }

        [Test]
        public void LayoutAddsExactlyOneByteBetweenWeaponAndPartCount()
        {
            byte[] bytes = State(3).Serialize();
            var r = PacketReader.Acquire(bytes);
            try
            {
                Assert.AreEqual(82UL, r.ReadUInt64()); Assert.AreEqual(4UL, r.ReadUInt64()); Assert.AreEqual(2UL, r.ReadUInt64());
                Assert.AreEqual("Gun", r.ReadString());
                int offset = r.Position;
                Assert.AreEqual(3, r.ReadByte()); Assert.AreEqual(offset + 1, r.Position);
                Assert.AreEqual(3, r.ReadUInt16()); Assert.AreEqual("#0", r.ReadString()); Assert.AreEqual(-23, r.ReadInt32());
                var oldLayout = bytes.Take(offset).Concat(bytes.Skip(offset + 1)).ToArray();
                Assert.IsNull(WorldDamageState.Deserialize(oldLayout), "Previous revision layout must not decode as new damage");
            }
            finally { r.Release(); }
        }

        [Test]
        public void EveryTruncationAndTrailingByteIsRejected()
        {
            var bytes = State(3).Serialize();
            Assert.IsNull(WorldDamageState.Deserialize(null));
            for (int count = 0; count < bytes.Length; count++)
                Assert.IsNull(WorldDamageState.Deserialize(bytes.Take(count).ToArray()), "Truncated at " + count);
            Assert.IsNull(WorldDamageState.Deserialize(bytes.Concat(new byte[] { 0 }).ToArray()));
            Assert.IsNull(WorldDamageState.Deserialize(new byte[32769]));
        }

        [Test]
        public void ExistingDamageBoundsStillApplyWithReasonPresent()
        {
            var state = State(3); state.Actor = 0; Assert.IsNull(WorldDamageState.Deserialize(state.Serialize()));
            state = State(3); state.Weapon = new string('w', 129); Assert.IsNull(WorldDamageState.Deserialize(state.Serialize()));
            state = State(3); state.Parts[0].Key = new string('k', 257); Assert.IsNull(WorldDamageState.Deserialize(state.Serialize()));
            state = State(3); state.Parts[1].Key = state.Parts[0].Key; Assert.IsNull(WorldDamageState.Deserialize(state.Serialize()));
            state = State(3); state.Parts[0].Hp = int.MinValue; Assert.IsNull(WorldDamageState.Deserialize(state.Serialize()));
            state = State(3); state.Parts = Array.Empty<WorldDamageState.Part>(); Assert.IsNull(WorldDamageState.Deserialize(state.Serialize()));
            state = State(3); state.Parts = Enumerable.Range(0, 257).Select(i => new WorldDamageState.Part { Key = i.ToString() }).ToArray();
            Assert.IsNull(WorldDamageState.Deserialize(state.Serialize()));
        }
    }
}
