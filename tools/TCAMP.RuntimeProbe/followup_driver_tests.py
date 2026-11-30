"""Offline tests of native_consistency_followup orchestration, never native proof.

Example (all writes stay in the explicitly supplied evidence directory):
  python -B followup_driver_tests.py --source native_consistency_followup.py \
      --evidence C:/path/to/new-offline-run

The runner freezes the driver, its relevant C# contracts, and this test file
before executing. It loads the *actual* driver with import-restricted fake
dependencies; native_performance and performance_process are never imported.
Benchmark.all/wait are AST-extracted from the frozen source, so polling uses
the real predicate loop with a virtual clock. Setup fixtures additionally use
the actual Benchmark.setup with synthetic ready receipts in their own archive.
Most cases spy on CPU alignment. Focused contract cases execute the actual
pure alignment functions with synthetic samples and a fixed fake CPU count;
they do not repeat the existing clock-arithmetic suite or import WinAPI code.
"""

import argparse
import ast
import builtins
import contextlib
import copy
import hashlib
import io
import json
import math
from pathlib import Path
import re
import sys
import types
import unittest
from unittest.mock import patch


SOURCES = (
    'native_consistency_followup.py', 'native_performance.py',
    'performance_process.py', 'RuntimeProbe.cs',
    'RuntimeProbe.FollowupControls.cs', 'RuntimeProbe.RepairTrace.cs',
    'RuntimeProbe.CameraLifetime.cs', 'RuntimeProbe.MotionTrace.cs',
)
OPTIONAL_REFERENCES = ('RuntimeProbe.ConsistencyTransient.cs', 'RuntimeProbe.ConsistencyWorld.cs')
CONFIG = None
ROLES = ('Host', 'Client')
PEERS = {'Host': 11, 'Client': 22}
FREQUENCIES = {'Host': 1000000, 'Client': 10000000}
ORIGINS = {'Host': 1000000, 'Client': 9000000000}


def clone(value):
    return copy.deepcopy(value)


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest().upper()


def write_json(path, value):
    path.write_text(json.dumps(value, indent=2), encoding='utf-8')


def states():
    players = [dict(peer=peer, life=7, epoch=3, kills=4, deaths=2, assists=1,
                    connected=True, alive=True,
                    aircraft=dict(hp=475, gunAmmo=80, flares=19, chaff=7,
                                  bodyAbsolutePosition=[0, 1000, 0],
                                  stores=[dict(station=1, type='AIM9', count=2)]))
               for peer in PEERS.values()]
    return {r: dict(state='InGame', local=PEERS[r], session=1234, match=3,
                    players=clone(players), records=[dict(kind='Aircraft')],
                    scenes=['FlightGame']) for r in ROLES}


def pilot(state, role='Client'):
    return next(p for p in state['players'] if p['peer'] == PEERS[role])


def change_all(snapshot, callback, role='Client'):
    for state in snapshot.values():
        callback(pilot(state, role))
    return snapshot


class VirtualClock:
    def __init__(self):
        self.now = 100.0

    def monotonic(self):
        return self.now

    perf_counter = monotonic

    def sleep(self, seconds):
        self.now += max(0, seconds)


class OfflineBoundaryError(RuntimeError):
    """Harness drift must never satisfy an expected driver AssertionError."""


def pure_alignment_functions():
    """Extract pure functions only; never execute WinAPI module initialization."""
    path = CONFIG.source.parent / 'performance_process.py'
    selected = {'quantile', 'clock_mapping', 'aligned_summary'}
    tree = ast.parse(path.read_text(encoding='utf-8-sig'))
    functions = [node for node in tree.body if isinstance(node, ast.FunctionDef) and node.name in selected]
    if {node.name for node in functions} != selected:
        raise OfflineBoundaryError('Frozen pure alignment entry points changed')
    namespace = {'math': math, 'os': types.SimpleNamespace(cpu_count=lambda: 8)}
    exec(compile(ast.Module(body=functions, type_ignores=[]), str(path), 'exec'), namespace)
    return {name: namespace[name] for name in selected}


def observer_motion_limits():
    """Read the observer's unconditional literals independently of the driver."""
    source = (CONFIG.source.parent / 'RuntimeProbe.MotionTrace.cs').read_text(encoding='utf-8-sig')
    literals = re.findall(r'w\.Unsupported\.Add\(("(?:[^"\\]|\\.)*")\);', source)
    values = [json.loads(value) for value in literals]
    if len(values) != 5 or len(set(values)) != 5:
        raise OfflineBoundaryError('Frozen observer no longer declares exactly five literal measurement limits')
    return values


def interpolation_duty():
    """Native aggregate schema; deliberately far more calls than pose rows."""
    return dict(installed=True, calls=1000,
        modes=['Empty', 'SingleExtrapolate', 'Interpolate', 'Extrapolate', 'Hold', 'Fallback'],
        counts=[0, 10, 950, 20, 15, 5], originalExceptions=0, observerErrors=0,
        foreignThreadCalls=0, observerSelfTicks=12, complete=True,
        boundary='Every existing GetInterpolatedState return; independent of 10Hz pose sampling')


class FakeBenchmark:
    """Transport/OS seams only; no scenario or acceptance implementation."""

    def __init__(self, options):
        self.options = options
        self.root = Path(options.run)
        self.roles = list(ROLES)
        self.receipts = [dict(Role=r) for r in ROLES]
        self.result = dict(windows=[], roles=self.roles)
        self.entities = []

    def call(self, role, action, **parameters):
        return self.fixture.call(role, action, parameters)

    def pause(self, seconds):
        self.fixture.timeline.append(['pause', seconds])
        self.fixture.clock.sleep(seconds)

    def save(self):
        self.fixture.saved.append(clone(self.result))
        write_json(self.root / 'performance.json', self.result)

    def log_offsets(self):
        return {r: {'unity': {'path': 'FAKE-ONLY', 'bytes': 123}} for r in self.roles}

    def calibrate(self, role, count=3):
        index = self.fixture.calibration_counts.get(role, 0)
        self.fixture.calibration_counts[role] = index + 1
        return [dict(role=role, bracket=index, before=50 + index,
                     after=50.01 + index, ticks=ORIGINS[role],
                     frequency=FREQUENCIES[role])]

    def setup(self):
        raise OfflineBoundaryError('Offline fixture must never enter native setup')


def load_driver(fixture):
    """No real probe/WinAPI/process module can enter the driver namespace."""
    benchmark = types.ModuleType('native_performance')
    namespace = {'time': fixture.clock, 'json': json}
    tree = ast.parse((CONFIG.source.parent / 'native_performance.py').read_text(encoding='utf-8-sig'))
    cls = next(node for node in tree.body if isinstance(node, ast.ClassDef) and node.name == 'Benchmark')
    selected = {'all', 'wait', 'setup'} if fixture.include_setup else {'all', 'wait'}
    methods = [node for node in cls.body if isinstance(node, ast.FunctionDef) and node.name in selected]
    assert {node.name for node in methods} == selected
    exec(compile(ast.Module(body=methods, type_ignores=[]), str(CONFIG.source.parent / 'native_performance.py'), 'exec'), namespace)
    # Original methods live in a class, not their module globals. In particular
    # Benchmark.all must not shadow builtins.all inside the extracted setup.
    bindings = {name: namespace.pop(name) for name in selected}
    benchmark.Benchmark = type('OfflineBenchmark', (FakeBenchmark,), bindings)
    benchmark.EXPECTED = 'FAKE'
    process = types.ModuleType('performance_process')
    pure = pure_alignment_functions() if fixture.include_real_alignment else None
    fixture.real_alignment_functions = pure
    if pure:
        CONFIG.real_alignment_cases += 1

    class Recorder:
        def __init__(self, receipts, output):
            self.samples = clone(fixture.external_samples) if pure else [
                {'role': r, 'sample': 'external-fake'} for r in ROLES]
            self.started = self.stopped = False
            fixture.recorders.append(self)

        def start(self):
            self.started = True
            fixture.timeline.append(['recorder_start'])
            return self

        def stop(self):
            self.stopped = True
            fixture.timeline.append(['recorder_stop'])

        def check(self):
            return None

    def clock_mapping(brackets):
        fixture.mappings.append(clone(brackets))
        return pure['clock_mapping'](brackets) if pure else dict(role=brackets[0]['role'], spy='mapping')

    def aligned_summary(samples, role, native, mapping):
        fixture.alignments.append(dict(role=role, native=clone(native), mapping=clone(mapping)))
        if pure:
            fixture.observe_alignment_boundary(role)
            return pure['aligned_summary'](samples, role, native, mapping)
        return dict(role=role, spy='aligned', native=clone(native))

    process.Recorder = Recorder
    process.clock_mapping = clock_mapping
    process.aligned_summary = aligned_summary
    process.summarize = lambda samples, roles: dict(roles=list(roles), spy='capture')
    fakes = {'native_performance': benchmark, 'performance_process': process, 'time': fixture.clock}
    allowed = {'argparse', 'json', 'pathlib', 'traceback', 'math', 'statistics'}

    def offline_import(name, globals=None, locals=None, fromlist=(), level=0):
        fixture.imports.append(name)
        if level:
            raise OfflineBoundaryError('Offline relative import refused: ' + name)
        if name in fakes:
            return fakes[name]
        if name not in allowed:
            raise OfflineBoundaryError('Offline import refused: ' + name)
        return builtins.__import__(name, globals, locals, fromlist, level)

    module = types.ModuleType('offline_followup_under_test')
    module.__file__ = str(CONFIG.source)
    module.__dict__['__builtins__'] = dict(vars(builtins), __import__=offline_import)
    exec(compile(CONFIG.source.read_text(encoding='utf-8-sig'), str(CONFIG.source), 'exec'), module.__dict__)
    return module


class Fixture:
    include_setup = False
    include_real_alignment = False

    def __init__(self, root):
        self.root = root
        self.root.mkdir(parents=True)
        self.clock = VirtualClock()
        self.calls, self.timeline, self.saved, self.imports = [], [], [], []
        self.recorders, self.mappings, self.alignments = [], [], []
        self.calibration_counts = {}
        self.current = states()
        self.handler = None
        self.module = load_driver(self)
        options = types.SimpleNamespace(run=str(root), expected_sha256='abcdef' * 10 + 'abcd',
                                        scenario='endurance', campaign=False, camera_fixed=True,
                                        seconds=60, repeats=1, warmup=0, positive_controls=False)
        self.driver = self.module.Followup(options)
        self.driver.fixture = self

    def call(self, role, action, parameters):
        row = dict(role=role, action=action, parameters=clone(parameters))
        self.calls.append(row)
        self.timeline.append(['call', role, action, clone(parameters)])
        if self.handler is None:
            raise OfflineBoundaryError('No offline handler for ' + repr(row))
        result = self.handler(role, action, parameters)
        row['response'] = clone(result)
        return clone(result)

    def invoke(self, method, *arguments, **parameters):
        """Use actual main() failure recording around the selected real method."""
        driver_type = self.module.Followup
        operation = getattr(driver_type, method)
        with patch.object(self.driver, 'run', lambda: operation(self.driver, *arguments, **parameters)), \
                patch.object(self.module, 'Followup', lambda options: self.driver), \
                patch.object(sys, 'argv', ['offline-followup', str(self.root), '--expected-sha256', 'FAKE']):
            return self.module.main()

    def finish(self):
        write_json(self.root / 'calls.json', self.calls)
        write_json(self.root / 'observed-result.json', self.driver.result)
        write_json(self.root / 'fake-seams.json', dict(imports=self.imports, timeline=self.timeline,
                   alignments=self.alignments, mappings=self.mappings,
                   realAlignmentFunctions=sorted(self.real_alignment_functions or {}),
                   recorderStopped=[r.stopped for r in self.recorders]))


class MotionFixture(Fixture):
    def __init__(self, root):
        super().__init__(root)
        self.declared_limits = observer_motion_limits()
        self.sections = {r: dict(events=[dict(Stage=8, Tick=ORIGINS[r], Key={'Owner': 22}, Outcome=0)],
                                captures=[dict(EventIndex=0, Tick=ORIGINS[r], X=42)],
                                presentation=[dict(HasReturn=True, HasBody=True, Completed=True, Mode=1)]) for r in ROLES}
        self.reports = {}
        self.statuses = {}
        self.native_counts = dict(start=0, disable=0)
        for role in ROLES:
            frequency = FREQUENCIES[role]
            start = ORIGINS[role]
            stop = start + 60 * frequency + 123
            self.reports[role] = dict(schemaVersion=1, startTicks=start, stopTicks=stop,
                productionSha256=self.driver.options.expected_sha256.upper(),
                clockFrequency=frequency, stopReason='deadline', unsupported=list(self.declared_limits),
                interpolationDuty=interpolation_duty(),
                hooks=['PluginRunner.Update', 'WorldCodec.ReadRecord'],
                before=[{'Kind': 1, 'Key': {'Owner': 11}}], after=[{'Kind': 2, 'Pending': True}],
                stages=['Update', 'Fixed', 'Schedule', 'Capture', 'Submit', 'Canonical', 'Queue', 'Encode', 'Decode'],
                clockRules='Ticks are process-local; decode does not observe sockets.',
                summary=dict(traceComplete=True, captureComplete=True, presentationComplete=True,
                    presentationEnabled=True, originalExceptions=0, overflow=0, boundaryOverflow=0,
                    captureOverflow=0, presentationOverflow=0, observerErrors=0, parserErrors=0,
                    missingHooks=0, actorMapOverflow=0, frozenInFlight=0, foreignThreadCalls=0,
                    unmappedBuffers=0, eventCount=1, captureCount=1, presentationCount=1))
            self.statuses[role] = dict(running=False, frozen=True, startTicks=start, stopTicks=stop,
                                      deadlineTicks=start + 60 * frequency, clockFrequency=frequency)
        self.handler = self.respond

    def respond(self, role, action, parameters):
        if action == 'runtime_faults':
            return {'exception': 0}
        if action == 'performance':
            return {'hooksInstalled': False}
        if action != 'motion_trace':
            raise OfflineBoundaryError('Unexpected motion command: ' + action)
        op = parameters['op']
        if op == 'start':
            self.native_counts['start'] += 1
            return dict(self.statuses[role], running=True, frozen=False, stopTicks=0)
        if op in ('status', 'stop'):
            return self.statuses[role]
        if op == 'disable':
            # RuntimeProbe.cs dispatcher owns this, outside immutable MotionTrace.
            self.native_counts['disable'] += 1
            return {'hooksInstalled': False}
        if op == 'report':
            section = parameters.get('section', 'events')
            values = self.sections[role][section]
            offset, limit = parameters.get('offset', 0), parameters.get('limit', 1024)
            page = clone(self.reports[role])
            data = values[offset:offset + limit]
            page.update(section=section, offset=offset, total=len(values), data=data,
                        nextOffset=offset + len(data) if offset + len(data) < len(values) else None)
            return page
        raise OfflineBoundaryError('Unknown motion_trace op: ' + op)

    def window(self):
        self.driver.motion_window('offline-motion')


