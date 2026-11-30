"""Numerical/workload acceptance; full-log adjudication is a separate final gate."""
import math


def validate_native(native, mode, seconds, workload=None, expected_population=0):
    errors = []
    cadence = None
    def require(ok, message):
        if not ok:
            errors.append(message)
    require(native.get('frozen') is True and native.get('reason') == 'duration', 'Window did not finish its intended duration')
    require(native.get('mode') == mode, 'Observer mode changed')
    require(abs(native.get('measuredSeconds', -1) - seconds) < .001, 'Native window duration differs from requested duration')
    a, b = native.get('boundaryStart'), native.get('boundaryEnd')
    require(bool(a and b), 'Passive scope/cadence endpoints unavailable')
    if a and b:
        require(a.get('session') is not None and a.get('session') == b.get('session')
                and a.get('match') == b.get('match') and a.get('match') not in (None, 0), 'Session or match scope changed')
        require(a.get('state') == b.get('state') == 'InGame', 'Window was not entirely bracketed by flight')
        require(a.get('timeScale') == b.get('timeScale') == 1, 'Simulation scale changed')
        require(a.get('fixedDeltaTime') == b.get('fixedDeltaTime') and a.get('fixedDeltaTime', 0) > 0, 'Fixed-step pacing changed')
        require(a.get('requestedCap') == b.get('requestedCap') == a.get('actualCap') == b.get('actualCap') == 60, 'Requested headless cap changed')
        dt = (b['clockTicks'] - a['clockTicks']) / native['stopwatchFrequency']
        require(a['clockTicks'] <= native['startTicks'] and b['clockTicks'] >= native['endTicks'], 'Passive endpoints do not bracket native window')
        require(dt > 0 and b['frame'] > a['frame'], 'No observed update progress')
        require(b['simulationTime'] > a['simulationTime'] and b['fixedTime'] > a['fixedTime'], 'No observed simulation/fixed progress')
        if dt > 0:
            cadence = dict(endpointSeconds=dt, updateCallbacks=b['frame'] - a['frame'],
                updatesPerSecond=(b['frame'] - a['frame']) / dt,
                simulationAdvance=b['simulationTime'] - a['simulationTime'],
                fixedTimeAdvance=b['fixedTime'] - a['fixedTime'],
                startSkewMs=(native['startTicks'] - a['clockTicks']) / native['stopwatchFrequency'] * 1000,
                endSkewMs=(b['clockTicks'] - native['endTicks']) / native['stopwatchFrequency'] * 1000)
        if workload is not None:
            wa, wb = a.get('workload', {}), b.get('workload', {})
            require(wa.get('running') is True and wb.get('running') is True, 'Generator did not run through the entire native window')
            require(wa.get('generation') == wb.get('generation') and wa.get('generation', 0) > 0, 'Workload generation changed')
            require(wa.get('error') is None and wb.get('error') is None and wb.get('stopReason') is None, 'Workload guard stopped or errored')
            require(wa.get('rate') == wb.get('rate') == workload['rate'], 'Requested generation rate changed')
            require(wa.get('population') == wb.get('population') == expected_population
                    and wa.get('populationNativeAlive') == wb.get('populationNativeAlive') == expected_population, 'Synthetic population differs from intended load')
            require(wa.get('emitted') == wa.get('observedPublished') and wb.get('emitted') == wb.get('observedPublished'), 'Successful native births/publication do not reconcile')
            for key in ('safetyRetired', 'lostActivations', 'nativeRejected'):
                require(wa.get(key) == wb.get(key) == 0, 'Workload has ' + key)
            if workload['rate']:
                require(wb.get('emitted', 0) > wa.get('emitted', 0), 'Positive-rate workload produced no native births')
                require(0 < wb.get('effectiveLifetime', 0) <= wb.get('originalLifetime', 0), 'Projectile lifetime exceeds native lifetime')
    if mode == 'full':
        low = native.get('lowRate', {})
        require(low.get('enabled') is True and low.get('nativeCounts') is True and low.get('stored', 0) > 0, 'Full observer has no native census')
        require(low.get('stored') == low.get('observed') == len(low.get('samples', [])), 'Low-rate collection counts do not reconcile')
        require(low.get('errors') == 0 and low.get('overflow') == 0, 'Full observer errored or overflowed')
        require(native.get('nativeDeltas', {}).get('valid') is True, 'Native counters reset or scope changed')
        require(all(not s.get('Error') and not s.get('WorldChanged') and not s.get('QueueChanged')
                    and s.get('SimulationRate') == 1 and s.get('RequestedCap') == s.get('ActualTargetCap') == 60
                    and s.get('FixedDeltaTime') == (a or {}).get('fixedDeltaTime')
                    for s in low.get('samples', [])), 'Sampled scope/pacing/observer error')
        udp = native.get('udp', {})
        require(udp.get('enabled') and udp.get('transportBound') and udp.get('queueBound'), 'UDP counter scope unbound')
        require(udp.get('foreignSocketSends') == 0 and udp.get('ingressExceptions') == 0, 'UDP observer scope/exception fault')
        require(udp.get('receivedDatagrams') == sum(udp.get(k, -999999) for k in ('ingressAccepted', 'ingressRejected', 'ingressPendingAtFreeze', 'ingressExceptions')), 'Ingress accounting does not reconcile')
        require(all(v.get('escapedExceptions') == 0 for v in native.get('timings', {}).values()), 'Method timing has escaped exception')
        timings = native.get('timings', {})
        require(all(not v.get('enabled') or v.get('available') for v in timings.values()), 'Enabled method timer has no native method')
        require(all(timings.get(k, {}).get('available') and timings[k].get('enabled')
                    for k in ('Update', 'UpdateNativeViews', 'ApplyAndVerify', 'TryApply')), 'Requested native method timing unavailable or disabled')
        require(native.get('methodOtherThreadCalls') == 0, 'Method timer omitted calls on another thread')
    if mode in ('full', 'interval'):
        frames = native.get('frameIntervalMs', {})
        require(frames.get('observed', 0) > 0 and frames.get('overflow', -1) == 0, 'Frame intervals absent or overflowed')
        if 'stored' in frames:
            require(frames['stored'] == frames['observed'] and frames.get('coverage') == 1, 'Frame interval sample coverage is incomplete')
        if 'updateTicks' in native:
            require(frames.get('observed') == native['updateTicks'] - 1, 'Update and frame interval counts disagree')
    elif mode == 'off':
        require(not native.get('udp', {}).get('enabled') and not native.get('lowRate', {}).get('enabled'), 'Off control still has full observers')
        require(all(not v.get('enabled') for v in native.get('timings', {}).values()), 'Off control still has method timers')
    timing_coverage = {name: ('unavailable' if not value.get('enabled') else
                     'coverage-limited' if value.get('boundaryCrossings', 0) else 'complete-recorded-calls')
                     for name, value in native.get('timings', {}).items()}
    count_coverage = ('unavailable' if mode != 'full' else 'coverage-limited'
                      if native.get('lowRate', {}).get('missedPeriods', 0) else 'complete-scheduled-samples')
    return dict(numericallyValid=not errors, errors=errors, achievedCadence=cadence, methodTimingCoverage=timing_coverage, countSamplingCoverage=count_coverage,
                logAdjudication='pending', boundary='Slow cadence and skipped emission slots are measured outcomes, never silently excluded. Clean performance classification additionally requires full logs and actual workload census.')
