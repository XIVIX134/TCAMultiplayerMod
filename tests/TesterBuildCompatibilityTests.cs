using System;
using NUnit.Framework;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Tests
{
    [TestFixture]
    public class TesterBuildCompatibilityTests
    {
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
