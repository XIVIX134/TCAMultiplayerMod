"""Owned native followup controls. RunConsistencyFollowup.ps1 owns restoration."""
import argparse
import json
from pathlib import Path
import traceback
import time

import native_performance
from native_performance import Benchmark
from performance_process import Recorder, clock_mapping, aligned_summary, summarize


# The frozen observer places declared measurement limits in `unsupported` even
# when every required hook is installed. Preserve those limits, and reject any
# additional capability failure rather than treating the limits as a failed run.
MOTION_DECLARED_LIMITS = {
    'Socket success, receive-thread offer/dequeue timestamps, reliability/fragment attribution: unsupported. Encoded-minus-received is UNEXPLAINED, not transport loss.',
    'Capture/Submit have no canonical actor/stream/version yet; correlate by scope/owner/life/exact timestamp, then canonical key. SourceSequence is not the host stream.',
    'Adapter no-add is observed; guard reasons are metadata, not inferred native readiness. Local-owner views do not feed remote interpolation.',
    'No native pose/readiness/repair methods are called. Presentation reads only existing return and post-call Rigidbody; renderer/camera feel and between-correction physics are unsupported.',
    'Self time excludes Harmony dispatch, argument boxing/allocation, JIT and GC externalities. Parent must measure observer overhead with matched controls.',
}


