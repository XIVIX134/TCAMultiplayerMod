"""Offline external/native-window contract tests. Never opens a process or probe.

Run on Windows: python -B tools/TCAMP.RuntimeProbe/performance_window_tests.py
Only this new test file and --output (under window-tests-r2) may be written.
Loads exact captured source bytes; records SHA256, failures, and analytic evidence.
No expectedFailure markers: an unmet validity/cleanup contract is a real failure.
"""
import argparse
import contextlib
import copy
import hashlib
import io
import json
import math
from pathlib import Path
import sys
import types
import unittest
from unittest import mock

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[2]
OWNED = Path('C:/Users/Asser/.t3/archives/TinyCombatArenaMP/performance-measurement-2026-10-24/window-tests-r2')
SOURCES = {}
EVIDENCE = {}
OUTPUT = None
pp = driver = process_type = validity = None


def forbidden(*args, **kwargs):
    raise AssertionError('Offline test attempted a real process, memory query, or probe command')


def load_module(name, path):
    raw = path.read_bytes()
    SOURCES[str(path)] = dict(sha256=hashlib.sha256(raw).hexdigest().upper(), bytes=len(raw))
    (OUTPUT / path.name).write_bytes(raw)
    module = types.ModuleType(name)
    module.__file__ = str(path)
    exec(compile(raw, str(path), 'exec'), module.__dict__)
    return module


def mapping(offset=90, uncertainty=0, frequency=1000):
    # Two independent command brackets, before and after the measurement.
    return pp.clock_mapping([
        dict(before=offset + t - uncertainty, after=offset + t + uncertainty,
             ticks=t * frequency, frequency=frequency) for t in (1, 80)])


def native(start=10, end=70, frequency=1000, **extra):
    return dict(startTicks=start * frequency, endTicks=end * frequency,
                stopwatchFrequency=frequency, reason='duration', requestedSeconds=60,
                measuredSeconds=end-start, frozen=True, **extra)


def row(at, cpu, half=0, working=100, private=200):
    return dict(sampleBefore=at-half, sampleAfter=at+half, sampleMidpoint=at,
                cpuSeconds=cpu, workingSetBytes=working, privateBytes=private,
                coreEquivalents=1)


def samples(times=None, curve=lambda t: 10 + 2*(t-90), half=0):
    if times is None:
        times = range(98, 163)
    return [dict(monotonic=t, roles={'Host': row(t, curve(t), half)},
                 system=dict(availablePhysicalBytes=8*1024**3, idle100ns=t*100,
                             kernel100ns=t*200, user100ns=t*200)) for t in times]


def integral(segments, start, end):
    """Independent oracle: integrate a declared CPU rate, never sampled values."""
    return sum(max(0, min(end, b)-max(start, a))*rate for a, b, rate in segments)


def valid_native(mode='full', population=0, rate=0):
    """Complete synthetic native report, including honest out-of-window skew."""
    report = native(mode=mode)
    def endpoint(end):
        emitted = (480 if end else 0) if rate else 0
        return dict(clockTicks=70007 if end else 9995, frame=4600 if end else 1000,
            simulationTime=160 if end else 100, fixedTime=159.98 if end else 99.98,
            session='offline-session', match=42, state='InGame', timeScale=1,
            fixedDeltaTime=.02, requestedCap=60, actualCap=60,
            workload=dict(running=True, generation=3, rate=rate, error=None, stopReason=None,
                population=population, populationNativeAlive=population, emitted=emitted,
                observedPublished=emitted, safetyRetired=0, lostActivations=0, nativeRejected=0,
                effectiveLifetime=4, originalLifetime=8, scheduleSkipped=0))
    enabled = mode == 'full'
    report.update(boundaryStart=endpoint(False), boundaryEnd=endpoint(True),
        lowRate=dict(enabled=enabled, nativeCounts=enabled, stored=59 if enabled else 0, observed=59 if enabled else 0,
            errors=0, overflow=0, missedPeriods=0,
            samples=[dict(Error=None, WorldChanged=False, QueueChanged=False,
                          SimulationRate=1, FixedDeltaTime=.02, RequestedCap=60, ActualTargetCap=60) for _ in range(59)] if enabled else []),
        nativeDeltas=dict(valid=True, resetObserved=False, scopeChangedObserved=False) if enabled else None,
        udp=dict(enabled=enabled, transportBound=True, queueBound=True, foreignSocketSends=0,
                 ingressExceptions=0, receivedDatagrams=10, ingressAccepted=8, ingressRejected=1, ingressPendingAtFreeze=1),
        # Exact 85EE exposes four timers; NativeMatches is explicitly unsupported.
        timings={name: dict(available=name != 'NativeMatches', enabled=enabled and name != 'NativeMatches',
                            escapedExceptions=0, boundaryCrossings=0)
                 for name in ('Update', 'ApplyAndVerify', 'NativeMatches', 'TryApply', 'UpdateNativeViews')},
        methodOtherThreadCalls=0,
        frameIntervalMs=dict(observed=3598 if mode != 'off' else 0, overflow=0))
    return report


