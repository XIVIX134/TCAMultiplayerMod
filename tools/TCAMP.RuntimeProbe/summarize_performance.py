"""Read retained, restored benchmark evidence; never mutates native receipts."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import statistics

DIAGNOSTIC = re.compile(r'Exception|\[Error\s*:|\[Fatal\s*:|\[Warn(?:ing)?\s*:|^\s*(?:ERROR|WARNING|FATAL):|Look rotation viewing vector is zero|ScreenPointToRay|Screen position out of view|can only be called on an active agent|assertion failed|Debug:Log(?:Error|Warning|Assertion)|Can.t add component.*Rigidbody|already.*Rigidbody|Could not set Discord activity|TransactionAborted|SteamApi_Init returned false', re.I)
SETUP_WARNING = 'AccessTools.Method: Could not find method for type TCAMultiplayer.Sync.NativeWorldReplication and name NativeMatches and parameters'


def distribution(values):
    return dict(min=min(values), mean=statistics.mean(values), max=max(values)) if values else None


def review_logs(root, row):
    result = {}
    for role, logs in row['logsBefore'].items():
        result[role] = {}
        for kind, begin in logs.items():
            path = root / role / ('unity.log' if kind == 'unity' else 'bepinex.log')
            end = row['logsAfter'][role][kind]['bytes']
            raw = path.read_bytes()
            if end > len(raw) or begin['bytes'] > end:
                raise ValueError('Log coverage missing: ' + str(path))
            candidates = [(i + 1, line) for i, line in enumerate(raw[begin['bytes']:end].decode('utf-8-sig', errors='replace').splitlines()) if DIAGNOSTIC.search(line)]
            setup = [x for x in candidates if SETUP_WARNING in x[1]]
            unexpected = [x for x in candidates if SETUP_WARNING not in x[1]]
            result[role][kind] = dict(path=str(path), start=begin['bytes'], end=end, candidateCount=len(candidates), candidates=candidates,
                                     knownConfigureWarningCount=len(setup), unexpectedCandidates=unexpected,
                                     scope='Conservative phase byte span includes configure/commands outside exact native window. Not filtered automatically.')
    return result


def summarize(root):
    root = Path(root)
    if not (root / 'restored.txt').exists():
        raise ValueError('Analyze only restored runs: ' + str(root))
    raw = json.loads((root / 'performance.json').read_text())
    rows = []
    for window in raw['windows']:
        if not window.get('collectionComplete'):
            continue
        logs = review_logs(root, window)
        for role, external in window['external']['roles'].items():
            native = window['native'][role]
            samples = native['lowRate']['samples']
            seconds = native['measuredSeconds']
            counters = native['udp']
            timings = {name: dict(msPerSecond=v['timingMs']['totalMs'] / seconds,
                                  calls=v['timingMs']['count'], coverage=window['validity'][role]['methodTimingCoverage'][name])
                       for name, v in native['timings'].items() if v['enabled']}
            valid = window['validity'][role]
            entry = dict(run=root.name, label=window['label'], role=role, mode=window['mode'], seconds=seconds,
                numericallyValid=valid['numericallyValid'], faults=window['faultDeltas'][role], logs=logs[role],
                noPhaseDiagnosticCandidates=not window['faultDeltas'][role] and not any(v['candidateCount'] for v in logs[role].values()),
                cpuCoreEquivalents=external['coreEquivalents'], totalCpuPercent=external['totalCpuPercent'],
                cpuCoreBounds=external['coreEquivalentsConservativeBounds'],
                workingSetMiB=external['workingSetBytesDistribution']['p50'] / 1048576,
                privateMiB=external['privateBytesDistribution']['p50'] / 1048576,
                privateChangeMiB=external['privateBytesChangeSampled'] / 1048576,
                clockUncertaintySeconds=external['clockMapping']['uncertaintySeconds'], cadence=valid['achievedCadence'],
                frameIntervals=native['frameIntervalMs'], sampledCounts={k: distribution([s[k] for s in samples])
                    for k in ('Aircraft','ActiveBullets','GameObjects','WorldRecords','Views','PendingViews','PendingSendOrder')},
                managedMiB=distribution([s['ManagedBytes'] / 1048576 for s in samples]),
                nativeDeltas=native['nativeDeltas'], timings=timings, observerSelf=native['observerSelf'],
                udp=dict(enabled=counters['enabled'], txBytesPerSecond=counters['sentPayloadBytes'] / seconds if counters['enabled'] else None,
                    rxOfferedBytesPerSecond=counters['receivedPayloadBytes'] / seconds if counters['enabled'] else None,
                    txDatagramsPerSecond=counters['sentDatagrams'] / seconds if counters['enabled'] else None,
                    rxOfferedDatagramsPerSecond=counters['receivedDatagrams'] / seconds if counters['enabled'] else None),
                workload=window['workload'], boundaryStart=native['boundaryStart'], boundaryEnd=native['boundaryEnd'])
            setup_count = sum(v['knownConfigureWarningCount'] for v in logs[role].values())
            unexpected = [x for v in logs[role].values() for x in v['unexpectedCandidates']]
            expected_missing_method = native['timings']['NativeMatches']['available'] is False
            entry['phaseAdjudication'] = dict(noUnexpectedCandidates=not unexpected and not window['faultDeltas'][role],
                expectedSetupWarning=setup_count == 1 and expected_missing_method,
                warningProof='Frozen ConfigurePerformance calls AccessTools.Method for NativeMatches exactly once before it returns. This method is absent in pinned85EE and reported unavailable. Driver completes configure before calibrating/arming; actual measurement starts after arm delay. This known configure warning remains in raw logs and is outside the measurement window.',
                scope='No blanket clean-log claim; all unexpected candidates require inspection. The byte span conservatively includes setup/tail, and raw full-log gates remain separate.')
            if samples:
                first, last = native['lowRate']['before'], native['lowRate']['after']
                entry['managedChangeMiB'] = (last['ManagedBytes'] - first['ManagedBytes']) / 1048576
                entry['gcGenerationDeltas'] = [last['Gc' + str(i)] - first['Gc' + str(i)] for i in range(3)]
            rows.append(entry)
    full_logs = {}
    for role in raw['roles']:
        full_logs[role] = {}
        for name in ('unity.log', 'bepinex.log'):
            path = root / role / name
            contents = path.read_bytes()
            candidates = [(i + 1, line) for i, line in enumerate(contents.decode('utf-8-sig',errors='replace').splitlines()) if DIAGNOSTIC.search(line)]
            full_logs[role][name] = dict(path=str(path), sha256=hashlib.sha256(contents).hexdigest().upper(), bytes=len(contents),
                                       rawGate='FAIL' if candidates else 'PASS', diagnosticCandidates=candidates)
    return dict(root=str(root), exactProductionSha256=raw['exactProductionSha256'], complete=raw.get('complete',False), fullLogs=full_logs,
                failure=raw.get('failure'), rows=rows, restoration=(root/'restored.txt').read_text(encoding='utf-8-sig'))


if __name__ == '__main__':
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('runs', nargs='+')
    p.add_argument('--output', required=True)
    args = p.parse_args()
    results = [summarize(path) for path in args.runs]
    Path(args.output).write_text(json.dumps(results, indent=2), encoding='utf-8')
    print([(r['root'], len(r['rows'])) for r in results])