class RealAlignmentMotionFixture(MotionFixture):
    include_real_alignment = True

    def __init__(self, root):
        super().__init__(root)
        self.alignment_boundaries = []
        # Both process-local native starts map to external time 100. Samples
        # bracket their full, slightly overshooting 60-second windows.
        self.offsets = {r: 100 - ORIGINS[r] / FREQUENCIES[r] for r in ROLES}
        self.external_samples = [dict(monotonic=t, roles={r: dict(
            sampleBefore=t - .001, sampleAfter=t + .001, sampleMidpoint=t,
            cpuSeconds=10 + (t - 98) * (.25 if r == 'Host' else .5),
            workingSetBytes=1000000, privateBytes=700000 + t) for r in ROLES}) for t in range(98, 164)]
        self.driver.calibrate = self.calibrate

    def calibrate(self, role, count=3):
        index = self.calibration_counts.get(role, 0)
        self.calibration_counts[role] = index + 1
        ticks = ORIGINS[role] + index * 61 * FREQUENCIES[role]
        external = ticks / FREQUENCIES[role] + self.offsets[role]
        return [dict(ticks=ticks, frequency=FREQUENCIES[role], before=external - .002, after=external + .002)]

    def break_client_coverage(self):
        for sample in self.external_samples:
            for key in ('sampleBefore', 'sampleAfter', 'sampleMidpoint'):
                sample['roles']['Client'][key] -= 100

    def observe_alignment_boundary(self, role):
        path = self.root / ('offline-motion-' + role + '-motion.json')
        row = dict(role=role, rawExists=path.is_file(), pointerSaved=False, sections=None)
        if path.is_file():
            raw = json.loads(path.read_text(encoding='utf-8'))
            row['sections'] = {section: len(raw[section]) for section in ('events', 'captures', 'presentation')}
            row['stopReason'] = raw['stopReason']
        saved_path = self.root / 'performance.json'
        if saved_path.is_file():
            saved = json.loads(saved_path.read_text(encoding='utf-8'))
            row['pointerSaved'] = saved['motionWindows'][0].get('traceFiles', {}).get(role) == str(path)
            row['pageCoverageSaved'] = clone(saved['motionWindows'][0].get('pageCoverage', {}).get(role))
        self.alignment_boundaries.append(row)

    def finish(self):
        super().finish()
        write_json(self.root / 'alignment-boundaries.json', self.alignment_boundaries)


class PageIntegrityMotionFixture(RealAlignmentMotionFixture):
    count_keys = dict(events='eventCount', captures='captureCount', presentation='presentationCount')

    def __init__(self, root):
        super().__init__(root)
        for role in ROLES:
            for section in self.count_keys:
                self.resize(role, section, 5)
        self.mutate_page = lambda section, offset, page: page
        self.handler = self.respond

    def resize(self, role, section, count):
        if section == 'captures' and count > len(self.sections[role]['events']):
            self.resize(role, 'events', count)
        if section == 'events':
            values = [dict(Stage=8, Tick=i, Key={'Owner': 22}, Outcome=0) for i in range(count)]
        elif section == 'captures':
            values = [dict(EventIndex=i, Tick=i, X=i) for i in range(count)]
        else:
            values = [dict(Tick=i, HasReturn=True, HasBody=True, Completed=True) for i in range(count)]
        self.sections[role][section] = values
        self.reports[role]['summary'][self.count_keys[section]] = count

    def respond(self, role, action, parameters):
        page = super().respond(role, action, parameters)
        if role == 'Host' and action == 'motion_trace' and parameters.get('op') == 'report' and parameters.get('section'):
            return self.mutate_page(parameters['section'], parameters['offset'], page)
        return page


class QualityMotionFixture(RealAlignmentMotionFixture):
    def __init__(self, root):
        super().__init__(root)
        for role in ROLES:
            self.set_quality(role, 4)
        self.mutate_quality = lambda offset, page: page
        self.handler = self.respond

    def set_quality(self, role, count):
        if not 0 <= count <= 64:
            raise OfflineBoundaryError('Synthetic quality rows must respect native capacity 64')
        self.sections[role]['quality'] = [dict(
            inputs=dict(PolicyCall=i + 1, InputReadTicks=ORIGINS[role] + i, AdaptiveBefore=60, AdaptiveAfter=30),
            policyInputsComplete=True,
            pendingPacketTypes=[dict(packetType=7, name='OfflineSynthetic', direct=i % 3, fragments=0)])
            for i in range(count)]
        self.reports[role]['quality'] = dict(schemaVersion=1, count=count, capacity=64, policyCalls=count,
            qualityComplete=True, policyInputsComplete=True, pendingTimersComplete=True,
            pendingPacketTypesComplete=True, qualityErrors=0, inputErrors=0, pendingErrors=0,
            overflow=0, missingHooks=0, originalExceptionObservations=0, foreignThreadCalls=0,
            frozenPolicyDepth=0, observerSelfTicks=12, inputLayoutAvailable=True,
            pendingLayoutAvailable=True, hooks=['Policy', 'NetworkGetter', 'ReliabilityGetter'],
            limitations=['Synthetic export fixture; no native policy execution'])

    def respond(self, role, action, parameters):
        page = super().respond(role, action, parameters)
        if role == 'Host' and action == 'motion_trace' and parameters.get('op') == 'report' and parameters.get('section') == 'quality':
            return self.mutate_quality(parameters['offset'], page)
        return page


class BulletRepairFixture(Fixture):
    """Synthetic CTr values with real driver polling; no native adapter calls."""
    object_id, version, native_id, root_id = 9101, 1, 2002, 2003
    payload_hash = 'A' * 64

    @staticmethod
    def field(value):
        return dict(state='value', value=value)

    def __init__(self, root):
        super().__init__(root)
        field = self.field
        self.born = self.clock.now
        self.initial_ready_at = self.born + .5
        self.repair_ready_at = None
        self.retire_at = self.born + 10
        self.phase = 'before'
        self.mutation = None
        self.trace_reported = False
        self.expired_before = self.expired_recovery = self.lose_verification_after_read = False
        self.keep_record = self.keep_root_active = self.remove_watch = False
        canonical = dict(Id=field(self.object_id), Version=field(self.version), Kind=field('Bullet'),
            Owner=field(11), Life=field(7), Archetype=field('105mm NATO'), CapturedAt=field(self.born),
            scope=dict(Session=field(1234), Match=field(3)), payloadBytes=64, payloadSha256=self.payload_hash)
        motion = {k: field(v) for k, v in dict(Lifetime=10, Age=0, Epoch=3, Source=11, Terminal=0).items()}
        self.spawn = dict(id=self.object_id, data='105mm NATO', lifespan=10, sourceAmmoBefore=80,
            sourceAmmoAfter=80, instance=1002, session=1234, match=3,
            canonical=clone(canonical), canonicalMotion=clone(motion))
        native = dict(state='alive', instance=self.native_id, rootInstance=self.root_id,
            activeSelf=True, activeInHierarchy=True, fields=dict(Lifespan=field(10), IsActive=field(True)),
            dataName=field('105mm NATO'))
        self.before = dict(id=self.object_id, kind='Bullet', recordPresent=True, viewPresent=True,
            sameRecordReference=True, canonical=canonical, viewRecord=clone(canonical),
            motionState='value', motion=motion, estimatedAge=0, remaining=10,
            appliedVersion=field(self.version), verification=dict(VerifiedVersion=field(self.version),
            LastAttemptVersion=field(self.version), Pending=field(False), Deferred=field(False),
            Checks=field(1), Mismatches=field(0), Repairs=field(0)), native=native,
            root=dict(state='alive', instance=self.root_id, activeSelf=True, activeInHierarchy=True))
        self.recovered = clone(self.before)
        self.recovered['verification']['Repairs'] = field(1)
        self.corrupted = None
        self.fault_edit = lambda snapshot: None
        self.trace_edit = lambda report: None
        self.observations = []
        self.handler = self.respond

    def observation(self):
        if self.phase == 'before':
            obj = clone(self.before)
            if self.clock.now < self.initial_ready_at:
                obj['verification']['Pending'] = self.field(True)
                obj['verification']['VerifiedVersion'] = self.field(0)
            if self.expired_before:
                obj['remaining'] = 0
            else:
                obj['remaining'] = self.retire_at - self.clock.now
        elif self.clock.now < self.repair_ready_at:
            obj = clone(self.corrupted)
            obj['verification']['Pending'] = self.field(True)
            obj['remaining'] = self.retire_at - self.clock.now
        else:
            obj = clone(self.recovered)
            obj['remaining'] = 0 if self.expired_recovery else self.retire_at - self.clock.now
            if self.trace_reported and self.lose_verification_after_read:
                obj['verification'].update(Pending=self.field(True), VerifiedVersion=self.field(0))
        retired = self.clock.now >= self.retire_at and self.phase != 'before'
        watched_active = not retired or self.keep_root_active
        watches = [] if self.phase == 'before' or self.remove_watch else [dict(
            watch=1, id=self.object_id, mutation=self.mutation, requestedFrame=10,
            originalRootId=self.root_id, originalNativeId=self.native_id, originalControllerId=0,
            root=dict(state='alive', instance=self.root_id, activeSelf=watched_active,
                      activeInHierarchy=watched_active), native=dict(state='alive', instance=self.native_id))]
        if retired and not self.keep_record:
            obj.update(recordPresent=False, viewPresent=False, canonical=dict(state='absent', detail='Canonical record absent'),
                       root=dict(state='absent', instance=0), remaining=None)
        result = dict(domain='transient', op='status', session=1234, match=3, host=False, local=22,
            total=1, truncated=False, objects=[obj], watches=watches, mutation=None)
        self.observations.append(dict(at=self.clock.now, phase=self.phase, value=clone(result)))
        return result

    def respond(self, role, action, parameters):
        if action == 'followup_bullet_control' and role == 'Host':
            return self.spawn
        if action == 'repair_trace' and role == 'Client':
            if parameters['op'] in ('start', 'stop'):
                return dict(running=parameters['op'] == 'start')
            if parameters['op'] == 'report':
                after = clone(self.recovered)
                after['remaining'] = 0 if self.expired_recovery else self.retire_at - self.clock.now
                if self.lose_verification_after_read:
                    after['verification'].update(Pending=self.field(True), VerifiedVersion=self.field(0))
                report = dict(observerErrors=0, overflow=0, pending=0, events=[dict(number=1,
                    began=dict(scope=dict(Session=self.field(1234), Match=self.field(3))),
                    before=clone(self.corrupted), marks=[dict(caller='ApplyBullet', site=0)],
                    attempts=[dict(returned=True, escapedException=None, after=after)])])
                self.trace_edit(report)
                self.trace_reported = True
                return report
        if action == 'consistency_world' and role == 'Client' and parameters.get('domain') == 'transient':
            if parameters['op'] == 'status':
                return self.observation()
            if parameters['op'] == 'corrupt':
                self.mutation = parameters['mutation']
                self.corrupted = clone(self.before)
                self.corrupted['remaining'] = self.retire_at - self.clock.now
                if self.mutation == 'deactivate_root':
                    self.corrupted['root'].update(activeSelf=False, activeInHierarchy=False)
                elif self.mutation == 'lifetime':
                    self.corrupted['native']['fields']['Lifespan'] = self.field(15)
                else:
                    raise OfflineBoundaryError('Unexpected bullet mutation: ' + self.mutation)
                self.fault_edit(self.corrupted)
                self.phase = 'repairing'
                self.repair_ready_at = self.clock.now + .5
                return dict(domain='transient', op='corrupt', session=1234, match=3,
                    mutation=dict(state='applied', watch=1, before=clone(self.before), after=clone(self.corrupted)))
        raise OfflineBoundaryError('Unexpected bullet repair call: ' + repr((role, action, parameters)))

    def finish(self):
        super().finish()
        write_json(self.root / 'bullet-observations.json', self.observations)


