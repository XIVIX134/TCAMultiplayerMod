"""Kill/restart only the recorded isolated observer, then recover through production admission."""
import argparse
import json
import subprocess
import time
from pathlib import Path
from probe import command

parser = argparse.ArgumentParser()
parser.add_argument('directory', type=Path)
parser.add_argument('--address', required=True)
parser.add_argument('--expect-capacity-rejection', action='store_true')
parser.add_argument('--max-recovery-seconds', type=float)
options = parser.parse_args()
root = options.directory.resolve(strict=True)
roles = ('Host', 'Client', 'Observer')
evidence = {}


def call(role, action, **args):
    return command(root / role, action, **args)


def save(stage, values):
    evidence[stage] = values
    (root / 'crash-recovery.json').write_text(json.dumps(evidence, indent=2), encoding='utf-8')


def wait(predicate, stage, seconds=75):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        states = {r: call(r, 'status') for r in roles}
        if predicate(states):
            save(stage, states)
            return states
        time.sleep(.3)
    save('failed_' + stage, states)
    raise AssertionError(stage)


def pilot(s, peer):
    return next(p for p in s['players'] if p['peer'] == peer)


def signature(p):
    a = p['aircraft']
    return (p['life'], p['kills'], p['deaths'], p['assists'], a['hp'], a['gunAmmo'], a['flares'], a['chaff'], a['stores'])


initial = wait(lambda s: all(v.get('state') in ('HostingLobby', 'ClientLobby') and len(v['players']) == 3 and v.get('local') for v in s.values()), 'initial_lobby')
observer = initial['Observer']['local']
verify_start = time.monotonic() + 45
while time.monotonic() < verify_start:
    checks = {r: call(r, 'mod_sync_status') for r in roles}
    if all(s.get('players') and all(p['verified'] for p in s['players']) for s in checks.values()):
        break
    time.sleep(.3)
else:
    raise AssertionError(checks)
call('Host', 'selection', mode=0, spawn=0)
for role in roles:
    call(role, 'selection', aircraft='AV8B', loadout='Air Superiority')
    call(role, 'ready')
wait(lambda s: all(p['ready'] for p in s['Host']['players'] if p['connected'] and p['peer'] != 1), 'ready')
call('Host', 'start')
before = wait(lambda s: all(v.get('state') == 'InGame' and all(p['aircraft'] for p in v['players']) for v in s.values()), 'before_crash')
call('Observer', 'countermeasure', kind='flare')
call('Host', 'hit', peer=observer, source=1, amount=5)
before = wait(lambda s: all(signature(pilot(v, observer)) == signature(pilot(s['Host'], observer)) for v in s.values()), 'damaged_before_crash')
host_instance = pilot(before['Host'], 1)['aircraft']['instance']
client_host_instance = pilot(before['Client'], 1)['aircraft']['instance']
call('Host', 'allow_mid_join', enabled=False)
receipt = json.loads((root / 'Observer' / 'ready.json').read_text(encoding='utf-8-sig'))
started = time.monotonic()
helper = Path(__file__).with_name('RestartOwnedPeer.ps1').resolve()
# Windows descendants can retain inherited pipe handles. Files avoid waiting for
# a background game's stdout pipe to close after its launcher has already exited.
helper_out, helper_err = root / 'crash-helper.stdout.log', root / 'crash-helper.stderr.log'
with helper_out.open('w', encoding='utf-8') as output, helper_err.open('w', encoding='utf-8') as error:
    result = subprocess.run(['pwsh', '-NoProfile', '-File', str(helper), '-Run', root.name,
                             '-Role', 'Observer', '-Address', options.address], stdout=output, stderr=error, timeout=40)
helper_error = helper_err.read_text(encoding='utf-8-sig')
save('restart_helper', {'exit': result.returncode, 'output': helper_out.read_text(encoding='utf-8-sig'), 'error': helper_error})
assert result.returncode == 0, helper_error
deadline = time.monotonic() + 60
while time.monotonic() < deadline:
    ready = json.loads((root / 'Observer' / 'ready.json').read_text(encoding='utf-8-sig'))
    if ready['pid'] != receipt['pid']:
        assert ready['batchMode'] and ready['graphics'] == 'Null' and ready['silent']
        break
    time.sleep(.2)
else:
    raise AssertionError('Restarted peer did not report isolated startup')

seen_offline = False
early_statuses = []
deadline = time.monotonic() + 90
while time.monotonic() < deadline:
    host = call('Host', 'status')
    peer = call('Observer', 'status')
    network = call('Observer', 'network_status')
    if not early_statuses or early_statuses[-1]['status'] != network['status']:
        early_statuses.append({'seconds': time.monotonic() - started, 'status': network['status'], 'phase': peer.get('state')})
    assert host['state'] == 'InGame' and pilot(host, 1)['aircraft']['instance'] == host_instance
    if not pilot(host, observer)['connected']:
        seen_offline = True
        # Damage while absent must still be restored, including after a process crash.
        call('Host', 'hit', peer=observer, source=1, amount=5)
        break
    if peer.get('state') == 'ClientLobby' and peer.get('local') == observer:
        break  # A transport may detect the dead endpoint and accept the return immediately.
    time.sleep(.3)
else:
    raise AssertionError('Host never released the dead connection')
save('early_reconnect_states', early_statuses)
if options.expect_capacity_rejection:
    assert any('lobby is full' in item['status'].lower() for item in early_statuses), early_statuses
if seen_offline:
    peer = call('Observer', 'status')
    if peer.get('state') is None:
        call('Observer', 'reconnect')
states = wait(lambda s: s['Observer'].get('state') == 'ClientLobby' and s['Observer'].get('local') == observer, 'restored_identity')
verify_deadline = time.monotonic() + 45
while time.monotonic() < verify_deadline:
    verification = call('Observer', 'mod_sync_status')
    if verification.get('players') and all(p['verified'] for p in verification['players']):
        break
    time.sleep(.3)
else:
    raise AssertionError(verification)
expected = signature(pilot(call('Host', 'status'), observer))
if seen_offline:
    assert expected[4] < signature(pilot(before['Host'], observer))[4], 'Reserved aircraft did not receive the controlled hit'
call('Observer', 'join_mission')
states = wait(lambda s: s['Observer'].get('state') == 'InGame' and all(p['aircraft'] for p in s['Observer']['players']), 'restored_aircraft')
for state in states.values():
    assert signature(pilot(state, observer)) == expected
assert pilot(states['Host'], 1)['aircraft']['instance'] == host_instance
assert pilot(states['Client'], 1)['aircraft']['instance'] == client_host_instance
elapsed = time.monotonic() - started
save('summary', {'elapsedSeconds': elapsed, 'logicalPlayer': observer,
                 'hostObservedDisconnect': seen_offline, 'modContentBytes': verification['received']})
assert verification['received'] == 0
if options.max_recovery_seconds is not None:
    assert elapsed <= options.max_recovery_seconds, f'Recovery took {elapsed:.2f}s, budget {options.max_recovery_seconds:.2f}s'
    assert not any('lobby is full' in item['status'].lower() for item in early_statuses), early_statuses
print('PASS abrupt process loss and fresh-process recovery: same pilot, life, damage, ammo and score; other players kept flying', flush=True)
call('Host', 'return')
wait(lambda s: all(v.get('state') in ('HostingLobby', 'ClientLobby') and not v['records'] for v in s.values()), 'clean_lobby')
