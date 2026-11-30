"""Read-only 1 Hz Windows process sampler; no game commands or process termination."""
import ctypes as c
from ctypes import wintypes as w
import datetime as dt
import json
import math
import os
from pathlib import Path
import time
import threading

K = c.WinDLL('kernel32', use_last_error=True)
P = c.WinDLL('psapi', use_last_error=True)
K.OpenProcess.argtypes = [w.DWORD, w.BOOL, w.DWORD]
K.OpenProcess.restype = w.HANDLE
K.CloseHandle.argtypes = [w.HANDLE]
K.GetProcessTimes.argtypes = [w.HANDLE] + [c.POINTER(w.FILETIME)] * 4
K.QueryFullProcessImageNameW.argtypes = [w.HANDLE, w.DWORD, w.LPWSTR, c.POINTER(w.DWORD)]


class Memory(c.Structure):
    _fields_ = [('cb', w.DWORD), ('faults', w.DWORD)] + [
        (n, c.c_size_t) for n in ('peakWorkingSet', 'workingSet', 'peakPagedPool',
        'pagedPool', 'peakNonPagedPool', 'nonPagedPool', 'pagefile', 'peakPagefile', 'private')]


class GlobalMemory(c.Structure):
    _fields_ = [('length', w.DWORD), ('load', w.DWORD)] + [
        (n, c.c_ulonglong) for n in ('totalPhysical', 'availablePhysical', 'totalPageFile',
        'availablePageFile', 'totalVirtual', 'availableVirtual', 'availableExtendedVirtual')]


P.GetProcessMemoryInfo.argtypes = [w.HANDLE, c.POINTER(Memory), w.DWORD]
K.GlobalMemoryStatusEx.argtypes = [c.POINTER(GlobalMemory)]
K.GetSystemTimes.argtypes = [c.POINTER(w.FILETIME)] * 3


def require(ok):
    if not ok:
        raise c.WinError(c.get_last_error())


def ft(t):
    return (t.dwHighDateTime << 32) | t.dwLowDateTime


def times(handle):
    values = [w.FILETIME() for _ in range(4)]
    require(K.GetProcessTimes(handle, *(c.byref(x) for x in values)))
    return [ft(x) for x in values]


def memory():
    value = GlobalMemory()
    value.length = c.sizeof(value)
    require(K.GlobalMemoryStatusEx(c.byref(value)))
    ts = [w.FILETIME() for _ in range(3)]
    require(K.GetSystemTimes(*(c.byref(x) for x in ts)))
    return dict(availablePhysicalBytes=value.availablePhysical, totalPhysicalBytes=value.totalPhysical,
                memoryLoadPercent=value.load, idle100ns=ft(ts[0]), kernel100ns=ft(ts[1]), user100ns=ft(ts[2]))


class Process:
    def __init__(self, receipt):
        self.receipt = receipt
        self.handle = K.OpenProcess(0x410, False, receipt['Pid'])
        require(self.handle)
        try:
            buf, length = c.create_unicode_buffer(32768), w.DWORD(32768)
            require(K.QueryFullProcessImageNameW(self.handle, 0, buf, c.byref(length)))
            if os.path.normcase(buf.value) != os.path.normcase(receipt['Path']):
                raise RuntimeError('Process path differs from owned receipt')
            self.created = times(self.handle)[0]
            self.start_unix = self.created / 1e7 - 11644473600
            expected = dt.datetime.fromisoformat(receipt['StartedUtc'].replace('Z', '+00:00')).timestamp()
            if abs(self.start_unix - expected) > 1:
                raise RuntimeError('Process start time differs from owned receipt')
        except BaseException:
            self.close()
            raise
        self.previous = None

    def sample(self, now):
        created, exited, kernel, user = times(self.handle)
        if created != self.created or exited:
            raise RuntimeError('Owned process exited or changed')
        m = Memory()
        m.cb = c.sizeof(m)
        require(P.GetProcessMemoryInfo(self.handle, c.byref(m), m.cb))
        cpu = (kernel + user) / 1e7
        result = dict(cpuSeconds=cpu, workingSetBytes=m.workingSet, privateBytes=m.private,
                      peakWorkingSetBytes=m.peakWorkingSet, pageFaultCount=m.faults)
        if self.previous:
            delta = now - self.previous[0]
            result.update(coreEquivalents=(cpu - self.previous[1]) / delta,
                          totalCpuPercent=(cpu - self.previous[1]) / delta / os.cpu_count() * 100)
        self.previous = now, cpu
        return result

    def close(self):
        if self.handle:
            K.CloseHandle(self.handle)
            self.handle = None


def quantile(values, q):
    return sorted(values)[max(0, math.ceil(len(values) * q) - 1)] if values else None


