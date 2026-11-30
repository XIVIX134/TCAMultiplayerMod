"""Actual menu Host/Join handlers after default Steam startup without Steam availability."""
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


def save(key, value):
    evidence[key] = value
    (root / 'manual-connection.json').write_text(json.dumps(evidence, indent=2), encoding='utf-8')
    return value


def call(role, action, **parameters):
    return command(root / role, action, **parameters)


deadline = time.monotonic() + 60
while time.monotonic() < deadline:
    initial = {r: call(r, 'connection_setup') for r in roles}
    mods = {r: call(r, 'mod_profile_status') for r in roles}
    if all(v['ready'] for v in initial.values()) and all(v['complete'] for v in mods.values()):
        break
    time.sleep(.3)
else:
    raise AssertionError('Normal startup did not finish')
save('initial', initial)
assert all(not v['steamReady'] and v['transport'] == 'SteamP2PTransport' and v['session'] is None for v in initial.values()), initial
for r in roles:
    status = call(r, 'status')
    assert status['batchMode'] and status['graphics'] == 'Null' and status['audio']['output'] == 'NOSOUND'

if args.expect_failure:
    failures = {}
    for role, mode in (('Host', 'host'), ('Client', 'join')):
        try:
            result = call(role, 'manual_connection', mode=mode)
            raise AssertionError(('Frozen build unexpectedly accepted menu operation', result))
        except RuntimeError as error:
            failures[role] = str(error)
            assert 'SteamClient.get_SteamId' in str(error) and 'ReleaseLobbyOwnership' in str(error)
    save('expected_failures', failures)
    print('REPRODUCED actual Direct IP Host and Join menu failure during unavailable Steam cleanup', flush=True)
else:
    sessions = []
    for cycle in range(2):
        if cycle:
            for role in roles:
                call(role, 'prepare_unstarted_steam')
        save(f'host_{cycle}', call('Host', 'manual_connection', mode='host'))
        save(f'join_{cycle}', call('Client', 'manual_connection', mode='join'))
        deadline = time.monotonic() + 60
        while time.monotonic() < deadline:
            states = {r: call(r, 'status') for r in roles}
            verification = {r: call(r, 'mod_sync_status') for r in roles}
            if all(s['state'] in ('HostingLobby', 'ClientLobby') and len(s['players']) == 2 for s in states.values()) and all(
                v.get('players') and all(p['verified'] for p in v['players']) for v in verification.values()):
                break
            time.sleep(.25)
        else:
            save(f'failed_lobby_{cycle}', states)
            raise AssertionError('Manual menu connection did not reach verified lobby')
        setup = {r: call(r, 'connection_setup') for r in roles}
        assert all(v['transport'] == 'DirectUdpTransport' and not v['steamReady'] for v in setup.values())
        assert states['Host']['session'] == states['Client']['session'] != 0
        assert states['Client']['local'] == 2
        sessions.append(states['Host']['session'])
        save(f'verified_{cycle}', states)
        call('Client', 'disconnect')
        call('Host', 'disconnect')
    assert sessions[0] != sessions[1]
    # Leave an unused Steam transport for actual plugin shutdown to dispose.
    for role in roles:
        call(role, 'prepare_unstarted_steam')
    faults = save('faults', {r: call(r, 'runtime_faults') for r in roles})
    assert not any('NullReferenceException' in key for entries in faults.values() for key in entries), faults
    save('summary', {'passed': True, 'sessions': sessions, 'nativeSteamAvailable': False})
    print('PASS actual menu Host/Join twice without Steam; verified native loaded mods and fresh admitted sessions', flush=True)
