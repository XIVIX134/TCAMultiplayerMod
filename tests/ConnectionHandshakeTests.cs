using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Tests.TestDoubles;

namespace TCAMultiplayer.Tests
{
    public class ConnectionHandshakeTests
    {
        [OneTimeSetUp]
        public void Logging()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("HandshakeTests"));
            LobbyManager.TimeProvider = () => 0;
        }

        [Test]
        public void TransportContactWithoutValidatedWelcome_StillTimesOut()
        {
            var network = new FakeNetworkHarness();
            using (var host = new ConnectionManager(network.CreateHost()))
            using (var client = new ConnectionManager(network.CreateClient()))
            {
                host.HostSession("Host", 7777);
                client.JoinSession("fake", 7777);
                host.Update(0.01f);
                client.Update(0.01f);
                Assert.IsTrue(client.IsConnected);
                client.Update(16);
                Assert.IsFalse(client.HasSession);
                StringAssert.Contains("lobby synchronization", client.StatusMessage);
            }
        }

        [TestCase(0UL, false)]
        [TestCase(1UL, false)]
        [TestCase(2UL, true)]
        public void OnlyValidHostWelcome_CompletesJoin(ulong assignedPeer, bool accepted)
        {
            var network = new FakeNetworkHarness();
            using (var host = new ConnectionManager(network.CreateHost()))
            using (var client = new ConnectionManager(network.CreateClient()))
            {
                host.HostSession("Host", 7777);
                client.JoinSession("fake", 7777);
                host.Update(0.01f);
                client.Update(0.01f);
                using (new LobbyManager(client.Session, client, client.Router))
                {
                    client.Router.Route(1, PacketSerializer.Serialize(PacketType.LobbyWelcome,
                        PacketSerializer.SerializeLobbyWelcome(new LobbyWelcomePacket
                        { AssignedPeerId = assignedPeer, HostName = "Host", Attempt = client.JoinAttempt, ResumeToken = new string('A', 64), SessionId = host.Session.SessionId })));
                    client.Update(16);
                    Assert.AreEqual(accepted, client.HasSession);
                }
            }
        }

        [Test]
        public void MalformedStringLengthInAdmissionFrames_IsRejectedWithoutThrowing()
        {
            // An unadmitted wire reaches SessionHello decoding before router isolation.
            var badLength = new byte[] { 0x80, 0x80, 0x80, 0x80, 0x80 };
            var hello = new byte[1 + badLength.Length];
            hello[0] = (byte)PacketType.SessionHello; badLength.CopyTo(hello, 1);
            Assert.IsNull(SessionHello.Decode(hello));

            var control = new System.Collections.Generic.List<byte> { (byte)PacketType.SessionControl, (byte)SessionStep.Request };
            control.AddRange(System.BitConverter.GetBytes(7UL)); control.AddRange(System.BitConverter.GetBytes(1U));
            control.AddRange(System.BitConverter.GetBytes(9UL)); control.AddRange(System.BitConverter.GetBytes(1U));
            control.Add(0); control.AddRange(badLength);
            Assert.IsNull(SessionControl.Decode(control.ToArray()));
        }

        [Test]
        public void WelcomeWithoutSessionIdentity_DoesNotCompleteJoin()
        {
            var network = new FakeNetworkHarness();
            using (var host = new ConnectionManager(network.CreateHost()))
            using (var client = new ConnectionManager(network.CreateClient()))
            {
                host.HostSession("Host", 7777);
                client.JoinSession("fake", 7777);
                host.Update(.01f); client.Update(.01f);
                using (new LobbyManager(client.Session, client, client.Router))
                {
                    client.Router.Route(1, PacketSerializer.Serialize(PacketType.LobbyWelcome,
                        PacketSerializer.SerializeLobbyWelcome(new LobbyWelcomePacket
                        { AssignedPeerId = 2, HostName = "Host", SessionId = 0 })));
                    Assert.AreEqual(0UL, client.Session.SessionId);
                    client.Update(16);
                    Assert.IsFalse(client.HasSession);
                }
            }
        }
    }
}
