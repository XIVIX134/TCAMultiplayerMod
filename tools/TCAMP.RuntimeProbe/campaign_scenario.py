import json
import sys
import time
from pathlib import Path
from probe import command

root = Path(sys.argv[1]).resolve(strict=True)
roles = ('Host', 'Client', 'Observer')
evidence = {}

if '--start' in sys.argv:
    deadline = time.monotonic() + 60
    while time.monotonic() < deadline:
        states = {r: command(root / r, 'status') for r in roles}
        if all(s['state'] in ('HostingLobby', 'ClientLobby') and len(s['players']) == 3 for s in states.values()):
            break
        time.sleep(.5)
    else:
        raise AssertionError('Campaign lobby did not connect')
    for role in roles:
        command(root / role, 'ready')
    command(root / 'Host', 'start')
    for role in roles:
        deadline = time.monotonic() + 60
        while time.monotonic() < deadline:
            buttons = command(root / role, 'buttons')
            button = next((b for b in buttons if '/SortieButton[' in b['path'] and b['enabled']), None)
            if button:
                command(root / role, 'click', target=button['id'])
                break
            time.sleep(.5)
        else:
            raise AssertionError('Native campaign sortie button unavailable')
    time.sleep(3)


def snapshot(stage):
    states = {r: command(root / r, 'status') for r in roles}
    runtime = {r: command(root / r, 'campaign_runtime') for r in roles}
    evidence[stage] = dict(states=states, runtime=runtime)
    (root / 'campaign-recovery.json').write_text(json.dumps(evidence, indent=2), encoding='utf-8')
    return states, runtime


states, runtime = snapshot('before')
expected_objectives = {'DestroyArmorColumn', 'ProtectStaging', 'NoBlueLosses'}
for value in runtime.values():
    assert {o['ObjectiveName'] for o in value['Objectives']} == expected_objectives, value
entity = next(c['id'] for c in states['Host']['campaign'] if c['archetype'] == 'M113' and c['instance'])
command(root / 'Host', 'campaign_hit', entity=entity, amount=5)
time.sleep(1)
states, runtime = snapshot('damaged')
for s in states.values():
    c = next(c for c in s['campaign'] if c['id'] == entity)
    assert c['damage'][0]['hp'] == 95, c
before = next(c['instance'] for c in states['Observer']['campaign'] if c['id'] == entity)
command(root / 'Observer', 'delete_campaign_replica', entity=entity)
time.sleep(2)
states, runtime = snapshot('repaired')
c = next(c for c in states['Observer']['campaign'] if c['id'] == entity)
assert c['instance'] != before and c['damage'][0]['hp'] == 95, c
print('PASS native campaign vehicle repaired with exact HP95', flush=True)
command(root / 'Observer', 'suppress', types=[110])
command(root / 'Host', 'campaign_hit', entity=entity, amount=10000)
time.sleep(1)
snapshot('suppressed_death')
command(root / 'Observer', 'suppress', types=[])
time.sleep(3)
states, runtime = snapshot('attrition_repaired')
for value in runtime.values():
    for key in ('TicketsBlue', 'TicketsRed', 'PilotsAvailable', 'IsMissionComplete', 'CurrentTimeSeconds', 'Objectives', 'StrategicTargets'):
        assert value[key] == runtime['Host'][key], (key, value[key], runtime['Host'][key])
assert runtime['Host']['TicketsBlue'] < evidence['before']['runtime']['Host']['TicketsBlue']
print('PASS native vehicle loss and campaign attrition/time/strategic state agree after missed updates', flush=True)
command(root / 'Client', 'end_sortie')
time.sleep(1)
states, runtime = snapshot('sortie_ended')
for s in states.values():
    player = next(p for p in s['players'] if p['peer'] == 2)
    assert not player['alive'] and player['deaths'] == 0, player
buttons = command(root / 'Client', 'buttons')
button = next(b for b in buttons if '/CloseButton[' in b['path'])
command(root / 'Client', 'click', target=button['id'])
time.sleep(.5)
buttons = command(root / 'Client', 'buttons')
button = next(b for b in buttons if '/SortieButton[' in b['path'] and b['enabled'])
command(root / 'Client', 'click', target=button['id'])
time.sleep(2)
states, runtime = snapshot('new_sortie')
for s in states.values():
    p = next(p for p in s['players'] if p['peer'] == 2)
    assert p['alive'] and p['life'] == 2 and p['deaths'] == 0 and p['aircraft'], p
for value in runtime.values():
    assert value['PilotsAvailable'] == evidence['sortie_ended']['runtime']['Host']['PilotsAvailable']
print('PASS native results screen, end-sortie and new life with no pilot cost on three peers', flush=True)
