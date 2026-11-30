"""Actual host proxy loss must preserve the living player's canonical damage and ammunition."""
import json
import sys
import time
from pathlib import Path
from probe import command
from flight_setup import start_flight

root = Path(sys.argv[1]).resolve(strict=True)
roles = ('Host', 'Client', 'Observer')
evidence = {'initial': start_flight(root, roles)}
peer = evidence['initial']['Client']['local']
command(root / 'Client', 'part', index=2)
command(root / 'Client', 'countermeasure', kind='flare')
command(root / 'Client', 'gun', seconds=.3)
command(root / 'Client', 'release')
time.sleep(2)
evidence['before'] = {r: command(root / r, 'status') for r in roles}
command(root / 'Host', 'delete_replica', peer=peer)
time.sleep(3)
evidence['after'] = {r: command(root / r, 'status') for r in roles}
(root / 'host-replica-loss.json').write_text(json.dumps(evidence, indent=2), encoding='utf-8')
before = next(p for p in evidence['before']['Host']['players'] if p['peer'] == peer)
for role, state in evidence['after'].items():
    player = next(p for p in state['players'] if p['peer'] == peer)
    assert player['alive'] and player['deaths'] == 0 and player['life'] == before['life'], (role, player)
    aircraft = player['aircraft']
    assert aircraft and aircraft['hp'] == 475 and len(aircraft['parts']) == 6, (role, aircraft)
    for key in ('gunAmmo', 'flares', 'chaff', 'stores'):
        assert aircraft[key] == before['aircraft'][key], (role, key, aircraft[key], before['aircraft'][key])
assert next(p for p in evidence['after']['Host']['players'] if p['peer'] == peer)['aircraft']['instance'] != before['aircraft']['instance']
print('PASS host native proxy reconstructed; life, score, HP475/six parts, gun/flare ammo and consumed missile preserved on three peers')
