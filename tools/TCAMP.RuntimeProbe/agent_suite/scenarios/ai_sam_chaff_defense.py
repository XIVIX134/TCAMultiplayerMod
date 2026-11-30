"""Scenario #11: AI SAM Threat Locking Client, Live SAM Launch, Chaff/Notching Defense & RWR Clear.

Exercises real Campaign PvE Air-Defense (SAM_Alley / SAM batteries) across 2 headless instances:
  1. sam_battery_replication_and_radar_budget : Live Red radar-guided SAM batteries (SA-2E / SA-8B / SA-5B1)
     materialize on both Host and Client with zero 50 Hz Radar.ActiveRadars memory/CPU leak.
  2. ai_sam_locks_and_launches_at_client      : Client enters Red SAM envelope while Host stays clear ->
     enemy SAM radar locks Client, Client RWR threat lights up, live SAM missile launches & replicates
     to both Host and Client with Client incoming-missile warning.
  3. client_chaff_defense_and_rwr_clear       : Client pulls defensive notch turn + pops 14-chaff salvo ->
     chaff materializes on both peers with ammo parity, Host & Client converge identically on SAM flight
     outcome (defeated or hit), and destroying the SAM clears Client's RWR cleanly with zero radar leaks.
"""
import math
import time

from agent_suite.framework import CheckRegistry
from agent_suite.scenarios.campaign_pve_stress import _click_button, _wait_all
from agent_suite.scenarios.formation_sync import _health_stats


def _player(status, peer_id):
    return next((p for p in (status.get('players') or []) if p['peer'] == peer_id), None)


def _dist3(a, b):
    if not a or not b:
        return 1e9
    return math.sqrt((a[0] - b[0]) ** 2 + (a[1] - b[1]) ** 2 + (a[2] - b[2]) ** 2)


def _wait_peer_converged(cluster, peer_id, max_dist=80.0, timeout=25.0):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        st = cluster.all_cmd('status')
        ph = (_player(st['Host'], peer_id) or {}).get('aircraft') or {}
        pc = (_player(st['Client'], peer_id) or {}).get('aircraft') or {}
        ah = ph.get('absolutePosition')
        ac = pc.get('absolutePosition')
        if ah and ac and _dist3(ah, ac) <= max_dist:
            return True
        time.sleep(0.35)
    return False


def _enter_sam_campaign(cluster):
    cluster.until(
        lambda cur: all(
            s.get('state') in ('HostingLobby', 'ClientLobby')
            and len(s.get('players') or []) == len(cluster.roles)
            for s in cur.values()
        ),
        timeout=60, label='sam campaign lobby connected',
    )
    deadline = time.monotonic() + 60
    while time.monotonic() < deadline:
        invs = [cluster.cmd(role, 'mod_sync_status') for role in cluster.roles]
        if all(s.get('players') and all(p.get('verified') for p in s['players']) for s in invs):
            break
        time.sleep(0.3)
    else:
        raise TimeoutError('Timed out waiting for SAM campaign mod verification')

    for role in cluster.roles:
        cluster.cmd(role, 'selection', aircraft='AV8B', loadout='Air Superiority')
    cur = cluster.all_cmd('status')
    for role, state in cur.items():
        me = next(p for p in state['players'] if p['peer'] == state['local'])
        if not me['ready']:
            cluster.cmd(role, 'ready')
    cluster.until(
        lambda s: all(p['ready'] for p in s['Host']['players']),
        timeout=30, label='sam campaign peers ready',
    )
    cluster.cmd('Host', 'start')
    cluster.until(
        lambda s: all(v.get('state') == 'Spawning' for v in s.values()),
        timeout=60, label='sam campaign briefing/Spawning',
    )
    for role in cluster.roles:
        _click_button(cluster, role, '/SortieButton[', timeout=60.0)
    return cluster.until(
        lambda cur: all(
            s.get('state') == 'InGame'
            and len(s.get('players') or []) == len(cluster.roles)
            and all(p.get('aircraft') for p in s['players'])
            and float(s.get('hostTime') or 0) > 0
            and len(s.get('campaign') or []) > 0
            for s in cur.values()
        ),
        timeout=90, label='sam campaign InGame with players and SAM sites',
    )


