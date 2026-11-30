import json
import sys
import time
from pathlib import Path
from probe import command
from flight_setup import start_flight

root = Path(sys.argv[1]).resolve(strict=True)
proxy = Path(sys.argv[2]).resolve(strict=True)
roles = ('Host', 'Client', 'Observer')
evidence = {'initial': start_flight(root, roles)}
profile = dict(delay_ms=80, jitter_ms=65, loss=.12, duplicate=.15)
(proxy / 'control.json').write_text(json.dumps(profile), encoding='utf-8')
evidence['profile'] = profile
time.sleep(.2)
for _ in range(3):
    command(root / 'Client', 'countermeasure', kind='flare')
    time.sleep(.5)
for _ in range(2):
    command(root / 'Client', 'countermeasure', kind='chaff')
    time.sleep(.5)
command(root / 'Client', 'gun', seconds=.5)
command(root / 'Client', 'part', index=2)
command(root / 'Client', 'release', weapon='AIM9L')
time.sleep(2)
evidence['during_faults'] = {r: command(root / r, 'status') for r in roles}
command(root / 'Observer', 'delete_replica', peer=2)
time.sleep(5)
evidence['recovered_under_faults'] = {r: command(root / r, 'status') for r in roles}
(proxy / 'control.json').write_text('{}', encoding='utf-8')
time.sleep(3)
evidence['recovered_link'] = {r: command(root / r, 'status') for r in roles}
evidence['proxy'] = json.loads((proxy / 'proxy-events.jsonl').read_text(encoding='utf-8').splitlines()[-1])
(root / 'mixed-wire-faults.json').write_text(json.dumps(evidence, indent=2), encoding='utf-8')
players = [next(p for p in s['players'] if p['peer'] == 2) for s in evidence['recovered_link'].values()]
for p in players:
    a = p['aircraft']
    assert p['alive'] and p['life'] == 1 and p['deaths'] == 0, p
    assert a and a['hp'] == 475 and len(a['parts']) == 6 and a['flares'] == 147 and a['chaff'] == 28, a
for key in ('gunAmmo', 'stores'):
    assert all(p['aircraft'][key] == players[0]['aircraft'][key] for p in players), key
for key in ('dropped', 'duplicated', 'reordered'):
    assert evidence['proxy'][key] > 0, (key, evidence['proxy'])
assert evidence['proxy']['socket_errors'] == 0
print('PASS three native games converge after mixed UDP faults:', evidence['proxy'], flush=True)
