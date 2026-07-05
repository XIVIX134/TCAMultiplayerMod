using System.Collections.Generic;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Tests
{
    /// <summary>
    /// Direct coverage for the Log.DebugEnabled gate: debug output must flow
    /// when enabled (the shipped default) and be fully suppressed when
    /// disabled, without affecting Info/Warning/Error.
    /// </summary>
    [TestFixture]
    [NonParallelizable] // Log is a global static; don't race other fixtures.
    public class LogTests
    {
        private ManualLogSource _source;
        private List<LogEventArgs> _captured;

        [SetUp]
        public void SetUp()
        {
            _source = new ManualLogSource("LogTests");
            _captured = new List<LogEventArgs>();
            _source.LogEvent += Capture;
            Log.Init(_source);
        }

        [TearDown]
        public void TearDown()
        {
            _source.LogEvent -= Capture;
            // Restore the shipped default so other fixtures see debug output.
            Log.DebugEnabled = true;
        }

        private void Capture(object sender, LogEventArgs e) => _captured.Add(e);

        [Test]
        public void Debug_EmitsWhenDebugEnabled()
        {
            Log.DebugEnabled = true;

            Log.Debug("hello debug");
            Log.Debug("TAG", "tagged debug");

            Assert.AreEqual(2, _captured.Count);
            Assert.AreEqual(LogLevel.Debug, _captured[0].Level);
            Assert.AreEqual("hello debug", _captured[0].Data?.ToString());
            Assert.AreEqual("[TAG] tagged debug", _captured[1].Data?.ToString());
        }

        [Test]
        public void Debug_SuppressedWhenDebugDisabled()
        {
            Log.DebugEnabled = false;

            Log.Debug("should not appear");
            Log.Debug("TAG", "should not appear either");

            Assert.AreEqual(0, _captured.Count);
        }

        [Test]
        public void DebugEnabled_DoesNotGateOtherLevels()
        {
            Log.DebugEnabled = false;

            Log.Info("info still flows");
            Log.Warning("warning still flows");
            Log.Error("error still flows");

            Assert.AreEqual(3, _captured.Count);
            Assert.AreEqual(LogLevel.Info, _captured[0].Level);
            Assert.AreEqual(LogLevel.Warning, _captured[1].Level);
            Assert.AreEqual(LogLevel.Error, _captured[2].Level);
        }
    }
}
