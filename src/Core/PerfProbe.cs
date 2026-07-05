using System;
using System.Text;
using UnityEngine;

namespace TCAMultiplayer.Core
{
    /// <summary>
    /// Zero-alloc instrumentation backing the deep [PERF] profiler.
    ///
    /// Two accumulation scopes:
    ///  - WINDOW: everything since the last 2s report — answers "where does
    ///    time go on average" (per-packet-type handler ms, FixedUpdate load,
    ///    puppet cost, native bullet sim cost, VFX/acquire/outbound counters).
    ///  - FRAME: the current frame only, rolled into a "last frame" snapshot on
    ///    frame change — powers the HITCH dump that attributes one bad frame
    ///    ("this 300ms frame spent 220ms in CampaignEntityState handlers").
    ///
    /// Hot paths write plain fields / fixed arrays (no dictionaries, no
    /// allocation); strings are only built at report time.
    /// </summary>
    public static class PerfProbe
    {
        /// <summary>
        /// Armed by the plugin at startup (Diagnostics.DeepProfiler config).
        /// MUST default false: instrumented code (e.g. PacketRouter) also runs
        /// under headless unit tests where UnityEngine.Time is unavailable.
        /// </summary>
        public static bool Enabled = false;

        /// <summary>
        /// Sentinel passed to End* by call sites that skipped Begin() because
        /// the probe was disabled. End* methods discard it, so a probe that is
        /// toggled on between Begin and End can never turn the sentinel into a
        /// bogus multi-second sample. (Stopwatch.GetTimestamp() returning
        /// exactly 0 is practically impossible; worst case one sample drops.)
        /// </summary>
        public const long DisabledProbe = 0L;

        private static readonly double TicksToMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        // ── window accumulators (reset every report) ─────────────────
        private static readonly double[] _winPktMs = new double[256];
        private static readonly int[] _winPktCount = new int[256];
        private static double _winPuppetVehMs, _winPuppetAirMs, _winBulletSimMs;
        private static int _winPuppetVehTicks, _winPuppetAirTicks;
        private static int _winVfxSpawned, _winAcquireAttempts, _winPacketsOut, _winFixedSteps;
        private static int _winMaxFixedStepsPerFrame;
        private static double _winSimSegMs, _winRenderSegMs;
        private static int _winSegFrames;

        // ── frame accumulators + last-completed-frame snapshot ───────
        private static int _frameNumber = -1;
        private static readonly double[] _framePktMs = new double[256];
        private static readonly int[] _framePktCount = new int[256];
        private static double _framePuppetMs, _frameBulletSimMs;
        private static int _frameFixedSteps, _frameVfx;

        private static readonly double[] _lastPktMs = new double[256];
        private static readonly int[] _lastPktCount = new int[256];
        private static double _lastPuppetMs, _lastBulletSimMs;
        private static int _lastFixedSteps, _lastVfx;

        // ── frame segmentation (set by PerfProbeBehaviour) ───────────
        private static long _updateTimestamp, _endOfFrameTimestamp;
        private static int _fixedStepsThisFrame;

        private static float _lastHitchLogTime;

        public static long Begin()
        {
            return System.Diagnostics.Stopwatch.GetTimestamp();
        }

        private static double MsSince(long since)
        {
            return (System.Diagnostics.Stopwatch.GetTimestamp() - since) * TicksToMs;
        }

        // Roll current-frame stats into the last-frame snapshot when a new
        // frame begins. Called from every hot-path write; a same-frame call is
        // one int compare.
        private static void RollIfNewFrame()
        {
            int frame = Time.frameCount;
            if (frame == _frameNumber)
                return;
            _frameNumber = frame;

            Array.Copy(_framePktMs, _lastPktMs, 256);
            Array.Copy(_framePktCount, _lastPktCount, 256);
            _lastPuppetMs = _framePuppetMs;
            _lastBulletSimMs = _frameBulletSimMs;
            _lastFixedSteps = _frameFixedSteps;
            _lastVfx = _frameVfx;

            Array.Clear(_framePktMs, 0, 256);
            Array.Clear(_framePktCount, 0, 256);
            _framePuppetMs = 0;
            _frameBulletSimMs = 0;
            _frameFixedSteps = 0;
            _frameVfx = 0;
        }

