"""Bounded review controls for two ALREADY RUNNING isolated native games.

Parent owns builds, command wiring, -HoldAircraft -ConsistencyWorld launches,
matching empty managed profiles, and Restore.ps1. This file never launches or
builds a game. Dogfight needs a fresh lobby (runway spawn=1); campaign needs the
stock Anti-Armor mission (ArenaMissionName T04). Aircraft are discovered, not made.

  python -B native_consistency_review_controls.py RUN --mode dogfight --expected-sha256 HASH
  python -B native_consistency_review_controls.py RUN --mode campaign --expected-sha256 HASH
  python -B native_consistency_review_controls.py --self-test

Offline self-tests use invented dictionaries solely as validation fixtures;
they never write commands or instantiate ReviewRun/TerminalRun. A native run
requires an explicit exact DLL hash and preserves every probe.py raw receipt.
"""

import argparse
import copy
import hashlib
import json
import math
import re
import sys
import time
import traceback
import unittest
from pathlib import Path
from unittest import mock

from review_r3_support import ReviewRun, ROLES, player
from native_consistency_terminal import (
    TerminalRun, SetupFailure, NativeFailure, require, actor_for, record_key,
    verified, terminal_ok, terminal_errors, score_key,
)
from native_consistency_aircraft import ACTOR_FIELDS, native_errors, covers


FROZEN_CANDIDATE = 'DA54801F07F04C424B764498B1F98ADF219ACB43F9B4A43BF2E58F8E4AECB519'
TOLERANCES = {'positionMetres': .25, 'velocityMetresPerSecond': .05,
              'quaternionDotMinimum': .99999, 'fuelFloatKg': .02,
              'maximumResumeFuelBurnKg': .5, 'damageHp': .01}
OPEN_COUNTERS = ('OpenAcceptedRepairs', 'OpenInvalidations', 'OpenFactoryAttempts', 'OpenBadFrames')
PRODUCTION_COUNTERS = ('AcceptedRepairs', 'Invalidations', 'FactoryAttempts')
ATTRIBUTION_FIELDS = ('actor', 'attacker', 'attackerPeer', 'weapon', 'destructionReason')
HOST_HIT_PHASES = {'host_attributed_damage_setup': 5, 'host_attributed_fresh_hit': 1}


def numeric(value):
    return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value)


def positive_id(value):
    return type(value) is int and value > 0


def native_id(value):
    return type(value) is int and value != 0  # Unity instance IDs may be negative.


def stable_record(record):
    """Canonical bytes/identity, excluding time-varying passive application receipts."""
    key = 'payloadSha256' if 'payloadSha256' in record else 'payloadHash'
    return tuple(record[k] for k in ('id', 'version', 'kind', 'owner', 'life')) + (record[key].lower(),)


def damage_key(rows):
    return sorted((stable_record(row['record']), json.dumps(row['parts'], sort_keys=True),
                   json.dumps({k: row.get(k) for k in ATTRIBUTION_FIELDS}, sort_keys=True)) for row in rows)


def cw_verified(record):
    """CwRecord uses PascalCase application fields, unlike campaign records."""
    if not isinstance(record, dict) or not isinstance(record.get('application'), dict):
        return False
    a = record['application']
    return (positive_id(record.get('version')) and a.get('available') is True
            and a.get('Pending') is False and a.get('Deferred') is False
            and a.get('FailureSince') == -1 and a.get('VerifiedVersion') == record['version']
            and record.get('appliedVersion') == record['version'])


def check_pose(actual, baseline):
    for key, size, tolerance in (('absolutePosition', 3, .25), ('velocity', 3, .05)):
        left, right = actual[key], baseline[key]
        require(len(left) == len(right) == size and all(numeric(v) for v in left + right),
                'Unreadable native pose: ' + key)
        require(math.dist(left, right) <= tolerance, 'Held native pose changed: ' + key)
    left, right = actual['rotation'], baseline['rotation']
    require(len(left) == len(right) == 4 and all(numeric(v) for v in left + right), 'Unreadable rotation')
    norms = [math.sqrt(sum(v * v for v in q)) for q in (left, right)]
    require(all(abs(n - 1) <= .001 for n in norms), 'Invalid quaternion norm')
    require(abs(sum(a * b for a, b in zip(left, right))) / math.prod(norms) >= .99999,
            'Held native rotation changed')


def motion_pose(snapshot):
    m = snapshot['canonical']['motion']
    require(isinstance(m, dict), 'Canonical motion absent')
    return {'absolutePosition': [m['Pos' + k] for k in 'XYZ'],
            'velocity': [m['Vel' + k] for k in 'XYZ'],
            'rotation': [m['Rot' + k] for k in 'XYZW']}


def check_host_context(snapshot, baseline):
    require(snapshot['schema'] == 1 and snapshot['host'] is True and snapshot['phase'] == 'InGame',
            'Host passive schema/flight changed')
    require(all(snapshot[k] == baseline[k] for k in ('session', 'match', 'peer', 'life', 'epoch')),
            'Host session/match/peer/life/epoch changed')
    require(all(snapshot['record'][k] == baseline['record'][k] for k in ('id', 'life', 'owner', 'kind')),
            'Canonical host object identity changed')
    require(all(snapshot['canonical'][k] == baseline['canonical'][k] for k in ACTOR_FIELDS),
            'Canonical budgets/damage flags/loadout/radar/input coverage changed')
    require(score_key(snapshot['scores']) == score_key(baseline['scores']), 'Personal/team scores changed')
    require(snapshot['suppressedTypes'] == [], 'Packet suppression invalidates control')
    check_pose(motion_pose(snapshot), motion_pose(baseline))


def check_host_canonical(snapshot, baseline):
    check_host_context(snapshot, baseline)
    require(damage_key(snapshot['damage']) == damage_key(baseline['damage']), 'Canonical damage changed')


def live_host_damage(snapshot, source=None):
    """Independent decoded bytes AND actual native primary/parts; no receipt shortcut."""
    require(snapshot['canonical']['alive'] is True and snapshot['native']['present'] is True
            and len(snapshot['damage']) == 1, 'Living host and unique Damage record required')
    row = snapshot['damage'][0]
    require(row['record']['kind'] == 'Damage' and row['actor'] == snapshot['record']['id']
            and row['record']['owner'] == snapshot['peer'] and row['record']['life'] == snapshot['life']
            and row['destructionReason'] == 255, 'Damage identity/life/reason differs from living host')
    parts, native = row['parts'], snapshot['native']['parts']
    require(parts and len({p['key'] for p in parts}) == len(parts)
            and all(numeric(p['hp']) and p['hp'] > 0 and p['destroyed'] is False
                    and p['detached'] is False for p in parts), 'Nonfatal intact damage parts required')
    primary = [p for p in native if p.get('primary') is True]
    require(len(primary) == 1 and primary[0]['present'] is True and primary[0]['destroyed'] is False
            and numeric(primary[0]['hp']) and primary[0]['hp'] > 0, 'Living native primary Damage required')
    primary = primary[0]
    canonical = next((p for p in parts if p['key'] == primary['key']), None)
    require(canonical and abs(canonical['hp'] - primary['hp']) <= TOLERANCES['damageHp'],
            'Native primary HP differs from accepted Damage')
    errors = native_errors({'native': snapshot['native'], 'canonical': {'actor': snapshot['canonical'],
        'damage': row}, 'peer': snapshot['peer'], 'local': snapshot['peer']}, snapshot['native']['belt']['rounds'])
    require(not errors, 'Native host budgets/parts differ: ' + repr(errors))
    if source is not None:
        require((row['attacker'], row['attackerPeer'], row['weapon'])
                == (source['actorId'], source['peer'], 'Probe cannon'), 'Actual canonical weapon attribution differs')
    return row, canonical, primary


def check_hit_transition(before, after, source):
    check_host_context(after, before)
    old, old_part, old_native = live_host_damage(before)
    row, part, native = live_host_damage(after, source)
    require(before['root'] == after['root'] and before['native']['instance'] == after['native']['instance']
            and before['physics'] == after['physics'], 'Native hit replaced root or changed physics')
    check_pose(after['native'], before['native'])
    require(all(row['record'][k] == old['record'][k] for k in ('id', 'kind', 'owner', 'life'))
            and row['record']['version'] == ((old['record']['version'] + 1) & 0xffffffff or 1)
            and row['record']['payloadSha256'].lower() != old['record']['payloadSha256'].lower(),
            'One native hit must change the same Damage hash/version exactly once')
    require(part['key'] == old_part['key'] and 0 < part['hp'] < old_part['hp']
            and 0 < native['hp'] < old_native['hp'], 'Native hit did not produce positive nonfatal canonical/native HP loss')
    expected_parts = copy.deepcopy(old['parts'])
    next(p for p in expected_parts if p['key'] == part['key'])['hp'] = part['hp']
    require(row['parts'] == expected_parts, 'Small primary hit changed another part or destruction flags')
    return {'damageId': row['record']['id'], 'beforeVersion': old['record']['version'],
            'afterVersion': row['record']['version'], 'beforeHash': old['record']['payloadSha256'],
            'afterHash': row['record']['payloadSha256'], 'primaryPart': part['key'],
            'canonicalHpBefore': old_part['hp'], 'canonicalHpAfter': part['hp'],
            'nativeHpBefore': old_native['hp'], 'nativeHpAfter': native['hp'],
            **{k: row[k] for k in ATTRIBUTION_FIELDS}}


def client_damage_matches(snapshot, host, source):
    """Passive remote readback must reach the exact Damage version AND native HP/parts."""
    row, _, _ = live_host_damage(host, source)
    damage = snapshot['canonical']['damage']
    if (tuple(snapshot[k] for k in ('session', 'match', 'peer', 'life', 'epoch'))
            != tuple(host[k] for k in ('session', 'match', 'peer', 'life', 'epoch'))
            or snapshot['actorId'] != host['record']['id'] or snapshot['local'] != source['peer']
            or snapshot['isHost'] is not False or snapshot['readiness']['phase'] != 'InGame'
            or any(snapshot['canonical']['actor'][k] != host['canonical'][k] for k in ACTOR_FIELDS)
            or score_key(snapshot['scores']) != score_key(host['scores']) or not damage
            or snapshot['suppressedTypes'] != []
            or damage_key(snapshot['damageRecords']) != damage_key(host['damage'])
            or (damage['id'], damage['version'], damage['actor'], damage['parts'])
            != (row['record']['id'], row['record']['version'], row['actor'], row['parts'])):
        return False
    app = damage.get('application')
    return (app is not None and app.get('isVerified') is True
            and app.get('verifiedVersion') == damage['version'] and damage['appliedVersion'] == damage['version']
            and app.get('pending') is False and app.get('deferred') is False and app.get('failureSince') == -1
            and all(cw_verified(r['record']) for r in snapshot['damageRecords'])
            and not native_errors(snapshot, host['native']['belt']['rounds']))