class ControlsFixture(Fixture):
    def __init__(self, root):
        super().__init__(root)
        self.controls = {}
        self.mutate = lambda role, stop, report: None
        self.repair = dict(observerErrors=0, overflow=0, events=[], pending=0)
        self.phase = 0
        self.driver.native_rearm_control = lambda: None
        self.driver.living_reconnect = lambda: None
        self.driver.native_respawn = lambda: None
        self.motion_overrides = {}
        self.motion_window_calls = []
        self.driver.motion_window = self.motion_window
        self.driver.window = self.window
        self.handler = self.respond

    def motion_window(self, label):
        # Existing control-only cases receive a known-valid window receipt.
        # Duty rejection tests inject receipts derived by the actual method;
        # this seam deliberately does not implement the validity algorithm.
        self.motion_window_calls.append(label)
        self.clock.sleep(63)
        row = self.motion_overrides.get(label, dict(label=label, traceValid=True,
            coreExportComplete=True, exportComplete=True, collected=True,
            reports={r: dict(interpolationDuty=interpolation_duty()) for r in ROLES},
            interpolationDutyValid={r: True for r in ROLES}))
        self.driver.result.setdefault('motionWindows', []).append(clone(row))

    def window(self, label, **parameters):
        start = self.clock.now + 4
        native = {r: dict(startTicks=int(start * FREQUENCIES[r]),
                          endTicks=int((start + 60) * FREQUENCIES[r]),
                          stopwatchFrequency=FREQUENCIES[r], measuredSeconds=60) for r in ROLES}
        self.driver.result['windows'].append(dict(label=label, native=native))
        self.clock.sleep(70)

    def respond(self, role, action, parameters):
        if action == 'status':
            return self.current[role]
        if action == 'test_motion':
            return dict(enabled=parameters['enabled'])
        if action == 'return':
            for peer_role in ROLES:
                self.current[peer_role].update(state='HostingLobby' if peer_role == 'Host' else 'ClientLobby',
                                               records=[], scenes=['MainMenu'])
            return 'requested'
        if action == 'repair_trace':
            return self.repair if parameters['op'] == 'report' else dict(running=parameters['op'] == 'start')
        if action != 'followup_controls':
            raise OfflineBoundaryError('Unexpected control command: ' + action)
        op = parameters['op']
        if op == 'start':
            status = dict(running=True, error=None, stopReason=None, isFiring=False,
                startedTicks=int(self.clock.now * FREQUENCIES[role]), stoppedTicks=0,
                frequency=FREQUENCIES[role], driverCalls=0, driverTicks=0,
                ammoBefore=80, ammoNow=80, useAmmo=True, weapon=parameters.get('weapon'),
                match=3, life=7, epoch=3)
            self.controls[role] = clone(status)
            return status
        if op == 'stop':
            status = dict(self.controls[role], running=False, stopReason='command', driverCalls=3000,
                          stoppedTicks=int(self.clock.now * FREQUENCIES[role]), ammoNow=79)
            events = [dict(kind='gun_pressed', ammo=80), dict(kind='gun_released', ammo=79, firing=False)]
            if status['weapon']:
                events.append(dict(kind='weapon_release', weapon=status['weapon'], launched=True, before=2, after=1))
            report = dict(status=clone(status), events=events)
            self.mutate(role, status, report)
            self.controls[role] = report
            return status
        if op == 'report':
            return self.controls[role]
        raise OfflineBoundaryError('Unknown controls op: ' + op)


class LifecycleFixture(Fixture):
    def __init__(self, root):
        super().__init__(root)
        self.mode = 'reconnect'
        self.after = states()
        self.pending_application_reads = 0
        self.application_reads = 0
        self.status_polls = 0
        self.rearm_menu = False
        self.handler = self.respond

    def respond(self, role, action, parameters):
        if action == 'status':
            self.status_polls += 1
            return self.current[role]
        if action in ('test_motion', 'hold'):
            return dict(enabled=parameters['enabled'])
        if action == 'disconnect':
            self.current['Client']['state'] = None
            change_all(self.current, lambda p: p.update(connected=False))
            return 'requested'
        if action == 'reconnect':
            self.current['Client']['state'] = 'ClientLobby'
            return 'requested'
        if action == 'join_mission':
            self.current = clone(self.after)
            return 'requested'
        if action == 'consistency_aircraft':
            self.application_reads += 1
            verified = self.application_reads > self.pending_application_reads
            return dict(application=dict(isVerified=verified, pending=not verified, deferred=False),
                        readiness=dict(localAircraftRestored=verified))
        if action == 'hit':
            change_all(self.current, lambda p: p.update(alive=False, deaths=3))
            change_all(self.current, lambda p: p.update(kills=5), role='Host')
            return 'requested'
        if action == 'respawn':
            self.current = clone(self.after)
            return 'requested'
        if action == 'review_rearm':
            if parameters.get('control') == 'refill':
                self.current = clone(self.after)
            if parameters.get('control') == 'resume':
                self.rearm_menu = False
            return dict(canRearm=True, menuOpen=self.rearm_menu)
        if action == 'gun_once':
            change_all(self.current, lambda p: p['aircraft'].update(gunAmmo=79), role='Host')
            return 'requested'
        if action == 'open_rearm':
            self.rearm_menu = True
            return 'requested'
        raise OfflineBoundaryError('Unexpected lifecycle command: ' + action)

    def respawn_after(self):
        change_all(self.after, lambda p: (p.update(life=8, epoch=1, deaths=3),
                                         p['aircraft'].update(hp=500, gunAmmo=100)))
        change_all(self.after, lambda p: p.update(kills=5), role='Host')

    def rearm_after(self):
        change_all(self.after, lambda p: (p.update(epoch=4), p['aircraft'].update(gunAmmo=100)), role='Host')


class ResumeRearmFixture(LifecycleFixture):
    """Refill changes ammo; only the later selector return permits an epoch."""
    def __init__(self, root):
        super().__init__(root)
        change_all(self.current, lambda p: (p.update(epoch=1), p['aircraft'].update(gunAmmo=300)), role='Host')
        self.after = clone(self.current)
        change_all(self.after, lambda p: p.update(epoch=2), role='Host')
        self.gun_spends = True
        self.resume_at = self.close_at = self.host_epoch_at = self.client_epoch_at = None
        self.refilled_snapshot = None
        self.status_observations, self.ui_observations = [], []
        self.handler = self.respond

    def advance_replies(self):
        if self.resume_at is None:
            return
        if self.clock.now >= self.close_at:
            self.rearm_menu = False
        if not self.rearm_menu and self.clock.now >= self.host_epoch_at:
            self.current['Host'] = clone(self.after['Host'])
        if not self.rearm_menu and self.clock.now >= self.client_epoch_at:
            self.current['Client'] = clone(self.after['Client'])

    def respond(self, role, action, parameters):
        self.advance_replies()
        if action == 'status':
            self.status_polls += 1
            self.status_observations.append(dict(at=self.clock.now, role=role,
                hostPilot=clone(pilot(self.current[role], 'Host')), menuOpen=self.rearm_menu))
            return self.current[role]
        if action == 'gun_once':
            if self.gun_spends:
                change_all(self.current, lambda p: p['aircraft'].update(gunAmmo=299), role='Host')
            return 'requested'
        if action == 'review_rearm':
            control = parameters.get('control')
            if control == 'refill':
                change_all(self.current, lambda p: p['aircraft'].update(gunAmmo=300), role='Host')
                self.refilled_snapshot = clone(self.current)
            elif control == 'resume':
                self.resume_at = self.clock.now
                self.close_at = self.resume_at + .5
                self.host_epoch_at = self.close_at + .5
                self.client_epoch_at = self.close_at + 1.5
            result = dict(canRearm=True, menuOpen=self.rearm_menu)
            self.ui_observations.append(dict(at=self.clock.now, control=control, response=clone(result)))
            return result
        return super().respond(role, action, parameters)

    def finish(self):
        super().finish()
        write_json(self.root / 'rearm-boundaries.json', dict(status=self.status_observations, ui=self.ui_observations,
            refillSnapshot=self.refilled_snapshot, resumeAt=self.resume_at, closeAt=self.close_at,
            hostEpochAt=self.host_epoch_at, clientEpochAt=self.client_epoch_at))


class SetupFixture(Fixture):
    """Native replies evolve on virtual time; acceptance remains in real setup.

    Commands do not check the gate in this fake. Tests inspect the exact state
    at every mutation, so an eager driver cannot pass through a protective fake.
    Starting in Dogfight produces no campaign briefing, matching the reported
    setup-race symptom without launching a game or implementing native defaults.
    """
    include_setup = True
    MISSING = object()

    def __init__(self, root):
        super().__init__(root)
        self.driver.options.campaign = True
        self.defaults_at = {r: self.clock.now for r in ROLES}
        self.defaults_before = {r: False for r in ROLES}
        self.mode_at = self.clock.now
        self.host_mode_before = 'Dogfight'
        self.host_mode_after = 'CampaignPvE'
        self.started = False
        self.started_mode = None
        self.mutations = []
        self.lobby_modifier = lambda role, state: None
        self.use_roles(ROLES)
        for role in ROLES:
            directory = self.root / role
            directory.mkdir()
            write_json(directory / 'ready.json', dict(batchMode=True, silent=True,
                       graphics='Null', performanceMode=True))
        self.handler = self.respond

    def use_roles(self, roles):
        self.driver.roles = list(roles)
        self.driver.receipts = [dict(Role=r) for r in roles]
        self.driver.result['roles'] = list(roles)
        self.current = {r: state for r, state in states().items() if r in roles}
        peers = {PEERS[r] for r in roles}
        for role, state in self.current.items():
            state.update(state='HostingLobby' if role == 'Host' else 'ClientLobby',
                         batchMode=True, graphics='Null', requestedFps=60,
                         audio=dict(disabled=True, output='NOSOUND', result='OK'))
            state['players'] = [p for p in state['players'] if p['peer'] in peers]
            for player in state['players']:
                player.update(aircraft=None, ready=False, selected=None, loadout=None)

    def native_state(self, role):
        state = clone(self.current[role])
        applied = True if self.clock.now >= self.defaults_at[role] else self.defaults_before[role]
        if applied is not self.MISSING:
            state['liveTestDefaultsApplied'] = applied
        state['gameMode'] = (self.host_mode_after if self.clock.now >= self.mode_at else self.host_mode_before
                             ) if role == 'Host' else 'Dogfight'
        if not self.started:
            self.lobby_modifier(role, state)
        return state

    def respond(self, role, action, parameters):
        if action == 'status':
            return self.native_state(role)
        if action == 'mod_sync_status':
            return dict(players=[dict(peer=PEERS[r], verified=True) for r in self.driver.roles])
        if action == 'mod_profile_status':
            return dict(active='OFFLINE-PROFILE', complete=True, mods=[])
        if action == 'runtime_faults':
            return {}
        if action == 'buttons':
            return [dict(path='/Briefing/SortieButton[0]', enabled=True, id='offline-sortie')
                    ] if self.started_mode == 'CampaignPvE' else []
        if action not in ('test_frame_rate', 'selection', 'ready', 'start', 'click'):
            raise OfflineBoundaryError('Unexpected setup command: ' + action)
        self.mutations.append(dict(role=role, action=action, at=self.clock.now,
            states={r: self.native_state(r) for r in self.driver.roles}))
        if action == 'selection':
            for state in self.current.values():
                player = pilot(state, role)
                if 'aircraft' in parameters: player['selected'] = parameters['aircraft']
                if 'loadout' in parameters: player['loadout'] = parameters['loadout']
        elif action == 'ready':
            for state in self.current.values():
                pilot(state, role)['ready'] = True
        elif action == 'start':
            self.started_mode = self.native_state('Host')['gameMode']
            self.started = True
            flight = states()
            for peer_role, state in self.current.items():
                state['state'] = 'InGame'
                for player in state['players']:
                    player['aircraft'] = clone(next(p['aircraft'] for p in flight[peer_role]['players']
                                                    if p['peer'] == player['peer']))
        return 'requested'

    def finish(self):
        super().finish()
        write_json(self.root / 'setup-mutations.json', self.mutations)


class OfflineCase(unittest.TestCase):
    def setUp(self):
        self.fixtures = []

    def fixture(self, cls=Fixture, suffix='case'):
        root = CONFIG.evidence / 'cases' / self.id().rsplit('.', 2)[-2] / self._testMethodName / suffix
        fixture = cls(root)
        self.fixtures.append(fixture)
        return fixture

    def tearDown(self):
        for fixture in self.fixtures:
            fixture.finish()

    def saved(self, fixture):
        return json.loads((fixture.root / 'performance.json').read_text(encoding='utf-8'))

    def assert_rejected(self, fixture, method, evidence_key):
        with self.assertRaises(AssertionError, msg='driver accepted invalid ' + evidence_key):
            fixture.invoke(method)
        saved = self.saved(fixture)
        self.assertIn('failure', saved)
        self.assertIn(evidence_key, saved)
        return saved


class DriverBoundaryTests(OfflineCase):
    def test_imports_are_fake_and_no_probe_or_winapi_module_was_loaded(self):
        f = self.fixture()
        self.assertNotIn('probe', f.imports)
        self.assertNotIn('ctypes', f.imports)
        self.assertIs(f.module.native_performance.Benchmark.__mro__[1], FakeBenchmark)
        self.assertEqual(f.module.Recorder.__module__, __name__)

    def test_hash_and_runway_parameters_cross_actual_call_wrapper(self):
        f = self.fixture()
        f.handler = lambda role, action, p: p
        self.assertEqual(f.driver.call('Host', 'performance', op='configure')['expectedSha256'],
                         f.driver.options.expected_sha256.upper())
        self.assertEqual(f.driver.call('Host', 'performance_workload', op='start')['expectedSha256'],
                         f.driver.options.expected_sha256.upper())
        self.assertEqual(f.driver.call('Host', 'selection', spawn=0)['spawn'], 1)
        f.driver.options.scenario = 'trace'
        self.assertEqual(f.driver.call('Host', 'selection', spawn=0)['spawn'], 0)

    def test_motion_disable_contract_is_owned_by_parent_dispatcher(self):
        source = (CONFIG.source.parent / 'RuntimeProbe.cs').read_text(encoding='utf-8-sig')
        block = source.split('case "motion_trace":', 1)[1].split('case ', 1)[0]
        for text in ('"disable"', 'ShutdownMotionTrace()', 'hooksInstalled', 'Harmony.HasAnyPatches(MtHarmonyId)',
                     'return MotionTrace(session, command)'):
            self.assertIn(text, block)


