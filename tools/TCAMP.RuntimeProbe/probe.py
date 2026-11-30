"""Main-thread native probe command, with bounded wait and immutable response evidence."""
import json
import sys
import time
import uuid
from pathlib import Path


def command(directory, action, **parameters):
    directory = Path(directory).resolve(strict=True)
    identifier = uuid.uuid4().hex
    payload = dict(parameters, id=identifier, action=action)
    response_path = directory / 'result.json'
    previous_stamp = response_path.stat().st_mtime_ns if response_path.exists() else None
    temporary = directory / 'command.tmp'
    temporary.write_text(json.dumps(payload), encoding='utf-8')
    for attempt in range(20):
        try:
            temporary.replace(directory / 'command.json')
            break
        except PermissionError:
            if attempt == 19:
                raise
            time.sleep(.025)
    deadline = time.monotonic() + 20
    while time.monotonic() < deadline:
        try:
            # Do not repeatedly open the old result on Windows: an open reader can
            # deny the game's atomic replacement of a large new snapshot.
            if response_path.stat().st_mtime_ns == previous_stamp:
                time.sleep(.1)
                continue
            response = json.loads(response_path.read_text(encoding='utf-8-sig'))
            if response['id'] == identifier:
                evidence = directory / f'{time.time_ns()}-{action}-{identifier}.json'
                evidence.write_text(json.dumps(dict(command=payload, response=response), indent=2), encoding='utf-8')
                if not response['ok']:
                    raise RuntimeError(response['error'])
                return response['result']
        except (FileNotFoundError, json.JSONDecodeError, PermissionError):
            pass
        time.sleep(.1)
    raise TimeoutError(f'Native game did not acknowledge {action}: {directory}')


if __name__ == '__main__':
    print(json.dumps(command(sys.argv[1], sys.argv[2], **(json.loads(sys.argv[3]) if len(sys.argv) > 3 else {})), indent=2))
