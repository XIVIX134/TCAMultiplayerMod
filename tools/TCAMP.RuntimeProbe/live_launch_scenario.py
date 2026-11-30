"""Validate launcher transport selection or native menu recovery after a bind failure."""
import argparse
import json
import time
from pathlib import Path
from probe import command

parser = argparse.ArgumentParser()
parser.add_argument('directory', type=Path)
parser.add_argument('--expect-bind-failure', action='store_true')
options = parser.parse_args()
root = options.directory.resolve(strict=True)
roles = ('Host',) if options.expect_bind_failure else ('Host', 'Client')
deadline = time.monotonic() + 90
result = {}
while time.monotonic() < deadline:
    if not all((root / role / 'ready.json').exists() for role in roles):
        time.sleep(.3)
        continue
    states = {r: command(root / r, 'status') for r in roles}
    network = {r: command(root / r, 'network_status') for r in roles}
    result = {'states': states, 'network': network}
    if options.expect_bind_failure:
        processes = json.loads((root / 'processes.json').read_text(encoding='utf-8-sig'))
        if isinstance(processes, dict):
            processes = [processes]
        log = (Path(processes[0]['Directory']) / 'BepInEx/LogOutput.log').read_text(encoding='utf-8-sig', errors='replace')
        if '[LIVE-TEST] Autostart failed:' not in log:
            time.sleep(.3)
            continue
        result['buttons'] = command(root / 'Host', 'buttons')
        assert any('multiplayer' in b['text'].lower() and b['enabled'] for b in result['buttons']), result['buttons']
        assert network['Host']['transport'] == 'DirectUdpTransport'
        break
    elif (states['Host'].get('state') == 'HostingLobby' and states['Client'].get('state') == 'ClientLobby'
          and all(len(s.get('players', [])) == 2 for s in states.values())):
        result['mods'] = {r: command(root / r, 'mod_sync_status') for r in roles}
        if not all(m.get('players') and all(p['verified'] for p in m['players']) for m in result['mods'].values()):
            time.sleep(.3)
            continue
        assert all(n['transport'] == 'DirectUdpTransport' and n['connected'] for n in network.values())
        break
    time.sleep(.3)
else:
    (root / 'live-launch-failure.json').write_text(json.dumps(result, indent=2), encoding='utf-8')
    raise AssertionError('Launcher did not reach its expected native state')

for role in roles:
    ready = json.loads((root / role / 'ready.json').read_text(encoding='utf-8-sig'))
    assert ready['batchMode'] and ready['graphics'] == 'Null' and ready['silent']
(root / 'live-launch.json').write_text(json.dumps(result, indent=2), encoding='utf-8')
print('PASS native menu restored after bind failure' if options.expect_bind_failure else
      'PASS native Direct IP launch overrides saved Steam preference; both peers verified normal mods', flush=True)