class SetupTests(OfflineCase):
    def assert_setup_started_after(self, fixture, ready_at, campaign=True):
        mutations = fixture.mutations
        self.assertTrue(mutations, 'setup never reached its driver commands')
        self.assertGreaterEqual(min(row['at'] for row in mutations), ready_at)
        self.assertEqual(len([row for row in mutations if row['action'] == 'start']), 1)
        for row in mutations:
            self.assertTrue(all(s.get('liveTestDefaultsApplied') is True for s in row['states'].values()),
                            'driver mutation preceded native defaults: ' + repr(row))
            if campaign:
                self.assertEqual(row['states']['Host']['gameMode'], 'CampaignPvE')
        self.assertIn('flight', self.saved(fixture))

    def test_setup_campaign_waits_for_every_roles_delayed_defaults(self):
        for roles, delayed in ((('Host',), 'Host'), (ROLES, 'Host'), (ROLES, 'Client')):
            with self.subTest(roles=roles, delayed=delayed):
                f = self.fixture(SetupFixture, str(len(roles)) + '-' + delayed)
                f.use_roles(roles)
                ready_at = f.clock.now + 2
                f.defaults_at[delayed] = ready_at
                f.invoke('setup')
                self.assert_setup_started_after(f, ready_at)
                before_ready = [c for c in f.calls if c['action'] == 'status' and
                                c['response'].get('liveTestDefaultsApplied') is False]
                self.assertTrue(before_ready)

    def test_setup_campaign_waits_for_host_mode_after_defaults_are_applied(self):
        for roles in (('Host',), ROLES):
            with self.subTest(roles=roles):
                f = self.fixture(SetupFixture, str(len(roles)) + '-roles')
                f.use_roles(roles)
                ready_at = f.mode_at = f.clock.now + 2
                f.invoke('setup')
                self.assert_setup_started_after(f, ready_at)
                rejected = [c['response'] for c in f.calls if c['role'] == 'Host' and c['action'] == 'status'
                            and c['response']['gameMode'] == 'Dogfight']
                self.assertTrue(rejected)
                self.assertTrue(all(s['liveTestDefaultsApplied'] is True for s in rejected))

    def test_setup_wrong_campaign_mode_times_out_in_lobby_without_starting(self):
        for wrong_mode in ('Dogfight', None):
            with self.subTest(mode=wrong_mode):
                f = self.fixture(SetupFixture, str(wrong_mode))
                f.use_roles(('Host',))
                f.host_mode_after = wrong_mode
                began = f.clock.now
                saved = self.assert_rejected(f, 'setup', 'failed_lobby')
                self.assertEqual(f.mutations, [])
                self.assertFalse(any(c['action'] in ('start', 'selection', 'buttons') for c in f.calls))
                self.assertEqual(saved['failed_lobby']['Host']['gameMode'], wrong_mode)
                self.assertEqual(saved['failure']['message'], 'Precondition timed out: lobby')
                self.assertEqual(f.clock.now - began, 90)

    def test_setup_unapplied_null_or_missing_defaults_cannot_start(self):
        for value, name in ((False, 'false'), (None, 'null'), (SetupFixture.MISSING, 'missing')):
            with self.subTest(defaults=name):
                f = self.fixture(SetupFixture, name)
                f.defaults_at['Client'] = f.clock.now + 1000
                f.defaults_before['Client'] = value
                began = f.clock.now
                saved = self.assert_rejected(f, 'setup', 'failed_lobby')
                self.assertEqual(f.mutations, [])
                rejected = saved['failed_lobby']['Client']
                if value is SetupFixture.MISSING:
                    self.assertNotIn('liveTestDefaultsApplied', rejected)
                else:
                    self.assertIs(rejected['liveTestDefaultsApplied'], value)
                self.assertEqual(f.clock.now - began, 90)

    def test_setup_noncampaign_delays_selection_but_does_not_require_campaign_mode(self):
        f = self.fixture(SetupFixture)
        f.driver.options.campaign = False
        f.host_mode_after = 'Dogfight'
        ready_at = f.defaults_at['Client'] = f.clock.now + 2
        f.invoke('setup')
        self.assert_setup_started_after(f, ready_at, campaign=False)
        self.assertEqual(f.started_mode, 'Dogfight')
        self.assertEqual(len([c for c in f.calls if c['action'] == 'selection']), 3)
        self.assertFalse(any(c['action'] in ('buttons', 'click') for c in f.calls))

    def test_setup_preserves_original_lobby_state_and_roster_predicate(self):
        for blocked in ('state', 'roster'):
            with self.subTest(blocked=blocked):
                f = self.fixture(SetupFixture, blocked)
                ready_at = f.clock.now + 2
                def modify(role, state):
                    if role == 'Client' and f.clock.now < ready_at:
                        if blocked == 'state': state['state'] = 'Loading'
                        else: state['players'] = state['players'][:1]
                f.lobby_modifier = modify
                f.invoke('setup')
                self.assert_setup_started_after(f, ready_at)
                accepted = self.saved(f)['lobby']
                self.assertEqual(accepted['Client']['state'], 'ClientLobby')
                self.assertEqual(len(accepted['Client']['players']), 2)

    def test_setup_gate_does_not_change_other_wait_labels(self):
        f = self.fixture()
        f.driver.options.campaign = True
        for label in ('loadedMods', 'flight', 'client_returned_lobby', 'readied'):
            with self.subTest(label=label):
                reply = dict(complete=True, liveTestDefaultsApplied=False, gameMode='Dogfight')
                began = f.clock.now
                observed = f.driver.wait(label, lambda: reply, lambda s: s['complete'], timeout=2)
                self.assertEqual(observed, reply)
                self.assertEqual(f.clock.now, began)


class DeclaredMotionLimitsTests(OfflineCase):
    def assert_original_reports_retained(self, fixture, row):
        self.assertTrue(row['exportComplete'] and row['collected'])
        self.assertTrue(row['cpuAligned'])
        for role in ROLES:
            raw = json.loads(Path(row['traceFiles'][role]).read_text(encoding='utf-8'))
            self.assertEqual(raw['unsupported'], fixture.reports[role]['unsupported'])
            self.assertEqual(row['reports'][role]['unsupported'], fixture.reports[role]['unsupported'])
            self.assertEqual(raw['summary'], fixture.reports[role]['summary'])
            for section in ('events', 'captures', 'presentation'):
                self.assertEqual(raw[section], fixture.sections[role][section])

    def test_limits_five_frozen_declarations_are_accepted_and_preserved(self):
        f = self.fixture(RealAlignmentMotionFixture)
        self.assertEqual(len(f.declared_limits), 5)
        f.reports['Client']['unsupported'] = list(reversed(f.declared_limits))
        f.window()
        row = self.saved(f)['motionWindows'][0]
        self.assertTrue(row['traceValid'])
        self.assertEqual(f.module.MOTION_DECLARED_LIMITS, set(f.declared_limits))
        self.assertTrue(all(r['summary']['missingHooks'] == 0 for r in row['reports'].values()))
        self.assert_original_reports_retained(f, row)

    def test_limits_unknown_or_near_match_is_rejected_after_raw_save(self):
        for variant in ('unknown', 'near-match'):
            with self.subTest(variant=variant):
                f = self.fixture(RealAlignmentMotionFixture, variant)
                unknown = 'UnknownAdditionalObserver: unsupported' if variant == 'unknown' else f.declared_limits[0] + ' '
                f.reports['Client']['unsupported'].append(unknown)
                with self.assertRaises(AssertionError):
                    f.window()
                row = self.saved(f)['motionWindows'][0]
                self.assertFalse(row['traceValid'])
                self.assertEqual(row['reports']['Client']['summary']['missingHooks'], 0)
                self.assert_original_reports_retained(f, row)

    def test_limits_missing_exact_signature_is_not_a_declared_measurement_limit(self):
        f = self.fixture(RealAlignmentMotionFixture)
        f.reports['Client']['unsupported'].append('WorldCodec.ReadRecord: missing exact signature')
        f.reports['Client']['summary'].update(missingHooks=1, traceComplete=False)
        with self.assertRaises(AssertionError):
            f.window()
        row = self.saved(f)['motionWindows'][0]
        self.assertFalse(row['traceValid'])
        self.assert_original_reports_retained(f, row)

    def test_limits_missing_hook_count_is_required_even_with_complete_flags(self):
        # Deliberately contradictory metadata tests the independent count guard;
        # native MtSummary normally also clears traceComplete for a missing hook.
        for variant in ('empty-list', 'declared-only'):
            with self.subTest(variant=variant):
                f = self.fixture(RealAlignmentMotionFixture, variant)
                if variant == 'empty-list':
                    f.reports['Client']['unsupported'] = []
                    f.reports['Host']['unsupported'] = []
                f.reports['Client']['summary']['missingHooks'] = 1
                with self.assertRaises(AssertionError):
                    f.window()
                row = self.saved(f)['motionWindows'][0]
                self.assertFalse(row['traceValid'])
                self.assertTrue(row['reports']['Client']['summary']['traceComplete'])
                self.assert_original_reports_retained(f, row)


class MotionTests(OfflineCase):
    def test_pagination_keeps_all_sections_and_global_capture_indices(self):
        f = self.fixture(MotionFixture)
        for role in ROLES:
            f.sections[role]['events'] = [dict(Stage=8, Tick=i, Key={'Owner': 22}, Outcome=0) for i in range(4101)]
            f.sections[role]['captures'] = [dict(EventIndex=i, Tick=i, X=i) for i in range(4101)]
            f.sections[role]['presentation'] = [dict(Tick=i, HasReturn=True, HasBody=True, Completed=True) for i in range(2048)]
            f.reports[role]['summary'].update(eventCount=4101, captureCount=4101, presentationCount=2048)
        f.window()
        row = f.driver.result['motionWindows'][0]
        for role in ROLES:
            raw = json.loads(Path(row['traceFiles'][role]).read_text(encoding='utf-8'))
            for section in ('events', 'captures', 'presentation'):
                self.assertEqual(raw[section], f.sections[role][section])
                offsets = [c['parameters']['offset'] for c in f.calls if c['role'] == role
                           and c['action'] == 'motion_trace' and c['parameters'].get('section') == section]
                self.assertEqual(offsets, [0, 4096] if section != 'presentation' else [0])
            self.assertEqual(raw['before'], f.reports[role]['before'])
            self.assertEqual(raw['after'], f.reports[role]['after'])
        self.assertTrue(row['traceValid'])

    def test_actual_per_role_start_stop_and_frequency_feed_alignment(self):
        f = self.fixture(MotionFixture)
        f.window()
        self.assertEqual(len(f.alignments), 2)
        for aligned in f.alignments:
            role = aligned['role']
            report = f.reports[role]
            self.assertEqual(aligned['mapping']['role'], role)
            self.assertEqual(aligned['native'], dict(startTicks=report['startTicks'], endTicks=report['stopTicks'],
                stopwatchFrequency=report['clockFrequency'],
                measuredSeconds=(report['stopTicks'] - report['startTicks']) / report['clockFrequency'], reason='duration'))
        self.assertTrue(all(r.started and r.stopped for r in f.recorders))
        self.assertEqual(f.native_counts, dict(start=2, disable=2))

    def test_rejects_incomplete_overflow_unsupported_exception_after_raw_save(self):
        variants = {
            'events': dict(traceComplete=False), 'captures': dict(captureComplete=False),
            'presentation': dict(presentationComplete=False),
            'event-overflow': dict(traceComplete=False, overflow=1),
            'boundary-overflow': dict(traceComplete=False, boundaryOverflow=1),
            'capture-overflow': dict(captureComplete=False, captureOverflow=1),
            'presentation-overflow': dict(presentationComplete=False, presentationOverflow=1),
            'original-exception': dict(originalExceptions=1),
            'unsupported': dict(traceComplete=False, missingHooks=1),
        }
        for name, changes in variants.items():
            with self.subTest(name=name):
                f = self.fixture(MotionFixture, name)
                f.reports['Client']['summary'].update(changes)
                if name == 'unsupported':
                    f.reports['Client']['unsupported'] = ['WorldCodec.ReadRecord: missing exact signature']
                with self.assertRaises(AssertionError):
                    f.window()
                saved = self.saved(f)['motionWindows'][0]
                self.assertFalse(saved['traceValid'])
                raw = json.loads(Path(saved['traceFiles']['Client']).read_text(encoding='utf-8'))
                self.assertEqual(raw['summary'], f.reports['Client']['summary'])
                self.assertEqual(raw['events'], f.sections['Client']['events'])
                self.assertTrue(f.recorders[0].stopped)

    def test_clean_reset_or_scope_freeze_cannot_pass_as_requested_window(self):
        # MtFreeze can finish at a reset/update boundary with no pending calls;
        # all three completeness flags legitimately remain true in that case.
        for reason in ('world_reset_boundary', 'scope_changed'):
            with self.subTest(reason=reason):
                f = self.fixture(MotionFixture, reason)
                f.reports['Client']['stopReason'] = reason
                f.reports['Client']['stopTicks'] = ORIGINS['Client'] + 5 * FREQUENCIES['Client']
                f.statuses['Client']['stopTicks'] = f.reports['Client']['stopTicks']
                with self.assertRaises(AssertionError, msg='short clean reset accepted as traceValid'):
                    f.window()
                saved = self.saved(f)['motionWindows'][0]
                self.assertFalse(saved['traceValid'])
                self.assertEqual(saved['reports']['Client']['stopReason'], reason)
                self.assertTrue(Path(saved['traceFiles']['Client']).is_file())

    def test_unfrozen_capture_is_rejected_and_recorder_stops(self):
        f = self.fixture(MotionFixture)
        f.statuses['Client'].update(running=True, frozen=False)
        with self.assertRaises(AssertionError):
            f.window()
        self.assertTrue(f.recorders[0].stopped)
        self.assertNotIn('traceValid', f.driver.result['motionWindows'][0])

    def test_decoder_samples_are_not_promoted_to_socket_timing_or_loss_claims(self):
        f = self.fixture(MotionFixture)
        f.window()
        row = f.driver.result['motionWindows'][0]
        # Native Decode observations must be retained verbatim. Driver-owned
        # fields must not invent a socket timeline or network-loss verdict.
        for role in ROLES:
            raw = json.loads(Path(row['traceFiles'][role]).read_text(encoding='utf-8'))
            self.assertEqual(raw['events'], f.sections[role]['events'])
        derived = {k: v for k, v in row.items() if k not in ('reports', 'starts', 'stops')}
        def keys(value):
            if isinstance(value, dict):
                for key, item in value.items():
                    yield key
                    yield from keys(item)
            elif isinstance(value, list):
                for item in value:
                    yield from keys(item)
        self.assertFalse(any(re.search(r'socket.*(time|latency|arrival)|networkLoss|packetLoss', key, re.I)
                             for key in keys(derived)))


