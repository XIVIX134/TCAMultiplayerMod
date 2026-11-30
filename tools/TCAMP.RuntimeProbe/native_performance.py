"""Exact-build native benchmark driver. Launcher/restoration remain external owners.

Timed windows contain only scheduled native workload and 1 Hz WinAPI sampling.
Probe commands and JSON serialization happen before arming or after auto-stop.
"""
import argparse
import datetime as dt
import hashlib
import json
from pathlib import Path
import time
import traceback

from probe import command
from performance_process import memory, Recorder, clock_mapping, aligned_summary, summarize
from performance_validity import validate_native

EXPECTED = '85EECBD0AC7186B93A0FA5ED2851202B2E29F6751F6B330C862E4DB957D73573'


class Benchmark:
    def __init__(self, options):
        self.options = options
        self.root = Path(options.run).resolve(strict=True)
        self.receipts = json.loads((self.root / 'processes.json').read_text(encoding='utf-8-sig'))
        if isinstance(self.receipts, dict):
            self.receipts = [self.receipts]
        self.roles = [r['Role'] for r in self.receipts]
        self.result = dict(schemaVersion=1, exactProductionSha256=EXPECTED, startedUtc=dt.datetime.now(dt.timezone.utc).isoformat(),
                           options=vars(options), windows=[], roles=self.roles)
        self.entities = []
        self.save()
        for receipt in self.receipts:
            path = Path(receipt['Directory']) / 'BepInEx/plugins/TCAMP.dll'
            assert hashlib.sha256(path.read_bytes()).hexdigest().upper() == EXPECTED
        assert json.loads((self.root / 'build.json').read_text(encoding='utf-8-sig'))['Hash'] == EXPECTED

    def save(self):
        (self.root / 'performance.json').write_text(json.dumps(self.result, indent=2), encoding='utf-8')

    def call(self, role, action, **parameters):
        self.memory_guard()
        return command(self.root / role, action, **parameters)

    def memory_guard(self):
        available = memory()['availablePhysicalBytes']
        if available < 3 * 1024**3:
            raise RuntimeError('Available physical memory below 3 GiB safety floor: ' + str(available))

    def pause(self, seconds):
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            self.memory_guard()
            time.sleep(min(1, max(0, end - time.monotonic())))

    def all(self, action, **parameters):
        return {r: self.call(r, action, **parameters) for r in self.roles}

    def wait(self, label, fetch, predicate, timeout=90):
        end = time.monotonic() + timeout
        last = None
        while time.monotonic() < end:
            last = fetch()
            if predicate(last):
                self.result[label] = last
                self.save()
                return last
            self.pause(.5)
        self.result['failed_' + label] = last
        self.save()
        raise AssertionError('Precondition timed out: ' + label)

    def setup(self):
        self.wait('ready', lambda: {r: (self.root / r / 'ready.json').is_file() for r in self.roles}, lambda s: all(s.values()))
        self.result['readyReceipts'] = {r: json.loads((self.root / r / 'ready.json').read_text(encoding='utf-8-sig')) for r in self.roles}
        assert all(s['batchMode'] and s['silent'] and s['graphics'] == 'Null' and s['performanceMode'] for s in self.result['readyReceipts'].values())
        states = self.wait('lobby', lambda: self.all('status'), lambda ss: all(s.get('state') in ('HostingLobby', 'ClientLobby')
                and len(s.get('players') or []) == len(self.roles) for s in ss.values()))
        self.wait('loadedMods', lambda: self.all('mod_sync_status'), lambda ss: all(s.get('players') and all(p['verified'] for p in s['players']) for s in ss.values()))
        profiles = self.all('mod_profile_status')
        assert len({s['active'] for s in profiles.values()}) == 1 and all(s['active'] and s['complete'] and not any(m['loaded'] for m in s['mods']) for s in profiles.values())
        self.result['profiles'] = profiles
        for role in self.roles:
            self.call(role, 'test_frame_rate', fps=60)
            if not self.options.campaign:
                self.call(role, 'selection', aircraft='AV8B', loadout='Air Superiority')
        if not self.options.campaign:
            self.call('Host', 'selection', spawn=0)
            self.wait('selections', lambda: self.all('status'), lambda ss: all(p['selected'] == 'AV8B' and p['loadout'] == 'Air Superiority' for s in ss.values() for p in s['players']))
        for role in self.roles:
            state = self.call(role, 'status')
            if not next(p['ready'] for p in state['players'] if p['peer'] == state['local']):
                self.call(role, 'ready')
        self.wait('readied', lambda: self.all('status'), lambda ss: all(p['ready'] for p in ss['Host']['players']))
        self.call('Host', 'start')
        if self.options.campaign:
            for role in self.roles:
                buttons = self.wait(role + '_briefing', lambda: self.call(role, 'buttons'),
                    lambda bs: any('/SortieButton[' in b['path'] and b['enabled'] for b in bs))
                button = next(b for b in buttons if '/SortieButton[' in b['path'] and b['enabled'])
                self.call(role, 'click', target=button['id'])
        states = self.wait('flight', lambda: self.all('status'), lambda ss: all(s['state'] == 'InGame' and len(s['players']) == len(self.roles)
                    and all(p['aircraft'] for p in s['players']) for s in ss.values()))
        for s in states.values():
            assert s['batchMode'] and s['graphics'] == 'Null' and s['requestedFps'] == 60
            assert s['audio'] == dict(disabled=True, output='NOSOUND', result='OK')
        self.result['initialFaults'] = self.all('runtime_faults')
        self.save()
        print('Flight ready; excluding warmup', self.options.warmup, 'seconds', flush=True)
        self.pause(self.options.warmup)

    def log_offsets(self):
        return {r: {kind: {'path': str(path), 'bytes': path.stat().st_size if path.exists() else 0}
                    for kind, path in [('unity', self.root / r / 'unity.log'),
                                       ('bepinex', Path(next(e['Directory'] for e in self.receipts if e['Role'] == r)) / 'BepInEx/LogOutput.log')]}
                for r in self.roles}

    def calibrate(self, role, count=3):
        result = []
        for _ in range(count):
            before = time.perf_counter()
            observed = self.call(role, 'performance', op='status')
            after = time.perf_counter()
            result.append(dict(before=before, after=after, ticks=observed['clockTicks'], frequency=observed['clockFrequency']))
        return result

    def window(self, label, mode='full', workload=None):
        print('Window:', label, mode, flush=True)
        row = dict(label=label, mode=mode, workload=workload, logsBefore=self.log_offsets(),
                   faultsBefore=self.all('runtime_faults'), beforeUtc=dt.datetime.now(dt.timezone.utc).isoformat())
        self.result['windows'].append(row)
        self.save()
        row['configured'] = self.all('performance', op='configure', mode=mode)
        row['calibrationBefore'] = {r: self.calibrate(r) for r in self.roles}
        if workload:
            row['workloadStart'] = self.call('Host', 'performance_workload', op='start', duration=self.options.seconds + 25, **workload)
            row['workloadBefore'] = self.all('performance_workload', op='status', entities=self.entities, sources=row['workloadStart']['sources'])
        recorder = Recorder(self.receipts, self.root / (label + '-process.jsonl')).start()
        try:
            self.pause(2)
            row['armed'] = self.all('performance', op='start', label=label, seconds=self.options.seconds,
                                    startDelaySeconds=4, countEverySeconds=1, capacity=32768)
            self.pause(self.options.seconds + 7)
            recorder.check()
            row['native'] = self.all('performance', op='report')
            row['calibrationAfter'] = {r: self.calibrate(r) for r in self.roles}
        finally:
            recorder.stop()
        row['externalCapture'] = summarize(recorder.samples, self.roles)
        row['externalCapture']['samplerThreadCpuSeconds'] = recorder.cpu_seconds
        mappings = {r: clock_mapping(row['calibrationBefore'][r] + row['calibrationAfter'][r]) for r in self.roles}
        row['external'] = dict(roles={r: aligned_summary(recorder.samples, r, row['native'][r], mappings[r]) for r in self.roles},
                               minAvailablePhysicalBytes=row['externalCapture']['minAvailablePhysicalBytes'],
                               boundary='Per-role CPU/memory aligned to exact native window using continuous external samples; full capture system CPU includes setup tail and is separately labeled.')
        row['validity'] = {r: validate_native(row['native'][r], mode, self.options.seconds,
                            workload if r == 'Host' else None, len(self.entities)) for r in self.roles}
        for role in self.roles:
            if mode == 'off' and row['configured'][role].get('hooksInstalled') is not False:
                row['validity'][role]['numericallyValid'] = False
                row['validity'][role]['errors'].append('Off configuration has installed instrumentation hooks')
        if workload:
            row['workloadAfter'] = self.all('performance_workload', op='status', entities=self.entities, sources=row['workloadStart']['sources'])
            row['workloadStop'] = self.call('Host', 'performance_workload', op='stop')
            assert row['workloadStop']['error'] is None, row['workloadStop']
            assert row['workloadStop']['safetyRetired'] == 0 and row['workloadStop']['lostActivations'] == 0, row['workloadStop']
            assert all(s['expectedNativeVerified'] == len(self.entities) for s in row['workloadAfter'].values())
        row['faultsAfter'] = self.all('runtime_faults')
        row['logsAfter'] = self.log_offsets()
        row['faultDeltas'] = {r: {k: v - row['faultsBefore'][r].get(k, 0) for k, v in row['faultsAfter'][r].items()
                                if v > row['faultsBefore'][r].get(k, 0)} for r in self.roles}
        row['afterUtc'] = dt.datetime.now(dt.timezone.utc).isoformat()
        row['complete'] = True
        row['collectionComplete'] = True
        row['numericallyValid'] = all(v['numericallyValid'] for v in row['validity'].values())
        self.save()
        assert row['numericallyValid'], row['validity']
        print('Measured:', label, {r: round(v['coreEquivalents'], 3) for r, v in row['external']['roles'].items()},
              'availableGiB=', round(row['external']['minAvailablePhysicalBytes'] / 1024**3, 2), flush=True)
        self.pause(8 if workload else 4)
        if workload and workload['rate']:
            self.wait(label + '_canonical_drain', lambda: self.all('performance_workload', op='status',
                entities=self.entities, sources=row['workloadStart']['sources']),
                lambda ss: all(s['selectedSourceBulletRecords'] == 0 and s['selectedSourceActiveNativeBullets'] == 0 for s in ss.values()), 30)

    def run(self):
        self.setup()
        if self.options.scenario == 'quiet':
            for i, mode in enumerate(self.options.modes.split(',')):
                self.window('quiet-' + mode + '-' + str(i + 1), mode)
        elif self.options.scenario == 'load':
            current = 0
            populations = [int(x) for x in self.options.populations.split(',')]
            for count in populations:
                assert memory()['availablePhysicalBytes'] >= 3 * 1024**3
                steps = list(range(current + 8, count, 8)) + [count]
                for step in steps:
                    population = self.call('Host', 'performance_workload', op='population', count=step, aircraft='AV8B')
                    self.result['population_' + str(step)] = population
                    self.save()
                    host = self.wait('host_population_' + str(step), lambda: self.call('Host', 'performance_workload', op='status'),
                                     lambda s: len(s['expectedEntities']) == step and s['expectedNativeVerified'] == step)
                    self.entities = host['expectedEntities']
                    self.wait('all_population_' + str(step), lambda: self.all('performance_workload', op='status', entities=self.entities),
                              lambda ss: all(s['expectedNativeVerified'] == step for s in ss.values()))
                    self.pause(2)
                current = count
                self.pause(30)
                for repeat in range(self.options.repeats):
                    self.window('aircraft-' + str(count) + '-quiet-' + str(repeat + 1), workload=dict(rate=0, lifetime=4, maxConcurrent=192))
                if count == populations[-1]:
                    rates = [int(x) for x in self.options.rates.split(',')]
                    for rate in rates:
                        for repeat in range(self.options.repeats):
                            if rate == rates[-1]:
                                self.window('aircraft-' + str(count) + '-bullets-' + str(rate) + '-off-' + str(repeat + 1), mode='off', workload=dict(rate=rate, lifetime=4, maxConcurrent=192))
                            self.window('aircraft-' + str(count) + '-bullets-' + str(rate) + '-' + str(repeat + 1), workload=dict(rate=rate, lifetime=4, maxConcurrent=192))
        self.result['finalFaults'] = self.all('runtime_faults')
        self.result['finalStates'] = self.all('status')
        self.result['complete'] = True
        self.save()


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('run')
    p.add_argument('--scenario', choices=['quiet', 'load'], default='quiet')
    p.add_argument('--campaign', action='store_true')
    p.add_argument('--modes', default='off,full,full,off,full,off')
    p.add_argument('--seconds', type=int, default=60)
    p.add_argument('--warmup', type=int, default=30)
    p.add_argument('--repeats', type=int, default=3)
    p.add_argument('--populations', default='0,8,24')
    p.add_argument('--rates', default='8,32')
    opts = p.parse_args()
    if not 60 <= opts.seconds <= 120:
        p.error('Use 60-120 second repeated windows')
    run = Benchmark(opts)
    try:
        run.run()
    except BaseException as error:
        run.result['failure'] = dict(type=type(error).__name__, message=str(error), traceback=traceback.format_exc())
        run.save()
        raise


if __name__ == '__main__':
    main()
