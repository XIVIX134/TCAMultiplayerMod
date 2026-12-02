using System;
using NUnit.Framework;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Tests
{
    [TestFixture]
    public class TesterBuildCompatibilityTests
    {
        [Test]
        public void CatalogCompatibilityDoesNotMakeDifferentRunningGameBuildsNetworkCompatible()
        {
            var original = new Guid(PluginMetadata.SupportedGameModuleId);
            Assert.That(PluginMetadata.NetworkVersionFor(PluginMetadata.SupportedGameVersion, original), Is.EqualTo(PluginMetadata.NetworkVersion));
            StringAssert.StartsWith("TCAMP/" + PluginMetadata.Version + "/", PluginMetadata.NetworkVersion);
            Assert.That(PluginMetadata.NetworkVersionFor("a newly approved game", original), Is.Not.EqualTo(PluginMetadata.NetworkVersion));
            Assert.That(PluginMetadata.NetworkVersionFor(PluginMetadata.SupportedGameVersion, Guid.NewGuid()), Is.Not.EqualTo(PluginMetadata.NetworkVersion));
        }

        [TestCase("0.18.2.1T", "483b3962-4275-468c-8379-68682a482c9a", true)]
        [TestCase("0.18.2.1", "483b3962-4275-468c-8379-68682a482c9a", false)]
        [TestCase("0.18.2.1W", "483b3962-4275-468c-8379-68682a482c9a", false)]
        [TestCase("0.17.2.3", "483b3962-4275-468c-8379-68682a482c9a", false)]
        [TestCase("0.18.2.1T", "00000000-0000-0000-0000-000000000000", false)]
        [TestCase(null, "483b3962-4275-468c-8379-68682a482c9a", false)]
        public void OnlyExactTesterBuildIsSupported(string version, string moduleId, bool expected)
        {
            Assert.That(PluginMetadata.SupportsGameBuild(version, new Guid(moduleId)), Is.EqualTo(expected));
        }
    }
}