class MotionAlignmentTests(OfflineCase):
    def assert_complete_raw(self, fixture, role):
        row = fixture.driver.result['motionWindows'][0]
        raw = json.loads(Path(row['traceFiles'][role]).read_text(encoding='utf-8'))
        for section in ('events', 'captures', 'presentation'):
            self.assertEqual(raw[section], fixture.sections[role][section])
        self.assertEqual(raw['stopReason'], fixture.reports[role]['stopReason'])
        self.assertEqual(raw['summary'], fixture.reports[role]['summary'])
        self.assertEqual(raw['before'], fixture.reports[role]['before'])
        self.assertEqual(raw['after'], fixture.reports[role]['after'])
        return raw

    def test_alignment_actual_helper_requires_reason_header(self):
        f = self.fixture(RealAlignmentMotionFixture)
        functions = f.real_alignment_functions
        self.assertEqual(Path(functions['aligned_summary'].__code__.co_filename), CONFIG.source.parent / 'performance_process.py')
        self.assertNotIn('ctypes', functions['aligned_summary'].__globals__)
        self.assertEqual(functions['aligned_summary'].__globals__['os'].cpu_count(), 8)
        report = f.reports['Host']
        mapping = functions['clock_mapping'](f.calibrate('Host') + f.calibrate('Host'))
        legacy = dict(startTicks=report['startTicks'], endTicks=report['stopTicks'],
                      stopwatchFrequency=report['clockFrequency'], measuredSeconds=60)
        with self.assertRaisesRegex(KeyError, 'reason'):
            functions['aligned_summary'](f.external_samples, 'Host', legacy, mapping)

    def test_alignment_driver_uses_real_helper_with_duration_header_and_original_report(self):
        f = self.fixture(RealAlignmentMotionFixture)
        f.window()
        row = self.saved(f)['motionWindows'][0]
        self.assertTrue(row['cpuAligned'])
        self.assertTrue(row['traceValid'])
        self.assertEqual(row['alignmentErrors'], {})
        self.assertEqual(set(row['external']), set(ROLES))
        for call in f.alignments:
            self.assertEqual(call['native']['reason'], 'duration')
            report = f.reports[call['role']]
            self.assertEqual(call['native']['endTicks'], report['stopTicks'])
            self.assertEqual(call['native']['startTicks'], report['startTicks'])
            self.assertEqual(call['native']['stopwatchFrequency'], report['clockFrequency'])
        for role in ROLES:
            self.assert_complete_raw(f, role)
            self.assertEqual(row['reports'][role]['stopReason'], 'deadline')
            self.assertGreater(row['external'][role]['memorySamples'], 0)
            self.assertIn('cpuSecondsInterpolated', row['external'][role])
            self.assertNotIn('spy', row['external'][role])
        self.assertEqual(len(f.alignment_boundaries), 2)
        for boundary in f.alignment_boundaries:
            self.assertTrue(boundary['rawExists'] and boundary['pointerSaved'], boundary)
            self.assertEqual(boundary['stopReason'], 'deadline')

    def test_alignment_arithmetic_failure_preserves_raw_and_other_role_cpu(self):
        f = self.fixture(RealAlignmentMotionFixture)
        f.break_client_coverage()
        f.window()
        row = self.saved(f)['motionWindows'][0]
        self.assertTrue(row['collected'] and row['traceValid'])
        self.assertFalse(row['cpuAligned'])
        self.assertEqual(set(row['external']), {'Host'})
        self.assertEqual(row['alignmentErrors'], {'Client': dict(type='ValueError',
            message='External samples do not cover full native window plus clock uncertainty')})
        for role in ROLES:
            self.assert_complete_raw(f, role)
        self.assertTrue(all(b['rawExists'] and b['pointerSaved'] for b in f.alignment_boundaries))
        self.assertEqual(f.native_counts['disable'], 2)
        self.assertTrue(all(r.stopped for r in f.recorders))

    def test_alignment_non_deadline_reason_remains_invalid_after_raw_preservation(self):
        f = self.fixture(RealAlignmentMotionFixture)
        f.reports['Client']['stopReason'] = 'world_reset_boundary'
        with self.assertRaises(AssertionError):
            f.window()
        row = self.saved(f)['motionWindows'][0]
        self.assertFalse(row['traceValid'])
        self.assertFalse(row['cpuAligned'])
        self.assertEqual(row['alignmentErrors']['Client']['type'], 'ValueError')
        client = next(call for call in f.alignments if call['role'] == 'Client')
        self.assertEqual(client['native']['reason'], 'world_reset_boundary')
        for role in ROLES:
            self.assert_complete_raw(f, role)

    def test_alignment_streamed_pagination_writes_each_page_before_next_fetch(self):
        f = self.fixture(MotionFixture)
        for role in ROLES:
            f.sections[role]['events'] = [dict(Stage=8, Tick=i, Key={'Owner': 22}, Outcome=0) for i in range(4101)]
            f.sections[role]['captures'] = [dict(EventIndex=i, Tick=i, X=i) for i in range(4101)]
            f.sections[role]['presentation'] = [dict(Tick=i, HasReturn=True, HasBody=True, Completed=True) for i in range(2048)]
            f.reports[role]['summary'].update(eventCount=4101, captureCount=4101, presentationCount=2048)
        progress = {role: dict(characters=0, maxWrite=0, closed=False) for role in ROLES}
        page_boundaries, aggregate_serializations = [], []
        original_response = f.handler
        original_open = Path.open

        class ObservedStream:
            def __init__(self, stream, role):
                self.stream, self.role = stream, role

            def __enter__(self):
                self.stream.__enter__()
                return self

            def __exit__(self, *args):
                result = self.stream.__exit__(*args)
                progress[self.role]['closed'] = True
                return result

            def write(self, text):
                record = progress[self.role]
                record['characters'] += len(text)
                record['maxWrite'] = max(record['maxWrite'], len(text))
                return self.stream.write(text)

            def __getattr__(self, name):
                return getattr(self.stream, name)

        def observe_open(path, *args, **kwargs):
            stream = original_open(path, *args, **kwargs)
            if path.parent == f.root:
                for role in ROLES:
                    if path.name == 'offline-motion-' + role + '-motion.json' and stream.mode.startswith('w'):
                        return ObservedStream(stream, role)
            return stream

        def observe_page(role, action, parameters):
            if action == 'motion_trace' and parameters.get('op') == 'report' and parameters.get('section'):
                page_boundaries.append(dict(role=role, section=parameters['section'], offset=parameters['offset'],
                                            charactersWritten=progress[role]['characters']))
            return original_response(role, action, parameters)

        def observe_serialization(value):
            if isinstance(value, dict) and any(section in value for section in ('events', 'captures', 'presentation')):
                aggregate_serializations.append('whole-trace-container')
            if isinstance(value, list) and len(value) > 4096:
                aggregate_serializations.append('more-than-one-page')

        def dumps(value, *args, **kwargs):
            observe_serialization(value)
            return json.dumps(value, *args, **kwargs)

        def dump(value, stream, *args, **kwargs):
            observe_serialization(value)
            return json.dump(value, stream, *args, **kwargs)

        f.handler = observe_page
        f.module.json = types.SimpleNamespace(dump=dump, dumps=dumps)
        with patch.object(Path, 'open', observe_open):
            f.window()
        write_json(f.root / 'stream-observations.json', dict(progress=progress, pageBoundaries=page_boundaries,
                   aggregateSerializations=aggregate_serializations, processMemoryMeasured=False))
        for role in ROLES:
            self.assert_complete_raw(f, role)
            for section in ('events', 'captures'):
                pages = [p for p in page_boundaries if p['role'] == role and p['section'] == section]
                self.assertEqual([p['offset'] for p in pages], [0, 4096])
                self.assertGreater(pages[1]['charactersWritten'], pages[0]['charactersWritten'],
                                   'driver buffered a whole section before writing')
            presentation = next(p for p in page_boundaries if p['role'] == role and p['section'] == 'presentation')
            captures = [p for p in page_boundaries if p['role'] == role and p['section'] == 'captures']
            self.assertGreater(presentation['charactersWritten'], captures[-1]['charactersWritten'])
            self.assertTrue(progress[role]['closed'])
            self.assertLess(progress[role]['maxWrite'], 4096)
        self.assertEqual(aggregate_serializations, [])