class Followup(Benchmark):
    def __init__(self, options):
        native_performance.EXPECTED = options.expected_sha256.upper()
        super().__init__(options)
        self.result['purpose'] = 'Diagnostic reproduction, not a clean benchmark or production mutation'
        self.tracing = False

    def call(self, role, action, **parameters):
        if (action == 'performance' and parameters.get('op') == 'configure') or (
                action == 'performance_workload' and parameters.get('op') in ('start', 'population')):
            parameters['expectedSha256'] = self.options.expected_sha256.upper()
        if self.options.scenario == 'endurance' and action == 'selection' and parameters.get('spawn') == 0:
            parameters['spawn'] = 1  # Native runway start for the actual rearm control.
        return super().call(role, action, **parameters)

    def wait(self, label, fetch, predicate, timeout=90):
        if label == 'lobby':
            original = predicate
            predicate = lambda states: original(states) and all(
                s.get('liveTestDefaultsApplied') is True for s in states.values()) and (
                not self.options.campaign or states['Host'].get('gameMode') == 'CampaignPvE')
        return super().wait(label, fetch, predicate, timeout)

    def trace(self):
        self.repair_windows()
        self.window('motion-observer-off', mode='off')
        self.motion_window('held-motion-baseline')

    def repair_windows(self):
        self.result['traceStart'] = self.all('repair_trace', op='start', capacity=512)
        self.tracing = True
        self.save()
        self.window('trace-quiet', workload=dict(rate=0, lifetime=4, maxConcurrent=192))
        for rate in [8, 32]:
            self.window('trace-load-' + str(rate), workload=dict(rate=rate, lifetime=4, maxConcurrent=192))
        for repeat in range(self.options.repeats):
            self.window('trace-load-60-' + str(repeat + 1), workload=dict(rate=60, lifetime=4, maxConcurrent=192))
        self.finish_trace()
        if self.options.positive_controls:
            self.positive_bullet_repair()
            self.positive_bullet_repair('lifetime')

    def positive_bullet_repair(self, mutation='deactivate_root'):
        case = self.result['positiveBulletRepair' if mutation == 'deactivate_root' else 'positiveBulletLifespan'] = {}
        case['mutationKind'] = mutation
        case['traceStart'] = self.call('Client', 'repair_trace', op='start', capacity=64)
        case['spawn'] = self.call('Host', 'followup_bullet_control')
        created = case['spawn']
        assert created['sourceAmmoBefore'] == created['sourceAmmoAfter'] and created['lifespan'] == 10
        assert created['canonicalMotion']['Lifetime']['value'] == 10
        def observe():
            return self.call('Client', 'consistency_world', domain='transient', op='status', ids=[created['id']])
        case['before'] = self.wait('positive_bullet_native_verified', observe,
            lambda s: s['objects'][0]['viewPresent'] and s['objects'][0]['verification']['Pending']['value'] is False
                and s['objects'][0]['verification']['VerifiedVersion']['value'] > 0
                and s['objects'][0]['remaining'] >= 3, 6)
        before = case['before']['objects'][0]
        assert before['motion']['Lifetime']['value'] == created['lifespan']
        assert before['native']['fields']['Lifespan']['value'] == created['lifespan']
        assert before['canonical']['payloadSha256'] == created['canonical']['payloadSha256']
        version = before['canonical']['Version']['value']
        case['fault'] = self.call('Client', 'consistency_world', domain='transient', op='corrupt', ids=[created['id']],
            mutation=mutation, value=15, expectSession=created['session'], expectMatch=created['match'],
            expectVersion=version, expectInstance=before['native']['instance'], minRemaining=3)
        assert case['fault']['mutation']['state'] == 'applied'
        if mutation == 'deactivate_root':
            assert case['fault']['mutation']['after']['root']['activeInHierarchy'] is False
        else:
            assert case['fault']['mutation']['after']['native']['fields']['Lifespan']['value'] == 15
        assert case['fault']['mutation']['after']['canonical']['payloadSha256'] == before['canonical']['payloadSha256']
        def live_verified(snapshot):
            obj = snapshot['objects'][0]
            return (obj['canonical']['Version']['value'] == version
                and obj['root'].get('activeInHierarchy') is True
                and obj['native']['fields']['Lifespan']['value'] == created['lifespan']
                and obj['verification']['VerifiedVersion']['value'] == version
                and obj['verification']['Pending']['value'] is False and obj['remaining'] >= 1)
        case['recovered'] = self.wait('positive_bullet_same_version_native_repaired', observe, live_verified, 5)
        assert case['recovered']['objects'][0]['canonical']['payloadSha256'] == before['canonical']['payloadSha256']
        case['traceStop'] = self.call('Client', 'repair_trace', op='stop')
        case['traceReport'] = self.call('Client', 'repair_trace', op='report')
        assert case['traceReport']['observerErrors'] == case['traceReport']['overflow'] == 0
        matched = [e for e in case['traceReport']['events'] if e.get('before', {}).get('id') == created['id']]
        assert matched and matched[-1]['attempts'][-1]['returned'] is True
        attempt = matched[-1]['attempts'][-1]
        after = attempt['after']
        assert after['verification']['VerifiedVersion']['value'] == version
        assert after['verification']['Pending']['value'] is False and after['verification']['Deferred']['value'] is False
        assert after['remaining'] > 0 and after['canonical']['payloadSha256'] == before['canonical']['payloadSha256']
        case['stable'] = []
        for _ in range(2):
            self.pause(.25)
            current = observe()
            case['stable'].append(current)
            self.save()
            assert live_verified(current), current
            assert current['objects'][0]['canonical']['payloadSha256'] == before['canonical']['payloadSha256']
        case['retired'] = self.wait('positive_bullet_normal_terminal_cleanup', observe,
            lambda s: not s['objects'][0]['recordPresent'] and s['watches']
                and all(not w['root'].get('activeInHierarchy', False) for w in s['watches']), 20)
        case['passed'] = True
        self.save()

    def motion_window(self, label, seconds=60):
        row = dict(label=label, seconds=seconds, logsBefore=self.log_offsets(),
                   faultsBefore=self.all('runtime_faults'), calibrationBefore={r: self.calibrate(r) for r in self.roles})
        self.result.setdefault('motionWindows', []).append(row)
        row['observerOff'] = self.all('performance', op='configure', mode='off')
        recorder = Recorder(self.receipts, self.root / (label + '-process.jsonl')).start()
        try:
            self.pause(2)
            row['starts'] = self.all('motion_trace', op='start', seconds=seconds, capacity=131072,
                                     presentation=True, expectedProductionSha256=self.options.expected_sha256)
            self.pause(seconds + 3)
            row['stops'] = self.all('motion_trace', op='status')
            assert all(s['frozen'] and not s['running'] for s in row['stops'].values()), row['stops']
            row['calibrationAfter'] = {r: self.calibrate(r) for r in self.roles}
            row['reports'] = {}
            for role in self.roles:
                report = self.call(role, 'motion_trace', op='report', limit=0)
                row['reports'][role] = report
        finally:
            recorder.stop()
        row['externalCapture'] = summarize(recorder.samples, self.roles)
        row['external'] = {}
        row['alignmentErrors'] = {}
        self.save()
        for role, report in row['reports'].items():
            output = self.root / (label + '-' + role + '-motion.json')
            coverage = row.setdefault('pageCoverage', {}).setdefault(role, {})
            # Preserve the bounded native pages before optional CPU arithmetic.
            # Stream one page at a time instead of retaining the whole trace and
            # an additional giant serialization string in the sampler process.
            with output.open('w', encoding='utf-8') as stream:
                stream.write('{')
                first = True
                for key, value in report.items():
                    if key == 'data':
                        continue
                    if not first:
                        stream.write(',')
                    first = False
                    stream.write(json.dumps(key) + ':')
                    json.dump(value, stream, separators=(',', ':'))
                sections = ['events', 'captures', 'presentation']
                if report.get('quality') is not None:
                    sections.append('quality')
                for section in sections:
                    stream.write(',' + json.dumps('qualityRows' if section == 'quality' else section) + ':[')
                    offset = 0
                    first_item = True
                    count_name = dict(events='eventCount', captures='captureCount', presentation='presentationCount').get(section)
                    expected_total = report['summary'][count_name] if count_name else report['quality']['count']
                    section_coverage = coverage[section] = dict(expected=expected_total, stored=0, pages=[], errors=[], complete=False)
                    while True:
                        try:
                            page = self.call(role, 'motion_trace', op='report', section=section, offset=offset, limit=4096)
                        except Exception as error:
                            section_coverage['errors'].append(type(error).__name__ + ': ' + str(error))
                            break
                        data = page['data']
                        page_record = dict(requestedOffset=offset, offset=page.get('offset'), total=page.get('total'),
                                           count=len(data), nextOffset=page.get('nextOffset'), section=page.get('section'))
                        section_coverage['pages'].append(page_record)
                        for item in data:
                            if not first_item:
                                stream.write(',')
                            first_item = False
                            json.dump(item, stream, separators=(',', ':'))
                        section_coverage['stored'] += len(data)
                        errors = section_coverage['errors']
                        if page.get('offset') != offset or page.get('section') != section or page.get('total') != expected_total:
                            errors.append('Page identity/count differs from frozen report')
                        if any(page.get(k) != report.get(k) for k in ('productionSha256', 'startTicks', 'stopTicks', 'stopReason')):
                            errors.append('Page belongs to a different native window')
                        end = offset + len(data)
                        if len(data) > 4096 or end > expected_total or (end < expected_total and not data):
                            errors.append('Invalid page length/progress')
                        expected_next = end if end < expected_total else None
                        if page.get('nextOffset') != expected_next:
                            errors.append('Page sequence is truncated or skips records')
                        if errors or page['nextOffset'] is None:
                            break
                        offset = page['nextOffset']
                    section_coverage['complete'] = not section_coverage['errors'] and section_coverage['stored'] == expected_total
                    stream.write(']')
                stream.write('}')
            row.setdefault('traceFiles', {})[role] = str(output)
            self.save()
            try:
                mapping = clock_mapping(row['calibrationBefore'][role] + row['calibrationAfter'][role])
                duration = (report['stopTicks'] - report['startTicks']) / report['clockFrequency']
                native = dict(startTicks=report['startTicks'], endTicks=report['stopTicks'],
                              stopwatchFrequency=report['clockFrequency'], measuredSeconds=duration,
                              reason='duration' if report['stopReason'] == 'deadline' else report['stopReason'])
                row['external'][role] = aligned_summary(recorder.samples, role, native, mapping)
            except Exception as error:
                row['alignmentErrors'][role] = dict(type=type(error).__name__, message=str(error))
        row['uninstalled'] = self.all('motion_trace', op='disable')
        assert all(not s['hooksInstalled'] for s in row['uninstalled'].values())
        row['faultsAfter'] = self.all('runtime_faults')
        row['logsAfter'] = self.log_offsets()
        row['exportComplete'] = all(s['complete'] for role in row['pageCoverage'].values() for s in role.values())
        row['coreExportComplete'] = all(role[s]['complete'] for role in row['pageCoverage'].values()
                                       for s in ('events', 'captures', 'presentation'))
        row['qualityExportComplete'] = {role: sections.get('quality', {}).get('complete', False)
                                       for role, sections in row['pageCoverage'].items()}
        row['interpolationDutyValid'] = {}
        for role, report in row['reports'].items():
            duty = report.get('interpolationDuty') or {}
            row['interpolationDutyValid'][role] = (duty.get('complete') is True and duty.get('calls', 0) > 0
                and sum(duty.get('counts', [])) == duty['calls'] and len(duty.get('counts', [])) == len(duty.get('modes', [])))
        row['collectionAttempted'] = True
        row['collected'] = row['exportComplete']
        row['cpuAligned'] = not row['alignmentErrors'] and len(row['external']) == len(self.roles)
        row['traceValid'] = row['coreExportComplete'] and all(r['summary']['traceComplete'] and r['summary']['captureComplete']
                               and r['summary']['presentationComplete'] and r['summary']['originalExceptions'] == 0
                               and r['summary']['missingHooks'] == 0
                               and set(r['unsupported']).issubset(MOTION_DECLARED_LIMITS) and r['stopReason'] == 'deadline'
                               and r['stopTicks'] - r['startTicks'] >= seconds * r['clockFrequency']
                               for r in row['reports'].values())
        self.save()
        assert row['traceValid'], row['reports']
        print('Collected motion trace:', label, flush=True)

    def finish_trace(self):
        if not self.tracing:
            return
        self.result['traceStop'] = self.all('repair_trace', op='stop')
        self.result['traceReports'] = self.all('repair_trace', op='report')
        self.tracing = False
        self.save()
        for role, report in self.result['traceReports'].items():
            assert report['observerErrors'] == 0 and report['overflow'] == 0, (role, report)
            print(role, 'repair trace events:', len(report['events']), 'pending:', report['pending'], flush=True)

    def camera(self):
        self.result['cameraObserver'] = self.call('Host', 'camera_lifetime', op='observe')
        outcomes = self.result['cameraCases'] = []
        for mode in ['healthy', 'root', 'component', 'healthy_again']:
            row = dict(mode=mode, logsBefore=self.log_offsets(), faultsBefore=self.all('runtime_faults'))
            outcomes.append(row)
            row['enabled'] = self.call('Host', 'camera_lifetime', op='enable')
            self.pause(1)
            row['before'] = self.call('Host', 'camera_lifetime', op='status')
            assert row['before']['camera']['entryCount'] > 1, 'Need mixed native arrows from real campaign'
            if mode in ('root', 'component'):
                row['retirement'] = self.call('Host', 'camera_lifetime', op='retire_arrow', mode=mode)
                row['retired'] = self.wait('camera_' + mode + '_retired',
                    lambda: self.call('Host', 'camera_lifetime', op='status'),
                    lambda s: s['retained'][-1]['unityNull'] and not s['retained'][-1]['clrNull'], 10)
                assert row['retired']['camera']['entryCount'] == row['before']['camera']['entryCount']
            row['disabled'] = self.call('Host', 'camera_lifetime', op='disable')
            self.pause(1)
            row['after'] = self.call('Host', 'camera_lifetime', op='status')
            row['faultsAfter'] = self.all('runtime_faults')
            row['logsAfter'] = self.log_offsets()
            row['cleared'] = row['after']['camera']['entryCount'] == 0
            row['cursorRetired'] = row['after']['camera']['cursor']['state'] in ('destroyed', 'absent')
            self.save()
            if mode.startswith('healthy') or self.options.camera_fixed:
                assert row['cleared'] and row['cursorRetired'], row
                assert all(r['state'] in ('destroyed', 'absent') for r in row['after']['observedRoots']), row
            if mode == 'component' and self.options.camera_fixed:
                assert row['after']['retained'][-1]['root']['state'] == 'destroyed'
            print('Camera', mode, 'cleared=', row['cleared'], 'cursorRetired=', row['cursorRetired'], flush=True)
        # Leave a real, stale native arrow in the active map camera for actual
        # process shutdown. Static observer survives probe destruction and logs
        # Harmony ownership at OnDisable, before and after gameplay unpatching.
        self.result['shutdownCameraEnabled'] = self.call('Host', 'camera_lifetime', op='enable')
        self.pause(1)
        self.result['shutdownArrowRetirement'] = self.call('Host', 'camera_lifetime', op='retire_arrow', mode='root')
        self.pause(1)
        self.result['shutdownCameraPrepared'] = self.call('Host', 'camera_lifetime', op='status')
        assert self.result['shutdownCameraPrepared']['retained'][-1]['unityNull']
        if self.options.scenario == 'camera-late':
            self.result['controlledEarlyDisposalArmed'] = self.call('Host', 'camera_lifetime', op='arm_early_dispose')
            assert self.result['controlledEarlyDisposalArmed']['earlyDisposeArmed']
        self.save()

    @staticmethod
    def pilot(state, peer):
        return next(p for p in state['players'] if p['peer'] == peer)

    def settled_resources(self, label):
        def valid(states):
            if not all(s.get('state') == 'InGame' for s in states.values()):
                return False
            peers = [p['peer'] for p in states['Host']['players']]
            for peer in peers:
                pilots = [self.pilot(s, peer) for s in states.values()]
                if not all(p['aircraft'] and p['alive'] for p in pilots):
                    return False
                keys = [(p['life'], p['epoch'], p['aircraft']['hp'], p['aircraft']['gunAmmo'],
                         p['aircraft']['flares'], p['aircraft']['chaff'],
                         sorted((s['station'], s['type'], s['count']) for s in p['aircraft']['stores'])) for p in pilots]
                if any(k != keys[0] for k in keys[1:]):
                    return False
            return True
        return self.wait(label, lambda: self.all('status'), valid, 45)

    def start_movement(self, role, offset=False):
        state = self.call(role, 'status')
        plane = self.pilot(state, state['local'])['aircraft']
        parameters = dict(enabled=True, velocity=[0, 0, 180], yawDegreesPerSecond=3, alignForward=True)
        if offset:
            index = self.roles.index(role)
            parameters['offset'] = [1000 * index, 6000 + 1000 * index - plane['bodyAbsolutePosition'][1], 0]
        return self.call(role, 'test_motion', **parameters)

    def native_rearm_control(self):
        evidence = self.result['nativeRearm'] = {}
        initial = self.all('status')
        host_peer = initial['Host']['local']
        evidence['initial'] = initial
        try:
            evidence['releasedPhysics'] = self.call('Host', 'hold', enabled=False)
            self.pause(2)
            evidence['eligible'] = self.wait('runway_rearm_eligible', lambda: self.call('Host', 'review_rearm'),
                                             lambda s: s['canRearm'], 35)
        finally:
            self.call('Host', 'hold', enabled=True)
        self.call('Host', 'gun_once')
        evidence['spent'] = self.settled_resources('runway_spent_ammo_settled')
        before = self.pilot(evidence['spent']['Host'], host_peer)
        assert before['aircraft']['gunAmmo'] < self.pilot(initial['Host'], host_peer)['aircraft']['gunAmmo']
        self.call('Host', 'open_rearm')
        self.wait('rearm_dialog_open', lambda: self.call('Host', 'review_rearm'), lambda s: s['menuOpen'], 12)
        evidence['refillCallback'] = self.call('Host', 'review_rearm', op='control', control='refill')
        dialog = self.call('Host', 'review_rearm')
        if dialog['menuOpen']:
            evidence['resumeCallback'] = self.call('Host', 'review_rearm', op='control', control='resume')
        self.wait('native_rearm_closed', lambda: self.call('Host', 'review_rearm'), lambda s: not s['menuOpen'], 15)
        # The existing scoped completion callback submits the rearm only after
        # the native selector returns through Resume; refill keeps it open.
        self.wait('native_rearm_epoch_advanced', lambda: self.all('status'), lambda ss:
                  self.pilot(ss['Host'], host_peer)['epoch'] > before['epoch'], 45)
        evidence['after'] = self.settled_resources('native_rearm_resources_settled')
        for state in evidence['after'].values():
            after = self.pilot(state, host_peer)
            assert after['life'] == before['life'] and after['epoch'] > before['epoch']
            assert after['aircraft']['gunAmmo'] > before['aircraft']['gunAmmo']
            assert (after['kills'], after['deaths']) == (before['kills'], before['deaths'])
        evidence['passed'] = True
        self.save()

    def living_reconnect(self):
        evidence = self.result['livingReconnect'] = {}
        self.call('Client', 'test_motion', enabled=False)
        before = evidence['before'] = self.settled_resources('before_living_reconnect')
        peer = before['Client']['local']
        old = self.pilot(before['Host'], peer)
        self.call('Client', 'disconnect')
        self.wait('client_disconnected_reserved', lambda: self.all('status'),
                  lambda s: s['Client'].get('state') is None and not self.pilot(s['Host'], peer)['connected'], 30)
        self.call('Client', 'reconnect')
        self.wait('client_returned_lobby', lambda: self.call('Client', 'status'),
                  lambda s: s.get('state') == 'ClientLobby' and s['local'] == peer, 40)
        self.call('Client', 'join_mission')
        self.wait('client_returned_native_flight', lambda: self.all('status'),
                  lambda ss: all(s.get('state') == 'InGame' and all(p['aircraft'] for p in s['players']) for s in ss.values()), 90)
        evidence['after'] = self.settled_resources('living_return_resources_settled')
        for state in evidence['after'].values():
            current = self.pilot(state, peer)
            assert (current['life'], current['epoch'], current['kills'], current['deaths']) == (
                old['life'], old['epoch'], old['kills'], old['deaths'])
            assert current['assists'] == old['assists']
            for field in ('hp', 'gunAmmo', 'flares', 'chaff'):
                assert current['aircraft'][field] == old['aircraft'][field], field
            assert sorted((s['station'], s['type'], s['count']) for s in current['aircraft']['stores']) == sorted(
                (s['station'], s['type'], s['count']) for s in old['aircraft']['stores'])
        evidence['application'] = self.wait('living_return_native_verified',
            lambda: self.call('Client', 'consistency_aircraft', op='status', peer=peer),
            lambda s: s['application'] and s['application']['isVerified'] and s['readiness']['localAircraftRestored'], 30)
        evidence['resumedMotion'] = self.start_movement('Client')
        evidence['passed'] = True
        self.save()

    def native_respawn(self):
        evidence = self.result['nativeRespawn'] = {}
        self.call('Client', 'test_motion', enabled=False)
        before = evidence['before'] = self.settled_resources('before_native_respawn')
        victim = before['Client']['local']
        source = before['Host']['local']
        old = self.pilot(before['Host'], victim)
        evidence['hit'] = self.call('Host', 'hit', peer=victim, source=source, amount=100000)
        evidence['terminal'] = self.wait('client_native_terminal', lambda: self.all('status'),
            lambda ss: all(not self.pilot(s, victim)['alive'] and self.pilot(s, victim)['deaths'] == old['deaths'] + 1
                           for s in ss.values()), 35)
        self.pause(6)
        self.call('Client', 'respawn')
        evidence['freshLife'] = self.wait('host_granted_native_respawn', lambda: self.all('status'),
            lambda ss: all(self.pilot(s, victim)['life'] > old['life'] and self.pilot(s, victim)['alive']
                           and self.pilot(s, victim)['aircraft'] for s in ss.values()), 60)
        for state in evidence['freshLife'].values():
            current = self.pilot(state, victim)
            assert current['deaths'] == old['deaths'] + 1
            assert (current['kills'], current['assists']) == (old['kills'], old['assists'])
        evidence['resources'] = self.settled_resources('respawn_resources_settled')
        evidence['application'] = self.wait('respawn_native_verified',
            lambda: self.call('Client', 'consistency_aircraft', op='status', peer=victim),
            lambda s: s['application'] and s['application']['isVerified'] and s['readiness']['localAircraftRestored'], 30)
        evidence['resumedMotion'] = self.start_movement('Client', offset=True)
        evidence['passed'] = True
        self.save()

    def endurance(self):
        assert len(self.roles) == 2 and not self.options.campaign
        if self.options.positive_controls:
            self.positive_bullet_repair()
            self.positive_bullet_repair('lifetime')
        self.native_rearm_control()
        self.result['movementStarted'] = {r: self.start_movement(r, offset=True) for r in self.roles}
        self.result['movementPhases'] = []
        moving_started = time.monotonic()
        for index in range(6):
            phase = dict(index=index, before=self.all('status'))
            self.result['movementPhases'].append(phase)
            phase['traceStart'] = self.all('repair_trace', op='start', capacity=512)
            self.tracing = True
            phase['controlsStart'] = {}
            for role in self.roles:
                parameters = dict(seconds=180, burstSeconds=.4, burstEverySeconds=30)
                if index in (0, 3, 5):
                    state = phase['before'][role]
                    stores = self.pilot(state, state['local'])['aircraft']['stores']
                    available = [s['type'] for s in stores if s['count'] > 0 and s['type']]
                    if available:
                        parameters['weapon'] = available[0]
                phase['controlsStart'][role] = self.call(role, 'followup_controls', op='start', **parameters)
            self.window('moving-native-' + str(index + 1))
            if index in (0, 2, 5):
                self.motion_window('moving-stages-' + str(index + 1))
                assert all(self.result['motionWindows'][-1]['interpolationDutyValid'].values()), self.result['motionWindows'][-1]['reports']
            phase['controlsStop'] = self.all('followup_controls', op='stop')
            phase['controlsReport'] = self.all('followup_controls', op='report')
            assert all(s['error'] is None and s['stopReason'] == 'command' and not s['isFiring']
                       for s in phase['controlsStop'].values()), phase['controlsStop']
            measured = self.result['windows'][-1]['native']
            for role, report in phase['controlsReport'].items():
                status, events = report['status'], report['events']
                assert status['running'] is False
                assert status['driverCalls'] > 0 and status['useAmmo'] is True
                assert status['startedTicks'] <= measured[role]['startTicks']
                assert status['stoppedTicks'] >= measured[role]['endTicks']
                if status['ammoBefore'] > 0:
                    assert any(e['kind'] == 'gun_pressed' for e in events)
                    assert any(e['kind'] == 'gun_released' and not e['firing'] for e in events)
                    assert status['ammoNow'] < status['ammoBefore']
                else:
                    assert any(e['kind'] == 'gun_empty' for e in events) and status['ammoNow'] == 0
                if phase['controlsStart'][role].get('weapon'):
                    assert any(e['kind'] == 'weapon_release' and e['launched'] and e['after'] < e['before'] for e in events)
            phase['repairTraceStop'] = self.all('repair_trace', op='stop')
            phase['repairTraceReports'] = self.all('repair_trace', op='report')
            self.tracing = False
            self.save()
            assert all(s['observerErrors'] == 0 and s['overflow'] == 0 for s in phase['repairTraceReports'].values())
            phase['after'] = self.settled_resources('moving_resources_' + str(index + 1))
            phase['passed'] = True
            self.save()
            if index == 2:
                self.living_reconnect()
            if index == 4:
                self.native_respawn()
        self.pause(max(0, 600 - (time.monotonic() - moving_started)))
        self.result['movementWallSeconds'] = time.monotonic() - moving_started
        self.result['movementFinal'] = self.all('status')
        for role in self.roles:
            self.call(role, 'test_motion', enabled=False)
        self.call('Host', 'return')
        self.result['returnedLobby'] = self.wait('all_returned_lobby', lambda: self.all('status'),
            lambda ss: all(s.get('state') in ('HostingLobby', 'ClientLobby') and not s['records']
                and not any('FlightGame' in scene or scene in ('ArenaGame', 'G2Arena') for scene in s['scenes']) for s in ss.values()), 75)

    def run(self):
        self.setup()
        try:
            if self.options.scenario == 'trace':
                self.trace()
            elif self.options.scenario == 'repairs':
                self.repair_windows()
            elif self.options.scenario in ('camera', 'camera-late'):
                self.camera()
            else:
                self.endurance()
            self.result['finalFaults'] = self.all('runtime_faults')
            self.result['finalStates'] = self.all('status')
            self.result['complete'] = True
            self.save()
        finally:
            if self.tracing:
                try:
                    self.finish_trace()
                except BaseException as error:
                    self.result['traceCollectionFailure'] = str(error)
                    self.save()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('run')
    parser.add_argument('--expected-sha256', required=True)
    parser.add_argument('--scenario', choices=['trace', 'repairs', 'camera', 'camera-late', 'endurance'], default='trace')
    parser.add_argument('--campaign', action='store_true')
    parser.add_argument('--camera-fixed', action='store_true')
    parser.add_argument('--positive-controls', action='store_true')
    parser.add_argument('--seconds', type=int, default=60)
    parser.add_argument('--repeats', type=int, default=3)
    parser.add_argument('--warmup', type=int, default=30)
    options = parser.parse_args()
    options.modes = 'full'
    options.populations = '0'
    options.rates = '8,32,60'
    run = Followup(options)
    try:
        run.run()
    except BaseException as error:
        run.result['failure'] = dict(type=type(error).__name__, message=str(error), traceback=traceback.format_exc())
        run.save()
        raise


if __name__ == '__main__':
    main()