def run(cluster, options):
    checks = CheckRegistry()
    cluster.set_network()
    cluster.wait_ready(timeout=60)
    flight = _enter_sam_campaign(cluster)
    time.sleep(3.0)

    cluster.telemetry_start(interval_ms=50, phase='sam_setup', capacity=12000)
    capture_video = bool(getattr(options, 'capture_video', False))

    phase_summaries = {}
    meta, traces = {}, {}
    video_started = False

    try:
        for role in cluster.roles:
            cluster.cmd(role, 'hold', enabled=True)

        # ── Phase 1: SAM Battery Replication & Zero Radar Leak ─────────────
        cluster.telemetry_mark('sam_battery_replication_and_radar_budget')
        deadline = time.monotonic() + 45.0
        red_sams_h, red_sams_c = [], []
        best_sam = None
        while time.monotonic() < deadline:
            ms = cluster.all_cmd('missile_status')
            h_sites = [
                s for s in (ms['Host'].get('samSites') or [])
                if s.get('coalition') == 'Red' and not s.get('destroyed') and s.get('hasRadar')
            ]
            c_sites = [
                s for s in (ms['Client'].get('samSites') or [])
                if s.get('coalition') == 'Red' and not s.get('destroyed') and s.get('hasRadar')
            ]
            c_ids = {int(s['entity']) for s in c_sites}
            armed_common = [
                s for s in h_sites
                if int(s['entity']) in c_ids and int(s.get('launcherMissiles') or 0) > 0
            ]
            radar_common = [s for s in h_sites if int(s['entity']) in c_ids]
            red_sams_h, red_sams_c = h_sites, c_sites
            if armed_common:
                # Prefer medium/short-range rapid-response radar SAM (SA-8B / SA-6A / SA-2E) first!
                armed_common.sort(key=lambda s: (
                    0 if ('SA-8' in str(s.get('archetype')) or 'SA-6' in str(s.get('archetype'))) else 1,
                    -int(s.get('launcherMissiles') or 0),
                ))
                best_sam = armed_common[0]
                break
            if radar_common and time.monotonic() > deadline - 10.0:
                best_sam = radar_common[0]
                break
            time.sleep(0.5)

        checks.add('sam_battery_replication_and_radar_budget.red_sam_sites_synced',
                   1 if (best_sam is not None and len(red_sams_h) >= 1 and len(red_sams_c) >= 1) else 0,
                   '==', 1, 'flag', phase='sam_battery_replication_and_radar_budget',
                   hint=f'No live Red radar-guided SAM site synced across both peers (H={len(red_sams_h)}, C={len(red_sams_c)}).')
        if best_sam is None:
            raise RuntimeError('No live Red radar-guided SAM battery available in mission.')

        sam_id = int(best_sam['entity'])
        sam_arch = str(best_sam.get('archetype') or 'SAM')
        sam_x, sam_y, sam_z = [float(v) for v in best_sam['worldPos']]
        phase_summaries['sam_battery_replication_and_radar_budget'] = (
            f'Red radar SAMs H={len(red_sams_h)}/C={len(red_sams_c)}, target={sam_arch}#{sam_id} '
            f'(missiles={best_sam.get("launcherMissiles")})'
        )

        # Stage both aircraft cleanly into the SAM operating area and wait for Host's
        # anti-teleport travel budget (2000 m/s) to admit Client's staged position BEFORE
        # starting the live SAM engagement clock (and video recording)!
        # Keep Host parked low on the home runway (below radar horizon, 37 km away) so the
        # long-range Red SAM batteries (SA-8B, SA-6C, SA-10A, SA-5B1) cannot lock Host and
        # exclusively engage Client as Client flies into their envelope!
        st_stage = cluster.all_cmd('status')
        t_stage = float(st_stage['Host'].get('hostTime') or 0.0) + 0.5
        start_x, start_y, start_z = sam_x - 5200.0, sam_y + 2100.0, sam_z - 4200.0
        cluster.cmd('Client', 'test_motion', enabled=True,
                    absoluteStart=[start_x, start_y, start_z],
                    velocity=[0.0, 0.0, 1.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t_stage)
        _wait_peer_converged(cluster, 2, max_dist=120.0, timeout=28.0)

        if capture_video:
            cluster.cmd('Host', 'video_capture', op='start', width=640, height=360, fps=20,
                        slotOffsetRight=0.0, backDist=42.0, upDist=12.0, lookAhead=32.0, fov=58.0)
            cluster.cmd('Client', 'video_capture', op='start', width=640, height=360, fps=20,
                        slotOffsetRight=0.0, backDist=42.0, upDist=12.0, lookAhead=32.0, fov=58.0)
            video_started = True

        # ── Phase 2: Client Enters SAM Envelope -> RWR Lock & Live Launch ──
        cluster.telemetry_mark('ai_sam_locks_and_launches_at_client')
        st_now = cluster.all_cmd('status')
        c_chaff_before = int(_player(st_now['Client'], 2)['aircraft']['chaff'])
        c_hp_before = int(_player(st_now['Client'], 2)['aircraft']['hp'])
        t_start = float(st_now['Host'].get('hostTime') or 0.0) + 0.5
        # Client flies smoothly from the staged entry point straight into SA-8B / SA-6C / SA-10A envelope
        # at 2,000 m AGL (above Shilka AAA ceiling, right in radar SAM sweet spot!).
        cluster.cmd('Client', 'test_motion', enabled=True,
                    absoluteStart=[start_x, start_y, start_z],
                    velocity=[140.0, 0.0, 120.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t_start)

        sam_locked_client = False
        client_rwr_locked = False
        sam_launched_h = False
        sam_launched_c = False
        client_rwr_incoming = False
        chaff_popped = 0
        max_chaff_h = 0
        max_chaff_c = 0
        sam_spoofed_or_evaded = False
        sam_missile_name = None
        last_chaff_t = 0.0
        turn_evade_started = False
        seen_all_missiles = set()
        seen_sam_locks = set()

        engage_deadline = time.monotonic() + 28.0
        post_launch_deadline = None

        while time.monotonic() < engage_deadline:
            ms = cluster.all_cmd('missile_status')
            for m in (ms['Host'].get('launched') or []):
                seen_all_missiles.add((m.get('name'), int(m.get('ownshipPeer') or 0), int(m.get('targetPeer') or 0), bool(m.get('isTracking'))))
            for s in (ms['Host'].get('samSites') or []):
                if s.get('coalition') == 'Red' and int(s.get('radarTargetPeer') or 0) == 2:
                    seen_sam_locks.add(f'{s.get("archetype")}#{s.get("entity")}(m={s.get("launcherMissiles")},{s.get("mode")})')
            h_sam_now = next((s for s in (ms['Host'].get('samSites') or []) if int(s.get('radarTargetPeer') or 0) == 2), None)
            if h_sam_now is not None:
                sam_locked_client = True
                sam_id = int(h_sam_now['entity'])
                sam_arch = str(h_sam_now.get('archetype') or sam_arch)
            if int(ms['Client'].get('lockedThreats') or 0) >= 1:
                client_rwr_locked = True
            if bool(ms['Client'].get('hasIncomingMissiles')):
                client_rwr_incoming = True

            # Require a genuine AI-launched SAM missile specifically targeting Client (targetPeer == 2)!
            h_sams_air = [
                m for m in (ms['Host'].get('launched') or [])
                if int(m.get('ownshipPeer') or 0) == 0 and not m.get('hasExploded')
                and int(m.get('targetPeer') or 0) == 2
            ]
            c_sams_air = [
                m for m in (ms['Client'].get('launched') or [])
                if int(m.get('ownshipPeer') or 0) == 0 and not m.get('hasExploded')
                and int(m.get('targetPeer') or 0) == 2
            ]
            if h_sams_air:
                sam_launched_h = True
                sam_missile_name = str(h_sams_air[-1].get('name') or 'SAM')
                if post_launch_deadline is None:
                    cluster.telemetry_mark('client_chaff_defense_and_rwr_clear')
                    post_launch_deadline = time.monotonic() + 12.0
            if c_sams_air:
                sam_launched_c = True

            max_chaff_h = max(max_chaff_h, int(ms['Host'].get('activeChaff') or 0))
            max_chaff_c = max(max_chaff_c, int(ms['Client'].get('activeChaff') or 0))

            # Once SAM launches (or locks for >3s), trigger Client defensive chaff + hard break turn!
            now = time.monotonic()
            if sam_launched_h:
                if not turn_evade_started:
                    turn_evade_started = True
                    try:
                        cluster.cmd('Client', 'test_motion', enabled=True, velocity=[155.0, 15.0, 20.0],
                                    yawDegreesPerSecond=18.0, alignForward=True)
                    except Exception:
                        pass
                if chaff_popped < 12 and (now - last_chaff_t) >= 0.18:
                    try:
                        cluster.cmd('Client', 'countermeasure', kind='chaff')
                        chaff_popped += 1
                        last_chaff_t = now
                    except Exception:
                        pass
                if post_launch_deadline is not None and (now >= post_launch_deadline or (chaff_popped >= 6 and not h_sams_air and not c_sams_air)):
                    break
            time.sleep(0.16)

        # If no SAM launched during Phase 2, still exercise Client chaff replication cleanly for Phase 3!
        if chaff_popped == 0:
            cluster.telemetry_mark('client_chaff_defense_and_rwr_clear')
            for _ in range(6):
                try:
                    cluster.cmd('Client', 'countermeasure', kind='chaff')
                    chaff_popped += 1
                except Exception:
                    pass
                time.sleep(0.18)
                ms_c = cluster.all_cmd('missile_status')
                max_chaff_h = max(max_chaff_h, int(ms_c['Host'].get('activeChaff') or 0))
                max_chaff_c = max(max_chaff_c, int(ms_c['Client'].get('activeChaff') or 0))

        time.sleep(0.6)
        st_post_sam = _wait_all(
            cluster,
            lambda st: (
                bool((_player(st['Host'], 2) or {}).get('alive')) == bool((_player(st['Client'], 2) or {}).get('alive'))
                and (
                    (not (_player(st['Host'], 2) or {}).get('alive'))
                    or int((_player(st['Host'], 2).get('aircraft') or {}).get('hp') or -1)
                       == int((_player(st['Client'], 2).get('aircraft') or {}).get('hp') or -2)
                )
            ),
            timeout=8.0, interval=0.3,
        )
        c_alive_h = bool((_player(st_post_sam['Host'], 2) or {}).get('alive'))
        c_alive_c = bool((_player(st_post_sam['Client'], 2) or {}).get('alive'))
        c_hp_h = int((_player(st_post_sam['Host'], 2).get('aircraft') or {}).get('hp') or 0) if c_alive_h else 0
        c_hp_c = int((_player(st_post_sam['Client'], 2).get('aircraft') or {}).get('hp') or 0) if c_alive_c else 0
        c_chaff_h = int((_player(st_post_sam['Host'], 2).get('aircraft') or {}).get('chaff') or 0) if c_alive_h else -1
        c_chaff_c = int((_player(st_post_sam['Client'], 2).get('aircraft') or {}).get('chaff') or 0) if c_alive_c else -1
        sam_spoofed_or_evaded = (c_alive_h and c_hp_h == c_hp_before)

        # Now destroy ALL active Red radar SAM sites (testing VehicleWeaponPresentation.DeactivateAllRadars
        # across the entire 20-battery IADS) & wait for remaining in-flight SAMs to clear -> Client RWR must go 0!
        ms_kill = cluster.cmd('Host', 'missile_status')
        for s in (ms_kill.get('samSites') or []):
            if s.get('coalition') == 'Red' and not s.get('destroyed'):
                try:
                    cluster.cmd('Host', 'campaign_hit', entity=int(s['entity']), amount=100000)
                except Exception:
                    pass
        rwr_cleared = False
        clr_deadline = time.monotonic() + 14.0
        while time.monotonic() < clr_deadline:
            ms_clr = cluster.cmd('Client', 'missile_status')
            if int(ms_clr.get('lockedThreats') or 0) == 0 and not bool(ms_clr.get('hasIncomingMissiles')):
                rwr_cleared = True
                break
            time.sleep(0.35)

        checks.add('ai_sam_locks_and_launches_at_client.sam_locked_client_and_rwr_lit',
                   1 if (sam_locked_client and client_rwr_locked) else 0, '==', 1, 'flag',
                   phase='ai_sam_locks_and_launches_at_client',
                   hint=f'Red SAM did not lock Client and light Client RWR (samLocked={sam_locked_client}, clientRwr={client_rwr_locked}).')
        checks.add('ai_sam_locks_and_launches_at_client.sam_missile_replicated_both_peers',
                   1 if (sam_launched_h and sam_launched_c) else 0, '==', 1, 'flag',
                   phase='ai_sam_locks_and_launches_at_client',
                   hint=f'Red SAM missile launch did not replicate to both peers (H={sam_launched_h}, C={sam_launched_c}, rwrIncoming={client_rwr_incoming}).')
        checks.add('client_chaff_defense_and_rwr_clear.chaff_materialized_and_ammo_parity',
                   1 if (max_chaff_h >= 1 and max_chaff_c >= 1 and (not c_alive_h or (c_chaff_h == c_chaff_c and c_chaff_c < c_chaff_before))) else 0,
                   '==', 1, 'flag', phase='client_chaff_defense_and_rwr_clear',
                   hint=f'Client defensive chaff did not materialize/sync cleanly (maxChaff H={max_chaff_h}/C={max_chaff_c}, ammo {c_chaff_before}->H:{c_chaff_h}/C:{c_chaff_c}).')
        checks.add('client_chaff_defense_and_rwr_clear.outcome_damage_parity',
                   1 if (c_alive_h == c_alive_c and c_hp_h == c_hp_c) else 0, '==', 1, 'flag',
                   phase='client_chaff_defense_and_rwr_clear',
                   hint=f'Host & Client disagreed on SAM combat outcome (alive H:{c_alive_h}/C:{c_alive_c}, HP H:{c_hp_h}/C:{c_hp_c}).')
        checks.add('client_chaff_defense_and_rwr_clear.rwr_cleared_after_sam_destroyed',
                   1 if rwr_cleared else 0, '==', 1, 'flag',
                   phase='client_chaff_defense_and_rwr_clear', peer='Client',
                   hint='Client RWR stayed stuck ON after SAM battery destruction/egress!')

        phase_summaries['ai_sam_locks_and_launches_at_client'] = (
            f'{sam_arch}#{sam_id} lockedClient={sam_locked_client}, clientRWR={client_rwr_locked}, '
            f'missile={sam_missile_name} (H={sam_launched_h}/C={sam_launched_c}, rwrIncoming={client_rwr_incoming}), '
            f'locks={sorted(seen_sam_locks)[:6]}, allLaunched={sorted(seen_all_missiles)[:8]}'
        )
        phase_summaries['client_chaff_defense_and_rwr_clear'] = (
            f'chaff popped={chaff_popped} (maxActive H={max_chaff_h}/C={max_chaff_c}, ammo {c_chaff_before}->{c_chaff_h}/{c_chaff_c}), '
            f'evaded={sam_spoofed_or_evaded}, Client HP {c_hp_before}->H:{c_hp_h}/C:{c_hp_c}, rwrCleared={rwr_cleared}'
        )
    finally:
        cluster.set_network()
        if capture_video and video_started:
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
    checks.add('sam_battery_replication_and_radar_budget.zero_client_radar_leak',
               max_radars_c, '<=', 120, 'radars', phase='sam_battery_replication_and_radar_budget', peer='Client',
               hint=f'Client Radar.ActiveRadars leaked up to {max_radars_c} (50 Hz SetActive bug!).')
    checks.add('global.host_dt_p95', gh['dt_ms']['p95'] or 0, '<=', 65.0, 'ms', phase='global', peer='Host',
               hint='Host P95 frame time degraded during ai_sam_chaff_defense.')
    checks.add('global.client_dt_p95', gc['dt_ms']['p95'] or 0, '<=', 65.0, 'ms', phase='global', peer='Client',
               hint='Client P95 frame time degraded during ai_sam_chaff_defense.')
    checks.add('global.dropped_reliable',
               int(gh.get('dropped_reliable_delta') or 0) + int(gc.get('dropped_reliable_delta') or 0),
               '==', 0, 'packets', phase='global',
               hint='Reliable packets were dropped during ai_sam_chaff_defense.')

    return dict(
        checks=checks,
        metrics=dict(
            phase_summaries=phase_summaries,
            global_health=dict(host=gh, client=gc, client_max_active_radars=max_radars_c),
            phases={},
        ),
        telemetry_files={role: info['file'] for role, info in meta.items()},
    )