class PageIntegrityTests(OfflineCase):
    def assert_coverage_persisted_before_alignment(self, fixture, row):
        self.assertEqual(len(fixture.alignment_boundaries), len(ROLES))
        for boundary in fixture.alignment_boundaries:
            self.assertTrue(boundary['rawExists'] and boundary['pointerSaved'], boundary)
            self.assertIsNotNone(boundary.get('pageCoverageSaved'), 'coverage receipt was not saved before alignment')
            self.assertEqual(boundary['pageCoverageSaved'], row['pageCoverage'][boundary['role']])

    def reject_and_read(self, fixture, bad_section):
        with self.assertRaises(AssertionError, msg='invalid page export was accepted'):
            fixture.window()
        row = self.saved(fixture)['motionWindows'][0]
        self.assertTrue(row['collectionAttempted'])
        self.assertFalse(row['collected'])
        self.assertFalse(row['exportComplete'])
        self.assertFalse(row['traceValid'])
        self.assertTrue(row['cpuAligned'], 'export failure must not invalidate otherwise valid CPU arithmetic')
        self.assertEqual(row['alignmentErrors'], {})
        self.assert_coverage_persisted_before_alignment(fixture, row)
        raw_by_role = {}
        for role in ROLES:
            raw = raw_by_role[role] = json.loads(Path(row['traceFiles'][role]).read_text(encoding='utf-8'))
            for section in fixture.count_keys:
                coverage = row['pageCoverage'][role][section]
                self.assertEqual(coverage['expected'], len(fixture.sections[role][section]))
                self.assertEqual(coverage['stored'], len(raw[section]))
                self.assertEqual(sum(p['count'] for p in coverage['pages']), coverage['stored'])
                if role == 'Host' and section == bad_section:
                    self.assertFalse(coverage['complete'])
                    self.assertTrue(coverage['errors'])
                else:
                    self.assertTrue(coverage['complete'])
                    self.assertEqual(coverage['errors'], [])
                    self.assertEqual(raw[section], fixture.sections[role][section])
        self.assertEqual(fixture.native_counts['disable'], 2)
        self.assertTrue(all(r.stopped for r in fixture.recorders))
        return row['pageCoverage']['Host'][bad_section], raw_by_role['Host'][bad_section]

    def test_pages_complete_and_declared_empty_counts_are_saved_before_alignment(self):
        for mode in ('multipage', 'declared-empty'):
            with self.subTest(mode=mode):
                f = self.fixture(PageIntegrityMotionFixture, mode)
                if mode == 'multipage':
                    f.resize('Host', 'events', 4101)
                    f.resize('Host', 'captures', 4101)
                    f.resize('Host', 'presentation', 2048)
                else:
                    f.resize('Host', 'presentation', 0)
                f.window()
                row = self.saved(f)['motionWindows'][0]
                self.assert_coverage_persisted_before_alignment(f, row)
                self.assertTrue(row['exportComplete'] and row['traceValid'] and row['cpuAligned'])
                for role in ROLES:
                    for section, values in f.sections[role].items():
                        coverage = row['pageCoverage'][role][section]
                        self.assertEqual(coverage['expected'], len(values))
                        self.assertEqual(coverage['stored'], len(values))
                        self.assertTrue(coverage['complete'])
                        self.assertEqual(coverage['errors'], [])
                        self.assertEqual([p['requestedOffset'] for p in coverage['pages']],
                                         [0, 4096] if len(values) > 4096 else [0])
                        for page in coverage['pages']:
                            self.assertEqual(page['offset'], page['requestedOffset'])
                            self.assertEqual(page['section'], section)
                            self.assertEqual(page['total'], len(values))
                            self.assertLessEqual(page['count'], 4096)
                            end = page['offset'] + page['count']
                            self.assertEqual(page['nextOffset'], end if end < len(values) else None)

    def test_pages_truncation_preserves_received_rows_but_rejects_export(self):
        for target in ('events', 'captures', 'presentation'):
            with self.subTest(section=target):
                f = self.fixture(PageIntegrityMotionFixture, target)
                def truncate(section, offset, page):
                    if section == target and offset == 0:
                        page.update(data=page['data'][:2], nextOffset=None)
                    return page
                f.mutate_page = truncate
                coverage, raw = self.reject_and_read(f, target)
                self.assertEqual(raw, f.sections['Host'][target][:2])
                self.assertEqual((coverage['expected'], coverage['stored']), (5, 2))
                self.assertEqual(coverage['pages'][0]['nextOffset'], None)
                self.assertIn('Page sequence is truncated or skips records', coverage['errors'])

    def test_pages_skipped_next_offset_cannot_hide_missing_rows(self):
        for target in ('events', 'captures', 'presentation'):
            with self.subTest(section=target):
                f = self.fixture(PageIntegrityMotionFixture, target)
                def skip(section, offset, page):
                    if section == target and offset == 0:
                        page.update(data=page['data'][:2], nextOffset=4)
                    return page
                f.mutate_page = skip
                coverage, raw = self.reject_and_read(f, target)
                self.assertEqual(raw, f.sections['Host'][target][:2])
                self.assertEqual(len(coverage['pages']), 1)
                self.assertEqual(coverage['pages'][0]['nextOffset'], 4)
                self.assertIn('Page sequence is truncated or skips records', coverage['errors'])

    def test_pages_wrong_window_or_page_identity_fails_even_when_counts_match(self):
        changes = dict(productionSha256='0' * 64, startTicks=ORIGINS['Host'] + 1,
                       stopTicks=ORIGINS['Host'] + 61 * FREQUENCIES['Host'],
                       stopReason='scope_changed', offset=1, section='captures', total=6)
        for field, wrong in changes.items():
            with self.subTest(field=field):
                f = self.fixture(PageIntegrityMotionFixture, field)
                def mismatch(section, offset, page):
                    if section == 'events' and offset == 0:
                        page[field] = wrong
                    return page
                f.mutate_page = mismatch
                coverage, raw = self.reject_and_read(f, 'events')
                self.assertEqual(raw, f.sections['Host']['events'])
                self.assertEqual((coverage['expected'], coverage['stored']), (5, 5))
                expected = 'Page belongs to a different native window' if field in (
                    'productionSha256', 'startTicks', 'stopTicks', 'stopReason') else 'Page identity/count differs from frozen report'
                self.assertIn(expected, coverage['errors'])

    def test_pages_empty_reply_for_nonempty_section_is_rejected(self):
        for target in ('events', 'captures', 'presentation'):
            with self.subTest(section=target):
                f = self.fixture(PageIntegrityMotionFixture, target)
                def empty(section, offset, page):
                    if section == target and offset == 0:
                        page.update(data=[], nextOffset=None)
                    return page
                f.mutate_page = empty
                coverage, raw = self.reject_and_read(f, target)
                self.assertEqual(raw, [])
                self.assertEqual((coverage['expected'], coverage['stored']), (5, 0))
                self.assertIn('Invalid page length/progress', coverage['errors'])

    def test_pages_fetch_failure_preserves_partial_and_attempts_other_sections(self):
        for target in ('events', 'captures', 'presentation'):
            with self.subTest(section=target):
                f = self.fixture(PageIntegrityMotionFixture, target)
                failure_offset = 0 if target == 'presentation' else 4096
                if failure_offset:
                    f.resize('Host', target, 4101)
                def fail_fetch(section, offset, page):
                    if section == target and offset == failure_offset:
                        raise TimeoutError('offline page fetch failed')
                    return page
                f.mutate_page = fail_fetch
                coverage, raw = self.reject_and_read(f, target)
                self.assertEqual(raw, f.sections['Host'][target][:failure_offset])
                self.assertEqual(coverage['stored'], failure_offset)
                self.assertEqual(len(coverage['pages']), 1 if failure_offset else 0)
                self.assertIn('TimeoutError: offline page fetch failed', coverage['errors'])
                self.assertTrue(any(c['role'] == 'Host' and c['action'] == 'motion_trace'
                    and c['parameters'].get('section') == target and c['parameters'].get('offset') == failure_offset
                    for c in f.calls))

    def test_pages_larger_than_requested_limit_are_preserved_and_rejected(self):
        f = self.fixture(PageIntegrityMotionFixture)
        f.resize('Host', 'events', 4101)
        def oversized(section, offset, page):
            if section == 'events' and offset == 0:
                page.update(data=clone(f.sections['Host']['events']), nextOffset=None)
            return page
        f.mutate_page = oversized
        coverage, raw = self.reject_and_read(f, 'events')
        self.assertEqual(raw, f.sections['Host']['events'])
        self.assertEqual(coverage['pages'][0]['count'], 4101)
        self.assertIn('Invalid page length/progress', coverage['errors'])


class OptionalQualityTests(OfflineCase):
    def raw_without_duplicate_keys(self, path):
        def unique(pairs):
            result = {}
            for key, value in pairs:
                self.assertNotIn(key, result, 'duplicate serialized key: ' + key)
                result[key] = value
            return result
        return json.loads(Path(path).read_text(encoding='utf-8'), object_pairs_hook=unique)

    def assert_core_retained(self, fixture, row):
        self.assertTrue(row['coreExportComplete'] and row['traceValid'])
        self.assertTrue(row['cpuAligned'])
        for role in ROLES:
            raw = self.raw_without_duplicate_keys(row['traceFiles'][role])
            for section in ('events', 'captures', 'presentation'):
                self.assertEqual(raw[section], fixture.sections[role][section])
                self.assertTrue(row['pageCoverage'][role][section]['complete'])
            self.assertEqual(raw['unsupported'], fixture.declared_limits)
        self.assertEqual(len(fixture.alignment_boundaries), 2)
        for boundary in fixture.alignment_boundaries:
            self.assertTrue(boundary['rawExists'] and boundary['pointerSaved'])
            self.assertEqual(boundary['pageCoverageSaved'], row['pageCoverage'][boundary['role']])
        self.assertEqual(fixture.native_counts['disable'], 2)

    def test_quality_full_capacity_rows_preserve_separate_root_metadata(self):
        f = self.fixture(QualityMotionFixture)
        for role in ROLES:
            f.set_quality(role, 64)
        original = {r: clone(f.reports[r]['quality']) for r in ROLES}
        f.window()
        row = self.saved(f)['motionWindows'][0]
        self.assert_core_retained(f, row)
        self.assertTrue(row['exportComplete'] and row['collected'])
        self.assertEqual(row['qualityExportComplete'], dict(Host=True, Client=True))
        for role in ROLES:
            raw = self.raw_without_duplicate_keys(row['traceFiles'][role])
            self.assertEqual(raw['quality'], original[role])
            self.assertEqual(row['reports'][role]['quality'], original[role])
            self.assertEqual(raw['qualityRows'], f.sections[role]['quality'])
            coverage = row['pageCoverage'][role]['quality']
            self.assertEqual((coverage['expected'], coverage['stored']), (64, 64))
            self.assertEqual(coverage['errors'], [])
            self.assertTrue(coverage['complete'])
            self.assertEqual(coverage['pages'], [dict(requestedOffset=0, offset=0, total=64,
                                                     count=64, nextOffset=None, section='quality')])
            self.assertEqual(len([c for c in f.calls if c['role'] == role and c['action'] == 'motion_trace'
                                  and c['parameters'].get('section') == 'quality']), 1)

    def test_quality_absent_null_or_native_unavailable_does_not_fail_core(self):
        for variant in ('absent', 'null', 'native-unavailable'):
            with self.subTest(variant=variant):
                f = self.fixture(QualityMotionFixture, variant)
                if variant == 'absent':
                    del f.reports['Host']['quality']
                elif variant == 'null':
                    f.reports['Host']['quality'] = None
                else:
                    f.set_quality('Host', 0)
                    f.reports['Host']['quality'].update(qualityComplete=False, policyInputsComplete=False,
                        pendingTimersComplete=False, pendingPacketTypesComplete=False, qualityErrors=3,
                        missingHooks=3, inputLayoutAvailable=False, pendingLayoutAvailable=False,
                        hooks=[], limitations=['Optional quality getter unavailable'])
                original = clone(f.reports['Host'].get('quality'))
                f.window()
                row = self.saved(f)['motionWindows'][0]
                self.assert_core_retained(f, row)
                self.assertTrue(row['exportComplete'] and row['collected'])
                self.assertTrue(row['qualityExportComplete']['Client'])
                raw = self.raw_without_duplicate_keys(row['traceFiles']['Host'])
                self.assertEqual(raw.get('quality'), original)
                if variant == 'native-unavailable':
                    # Export completeness means all declared rows were saved;
                    # native diagnostic availability remains in its metadata.
                    self.assertTrue(row['qualityExportComplete']['Host'])
                    self.assertFalse(raw['quality']['qualityComplete'])
                    self.assertEqual(raw['qualityRows'], [])
                    self.assertEqual(row['pageCoverage']['Host']['quality']['expected'], 0)
                else:
                    self.assertFalse(row['qualityExportComplete']['Host'])
                    self.assertNotIn('qualityRows', raw)
                    self.assertNotIn('quality', row['pageCoverage']['Host'])
                    self.assertFalse(any(c['role'] == 'Host' and c['parameters'].get('section') == 'quality' for c in f.calls))
                    if variant == 'absent':
                        self.assertNotIn('quality', raw)

    def test_quality_partial_or_failed_fetch_preserves_complete_core(self):
        for variant in ('truncated', 'fetch-failure'):
            with self.subTest(variant=variant):
                f = self.fixture(QualityMotionFixture, variant)
                def fail(offset, page):
                    if variant == 'fetch-failure':
                        raise TimeoutError('offline optional quality fetch failed')
                    page.update(data=page['data'][:2], nextOffset=None)
                    return page
                f.mutate_quality = fail
                original = clone(f.reports['Host']['quality'])
                f.window()
                row = self.saved(f)['motionWindows'][0]
                self.assert_core_retained(f, row)
                self.assertTrue(row['collectionAttempted'])
                self.assertFalse(row['exportComplete'] or row['collected'])
                self.assertEqual(row['qualityExportComplete'], dict(Host=False, Client=True))
                raw = self.raw_without_duplicate_keys(row['traceFiles']['Host'])
                stored = 0 if variant == 'fetch-failure' else 2
                self.assertEqual(raw['quality'], original)
                self.assertEqual(raw['qualityRows'], f.sections['Host']['quality'][:stored])
                coverage = row['pageCoverage']['Host']['quality']
                self.assertEqual((coverage['expected'], coverage['stored']), (4, stored))
                self.assertFalse(coverage['complete'])
                error = 'TimeoutError: offline optional quality fetch failed' if variant == 'fetch-failure' else 'Page sequence is truncated or skips records'
                self.assertIn(error, coverage['errors'])
                client = self.raw_without_duplicate_keys(row['traceFiles']['Client'])
                self.assertEqual(client['qualityRows'], f.sections['Client']['quality'])

    def test_quality_success_cannot_override_failed_core_export(self):
        f = self.fixture(QualityMotionFixture)
        original_handler = f.handler
        def fail_core(role, action, parameters):
            page = original_handler(role, action, parameters)
            if role == 'Host' and action == 'motion_trace' and parameters.get('section') == 'events':
                page.update(data=[], nextOffset=None)
            return page
        f.handler = fail_core
        with self.assertRaises(AssertionError):
            f.window()
        row = self.saved(f)['motionWindows'][0]
        self.assertFalse(row['coreExportComplete'] or row['traceValid'])
        self.assertTrue(row['cpuAligned'])
        self.assertEqual(row['qualityExportComplete'], dict(Host=True, Client=True))
        self.assertFalse(row['pageCoverage']['Host']['events']['complete'])
        for role in ROLES:
            raw = self.raw_without_duplicate_keys(row['traceFiles'][role])
            self.assertEqual(raw['quality'], f.reports[role]['quality'])
            self.assertEqual(raw['qualityRows'], f.sections[role]['quality'])
            self.assertTrue(row['pageCoverage'][role]['quality']['complete'])


