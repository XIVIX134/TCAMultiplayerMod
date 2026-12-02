"""CLI entry point for running AI-agentic in-game scenarios and writing post-restore forensics."""
import argparse
import json
import sys
import time
import traceback
from datetime import datetime, timezone
from pathlib import Path

SUITE_ROOT = Path(__file__).resolve().parent
PROBE_ROOT = SUITE_ROOT.parent
if str(PROBE_ROOT) not in sys.path:
    sys.path.insert(0, str(PROBE_ROOT))

from agent_suite.framework import (
    CheckRegistry,
    PeerCluster,
    diff_against_baseline,
    scan_peer_logs,
    write_reports,
)
from agent_suite.scenarios import (
    ai_fighter_dogfight,
    ai_sam_chaff_defense,
    air_to_ground_ordnance,
    campaign_pve_stress,
    dogfight_combat,
    ejection_camera_respawn,
    formation_sync,
    gun_ballistics_and_range,
    high_ping_gunnery_lag_comp,
    long_session_endurance_soak,
    maneuver_stress,
    mid_join_and_campaign_outcomes,
    missile_guidance_and_flares,
    mod_sync_lifecycle,
    modded_aircraft_weapons_and_tdm,
    modded_campaign_rearm_and_progression,
    points_campaign_and_airmanship,
    points_combat_and_edge_cases,
    reconnect_and_rematch,
    three_peer_mixed_wan,
    world_combat_systems,
)

SCENARIOS = {
    'formation_sync': formation_sync.run,
    'maneuver_stress': maneuver_stress.run,
    'dogfight_combat': dogfight_combat.run,
    'ejection_camera_respawn': ejection_camera_respawn.run,
    'campaign_pve_stress': campaign_pve_stress.run,
    'reconnect_and_rematch': reconnect_and_rematch.run,
    'world_combat_systems': world_combat_systems.run,
    'missile_guidance_and_flares': missile_guidance_and_flares.run,
    'gun_ballistics_and_range': gun_ballistics_and_range.run,
    'high_ping_gunnery_lag_comp': high_ping_gunnery_lag_comp.run,
    'three_peer_mixed_wan': three_peer_mixed_wan.run,
    'air_to_ground_ordnance': air_to_ground_ordnance.run,
    'ai_sam_chaff_defense': ai_sam_chaff_defense.run,
    'mod_sync_lifecycle': mod_sync_lifecycle.run,
    'modded_aircraft_weapons_and_tdm': modded_aircraft_weapons_and_tdm.run,
    'modded_campaign_rearm_and_progression': modded_campaign_rearm_and_progression.run,
    'ai_fighter_dogfight': ai_fighter_dogfight.run,
    'mid_join_and_campaign_outcomes': mid_join_and_campaign_outcomes.run,
    'long_session_endurance_soak': long_session_endurance_soak.run,
    'points_combat_and_edge_cases': points_combat_and_edge_cases.run,
    'points_campaign_and_airmanship': points_campaign_and_airmanship.run,
}


def _read_build_sha(run_dir):
    build_json = Path(run_dir) / 'build.json'
    if build_json.exists():
        try:
            data = json.loads(build_json.read_text(encoding='utf-8-sig'))
            return data.get('Hash', 'unknown')
        except Exception:
            pass
    return 'unknown'


def run_phase(args):
    roles = ('Host', 'Client') if args.peers == 2 else ('Host', 'Client', 'Observer')
    scenario_fn = SCENARIOS.get(args.scenario)
    if scenario_fn is None:
        raise ValueError(f'Unknown scenario "{args.scenario}". Available: {sorted(SCENARIOS.keys())}')

    run_dir = Path(args.run_dir).resolve()
    started = time.monotonic()
    cluster = PeerCluster(run_dir, roles=roles, proxy_dir=args.proxy_dir)
    error_info = None
    checks = CheckRegistry()
    metrics = {}
    telemetry_files = {}

    try:
        result = scenario_fn(cluster, args)
        checks = result['checks']
        metrics = result.get('metrics', {})
        telemetry_files = result.get('telemetry_files', {})
    except Exception as ex:
        error_info = dict(
            type=type(ex).__name__,
            message=str(ex),
            traceback=traceback.format_exc()[-1800:],
        )

    duration = round(time.monotonic() - started, 2)
    exit_code = 2 if error_info else (1 if checks.failed else 0)
    verdict = 'ERROR' if error_info else checks.verdict

    summary = dict(
        schema_version=1,
        run=run_dir.name,
        scenario=args.scenario,
        roles=list(roles),
        utc=datetime.now(timezone.utc).isoformat(),
        duration_sec=duration,
        build_sha256=_read_build_sha(run_dir),
        verdict=verdict,
        exit_code=exit_code,
        error=error_info,
        checks=checks.checks,
        metrics=metrics,
        artifacts=dict(telemetry=telemetry_files, run_dir=str(run_dir)),
    )
    (run_dir / 'agent-raw-result.json').write_text(json.dumps(summary, indent=2), encoding='utf-8')
    return exit_code


