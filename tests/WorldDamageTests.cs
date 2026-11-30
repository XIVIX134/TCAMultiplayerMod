using NUnit.Framework;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Tests
{
    public class WorldDamageTests
    {
        [Test]
        public void DuplicateNamedPartsKeepExactIdentityAndHealthInRepairState()
        {
            var state = new WorldDamageState { Actor = 82, Attacker = 4, AttackerPeer = 2, Weapon = "Gun",
                Parts = new[] {
                    new WorldDamageState.Part { Key = "#0", Hp = 475 },
                    new WorldDamageState.Part { Key = "Wing[21]#0", Hp = 0, Detached = true, Destroyed = true },
                    new WorldDamageState.Part { Key = "Wing[22]#0", Hp = 25 } } };
            var repair = WorldDamageState.Deserialize(state.Serialize());
            Assert.AreEqual(475, repair.Parts[0].Hp);
            Assert.IsTrue(repair.Parts[1].Detached);
            Assert.IsFalse(repair.Parts[2].Detached);
            Assert.AreEqual("Wing[22]#0", repair.Parts[2].Key);
            Assert.AreEqual(4, repair.Attacker);
            Assert.AreEqual(2, repair.AttackerPeer, "Credit survives retirement of the shooter's world object");
        }

        [Test]
        public void AmbiguousOrTruncatedDamageStateIsRejected()
        {
            var state = new WorldDamageState { Actor = 1, Parts = new[] {
                new WorldDamageState.Part { Key = "Wing[2]#0", Hp = 0 },
                new WorldDamageState.Part { Key = "Wing[2]#0", Hp = 25 } } };
            Assert.IsNull(WorldDamageState.Deserialize(state.Serialize()));
            state.Parts[1].Key = "Wing[3]#0";
            var data = state.Serialize();
            System.Array.Resize(ref data, data.Length - 1);
            Assert.IsNull(WorldDamageState.Deserialize(data));
        }
    }
}