class PositiveBulletTests(OfflineCase):
    @staticmethod
    def case_key(mutation):
        return 'positiveBulletRepair' if mutation == 'deactivate_root' else 'positiveBulletLifespan'

    def reject(self, fixture, mutation='lifetime'):
        with self.assertRaises(AssertionError, msg='invalid bullet repair was stamped passed'):
            fixture.invoke('positive_bullet_repair', mutation)
        saved = self.saved(fixture)
        self.assertIn('failure', saved)
        case = saved[self.case_key(mutation)]
        self.assertNotIn('passed', case)
        return case

    def test_bullet_both_mutations_recover_stock_ten_second_canonical_and_retire(self):
        for mutation in ('deactivate_root', 'lifetime'):
            with self.subTest(mutation=mutation):
                f = self.fixture(BulletRepairFixture, mutation)
                f.invoke('positive_bullet_repair', mutation)
                case = self.saved(f)[self.case_key(mutation)]
                self.assertTrue(case['passed'])
                self.assertEqual(case['mutationKind'], mutation)
                self.assertEqual(case['spawn']['sourceAmmoBefore'], case['spawn']['sourceAmmoAfter'])
                self.assertEqual(case['spawn']['canonicalMotion']['Lifetime'], f.field(10))
                for obj in (case['before']['objects'][0], case['fault']['mutation']['after'], case['recovered']['objects'][0]):
                    self.assertEqual(obj['canonical']['payloadSha256'], f.spawn['canonical']['payloadSha256'])
                    self.assertEqual(obj['canonical']['Version'], f.field(f.version))
                    self.assertEqual(obj['motion']['Lifetime'], f.field(10))
                self.assertEqual(case['recovered']['objects'][0]['native']['fields']['Lifespan'], f.field(10))
                self.assertEqual(case['recovered']['objects'][0]['verification']['VerifiedVersion'], f.field(f.version))
                self.assertFalse(case['retired']['objects'][0]['recordPresent'])
                self.assertTrue(case['retired']['watches'])
                self.assertTrue(all(w['root']['activeInHierarchy'] is False for w in case['retired']['watches']))
                self.assertGreaterEqual(f.clock.now, f.retire_at)
                self.assertGreater(len(f.observations), 4, 'native verification and retirement must be polled')
                corrupt = next(c for c in f.calls if c['action'] == 'consistency_world' and c['parameters']['op'] == 'corrupt')
                self.assertEqual(corrupt['parameters'], dict(domain='transient', op='corrupt', ids=[f.object_id],
                    mutation=mutation, value=15, expectSession=1234, expectMatch=3,
                    expectVersion=f.version, expectInstance=f.native_id, minRemaining=3))
                self.assertEqual(set(c['action'] for c in f.calls), {'repair_trace', 'followup_bullet_control', 'consistency_world'})
                self.assertTrue(all(c['parameters']['op'] in ('status', 'corrupt') for c in f.calls if c['action'] == 'consistency_world'))

    def test_bullet_wrong_recovered_native_lifespan_is_rejected(self):
        for mutation in ('deactivate_root', 'lifetime'):
            with self.subTest(mutation=mutation):
                f = self.fixture(BulletRepairFixture, mutation)
                f.recovered['native']['fields']['Lifespan'] = f.field(15)
                self.reject(f, mutation)

    def test_bullet_changed_canonical_or_host_client_mismatch_is_rejected(self):
        for variant in ('host-lifetime', 'client-lifetime', 'host-client-payload', 'fault-payload',
                        'recovered-payload', 'recovered-version'):
            with self.subTest(variant=variant):
                f = self.fixture(BulletRepairFixture, variant)
                def payload(snapshot):
                    snapshot['canonical']['payloadSha256'] = 'B' * 64
                    snapshot['viewRecord']['payloadSha256'] = 'B' * 64
                if variant == 'host-lifetime':
                    f.spawn['canonicalMotion']['Lifetime'] = f.field(15)
                elif variant == 'client-lifetime':
                    f.before['motion']['Lifetime'] = f.field(15)
                elif variant == 'host-client-payload':
                    payload(f.before)
                elif variant == 'fault-payload':
                    f.fault_edit = payload
                elif variant == 'recovered-payload':
                    payload(f.recovered)
                else:
                    f.recovered['canonical']['Version'] = f.field(f.version + 1)
                    f.recovered['viewRecord']['Version'] = f.field(f.version + 1)
                    f.recovered['verification']['VerifiedVersion'] = f.field(f.version + 1)
                self.reject(f)

    def test_bullet_expiry_is_not_same_version_repair_proof(self):
        for stage in ('before', 'recovery'):
            with self.subTest(stage=stage):
                f = self.fixture(BulletRepairFixture, stage)
                f.expired_before = stage == 'before'
                f.expired_recovery = stage == 'recovery'
                self.reject(f)

    def test_bullet_native_repaired_but_verification_lost_cannot_pass(self):
        for stage in ('at-readback', 'after-readback'):
            with self.subTest(stage=stage):
                f = self.fixture(BulletRepairFixture, stage)
                if stage == 'at-readback':
                    f.recovered['verification']['Pending'] = f.field(True)
                else:
                    # A good live read is followed by passive evidence/current
                    # state losing verification, without any later re-verification.
                    f.lose_verification_after_read = True
                self.reject(f)

    def test_bullet_requires_matching_passive_event_and_clean_recorder(self):
        for variant in ('no-event', 'wrong-id', 'failed-attempt', 'observer-error', 'overflow'):
            with self.subTest(variant=variant):
                f = self.fixture(BulletRepairFixture, variant)
                def alter(report):
                    if variant == 'no-event': report['events'] = []
                    elif variant == 'wrong-id':
                        report['events'][0]['before']['id'] += 1
                        report['events'][0]['before']['canonical']['Id'] = f.field(f.object_id + 1)
                    elif variant == 'failed-attempt': report['events'][0]['attempts'][-1]['returned'] = False
                    elif variant == 'observer-error': report['observerErrors'] = 1
                    else: report['overflow'] = 1
                f.trace_edit = alter
                case = self.reject(f)
                self.assertIn('traceReport', case)

    def test_bullet_cleanup_requires_record_retirement_and_inactive_watched_root(self):
        for variant in ('record-retained', 'root-still-active', 'no-watch'):
            with self.subTest(variant=variant):
                f = self.fixture(BulletRepairFixture, variant)
                f.keep_record = variant == 'record-retained'
                f.keep_root_active = variant == 'root-still-active'
                f.remove_watch = variant == 'no-watch'
                self.reject(f)

    def test_bullet_positive_endurance_wiring_precedes_existing_moving_sequence(self):
        # Body acceptance is exercised above. This case observes only the entry
        # point order in the actual endurance method, using lifecycle seam spies.
        f = self.fixture(ControlsFixture)
        f.driver.options.positive_controls = True
        order = []
        f.driver.positive_bullet_repair = lambda mutation='deactivate_root': order.append('positive:' + mutation)
        f.driver.native_rearm_control = lambda: order.append('rearm')
        f.driver.living_reconnect = lambda: order.append('reconnect')
        f.driver.native_respawn = lambda: order.append('respawn')
        original_window = f.driver.window
        def window(label, **parameters):
            order.append(label)
            return original_window(label, **parameters)
        f.driver.window = window
        f.invoke('endurance')
        self.assertEqual(order, ['positive:deactivate_root', 'positive:lifetime', 'rearm',
            'moving-native-1', 'moving-native-2', 'moving-native-3', 'reconnect',
            'moving-native-4', 'moving-native-5', 'respawn', 'moving-native-6'])


class InterpolationDutyTests(OfflineCase):
    @staticmethod
    def invalidate(fixture, variant, role):
        if variant == 'missing':
            del fixture.reports[role]['interpolationDuty']
        else:
            fixture.reports[role]['interpolationDuty']['counts'][0] += 1

    def test_duty_valid_aggregate_is_preserved_independently_of_pose_rows(self):
        f = self.fixture(MotionFixture)
        f.window()
        row = self.saved(f)['motionWindows'][0]
        self.assertTrue(row['traceValid'] and row['coreExportComplete'])
        self.assertEqual(row['interpolationDutyValid'], dict(Host=True, Client=True))
        for role in ROLES:
            raw = json.loads(Path(row['traceFiles'][role]).read_text(encoding='utf-8'))
            duty = raw['interpolationDuty']
            self.assertEqual(duty, f.reports[role]['interpolationDuty'])
            self.assertEqual(sum(duty['counts']), duty['calls'])
            self.assertEqual(len(duty['counts']), len(duty['modes']))
            self.assertGreater(duty['calls'], len(raw['presentation']))
            self.assertEqual(row['reports'][role]['summary']['presentationCount'], len(raw['presentation']))

    def test_duty_count_mismatch_or_absence_does_not_reject_ordinary_core(self):
        for variant, role in (('count-sum', 'Host'), ('missing', 'Client')):
            with self.subTest(variant=variant, role=role):
                f = self.fixture(MotionFixture, variant)
                self.invalidate(f, variant, role)
                f.window()
                row = self.saved(f)['motionWindows'][0]
                self.assertTrue(row['traceValid'] and row['coreExportComplete'] and row['collected'])
                self.assertTrue(row['cpuAligned'])
                self.assertEqual(row['interpolationDutyValid'], {r: r != role for r in ROLES})
                raw = json.loads(Path(row['traceFiles'][role]).read_text(encoding='utf-8'))
                if variant == 'missing':
                    self.assertNotIn('interpolationDuty', raw)
                else:
                    self.assertEqual(raw['interpolationDuty'], f.reports[role]['interpolationDuty'])
                    self.assertNotEqual(sum(raw['interpolationDuty']['counts']), raw['interpolationDuty']['calls'])

    def test_duty_required_endurance_rejects_bad_receipt_at_each_moving_trace(self):
        for number in (1, 3, 6):
            for variant, role in (('count-sum', 'Host'), ('missing', 'Client')):
                with self.subTest(window=number, variant=variant, role=role):
                    suffix = str(number) + '-' + variant
                    label = 'moving-stages-' + str(number)
                    motion = self.fixture(MotionFixture, suffix + '-motion')
                    self.invalidate(motion, variant, role)
                    motion.driver.motion_window(label)
                    receipt = motion.driver.result['motionWindows'][-1]
                    self.assertTrue(receipt['traceValid'])
                    self.assertFalse(receipt['interpolationDutyValid'][role])
                    endurance = self.fixture(ControlsFixture, suffix + '-endurance')
                    endurance.motion_overrides[label] = clone(receipt)
                    self.assert_rejected(endurance, 'endurance', 'movementPhases')
                    saved = self.saved(endurance)
                    self.assertEqual(len(saved['movementPhases']), number)
                    self.assertNotIn('passed', saved['movementPhases'][-1])
                    self.assertEqual(endurance.motion_window_calls[-1], label)
                    self.assertEqual(saved['motionWindows'][-1]['reports'], receipt['reports'])
                    self.assertFalse(saved['motionWindows'][-1]['interpolationDutyValid'][role])

    def test_duty_valid_receipts_allow_all_three_required_endurance_traces(self):
        endurance = self.fixture(ControlsFixture, 'endurance')
        labels = ['moving-stages-' + str(number) for number in (1, 3, 6)]
        for label in labels:
            motion = self.fixture(MotionFixture, label)
            motion.driver.motion_window(label)
            endurance.motion_overrides[label] = clone(motion.driver.result['motionWindows'][-1])
        endurance.invoke('endurance')
        self.assertEqual(endurance.motion_window_calls, labels)
        self.assertEqual(len(endurance.driver.result['movementPhases']), 6)
        self.assertTrue(all(p['passed'] for p in endurance.driver.result['movementPhases']))
        for row in endurance.driver.result['motionWindows']:
            self.assertEqual(row['interpolationDutyValid'], dict(Host=True, Client=True))
            self.assertTrue(row['traceValid'])


class RearmOrderingTests(OfflineCase):
    def test_rearm_order_refill_resume_close_then_epoch_and_peer_convergence(self):
        f = self.fixture(ResumeRearmFixture)
        f.invoke('native_rearm_control')
        saved = self.saved(f)
        case = saved['nativeRearm']
        self.assertTrue(case['passed'])
        controls = [c['parameters']['control'] for c in f.calls if c['action'] == 'review_rearm'
                    and c['parameters'].get('op') == 'control']
        self.assertEqual(controls, ['refill', 'resume'])
        for state in f.refilled_snapshot.values():
            self.assertEqual(pilot(state, 'Host')['epoch'], 1)
            self.assertEqual(pilot(state, 'Host')['aircraft']['gunAmmo'], 300)
        self.assertEqual(pilot(case['spent']['Host'], 'Host')['aircraft']['gunAmmo'], 299)
        self.assertIsNotNone(f.resume_at)
        resume_index = next(i for i, o in enumerate(f.ui_observations) if o['control'] == 'resume')
        closed = next(o for o in f.ui_observations[resume_index + 1:]
                      if o['control'] is None and not o['response']['menuOpen'])
        advanced = next(o for o in f.status_observations if o['hostPilot']['epoch'] == 2)
        self.assertGreaterEqual(closed['at'], f.close_at)
        self.assertGreaterEqual(advanced['at'], closed['at'])
        self.assertTrue(any(o['role'] == 'Client' and o['at'] >= f.host_epoch_at
                            and o['hostPilot']['epoch'] == 1 for o in f.status_observations))
        self.assertGreaterEqual(f.clock.now, f.client_epoch_at)
        self.assertFalse(saved['native_rearm_closed']['menuOpen'])
        for state in case['after'].values():
            current = pilot(state, 'Host')
            before = pilot(case['spent']['Host'], 'Host')
            self.assertEqual((current['life'], current['kills'], current['deaths']),
                             (before['life'], before['kills'], before['deaths']))
            self.assertEqual((current['epoch'], current['aircraft']['gunAmmo']), (2, 300))

    def test_rearm_after_resume_still_rejects_life_epoch_ammo_score_violations(self):
        for field, value in (('life', 8), ('epoch', 1), ('gunAmmo', 299), ('kills', 0), ('deaths', 3)):
            with self.subTest(field=field):
                f = self.fixture(ResumeRearmFixture, field)
                def alter(player):
                    (player['aircraft'] if field == 'gunAmmo' else player)[field] = value
                change_all(f.after, alter, role='Host')
                saved = self.assert_rejected(f, 'native_rearm_control', 'nativeRearm')
                self.assertIsNotNone(f.resume_at, 'failure occurred before exercising Resume-dependent completion')
                self.assertFalse(saved['native_rearm_closed']['menuOpen'])
                self.assertNotIn('passed', saved['nativeRearm'])
                if field == 'epoch':
                    self.assertEqual(saved['failure']['message'], 'Precondition timed out: native_rearm_epoch_advanced')
                else:
                    self.assertIn('after', saved['nativeRearm'])

    def test_rearm_no_ammo_consumption_still_fails_before_dialog_actions(self):
        f = self.fixture(ResumeRearmFixture)
        f.gun_spends = False
        self.assert_rejected(f, 'native_rearm_control', 'nativeRearm')
        self.assertIsNone(f.resume_at)
        self.assertIsNone(f.refilled_snapshot)
        self.assertFalse(any(c['action'] == 'open_rearm' or c['parameters'].get('control') in ('refill', 'resume')
                             for c in f.calls))


