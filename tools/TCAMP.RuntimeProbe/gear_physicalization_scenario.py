"""F-15 gear regression; needs the parent's explicit gear_destroy probe observer.

Does not launch/build/install anything. Run against parent-owned isolated copies.
"""
import argparse
import json
import time
from pathlib import Path

from probe import command


def run(args):
    root = Path(args.directory).resolve(strict=True)
    roles = tuple(role for role in ('Host', 'Client', 'Observer') if (root / role).is_dir())
    assert 'Host' in roles and len(roles) >= 2, 'Use at least two owned isolated peers'
    path = root / 'gear-physicalization.json'
    evidence = {'expected_duplicate': args.expected_duplicate,
                'boundary': 'Native F-15 gear damage and production world sync; observer only; no damage/score replacements'}

    def save(stage, value):
        evidence[stage] = value
        path.write_text(json.dumps(evidence, indent=2), encoding='utf-8')
        return value

    def call(role, action, **kw):
        return command(root / role, action, **kw)

    def states():
        current = {r: call(r, 'status') for r in roles}
        for role, state in current.items():
            assert state['batchMode'] and state['graphics'] == 'Null', (role, 'Headless isolation absent')
            assert state['audio'] == {'disabled': True, 'output': 'NOSOUND', 'result': 'OK'}, (role, state['audio'])
            assert state['heldForStateTest'], (role, 'Launch with -HoldAircraft')
            for assembly in ('Assembly-CSharp-firstpass', 'Rewired_Core', 'UnityEngine.InputLegacyModule',
                             'UnityEngine.CoreModule', 'Assembly-CSharp'):
                assert (root / role / f'isolation-{assembly}.txt').is_file(), (role, assembly)
        return current

    def until(stage, predicate, timeout=55):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            current = states()
            if predicate(current):
                return save(stage, current)
            time.sleep(.25)
        save('failed_' + stage, current)
        raise AssertionError(stage + ' did not converge')

    if args.start:
        until('lobby', lambda ss: all(s['state'] in ('HostingLobby', 'ClientLobby')
                                    and len(s['players']) == len(roles) for s in ss.values()))
        for role in roles:
            inventory = call(role, 'mod_sync_status')
            assert inventory.get('players') and all(p['verified'] for p in inventory['players']), (role, inventory)
            assert args.aircraft in call(role, 'aircraft_catalog'), (role, 'F-15A content is not loaded')
            assert args.loadout in call(role, 'catalog', aircraft=args.aircraft), (role, 'Requested F-15A loadout absent')
            call(role, 'selection', aircraft=args.aircraft, loadout=args.loadout)
        for role, state in states().items():
            if not next(p['ready'] for p in state['players'] if p['peer'] == state['local']):
                call(role, 'ready')
        until('ready', lambda ss: all(p['ready'] for p in ss['Host']['players']))
        call('Host', 'start')

    before = until('before', lambda ss: all(s['state'] == 'InGame' and all(p['aircraft'] for p in s['players'])
                                          for s in ss.values()))
    peer = args.peer or before['Host']['local']

    def player(state):
        return next(p for p in state['players'] if p['peer'] == peer)

    def part_name(part):
        return part['path'].split('/')[-1].split('[', 1)[0]

    def part_state(aircraft):
        return sorted((part_name(p), p['hp']) for p in aircraft['parts'])

    for state in before.values():
        assert player(state)['aircraft']['type'] == args.aircraft, 'Use the actual F-15A native object'
        assert any(part_name(p) == 'GearBackR' for p in player(state)['aircraft']['parts']), 'GearBackR already gone'
    budgets = {role: (player(s)['life'], player(s)['epoch'], player(s)['aircraft']['gunAmmo'],
                      player(s)['aircraft']['flares'], player(s)['aircraft']['chaff']) for role, s in before.items()}
    scores = {role: call(role, 'scores') for role in roles}
    faults = save('faults_before', {role: call(role, 'runtime_faults') for role in roles})
    # Some native engine diagnostics go straight to Player.log without invoking
    # Application.logMessageReceived. Count their actual per-copy log messages.
    duplicate_message = "Can't add component 'Rigidbody' to GearMainBaseR"
    log_counts_before = {role: (root / role / 'unity.log').read_text(encoding='utf-8-sig', errors='replace').count(duplicate_message)
                         for role in roles}
    time.sleep(.5)  # allow native WingDamage.Start to bind its aircraft and Rigidbody
    result = save('native_gear', call('Host', 'gear_destroy', peer=peer, part='GearBackR', wheel='MainWheelR'))
    assert result['shared'], 'Native wheel collateral does not reference the exact WingModel object'
    assert result['before']['bodies'] == [] and result['before']['cleanup'] == [], 'Dirty gear precondition'
    assert len(result['events']) == 2, 'Expected wing physicalization then the wheel collateral call'
    first, second = result['events']
    assert first['effect'] == 'Fire' and second['effect'] == 'None'
    assert first['frame'] == second['frame'], 'Native callback sequence crossed a frame'
    assert result['partDestroyed'] and result['partHp'] <= 0
    assert not result['wheelEnabled'] and not result['wheelStillRegistered'], 'Native wheel destruction was bypassed'
    assert len(result['after']['bodies']) == 1, 'Native debris has no unique Rigidbody'

    if args.expected_duplicate == 0:
        assert first['result'] != 0 and first['result'] == second['result']
        # Collateral doors may detach between these calls. Compare the model's
        # own physics/cleanup, not the resulting descendant tree.
        for key in ('id', 'layer', 'detached', 'bodies', 'cleanup', 'rootColliders', 'velocity',
                    'angularVelocity', 'mass', 'drag', 'kinematic', 'constraints'):
            assert first['state'][key] == second['state'][key], ('Completed native debris changed', key)
        state = first['state']
        assert len(state['cleanup']) == 1 and len(result['after']['cleanup']) == 1
        assert state['detached'] and state['layer'] == state['debrisLayer']
        assert state['cleanup'][0]['trail'] != 0 and state['cleanup'][0]['ttl'] > 0
        assert state['colliders'] and not state['kinematic']
        assert abs(state['mass'] - first['parentMass'] * .1) < .1
        assert abs(state['drag'] - first['requestedDrag']) < .0001
        delta_speed = sum((x - y) ** 2 for x, y in zip(state['velocity'], first['parentVelocity'])) ** .5
        angular_speed = sum(x * x for x in state['angularVelocity']) ** .5
        assert delta_speed <= first['maxSpeed'] + .01 and angular_speed <= first['maxAngularSpeed'] + .01
    else:
        assert len(result['after']['cleanup']) == 2, 'Baseline did not repeat native cleanup initialization'

    def converged(ss):
        host_aircraft = player(ss['Host'])['aircraft']
        if not host_aircraft:
            return False
        expected = (host_aircraft['hp'], part_state(host_aircraft))
        return all(player(s)['aircraft'] and (player(s)['aircraft']['hp'],
                   part_state(player(s)['aircraft'])) == expected for s in ss.values())

    time.sleep(.5)
    after = until('converged', converged)
    for role, state in after.items():
        p = player(state)
        assert not any(part_name(part) == 'GearBackR' for part in p['aircraft']['parts'])
        assert (p['life'], p['epoch'], p['aircraft']['gunAmmo'], p['aircraft']['flares'], p['aircraft']['chaff']) == budgets[role]
        # Inspected F-15A data sets GearBackR.ContributesDamage=false. This
        # nonfatal part loss must preserve primary HP while destroying the part.
        assert p['aircraft']['hp'] == player(before[role])['aircraft']['hp'], 'Noncontributing gear loss changed primary HP'
    assert {role: call(role, 'scores') for role in roles} == scores, 'Nonfatal gear damage changed scores'
    after_faults = save('faults_after', {role: call(role, 'runtime_faults') for role in roles})
    delta = {role: {k: n - faults[role].get(k, 0) for k, n in after_faults[role].items()
                    if n > faults[role].get(k, 0)} for role in roles}
    save('new_faults', delta)
    for role, added in delta.items():
        matching = (root / role / 'unity.log').read_text(encoding='utf-8-sig', errors='replace').count(duplicate_message) - log_counts_before[role]
        save(role + '_native_log_duplicate_count', matching)
        # The remote aircraft uses the same native wing/wheel path on both builds.
        assert matching == args.expected_duplicate, (role, added)
        assert not any('Exception:' in k for k in added), (role, added)
    save('passed', True)
    print(json.dumps({'passed': True, 'expected_duplicates_per_peer': args.expected_duplicate, 'evidence': str(path)}))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory')
    parser.add_argument('--start', action='store_true', help='Start from a verified lobby with F-15A content loaded')
    parser.add_argument('--aircraft', default='F-15A')
    parser.add_argument('--loadout', default='Clean')
    parser.add_argument('--peer', type=int, help='Victim peer; defaults to host local aircraft')
    parser.add_argument('--expected-duplicate', type=int, choices=(0, 1), default=0)
    run(parser.parse_args())
