"""Matched native state scenarios. This uses real Unity objects, with flight motion held still."""
import json
import sys
import time
from pathlib import Path
from probe import command


def run(root):
    root = Path(root).resolve(strict=True)
    roles = ('Host', 'Client')

    def call(role, action, **args):
        return command(root / role, action, **args)

    def until(predicate, timeout=50):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if predicate():
                return
            time.sleep(.5)
        raise AssertionError('Timed out waiting for native condition')

    def ready():
        states = [call(role, 'status') for role in roles]
        return all(s['state'] in ('HostingLobby', 'ClientLobby') and len(s['players']) == 2 for s in states)

    until(ready)
    for role in roles:
        call(role, 'selection', aircraft='AV8B', loadout='Clean')
    for role in roles:
        s = call(role, 'status')
        if not next(p['ready'] for p in s['players'] if p['peer'] == s['local']):
            call(role, 'ready')
    time.sleep(.3)
    call('Host', 'start')

    def flying():
        return all((s := call(role, 'status'))['state'] == 'InGame'
                   and all(p['aircraft'] for p in s['players']) for role in roles)

    until(flying)
    initial = {role: call(role, 'status') for role in roles}
    assert all(s['heldForStateTest'] for s in initial.values()), 'Matched scenario requires held aircraft'
    call('Client', 'countermeasure', kind='flare')
    call('Client', 'countermeasure', kind='chaff')
    time.sleep(1)
    deployed = {role: call(role, 'status') for role in roles}
    call('Host', 'part', index=2)
    time.sleep(.5)
    damaged = {role: call(role, 'status') for role in roles}
    call('Client', 'delete_replica', peer=1)
    time.sleep(5)
    recovered = {role: call(role, 'status') for role in roles}
    result = dict(initial=initial, deployed=deployed, damaged=damaged, recovered=recovered,
                  conditions='Native game; flight Rigidbody constraints held; discrete native FireFlare/FireChaff; native part damage; deliberate replica deletion; loopback UDP')
    (root / 'state-scenarios.json').write_text(json.dumps(result, indent=2), encoding='utf-8')
    for stage in ('initial', 'deployed', 'damaged', 'recovered'):
        for role, state in result[stage].items():
            print(stage, role, 'flares/chaff', state['flares'], state['chaff'], 'aircraft',
                  [(p['peer'], None if p['aircraft'] is None else
                    dict(instance=p['aircraft']['instance'], hp=p['aircraft']['hp'], parts=len(p['aircraft']['parts']),
                         flares=p['aircraft']['flares'], chaff=p['aircraft']['chaff'])) for p in state['players']], flush=True)


if __name__ == '__main__':
    run(sys.argv[1])