class ControlsTests(OfflineCase):
    def test_valid_controls_run_all_six_phases_with_real_acceptance_code(self):
        f = self.fixture(ControlsFixture)
        f.invoke('endurance')
        self.assertEqual(len(f.driver.result['movementPhases']), 6)
        self.assertTrue(all(p['passed'] for p in f.driver.result['movementPhases']))
        self.assertEqual(len([c for c in f.calls if c['action'] == 'followup_controls' and c['parameters']['op'] == 'start']), 12)

    def test_gun_consumption_release_and_driver_calls_are_required(self):
        def mutation(name):
            def apply(role, stop, report):
                if role != 'Client':
                    return
                status = report['status']
                if name == 'unspent': status['ammoNow'] = status['ammoBefore']
                elif name == 'no-driver-calls': status['driverCalls'] = 0
                elif name == 'unlimited-ammo': status['useAmmo'] = False
                elif name == 'no-press': report['events'] = [e for e in report['events'] if e['kind'] != 'gun_pressed']
                elif name == 'no-release': report['events'] = [e for e in report['events'] if e['kind'] != 'gun_released']
                elif name == 'release-still-firing':
                    next(e for e in report['events'] if e['kind'] == 'gun_released')['firing'] = True
            return apply
        for name in ('unspent', 'no-driver-calls', 'unlimited-ammo', 'no-press', 'no-release', 'release-still-firing'):
            with self.subTest(name=name):
                f = self.fixture(ControlsFixture, name)
                f.mutate = mutation(name)
                saved = self.assert_rejected(f, 'endurance', 'movementPhases')
                self.assertIn('controlsReport', saved['movementPhases'][0])
                self.assertNotIn('passed', saved['movementPhases'][0])

    def test_stop_error_early_scope_epoch_native_change_and_firing_fail(self):
        for name in ('scope-life-epoch-or-native-changed', 'duration', 'native-ammo-policy-changed',
                     'driver-error', 'event-capacity', 'still-firing'):
            with self.subTest(name=name):
                f = self.fixture(ControlsFixture, name)
                def change(role, stop, report):
                    if role != 'Client': return
                    if name == 'still-firing': stop['isFiring'] = True
                    else: stop['stopReason'] = name
                    if name == 'driver-error': stop['error'] = 'native release threw'
                    report['status'].update(stop)
                f.mutate = change
                self.assert_rejected(f, 'endurance', 'movementPhases')

    def test_stopped_flag_is_required_even_with_other_stop_fields(self):
        f = self.fixture(ControlsFixture)
        def change(role, stop, report):
            if role == 'Client':
                stop['running'] = report['status']['running'] = True
        f.mutate = change
        # Malformed-reply guard, not a claim that C# returns report while running.
        self.assert_rejected(f, 'endurance', 'movementPhases')

    def test_actual_control_clock_brackets_must_cover_each_measured_window(self):
        for name in ('late-start', 'early-stop'):
            with self.subTest(name=name):
                f = self.fixture(ControlsFixture, name)
                def change(role, stop, report):
                    if role != 'Client': return
                    measured = f.driver.result['windows'][-1]['native'][role]
                    field = 'startedTicks' if name == 'late-start' else 'stoppedTicks'
                    report['status'][field] = measured['startTicks'] + 1 if name == 'late-start' else measured['endTicks'] - 1
                    stop[field] = report['status'][field]
                f.mutate = change
                self.assert_rejected(f, 'endurance', 'movementPhases')

    def test_requested_weapon_requires_successful_consuming_native_release(self):
        for name in ('missing', 'not-launched', 'not-consumed'):
            with self.subTest(name=name):
                f = self.fixture(ControlsFixture, name)
                def change(role, stop, report):
                    if role != 'Client' or not report['status']['weapon']: return
                    event = next(e for e in report['events'] if e['kind'] == 'weapon_release')
                    if name == 'missing': report['events'].remove(event)
                    elif name == 'not-launched': event['launched'] = False
                    else: event['after'] = event['before']
                f.mutate = change
                self.assert_rejected(f, 'endurance', 'movementPhases')

    def test_empty_gun_needs_observed_empty_attempt(self):
        f = self.fixture(ControlsFixture)
        def change(role, stop, report):
            stop.update(ammoBefore=0, ammoNow=0)
            report['status'].update(ammoBefore=0, ammoNow=0)
            report['events'] = [e for e in report['events'] if not e['kind'].startswith('gun_')]
            report['events'].append(dict(kind='gun_empty', ammo=0))
        f.mutate = change
        f.invoke('endurance')
        self.assertTrue(all(p['passed'] for p in f.driver.result['movementPhases']))

    def test_phase_repair_trace_errors_or_overflow_prevent_pass(self):
        for field in ('observerErrors', 'overflow'):
            with self.subTest(field=field):
                f = self.fixture(ControlsFixture, field)
                f.repair[field] = 1
                self.assert_rejected(f, 'endurance', 'movementPhases')

    def test_finish_trace_preserves_bad_raw_report_before_rejecting(self):
        for field in ('observerErrors', 'overflow'):
            with self.subTest(field=field):
                f = self.fixture(ControlsFixture, field)
                f.repair[field] = 1
                f.driver.tracing = True
                self.assert_rejected(f, 'finish_trace', 'traceReports')
                self.assertEqual(self.saved(f)['traceReports']['Client'][field], 1)


class LifecycleTests(OfflineCase):
    def test_settled_resources_waits_for_lagging_native_ammo(self):
        f = self.fixture(LifecycleFixture)
        valid = clone(f.current)
        pilot(f.current['Client'])['aircraft']['gunAmmo'] = 1
        original = f.handler
        def respond(role, action, parameters):
            if action == 'status' and f.status_polls >= 2:
                f.current = clone(valid)
            return original(role, action, parameters)
        f.handler = respond
        settled = f.driver.settled_resources('offline-settled')
        self.assertGreater(f.status_polls, 2)
        self.assertEqual(pilot(settled['Client'])['aircraft']['gunAmmo'], 80)
        self.assertTrue(any(row == ['pause', .5] for row in f.timeline))

    def test_living_reconnect_preserves_existing_checked_resources_and_scores(self):
        for field in ('life', 'epoch', 'kills', 'deaths', 'hp', 'gunAmmo', 'flares', 'chaff'):
            with self.subTest(field=field):
                f = self.fixture(LifecycleFixture, field)
                def alter(p):
                    target = p['aircraft'] if field in p['aircraft'] else p
                    target[field] += 1
                change_all(f.after, alter)
                self.assert_rejected(f, 'living_reconnect', 'livingReconnect')

    def test_living_reconnect_preserves_stores_ammo(self):
        f = self.fixture(LifecycleFixture)
        change_all(f.after, lambda p: p['aircraft']['stores'][0].update(count=3))
        self.assert_rejected(f, 'living_reconnect', 'livingReconnect')

    def test_living_reconnect_preserves_assists(self):
        f = self.fixture(LifecycleFixture)
        change_all(f.after, lambda p: p.update(assists=0))
        self.assert_rejected(f, 'living_reconnect', 'livingReconnect')

    def test_living_reconnect_waits_for_verification_before_resuming(self):
        f = self.fixture(LifecycleFixture)
        f.pending_application_reads = 2
        f.invoke('living_reconnect')
        self.assertGreaterEqual(f.application_reads, 3)
        self.assertTrue(f.driver.result['livingReconnect']['passed'])
        verify_indices = [i for i, c in enumerate(f.calls) if c['action'] == 'consistency_aircraft']
        resume = next(i for i, c in enumerate(f.calls) if c['action'] == 'test_motion' and c['parameters']['enabled'])
        self.assertLess(verify_indices[-1], resume)

    def test_living_reconnect_cannot_pass_permanent_pending_verification(self):
        f = self.fixture(LifecycleFixture)
        f.pending_application_reads = 10000
        self.assert_rejected(f, 'living_reconnect', 'livingReconnect')

    def test_native_respawn_accepts_new_life_and_fresh_ammo_with_one_death(self):
        f = self.fixture(LifecycleFixture)
        f.respawn_after()
        f.invoke('native_respawn')
        row = f.driver.result['nativeRespawn']
        self.assertTrue(row['passed'])
        self.assertEqual(pilot(row['resources']['Client'])['aircraft']['gunAmmo'], 100)
        self.assertEqual(pilot(row['resources']['Client'])['life'], 8)

    def test_native_respawn_rejects_old_life_or_wrong_death_count(self):
        for field, value in (('life', 7), ('deaths', 4)):
            with self.subTest(field=field):
                f = self.fixture(LifecycleFixture, field)
                f.respawn_after()
                change_all(f.after, lambda p: p.update({field: value}))
                self.assert_rejected(f, 'native_respawn', 'nativeRespawn')

    def test_native_respawn_preserves_victim_existing_kills_and_assists(self):
        for field in ('kills', 'assists'):
            with self.subTest(field=field):
                f = self.fixture(LifecycleFixture, field)
                f.respawn_after()
                change_all(f.after, lambda p: p.update({field: 0}))
                self.assert_rejected(f, 'native_respawn', 'nativeRespawn')

    def test_native_respawn_waits_for_verified_application_before_resuming(self):
        f = self.fixture(LifecycleFixture)
        f.respawn_after()
        f.pending_application_reads = 2
        f.invoke('native_respawn')
        self.assertGreaterEqual(f.application_reads, 3, 'respawn passed without native application verification')

    def test_native_respawn_cannot_pass_permanent_pending_verification(self):
        f = self.fixture(LifecycleFixture)
        f.respawn_after()
        f.pending_application_reads = 10000
        self.assert_rejected(f, 'native_respawn', 'nativeRespawn')

    def test_native_rearm_advances_epoch_preserves_life_and_scores(self):
        f = self.fixture(LifecycleFixture)
        f.rearm_after()
        f.invoke('native_rearm_control')
        row = f.driver.result['nativeRearm']
        self.assertTrue(row['passed'])
        self.assertEqual(pilot(row['after']['Host'], 'Host')['epoch'], 4)

    def test_native_rearm_rejects_wrong_life_epoch_or_unfilled_ammo(self):
        for field, value in (('life', 8), ('epoch', 3), ('gunAmmo', 79), ('kills', 0)):
            with self.subTest(field=field):
                f = self.fixture(LifecycleFixture, field)
                f.rearm_after()
                def alter(p):
                    (p['aircraft'] if field == 'gunAmmo' else p)[field] = value
                change_all(f.after, alter, role='Host')
                self.assert_rejected(f, 'native_rearm_control', 'nativeRearm')


def main():
    global CONFIG
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--source', type=Path, default=Path(__file__).with_name('native_consistency_followup.py'))
    parser.add_argument('--evidence', required=True, type=Path)
    parser.add_argument('--pattern', default='test*', help='unittest method pattern for a focused rerun')
    args = parser.parse_args()
    evidence = args.evidence.resolve()
    evidence.mkdir(parents=True, exist_ok=False)
    snapshot = evidence / 'sources'
    snapshot.mkdir()
    manifest = []
    original_source = args.source.resolve(strict=True)
    for name in SOURCES + OPTIONAL_REFERENCES:
        source = original_source.parent / name
        if name in OPTIONAL_REFERENCES and not source.is_file():
            continue  # Earlier frozen cuts predate these additional schema references.
        data = source.read_bytes()
        target = snapshot / name
        target.write_bytes(data)
        manifest.append(dict(source=str(source), snapshot=str(target), sha256=digest(target),
                             sourceStillMatches=digest(source) == digest(target)))
    test_copy = snapshot / Path(__file__).name
    test_copy.write_bytes(Path(__file__).read_bytes())
    manifest.append(dict(source=str(Path(__file__).resolve()), snapshot=str(test_copy), sha256=digest(test_copy)))
    write_json(evidence / 'source-manifest.json', manifest)
    CONFIG = types.SimpleNamespace(source=snapshot / original_source.name, evidence=evidence, real_alignment_cases=0)
    loader = unittest.TestLoader()
    loader.testNamePatterns = ['*.' + args.pattern]
    suite = loader.loadTestsFromModule(sys.modules[__name__])
    output = io.StringIO()
    stdout = io.StringIO()
    with contextlib.redirect_stdout(stdout):
        result = unittest.TextTestRunner(stream=output, verbosity=2).run(suite)
    (evidence / 'tests.log').write_text(output.getvalue(), encoding='utf-8')
    (evidence / 'driver-stdout.log').write_text(stdout.getvalue(), encoding='utf-8')
    summary = dict(testsRun=result.testsRun, failures=[dict(test=str(t), traceback=detail) for t, detail in result.failures],
                   errors=[dict(test=str(t), traceback=detail) for t, detail in result.errors],
                   skipped=[str(t) for t, _ in result.skipped],
                   driverSha256=digest(CONFIG.source), testSha256=digest(test_copy),
                   nativeExecution=False, clockArithmeticSuiteRepeated=False,
                   realAlignmentContractCases=CONFIG.real_alignment_cases,
                   sourceDrift=[str(m['source']) for m in manifest if digest(Path(m['source'])) != m['sha256']])
    write_json(evidence / 'summary.json', summary)
    print(output.getvalue())
    print(json.dumps({k: v for k, v in summary.items() if k not in ('failures', 'errors')}, indent=2))
    return 0 if result.wasSuccessful() else 1


if __name__ == '__main__':
    raise SystemExit(main())
