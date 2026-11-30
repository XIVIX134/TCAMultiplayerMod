"""Scenario #15: AI Fighter Dogfight — AI Radar Lock RWR, AI Flares/Chaff & Kill RWR Clear.

Exercises real modded AI fighters (MiG-29S / Su-27S in GSC Skirmish 'Operation Windchime') across 2 peers:
  1. ai_fighter_radar_lock_rwr         : Red AI fighter locks Client on Host -> Client's puppet radar
     mirrors RadarActive + RadarTargetId, lighting up Client's native ThreatWarning RWR lock warning;
     unlocking immediately drops Client's RWR lock.
  2. ai_fighter_flares_chaff_and_wan   : Under 120 ms WAN / 3% loss, Red AI fighter pops defensive flares
     (both CountermeasureLauncher and direct non-launcher Flare.FireFlare fallback) and chaff ->
     all AI countermeasures replicate visually onto Client cleanly.
  3. ai_fighter_kill_rwr_clear_budget  : Red AI fighter locks Client again, then is killed -> AI dies/despawns
     identically on Host & Client, Client's RWR lock clears immediately (0 stuck threats), and Client
     Radar.ActiveRadars stays leak-free (<= 60 vs 1,800+ before).
"""
import math
import os
import time

from agent_suite.framework import CheckRegistry
from agent_suite.scenarios.campaign_pve_stress import _click_button
from agent_suite.scenarios.formation_sync import _health_stats


def _player(status, peer_id):
    return next((p for p in (status.get('players') or []) if p['peer'] == peer_id), None)


def _dist3(a, b):
    if not a or not b or len(a) < 3 or len(b) < 3:
        return 1e9
    return math.sqrt((a[0] - b[0]) ** 2 + (a[1] - b[1]) ** 2 + (a[2] - b[2]) ** 2)


def _pick_aircraft(catalog, preferred, exclude=()):
    cat_set = set(catalog or [])
    for name in preferred:
        if name in cat_set and name not in exclude:
            return name
    return 'AV8B'


def _pick_loadout(loadouts):
    names = list(loadouts or [])
    for kw in ('Air Superiority', 'Dogfight', 'CAP', 'Interceptor', 'Strike'):
        for n in names:
            if kw.lower() in n.lower():
                return n
    non_clean = [n for n in names if 'clean' not in n.lower()]
    return non_clean[0] if non_clean else (names[0] if names else 'Clean')


def _find_ai(ms_payload, entity_id):
    return next((a for a in (ms_payload.get('aiAircraft') or []) if int(a.get('entity') or 0) == entity_id), None)


def _enter_ai_fighter_campaign(cluster):
    cluster.until(
        lambda cur: all(
            s.get('state') in ('HostingLobby', 'ClientLobby')
            and len(s.get('players') or []) == 2
            for s in cur.values()
        ),
        timeout=60, label='ai fighter campaign lobby connected',
    )
    deadline = time.monotonic() + 60.0
    while time.monotonic() < deadline:
        invs = [cluster.cmd(r, 'mod_sync_status') for r in cluster.roles]
        if all(s.get('players') and all(p.get('verified') for p in s['players']) for s in invs):
            break
        time.sleep(0.3)
    else:
        raise TimeoutError('Timed out waiting for AI fighter campaign mod verification')

    catalog = cluster.cmd('Host', 'aircraft_catalog') or []
    host_ac = _pick_aircraft(catalog, ('F-15C MSIP II', 'F-15E', 'AV8B'))
    client_ac = _pick_aircraft(catalog, ('F-16C 50', 'F/A-18C', 'AV8B'), exclude=(host_ac,))
    host_lo = _pick_loadout(cluster.cmd('Host', 'catalog', aircraft=host_ac))
    client_lo = _pick_loadout(cluster.cmd('Host', 'catalog', aircraft=client_ac))

    cluster.cmd('Host', 'selection', aircraft=host_ac, loadout=host_lo)
    cluster.cmd('Client', 'selection', aircraft=client_ac, loadout=client_lo)
    time.sleep(0.4)
    cur = cluster.all_cmd('status')
    for role, state in cur.items():
        me = next(p for p in state['players'] if p['peer'] == state['local'])
        if not me['ready']:
            cluster.cmd(role, 'ready')
    cluster.until(lambda s: all(p['ready'] for p in s['Host']['players']), timeout=30, label='peers ready')
    cluster.cmd('Host', 'start')
    cluster.until(lambda s: all(v.get('state') == 'Spawning' for v in s.values()), timeout=60, label='briefing Spawning')
    for role in cluster.roles:
        _click_button(cluster, role, '/SortieButton[', timeout=60.0)
    flight = cluster.until(
        lambda cur: all(
            s.get('state') == 'InGame'
            and len(s.get('players') or []) == 2
            and all(p.get('aircraft') for p in s['players'])
            and float(s.get('hostTime') or 0) > 0
            for s in cur.values()
        ),
        timeout=90, label='ai fighter campaign InGame',
    )
    return flight, dict(host_ac=host_ac, client_ac=client_ac)