def check_completion_preserved(snapshot, baseline, expected):
    f, old = snapshot['retained'], baseline['retained']
    check_retained(f, expected, 'host-radar')
    require(f['completion'] == old['completion'] and f['acceptedRepair'] == old['acceptedRepair']
            and all(f[k] == old[k] for k in OPEN_COUNTERS + PRODUCTION_COUNTERS + ('CompletedRepairs', 'ClosedAt'))
            and f['MonitorErrors'] == 0 and f['MonitorFinished'] is False
            and f['Restored'] is False and f['Released'] is False
            and f['originalRadarActive'] is False and f['originalRadarRegistrations'] == 0
            and f['componentUnityNull'] is True and f['rootUnityNull'] is True,
            'Fresh hit or passive captures changed completed repair/original radar cleanup')
    require(snapshot['repair'] == baseline['repair'] and snapshot['dialog']['open'] is False
            and snapshot['dialog']['nativeOpen'] is False and snapshot['dialog']['operation'] == 0,
            'Completed repair reopened/restarted during passive damage control')
    radar, old_radar = snapshot['native']['radar'], baseline['native']['radar']
    require(all(radar[k] == old_radar[k] for k in ('present', 'instance', 'ownerInstance', 'active', 'activeRegistrations')),
            'Replacement radar changed during passive damage control')


def check_host_preserved(snapshot, baseline, resume_at=None):
    check_host_canonical(snapshot, baseline)
    require(snapshot['physics'] == baseline['physics'], 'Enabled/physics flags changed during control')
    native, previous = snapshot['native'], baseline['native']
    require(native['present'] is True and native['enabled'] == previous['enabled']
            and native['type'] == previous['type'], 'Native host aircraft/type/enabled state changed')
    check_pose(native, previous)
    # Native readback independently checks budgets, weapon queues, belt and parts.
    shaped = {'native': native, 'canonical': {'actor': snapshot['canonical'],
              'damage': {'parts': snapshot['damage'][0]['parts']}}, 'peer': snapshot['peer'], 'local': snapshot['peer']}
    errors = native_errors(shaped, previous['belt']['rounds'], radar=False)
    require(not errors, 'Native budgets/parts differ: ' + repr(errors))
    fuel, old_fuel = native['fuelKg'], previous['fuelKg']
    require(numeric(fuel) and numeric(old_fuel) and min(fuel, old_fuel) >= 0, 'Unreadable native fuel')
    burn = old_fuel - fuel
    allowed, elapsed = .02, 0
    rates = (previous['fuelDrainKgps'], native['fuelDrainKgps'])
    require(all(numeric(r) and r >= 0 for r in rates), 'Unreadable native fuel drain rate')
    if resume_at is not None:
        elapsed = snapshot['unscaledTime'] - resume_at
        require(numeric(elapsed) and elapsed >= 0, 'Resume clock moved backwards')
        # Only time AFTER the real Resume command is eligible for native burn.
        # This is deliberately capped; the long broken/open dwell grants no fuel allowance.
        allowed += min(.5, elapsed * max(rates))
    require(-.02 <= burn <= allowed, 'Fuel refilled or drained beyond measured resumed-flow bound: '
            + repr({'burnKg': burn, 'allowedKg': allowed, 'resumeSeconds': elapsed, 'rates': rates}))
    return {'measuredBurnKg': burn, 'allowedBurnKg': allowed, 'resumeUnscaledSeconds': elapsed,
            'observedDrainKgps': rates, 'floatToleranceKg': .02}


def expected_host(snapshot):
    d, n, r = snapshot['dialog'], snapshot['native'], snapshot['record']
    return {'session': snapshot['session'], 'match': snapshot['match'], 'peer': snapshot['peer'],
            'epoch': snapshot['epoch'], 'object': r['id'], 'life': r['life'], 'native': n['instance'],
            'root': snapshot['root'], 'radar': n['radar']['instance'],
            'dialog': d['instance'], 'rearmOperation': d['operation']}


def expected_campaign(snapshot, entity):
    actor = actor_for(snapshot['campaign'], entity)
    require(actor is not None, 'Selected campaign actor disappeared', SetupFailure)
    return {'session': snapshot['session'], 'match': snapshot['match'], 'entity': entity,
            'object': actor['record']['id'], 'life': actor['record']['life'],
            'kind': actor['record']['kind'], 'native': actor['native']['instance'], 'root': actor['native']['root']}


def check_expected(expected, domain):
    fields = ('session', 'match', 'object') + (('peer', 'epoch', 'life') if domain == 'host-radar' else ('entity',))
    require(all(positive_id(expected.get(k)) for k in fields), 'Incomplete scope/object/life pins', SetupFailure)
    fields = ('native', 'root') + (('radar', 'dialog', 'rearmOperation') if domain == 'host-radar' else ())
    require(all(native_id(expected.get(k)) for k in fields), 'Incomplete exact native/dialog/Radar pins', SetupFailure)
    if domain == 'campaign-component':
        require(expected.get('kind') in ('Vehicle', 'CampaignAircraft'), 'Invalid campaign kind', SetupFailure)
        # Production registers campaign actors with life=0. Still pin it exactly.
        require(type(expected.get('life')) is int and expected['life'] >= 0, 'Campaign life pin absent', SetupFailure)


def check_retained(retained, expected, domain):
    require(isinstance(retained, dict), 'Original native reference receipt absent')
    mapping = {'SessionId': 'session', 'Match': 'match', 'ObjectId': 'object', 'Life': 'life',
               'ComponentId': 'native', 'RootId': 'root'}
    mapping.update({'Epoch': 'epoch'} if domain == 'host-radar' else {'Entity': 'entity'})
    require(retained['Domain'] == domain and all(retained[k] == expected[v] for k, v in mapping.items()),
            'Retained fault is not the exact original scoped allocation')
    require(retained['componentReferenceNull'] is False and retained['rootReferenceNull'] is False,
            'Original managed component/root references were lost')


def check_injection(receipt, expected, domain):
    check_expected(expected, domain)
    require(receipt['expected'] == expected, 'Injection did not echo exact original expectations')
    require(receipt['versionGuard'] == 'atomic-current-before-and-after', 'Atomic current-version guard absent')
    before, after = receipt['before'], receipt['after']
    require(before['schema'] == after['schema'] == 1, 'Unknown review snapshot schema')
    require(all(before[k] == after[k] == expected[k] for k in ('session', 'match')), 'Injection scope changed')
    if domain == 'host-radar':
        r, a = before['record'], after['record']
        require(expected_host(before) == expected, 'Actual injection baseline differs from pinned host/dialog')
        require(before['canonical'] == after['canonical'] and damage_key(before['damage']) == damage_key(after['damage'])
                and before['scores'] == after['scores'], 'Host injection changed authoritative state')
        require(before['native']['radar']['present'] is True and after['native']['radar']['present'] is False,
                'Exact Radar-reference loss was not observed')
        require(before['native']['instance'] == after['native']['instance'] == expected['native']
                and before['root'] == after['root'] == expected['root'], 'Injection replaced native/root')
        require(before['physics'] == after['physics'], 'Injection edited enabled/physics flags')
        require({k: v for k, v in before['native'].items() if k != 'radar'}
                == {k: v for k, v in after['native'].items() if k != 'radar'},
                'Radar-only injection changed another native field')
        require(after['retained']['originalRadarIdentity'] == expected['radar'], 'Original Radar reference not retained')
    else:
        b = actor_for(before['campaign'], expected['entity'])
        c = actor_for(after['campaign'], expected['entity'])
        require(expected_campaign(before, expected['entity']) == expected, 'Actual campaign injection pins differ')
        require(b['canonical']['alive'] is True and verified(b), 'Injection baseline was not living/current verified', SetupFailure)
        r, a = b['record'], c['record']
        require(b['canonical'] == c['canonical'] and damage_key(b['damage']) == damage_key(c['damage'])
                and before['campaign']['scores'] == after['campaign']['scores'], 'Component loss changed canonical state')
        require(after['retained']['componentUnityNull'] is True and after['retained']['rootUnityNull'] is False,
                'Component-only loss must destroy component and retain independent root')
    require(stable_record(r) == stable_record(a) == stable_record(receipt['pinnedRecord'])
            and positive_id(receipt['pinnedVersion']) and receipt['pinnedVersion'] == r['version'],
            'Exact pinned before/after current record bytes/version differ')
    check_retained(after['retained'], expected, domain)
    return before, after


def check_open(snapshot, baseline, expected):
    check_retained(snapshot['retained'], expected, 'host-radar')
    f, d, n = snapshot['retained'], snapshot['dialog'], snapshot['native']
    require(d['open'] is True and d['nativeOpen'] is True and d['instance'] == expected['dialog']
            and d['operation'] == expected['rearmOperation'], 'Exact real rearm dialog/operation changed')
    require(all(d[k] == expected['native'] for k in ('aircraft', 'flightAircraft', 'playerAircraft', 'spawnerAircraft')),
            'Native rearm aircraft ownership changed')
    require(snapshot['root'] == expected['root'] and n['instance'] == expected['native']
            and f['componentUnityNull'] is False and f['rootUnityNull'] is False,
            'Original aircraft/root replaced during open dialog')
    require(n['radar']['present'] is False, 'Radar was repaired while real dialog remained open')
    require(all(f[k] == 0 for k in OPEN_COUNTERS + PRODUCTION_COUNTERS)
            and f['addedAircraftWhileOpen'] == [] and f['MonitorErrors'] == 0
            and f['MonitorFinished'] is False and f['ClosedAt'] < 0
            and f['Restored'] is False and f['Released'] is False,
            'Frame/production observers detected open repair, new allocation, early close or lost observation')
    require(snapshot['repair']['operation'] == 0 and snapshot['repair']['restoring'] is False
            and snapshot['repair']['restorePending'] is False, 'Native repair is pending while dialog open')
    return check_host_preserved(snapshot, baseline)


