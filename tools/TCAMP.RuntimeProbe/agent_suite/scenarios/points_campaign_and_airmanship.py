"""Scenario #17: Points System — Campaign PvE Airmanship Anti-Farm, Tiered AI, Rearm, Objectives & Co-Op UI.

Exercises Campaign Co-Op Points System rules and edge cases across 2 real headless game instances
in Mission T04 while capturing live Unity ScoreboardHUD UI:
  1. points_safe_landing_and_anti_farm : Verifies 0 free points on spawn (defend objectives baseline),
                                         anti-farm short flight (<30s -> 0), anti-farm idle flight
                                         (no participation -> 0), real Damaged Combat Return
                                         (+50 Safe Landing +50 Damaged Return = +100), and anti-farm
                                         touch-and-go (0 duplicate award).
  2. points_tiered_ai_kills_and_ff     : Tiered AI kills (Armor +40, Soft +20), AI Kill Assist (+20),
                                         and Friendly AI Kill (-150, 0 K/D).
  3. points_rearm_and_anti_farm        : Client expends real flares -> native runway Refuel & Rearm
                                         awards +30 PTS -> immediate full-ammo repeat rearm awards 0 PTS.
  4. points_objectives_and_victory     : Completing Primary Objective (DestroyArmorColumn +200) +
                                         Mission Victory (+300) awarded 1x to both connected Co-Op pilots,
                                         followed by live Co-Op TAB Scoreboard UI showcase.
"""
import time

from agent_suite.framework import CheckRegistry
from agent_suite.scenarios.campaign_pve_stress import _enter_campaign_mission, _player, _wait_all


def _score_player(scores_payload, peer_id):
    return next((p for p in (scores_payload.get('players') or []) if int(p['PeerId']) == int(peer_id)), None)


def _wait_both_scores(cluster, predicate, timeout=14.0, interval=0.3):
    deadline = time.monotonic() + timeout
    last = None
    while time.monotonic() < deadline:
        last = cluster.all_cmd('scores')
        if predicate(last):
            return last
        time.sleep(interval)
    return last


def _do_native_rearm(cluster, role):
    cluster.cmd(role, 'open_rearm')
    time.sleep(0.35)
    cluster.cmd(role, 'review_rearm', op='control', control='refill')
    time.sleep(0.4)
    st = cluster.cmd(role, 'review_rearm', op='status')
    if st.get('menuOpen'):
        try:
            cluster.cmd(role, 'review_rearm', op='control', control='resume')
        except Exception:
            pass


