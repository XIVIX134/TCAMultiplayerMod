"""Exercise production cache, profile restart/rejoin, and normal-profile restoration."""
import json
import shutil
import time
from pathlib import Path
from probe import command


def run(directory):
    directory = Path(directory).resolve()
    records = json.loads((directory / 'processes.json').read_text(encoding='utf-8-sig'))
    if isinstance(records, dict):
        records = [records]
    host, client = directory / 'Host', directory / 'Client'

    def isolated(role):
        status = command(role, 'status')
        assert status['batchMode'] and status['graphics'] == 'Null' and status['audio']['output'] == 'NOSOUND'
        return status

    def wait_status(role, action, predicate, seconds=50):
        deadline = time.monotonic() + seconds
        while time.monotonic() < deadline:
            status = command(role, action)
            if predicate(status):
                return status
            time.sleep(.5)
        raise AssertionError(f'{action} did not reach expected state: {status}')

    def restarted(old_pid):
        deadline = time.monotonic() + 50
        while time.monotonic() < deadline:
            try:
                ready = json.loads((client / 'ready.json').read_text(encoding='utf-8-sig'))
                if ready['pid'] != old_pid:
                    assert ready.get('startedUtc'), 'Restart probe must record its process start time'
                    assert ready['batchMode'] and ready['graphics'] == 'Null' and ready['silent']
                    for record in records:
                        if record['Role'] == 'Client':
                            record['Pid'] = ready['pid']
                            record['StartedUtc'] = ready['startedUtc']
                    (directory / 'processes.json').write_text(json.dumps(records, indent=2))
                    return ready['pid']
            except (FileNotFoundError, json.JSONDecodeError, PermissionError):
                pass
            time.sleep(.2)
        raise AssertionError('Profile restart did not produce a new isolated process')

    review = wait_status(client, 'mod_sync_status', lambda s: s.get('canSync') is True)
    isolated(host); isolated(client)
    command(client, 'mod_sync_start')
    cold = wait_status(client, 'mod_sync_status', lambda s: s.get('prepared'))
    host_cold = command(host, 'mod_sync_status')
    assert cold['received'] > 1024 * 1024, cold
    assert not any(p['verified'] for p in cold['players'] if p['id'] != 1), cold
    command(client, 'mod_sync_cancel')
    command(client, 'mod_sync_start')
    warm = wait_status(client, 'mod_sync_status', lambda s: s.get('prepared'))
    host_warm = command(host, 'mod_sync_status')
    assert host_warm['sent'] == host_cold['sent'], (host_cold, host_warm)
    assert warm['received'] == cold['received'], (cold, warm)
    old_pid = next(r['Pid'] for r in records if r['Role'] == 'Client')
    try:
        shutil.copyfile(client / 'unity.log', directory / 'client-before-profile-restart.log')
    except OSError:
        pass
    command(client, 'mod_sync_restart')
    new_pid = restarted(old_pid)
    joined = wait_status(client, 'mod_sync_status', lambda s: s.get('players') and all(p['verified'] for p in s['players']))
    loaded = command(client, 'mod_profile_status')
    isolated(client)
    assert joined['received'] == 0
    assert loaded['complete'] and loaded['error'] is None
    assert [m['name'] for m in loaded['mods'] if m['enabled']] == ['TCAMP isolated Alpha', 'TCAMP isolated Beta']
    command(client, 'mod_profile_normal')
    restarted(new_pid)
    normal = wait_status(client, 'mod_profile_status', lambda s: s['complete'])
    isolated(client)
    assert normal['active'] is None and normal['error'] is None
    assert len(normal['mods']) > 2
    evidence = dict(cold=cold, warm=warm, hostCold=host_cold, hostWarm=host_warm,
                    rejoined=joined, loaded=loaded, normal=normal)
    (directory / 'mod-sync-scenario.json').write_text(json.dumps(evidence, indent=2))
    print(json.dumps(dict(coldBytes=cold['received'], repeatedPreparationBytes=warm['received']-cold['received'],
                         rejoinBytes=joined['received'], lobbyMods=len(loaded['mods']), restoredNormalMods=sum(m['enabled'] and m['loaded'] for m in normal['mods'])), indent=2))


if __name__ == '__main__':
    import sys
    run(sys.argv[1])