def host_recovered(snapshot, baseline, expected):
    f, n, d = snapshot['retained'], snapshot['native'], snapshot['dialog']
    check_retained(f, expected, 'host-radar')
    require(all(f[k] == 0 for k in OPEN_COUNTERS) and f['addedAircraftWhileOpen'] == []
            and f['MonitorErrors'] == 0 and f['MonitorFinished'] is False,
            'Open-window observer violation or expired observation persisted after resume')
    if not (n['present'] and native_id(snapshot['root']) and snapshot['root'] != expected['root']
            and n['instance'] != expected['native'] and f['rootUnityNull'] and f['componentUnityNull']):
        return False
    if f['originalRadarActive'] is not False or f['originalRadarRegistrations'] != 0:
        return False
    completion = f.get('completion')
    if not completion or f.get('CompletedRepairs') != 1 or completion['completed'] is not True:
        return False
    if (tuple(completion[k] for k in ('session', 'match', 'life', 'epoch'))
            != tuple(snapshot[k] for k in ('session', 'match', 'life', 'epoch'))
            or not native_id(completion['repair']) or completion['repair'] != f.get('acceptedRepair')
            or completion['native'] != n['instance'] or completion['root'] != snapshot['root']
            or not cw_verified(completion['actor'])
            or completion['actor']['viewNative'] != n['instance']
            or any(completion['actor'][k] != snapshot['record'][k] for k in ('id', 'life', 'owner', 'kind'))
            or not covers(completion['actor']['version'], snapshot['record']['version'])
            or not covers(completion['actor']['version'], snapshot['record'].get('appliedVersion'))
            or not covers(completion['actor']['version'], snapshot['record']['application'].get('VerifiedVersion'))
            or snapshot['record']['application'].get('Pending') is not False
            or snapshot['record']['application'].get('Deferred') is not False
            or damage_key(completion['damage']) != damage_key(snapshot['damage'])
            or not all(cw_verified(row['record']) for row in completion['damage'])):
        return False
    r = n['radar']
    return (d['open'] is False and d['nativeOpen'] is False and d['operation'] == 0
            and all(d[k] == n['instance'] for k in ('flightAircraft', 'playerAircraft', 'spawnerAircraft'))
            and r['present'] is True and native_id(r['instance']) and r['instance'] != expected['radar']
            and native_id(n['targetInstance']) and r['ownerInstance'] == n['targetInstance']
            and r['active'] == baseline['canonical']['radarActive']
            and r['activeRegistrations'] == int(baseline['canonical']['radarActive'])
            and all(f[k] == 1 for k in PRODUCTION_COUNTERS)
            and f['Restored'] is False and f['Released'] is False
            and snapshot['repair']['operation'] == 0 and snapshot['repair']['restoring'] is False
            and snapshot['repair']['restorePending'] is False
            and snapshot['repair']['bodyRoot'] == n['instance']
            and snapshot['record']['viewNative'] == n['instance']
            and len(snapshot['damage']) == 1 and all(cw_verified(row['record']) for row in snapshot['damage']))


def check_old_root(snapshot, expected):
    f = snapshot['retained']
    check_retained(f, expected, 'campaign-component')
    require(f['componentUnityNull'] is True and f['rootUnityNull'] is True,
            'Independently retained original campaign RootId survives terminal cleanup')
    actor = actor_for(snapshot['campaign'], expected['entity'])
    roots = [r for r in actor['observedRoots'] if (r['componentId'], r['rootId']) == (expected['native'], expected['root'])]
    require(roots and all(r['componentUnityNull'] is True and r['rootUnityNull'] is True for r in roots),
            'Original component/root destruction missing from campaign lifetime observations')


