"""Compose synchronized side-by-side Host vs Client MP4 video with live telemetry HUD."""
import bisect
import json
import math
import os
import shutil
import subprocess
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

from agent_suite.framework import decompose_offset, vec_sub


PHASE_STYLE = {
    'warmup': ('STAGING 30m FORMATION', 'Clean LAN (0 ms, 0% loss)', (59, 130, 246)),
    'straight_cruise_clean': ('PHASE 1: STRAIGHT CRUISE (150 m/s)', 'Clean LAN (0 ms, 0% loss)', (34, 197, 94)),
    'turn_setup': ('PHASE 2: ENTERING COORDINATED TURN', 'Clean LAN (0 ms, 0% loss)', (14, 165, 233)),
    'coordinated_turn_clean': ('PHASE 2: COORDINATED TURN (+4 deg/s)', 'Clean LAN (0 ms, 0% loss)', (6, 182, 212)),
    'break_reversal_setup': ('PHASE 2b: ENTERING HARD BREAK REVERSAL', 'Clean LAN (0 ms, 0% loss)', (168, 85, 247)),
    'sharp_break_reversal_clean': ('PHASE 2b: HARD BREAK REVERSAL (-12 deg/s, 3.2G)', 'Clean LAN (0 ms, 0% loss)', (192, 38, 211)),
    'origin_setup': ('PHASE 3: ORIGIN SHIFT LEG (160 m/s)', 'Clean LAN (0 ms, 0% loss)', (245, 158, 11)),
    'origin_shift_crossing': ('PHASE 3: FLOATING ORIGIN CROSSING (1,000 m)', 'Clean LAN (0 ms, 0% loss)', (245, 158, 11)),
    'wan_jitter_loss': ('PHASE 4: BAD INTERNET (WAN CHAOS)', '180 ms RTT | +/-25 ms Jitter | 5% Loss | 2% Dup', (249, 115, 22)),
    'blackout_outage': ('PHASE 5a: COMPLETE UDP BLACKOUT (3.0 s)', '100% PACKET LOSS', (239, 68, 68)),
    'blackout_recovery': ('PHASE 5b: BLACKOUT RECOVERY', 'Link Restored (0% loss)', (16, 185, 129)),
    # Scenario 2: maneuver_stress
    'climb_vertical_sync': ('PHASE 1a: STEEP 3D CLIMB (+55 m/s vy)', 'Clean LAN (0 ms, 0% loss)', (34, 197, 94)),
    'dive_vertical_sync': ('PHASE 1b: STEEP 3D DIVE (-55 m/s vy)', 'Clean LAN (0 ms, 0% loss)', (14, 165, 233)),
    'speed_surge_and_brake': ('PHASE 2: SPEED SURGE & AIRBRAKE (90<->230 m/s)', 'Clean LAN (0 ms, 0% loss)', (168, 85, 247)),
    'extreme_wan_wifi_chaos': ('PHASE 3: EXTREME WAN (260 ms RTT | 10% Loss)', '260 ms RTT | +/-45 ms Jitter | 10% Loss | 4% Dup', (239, 68, 68)),
    'asymmetric_fps_throttle': ('PHASE 4: ASYMMETRIC FPS (Host 60 vs Client 15 fps)', 'Clean LAN (Client Throttled 15 FPS)', (245, 158, 11)),
    'head_on_split': ('PHASE 5a: SEPARATING FOR HEAD-ON PASS', 'Clean LAN (0 ms, 0% loss)', (100, 116, 139)),
    'mach1_head_on_crossing': ('PHASE 5b: MACH 1.2 HEAD-ON PASS (400 m/s CLOSING)', 'Clean LAN (25.0 m Lateral Offset)', (236, 72, 153)),
    # Scenario 3: dogfight_combat
    'combat_setup': ('STAGING DOGFIGHT ARENA', 'Clean LAN (0 ms, 0% loss)', (59, 130, 246)),
    'gun_burst_authority_clean': ('PHASE 1: 25mm CANNON BURSTS & BULLET AUTHORITY', 'Clean LAN (0 ms, 0% loss)', (34, 197, 94)),
    'weapons_countermeasures_wan_loss': ('PHASE 2: FLARES, CHAFF & MISSILE LAUNCH UNDER WAN', '160 ms RTT | +/-25 ms Jitter | 8% Loss', (249, 115, 22)),
    'tamper_and_replica_self_heal': ('PHASE 3: TAMPER PROTECTION & REPLICA SELF-HEAL', 'Host Canonical Repair Verification', (168, 85, 247)),
    'lethal_kill_eject_respawn_epoch': ('PHASE 4: LETHAL KILL, EJECTION & FRESH RESPAWN LIFE', 'Authoritative Score + LifeId Epoch', (239, 68, 68)),
    'post_respawn_flight_sync': ('PHASE 5: POST-RESPAWN 30m FORMATION FLIGHT', 'Clean LAN (New Aircraft LifeId)', (16, 185, 129)),
    # Scenario 4: campaign_pve_stress
    'campaign_world_parity': ('PHASE 1: DYNAMIC CAMPAIGN PvE LAUNCH (MISSION T04)', 'Clean LAN (450+ World & PvE Objects)', (59, 130, 246)),
    'pve_damage_repair_and_attrition_wan': ('PHASE 2: PvE VEHICLE DAMAGE, SELF-HEAL & ATTRITION', '160 ms RTT | +/-25 ms Jitter | 6% Loss', (249, 115, 22)),
    'campaign_flight_clean_origin': ('PHASE 3a: CAMPAIGN FORMATION + FLOATING ORIGIN SHIFT', 'Clean LAN Over Live PvE Battlefield', (34, 197, 94)),
    'campaign_flight_wan': ('PHASE 3b: CAMPAIGN FORMATION UNDER WAN CHAOS', '180 ms RTT | +/-25 ms Jitter | 5% Loss', (245, 158, 11)),
    'campaign_blackout': ('PHASE 3c: COMPLETE UDP BLACKOUT OVER PvE WORLD (2.5 s)', '100% PACKET LOSS', (239, 68, 68)),
    'campaign_blackout_recovery': ('PHASE 3d: POST-BLACKOUT CONVERGENCE & RUNTIME PARITY', 'Link Restored (0% loss)', (16, 185, 129)),
    'sortie_end_and_mission_replay': ('PHASE 4: END-SORTIE, RE-SORTIE & FULL MISSION REPLAY', 'Clean Teardown -> Fresh Match 2', (168, 85, 247)),
    # Scenario 5: reconnect_and_rematch
    'match1_setup': ('STAGING MATCH 1 FORMATION', 'Clean LAN (0 ms, 0% loss)', (59, 130, 246)),
    'match1_combat_state_seed': ('PHASE 1: MATCH 1 DAMAGE (370 HP) & AMMO SPEND', 'Seeding Canonical Pilot State', (245, 158, 11)),
    'mid_match_disconnect_reconnect': ('PHASE 2: DISCONNECT -> RECONNECT SAME MATCH & LIFE', 'AllowMidJoin=OFF | Preserves 370 HP & Ammo', (239, 68, 68)),
    'return_to_lobby_clean_teardown': ('PHASE 3: RETURN TO LOBBY & ZERO-LEAK TEARDOWN', '0 Zombie Jets | 0 Stale Records', (168, 85, 247)),
    'match2_fresh_rematch_isolation': ('PHASE 4: FRESH MATCH 2 REMATCH (500 HP & FULL AMMO)', 'Clean LAN (Zero Match 1 Residue)', (34, 197, 94)),
    # Scenario 6: world_combat_systems
    'world_systems_setup': ('STAGING WORLD COMBAT SYSTEMS', 'Clean LAN (0 ms, 0% loss)', (59, 130, 246)),
    'radar_lock_rwr_and_stale_life': ('PHASE 1: RADAR LOCK, RWR SYNC & STALE-LIFE REJECT', 'Authoritative Radar & RWR Lifecycle', (14, 165, 233)),
    'map_building_destruction_and_craters': ('PHASE 2: MAP BUILDING DESTRUCTION & 12 CRATERS', 'Canonical World Geometry & Crater Sync', (245, 158, 11)),
    'online_fairness_preferences_guard': ('PHASE 3: ONLINE FAIRNESS GUARD (SP CHEAT BLOCKED)', 'Host Enforces Real Ammo & Damage Rules', (168, 85, 247)),
    'intercontinental_wan_280ms_arq_sync': ('PHASE 4: 280 ms INTERCONTINENTAL WAN + 4% LOSS', '280 ms RTT | +/-25 ms Jitter | 4% Loss | 5% Dup', (239, 68, 68)),
    # Scenario 7: missile_guidance_and_flares
    'missile_setup': ('STAGING MISSILE & FLARE RANGE', 'Clean LAN (0 ms, 0% loss)', (59, 130, 246)),
    'ir_signature_and_seeker_lock': ('PHASE 1: IR HEAT SIGNATURE & AIM-9L SEEKER LOCK', 'Remote Engine/Afterburner/Radar Signature Sync', (14, 165, 233)),
    'aim9l_live_tracking_and_hit_h2c': ('PHASE 2: AIM-9L LIVE TRACKING & PROXIMITY HIT', 'Host -> Turning Client (1,150 m, No Flares)', (34, 197, 94)),
    'aim9l_flare_decoy_and_rwr_clear': ('PHASE 3: DEFENSIVE FLARES SPOOF AIM-9L + RWR CLEAR', 'Client Pops Flare Salvo -> Missile Defeated (0 DMG)', (245, 158, 11)),
    'client_aim9l_wan_160ms_tracking_hit': ('PHASE 4: CLIENT AIM-9L UNDER 160 ms WAN + 4% LOSS', '160 ms RTT | +/-20 ms Jitter | 4% Loss | 2% Dup', (249, 115, 22)),
    'aim7e_sarh_radar_guidance_and_break': ('PHASE 5: AIM-7E RADAR MISSILE & MID-FLIGHT LOCK BREAK', 'SARH Guidance Drops Cleanly on Radar Unlock', (168, 85, 247)),
    # Scenario 8: gun_ballistics_and_range
    'gun_setup': ('STAGING 25 mm GAU-12 BALLISTICS RANGE', 'Clean LAN (0 ms, 0% loss)', (59, 130, 246)),
    'gau12_25mm_catalog_and_close_200m': ('PHASE 1: 25 mm GAU-12 CLOSE RANGE (200 m BOTH WAYS)', '1,300 m/s Muzzle Velocity | HE + AP Belt', (34, 197, 94)),
    'medium_range_650m_ballistic_drop': ('PHASE 2: 25 mm MEDIUM RANGE (650 m GRAVITY DROP)', 'Client -> Host Ballistic Arc Compensation', (14, 165, 233)),
    'long_range_1200m_and_he_ap_cutoffs': ('PHASE 3: 1,200 m HIT | 1,850 m HE SHORT vs AP HIT | 2,900 m MAX', 'Native HE (1,690 m) vs AP (2,470 m) Range Envelopes', (245, 158, 11)),
    'moving_target_180ms_vel_inheritance': ('PHASE 4: 180 m/s MOVING TARGET VELOCITY INHERITANCE', '300 m Trail at 350 kt -> Real Moving Cannon Hits', (168, 85, 247)),
    'high_g_sustained_burst_160ms_wan': ('PHASE 5: HIGH-G 12 deg/s BURST UNDER 160 ms WAN', '160 ms RTT | +/-20 ms Jitter | 4% Loss | Rapid Fire', (239, 68, 68)),
    # Scenario 9: three_peer_mixed_wan
    'three_peer_setup': ('STAGING 3-PEER MIXED-WAN COMBAT', 'Host + Client + Observer Joining 3-Ship Formation', (59, 130, 246)),
    'three_ship_echelon_clean': ('PHASE 1: 3-SHIP V-FORMATION (ALL 6 PAIRWISE VIEWS)', 'Clean 130 m/s Cruise — Host Lead, Client -35m, Observer +35m', (34, 197, 94)),
    'mixed_wan_isolation_fairness': ('PHASE 2: MIXED-WAN FAIRNESS ISOLATION', 'Client 16 ms Fiber vs Observer 220 ms / 6% Loss Simultaneously', (245, 158, 11)),
    'third_party_p2p_combat_and_scores': ('PHASE 3: 3RD-PARTY AIM-9L + 25 mm KILL', 'Client Shoots Observer While Host Watches + 3-Way Scoreboard', (239, 68, 68)),
    'mid_fight_drop_rejoin_3p': ('PHASE 4: MID-FIGHT DROP & REJOIN (3 PEERS)', 'Observer Drops & Rejoins While Host+Client Keep Flying', (168, 85, 247)),
    # Scenario 10: air_to_ground_ordnance
    'a2g_setup': ('STAGING AIR-TO-GROUND STRIKE (MISSION T04)', 'Armored USSR Convoy Active on Ground', (59, 130, 246)),
    'host_bomb_drop_crater_and_splash': ('PHASE 1: HOST BOMB / CLUSTER DROP & CRATERS', 'Live Drop Onto Enemy Armor -> Bomblets, Splash & Craters', (34, 197, 94)),
    'client_a2g_ordnance_and_bomblets_wan': ('PHASE 2: CLIENT A2G CLUSTER DROP (120 ms WAN)', '3% Loss -> Submunition Bomblets, Craters & Kill Parity', (245, 158, 11)),
    'client_25mm_ap_ground_strafing': ('PHASE 3: CLIENT 25 mm AP ARMOR STRAFING RUN', 'Diving 25 mm AP Cannon Burst -> Ground Kill & Ticket Parity', (239, 68, 68)),
    # Scenario 11: ai_sam_chaff_defense
    'sam_setup': ('STAGING AI SAM ALLEY DEFENSE', 'Enemy Radar SAM Batteries Activating', (59, 130, 246)),
    'sam_battery_replication_and_radar_budget': ('PHASE 1: SAM BATTERY SYNC & RADAR LEAK GUARD', 'Red SA-2/SA-8 Radar Batteries Replicated with 0 Radar Leak', (34, 197, 94)),
    'ai_sam_locks_and_launches_at_client': ('PHASE 2: AI SAM LOCKS & FIRES AT CLIENT', 'Enemy SAM Radar Lock -> Client RWR + Live SAM Launch', (239, 68, 68)),
    'client_chaff_defense_and_rwr_clear': ('PHASE 3: CLIENT CHAFF SALVO & RWR CLEAR', 'Defensive Break + 12 Chaff -> Parity & Clean RWR Clear', (245, 158, 11)),
    # Scenario 13: modded_aircraft_weapons_and_tdm
    'modded_tdm_setup': ('STAGING MODDED AIRCRAFT 2v1 TDM', 'Community Modded Fighters Joining Team Dogfight', (59, 130, 246)),
    'modded_catalog_and_3ship_formation': ('PHASE 1: MODDED 3-SHIP FORMATION (F-15C / F-16C / Su-33)', 'Clean 145 m/s Cruise — All 6 Pairwise Views', (34, 197, 94)),
    'tdm_teammate_friendly_fire_guard': ('PHASE 2: TEAM DOGFIGHT FRIENDLY-FIRE GUARD', 'Team 1 Client Shoots Team 1 Host (160 m) -> 0 Damage', (245, 158, 11)),
    'modded_weapons_vs_enemy_team_wan': ('PHASE 3: MODDED WEAPONS VS TEAM 2 (140 ms WAN)', '4% Loss -> Modded Cannon & Missile Kill + Team Scoreboard', (239, 68, 68)),
    # Scenario 14: modded_campaign_rearm_and_progression
    'modded_campaign_coop_launch': ('PHASE 1: MODDED CAMPAIGN CO-OP (GLOBAL SKIES)', 'Custom Modded Fighter + Ground/Air Campaign Parity', (59, 130, 246)),
    'runway_rearm_belt_and_stale_epoch': ('PHASE 2: RUNWAY AMMO-BELT SWAP & STALE-EPOCH GUARD', '120 ms WAN -> Belt Switch + Old-Epoch Rejection', (245, 158, 11)),
    'modded_coop_engagement_and_advance': ('PHASE 3: MODDED FORMATION & NEXT-MISSION PROGRESSION', 'Clean Advance to Mission 2 with 0 Radar/Entity Leaks', (34, 197, 94)),
    # Scenario 15: ai_fighter_dogfight
    'ai_fighter_radar_lock_rwr': ('PHASE 1: AI FIGHTER RADAR LOCK -> CLIENT RWR & UNLOCK', 'Host MiG-29S/Su-27S Locks Client -> Native RWR Tone & Clear', (239, 68, 68)),
    'ai_fighter_flares_chaff_and_wan': ('PHASE 2: AI FIGHTER FLARES & CHAFF UNDER 120 ms WAN', '3% Loss -> Launcher Flares, Direct Fallback & Chaff Synced', (245, 158, 11)),
    'ai_fighter_kill_rwr_clear_budget': ('PHASE 3: KILL LOCKED AI FIGHTER -> RWR & RADAR CLEANUP', 'AI Destroyed on Both Peers -> 0 Stuck Threats & 0 Radar Leak', (34, 197, 94)),
    # Scenario 16: points_combat_and_edge_cases
    'points_combat_setup': ('STAGING 3-PEER POINTS & COMBAT ARENA (TEAM DOGFIGHT)', 'Team 1: Host + Observer  vs  Team 2: Client', (59, 130, 246)),
    'points_full_kill_and_assist': ('PHASE 1: FULL AIR KILL (+100) & KILL ASSIST (+35)', 'Observer Assists (+35, 1A) -> Host Kills Client (+100, 1K) | Team 1 = +135 PTS', (34, 197, 94)),
    'points_forced_ejection_vs_bailout': ('PHASE 2: FORCED EJECTION (+60/+25) vs HEALTHY BAILOUT (-25)', 'Combat Eject: +60 Killer (+1K) / +25 Pilot Survived (0D) | Healthy Bail: -25 (0K/0D)', (245, 158, 11)),
    'points_friendly_fire_and_crash': ('PHASE 3: FRIENDLY FIRE COOLDOWN (-25) & SELF-CRASH (-50)', '5x Rapid Teammate Hits -> 1x -25 Penalty | Self-Crash -> Negative Total (-50 PTS)', (239, 68, 68)),
    'points_reconnect_preservation': ('PHASE 4a: MID-MATCH DISCONNECT & RESERVED RECONNECT', 'AllowMidJoin=OFF -> Returning Pilot Restores Exact Canonical Points (-50 PTS)', (14, 165, 233)),
    'points_live_tab_scoreboard': ('PHASE 4b: LIVE TAB SCOREBOARD & CANONICAL POINTS PARITY', 'Host +135 (2K) | Observer +35 (1A) | Client -50 (2D) | Team 1 +170 vs Team 2 -50', (168, 85, 247)),
    # Scenario 17: points_campaign_and_airmanship
    'points_campaign_setup': ('STAGING CAMPAIGN CO-OP POINTS & AIRMANSHIP (MISSION T04)', 'Host + Client Co-Op on Friendly Home Airfield', (59, 130, 246)),
    'points_safe_landing_and_anti_farm': ('PHASE 1: SAFE LANDING (+50), DAMAGED RETURN (+50) & ANTI-FARM', 'Short/Idle Blocked (0) -> Damaged Return (+100 PTS) -> Touch-and-Go Blocked (0)', (14, 165, 233)),
    'points_tiered_ai_kills_and_ff': ('PHASE 2: TIERED AI KILLS, AI ASSIST (+20) & FRIENDLY AI (-150)', 'Armor +40 | Soft +20 | AI Assist +20 | Friendly AI -150 (0 K/D)', (34, 197, 94)),
    'points_rearm_and_anti_farm': ('PHASE 3: RUNWAY REFUEL & REARM (+30) & ANTI-FARM GUARD', 'Real Flare Depletion -> Rearm (+30 PTS) | Full-Ammo Repeat Rearm -> 0 PTS', (245, 158, 11)),
    'points_objectives_and_victory': ('PHASE 4a: CAMPAIGN OBJECTIVES (+200) & MISSION VICTORY (+300)', '1x Award Per Newly Completed Objective & Victory Synced to Both Co-Op Pilots', (16, 185, 129)),
    'points_campaign_tab_scoreboard': ('PHASE 4b: LIVE CO-OP TAB SCOREBOARD & TEAM POINTS UI', 'Full PILOT | POINTS | K | A | D + Co-Op Team Points Across Host & Client', (168, 85, 247)),
    # High-ping gunnery lag compensation
    'lagcomp_setup': ('STAGING HIGH-PING DOGFIGHT RANGE', 'Setting Up 180-200 ms Online Ping Deflection Passes', (59, 130, 246)),
    'lagcomp_crossing_180ms': ('PHASE 1: 180 ms PING CROSSING SHOT (195 m/s)', '180 ms RTT | +/-10 ms Jitter | 2% Loss | Client Aims Visually On-Target', (249, 115, 22)),
    'lagcomp_break_turn_200ms': ('PHASE 2: 200 ms PING HARD BREAK-TURN (-18 deg/s)', '200 ms RTT | +/-15 ms Jitter | 3% Loss | High-G Turning Deflection Burst', (239, 68, 68)),
    'lagcomp_no_ghost_miss_and_fairness': ('PHASE 3: 200 ms FAIRNESS CHECK (28 m WIDE MISS)', '200 ms RTT | Deliberate Off-Target Burst Must Deal 0 Damage', (16, 185, 129)),
}


