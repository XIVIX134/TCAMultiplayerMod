"""Shared driver for native repair scenarios. No sync or native application substitutes."""
import json
import subprocess
import time
from pathlib import Path

from probe import command

ROLES = ('Host', 'Client', 'Observer')


def player(state, peer):
    return next(p for p in state['players'] if p['peer'] == peer)


def record(state, peer):
    life = player(state, peer)['life']
    return next(r for r in state['records'] if r['kind'] == 'Aircraft' and r['owner'] == peer and r['life'] == life)


def actor(state, peer):
    return record(state, peer)['actor']


def budget(state, peer):
    p = player(state, peer)
    a = p['aircraft']
    return (p['life'], p['epoch'], p['kills'], p['deaths'], p['assists'], a['type'], a['hp'],
            a['gunAmmo'], a['flares'], a['chaff'],
            tuple((s['station'], s['type'], s['count']) for s in sorted(a['stores'], key=lambda s: s['station'])),
            a['belt']['name'], a['belt']['cursor'], len(a['parts']))


def belt_settled(states, peer):
    if any(not player(s, peer)['aircraft'] for s in states.values()):
        return False
    expected = actor(states['Host'], peer)
    return all(actor(s, peer)['epoch'] == expected['epoch'] and
               actor(s, peer)['belt'] == expected['belt'] and actor(s, peer)['cursor'] == expected['cursor'] and
               actor(s, peer)['gunAmmo'] == expected['gunAmmo'] and
               player(s, peer)['aircraft']['belt']['name'] == expected['belt'] and
               player(s, peer)['aircraft']['belt']['cursor'] == expected['cursor'] and
               player(s, peer)['aircraft']['gunAmmo'] == expected['gunAmmo'] for s in states.values())


