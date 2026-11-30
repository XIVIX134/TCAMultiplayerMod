import json
import sys
import time
from pathlib import Path
from probe import command

root = Path(sys.argv[1]).resolve(strict=True)
roles = ['Host', 'Client', 'Observer']
evidence = {}


def snapshot(stage):
    states = {r: command(root / r, 'status') for r in roles}
    evidence[stage] = states
    (root / 'three-peer-scenarios.json').write_text(json.dumps(evidence, indent=2), encoding='utf-8')
    return states


def wait_for(predicate):
    deadline = time.monotonic() + 45
    while time.monotonic() < deadline:
        states = snapshot('waiting')
        if predicate(states):
            return states
        time.sleep(.5)
    raise AssertionError('Timed out waiting for native scenario precondition')


wait_for(lambda states: all(s['state'] in ('HostingLobby', 'ClientLobby') and len(s['players']) == 3 for s in states.values()))
for role in roles:
    command(root / role, 'selection', aircraft='AV8B', loadout='Air Superiority')
command(root / 'Host', 'selection', spawn=0)
for role in roles:
    state = command(root / role, 'status')
    if not next(p['ready'] for p in state['players'] if p['peer'] == state['local']):
        command(root / role, 'ready')
wait_for(lambda states: all(p['ready'] for p in states['Host']['players']))
command(root / 'Host', 'start')
states = wait_for(lambda states: all(s['state'] == 'InGame' and all(p['aircraft'] for p in s['players']) for s in states.values()))
evidence['initial'] = states
client = states['Client']['local']
print('Three peers in flight:', {r: s['local'] for r, s in states.items()}, flush=True)
command(root / 'Observer', 'suppress', types=[110])
command(root / 'Client', 'countermeasure', kind='flare')
time.sleep(.5)
states = snapshot('flare_suppressed')
print('Application dispatch suppressed:', {r: s['flares'] for r, s in states.items()}, flush=True)
assert states['Host']['flares'] == 1 and states['Observer']['flares'] == 0
command(root / 'Observer', 'suppress', types=[])
time.sleep(2.5)
assert all(s['flares'] == 1 for s in snapshot('flare_repaired').values())
print('Missing flare repaired on observer', flush=True)
command(root / 'Client', 'part', index=2)
time.sleep(.7)
for role, state in snapshot('part').items():
    aircraft = next(p['aircraft'] for p in state['players'] if p['peer'] == client)
    print(role, 'client HP/parts:', aircraft['hp'], len(aircraft['parts']), flush=True)
    assert aircraft['hp'] == 475 and len(aircraft['parts']) == 6
command(root / 'Observer', 'delete_replica', peer=client)
time.sleep(1)
for state in snapshot('aircraft_repaired').values():
    aircraft = next(p['aircraft'] for p in state['players'] if p['peer'] == client)
    assert aircraft and aircraft['hp'] == 475 and len(aircraft['parts']) == 6
command(root / 'Client', 'gun', seconds=.5)
time.sleep(.7)
states = snapshot('gun')
ammo = [next(p['aircraft']['gunAmmo'] for p in s['players'] if p['peer'] == client) for s in states.values()]
print('Gun ammo:', ammo, 'active bullets:', [s['bullets'] for s in states.values()], flush=True)
assert len(set(ammo)) == 1 and ammo[0] < 300
print('Release:', command(root / 'Client', 'release'), flush=True)
time.sleep(.8)
states = snapshot('missile')
ids = {r: [o['id'] for o in s['records'] if o['kind'] == 'Munition' and o['owner'] == client] for r, s in states.items()}
print('Missile IDs:', ids, flush=True)
assert len(ids['Host']) == 1 and all(i == ids['Host'] for i in ids.values())
mid = ids['Host'][0]
old = next(v['instance'] for v in states['Observer']['transientViews'] if v['id'] == mid)
command(root / 'Observer', 'delete_projectile', object=mid)
time.sleep(1)
states = snapshot('missile_repaired')
new = next(v['instance'] for v in states['Observer']['transientViews'] if v['id'] == mid)
assert old != new
print('Deleted missile replica rebuilt:', old, new, flush=True)
