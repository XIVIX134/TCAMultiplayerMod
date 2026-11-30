"""Native destroyed-source campaign callback; injected impact, no physical-flight claim.

Launch with Run.ps1 -Peers 2 -HoldAircraft -Campaign and matching empty profiles.
This driver starts the actual mission/sortie and requires native mod verification.
"""
import argparse
import hashlib
import json
import time
from pathlib import Path
from review_r3_support import ReviewRun, ROLES, player


def stock_spawn_provenance(run, mission_name):
    """Read-only stock timing provenance, after actual empty-profile verification."""
    catalog = run.save('native_campaign_catalog', run.call('Host', 'campaign_missions'))
    selected = [m for m in catalog if m.get('CampaignMissionName') == mission_name]
    if len(selected) != 1:
        return run.save('stock_spawn_provenance', {'mission': mission_name, 'catalogMatches': selected,
                                                 'note': 'No unique stock arena mapping; readiness still requires actual native targets'})
    arena = selected[0]['ArenaMissionName']
    host = next(r for r in run.receipts if r['Role'] == 'Host')
    data_root = Path(host['Directory']) / 'Arena_Data/StreamingAssets/Data/Arenas'
    paths = list(data_root.rglob(arena + '.json'))
    if len(paths) != 1:
        return run.save('stock_spawn_provenance', {'selection': selected[0], 'paths': [str(p) for p in paths],
                                                 'note': 'Stock file not uniquely available; native readiness remains authoritative'})
    path = paths[0]
    raw = path.read_bytes()
    data = json.loads(raw.decode('utf-8-sig'))
    groups = [dict(target=t['MapName'], targetFaction=t.get('Faction'), supply=t.get('Supply'),
                   faction=g.get('Faction'), vehicle=g['VehicleType'], buildSeconds=g['BuildTime'],
                   cost=g.get('Cost'), groupSize=g['GroupSize'], groupCount=g['GroupCount'])
              for t in data.get('StrategicTargets', []) for g in t.get('Groups', [])]
    return run.save('stock_spawn_provenance', {'selection': selected[0], 'stockPath': str(path),
                    'stockSha256': hashlib.sha256(raw).hexdigest(), 'playerFaction': data.get('PlayerFaction'),
                    'blueFactions': data.get('CoalitionsBlue'), 'redFactions': data.get('CoalitionsRed'),
                    'timeOfDayPasses': data.get('TimePasses'), 'groups': groups,
                    'boundary': 'Stock configuration provenance only. Native GroupSpawner uses scaled deltaTime; target readiness is measured, never inferred from elapsed wall time'})


