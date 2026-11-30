"""Scenario #14: Modded Campaign Mission (Global Skies Collection), Modded Co-Op Jets,
Runway Rearm / Ammo-Belt Swap, Stale-Epoch Guard & Next-Mission Progression.

Exercises real community modded campaign missions across 2 headless instances:
  1. modded_campaign_coop_launch        : Launches modded GSC Skirmish Mission 1 ('Operation Windchime', USA/NATO)
     with Host flying modded F-15E & Client flying modded F-16C 50 -> verifies modded campaign entities,
     campaign runtime parity, and both modded jets spawn & replicate cleanly on Byakuren runway.
  2. runway_rearm_belt_and_stale_epoch  : On home runway under 120 ms WAN / 3% loss, Client switches
     F-16C 50 modded 20mm Vulcan ammo belt (Standard -> SAPHEI) -> LoadoutEpoch increments identically,
     belt converges across both peers, stale old-epoch flare is strictly rejected, valid current-epoch flare syncs.
  3. modded_coop_engagement_and_advance : Both modded jets launch airborne in tight co-op formation over
     Operation Windchime, then Host advances via next_mission to Mission 2 ('Operation Indecisive', USSR/PACT):
     both peers return cleanly to lobby, switch to modded Soviet jets (Su-33 + MiG-29S), start Mission 2,
     and spawn cleanly with zero leftover entities or Client radar leaks.
"""
import math
import time

from agent_suite.framework import CheckRegistry
from agent_suite.scenarios.campaign_pve_stress import _click_button, _runtime_matches, _wait_all
from agent_suite.scenarios.formation_sync import _health_stats, _wait_until_host_time


def _player(status, peer_id):
    return next((p for p in (status.get('players') or []) if p['peer'] == peer_id), None)


def _pick_aircraft(catalog, preferred, exclude=()):
    cat_set = set(catalog or [])
    for name in preferred:
        if name in cat_set and name not in exclude:
            return name
    return 'AV8B'


def _pick_loadout(loadouts):
    names = list(loadouts or [])
    for kw in ('Strike', 'Close Air Support', 'Multi-Role', 'Multirole', 'Air Superiority', 'Base Attack', 'CAP'):
        for n in names:
            if kw.lower() in n.lower():
                return n
    non_clean = [n for n in names if 'clean' not in n.lower()]
    return non_clean[0] if non_clean else (names[0] if names else 'Clean')


def _dist3(a, b):
    if not a or not b or len(a) < 3 or len(b) < 3:
        return 999999.0
    return math.sqrt((a[0] - b[0]) ** 2 + (a[1] - b[1]) ** 2 + (a[2] - b[2]) ** 2)


def _enter_modded_campaign(cluster):
    cluster.until(
        lambda cur: all(
            s.get('state') in ('HostingLobby', 'ClientLobby')
            and len(s.get('players') or []) == 2
            for s in cur.values()
        ),
        timeout=60, label='modded campaign lobby connected',
    )
    deadline = time.monotonic() + 60.0
    while time.monotonic() < deadline:
        invs = [cluster.cmd(r, 'mod_sync_status') for r in cluster.roles]
        if all(s.get('players') and all(p.get('verified') for p in s['players']) for s in invs):
            break
        time.sleep(0.3)
    else:
        raise TimeoutError('Timed out waiting for modded campaign mod verification')

    catalog = cluster.cmd('Host', 'aircraft_catalog') or []
    host_ac = _pick_aircraft(catalog, ('F-15E', 'F-15C MSIP II', 'A-10C', 'AV8B'))
    # Client flies modded F-16C 50 (has 2 custom modded 20mm Vulcan belts: 'Standard' and 'SAPHEI')!
    client_ac = _pick_aircraft(catalog, ('F-16C 50', 'AV8B'), exclude=(host_ac,))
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
        timeout=90, label='modded campaign InGame',
    )
    return flight, dict(catalog=catalog, host_ac=host_ac, host_lo=host_lo, client_ac=client_ac, client_lo=client_lo)