class Arithmetic(unittest.TestCase):
    def aligned(self, data=None, report=None, clock=None, role='Host'):
        return pp.aligned_summary(data if data is not None else samples(), role,
                                  report if report is not None else native(),
                                  clock if clock is not None else mapping())

    def test_exact_60_seconds_piecewise_cpu_integral(self):
        rates = [(90, 100, 8), (100, 110, .5), (110, 130, 2),
                 (130, 150, .25), (150, 160, 1), (160, 170, 7)]
        data = samples(curve=lambda t: 7+integral(rates, 90, t))
        result = self.aligned(data)
        self.assertEqual(result['nativeSeconds'], 60)
        self.assertEqual(integral(rates, 100, 160), 60)
        self.assertEqual(result['cpuSecondsInterpolated'], 60)
        self.assertEqual(result['coreEquivalents'], 1)
        self.assertEqual(result['cpuSecondsConservativeBounds'], [60, 60])
        self.assertAlmostEqual(result['totalCpuPercent'], 100/pp.os.cpu_count())
        self.assertNotEqual(pp.summarize(data, ['Host'])['roles']['Host']['coreEquivalents'], 1)
        EVIDENCE['exact60'] = dict(nativeSeconds=60, analyticCpuSeconds=60,
                                   measuredCpuSeconds=result['cpuSecondsInterpolated'])

    def test_serial_peer_sampling_skew_uses_each_role_timestamp(self):
        data = samples()
        # Client is sampled and begins its native window .375 seconds after Host.
        for sample in data:
            t = sample['monotonic'] + .375
            sample['roles']['Client'] = row(t, 3*(t-90)+.01*(t-90)**2)
        # Boundaries on the client's own sample grid give exact analytic integral.
        result = self.aligned(data, native(10.375, 70.375), mapping(), 'Client')
        exact = 3*60+.01*((160.375-90)**2-(100.375-90)**2)
        self.assertAlmostEqual(result['cpuSecondsInterpolated'], exact)
        self.assertEqual(result['externalStart'], 100.375)
        # A wrapper timestamp substituted for the per-role one would be biased.
        wrong = copy.deepcopy(data)
        for sample in wrong:
            r = sample['roles']['Client']
            r.update(sampleBefore=sample['monotonic'], sampleAfter=sample['monotonic'], sampleMidpoint=sample['monotonic'])
        biased = self.aligned(wrong, native(10.375, 70.375), mapping(), 'Client')
        self.assertAlmostEqual(biased['cpuSecondsInterpolated']-exact, .45)
        EVIDENCE['serialPeerSkew'] = dict(analyticCpuSeconds=exact, correctedCpuSeconds=result['cpuSecondsInterpolated'],
                                         wrapperTimestampBiasSeconds=biased['cpuSecondsInterpolated']-exact)

    def test_peer_native_epoch_is_independent(self):
        result = self.aligned(report=native(100010, 100070), clock=mapping(-99910))
        self.assertEqual((result['externalStart'], result['externalEnd']), (100, 160))
        self.assertEqual(result['cpuSecondsInterpolated'], 120)

    def test_noninteger_endpoints_linear_interpolation(self):
        result = self.aligned(report=native(10.25, 70.25))
        self.assertEqual(result['cpuSecondsInterpolated'], 120)
        self.assertEqual(result['cpuSecondsConservativeBounds'], [118, 122])
        self.assertEqual(result['endpointBrackets']['start'], dict(before=100, after=101, spanSeconds=1))

    def test_adversarial_bursts_show_interpolation_error_and_finite_bounds(self):
        def cumulative(t):
            return 10+sum(amount for at, amount in [(100.1, 2), (160.1, 3), (160.9, 5)] if at <= t)
        result = self.aligned(samples(curve=cumulative), native(10.25, 70.25))
        exact = 3  # Only the 160.1-second burst lies in [100.25, 160.25].
        self.assertEqual(result['cpuSecondsInterpolated'], 3.5)
        self.assertEqual(result['cpuSecondsConservativeBounds'], [0, 10])
        self.assertLessEqual(result['cpuSecondsConservativeBounds'][0], exact)
        self.assertLessEqual(exact, result['cpuSecondsConservativeBounds'][1])
        EVIDENCE['burstOracle'] = dict(analyticCpuSeconds=exact, interpolatedCpuSeconds=3.5,
                                       interpolationErrorSeconds=.5, conservativeBounds=[0, 10])

    def test_finite_error_bound_for_unknown_read_time_and_clock_offset(self):
        rates = [(90, 100.1, .25), (100.1, 100.9, 4), (100.9, 124, 1),
                 (124, 125.5, 4), (125.5, 159.85, .75), (159.85, 160.7, 4), (160.7, 170, .5)]
        max_width = max_error = 0
        cases = 0
        for phase in (0, .25, .5, .75):
            for read_sign in (-1, 0, 1):
                half, uncertainty = .05, .125
                data = samples([98+phase+i for i in range(65)],
                    curve=lambda t: 30+integral(rates, 90, t+read_sign*half), half=half)
                result = self.aligned(data, native(10.25, 70.25), mapping(90, uncertainty))
                lo, hi = result['cpuSecondsConservativeBounds']
                # Outward rounding can add <2 periods per endpoint, plus brackets.
                independent_width_limit = 2*4*(2+2*uncertainty+2*half)
                self.assertTrue(all(math.isfinite(v) for v in (lo, hi)))
                self.assertLessEqual(hi-lo, independent_width_limit+1e-9)
                for i in range(17):
                    offset = 90-uncertainty+2*uncertainty*i/16
                    exact = integral(rates, 10.25+offset, 70.25+offset)
                    self.assertLessEqual(lo, exact+1e-9)
                    self.assertGreaterEqual(hi, exact-1e-9)
                    self.assertLessEqual(abs(result['cpuSecondsInterpolated']-exact), independent_width_limit+1e-9)
                    max_error = max(max_error, abs(result['cpuSecondsInterpolated']-exact))
                    cases += 1
                max_width = max(max_width, hi-lo)
        EVIDENCE['finiteBoundSweep'] = dict(cases=cases, maximumCpuRate=4,
            independentWidthLimitSeconds=independent_width_limit, maximumObservedWidthSeconds=max_width,
            maximumInterpolationErrorSeconds=max_error, oracle='Analytic integral of supplied piecewise CPU rates')

    def test_memory_excludes_brackets_crossing_uncertain_boundaries(self):
        data = samples(half=.05)
        for s in data:
            r = s['roles']['Host']
            if s['monotonic'] <= 100 or s['monotonic'] >= 160:
                r.update(privateBytes=999999, workingSetBytes=888888)
            else:
                r.update(privateBytes=s['monotonic']*2, workingSetBytes=s['monotonic'])
        result = self.aligned(data, clock=mapping(90, .125))
        self.assertEqual(result['memorySamples'], 59)
        self.assertEqual(result['workingSetBytesDistribution'], dict(min=101, p50=130, p95=157, max=159))
        self.assertEqual(result['privateBytesDistribution'], dict(min=202, p50=260, p95=314, max=318))
        self.assertEqual(result['privateBytesChangeSampled'], 116)

    def test_off_and_full_use_identical_boundary_contract(self):
        off = self.aligned(report=native(10.25, 70.25, mode='off'))
        full = self.aligned(report=native(10.25, 70.25, mode='full'))
        self.assertEqual(off, full)

    def test_no_memory_sample_fully_inside_is_rejected(self):
        with self.assertRaisesRegex(ValueError, 'memory'):
            self.aligned(samples([99, 161]))

    def test_empty_or_single_sample_is_rejected(self):
        for data in ([], samples([99])):
            with self.subTest(rows=len(data)), self.assertRaises(ValueError):
                self.aligned(data)