class ControlsRun(TerminalRun):
    def __init__(self, options):
        self.native_ready = False
        self.deadline = time.monotonic() + options.wall_timeout
        self.finalizing = False
        self.owned_fault = None
        self.host_hit_peer = None
        self.host_hit_source = None
        self.host_hit_armed = False
        self.host_hits_sent = set()
        self.trace = []
        super().__init__(options)  # Reuse actual DLL/game/probe/isolation hashes and log start marks.
        self.path = self.path.rename(self.root / ('native-consistency-review-controls-' + str(time.time_ns()) + '.json'))
        self.save('driver', {'path': str(Path(__file__).resolve()),
                            'sha256': hashlib.sha256(Path(__file__).read_bytes()).hexdigest(),
                            'options': vars(options), 'command': sys.argv,
                            'frozenCandidate08': FROZEN_CANDIDATE})
        self.save('boundary', {'nativeExecution': True, 'parentOwnsLaunchBuildAndRestoration': True,
            'observationsPassive': True, 'packetSuppression': False, 'manufacturedTargets': False,
            'damageStimulus': 'Dogfight: exactly one host-own hit amount 5 before rearm, then one fresh hit amount 1 after repair; native ApplyDamageFromImpact, actual Client SourceTarget, Probe cannon. Campaign: campaign_hit / native ApplyDebugDamage.',
            'hostFault': 'Only captured host Radar reference removed. Its UniAircraft Update AND existing FixedUpdate guard skip the broken component; replacement is not skipped.',
            'physics': 'No fault-time enabled/physics edits. Normal hold release/rehold is used only BEFORE fault to settle runway eligibility.',
            'fuel': 'Normal elapsed native burn only; no HP/ammo/fuel writes or refill.',
            'noClaim': ['normal flight performance', 'physical projectile damage from controlled hit calls', 'Internet/Steam'],
            'preparationNativeRuns': 0})
        self.save('tolerances', TOLERANCES)
        ready = {r: json.loads((self.root / r / 'ready.json').read_text(encoding='utf-8-sig')) for r in ROLES}
        require(all(v['batchMode'] is True and v['silent'] is True and v['graphics'] == 'Null' for v in ready.values()),
                'Actual READY isolation receipts missing', SetupFailure)
        self.save('ready_receipts', ready)
        self.native_ready = True
        self.save('faults_before', {r: self.call(r, 'runtime_faults') for r in ROLES})

    def call(self, role, action, **args):
        require(self.finalizing or time.monotonic() < self.deadline, 'Overall bounded wall deadline expired')
        # A closed command surface makes accidental manual repair/suppression impossible.
        allowed = {'status', 'runtime_faults', 'ready', 'selection', 'start', 'buttons', 'click', 'review_state',
                   'mod_sync_status', 'mod_profile_status', 'campaign_missions', 'hold', 'open_rearm',
                   'gun_once', 'review_rearm', 'campaign_hit', 'disconnect', 'reconnect', 'join_mission',
                   'consistency_review_controls', 'consistency_world', 'consistency_aircraft', 'hit'}
        require(action in allowed, 'Command outside review-control boundary: ' + action)
        if action == 'consistency_aircraft':
            require(role in ROLES and set(args) == {'op', 'peer'} and args['op'] == 'status'
                    and positive_id(args['peer']), 'Only passive explicit-peer aircraft status allowed')
        if action == 'consistency_review_controls' and args.get('domain') == 'aircraft-readback':
            require(role in ROLES and set(args) == {'domain', 'op', 'peer'} and args['op'] == 'status'
                    and positive_id(args['peer']), 'Only passive exact-damage aircraft readback allowed')
        if action == 'hit':
            source = getattr(self, 'host_hit_source', None)
            require(not self.finalizing and self.options.mode == 'dogfight' and role == 'Host'
                    and self.phase in HOST_HIT_PHASES and self.phase not in self.host_hits_sent
                    and self.host_hit_armed and source and positive_id(self.host_hit_peer)
                    and positive_id(source['peer']) and source['peer'] != self.host_hit_peer
                    and set(args) == {'peer', 'source', 'amount'} and all(type(v) is int for v in args.values())
                    and args == {'peer': self.host_hit_peer, 'source': source['peer'], 'amount': HOST_HIT_PHASES[self.phase]},
                    'Only the one armed bounded host-own native hit in each explicit damage phase is allowed')
            # Consume BEFORE dispatch. A lost acknowledgement must never cause a second hit.
            self.host_hit_armed = False
            self.host_hits_sent.add(self.phase)
        if action == 'review_rearm':
            require(args == {} or args == {'op': 'control', 'control': 'resume'}, 'Only native rearm status/Resume allowed')
        if action == 'consistency_world':
            require((args.get('domain'), args.get('op')) in
                    (('campaign', 'observe'), ('campaign', 'detach-observers'), ('scores', 'status')),
                    'Only passive existing world helpers allowed')
        event = {'role': role, 'action': action, 'parameters': args, 'startedWall': time.monotonic(), 'phase': self.phase}
        self.trace.append(event)
        try:
            result = super().call(role, action, **args)
            event['ok'] = True
            return result
        except Exception as exc:
            event.update(ok=False, error=repr(exc))
            raise
        finally:
            event['finishedWall'] = time.monotonic()
            # probe.py owns full immutable native outcomes; this index preserves ordering.
            self.save('command_order', self.trace)

    def log_receipt(self):
        """Retain the complete inherited scan, explicitly classify the induced repair warning.

        The frozen candidate emits a Warning for an accepted same-life repair.
        That exact scoped message is expected ONLY after independent successful
        reconstruction, and is still surfaced verbatim. All other new diagnostics
        keep the inherited failure policy; a warning never proves native success.
        """
        try:
            return super().log_receipt()
        except NativeFailure as exc:
            if str(exc) != 'New Unity/BepInEx diagnostics require review; native controls do not waive them':
                raise  # In particular, never waive replaced/truncated logs using old findings.
            findings = self.evidence.get('new_runtime_diagnostics')
            pin = self.evidence.get('original_fault_expectation', {}).get('expected', {})
            counts = self.evidence.get('production_repair_receipt', {})
            events = self.evidence.get('production_repair_events', [])
            completed = any(o.get('stage') == 'host_rearm_radar_control' and o.get('status') == 'PASS' for o in self.outcomes)
            accepted = [e for e in events if e.get('kind') == 'accepted' and e.get('open') is False
                        and positive_id(e.get('version'))]
            if not (findings and pin and completed and counts.get('AcceptedRepairs', 0) > 0 and accepted):
                raise
            host = next(r for r in self.receipts if r['Role'] == 'Host')
            paths = {str(self.root / 'Host' / 'unity.log'), str(Path(host['Directory']) / 'BepInEx/LogOutput.log')}
            expected = ('Repairing local native aircraft actor=' + str(pin['object'])
                        + ' life=' + str(pin['life']) + ' epoch=' + str(pin['epoch']))
            per_file = {}
            for item in findings:
                if not (item['path'] in paths and item['category'] == 'warning_requires_review'
                        and re.fullmatch(r'\[Warning\s*:[^\]]+\]\s+\[[^\]]+\]\s+' + re.escape(expected), item['text'].strip())):
                    raise
                per_file[item['path']] = per_file.get(item['path'], 0) + 1
            if any(n > counts['AcceptedRepairs'] for n in per_file.values()):
                raise
            self.save('expected_induced_repair_diagnostics', {'reason': 'Exact scoped frozen-candidate accepted-repair warning; independently completed reconstruction required',
                'diagnostics': findings, 'countsByLog': per_file, 'acceptedRepairs': counts['AcceptedRepairs'],
                'actualAcceptedEvents': accepted})

    def assert_terminals(self, camp, role):
        require(self.keys and set(self.keys) == {t['entity'] for t in self.targets}, 'Missing exact terminal target inventory')
        super().assert_terminals(camp, role)
        for target in self.targets:
            actor = actor_for(camp, target['entity'])
            require(actor['record']['life'] == target['client']['record']['life']
                    and actor['record']['kind'] == target['kind'], 'Terminal life/kind changed')
            if role == 'Client':
                a = actor['record']['application']
                require(numeric(a['verifiedAt']) and a['verifiedAt'] >= 0
                        and type(a['checks']) is int and a['checks'] >= 0,
                        'Terminal verification/audit clock is unreadable')

    def control(self, role, domain, op='status', **args):
        result = self.call(role, 'consistency_review_controls', domain=domain, op=op, **args)
        if op == 'status':
            require(result.get('schema') == 1, 'Missing passive review-controls schema 1', SetupFailure)
        return result

    def inject(self, role, domain, expected, **args):
        check_expected(expected, domain)
        # Save ownership BEFORE sending: a timed-out response may still have injected.
        self.owned_fault = {'role': role, 'domain': domain, 'expected': copy.deepcopy(expected), **args}
        self.save('original_fault_expectation', self.owned_fault)
        deadline = time.monotonic() + 8
        while True:
            try:
                receipt = self.control(role, domain, 'inject', expected=expected, pinCurrentVersion=True, **args)
                break
            except RuntimeError as exc:
                # The C# gate is before ALL mutation. Never repair/freeze state to
                # obtain a baseline, or retry a command that could have injected.
                if domain == 'campaign-component' and 'REVIEW_SETUP_NOT_VERIFIED:' in str(exc):
                    require(time.monotonic() < deadline, 'Current campaign version never became verified before fault', SetupFailure)
                    time.sleep(.1)
                    continue
                if 'REVIEW_GUARD_MISMATCH ' in str(exc):
                    raise SetupFailure('Exact native fault scope/identity changed before injection: ' + str(exc)) from exc
                raise
        self.save('atomic_injection', receipt)
        return receipt

    def cleanup_fault(self):
        if self.owned_fault is None:
            return
        f = self.owned_fault
        # Scope pins are ALWAYS the original injection, including after reconstruction.
        result = self.control(f['role'], f['domain'], 'cleanup', expected=f['expected'])
        self.save('fault_cleanup', result)
        require(result['outcome'] in ('nothing-owned', 'observation-released',
                    'original-radar-reference-restored-to-untouched-original-root'),
                'Exact original cleanup refused: ' + repr(result))
        if result.get('retained'):
            check_retained(result['retained'], f['expected'], f['domain'])
            require(result['retained']['Released'] is True, 'Cleanup failed to release owned observation')
        self.owned_fault = None

    def aircraft_status(self, role, peer):
        return self.call(role, 'consistency_review_controls', domain='aircraft-readback', op='status', peer=peer)

    def pin_host_hit_source(self, host):
        states = self.states('host_hit_actual_peers')
        peer = states['Client']['local']
        require(states['Host']['local'] == host['peer'] and positive_id(peer) and peer != host['peer']
                and all(s['state'] == 'InGame' and s['session'] == host['session'] and s['match'] == host['match']
                        and len(s['players']) == 2 for s in states.values()), 'Actual two-player host/source scope absent', SetupFailure)
        pair = {r: self.aircraft_status(r, peer) for r in ROLES}
        self.save('host_hit_source_readbacks', pair)
        for role, s in pair.items():
            require(s['local'] == states[role]['local'] and s['peer'] == peer
                    and s['session'] == host['session'] and s['match'] == host['match']
                    and s['canonical']['actor']['alive'] is True and s['native']['present'] is True
                    and native_id(s['native']['targetInstance']) and positive_id(s['actorId'])
                    and all(s[k] == pair['Host'][k] for k in ('actorId', 'life', 'epoch')),
                    'SourceTarget is not the actual live Client aircraft on both peers', SetupFailure)
        s = pair['Host']
        self.host_hit_peer = host['peer']
        self.host_hit_source = {k: s[k] for k in ('session', 'match', 'peer', 'actorId', 'life', 'epoch')}
        self.host_hit_source.update(native=s['native']['instance'], target=s['native']['targetInstance'])
        self.save('host_hit_source_pins', self.host_hit_source)

    def host_hit(self, baseline, phase):
        self.phase = phase
        amount = HOST_HIT_PHASES[phase]
        source = self.host_hit_source
        current_source = self.aircraft_status('Host', source['peer'])
        require(all(current_source[k] == source[k] for k in ('session', 'match', 'peer', 'actorId', 'life', 'epoch'))
                and current_source['canonical']['actor']['alive'] is True
                and current_source['native']['instance'] == source['native']
                and current_source['native']['targetInstance'] == source['target'], 'Original actual source aircraft changed')
        before = self.control('Host', 'host-radar')
        check_host_canonical(before, baseline)
        require(before['native']['instance'] == baseline['native']['instance'] and before['root'] == baseline['root'],
                'Host native identity changed before bounded hit')
        if self.owned_fault is not None:
            check_completion_preserved(before, baseline, self.owned_fault['expected'])
        _, primary, _ = live_host_damage(before)
        require(primary['hp'] > amount * 2 and before['dialog']['open'] is False
                and before['dialog']['nativeOpen'] is False and before['dialog']['operation'] == 0,
                'Small native hit requires ample living HP and a closed rearm dialog')
        self.save(phase + '_before', {'host': before, 'source': current_source})
        self.host_hit_armed = True
        self.save(phase + '_native_hit', self.call('Host', 'hit', peer=self.host_hit_peer, source=source['peer'], amount=amount))
        samples = []

        def sample():
            s = self.control('Host', 'host-radar')
            samples.append(s)
            self.save(phase + '_capture_samples', samples)
            check_host_context(s, before)
            return s

        after = self.wait(phase + '_captured', sample,
            lambda s: damage_key(s['damage']) != damage_key(before['damage']), 12)
        self.save(phase + '_measured_transition', check_hit_transition(before, after, source))
        if self.owned_fault is not None:
            check_completion_preserved(after, before, self.owned_fault['expected'])
        self.wait(phase + '_client_native_convergence', lambda: self.aircraft_status('Client', self.host_hit_peer),
                  lambda s: client_damage_matches(s, after, source), 15)
        return after

    def stable_host_damage(self, baseline, stage, expected=None):
        self.phase = stage
        samples = []

        def sample():
            host = self.control('Host', 'host-radar')
            client = self.aircraft_status('Client', self.host_hit_peer)
            pair = {'host': host, 'client': client}
            samples.append(pair)
            self.save(stage + '_samples', samples)
            check_host_canonical(host, baseline)
            live_host_damage(host, self.host_hit_source)
            require(host['native']['instance'] == baseline['native']['instance'] and host['root'] == baseline['root'],
                    'No-input capture replaced the native host')
            require(host['physics'] == baseline['physics'], 'No-input capture changed physics')
            check_pose(host['native'], baseline['native'])
            require(client_damage_matches(client, host, self.host_hit_source), 'Converged client Damage/native parts regressed')
            if expected is not None:
                # A new hit intentionally advances Damage beyond the immutable completion
                # proof; do not alter that proof or call host_recovered against the new hit.
                check_completion_preserved(host, baseline, expected)
                if damage_key(baseline['damage']) == damage_key(baseline['retained']['completion']['damage']):
                    require(host_recovered(host, baseline, expected), 'Completed recovery proof regressed before the fresh hit')
            return pair

        self.wait(stage, sample, lambda p: len(samples) >= 3
                  and p['host']['unscaledTime'] - samples[0]['host']['unscaledTime'] >= 2, 15)
        self.save(stage + '_boundary', 'At least three no-input samples over at least two native unscaled seconds; not a long soak.')

    def dogfight(self):
        self.phase = 'dogfight_setup'
        states = self.wait('fresh_lobby', self.states, lambda ss: all(
            s.get('state') in ('HostingLobby', 'ClientLobby') and len(s.get('players') or []) == 2
            and s.get('heldForStateTest') is True for s in ss.values()), 60, SetupFailure)
        require(states['Host']['state'] == 'HostingLobby', 'Fresh host lobby required', SetupFailure)
        ReviewRun.start(self, campaign=False, spawn=1)
        initial = self.control('Host', 'host-radar')
        # status under this control requires hold. Use ordinary read-only rearm/status
        # while physics is released, then always rehold even on setup failure.
        try:
            self.save('runway_release_hold', self.call('Host', 'hold', enabled=False))
            start = self.call('Host', 'status')['realtime']
            self.wait('actual_runway_settle_and_eligibility', lambda: {
                'state': self.call('Host', 'status'), 'rearm': self.call('Host', 'review_rearm')},
                lambda x: x['rearm']['canRearm'] is True and x['state']['realtime'] - start >= 2, 35, SetupFailure)
        finally:
            # Rehold remains mandatory even if the overall work deadline expired.
            previous = self.finalizing
            self.finalizing = True
            try:
                self.save('runway_rehold', self.call('Host', 'hold', enabled=True))
            finally:
                self.finalizing = previous
        settled = self.control('Host', 'host-radar')
        require(settled['dialog']['canRearm'] is True, 'Natural runway eligibility lost after rehold', SetupFailure)
        if not self.options.skip_gun:
            old_ammo = settled['canonical']['gunAmmo']
            self.save('native_gun_once', self.call('Host', 'gun_once'))
            settled = self.wait('spent_canonical_gun_baseline', lambda: self.control('Host', 'host-radar'),
                lambda s: s['canonical']['gunAmmo'] == s['native']['gunAmmo'] < old_ammo, 15, SetupFailure)
        self.save('natural_spent_resources', {'initialFuelKg': initial['native']['fuelKg'],
            'settledFuelKg': settled['native']['fuelKg'], 'burnKg': initial['native']['fuelKg'] - settled['native']['fuelKg'],
            'gunStimulusUsed': not self.options.skip_gun, 'gunAmmo': settled['canonical']['gunAmmo']})
        require(numeric(initial['native']['fuelKg']) and numeric(settled['native']['fuelKg'])
                and initial['native']['fuelKg'] - settled['native']['fuelKg'] > .02,
                'No measurable naturally spent native fuel baseline; no fuel injection permitted', SetupFailure)
        self.pin_host_hit_source(settled)
        settled = self.host_hit(settled, 'host_attributed_damage_setup')
        self.stable_host_damage(settled, 'attributed_baseline_no_input')
        self.save('actual_open_rearm', self.call('Host', 'open_rearm'))
        opened = self.wait('exact_open_dialog', lambda: self.control('Host', 'host-radar'),
            lambda s: s['dialog']['open'] is True and s['dialog']['nativeOpen'] is True
            and s['dialog']['operation'] != 0 and s['native']['radar']['present'], 12, SetupFailure)
        expected = expected_host(opened)
        require(all(opened[k] == settled[k] for k in ('session', 'match', 'life', 'epoch', 'root'))
                and all(opened['canonical'][k] == settled['canonical'][k] for k in ACTOR_FIELDS)
                and damage_key(opened['damage']) == damage_key(settled['damage']),
                'Opening the real menu changed epoch, budgets, damage, root or life', SetupFailure)
        check_host_canonical(opened, settled)
        require(opened['canonical']['alive'] is True and len(opened['damage']) == 1,
                'Living actor and exact canonical damage baseline required', SetupFailure)
        self.score_baseline = score_key(opened['scores'])
        self.phase = 'host_radar_fault'
        receipt = self.inject('Host', 'host-radar', expected)
        before, broken = check_injection(receipt, expected, 'host-radar')
        check_host_canonical(before, opened)  # Never silently replace the attributed baseline at the fault boundary.
        self.save('immediate_broken_preservation', check_open(broken, before, expected))
        samples = [broken]

        def open_sample():
            s = self.control('Host', 'host-radar')
            samples.append(s)
            self.save('open_dialog_samples', samples)
            check_open(s, before, expected)
            return s

        end = self.wait('open_native_dwell', open_sample,
            lambda s: s['unscaledTime'] - broken['unscaledTime'] >= self.options.open_seconds
            and s['retained']['OpenFrames'] >= 2, 30)
        self.save('open_dwell_receipt', {'nativeUnscaledSeconds': end['unscaledTime'] - broken['unscaledTime'],
            'counters': {k: end['retained'][k] for k in OPEN_COUNTERS}, 'openFrames': end['retained']['OpenFrames'],
            'addedAircraftWhileOpen': end['retained']['addedAircraftWhileOpen']})
        # Last exact dialog/operation check immediately precedes the ONLY permitted
        # close action: native ResumeButton.onClick. Never refill/select loadout.
        check_open(end, before, expected)
        self.phase = 'real_resume_scheduler_repair'
        resumed = self.call('Host', 'review_rearm', op='control', control='resume')
        self.save('real_resume_button', resumed)
        self.wait('actual_native_resume_closed', lambda: self.call('Host', 'review_rearm'),
                  lambda value: value['menuOpen'] is False and value['selectorOpen'] is False, 10)
        # End-of-open time is the earliest possible resume; its small command gap
        # is reported. The observer ClosedAt below is the exact first closed frame.
        repair_samples = []

        def repaired_sample():
            s = self.control('Host', 'host-radar')
            repair_samples.append(s)
            self.save('ordinary_scheduler_samples', repair_samples)
            require(all(s['retained'][k] == 0 for k in OPEN_COUNTERS), 'Production ran during open dialog')
            check_host_canonical(s, before)
            return s

        repaired = self.wait('same_life_native_reconstruction', repaired_sample,
                             lambda s: host_recovered(s, before, expected), 35)
        closed_at = repaired['retained']['ClosedAt']
        require(numeric(closed_at) and closed_at >= end['unscaledTime'], 'Actual closed-frame receipt missing')
        fuel = check_host_preserved(repaired, before, resume_at=closed_at)
        self.save('reconstruction_preservation', fuel)
        self.save('production_repair_receipt', {k: repaired['retained'][k] for k in PRODUCTION_COUNTERS})
        self.save('production_repair_events', repaired['retained']['events'])
        self.save('successful_native_completion_proof', repaired['retained']['completion'])
        self.save('detached_original_radar_diagnostic', {k: repaired['retained'][k]
                  for k in ('originalRadarIdentity', 'originalRadarActive', 'originalRadarRegistrations')})
        self.save('detached_original_radar_boundary', 'The deliberately detached managed helper remains retained for observation. '
                  'Production must retire its active registration through the existing owned warning helper. '
                  'No observer edits it; old root destruction and new own-target/registration are asserted independently.')
        self.wait('restored_client_native_damage', lambda: self.aircraft_status('Client', self.host_hit_peer),
                  lambda s: client_damage_matches(s, repaired, self.host_hit_source), 15)
        self.stable_host_damage(repaired, 'restored_attributed_no_input', expected)
        fresh = self.host_hit(repaired, 'host_attributed_fresh_hit')
        self.stable_host_damage(fresh, 'fresh_hit_no_input', expected)
        self.outcomes.append({'stage': 'host_rearm_radar_control', 'status': 'PASS',
            'oldRoot': expected['root'], 'newRoot': repaired['root'], 'life': repaired['life'],
            'epoch': repaired['epoch'], 'currentActorVersion': repaired['record']['version'],
            'currentDamageVersions': [d['record']['version'] for d in repaired['damage']], 'fuel': fuel,
            'attributedNonfatalBaseline': True, 'freshHitDamageVersion': fresh['damage'][0]['record']['version'],
            'freshHitClientNativeConverged': True, 'physicalProjectileClaim': False})
        self.cleanup_fault()

    def select_component(self):
        self.phase = 'target_setup'
        wanted = 'Vehicle' if self.options.component == 'vehicle' else 'CampaignAircraft'
        census = []

        def discover():
            sample = self.sample('natural_component_discovery')
            self.continuity(sample)
            rows, chosen = [], None
            for h in sample['campaigns']['Host']['actors']:
                if h['record']['kind'] != wanted:
                    continue
                c = actor_for(sample['campaigns']['Client'], h['entity'])
                n = h['native']
                eligible = (h['canonical']['alive'] is True and h['canonical']['destroyed'] is False
                    and native_id(n['instance']) and n['primaryDestroyed'] is False and n['invincible'] is False
                    and numeric(n['hp']) and n['hp'] > 0 and numeric(n['damageMultiplier']) and n['damageMultiplier'] > 0
                    and c is not None and c['canonical']['alive'] is True and c['canonical']['destroyed'] is False
                    and native_id(c['native']['instance']) and native_id(c['native']['root']) and verified(c)
                    and c['record']['id'] == h['record']['id'] and c['record']['life'] == h['record']['life'])
                rows.append({'entity': h['entity'], 'kind': wanted, 'eligible': eligible, 'host': h, 'client': c})
                if eligible and chosen is None:
                    chosen = {'entity': h['entity'], 'kind': wanted, 'host': h, 'client': c}
            census.append({'unscaledTime': sample['campaigns']['Host']['unscaledTime'], 'rows': rows})
            self.save('natural_component_census', census)
            return chosen

        target = self.wait('selected_natural_component', discover, lambda v: v is not None,
                           self.options.target_wait_seconds, SetupFailure)
        self.targets = [target]  # TerminalRun.campaign/reconnect/dwell use this exact selection.
        return target

    def campaign_component(self):
        self.bootstrap()  # Sets actual scope, both peers, lives, host root, mission and stock provenance.
        provenance = self.evidence['stock_spawn_provenance']
        require(self.mission_name == provenance['selection']['CampaignMissionName']
                and provenance['selection']['ArenaMissionName'] == 'T04'
                and provenance.get('stockPath') and len(provenance.get('stockSha256', '')) == 64,
                'Actual Anti-Armor/T04 stock file provenance is required', SetupFailure)
        target = self.select_component()
        entity = target['entity']
        selected = self.control('Client', 'campaign-component', entity=entity)
        expected = expected_campaign(selected, entity)
        self.phase = 'campaign_component_loss_then_terminal'
        receipt = self.inject('Client', 'campaign-component', expected, entity=entity)
        # NO other native command, repair wait, packet or reinsertion between these
        # two calls. Check the already-returned atomic receipt in Python first.
        check_injection(receipt, expected, 'campaign-component')
        self.save('immediate_native_host_hit', self.call('Host', 'campaign_hit', entity=entity, amount=10000))
        ordering = []

        def terminal_sample():
            sample = self.sample('component_terminal_settling')
            self.continuity(sample)
            client = actor_for(sample['campaigns']['Client'], entity)
            ordering.append({'wall': sample['wall'], 'clientFrame': sample['campaigns']['Client']['frame'],
                'clientUnscaledTime': sample['campaigns']['Client']['unscaledTime'],
                'alive': client['canonical']['alive'] if client else None,
                'native': client['native'] if client else None, 'record': client['record'] if client else None,
                'livingRepairObserved': bool(client and client['canonical']['alive'] and verified(client)
                    and native_id(client['native']['instance']) and client['native']['instance'] != expected['native'])})
            self.save('measured_component_terminal_order', {'samples': ordering,
                'livingRepairObservedBeforeTerminal': any(s['livingRepairObserved'] for s in ordering),
                'limit': 'Sampled observation only; no claim about unobserved frames or cross-process clock ordering.'})
            return sample

        def terminal(sample):
            h = actor_for(sample['campaigns']['Host'], entity)
            c = actor_for(sample['campaigns']['Client'], entity)
            return (h is not None and c is not None and h['canonical']['alive'] is False
                and (target['kind'] == 'CampaignAircraft' or h['canonical']['destroyed'] is True)
                and record_key(h) == record_key(c) and terminal_ok(c))

        final = self.wait('exact_current_terminal', terminal_sample, terminal, 35)
        terminal_actor = actor_for(final['campaigns']['Client'], entity)
        self.keys = {entity: record_key(terminal_actor)}
        require(self.keys[entity][0] == expected['object']
                and self.keys[entity][1] > receipt['pinnedVersion']
                and terminal_actor['record']['life'] == expected['life'], 'Terminal changed object/life or failed to advance version')
        retained = self.control('Client', 'campaign-component', entity=entity)
        self.save('original_root_cleanup_before_reconnect', retained)
        check_old_root(retained, expected)  # Session reset must never erase this proof.
        self.wait('score_convergence_after_hit', lambda: {r: self.call(r, 'consistency_world', domain='scores', op='status') for r in ROLES},
            lambda pair: all(v['canonical'] and score_key(v['actual']) == score_key(v['canonical'])
                == score_key(pair['Host']['actual']) for v in pair.values()), 20)
        self.score_baseline = score_key(self.campaign('Host')['scores'])
        self.save('retained_terminal_keys', self.keys)
        self.save('retained_score_totals', self.score_baseline)
        self.dwell('terminal_component_control')  # >35 native seconds BOTH peers, >=2 real audits.
        last_original = self.control('Client', 'campaign-component', entity=entity)
        self.save('last_original_scope_before_cleanup', last_original)
        check_old_root(last_original, expected)
        self.cleanup_fault()  # Reconnect ends the original probe session; release first.
        self.reconnect()  # Real return + native baseline/actual CatchingUp exit validation.
        self.dwell('returned_terminal_component_control', require_baseline=True)


