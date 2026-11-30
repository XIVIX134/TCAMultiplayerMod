"""Scenario #16: Mid-Mission New-Player Join (Toggle Guard & Full Catch-Up) + Campaign Win/Fail/Retry Loop.

Exercises real 3-peer Campaign PvE session flow & mission lifecycle across Host, Client, and Observer:
  1. mid_join_toggle_and_world_catchup : Host & Client launch Match 1 (T04) while Observer is disconnected
     (brand-new entrant). Host spawns 8 craters and destroys a Red vehicle.
     - With AllowMidSessionJoin=OFF: Observer connects to lobby, verifies mods, and tries join_mission -> BLOCKED.
     - With AllowMidSessionJoin=ON: Observer joins running mission through Loading -> CatchingUp -> Spawning
       -> Sortie -> InGame with all 8 craters and exact campaign runtime parity while Host & Client keep flying.
  2. campaign_failure_and_retry        : Host sets PilotsAvailable=1 and all 3 players die -> AllPilotsLost
     Mission Failed broadcasts identically to all 3 peers. Host triggers RetryCampaignMission -> all 3 return
     cleanly to lobby with T04 selected, ready up, and launch fresh Match 2 (PilotsAvailable > 0, IsMissionComplete=False).
  3. campaign_victory_and_clean_complete : In Match 2, Host drives Red tickets to 1 and destroys a Red AI unit ->
     native ArenaMissionRuntime triggers AttritionSuccess Victory identically across all 3 peers with zero radar leaks.
"""
import time

from agent_suite.framework import CheckRegistry
from agent_suite.scenarios.campaign_pve_stress import _click_button, _runtime_matches
from agent_suite.scenarios.formation_sync import _health_stats


def _connected(status):
    return [p for p in (status.get('players') or []) if p.get('connected')]


def _live_reds(status):
    out = []
    for e in (status.get('campaign') or []):
        if e.get('coalition') != 'Red':
            continue
        eid = int(e.get('id') or 0)
        if eid <= 0:
            continue
        dmgs = e.get('damage') or []
        if dmgs and all(d.get('dead') for d in dmgs):
            continue
        out.append(e)
    return out


def _wait_roles(cluster, roles, predicate, timeout=60.0, interval=0.35, label='condition'):
    deadline = time.monotonic() + timeout
    last = None
    while time.monotonic() < deadline:
        last = {r: cluster.cmd(r, 'status') for r in roles}
        if predicate(last):
            return last
        time.sleep(interval)
    brief = {
        r: dict(
            state=(v or {}).get('state'),
            connected=len(_connected(v or {})),
            match=(v or {}).get('match'),
            canJoin=(v or {}).get('canJoinRunningMission'),
        )
        for r, v in (last or {}).items()
    }
    raise TimeoutError(f'Timed out waiting for {label}; last={brief}')


