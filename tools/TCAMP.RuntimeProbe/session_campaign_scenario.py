"""Late co-op entry must inherit the actual running mission, then advance together."""
import json
import sys
import time
from pathlib import Path
from probe import command

root = Path(sys.argv[1]).resolve(strict=True)
evidence = {}


def call(role, action, **args):
    return command(root / role, action, **args)


def save(stage, states=None):
    states = states or {r: call(r, 'status') for r in ('Host', 'Client')}
    evidence[stage] = states
    (root / 'session-campaign.json').write_text(json.dumps(evidence, indent=2), encoding='utf-8')
    return states


def wait(predicate, stage):
    end = time.monotonic() + 60
    while time.monotonic() < end:
        states = {r: call(r, 'status') for r in ('Host', 'Client')}
        if predicate(states):
            return save(stage, states)
        time.sleep(.4)
    save('failed_' + stage, states)
    raise AssertionError(stage)


def sortie(role):
    buttons = call(role, 'buttons')
    button = next(b for b in buttons if '/SortieButton[' in b['path'] and b['enabled'])
    call(role, 'click', target=button['id'])


wait(lambda s: all(v.get('state') in ('HostingLobby', 'ClientLobby') and len(v['players']) == 2 for v in s.values()), 'initial')
for r in ('Host', 'Client'):
    verify_deadline = time.monotonic() + 45
    while time.monotonic() < verify_deadline:
        verification = call(r, 'mod_sync_status')
        if verification.get('players') and all(p['verified'] for p in verification['players']):
            break
        time.sleep(.25)
    else:
        raise AssertionError(verification)
call('Client', 'disconnect')
wait(lambda s: not next(p['connected'] for p in s['Host']['players'] if p['peer'] == 2), 'client_left')
call('Host', 'start')
wait(lambda s: s['Host'].get('state') == 'Spawning', 'host_briefing')
sortie('Host')
states = wait(lambda s: s['Host'].get('state') == 'InGame' and s['Host']['campaign'], 'host_campaign')
host_life = next(p['life'] for p in states['Host']['players'] if p['peer'] == 1)
entity = next(c['id'] for c in states['Host']['campaign'] if c['archetype'] == 'M113' and c['instance'])
call('Host', 'campaign_hit', entity=entity, amount=10000)
time.sleep(2)
save('before_entry')
call('Client', 'reconnect')
wait(lambda s: s['Client'].get('state') == 'ClientLobby' and s['Client']['local'] == 2, 'returning_lobby')
time.sleep(1)
call('Client', 'join_mission')
states = wait(lambda s: s['Client'].get('state') == 'Spawning', 'client_current_briefing')
runtime = {r: call(r, 'campaign_runtime') for r in ('Host', 'Client')}
evidence['runtime_after_entry'] = runtime
save('after_entry', states)
for key in ('TicketsBlue', 'TicketsRed', 'PilotsAvailable', 'IsMissionComplete', 'Objectives', 'StrategicTargets'):
    assert runtime['Host'][key] == runtime['Client'][key], (key, runtime)
assert {o['ObjectiveName'] for o in runtime['Client']['Objectives']} == {'DestroyArmorColumn', 'ProtectStaging', 'NoBlueLosses'}
assert not any(c['id'] == entity and c['instance'] and any(d['hp'] > 0 for d in c['damage'] or []) for c in states['Client']['campaign'])
assert next(p['life'] for p in states['Host']['players'] if p['peer'] == 1) == host_life
sortie('Client')
wait(lambda s: all(v.get('state') == 'InGame' for v in s.values()), 'both_flying')
print('PASS late campaign entry inherits objectives, pilot pool, tickets and destroyed vehicles', flush=True)

old_mission = states['Host']['mission']
missions = call('Host', 'campaign_missions')
index = next(i for i, m in enumerate(missions) if m['CampaignMissionName'] == old_mission)
if index + 1 >= len(missions) or missions[index + 1]['CampaignName'] != missions[index]['CampaignName']:
    call('Host', 'next_mission')
    last = save('last_mission_guard')
    assert last['Host']['state'] == 'InGame' and last['Host']['mission'] == old_mission
    assert index > 0 and missions[index - 1]['CampaignName'] == missions[index]['CampaignName']
    call('Host', 'return')
    wait(lambda s: all(v.get('state') in ('HostingLobby', 'ClientLobby') for v in s.values()), 'choose_earlier_lobby')
    previous = missions[index - 1]
    call('Host', 'mission_select', arena=previous['ArenaMissionName'])
    wait(lambda s: all(v.get('mission') == previous['CampaignMissionName'] for v in s.values()), 'earlier_selected')
    old_mission = previous['CampaignMissionName']
call('Host', 'next_mission')
states = wait(lambda s: all(v.get('state') in ('HostingLobby', 'ClientLobby') and not v['records']
              and not any(scene in ('G2Arena', 'ArenaGame') or 'FlightGame' in scene for scene in v['scenes']) for v in s.values())
              and s['Host']['mission'] == s['Client']['mission'] != old_mission, 'next_mission_selected')
assert not next(p['ready'] for p in states['Host']['players'] if p['peer'] == 2)
for r in ('Host', 'Client'):
    call(r, 'ready')
call('Host', 'start')
wait(lambda s: all(v.get('state') == 'Spawning' for v in s.values()), 'next_briefing')
for r in ('Host', 'Client'):
    sortie(r)
wait(lambda s: all(v.get('state') == 'InGame' for v in s.values()), 'next_flight')
print('PASS host selects next campaign mission, group stays connected, fresh readiness and clean loading', flush=True)
call('Host', 'replay')
wait(lambda s: all(v.get('state') in ('HostingLobby', 'ClientLobby') and not v['records'] for v in s.values()), 'replay_lobby')