def run(cluster, options):
    checks = CheckRegistry()
    cluster.set_network()
    cluster.wait_ready(timeout=60)
    flight, picks = _enter_ai_fighter_campaign(cluster)
    time.sleep(2.5)

    for role in cluster.roles:
        cluster.cmd(role, 'hold', enabled=True)

    # Locate a live Red radar-equipped modded AI fighter synced on both Host & Client.
    ai_id = None
    ai_arch = None
    ai_pos = None
    ai_fwd = [0.0, 0.0, 1.0]
    find_dl = time.monotonic() + 35.0
    while time.monotonic() < find_dl:
        ms = cluster.all_cmd('missile_status')
        h_reds = [
            a for a in (ms['Host'].get('aiAircraft') or [])
            if a.get('coalition') == 'Red' and not a.get('destroyed')
        ]
        c_ids = {
            int(a['entity']) for a in (ms['Client'].get('aiAircraft') or [])
            if not a.get('destroyed')
        }
        common = [a for a in h_reds if int(a['entity']) in c_ids]
        if common:
            # Prefer radar-equipped fighters (MiG-29S / Su-27S) over ground-attack jets.
            common.sort(key=lambda a: (
                0 if ('MiG-29' in str(a.get('archetype')) or 'Su-27' in str(a.get('archetype'))) else 1,
                int(a['entity']),
            ))
            chosen = common[0]
            ai_id = int(chosen['entity'])
            ai_arch = str(chosen.get('archetype') or 'AI')
            ai_pos = [float(v) for v in chosen['worldPos']]
            ai_fwd = [float(v) for v in (chosen.get('forward') or [0.0, 0.0, 1.0])]
            break
        time.sleep(0.4)

    if ai_id is None:
        raise RuntimeError('No live Red AI fighter replicated across both Host and Client.')

    # Stage Client inside the Red AI fighter's forward radar cone (~1,200 m ahead)
    # and Host ~120 m off Client's wing so both cameras view the AI engagement cleanly!
    f_len = math.sqrt(ai_fwd[0] ** 2 + ai_fwd[2] ** 2) or 1.0
    fx, fz = ai_fwd[0] / f_len, ai_fwd[2] / f_len
    cx, cy, cz = ai_pos[0] + fx * 1100.0, max(ai_pos[1], 1000.0), ai_pos[2] + fz * 1100.0
    hx, hy, hz = cx - fz * 110.0, cy + 25.0, cz + fx * 110.0
    t_stage = float(cluster.cmd('Host', 'status')['hostTime']) + 0.4
    cluster.cmd('Client', 'test_motion', enabled=True, absoluteStart=[cx, cy, cz],
                velocity=[fx * 2.0, 0.0, fz * 2.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t_stage)
    cluster.cmd('Host', 'test_motion', enabled=True, absoluteStart=[hx, hy, hz],
                velocity=[fx * 2.0, 0.0, fz * 2.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t_stage)

    # Allow Host's anti-teleport gate to admit Client's cross-map staging before measuring.
    conv_dl = time.monotonic() + 26.0
    while time.monotonic() < conv_dl:
        st_c = cluster.all_cmd('status')
        p_h = ((_player(st_c['Host'], 2) or {}).get('aircraft') or {}).get('absolutePosition')
        p_c = ((_player(st_c['Client'], 2) or {}).get('aircraft') or {}).get('absolutePosition')
        if _dist3(p_h, p_c) < 120.0:
            break
        time.sleep(0.35)
    time.sleep(0.6)

    cluster.telemetry_start(interval_ms=50, phase='ai_fighter_radar_lock_rwr', capacity=14000)
    capture_video = bool(getattr(options, 'capture_video', False))
    if capture_video:
        cluster.cmd('Host', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=0.0, backDist=55.0, upDist=16.0, lookAhead=32.0, fov=62.0)
        cluster.cmd('Client', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=0.0, backDist=55.0, upDist=16.0, lookAhead=32.0, fov=62.0)

    phase_summaries = {}
    meta, traces = {}, {}

    try:
        # ── Phase 1: AI Fighter Radar Lock -> Client RWR Tone & Clean Unlock ──
        cluster.telemetry_mark('ai_fighter_radar_lock_rwr')
        # Re-read live AI position & place Client cleanly inside its nose cone if it moved.
        ms_now = cluster.all_cmd('missile_status')
        ai_now = _find_ai(ms_now['Host'], ai_id)
        if ai_now:
            ap = [float(v) for v in ai_now['worldPos']]
            af = [float(v) for v in (ai_now.get('forward') or [0.0, 0.0, 1.0])]
            fl = math.sqrt(af[0] ** 2 + af[2] ** 2) or 1.0
            nx, nz = af[0] / fl, af[2] / fl
            t_re = float(cluster.cmd('Host', 'status')['hostTime']) + 0.25
            cluster.cmd('Client', 'test_motion', enabled=True,
                        absoluteStart=[ap[0] + nx * 1100.0, max(ap[1], 1000.0), ap[2] + nz * 1100.0],
                        velocity=[nx * 2.0, 0.0, nz * 2.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t_re)
            time.sleep(0.8)

        cluster.cmd('Host', 'ai_fighter_action', entity=ai_id, op='lock_peer', peer=2)
        puppet_locked_c = False
        rwr_locked_c = False
        lock_dl = time.monotonic() + 5.0
        while time.monotonic() < lock_dl:
            ms_c = cluster.cmd('Client', 'missile_status')
            c_ai = _find_ai(ms_c, ai_id)
            if c_ai and c_ai.get('radarActive') and int(c_ai.get('radarTargetPeer') or 0) == 2:
                puppet_locked_c = True
            if int(ms_c.get('lockedThreats') or 0) >= 1:
                rwr_locked_c = True
            if puppet_locked_c and rwr_locked_c:
                break
            time.sleep(0.18)

        checks.add('ai_fighter_radar_lock_rwr.client_puppet_radar_locked',
                   1 if puppet_locked_c else 0, '==', 1, 'flag', phase='ai_fighter_radar_lock_rwr', peer='Client',
                   hint=f'Client AI fighter puppet {ai_arch}#{ai_id} failed to mirror Host radar lock onto Client.')
        checks.add('ai_fighter_radar_lock_rwr.client_rwr_lock_warning_active',
                   1 if rwr_locked_c else 0, '==', 1, 'flag', phase='ai_fighter_radar_lock_rwr', peer='Client',
                   hint=f'Client native ThreatWarning RWR did not show lock warning from AI fighter {ai_arch}#{ai_id}.')

        if os.environ.get('TCAMP_VIZ3D_MODE') in ('cadence', 'ba_cadence'):
            time.sleep(3.5)

        # Unlock AI fighter radar -> Client puppet radar and RWR must clear cleanly!
        cluster.cmd('Host', 'ai_fighter_action', entity=ai_id, op='unlock')
        rwr_cleared_unlock = False
        un_dl = time.monotonic() + 5.0
        while time.monotonic() < un_dl:
            ms_c = cluster.cmd('Client', 'missile_status')
            c_ai = _find_ai(ms_c, ai_id)
            if (not c_ai or int(c_ai.get('radarTargetPeer') or 0) == 0) and int(ms_c.get('lockedThreats') or 0) == 0:
                rwr_cleared_unlock = True
                break
            time.sleep(0.18)

        checks.add('ai_fighter_radar_lock_rwr.client_rwr_clears_on_unlock',
                   1 if rwr_cleared_unlock else 0, '==', 1, 'flag', phase='ai_fighter_radar_lock_rwr', peer='Client',
                   hint=f'Client RWR did not clear after AI fighter {ai_arch}#{ai_id} unlocked.')
        phase_summaries['ai_fighter_radar_lock_rwr'] = (
            f'AI {ai_arch}#{ai_id} locked Client: puppetLocked={puppet_locked_c}, rwrLocked={rwr_locked_c}, clearedOnUnlock={rwr_cleared_unlock}'
        )

        # ── Phase 2: AI Fighter Flares (Launcher + Direct Fallback) & Chaff Under 120ms WAN ─
        cluster.telemetry_mark('ai_fighter_flares_chaff_and_wan')
        cluster.set_network(delay_ms=60, jitter_ms=15, loss=0.03, duplicate=0.01)
        time.sleep(0.35)

        ms_pre_cm = cluster.all_cmd('missile_status')
        base_flares_c = int(ms_pre_cm['Client'].get('activeFlares') or 0)
        base_chaff_c = int(ms_pre_cm['Client'].get('activeChaff') or 0)

        # 2a. Standard AI CountermeasureLauncher.FireFlare salvo (3 flares)
        cluster.cmd('Host', 'ai_fighter_action', entity=ai_id, op='flare', count=3)
        max_flares_launcher_c = base_flares_c
        fl_dl = time.monotonic() + 4.0
        while time.monotonic() < fl_dl:
            cur_f = int(cluster.cmd('Client', 'missile_status').get('activeFlares') or 0)
            if cur_f > max_flares_launcher_c:
                max_flares_launcher_c = cur_f
            if max_flares_launcher_c >= base_flares_c + 3:
                break
            time.sleep(0.15)
        launcher_flares_ok = (max_flares_launcher_c >= base_flares_c + 3)

        # 2b. Direct non-launcher Flare.FireFlare fallback (tests host capture when _launchingCountermeasures == null!)
        pre_direct_c = int(cluster.cmd('Client', 'missile_status').get('activeFlares') or 0)
        cluster.cmd('Host', 'ai_fighter_action', entity=ai_id, op='direct_flare')
        direct_flare_ok = False
        df_dl = time.monotonic() + 4.0
        while time.monotonic() < df_dl:
            cur_f = int(cluster.cmd('Client', 'missile_status').get('activeFlares') or 0)
            if cur_f >= pre_direct_c + 1:
                direct_flare_ok = True
                break
            time.sleep(0.15)

        # 2c. AI CountermeasureLauncher.FireChaff salvo (4 chaff) on an AI jet that actually carries chaff
        # (in Global Skies Collection, Su-27S/MiG-29S have Chaff=0 while Red Su-25T / Blue F-15C have chaff > 0).
        ms_ch = cluster.cmd('Host', 'missile_status')
        chaff_candidates = [
            a for a in (ms_ch.get('aiAircraft') or [])
            if not a.get('destroyed') and int(a.get('chaff') or 0) >= 4
        ]
        chaff_candidates.sort(key=lambda a: (0 if a.get('coalition') == 'Red' else 1, int(a['entity'])))
        chaff_ai_id = int(chaff_candidates[0]['entity']) if chaff_candidates else ai_id
        chaff_ai_arch = str(chaff_candidates[0].get('archetype')) if chaff_candidates else ai_arch
        cluster.cmd('Host', 'ai_fighter_action', entity=chaff_ai_id, op='chaff', count=4)
        max_chaff_c = base_chaff_c
        ch_dl = time.monotonic() + 4.0
        while time.monotonic() < ch_dl:
            cur_ch = int(cluster.cmd('Client', 'missile_status').get('activeChaff') or 0)
            if cur_ch > max_chaff_c:
                max_chaff_c = cur_ch
            if max_chaff_c >= base_chaff_c + 3:
                break
            time.sleep(0.15)
        ai_chaff_ok = (max_chaff_c >= base_chaff_c + 3)
        if os.environ.get('TCAMP_VIZ3D_MODE') in ('cadence', 'ba_cadence'):
            time.sleep(2.5)
        cluster.set_network()

        checks.add('ai_fighter_flares_chaff_and_wan.ai_launcher_flares_synced',
                   1 if launcher_flares_ok else 0, '==', 1, 'flag', phase='ai_fighter_flares_chaff_and_wan', peer='Client',
                   hint=f'AI fighter launcher flares did not replicate to Client ({base_flares_c}->{max_flares_launcher_c}).')
        checks.add('ai_fighter_flares_chaff_and_wan.ai_direct_flare_fallback_synced',
                   1 if direct_flare_ok else 0, '==', 1, 'flag', phase='ai_fighter_flares_chaff_and_wan', peer='Client',
                   hint=f'Direct non-launcher Host AI flare did not replicate to Client (pre={pre_direct_c}).')
        checks.add('ai_fighter_flares_chaff_and_wan.ai_chaff_synced',
                   1 if ai_chaff_ok else 0, '==', 1, 'flag', phase='ai_fighter_flares_chaff_and_wan', peer='Client',
                   hint=f'AI fighter chaff on {chaff_ai_arch}#{chaff_ai_id} did not replicate to Client ({base_chaff_c}->{max_chaff_c}).')
        phase_summaries['ai_fighter_flares_chaff_and_wan'] = (
            f'WAN 120ms/3%: AI {ai_arch}#{ai_id} flares {base_flares_c}->{max_flares_launcher_c}, '
            f'directFlare={direct_flare_ok}, {chaff_ai_arch}#{chaff_ai_id} chaff {base_chaff_c}->{max_chaff_c}'
        )

        # ── Phase 3: Kill Locked AI Fighter -> Immediate RWR Clear & Zero Radar Leak ─
        cluster.telemetry_mark('ai_fighter_kill_rwr_clear_budget')
        cluster.cmd('Host', 'ai_fighter_action', entity=ai_id, op='lock_peer', peer=2)
        time.sleep(2.5 if os.environ.get('TCAMP_VIZ3D_MODE') in ('cadence', 'ba_cadence') else 0.6)
        cluster.cmd('Host', 'ai_fighter_action', entity=ai_id, op='kill', source=2)

        ai_dead_both = False
        rwr_cleared_kill = False
        kill_dl = time.monotonic() + 10.0
        while time.monotonic() < kill_dl:
            ms_k = cluster.all_cmd('missile_status')
            h_a = _find_ai(ms_k['Host'], ai_id)
            c_a = _find_ai(ms_k['Client'], ai_id)
            h_dead = (h_a is None or bool(h_a.get('destroyed')))
            c_dead = (c_a is None or bool(c_a.get('destroyed')))
            if h_dead and c_dead:
                ai_dead_both = True
            if int(ms_k['Client'].get('lockedThreats') or 0) == 0:
                rwr_cleared_kill = True
            if ai_dead_both and rwr_cleared_kill:
                break
            time.sleep(0.25)

        checks.add('ai_fighter_kill_rwr_clear_budget.ai_fighter_killed_both_peers',
                   1 if ai_dead_both else 0, '==', 1, 'flag', phase='ai_fighter_kill_rwr_clear_budget',
                   hint=f'Killed AI fighter {ai_arch}#{ai_id} did not converge as destroyed on both peers.')
        checks.add('ai_fighter_kill_rwr_clear_budget.rwr_lock_cleared_on_kill',
                   1 if rwr_cleared_kill else 0, '==', 1, 'flag', phase='ai_fighter_kill_rwr_clear_budget', peer='Client',
                   hint=f'Client RWR lock remained stuck after locked AI fighter {ai_arch}#{ai_id} was killed!')
        phase_summaries['ai_fighter_kill_rwr_clear_budget'] = (
            f'Killed locked AI {ai_arch}#{ai_id}: deadBoth={ai_dead_both}, rwrClearedOnKill={rwr_cleared_kill}'
        )
    finally:
        cluster.set_network()
        if capture_video:
            for role in ('Host', 'Client'):
                try:
                    cluster.cmd(role, 'video_capture', op='stop')
                except Exception:
                    pass
        for role in cluster.roles:
            try:
                cluster.cmd(role, 'test_motion', enabled=False)
            except Exception:
                pass
        meta, traces = cluster.telemetry_stop()

    gh = _health_stats(traces['Host']['samples'])
    gc = _health_stats(traces['Client']['samples'])
    max_radars_c = max((int((s.get('health') or {}).get('activeRadars') or 0) for s in traces['Client']['samples']), default=0)
    checks.add('ai_fighter_kill_rwr_clear_budget.zero_client_radar_leak',
               max_radars_c, '<=', 60, 'radars', phase='ai_fighter_kill_rwr_clear_budget', peer='Client',
               hint=f'Client Radar.ActiveRadars leaked during AI fighter dogfight ({max_radars_c}).')
    checks.add('global.host_dt_p95', gh['dt_ms']['p95'] or 0, '<=', 65.0, 'ms', phase='global', peer='Host',
               hint='Host P95 frame time degraded during AI fighter dogfight.')
    checks.add('global.client_dt_p95', gc['dt_ms']['p95'] or 0, '<=', 65.0, 'ms', phase='global', peer='Client',
               hint='Client P95 frame time degraded during AI fighter dogfight.')
    checks.add('global.dropped_reliable',
               int(gh.get('dropped_reliable_delta') or 0) + int(gc.get('dropped_reliable_delta') or 0),
               '==', 0, 'packets', phase='global',
               hint='Reliable packets were dropped during AI fighter dogfight.')

    return dict(
        checks=checks,
        metrics=dict(
            phase_summaries=phase_summaries,
            global_health=dict(host=gh, client=gc, client_max_active_radars=max_radars_c),
            phases={},
        ),
        telemetry_files={role: info['file'] for role, info in meta.items()},
    )