def finalize_phase(args):
    """Run AFTER Restore.ps1 so bepinex.log and flushed unity.log are guaranteed complete."""
    run_dir = Path(args.run_dir).resolve()
    raw_path = run_dir / 'agent-raw-result.json'
    if raw_path.exists():
        summary = json.loads(raw_path.read_text(encoding='utf-8-sig'))
    else:
        roles = ('Host', 'Client') if args.peers == 2 else ('Host', 'Client', 'Observer')
        summary = dict(
            schema_version=1,
            run=run_dir.name,
            scenario=args.scenario,
            roles=list(roles),
            utc=datetime.now(timezone.utc).isoformat(),
            duration_sec=0,
            build_sha256=_read_build_sha(run_dir),
            verdict='ERROR',
            exit_code=2,
            error=dict(type='HarnessAborted', message='Scenario did not produce agent-raw-result.json (likely timeout or launch error).'),
            checks=[],
            metrics={},
            artifacts=dict(run_dir=str(run_dir)),
        )

    roles = summary.get('roles', ['Host', 'Client'])
    forensics = scan_peer_logs(run_dir, roles)
    summary['log_forensics'] = forensics

    # Automatically add log-forensics invariant checks so silent Unity engine warnings are never missed!
    checks = summary.setdefault('checks', [])
    err_ok = forensics['total_errors'] == 0
    checks.append(dict(
        id='logs.zero_errors_and_exceptions',
        status='PASS' if err_ok else 'FAIL',
        severity='fail',
        phase='post_restore',
        peer='All',
        actual=forensics['total_errors'],
        expected='== 0',
        threshold=0,
        op='==',
        unit='errors',
        hint='' if err_ok else 'Unhandled exception or error logged in unity.log/bepinex.log; inspect log_forensics.',
    ))
    eng_ok = forensics['total_engine_warnings'] == 0
    checks.append(dict(
        id='logs.zero_engine_warnings',
        status='PASS' if eng_ok else 'WARN',
        severity='warn',
        phase='post_restore',
        peer='All',
        actual=forensics['total_engine_warnings'],
        expected='== 0',
        threshold=0,
        op='==',
        unit='warnings',
        hint='' if eng_ok else 'Engine warning (e.g. zero LookRotation or duplicate Rigidbody) found in unity.log.',
    ))
    unhandled_ok = forensics.get('total_unhandled_packets', 0) == 0
    checks.append(dict(
        id='logs.zero_unhandled_packets',
        status='PASS' if unhandled_ok else 'FAIL',
        severity='fail',
        phase='post_restore',
        peer='All',
        actual=forensics.get('total_unhandled_packets', 0),
        expected='== 0',
        threshold=0,
        op='==',
        unit='packets',
        hint='' if unhandled_ok else 'Unhandled packet warning (No handler registered for packet type) logged in bepinex.log.',
    ))
    unverified_ok = forensics.get('total_unverified_lobby_rejections', 0) == 0
    checks.append(dict(
        id='logs.zero_unverified_lobby_rejections',
        status='PASS' if unverified_ok else 'FAIL',
        severity='fail',
        phase='post_restore',
        peer='All',
        actual=forensics.get('total_unverified_lobby_rejections', 0),
        expected='== 0',
        threshold=0,
        op='==',
        unit='rejections',
        hint='' if unverified_ok else 'Premature client lobby packet rejected from unverified peer in bepinex.log.',
    ))

    if summary['error'] is not None:
        summary['verdict'] = 'ERROR'
        summary['exit_code'] = 2
    elif any(c['status'] == 'FAIL' for c in checks):
        summary['verdict'] = 'FAIL'
        summary['exit_code'] = 1
    else:
        summary['verdict'] = 'PASS'
        summary['exit_code'] = 0

    if args.baseline:
        summary['baseline_diff'] = diff_against_baseline(summary, args.baseline)

    video_info = None
    if getattr(args, 'capture_video', False):
        try:
            from agent_suite.video_compose import compose_side_by_side
            video_info = compose_side_by_side(run_dir)
            if video_info:
                summary.setdefault('artifacts', {})['video'] = video_info
        except Exception as ex:
            summary.setdefault('artifacts', {})['video_error'] = f'{type(ex).__name__}: {ex}'

    summary_path, diag_path = write_reports(run_dir, summary)

    # Compact, token-efficient stdout tailored for AI agent tool output.
    failed = [c for c in checks if c['status'] == 'FAIL']
    warned = [c for c in checks if c['status'] == 'WARN']
    passed = [c for c in checks if c['status'] == 'PASS']
    print(f"AGENT_SUITE verdict={summary['verdict']} exit={summary['exit_code']} scenario={summary['scenario']} run={summary['run']} duration={summary['duration_sec']}s")
    print(f"CHECKS pass={len(passed)} warn={len(warned)} fail={len(failed)} log_errors={forensics['total_errors']} engine_warnings={forensics['total_engine_warnings']}")
    if summary.get('error'):
        print(f"ERROR {summary['error']['type']}: {summary['error']['message']}")
    for c in failed[:8]:
        print(f"FAIL {c['id']} actual={c['actual']}{c['unit']} expected=({c['expected']}{c['unit']}) hint={c.get('hint', '')}")
    for c in warned[:4]:
        print(f"WARN {c['id']} actual={c['actual']}{c['unit']} expected=({c['expected']}{c['unit']})")
    print(f"SUMMARY_JSON={summary_path}")
    print(f"DIAGNOSIS_MD={diag_path}")
    if video_info and video_info.get('video_mp4'):
        print(f"VIDEO_MP4={video_info['video_mp4']} ({video_info['duration_sec']}s, {video_info['size_mb']}MB)")
    elif summary.get('artifacts', {}).get('video_error'):
        print(f"VIDEO_ERROR={summary['artifacts']['video_error']}")
    return summary['exit_code']


