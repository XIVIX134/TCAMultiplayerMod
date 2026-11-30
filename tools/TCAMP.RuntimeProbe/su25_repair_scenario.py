"""Reproduce the live multi-barrel sound failure, then verify damage/death/respawn."""
import argparse
import json
import time
from pathlib import Path
from probe import command

parser = argparse.ArgumentParser()
parser.add_argument('directory', type=Path)
parser.add_argument('--expect-failure', action='store_true')
args = parser.parse_args()
root = args.directory.resolve(strict=True)
roles = ('Host', 'Client')
evidence = {}


def call(role, action, **kw):
    return command(root / role, action, **kw)


def save(stage, data):
    evidence[stage] = data
    (root / 'su25-repair.json').write_text(json.dumps(evidence, indent=2), encoding='utf-8')
    return data


def states(stage):
    return save(stage, {r: call(r, 'status') for r in roles})


def until(predicate, stage, seconds=60):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        current = states(stage)
        if predicate(current):
            return current
        time.sleep(.3)
    raise AssertionError(stage)


def player(state, peer):
    return next(p for p in state['players'] if p['peer'] == peer)


until(lambda s: all(v.get('state') in ('HostingLobby', 'ClientLobby') and len(v['players']) == 2 for v in s.values()), 'lobby')
end = time.monotonic() + 60
while time.monotonic() < end:
    mods = {r: call(r, 'mod_sync_status') for r in roles}
    if all(m.get('players') and all(p['verified'] for p in m['players']) for m in mods.values()):
        save('mods', mods)
        break
    time.sleep(.3)
else:
    raise AssertionError('Native normal mods not verified')
call('Host', 'selection', mode=0, map='ActionIsland2', spawn=0)
for role in roles:
    call(role, 'selection', aircraft='Su-25 VVS', loadout='Clean')
    call(role, 'ready')
until(lambda s: all(p['ready'] for p in s['Host']['players']), 'ready')
call('Host', 'start')
initial = until(lambda s: all(v.get('state') == 'InGame' and all(p['aircraft'] for p in v['players']) for v in s.values()), 'initial')
save('gun_info', {r: call(r, 'gun_info') for r in roles})
save('faults_before', {r: call(r, 'runtime_faults') for r in roles})
for role in roles:
    call(role, 'gun', seconds=.7)
    time.sleep(1.4)
faults = save('faults_after_gun', {r: call(r, 'runtime_faults') for r in roles})
sound_faults = sum(count for items in faults.values() for text, count in items.items() if 'StopLoopingFireSound' in text)
after_gun = states('after_gun')
call('Host', 'hit', peer=2, source=1, amount=5)
time.sleep(2)
damaged = states('after_damage')
if args.expect_failure:
    assert sound_faults > 0, faults
    save('summary', {'expectedFailureReproduced': True, 'soundExceptions': sound_faults,
                    'hostClientHp': [player(s, 2)['aircraft']['hp'] for s in damaged.values()]})
    print('REPRODUCED native Su-25 looping-sound exception and recorded damage state', flush=True)
else:
    assert sound_faults == 0, faults
    before_hp = player(after_gun['Host'], 2)['aircraft']['hp']
    damaged = until(lambda s: all(player(v, 2)['aircraft']['hp'] == player(s['Host'], 2)['aircraft']['hp'] < before_hp for v in s.values()), 'damage_converged', 10)
    life = player(damaged['Host'], 2)['life']
    call('Host', 'hit', peer=2, source=1, amount=10000)
    dead = until(lambda s: s['Client'].get('state') == 'Respawning' and all(player(v, 2)['deaths'] == 1 and not player(v, 2)['alive'] for v in s.values()), 'dead', 30)
    time.sleep(4)
    call('Client', 'respawn')
    respawned = until(lambda s: s['Client'].get('state') == 'InGame' and all(player(v, 2)['life'] > life and player(v, 2)['alive'] and player(v, 2)['aircraft'] for v in s.values()), 'respawned', 30)
    for state in respawned.values():
        assert player(state, 2)['deaths'] == 1 and player(state, 1)['kills'] == 1
    final_faults = save('faults_final', {r: call(r, 'runtime_faults') for r in roles})
    assert not any('Exception:' in key for items in final_faults.values() for key in items), final_faults
    save('summary', {'soundExceptions': sound_faults, 'nativeDeathAndRespawn': True, 'lifeBefore': life,
                    'lifeAfter': player(respawned['Host'], 2)['life']})
    call('Host', 'return')
    until(lambda s: all(v.get('state') in ('HostingLobby', 'ClientLobby') and not v['records'] for v in s.values()), 'clean_lobby')
    print('PASS Su-25 gun stop, damage convergence, canonical death, respawn and clean lobby', flush=True)
