"""Two-peer native-review driver. Uses existing isolated processes and actual game APIs."""
import hashlib
import json
import time
from pathlib import Path

from probe import command

ROLES = ('Host', 'Client')


def player(state, peer):
    return next(p for p in state['players'] if p['peer'] == peer)


def actor_record(state, peer):
    life = player(state, peer)['life']
    return next((r for r in state.get('records', []) if r['kind'] == 'Aircraft'
                 and r['owner'] == peer and r['life'] == life), None)


def scores(state):
    return {p['peer']: (p['kills'], p['deaths'], p['assists']) for p in state['players']}


class ReviewRun:
    def __init__(self, directory, filename):
        self.root = Path(directory).resolve(strict=True)
        self.path = self.root / filename
        self.evidence = {'boundary': 'Real isolated native callbacks and production handlers; no fabricated life/world/score state'}
        self.receipts = json.loads((self.root / 'processes.json').read_text(encoding='utf-8-sig'))
        if isinstance(self.receipts, dict):
            self.receipts = [self.receipts]
        assert {r['Role'] for r in self.receipts} == set(ROLES), 'Use Run.ps1 -Peers 2'
        build = json.loads((self.root / 'build.json').read_text(encoding='utf-8-sig'))
        self.evidence['build'] = build
        expected = build['Hash'].lower()
        installed = {}
        for receipt in self.receipts:
            dll = Path(receipt['Directory']) / 'BepInEx/plugins/TCAMP.dll'
            installed[receipt['Role']] = hashlib.sha256(dll.read_bytes()).hexdigest()
            assert installed[receipt['Role']] == expected, 'Installed plugin differs from build receipt'
            ready_path = self.root / receipt['Role'] / 'ready.json'
            deadline = time.monotonic() + 60
            while not ready_path.is_file() and time.monotonic() < deadline:
                time.sleep(.2)
            ready = json.loads(ready_path.read_text(encoding='utf-8-sig'))
            assert ready['batchMode'] and ready['silent'] and ready['graphics'] == 'Null'
            assert ready['pid'] == receipt['Pid']
        self.save('installedHashes', installed)

    def call(self, role, action, **args):
        return command(self.root / role, action, **args)

    def save(self, stage, value):
        self.evidence[stage] = value
        self.path.write_text(json.dumps(self.evidence, indent=2), encoding='utf-8')
        return value

    def states(self, stage=None):
        result = {role: self.call(role, 'status') for role in ROLES}
        for role, state in result.items():
            assert state['batchMode'] and state['graphics'] == 'Null'
            assert state['audio'] == {'disabled': True, 'output': 'NOSOUND', 'result': 'OK'}
            for assembly in ('Assembly-CSharp-firstpass', 'Rewired_Core', 'UnityEngine.InputLegacyModule',
                             'UnityEngine.CoreModule', 'Assembly-CSharp'):
                assert (self.root / role / f'isolation-{assembly}.txt').is_file()
        return self.save(stage, result) if stage else result

    def reviews(self, stage=None):
        result = {r: self.call(r, 'review_state') for r in ROLES}
        return self.save(stage, result) if stage else result

    def until(self, stage, predicate, seconds=65):
        until = time.monotonic() + seconds
        latest = None
        while time.monotonic() < until:
            latest = self.states()
            if predicate(latest):
                return self.save(stage, latest)
            time.sleep(.25)
        self.save('failed_' + stage, latest)
        raise AssertionError(stage + ' did not converge')

    def wait_value(self, stage, fetch, predicate, seconds=30):
        until = time.monotonic() + seconds
        latest = None
        while time.monotonic() < until:
            latest = fetch()
            if predicate(latest):
                return self.save(stage, latest)
            time.sleep(.15)
        self.save('failed_' + stage, latest)
        raise AssertionError(stage + ' did not converge')

    def verify_mods(self):
        for role in ROLES:
            self.wait_value(role + '_loaded_verification', lambda: self.call(role, 'mod_sync_status'),
                            lambda s: bool(s.get('players')) and all(p['verified'] for p in s['players']), 60)
        profiles = self.save('profiles', {r: self.call(r, 'mod_profile_status') for r in ROLES})
        assert len({s['active'] for s in profiles.values()}) == 1
        assert all(s['active'] and s['complete'] and not any(m['loaded'] for m in s['mods'])
                   for s in profiles.values()), 'Launch with matching -EmptyAll managed activations'

    def request_ready_respawn(self, role, stage='native_respawn_ready'):
        """Wait for the actual cooldown-enabled UI, then invoke its live callback.

        RequestRespawn itself is void and has no cooldown test. The real map or
        fallback button is enabled by OnRespawnReady; do not bypass that UI gate.
        """
        assert self.call(role, 'status')['state'] == 'Respawning'

        def ready(button):
            return button['enabled'] and button['text'].strip().upper() == 'RESPAWN >>>'

        self.wait_value(stage + '_enabled_button', lambda: self.call(role, 'buttons'),
                        lambda buttons: any(ready(b) for b in buttons), 30)
        buttons = self.call(role, 'buttons')
        button = next(b for b in buttons if ready(b))
        assert self.call(role, 'status')['state'] == 'Respawning'
        return self.save(stage + '_live_click', self.call(role, 'click', target=button['id']))

    def start(self, campaign=False, spawn=0, aircraft='AV8B', loadout='Air Superiority'):
        self.until('connected', lambda ss: all(s.get('state') in
                   ('HostingLobby', 'ClientLobby', 'Spawning', 'InGame') and len(s.get('players') or []) == 2 for s in ss.values()))
        self.verify_mods()
        states = self.states()
        if all(s['state'] in ('HostingLobby', 'ClientLobby') for s in states.values()):
            if not campaign:
                self.call('Host', 'selection', mode=0, map='ActionIsland2', spawn=spawn)
                for role in ROLES:
                    self.call(role, 'selection', aircraft=aircraft, loadout=loadout)
                # Setters submit asynchronously. Await the actual host roster
                # before treating a fresh flight as this scenario's precondition.
                self.until('requested_selections_accepted', lambda ss: all(
                    p['selected'] == aircraft and p['loadout'] == loadout
                    for s in ss.values() for p in s['players']))
            for role in ROLES:
                if not player(self.states()[role], states[role]['local'])['ready']:
                    self.call(role, 'ready')
            self.until('ready', lambda ss: all(p['ready'] for p in ss['Host']['players']))
            self.call('Host', 'start')
        if campaign:
            for role in ROLES:
                if self.states()[role]['state'] == 'InGame':
                    continue
                self.wait_value(role + '_native_sortie', lambda: self.call(role, 'buttons'),
                                lambda bs: any('/SortieButton[' in b['path'] and b['enabled'] for b in bs), 65)
                button = next(b for b in self.call(role, 'buttons') if '/SortieButton[' in b['path'] and b['enabled'])
                self.call(role, 'click', target=button['id'])
        initial = self.until('initial_native_flight', lambda ss: all(s['state'] == 'InGame'
                    and len(s['players']) == 2 and all(p['aircraft'] for p in s['players']) for s in ss.values()))
        if not campaign:
            assert all(p['aircraft']['type'] == aircraft and p['loadout'] == loadout
                       for s in initial.values() for p in s['players']), 'Autostart used another selection; rerun before its startup delay'
        self.reviews('initial_review')
        if 'faults_before' not in self.evidence:
            self.save('faults_before', {r: self.call(r, 'runtime_faults') for r in ROLES})
        return initial

    def finish(self, summary):
        faults = self.save('faults_after', {r: self.call(r, 'runtime_faults') for r in ROLES})
        initial = self.evidence['faults_before']
        assert all(not {k: v for k, v in faults[r].items() if v > initial[r].get(k, 0)} for r in ROLES), faults
        self.save('summary', summary)

    def failed(self, error):
        self.save('failure', {'type': type(error).__name__, 'message': str(error)})
