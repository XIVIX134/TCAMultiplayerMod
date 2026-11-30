import time
from pathlib import Path
from probe import command


def start_flight(directory, roles=('Host', 'Client'), loadout='Air Superiority', spawn=0):
    root = Path(directory).resolve(strict=True)

    def states():
        return {role: command(root / role, 'status') for role in roles}

    def until(predicate):
        deadline = time.monotonic() + 60
        while time.monotonic() < deadline:
            current = states()
            if predicate(current):
                return current
            time.sleep(.5)
        raise AssertionError('Native flight precondition timed out')

    until(lambda current: all(s['state'] in ('HostingLobby', 'ClientLobby') and len(s['players']) == len(roles) for s in current.values()))
    deadline = time.monotonic() + 60
    while time.monotonic() < deadline:
        inventories = [command(root / role, 'mod_sync_status') for role in roles]
        if all(s.get('players') and all(p['verified'] for p in s['players']) for s in inventories):
            break
        time.sleep(.3)
    else:
        raise AssertionError('Native loaded mod inventories were not verified')
    for role in roles:
        command(root / role, 'selection', aircraft='AV8B', loadout=loadout)
    command(root / 'Host', 'selection', spawn=spawn)
    for role, state in states().items():
        if not next(p['ready'] for p in state['players'] if p['peer'] == state['local']):
            command(root / role, 'ready')
    until(lambda current: all(p['ready'] for p in current['Host']['players']))
    command(root / 'Host', 'start')
    return until(lambda current: all(s['state'] == 'InGame' and all(p['aircraft'] for p in s['players']) for s in current.values()))
