"""Repeated real-game sessions under wire faults; silent isolated copies only."""
import argparse
import json
import time
from pathlib import Path
from probe import command

parser = argparse.ArgumentParser()
parser.add_argument('directory', type=Path)
parser.add_argument('proxy', type=Path)
parser.add_argument('--rounds', type=int, default=6)
parser.add_argument('--dwell', type=float, default=45)
args = parser.parse_args()
root, proxy = args.directory.resolve(strict=True), args.proxy.resolve(strict=True)
roles = ('Host', 'Client', 'Observer')
evidence = {'rounds': [], 'faults': dict(delay_ms=100, jitter_ms=80, loss=.15, duplicate=.10)}


def call(role, action, **kwargs):
    return command(root / role, action, **kwargs)


def control(rule):
    temporary = proxy / 'control.tmp'
    temporary.write_text(json.dumps(rule), encoding='utf-8')
    temporary.replace(proxy / 'control.json')


def save():
    (root / 'testing-pass.json').write_text(json.dumps(evidence, indent=2), encoding='utf-8')


def snapshot():
    return {r: call(r, 'status') for r in roles}


def wait(predicate, label, seconds=75):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        current = snapshot()
        if predicate(current):
            return current
        time.sleep(.3)
    evidence['failure'] = {'stage': label, 'states': current, 'network': {r: call(r, 'network_status') for r in roles}}
    save()
    raise AssertionError(label)


def pilot(state, peer):
    return next(p for p in state['players'] if p['peer'] == peer)


def signature(player):
    a = player['aircraft']
    return (player['life'], player['alive'], player['kills'], player['deaths'], player['assists'],
            None if a is None else (a['hp'], len(a['parts']), a['gunAmmo'], a['flares'], a['chaff'], a['stores']))


def converged(states):
    if any(s.get('state') != 'InGame' or len(s['players']) != 3 for s in states.values()):
        return False
    for peer in states['Host']['players']:
        if peer['aircraft'] is None:
            return False
        expected = signature(peer)
        if any(signature(pilot(s, peer['peer'])) != expected for s in states.values()):
            return False
    return True


def verified():
    deadline = time.monotonic() + 60
    while time.monotonic() < deadline:
        current = {r: call(r, 'mod_sync_status') for r in roles}
        if all(s.get('players') and all(p['verified'] for p in s['players']) for s in current.values()):
            return
        time.sleep(.3)
    raise AssertionError(('mod verification', current))


initial = wait(lambda s: all(v.get('state') in ('HostingLobby', 'ClientLobby') and len(v['players']) == 3 for v in s.values()), 'lobby')
client_id, observer_id = initial['Client']['local'], initial['Observer']['local']
for state in initial.values():
    assert state['batchMode'] and state['graphics'] == 'Null' and state['audio']['output'] == 'NOSOUND'
verified()
evidence['initial'] = initial
evidence['network_initial'] = {r: call(r, 'network_status') for r in roles}
evidence['metrics'] = []
started = time.monotonic()