def parser():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument('directory', nargs='?')
    p.add_argument('--mode', choices=('dogfight', 'campaign'))
    p.add_argument('--component', choices=('vehicle', 'aircraft'), default='vehicle')
    p.add_argument('--expected-sha256')
    p.add_argument('--self-test', action='store_true')
    p.add_argument('--skip-gun', action='store_true', help='Omit optional native gun_once; natural spent fuel still required')
    p.add_argument('--open-seconds', type=float, default=4.2)
    p.add_argument('--target-wait-seconds', type=float, default=150)
    p.add_argument('--control-seconds', type=float, default=36)
    p.add_argument('--control-wall-timeout', type=float, default=150)
    p.add_argument('--join-timeout', type=float, default=150)
    p.add_argument('--wall-timeout', type=float, default=900,
                   help='Global wall budget; in-flight probe acknowledgement can add at most 20.5s; finally cleanup is bounded separately')
    return p


def arguments(argv=None):
    p = parser()
    o = p.parse_args(argv)
    if o.self_test:
        return o
    if not o.directory or not o.mode or not o.expected_sha256 or len(o.expected_sha256) != 64 \
            or any(c not in '0123456789abcdefABCDEF' for c in o.expected_sha256):
        p.error('directory, --mode and exact 64-hex --expected-sha256 are mandatory for real runs')
    for name, lower, upper, exclusive in (
            ('open_seconds', 4, 10, False), ('target_wait_seconds', 5, 180, False),
            ('control_seconds', 35, 60, True), ('control_wall_timeout', 60, 240, False),
            ('join_timeout', 30, 175, False), ('wall_timeout', 120, 1800, False)):
        value = getattr(o, name)
        if not numeric(value) or not (lower < value if exclusive else lower <= value) or value > upper:
            p.error(name + ' outside finite allowed bounds')
    return o


