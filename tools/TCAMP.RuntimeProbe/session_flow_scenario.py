"""Native late entry and returning-player recovery, using the isolated launcher only."""
import json
import sys
import time
from pathlib import Path
from probe import command

root = Path(sys.argv[1]).resolve(strict=True)
evidence = {}


def call(role, action, **args):
    return command(root / role, action, **args)


def wait(predicate, message, seconds=60):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        states = {r: call(r, 'status') for r in ('Host', 'Client')}
        if predicate(states):
            return states
        time.sleep(.25)
    save('failed_' + message, states)
    raise AssertionError(message)


def save(stage, states=None):
    states = states or {r: call(r, 'status') for r in ('Host', 'Client')}
    evidence[stage] = states
    (root / 'session-flow.json').write_text(json.dumps(evidence, indent=2), encoding='utf-8')
    return states


def pilot(state, peer):
    return next(p for p in state['players'] if p['peer'] == peer)


states = wait(lambda s: all(v.get('state') in ('HostingLobby', 'ClientLobby') and len(v['players']) == 2 for v in s.values()), 'initial_lobby')
for role, state in states.items():
    assert state['batchMode'] and state['graphics'] == 'Null' and state['audio']['output'] == 'NOSOUND'
    assert all(p['verified'] for p in call(role, 'mod_sync_status')['players'])
    call(role, 'selection', aircraft='AV8B', loadout='Air Superiority')
call('Host', 'selection', spawn=0)
call('Host', 'allow_mid_join', enabled=False)
call('Client', 'disconnect')
wait(lambda s: s['Client'].get('state') is None and not pilot(s['Host'], 2)['connected'], 'client_disconnected')
call('Host', 'start')
states = wait(lambda s: s['Host'].get('state') == 'InGame', 'host_solo_flight')
host_life = pilot(states['Host'], 1)['life']
call('Host', 'part', index=2)
call('Client', 'reconnect')
wait(lambda s: s['Client'].get('state') == 'ClientLobby' and s['Client']['local'] == 2, 'reconnect_to_lobby')
call('Client', 'join_mission')
time.sleep(.5)
states = save('toggle_off_blocks_new_pilot')
assert states['Client']['state'] == 'ClientLobby'
assert pilot(states['Host'], 2)['life'] == 0
call('Host', 'allow_mid_join', enabled=True)
time.sleep(.5)
call('Client', 'join_mission')
states = wait(lambda s: all(v.get('state') == 'InGame' for v in s.values()) and
              all(p['aircraft'] for v in s.values() for p in v['players']), 'late_join_flight')
save('late_join_flight', states)
assert pilot(states['Host'], 1)['life'] == host_life
assert pilot(states['Client'], 1)['aircraft']['hp'] == pilot(states['Host'], 1)['aircraft']['hp']
assert len(pilot(states['Client'], 1)['aircraft']['parts']) == len(pilot(states['Host'], 1)['aircraft']['parts'])
print('PASS native late entry while host stays in flight; damaged host aircraft reproduced', flush=True)

call('Client', 'countermeasure', kind='flare')
call('Host', 'hit', peer=2, source=1, amount=5)
time.sleep(1)
before = save('before_reconnect')
life = pilot(before['Host'], 2)['life']
hp = pilot(before['Host'], 2)['aircraft']['hp']
flares = pilot(before['Host'], 2)['aircraft']['flares']
call('Host', 'allow_mid_join', enabled=False)
call('Client', 'disconnect')
wait(lambda s: s['Client'].get('state') is None and not pilot(s['Host'], 2)['connected'], 'reserved_player')
reserved = save('reserved_player')
assert pilot(reserved['Host'], 2)['aircraft'] is not None
call('Client', 'reconnect')
wait(lambda s: s['Client'].get('state') == 'ClientLobby' and s['Client']['local'] == 2, 'returning_lobby')
time.sleep(1)
call('Client', 'join_mission')
states = wait(lambda s: all(v.get('state') == 'InGame' for v in s.values()) and
              all(p['aircraft'] for v in s.values() for p in v['players']), 'returning_flight')
save('returning_flight', states)
for state in states.values():
    p = pilot(state, 2)
    assert p['life'] == life, p
    assert p['aircraft']['hp'] == hp, (hp, p)
    assert p['aircraft']['flares'] == flares, (flares, p)
assert pilot(states['Host'], 1)['life'] == host_life
print('PASS reconnect with joining disabled; identity, aircraft life, damage and ammunition preserved', flush=True)

call('Host', 'return')
states = wait(lambda s: all(v.get('state') in ('HostingLobby', 'ClientLobby') and not v['records']
              and not any('FlightGame' in scene or scene in ('G2Arena', 'ArenaGame') for scene in v['scenes']) for v in s.values()), 'returned_together')
save('returned_together', states)
assert all(p['selected'] == 'AV8B' for v in states.values() for p in v['players'])
print('PASS group returned to lobby together with selections retained and flight state cleared', flush=True)
