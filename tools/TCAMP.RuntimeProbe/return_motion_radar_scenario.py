"""Moving native owner, queued aircraft, fresh-process same-life return and recovered radar/RWR.

The probe imposes a constant native Rigidbody path at two actual Unity time
scales. Production pose sampling, transport, canonical records and interpolation
remain active. This measures replication of that path, not aerodynamic flight.
The 350 ms gap discards application dispatch after ACK; it is not UDP wire loss.
"""
import argparse
import math
import time

from repair_scenario_support import NativeRun, ROLES, actor, budget, player, record


def distance(a, b):
    return math.sqrt(sum((x - y) ** 2 for x, y in zip(a, b)))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory')
    parser.add_argument('--address', default='127.0.0.1')
    parser.add_argument('--port', type=int, default=17843)
    parser.add_argument('--queued-aircraft')
    parser.add_argument('--sample-seconds', type=float, default=8)
    options = parser.parse_args()
    assert options.sample_seconds >= 6, 'At least six seconds of real movement are required'
    run = NativeRun(options.directory, 'return-motion-radar.json')
    try:
        initial = run.start(empty_restart_profile=True)
        owner = 'Observer'
        peer = initial[owner]['local']
        receivers = ('Host', 'Client')
        faults = run.save('faults_before', {r: run.call(r, 'runtime_faults') for r in ROLES})
        run.call(owner, 'countermeasure', kind='flare')
        run.call('Host', 'hit', peer=peer, source=1, amount=5)
        damaged = run.until('damaged', lambda ss: all(budget(s, peer) == budget(ss['Host'], peer) for s in ss.values()) and
                            player(ss['Host'], peer)['aircraft']['hp'] < player(initial['Host'], peer)['aircraft']['hp'] and
                            player(ss['Host'], peer)['aircraft']['flares'] < player(initial['Host'], peer)['aircraft']['flares'])
        expected = budget(damaged['Host'], peer)
        available = run.call(owner, 'aircraft_catalog')
        queued = options.queued_aircraft or next((a for a in available if a != expected[5]), None)
        assert queued and queued in available and queued != expected[5], 'A different available next aircraft is required'
        run.call(owner, 'selection', aircraft=queued, loadout='Clean')
        run.until('queued_next_aircraft', lambda ss: all(player(s, peer)['selected'] == queued for s in ss.values()))
        velocity = [40, 0, 0]

        def moving(stage, rate, gap=False):
            run.call(owner, 'simulation_rate', rate=rate)
            run.save(stage + '_driver_start', run.call(owner, 'test_motion', enabled=True, velocity=velocity))
            # Establish actual local native movement before assessing replication.
            # A requested drive flag alone proved insufficient in repair-moving-return-01.
            local_before = run.call(owner, 'status')
            local_samples = []
            end = time.monotonic() + 8
            while time.monotonic() < end:
                local = run.call(owner, 'status')
                local_samples.append(local)
                run.save(stage + '_native_motion_precondition', {'before': local_before, 'samples': local_samples})
                elapsed = local['simulationTime'] - local_before['simulationTime']
                body = player(local, peer)['aircraft']
                before_body = player(local_before, peer)['aircraft']
                displacement = [body['bodyAbsolutePosition'][i] - before_body['bodyAbsolutePosition'][i] for i in range(3)]
                intended = [v * elapsed for v in velocity]
                if (elapsed >= .5 and displacement[0] >= 10 and distance(displacement, intended) < 2 and
                        distance(body['absolutePosition'], body['bodyAbsolutePosition']) < .05 and
                        distance(body['velocity'], velocity) < .5 and not body['bodyKinematic'] and
                        local['motionDriver']['nativeSamples'] > local_before['motionDriver']['nativeSamples'] + 5):
                    run.save(stage + '_native_motion_precondition_passed', {'simulationSeconds': elapsed,
                             'nativeDisplacement': displacement, 'intendedDisplacement': intended, 'driver': local['motionDriver']})
                    break
                time.sleep(.15)
            else:
                raise AssertionError(stage + ': controlled native movement precondition failed BEFORE replication assessment')
            # Let the verified native path reach both interpolation buffers.
            time.sleep(1)
            samples = []
            deadline = time.monotonic() + options.sample_seconds
            gap_done = False
            while time.monotonic() < deadline:
                states = run.states()
                samples.append(states)
                run.save(stage + '_samples', samples)
                for state in states.values():
                    assert state['state'] == 'InGame' and budget(state, peer) == expected
                    assert player(state, peer)['selected'] == queued
                    assert record(state, peer)['archetype'] == expected[5]
                if gap and not gap_done and len(samples) >= 4:
                    run.call('Host', 'suppress', types=[114])
                    time.sleep(.35)
                    run.call('Host', 'suppress', types=[])
                    gap_done = True
                time.sleep(.15)
            first, last = samples[0], samples[-1]
            origin = player(first[owner], peer)['aircraft']['absolutePosition']
            source_time = first[owner]['simulationTime']
            elapsed = last[owner]['simulationTime'] - source_time
            native_delta = player(last[owner], peer)['aircraft']['absolutePosition'][0] - origin[0]
            assert elapsed > 2 and abs(native_delta - velocity[0] * elapsed) < 5, (elapsed, native_delta)
            measured = {}
            # Use the actual adopted render timestamp for each native observer body.
            # This compares simulation units directly and tolerates a few native ticks.
            for receiver in receivers:
                errors = []
                for state in samples[2:]:
                    body = player(state[receiver], peer)['aircraft']
                    interp = body['interpolation']
                    assert interp and interp['count'] > 0, (receiver, 'Empty interpolation buffer')
                    predicted = [origin[i] + velocity[i] * (interp['renderTime'] - source_time) for i in range(3)]
                    errors.append(distance(body['absolutePosition'], predicted))
                progress = (player(last[receiver], peer)['aircraft']['absolutePosition'][0] -
                            player(first[receiver], peer)['aircraft']['absolutePosition'][0])
                assert progress > native_delta * .5, (receiver, 'Native replica froze', progress, native_delta)
                assert max(errors) < 10, (receiver, 'Native adopted pose disagrees with owner simulation clock', errors)
                newest = actor(last[receiver], peer)['motion']
                assert distance([newest['VelX'], newest['VelY'], newest['VelZ']], velocity) < .5, newest
                measured[receiver] = {'nativeProgressMeters': progress, 'maxPoseErrorMeters': max(errors),
                                      'interpolation': player(last[receiver], peer)['aircraft']['interpolation'],
                                      'canonicalStamp': newest['Timestamp'], 'capturedAt': record(last[receiver], peer)['capturedAt']}
            run.call(owner, 'test_motion', enabled=False)
            run.save(stage + '_measurement', {'ownerProgressMeters': native_delta, 'ownerSimulationSeconds': elapsed,
                                             'actualSimulationRate': elapsed / (last[owner]['realtime'] - first[owner]['realtime']),
                                             'requestedRate': rate, 'receivers': measured, 'applicationGapSeconds': .35 if gap else 0})
            return last

        moving('before_return_motion', .825, gap=True)
        before_repair = run.states('before_queued_replica_repair')
        instances = {r: player(before_repair[r], peer)['aircraft']['instance'] for r in receivers}
        for role in receivers:
            run.call(role, 'delete_replica', peer=peer)
        run.until('queued_replica_repair', lambda ss: all(player(ss[r], peer)['aircraft'] and
                  player(ss[r], peer)['aircraft']['instance'] != instances[r] and budget(ss[r], peer) == expected and
                  player(ss[r], peer)['selected'] == queued for r in receivers))
        run.call(owner, 'aim_at', target=1, distance=150)
        time.sleep(1)
        run.call(owner, 'radar', active=False)
        time.sleep(.5)
        run.call(owner, 'radar_sequence', value=900000)
        run.call(owner, 'radar', target=1)

        def locked(ss):
            return all(player(s, peer)['aircraft']['radarTargetPeer'] == 1 for s in ss.values()) and player(ss['Host'], 1)['aircraft']['lockedThreats'] == 1

        def unlocked(ss):
            return all(player(s, peer)['aircraft']['radarTargetPeer'] == 0 and not player(s, peer)['aircraft']['radarActive'] for s in ss.values()) and player(ss['Host'], 1)['aircraft']['lockedThreats'] == 0

        high = run.until('high_sequence_native_lock', locked)
        assert high[owner]['radarSequence'] > 900000
        old_stream = actor(high['Host'], peer)['motion']['SequenceNumber']
        target_life = player(high['Host'], 1)['life']
        run.call('Host', 'allow_mid_join', enabled=False)
        # Crash while the owner is actually publishing movement, not after a
        # stationary reconnect fixture. The reserved native host body remains.
        run.call(owner, 'test_motion', enabled=True, velocity=velocity)
        run.restart(owner, peer, options.address, options.port)
        returned = run.until('new_stream_same_combat_state', lambda ss: all(
            actor(s, peer)['motion']['SequenceNumber'] != old_stream and budget(s, peer) == expected and
            player(s, peer)['selected'] == queued for s in ss.values()))
        run.save('stream_transition', {'life': expected[0], 'oldStream': old_stream,
                                      'newStream': actor(returned['Host'], peer)['motion']['SequenceNumber'],
                                      'oldOwnerStamp': actor(high['Host'], peer)['motion']['Timestamp'],
                                      'newOwnerStamp': actor(returned['Host'], peer)['motion']['Timestamp']})
        moving('after_return_motion', 1.2)
        run.call(owner, 'simulation_rate', rate=1)
        run.call(owner, 'aim_at', target=1, distance=150)
        time.sleep(1)
        run.call(owner, 'radar', active=False)
        run.until('after_return_native_unlock', unlocked)
        run.call(owner, 'radar', target=1)
        fresh = run.until('after_return_native_lock', locked)
        assert 0 < fresh[owner]['radarSequence'] < 100, 'Fresh process did not use a low source sequence'
        run.call(owner, 'send_radar', target=1, targetLife=target_life, sequence=900001,
                 stream=old_stream, locked=False, active=False)
        time.sleep(.75)
        assert locked(run.states('old_stream_unlock_rejected'))
        run.call(owner, 'radar', active=False)
        run.until('after_return_final_unlock', unlocked)
        run.call(owner, 'send_radar', target=1, targetLife=target_life, sequence=900002,
                 stream=old_stream, locked=True, active=True)
        time.sleep(.75)
        assert unlocked(run.states('old_stream_lock_rejected'))
        run.clean_lobby()
        run.no_new_exceptions(faults)
        run.save('summary', {'passed': True, 'life': expected[0], 'queuedAircraft': queued, 'activeAircraft': expected[5],
                             'receivers': receivers, 'sourceRates': [.825, 1.2], 'radarRecovery': True,
                             'limits': 'Imposed native Rigidbody path; one fresh-process return; application dispatch gap, not wire loss; no aerodynamic/WAN/Steam result'})
        print('PASS moving fresh-process same-life return on host+third peer, queued selection/repair, native radar lock/unlock/RWR and stale-stream rejection', flush=True)
    except Exception as error:
        run.save('failure', {'type': type(error).__name__, 'error': str(error)})
        raise
    finally:
        # Best effort only; parent Restore.ps1 still owns teardown and files.
        for action, args in (('suppress', {'types': []}),):
            try:
                run.call('Host', action, **args)
            except (RuntimeError, TimeoutError):
                pass
        for action, args in (('simulation_rate', {'rate': 1}), ('test_motion', {'enabled': False})):
            try:
                run.call('Observer', action, **args)
            except (RuntimeError, TimeoutError):
                pass


if __name__ == '__main__':
    main()