for cycle in range(args.rounds):
    control({})
    if cycle:
        call('Host', 'replay')
    lobby = wait(lambda s: all(v.get('state') in ('HostingLobby', 'ClientLobby') and not v['records']
        and not any('FlightGame' in n or n == 'ArenaGame' for n in v['scenes']) for v in s.values()), 'clean lobby')
    for role in roles:
        call(role, 'selection', aircraft='AV8B', loadout='Air Superiority')
    call('Host', 'selection', spawn=0)
    for role in roles:
        call(role, 'ready')
    wait(lambda s: all(p['ready'] for p in s['Host']['players'] if p['connected'] and p['peer'] != 1), 'readiness')
    call('Host', 'start')
    beginning = wait(converged, 'initial flight convergence')
    before_instances = {r: pilot(beginning[r], 1)['aircraft']['instance'] for r in roles}
    control(evidence['faults'])
    time.sleep(.4)
    call('Client', 'countermeasure', kind='flare')
    call('Client', 'countermeasure', kind='chaff')
    call('Client', 'gun', seconds=.35)
    call('Host', 'hit', peer=client_id, source=1, amount=5)
    time.sleep(1)
    call('Observer', 'delete_replica', peer=client_id)
    deadline = time.monotonic() + args.dwell
    while time.monotonic() < deadline:
        time.sleep(min(10, max(.01, deadline - time.monotonic())))
        sample = snapshot()
        assert all(s.get('state') == 'InGame' for s in sample.values()), 'connection lost during recoverable wire faults'
        evidence['metrics'].append({'cycle': cycle, 'seconds': time.monotonic() - started,
            'roles': {r: call(r, 'test_metrics') for r in roles}})
        save()
    control({})
    settled = wait(converged, 'post-fault convergence')
    for role, state in settled.items():
        assert pilot(state, client_id)['life'] == pilot(beginning[role], client_id)['life']
        assert pilot(state, client_id)['deaths'] == pilot(beginning[role], client_id)['deaths']
        assert pilot(state, client_id)['aircraft']['hp'] == pilot(beginning[role], client_id)['aircraft']['hp'] - 5
    # A short outage spans the end of native gun fire. It must not keep firing remotely.
    ammo_before = pilot(settled['Host'], client_id)['aircraft']['gunAmmo']
    call('Client', 'gun', seconds=.7)
    time.sleep(.2)
    control({'links': {'17844': {'drop_until': time.time() + 3}}})
    time.sleep(4)
    control({})
    after_gap = wait(converged, 'short blackout repair')
    ammo_after = pilot(after_gap['Host'], client_id)['aircraft']['gunAmmo']
    time.sleep(2)
    stable = wait(converged, 'gun stopped')
    assert pilot(stable['Host'], client_id)['aircraft']['gunAmmo'] == ammo_after
    assert ammo_after <= ammo_before
    # Every other round, keep the two other peers flying while one leaves and resumes.
    if cycle % 2 == 0:
        saved = signature(pilot(stable['Host'], observer_id))
        call('Host', 'allow_mid_join', enabled=False)
        call('Observer', 'disconnect')
        wait(lambda s: s['Observer'].get('state') is None and not pilot(s['Host'], observer_id)['connected'], 'reserved observer')
        call('Observer', 'reconnect')
        wait(lambda s: s['Observer'].get('state') == 'ClientLobby' and s['Observer']['local'] == observer_id, 'returning observer')
        verified()
        control(evidence['faults'])
        call('Observer', 'join_mission')
        wait(lambda s: s['Observer'].get('state') == 'InGame', 'late entry under wire faults')
        control({})
        stable = wait(converged, 'rejoin convergence')
        assert signature(pilot(stable['Host'], observer_id)) == saved
        assert all(pilot(stable[r], 1)['aircraft']['instance'] == before_instances[r] for r in roles[:2])
    evidence['rounds'].append({'cycle': cycle + 1, 'match': stable['Host']['match'], 'states': stable,
        'metrics': {r: call(r, 'test_metrics') for r in roles}})
    save()
    print('PASS round', cycle + 1, 'wire faults, repair, stopped gun and scoped session recovery', flush=True)

# Exercise the real transport timeout and subsequent full-session recovery.
network = {r: call(r, 'network_status') for r in roles}
outage = max(network[r]['timeout'] + network[r]['grace'] for r in ('Host', 'Client')) + 5
assert 5 < outage <= 180, network
expected = signature(pilot(snapshot()['Host'], client_id))
control({'links': {'17844': {'drop_until': time.time() + outage}}})
print('Testing complete connection loss for', outage, 'seconds', flush=True)
offline = wait(lambda s: s['Client'].get('state') is None and not pilot(s['Host'], client_id)['connected'], 'full transport timeout', outage + 15)
assert offline['Host']['state'] == offline['Observer']['state'] == 'InGame'
evidence['timed_out'] = offline
control({})
call('Client', 'reconnect')
wait(lambda s: s['Client'].get('state') == 'ClientLobby' and s['Client']['local'] == client_id, 'full-timeout reconnect')
verified()
call('Client', 'join_mission')
recovered = wait(converged, 'full-timeout world recovery')
assert signature(pilot(recovered['Host'], client_id)) == expected
evidence['timeout_recovered'] = recovered
print('PASS complete timeout and rejoin preserve player identity, life, damage, ammunition and score', flush=True)

call('Host', 'return')
evidence['final_lobby'] = wait(lambda s: all(v.get('state') in ('HostingLobby', 'ClientLobby') and not v['records']
    and not any(p['aircraft'] for p in v['players']) for v in s.values()), 'final cleanup')
evidence['final_metrics'] = {r: call(r, 'test_metrics') for r in roles}
assert all(m['views'] == 0 and m['targets'] == 0 and m['records'] == 0 for m in evidence['final_metrics'].values())
evidence['elapsed_seconds'] = time.monotonic() - started
evidence['proxy'] = json.loads((proxy / 'proxy-events.jsonl').read_text().splitlines()[-1])
assert all(evidence['proxy'][name] > 0 for name in ('dropped', 'duplicated', 'reordered'))
assert evidence['proxy']['socket_errors'] == 0
save()
print('PASS final cleanup; wire counters:', evidence['proxy'], flush=True)