class Clock(unittest.TestCase):
    def test_before_after_intersection_not_union(self):
        observations = [dict(before=101.8, after=102.4, ticks=2000, frequency=1000),
                        dict(before=170.1, after=170.2, ticks=70000, frequency=1000)]
        result = pp.clock_mapping(observations)
        self.assertAlmostEqual(result['offsetLower'], 100.1)
        self.assertAlmostEqual(result['offsetUpper'], 100.2)
        self.assertAlmostEqual(result['offsetMidpoint'], 100.15)
        self.assertAlmostEqual(result['uncertaintySeconds'], .05)

    def test_touching_brackets_produce_exact_mapping(self):
        observations = [dict(before=101, after=102, ticks=1000, frequency=1000),
                        dict(before=172, after=173, ticks=71000, frequency=1000)]
        result = pp.clock_mapping(observations)
        self.assertEqual(result['uncertaintySeconds'], 0)
        self.assertEqual(result['offsetMidpoint'], 101)

    def test_nonoverlapping_before_after_detects_drift(self):
        with self.assertRaisesRegex(ValueError, 'drift'):
            pp.clock_mapping([dict(before=101, after=101.01, ticks=1000, frequency=1000),
                              dict(before=170.1, after=170.11, ticks=70000, frequency=1000)])

    def test_changed_frequency_is_rejected(self):
        with self.assertRaises(ValueError):
            pp.clock_mapping([dict(before=101, after=102, ticks=1000, frequency=1000),
                              dict(before=170, after=171, ticks=140000, frequency=2000)])

    def test_missing_calibration_is_rejected(self):
        with self.assertRaises(ValueError):
            pp.clock_mapping([])


def add_rejection_tests():
    def clock_case(field, value):
        def test(self):
            observation = dict(before=101, after=102, ticks=1000, frequency=1000)
            observation[field] = value
            with self.assertRaises(ValueError):
                pp.clock_mapping([observation])
        return test
    for label, field, value in [('zero_frequency', 'frequency', 0), ('negative_frequency', 'frequency', -1),
        ('reversed_bracket', 'after', 100), ('nan_before', 'before', float('nan')),
        ('infinite_after', 'after', float('inf')), ('nan_ticks', 'ticks', float('nan')),
        ('infinite_frequency', 'frequency', float('inf'))]:
        setattr(Clock, 'test_reject_'+label, clock_case(field, value))

    def alignment_case(label):
        def test(self):
            data, report, clock = samples(), native(), mapping()
            if label == 'left_truncation':
                data = data[3:]
            elif label == 'right_truncation':
                data = data[:-3]
            elif label == 'clock_uncertainty_left_truncation':
                data, clock = samples(range(100, 164)), mapping(90, .2)
            elif label == 'clock_uncertainty_right_truncation':
                data, clock = samples(range(97, 161)), mapping(90, .2)
            elif label == 'early_stop':
                report['reason'] = 'command'
            elif label == 'zero_window':
                report['endTicks'] = report['startTicks']
            elif label == 'reverse_window':
                report['endTicks'] = report['startTicks']-1
            elif label == 'report_frequency_mismatch':
                report['stopwatchFrequency'] = 2000
            elif label == 'decreasing_cpu':
                data[10]['roles']['Host']['cpuSeconds'] = 0
            elif label == 'duplicate_time':
                data[10]['roles']['Host']['sampleMidpoint'] = data[9]['roles']['Host']['sampleMidpoint']
            elif label == 'decreasing_recorded_time':
                # Real recorder append order reversed, CPU stays constant: sorting must not hide it.
                data = samples(curve=lambda t: 5)
                data[10], data[11] = data[11], data[10]
            elif label == 'reversed_sample_bracket':
                data[10]['roles']['Host'].update(sampleBefore=109, sampleAfter=107)
            elif label == 'midpoint_outside_bracket':
                data[10]['roles']['Host'].update(sampleBefore=109, sampleAfter=110)
            elif label == 'nan_cpu':
                data[10]['roles']['Host']['cpuSeconds'] = float('nan')
            elif label == 'infinite_cpu':
                data[-1]['roles']['Host']['cpuSeconds'] = float('inf')
            elif label == 'nan_sample_time':
                data[10]['roles']['Host']['sampleMidpoint'] = float('nan')
            with self.assertRaises(ValueError):
                self.aligned(data, report, clock)
        return test
    for label in ('left_truncation', 'right_truncation', 'clock_uncertainty_left_truncation',
                  'clock_uncertainty_right_truncation', 'early_stop', 'zero_window', 'reverse_window',
                  'report_frequency_mismatch', 'decreasing_cpu', 'duplicate_time',
                  'decreasing_recorded_time', 'reversed_sample_bracket', 'midpoint_outside_bracket',
                  'nan_cpu', 'infinite_cpu', 'nan_sample_time'):
        setattr(Arithmetic, 'test_reject_'+label, alignment_case(label))