def summarize(samples, roles):
    result = {}
    elapsed = samples[-1]['monotonic'] - samples[0]['monotonic']
    for role in roles:
        rows = [s['roles'][role] for s in samples]
        core = (rows[-1]['cpuSeconds'] - rows[0]['cpuSeconds']) / elapsed
        result[role] = dict(coreEquivalents=core, totalCpuPercent=100 * core / os.cpu_count())
        for key in ('workingSetBytes', 'privateBytes', 'coreEquivalents'):
            vals = [r[key] for r in rows if key in r]
            result[role][key + 'Distribution'] = dict(min=min(vals), p50=quantile(vals, .5),
                                                       p95=quantile(vals, .95), max=max(vals))
        result[role]['privateBytesChange'] = rows[-1]['privateBytes'] - rows[0]['privateBytes']
    s0, s1 = samples[0]['system'], samples[-1]['system']
    total = s1['kernel100ns'] + s1['user100ns'] - s0['kernel100ns'] - s0['user100ns']
    busy = total - (s1['idle100ns'] - s0['idle100ns'])
    return dict(seconds=elapsed, samples=len(samples), logicalProcessors=os.cpu_count(), roles=result,
                systemBusyPercent=100 * busy / total if total else None,
                minAvailablePhysicalBytes=min(s['system']['availablePhysicalBytes'] for s in samples))


def sample_window(receipts, destination, seconds, interval=1, min_available=3 * 1024**3):
    """No internal probe calls during this interval. All processes validated once then held by handle."""
    processes = {r['Role']: Process(r) for r in receipts}
    samples = []
    own_start = time.process_time()
    start = time.perf_counter()
    target = start
    try:
        with Path(destination).open('w', encoding='utf-8') as out:
            while True:
                now = time.perf_counter()
                row = dict(monotonic=now, utc=dt.datetime.now(dt.timezone.utc).isoformat(),
                           roles={role: p.sample(now) for role, p in processes.items()}, system=memory())
                samples.append(row)
                out.write(json.dumps(row) + '\n')
                out.flush()
                if row['system']['availablePhysicalBytes'] < min_available:
                    raise RuntimeError('Memory safety floor reached; stop workload and restore')
                if now - samples[0]['monotonic'] >= seconds:
                    break
                target += interval
                time.sleep(max(0, target - time.perf_counter()))
        summary = summarize(samples, processes)
        summary['samplerCpuSeconds'] = time.process_time() - own_start
        summary['boundary'] = 'GetProcessTimes / wall seconds; total % normalized by logical CPUs. Working sets overlap; private bytes are commit, not unique physical use. No leak inference.'
        return summary
    finally:
        for p in processes.values():
            p.close()


class Recorder:
    """Continuous independent samples spanning native arming and completion."""
    def __init__(self, receipts, destination, interval=1, min_available=3 * 1024**3):
        self.receipts, self.destination = receipts, Path(destination)
        self.interval, self.min_available = interval, min_available
        self.samples, self.error = [], None
        self.stop_event, self.ready = threading.Event(), threading.Event()
        self.thread = threading.Thread(target=self._run, name='TCAMP-performance-sampler', daemon=True)

    def start(self):
        started = False
        try:
            self.thread.start()
            started = True
            if not self.ready.wait(10):
                raise TimeoutError('External sampler did not start')
            self.check()
            return self
        except BaseException:
            self.stop_event.set()
            if started:
                self.thread.join(10)
            raise

    def check(self):
        if self.error:
            raise RuntimeError('External sampler failed: ' + self.error)

    def stop(self):
        self.stop_event.set()
        self.thread.join(10)
        if self.thread.is_alive():
            raise TimeoutError('External sampler did not stop')
        self.check()

    def _run(self):
        processes = {}
        try:
            for receipt in self.receipts:
                processes[receipt['Role']] = Process(receipt)
            own_start, target = time.thread_time(), time.perf_counter()
            with self.destination.open('w', encoding='utf-8') as out:
                while not self.stop_event.is_set():
                    begin = time.perf_counter()
                    values = {}
                    for role, p in processes.items():
                        before = time.perf_counter()
                        value = p.sample(before)
                        after = time.perf_counter()
                        value.update(sampleBefore=before, sampleAfter=after, sampleMidpoint=(before + after) / 2)
                        values[role] = value
                    row = dict(monotonic=begin, utc=dt.datetime.now(dt.timezone.utc).isoformat(), roles=values, system=memory())
                    self.samples.append(row)
                    out.write(json.dumps(row) + '\n'); out.flush()
                    self.ready.set()
                    if row['system']['availablePhysicalBytes'] < self.min_available:
                        raise RuntimeError('3 GiB memory floor reached: ' + str(row['system']['availablePhysicalBytes']))
                    target += self.interval
                    self.stop_event.wait(max(0, target - time.perf_counter()))
            self.cpu_seconds = time.thread_time() - own_start
        except BaseException as error:
            self.error = repr(error)
            self.ready.set()
        finally:
            for p in processes.values():
                p.close()


