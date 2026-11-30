using System;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using NUnit.Framework;
using TCAMultiplayer.Compatibility;
using TCAMultiplayer.Protocol;

namespace TCAMP.Tests
{
    [TestFixture, NonParallelizable]
    public class ModJsonTests
    {
        [Test] public void GlobalJsonSettingsFromOtherPluginsCannotChangeTheWireContract()
        {
            var previous = JsonConvert.DefaultSettings;
            try
            {
                JsonConvert.DefaultSettings = () => new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.All,
                    ContractResolver = new CamelCasePropertyNamesContractResolver() };
                var profile = new ModProfileManifest { Game = "game-A" };
                var message = new ModSyncMessage { Kind = "offer", Session = 42, Client = Guid.NewGuid().ToString("N"), Profile = profile };
                byte[] frame = ModSyncProtocol.Encode(PacketType.ModCompatibilityResult, message);
                StringAssert.DoesNotContain("$type", System.Text.Encoding.UTF8.GetString(frame));
                var result = ModSyncProtocol.Decode(frame);
                Assert.AreEqual(message.Client, result.Client); Assert.AreEqual(profile.Hash, result.Profile.Hash);
            }
            finally { JsonConvert.DefaultSettings = previous; }
        }
        [Test] public void RemoteTypeMetadataIsIgnoredAndStringVersionsRemainStrings()
        {
            var value = ModJson.Parse("{\"$type\":\"System.Diagnostics.Process, System\",\"Game\":\"game-A\",\"Mods\":[]}");
            var profile = ModJson.Convert<ModProfileManifest>(value); profile.Validate("game-A");
            Assert.AreEqual(typeof(ModProfileManifest), profile.GetType());
            Assert.AreEqual(Newtonsoft.Json.Linq.JTokenType.String, ModJson.Parse("{\"Version\":\"2026-10-22T00:00:00.000Z\"}")["Version"].Type);
        }
    }
}
