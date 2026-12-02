using System;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Sync
{
    public enum InterpolationMode
    {
        Empty,
        SingleExtrapolate,
        Interpolate,
        Extrapolate,
        Hold,
        Fallback
    }

    public struct InterpolationBufferStats
    {
        public int Count;
        public float RemoteSpan;
        public float LocalSpan;
        public float OldestRemoteTime;
        public float NewestRemoteTime;
        public float OldestLocalReceiveTime;
        public float NewestLocalReceiveTime;
        public float MaxRemoteGap;
        public float MaxLocalGap;
    }

    /// <summary>
    /// Network state sample stored in absolute (double-precision) coordinates.
    /// Conversion to local Unity space happens at render time via FloatingOriginService.
    /// </summary>
    public struct InterpolationSample
    {
        public double PosX, PosY, PosZ;
        public float RotX, RotY, RotZ, RotW;
        public float VelX, VelY, VelZ;
        public float AngVelX, AngVelY, AngVelZ;
        public float Throttle, Pitch, Roll, Yaw;
        public float NozzleAngle, SpeedKIAS, BrakeState;
        public byte Flags;
        public float RemoteTimestamp;
        public float LocalReceiveTime;
        public double SourceHostTime;
    }

    /// <summary>
    /// Interpolation buffer with snapshot interpolation and a smooth render clock.
    ///
    /// DESIGN:
    /// - Samples stored in ABSOLUTE double-precision coordinates (immune to FloatingOrigin).
    /// - Sampled from FixedUpdate with Time.fixedTime: TCA renders its world on the physics
    ///   timeline (cameras + native aircraft only move on physics steps), so the remote pose
    ///   must step on that same timeline or it appears to oscillate relative to the camera.
    /// - Linear position interpolation between bracketing samples. Fast aircraft expose
    ///   tiny snapshot noise, and cubic curves can turn that into visible micro-wobble.
    /// - Slerp for quaternion rotation.
    /// - Conversion to local Unity space happens ONLY at the caller (FloatingOriginService).
    /// - Pre-allocated circular buffer — zero GC allocations on the hot path.
    ///
    /// RENDER CLOCK:
    /// The clock follows the rate at which remote data actually ARRIVES, via a PI controller
    /// on the buffered lead (newest remote timestamp - render clock). Sender and receiver
    /// game clocks routinely run at different rates — a background-throttled instance runs
    /// its whole game (and therefore its send timestamps) in slow motion — so any scheme
    /// that models a fixed clock offset will starve or overrun the buffer. Tracking the
    /// data rate keeps the lead pinned at the interpolation delay regardless:
    /// - Integral term: learns sustained rate mismatch (throttling, slow-motion physics,
    ///   clock drift) so steady-state error is zero.
    /// - Proportional term: recovers transient lead changes, active only outside a deadband
    ///   that hides per-frame packet-burst sawtooth (inside it the clock advances at the
    ///   learned sender rate without the proportional packet-arrival correction).
    /// </summary>
    public class InterpolationBuffer
    {
        private const float MaxExtrapolationSeconds = 0.10f;
        private const float LeadErrorDeadbandSeconds = 0.040f;
        private const float AdaptiveDeadbandSeconds = 0.012f;
        private const float ProportionalGain = 1.0f;
        private const float AdaptiveProportionalGain = 1.8f;
        private const float MaxProportionalRate = 0.10f;
        private const float AdaptiveMaxProportionalRate = 0.25f;
        private const float AdaptiveSnapErrorSeconds = 0.65f;
        private const float IntegralGain = 0.5f;
        private const float MaxIntegralRate = 0.30f;
        private const float SnapErrorSeconds = 1.0f;
        // Largest error the integral accumulates per second. Sustained data-rate
        // mismatches are still learned; stall/burst transients no longer wind it up.
        private const float IntegralErrorLimitSeconds = 3f * LeadErrorDeadbandSeconds;
        private const float OffsetWindowSeconds = 3f;

        // SOTA adaptive jitter buffer + curvature-aware latency compensation state
        private bool _adaptiveDelayEnabled;
        private float _minAdaptiveDelay = 0.038f;
        private float _maxAdaptiveDelay = 0.22f;
        private float _effectiveDelay;
        private float _sendIntervalEwma = 1f / 60f;
        private float _jitterPeak;
        private float _lossMargin;
        private bool _hasPrevArrival;
        private float _prevArrivalRemote;
        private float _prevArrivalLocal;

        private bool _latencyCompensationEnabled;
        private float _maxLatencyCompensationSeconds = 0.28f;
        private double _smoothedLeadSec;
        private double _filtAccelX, _filtAccelY, _filtAccelZ;
        private double _filtOmegaX, _filtOmegaY, _filtOmegaZ;
        private double _maneuverConfidence = 1.0;
        private bool _hasAccelFilter;
        private bool _hasCompOutput;
        private double _lastCompPosX, _lastCompPosY, _lastCompPosZ;
        private double _lastCompVelX, _lastCompVelY, _lastCompVelZ;
        private InterpolationSample _lastCompSample;
        private double _lastCompStepDt;

        private readonly InterpolationSample[] _buffer; // circular buffer
        private int _head;
        private int _count;
        private readonly int _capacity;
        private float _interpolationDelay;

        // Clock offset tracking (sliding-window minimum, two-bucket technique).
        // Used for diagnostics and the initial underrun check; the running render
        // clock follows buffered lead, not this offset.
        private double _clockOffset;
        private bool _clockInitialized;
        private double _offsetWindowMinA;
        private double _offsetWindowMinB;
        private double _offsetWindowStartTime;

        private int _droppedOutOfOrderSamples;
        private int _droppedInvalidSamples;

        // Smooth render clock (PI rate controller on buffered lead)
        // Keep sub-step progress even when the sender has been running long enough
        // that a float timestamp's spacing exceeds a physics step. Packet timestamps
        // remain floats; interpolation between them must not inherit that spacing.
        private double _renderClock;
        private bool _renderClockInitialized;
        // Double: float game time loses step precision after hours of uptime.
        private double _lastLocalTime;
        private double _rateIntegral;

        // Last known state for empty-buffer edge case
        private InterpolationSample _lastKnownSample;
        private bool _hasLastKnownSample;

        // Warning throttle (one-shot logs, not per-frame)
        private bool _loggedEmpty;
        private bool _loggedFull;

        public int Count => _count;
        public float ClockOffset => (float)_clockOffset;
        public InterpolationMode LastMode { get; private set; }
        public float LastRenderTime { get; private set; }
        public float LastExtrapolationSeconds { get; private set; }
        public float LastTargetRenderTime { get; private set; }
        public float LastRenderClockDelta { get; private set; }
        public float LastRenderClockError { get; private set; }
        public float LastRenderClockCorrection { get; private set; }
        public float LastRenderClockRate { get; private set; } = 1f;
        public bool LastRenderClockLargeError { get; private set; }
        public bool LastRenderClockClampedBackward { get; private set; }
        public float LastEffectiveInterpolationDelay => _adaptiveDelayEnabled ? _effectiveDelay : _interpolationDelay;
        public float LastBufferedLeadSeconds { get; private set; }
        public float LastLatencyCompensationSeconds { get; private set; }
        public double LastRenderedSourceHostTime { get; private set; }
        public float LastManeuverConfidence { get; private set; } = 1f;
        public float LastEstimatedJitterSeconds => _jitterPeak;
        public float LastResidualCorrectionMeters { get; private set; }
        public bool AdaptiveDelayEnabled => _adaptiveDelayEnabled;
        public bool LatencyCompensationEnabled => _latencyCompensationEnabled;
        public int DroppedOutOfOrderSamples => _droppedOutOfOrderSamples;
        public int DroppedInvalidSamples => _droppedInvalidSamples;

        public float InterpolationDelay
        {
            get => _interpolationDelay;
            set
            {
                _interpolationDelay = value;
                if (!_adaptiveDelayEnabled)
                    _effectiveDelay = value;
            }
        }

        public InterpolationBuffer(int capacity = 120, float interpolationDelay = 0.20f)
        {
            _capacity = Math.Max(4, capacity);
            _interpolationDelay = interpolationDelay;
            _effectiveDelay = interpolationDelay;
            _buffer = new InterpolationSample[_capacity];
        }

        public void ConfigureAdaptiveDelay(float minDelay = 0.038f, float maxDelay = 0.22f, bool enabled = true)
        {
            _adaptiveDelayEnabled = enabled;
            _minAdaptiveDelay = Math.Max(0.020f, Math.Min(minDelay, 0.20f));
            _maxAdaptiveDelay = Math.Max(_minAdaptiveDelay, Math.Min(maxDelay, 0.35f));
            _effectiveDelay = enabled
                ? Math.Max(_minAdaptiveDelay, Math.Min(_maxAdaptiveDelay, Math.Min(_interpolationDelay, 0.06f)))
                : _interpolationDelay;
        }

        public void ConfigureLatencyCompensation(bool enabled = true, float maxLeadSeconds = 0.28f)
        {
            _latencyCompensationEnabled = enabled;
            _maxLatencyCompensationSeconds = Math.Max(0f, Math.Min(maxLeadSeconds, 0.35f));
            if (!enabled)
            {
                _smoothedLeadSec = 0.0;
                _hasCompOutput = false;
                LastLatencyCompensationSeconds = 0f;
                LastResidualCorrectionMeters = 0f;
            }
        }

        // ════════════════════════════════════════════════════════════════
        //  Public API
        // ════════════════════════════════════════════════════════════════

        public void AddSample(InterpolationSample sample)
        {
            if (!IsValidSample(sample))
            {
                _droppedInvalidSamples++;
                return;
            }

            if (_count > 0)
            {
                int newestIdx = (_head - 1 + _capacity) % _capacity;
                float newestRemoteTime = _buffer[newestIdx].RemoteTimestamp;
                if (sample.RemoteTimestamp <= newestRemoteTime + 0.00001f)
                {
                    _droppedOutOfOrderSamples++;
                    return;
                }

            }

            // Update clock-offset diagnostic/bootstrap estimate and adaptive jitter metrics.
            UpdateClockOffset(sample.LocalReceiveTime, sample.RemoteTimestamp);
            UpdateAdaptiveJitter(sample.RemoteTimestamp, sample.LocalReceiveTime);

            // Write to circular buffer
            _buffer[_head] = sample;
            _head = (_head + 1) % _capacity;
            if (_count < _capacity) _count++;

            // Track last known for empty-buffer fallback
            _lastKnownSample = sample;
            _hasLastKnownSample = true;
            _loggedEmpty = false;

            if (!_loggedFull && _count == _capacity)
            {
                _loggedFull = true;
                Log.Debug("INTERP", $"Buffer full ({_capacity}), overwriting oldest");
            }
        }

        /// <summary>
        /// Get the interpolated state at the given local time.
        /// Returns an InterpolationSample in ABSOLUTE coordinates — caller converts to local space.
        /// Zero-allocation on the normal hot path.
        /// </summary>
        public InterpolationSample GetInterpolatedState(double localTime)
            => GetInterpolatedState(localTime, 0.0);

        /// <summary>
        /// Get the interpolated state at the given local time, optionally applying
        /// curvature-aware, maneuver-gated latency compensation when <paramref name="currentHostTime"/>
        /// and sample <see cref="InterpolationSample.SourceHostTime"/> are available.
        /// </summary>
        public InterpolationSample GetInterpolatedState(double localTime, double currentHostTime)
        {
            LastLatencyCompensationSeconds = 0f;
            LastResidualCorrectionMeters = 0f;

            // ── Edge case: empty buffer ──
            if (_count == 0)
            {
                LastMode = InterpolationMode.Empty;
                LastExtrapolationSeconds = 0f;
                if (!_loggedEmpty)
                {
                    _loggedEmpty = true;
                    Log.Warning("INTERP", "Buffer empty, returning last known or identity state");
                }
                if (_hasLastKnownSample) return _lastKnownSample;
                // Return identity state (RotW=1 for valid quaternion)
                var empty = default(InterpolationSample);
                empty.RotW = 1f;
                return empty;
            }

            // ── Smooth render clock ──
            double remoteRenderTime = ComputeRenderTime(localTime);
            LastRenderTime = (float)remoteRenderTime;
            LastExtrapolationSeconds = 0f;

            // ── Edge case: single sample — extrapolate from velocity ──
            if (_count == 1)
            {
                int idx = (_head - 1 + _capacity) % _capacity;
                LastMode = InterpolationMode.SingleExtrapolate;
                LastExtrapolationSeconds = (float)Math.Max(0.0, Math.Min(remoteRenderTime - _buffer[idx].RemoteTimestamp, MaxExtrapolationSeconds));
                return ExtrapolateFromSingle(ref _buffer[idx], remoteRenderTime);
            }

            // ── Find bracketing samples ──
            // s0, s1(before), s2(after), s3 — indices into _buffer, -1 if not found
            int i0 = -1, i1 = -1, i2 = -1, i3 = -1;
            FindBracketingSamples(remoteRenderTime, ref i0, ref i1, ref i2, ref i3);

            InterpolationSample baseSample;
            // ── Interpolate ──
            if (i1 >= 0 && i2 >= 0)
            {
                double duration = (double)_buffer[i2].RemoteTimestamp - _buffer[i1].RemoteTimestamp;

                // Division-by-zero protection (near-identical timestamps)
                if (duration < 0.0001f)
                {
                    LastMode = InterpolationMode.Interpolate;
                    baseSample = _buffer[i2];
                }
                else
                {
                    double u = (remoteRenderTime - _buffer[i1].RemoteTimestamp) / duration;
                    u = Math.Max(0.0, Math.Min(1.0, u));
                    LastMode = InterpolationMode.Interpolate;
                    baseSample = LinearInterpolate(i1, i2, u);
                }
            }
            else if (i1 >= 0)
            {
                // Render time is just newer than the newest received sample.
                // Short, clamped extrapolation avoids visible hold-then-jump stutter
                // during normal packet jitter; long gaps still hold to avoid runaway.
                LastMode = InterpolationMode.Extrapolate;
                LastExtrapolationSeconds = (float)Math.Max(0.0, Math.Min(remoteRenderTime - _buffer[i1].RemoteTimestamp, MaxExtrapolationSeconds));
                baseSample = ExtrapolateFromSample(ref _buffer[i1], remoteRenderTime);
            }
            else if (i2 >= 0)
            {
                // Only have "after" — hold position
                LastMode = InterpolationMode.Hold;
                return _buffer[i2];
            }
            else
            {
                // Fallback: newest sample
                LastMode = InterpolationMode.Fallback;
                return _buffer[(_head - 1 + _capacity) % _capacity];
            }

            if (_latencyCompensationEnabled
                && _maxLatencyCompensationSeconds > 0.001f
                && IsFinite(currentHostTime) && currentHostTime > 0.0
                && baseSample.SourceHostTime > 0.0)
            {
                var compensated = ApplyLatencyCompensation(baseSample, localTime, currentHostTime, i0, i1, i2);
                LastRenderedSourceHostTime = baseSample.SourceHostTime + LastLatencyCompensationSeconds;
                return compensated;
            }

            if (baseSample.SourceHostTime > 0.0)
                LastRenderedSourceHostTime = baseSample.SourceHostTime;
            return baseSample;
        }

        public void Clear()
        {
            _head = 0;
            _count = 0;
            _clockInitialized = false;
            _offsetWindowMinA = 0f;
            _offsetWindowMinB = 0f;
            _offsetWindowStartTime = 0f;
            _renderClockInitialized = false;
            _hasLastKnownSample = false;
            _loggedEmpty = false;
            _loggedFull = false;
            _lastLocalTime = 0f;
            _rateIntegral = 0f;
            LastTargetRenderTime = 0f;
            LastRenderClockDelta = 0f;
            LastRenderClockError = 0f;
            LastRenderClockCorrection = 0f;
            LastRenderClockRate = 1f;
            LastRenderClockLargeError = false;
            LastRenderClockClampedBackward = false;
            LastBufferedLeadSeconds = 0f;
            LastLatencyCompensationSeconds = 0f;
            LastRenderedSourceHostTime = 0.0;
            LastManeuverConfidence = 1f;
            LastResidualCorrectionMeters = 0f;
            _droppedOutOfOrderSamples = 0;
            _droppedInvalidSamples = 0;
            _sendIntervalEwma = 1f / 60f;
            _jitterPeak = 0f;
            _lossMargin = 0f;
            _hasPrevArrival = false;
            _prevArrivalRemote = 0f;
            _prevArrivalLocal = 0f;
            _effectiveDelay = _adaptiveDelayEnabled
                ? Math.Max(_minAdaptiveDelay, Math.Min(_maxAdaptiveDelay, Math.Min(_interpolationDelay, 0.06f)))
                : _interpolationDelay;
            _smoothedLeadSec = 0.0;
            _filtAccelX = _filtAccelY = _filtAccelZ = 0.0;
            _filtOmegaX = _filtOmegaY = _filtOmegaZ = 0.0;
            _maneuverConfidence = 1.0;
            _hasAccelFilter = false;
            _hasCompOutput = false;
            _lastCompStepDt = 0.0;
            // No need to zero the array — _count=0 means nothing is read
        }

        public bool TryGetSampleStats(out int count, out float remoteSpan, out float localSpan)
        {
            count = _count;
            remoteSpan = 0f;
            localSpan = 0f;
            if (_count == 0)
                return false;

            int oldIdx = (_head - _count + _capacity) % _capacity;
            int newIdx = (_head - 1 + _capacity) % _capacity;
            remoteSpan = _buffer[newIdx].RemoteTimestamp - _buffer[oldIdx].RemoteTimestamp;
            localSpan = _buffer[newIdx].LocalReceiveTime - _buffer[oldIdx].LocalReceiveTime;
            return true;
        }

        public bool TryGetDetailedStats(out InterpolationBufferStats stats)
        {
            stats = default(InterpolationBufferStats);
            stats.Count = _count;
            if (_count == 0)
                return false;

            int oldIdx = (_head - _count + _capacity) % _capacity;
            int newIdx = (_head - 1 + _capacity) % _capacity;
            stats.OldestRemoteTime = _buffer[oldIdx].RemoteTimestamp;
            stats.NewestRemoteTime = _buffer[newIdx].RemoteTimestamp;
            stats.OldestLocalReceiveTime = _buffer[oldIdx].LocalReceiveTime;
            stats.NewestLocalReceiveTime = _buffer[newIdx].LocalReceiveTime;
            stats.RemoteSpan = stats.NewestRemoteTime - stats.OldestRemoteTime;
            stats.LocalSpan = stats.NewestLocalReceiveTime - stats.OldestLocalReceiveTime;

            float previousRemote = stats.OldestRemoteTime;
            float previousLocal = stats.OldestLocalReceiveTime;
            for (int i = 1; i < _count; i++)
            {
                int idx = (oldIdx + i) % _capacity;
                float remoteGap = _buffer[idx].RemoteTimestamp - previousRemote;
                float localGap = _buffer[idx].LocalReceiveTime - previousLocal;
                if (remoteGap > stats.MaxRemoteGap) stats.MaxRemoteGap = remoteGap;
                if (localGap > stats.MaxLocalGap) stats.MaxLocalGap = localGap;
                previousRemote = _buffer[idx].RemoteTimestamp;
                previousLocal = _buffer[idx].LocalReceiveTime;
            }

            return true;
        }

        // ════════════════════════════════════════════════════════════════
        //  Sample validation and clock offset
        // ════════════════════════════════════════════════════════════════

        private static bool IsValidSample(InterpolationSample sample)
        {
            return IsFinite(sample.PosX) && IsFinite(sample.PosY) && IsFinite(sample.PosZ)
                && IsFinite(sample.RotX) && IsFinite(sample.RotY) && IsFinite(sample.RotZ) && IsFinite(sample.RotW)
                && IsFinite(sample.VelX) && IsFinite(sample.VelY) && IsFinite(sample.VelZ)
                && IsFinite(sample.AngVelX) && IsFinite(sample.AngVelY) && IsFinite(sample.AngVelZ)
                && IsFinite(sample.Throttle) && IsFinite(sample.Pitch) && IsFinite(sample.Roll) && IsFinite(sample.Yaw)
                && IsFinite(sample.NozzleAngle) && IsFinite(sample.SpeedKIAS) && IsFinite(sample.BrakeState)
                && IsFinite(sample.RemoteTimestamp) && IsFinite(sample.LocalReceiveTime)
                && IsFinite(sample.SourceHostTime);
        }

        private static bool IsFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private void UpdateClockOffset(float localReceiveTime, float remoteTimestamp)
        {
            double offset = (double)localReceiveTime - remoteTimestamp;

            if (!_clockInitialized)
            {
                _clockOffset = offset;
                _clockInitialized = true;
                _offsetWindowMinA = offset;
                _offsetWindowMinB = offset;
                _offsetWindowStartTime = localReceiveTime;
                return;
            }

            // Two-bucket sliding minimum: minA covers the current window, minB the previous
            // one, so the reported minimum always spans 1-2 windows of history. The minimum
            // tracks the fastest packet (least queuing + least frame-quantization noise) and
            // is stable frame-to-frame; per-packet noise never moves it.
            if (localReceiveTime - _offsetWindowStartTime > OffsetWindowSeconds)
            {
                _offsetWindowMinB = _offsetWindowMinA;
                _offsetWindowMinA = offset;
                _offsetWindowStartTime = localReceiveTime;
            }
            else if (offset < _offsetWindowMinA)
            {
                _offsetWindowMinA = offset;
            }

            _clockOffset = Math.Min(_offsetWindowMinA, _offsetWindowMinB);
        }

        // ════════════════════════════════════════════════════════════════
        //  Smooth render clock
        // ════════════════════════════════════════════════════════════════

        /// <summary>
        /// Advances the smooth render clock and returns the remote-timeline render time.
        /// PI rate controller: the clock advances at the local time rate scaled to track
        /// the rate at which remote data arrives, keeping the buffered lead pinned at the
        /// interpolation delay even when the sender's game clock runs slower or faster
        /// than ours (background throttling, slow-motion physics, clock drift).
        /// </summary>
        private double ComputeRenderTime(double localTime)
        {
            float newestRemoteTime = GetNewestRemoteTime();
            float activeDelay = _adaptiveDelayEnabled ? _effectiveDelay : _interpolationDelay;
            double targetRenderTime = (double)newestRemoteTime - activeDelay;
            LastTargetRenderTime = (float)targetRenderTime;
            LastRenderClockDelta = 0f;
            LastRenderClockError = 0f;
            LastRenderClockCorrection = 0f;
            LastRenderClockRate = 1f;
            LastRenderClockLargeError = false;
            LastRenderClockClampedBackward = false;
            _lastCompStepDt = 0.0;

            // A bad caller clock must not poison all future renders. Before the first
            // render, use the newest valid receipt time; afterwards hold the timeline.
            if (!IsFinite(localTime))
                localTime = _renderClockInitialized
                    ? _lastLocalTime
                    : _buffer[(_head - 1 + _capacity) % _capacity].LocalReceiveTime;

            if (!_renderClockInitialized)
            {
                double offsetRenderTime = localTime - _clockOffset - activeDelay;
                bool slightInitialUnderrun = offsetRenderTime > newestRemoteTime
                    && offsetRenderTime - newestRemoteTime <= MaxExtrapolationSeconds;

                _renderClock = slightInitialUnderrun ? offsetRenderTime : targetRenderTime;
                _renderClockInitialized = true;
                _lastLocalTime = localTime;
                _rateIntegral = 0f;
                LastBufferedLeadSeconds = (float)(newestRemoteTime - _renderClock);
                return _renderClock;
            }

            // Compute step delta from local time progression
            double deltaTime = localTime - _lastLocalTime;

            // Time going backwards recovery
            if (deltaTime <= 0.0)
            {
                // Unity time should not run backwards in normal play, but if it
                // does, never rewind the remote render timeline. Rewinding a jet
                // is perceived as forward/back oscillation along velocity.
                // Retain the local high-water mark too: returning to it must not
                // count the same elapsed time a second time. A new time epoch/life
                // is an explicit Clear(), not an unscoped timestamp reset here.
                LastBufferedLeadSeconds = (float)(newestRemoteTime - _renderClock);
                return _renderClock;
            }
            _lastLocalTime = localTime;
            _lastCompStepDt = deltaTime;

            if (_adaptiveDelayEnabled)
            {
                StepAdaptiveDelay(deltaTime);
                activeDelay = _effectiveDelay;
                targetRenderTime = (double)newestRemoteTime - activeDelay;
                LastTargetRenderTime = (float)targetRenderTime;
            }

            double previousRenderClock = _renderClock;
            double error = targetRenderTime - _renderClock;
            LastRenderClockError = (float)error;
            double snapThreshold = _adaptiveDelayEnabled ? AdaptiveSnapErrorSeconds : SnapErrorSeconds;
            LastRenderClockLargeError = Math.Abs(error) > snapThreshold;

            // Hard resync only for huge errors (level-load stall, long disconnect).
            // Forward only — never rewind the timeline.
            if (LastRenderClockLargeError)
            {
                if (error > 0f)
                {
                    _renderClock = targetRenderTime;
                    LastRenderClockDelta = (float)error;
                    LastRenderClockCorrection = (float)error;
                }
                _rateIntegral = 0f;
                LastBufferedLeadSeconds = (float)(newestRemoteTime - _renderClock);
                return _renderClock;
            }

            // Integral: learns sustained data-rate mismatch → zero steady-state error.
            // Clamp step dt so a single local frame hitch cannot wind the integral up
            // (which previously caused multi-second slow-motion lag drift after a stutter).
            double integralDt = Math.Min(deltaTime, 0.05);
            if (_adaptiveDelayEnabled && _renderClock > newestRemoteTime)
            {
                // During temporary underrun/stall, relax integral gently toward 0 rather
                // than winding negative and lagging behind after packets resume.
                _rateIntegral *= Math.Exp(-integralDt / 0.5);
            }
            else
            {
                double integralError = Math.Max(-IntegralErrorLimitSeconds, Math.Min(IntegralErrorLimitSeconds, error));
                _rateIntegral += integralError * IntegralGain * integralDt;
                _rateIntegral = Math.Max(-MaxIntegralRate, Math.Min(MaxIntegralRate, _rateIntegral));
            }

            // Proportional: recovers transient lead changes. Only the excess beyond the
            // deadband contributes — the deadband hides the per-frame packet-burst
            // sawtooth so the clock can follow the learned sender rate smoothly.
            double deadband = _adaptiveDelayEnabled ? AdaptiveDeadbandSeconds : LeadErrorDeadbandSeconds;
            double pGain = _adaptiveDelayEnabled ? AdaptiveProportionalGain : ProportionalGain;
            double maxP = _adaptiveDelayEnabled ? AdaptiveMaxProportionalRate : MaxProportionalRate;
            double proportional = 0.0;
            if (Math.Abs(error) > deadband)
            {
                double excess = error > 0f
                    ? error - deadband
                    : error + deadband;
                proportional = Math.Max(-maxP, Math.Min(maxP, excess * pGain));
            }

            double rate = 1.0 + _rateIntegral + proportional;
            if (rate < 0f) rate = 0f;
            _renderClock += deltaTime * rate;

            // Guard against a single local frame freeze rocketing _renderClock far into
            // the future past the newest received sample.
            if (deltaTime > 0.12 && _renderClock > newestRemoteTime + MaxExtrapolationSeconds)
            {
                _renderClock = Math.Max(previousRenderClock, newestRemoteTime + MaxExtrapolationSeconds);
            }

            LastRenderClockRate = (float)rate;
            LastRenderClockDelta = (float)(_renderClock - previousRenderClock);
            LastRenderClockCorrection = (float)(deltaTime * (rate - 1.0));

            if (_renderClock < previousRenderClock)
            {
                _renderClock = previousRenderClock;
                LastRenderClockClampedBackward = true;
            }

            LastBufferedLeadSeconds = (float)(newestRemoteTime - _renderClock);
            return _renderClock;
        }

        private float GetNewestRemoteTime()
        {
            if (_count == 0)
                return (float)_renderClock;

            int newIdx = (_head - 1 + _capacity) % _capacity;
            return _buffer[newIdx].RemoteTimestamp;
        }

        // ════════════════════════════════════════════════════════════════
        //  Sample search (zero-allocation, two-pass scan)
        // ════════════════════════════════════════════════════════════════

        /// <summary>
        /// Find samples bracketing renderTime:
        ///   s0 → s1(before) → [renderTime] → s2(after) → s3
        /// s1/s2 bracket the render time. s0/s3 are kept for diagnostics/future curve work.
        /// All indices are into _buffer; -1 means not found.
        /// </summary>
        private void FindBracketingSamples(double renderTime, ref int i0, ref int i1, ref int i2, ref int i3)
        {
            float bestBeforeTime = float.MinValue;
            float bestAfterTime = float.MaxValue;

            // Pass 1: find s1 (latest sample at or before renderTime)
            //         and s2 (earliest sample at or after renderTime)
            for (int i = 0; i < _count; i++)
            {
                int idx = (_head - 1 - i + _capacity) % _capacity;
                float t = _buffer[idx].RemoteTimestamp;

                if (t <= renderTime && t > bestBeforeTime)
                {
                    bestBeforeTime = t;
                    i1 = idx;
                }
                if (t >= renderTime && t < bestAfterTime)
                {
                    bestAfterTime = t;
                    i2 = idx;
                }
            }

            // Pass 2: find s0 (latest sample before s1)
            //         and s3 (earliest sample after s2)
            if (i1 < 0 && i2 < 0) return;

            float bestS0Time = float.MinValue;
            float bestS3Time = float.MaxValue;

            for (int i = 0; i < _count; i++)
            {
                int idx = (_head - 1 - i + _capacity) % _capacity;
                float t = _buffer[idx].RemoteTimestamp;

                if (i1 >= 0 && t < bestBeforeTime && t > bestS0Time)
                {
                    bestS0Time = t;
                    i0 = idx;
                }
                if (i2 >= 0 && t > bestAfterTime && t < bestS3Time)
                {
                    bestS3Time = t;
                    i3 = idx;
                }
            }
        }

        // ════════════════════════════════════════════════════════════════
        //  Linear interpolation fallback (< 4 samples available)
        // ════════════════════════════════════════════════════════════════

        private InterpolationSample LinearInterpolate(int i1, int i2, double u)
        {
            ref var s1 = ref _buffer[i1];
            ref var s2 = ref _buffer[i2];
            float t = (float)u;

            InterpolationSample result;

            // Position: linear
            result.PosX = s1.PosX + (s2.PosX - s1.PosX) * u;
            result.PosY = s1.PosY + (s2.PosY - s1.PosY) * u;
            result.PosZ = s1.PosZ + (s2.PosZ - s1.PosZ) * u;

            // Rotation: slerp
            SlerpRotation(ref s1, ref s2, t,
                out result.RotX, out result.RotY, out result.RotZ, out result.RotW);

            // Scalar fields: linear lerp
            result.VelX = s1.VelX + (s2.VelX - s1.VelX) * t;
            result.VelY = s1.VelY + (s2.VelY - s1.VelY) * t;
            result.VelZ = s1.VelZ + (s2.VelZ - s1.VelZ) * t;
            result.AngVelX = s1.AngVelX + (s2.AngVelX - s1.AngVelX) * t;
            result.AngVelY = s1.AngVelY + (s2.AngVelY - s1.AngVelY) * t;
            result.AngVelZ = s1.AngVelZ + (s2.AngVelZ - s1.AngVelZ) * t;
            result.Throttle = s1.Throttle + (s2.Throttle - s1.Throttle) * t;
            result.Pitch = s1.Pitch + (s2.Pitch - s1.Pitch) * t;
            result.Roll = s1.Roll + (s2.Roll - s1.Roll) * t;
            result.Yaw = s1.Yaw + (s2.Yaw - s1.Yaw) * t;
            result.NozzleAngle = s1.NozzleAngle + (s2.NozzleAngle - s1.NozzleAngle) * t;
            result.SpeedKIAS = s1.SpeedKIAS + (s2.SpeedKIAS - s1.SpeedKIAS) * t;
            result.BrakeState = s1.BrakeState + (s2.BrakeState - s1.BrakeState) * t;

            result.Flags = t < 0.5f ? s1.Flags : s2.Flags;
            result.RemoteTimestamp = (float)(s1.RemoteTimestamp + ((double)s2.RemoteTimestamp - s1.RemoteTimestamp) * u);
            result.LocalReceiveTime = s2.LocalReceiveTime;
            result.SourceHostTime = (s1.SourceHostTime > 0.0 && s2.SourceHostTime > 0.0)
                ? s1.SourceHostTime + (s2.SourceHostTime - s1.SourceHostTime) * u
                : (s2.SourceHostTime > 0.0 ? s2.SourceHostTime : s1.SourceHostTime);

            return result;
        }

        // ════════════════════════════════════════════════════════════════
        //  Quaternion slerp (manual, zero-allocation)
        // ════════════════════════════════════════════════════════════════

        private static void SlerpRotation(
            ref InterpolationSample a, ref InterpolationSample b, float t,
            out float rx, out float ry, out float rz, out float rw)
        {
            float dot = a.RotX * b.RotX + a.RotY * b.RotY + a.RotZ * b.RotZ + a.RotW * b.RotW;

            // Ensure shortest path
            float bx = b.RotX, by = b.RotY, bz = b.RotZ, bw = b.RotW;
            if (dot < 0f)
            {
                dot = -dot;
                bx = -bx; by = -by; bz = -bz; bw = -bw;
            }

            float s0, s1;
            if (dot > 0.9995f)
            {
                // Nearly identical — normalized lerp (avoids sin(~0) instability)
                s0 = 1f - t;
                s1 = t;
            }
            else
            {
                float theta = (float)Math.Acos(dot);
                float sinTheta = (float)Math.Sin(theta);
                s0 = (float)Math.Sin((1f - t) * theta) / sinTheta;
                s1 = (float)Math.Sin(t * theta) / sinTheta;
            }

            rx = s0 * a.RotX + s1 * bx;
            ry = s0 * a.RotY + s1 * by;
            rz = s0 * a.RotZ + s1 * bz;
            rw = s0 * a.RotW + s1 * bw;

            // Normalize (safety against accumulated drift)
            float mag = (float)Math.Sqrt(rx * rx + ry * ry + rz * rz + rw * rw);
            if (mag > 0.00001f)
            {
                float inv = 1f / mag;
                rx *= inv; ry *= inv; rz *= inv; rw *= inv;
            }
            else
            {
                // Degenerate — return identity
                rx = 0f; ry = 0f; rz = 0f; rw = 1f;
            }
        }

        // ════════════════════════════════════════════════════════════════
        //  Single-sample extrapolation
        // ════════════════════════════════════════════════════════════════

        /// <summary>
        /// Extrapolate from a single sample using its velocity.
        /// Clamped tightly to prevent runaway during packet loss.
        /// </summary>
        private static InterpolationSample ExtrapolateFromSingle(ref InterpolationSample sample, double renderTime)
        {
            return ExtrapolateFromSample(ref sample, renderTime);
        }

        private static InterpolationSample ExtrapolateFromSample(ref InterpolationSample sample, double renderTime)
        {
            double dt = renderTime - sample.RemoteTimestamp;
            dt = Math.Max(0.0, Math.Min(dt, MaxExtrapolationSeconds));

            InterpolationSample result = sample;
            result.PosX += sample.VelX * dt;
            result.PosY += sample.VelY * dt;
            result.PosZ += sample.VelZ * dt;
            if (sample.SourceHostTime > 0.0)
                result.SourceHostTime = sample.SourceHostTime + dt;
            return result;
        }

        // ════════════════════════════════════════════════════════════════
        //  SOTA Adaptive Jitter Buffer & Curvature-Aware Latency Compensation
        // ════════════════════════════════════════════════════════════════

        private void UpdateAdaptiveJitter(float remoteTimestamp, float localReceiveTime)
        {
            if (!_hasPrevArrival)
            {
                _prevArrivalRemote = remoteTimestamp;
                _prevArrivalLocal = localReceiveTime;
                _hasPrevArrival = true;
                return;
            }

            float dRemote = remoteTimestamp - _prevArrivalRemote;
            float dLocal = localReceiveTime - _prevArrivalLocal;
            _prevArrivalRemote = remoteTimestamp;
            _prevArrivalLocal = localReceiveTime;

            if (dRemote <= 0.001f || dLocal < 0f)
                return;

            if (dLocal >= 0.5f || dRemote >= 0.5f)
            {
                // Outage / long stall boundary: seed mild transient safety without polluting base cadence.
                _jitterPeak = Math.Max(_jitterPeak, 0.035f);
                return;
            }

            // Track base send interval (fast downward to lock onto true cadence, gentle upward so 1 dropped packet does not skew it).
            float clampedRemote = Math.Max(0.008f, Math.Min(dRemote, 0.06f));
            float cadenceAlpha = clampedRemote < _sendIntervalEwma ? 0.20f : 0.04f;
            _sendIntervalEwma += (clampedRemote - _sendIntervalEwma) * cadenceAlpha;

            // RFC 3550 inter-arrival transit jitter: fast attack, 2.5s exponential decay.
            float transitErr = Math.Min(0.14f, Math.Abs(dLocal - dRemote));
            float jitterDecay = (float)Math.Exp(-dLocal / 2.5);
            _jitterPeak *= jitterDecay;
            if (transitErr > _jitterPeak)
                _jitterPeak += (transitErr - _jitterPeak) * 0.55f;

            // Loss gap safety margin: bump when remote timestamp skips > 1.75x base cadence, decay over 3.5s.
            float lossDecay = (float)Math.Exp(-dLocal / 3.5);
            _lossMargin *= lossDecay;
            if (dRemote > _sendIntervalEwma * 1.75f)
            {
                float gap = Math.Min(0.06f, dRemote - _sendIntervalEwma);
                if (gap > _lossMargin)
                    _lossMargin = gap;
            }
        }

        private void StepAdaptiveDelay(double deltaTime)
        {
            float desired = 2.0f * _sendIntervalEwma + 1.8f * _jitterPeak + _lossMargin;
            if (desired < _minAdaptiveDelay) desired = _minAdaptiveDelay;
            if (desired > _maxAdaptiveDelay) desired = _maxAdaptiveDelay;

            float dt = (float)Math.Min(deltaTime, 0.05);
            float diff = desired - _effectiveDelay;
            if (diff > 0f)
            {
                float maxGrow = 0.25f * dt;
                _effectiveDelay += diff > maxGrow ? maxGrow : diff;
            }
            else if (diff < 0f)
            {
                float maxShrink = 0.04f * dt;
                _effectiveDelay += (-diff) > maxShrink ? -maxShrink : diff;
            }
        }

        private InterpolationSample ApplyLatencyCompensation(
            InterpolationSample baseSample, double localTime, double currentHostTime,
            int i0, int i1, int i2)
        {
            // Repeated query at identical physics tick stays idempotent.
            if (_lastCompStepDt <= 0.0 && _hasCompOutput)
            {
                LastLatencyCompensationSeconds = (float)_smoothedLeadSec;
                LastManeuverConfidence = (float)_maneuverConfidence;
                return _lastCompSample;
            }

            double dtStep = _lastCompStepDt > 0.0 ? Math.Min(_lastCompStepDt, 0.05) : (1.0 / 60.0);

            // 1. Estimate instantaneous acceleration over a ~45-60ms multi-sample baseline
            // so 10ms velocity quantization jitter does not falsely trip the maneuver-surprise gate.
            double rawAx = 0.0, rawAy = 0.0, rawAz = 0.0;
            bool hasRawAccel = false;
            int endIdx = i2 >= 0 ? i2 : i1;
            if (endIdx >= 0 && _count >= 2)
            {
                float endT = _buffer[endIdx].RemoteTimestamp;
                int startIdx = -1;
                double bestDs = 0.0;
                for (int step = 0; step < _count; step++)
                {
                    int idx = (_head - 1 - step + _capacity) % _capacity;
                    double ds = (double)endT - _buffer[idx].RemoteTimestamp;
                    if (ds >= 0.035)
                    {
                        startIdx = idx;
                        bestDs = ds;
                        break;
                    }
                    if (ds >= 0.005 && ds > bestDs)
                    {
                        startIdx = idx;
                        bestDs = ds;
                    }
                }
                if (startIdx >= 0 && bestDs >= 0.005 && bestDs <= 0.35)
                {
                    rawAx = (_buffer[endIdx].VelX - _buffer[startIdx].VelX) / bestDs;
                    rawAy = (_buffer[endIdx].VelY - _buffer[startIdx].VelY) / bestDs;
                    rawAz = (_buffer[endIdx].VelZ - _buffer[startIdx].VelZ) / bestDs;
                    hasRawAccel = true;
                }
            }

            if (hasRawAccel)
            {
                double aMag = Math.Sqrt(rawAx * rawAx + rawAy * rawAy + rawAz * rawAz);
                if (aMag > 150.0)
                {
                    double s = 150.0 / aMag;
                    rawAx *= s; rawAy *= s; rawAz *= s;
                }

                if (!_hasAccelFilter)
                {
                    _filtAccelX = rawAx; _filtAccelY = rawAy; _filtAccelZ = rawAz;
                    _hasAccelFilter = true;
                }
                else
                {
                    // Rotate previous filtered acceleration by estimated path turn rate so
                    // steady constant-G turns have ~0 surprise while sudden G-breaks spike immediately.
                    double expAx = _filtAccelX + (_filtOmegaY * _filtAccelZ - _filtOmegaZ * _filtAccelY) * dtStep;
                    double expAy = _filtAccelY + (_filtOmegaZ * _filtAccelX - _filtOmegaX * _filtAccelZ) * dtStep;
                    double expAz = _filtAccelZ + (_filtOmegaX * _filtAccelY - _filtOmegaY * _filtAccelX) * dtStep;
                    double sx = rawAx - expAx, sy = rawAy - expAy, sz = rawAz - expAz;
                    double surprise = Math.Sqrt(sx * sx + sy * sy + sz * sz);

                    double targetConf;
                    if (surprise <= 8.0) targetConf = 1.0;
                    else if (surprise >= 32.0) targetConf = 0.25;
                    else targetConf = 1.0 - 0.75 * ((surprise - 8.0) / 24.0);

                    double confTau = targetConf < _maneuverConfidence ? 0.06 : 0.35;
                    double confAlpha = 1.0 - Math.Exp(-dtStep / confTau);
                    _maneuverConfidence += (targetConf - _maneuverConfidence) * confAlpha;

                    double accAlpha = 1.0 - Math.Exp(-dtStep / 0.035);
                    _filtAccelX += (rawAx - _filtAccelX) * accAlpha;
                    _filtAccelY += (rawAy - _filtAccelY) * accAlpha;
                    _filtAccelZ += (rawAz - _filtAccelZ) * accAlpha;
                }
            }

            // 2. Compute path curvature omega = (V x A) / |V|^2 (immune to pure aileron rolls).
            double vx = baseSample.VelX, vy = baseSample.VelY, vz = baseSample.VelZ;
            double vSq = vx * vx + vy * vy + vz * vz;
            double speed = Math.Sqrt(vSq);
            double wx = 0.0, wy = 0.0, wz = 0.0;
            if (speed > 15.0 && _hasAccelFilter)
            {
                wx = (vy * _filtAccelZ - vz * _filtAccelY) / vSq;
                wy = (vz * _filtAccelX - vx * _filtAccelZ) / vSq;
                wz = (vx * _filtAccelY - vy * _filtAccelX) / vSq;
                double wMag = Math.Sqrt(wx * wx + wy * wy + wz * wz);
                if (wMag > 1.2)
                {
                    double s = 1.2 / wMag;
                    wx *= s; wy *= s; wz *= s;
                }
            }
            _filtOmegaX = wx; _filtOmegaY = wy; _filtOmegaZ = wz;

            // 3. Packet freshness gate (smoothly disables forward lead during real UDP blackouts).
            int newestIdx = (_head - 1 + _capacity) % _capacity;
            double staleness = Math.Max(0.0, localTime - _buffer[newestIdx].LocalReceiveTime);
            double freshness = staleness <= 0.14
                ? 1.0
                : Math.Max(0.0, Math.Min(1.0, 1.0 - (staleness - 0.14) / 0.18));

            // 4. Speed gate (zero lead while parked / taxiing slowly).
            double speedFactor = Math.Max(0.0, Math.Min(1.0, (speed - 1.0) / 4.0));

            // 5. Compute and smoothly slew effective latency compensation lead time.
            double rawLag = Math.Max(0.0, Math.Min(_maxLatencyCompensationSeconds, currentHostTime - baseSample.SourceHostTime));
            double targetLead = rawLag * freshness * _maneuverConfidence * speedFactor;

            if (!_hasCompOutput)
            {
                _smoothedLeadSec = targetLead;
            }
            else
            {
                double leadAlpha = 1.0 - Math.Exp(-dtStep / 0.12);
                double desiredStep = (targetLead - _smoothedLeadSec) * leadAlpha;
                double maxUp = 0.55 * dtStep;
                double maxDown = 1.20 * dtStep;
                if (desiredStep > maxUp) desiredStep = maxUp;
                else if (desiredStep < -maxDown) desiredStep = -maxDown;
                _smoothedLeadSec = Math.Max(0.0, Math.Min(_maxLatencyCompensationSeconds, _smoothedLeadSec + desiredStep));
            }

            double dt = _smoothedLeadSec;
            LastLatencyCompensationSeconds = (float)dt;
            LastManeuverConfidence = (float)_maneuverConfidence;

            // 6. Exact constant-curvature circular-arc kinematic projection (Rodrigues integral).
            double dpX, dpY, dpZ;
            double outVx, outVy, outVz;
            double omegaMag = Math.Sqrt(wx * wx + wy * wy + wz * wz);
            if (omegaMag > 1e-4 && dt > 1e-5)
            {
                double invW = 1.0 / omegaMag;
                double ux = wx * invW, uy = wy * invW, uz = wz * invW;
                double vDotU = vx * ux + vy * uy + vz * uz;
                double vParX = vDotU * ux, vParY = vDotU * uy, vParZ = vDotU * uz;
                double vPerpX = vx - vParX, vPerpY = vy - vParY, vPerpZ = vz - vParZ;
                double cX = uy * vPerpZ - uz * vPerpY;
                double cY = uz * vPerpX - ux * vPerpZ;
                double cZ = ux * vPerpY - uy * vPerpX;

                double theta = omegaMag * dt;
                double sinT = Math.Sin(theta);
                double cosT = Math.Cos(theta);
                double sinOverW = sinT * invW;
                double oneMinusCosOverW = (1.0 - cosT) * invW;

                dpX = vParX * dt + sinOverW * vPerpX + oneMinusCosOverW * cX;
                dpY = vParY * dt + sinOverW * vPerpY + oneMinusCosOverW * cY;
                dpZ = vParZ * dt + sinOverW * vPerpZ + oneMinusCosOverW * cZ;

                outVx = vParX + cosT * vPerpX + sinT * cX;
                outVy = vParY + cosT * vPerpY + sinT * cY;
                outVz = vParZ + cosT * vPerpZ + sinT * cZ;
            }
            else
            {
                dpX = vx * dt; dpY = vy * dt; dpZ = vz * dt;
                outVx = vx; outVy = vy; outVz = vz;
            }

            // Include damped tangential acceleration for smooth speed changes.
            if (speed > 10.0 && _hasAccelFilter && dt > 1e-5 && _maneuverConfidence > 0.7)
            {
                double invSpd = 1.0 / speed;
                double vhX = vx * invSpd, vhY = vy * invSpd, vhZ = vz * invSpd;
                double aTan = _filtAccelX * vhX + _filtAccelY * vhY + _filtAccelZ * vhZ;
                aTan = Math.Max(-25.0, Math.Min(25.0, aTan)) * _maneuverConfidence;
                double halfAt2 = 0.5 * aTan * dt * dt;
                dpX += halfAt2 * vhX; dpY += halfAt2 * vhY; dpZ += halfAt2 * vhZ;
                outVx += aTan * dt * vhX; outVy += aTan * dt * vhY; outVz += aTan * dt * vhZ;
            }

            double targetPosX = baseSample.PosX + dpX;
            double targetPosY = baseSample.PosY + dpY;
            double targetPosZ = baseSample.PosZ + dpZ;

            // 7. World-space residual error smoother: zero steady-state lag, smooths abrupt G-breaks
            // without resisting real >35m blackout resync snaps.
            double outPosX = targetPosX, outPosY = targetPosY, outPosZ = targetPosZ;
            if (_hasCompOutput && _lastCompStepDt > 0.0 && _lastCompStepDt <= 0.10)
            {
                double natX = _lastCompPosX + _lastCompVelX * _lastCompStepDt;
                double natY = _lastCompPosY + _lastCompVelY * _lastCompStepDt;
                double natZ = _lastCompPosZ + _lastCompVelZ * _lastCompStepDt;
                double errX = natX - targetPosX;
                double errY = natY - targetPosY;
                double errZ = natZ - targetPosZ;
                double errMag = Math.Sqrt(errX * errX + errY * errY + errZ * errZ);
                if (errMag < 35.0)
                {
                    double decay = Math.Exp(-_lastCompStepDt / 0.075);
                    errX *= decay; errY *= decay; errZ *= decay;
                    errMag *= decay;
                    if (errMag > 6.0)
                    {
                        double clampScale = 6.0 / errMag;
                        errX *= clampScale; errY *= clampScale; errZ *= clampScale;
                        errMag = 6.0;
                    }
                    outPosX = targetPosX + errX;
                    outPosY = targetPosY + errY;
                    outPosZ = targetPosZ + errZ;
                    LastResidualCorrectionMeters = (float)errMag;
                }
            }

            // 8. Project orientation forward using world-space angular velocity.
            InterpolationSample result = baseSample;
            result.PosX = outPosX;
            result.PosY = outPosY;
            result.PosZ = outPosZ;
            result.VelX = (float)outVx;
            result.VelY = (float)outVy;
            result.VelZ = (float)outVz;

            double avX = baseSample.AngVelX, avY = baseSample.AngVelY, avZ = baseSample.AngVelZ;
            double avMag = Math.Sqrt(avX * avX + avY * avY + avZ * avZ);
            if (avMag > 1e-4 && dt > 1e-5)
            {
                if (avMag > 3.5)
                {
                    double s = 3.5 / avMag;
                    avX *= s; avY *= s; avZ *= s; avMag = 3.5;
                }
                double half = 0.5 * avMag * dt;
                double sinHalfOverMag = Math.Sin(half) / avMag;
                double dqX = avX * sinHalfOverMag;
                double dqY = avY * sinHalfOverMag;
                double dqZ = avZ * sinHalfOverMag;
                double dqW = Math.Cos(half);

                double bx = baseSample.RotX, by = baseSample.RotY, bz = baseSample.RotZ, bw = baseSample.RotW;
                double rx = dqW * bx + dqX * bw + dqY * bz - dqZ * by;
                double ry = dqW * by - dqX * bz + dqY * bw + dqZ * bx;
                double rz = dqW * bz + dqX * by - dqY * bx + dqZ * bw;
                double rw = dqW * bw - dqX * bx - dqY * by - dqZ * bz;
                double rMag = Math.Sqrt(rx * rx + ry * ry + rz * rz + rw * rw);
                if (rMag > 1e-5)
                {
                    double invR = 1.0 / rMag;
                    result.RotX = (float)(rx * invR);
                    result.RotY = (float)(ry * invR);
                    result.RotZ = (float)(rz * invR);
                    result.RotW = (float)(rw * invR);
                }
            }

            _lastCompPosX = outPosX; _lastCompPosY = outPosY; _lastCompPosZ = outPosZ;
            _lastCompVelX = outVx; _lastCompVelY = outVy; _lastCompVelZ = outVz;
            _lastCompSample = result;
            _hasCompOutput = true;
            return result;
        }
    }
}
