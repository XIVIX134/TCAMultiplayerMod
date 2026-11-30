using System;
using System.IO;
using NUnit.Framework;
using TCAMultiplayer.Compatibility;

namespace TCAMultiplayer.Tests
{
    public class ModStorageLongPathTests
    {
        [Test]
        public void ProfileOrderAtObserverPathDepth_CanBeCreatedAndAtomicallyReplaced()
        {
            string root = Path.Combine(Path.GetTempPath(), "tcamp-long-path-" + Guid.NewGuid().ToString("N"));
            try
            {
                string directory = Path.Combine(root, new string('x', 208 - root.Length - 1));
                string order = Path.Combine(directory, "ModLoadOrder.json");
                Assert.AreEqual(226, order.Length);
                ModStoragePaths.WriteAtomic(order, new byte[] { 1, 2 });
                ModStoragePaths.WriteAtomic(order, new byte[] { 3, 4, 5 });
                CollectionAssert.AreEqual(new byte[] { 3, 4, 5 }, File.ReadAllBytes(order));
                Assert.AreEqual(1, Directory.GetFiles(directory).Length);
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        }
    }
}
