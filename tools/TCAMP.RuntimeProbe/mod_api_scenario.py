"""Test the candidate public API on two isolated, held aircraft with empty mod profiles."""
import json
import sys
import time
from pathlib import Path
from probe import command

root = Path(sys.argv[1]).resolve(strict=True)
roles = ('Host', 'Client')
evidence = {}


def wait(label, read, predicate, timeout=60):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        states = {role: read(role) for role in roles}
        if predicate(states):
            evidence[label] = states
            (root / 'mod-api.json').write_text(json.dumps(evidence, indent=2), encoding='utf-8')
            return states
        time.sleep(.25)
    raise AssertionError(label)


def api(role, op='read', **kwargs):
    return command(root / role, 'mod_api', op=op, peer=2, **kwargs)


def both(label, predicate):
    return wait(label, api, lambda states: all(v['ready'] and predicate(v) for v in states.values()))


def status(role):
    return command(root / role, 'status')


deadline = time.monotonic() + 90
while not all((root / role / 'ready.json').is_file() for role in roles):
    if time.monotonic() >= deadline:
        raise TimeoutError('Both isolated game copies must finish loading the probe')
    time.sleep(.25)

lobby = wait('lobby', status, lambda states: all(s.get('state') in ('HostingLobby', 'ClientLobby')
             and len(s['players']) == 2 for s in states.values()))
for role, s in lobby.items():
    assert s['batchMode'] and s['graphics'] == 'Null' and s['audio']['output'] == 'NOSOUND'
    command(root / role, 'selection', aircraft='AV8B', loadout='Air Superiority')
command(root / 'Host', 'selection', spawn=0)
command(root / 'Client', 'ready')
wait('ready', status, lambda states: all(p['ready'] for p in states['Host']['players'] if p['peer'] == 2))
command(root / 'Host', 'start')
wait('flight', status, lambda states: all(s.get('state') == 'InGame' for s in states.values()))
initial = both('initial', lambda s: any(x['count'] for x in s['stores']))['Host']
assert not api('Client', 'set', value=99)
assert api('Host', 'set', value=42)
assert api('Client', 'send')
both('host-value', lambda s: s['score'] == 42)
wait('scoped-message', api, lambda states: states['Host']['deliveries'] == 1)
print('PASS typed host value and scoped client message delivered to the correct peers', flush=True)
hp = initial['hp']
assert not api('Client', 'damage')
assert api('Host', 'damage')
damaged = both('damaged', lambda s: 0 < s['hp'] < hp and s['damageParts'] > 0)
assert damaged['Host']['recentHit']
assert not api('Client', 'repair')
assert api('Host', 'repair')
both('repaired', lambda s: s['hp'] == hp and not s['recentHit'] and s['life'] == initial['life'])
print('PASS host damage and repair replicated on the same life with hit history cleared', flush=True)

slot = next(x for x in initial['stores'] if x['count'] > 0 and x['type'])
station, name = slot['station'], slot['type']
assert not api('Client', 'init')
assert api('Host', 'init')
assert not api('Host', 'init')
both('initialized', lambda s: s['initialized'] and s['reserves'][name] == 1)


def check_count(label, count, reserve):
    both(label, lambda s: s['life'] == initial['life'] and s['epoch'] == initial['epoch']
         and s['reserves'].get(name) == reserve
         and all(any(x['station'] == station and x['count'] == count for x in s[key])
                 for key in ('stores', 'snapshotStores')))


assert api('Host', 'count', station=station, count=0)
check_count('empty', 0, 1)
assert not api('Client', 'count', station=station, count=1)
assert api('Host', 'count', station=station, count=1)
check_count('refilled', 1, 0)
assert api('Host', 'count', station=station, count=0)
assert not api('Host', 'count', station=station, count=1)
check_count('exhausted', 0, 0)
print('PASS one shared reserve, verified native counts on both peers and no second spend', flush=True)
