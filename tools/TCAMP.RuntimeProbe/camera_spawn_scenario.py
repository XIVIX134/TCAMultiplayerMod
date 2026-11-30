"""Observe the real native chase-camera cache on initial spawn and respawn."""
import argparse
import json
import math
import time
from pathlib import Path
from probe import command

parser = argparse.ArgumentParser()
parser.add_argument('directory', type=Path)
parser.add_argument('--expect-uninitialized', action='store_true')
args = parser.parse_args()
root = args.directory.resolve(strict=True)
roles = ('Host', 'Client')
evidence = {}


def call(role, action, **parameters):
    return command(root / role, action, **parameters)


def save(stage, value):
    evidence[stage] = value
    (root / 'camera-spawn.json').write_text(json.dumps(evidence, indent=2), encoding='utf-8')
    return value


def wait(stage, predicate, seconds=60):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        states = {r: call(r, 'status') for r in roles}
        if predicate(states):
            return save(stage, states)
        time.sleep(.3)
    save('failed_' + stage, states)
    raise AssertionError(stage)


def pilot(state, peer):
    return next(p for p in state['players'] if p['peer'] == peer)


def inspect(role, stage):
    data = save(stage, call(role, 'camera_diagnostics'))
    observed = [e for e in data['attachments'] if e['aircraft'] == data['playerAircraft']]
    assert observed and data['playerAircraft'] != 0, data
    view = observed[-1]['view']
    assert data['playerAircraft'] == data['flightPlayer'] == data['ownship'] == data['cockpitOwnship'], data
    assert data['viewTarget'] == data['chaseTarget'] == view['id'], data
    for axis in ('forward', 'up'):
        expected = view['transform' + axis.title()]
        assert abs(math.sqrt(sum(x*x for x in expected)) - 1) < .001
        if args.expect_uninitialized:
            assert sum(x*x for x in view[axis]) == 0, view
        else:
            assert sum((x-y)**2 for x,y in zip(view[axis], expected)) < .00001, view
    return data


wait('lobby', lambda s: all(v.get('state') in ('HostingLobby', 'ClientLobby') and len(v['players']) == 2 for v in s.values()))
deadline = time.monotonic() + 60
while time.monotonic() < deadline:
    mods = [call(r, 'mod_sync_status') for r in roles]
    if all(m.get('players') and all(p['verified'] for p in m['players']) for m in mods):
        break
    time.sleep(.3)
else:
    raise AssertionError('Native mods not verified')
call('Host', 'selection', map='ActionIsland2', mode=0, spawn=0, aircraft='F-15A', loadout='Clean')
call('Client', 'selection', aircraft='F-16C 50', loadout='Clean')
for role in roles:
    call(role, 'ready')
wait('ready', lambda s: all(p['ready'] for p in s['Host']['players']))
before_faults = save('faults_before', {r: call(r, 'runtime_faults') for r in roles})
message = 'Look rotation viewing vector is zero'
log_counts_before = {r: (root / r / 'unity.log').read_text(encoding='utf-8-sig', errors='replace').count(message) for r in roles}
call('Host', 'start')
initial = wait('initial', lambda s: all(v['state'] == 'InGame' and all(p['aircraft'] for p in v['players']) for v in s.values()))
for role in roles:
    inspect(role, role.lower() + '_initial_camera')
life = pilot(initial['Host'], 1)['life']
call('Host', 'hit', peer=1, source=2, amount=10000)
wait('death', lambda s: s['Host']['state'] == 'Respawning')
time.sleep(5.5)
call('Host', 'respawn')
wait('respawn', lambda s: s['Host']['state'] == 'InGame' and all(pilot(v, 1)['life'] == life + 1 and pilot(v, 1)['aircraft'] for v in s.values()))
inspect('Host', 'host_respawn_camera')
faults = save('faults_after', {r: call(r, 'runtime_faults') for r in roles})
rotation_counts = {r: (root / r / 'unity.log').read_text(encoding='utf-8-sig', errors='replace').count(message) - log_counts_before[r]
                   for r in roles}
assert rotation_counts == ({'Host': 4, 'Client': 2} if args.expect_uninitialized else {'Host': 0, 'Client': 0}), rotation_counts
save('summary', {'uninitializedBeforeAttachment': args.expect_uninitialized, 'zeroDirectionMessages': rotation_counts,
                 'verifiedAttachments': ['Host initial F-15A', 'Client initial F-16C 50', 'Host respawn F-15A']})
call('Host', 'return')
wait('clean_lobby', lambda s: all(v['state'] in ('HostingLobby','ClientLobby') and not v['records'] for v in s.values()))
print(('REPRODUCED zero cached camera basis' if args.expect_uninitialized else 'PASS initialized native camera basis, correct targets and zero rotation errors') + ' on initial spawn and respawn', flush=True)