def run(cluster, options):
    checks = CheckRegistry()
    cluster.set_network()
    cluster.wait_ready(timeout=60)
    _enter_campaign_mission(cluster)
    time.sleep(1.5)

    # Release test physics hold on the home airfield runway so both jets rest on landing gear
    # (weight-on-wheels) and are natively eligible for runway airmanship & rearm checks!
    for role in cluster.roles:
        cluster.cmd(role, 'hold', enabled=False)

    st_ready = _wait_all(
        cluster,
        lambda s: (
            len(s['Host'].get('campaign') or []) > 0
            and len(s['Client'].get('campaign') or []) > 0
            and bool((_player(s['Client'], 2).get('aircraft') or {}).get('canRearm'))
            and bool((_player(s['Host'], 1).get('aircraft') or {}).get('canRearm'))
        ),
        timeout=25.0, interval=0.35,
    )
    host_id = int(st_ready['Host']['local'])
    client_id = int(st_ready['Client']['local'])
    time.sleep(0.8)

    cluster.telemetry_start(interval_ms=50, phase='points_campaign_setup', capacity=16000)
    capture_video = bool(getattr(options, 'capture_video', False))
    if capture_video:
        cluster.cmd('Host', 'video_capture', op='start', width=960, height=540, fps=20, captureUi=True,
                    slotOffsetRight=0.0, backDist=36.0, upDist=11.0, lookAhead=22.0, fov=56.0)
        cluster.cmd('Client', 'video_capture', op='start', width=960, height=540, fps=20, captureUi=True,
                    slotOffsetRight=0.0, backDist=36.0, upDist=11.0, lookAhead=22.0, fov=56.0)

    phase_summaries = {}
    meta, traces = {}, {}
    exp_h = 0
    exp_c = 0
    exp_h_kills = 0
    exp_c_kills = 0

    try:
        # ── Phase 1: Baseline Zero-Spawn-Bonus + Safe Landing, Damaged Return & Anti-Farm ──
        cluster.telemetry_mark('points_safe_landing_and_anti_farm')
        time.sleep(0.6)

        # 1a) Confirm initial defend/survival objectives (ProtectStaging, NoBlueLosses) did NOT hand out free spawn points!
        sc_init = cluster.all_cmd('scores')
        zero_spawn_ok = all(
            int(_score_player(sc_init[r], host_id)['Points']) == 0
            and int(_score_player(sc_init[r], client_id)['Points']) == 0
            for r in cluster.roles
        )
        checks.add('points_safe_landing_and_anti_farm.zero_free_spawn_objective_points',
                   1 if zero_spawn_ok else 0, '==', 1, 'flag',
                   phase='points_safe_landing_and_anti_farm',
                   hint=f'Initial defend objectives awarded free points on spawn! sc={sc_init}')

        # 1b) Anti-farm #1: Short flight (15s < 30s) -> must award 0 landing points!
        cluster.cmd('Host', 'points_trigger', op='seed_airborne', peer=host_id, seconds=15.0, participated=True, damaged=False)
        time.sleep(1.0)
        sc_af1 = cluster.all_cmd('scores')
        af_short_ok = all(int(_score_player(sc_af1[r], host_id)['Points']) == exp_h for r in cluster.roles)

        # 1c) Anti-farm #2: Long idle flight (35s) with ZERO combat/activity participation -> must award 0 points!
        cluster.cmd('Host', 'points_trigger', op='seed_airborne', peer=client_id, seconds=35.0, participated=False, damaged=False)
        time.sleep(1.0)
        sc_af2 = cluster.all_cmd('scores')
        af_idle_ok = all(int(_score_player(sc_af2[r], client_id)['Points']) == exp_c for r in cluster.roles)

        # 1d) Real qualifying Damaged Combat Return (>=30s, participated, combat damaged, 55% HP) on runway ->
        #     Must award +50 Safe Landing + +50 Damaged Return = +100 PTS!
        cluster.cmd('Host', 'points_trigger', op='seed_airborne', peer=host_id, seconds=36.0, participated=True, damaged=True, hpRatio=0.55)
        exp_h += 100
        sc1 = _wait_both_scores(
            cluster,
            lambda sc: all(int(_score_player(v, host_id)['Points']) == exp_h for v in sc.values()),
            timeout=10.0,
        )
        landing_ok = all(int(_score_player(sc1[r], host_id)['Points']) == exp_h for r in cluster.roles)

        # 1e) Anti-farm #3 (touch-and-go): staying on runway must NOT re-award landing points!
        time.sleep(1.4)
        sc1_dup = cluster.all_cmd('scores')
        no_dup_landing = all(int(_score_player(sc1_dup[r], host_id)['Points']) == exp_h for r in cluster.roles)

        checks.add('points_safe_landing_and_anti_farm.short_and_idle_blocked',
                   1 if (af_short_ok and af_idle_ok) else 0, '==', 1, 'flag',
                   phase='points_safe_landing_and_anti_farm',
                   hint=f'Anti-farm landing check failed: short_ok={af_short_ok}, idle_ok={af_idle_ok}')
        checks.add('points_safe_landing_and_anti_farm.damaged_return_plus_100_once',
                   1 if (landing_ok and no_dup_landing) else 0, '==', 1, 'flag',
                   phase='points_safe_landing_and_anti_farm',
                   hint=f'Damaged return landing failed: exp_h={exp_h}, actual={sc1_dup}')
        phase_summaries['points_safe_landing_and_anti_farm'] = (
            f'zeroSpawnBonus={zero_spawn_ok}, shortBlocked={af_short_ok}, idleBlocked={af_idle_ok}, '
            f'damagedReturn(+100)={landing_ok}, noDup={no_dup_landing}'
        )
        time.sleep(2.0)

        # ── Phase 2: Tiered AI Kills, AI Assist (+20) & Friendly AI Kill (-150) ──
        cluster.telemetry_mark('points_tiered_ai_kills_and_ff')
        time.sleep(0.5)

        tiers_killed = []
        ai_assist_tested = False
        for tier in ('sam', 'armor', 'soft'):
            want_assist = client_id if (not ai_assist_tested) else 0
            res = cluster.cmd('Host', 'points_trigger', op='kill_ai_by_tier',
                              tier=tier, friendly=False, killer=host_id, assist=want_assist, weapon='GAU-12')
            if not res.get('found'):
                continue
            pts = int(res['expectedPoints'])
            exp_h += pts
            exp_h_kills += 1
            if want_assist == client_id:
                exp_c += 20
                ai_assist_tested = True
            tiers_killed.append(f'{tier}:{res.get("name")}(+{pts})')
            _wait_both_scores(
                cluster,
                lambda sc, eh=exp_h, ec=exp_c: all(
                    int(_score_player(v, host_id)['Points']) == eh
                    and int(_score_player(v, client_id)['Points']) == ec
                    for v in sc.values()
                ),
                timeout=10.0,
            )
            time.sleep(1.8)

        # Friendly AI kill by Client -> must deduct -150 PTS (dropping Client to -130 negative!) and give ZERO K/D kills!
        ff_res = cluster.cmd('Host', 'points_trigger', op='kill_ai_by_tier',
                             tier='any', friendly=True, killer=client_id, assist=0, weapon='GAU-12')
        ff_tested = bool(ff_res.get('found'))
        if ff_tested:
            exp_c += int(ff_res['expectedPoints'])  # -150

        sc2 = _wait_both_scores(
            cluster,
            lambda sc: all(
                int(_score_player(v, host_id)['Points']) == exp_h
                and int(_score_player(v, host_id)['Kills']) == exp_h_kills
                and int(_score_player(v, client_id)['Points']) == exp_c
                and int(_score_player(v, client_id)['Kills']) == exp_c_kills
                for v in sc.values()
            ),
            timeout=12.0,
        )
        p2_parity = all(
            int(_score_player(sc2[r], host_id)['Points']) == exp_h
            and int(_score_player(sc2[r], host_id)['Kills']) == exp_h_kills
            and int(_score_player(sc2[r], client_id)['Points']) == exp_c
            and int(_score_player(sc2[r], client_id)['Kills']) == exp_c_kills
            for r in cluster.roles
        )
        checks.add('points_tiered_ai_kills_and_ff.tiered_ai_and_assist_synced',
                   1 if (p2_parity and len(tiers_killed) >= 2 and ai_assist_tested) else 0, '==', 1, 'flag',
                   phase='points_tiered_ai_kills_and_ff',
                   hint=f'Tiered AI/assist mismatch: tiers={tiers_killed}, exp H={exp_h}/C={exp_c}, actual={sc2}')
        checks.add('points_tiered_ai_kills_and_ff.friendly_ai_minus_150_zero_kill',
                   1 if (ff_tested and p2_parity and int(_score_player(sc2['Host'], client_id)['Kills']) == 0) else 0, '==', 1, 'flag',
                   phase='points_tiered_ai_kills_and_ff',
                   hint=f'Friendly AI penalty failed: ff_res={ff_res}, Client={_score_player(sc2["Host"], client_id)}')
        phase_summaries['points_tiered_ai_kills_and_ff'] = (
            f'tiers={tiers_killed}, ai_assist(+20)={ai_assist_tested}, ff_ai(-150, 0K)={ff_tested}, H={exp_h}, C={exp_c}'
        )
        time.sleep(2.2)

        # ── Phase 3: Runway Refuel & Rearm (+30) & Full-Ammo Anti-Farm Guard ──
        cluster.telemetry_mark('points_rearm_and_anti_farm')
        time.sleep(0.5)

        st_pre_rearm = cluster.all_cmd('status')
        flares0 = int(_player(st_pre_rearm['Host'], client_id)['aircraft']['flares'])
        epoch0 = int(_player(st_pre_rearm['Host'], client_id)['epoch'])

        # Spend 2 real flares on Client so Host canonical flares genuinely decrease!
        cluster.cmd('Client', 'countermeasure', kind='flare')
        time.sleep(0.25)
        cluster.cmd('Client', 'countermeasure', kind='flare')
        _wait_all(
            cluster,
            lambda s: int((_player(s['Host'], client_id).get('aircraft') or {}).get('flares') or 999) <= flares0 - 2,
            timeout=8.0, interval=0.25,
        )

        # Perform real native runway Refuel & Rearm #1 -> must award +30 PTS!
        _do_native_rearm(cluster, 'Client')
        exp_c += 30
        sc3 = _wait_both_scores(
            cluster,
            lambda sc: all(int(_score_player(v, client_id)['Points']) == exp_c for v in sc.values()),
            timeout=12.0,
        )
        st_post_r1 = cluster.all_cmd('status')
        epoch1 = int(_player(st_post_r1['Host'], client_id)['epoch'])
        rearm1_ok = epoch1 > epoch0 and all(int(_score_player(sc3[r], client_id)['Points']) == exp_c for r in cluster.roles)
        time.sleep(2.0)

        # Perform immediate repeat Refuel & Rearm #2 at full ammo/flares/fuel/HP -> must award 0 PTS!
        _do_native_rearm(cluster, 'Client')
        _wait_all(
            cluster,
            lambda s: int(_player(s['Host'], client_id)['epoch']) > epoch1,
            timeout=10.0, interval=0.3,
        )
        time.sleep(1.0)
        sc3_r2 = cluster.all_cmd('scores')
        rearm_antifarm_ok = all(int(_score_player(sc3_r2[r], client_id)['Points']) == exp_c for r in cluster.roles)

        checks.add('points_rearm_and_anti_farm.real_rearm_plus_30',
                   1 if rearm1_ok else 0, '==', 1, 'flag', phase='points_rearm_and_anti_farm',
                   hint=f'Real rearm +30 failed: epoch {epoch0}->{epoch1}, exp_c={exp_c}, actual={sc3}')
        checks.add('points_rearm_and_anti_farm.repeat_full_rearm_zero_pts',
                   1 if rearm_antifarm_ok else 0, '==', 1, 'flag', phase='points_rearm_and_anti_farm',
                   hint=f'Anti-farm repeat rearm awarded extra points! exp_c={exp_c}, actual={sc3_r2}')
        phase_summaries['points_rearm_and_anti_farm'] = (
            f'rearm1(+30, epoch {epoch0}->{epoch1})={rearm1_ok}, repeatFullBlocked(0)={rearm_antifarm_ok}'
        )

        # ── Phase 4a: Campaign Objective Completion (+200) & Mission Victory (+300) ──
        cluster.telemetry_mark('points_objectives_and_victory')
        time.sleep(0.5)

        obj_res = cluster.cmd('Host', 'points_trigger', op='complete_objective', primary=True)
        obj_awarded = 0
        if obj_res.get('completed'):
            obj_awarded = 200 if obj_res.get('isPrimary') else 100
            exp_h += obj_awarded
            exp_c += obj_awarded
            time.sleep(1.0)

        # If completing the primary objective did not already win the mission natively, complete mission now.
        rt_now = cluster.cmd('Host', 'campaign_runtime')
        if not rt_now.get('IsMissionComplete'):
            cluster.cmd('Host', 'points_trigger', op='complete_mission')
        exp_h += 300
        exp_c += 300
        sc4 = _wait_both_scores(
            cluster,
            lambda sc: all(
                int(_score_player(v, host_id)['Points']) == exp_h
                and int(_score_player(v, client_id)['Points']) == exp_c
                for v in sc.values()
            ),
            timeout=12.0,
        )
        obj_vic_ok = (
            obj_awarded > 0
            and all(
                int(_score_player(sc4[r], host_id)['Points']) == exp_h
                and int(_score_player(sc4[r], client_id)['Points']) == exp_c
                and int((sc4[r].get('teamPoints') or [0])[0]) == (exp_h + exp_c)
                for r in cluster.roles
            )
        )
        checks.add('points_objectives_and_victory.objective_and_victory_awarded_both_peers',
                   1 if obj_vic_ok else 0, '==', 1, 'flag', phase='points_objectives_and_victory',
                   hint=f'Objective/Victory points failed: obj={obj_res} (+{obj_awarded}), exp H={exp_h}/C={exp_c}, actual={sc4}')
        time.sleep(2.2)

        # ── Phase 4b: Open Live Co-Op TAB Scoreboard UI Showcase ──────────
        cluster.cmd('Host', 'scoreboard_ui', open=True)
        cluster.cmd('Client', 'scoreboard_ui', open=True)
        cluster.telemetry_mark('points_campaign_tab_scoreboard')
        time.sleep(4.0)
        cluster.cmd('Host', 'scoreboard_ui', open=False)
        cluster.cmd('Client', 'scoreboard_ui', open=False)
        time.sleep(0.5)
        phase_summaries['points_objectives_and_victory'] = (
            f'obj={obj_res.get("name")}(+{obj_awarded}), victory(+300), final H={exp_h}, C={exp_c}, Team={exp_h + exp_c}, parity={obj_vic_ok}'
        )
    finally:
        for r in cluster.roles:
            try:
                cluster.cmd(r, 'scoreboard_ui', open=False)
            except Exception:
                pass
        if capture_video:
            for r in cluster.roles:
                try:
                    cluster.cmd(r, 'video_capture', op='stop')
                except Exception:
                    pass
        cluster.set_network()
        meta, traces = cluster.telemetry_stop()

    return dict(
        checks=checks,
        metrics=dict(phase_summaries=phase_summaries),
        telemetry_files={r: m.get('file') for r, m in meta.items()},
    )