class Flow(unittest.TestCase):
    def fake_window(self, mode='full', failure=None, interrupt=RuntimeError, configured_hooks=None):
        events = []
        owner = driver.Benchmark.__new__(driver.Benchmark)
        owner.options = types.SimpleNamespace(seconds=60)
        owner.root, owner.roles, owner.receipts = OUTPUT, ['Host'], []
        owner.result, owner.entities = dict(windows=[]), []
        owner.save = lambda: events.append('save')
        owner.log_offsets = lambda: {}
        def call_all(action, **kw):
            event = action+':'+kw.get('op', '')
            events.append(event)
            if failure == event:
                raise interrupt('injected '+event)
            if action == 'performance' and kw['op'] == 'report':
                return {'Host': valid_native(mode)}
            if action == 'performance' and kw['op'] == 'configure':
                enabled = mode == 'full'
                return {'Host': dict(mode=mode, methodTimings=enabled, udp=enabled,
                    nativeCounts=enabled, hooksInstalled=enabled if configured_hooks is None else configured_hooks)}
            return {'Host': {}}
        owner.all = call_all
        def calibrate(role):
            events.append('calibrate')
            if failure == 'after_calibration' and events.count('calibrate') == 2:
                raise interrupt('injected after calibration')
            return mapping()['observations']
        owner.calibrate = calibrate
        def pause(seconds):
            event = 'pause:'+str(seconds)
            events.append(event)
            if failure == event:
                raise interrupt('injected '+event)
        owner.pause = pause
        class FakeRecorder:
            def __init__(self, *args, **kw):
                self.samples, self.cpu_seconds = samples(), .001
            def start(self):
                events.append('recorder.start')
                if failure == 'recorder.start':
                    raise interrupt('injected recorder.start')
                return self
            def check(self):
                events.append('recorder.check')
                if failure == 'recorder.check':
                    raise interrupt('injected recorder.check')
            def stop(self):
                events.append('recorder.stop')
        with mock.patch.object(driver, 'Recorder', FakeRecorder), contextlib.redirect_stdout(io.StringIO()):
            try:
                owner.window('offline-test', mode)
            except BaseException as error:
                return events, owner.result['windows'][0], error
        return events, owner.result['windows'][0], None

    def test_recorder_spans_arming_and_after_calibration(self):
        events, result, error = self.fake_window()
        self.assertIsNone(error)
        self.assertLess(events.index('recorder.start'), events.index('performance:start'))
        self.assertLess(events.index('performance:report'), events.index('recorder.stop'))
        self.assertLess(max(i for i, e in enumerate(events) if e == 'calibrate'), events.index('recorder.stop'))
        self.assertEqual(result['external']['roles']['Host']['nativeSeconds'], 60)
        self.assertEqual(result['externalCapture']['seconds'], 64)
        self.assertTrue(result['complete'])

    def test_off_and_full_driver_paths_use_same_arithmetic(self):
        off_events, off, off_error = self.fake_window('off')
        full_events, full, full_error = self.fake_window('full')
        self.assertIsNone(off_error)
        self.assertIsNone(full_error)
        self.assertEqual(off_events, full_events)
        self.assertEqual(off['external'], full['external'])

    def test_off_configuration_installed_hooks_cannot_pass_final_gate(self):
        events, result, error = self.fake_window('off', configured_hooks=True)
        self.assertIsInstance(error, AssertionError)
        self.assertFalse(result.get('numericallyValid', False))
        self.assertIn('recorder.stop', events)

    def test_clock_calibration_actually_brackets_role_command(self):
        owner = driver.Benchmark.__new__(driver.Benchmark)
        observed = []
        def call(role, action, **kw):
            observed.append((role, action, kw))
            return dict(clockTicks=123456, clockFrequency=1000)
        owner.call = call
        with mock.patch.object(driver.time, 'perf_counter', side_effect=[10, 10.2, 12, 12.1]):
            result = owner.calibrate('Client', count=2)
        self.assertEqual(result, [dict(before=10, after=10.2, ticks=123456, frequency=1000),
                                  dict(before=12, after=12.1, ticks=123456, frequency=1000)])
        self.assertEqual(observed, [('Client', 'performance', {'op': 'status'})]*2)

    def test_recorder_start_timeout_signals_stop_and_joins(self):
        recorder = pp.Recorder([], OUTPUT/'unused.jsonl')
        recorder.thread = mock.Mock()
        recorder.ready = mock.Mock()
        recorder.ready.wait.return_value = False
        with self.assertRaises(TimeoutError):
            recorder.start()
        self.assertTrue(recorder.stop_event.is_set(), 'A timed-out sampler must be signalled to stop')
        recorder.thread.join.assert_called()

    def test_recorder_start_interruption_signals_stop_and_joins(self):
        recorder = pp.Recorder([], OUTPUT/'unused.jsonl')
        recorder.thread = mock.Mock()
        recorder.ready = mock.Mock()
        recorder.ready.wait.side_effect = KeyboardInterrupt('injected readiness interruption')
        with self.assertRaises(KeyboardInterrupt):
            recorder.start()
        self.assertTrue(recorder.stop_event.is_set())
        recorder.thread.join.assert_called()

    def test_process_path_validation_failure_closes_acquired_handle(self):
        kernel = types.SimpleNamespace(OpenProcess=mock.Mock(return_value=123), CloseHandle=mock.Mock())
        def image_name(handle, flags, buffer, length):
            buffer.value = 'C:/fake/actual.exe'
            return 1
        kernel.QueryFullProcessImageNameW = image_name
        with mock.patch.object(pp, 'K', kernel):
            with self.assertRaisesRegex(RuntimeError, 'path differs'):
                process_type(dict(Pid=0, Path='C:/fake/expected.exe'))
        kernel.CloseHandle.assert_called_once_with(123)

    def test_process_start_validation_failure_closes_acquired_handle(self):
        kernel = types.SimpleNamespace(OpenProcess=mock.Mock(return_value=123), CloseHandle=mock.Mock())
        def image_name(handle, flags, buffer, length):
            buffer.value = 'C:/fake/actual.exe'
            return 1
        kernel.QueryFullProcessImageNameW = image_name
        with mock.patch.object(pp, 'K', kernel), mock.patch.object(pp, 'times', return_value=[11644473600*10**7, 0, 0, 0]):
            with self.assertRaisesRegex(RuntimeError, 'start time differs'):
                process_type(dict(Pid=0, Path='C:/fake/actual.exe', StartedUtc='1970-01-01T00:00:10+00:00'))
        kernel.CloseHandle.assert_called_once_with(123)

    def test_partial_process_initialization_closes_already_opened_handle(self):
        opened = []
        class FakeProcess:
            def __init__(self, receipt):
                if receipt['Role'] == 'Client':
                    raise RuntimeError('injected second open failure')
                self.closed = False
                opened.append(self)
            def close(self):
                self.closed = True
        recorder = pp.Recorder([dict(Role='Host'), dict(Role='Client')], OUTPUT/'unused.jsonl')
        with mock.patch.object(pp, 'Process', FakeProcess):
            recorder._run()
        self.assertIn('second open failure', recorder.error)
        self.assertTrue(opened[0].closed, 'First handle must close if a later process constructor fails')

    def test_sample_exception_closes_all_handles_and_records_failure(self):
        opened = []
        class FakeProcess:
            def __init__(self, receipt):
                self.closed = False
                opened.append(self)
            def sample(self, now):
                raise RuntimeError('injected sample failure')
            def close(self):
                self.closed = True
        recorder = pp.Recorder([dict(Role='Host'), dict(Role='Client')], OUTPUT/'fake-recorder-failure.jsonl')
        with mock.patch.object(pp, 'Process', FakeProcess):
            recorder._run()
        self.assertEqual(len(opened), 2)
        self.assertTrue(all(p.closed for p in opened))
        self.assertTrue(recorder.ready.is_set())
        with self.assertRaisesRegex(RuntimeError, 'sample failure'):
            recorder.check()


