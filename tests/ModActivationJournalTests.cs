using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using NUnit.Framework;
using TCAMultiplayer.Compatibility;

namespace TCAMP.Tests
{
    public class ModActivationJournalTests
    {
        private string _root;
        private ModActivation _ticket;
        [SetUp] public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), "TCAMP-Activation-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_root);
            _ticket = new ModActivation { Token = Guid.NewGuid().ToString("N"), Profile = new string('a', 64), Game = "game-A", CreatedUtc = DateTime.UtcNow,
                ParentPid = 123, ParentStarted = 99 }; Save();
        }
        private void Save() => ModStoragePaths.WriteAtomic(Path.Combine(_root, "activation.json"), Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(_ticket)));
        [TearDown] public void Cleanup() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
        [Test] public void ActivationIsConsumedOnceOnlyAfterParentHasExited()
        {
            Assert.Throws<InvalidDataException>(() => ModActivationJournal.Consume(_root, _ticket.Token, "game-A", DateTime.UtcNow, (_, __) => true));
            var consumed = ModActivationJournal.Consume(_root, _ticket.Token, "game-A", DateTime.UtcNow, (_, __) => false);
            Assert.IsTrue(consumed.Consumed);
            Assert.Throws<InvalidDataException>(() => ModActivationJournal.Consume(_root, _ticket.Token, "game-A", DateTime.UtcNow, (_, __) => false));
        }
        [Test] public void ChangedGameWrongTokenAndExpiredRequestDoNotActivate()
        {
            Assert.Throws<InvalidDataException>(() => ModActivationJournal.Consume(_root, _ticket.Token, "game-B", DateTime.UtcNow, (_, __) => false));
            Assert.Throws<InvalidDataException>(() => ModActivationJournal.Consume(_root, Guid.NewGuid().ToString("N"), "game-A", DateTime.UtcNow, (_, __) => false));
            Assert.Throws<InvalidDataException>(() => ModActivationJournal.Consume(_root, _ticket.Token, "game-A", DateTime.UtcNow.AddDays(2), (_, __) => false));
            Assert.IsFalse(JsonConvert.DeserializeObject<ModActivation>(File.ReadAllText(Path.Combine(_root, "activation.json"))).Consumed);
        }
        [Test] public void CrashAfterConsumptionCannotSilentlyReuseTheLobbyProfile()
        {
            ModActivationJournal.Consume(_root, _ticket.Token, "game-A", DateTime.UtcNow, (_, __) => false);
            Assert.IsEmpty(ModActivationJournal.Protected(_root, (_, __) => false));
            Assert.Throws<InvalidDataException>(() => ModActivationJournal.Consume(_root, _ticket.Token, "game-A", DateTime.UtcNow, (_, __) => false));
        }
        [Test] public void LiveLeasesAndPendingActivationProtectCacheButDeadLeasesDoNot()
        {
            string lease = ModActivationJournal.Lease(_root, new string('b', 64));
            CollectionAssert.AreEquivalent(new[] { new string('a', 64), new string('b', 64) }, ModActivationJournal.Protected(_root, (_, __) => true));
            CollectionAssert.AreEquivalent(new[] { new string('a', 64) }, ModActivationJournal.Protected(_root, (_, __) => false));
            Assert.IsFalse(File.Exists(lease));
        }
        [Test] public void FailedAtomicCommitLeavesTheOriginalActivationRecordIntact()
        {
            string path = Path.Combine(_root, "activation.json"); byte[] before = File.ReadAllBytes(path);
            using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.Throws<IOException>(() => ModActivationJournal.Consume(_root, _ticket.Token, "game-A", DateTime.UtcNow, (_, __) => false));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
        }
    }
}
