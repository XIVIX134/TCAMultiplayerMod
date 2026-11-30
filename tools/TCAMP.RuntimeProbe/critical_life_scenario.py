import json
import sys
import time
from pathlib import Path
from probe import command
from flight_setup import start_flight

root = Path(sys.argv[1]).resolve(strict=True)
roles = ('Host', 'Client')
evidence = {}


def snapshot(stage):
    states = {r: command(root / r, 'status') for r in roles}
    evidence[stage] = states
    (root / 'critical-respawn-after.json').write_text(json.dumps(evidence, indent=2), encoding='utf-8')
    return states


command(root / 'Host', 'return')
for role in roles:
    command(root / role, 'hold', enabled=True)
evidence['initial'] = start_flight(root, roles)
life = next(p for p in evidence['initial']['Host']['players'] if p['peer'] == 1)['life']
command(root / 'Host', 'damage', amount=200)
time.sleep(.2)
snapshot('critical')
command(root / 'Host', 'respawn')
time.sleep(.3)
states = snapshot('early_respawn_denied')
host = next(p for p in states['Host']['players'] if p['peer'] == 1)
assert host['life'] == life and not host['alive'] and host['deaths'] == 0, host
print('Critical hull still belongs to old life; early respawn refused', flush=True)
deadline = time.monotonic() + 30
while time.monotonic() < deadline:
    states = snapshot('burning')
    if all(next(p for p in s['players'] if p['peer'] == 1)['deaths'] == 1 for s in states.values()):
        break
    time.sleep(.4)
else:
    raise AssertionError('Canonical critical burn never produced a complete death')
command(root / 'Host', 'respawn')
time.sleep(1)
for s in snapshot('completed_respawn').values():
    p = next(p for p in s['players'] if p['peer'] == 1)
    assert p['life'] == life + 1 and p['deaths'] == 1 and p['aircraft']['hp'] == 500, p
print('PASS completed native critical death counted exactly once before next life', flush=True)
command(root / 'Client', 'eject')
time.sleep(1)
states = snapshot('ejection')
for s in states.values():
    p = next(p for p in s['players'] if p['peer'] == 2)
    assert not p['alive'] and p['deaths'] == 0, p
command(root / 'Client', 'respawn')
time.sleep(1)
for s in snapshot('ejection_respawn').values():
    p = next(p for p in s['players'] if p['peer'] == 2)
    assert p['alive'] and p['deaths'] == 0 and p['aircraft']['hp'] == 500, p
print('PASS native ejection and re-sortie without a pilot death', flush=True)