class NativeRun:
    def __init__(self, directory, evidence_name):
        self.root = Path(directory).resolve(strict=True)
        self.path = self.root / evidence_name
        self.evidence = {'boundary': 'Native isolated game actions and production sync; no replacement sync model'}
        build = self.root / 'build.json'
        if build.exists():
            self.evidence['build'] = json.loads(build.read_text(encoding='utf-8-sig'))

    def call(self, role, action, **args):
        return command(self.root / role, action, **args)

    def save(self, stage, value):
        self.evidence[stage] = value
        self.path.write_text(json.dumps(self.evidence, indent=2), encoding='utf-8')
        return value

    def states(self, stage=None):
        result = {role: self.call(role, 'status') for role in ROLES}
        for role, state in result.items():
            assert state['batchMode'] and state['graphics'] == 'Null', (role, 'Headless isolation absent')
            assert state['audio'] == {'disabled': True, 'output': 'NOSOUND', 'result': 'OK'}, (role, state['audio'])
            for assembly in ('Assembly-CSharp-firstpass', 'Rewired_Core', 'UnityEngine.InputLegacyModule',
                             'UnityEngine.CoreModule', 'Assembly-CSharp'):
                assert (self.root / role / f'isolation-{assembly}.txt').is_file(), (role, assembly)
        return self.save(stage, result) if stage else result

    def until(self, stage, predicate, seconds=60):
        deadline = time.monotonic() + seconds
        last = None
        while time.monotonic() < deadline:
            last = self.states()
            if predicate(last):
                return self.save(stage, last)
            time.sleep(.25)
        self.save('failed_' + stage, last)
        raise AssertionError(stage + ' did not converge')

    def verified(self, role):
        deadline = time.monotonic() + 60
        while time.monotonic() < deadline:
            result = self.call(role, 'mod_sync_status')
            if result.get('players') and all(p['verified'] for p in result['players']):
                return result
            time.sleep(.25)
        raise AssertionError((role, 'Native mods not verified', result))

    def start(self, aircraft='AV8B', loadout='Air Superiority', spawn=0, empty_restart_profile=False):
        self.until('lobby', lambda ss: all(s.get('state') in ('HostingLobby', 'ClientLobby') and len(s['players']) == 3 for s in ss.values()))
        for role in ROLES:
            self.verified(role)
        if empty_restart_profile:
            profiles = self.save('restart_profile_precondition', {r: self.call(r, 'mod_profile_status') for r in ROLES})
            assert len({p['active'] for p in profiles.values()}) == 1 and all(
                p['active'] and p['complete'] and not any(m['loaded'] for m in p['mods']) for p in profiles.values()), (
                'RestartOwnedPeer always selects the empty profile: launch all three peers with matching -EmptyAll managed activations first')
        self.call('Host', 'selection', mode=0, map='ActionIsland2', spawn=spawn)
        for role in ROLES:
            self.call(role, 'selection', aircraft=aircraft, loadout=loadout)
            self.call(role, 'ready')
        self.until('ready', lambda ss: all(p['ready'] for p in ss['Host']['players']))
        self.call('Host', 'start')
        return self.until('initial', lambda ss: all(s.get('state') == 'InGame' and len(s['players']) == 3 and
                                                  all(p['aircraft'] for p in s['players']) for s in ss.values()))

    def restart(self, role, peer, address='127.0.0.1', port=17843):
        receipt_path = self.root / role / 'ready.json'
        original = json.loads(receipt_path.read_text(encoding='utf-8-sig'))
        helper = Path(__file__).with_name('RestartOwnedPeer.ps1').resolve()
        out, err = self.root / f'{role}-repair-restart.stdout.log', self.root / f'{role}-repair-restart.stderr.log'
        # Files avoid inherited Windows pipe handles from the child game.
        with out.open('w', encoding='utf-8') as output, err.open('w', encoding='utf-8') as error:
            result = subprocess.run(['pwsh', '-NoProfile', '-File', str(helper), '-Run', self.root.name,
                                     '-Role', role, '-Address', address, '-Port', str(port)],
                                    stdout=output, stderr=error, timeout=55)
        self.save(role + '_restart_helper', {'exit': result.returncode, 'stdout': out.read_text(encoding='utf-8-sig'),
                                            'stderr': err.read_text(encoding='utf-8-sig')})
        assert result.returncode == 0, 'Owned restart helper failed'
        deadline = time.monotonic() + 60
        while time.monotonic() < deadline:
            try:
                ready = json.loads(receipt_path.read_text(encoding='utf-8-sig'))
                if ready['pid'] != original['pid']:
                    assert ready['batchMode'] and ready['silent'] and ready['graphics'] == 'Null'
                    receipts = json.loads((self.root / 'processes.json').read_text(encoding='utf-8-sig'))
                    if isinstance(receipts, dict):
                        receipts = [receipts]
                    owned = next(r for r in receipts if r['Role'] == role)
                    assert owned['Pid'] == ready['pid'] and owned['StartedUtc'] == ready['startedUtc'], 'Replacement process ownership receipt disagrees with native startup'
                    self.save(role + '_fresh_process', {'old': original, 'new': ready})
                    break
            except (FileNotFoundError, json.JSONDecodeError):
                pass
            time.sleep(.25)
        else:
            raise AssertionError('New isolated PID did not report readiness')
        self.until(role + '_identity_returned', lambda ss: ss[role].get('state') == 'ClientLobby' and ss[role]['local'] == peer)
        verified = self.save(role + '_return_mods', self.verified(role))
        assert verified['received'] == 0, 'Unchanged verified cache transferred content on restart'
        self.call(role, 'join_mission')
        return self.until(role + '_returned', lambda ss: all(s.get('state') == 'InGame' and all(p['aircraft'] for p in s['players']) for s in ss.values()))

    def clean_lobby(self):
        self.call('Host', 'return')
        self.until('clean_lobby', lambda ss: all(s.get('state') in ('HostingLobby', 'ClientLobby') and not s['records'] for s in ss.values()))

    def no_new_exceptions(self, before):
        after = self.save('faults_after', {r: self.call(r, 'runtime_faults') for r in ROLES})
        added = {r: {k: n - before[r].get(k, 0) for k, n in after[r].items()
                     if 'Exception:' in k and n > before[r].get(k, 0)} for r in ROLES}
        assert not any(added.values()), added