def add_flow_tests():
    def case(stage, exception):
        def test(self):
            events, result, error = self.fake_window(failure=stage, interrupt=exception)
            self.assertIsInstance(error, exception)
            self.assertEqual(events.count('recorder.stop'), 1)
            self.assertNotIn('complete', result)
        return test
    for stage in ('pause:2', 'performance:start', 'pause:67', 'recorder.check',
                  'performance:report', 'after_calibration'):
        for exception in (RuntimeError, KeyboardInterrupt):
            setattr(Flow, 'test_finally_'+stage.replace(':', '_').replace('.', '_')+'_'+exception.__name__, case(stage, exception))


class NativeValidity(unittest.TestCase):
    def test_full_accepts_documented_unavailable_nativematches_timer(self):
        report = valid_native()
        unsupported = report['timings']['NativeMatches']
        self.assertFalse(unsupported['available'])
        self.assertFalse(unsupported['enabled'])
        for name in ('Update', 'UpdateNativeViews', 'ApplyAndVerify', 'TryApply'):
            self.assertTrue(report['timings'][name]['available'])
            self.assertTrue(report['timings'][name]['enabled'])
        result = validity.validate_native(report, 'full', 60)
        self.assertTrue(result['numericallyValid'], result)
        self.assertEqual(result['errors'], [])
        self.assertEqual(result['logAdjudication'], 'pending')
        self.assertEqual(result['methodTimingCoverage']['NativeMatches'], 'unavailable')

    def test_deadline_crossing_limits_only_affected_timer_coverage(self):
        clean = valid_native()
        crossed = copy.deepcopy(clean)
        crossed['timings']['Update']['boundaryCrossings'] = 3
        baseline = validity.validate_native(clean, 'full', 60)
        result = validity.validate_native(crossed, 'full', 60)
        self.assertTrue(baseline['numericallyValid'], baseline)
        self.assertTrue(result['numericallyValid'], result)
        self.assertEqual(result['errors'], [])
        self.assertEqual(baseline['methodTimingCoverage']['Update'], 'complete-recorded-calls')
        self.assertEqual(result['methodTimingCoverage']['Update'], 'coverage-limited')
        self.assertEqual(result['methodTimingCoverage']['UpdateNativeViews'], 'complete-recorded-calls')
        self.assertEqual(result['methodTimingCoverage']['NativeMatches'], 'unavailable')
        self.assertEqual(crossed['timings']['Update']['boundaryCrossings'], 3)
        external = pp.aligned_summary(samples(), 'Host', crossed, mapping())
        self.assertEqual(external, pp.aligned_summary(samples(), 'Host', clean, mapping()))
        self.assertEqual(external['cpuSecondsInterpolated'], 120)
        self.assertEqual(external['coreEquivalents'], 2)
        self.assertEqual(external['cpuSecondsConservativeBounds'], [120, 120])
        self.assertEqual(external['workingSetBytesDistribution'], dict(min=100, p50=100, p95=100, max=100))
        self.assertEqual(external['privateBytesDistribution'], dict(min=200, p50=200, p95=200, max=200))
        self.assertEqual(crossed['udp'], clean['udp'])
        self.assertEqual(crossed['udp']['receivedDatagrams'], 10)
        self.assertEqual(result['achievedCadence'], baseline['achievedCadence'])
        self.assertAlmostEqual(result['achievedCadence']['updatesPerSecond'], 3600/60.012)
        EVIDENCE['deadlineCrossingControl'] = dict(excludedUpdateCalls=3, numericallyValid=True,
            affectedTimerCoverage=result['methodTimingCoverage']['Update'],
            unaffectedTimerCoverage=result['methodTimingCoverage']['UpdateNativeViews'],
            cpuSeconds=external['cpuSecondsInterpolated'], cpuBounds=external['cpuSecondsConservativeBounds'],
            receivedDatagrams=crossed['udp']['receivedDatagrams'], cadenceUnchanged=True, memoryUnchanged=True)

    def test_deadline_crossing_does_not_hide_genuine_window_failure(self):
        for cause in ('early-stop', 'scope-reset', 'escaped-exception'):
            with self.subTest(cause=cause):
                report = valid_native()
                report['timings']['Update']['boundaryCrossings'] = 3
                if cause == 'early-stop':
                    report['reason'] = 'command'
                elif cause == 'scope-reset':
                    report['nativeDeltas'].update(valid=False, scopeChangedObserved=True)
                else:
                    report['timings']['Update']['escapedExceptions'] = 1
                result = validity.validate_native(report, 'full', 60)
                self.assertFalse(result['numericallyValid'], result)
                self.assertTrue(result['errors'])
                self.assertEqual(report['timings']['Update']['boundaryCrossings'], 3)

    def test_full_complete_report_accepted_with_log_gate_pending(self):
        result = validity.validate_native(valid_native(), 'full', 60)
        self.assertTrue(result['numericallyValid'], result)
        self.assertEqual(result['errors'], [])
        self.assertEqual(result['logAdjudication'], 'pending')
        cadence = result['achievedCadence']
        self.assertAlmostEqual(cadence['endpointSeconds'], 60.012)
        self.assertEqual(cadence['updateCallbacks'], 3600)
        self.assertAlmostEqual(cadence['updatesPerSecond'], 3600/60.012)
        self.assertEqual(cadence['startSkewMs'], 5)
        self.assertEqual(cadence['endSkewMs'], 7)

    def test_off_accepts_passive_endpoints_without_per_frame_metrics(self):
        result = validity.validate_native(valid_native('off'), 'off', 60)
        self.assertTrue(result['numericallyValid'], result)
        self.assertIsNotNone(result['achievedCadence'])

    def test_interval_mode_accepts_observed_intervals(self):
        result = validity.validate_native(valid_native('interval'), 'interval', 60)
        self.assertTrue(result['numericallyValid'], result)

    def test_population_zero_is_valid_when_intentionally_zero(self):
        for rate in (0, 8):
            with self.subTest(rate=rate):
                result = validity.validate_native(valid_native(population=0, rate=rate), 'full', 60,
                                                  workload=dict(rate=rate), expected_population=0)
                self.assertTrue(result['numericallyValid'], result)

    def test_nonzero_population_and_births_are_valid(self):
        result = validity.validate_native(valid_native(population=8, rate=8), 'full', 60,
                                          workload=dict(rate=8), expected_population=8)
        self.assertTrue(result['numericallyValid'], result)

    def test_slow_cadence_and_skipped_emissions_remain_measured_outcomes(self):
        report = valid_native(population=8, rate=8)
        report['boundaryEnd']['frame'] = 2200
        report['boundaryEnd']['simulationTime'] = 120
        report['boundaryEnd']['fixedTime'] = 119.98
        report['boundaryEnd']['workload'].update(emitted=160, observedPublished=160, scheduleSkipped=320)
        report['lowRate']['missedPeriods'] = 2
        result = validity.validate_native(report, 'full', 60, workload=dict(rate=8), expected_population=8)
        self.assertTrue(result['numericallyValid'], result)
        self.assertAlmostEqual(result['achievedCadence']['updatesPerSecond'], 1200/60.012)


