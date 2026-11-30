using NUnit.Framework;
using TCAMultiplayer.Sync;
using UnityEngine;

namespace TCAMultiplayer.Tests
{
    public class MapIdentityAnchorTests
    {
        [Test]
        public void RecordedOriginRoundTripCannotReplaceTheLoadedAssetAnchor()
        {
            var anchor = new Vector3(-10798, 10.2f, -11022);
            const string part = "JapaneseHouse3_Target (4)[21]";
            string original = NativeWorldReplication.MapIdentity("ActionIslandWIP", "Island4Buildings", anchor, part, 0);
            Assert.AreEqual("7E2D804F50B13E40FA9FBCA2436F4BD927C84757E9261BDB93C0736E8016E1D0", original);
            var shifted = new Vector3(anchor.x, anchor.y - 312f, anchor.z);
            shifted.y += 312f;
            Assert.AreNotEqual(anchor.y, shifted.y, "recorded native float translation loses placement precision");
            Assert.AreNotEqual(original, NativeWorldReplication.MapIdentity("ActionIslandWIP", "Island4Buildings", shifted, part, 0));
            Assert.AreEqual(original, NativeWorldReplication.MapIdentity("ActionIslandWIP", "Island4Buildings", anchor, part, 0),
                "registration and replacement must use the retained pre-flight anchor");
        }

        [Test]
        public void NearbyDuplicateNamePlacementsAndComponentsRemainDistinctWithoutQuantization()
        {
            var first = new Vector3(10, 0, 20);
            var nearby = new Vector3(10.001f, 0, 20);
            string original = NativeWorldReplication.MapIdentity("Map", "WaterTower", first, "", 0);
            Assert.AreNotEqual(original, NativeWorldReplication.MapIdentity("Map", "WaterTower", nearby, "", 0));
            Assert.AreNotEqual(original, NativeWorldReplication.MapIdentity("Map", "WaterTower", first, "", 1));
            Assert.AreNotEqual(original, NativeWorldReplication.MapIdentity("Map", "WaterTower", first, "Child[1]", 0));
            Assert.AreNotEqual(original, NativeWorldReplication.MapIdentity("OtherMap", "WaterTower", first, "", 0));
        }
    }
}
