"""Native bomb and cluster release, identities, repair, and terminal cleanup across three games."""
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
    result = {r: command(root / r, 'status') for r in roles}
    evidence[stage] = result
    (root / 'bomb-cluster.json').write_text(json.dumps(evidence, indent=2), encoding='utf-8')
    return result


command(root / 'Host', 'return')
evidence['initial'] = start_flight(root, roles, loadout='Strike')
peer = evidence['initial']['Client']['local']
print('Bomb release', command(root / 'Client', 'release', weapon='Mk83'), flush=True)
time.sleep(.6)
states = snapshot('bomb')
ids = [[o['id'] for o in s['records'] if o['kind'] == 'Munition' and o['owner'] == peer] for s in states.values()]
assert len(ids[0]) == 1 and all(i == ids[0] for i in ids), ids
mid = ids[0][0]
before = next(v['instance'] for v in states['Observer']['transientViews'] if v['id'] == mid)
command(root / 'Observer', 'delete_projectile', object=mid)
time.sleep(.7)
states = snapshot('bomb_repair')
assert next(v['instance'] for v in states['Observer']['transientViews'] if v['id'] == mid) != before
print('Bomb ID agreed; missing replica repaired', flush=True)
print('Cluster release', command(root / 'Client', 'release', weapon='CBU87'), flush=True)
deadline = time.monotonic() + 25
children = set()
while time.monotonic() < deadline:
    states = snapshot('cluster_waiting')
    groups = [{o['id'] for o in s['records'] if o['kind'] == 'Bomblet' and o['owner'] == peer} for s in states.values()]
    if len(groups[0]) > 1 and all(g == groups[0] for g in groups):
        children = groups[0]
        evidence['cluster_children'] = states
        break
    time.sleep(.2)
assert children, 'Native cluster children never converged'
assert mid not in children and len(children) > 1
print('Unique cluster children agreed:', len(children), flush=True)
available = next((v for v in states['Observer']['transientViews'] if v['id'] in children), None)
if available:
    command(root / 'Observer', 'delete_projectile', object=available['id'])
    time.sleep(.4)
    states = snapshot('child_repair')
    repaired = next((v for v in states['Observer']['transientViews'] if v['id'] == available['id']), None)
    # A child can legitimately impact before the repair round; retain evidence either way.
    evidence['child_repair_observed'] = bool(repaired and repaired['instance'] != available['instance'])
deadline = time.monotonic() + 35
while time.monotonic() < deadline:
    states = snapshot('cleanup_waiting')
    if all(not any(o['id'] in children or o['id'] == mid for o in s['records']) for s in states.values()):
        snapshot('cleaned')
        print('PASS bomb and cluster native identities, bomb repair, and complete terminal cleanup', flush=True)
        break
    time.sleep(.5)
else:
    raise AssertionError('Bomb/cluster terminal records or bodies did not clean up')
