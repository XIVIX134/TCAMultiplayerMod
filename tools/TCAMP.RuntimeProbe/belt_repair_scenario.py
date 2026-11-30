"""Native nondefault/mixed belt-only selection, exact next round, replica repair and process return.

Starts from an isolated three-peer lobby with -HoldAircraft. Uses the real native
LoadAmmoBelt and FireFromNextBarrel paths and production authority. No cursor,
ammo, projectile type, host epoch or recovery state is injected by this scenario.
"""
import argparse
from repair_scenario_support import NativeRun, ROLES, actor, belt_settled, budget, player


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory')
    parser.add_argument('--aircraft', default='AV8B')
    parser.add_argument('--address', default='127.0.0.1')
    parser.add_argument('--port', type=int, default=17843)
    options = parser.parse_args()
    run = NativeRun(options.directory, 'belt-repair.json')
    try:
        initial = run.start(aircraft=options.aircraft, spawn=1, empty_restart_profile=True)
        peer = initial['Client']['local']
        faults = run.save('faults_before', {r: run.call(r, 'runtime_faults') for r in ROLES})
        # The runway spawn starts above its wheel contact. Let the real native
        # suspension settle before freezing motion; never force rearm/WOW flags.
        for role in ROLES:
            run.call(role, 'hold', enabled=False)
        run.until('native_runway_eligible', lambda ss: player(ss['Client'], peer)['aircraft']['canRearm'])
        for role in ROLES:
            run.call(role, 'hold', enabled=True)
        belts = run.save('native_belt_catalogue', run.call('Client', 'ammo_belts'))
        default = player(initial['Client'], peer)['aircraft']['belt']['name']
        default_rounds = player(initial['Client'], peer)['aircraft']['belt']['rounds']
        nondefault = next((b for b in belts if b['name'] != default and b['rounds'] and
                           [r['name'] for r in b['rounds']] != default_rounds), None)
        mixed = next((b for b in belts if len({r['name'] for r in b['rounds']}) > 1), None)
        assert nondefault, 'Aircraft has no nondefault native belt; choose another --aircraft'
        assert mixed, 'Aircraft has no mixed native belt; choose another --aircraft'

        def fire(stage):
            before = run.until(stage + '_settled_before', lambda ss: belt_settled(ss, peer))
            a = player(before['Host'], peer)['aircraft']
            gun = next(g for g in run.call('Client', 'gun_info') if g['peer'] == peer)
            count = 1 if gun['sequential'] else len(gun['barrels'])
            assert a['gunAmmo'] >= count
            expected = [a['belt']['rounds'][(a['belt']['cursor'] + i) % len(a['belt']['rounds'])] for i in range(count)]
            run.call('Host', 'probe_observations', clear=True)
            run.call('Client', 'gun_once')
            after = run.until(stage, lambda ss: belt_settled(ss, peer) and
                              actor(ss['Host'], peer)['gunAmmo'] == a['gunAmmo'] - count)
            events = run.save(stage + '_host_native', run.call('Host', 'probe_observations'))
            emitted = [e['archetype'] for e in events['events'] if e['kind'] == 'Bullet' and e['peer'] == peer]
            assert emitted == expected, (stage, expected, emitted)
            assert actor(after['Host'], peer)['cursor'] == (a['belt']['cursor'] + count) % len(a['belt']['rounds'])
            return after

        def distinct_next(stage, current):
            for step in range(min(len(mixed['rounds']), 64)):
                belt = player(current['Host'], peer)['aircraft']['belt']
                if belt['cursor'] != 0 and belt['next'] != belt['rounds'][0]:
                    return current
                current = fire(f'{stage}_{step}')
            raise AssertionError('Native barrel batches never reached a distinguishable nonzero mixed cursor')

        # Spend actual ammunition before the belt-only change so a refill cannot pass unnoticed.
        spent = fire('spent_default_round')

        def select(belt, stage):
            before = run.states(stage + '_before')
            owner_before = player(before['Client'], peer)['aircraft']
            expected = budget(before['Host'], peer)
            run.call('Client', 'select_belt', name=belt['name'])
            after = run.until(stage, lambda ss: belt_settled(ss, peer) and
                              actor(ss['Host'], peer)['epoch'] == expected[1] + 1 and
                              actor(ss['Host'], peer)['belt'] == belt['name'] and actor(ss['Host'], peer)['cursor'] == 0)
            for state in after.values():
                actual = budget(state, peer)
                # Epoch and belt/cursor change; life, HP, ammo, CM, stores and scores must not.
                assert actual[:1] + actual[2:11] + actual[13:] == expected[:1] + expected[2:11] + expected[13:]
                assert actor(state, peer)['beltOnly'] is True
            owner_after = player(after['Client'], peer)['aircraft']
            assert abs(owner_after['fuelKg'] - owner_before['fuelKg']) < 2, 'Belt-only operation changed fuel'
            return after

        selected = select(nondefault, 'nondefault_belt_only')
        assert actor(selected['Host'], peer)['gunAmmo'] == actor(spent['Host'], peer)['gunAmmo']
        fire('nondefault_native_round')
        select(mixed, 'mixed_belt_only')
        advanced = distinct_next('advance_mixed', fire('mixed_native_round'))
        # A simultaneous barrel count may divide the belt length. Do not quietly
        # describe cursor zero as a nonzero progression/recovery test.
        assert actor(advanced['Host'], peer)['cursor'] != 0, 'Native barrel batch wraps this belt; choose another aircraft/belt'
        expected = budget(advanced['Host'], peer)
        old_instances = {r: player(advanced[r], peer)['aircraft']['instance'] for r in ('Host', 'Observer')}
        for role in old_instances:
            run.call(role, 'delete_replica', peer=peer)
        repaired = run.until('mixed_replica_repair', lambda ss: belt_settled(ss, peer) and all(
            player(ss[r], peer)['aircraft']['instance'] != old_instances[r] for r in old_instances))
        assert all(budget(s, peer) == expected for s in repaired.values()), 'Repair changed canonical combat state'
        fire('first_round_after_replica_repair')

        before_return = run.states('before_process_return')
        before_return = distinct_next('advance_before_process_return', before_return)
        expected = budget(before_return['Host'], peer)
        life = player(before_return['Host'], peer)['life']
        old_stream = actor(before_return['Host'], peer)['motion']['SequenceNumber']
        # The existing owned restart helper preserves private recovery admission.
        run.call('Host', 'allow_mid_join', enabled=False)
        run.restart('Client', peer, options.address, options.port)
        returned = run.until('mixed_process_return_settled', lambda ss: belt_settled(ss, peer) and all(
            player(s, peer)['life'] == life and actor(s, peer)['motion']['SequenceNumber'] != old_stream for s in ss.values()))
        assert all(budget(s, peer) == expected for s in returned.values()), 'Process return changed belt/cursor/combat state'
        fire('first_round_after_process_return')
        run.clean_lobby()
        run.no_new_exceptions(faults)
        run.save('summary', {'passed': True, 'nativeNondefault': nondefault['name'], 'nativeMixed': mixed['name'],
                             'sameLife': life, 'replicaRepair': ['Host', 'Observer'], 'freshProcessReturn': 'Client',
                             'limits': 'Native barrel batches with host cadence validation; no UI layout, aerodynamic flight, wire-loss or projectile-hit comparison'})
        print('PASS native belt-only budgets, mixed cursor/next projectile, host+observer repair and same-life fresh-process return', flush=True)
    except Exception as error:
        run.save('failure', {'type': type(error).__name__, 'error': str(error)})
        raise


if __name__ == '__main__':
    main()