def wait_native_sides(run, peer, life, seconds):
    deadline = time.monotonic() + seconds
    started = time.monotonic()
    timeline = []
    last_progress = -10
    latest = []
    while time.monotonic() < deadline:
        states = run.states()
        source = player(states['Host'], peer)
        assert states['Host']['state'] == 'InGame' and source['life'] == life and source['alive'], (
            'Campaign/source left the required initial flight while waiting for real targets', source)
        latest = run.call('Host', 'review_campaign', op='candidates', source=peer)
        eligible = [c for c in latest if not c['invincible'] and c['multiplier'] > 0]
        enemies = [c for c in eligible if not c['friendly']]
        friends = [c for c in eligible if c['friendly']]
        elapsed = time.monotonic() - started
        sample = {'elapsedWallSeconds': elapsed, 'nativeSimulationTime': states['Host']['simulationTime'],
                  'nativeSimulationRate': states['Host']['simulationRate'], 'candidateCount': len(latest),
                  'eligibleEnemies': len(enemies), 'eligibleFriends': len(friends),
                  'coalitions': sorted({c['coalition'] for c in latest})}
        if len(timeline) < 180:
            timeline.append(sample)
        run.save('native_spawn_wait', {'deadlineWallSeconds': seconds, 'samples': timeline,
                                      'lastCandidates': latest, 'ready': bool(enemies and friends)})
        if enemies and friends:
            run.save('native_targets', latest)
            run.save('native_runtime_at_target_readiness', run.call('Host', 'campaign_runtime'))
            return enemies, friends
        if elapsed - last_progress >= 5:
            print('Waiting for actual native campaign groups: enemies=' + str(len(enemies))
                  + ', friends=' + str(len(friends)) + ', simulationTime='
                  + str(states['Host']['simulationTime']), flush=True)
            last_progress = elapsed
        time.sleep(.75)
    raise AssertionError('Native campaign setup did not produce living enemy AND friendly primaries within '
                         + str(seconds) + 's; no credit assertion has run. See native_spawn_wait evidence.')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory')
    parser.add_argument('--expect-old', action='store_true', help='Require the frozen zero-credit failure')
    parser.add_argument('--enemy-wait-seconds', type=int, default=120,
                        help='Bounded wait for actual living enemy and friendly groups; does not alter native time/coalitions')
    options = parser.parse_args()
    if not 5 <= options.enemy_wait_seconds <= 180:
        parser.error('--enemy-wait-seconds must be between 5 and 180')
    filename = 'review-r3-campaign.json'
    if (Path(options.directory) / filename).exists():
        filename = 'review-r3-campaign-retry-' + str(time.time_ns()) + '.json'
    run = ReviewRun(options.directory, filename)
    print('Campaign evidence: ' + str(run.path), flush=True)
    try:
        states = run.start(campaign=True)
        peer = states['Client']['local']
        source_life = player(states['Host'], peer)['life']
        stock_spawn_provenance(run, states['Host']['mission'])
        enemies, friends = wait_native_sides(run, peer, source_life, options.enemy_wait_seconds)
        expected_callbacks = []
        for name, target, expected_delta in (('enemy', enemies[0], 0 if options.expect_old else 1),
                                              ('friendly', friends[0], 0)):
            before = run.states(name + '_before')
            before_review = run.reviews(name + '_review_before')
            old = player(before['Host'], peer)['aircraft']['instance']
            captured = run.save(name + '_capture', run.call('Host', 'review_campaign', op='capture', source=peer, entity=target['entity']))
            assert captured['originalLife'] == source_life and not captured['sourceUnityNull']
            run.call('Host', 'delete_replica', peer=peer)
            run.wait_value(name + '_source_destroyed', lambda: run.call('Host', 'review_campaign', op='status'),
                           lambda v: v['sourceUnityNull'] and not v['sourceReferenceNull'])
            repaired = run.until(name + '_same_life_repair', lambda ss: all(
                player(s, peer)['life'] == source_life and player(s, peer)['aircraft'] for s in ss.values())
                and player(ss['Host'], peer)['aircraft']['instance'] != old)
            result = run.save(name + '_native_fatal_callback', run.call('Host', 'review_campaign', op='hit'))
            assert result['sourceUnityNull'] and not result['sourceReferenceNull']
            assert result['fatalEvents'] == 1 and result['sameSourceReference'] and result['eventSourceUnityNull']
            assert result['causedByWeapon'] and result['eventWeapon'] == 'R3 held source'
            assert result['originalLife'] == result['currentLife'] == source_life
            assert result['afterKills'] - result['beforeKills'] == expected_delta, result
            assert result['resolved'] == (peer if expected_delta else 0), result
            expected_callbacks.append(result)
            after = run.until(name + '_canonical_score_convergence', lambda ss: all(
                player(s, peer)['kills'] == player(before['Host'], peer)['kills'] + expected_delta for s in ss.values()))
            after_review = run.reviews(name + '_review_after')
            for role in ROLES:
                assert player(after[role], peer)['deaths'] == player(before[role], peer)['deaths']
                assert after_review[role]['respawnCallbacks'] == before_review[role]['respawnCallbacks']
            # Select the source's actual team delta from the host's measured totals,
            # without assuming a coalition always maps to team index zero.
            team_deltas = [a - b for a, b in zip(after_review['Host']['teamKills'], before_review['Host']['teamKills'])]
            team_delta = expected_delta if player(before_review['Host'], peer)['team'] else 0
            assert sum(team_deltas) == team_delta and all(d >= 0 for d in team_deltas), team_deltas
            assert all(after_review[r]['teamKills'] == after_review['Host']['teamKills'] for r in ROLES)
        run.finish({'passed': True, 'expectedOldFailure': options.expect_old,
                    'nativeFatalCallbacks': len(expected_callbacks), 'sameLife': source_life,
                    'directDamageInjection': True, 'physicalProjectileFlightVerified': False})
        print('PASS native held destroyed source, exact fatal callbacks, enemy/friendly canonical scores', flush=True)
    except Exception as error:
        run.failed(error)
        raise


if __name__ == '__main__':
    main()