def _enter_match_1_host_client_only(cluster):
    # Wait for initial 3-peer autostart lobby, then disconnect Observer so it is a genuine
    # brand-new mid-mission entrant that never participated in Match 1.
    _wait_roles(
        cluster, ('Host', 'Client', 'Observer'),
        lambda cur: all(s.get('state') in ('HostingLobby', 'ClientLobby') for s in cur.values())
        and len(_connected(cur['Host'])) >= 2,
        timeout=75.0, label='initial lobby',
    )
    cluster.cmd('Observer', 'disconnect')
    _wait_roles(
        cluster, ('Host', 'Client', 'Observer'),
        lambda cur: cur['Host'].get('state') == 'HostingLobby'
        and cur['Client'].get('state') == 'ClientLobby'
        and cur['Observer'].get('state') in ('Disconnected', 'MainMenu', None)
        and len(_connected(cur['Host'])) == 2,
        timeout=30.0, label='Observer disconnected before Match 1',
    )

    deadline = time.monotonic() + 60.0
    while time.monotonic() < deadline:
        invs = [cluster.cmd(r, 'mod_sync_status') for r in ('Host', 'Client')]
        if all(
            s.get('players')
            and all(p.get('verified') for p in s['players'] if p.get('peer') in (1, 2))
            for s in invs
        ):
            break
        time.sleep(0.3)
    else:
        raise TimeoutError('Timed out waiting for Host/Client mod verification')

    catalog = cluster.cmd('Host', 'aircraft_catalog') or []
    host_ac = 'F-16C 50' if 'F-16C 50' in catalog else 'AV8B'
    host_lo = 'Strike' if host_ac == 'F-16C 50' else 'Close Air Support'
    cluster.cmd('Host', 'selection', aircraft=host_ac, loadout=host_lo)
    cluster.cmd('Client', 'selection', aircraft='AV8B', loadout='Close Air Support')
    time.sleep(0.4)
    for role in ('Host', 'Client'):
        st = cluster.cmd(role, 'status')
        me = next(p for p in st['players'] if p['peer'] == st['local'])
        if not me['ready']:
            cluster.cmd(role, 'ready')
    _wait_roles(
        cluster, ('Host', 'Client'),
        lambda s: all(p['ready'] for p in _connected(s['Host'])),
        timeout=30.0, label='Host & Client ready',
    )
    cluster.cmd('Host', 'start')
    _wait_roles(cluster, ('Host', 'Client'), lambda s: all(v.get('state') == 'Spawning' for v in s.values()), timeout=60.0, label='Match 1 Spawning')
    for role in ('Host', 'Client'):
        _click_button(cluster, role, '/SortieButton[', timeout=60.0)
    return _wait_roles(
        cluster, ('Host', 'Client'),
        lambda cur: all(
            s.get('state') == 'InGame'
            and len(_connected(s)) == 2
            and all(p.get('aircraft') for p in _connected(s))
            and float(s.get('hostTime') or 0) > 0
            and len(_live_reds(cur['Host'])) > 0
            for s in cur.values()
        ),
        timeout=90.0, label='Host & Client InGame Match 1 with live Red campaign entities',
    )