def main(argv=None):
    options = arguments(argv)
    if options.self_test:
        result = unittest.TextTestRunner(verbosity=2).run(unittest.defaultTestLoader.loadTestsFromTestCase(OfflineTests))
        print('OFFLINE ONLY: zero native commands, builds or games; synthetic validation fixtures are not native evidence.')
        return 0 if result.wasSuccessful() else 1
    run, failure, cleanup = None, None, []
    try:
        # Retain even partially initialized evidence if provenance setup fails.
        run = ControlsRun.__new__(ControlsRun)
        run.__init__(options)
        print('Evidence: ' + str(run.path), flush=True)
        if options.mode == 'dogfight':
            run.dogfight()
        else:
            run.campaign_component()
        run.finish_checks()
    except Exception as exc:
        phase = getattr(run, 'phase', 'initialization')
        failure = {'classification': 'SETUP_FAILURE' if isinstance(exc, SetupFailure)
                   or phase in ('initialization', 'setup', 'dogfight_setup', 'target_setup') else 'NATIVE_FAILURE',
                   'phase': phase, 'type': type(exc).__name__, 'message': str(exc), 'traceback': traceback.format_exc()}
        if run is not None and hasattr(run, 'evidence'):
            run.save('failure', failure)
        print(json.dumps(failure, indent=2), flush=True)
    finally:
        if run is not None and hasattr(run, 'evidence'):
            run.finalizing = True
            # Each probe command has its own <=20.5s bound; no finally polling.
            actions = []
            if getattr(run, 'native_ready', False):
                actions += [('rehold_host', lambda: run.call('Host', 'hold', enabled=True)),
                            ('exact_original_fault_cleanup', run.cleanup_fault)]
            if getattr(run, 'native_ready', False) and options.mode == 'campaign':
                actions += [(r + '_detach_observers', lambda r=r: run.call(r, 'consistency_world', domain='campaign', op='detach-observers')) for r in ROLES]
            if getattr(run, 'native_ready', False):
                actions += [('final_faults', lambda: {r: run.call(r, 'runtime_faults') for r in ROLES})]
            if getattr(run, 'log_marks', None):
                actions += [('all_native_logs', run.log_receipt)]
            for label, action in actions:
                try:
                    result = action()
                    if result is not None:
                        run.save('cleanup_' + label, result)
                    if label == 'final_faults':
                        baseline = run.evidence.get('faults_before', {})
                        require(all(r in baseline and not {k: v for k, v in result[r].items()
                            if v > baseline[r].get(k, 0)} for r in ROLES), 'Final runtime faults increased or baseline absent')
                except Exception as exc:
                    cleanup.append({'stage': label, 'classification': 'NATIVE_FAILURE', 'error': repr(exc)})
            run.save('summary', {'status': 'PASS' if failure is None and not cleanup else 'FAIL',
                'failure': failure, 'outcomes': getattr(run, 'outcomes', []), 'cleanupErrors': cleanup,
                'parentMustRestoreOwnedTestCopies': True, 'nativeRunsDuringDriverPreparation': 0,
                'normalFlightPerformanceClaim': False})
    return 0 if failure is None and not cleanup else 1


def fixture_record(version=7):
    return {'id': 19, 'version': version, 'life': 3, 'owner': 1, 'kind': 'Aircraft', 'payloadSha256': 'A' * 64,
            'viewNative': 21, 'appliedVersion': version, 'application': {'available': True, 'VerifiedVersion': version,
            'Pending': False, 'Deferred': False, 'FailureSince': -1}}


def fixture_host():
    """Offline-only schema fixture. It is never passed to a probe command."""
    motion = {**{'Pos' + k: v for k, v in zip('XYZ', (1, 2, 3))},
              **{'Vel' + k: 0 for k in 'XYZ'}, **{'Rot' + k: v for k, v in zip('XYZW', (0, 0, 0, 1))}}
    actor = dict(alive=True, epoch=4, loadout='Test', gunAmmo=99, flares=3, chaff=4,
                 belt='Test', cursor=1, beltOnly=False, radarActive=True, radarTarget=0, stores=[],
                 gunInputSequence=1, countermeasureInputSequence=0, releaseInputSequence=0, motion=motion)
    part = dict(key='body', hp=95, destroyed=False, detached=False)
    native_part = dict(part, present=True, primary=True, wingRequired=False, wingPresent=False, attached=False)
    radar = dict(present=True, instance=23, ownerInstance=26, active=True, activeRegistrations=1, targetActor=0)
    native = dict(present=True, instance=21, enabled=True, type='Test', targetInstance=26,
                  gunAmmo=99, flares=3, chaff=4, beltSelection='Test', loadout='Test',
                  belt={'name': 'Test', 'cursor': 1, 'rounds': ['TestRound'], 'next': 'TestRound'},
                  stores=[], parts=[native_part], selection={'groups': []}, radar=radar,
                  absolutePosition=[1, 2, 3], velocity=[0, 0, 0], rotation=[0, 0, 0, 1],
                  fuelKg=100, fuelDrainKgps=.1)
    damage = fixture_record()
    damage.update(id=20, kind='Damage')
    return dict(schema=1, session=1, match=2, peer=1, host=True, life=3, epoch=4, phase='InGame',
                unscaledTime=10, frame=100, record=fixture_record(), canonical=actor,
                damage=[{'record': damage, 'parts': [part], 'actor': 19, 'attacker': 29,
                         'attackerPeer': 2, 'weapon': 'Probe cannon', 'destructionReason': 255}], native=native, root=22,
                physics=dict(enabled=True, kinematic=False, collisions=True, constraints=126),
                scores={'players': [{'peer': 1, 'kills': 0, 'deaths': 0, 'assists': 0}], 'teams': [0, 0, 0, 0]},
                suppressedTypes=[], retained=None,
                dialog=dict(instance=24, operation=25, open=True, nativeOpen=True, aircraft=21,
                            flightAircraft=21, playerAircraft=21, spawnerAircraft=21, canRearm=True),
                repair=dict(operation=0, restoring=False, restorePending=False, bodyRoot=21))


def fixture_host_injection():
    before = fixture_host()
    expected = expected_host(before)
    after = copy.deepcopy(before)
    after['native']['radar'] = {'present': False}
    after['retained'] = dict(Domain='host-radar', SessionId=1, Match=2, ObjectId=19, Life=3, Epoch=4,
        ComponentId=21, RootId=22, componentReferenceNull=False, rootReferenceNull=False,
        componentUnityNull=False, rootUnityNull=False, Started=10, ClosedAt=-1, OpenFrames=1,
        MonitorFrames=1, MonitorErrors=0, MonitorFinished=False, Restored=False, Released=False,
        addedAircraftWhileOpen=[], originalRadarIdentity=23, originalRadarRegistrations=1,
        **{k: 0 for k in OPEN_COUNTERS + PRODUCTION_COUNTERS})
    return dict(before=before, after=after, expected=expected, pinnedVersion=7,
                pinnedRecord=copy.deepcopy(before['record']), versionGuard='atomic-current-before-and-after')


def fixture_client(host):
    row = host['damage'][0]
    app = row['record']['application']
    damage = {k: copy.deepcopy(row[k]) for k in ('actor', 'parts')}
    damage.update(id=row['record']['id'], version=row['record']['version'], appliedVersion=row['record']['version'],
                  application=dict(isVerified=True, verifiedVersion=row['record']['version'],
                                   pending=app['Pending'], deferred=app['Deferred'], failureSince=app['FailureSince']))
    return {**{k: host[k] for k in ('session', 'match', 'peer', 'life', 'epoch')},
            'actorId': host['record']['id'], 'local': 2, 'isHost': False, 'readiness': {'phase': 'InGame'},
            'canonical': {'actor': copy.deepcopy(host['canonical']), 'damage': damage},
            'damageRecords': copy.deepcopy(host['damage']), 'native': copy.deepcopy(host['native']),
            'scores': copy.deepcopy(host['scores']), 'suppressedTypes': []}


def fixture_hit():
    before = fixture_host()
    before['dialog'].update(open=False, nativeOpen=False, operation=0)
    after = copy.deepcopy(before)
    row = after['damage'][0]
    row['record'].update(version=8, payloadSha256='B' * 64, appliedVersion=8)
    row['record']['application']['VerifiedVersion'] = 8
    row['parts'][0]['hp'] = after['native']['parts'][0]['hp'] = 90
    return before, after, dict(actorId=29, peer=2)


def fixture_recovered():
    receipt = fixture_host_injection()
    before, expected = receipt['before'], receipt['expected']
    recovered = copy.deepcopy(before)
    recovered.update(root=122, retained=copy.deepcopy(receipt['after']['retained']))
    recovered['retained'].update(componentUnityNull=True, rootUnityNull=True, ClosedAt=15,
                                 originalRadarActive=False, originalRadarRegistrations=0, **{k: 1 for k in PRODUCTION_COUNTERS})
    recovered['native'].update(instance=121, targetInstance=126)
    recovered['native']['radar'].update(instance=123, ownerInstance=126)
    recovered['record'].update(viewNative=121)
    recovered['dialog'].update(open=False, nativeOpen=False, operation=0,
                               flightAircraft=121, playerAircraft=121, spawnerAircraft=121)
    recovered['repair']['bodyRoot'] = 121
    recovered['retained'].update(CompletedRepairs=1, acceptedRepair=33, completion={
        **{k: recovered[k] for k in ('session', 'match', 'life', 'epoch')},
        'repair': 33, 'completed': True, 'native': 121, 'root': 122,
        'actor': copy.deepcopy(recovered['record']), 'damage': copy.deepcopy(recovered['damage'])})
    return before, recovered, expected


