"""Native roster-before-grant and lost-grant reconnect; hold only Respawned after ACK.

Run each --case in a fresh two-peer isolated dogfight run. Original application
bytes replay through the real router; no life, actor, score or packet is fabricated.
"""
import argparse
import time
from review_r3_support import ReviewRun, ROLES, player, actor_record, scores


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory')
    parser.add_argument('--case', choices=('reorder', 'lost-grant'), required=True)
    parser.add_argument('--expect-old', action='store_true')
    options = parser.parse_args()
    run = ReviewRun(options.directory, 'review-r3-respawn-' + options.case + '.json')
    try:
        initial = run.start()
        peer, host_peer = initial['Client']['local'], initial['Host']['local']
        first_life = player(initial['Host'], peer)['life']
        marker = run.reviews('first_pose_admitted')
        assert player(marker['Host'], peer)['awaitingFirstAircraft'] is False
        assert actor_record(initial['Host'], peer), 'A real first-life pose must have been accepted'
        catalog = run.save('native_F4E_catalog', run.call('Client', 'review_catalog', aircraft='F4E'))
        assert 'Strike' in {l['name'] for l in catalog['loadouts']}
        run.call('Client', 'selection', aircraft='F4E', loadout='Strike')
        run.until('future_selection', lambda ss: all(player(s, peer)['selected'] == 'F4E'
                  and player(s, peer)['loadout'] == 'Strike' for s in ss.values()))
        run.call('Host', 'hit', peer=peer, source=host_peer, amount=100000)
        dead = run.until('first_native_loss', lambda ss: ss['Client']['state'] == 'Respawning'
                         and all(not player(s, peer)['alive'] for s in ss.values()))
        dead_review = run.reviews('before_grant')
        callback_start = dead_review['Client']['respawnCallbacks']
        run.call('Client', 'review_packet_hold', op='clear')
        run.call('Client', 'review_packet_hold', op='arm', seconds=60)
        run.request_ready_respawn('Client', 'native_respawn_button_ready')
        held = run.wait_value('original_ACKed_grant_held', lambda: run.call('Client', 'review_packet_hold'),
                              lambda h: h['count'] >= 1)
        assert held['overflow'] == held['expired'] == 0
        grant_life = held['frames'][0]['life']
        assert grant_life > first_life
        roster_first = run.until('later_roster_before_original_grant', lambda ss: ss['Client']['state'] == 'Respawning'
                                 and all(player(s, peer)['life'] == grant_life and player(s, peer)['alive'] for s in ss.values()), 15)
        assert actor_record(roster_first['Host'], peer) is None, 'Unexpected first pose before withheld owner grant'
        approval = run.reviews('host_unused_grant_marker')
        assert player(approval['Host'], peer)['awaitingFirstAircraft'] is (not options.expect_old)
        if options.case == 'reorder':
            run.save('release_original_and_duplicate', run.call('Client', 'review_packet_hold', op='release', copies=2))
            if options.expect_old:
                time.sleep(2)
                failed = run.states('old_ignored_equal_life_grant')
                assert failed['Client']['state'] == 'Respawning' and actor_record(failed['Host'], peer) is None
                assert run.reviews()['Client']['respawnCallbacks'] == callback_start
                run.finish({'passed': True, 'oldFailureReproduced': True, 'spawnCallbacks': 0,
                            'life': grant_life, 'boundary': 'after-ACK capture and actual-router replay'})
                return
            spawned = run.until('one_native_respawn', lambda ss: all(s['state'] == 'InGame'
                                and player(s, peer)['life'] == grant_life and player(s, peer)['aircraft']
                                and player(s, peer)['aircraft']['type'] == 'F4E' and actor_record(s, peer) for s in ss.values()))
            spawned_review = run.reviews('native_respawn_callbacks')
            assert spawned_review['Client']['respawnCallbacks'] == callback_start + 1
            assert all(player(r, peer)['nativeLoadout'] == 'Strike' for r in spawned_review.values())
            assert player(spawned_review['Host'], peer)['awaitingFirstAircraft'] is False
            assert all(scores(s) == scores(dead['Host']) for s in spawned.values()), 'Grant/duplicate changed totals'
            run.call('Host', 'hit', peer=peer, source=host_peer, amount=100000)
            terminal = run.until('native_new_life_loss', lambda ss: ss['Client']['state'] == 'Respawning'
                                 and all(not player(s, peer)['alive'] for s in ss.values()))
            callbacks = run.reviews()['Client']['respawnCallbacks']
            run.call('Client', 'review_packet_hold', op='replay', index=0, copies=2)
            time.sleep(1)
            stale = run.states('stale_original_cannot_resurrect')
            assert stale['Client']['state'] == 'Respawning'
            assert all(not player(s, peer)['alive'] and player(s, peer)['life'] == grant_life for s in stale.values())
            assert run.reviews()['Client']['respawnCallbacks'] == callbacks
            assert all(scores(s) == scores(terminal['Host']) for s in stale.values())
            run.finish({'passed': True, 'spawnCallbacks': 1, 'duplicateOriginalReplays': 2,
                        'staleAfterDeathReplays': 2, 'life': grant_life, 'wireLossSimulated': False})
        else:
            # Grant never reaches RespawnManager, so the owner cannot produce a
            # new-life pose. Disconnect uses the real private-proof recovery path.
            run.call('Client', 'disconnect')
            disconnected = run.until('unused_grant_disconnected', lambda ss: not player(ss['Host'], peer)['connected']
                                     and actor_record(ss['Host'], peer) is None)
            assert player(disconnected['Host'], peer)['alive'] is options.expect_old
            assert scores(disconnected['Host']) == scores(dead['Host']), 'Unused grant charged another death/kill'
            run.call('Client', 'reconnect')
            run.until('authenticated_return_lobby', lambda ss: ss['Client']['state'] == 'ClientLobby'
                      and ss['Client']['local'] == peer and len(ss['Client']['players']) == 2)
            run.verify_mods()
            run.call('Client', 'join_mission')
            if options.expect_old:
                time.sleep(3)
                stuck = run.states('old_missing_actor_recovery_denial')
                assert stuck['Client']['state'] != 'InGame' and stuck['Client']['local'] == peer
                assert player(stuck['Host'], peer)['life'] == grant_life and player(stuck['Host'], peer)['alive']
                assert actor_record(stuck['Host'], peer) is None
                run.finish({'passed': True, 'oldFailureReproduced': True, 'reservedUnusableLife': grant_life})
                return
            returned = run.until('fresh_normal_native_return', lambda ss: all(s['state'] == 'InGame'
                                 and player(s, peer)['life'] > grant_life and player(s, peer)['aircraft']
                                 and actor_record(s, peer) for s in ss.values()))
            new_life = player(returned['Host'], peer)['life']
            assert new_life == grant_life + 1
            assert all(scores(s) == scores(dead['Host']) for s in returned.values())
            before_replay = run.reviews('returned_before_stale_grant')
            assert player(before_replay['Host'], peer)['awaitingFirstAircraft'] is False
            assert before_replay['Client']['restoreAircraftOnJoin'] is False, 'Return incorrectly restored the missing old actor'
            run.call('Client', 'review_packet_hold', op='replay', index=0, copies=2)
            time.sleep(1)
            unchanged = run.states('stale_lost_grant_cannot_restore_old_life')
            after_replay = run.reviews('returned_after_stale_grant')
            assert after_replay['Client']['respawnCallbacks'] == before_replay['Client']['respawnCallbacks']
            assert all(s['state'] == 'InGame' and player(s, peer)['life'] == new_life
                       and scores(s) == scores(dead['Host']) for s in unchanged.values())
            run.finish({'passed': True, 'sameLogicalPeer': peer, 'discardedUnusedLife': grant_life,
                        'freshNormalLife': new_life, 'staleOriginalReplays': 2,
                        'boundary': 'Lost after-ACK application grant, real disconnect/authenticated return; no first pose fabricated'})
        print('PASS native respawn ' + options.case, flush=True)
    except Exception as error:
        run.failed(error)
        raise


if __name__ == '__main__':
    main()