def run(cluster, options):
    checks = CheckRegistry()
    cluster.set_network()
    cluster.wait_ready(timeout=60)
    _enter_match_1_host_client_only(cluster)
    time.sleep(2.0)

    cluster.telemetry_start(interval_ms=50, phase='mid_join_toggle_and_world_catchup', capacity=18000)
    phase_summaries = {}
    meta, traces = {}, {}

    try:
        # ── Phase 1: Mid-Mission Join Toggle Guard & Brand-New Entrant Catch-Up ──
        cluster.telemetry_mark('mid_join_toggle_and_world_catchup')
        for role in ('Host', 'Client'):
            cluster.cmd(role, 'hold', enabled=True)

        # Mutate live Match 1 battlefield: spawn 8 canonical craters + kill a Red campaign vehicle!
        cluster.cmd('Host', 'spawn_craters', count=8)
        red_units = _live_reds(cluster.cmd('Host', 'status'))
        killed_red_id = None
        if red_units:
            killed_red_id = int(red_units[0]['id'])
            cluster.cmd('Host', 'campaign_hit', entity=killed_red_id, amount=10000)

        # Confirm Client saw the 8 craters first.
        deadline = time.monotonic() + 12.0
        while time.monotonic() < deadline:
            if int((cluster.cmd('Client', 'craters') or {}).get('active') or 0) >= 8:
                break
            time.sleep(0.3)

        # 1a. Disable AllowMidSessionJoin -> brand-new Observer MUST be blocked from joining Match 1!
        cluster.cmd('Host', 'allow_mid_join', enabled=False)
        time.sleep(0.3)
        cluster.cmd('Observer', 'join', port=17845)
        st_obs_lob = _wait_roles(
            cluster, ('Observer',),
            lambda cur: cur['Observer'].get('state') == 'ClientLobby' and cur['Observer'].get('local'),
            timeout=45.0, label='Observer connected to lobby while Match 1 running',
        )
        obs_peer = int(st_obs_lob['Observer']['local'])

        # Wait for Observer mod verification.
        v_dl = time.monotonic() + 45.0
        while time.monotonic() < v_dl:
            inv = cluster.cmd('Observer', 'mod_sync_status')
            me_mod = next((p for p in (inv.get('players') or []) if p.get('peer') == inv.get('local')), None)
            if me_mod and me_mod.get('verified'):
                break
            time.sleep(0.3)

        cluster.cmd('Observer', 'selection', aircraft='AV8B', loadout='Close Air Support')
        time.sleep(0.3)
        st_off = cluster.cmd('Observer', 'status')
        can_join_off = bool(st_off.get('canJoinRunningMission'))
        cluster.cmd('Observer', 'join_mission')
        time.sleep(2.5)
        obs_blocked_state = cluster.cmd('Observer', 'status').get('state')
        blocked_when_off = (obs_blocked_state == 'ClientLobby' and not can_join_off)
        checks.add('mid_join_toggle_and_world_catchup.blocked_when_toggle_off',
                   1 if blocked_when_off else 0, '==', 1, 'flag',
                   phase='mid_join_toggle_and_world_catchup', peer='Observer',
                   hint=f'New mid-mission entrant was NOT blocked while AllowMidSessionJoin=OFF (state={obs_blocked_state}, canJoin={can_join_off}).')

        # 1b. Enable AllowMidSessionJoin -> brand-new Observer catches up cleanly onto live Match 1!
        cluster.cmd('Host', 'allow_mid_join', enabled=True)
        _wait_roles(
            cluster, ('Observer',),
            lambda cur: bool(cur['Observer'].get('canJoinRunningMission')),
            timeout=15.0, label='Observer sees AllowMidSessionJoin=ON',
        )
        cluster.cmd('Observer', 'join_mission')
        _wait_roles(
            cluster, ('Observer',),
            lambda cur: cur['Observer'].get('state') == 'Spawning',
            timeout=75.0, label='Observer caught up to Match 1 Spawning briefing',
        )
        _click_button(cluster, 'Observer', '/SortieButton[', timeout=60.0)
        _wait_roles(
            cluster, ('Host', 'Client', 'Observer'),
            lambda cur: all(
                s.get('state') == 'InGame'
                and len(_connected(s)) == 3
                and all(p.get('aircraft') for p in _connected(s))
                and int(s.get('match') or 0) == 1
                for s in cur.values()
            ),
            timeout=90.0, label='All 3 peers InGame after Observer mid-mission join',
        )
        time.sleep(1.5)

        cr_h = int((cluster.cmd('Host', 'craters') or {}).get('active') or 0)
        cr_c = int((cluster.cmd('Client', 'craters') or {}).get('active') or 0)
        cr_o = int((cluster.cmd('Observer', 'craters') or {}).get('active') or 0)
        rt_h = cluster.cmd('Host', 'campaign_runtime')
        rt_o = cluster.cmd('Observer', 'campaign_runtime')
        rt_ho_ok, rt_ho_mis = _runtime_matches(rt_h, rt_o)
        catchup_craters_ok = (cr_h == 8 and cr_c == 8 and cr_o == 8)

        checks.add('mid_join_toggle_and_world_catchup.late_entrant_craters_synced',
                   1 if catchup_craters_ok else 0, '==', 1, 'flag',
                   phase='mid_join_toggle_and_world_catchup', peer='Observer',
                   hint=f'Late mid-mission entrant crater count mismatch: H={cr_h}, C={cr_c}, O={cr_o}.')
        checks.add('mid_join_toggle_and_world_catchup.late_entrant_campaign_runtime_parity',
                   1 if rt_ho_ok else 0, '==', 1, 'flag',
                   phase='mid_join_toggle_and_world_catchup', peer='Observer',
                   hint=f'Late mid-mission entrant campaign runtime diverged on "{rt_ho_mis}".')
        phase_summaries['mid_join_toggle_and_world_catchup'] = (
            f'ToggleOFF blocked={blocked_when_off} (peer={obs_peer}, state={obs_blocked_state}) | ToggleON admitted Observer mid-Match1: '
            f'craters H={cr_h}/C={cr_c}/O={cr_o}, runtimeParity={rt_ho_ok}, killedRed={killed_red_id}'
        )

        # ── Phase 2: Campaign Failure (All Pilots Lost) & Retry Campaign Mission ──
        cluster.telemetry_mark('campaign_failure_and_retry')
        cluster.cmd('Observer', 'hold', enabled=True)
        # Set shared pilot pool to 1, then kill all 3 connected players so PilotsAvailable hits 0 & all dead!
        cluster.cmd('Host', 'set_campaign_counts', pilots=1)
        time.sleep(0.35)
        for pid in (2, obs_peer, 1):
            cluster.cmd('Host', 'hit', peer=pid, source=pid, amount=10000)
            time.sleep(0.45)

        fail_ok = False
        fail_reasons = {}
        fail_dl = time.monotonic() + 18.0
        while time.monotonic() < fail_dl:
            rts = {r: cluster.cmd(r, 'campaign_runtime') for r in ('Host', 'Client', 'Observer')}
            fail_reasons = {r: (bool(v.get('IsMissionComplete')), int(v.get('CompletionReason') or 0), int(v.get('PilotsAvailable') or 0)) for r, v in rts.items()}
            if all(v[0] and v[1] == 5 and v[2] <= 0 for v in fail_reasons.values()):
                fail_ok = True
                break
            time.sleep(0.35)

        checks.add('campaign_failure_and_retry.all_pilots_lost_mission_failed_3way',
                   1 if fail_ok else 0, '==', 1, 'flag',
                   phase='campaign_failure_and_retry',
                   hint=f'Campaign Mission Failed (AllPilotsLost) did not converge across all 3 peers: {fail_reasons}')

        # Host triggers RetryCampaignMission -> returns all 3 cleanly to lobby with SAME mission selected -> Match 2!
        cluster.cmd('Host', 'retry_campaign')
        _wait_roles(
            cluster, ('Host', 'Client', 'Observer'),
            lambda cur: all(
                s.get('state') in ('HostingLobby', 'ClientLobby')
                and len(_connected(s)) == 3
                for s in cur.values()
            ),
            timeout=60.0, label='All 3 peers returned to lobby via RetryCampaignMission',
        )
        time.sleep(0.6)
        for role in ('Host', 'Client', 'Observer'):
            st = cluster.cmd(role, 'status')
            me = next(p for p in st['players'] if p['peer'] == st['local'])
            if not me['ready']:
                cluster.cmd(role, 'ready')
        _wait_roles(
            cluster, ('Host', 'Client', 'Observer'),
            lambda s: all(p['ready'] for p in _connected(s['Host'])),
            timeout=30.0, label='Match 2 retry peers ready',
        )
        cluster.cmd('Host', 'start')
        _wait_roles(cluster, ('Host', 'Client', 'Observer'), lambda s: all(v.get('state') == 'Spawning' for v in s.values()), timeout=75.0, label='Match 2 Spawning')
        for role in ('Host', 'Client', 'Observer'):
            _click_button(cluster, role, '/SortieButton[', timeout=60.0)
        st_m2 = _wait_roles(
            cluster, ('Host', 'Client', 'Observer'),
            lambda cur: all(
                s.get('state') == 'InGame'
                and len(_connected(s)) == 3
                and all(p.get('aircraft') for p in _connected(s))
                and int(s.get('match') or 0) == 2
                and len(_live_reds(cur['Host'])) > 0
                for s in cur.values()
            ),
            timeout=90.0, label='All 3 peers InGame Match 2 after RetryCampaignMission',
        )
        time.sleep(1.5)
        rts_m2 = {r: cluster.cmd(r, 'campaign_runtime') for r in ('Host', 'Client', 'Observer')}
        retry_clean = all(
            not bool(v.get('IsMissionComplete')) and int(v.get('PilotsAvailable') or 0) > 0
            for v in rts_m2.values()
        )
        checks.add('campaign_failure_and_retry.retry_launches_clean_match2',
                   1 if retry_clean else 0, '==', 1, 'flag',
                   phase='campaign_failure_and_retry',
                   hint=f'RetryCampaignMission did not reset Match 2 cleanly: { {r: (v.get("IsMissionComplete"), v.get("PilotsAvailable")) for r, v in rts_m2.items()} }')
        phase_summaries['campaign_failure_and_retry'] = (
            f'Match 1 Failure converged={fail_ok} ({fail_reasons}) | Retry -> Match 2 clean={retry_clean} '
            f'(pilots={rts_m2["Host"].get("PilotsAvailable")})'
        )

        # ── Phase 3: Campaign Victory (AttritionSuccess) Across All 3 Peers ──
        cluster.telemetry_mark('campaign_victory_and_clean_complete')
        red_m2 = _live_reds(st_m2['Host'])
        if not red_m2:
            raise RuntimeError('No live Red campaign unit available in Match 2 to trigger AttritionSuccess.')
        win_target_id = int(red_m2[0]['id'])
        cluster.cmd('Host', 'set_campaign_counts', ticketsRed=1)
        time.sleep(0.35)
        cluster.cmd('Host', 'campaign_hit', entity=win_target_id, amount=10000)

        win_ok = False
        win_states = {}
        win_dl = time.monotonic() + 18.0
        while time.monotonic() < win_dl:
            rts_w = {r: cluster.cmd(r, 'campaign_runtime') for r in ('Host', 'Client', 'Observer')}
            win_states = {r: (bool(v.get('IsMissionComplete')), int(v.get('CompletionReason') or 0), int(v.get('TicketsRed') or 0)) for r, v in rts_w.items()}
            # Native ArenaMissionCompleteReason: 1=PrimaryObjectivesComplete, 3=AttritionSuccess
            if all(v[0] and v[1] in (1, 3) and v[2] <= 0 for v in win_states.values()):
                win_ok = True
                break
            time.sleep(0.35)

        checks.add('campaign_victory_and_clean_complete.victory_converged_3way',
                   1 if win_ok else 0, '==', 1, 'flag',
                   phase='campaign_victory_and_clean_complete',
                   hint=f'Campaign Victory (AttritionSuccess) did not converge across all 3 peers: {win_states}')
        phase_summaries['campaign_victory_and_clean_complete'] = (
            f'Killed Red#{win_target_id} at TicketsRed=1 -> 3-way Victory={win_ok} ({win_states})'
        )
    finally:
        cluster.set_network()
        for role in cluster.roles:
            try:
                cluster.cmd(role, 'test_motion', enabled=False)
            except Exception:
                pass
        meta, traces = cluster.telemetry_stop()

    gh = _health_stats(traces['Host']['samples'])
    gc = _health_stats(traces['Client']['samples'])
    go = _health_stats(traces['Observer']['samples'])
    max_radars_c = max((int((s.get('health') or {}).get('activeRadars') or 0) for s in traces['Client']['samples']), default=0)
    max_radars_o = max((int((s.get('health') or {}).get('activeRadars') or 0) for s in traces['Observer']['samples']), default=0)
    checks.add('campaign_victory_and_clean_complete.zero_client_observer_radar_leak',
               max(max_radars_c, max_radars_o), '<=', 120, 'radars',
               phase='campaign_victory_and_clean_complete',
               hint=f'Radar leak during mid-join/retry/victory: Client={max_radars_c}, Observer={max_radars_o}.')
    checks.add('global.host_dt_p95', gh['dt_ms']['p95'] or 0, '<=', 65.0, 'ms', phase='global', peer='Host',
               hint='Host P95 frame time degraded.')
    checks.add('global.client_dt_p95', gc['dt_ms']['p95'] or 0, '<=', 65.0, 'ms', phase='global', peer='Client',
               hint='Client P95 frame time degraded.')
    checks.add('global.observer_dt_p95', go['dt_ms']['p95'] or 0, '<=', 65.0, 'ms', phase='global', peer='Observer',
               hint='Observer P95 frame time degraded.')
    checks.add('global.dropped_reliable',
               int(gh.get('dropped_reliable_delta') or 0) + int(gc.get('dropped_reliable_delta') or 0) + int(go.get('dropped_reliable_delta') or 0),
               '==', 0, 'packets', phase='global',
               hint='Reliable packets were dropped.')

    return dict(
        checks=checks,
        metrics=dict(
            phase_summaries=phase_summaries,
            global_health=dict(host=gh, client=gc, observer=go, max_radars_c=max_radars_c, max_radars_o=max_radars_o),
            phases={},
        ),
        telemetry_files={role: info['file'] for role, info in meta.items()},
    )
