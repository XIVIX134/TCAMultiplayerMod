"""Real UDP blackout overlaps the gun stop. Same native actions work on the frozen and new builds."""
import json
import sys
import time
from pathlib import Path
from probe import command
from flight_setup import start_flight

root = Path(sys.argv[1]).resolve(strict=True)
proxy = Path(sys.argv[2]).resolve(strict=True)
states = start_flight(root)
victim = states['Client']['local']
evidence = {'initial': states, 'layer': 'Actual UDP datagrams dropped in both directions, before transport ACK'}


def save(stage):
    states = {role: command(root / role, 'status') for role in ('Host', 'Client')}
    evidence[stage] = states
    (root / 'wire-outage.json').write_text(json.dumps(evidence, indent=2), encoding='utf-8')
    for role, state in states.items():
        aircraft = next(p['aircraft'] for p in state['players'] if p['peer'] == victim)
        print(stage, role, 'bullets', state['bullets'], 'ammo', aircraft and aircraft['gunAmmo'], flush=True)
    return states


command(root / 'Client', 'gun', seconds=.8)
time.sleep(.2)
temporary = proxy / 'control.tmp'
temporary.write_text(json.dumps({'drop_until': time.time() + 2.5}), encoding='utf-8')
temporary.replace(proxy / 'control.json')
time.sleep(1)
save('during_blackout_after_owner_stopped')
time.sleep(1)
save('blackout_two_seconds')
time.sleep(3)
save('recovered')
time.sleep(4)
save('settled')