def add_validity_tests():
    # One changed observation per test, always starting from an accepted control.
    cases = [
        ('off_missing_start_endpoint', 'off', False, [('boundaryStart', None)]),
        ('off_missing_end_endpoint', 'off', False, [('boundaryEnd', None)]),
        ('partial_duration', 'full', False, [('measuredSeconds', 59)]),
        ('manual_stop', 'full', False, [('reason', 'command')]),
        ('changed_mode', 'full', False, [('mode', 'off')]),
        ('session_change', 'off', False, [('boundaryEnd.session', 'other')]),
        ('match_change', 'off', False, [('boundaryEnd.match', 43)]),
        ('flight_exit', 'off', False, [('boundaryEnd.state', 'ClientLobby')]),
        ('simulation_scale_change', 'off', False, [('boundaryEnd.timeScale', .5)]),
        ('fixed_pacing_change', 'off', False, [('boundaryEnd.fixedDeltaTime', .04)]),
        ('requested_cap_change', 'off', False, [('boundaryEnd.requestedCap', 30)]),
        ('actual_cap_change', 'off', False, [('boundaryEnd.actualCap', 30)]),
        ('no_frame_progress', 'off', False, [('boundaryEnd.frame', 1000)]),
        ('no_simulation_progress', 'off', False, [('boundaryEnd.simulationTime', 100)]),
        ('no_fixed_progress', 'off', False, [('boundaryEnd.fixedTime', 99.98)]),
        ('endpoint_start_inside_window', 'off', False, [('boundaryStart.clockTicks', 10005)]),
        ('endpoint_end_inside_window', 'off', False, [('boundaryEnd.clockTicks', 69995)]),
        ('guard_stop', 'full', True, [('boundaryEnd.workload.running', False), ('boundaryEnd.workload.stopReason', 'time-scale-changed')]),
        ('guard_reason_without_error', 'full', True, [('boundaryEnd.workload.stopReason', 'source-life-changed')]),
        ('workload_error', 'full', True, [('boundaryEnd.workload.error', 'injected native failure')]),
        ('lost_activation', 'full', True, [('boundaryEnd.workload.lostActivations', 1)]),
        ('safety_retirement', 'full', True, [('boundaryEnd.workload.safetyRetired', 1)]),
        ('native_rejection', 'full', True, [('boundaryEnd.workload.nativeRejected', 1)]),
        ('changed_generation', 'full', True, [('boundaryEnd.workload.generation', 4)]),
        ('changed_generation_rate', 'full', True, [('boundaryEnd.workload.rate', 16)]),
        ('emitted_publication_mismatch', 'full', True, [('boundaryEnd.workload.observedPublished', 479)]),
        ('no_positive_rate_births', 'full', True, [('boundaryEnd.workload.emitted', 0), ('boundaryEnd.workload.observedPublished', 0)]),
        ('excess_native_lifetime', 'full', True, [('boundaryEnd.workload.effectiveLifetime', 9)]),
        ('native_population_missing_one', 'full', True, [('boundaryEnd.workload.populationNativeAlive', 7)]),
        ('vacuous_population_when_eight_intended', 'full', True, [
            ('boundaryStart.workload.population', 0), ('boundaryStart.workload.populationNativeAlive', 0),
            ('boundaryEnd.workload.population', 0), ('boundaryEnd.workload.populationNativeAlive', 0)]),
        ('full_observer_error', 'full', False, [('lowRate.errors', 1)]),
        ('full_observer_overflow', 'full', False, [('lowRate.overflow', 1)]),
        ('full_observer_disabled', 'full', False, [('lowRate.enabled', False)]),
        ('full_native_counts_disabled', 'full', False, [('lowRate.nativeCounts', False)]),
        ('full_samples_absent', 'full', False, [('lowRate.stored', 0), ('lowRate.samples', [])]),
        ('full_counter_reset', 'full', False, [('nativeDeltas.valid', False), ('nativeDeltas.resetObserved', True)]),
        ('full_scope_change', 'full', False, [('nativeDeltas.valid', False), ('nativeDeltas.scopeChangedObserved', True)]),
        ('full_udp_unbound', 'full', False, [('udp.transportBound', False)]),
        ('full_queue_unbound', 'full', False, [('udp.queueBound', False)]),
        ('full_foreign_socket', 'full', False, [('udp.foreignSocketSends', 1)]),
        ('full_ingress_error', 'full', False, [('udp.ingressExceptions', 1)]),
        ('full_ingress_accounting_mismatch', 'full', False, [('udp.receivedDatagrams', 11)]),
        ('full_timing_exception', 'full', False, [('timings.Update.escapedExceptions', 1)]),
        ('full_omitted_other_thread_calls', 'full', False, [('methodOtherThreadCalls', 1)]),
        ('full_frame_coverage_absent', 'full', False, [('frameIntervalMs.observed', 0)]),
        ('full_frame_overflow', 'full', False, [('frameIntervalMs.overflow', 1)]),
        ('interval_frame_coverage_absent', 'interval', False, [('frameIntervalMs.observed', 0)]),
        ('full_requested_method_unavailable', 'full', False, [('timings.UpdateNativeViews.available', False), ('timings.UpdateNativeViews.enabled', False)]),
        ('full_method_coverage_absent', 'full', False, [('timings', {})]),
        ('full_missing_samples_despite_stored_claim', 'full', False, [('lowRate.samples', [])]),
        ('off_udp_hook_enabled', 'off', False, [('udp.enabled', True)]),
        ('off_low_rate_hook_enabled', 'off', False, [('lowRate.enabled', True)]),
        ('off_method_hook_enabled', 'off', False, [('timings.Update.enabled', True)]),
    ]
    def make_case(mode, workload, edits):
        def test(self):
            report = valid_native(mode, population=8 if workload else 0, rate=8 if workload else 0)
            for dotted, value in edits:
                target = report
                parts = dotted.split('.')
                for part in parts[:-1]:
                    target = target[part]
                target[parts[-1]] = value
            result = validity.validate_native(report, mode, 60, dict(rate=8) if workload else None,
                                              expected_population=8 if workload else 0)
            self.assertFalse(result['numericallyValid'], result)
            self.assertTrue(result['errors'])
        return test
    for label, mode, workload, edits in cases:
        setattr(NativeValidity, 'test_reject_'+label, make_case(mode, workload, edits))
    def sample_case(field, value):
        def test(self):
            report = valid_native()
            report['lowRate']['samples'][25][field] = value
            result = validity.validate_native(report, 'full', 60)
            self.assertFalse(result['numericallyValid'], result)
        return test
    for field, value in [('Error', 'snapshot failed'), ('WorldChanged', True), ('QueueChanged', True),
                         ('SimulationRate', .5), ('FixedDeltaTime', .1), ('ActualTargetCap', 30)]:
        setattr(NativeValidity, 'test_reject_full_sample_'+field, sample_case(field, value))


