"""Native projectile collisions, scores, radar/RWR and stale target-life rejection."""
import json
import sys
import time
from pathlib import Path
from flight_setup import start_flight
from probe import command

root = Path(sys.argv[1]).resolve(strict=True)
roles = ('Host', 'Client', 'Observer')
evidence = {}


def snapshot(stage):
    states = {r: command(root / r, 'status') for r in roles}
    evidence[stage] = states
    (root / 'radar-projectile-regression.json').write_text(json.dumps(evidence, indent=2), encoding='utf-8')
    return states


def player(state, peer):
    return next(p for p in state['players'] if p['peer'] == peer)


def until(stage, predicate, seconds=20):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        states = snapshot(stage)
        if predicate(states):
            return states
        time.sleep(.3)
    raise AssertionError(stage + ' did not converge')


until('session_ready', lambda states: all(s.get('state') in ('HostingLobby', 'ClientLobby', 'InGame', 'Respawning')
      and s.get('players') and len(s['players']) == len(roles) for s in states.values()), seconds=60)
command(root / 'Host', 'return')
start_flight(root, roles)
initial = snapshot('initial')
host_deaths = player(initial['Host'], 1)['deaths']
client_kills = player(initial['Host'], 2)['kills']
client_deaths = player(initial['Host'], 2)['deaths']
host_kills = player(initial['Host'], 1)['kills']
assert all(s['batchMode'] and s['graphics'] == 'Null' and s['audio']['output'] == 'NOSOUND' for s in initial.values())
command(root / 'Client', 'aim_at', target=1, distance=150)
time.sleep(2)
command(root / 'Client', 'radar', target=1)
until('locked', lambda states: all(player(s, 2)['aircraft']['radarTargetPeer'] == 1 for s in states.values())
      and player(states['Host'], 1)['aircraft']['lockedThreats'] == 1)
command(root / 'Client', 'radar', active=False)
until('unlocked', lambda states: all(not player(s, 2)['aircraft']['radarActive'] for s in states.values())
      and player(states['Host'], 1)['aircraft']['lockedThreats'] == 0)
print('PASS native radar lock, unlock and victim RWR', flush=True)

command(root / 'Client', 'gun', seconds=2)
states = until('client_gun_kill', lambda states: all(player(s, 1)['deaths'] == host_deaths + 1 and player(s, 2)['kills'] == client_kills + 1 for s in states.values()))
time.sleep(2.5)
states = snapshot('client_gun_settled')
ammo = {player(s, 2)['aircraft']['gunAmmo'] for s in states.values()}
assert len(ammo) == 1 and next(iter(ammo)) < 300
assert all(player(s, 1)['deaths'] == host_deaths + 1 and player(s, 2)['kills'] == client_kills + 1 for s in states.values())
print('PASS actual client bullets collide, kill host, and agree on score/ammo across three peers', flush=True)

old_life = player(initial['Host'], 1)['life']
deadline = time.monotonic() + 15
while time.monotonic() < deadline:
    button = next((b for b in command(root / 'Host', 'buttons') if '/SortieButton[' in b['path'] and b['enabled']), None)
    if button:
        command(root / 'Host', 'click', target=button['id'])
        break
    time.sleep(.3)
else:
    raise AssertionError('Native respawn button unavailable')
until('respawn', lambda states: all(player(s, 1)['life'] == old_life + 1 and player(s, 1)['aircraft'] for s in states.values()))
command(root / 'Client', 'send_radar', target=1, targetLife=old_life)
time.sleep(.7)
assert player(snapshot('stale_lock')['Host'], 2)['aircraft']['radarTargetPeer'] == 0
command(root / 'Client', 'aim_at', target=1, distance=150)
time.sleep(2)
command(root / 'Client', 'radar', target=1)
until('fresh_lock', lambda states: all(player(s, 2)['aircraft']['radarTargetPeer'] == 1 for s in states.values())
      and player(states['Host'], 1)['aircraft']['lockedThreats'] == 1)
print('PASS old-life radar command rejected; new-life native radar/RWR still works', flush=True)

command(root / 'Client', 'radar', active=False)
command(root / 'Host', 'aim_at', target=2, distance=150)
time.sleep(2)
command(root / 'Host', 'gun', seconds=2)
until('host_gun_kill', lambda states: all(player(s, 2)['deaths'] == client_deaths + 1 and player(s, 1)['kills'] == host_kills + 1 for s in states.values()))
print('PASS actual host bullets kill client with one kill/death on all peers', flush=True)