def _load_font(size, bold=False):
    candidates = (
        ['C:/Windows/Fonts/segoeuib.ttf', 'C:/Windows/Fonts/arialbd.ttf', 'C:/Windows/Fonts/consolab.ttf']
        if bold
        else ['C:/Windows/Fonts/consola.ttf', 'C:/Windows/Fonts/segoeui.ttf', 'C:/Windows/Fonts/arial.ttf']
    )
    for path in candidates:
        if os.path.exists(path):
            try:
                return ImageFont.truetype(path, size)
            except OSError:
                pass
    return ImageFont.load_default()


def _load_jsonl(path):
    rows = []
    with open(path, 'r', encoding='utf-8-sig') as f:
        for line in f:
            line = line.strip()
            if line:
                rows.append(json.loads(line))
    return rows


def _nearest(rows, times, target):
    if not rows:
        return None
    pos = bisect.bisect_left(times, target)
    best = None
    best_dt = 1e9
    for idx in (pos - 1, pos):
        if 0 <= idx < len(rows):
            dt = abs(times[idx] - target)
            if dt < best_dt:
                best_dt = dt
                best = rows[idx]
    return best


def _aircraft_map(sample):
    if not sample:
        return {}
    return {int(a['peer']): a for a in (sample.get('aircraft') or [])}