def frozen_mismatch_proof():
    frozen = OWNED.parent/'probe-cut-01/tools/TCAMP.RuntimeProbe/native_performance.py'
    if not frozen.is_file():
        return dict(available=False)
    raw = frozen.read_bytes()
    source = raw.decode('utf-8-sig')
    # Numerical schedule is an explicit synthetic counterexample, not a native run.
    assert 'self.pause(4.5)' in source and 'startDelaySeconds=4' in source and 'sample_window(' in source
    schedule = []
    last_ack, handle_delay = 10.2, .03
    external_start = last_ack+4.5+handle_delay
    for role, arm_at in [('Host', 10), ('Client', 10.2)]:
        start, end = arm_at+4, arm_at+4+60
        missing, tail = external_start-start, external_start+60-end
        # 2 cores for the first second, 1 core thereafter, idle after native end.
        rates = [(start, start+1, 2), (start+1, end, 1)]
        exact, external = integral(rates, start, end), integral(rates, external_start, external_start+60)
        schedule.append(dict(role=role, nativeStart=start, nativeEnd=end, externalStart=external_start,
                             externalEnd=external_start+60, missingHeadSeconds=missing, extraTailSeconds=tail,
                             analyticNativeCpuSeconds=exact, oldExternalCpuSeconds=external,
                             cpuUndercountSeconds=exact-external))
    return dict(available=True, source=str(frozen), sha256=hashlib.sha256(raw).hexdigest().upper(),
                synthetic=True, caveat='Explicit legal schedule; does not assert measured native timing or a universal minimum skew.', roles=schedule)


