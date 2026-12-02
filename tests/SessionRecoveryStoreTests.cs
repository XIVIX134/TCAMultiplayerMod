using System;
using System.IO;
using NUnit.Framework;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Tests
{
    public class SessionRecoveryStoreTests
    {
        private string _root;
        private DateTime _now;
        private SessionRecoveryStore _store;
        [SetUp] public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), "tcamp-session-tests-" + Guid.NewGuid().ToString("N"));
            _now = DateTime.UtcNow;
            _store = new SessionRecoveryStore(_root, "test-wire/7", () => _now);
        }
        [TearDown] public void Cleanup() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
        private SessionRecoveryTicket Ticket(ulong id = 9) => new SessionRecoveryTicket {
            Address = "127.0.0.1", Port = 7777, Transport = "Direct", Session = id,
            Token = new string('A', 64), ExpiresUtc = _now.AddMinutes(3) };

        [Test]
        public void RestartReadsCompleteTicket_AndAtomicReplacementUsesNewestSession()
        {
            Assert.IsTrue(_store.Write(Ticket()));
            Assert.AreEqual(9UL, new SessionRecoveryStore(_root, "test-wire/7", () => _now).Read().Session);
            Assert.IsTrue(_store.Write(Ticket(10)));
            Assert.AreEqual(10UL, _store.Read().Session);
            Assert.IsEmpty(Directory.GetFiles(_root, "*.tmp"));
        }

        [Test]
        public void ExpiredOrOtherGameWireTicket_IsNeverUsed()
        {
            Assert.IsTrue(_store.Write(Ticket()));
            Assert.IsNull(new SessionRecoveryStore(_root, "another-game/7", () => _now).Read());
            _now = _now.AddMinutes(4);
            Assert.IsNull(_store.Read());
        }

        [Test]
        public void InvalidWritePreservesPreviousTicket_AndCorruptReadDoesNotBlockStartup()
        {
            Assert.IsTrue(_store.Write(Ticket()));
            var invalid = Ticket(11); invalid.Token = "invalid";
            Assert.IsFalse(_store.Write(invalid)); Assert.AreEqual(9UL, _store.Read().Session);
            File.WriteAllBytes(Path.Combine(_root, "last-session.bin"), new byte[] { 1, 2, 3 });
            Assert.IsNull(_store.Read());
            File.WriteAllBytes(Path.Combine(_root, "last-session.bin"), new byte[5000]);
            Assert.IsNull(_store.Read());
        }

        [Test]
        public void MalformedStringLengthAfterValidMagic_DoesNotThrow()
        {
            Assert.IsTrue(_store.Write(Ticket()));
            var bytes = File.ReadAllBytes(Path.Combine(_root, "last-session.bin"));
            // Five 7-bit continuation bytes make BinaryReader.ReadString throw FormatException.
            for (int i = 4; i < 9; i++) bytes[i] = 0xFF;
            File.WriteAllBytes(Path.Combine(_root, "last-session.bin"), bytes);
            Assert.DoesNotThrow(() => Assert.IsNull(_store.Read()));
        }

        [Test]
        public void SteamLobbyIdPersistsInV2_AndLegacyV1TicketsStillReadCleanly()
        {
            var ticket = Ticket(42);
            ticket.Transport = "TCAMultiplayer.Transport.SteamP2PTransport";
            ticket.SteamLobbyId = 109775241234567890UL;
            Assert.IsTrue(_store.Write(ticket));

            var loaded = _store.Read();
            Assert.IsNotNull(loaded);
            Assert.AreEqual(42UL, loaded.Session);
            Assert.AreEqual(109775241234567890UL, loaded.SteamLobbyId);

            // Hand-craft a legacy V1 ticket (Magic = 0x53455331, no trailing SteamLobbyId) and verify clean read.
            string path = Path.Combine(_root, "last-session.bin");
            using (var fs = File.Create(path))
            using (var w = new BinaryWriter(fs, System.Text.Encoding.UTF8))
            {
                w.Write(0x53455331);
                w.Write("test-wire/7");
                w.Write("127.0.0.1");
                w.Write(7777);
                w.Write("Direct");
                w.Write(77UL);
                w.Write(new string('B', 64));
                w.Write(_now.AddMinutes(3).Ticks);
            }
            var legacy = _store.Read();
            Assert.IsNotNull(legacy);
            Assert.AreEqual(77UL, legacy.Session);
            Assert.AreEqual(0UL, legacy.SteamLobbyId);
        }
    }
}
