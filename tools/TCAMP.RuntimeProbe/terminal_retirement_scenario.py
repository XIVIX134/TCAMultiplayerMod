"""Native local-loss recovery when terminal actor state never reaches its owner.

Suppression is application dispatch AFTER transport ACK, not wire loss. Both
cases keep the actual host damage/score/removal and normal local respawn paths.
"""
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
evidence = {'cases': []}


def call(role, action, **parameters):
    return command(root / role, action, **parameters)


def save():
    (root / 'terminal-retirement.json').write_text(json.dumps(evidence, indent=2), encoding='utf-8')


def states():
    return {role: call(role, 'status') for role in roles}


def pilot(state, peer):
    return next(p for p in state['players'] if p['peer'] == peer)


def wait(predicate, label, seconds=60):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        current = states()
        if predicate(current):
            return current
        time.sleep(.25)
    evidence['failure'] = {'stage': label, 'states': current}
    save()
    raise AssertionError(label)


for missing_birth in (False, True):
    lobby = wait(lambda s: all(v.get('state') in ('HostingLobby', 'ClientLobby')
                 and len(v.get('players') or []) == 2 for v in s.values()), 'lobby')
    deadline = time.monotonic() + 60
    while time.monotonic() < deadline:
        mods = [call(role, 'mod_sync_status') for role in roles]
        if all(m.get('players') and all(p['verified'] for p in m['players']) for m in mods):
            break
        time.sleep(.25)
    else:
        raise AssertionError('Native mod verification')
    for role in roles:
        call(role, 'selection', aircraft='AV8B', loadout='Air Superiority')
        call(role, 'ready')
    call('Host', 'selection', spawn=0)
    if missing_birth:
        call('Client', 'suppress', types=[110])
    call('Host', 'start')
    initial = wait(lambda s: all(v.get('state') == 'InGame' for v in s.values())
                   and all(p['aircraft'] for p in s['Host']['players'])
                   and pilot(s['Client'], s['Client']['local'])['aircraft'], 'native flight')
    peer = initial['Client']['local']
    life = pilot(initial['Host'], peer)['life']
    old_deaths = pilot(initial['Host'], peer)['deaths']
    old_kills = pilot(initial['Host'], initial['Host']['local'])['kills']

    def has_actor(state):
        return any(r['kind'] == 'Aircraft' and r['owner'] == peer and r['life'] == life
                   for r in state['records'])

    if missing_birth:
        assert not has_actor(initial['Client']), 'This case must never accept its own actor birth'
    else:
        initial = wait(lambda s: has_actor(s['Client']), 'known owner actor')
        # Force removal to be the first authoritative lifecycle evidence locally.
        call('Client', 'suppress', types=[110, 58])
    case = {'missingBirth': missing_birth, 'initial': initial}
    evidence['cases'].append(case)
    save()
    call('Host', 'hit', peer=peer, source=initial['Host']['local'], amount=10000)
    retired = wait(lambda s: not has_actor(s['Host']) and not pilot(s['Host'], peer)['alive'],
                   'host terminal actor retired', seconds=25)
    case['retired'] = retired
    call('Client', 'suppress', types=[])
    time.sleep(2)
    settled = states()
    case['settled'] = settled
    save()
    if args.expect_failure:
        assert settled['Client']['state'] == 'InGame', 'Expected old local loss to remain stuck'
        print('REPRODUCED stuck local loss; missing first actor:', missing_birth, flush=True)
    else:
        restored = wait(lambda s: s['Client']['state'] == 'Respawning'
                        and all(pilot(v, peer)['deaths'] == old_deaths + 1 for v in s.values()),
                        'normal respawn lifecycle', seconds=15)
        case['death'] = restored
        assert all(pilot(v, initial['Host']['local'])['kills'] == old_kills + 1 for v in restored.values())
        call('Client', 'respawn')
        case['respawned'] = wait(lambda s: s['Client']['state'] == 'InGame'
            and all(pilot(v, peer)['life'] == life + 1 and pilot(v, peer)['alive']
                    and pilot(v, peer)['aircraft'] for v in s.values()), 'fresh granted life')
        assert all(pilot(v, peer)['deaths'] == old_deaths + 1 for v in case['respawned'].values())
        print('PASS terminal retirement and exact respawn; missing first actor:', missing_birth, flush=True)
    call('Host', 'return')
    case['cleanLobby'] = wait(lambda s: all(v.get('state') in ('HostingLobby', 'ClientLobby')
        and not v['records'] and not any(p['aircraft'] for p in v['players']) for v in s.values()), 'clean lobby')
    save()
