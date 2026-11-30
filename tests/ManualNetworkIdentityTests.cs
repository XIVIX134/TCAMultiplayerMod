using System;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using BepInEx.Configuration;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Tests.TestDoubles;
using TCAMultiplayer.Transport;
using TCAMultiplayer.UI;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class ManualNetworkIdentityTests
    {
        [TestCase("runtime", true), TestCase("compiled", false), TestCase("other", false), TestCase("missing", false)]
        public void SteamBrowserVersionGateUsesTheRuntimeIdentity(string remote, bool expected)
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("ManualNetworkIdentityTests"));
            string runtime = PluginMetadata.NetworkVersionFor("catalog-approved-test-build", new Guid("12345678-1234-4321-8765-123456789abc"));
            using (var connection = new ConnectionManager(new FakeNetworkHarness().CreateClient(2), new TransportConfig { ModVersion = runtime }))
            {
                var menu = (MultiplayerMenu)FormatterServices.GetUninitializedObject(typeof(MultiplayerMenu));
                typeof(MultiplayerMenu).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(menu, connection);
                string advertised = remote == "runtime" ? runtime : remote == "compiled" ? PluginMetadata.NetworkVersion : remote == "other" ? runtime + "/other" : null;
                // The actual JoinSteamLobby guard consumes native lobby metadata
                // through this decision. Steam discovery itself needs two accounts.
                Assert.AreEqual(expected, menu.MatchesLobbyVersion(advertised));
            }
        }

        [TestCase(false, false), TestCase(false, true), TestCase(true, false), TestCase(true, true)]
        public void ManualSettingsPreserveRuntimeIdentityAndRestartRecovery(bool lowBandwidth, bool host)
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("ManualNetworkIdentityTests"));
            const BindingFlags fields = BindingFlags.Static | BindingFlags.NonPublic;
            var configField = typeof(ModConfig).GetField("_config", fields);
            var bandwidthField = typeof(ModConfig).GetField("<LowBandwidthMode>k__BackingField", fields);
            object savedConfig = configField.GetValue(null), savedBandwidth = bandwidthField.GetValue(null);
            string root = Path.Combine(Path.GetTempPath(), "tcamp-wire-identity-" + Guid.NewGuid().ToString("N"));
            try
            {
                var prefs = new ConfigFile(Path.Combine(root, "preferences.cfg"), false) { SaveOnConfigSet = false };
                configField.SetValue(null, null); // No application/user configuration persistence.
                bandwidthField.SetValue(null, prefs.Bind("Network", "LowBandwidth", lowBandwidth));
                string wire = PluginMetadata.NetworkVersionFor("catalog-approved-test-build",
                    new Guid("12345678-1234-4321-8765-123456789abc"));
                var config = new TransportConfig { ModVersion = wire };
                var network = new FakeNetworkHarness();
                using (var connection = new ConnectionManager(host ? network.CreateHost(1) : network.CreateClient(2), config))
                {
                    // Only this native-menu method is under test; no Unity object,
                    // scene, UI hierarchy, transport I/O or startup is simulated.
                    var menu = (MultiplayerMenu)FormatterServices.GetUninitializedObject(typeof(MultiplayerMenu));
                    typeof(MultiplayerMenu).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)
                        .SetValue(menu, connection);
                    typeof(MultiplayerMenu).GetMethod("ApplyNetworkConfigToTransport", BindingFlags.Instance | BindingFlags.NonPublic)
                        .Invoke(menu, null);
                    Assert.AreEqual(wire, config.ModVersion, "Manual Host/Join must keep the actual running game's identity.");
                    Assert.AreEqual(lowBandwidth ? 20f : 10f, config.TimeoutSeconds);
                    var now = DateTime.UtcNow;
                    var ticket = new SessionRecoveryTicket { Address = "127.0.0.1", Port = 7777, Transport = "DirectIP",
                        Session = 42, Token = new string('A', 64), ExpiresUtc = now.AddMinutes(3) };
                    Assert.IsTrue(new SessionRecoveryStore(root, config.ModVersion, () => now).Write(ticket));
                    var reopened = new SessionRecoveryStore(root, wire, () => now).Read();
                    Assert.IsNotNull(reopened, "Restart initializes with the runtime fingerprint again.");
                    Assert.AreEqual(ticket.Session, reopened.Session);
                    Assert.AreEqual(ticket.Token, reopened.Token);
                    Assert.IsNull(new SessionRecoveryStore(root, wire + "/other", () => now).Read());
                }
            }
            finally
            {
                configField.SetValue(null, savedConfig); bandwidthField.SetValue(null, savedBandwidth);
                Assert.AreEqual(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), Path.GetDirectoryName(Path.GetFullPath(root)));
                StringAssert.StartsWith("tcamp-wire-identity-", Path.GetFileName(root));
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }
    }
}
