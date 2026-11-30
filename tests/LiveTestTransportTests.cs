using System;
using NUnit.Framework;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Tests
{
    public class LiveTestTransportTests
    {
        [TestCase("DirectIP", TransportType.SteamLobby, TransportType.DirectIP)]
        [TestCase("SteamLobby", TransportType.DirectIP, TransportType.SteamLobby)]
        [TestCase("directip", TransportType.SteamLobby, TransportType.DirectIP)]
        public void LauncherTransportOverridesSavedPreference(string argument, TransportType configured, TransportType expected)
        {
            var options = PluginRunner.LiveTestOptions.FromCommandLine(new[] { "Arena.exe", "--tca-live-role=host", "--tca-live-autostart", "--tca-live-transport=" + argument });
            Assert.IsTrue(options.Enabled); Assert.IsTrue(options.AutoStart);
            Assert.AreEqual(expected, options.ResolveTransport(configured));
        }

        [TestCase(TransportType.DirectIP), TestCase(TransportType.SteamLobby)]
        public void OrdinaryLaunchPreservesConfiguredTransport(TransportType configured)
        {
            var options = PluginRunner.LiveTestOptions.FromCommandLine(new[] { "Arena.exe" });
            Assert.IsFalse(options.Enabled); Assert.IsNull(options.TransportOverride);
            Assert.AreEqual(configured, options.ResolveTransport(configured));
        }

        [TestCase("DirectIP", "SteamLobby", TransportType.SteamLobby)]
        [TestCase("SteamLobby", "DirectIP", TransportType.DirectIP)]
        public void ManagedModRestartPreservesItsSessionTransport(string launcher, string recovery, TransportType expected)
        {
            var options = PluginRunner.LiveTestOptions.FromCommandLine(new[] { "--tca-live-transport=" + launcher });
            Assert.AreEqual(expected, options.ResolveTransport(TransportType.DirectIP, recovery));
        }

        [TestCase("typo"), TestCase("1")]
        public void InvalidExplicitTransportDoesNotSilentlyChooseAnother(string value)
        {
            Assert.Throws<ArgumentException>(() => PluginRunner.LiveTestOptions.FromCommandLine(new[] { "--tca-live-transport=" + value }));
        }
    }
}