class Result(unittest.TextTestResult):
    def __init__(self, *args, **kw):
        super().__init__(*args, **kw)
        self.successes = []
    def addSuccess(self, test):
        super().addSuccess(test)
        self.successes.append(test.id())


def main():
    global OUTPUT, pp, driver, process_type, validity
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output', type=Path)
    opts = parser.parse_args()
    if opts.output is None:
        index = 1
        while (OWNED/('run-%02d' % index)).exists():
            index += 1
        opts.output = OWNED/('run-%02d' % index)
    OUTPUT = opts.output.resolve()
    if not OUTPUT.is_relative_to(OWNED.resolve()):
        parser.error('Output must remain under the exclusively owned window-tests-r2 directory')
    OUTPUT.mkdir(parents=True, exist_ok=False)
    pp = load_module('performance_process', ROOT/'tools/TCAMP.RuntimeProbe/performance_process.py')
    sys.modules['performance_process'] = pp
    probe = types.ModuleType('probe')
    probe.command = forbidden
    sys.modules['probe'] = probe
    # No accidental WinAPI sampling is possible in this test runner.
    process_type = pp.Process
    pp.Process = forbidden
    pp.memory = forbidden
    validity = load_module('performance_validity', ROOT/'tools/TCAMP.RuntimeProbe/performance_validity.py')
    sys.modules['performance_validity'] = validity
    driver = load_module('offline_native_performance', ROOT/'tools/TCAMP.RuntimeProbe/native_performance.py')
    driver.command = forbidden
    for filename in ('RuntimeProbe.Performance.cs', 'MeasurePerformance.ps1'):
        path = ROOT/'tools/TCAMP.RuntimeProbe'/filename
        raw = path.read_bytes()
        SOURCES[str(path)] = dict(sha256=hashlib.sha256(raw).hexdigest().upper(), bytes=len(raw))
        (OUTPUT/filename).write_bytes(raw)
    add_rejection_tests()
    add_flow_tests()
    add_validity_tests()
    transcript = io.StringIO()
    suite = unittest.defaultTestLoader.loadTestsFromModule(sys.modules[__name__])
    result = unittest.TextTestRunner(stream=transcript, verbosity=2, resultclass=Result).run(suite)
    own = Path(__file__).read_bytes()
    SOURCES[str(Path(__file__).resolve())] = dict(sha256=hashlib.sha256(own).hexdigest().upper(), bytes=len(own))
    (OUTPUT/Path(__file__).name).write_bytes(own)
    report = dict(testsRun=result.testsRun, passed=len(result.successes), failures=len(result.failures),
                  errors=len(result.errors), skipped=len(result.skipped), successful=result.wasSuccessful(),
                  python=sys.version, platform=sys.platform, sources=SOURCES,
                  successes=result.successes, failedTests=[dict(test=t.id(), traceback=e) for t, e in result.failures],
                  errorTests=[dict(test=t.id(), traceback=e) for t, e in result.errors], evidence=EVIDENCE,
                  frozenCut01=frozen_mismatch_proof(),
                  scope='Offline arithmetic and fake-based driver/cleanup tests. Zero process sampling, games, probes, or builds.')
    for path, entry in SOURCES.items():
        entry['liveSha256After'] = hashlib.sha256(Path(path).read_bytes()).hexdigest().upper()
        entry['changedDuringRun'] = entry['sha256'] != entry['liveSha256After']
    (OUTPUT/'results.json').write_text(json.dumps(report, indent=2, allow_nan=False), encoding='utf-8')
    (OUTPUT/'tests.log').write_text(transcript.getvalue(), encoding='utf-8')
    (OUTPUT/'cut01-mismatch-proof.json').write_text(json.dumps(report['frozenCut01'], indent=2), encoding='utf-8')
    print(transcript.getvalue(), end='')
    print('Evidence:', OUTPUT)
    return 0 if result.wasSuccessful() else 1


if __name__ == '__main__':
    raise SystemExit(main())