        // ── hot-path writers ──────────────────────────────────────────

        public static void EndPacket(byte packetType, long since)
        {
            if (!Enabled || since == DisabledProbe) return;
            RollIfNewFrame();
            double ms = MsSince(since);
            _winPktMs[packetType] += ms;
            _winPktCount[packetType]++;
            _framePktMs[packetType] += ms;
            _framePktCount[packetType]++;
        }

        public static void EndPuppetVehicle(long since)
        {
            if (!Enabled || since == DisabledProbe) return;
            RollIfNewFrame();
            double ms = MsSince(since);
            _winPuppetVehMs += ms;
            _winPuppetVehTicks++;
            _framePuppetMs += ms;
        }

        public static void EndPuppetAircraft(long since)
        {
            if (!Enabled || since == DisabledProbe) return;
            RollIfNewFrame();
            double ms = MsSince(since);
            _winPuppetAirMs += ms;
            _winPuppetAirTicks++;
            _framePuppetMs += ms;
        }

        public static void EndBulletSim(long since)
        {
            if (!Enabled || since == DisabledProbe) return;
            RollIfNewFrame();
            double ms = MsSince(since);
            _winBulletSimMs += ms;
            _frameBulletSimMs += ms;
        }

        public static void CountVfxSpawn()
        {
            if (!Enabled) return;
            RollIfNewFrame();
            _winVfxSpawned++;
            _frameVfx++;
        }

        public static void CountAcquireAttempt()
        {
            if (!Enabled) return;
            _winAcquireAttempts++;
        }

        public static void CountPacketOut()
        {
            if (!Enabled) return;
            _winPacketsOut++;
        }

        public static void OnFixedStep()
        {
            if (!Enabled) return;
            RollIfNewFrame();
            _winFixedSteps++;
            _frameFixedSteps++;
            _fixedStepsThisFrame++;
        }

        // Update → end-of-frame = late scripts + rendering; end-of-frame →
        // next Update = input + physics/FixedUpdate + early scripts. Coarse,
        // but instantly separates "render-bound" from "sim-bound" frames.
        public static void OnBehaviourUpdate()
        {
            if (!Enabled) return;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_endOfFrameTimestamp != 0)
            {
                _winSimSegMs += (now - _endOfFrameTimestamp) * TicksToMs;
                _winSegFrames++;
            }
            _updateTimestamp = now;
            if (_fixedStepsThisFrame > _winMaxFixedStepsPerFrame)
                _winMaxFixedStepsPerFrame = _fixedStepsThisFrame;
            _fixedStepsThisFrame = 0;
        }

