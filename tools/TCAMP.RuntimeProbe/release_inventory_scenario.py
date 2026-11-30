"""Native transient creation with 1023 settled crater slots, and exact pylon launch velocity.

The crater helper calls native SpawnCrater; it creates a controlled inventory,
not a bombing simulation. Creation latency starts at production OnRecord receipt
and ends only when TryApply has produced a real native object. Headless frame
caps are requested rates, not rendered-performance results. Angular velocity is
imposed on a native held Rigidbody only during synchronous native ReleaseWeapon.
"""
import argparse
import math
import time

from repair_scenario_support import NativeRun, ROLES, actor, player


def distance(a, b):
    return math.sqrt(sum((x - y) ** 2 for x, y in zip(a, b)))


def total_stores(state, peer):
    return sum(s['count'] for s in player(state, peer)['aircraft']['stores'])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory')
    parser.add_argument('--weapon', default='Mk83')
    parser.add_argument('--max-birth-frames', type=int, default=4)
    parser.add_argument('--max-birth-seconds', type=float, default=.5)
    parser.add_argument('--inventory-only', action='store_true')
    options = parser.parse_args()
    run = NativeRun(options.directory, 'release-inventory.json')
    receivers = ('Client', 'Observer')
    try:
        initial = run.start(loadout='Strike')
        host_peer = initial['Host']['local']
        client_peer = initial['Client']['local']
        faults = run.save('faults_before', {r: run.call(r, 'runtime_faults') for r in ROLES})
        gun = next(g for g in run.call('Host', 'gun_info') if g['peer'] == host_peer)
        bullet_count = 1 if gun['sequential'] else len(gun['barrels'])
        seen_ids = set()

        def pulse(stage, fps):
            for role in receivers:
                run.call(role, 'test_frame_rate', fps=fps)
            time.sleep(.5)
            before = run.states(stage + '_before')
            excluded = seen_ids | {r['id'] for r in before['Host']['records']}
            for role in receivers:
                run.call(role, 'probe_observations', clear=True)
            run.call('Host', 'gun_once')
            run.call('Host', 'countermeasure', kind='flare')
            deadline = time.monotonic() + 20
            observed = {}
            while time.monotonic() < deadline:
                observed = {r: run.call(r, 'probe_observations') for r in receivers}
                births = {r: [b for b in observed[r]['births'] if b['owner'] == host_peer and b['id'] not in excluded
                              and b['kind'] in ('Bullet', 'Countermeasure')] for r in receivers}
                if all(sum(b['kind'] == 'Bullet' and b['createdAt'] >= 0 for b in bs) == bullet_count and
                       sum(b['kind'] == 'Countermeasure' and b['createdAt'] >= 0 for b in bs) == 1 for bs in births.values()):
                    break
                time.sleep(.1)
            else:
                run.save('failed_' + stage, observed)
                raise AssertionError(stage + ': native bullet/flare was never created')
            run.save(stage + '_observations', observed)
            ids = {r: {b['id'] for b in bs} for r, bs in births.items()}
            assert ids['Client'] == ids['Observer'] and len(ids['Client']) == bullet_count + 1, ids
            measured = {}
            for role, items in births.items():
                measured[role] = []
                for b in items:
                    frames = b['createdFrame'] - b['receivedFrame']
                    seconds = b['createdAt'] - b['receivedAt']
                    assert 0 <= frames <= options.max_birth_frames, (stage, role, b, 'Native creation frame budget')
                    assert 0 <= seconds <= options.max_birth_seconds, (stage, role, b, 'Native creation time budget')
                    measured[role].append({'id': b['id'], 'kind': b['kind'], 'frames': frames, 'seconds': seconds, 'attempts': b['attempts']})
            seen_ids.update(ids['Client'])
            run.save(stage + '_measurement', {'requestedFps': fps, 'creation': measured})
            # Terminal retirement is distinct from initial creation and must reach
            # both replicas, even when lifetime elapses between command polls.
            current_ids = ids['Client']
            run.until(stage + '_retired', lambda ss: all(not any(r['id'] in current_ids for r in s['records']) for s in ss.values()), 40)
            removed = run.save(stage + '_terminal_observations', {r: run.call(r, 'probe_observations') for r in receivers})
            assert all(b['removedAt'] >= b['createdAt'] for obs in removed.values() for b in obs['births'] if b['id'] in current_ids)

        for fps in (60, 30, 15):
            pulse(f'baseline_{fps}', fps)
        for role in receivers:
            run.call(role, 'test_frame_rate', fps=60)
        run.call('Host', 'spawn_craters', count=1023)

        def settled_craters(states):
            inventories = [{r['id']: r['version'] for r in s['records'] if r['archetype'] == 'crater-slot'} for s in states.values()]
            if len(inventories[0]) != 1023 or any(i != inventories[0] for i in inventories):
                return False
            native = {r: run.call(r, 'craters') for r in ROLES}
            if any(v['active'] != 1023 for v in native.values()):
                return False
            expected_craters = native['Host']['craters']
            for value in native.values():
                for a, b in zip(expected_craters, value['craters']):
                    if a['slot'] != b['slot'] or distance([a['x'], a['y'], a['z']], [b['x'], b['y'], b['z']]) > .05:
                        return False
                    if distance(a['scale'], b['scale']) > .01:
                        return False
            run.save('settled_native_craters', native)
            return True

        settled = run.until('settled_crater_inventory', settled_craters, 90)
        versions = {r['id']: r['version'] for r in settled['Host']['records'] if r['archetype'] == 'crater-slot'}
        for fps in (60, 30, 15):
            pulse(f'full_inventory_{fps}', fps)
        after_inventory = run.states('after_full_inventory')
        for state in after_inventory.values():
            assert {r['id']: r['version'] for r in state['records'] if r['archetype'] == 'crater-slot'} == versions, 'Crater inventory was not stable during pulse checks'
        for role in receivers:
            run.call(role, 'test_frame_rate', fps=60)

        if not options.inventory_only:
            for role, peer in (('Host', host_peer), ('Client', client_peer)):
                for label, angular in (('zero', [0, 0, 0]), ('angular', [0, 0, 2])):
                    stage = f'{role.lower()}_{label}_pylon'
                    before = run.states(stage + '_before')
                    store_count = total_stores(before['Host'], peer)
                    run.call('Host', 'probe_observations', clear=True)
                    release = run.save(stage + '_release', run.call(role, 'release', weapon=options.weapon,
                                                                    velocity=[0, 0, 0], angularVelocity=angular))
                    assert release['launched'] is True, (stage, release)
                    point = release['setup']['pointVelocity']
                    center = release['setup']['center']
                    if label == 'angular':
                        assert distance(point, center) > 1, (stage, 'Native selected pylon has insufficient angular contribution', release)
                    else:
                        assert distance(point, center) < .01
                    deadline = time.monotonic() + 15
                    while time.monotonic() < deadline:
                        obs = run.call('Host', 'probe_observations')
                        launches = [e for e in obs['events'] if e['kind'] == 'Munition' and e['peer'] == peer and e['archetype'] == options.weapon]
                        if launches:
                            break
                        time.sleep(.15)
                    else:
                        run.save('failed_' + stage, obs)
                        raise AssertionError(stage + ': host native launch absent')
                    run.save(stage + '_host_native', launches)
                    assert len(launches) == 1, launches
                    assert distance(launches[0]['inherited'], point) < .05, (stage, 'Host lost native point velocity', release, launches)
                    assert distance(launches[0]['launchedVelocity'], point) < .05, (stage, 'Native launch result differs', release, launches)
                    run.until(stage + '_stores_converged', lambda ss: all(total_stores(s, peer) == store_count - 1 and
                              actor(s, peer)['stores'] == actor(ss['Host'], peer)['stores'] for s in ss.values()))
        run.clean_lobby()
        run.no_new_exceptions(faults)
        run.save('summary', {'passed': True, 'nativeCraterSlots': 1023, 'requestedReceiverFps': [60, 30, 15],
                             'maxBirthFrames': options.max_birth_frames, 'maxBirthSeconds': options.max_birth_seconds,
                             'nativeAngularReleases': not options.inventory_only,
                             'limits': 'Controlled native crater inventory and release setup; local receipt-to-native creation latency, not wire/render/WAN performance or powered trajectory accuracy'})
        print('PASS native births/retirement under 1023 settled craters' + (' and exact host/client pylon launch velocity' if not options.inventory_only else ''), flush=True)
    except Exception as error:
        run.save('failure', {'type': type(error).__name__, 'error': str(error)})
        raise
    finally:
        for role in receivers:
            try:
                run.call(role, 'test_frame_rate', fps=60)
            except (RuntimeError, TimeoutError):
                pass


if __name__ == '__main__':
    main()
