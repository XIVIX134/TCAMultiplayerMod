"""Observe real native fatal damage on the host and the owner's retained aircraft.

Uses controlled native impact, not physical projectile-flight or rendered proof.
"""
import argparse
import time
from review_r3_support import ReviewRun, ROLES, player


class DestructionRun(ReviewRun):
    def verify_mods(self):
        # The user's F-16 is supplied by their normal aircraft mods. Retain the
        # production native-content verification instead of selecting an empty
        # profile that cannot contain this aircraft.
        for role in ROLES:
            self.wait_value(role + '_loaded_verification', lambda: self.call(role, 'mod_sync_status'),
                            lambda s: bool(s.get('players')) and all(p['verified'] for p in s['players']), 60)
        profiles = self.save('profiles', {r: self.call(r, 'mod_profile_status') for r in ROLES})
        assert all(s['complete'] and not s['error'] for s in profiles.values()), profiles
        for role in ROLES:
            catalog = self.save(role + '_F16_catalog', self.call(role, 'review_catalog', aircraft='F-16C 50'))
            assert 'Air Superiority' in {loadout['name'] for loadout in catalog['loadouts']}, catalog


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory')
    parser.add_argument('--expect-old', action='store_true')
    parser.add_argument('--case', choices=('immediate', 'delayed', 'missing-birth', 'repair', 'ejection', 'ejected-hit', 'critical'), default='immediate')
    parser.add_argument('--victim', choices=ROLES, default='Client')
    parser.add_argument('--reason', choices=('Air', 'GroundSoft', 'GroundHard', 'Water'))
    args = parser.parse_args()
    run = DestructionRun(args.directory, 'owner-destruction.json')
    try:
        if args.case == 'missing-birth':
            run.until('admitted_before_hold', lambda ss: all(len(s.get('players') or []) == 2 and s.get('local') for s in ss.values()))
            run.save('birth_hold_armed', run.call('Client', 'destruction_hold', op='arm', kinds=['Aircraft', 'Damage']))
        initial = run.start(aircraft='F-16C 50', loadout='Air Superiority')
        victim = initial[args.victim]['local']
        attacker = initial['Host' if args.victim == 'Client' else 'Client']['local']
        life = player(initial['Host'], victim)['life']
        if args.case == 'missing-birth':
            assert not [r for r in initial['Client']['records'] if r['kind'] == 'Aircraft' and r['owner'] == victim]
        if args.case in ('delayed', 'repair'):
            run.save('damage_hold_armed', run.call('Client', 'destruction_hold', op='arm', kinds=['Damage']))
        run.save('captured', {r: run.call(r, 'destruction_observe', op='capture', peer=victim) for r in ROLES})
        if args.reason:
            run.save('native_reason_selected', run.call('Host', 'destruction_observe', op='reason', reason=args.reason))
        if args.case in ('ejection', 'ejected-hit'):
            run.call('Client', 'eject')
            run.until('pilot_ejected', lambda ss: all(not player(s, victim)['alive'] for s in ss.values()))
            if args.case == 'ejected-hit':
                run.call('Host', 'hit', peer=victim, source=attacker, amount=100000)
        else:
            run.call('Host', 'hit', peer=victim, source=attacker, amount=600 if args.case == 'critical' else 100000)
        run.until('life_ended', lambda ss: all(not player(s, victim)['alive'] for s in ss.values()))
        if args.case in ('delayed', 'missing-birth', 'repair'):
            started = time.monotonic()
            held_samples = []
            while time.monotonic() - started < 7:
                held_samples.append({r: run.call(r, 'destruction_observe', op='status') for r in ROLES})
                run.save('before_release', held_samples)
                time.sleep(.25)
            run.save('held_frames', run.call('Client', 'destruction_hold', op='status'))
            run.save('release', run.call('Client', 'destruction_hold', op='clear' if args.case == 'repair' else 'release'))
        samples = []
        deadline = time.monotonic() + (2 if args.case == 'ejection' else 7)
        while time.monotonic() < deadline:
            samples.append({r: run.call(r, 'destruction_observe', op='status') for r in ROLES})
            run.save('native_timeline', samples)
            time.sleep(.25)
        final = samples[-1]
        settled = run.states('settled')
        expected_deaths = player(initial['Host'], victim)['deaths'] + (0 if args.case in ('ejection', 'ejected-hit') else 1)
        assert all(player(s, victim)['deaths'] == expected_deaths for s in settled.values()), 'Pilot death counted incorrectly'
        assert all(v['currentLife'] == life for v in final.values()), 'No new life should have started'
        if args.case == 'ejection':
            assert all(v['native']['exists'] for v in final.values()), 'Ejection incorrectly destroyed a native aircraft'
            assert all(not v['native']['destroyed'] for v in final.values()), final
            assert all(player(s, victim)['deaths'] == 0 for s in run.states().values())
            run.finish('Ejection retained native hulls without a pilot death')
            run.save('passed', True)
            print('PASS: ejection preserves native hulls and pilot survival', flush=True)
            return
        assert not final['Host']['native']['exists'], 'Host never completed native destruction'
        mismatch = final['Client']['native']['exists']
        run.save('owner_native_mismatch', mismatch)
        if args.expect_old:
            assert mismatch, 'Expected old owner/native mismatch was not reproduced'
        else:
            assert not mismatch, 'Owner aircraft survived authoritative native destruction'
            assert len(final['Client']['events']) >= 1, 'No native owner destruction event occurred'
            if args.case == 'immediate':
                assert all(len(v['events']) == 1 for v in final.values()), 'Repeated native destruction of the same original aircraft'
            if args.reason:
                assert all(v['events'][-1]['state']['reason'] == args.reason for v in final.values()), 'Native explosion reason differs between peers'
            if args.case in ('delayed', 'missing-birth'):
                before_events = len(final['Client']['events'])
                run.call('Client', 'destruction_hold', op='replay')
                duplicate = run.save('duplicate_terminal', run.call('Client', 'destruction_observe', op='status'))
                assert len(duplicate['events']) == before_events
                run.request_ready_respawn('Client', 'next_life_ready')
                fresh = run.until('new_life', lambda ss: ss['Client']['state'] == 'InGame'
                                  and all(player(s, victim)['life'] > life and player(s, victim)['aircraft'] for s in ss.values()))
                fresh_instance = player(fresh['Client'], victim)['aircraft']['instance']
                fresh_hp = player(fresh['Client'], victim)['aircraft']['hp']
                run.call('Client', 'destruction_hold', op='replay')
                replayed = run.states('stale_terminal_after_respawn')
                assert player(replayed['Client'], victim)['aircraft']['instance'] == fresh_instance
                assert player(replayed['Client'], victim)['aircraft']['hp'] == fresh_hp
                assert player(replayed['Client'], victim)['alive']
        run.finish('Original native aircraft destruction checked on both peers')
        run.save('passed', True)
        print('PASS: ' + ('frozen mismatch reproduced' if args.expect_old else 'owner native destruction converged'), flush=True)
    except Exception as error:
        run.save('failure', str(error))
        raise


if __name__ == '__main__':
    main()