def _nearest_with_dt(rows, times, target):
    if not rows:
        return None, 1e9
    pos = bisect.bisect_left(times, target)
    best = None
    best_dt = 1e9
    for idx in (pos - 1, pos):
        if 0 <= idx < len(rows):
            dt = abs(times[idx] - target)
            if dt < best_dt:
                best_dt = dt
                best = rows[idx]
    return best, best_dt


def _make_status_slate(width, height, role, state_text, detail_text, font_big, font_sub):
    img = Image.new('RGB', (width, height), (18, 24, 36))
    dr = ImageDraw.Draw(img)
    dr.rectangle([20, 20, width - 21, height - 21], outline=(51, 65, 85), width=2)
    t1 = f'{role.upper()}  —  {state_text}'
    b1 = dr.textbbox((0, 0), t1, font=font_big)
    dr.text(((width - (b1[2] - b1[0])) // 2, height // 2 - 24), t1, fill=(248, 250, 252), font=font_big)
    b2 = dr.textbbox((0, 0), detail_text, font=font_sub)
    dr.text(((width - (b2[2] - b2[0])) // 2, height // 2 + 10), detail_text, fill=(148, 163, 184), font=font_sub)
    return img


def _compute_live_hud_metrics(h_sample, c_sample, h_retx0=0, c_retx0=0):
    hh = (h_sample or {}).get('health') or {}
    ch = (c_sample or {}).get('health') or {}
    out = dict(
        host_lat=None,
        client_lat=None,
        xtrack=None,
        alt_err=None,
        along_lag=None,
        host_shifts=int(h_sample.get('originShiftCount', 0)) if h_sample else 0,
        client_shifts=int(c_sample.get('originShiftCount', 0)) if c_sample else 0,
        host_out_kbps=float(hh.get('outKbps') or 0.0),
        rtt_ms=float(hh.get('rttMs') or ch.get('rttMs') or 0.0),
        retx_h=max(0, int(hh.get('retransmits') or 0) - h_retx0),
        retx_c=max(0, int(ch.get('retransmits') or 0) - c_retx0),
        craters=int(ch.get('activeCraters') or hh.get('activeCraters') or 0),
        match=int((h_sample or {}).get('match') or (c_sample or {}).get('match') or 1),
        c_hp=None,
        h_hp=None,
        h_hp_client=None,
        c_flares=None,
        c_rwr=0,
    )
    hac = _aircraft_map(h_sample)
    cac = _aircraft_map(c_sample)
    if 1 in hac:
        out['h_hp'] = hac[1].get('hp')
    if 1 in cac:
        out['h_hp_client'] = cac[1].get('hp')
    if 2 in cac:
        out['c_hp'] = cac[2].get('hp')
        out['c_flares'] = cac[2].get('flares')
        out['c_rwr'] = int(cac[2].get('lockedThreats') or 0)
    elif 2 in hac:
        out['c_hp'] = hac[2].get('hp')
        out['c_flares'] = hac[2].get('flares')
    if 1 in hac and 2 in hac:
        d = vec_sub(hac[2]['worldPos'], hac[1]['worldPos'])
        _, cross, _ = decompose_offset(d, hac[1]['vel'], hac[1]['rot'])
        out['host_lat'] = cross
    if 1 in cac and 2 in cac:
        d = vec_sub(cac[1]['worldPos'], cac[2]['worldPos'])
        _, cross, _ = decompose_offset(d, cac[2]['vel'], cac[2]['rot'])
        out['client_lat'] = abs(cross)
    if 1 in hac and 1 in cac:
        err = vec_sub(cac[1]['worldPos'], hac[1]['worldPos'])
        along, cross, vert = decompose_offset(err, hac[1]['vel'], hac[1]['rot'])
        out['along_lag'] = along
        out['xtrack'] = abs(cross)
        out['alt_err'] = abs(vert)
    return out


def _fmt_m(val, signed=False):
    if val is None:
        return '--'
    return f'{val:+.1f}m' if signed else f'{val:.2f}m'


VIZ3D_META = {
    'deltas': dict(
        title='3D VIZ #1: MOTION DELTAS vs FULL SNAPSHOTS',
        compare='BEFORE: ~250 B Full Snapshot/tick  ->  AFTER: 42 B Motion Delta (-67% Upload)',
        accent=(34, 197, 94),
        legend=[
            ((74, 222, 128), '42 B Delta Arc'),
            ((248, 113, 113), 'Old 250 B Cube'),
            ((253, 224, 71), 'Static Meta 1x'),
        ],
    ),
    'batching': dict(
        title='3D VIZ #2: PACKET BATCHING & VARINT INVENTORIES',
        compare='BEFORE: 1 Packet/Unit + Fragmented List  ->  AFTER: 1 MTU Batch + 1 Varint Pkt (-81% Traffic)',
        accent=(16, 185, 129),
        legend=[
            ((52, 211, 153), 'MTU Batch Hub'),
            ((251, 191, 36), 'Live PvE Feeders'),
            ((56, 189, 248), 'Varint Sonar'),
        ],
    ),
    'packing': dict(
        title='3D VIZ #3: PRECISION PACKING (MM POS + 40-BIT QUAT + MISSILES/FLARES)',
        compare='BEFORE: 32-bit Floats + 16 B Quat  ->  AFTER: 0.5mm Fixed-Pt + 5 B Quat (-83% Upload)',
        accent=(14, 165, 233),
        legend=[
            ((74, 222, 128), '40-bit 3D Gimbal'),
            ((56, 189, 248), '0.5mm Grid'),
            ((251, 113, 133), 'Missile Seeker'),
            ((253, 224, 71), 'Flare 34 B'),
        ],
    ),
    'cadence': dict(
        title='3D VIZ #4: SMART DISTANCE & MANEUVER UPDATE RATES',
        compare='BEFORE: Every AI/Vehicle Fixed Rate  ->  AFTER: Near/Mid/Far + Radar Priority (-81% Upload)',
        accent=(236, 72, 153),
        legend=[
            ((244, 114, 182), 'Locked 20Hz'),
            ((74, 222, 128), 'Near <=10km'),
            ((251, 191, 36), 'Mid 10-22km'),
            ((147, 197, 253), 'Far >22km'),
        ],
    ),
    'zeroalloc': dict(
        title='3D VIZ #5: ZERO-ALLOC HOT PATHS, CACHED RECORDS & DAMAGE DIRTY-CHECK',
        compare='BEFORE: Re-allocated Buffers & Damage Lists  ->  AFTER: 0-Alloc Cache (-31% CPU, -11% GC)',
        accent=(168, 85, 247),
        legend=[
            ((74, 222, 128), 'Cached Record Shield'),
            ((56, 189, 248), 'Clean Damage Node'),
            ((248, 113, 113), 'Damaged Node'),
        ],
    ),
}


def _draw_viz3d_labels(canvas, labels, panel_x, top_h, width, height, font_tag):
    """Draw crisp 3D-tracked floating callout tags projected from Unity's live 3D camera."""
    if not labels:
        return
    draw = ImageDraw.Draw(canvas, 'RGBA')
    placed = []
    min_x = panel_x + 6
    max_x = panel_x + width - 6
    min_y = top_h + 34
    max_y = top_h + height - 22
    for lbl in labels:
        text = str(lbl.get('text') or '').strip()
        if not text:
            continue
        vx = float(lbl.get('x', 0.5))
        vy = float(lbl.get('y', 0.5))
        dy = int(lbl.get('dy') or 0)
        col = lbl.get('color') or [125, 211, 252]
        r, g, b = int(col[0]), int(col[1]), int(col[2])

        ax = panel_x + int(round(vx * width))
        ay = top_h + int(round((1.0 - vy) * height))
        if ax < panel_x + 2 or ax > panel_x + width - 2 or ay < top_h + 2 or ay > top_h + height - 2:
            continue

        tb = draw.textbbox((0, 0), text, font=font_tag)
        tw = tb[2] - tb[0]
        th = tb[3] - tb[1]
        pw = tw + 10
        ph = th + 6

        bx = max(min_x, min(max_x - pw, ax - pw // 2))
        by = ay + dy - (ph + 6 if dy <= 0 else -6)
        by = max(min_y, min(max_y - ph, by))

        # Avoid stacking two labels on top of each other within the same viewport.
        for _ in range(4):
            overlap = False
            for ox0, oy0, ox1, oy1 in placed:
                if not (bx + pw + 2 < ox0 or bx > ox1 + 2 or by + ph + 2 < oy0 or by > oy1 + 2):
                    overlap = True
                    by = oy0 - ph - 3 if by <= oy0 else oy1 + 3
                    by = max(min_y, min(max_y - ph, by))
                    break
            if not overlap:
                break
        placed.append((bx, by, bx + pw, by + ph))

        # Anchor dot at exact 3D world point + subtle leader line into pill box.
        draw.ellipse([ax - 3, ay - 3, ax + 3, ay + 3], fill=(r, g, b, 235), outline=(255, 255, 255, 235))
        anchor_y = by + ph if by + ph < ay else (by if by > ay else by + ph // 2)
        anchor_x = max(bx + 4, min(bx + pw - 4, ax))
        draw.line([(ax, ay), (anchor_x, anchor_y)], fill=(r, g, b, 195), width=1)

        # Translucent dark pill with crisp colored border.
        draw.rounded_rectangle([bx, by, bx + pw, by + ph], radius=4, fill=(9, 14, 26, 212), outline=(r, g, b, 230), width=1)
        draw.text((bx + 5, by + 2), text, fill=(248, 250, 252, 255), font=font_tag)


def _draw_panel_badge(draw, x, y, text, bg_color, font):
    bbox = draw.textbbox((0, 0), text, font=font)
    tw, th = bbox[2] - bbox[0], bbox[3] - bbox[1]
    pad_x, pad_y = 8, 4
    draw.rectangle([x, y, x + tw + pad_x * 2, y + th + pad_y * 2], fill=bg_color)
    draw.text((x + pad_x, y + pad_y - 1), text, fill=(255, 255, 255), font=font)


def _find_ffmpeg():
    found = shutil.which('ffmpeg')
    if found and os.path.isfile(found):
        return found
    local_app = os.environ.get('LOCALAPPDATA', '')
    candidates = [
        os.path.join(local_app, 'Microsoft', 'WinGet', 'Links', 'ffmpeg.exe'),
        os.path.expandvars(r'%USERPROFILE%\.stacher\ffmpeg.exe'),
        r'C:\Program Files\ShareX\ffmpeg.exe',
        r'C:\ProgramData\chocolatey\bin\ffmpeg.exe',
        r'C:\ffmpeg\bin\ffmpeg.exe',
    ]
    for path in candidates:
        if path and os.path.isfile(path):
            return path
    return None


BA_VIZ_META = {
    'ba_deltas': dict(
        title='1. Sending Full Jet Copies Every Frame  vs.  Movement Updates Only',
        before_desc='Re-sends ALL jet info every tick (250 B)',
        after_desc='Sends info ONCE, then tiny movement only (42 B)',
        before_bar_label='BEFORE:  134 kbps upload',
        after_bar_label='AFTER:  44 kbps   (67% LESS DATA)',
        before_ratio=1.0,
        after_ratio=44.0 / 134.0,
        phases=('straight_cruise_clean', 'coordinated_turn_clean'),
        max_sec=14.0,
    ),
    'ba_batching': dict(
        title='2. Sending Many Separate Packets  vs.  Bundling Into 1 Batch',
        before_desc='Sends a separate packet for every single unit',
        after_desc='Bundles all nearby unit updates into 1 packet',
        before_bar_label='BEFORE:  768 kbps traffic',
        after_bar_label='AFTER:  144 kbps   (81% LESS TRAFFIC)',
        before_ratio=1.0,
        after_ratio=144.0 / 768.0,
        phases=('campaign_flight_clean_origin', 'campaign_flight_wan'),
        max_sec=14.0,
    ),
    'ba_packing': dict(
        title='3. Heavy Data & Coarser Turns  vs.  Compact Precision Packing',
        before_desc='Bulky floats & 16 B rotation · Coarser steps',
        after_desc='Compact 5 B rotation · 4x smoother & 3x smaller',
        before_bar_label='BEFORE:  321 kbps combat upload',
        after_bar_label='AFTER:  54 kbps   (83% LESS · 4x SMOOTHER)',
        before_ratio=1.0,
        after_ratio=54.0 / 321.0,
        phases=('aim9l_live_tracking_and_hit_h2c', 'aim9l_flare_decoy_and_rwr_clear', 'client_aim9l_wan_160ms_tracking_hit'),
        max_sec=15.0,
    ),
    'ba_cadence': dict(
        title='4. Updating Far-Away Units Full Speed  vs.  Smart Distance Priority',
        before_desc='Every distant AI & idle unit spams full speed',
        after_desc='Fast ONLY nearby & locking you · Slow far away',
        before_bar_label='BEFORE:  768 kbps dogfight upload',
        after_bar_label='AFTER:  144 kbps   (81% LESS TRAFFIC)',
        before_ratio=1.0,
        after_ratio=144.0 / 768.0,
        phases=('ai_fighter_radar_lock_rwr', 'ai_fighter_flares_chaff_and_wan', 'ai_fighter_kill_rwr_clear_budget'),
        max_sec=15.0,
    ),
    'ba_zeroalloc': dict(
        title='5. Creating Temp Memory Every Frame  vs.  Reusing Cached Memory',
        before_desc='Rebuilds & dumps memory lists every frame (GC spikes)',
        after_desc='Reuses cached records (0 garbage · smoother FPS)',
        before_bar_label='BEFORE:  0.213 ms sync CPU  +  GC spikes',
        after_bar_label='AFTER:  0.147 ms   (-31% CPU · -11% GC)',
        before_ratio=1.0,
        after_ratio=0.147 / 0.213,
        phases=('climb_vertical_sync', 'dive_vertical_sync', 'speed_surge_and_brake'),
        max_sec=14.0,
    ),
}


def _resolve_rgb_path(role_dir, ptr_name='video-rgb-path.txt', fallback_name='video.rgb'):
    ptr = role_dir / ptr_name
    if ptr.exists():
        raw_p = ptr.read_text(encoding='utf-8-sig').strip()
        if raw_p:
            return Path(raw_p)
    return role_dir / fallback_name


def _compose_before_after_3d(run_dir, fps=20, width=640, height=360, cleanup_raw=True):
    """Compose an ultra-clean, plain-English BEFORE (Left) vs AFTER (Right) 3D explainer clip."""
    host_dir = run_dir / 'Host'
    b_rgb_path = _resolve_rgb_path(host_dir, 'video-rgb-path.txt', 'video.rgb')
    a_rgb_path = _resolve_rgb_path(host_dir, 'video-after-rgb-path.txt', 'video-after.rgb')
    b_idx_path = host_dir / 'video-frames.jsonl'
    a_idx_path = host_dir / 'video-after-frames.jsonl'
    if not (b_rgb_path.exists() and a_rgb_path.exists() and b_idx_path.exists() and a_idx_path.exists()):
        return None

    ffmpeg = _find_ffmpeg()
    if not ffmpeg:
        raise RuntimeError('ffmpeg not found')

    b_frames = _load_jsonl(b_idx_path)
    a_frames = _load_jsonl(a_idx_path)
    frame_bytes = width * height * 3
    max_n = min(
        len(b_frames),
        len(a_frames),
        b_rgb_path.stat().st_size // frame_bytes,
        a_rgb_path.stat().st_size // frame_bytes,
    )
    if max_n < 10:
        return None
    b_frames = b_frames[:max_n]
    a_frames = a_frames[:max_n]

    viz_mode = str(b_frames[0].get('vizMode') or 'ba_deltas').lower()
    meta = BA_VIZ_META.get(viz_mode, BA_VIZ_META['ba_deltas'])

    # Select ONLY the clean peak-action highlight frames (no boring staging/warmup/blackout)!
    preferred = set(meta.get('phases') or ())
    selected = [i for i in range(max_n) if b_frames[i].get('phase') in preferred]
    if len(selected) < 40:
        selected = list(range(max_n))
    max_frames = int(round(float(meta.get('max_sec', 14.0)) * fps))
    if len(selected) > max_frames:
        # Skip the very first ~0.5s transition if plenty of frames exist
        skip = min(10, len(selected) - max_frames)
        selected = selected[skip:skip + max_frames]

    top_h = 84
    bot_h = 62
    div_w = 2
    out_w = width * 2 + div_w
    out_h = top_h + height + bot_h

    font_title = _load_font(19, bold=True)
    font_side_pill = _load_font(12, bold=True)
    font_side_desc = _load_font(14, bold=True)
    font_tag = _load_font(12, bold=True)
    font_bar = _load_font(14, bold=True)

    mp4_path = run_dir / 'side-by-side.mp4'
    cmd = [
        ffmpeg, '-y', '-loglevel', 'error',
        '-f', 'rawvideo', '-pix_fmt', 'rgb24',
        '-s', f'{out_w}x{out_h}', '-r', str(fps),
        '-i', '-',
        '-c:v', 'libx264', '-pix_fmt', 'yuv420p',
        '-crf', '19', '-preset', 'fast', '-movflags', '+faststart',
        str(mp4_path),
    ]
    proc = subprocess.Popen(cmd, stdin=subprocess.PIPE, stderr=subprocess.PIPE)

    saved_previews = {}
    p1_idx = len(selected) // 3
    p2_idx = (len(selected) * 3) // 4

    with open(b_rgb_path, 'rb') as fb, open(a_rgb_path, 'rb') as fa:
        for out_i, src_i in enumerate(selected):
            fb.seek(b_frames[src_i]['idx'] * frame_bytes)
            fa.seek(a_frames[src_i]['idx'] * frame_bytes)
            b_raw = fb.read(frame_bytes)
            a_raw = fa.read(frame_bytes)
            if len(b_raw) != frame_bytes or len(a_raw) != frame_bytes:
                continue

            b_img = Image.frombytes('RGB', (width, height), b_raw).transpose(Image.FLIP_TOP_BOTTOM)
            a_img = Image.frombytes('RGB', (width, height), a_raw).transpose(Image.FLIP_TOP_BOTTOM)

            canvas = Image.new('RGB', (out_w, out_h), (13, 18, 30))
            canvas.paste(b_img, (0, top_h))
            canvas.paste(a_img, (width + div_w, top_h))
            draw = ImageDraw.Draw(canvas)

            # Center divider
            draw.rectangle([width, 44, width + div_w - 1, out_h - 1], fill=(71, 85, 105))

            # Row 1: Big clean plain-English title centered at the top
            tb = draw.textbbox((0, 0), meta['title'], font=font_title)
            tw = tb[2] - tb[0]
            draw.text(((out_w - tw) // 2, 11), meta['title'], fill=(248, 250, 252), font=font_title)

            # Row 2: Split BEFORE (Red, Left) vs AFTER (Green, Right) explanation strip
            draw.rectangle([0, 44, width - 1, top_h - 1], fill=(69, 17, 26))
            draw.rectangle([0, 44, width - 1, 47], fill=(239, 68, 68))
            draw.rounded_rectangle([12, 53, 152, 75], radius=4, fill=(220, 38, 38))
            draw.text((22, 56), 'BEFORE · THE ISSUE', fill=(255, 255, 255), font=font_side_pill)
            draw.text((164, 55), meta['before_desc'], fill=(254, 226, 226), font=font_side_desc)

            rx0 = width + div_w
            draw.rectangle([rx0, 44, out_w - 1, top_h - 1], fill=(11, 56, 42))
            draw.rectangle([rx0, 44, out_w - 1, 47], fill=(34, 197, 94))
            draw.rounded_rectangle([rx0 + 12, 53, 134 + rx0, 75], radius=4, fill=(22, 163, 74))
            draw.text((rx0 + 23, 56), 'AFTER · THE FIX', fill=(255, 255, 255), font=font_side_pill)
            draw.text((rx0 + 146, 55), meta['after_desc'], fill=(220, 252, 231), font=font_side_desc)

            # 1-2 ultra-clean 3D-tracked callout tags on each side
            if b_frames[src_i].get('vizLabels'):
                _draw_viz3d_labels(canvas, b_frames[src_i]['vizLabels'], 0, top_h, width, height, font_tag)
            if a_frames[src_i].get('vizLabels'):
                _draw_viz3d_labels(canvas, a_frames[src_i]['vizLabels'], rx0, top_h, width, height, font_tag)

            # Bottom simple visual comparison bars (proportional red vs green!)
            by = top_h + height
            draw.line([(0, by), (out_w, by)], fill=(51, 65, 85), width=1)
            bar_w = width - 40
            bar_y0, bar_y1 = by + 32, by + 50

            # Left (BEFORE) proportional red bar
            draw.text((20, by + 8), meta['before_bar_label'], fill=(252, 165, 165), font=font_bar)
            draw.rounded_rectangle([20, bar_y0, 20 + bar_w, bar_y1], radius=5, fill=(30, 41, 59))
            b_fill_w = max(16, int(bar_w * float(meta['before_ratio'])))
            draw.rounded_rectangle([20, bar_y0, 20 + b_fill_w, bar_y1], radius=5, fill=(220, 38, 38))

            # Right (AFTER) proportional green bar on the EXACT same scale!
            draw.text((rx0 + 20, by + 8), meta['after_bar_label'], fill=(134, 239, 172), font=font_bar)
            draw.rounded_rectangle([rx0 + 20, bar_y0, rx0 + 20 + bar_w, bar_y1], radius=5, fill=(30, 41, 59))
            a_fill_w = max(16, int(bar_w * float(meta['after_ratio'])))
            draw.rounded_rectangle([rx0 + 20, bar_y0, rx0 + 20 + a_fill_w, bar_y1], radius=5, fill=(34, 197, 94))

            if out_i == p1_idx:
                p_path = run_dir / 'preview-ba.png'
                canvas.save(p_path)
                saved_previews['ba_1'] = str(p_path)
            elif out_i == p2_idx:
                p_path = run_dir / 'preview-ba-2.png'
                canvas.save(p_path)
                saved_previews['ba_2'] = str(p_path)

            proc.stdin.write(canvas.tobytes())

    proc.stdin.close()
    stderr_out = proc.stderr.read().decode('utf-8', errors='replace')
    rc = proc.wait()
    if rc != 0:
        raise RuntimeError(f'ffmpeg failed (rc={rc}): {stderr_out}')

    if cleanup_raw:
        for p in (b_rgb_path, a_rgb_path):
            try:
                p.unlink()
            except OSError:
                pass

    return dict(
        video_mp4=str(mp4_path),
        frames=len(selected),
        fps=fps,
        resolution=f'{out_w}x{out_h}',
        duration_sec=round(len(selected) / float(fps), 2),
        size_mb=round(mp4_path.stat().st_size / (1024 * 1024), 2),
        previews=saved_previews,
    )


def compose_side_by_side(run_dir, fps=20, width=640, height=360, cleanup_raw=True):
    run_dir = Path(run_dir).resolve()
    if (run_dir / 'Host' / 'video-after-frames.jsonl').exists():
        return _compose_before_after_3d(run_dir, fps=fps, width=width, height=height, cleanup_raw=cleanup_raw)
    h_rgb_path = _resolve_rgb_path(run_dir / 'Host')
    c_rgb_path = _resolve_rgb_path(run_dir / 'Client')
    h_idx_path = run_dir / 'Host' / 'video-frames.jsonl'
    c_idx_path = run_dir / 'Client' / 'video-frames.jsonl'
    if not (h_rgb_path.exists() and c_rgb_path.exists() and h_idx_path.exists() and c_idx_path.exists()):
        return None

    ffmpeg = _find_ffmpeg()
    if not ffmpeg:
        raise RuntimeError('ffmpeg not found in PATH or WinGet Links; cannot encode side-by-side MP4')

    h_frames = _load_jsonl(h_idx_path)
    c_frames = _load_jsonl(c_idx_path)
    if not h_frames or not c_frames:
        return None

    if h_frames[0].get('width') and h_frames[0].get('height'):
        width = int(h_frames[0]['width'])
        height = int(h_frames[0]['height'])

    frame_bytes = width * height * 3
    h_max_idx = h_rgb_path.stat().st_size // frame_bytes
    c_max_idx = c_rgb_path.stat().st_size // frame_bytes
    use_utc = bool(h_frames[0].get('utcMs')) and bool(c_frames[0].get('utcMs'))
    if use_utc:
        h_frames = [f for f in h_frames if f['idx'] < h_max_idx and f.get('utcMs', 0) > 0]
        c_frames = [f for f in c_frames if f['idx'] < c_max_idx and f.get('utcMs', 0) > 0]
    else:
        h_frames = [f for f in h_frames if f['idx'] < h_max_idx and f.get('hostTime', 0) > 0]
        c_frames = [f for f in c_frames if f['idx'] < c_max_idx and f.get('hostTime', 0) > 0]
    if not h_frames or not c_frames:
        return None

    h_times = [float(f['utcMs']) / 1000.0 for f in h_frames] if use_utc else [float(f['hostTime']) for f in h_frames]
    c_times = [float(f['utcMs']) / 1000.0 for f in c_frames] if use_utc else [float(f['hostTime']) for f in c_frames]
    t_start = min(h_times[0], c_times[0]) if use_utc else max(h_times[0], c_times[0])
    t_end = max(h_times[-1], c_times[-1]) if use_utc else min(h_times[-1], c_times[-1])
    if t_end <= t_start + 0.2:
        return None

    # Load synchronized 20 Hz telemetry for live HUD numbers.
    h_tel, c_tel = [], []
    h_tel_path = run_dir / 'Host' / 'agent-telemetry.json'
    c_tel_path = run_dir / 'Client' / 'agent-telemetry.json'
    if h_tel_path.exists():
        h_tel = json.loads(h_tel_path.read_text(encoding='utf-8-sig')).get('samples') or []
    if c_tel_path.exists():
        c_tel = json.loads(c_tel_path.read_text(encoding='utf-8-sig')).get('samples') or []
    h_tel_times = [float(s['utcMs']) / 1000.0 for s in h_tel] if (use_utc and h_tel and h_tel[0].get('utcMs')) else [float(s['hostTime']) for s in h_tel]
    c_tel_times = [float(s['utcMs']) / 1000.0 for s in c_tel] if (use_utc and c_tel and c_tel[0].get('utcMs')) else [float(s['hostTime']) for s in c_tel]
    h_retx0 = int(((h_tel[0].get('health') or {}).get('retransmits')) or 0) if h_tel else 0
    c_retx0 = int(((c_tel[0].get('health') or {}).get('retransmits')) or 0) if c_tel else 0

    viz_mode = next((f.get('vizMode') for f in h_frames if f.get('vizMode')), None) or next(
        (f.get('vizMode') for f in c_frames if f.get('vizMode')), None
    )
    viz_meta = VIZ3D_META.get(str(viz_mode).lower()) if viz_mode else None

    top_h = 84 if viz_meta else 54
    bot_h = 54
    div_w = 2
    out_w = width * 2 + div_w
    out_h = top_h + height + bot_h

    font_title = _load_font(17, bold=True)
    font_sub = _load_font(13, bold=False)
    font_badge = _load_font(13, bold=True)
    font_tag = ImageFont.truetype('C:/Windows/Fonts/consolab.ttf', 11) if os.path.exists('C:/Windows/Fonts/consolab.ttf') else _load_font(11, bold=True)
    font_hud = _load_font(15, bold=True)
    font_hud_lbl = _load_font(12, bold=False)

    mp4_path = run_dir / 'side-by-side.mp4'
    cmd = [
        ffmpeg, '-y', '-loglevel', 'error',
        '-f', 'rawvideo', '-pix_fmt', 'rgb24',
        '-s', f'{out_w}x{out_h}', '-r', str(fps),
        '-i', '-',
        '-c:v', 'libx264', '-pix_fmt', 'yuv420p',
        '-crf', '20', '-preset', 'fast', '-movflags', '+faststart',
        str(mp4_path),
    ]
    proc = subprocess.Popen(cmd, stdin=subprocess.PIPE, stderr=subprocess.PIPE)

    saved_previews = {}
    preview_targets = {
        'straight_cruise_clean', 'coordinated_turn_clean', 'sharp_break_reversal_clean',
        'wan_jitter_loss', 'blackout_outage',
        'climb_vertical_sync', 'speed_surge_and_brake', 'extreme_wan_wifi_chaos', 'mach1_head_on_crossing',
        'gun_burst_authority_clean', 'weapons_countermeasures_wan_loss', 'post_respawn_flight_sync',
        'campaign_world_parity', 'campaign_flight_clean_origin', 'campaign_flight_wan', 'pve_damage_repair_and_attrition_wan',
        'mid_match_disconnect_reconnect', 'match2_fresh_rematch_isolation',
        'radar_lock_rwr_and_stale_life', 'intercontinental_wan_280ms_arq_sync',
        'ir_signature_and_seeker_lock', 'aim9l_live_tracking_and_hit_h2c', 'aim9l_flare_decoy_and_rwr_clear',
        'client_aim9l_wan_160ms_tracking_hit', 'aim7e_sarh_radar_guidance_and_break',
        'medium_range_650m_ballistic_drop', 'long_range_1200m_and_he_ap_cutoffs', 'moving_target_180ms_vel_inheritance',
        'ai_fighter_radar_lock_rwr', 'ai_fighter_flares_chaff_and_wan', 'ai_fighter_kill_rwr_clear_budget',
        'points_full_kill_and_assist', 'points_forced_ejection_vs_bailout', 'points_friendly_fire_and_crash',
        'points_live_tab_scoreboard',
        'points_tiered_ai_kills_and_ff', 'points_safe_landing_and_anti_farm', 'points_rearm_and_anti_farm',
        'points_objectives_and_victory', 'points_campaign_tab_scoreboard',
    }
    phase_seen_frames = {}
    last_h_shifts = None
    last_c_shifts = None
    h_shift_flash_until = -1.0
    c_shift_flash_until = -1.0

    total_frames = int(math.floor((t_end - t_start) * fps)) + 1
    with open(h_rgb_path, 'rb') as fh, open(c_rgb_path, 'rb') as fc:
        for i in range(total_frames):
            t_cur = t_start + i / float(fps)
            elapsed = t_cur - t_start
            hf, h_dt = _nearest_with_dt(h_frames, h_times, t_cur)
            cf, c_dt = _nearest_with_dt(c_frames, c_times, t_cur)

            # Live telemetry lookup
            hs = _nearest(h_tel, h_tel_times, t_cur)
            cs = _nearest(c_tel, c_tel_times, t_cur)
            hud = _compute_live_hud_metrics(hs, cs, h_retx0=h_retx0, c_retx0=c_retx0)

            h_state = (hs or {}).get('state') or (hf or {}).get('state') or 'InGame'
            c_state = (cs or {}).get('state') or (cf or {}).get('state') or 'InGame'

            if hf is not None and h_dt <= 0.65:
                fh.seek(hf['idx'] * frame_bytes)
                h_raw = fh.read(frame_bytes)
                h_img = (
                    Image.frombytes('RGB', (width, height), h_raw).transpose(Image.FLIP_TOP_BOTTOM)
                    if len(h_raw) == frame_bytes
                    else _make_status_slate(width, height, 'Host', h_state, 'Waiting for active flight camera...', font_title, font_sub)
                )
            else:
                h_img = _make_status_slate(width, height, 'Host', h_state, 'Lobby / Scene Transition / Respawn...', font_title, font_sub)

            if cf is not None and c_dt <= 0.65:
                fc.seek(cf['idx'] * frame_bytes)
                c_raw = fc.read(frame_bytes)
                c_img = (
                    Image.frombytes('RGB', (width, height), c_raw).transpose(Image.FLIP_TOP_BOTTOM)
                    if len(c_raw) == frame_bytes
                    else _make_status_slate(width, height, 'Client', c_state, 'Waiting for active flight camera...', font_title, font_sub)
                )
            else:
                detail = 'Disconnected -> Reconnecting / Catching Up...' if c_state in ('Disconnected', 'Connecting', 'ClientLobby', 'Loading', 'CatchingUp') else 'Respawning / Scene Transition...'
                c_img = _make_status_slate(width, height, 'Client', c_state, detail, font_title, font_sub)

            canvas = Image.new('RGB', (out_w, out_h), (14, 18, 26))
            canvas.paste(h_img, (0, top_h))
            canvas.paste(c_img, (width + div_w, top_h))
            draw = ImageDraw.Draw(canvas)

            # Center divider between Host and Client screens
            draw.rectangle([width, top_h, width + div_w - 1, top_h + height - 1], fill=(55, 65, 81))

            # Top banner: phase title, network badge, elapsed timer (+ 3D System Visualization Strip when active)
            phase = (hs or {}).get('phase') or (cs or {}).get('phase') or (hf or {}).get('phase') or (cf or {}).get('phase') or 'warmup'
            phase_title, net_desc, accent = PHASE_STYLE.get(phase, (phase.upper(), '', (100, 116, 139)))
            bar_accent = viz_meta['accent'] if viz_meta else accent
            draw.rectangle([0, 0, out_w, 4], fill=bar_accent)
            if viz_meta:
                draw.text((14, 8), viz_meta['title'], fill=(248, 250, 252), font=font_title)
                draw.text((14, 28), viz_meta['compare'], fill=(134, 239, 172), font=font_badge)
                # Compact phase + legend strip right above the 3D viewports
                draw.rectangle([0, 52, out_w, top_h - 1], fill=(20, 27, 42))
                draw.line([(0, 52), (out_w, 52)], fill=(45, 58, 82), width=1)
                # Right-aligned 3D color legend pills first so phase subtitle never overlaps them
                lx = out_w - 14
                for lcol, ltxt in reversed(viz_meta['legend']):
                    lb = draw.textbbox((0, 0), ltxt, font=font_tag)
                    lw = lb[2] - lb[0]
                    pw = lw + 22
                    lx -= pw + 8
                    draw.rounded_rectangle([lx, 57, lx + pw, 77], radius=4, fill=(12, 18, 32), outline=lcol, width=1)
                    draw.ellipse([lx + 6, 63, lx + 14, 71], fill=lcol)
                    draw.text((lx + 18, 60), ltxt, fill=(241, 245, 249), font=font_tag)
                sub_txt = f'{phase_title}  |  {net_desc}'
                max_sub_w = max(200, lx - 26)
                while len(sub_txt) > 20 and draw.textbbox((0, 0), sub_txt, font=font_sub)[2] > max_sub_w:
                    sub_txt = sub_txt[:-4].rstrip() + '...'
                draw.text((14, 60), sub_txt, fill=(203, 213, 225), font=font_sub)
            else:
                draw.text((14, 10), phase_title, fill=(248, 250, 252), font=font_title)
                draw.text((14, 31), f'Network: {net_desc}', fill=(186, 200, 220), font=font_sub)

            ht_disp = float((hs or {}).get('hostTime') or (hf or {}).get('hostTime') or 0.0)
            clock_txt = f't = {elapsed:5.1f}s  |  Match #{hud["match"]}  |  HostClock = {ht_disp:6.2f}s'
            cb = draw.textbbox((0, 0), clock_txt, font=font_hud)
            draw.text((out_w - (cb[2] - cb[0]) - 14, 14 if viz_meta else 17), clock_txt, fill=(203, 213, 225), font=font_hud)

            # Render crisp 3D-tracked world callout labels projected from Unity's live camera!
            if hf is not None and h_dt <= 0.65 and hf.get('vizLabels'):
                _draw_viz3d_labels(canvas, hf['vizLabels'], 0, top_h, width, height, font_tag)
            if cf is not None and c_dt <= 0.65 and cf.get('vizLabels'):
                _draw_viz3d_labels(canvas, cf['vizLabels'], width + div_w, top_h, width, height, font_tag)

            if last_h_shifts is not None and hud['host_shifts'] > last_h_shifts:
                h_shift_flash_until = elapsed + 0.8
            if last_c_shifts is not None and hud['client_shifts'] > last_c_shifts:
                c_shift_flash_until = elapsed + 0.8
            last_h_shifts = hud['host_shifts']
            last_c_shifts = hud['client_shifts']

            # Corner labels on each game viewport
            if phase.startswith('points_'):
                _draw_panel_badge(draw, 10, top_h + 10, 'HOST VIEW  (Live HUD)', (15, 23, 42), font_badge)
                _draw_panel_badge(draw, width + div_w + 10, top_h + 10, 'CLIENT VIEW  (Live HUD)', (15, 23, 42), font_badge)
            elif phase.startswith('lagcomp_'):
                _draw_panel_badge(draw, 10, top_h + height - 30, 'HOST VIEW  (Target Jet Under Fire)', (15, 23, 42), font_badge)
                _draw_panel_badge(draw, width + div_w + 10, top_h + height - 30, 'CLIENT VIEW  (Shooter Gun-Cam + HUD)', (15, 23, 42), font_badge)
            else:
                _draw_panel_badge(draw, 10, top_h + 10, 'HOST VIEW  (Left = Ownship | Right = Synced Client)', (15, 23, 42), font_badge)
                _draw_panel_badge(draw, width + div_w + 10, top_h + 10, 'CLIENT VIEW  (Left = Synced Host | Right = Ownship)', (15, 23, 42), font_badge)

            if elapsed <= h_shift_flash_until:
                _draw_panel_badge(draw, 10, top_h + 38, f'FLOATING ORIGIN SHIFT #{hud["host_shifts"]}', (217, 119, 6), font_badge)
            if elapsed <= c_shift_flash_until:
                _draw_panel_badge(draw, width + div_w + 10, top_h + 38, f'FLOATING ORIGIN SHIFT #{hud["client_shifts"]}', (217, 119, 6), font_badge)

            if phase in ('blackout_outage', 'campaign_blackout'):
                _draw_panel_badge(draw, width - 170, top_h + 10, '100% UDP DROP', (220, 38, 38), font_badge)
                _draw_panel_badge(draw, out_w - 170, top_h + 10, '100% UDP DROP', (220, 38, 38), font_badge)

            # Bottom live telemetry bar
            by = top_h + height
            draw.line([(0, by), (out_w, by)], fill=(51, 65, 85), width=1)
            lag_val = hud['along_lag']
            lag_color = (
                (134, 239, 172) if (lag_val is not None and abs(lag_val) <= 5.0)
                else ((253, 224, 71) if (lag_val is not None and abs(lag_val) <= 15.0) else (248, 113, 113))
            )
            retx_total = hud['retx_h'] + hud['retx_c']
            retx_color = (134, 239, 172) if retx_total <= 25 else ((253, 224, 71) if retx_total <= 50 else (248, 113, 113))
            kbps_val = hud['host_out_kbps']
            kbps_color = (134, 239, 172) if kbps_val <= 260 else ((253, 224, 71) if kbps_val <= 400 else (248, 113, 113))
            hp_str = f'{hud["c_hp"]} HP' if hud['c_hp'] is not None else '--'
            rwr_str = f'RWR:{hud["c_rwr"]}' if hud['c_rwr'] else (f'Craters:{hud["craters"]}' if hud['craters'] else f'Shifts H:{hud["host_shifts"]} C:{hud["client_shifts"]}')
            if phase.startswith('lagcomp_'):
                h_hp_val = hud['h_hp']
                hc_hp_val = hud['h_hp_client']
                h_hp_txt = f'H:{h_hp_val} / C:{hc_hp_val}' if (h_hp_val is not None or hc_hp_val is not None) else 'DESTROYED'
                h_hp_color = (248, 113, 113) if (h_hp_val is not None and h_hp_val < 500) or h_hp_val is None else (134, 239, 172)
                dmg_taken = max(0, 500 - int(h_hp_val)) if h_hp_val is not None else 500
                dmg_color = (134, 239, 172) if dmg_taken >= 60 else ((253, 224, 71) if dmg_taken > 0 else (248, 113, 113))
                cols = [
                    ('HOST TARGET HP (H / C)', h_hp_txt, h_hp_color),
                    ('DAMAGE REGISTERED', f'-{dmg_taken} HP' if dmg_taken > 0 else '0 HP (MISS)', dmg_color),
                    ('SIMULATED PING (RTT)', f'{hud["rtt_ms"]:.0f} ms', (125, 211, 252)),
                    ('RETRANSMITS (H/C)', f'H:{hud["retx_h"]}  C:{hud["retx_c"]}', retx_color),
                    ('HOST UPLOAD', f'{kbps_val:5.0f} kbps', kbps_color),
                ]
                col_xs = [14, int(out_w * 0.22), int(out_w * 0.44), int(out_w * 0.64), int(out_w * 0.83)]
            else:
                cols = [
                    ('ALONG-TRACK VISUAL LAG', _fmt_m(lag_val, signed=True), lag_color),
                    ('WINGTIP GAP (TARGET 30m)', f'H:{_fmt_m(hud["host_lat"])} | C:{_fmt_m(hud["client_lat"])}', (134, 239, 172)),
                    ('HOST UPLOAD', f'{kbps_val:5.0f} kbps', kbps_color),
                    ('RETRANSMITS (H/C)', f'H:{hud["retx_h"]}  C:{hud["retx_c"]}', retx_color),
                    ('RTT / PILOT STATUS', f'{hud["rtt_ms"]:.0f}ms | {hp_str} | {rwr_str}', (125, 211, 252)),
                ]
                col_xs = [14, int(out_w * 0.175), int(out_w * 0.402), int(out_w * 0.542), int(out_w * 0.718)]
            for (lbl, val, color), cx in zip(cols, col_xs):
                draw.text((cx, by + 8), lbl, fill=(148, 163, 184), font=font_hud_lbl)
                draw.text((cx, by + 25), val, fill=color, font=font_hud)

            # Save representative keyframe PNGs (~1.25 seconds into each key phase) for fast inspection
            phase_seen_frames[phase] = phase_seen_frames.get(phase, 0) + 1
            if phase in preview_targets and phase not in saved_previews and phase_seen_frames[phase] == 25:
                prev_path = run_dir / f'preview-{phase}.png'
                canvas.save(prev_path)
                saved_previews[phase] = str(prev_path)

            proc.stdin.write(canvas.tobytes())

    proc.stdin.close()
    stderr_out = proc.stderr.read().decode('utf-8', errors='replace')
    rc = proc.wait()
    if rc != 0:
        raise RuntimeError(f'ffmpeg failed (rc={rc}): {stderr_out}')

    if cleanup_raw:
        for p in (h_rgb_path, c_rgb_path):
            try:
                p.unlink()
            except OSError:
                pass

    return dict(
        video_mp4=str(mp4_path),
        frames=total_frames,
        fps=fps,
        resolution=f'{out_w}x{out_h}',
        duration_sec=round(total_frames / float(fps), 2),
        size_mb=round(mp4_path.stat().st_size / (1024 * 1024), 2),
        previews=saved_previews,
    )


def compose_before_after_stack(
    before_mp4,
    after_mp4,
    out_mp4,
    title='BEFORE vs AFTER',
    before_subtitle='Original 10/25 Build (Pre-SOTA + Pre-AAA Upgrades)',
    after_subtitle='New 11/29 Build (SOTA Motion + AAA Networking & Stability)',
):
    """Stack two side-by-side MP4 videos vertically (top=BEFORE, bottom=AFTER) with clear header strips."""
    ffmpeg = _find_ffmpeg()
    if not ffmpeg:
        raise RuntimeError('ffmpeg not found')
    before_mp4 = str(Path(before_mp4).resolve())
    after_mp4 = str(Path(after_mp4).resolve())
    out_mp4 = Path(out_mp4).resolve()
    out_mp4.parent.mkdir(parents=True, exist_ok=True)

    # Render crisp banner PNGs with Pillow so ffmpeg has zero font-path quirks.
    banner_w, banner_h = 1282, 34
    font = _load_font(17, bold=True)
    b_top = out_mp4.parent / '_banner_before.png'
    b_bot = out_mp4.parent / '_banner_after.png'
    for path, text, bg in (
        (b_top, f'  BEFORE  —  {title}  ({before_subtitle})', (153, 27, 27)),
        (b_bot, f'  AFTER   —  {title}  ({after_subtitle})', (6, 95, 70)),
    ):
        im = Image.new('RGB', (banner_w, banner_h), bg)
        dr = ImageDraw.Draw(im)
        dr.text((8, 7), text, fill=(255, 255, 255), font=font)
        im.save(path)

    # Probe both clip durations so we NEVER cut off the longer video (e.g. if BEFORE soft-locked early
    # while AFTER finished all 5 phases!). Freeze-hold the shorter clip's last frame to match max duration.
    def _probe_duration(path):
        p = subprocess.run([ffmpeg, '-i', path], capture_output=True, text=True)
        for line in (p.stderr or '').splitlines():
            if 'Duration:' in line:
                tok = line.split('Duration:', 1)[1].split(',', 1)[0].strip()
                parts = tok.split(':')
                if len(parts) == 3:
                    return float(parts[0]) * 3600.0 + float(parts[1]) * 60.0 + float(parts[2])
        return 0.0

    dur_b = _probe_duration(before_mp4)
    dur_a = _probe_duration(after_mp4)
    max_dur = max(dur_b, dur_a, 1.0)
    pad_b = max(0.0, max_dur - dur_b)
    pad_a = max(0.0, max_dur - dur_a)

    # Scale each panel to 1282x468 (matches native size), pad the shorter clip cleanly, and vstack.
    filter_complex = (
        f'[0:v]scale=1282:468,fps=20,tpad=stop_mode=clone:stop_duration={pad_b:.2f}[b];'
        f'[1:v]scale=1282:468,fps=20,tpad=stop_mode=clone:stop_duration={pad_a:.2f}[a];'
        '[2:v]format=rgb24,fps=20[t1];'
        '[3:v]format=rgb24,fps=20[t2];'
        '[t1][b][t2][a]vstack=inputs=4:shortest=1,scale=1280:1004[out]'
    )
    cmd = [
        ffmpeg, '-y', '-loglevel', 'error',
        '-i', before_mp4,
        '-i', after_mp4,
        '-loop', '1', '-i', str(b_top),
        '-loop', '1', '-i', str(b_bot),
        '-filter_complex', filter_complex,
        '-map', '[out]', '-shortest',
        '-c:v', 'libx264', '-pix_fmt', 'yuv420p', '-crf', '21', '-preset', 'fast', '-movflags', '+faststart',
        str(out_mp4),
    ]
    proc = subprocess.run(cmd, capture_output=True, text=True)
    for p in (b_top, b_bot):
        try:
            p.unlink()
        except OSError:
            pass
    if proc.returncode != 0:
        raise RuntimeError(f'ffmpeg vstack failed: {proc.stderr}')
    return dict(
        video_mp4=str(out_mp4),
        size_mb=round(out_mp4.stat().st_size / (1024 * 1024), 2),
    )

