"""Actual runway menu rearm: ordinary next-flight defaults and distinct queued F4E/Strike.

Use a separate Run.ps1 -Peers 2 -HoldAircraft dogfight run with matching empty profiles.
Every selection/refill comes from real live native menu Button.onClick callbacks.
"""
import argparse
from review_r3_support import ReviewRun, ROLES, player, actor_record, scores


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory')
    parser.add_argument('--expect-old', action='store_true')
    options = parser.parse_args()
    run = ReviewRun(options.directory, 'review-r3-rearm.json')
    try:
        initial = run.start(spawn=1)
        catalogs = run.save('native_catalogs', {a: run.call('Host', 'review_catalog', aircraft=a) for a in ('AV8B', 'F4E')})
        assert {'Air Superiority', 'Ranged Anti-Tank'} <= {l['name'] for l in catalogs['AV8B']['loadouts']}
        assert 'Strike' in {l['name'] for l in catalogs['F4E']['loadouts']}

        def settle(stage):
            for role in ROLES:
                run.call(role, 'hold', enabled=False)
            run.until(stage + '_real_runway_eligibility', lambda ss: all(
                player(ss[r], ss[r]['local'])['aircraft'] and player(ss[r], ss[r]['local'])['aircraft']['canRearm']
                for r in ROLES), 45)
            for role in ROLES:
                run.call(role, 'hold', enabled=True)

        def rearm(role, stage, queued=None):
            before = run.states(stage + '_before')
            peer = before[role]['local']
            old_record = actor_record(before['Host'], peer)
            assert old_record and old_record['actor']['loadout'] == 'Air Superiority'
            life, epoch = old_record['life'], old_record['actor']['epoch']
            if queued:
                run.call(role, 'selection', aircraft=queued[0], loadout=queued[1])
                run.until(stage + '_queued_before_rearm', lambda ss: all(
                    (player(s, peer)['selected'], player(s, peer)['loadout']) == queued for s in ss.values()))
            run.call(role, 'gun_once')
            spent = run.until(stage + '_real_spent_round', lambda ss: actor_record(ss['Host'], peer)['actor']['gunAmmo']
                              < old_record['actor']['gunAmmo'])
            run.call(role, 'open_rearm')
            run.wait_value(stage + '_menu_open', lambda: run.call(role, 'review_rearm'), lambda d: d['menuOpen'])
            run.call(role, 'review_rearm', op='control', control='select_loadout')
            run.wait_value(stage + '_selector_open', lambda: run.call(role, 'review_rearm'),
                           lambda d: d['selectorOpen'] and any(o['text'] == 'Ranged Anti-Tank' and o['enabled'] for o in d['options']))
            run.save(stage + '_choose_callback', run.call(role, 'review_rearm', op='choose', name='Ranged Anti-Tank'))
            # The wrapper submits the authoritative request when Resume closes
            # the native dialog. Before that, canonical repair may restore old stores.
            run.wait_value(stage + '_selection_completed', lambda: run.call(role, 'review_rearm'),
                           lambda d: d['menuOpen'] and not d['selectorOpen'])
            run.call(role, 'review_rearm', op='control', control='resume')
            run.wait_value(stage + '_menu_resumed', lambda: run.call(role, 'review_rearm'), lambda d: not d['menuOpen'])
            after = run.until(stage + '_canonical_native_convergence', lambda ss: all(
                actor_record(s, peer) and actor_record(s, peer)['actor']['loadout'] == 'Ranged Anti-Tank'
                and actor_record(s, peer)['actor']['epoch'] == epoch + 1 and player(s, peer)['aircraft']
                and player(s, peer)['aircraft']['gunAmmo'] == old_record['actor']['gunAmmo'] for s in ss.values()))
            review = run.reviews(stage + '_defaults_and_native')
            expected = queued or ('AV8B', 'Air Superiority' if options.expect_old else 'Ranged Anti-Tank')
            for state in after.values():
                p = player(state, peer)
                assert p['life'] == life and (p['selected'], p['loadout']) == expected, (stage, expected, p)
                assert p['aircraft']['type'] == 'AV8B'
                assert scores(state) == scores(before['Host']), 'Rearm changed scores'
                assert p['aircraft']['stores'] == player(after['Host'], peer)['aircraft']['stores']
                assert p['aircraft']['stores'] != player(before['Host'], peer)['aircraft']['stores'], 'Native stores never changed'
            assert all(player(r, peer)['nativeLoadout'] == 'Ranged Anti-Tank' for r in review.values())
            assert player(spent['Host'], peer)['aircraft']['gunAmmo'] < player(after['Host'], peer)['aircraft']['gunAmmo']
            return after

        settle('ordinary')
        rearm('Client', 'ordinary_owner_default')
        rearm('Host', 'ordinary_host_default')
        # Consume the ordinary default through a genuine next host-issued life,
        # instead of treating roster selection text as proof of a native spawn.
        before_next = run.states('ordinary_before_next_life')
        peer, host_peer = before_next['Client']['local'], before_next['Host']['local']
        prior_life = player(before_next['Host'], peer)['life']
        callback_start = run.reviews()['Client']['respawnCallbacks']
        run.call('Host', 'hit', peer=peer, source=host_peer, amount=100000)
        run.until('ordinary_native_loss_for_next_life', lambda ss: ss['Client']['state'] == 'Respawning'
                  and all(not player(s, peer)['alive'] for s in ss.values()))
        run.request_ready_respawn('Client', 'ordinary_next_life_button_ready')
        next_default = 'Air Superiority' if options.expect_old else 'Ranged Anti-Tank'
        next_flight = run.until('ordinary_default_used_by_next_native_life', lambda ss: all(s['state'] == 'InGame'
                               and player(s, peer)['life'] == prior_life + 1 and player(s, peer)['aircraft']
                               and actor_record(s, peer) and actor_record(s, peer)['actor']['loadout'] == next_default
                               for s in ss.values()))
        next_review = run.reviews('ordinary_next_life_native_loadout')
        assert all(player(r, peer)['nativeLoadout'] == next_default for r in next_review.values())
        assert next_review['Client']['respawnCallbacks'] == callback_start + 1
        # Fresh real flight for the preservation control, with canonical active
        # AV8B/Air Superiority and a separately queued F4E/Strike preference.
        run.call('Host', 'return')
        run.until('preservation_lobby', lambda ss: all(s['state'] in ('HostingLobby', 'ClientLobby')
                  and not s['records'] for s in ss.values()))
        run.start(spawn=1)
        settle('preservation')
        rearm('Client', 'distinct_F4E_Strike_preserved', ('F4E', 'Strike'))
        run.finish({'passed': True, 'expectedOldDefaultLoss': options.expect_old, 'nativeMenuRearms': 3,
                    'ordinaryPilots': ['Client', 'Host'], 'preservedQueuedChoice': ['F4E', 'Strike'],
                    'nextNativeLifeLoadout': next_default,
                    'eligibilityInjected': False, 'refillInjected': False})
        print('PASS native runway menu, host/owner next defaults and distinct F4E/Strike preservation', flush=True)
    except Exception as error:
        run.failed(error)
        raise


if __name__ == '__main__':
    main()
