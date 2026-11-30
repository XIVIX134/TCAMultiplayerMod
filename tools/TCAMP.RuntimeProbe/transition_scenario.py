"""Cancel native loading, restart and rejoin without stale scenes or life counters."""
import json
import sys
import time
from pathlib import Path
from probe import command
from flight_setup import start_flight

root = Path(sys.argv[1]).resolve(strict=True)
roles = ('Host', 'Client', 'Observer')
evidence = {}


def snapshot(stage):
    states = {r: command(root / r, 'status') for r in roles}
    evidence[stage] = states
    (root / 'scene-transitions.json').write_text(json.dumps(evidence, indent=2), encoding='utf-8')
    return states


def wait_lobby(stage):
    deadline = time.monotonic() + 30
    while time.monotonic() < deadline:
        states = snapshot(stage)
        if all(s['state'] in ('HostingLobby', 'ClientLobby') and not s['records']
               and not any(p['aircraft'] for p in s['players'])
               and not any('FlightGame' in name or name == 'G2Arena' for name in s['scenes']) for s in states.values()):
            return states
        time.sleep(.3)
    raise AssertionError('Lobby teardown did not converge')


command(root / 'Host', 'return')
wait_lobby('initial_lobby')
for cycle in range(2):
    for role in roles:
        command(root / role, 'ready')
    command(root / 'Host', 'start')
    state = command(root / 'Host', 'status')
    evidence['cancel_' + str(cycle)] = state
    assert state['state'] == 'Loading', 'This run did not cancel during loading'
    command(root / 'Host', 'return')
    wait_lobby('cancelled_' + str(cycle))
    states = start_flight(root, roles)
    assert len({s['match'] for s in states.values()}) == 1
    assert all(len(s['scenes']) == len(set(s['scenes'])) for s in states.values())
    snapshot('restarted_' + str(cycle))
    command(root / 'Host', 'return')
    wait_lobby('returned_' + str(cycle))
print('PASS two native loading cancellations, subsequent starts and clean lobby teardowns', flush=True)

command(root / 'Observer', 'disconnect')
time.sleep(1)
command(root / 'Observer', 'join')
states = start_flight(root, roles)
lives = [sorted((p['peer'], p['life']) for p in s['players']) for s in states.values()]
assert all(value == lives[0] for value in lives), lives
snapshot('rejoined_flight')
print('PASS rejoined observer adopts exact host life IDs:', lives[0], flush=True)
command(root / 'Host', 'return')
wait_lobby('final_lobby')