def clock_mapping(observations):
    """Interval offset intersection, no assumption of common Stopwatch/QPC epoch."""
    if not observations:
        raise ValueError('Missing clock calibration')
    lows, highs = [], []
    frequencies = set()
    for o in observations:
        frequency = o['frequency']
        if not all(math.isfinite(o[k]) for k in ('frequency', 'ticks', 'before', 'after')) or frequency <= 0 or o['after'] < o['before']:
            raise ValueError('Invalid clock bracket')
        frequencies.add(frequency)
        native = o['ticks'] / frequency
        lows.append(o['before'] - native); highs.append(o['after'] - native)
    if len(frequencies) != 1 or max(lows) > min(highs):
        raise ValueError('Inconsistent clock mapping / frequency / drift')
    lower, upper = max(lows), min(highs)
    return dict(offsetLower=lower, offsetUpper=upper, offsetMidpoint=(lower + upper) / 2,
                uncertaintySeconds=(upper - lower) / 2, frequency=frequencies.pop(), observations=observations,
                boundary='Native timestamp lies between external command issue/ack timestamps. Constant offset intersection, confirmed before/after. No shared epoch assumed.')


def aligned_summary(samples, role, native, mapping):
    """Clip CPU and memory to this peer's actual native window, retaining bounds."""
    frequency = native['stopwatchFrequency']
    if frequency != mapping['frequency'] or native['reason'] != 'duration':
        raise ValueError('Clock mismatch or incomplete native window')
    start_native, end_native = native['startTicks'] / frequency, native['endTicks'] / frequency
    if end_native <= start_native:
        raise ValueError('Native window has no positive duration')
    start, end = (v + mapping['offsetMidpoint'] for v in (start_native, end_native))
    start_lo, start_hi = start_native + mapping['offsetLower'], start_native + mapping['offsetUpper']
    end_lo, end_hi = end_native + mapping['offsetLower'], end_native + mapping['offsetUpper']
    rows = [s['roles'][role] for s in samples]
    if not all(all(math.isfinite(r[k]) for k in ('sampleBefore', 'sampleAfter', 'sampleMidpoint', 'cpuSeconds', 'workingSetBytes', 'privateBytes'))
               and r['sampleBefore'] <= r['sampleMidpoint'] <= r['sampleAfter'] for r in rows):
        raise ValueError('Invalid external sample values or sample interval')
    if len(rows) < 2 or rows[0]['sampleAfter'] > start_lo or rows[-1]['sampleBefore'] < end_hi:
        raise ValueError('External samples do not cover full native window plus clock uncertainty')
    if any(b['sampleMidpoint'] <= a['sampleMidpoint'] or b['cpuSeconds'] < a['cpuSeconds'] for a, b in zip(rows, rows[1:])):
        raise ValueError('Nonmonotonic external time or process CPU')

    def interpolate(point, key):
        for a, b in zip(rows, rows[1:]):
            if a['sampleMidpoint'] <= point <= b['sampleMidpoint']:
                fraction = (point - a['sampleMidpoint']) / (b['sampleMidpoint'] - a['sampleMidpoint'])
                return a[key] + fraction * (b[key] - a[key]), dict(before=a['sampleMidpoint'], after=b['sampleMidpoint'],
                                                                    spanSeconds=b['sampleMidpoint'] - a['sampleMidpoint'])
        raise ValueError('Endpoint outside external coverage')

    def bounds(lo, hi):
        left = [r for r in rows if r['sampleAfter'] <= lo]
        right = [r for r in rows if r['sampleBefore'] >= hi]
        if not left or not right:
            raise ValueError('Endpoint uncertainty exceeds sampled coverage')
        return left[-1]['cpuSeconds'], right[0]['cpuSeconds']

    first_cpu, first_bracket = interpolate(start, 'cpuSeconds')
    last_cpu, last_bracket = interpolate(end, 'cpuSeconds')
    first_lo, first_hi = bounds(start_lo, start_hi)
    last_lo, last_hi = bounds(end_lo, end_hi)
    duration = end_native - start_native
    cpu = last_cpu - first_cpu
    inside = [r for r in rows if r['sampleBefore'] >= start_hi and r['sampleAfter'] <= end_lo]
    if not inside:
        raise ValueError('No fully in-window memory samples')
    result = dict(nativeSeconds=duration, externalStart=start, externalEnd=end, clockMapping=mapping,
                  cpuSecondsInterpolated=cpu, coreEquivalents=cpu / duration,
                  totalCpuPercent=cpu / duration / os.cpu_count() * 100,
                  cpuSecondsConservativeBounds=[max(0, last_lo - first_hi), max(0, last_hi - first_lo)],
                  endpointBrackets=dict(start=first_bracket, end=last_bracket), memorySamples=len(inside),
                  boundary='CPU cumulative endpoints linearly interpolated at mapped native boundaries; not exact sub-second CPU. Conservative bounds allow arbitrary endpoint activity within sample+clock brackets. Memory distribution uses only fully inside samples; working sets overlap.')
    result['coreEquivalentsConservativeBounds'] = [v / duration for v in result['cpuSecondsConservativeBounds']]
    for key in ('workingSetBytes', 'privateBytes'):
        vals = [r[key] for r in inside]
        result[key + 'Distribution'] = dict(min=min(vals), p50=quantile(vals, .5), p95=quantile(vals, .95), max=max(vals))
    result['privateBytesChangeSampled'] = inside[-1]['privateBytes'] - inside[0]['privateBytes']
    return result