def aggregate_phase(args):
    """Aggregate multiple scenario summaries inside a batch folder into a single AI-agent scorecard."""
    batch_dir = Path(args.batch_dir).resolve()
    rows = []
    any_error = False
    any_fail = False
    total_pass = total_warn = total_fail = total_log_err = total_eng_warn = 0
    total_dur = 0.0

    for sc in args.scenarios:
        sfile = batch_dir / sc / 'agent-summary.json'
        if not sfile.exists():
            any_error = True
            rows.append(dict(scenario=sc, verdict='ERROR', exit_code=2, duration_sec=0,
                             passed=0, warned=0, failed=0, log_errors=0, engine_warnings=0,
                             failed_ids=[], diagnosis_md=''))
            continue
        data = json.loads(sfile.read_text(encoding='utf-8-sig'))
        checks = data.get('checks') or []
        p = sum(1 for c in checks if c['status'] == 'PASS')
        w = sum(1 for c in checks if c['status'] == 'WARN')
        f = [c for c in checks if c['status'] == 'FAIL']
        lf = data.get('log_forensics') or {}
        le = int(lf.get('total_errors') or 0)
        ew = int(lf.get('total_engine_warnings') or 0)
        dur = float(data.get('duration_sec') or 0)
        ec = int(data.get('exit_code', 2))
        verdict = data.get('verdict', 'ERROR')
        if ec == 2 or verdict == 'ERROR':
            any_error = True
        elif ec != 0 or verdict == 'FAIL':
            any_fail = True
        total_pass += p
        total_warn += w
        total_fail += len(f)
        total_log_err += le
        total_eng_warn += ew
        total_dur += dur
        rows.append(dict(
            scenario=sc,
            verdict=verdict,
            exit_code=ec,
            duration_sec=round(dur, 2),
            passed=p,
            warned=w,
            failed=len(f),
            log_errors=le,
            engine_warnings=ew,
            failed_ids=[c['id'] for c in f[:8]],
            diagnosis_md=str(batch_dir / sc / 'agent-diagnosis.md'),
            video_mp4=(data.get('artifacts') or {}).get('video', {}).get('video_mp4'),
        ))

    suite_exit = 2 if any_error else (1 if any_fail else 0)
    suite_verdict = 'ERROR' if any_error else ('FAIL' if any_fail else 'PASS')
    suite_summary = dict(
        schema_version=1,
        batch=batch_dir.name,
        utc=datetime.now(timezone.utc).isoformat(),
        verdict=suite_verdict,
        exit_code=suite_exit,
        duration_sec=round(total_dur, 2),
        totals=dict(passed=total_pass, warned=total_warn, failed=total_fail,
                    log_errors=total_log_err, engine_warnings=total_eng_warn),
        scenarios=rows,
    )
    sum_path = batch_dir / 'suite-summary.json'
    diag_path = batch_dir / 'suite-diagnosis.md'
    sum_path.write_text(json.dumps(suite_summary, indent=2), encoding='utf-8')

    md = [
        f"# AI-Agentic Multi-Scenario Suite Scorecard ({suite_verdict})",
        '',
        f"- **Batch:** `{batch_dir.name}` | **Verdict:** `{suite_verdict}` | **Exit:** `{suite_exit}` | **Total Duration:** `{round(total_dur, 2)}s`",
        f"- **Totals:** `{total_pass} PASS`, `{total_warn} WARN`, `{total_fail} FAIL` | **Log Errors:** `{total_log_err}` | **Engine Warnings:** `{total_eng_warn}`",
        '',
        '| Scenario | Verdict | Duration | Pass | Warn | Fail | Log Err | Eng Warn | Notes |',
        '| --- | :---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |',
    ]
    for r in rows:
        notes = ', '.join(r['failed_ids']) if r['failed_ids'] else 'clean'
        md.append(
            f"| `{r['scenario']}` | **{r['verdict']}** | {r['duration_sec']}s | {r['passed']} | {r['warned']} | {r['failed']} | {r['log_errors']} | {r['engine_warnings']} | {notes} |"
        )
    md.append('')
    md.append('## Per-Scenario Reports')
    for r in rows:
        if r['diagnosis_md']:
            md.append(f"- `{r['scenario']}`: `{r['diagnosis_md']}`")
    diag_path.write_text('\n'.join(md) + '\n', encoding='utf-8')

    print(f"AGENT_SUITE_BATCH verdict={suite_verdict} exit={suite_exit} scenarios={len(rows)} duration={round(total_dur, 2)}s")
    print(f"BATCH_CHECKS pass={total_pass} warn={total_warn} fail={total_fail} log_errors={total_log_err} engine_warnings={total_eng_warn}")
    print(f"SUITE_SUMMARY_JSON={sum_path}")
    print(f"SUITE_DIAGNOSIS_MD={diag_path}")
    return suite_exit


