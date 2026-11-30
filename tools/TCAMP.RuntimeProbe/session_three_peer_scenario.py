"""One joining/cancelling player must not reload or interrupt the two flying peers."""
import json
import sys
import time
from pathlib import Path
from probe import command

root = Path(sys.argv[1]).resolve(strict=True)
roles = ('Host', 'Client', 'Observer')
evidence = {}


def call(role, action, **args):
    return command(root / role, action, **args)


def save(stage, states=None):
    states = states or {r: call(r, 'status') for r in roles}
    evidence[stage] = states
    (root / 'session-three-peer.json').write_text(json.dumps(evidence, indent=2), encoding='utf-8')
    return states


def wait(predicate, stage):
    deadline = time.monotonic() + 60
    while time.monotonic() < deadline:
        states = {r: call(r, 'status') for r in roles}
        if predicate(states):
            return save(stage, states)
        time.sleep(.3)
    save('failed_' + stage, states)
    raise AssertionError(stage)


def pilot(s, peer):
    return next(p for p in s['players'] if p['peer'] == peer)


initial = wait(lambda s: all(v.get('state') in ('HostingLobby', 'ClientLobby') and len(v['players']) == 3 for v in s.values()), 'lobby')
client_peer = initial['Client']['local']
observer_peer = initial['Observer']['local']
for role in roles:
    verify_deadline = time.monotonic() + 45
    while time.monotonic() < verify_deadline:
        verification = call(role, 'mod_sync_status')
        if verification.get('players') and all(p['verified'] for p in verification['players']):
            break
        time.sleep(.25)
    else:
        raise AssertionError(verification)
    call(role, 'selection', aircraft='AV8B', loadout='Air Superiority')
call('Host', 'selection', spawn=0)
call('Observer', 'disconnect')
wait(lambda s: not pilot(s['Host'], observer_peer)['connected'], 'observer_left')
call('Client', 'ready')
call('Host', 'start')
before = wait(lambda s: all(s[r].get('state') == 'InGame' and pilot(s[r], 1)['aircraft'] and pilot(s[r], client_peer)['aircraft'] for r in roles[:2]), 'two_flying')
identities = {r: [(p['peer'], p['life'], p['aircraft']['instance']) for p in before[r]['players'] if p['peer'] in (1, client_peer)] for r in roles[:2]}

call('Observer', 'reconnect')
wait(lambda s: s['Observer'].get('state') == 'ClientLobby' and s['Observer']['local'] == observer_peer, 'observer_lobby')
time.sleep(1)
call('Observer', 'suppress', types=[110])
call('Observer', 'join_mission')
wait(lambda s: s['Observer'].get('state') == 'CatchingUp', 'waiting_for_missing_world')
call('Observer', 'cancel_join')
cancelled = wait(lambda s: s['Observer'].get('state') == 'ClientLobby' and not s['Observer']['records']
    and not any('FlightGame' in name or name == 'ArenaGame' for name in s['Observer']['scenes']), 'cancelled')
for r in roles[:2]:
    assert cancelled[r]['state'] == 'InGame'
    assert [(p['peer'], p['life'], p['aircraft']['instance']) for p in cancelled[r]['players'] if p['peer'] in (1, client_peer)] == identities[r]
assert pilot(cancelled['Host'], observer_peer)['life'] == 0
print('PASS cancelling a blocked catch-up leaves both existing aircraft and match unchanged', flush=True)

call('Observer', 'suppress', types=[])
call('Observer', 'join_mission')
joined = wait(lambda s: all(v.get('state') == 'InGame' and all(p['aircraft'] for p in v['players']) for v in s.values()), 'all_three_flying')
assert all(len(s['scenes']) == len(set(s['scenes'])) for s in joined.values())
print('PASS retry enters the same mission with three matching aircraft and no duplicate scenes', flush=True)

call('Host', 'hit', peer=observer_peer, source=1, amount=5)
call('Observer', 'countermeasure', kind='flare')
time.sleep(1)
before = save('before_recovery')
life = pilot(before['Host'], observer_peer)['life']
hp = pilot(before['Host'], observer_peer)['aircraft']['hp']
flares = pilot(before['Host'], observer_peer)['aircraft']['flares']
call('Host', 'allow_mid_join', enabled=False)
call('Observer', 'disconnect')
wait(lambda s: not pilot(s['Host'], observer_peer)['connected'], 'reserved')
call('Host', 'hit', peer=observer_peer, source=1, amount=5)
time.sleep(.5)
reserved = save('damage_during_disconnect')
hp = pilot(reserved['Host'], observer_peer)['aircraft']['hp']
assert hp < pilot(before['Host'], observer_peer)['aircraft']['hp'], 'Reserved aircraft became invulnerable'
call('Observer', 'reconnect')
wait(lambda s: s['Observer'].get('state') == 'ClientLobby' and s['Observer']['local'] == observer_peer, 'recovering_lobby')
time.sleep(1)
call('Observer', 'join_mission')
restored = wait(lambda s: all(v.get('state') == 'InGame' and all(p['aircraft'] for p in v['players']) for v in s.values()), 'restored')
for s in restored.values():
    p = pilot(s, observer_peer)
    assert (p['life'], p['aircraft']['hp'], p['aircraft']['flares']) == (life, hp, flares)
print('PASS returning third player keeps identity, damage and ammunition with joining disabled', flush=True)
call('Host', 'replay')
wait(lambda s: all(v.get('state') in ('HostingLobby', 'ClientLobby') and not v['records'] for v in s.values()), 'replay_lobby')
call('Host', 'start')
assert call('Host', 'status')['state'] == 'HostingLobby', 'Replay skipped readiness checks'

# A fresh team round also proves that a new ScoreTracker gets historical team totals.
call('Host', 'selection', mode=1)
for role, team in (('Host', 1), ('Client', 2), ('Observer', 1)):
    call(role, 'team', team=team)
    call(role, 'ready')
call('Host', 'start')
wait(lambda s: all(v.get('state') == 'InGame' and all(p['aircraft'] for p in v['players']) for v in s.values()), 'team_round')
call('Host', 'hit', peer=client_peer, source=1, amount=100000)
wait(lambda s: pilot(s['Host'], 1)['kills'] >= 1 and pilot(s['Host'], client_peer)['deaths'] >= 1, 'team_kill')
time.sleep(1)
team_before = call('Host', 'scores')
assert team_before['teams'][0] >= 1
call('Observer', 'disconnect')
wait(lambda s: not pilot(s['Host'], observer_peer)['connected'], 'team_reserved')
call('Observer', 'reconnect')
wait(lambda s: s['Observer'].get('state') == 'ClientLobby' and s['Observer']['local'] == observer_peer, 'team_rejoin_lobby')
time.sleep(1)
call('Observer', 'join_mission')
wait(lambda s: s['Host'].get('state') == 'InGame' and s['Observer'].get('state') == 'InGame', 'team_rejoined')
team_after = {r: call(r, 'scores') for r in ('Host', 'Observer')}
assert team_after['Host']['teams'] == team_after['Observer']['teams'] == team_before['teams']
assert sorted(team_after['Host']['players'], key=lambda p: p['PeerId']) == sorted(team_after['Observer']['players'], key=lambda p: p['PeerId'])
evidence['team_scores'] = team_after
save('team_scores_restored')
print('PASS personal and historical team scores restored exactly after reconnect', flush=True)
call('Host', 'return')
wait(lambda s: all(v.get('state') in ('HostingLobby', 'ClientLobby') and not v['records'] for v in s.values()), 'final_lobby')