class OfflineTests(unittest.TestCase):
    """Pure helpers: reject false passes; no fixture is submitted to a native process."""

    def test_campaign_setup_retry_keeps_exact_pins_and_does_not_retry_unknown_failures(self):
        run = ControlsRun.__new__(ControlsRun)
        run.save = mock.Mock()
        expected = dict(session=1, match=2, object=19, life=0, entity=7,
                        native=-21, root=-22, kind='Vehicle')
        receipt = {'sentinel': 'offline-only'}
        run.control = mock.Mock(side_effect=[RuntimeError('REVIEW_SETUP_NOT_VERIFIED: pending'), receipt])
        with mock.patch('time.sleep'):
            self.assertEqual(run.inject('Client', 'campaign-component', expected, entity=7), receipt)
        self.assertEqual(run.control.call_count, 2)
        self.assertEqual(run.control.call_args_list[0], run.control.call_args_list[1])
        run.control = mock.Mock(side_effect=RuntimeError('Unknown exception after possible mutation'))
        with self.assertRaises(RuntimeError):
            run.inject('Client', 'campaign-component', expected, entity=7)
        self.assertEqual(run.control.call_count, 1)
        run.control = mock.Mock(side_effect=RuntimeError('REVIEW_SETUP_NOT_VERIFIED: pending'))
        with mock.patch('time.monotonic', side_effect=[0, 9]):
            with self.assertRaises(SetupFailure):
                run.inject('Client', 'campaign-component', expected, entity=7)
        self.assertEqual(run.control.call_count, 1)

    def test_self_test_does_not_construct_native_run(self):
        with mock.patch.object(TerminalRun, '__init__', side_effect=AssertionError('NATIVE FORBIDDEN')):
            self.assertTrue(arguments(['--self-test']).self_test)

    def test_cli_requires_explicit_mode_hash_and_finite_deadlines(self):
        with mock.patch('sys.stderr'):
            for args in (['fake'], ['fake', '--mode', 'dogfight'],
                         ['fake', '--mode', 'campaign', '--expected-sha256', 'z' * 64],
                         ['fake', '--mode', 'campaign', '--expected-sha256', 'A' * 64, '--control-seconds', '35'],
                         ['fake', '--mode', 'dogfight', '--expected-sha256', 'A' * 64, '--wall-timeout', 'nan']):
                with self.subTest(args=args), self.assertRaises(SystemExit):
                    arguments(args)

    def test_stale_pending_deferred_receipt_cannot_pass(self):
        original = fixture_record()
        self.assertTrue(cw_verified(original))
        for field, value in (('Pending', True), ('Deferred', True), ('VerifiedVersion', 6),
                             ('FailureSince', 0), ('available', False)):
            changed = copy.deepcopy(original)
            changed['application'][field] = value
            self.assertFalse(cw_verified(changed))
        changed = copy.deepcopy(original)
        changed['appliedVersion'] = 6
        self.assertFalse(cw_verified(changed))

    def test_scope_and_native_pins_are_mandatory(self):
        expected = dict(session=1, match=2, object=19, life=3, peer=1, epoch=4,
                        native=-21, root=-22, radar=23, dialog=24, rearmOperation=25)
        check_expected(expected, 'host-radar')
        for key in expected:
            changed = expected.copy()
            del changed[key]
            with self.subTest(key=key), self.assertRaises(SetupFailure):
                check_expected(changed, 'host-radar')
        for bad in (None, 0, True, '21'):
            changed = dict(expected, native=bad)
            with self.assertRaises(SetupFailure):
                check_expected(changed, 'host-radar')

    def test_canonical_bytes_not_receipt_counters_define_damage(self):
        row = {'record': fixture_record(), 'parts': [{'key': 'body', 'hp': 99}]}
        current = copy.deepcopy(row)
        current['record']['application']['Pending'] = True
        self.assertEqual(damage_key([row]), damage_key([current]))
        current['parts'][0]['hp'] = 100
        self.assertNotEqual(damage_key([row]), damage_key([current]))
        current = copy.deepcopy(row)
        current['record']['version'] += 1
        self.assertNotEqual(damage_key([row]), damage_key([current]))

    def test_nonfatal_hit_requires_hp_loss_exact_version_and_actual_attribution(self):
        before, after, source = fixture_hit()
        result = check_hit_transition(before, after, source)
        self.assertEqual((result['canonicalHpBefore'], result['canonicalHpAfter']), (95, 90))
        for mutate in (
                lambda s: s['damage'][0]['record'].update(version=7),
                lambda s: s['damage'][0]['record'].update(version=9),
                lambda s: s['damage'][0]['record'].update(id=999),
                lambda s: s['damage'][0]['record'].update(payloadSha256='A' * 64),
                lambda s: s['damage'][0].update(actor=999),
                lambda s: s['damage'][0].update(attacker=0),
                lambda s: s['damage'][0].update(attackerPeer=1),
                lambda s: s['damage'][0].update(weapon=''),
                lambda s: s['damage'][0].update(destructionReason=0),
                lambda s: s['damage'][0]['parts'][0].update(hp=95),
                lambda s: s['native']['parts'][0].update(hp=95),
                lambda s: s['native']['parts'][0].update(hp=0),
                lambda s: s['native']['parts'][0].update(primary=False),
                lambda s: s['damage'][0]['parts'][0].update(destroyed=True),
                lambda s: s['damage'][0]['parts'][0].update(detached=True),
                lambda s: s['scores']['players'][0].update(kills=1),
                lambda s: s.update(life=4), lambda s: s.update(root=999)):
            bad = copy.deepcopy(after)
            mutate(bad)
            with self.assertRaises(NativeFailure):
                check_hit_transition(before, bad, source)

    def test_repair_preservation_compares_exact_decoded_attribution(self):
        before = fixture_host()
        for key, value in (('actor', 999), ('attacker', 0), ('attackerPeer', 0),
                           ('weapon', ''), ('destructionReason', 0)):
            bad = copy.deepcopy(before)
            bad['damage'][0][key] = value
            with self.subTest(key=key), self.assertRaises(NativeFailure):
                check_host_canonical(bad, before)

    def test_client_convergence_requires_exact_bytes_parts_and_actual_native_hp(self):
        _, host, source = fixture_hit()
        client = fixture_client(host)
        self.assertTrue(client_damage_matches(client, host, source))
        for mutate in (
                lambda s: s['native']['parts'][0].update(hp=95),
                lambda s: s['native']['parts'][0].update(destroyed=True),
                lambda s: s['native']['parts'][0].update(present=False),
                lambda s: s['canonical']['damage'].update(version=7),
                lambda s: s['canonical']['damage'].update(appliedVersion=7),
                lambda s: s['canonical']['damage']['application'].update(isVerified=False),
                lambda s: s['canonical']['damage']['application'].update(pending=True),
                lambda s: s['damageRecords'][0].update(attacker=0),
                lambda s: s['damageRecords'][0]['record'].update(payloadSha256='C' * 64),
                lambda s: s['damageRecords'][0]['record']['application'].update(VerifiedVersion=7),
                lambda s: s['canonical']['damage']['parts'][0].update(hp=95),
                lambda s: s['scores']['players'][0].update(deaths=1),
                lambda s: s.update(life=4), lambda s: s.update(suppressedTypes=[110])):
            bad = copy.deepcopy(client)
            mutate(bad)
            self.assertFalse(client_damage_matches(bad, host, source))

    def test_host_hit_allowlist_is_exact_phase_scoped_one_shot(self):
        def run_for(phase='host_attributed_damage_setup'):
            run = ControlsRun.__new__(ControlsRun)
            run.finalizing, run.deadline = False, time.monotonic() + 30
            run.phase, run.trace, run.save = phase, [], mock.Mock()
            run.options = argparse.Namespace(mode='dogfight')
            run.host_hit_peer, run.host_hit_source = 1, {'peer': 2}
            run.host_hit_armed, run.host_hits_sent = True, set()
            return run

        with mock.patch.object(ReviewRun, 'call', return_value={'offline': True}) as command:
            for phase, amount in HOST_HIT_PHASES.items():
                run = run_for(phase)
                self.assertEqual(run.call('Host', 'hit', peer=1, source=2, amount=amount), {'offline': True})
                self.assertFalse(run.host_hit_armed)
                with self.assertRaises(NativeFailure):
                    run.call('Host', 'hit', peer=1, source=2, amount=amount)
            self.assertEqual(command.call_count, 2)
        with mock.patch.object(ReviewRun, 'call', side_effect=RuntimeError('lost acknowledgement')) as command:
            run = run_for()
            with self.assertRaises(RuntimeError):
                run.call('Host', 'hit', peer=1, source=2, amount=5)
            with self.assertRaises(NativeFailure):
                run.call('Host', 'hit', peer=1, source=2, amount=5)
            self.assertEqual(command.call_count, 1)
        with mock.patch.object(ReviewRun, 'call', side_effect=AssertionError('NATIVE FORBIDDEN')) as command:
            for phase, role, args in (
                    ('host_radar_fault', 'Host', dict(peer=1, source=2, amount=5)),
                    ('host_attributed_damage_setup', 'Client', dict(peer=1, source=2, amount=5)),
                    ('host_attributed_damage_setup', 'Host', dict(peer=2, source=1, amount=5)),
                    ('host_attributed_damage_setup', 'Host', dict(peer=1, source=1, amount=5)),
                    ('host_attributed_damage_setup', 'Host', dict(peer=1, source=2, amount=1)),
                    ('host_attributed_fresh_hit', 'Host', dict(peer=1, source=2, amount=5)),
                    ('host_attributed_damage_setup', 'Host', dict(peer=1, source=2, amount=10000)),
                    ('host_attributed_fresh_hit', 'Host', dict(peer=True, source=2, amount=1)),
                    ('host_attributed_damage_setup', 'Host', dict(peer=1, source=2, amount=5, weapon='Other'))):
                with self.subTest(phase=phase, role=role, args=args), self.assertRaises(NativeFailure):
                    run_for(phase).call(role, 'hit', **args)
            for field, value in (('finalizing', True), ('host_hit_armed', False), ('host_hit_source', None)):
                run = run_for()
                setattr(run, field, value)
                with self.assertRaises(NativeFailure):
                    run.call('Host', 'hit', peer=1, source=2, amount=5)
            command.assert_not_called()
    def test_pose_and_invalid_numeric_false_passes(self):
        baseline = dict(absolutePosition=[1, 2, 3], velocity=[0, 0, 0], rotation=[0, 0, 0, 1])
        check_pose(baseline, baseline)
        for field, value in (('absolutePosition', [2, 2, 3]), ('velocity', [0, .1, 0]),
                             ('rotation', [0, 0, 0, 2]), ('absolutePosition', [float('nan'), 2, 3])):
            with self.subTest(field=field, value=value), self.assertRaises(NativeFailure):
                check_pose(dict(baseline, **{field: value}), baseline)

    def test_retained_root_identity_cannot_be_replaced(self):
        expected = dict(session=1, match=2, object=19, life=3, entity=5, native=21, root=22, kind='Vehicle')
        f = dict(Domain='campaign-component', SessionId=1, Match=2, ObjectId=19, Life=3,
                 Entity=5, ComponentId=21, RootId=22, componentReferenceNull=False, rootReferenceNull=False,
                 componentUnityNull=True, rootUnityNull=False)
        snapshot = {'retained': f, 'campaign': {'actors': [{'entity': 5, 'observedRoots': [
            {'componentId': 21, 'rootId': 22, 'componentUnityNull': True, 'rootUnityNull': True}]}]}}
        with self.assertRaises(NativeFailure):
            check_old_root(snapshot, expected)  # Cleared component is insufficient.
        f['rootUnityNull'] = True
        check_old_root(snapshot, expected)
        f['RootId'] = 23
        with self.assertRaises(NativeFailure):
            check_old_root(snapshot, expected)

    def test_campaign_zero_life_is_pinned_and_hash_case_normalized(self):
        expected = dict(session=1, match=2, object=19, life=0, entity=5, native=21, root=22, kind='Vehicle')
        check_expected(expected, 'campaign-component')
        for life in (-1, None, True, '0'):
            with self.assertRaises(SetupFailure):
                check_expected(dict(expected, life=life), 'campaign-component')
        campaign = fixture_record()
        campaign['payloadHash'] = campaign.pop('payloadSha256').lower()
        self.assertEqual(stable_record(campaign), stable_record(fixture_record()))

    def test_campaign_component_atomic_receipt_requires_live_old_root_and_exact_bytes(self):
        pinned = fixture_record()
        pinned.update(kind='Vehicle', life=0)
        record = dict(pinned, payloadHash=pinned['payloadSha256'].lower(), viewPresent=True,
                      viewRecordId=19, viewRecordVersion=7,
                      application=dict(available=True, pending=False, deferred=False,
                                       verifiedVersion=7, failureSince=-1))
        del record['payloadSha256']
        actor = dict(entity=5, record=record, canonical=dict(alive=True, destroyed=False),
                     native=dict(instance=21, root=22), damage=[])
        before = dict(schema=1, session=1, match=2, campaign={'actors': [actor], 'scores': {}}, retained=None)
        expected = expected_campaign(before, 5)
        after = copy.deepcopy(before)
        after['campaign']['actors'][0]['native'] = dict(instance=0, root=0)
        after['retained'] = dict(Domain='campaign-component', SessionId=1, Match=2, ObjectId=19, Life=0,
            Entity=5, ComponentId=21, RootId=22, componentReferenceNull=False, rootReferenceNull=False,
            componentUnityNull=True, rootUnityNull=False)
        receipt = dict(before=before, after=after, expected=expected, pinnedVersion=7,
                       pinnedRecord=pinned, versionGuard='atomic-current-before-and-after')
        check_injection(receipt, expected, 'campaign-component')
        for key, value in (('componentUnityNull', False), ('rootUnityNull', True), ('RootId', 99), ('Life', 1)):
            changed = copy.deepcopy(receipt)
            changed['after']['retained'][key] = value
            with self.subTest(key=key), self.assertRaises(NativeFailure):
                check_injection(changed, expected, 'campaign-component')

    def test_only_exact_induced_repair_warning_can_receive_narrow_disposition(self):
        run = ControlsRun.__new__(ControlsRun)
        run.root = Path('offline-fixture')
        run.receipts = [{'Role': 'Host', 'Directory': 'offline-game'}]
        run.outcomes = [{'stage': 'host_rearm_radar_control', 'status': 'PASS'}]
        row = {'path': str(run.root / 'Host' / 'unity.log'), 'category': 'warning_requires_review',
               'text': '[Warning: TCAMP] [WORLD] Repairing local native aircraft actor=19 life=3 epoch=4'}
        run.evidence = {'original_fault_expectation': {'expected': dict(object=19, life=3, epoch=4)},
                        'production_repair_receipt': {'AcceptedRepairs': 1},
                        'production_repair_events': [{'kind': 'accepted', 'open': False, 'version': 7}],
                        'new_runtime_diagnostics': [row]}
        failure = NativeFailure('New Unity/BepInEx diagnostics require review; native controls do not waive them')
        with mock.patch.object(TerminalRun, 'log_receipt', side_effect=failure), mock.patch.object(run, 'save') as save:
            run.log_receipt()
            self.assertTrue(save.called)
            row['text'] += ' another diagnostic'
            with self.assertRaises(NativeFailure):
                run.log_receipt()
            row['text'] = '[Warning: TCAMP] [WORLD] Repairing local native aircraft actor=19 life=3 epoch=4'
            run.evidence['production_repair_events'][0]['open'] = True
            with self.assertRaises(NativeFailure):
                run.log_receipt()
        with mock.patch.object(TerminalRun, 'log_receipt', side_effect=NativeFailure('Native log was replaced/truncated')):
            with self.assertRaises(NativeFailure):
                run.log_receipt()

    def test_full_host_atomic_receipt_rejects_wrong_pins_bytes_and_extra_native_edits(self):
        original = fixture_host_injection()
        check_injection(original, original['expected'], 'host-radar')
        changes = [lambda r: r.update(pinnedVersion=6),
                   lambda r: r['pinnedRecord'].update(payloadSha256='B' * 64),
                   lambda r: r['after']['record'].update(version=8),
                   lambda r: r['before']['dialog'].update(operation=999),
                   lambda r: r['after']['native'].update(fuelKg=101),
                   lambda r: r.update(versionGuard='caller-exact')]
        for mutate in changes:
            receipt = copy.deepcopy(original)
            mutate(receipt)
            with self.assertRaises(NativeFailure):
                check_injection(receipt, original['expected'], 'host-radar')

    def test_open_counter_and_observer_negative_controls(self):
        receipt = fixture_host_injection()
        before, after, expected = receipt['before'], receipt['after'], receipt['expected']
        check_open(after, before, expected)
        for key in OPEN_COUNTERS + PRODUCTION_COUNTERS + ('MonitorErrors',):
            changed = copy.deepcopy(after)
            changed['retained'][key] = 1
            with self.subTest(key=key), self.assertRaises(NativeFailure):
                check_open(changed, before, expected)
        for key, value in (('MonitorFinished', True), ('ClosedAt', 11), ('addedAircraftWhileOpen', [999])):
            changed = copy.deepcopy(after)
            changed['retained'][key] = value
            with self.subTest(key=key), self.assertRaises(NativeFailure):
                check_open(changed, before, expected)

    def test_fuel_budget_damage_scores_physics_and_canonical_pose_negative_controls(self):
        before = fixture_host()
        changes = [lambda s: s['native'].update(fuelKg=100.1),
                   lambda s: s['native'].update(fuelKg=99.9),
                   lambda s: s['canonical'].update(gunAmmo=100),
                   lambda s: s['damage'][0]['parts'][0].update(hp=100),
                   lambda s: s['scores']['players'][0].update(kills=1),
                   lambda s: s['physics'].update(kinematic=True),
                   lambda s: s['canonical']['motion'].update(PosX=2)]
        for mutate in changes:
            changed = copy.deepcopy(before)
            mutate(changed)
            with self.assertRaises(NativeFailure):
                check_host_preserved(changed, before)
        resumed = copy.deepcopy(before)
        resumed['unscaledTime'] = 1000
        resumed['native']['fuelKg'] = 99.9
        check_host_preserved(resumed, before, resume_at=999)
        resumed['native']['fuelKg'] = 99.4
        with self.assertRaises(NativeFailure):
            check_host_preserved(resumed, before, resume_at=10)  # Long dwell cannot hide drained fuel.

    def test_same_life_recovery_requires_new_root_current_damage_and_real_production_work(self):
        before, recovered, expected = fixture_recovered()
        self.assertTrue(host_recovered(recovered, before, expected))
        changes = [lambda s: s['retained'].update(rootUnityNull=False),
                   lambda s: s['retained'].update(AcceptedRepairs=0),
                   lambda s: s['native']['radar'].update(ownerInstance=999),
                   lambda s: s['retained'].update(originalRadarActive=True),
                   lambda s: s['retained'].update(originalRadarRegistrations=1),
                   lambda s: s['retained'].update(CompletedRepairs=0),
                   lambda s: s['retained']['completion'].update(life=999),
                   lambda s: s['retained']['completion']['actor'].update(appliedVersion=1),
                   lambda s: s['damage'][0]['record']['application'].update(Pending=True),
                   lambda s: s['record'].update(appliedVersion=6)]
        for mutate in changes:
            changed = copy.deepcopy(recovered)
            mutate(changed)
            self.assertFalse(host_recovered(changed, before, expected))

    def test_new_host_pose_keeps_captured_completion_without_faking_current_receipt(self):
        before, recovered, expected = fixture_recovered()
        captured = copy.deepcopy(recovered['retained']['completion'])
        published = copy.deepcopy(recovered)
        published['record'].update(version=9, payloadSha256='C' * 64)
        published['canonical']['motion']['PosX'] += .05
        published['native']['absolutePosition'][0] += .05
        self.assertFalse(cw_verified(published['record']))  # Current host pose has no fabricated view stamp.
        self.assertTrue(host_recovered(published, before, expected))
        check_host_preserved(published, before)
        self.assertEqual(published['retained']['completion'], captured)
        published['native']['parts'][0]['hp'] = 100
        with self.assertRaises(NativeFailure):
            check_host_preserved(published, before)  # Old completion alone cannot prove current native HP.

    def test_no_input_captures_keep_fresh_damage_and_old_completion_separate(self):
        _, recovered, expected = fixture_recovered()
        fresh = copy.deepcopy(recovered)
        fresh['damage'][0]['record'].update(version=8, payloadSha256='B' * 64)
        fresh['damage'][0]['parts'][0]['hp'] = fresh['native']['parts'][0]['hp'] = 94
        captured = copy.deepcopy(fresh['retained']['completion'])

        def run_samples(mutate=None):
            samples = [copy.deepcopy(fresh) for _ in range(3)]
            for i, sample in enumerate(samples):
                sample['unscaledTime'] = 20 + i
            if mutate:
                mutate(samples[1])
            run = ControlsRun.__new__(ControlsRun)
            run.save, run.control = mock.Mock(), mock.Mock(side_effect=samples)
            clients = [fixture_client(s) for s in samples]
            # Client's actual new-Damage receipt is current; Host's pose/Damage view
            # may retain the successful repair-time version after authoritative capture.
            for client in clients:
                record = client['damageRecords'][0]['record']
                record['appliedVersion'] = record['application']['VerifiedVersion'] = record['version']
            run.aircraft_status = mock.Mock(side_effect=clients)
            run.host_hit_peer, run.host_hit_source = 1, dict(actorId=29, peer=2)
            with mock.patch('time.sleep'):
                run.stable_host_damage(fresh, 'offline_no_input', expected)
            self.assertEqual(run.control.call_count, 3)

        run_samples()
        self.assertEqual(fresh['retained']['completion'], captured)
        for mutate in (lambda s: s['damage'][0]['record'].update(version=9),
                       lambda s: s['damage'][0].update(attacker=0),
                       lambda s: s['native']['parts'][0].update(hp=95),
                       lambda s: s['retained']['completion']['damage'][0]['record'].update(version=8),
                       lambda s: s['retained'].update(originalRadarActive=True),
                       lambda s: s['retained'].update(originalRadarRegistrations=1),
                       lambda s: s['retained'].update(AcceptedRepairs=2)):
            with self.assertRaises(NativeFailure):
                run_samples(mutate)

    def test_native_mutation_commands_are_closed(self):
        run = ControlsRun.__new__(ControlsRun)
        run.finalizing, run.deadline = False, time.monotonic() + 1
        with mock.patch.object(ReviewRun, 'call', side_effect=AssertionError('NATIVE FORBIDDEN')) as command:
            for action, args in (('repair', {}), ('suppress', {}), ('review_rearm', {'op': 'control', 'control': 'refill'}),
                                 ('consistency_world', {'domain': 'campaign', 'op': 'mutate'}),
                                 ('consistency_aircraft', {'peer': 1, 'op': 'inject'}),
                                 ('consistency_review_controls', {'domain': 'aircraft-readback', 'peer': 1, 'op': 'inject'}),
                                 ('consistency_review_controls', {'domain': 'aircraft-readback', 'peer': 1, 'op': 'status', 'extra': True})):
                with self.assertRaises(NativeFailure):
                    run.call('Host', action, **args)
            command.assert_not_called()


if __name__ == '__main__':
    raise SystemExit(main())