def main():
    parser = argparse.ArgumentParser(description='TCAMP AI-Agentic In-Game Test Suite Runner')
    sub = parser.add_subparsers(dest='mode', required=True)

    p_run = sub.add_parser('run')
    p_run.add_argument('--run-dir', required=True)
    p_run.add_argument('--scenario', required=True)
    p_run.add_argument('--peers', type=int, choices=(2, 3), default=2)
    p_run.add_argument('--proxy-dir', default=None)
    p_run.add_argument('--capture-video', action='store_true')

    p_fin = sub.add_parser('finalize')
    p_fin.add_argument('--run-dir', required=True)
    p_fin.add_argument('--scenario', required=True)
    p_fin.add_argument('--peers', type=int, choices=(2, 3), default=2)
    p_fin.add_argument('--baseline', default=None)
    p_fin.add_argument('--capture-video', action='store_true')

    p_agg = sub.add_parser('aggregate')
    p_agg.add_argument('--batch-dir', required=True)
    p_agg.add_argument('--scenarios', nargs='+', required=True)

    args = parser.parse_args()
    if args.mode == 'run':
        sys.exit(run_phase(args))
    elif args.mode == 'finalize':
        sys.exit(finalize_phase(args))
    else:
        sys.exit(aggregate_phase(args))


if __name__ == '__main__':
    main()