        public static void OnEndOfFrame()
        {
            if (!Enabled) return;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_updateTimestamp != 0)
                _winRenderSegMs += (now - _updateTimestamp) * TicksToMs;
            _endOfFrameTimestamp = now;
        }

        // ── reporting ─────────────────────────────────────────────────

        /// <summary>Window summary line; frames = frames in the window.</summary>
        public static string FormatWindowReport(int frames, float intervalSeconds)
        {
            frames = Math.Max(frames, 1);
            float seconds = Mathf.Max(intervalSeconds, 0.001f);
            int segFrames = Math.Max(_winSegFrames, 1);

            var sb = new StringBuilder(320);
            sb.Append($"deep: fixedSteps/frame avg={(float)_winFixedSteps / frames:0.0} max={_winMaxFixedStepsPerFrame}");
            sb.Append($" | seg sim={_winSimSegMs / segFrames:0.0}ms render={_winRenderSegMs / segFrames:0.0}ms");
            sb.Append($" | bulletSim={_winBulletSimMs / frames:0.00}ms/f");
            sb.Append($" | puppets veh={_winPuppetVehMs / frames:0.00}ms/f ({_winPuppetVehTicks / frames}) air={_winPuppetAirMs / frames:0.00}ms/f ({_winPuppetAirTicks / frames})");
            sb.Append($" | vfx={_winVfxSpawned / seconds:0.0}/s acquire={_winAcquireAttempts / seconds:0.0}/s pktsOut={_winPacketsOut / seconds:0}/s");

            AppendTopPackets(sb, _winPktMs, _winPktCount, seconds, " | pktsIn:", 5);
            return sb.ToString();
        }

        /// <summary>
        /// Log an attribution line for the frame that just completed, when it
        /// blew past the hitch threshold. Rate-limited so a sustained stall
        /// can't flood the log.
        /// </summary>
        public static void LogHitch(float frameMs)
        {
            if (!Enabled) return;
            if (Time.unscaledTime - _lastHitchLogTime < 1f) return;
            _lastHitchLogTime = Time.unscaledTime;
            RollIfNewFrame();

            var sb = new StringBuilder(256);
            sb.Append($"HITCH {frameMs:0}ms:");
            sb.Append($" fixedSteps={_lastFixedSteps}");
            sb.Append($" bulletSim={_lastBulletSimMs:0.0}ms");
            sb.Append($" puppets={_lastPuppetMs:0.0}ms");
            sb.Append($" vfx={_lastVfx}");
            AppendTopPackets(sb, _lastPktMs, _lastPktCount, 0f, " pktMs:", 4);
            Log.Info("PERF", sb.ToString());
        }

        // Emits the top-N packet types by total handler ms as
        // " Name=count@ms" (or "count/s@ms" when a window duration is given).
        // Report-time only, so the small bool array is fine.
        private static void AppendTopPackets(
            StringBuilder sb, double[] pktMs, int[] pktCount, float seconds, string label, int top)
        {
            sb.Append(label);
            var used = new bool[256];
            bool any = false;
            for (int rank = 0; rank < top; rank++)
            {
                int best = -1;
                double bestMs = 0.0009; // ignore sub-microsecond noise
                for (int i = 0; i < 256; i++)
                {
                    if (!used[i] && pktMs[i] > bestMs)
                    {
                        best = i;
                        bestMs = pktMs[i];
                    }
                }
                if (best < 0) break;
                used[best] = true;
                any = true;
                string name = ((Protocol.PacketType)best).ToString();
                if (seconds > 0f)
                    sb.Append($" {name}={pktCount[best] / seconds:0}/s@{pktMs[best]:0.0}ms");
                else
                    sb.Append($" {name}={pktCount[best]}@{pktMs[best]:0.0}ms");
            }
            if (!any)
                sb.Append(" (none)");
        }

        public static void ResetWindow()
        {
            Array.Clear(_winPktMs, 0, 256);
            Array.Clear(_winPktCount, 0, 256);
            _winPuppetVehMs = _winPuppetAirMs = _winBulletSimMs = 0;
            _winPuppetVehTicks = _winPuppetAirTicks = 0;
            _winVfxSpawned = _winAcquireAttempts = _winPacketsOut = _winFixedSteps = 0;
            _winMaxFixedStepsPerFrame = 0;
            _winSimSegMs = _winRenderSegMs = 0;
            _winSegFrames = 0;
        }
    }

    /// <summary>
    /// Companion behaviour giving PerfProbe its frame anchors: FixedUpdate
    /// step counting and the Update/end-of-frame timestamps used for the
    /// sim-vs-render segmentation.
    /// </summary>
    public sealed class PerfProbeBehaviour : MonoBehaviour
    {
        private System.Collections.IEnumerator _endOfFrameLoop;

        private void OnEnable()
        {
            _endOfFrameLoop = EndOfFrameLoop();
            StartCoroutine(_endOfFrameLoop);
        }

        private void OnDisable()
        {
            if (_endOfFrameLoop != null)
                StopCoroutine(_endOfFrameLoop);
        }

        private void FixedUpdate() => PerfProbe.OnFixedStep();
        private void Update() => PerfProbe.OnBehaviourUpdate();

        private System.Collections.IEnumerator EndOfFrameLoop()
        {
            var wait = new WaitForEndOfFrame();
            while (true)
            {
                yield return wait;
                PerfProbe.OnEndOfFrame();
            }
        }
    }
}
