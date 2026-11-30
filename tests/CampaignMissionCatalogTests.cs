using NUnit.Framework;
using TCAMultiplayer.Game;

namespace TCAMultiplayer.Tests
{
    public class CampaignMissionCatalogTests
    {
        [TestCase("__C01", "T01", true)]   // Prelude / Island Tour: host-only takeoff and landing goals
        [TestCase("__C01", "T02", false)]
        [TestCase("__C01", "T03", false)]
        [TestCase("__C01", "T04", false)]
        [TestCase("Modded", "T01", false)]
        [TestCase("_Development", "Island1", false)]
        public void OnlyIslandTourIsExcludedFromCoop(string campaign, string arena, bool excluded)
        {
            Assert.AreEqual(excluded, CampaignMissionCatalog.IsExcludedFromCoop(campaign, arena));
        }
    }
}