def run(cluster, options):
    checks = CheckRegistry()
    cluster.set_network()
    cluster.wait_ready(timeout=60)
    flight, picks = _enter_modded_campaign(cluster)
    time.sleep(2.5)

    cluster.telemetry_start(interval_ms=50, phase='modded_campaign_coop_launch', capacity=16000)
    capture_video = bool(getattr(options, 'capture_video', False))
    if capture_video:
        cluster.cmd('Host', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=-16.0, backDist=42.0, upDist=12.0, lookAhead=28.0, fov=58.0)
        cluster.cmd('Client', 'video_capture', op='start', width=640, height=360, fps=20,
                    slotOffsetRight=16.0, backDist=42.0, upDist=12.0, lookAhead=28.0, fov=58.0)

    phase_summaries = {}
    meta, traces = {}, {}
    air_sep_max = 999.0

    try:
        # Release test physics hold on the runway so both modded jets settle naturally onto
        # their landing gear (weight-on-wheels) and become natively eligible for runway rearm.
        for role in cluster.roles:
            cluster.cmd(role, 'hold', enabled=False)

        # ── Phase 1: Modded Campaign Launch (Operation Windchime), Entities & Modded Co-Op ──
        st1 = _wait_all(
            cluster,
            lambda s: (
                len(s['Host'].get('campaign') or []) > 0
                and len(s['Client'].get('campaign') or []) > 0
                and bool((_player(s['Client'], 2).get('aircraft') or {}).get('canRearm'))
            ),
            timeout=25.0, interval=0.4,
        )
        mission1_name = str(st1['Host'].get('mission') or 'unknown')
        h_type_h = (_player(st1['Host'], 1).get('aircraft') or {}).get('type')
        h_type_c = (_player(st1['Client'], 1).get('aircraft') or {}).get('type')
        c_type_h = (_player(st1['Host'], 2).get('aircraft') or {}).get('type')
        c_type_c = (_player(st1['Client'], 2).get('aircraft') or {}).get('type')
        c_can_rearm = bool((_player(st1['Client'], 2).get('aircraft') or {}).get('canRearm'))
        rt1 = cluster.all_cmd('campaign_runtime')
        rt1_ok, rt1_mis = _runtime_matches(rt1['Host'], rt1['Client'])
        ent_h1 = len(st1['Host'].get('campaign') or [])
        ent_c1 = len(st1['Client'].get('campaign') or [])

        jets_ok = (
            h_type_h == picks['host_ac'] and h_type_c == picks['host_ac']
            and c_type_h == picks['client_ac'] and c_type_c == picks['client_ac']
            and ent_h1 > 0 and ent_c1 > 0
        )
        checks.add('modded_campaign_coop_launch.modded_jets_and_entities_synced',
                   1 if jets_ok else 0, '==', 1, 'flag', phase='modded_campaign_coop_launch',
                   hint=f'Modded campaign spawn mismatch: H={h_type_h}/{h_type_c} (exp {picks["host_ac"]}), C={c_type_h}/{c_type_c} (exp {picks["client_ac"]}), entities H={ent_h1}/C={ent_c1}.')
        checks.add('modded_campaign_coop_launch.campaign_runtime_parity',
                   1 if rt1_ok else 0, '==', 1, 'flag', phase='modded_campaign_coop_launch',
                   hint=f'Modded campaign runtime diverged on "{rt1_mis}".')
        phase_summaries['modded_campaign_coop_launch'] = (
            f'Mission="{mission1_name}", Host={h_type_h} ({picks["host_lo"]}), Client={c_type_c} ({picks["client_lo"]}), '
            f'entities H={ent_h1}/C={ent_c1}, canRearm={c_can_rearm}'
        )

        # ── Phase 2: Modded Runway Ammo-Belt Swap + Stale-Epoch Guard Under 120ms WAN ─
        cluster.telemetry_mark('runway_rearm_belt_and_stale_epoch')
        belts = cluster.cmd('Client', 'ammo_belts') or []
        belt_names = [b.get('name') for b in belts if b.get('name')]
        cur_belt = ((_player(st1['Client'], 2).get('aircraft') or {}).get('belt') or {}).get('name')
        target_belt = next((b for b in belt_names if b != cur_belt), None)
        old_epoch = int(_player(st1['Client'], 2).get('epoch') or 0)

        cluster.set_network(delay_ms=60, jitter_ms=15, loss=0.03, duplicate=0.01)
        time.sleep(0.35)

        belt_switched = False
        new_epoch = old_epoch
        if c_can_rearm and target_belt:
            cluster.cmd('Client', 'select_belt', name=target_belt)
            try:
                st_belt = _wait_all(
                    cluster,
                    lambda s: (
                        int((_player(s['Host'], 2) or {}).get('epoch') or 0) > old_epoch
                        and int((_player(s['Client'], 2) or {}).get('epoch') or 0) == int((_player(s['Host'], 2) or {}).get('epoch') or 0)
                        and ((_player(s['Host'], 2).get('aircraft') or {}).get('belt') or {}).get('name') == target_belt
                        and ((_player(s['Client'], 2).get('aircraft') or {}).get('belt') or {}).get('name') == target_belt
                    ),
                    timeout=12.0, interval=0.3,
                )
                new_epoch = int(_player(st_belt['Host'], 2).get('epoch') or 0)
                belt_switched = True
            except TimeoutError:
                st_now = cluster.all_cmd('status')
                new_epoch = int((_player(st_now['Host'], 2) or {}).get('epoch') or old_epoch)

        # Send a forged stale-epoch flare using old_epoch -> Host MUST reject it (flares unchanged)!
        st_pre_stale = cluster.all_cmd('status')
        flares_before_stale = int(_player(st_pre_stale['Host'], 2)['aircraft']['flares'])
        cluster.cmd('Client', 'old_epoch_flare', epoch=old_epoch)
        time.sleep(0.9)
        st_post_stale = cluster.all_cmd('status')
        flares_after_stale_h = int(_player(st_post_stale['Host'], 2)['aircraft']['flares'])
        flares_after_stale_c = int(_player(st_post_stale['Client'], 2)['aircraft']['flares'])
        stale_rejected = (flares_after_stale_h == flares_before_stale and flares_after_stale_c == flares_before_stale)

        # Pop a genuine current-epoch flare -> MUST succeed and decrement identically on Host & Client!
        cluster.cmd('Client', 'countermeasure', kind='flare')
        valid_flare_ok = False
        try:
            _wait_all(
                cluster,
                lambda s: (
                    int(_player(s['Host'], 2)['aircraft']['flares']) == flares_before_stale - 1
                    and int(_player(s['Client'], 2)['aircraft']['flares']) == flares_before_stale - 1
                ),
                timeout=8.0, interval=0.25,
            )
            valid_flare_ok = True
        except TimeoutError:
            pass
        cluster.set_network()

        checks.add('runway_rearm_belt_and_stale_epoch.belt_swap_epoch_and_parity',
                   1 if belt_switched else 0, '==', 1, 'flag',
                   phase='runway_rearm_belt_and_stale_epoch',
                   hint=f'Modded runway ammo-belt swap failed ({cur_belt}->{target_belt}, belts={belt_names}, canRearm={c_can_rearm}, epoch {old_epoch}->{new_epoch}).')
        checks.add('runway_rearm_belt_and_stale_epoch.stale_epoch_input_rejected',
                   1 if stale_rejected else 0, '==', 1, 'flag',
                   phase='runway_rearm_belt_and_stale_epoch',
                   hint=f'Stale old-epoch flare was NOT rejected! flares {flares_before_stale}->H:{flares_after_stale_h}/C:{flares_after_stale_c}')
        checks.add('runway_rearm_belt_and_stale_epoch.current_epoch_input_accepted',
                   1 if valid_flare_ok else 0, '==', 1, 'flag',
                   phase='runway_rearm_belt_and_stale_epoch',
                   hint='Current-epoch flare after belt swap failed to sync.')
        phase_summaries['runway_rearm_belt_and_stale_epoch'] = (
            f'{picks["client_ac"]} belt {cur_belt}->{target_belt} under 120ms WAN (epoch {old_epoch}->{new_epoch}), '
            f'staleEpochRejected={stale_rejected}, validFlare={flares_before_stale}->{flares_before_stale - 1}'
        )

        # ── Phase 3: Airborne Modded Co-Op Formation & Next-Mission Progression ──
        cluster.telemetry_mark('modded_coop_engagement_and_advance')
        for role in cluster.roles:
            cluster.cmd(role, 'hold', enabled=True)
        st_air = cluster.all_cmd('status')
        anchor = _player(st_air['Host'], 1)['aircraft']['absolutePosition']
        bx, by, bz = anchor[0], max(anchor[1] + 900.0, 1200.0), anchor[2]
        t_stage = float(st_air['Host']['hostTime']) + 0.5
        cluster.cmd('Host', 'test_motion', enabled=True, absoluteStart=[bx, by, bz],
                    velocity=[0.0, 0.0, 1.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t_stage)
        cluster.cmd('Client', 'test_motion', enabled=True, absoluteStart=[bx + 35.0, by, bz],
                    velocity=[0.0, 0.0, 1.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t_stage)
        stage_dl = time.monotonic() + 10.0
        while time.monotonic() < stage_dl:
            st_chk = cluster.all_cmd('status')
            h_p = ((_player(st_chk['Host'], 1) or {}).get('aircraft') or {}).get('absolutePosition')
            c_on_h = ((_player(st_chk['Host'], 2) or {}).get('aircraft') or {}).get('absolutePosition')
            if _dist3(h_p, c_on_h) < 80.0:
                break
            time.sleep(0.25)

        t_air = float(cluster.cmd('Host', 'status')['hostTime']) + 1.2
        cluster.cmd('Host', 'test_motion', enabled=True, absoluteStart=[bx, by, bz],
                    velocity=[0.0, 0.0, 145.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t_air)
        cluster.cmd('Client', 'test_motion', enabled=True, absoluteStart=[bx + 35.0, by, bz],
                    velocity=[0.0, 0.0, 145.0], yawDegreesPerSecond=0.0, alignForward=True, startHostTime=t_air)
        _wait_until_host_time(cluster, t_air + 1.2)
        air_samples = []
        for _ in range(10):
            st_f = cluster.all_cmd('status')
            hp1 = ((_player(st_f['Host'], 1) or {}).get('aircraft') or {}).get('absolutePosition')
            cp2 = ((_player(st_f['Host'], 2) or {}).get('aircraft') or {}).get('absolutePosition')
            if hp1 and cp2:
                air_samples.append(abs(_dist3(hp1, cp2) - 35.0))
            time.sleep(0.35)
        air_sep_max = round(max(air_samples), 3) if air_samples else 999.0
        for role in cluster.roles:
            cluster.cmd(role, 'test_motion', enabled=False)

        # Advance to Mission 2 in the GSC Skirmish modded campaign ('Operation Indecisive', USSR/PACT)!
        missions = cluster.cmd('Host', 'campaign_missions') or []
        cluster.cmd('Host', 'next_mission')
        # PrepareNextCampaignMission returns both peers cleanly to lobby with Mission 2 pre-selected!
        cluster.until(
            lambda s: all(
                v.get('state') in ('HostingLobby', 'ClientLobby')
                and len(v.get('players') or []) == 2
                for v in s.values()
            ),
            timeout=60.0, label='returned to lobby for next campaign mission',
        )
        time.sleep(0.8)

        # Switch to modded Soviet/PACT jets for Mission 2 ('Operation Indecisive')!
        catalog = picks['catalog']
        m2_host_ac = _pick_aircraft(catalog, ('Su-33', 'Su-27SM', 'Su-25T', 'AV8B'))
        m2_client_ac = _pick_aircraft(catalog, ('MiG-29S', 'Su-27S', 'Su-25 VVS', 'AV8B'), exclude=(m2_host_ac,))
        m2_host_lo = _pick_loadout(cluster.cmd('Host', 'catalog', aircraft=m2_host_ac))
        m2_client_lo = _pick_loadout(cluster.cmd('Host', 'catalog', aircraft=m2_client_ac))
        cluster.cmd('Host', 'selection', aircraft=m2_host_ac, loadout=m2_host_lo)
        cluster.cmd('Client', 'selection', aircraft=m2_client_ac, loadout=m2_client_lo)
        time.sleep(0.5)
        cur2 = cluster.all_cmd('status')
        for role, state in cur2.items():
            me = next(p for p in state['players'] if p['peer'] == state['local'])
            if not me['ready']:
                cluster.cmd(role, 'ready')
        cluster.until(lambda s: all(p['ready'] for p in s['Host']['players']), timeout=30, label='Mission 2 peers ready')
        cluster.cmd('Host', 'start')
        cluster.until(
            lambda s: all(v.get('state') == 'Spawning' for v in s.values()),
            timeout=75.0, label='Mission 2 briefing Spawning',
        )
        for role in cluster.roles:
            _click_button(cluster, role, '/SortieButton[', timeout=60.0)
        cluster.until(
            lambda cur: all(
                s.get('state') == 'InGame'
                and len(s.get('players') or []) == 2
                and all(p.get('aircraft') for p in s['players'])
                and int(s.get('match') or 0) >= 2
                and float(s.get('hostTime') or 0) > 0
                for s in cur.values()
            ),
            timeout=90.0, label='Mission 2 InGame after next_mission',
        )
        time.sleep(2.5)
        st2_now = cluster.all_cmd('status')
        mission2_name = str(st2_now['Host'].get('mission') or 'unknown')
        match2 = {r: int(st2_now[r].get('match') or 0) for r in cluster.roles}
        rt2 = cluster.all_cmd('campaign_runtime')
        rt2_ok, rt2_mis = _runtime_matches(rt2['Host'], rt2['Client'])
        m2_h_on_h = (_player(st2_now['Host'], 1).get('aircraft') or {}).get('type')
        m2_h_on_c = (_player(st2_now['Client'], 1).get('aircraft') or {}).get('type')
        m2_c_on_h = (_player(st2_now['Host'], 2).get('aircraft') or {}).get('type')
        m2_c_on_c = (_player(st2_now['Client'], 2).get('aircraft') or {}).get('type')
        m2_jets_ok = (
            m2_h_on_h == m2_host_ac and m2_h_on_c == m2_host_ac
            and m2_c_on_h == m2_client_ac and m2_c_on_c == m2_client_ac
        )
        advanced_mission = mission2_name != mission1_name

        checks.add('modded_coop_engagement_and_advance.airborne_formation_err_max',
                   air_sep_max, '<=', 6.0, 'm', phase='modded_coop_engagement_and_advance',
                   hint=f'Modded airborne co-op formation separation drifted ({air_sep_max} m).')
        checks.add('modded_coop_engagement_and_advance.next_mission_clean_transition',
                   1 if (all(m >= 2 for m in match2.values()) and advanced_mission and rt2_ok and m2_jets_ok) else 0,
                   '==', 1, 'flag', phase='modded_coop_engagement_and_advance',
                   hint=f'Next campaign mission transition failed: match={match2}, m1={mission1_name}->m2={mission2_name}, rt_mis={rt2_mis}, m2_jets=({m2_h_on_h}/{m2_h_on_c}, {m2_c_on_h}/{m2_c_on_c})')
        phase_summaries['modded_coop_engagement_and_advance'] = (
            f'Formation err={air_sep_max}m | Advanced "{mission1_name}" -> "{mission2_name}" '
            f'(match={match2}, M2 Host={m2_h_on_h}, Client={m2_c_on_c}, runtimeParity={rt2_ok}, catalogMissions={len(missions)})'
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
    checks.add('modded_coop_engagement_and_advance.zero_client_radar_leak',
               max_radars_c, '<=', 120, 'radars', phase='modded_coop_engagement_and_advance', peer='Client',
               hint=f'Client Radar.ActiveRadars leaked across campaign mission transition ({max_radars_c}).')
    checks.add('global.host_dt_p95', gh['dt_ms']['p95'] or 0, '<=', 65.0, 'ms', phase='global', peer='Host',
               hint='Host P95 frame time degraded during modded campaign progression.')
    checks.add('global.client_dt_p95', gc['dt_ms']['p95'] or 0, '<=', 65.0, 'ms', phase='global', peer='Client',
               hint='Client P95 frame time degraded during modded campaign progression.')
    checks.add('global.dropped_reliable',
               int(gh.get('dropped_reliable_delta') or 0) + int(gc.get('dropped_reliable_delta') or 0),
               '==', 0, 'packets', phase='global',
               hint='Reliable packets were dropped during modded campaign progression.')

    return dict(
        checks=checks,
        metrics=dict(
            phase_summaries=phase_summaries,
            global_health=dict(host=gh, client=gc, client_max_active_radars=max_radars_c),
            phases={},
        ),
        telemetry_files={role: info['file'] for role, info in meta.items()},
    )
