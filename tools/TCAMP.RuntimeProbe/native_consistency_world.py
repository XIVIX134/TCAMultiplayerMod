"""Two-peer native consistency evidence; parent owns Run.ps1/Restore.ps1.

Requires --tcamp-probe-consistency-world in both isolated processes. Each CLI case
has one deliberate client corruption and records real readback, not a replacement
sync model. Run the identical case against frozen rev10 and candidate wire11.
"""
import argparse
import json
import math
import sys
import time
from pathlib import Path

from review_r3_support import ReviewRun, ROLES, player
from review_r3_campaign_scenario import stock_spawn_provenance, wait_native_sides

FROZEN_SHA256 = '9c21dc0d085da6d8c0cea9d20fbad6c8ab81fdd935dc7e4a6d8208529e9e1427'


def record_identity(value):
    """Exact received bytes/version, independently of native application status."""
    records = {}

    def visit(node):
        if isinstance(node, dict):
            if {'id', 'version', 'payloadSha256'} <= node.keys():
                records[str(node['id'])] = [node['version'], node['payloadSha256']]
            for child in node.values():
                visit(child)
        elif isinstance(node, list):
            for child in node:
                visit(child)
    visit(value)
    return records


def receipt_records(node):
    if isinstance(node, dict):
        if {'id', 'version', 'payloadSha256'} <= node.keys():
            yield node
        for child in node.values():
            yield from receipt_records(child)
    elif isinstance(node, list):
        for child in node:
            yield from receipt_records(child)


def receipt_verified(record):
    app = record.get('application', {}) if record else {}
    return app.get('available') and app.get('Pending') is False and app.get('Deferred') is False \
        and app.get('VerifiedVersion') == record['version']


def close_array(left, right, tolerance):
    return len(left) == len(right) and all(isinstance(a, (float, int)) and math.isfinite(a)
        and abs(a - b) <= tolerance(i) for i, (a, b) in enumerate(zip(left, right)))


def scores_match(state):
    if not state.get('canonical'):
        return False
    actual = state['actual']
    expected = state['canonical']
    return sorted(actual['players'], key=lambda p: p['peer']) == sorted(expected['players'], key=lambda p: p['peer']) \
        and actual['teams'] == expected['teams']


def craters_match(state):
    return bool(state['slots']) and 0 <= state['active'] <= state['capacity'] and not state['extras'] and all(
        state['active'] > slot['slot'] and close_array(slot['actual'], slot['expected'],
                lambda i: .025 if i in (12, 13, 14) else .0001) for slot in state['slots'])


def building_match(rows):
    if len(rows) != 1 or not rows[0]['canonical']:
        return False
    row = rows[0]
    canonical = row['canonical']
    return row['native'] is not None and row['hp'] == canonical['hp'] and row['maxHp'] == canonical['maxHp'] \
        and row['damageDestroyed'] == canonical['destroyed'] \
        and (row['building'] is None or row['buildingDestroyed'] == canonical['destroyed']) \
        and (row['target'] is None or row['targetDestroyed'] == canonical['destroyed']) \
        and (canonical['destroyed'] or row['visual'] is None or row['ruin'] is None
             or (row['visualActive'] and not row['ruinActive']))


def native_identity(domain, value):
    if domain == 'buildings':
        return [(r['native'], r['root'], r['building'], r['target']) for r in value]
    if domain == 'craters':
        return value['pool'], value['matrices']
    if domain == 'campaign':
        return (value['runtime']['identity'], [(a['entity'], a['native']['instance'],
                a['native']['target']['instance'] if a['native']['target'] else None,
                a['controller']['instance'], a['state']['bufferIdentity']) for a in value['actors']])
    return value['actual'] if domain == 'scores' else None


class WorldRun(ReviewRun):
    def __init__(self, options):
        filename = 'native-consistency-' + options.mode + '-' + options.case + '-' + str(time.time_ns()) + '.json'
        super().__init__(options.directory, filename)
        self.options = options
        self.outcomes = []
        self.evidence['boundary'] = ('Real native client corruption and production reconciliation. '
            'WorldState(110) is suppressed after transport ACK, not UDP loss. No game launch/restoration here.')
        if options.expect_old:
            assert self.evidence['build']['Hash'].lower() == FROZEN_SHA256, 'Old comparison requires the exact frozen 9C21 rev10 DLL'
        else:
            assert self.evidence['build']['Hash'].lower() != FROZEN_SHA256, 'Candidate mode cannot use frozen baseline'

    def world(self, domain, role='Client', **args):
        result = self.call(role, 'consistency_world', domain=domain, **args)
        if domain == 'campaign':
            # Preserve the raw native response in probe.py's immutable command
            # archive; normalize only record receipt spelling for shared checks.
            def normalize(node):
                if isinstance(node, dict):
                    if 'payloadHash' in node:
                        node['payloadSha256'] = node.pop('payloadHash')
                        app = node.get('application', {})
                        node['application'] = {(key[0].upper() + key[1:] if key != 'available' else key): value
                                               for key, value in app.items()}
                    for child in node.values():
                        normalize(child)
                elif isinstance(node, list):
                    for child in node:
                        normalize(child)
            normalize(result)
        return result

    def freeze(self):
        return self.save('suppression_started_' + str(len(self.outcomes)), self.call('Client', 'suppress', types=[110]))

    def resume(self):
        return self.save('suppression_resumed_' + str(len(self.outcomes)), self.call('Client', 'suppress', types=[]))

    def periodic(self, name, domain, op, healthy, *, args=None, mutate_args=None,
                 check_receipt=True, expected_identity_change=False, seconds=None):
        args = args or {}
        suppression = self.freeze()
        fetch = lambda: self.world(domain, **args)
        before = self.save(name + '_accepted_before', fetch())
        assert healthy(before), ('Initial native state is not healthy; cannot attribute this case', name, before)
        if check_receipt and not self.options.expect_old:
            before = self.wait_value(name + '_verified_before', fetch,
                lambda value: healthy(value) and all(receipt_verified(r) for r in receipt_records(value)), 8)
        accepted = record_identity(before)
        assert accepted, ('No accepted canonical record', name)
        mutation = self.save(name + '_native_corruption', self.world(domain, op=op, **args, **(mutate_args or {})))
        immediate = mutation['after']
        assert record_identity(immediate) == accepted, 'Test helper changed accepted canonical state'
        if not expected_identity_change:
            assert not healthy(immediate), ('Injection did not create the asserted native defect', name, mutation)
        samples = []
        deadline = time.monotonic() + (seconds or self.options.audit_seconds)
        recovered = None
        while time.monotonic() < deadline:
            current = fetch()
            assert record_identity(current) == accepted, ('New version arrived during unchanged-version proof', name)
            samples.append(current)
            if healthy(current) and recovered is None:
                recovered = current
            if recovered is not None:
                assert healthy(current), ('Native state regressed on repeated unchanged-version checks', name)
                assert native_identity(domain, recovered) == native_identity(domain, current), \
                    ('Repeated unchanged-version checks replaced already repaired native objects', name)
            time.sleep(.2)
        self.save(name + '_same_version_readbacks', samples)
        dispatch = self.save(name + '_suppression_readback', self.call('Client', 'status'))
        assert dispatch['suppressed'] > suppression['suppressed'], 'No actual application frames were suppressed during the audit window'
        self.save(name + '_same_version_unchanged', accepted)
        outcome = {'case': name, 'repaired': recovered is not None, 'sampleCount': len(samples),
                   'afterAckWorldStateSuppression': True, 'nativeBefore': before, 'nativeAfter': samples[-1]}
        self.outcomes.append(outcome)
        self.save('outcomes', self.outcomes)
        if not self.options.expect_old:
            assert recovered is not None, (name, 'Native mismatch persisted at the same accepted version')
            if check_receipt:
                original = {str(r['id']): r for r in receipt_records(before)}
                final = list(receipt_records(samples[-1]))
                assert final and all(receipt_verified(r) for r in final), 'Native verification receipt missing/pending'
                assert all(r['application']['Checks'] > original[str(r['id'])]['application']['Checks'] for r in final), \
                    'No periodic application check was observed'
                # An unchanged accepted version plus a measured native mismatch and
                # increased shared repair counter establishes which path repaired it.
                assert any(r['application']['Repairs'] > original[str(r['id'])]['application']['Repairs'] for r in final), \
                    'Native values changed but no shared same-version repair receipt was observed'
        return before, samples[-1], mutation

    def newer(self, name, domain, before, healthy, *, args=None, seconds=30):
        args = args or {}
        old = record_identity(before)

        def advanced(value):
            now = record_identity(value)
            return bool(old) and all(key in now and now[key][0] > version[0] for key, version in old.items()) \
                and (self.options.expect_old or healthy(value))
        value = self.wait_value(name + '_newer_record_recovery', lambda: self.world(domain, **args), advanced, seconds)
        if self.options.expect_old:
            time.sleep(2)
            value = self.save(name + '_newer_native_readback', self.world(domain, **args))
        self.outcomes.append({'case': name + '_newer_record', 'repaired': healthy(value)})
        return value


def score_case(run):
    run.wait_value('scores_initial', lambda: run.world('scores'), scores_match)
    before, after, _ = run.periodic('player_and_team_scores', 'scores', 'corrupt', scores_match)
    run.resume()
    # Native host hit is the explicit newer-score stimulus, after the unchanged
    # version proof. No score setters or authority-record writes are used.
    states = run.states('before_newer_score_native_hit')
    victim = states['Host']['local']
    source = states['Client']['local']
    run.save('newer_score_stimulus', run.call('Host', 'hit', peer=victim, source=source, amount=100000))
    run.newer('scores', 'scores', before, scores_match, seconds=45)


def crater_case(run):
    run.call('Host', 'spawn_craters', count=1)
    initial = run.wait_value('crater_initial', lambda: run.world('craters'), craters_match)
    op = run.options.case.removeprefix('crater-')
    if op == 'origin':
        run.freeze()
        before = run.world('craters')
        changed = run.save('valid_native_origin_shift', run.world('craters', op='origin'))
        assert record_identity(changed['after']) == record_identity(before)
        assert changed['after']['offset'] != before['offset'] and craters_match(changed['after'])
        assert changed['after']['pool'] == before['pool'] and changed['after']['matrices'] == before['matrices']
        time.sleep(2)
        final = run.save('origin_control_repeated_readback', run.world('craters'))
        assert craters_match(final) and record_identity(final) == record_identity(before)
        for a, b in zip(before['slots'], final['slots']):
            assert close_array(a['absoluteActual'], b['absoluteActual'], lambda _: .025)
        run.outcomes.append({'case': 'valid_origin_control', 'passed': True, 'repaired': None})
        run.resume()
        return
    before, final, mutation = run.periodic('crater_' + op, 'craters', op, craters_match, check_receipt=op != 'extra')
    if op == 'pool':
        assert mutation['after']['pool'] != before['pool'] and mutation['after']['matrices'] != before['matrices']
        assert final['pool'] == mutation['after']['pool'], 'Repair replaced the observed new pool unexpectedly'
    run.resume()
    # Real native ring reuse updates the original slot/id. A new unrelated slot
    # is insufficient evidence for newer-version recovery.
    run.call('Host', 'spawn_craters', count=initial['capacity'])
    old_ids = record_identity(before)

    def newer_selected(state):
        current = record_identity(state)
        return craters_match(state) and all(key in current and current[key][0] > value[0] for key, value in old_ids.items())
    run.wait_value('crater_same_slot_newer_version', lambda: run.world('craters'), newer_selected, 45)


def building_case(run):
    host = run.save('host_pristine_map_baseline', run.world('buildings', 'Host'))
    client = run.save('client_pristine_map_baseline', run.world('buildings'))
    choices = [r for r in host if r['native'] and r['building'] and r['target'] and not r['damageDestroyed']
               and r['hp'] == r['maxHp'] and r['hp'] > 8 and r['loader'] is None]
    shared = {r['key']: r for r in client if r['native'] and r['building'] and r['target']}
    choices = [r for r in choices if r['key'] in shared]
    if run.options.case == 'building-model':
        choices = [r for r in choices if r['visual'] and shared[r['key']]['visual']]
    assert choices, 'No required loaded native Building+Target candidate; no assertion has run'
    selected = choices[0]
    key = selected['key']
    run.save('selected_pristine_native_building', {'host': selected, 'client': shared[key]})
    if not run.options.expect_old:
        assert selected['canonical'] and shared[key]['canonical'], 'Pristine host baseline missing'
        assert selected['canonical']['hp'] == selected['maxHp'] and not selected['canonical']['destroyed']
    # Same real partial native damage stimulus on both builds, even when frozen
    # rev10 had no pristine record. This gap is retained above, never fabricated.
    run.call('Host', 'map_damage', key=key, amount=3)
    rows = run.wait_value('partial_building_accepted', lambda: run.world('buildings', key=key),
        lambda rs: building_match(rs) and rs[0]['hp'] < rs[0]['maxHp'])
    op = run.options.case.removeprefix('building-')
    if op == 'model':
        run.freeze()
        before = run.save('required_visual_before', run.world('buildings', key=key))
        try:
            run.save('required_visual_withheld', run.world('buildings', op='withhold_visual', key=key))
            samples = []
            deadline = time.monotonic() + run.options.audit_seconds
            while time.monotonic() < deadline:
                value = run.world('buildings', key=key)
                samples.append(value)
                assert record_identity(value) == record_identity(before) and value[0]['visual'] is None
                time.sleep(.2)
            run.save('required_visual_readbacks', samples)
            pending = samples[-1][0]['record']['application']
            if not run.options.expect_old:
                assert pending['Pending'] and not pending['Deferred'] and pending['VerifiedVersion'] == 0, pending
                assert pending['Checks'] > before[0]['record']['application']['Checks'], pending
        finally:
            run.save('original_visual_dependency_returned', run.world('buildings', op='restore_visual', key=key))
        restored = run.wait_value('original_visual_verified', lambda: run.world('buildings', key=key), lambda value:
            building_match(value) and value[0]['visual'] == before[0]['visual'] and receipt_verified(value[0]['record']))
        assert record_identity(restored) == record_identity(before)
        run.outcomes.append({'case': 'missing_required_visual_reference', 'pendingUntilDependencyReturned': True,
                             'sameOriginalModel': True, 'automaticModelReconstructionTested': False})
        run.resume()
        return
    if op != 'missing':
        before, _, _ = run.periodic('building_' + op, 'buildings', op, building_match, args={'key': key})
        run.resume()
        run.call('Host', 'map_damage', key=key, amount=1)
        run.newer('building', 'buildings', before, building_match, args={'key': key})
        return
    run.freeze()
    before = run.save('required_building_accepted', run.world('buildings', key=key))
    run.save('required_component_deletion', run.world('buildings', op='delete_component', key=key))
    absent = run.wait_value('required_component_native_absent', lambda: run.world('buildings', key=key),
                           lambda rs: rs[0]['native'] is None, 5)
    time.sleep(run.options.audit_seconds)
    pending = run.save('required_component_pending', run.world('buildings', key=key))
    assert pending[0]['native'] is None and record_identity(pending) == record_identity(before)
    if not run.options.expect_old:
        app = pending[0]['record']['application']
        assert app['available'] and app['Pending'] and not app['Deferred'] and app['VerifiedVersion'] == 0, app
    supplied = run.save('explicit_test_component_replacement', run.world('buildings', op='replace_component', key=key))
    # Replacement body is supplied by the probe; production must bind and apply
    # it. Whole static building deletion/reconstruction is deliberately excluded.
    final = None
    deadline = time.monotonic() + run.options.audit_seconds
    samples = []
    while time.monotonic() < deadline:
        value = run.world('buildings', key=key)
        assert record_identity(value) == record_identity(before)
        samples.append(value)
        if building_match(value):
            final = value
        time.sleep(.2)
    run.save('supplied_replacement_readbacks', samples)
    run.outcomes.append({'case': 'missing_required_component_pending_then_supplied', 'repaired': final is not None,
                         'automaticReconstructionTested': False})
    if not run.options.expect_old:
        assert final and final[0]['native'] != before[0]['native'] and final[0]['root'] == before[0]['root']
        assert final[0]['target'] == before[0]['target'] and receipt_verified(final[0]['record'])
    run.resume()


def runtime_match(snapshot):
    runtime = snapshot['runtime']
    expected = runtime['canonical']
    if not expected or not runtime['identity'] or runtime['identity'] != runtime['gameRuntimeIdentity'] \
            or runtime['missionIdentity'] != runtime['runtimeMissionIdentity'] \
            or runtime['sequence'] != expected['Sequence'] or runtime['accepted'] is not True:
        return False
    pairs = [('ticketsBlue', 'TicketsBlue'), ('ticketsRed', 'TicketsRed'), ('pilots', 'PilotsAvailable'),
             ('completed', 'IsMissionComplete'), ('gameCompleted', 'IsMissionComplete'), ('reason', 'CompletionReason')]
    if any(runtime[native] != expected[canonical] for native, canonical in pairs) or runtime['strategicRunning']:
        return False
    objectives = expected['Objectives'] or []
    if sorted(runtime['objectiveDefinitions']) != sorted(o['ObjectiveName'] for o in objectives) \
            or sorted(runtime['completedObjectives']) != sorted(o['ObjectiveName'] for o in objectives if o['Completed']) \
            or sorted(runtime['failedObjectives']) != sorted(o['ObjectiveName'] for o in objectives if o['Failed']):
        return False
    targets = {t['name']: t for t in runtime['targets']}
    for target in expected['StrategicTargets'] or []:
        actual = targets.get(target['TargetName'])
        if not actual or not actual['present'] or not actual['active'] or actual['nativeName'] != target['TargetName']:
            return False
        pairs = [('faction', 'FactionName'), ('coalition', 'Coalition'), ('strength', 'Strength'),
                 ('strengthMax', 'StrengthMax'), ('supply', 'Supply'), ('disabled', 'IsDisabled'), ('capturing', 'IsBeingCaptured')]
        if any(actual[a] != target[b] for a, b in pairs):
            return False
    return True


def campaign_actor(snapshot, entity):
    return next((a for a in snapshot['actors'] if a['entity'] == entity), None)


def actor_match(snapshot, entity):
    actor = campaign_actor(snapshot, entity)
    if not actor:
        return False
    native, control, state, expected = (actor[k] for k in ('native', 'controller', 'state', 'canonical'))
    target = native['target']
    if not native['instance'] or not native['active'] or not target or not native['worldTarget'] \
            or not expected['alive'] or state['ended'] or state['stale'] or state['tombstoned'] \
            or target['owner'] != native['instance'] or native['data'] != expected['data'] \
            or target['faction'] != expected['faction'] or target['coalition'] != expected['coalition'] \
            or target['destroyed'] or native['worldTarget']['instance'] != target['instance'] \
            or not control['enabled'] or not control['sameBuffer'] or control['native'] != native['instance'] \
            or control['gameObject'] != native['root']:
        return False
    if actor['record']['kind'] == 'Vehicle' and native['enabled']:
        return False
    if state['sequence'] != state['lastPacketSequence'] or state['sequence'] != expected['sequence'] \
            or control['bufferIdentity'] != state['bufferIdentity']:
        return False
    if state['boundTargetAvailable'] and (state['boundTarget'] != target['instance'] or state['reverseOwner'] != entity):
        return False
    if state['boundVehicleAvailable'] and state['boundVehicle'] != native['instance']:
        return False
    actual = {p['key']: p for p in native['damage'] or []}
    binding = actor['damageBinding']
    if len(actor['damage']) != 1 or binding['root'] != native['instance'] \
            or (binding.get('targetAvailable', True) and binding['target'] != target['instance']):
        return False
    tracked = {p['key']: p for p in binding['parts'] or []}
    for damage in actor['damage']:
        if set(tracked) != {p['key'] for p in damage['parts']}:
            return False
        for part in damage['parts']:
            present = actual.get(part['key'])
            bound = tracked[part['key']]
            if part['detached']:
                if present and not present['destroyed']:
                    return False
            elif present is None or present['hp'] != part['hp'] or present['destroyed'] != part['destroyed']:
                return False
            elif not bound['present'] or not bound['inActorHierarchy'] or bound['instance'] != present['instance']:
                return False
    return bool(actor['damage'])


def campaign_case(run):
    fault = run.options.fault or ('runtime-values' if run.options.case == 'runtime' else 'faction')
    if run.options.case == 'runtime':
        args = {'entity': 0}  # Runtime-only snapshot; no incidental actor dependency.
        initial = run.wait_value('runtime_initial', lambda: run.world('campaign', **args), runtime_match)
        mutate = {'fault': fault}
        if fault == 'objective':
            mutate['objective'] = initial['runtime']['canonical']['Objectives'][0]['ObjectiveName']
        if fault.startswith('target-'):
            mutate['target'] = initial['runtime']['canonical']['StrategicTargets'][0]['TargetName']
        if fault == 'target-presence':
            run.freeze()
            before = run.save('required_target_before', run.world('campaign', **args))
            try:
                mutation = run.save('required_target_withheld', run.world('campaign', op='corrupt', **args, **mutate))
                assert not runtime_match(mutation['after'])
                assert record_identity(mutation['after']) == record_identity(before)
                time.sleep(run.options.audit_seconds)
                missing = run.save('required_target_pending', run.world('campaign', **args))
                assert not runtime_match(missing) and record_identity(missing) == record_identity(before)
                if not run.options.expect_old:
                    app = missing['runtime']['record']['application']
                    assert app['available'] and app['Pending'] and app['VerifiedVersion'] == 0
            finally:
                latest = run.world('campaign', **args)
                if latest['runtime']['withheldTarget']:
                    run.save('native_target_registry_restored', run.world('campaign', op='restore-target', **args))
            restored = run.wait_value('required_target_same_version_recovered', lambda: run.world('campaign', **args),
                lambda s: runtime_match(s) and (run.options.expect_old or receipt_verified(s['runtime']['record'])))
            assert record_identity(restored) == record_identity(before) and restored['events'] == before['events']
            if not run.options.expect_old:
                assert receipt_verified(restored['runtime']['record'])
            run.outcomes.append({'case': fault, 'repaired': True, 'nativeDependencySuppliedByProbe': True})
        else:
            before, final, _ = run.periodic(fault, 'campaign', 'corrupt', runtime_match, args=args, mutate_args=mutate)
            assert final['events'] == before['events'], 'Same-version runtime repair replayed native mission/objective notifications'
            assert final['scores'] == before['scores'], 'Native runtime repair changed scores'
            assert final['runtime']['lastTimeSync'] == before['runtime']['lastTimeSync'], 'Repeated application reset the host clock origin'
            assert final['runtime']['hostClock'] == before['runtime']['hostClock'], 'Repeated application overwrote the accepted host clock sample'
        run.resume()
        run.newer('runtime', 'campaign', before, runtime_match, args=args)
        return
    candidates = run.evidence['native_targets']
    enemies = [c for c in candidates if not c['friendly'] and c['hp'] > 8 and not c['invincible'] and c['multiplier'] > 0]
    friends = [c for c in candidates if c['friendly'] and c['hp'] > 8 and not c['invincible'] and c['multiplier'] > 0]
    assert enemies and friends, 'Actual native opposing candidates no longer eligible'
    entity, other = enemies[0]['entity'], friends[0]['entity']
    args = {'entity': entity, 'otherEntity': other}
    initial = run.wait_value('actor_initial', lambda: run.world('campaign', **args), lambda s: actor_match(s, entity))
    # Real nonfatal host-native damage establishes a damaged canonical body before
    # the client defect. The probe never edits the host actor/damage records.
    run.call('Host', 'campaign_hit', entity=entity, amount=1)
    damaged = run.wait_value('damaged_actor_accepted', lambda: run.world('campaign', **args), lambda s:
        actor_match(s, entity) and any(p['hp'] < p['maxHp'] for p in campaign_actor(s, entity)['native']['damage']))
    mutate = {'fault': fault}
    if fault == 'required-part':
        actor = campaign_actor(damaged, entity)
        parts = [p for d in actor['damage'] for p in d['parts'] if not p['destroyed'] and not p['detached'] and p['hp'] > 0]
        assert parts, 'No required living damage component available'
        mutate['part'] = parts[0]['key']
    before, final, mutation = run.periodic('actor_' + fault, 'campaign', 'corrupt',
        lambda s: actor_match(s, entity), args=args, mutate_args=mutate)
    left, right = campaign_actor(before, entity), campaign_actor(final, entity)
    assert final['scores'] == before['scores'] and final['events'] == before['events'], 'Repair caused a score/mission event'
    for name in ('identity', 'sequence', 'lastPacketSequence', 'bufferIdentity'):
        assert left['state'][name] == right['state'][name], ('Actor identity/order changed during native repair', name)
    if not run.options.expect_old:
        assert left['record']['id'] == right['record']['id'] and not right['state']['tombstoned']
        if fault in ('required-part', 'body', 'faction', 'target'):
            assert left['native']['instance'] != right['native']['instance'], 'Invalid body was not replaced'
        if fault == 'controller':
            assert left['native']['instance'] == right['native']['instance'], 'Controller repair replaced an otherwise valid native body'
        donor_before, donor_after = campaign_actor(before, other), campaign_actor(final, other)
        assert donor_before['native']['instance'] == donor_after['native']['instance']
        assert donor_before['native']['target'] == donor_after['native']['target'] and actor_match(final, other), 'Donor actor was adopted or damaged'
    run.resume()
    old_version = left['record']['version']
    run.wait_value('actor_newer_record_recovery', lambda: run.world('campaign', **args),
        lambda s: campaign_actor(s, entity)['record']['version'] > old_version and actor_match(s, entity), 30)


def field_value(container, name, optional=False):
    value = container.get(name, {})
    if value.get('state') != 'value':
        if optional:
            return None
        raise AssertionError(('Required real native member unavailable', name, value))
    return value['value']


def transient_key(row):
    record = row['canonical']
    return (field_value(record, 'Id'), field_value(record, 'Version'), record['payloadSha256'])


def transient_live_matches(row):
    native = row['native']
    if native['state'] != 'alive' or not native['activeInHierarchy'] or not row['sameRecordReference']:
        return False
    motion, fields = row['motion'], native['fields']
    if row['kind'] == 'Countermeasure':
        return native['enabled'] and field_value(fields, 'isFired') \
            and field_value(fields, 'TimeToLive') == field_value(motion, 'Lifetime')
    if row['kind'] != 'Munition':
        return False
    controller = row['controller']
    if not field_value(fields, 'IsLaunched') or field_value(fields, 'HasExploded') or native['enabled'] \
            or controller['state'] != 'alive' or not controller['enabled'] \
            or field_value(row['controllerFields'], '_munition')['instance'] != native['instance'] \
            or field_value(row['controllerFields'], '_ownerId') != field_value(motion, 'Source'):
        return False
    expected = row['sourceExpected']['native']
    source = field_value(fields, 'Ownship', optional=True)
    if expected['state'] == 'alive' and (not source or source['state'] != 'alive' or source['instance'] != expected['instance']):
        return False
    return row['motors']['state'] == 'value' and field_value({'count': row['bufferCount']}, 'count') > 0


def transient_verified(row):
    receipt = row['verification']
    return row['application']['state'] == 'value' and field_value(receipt, 'Pending') is False \
        and field_value(receipt, 'Deferred') is False \
        and field_value(receipt, 'VerifiedVersion') == field_value(row['canonical'], 'Version')


def motor_delta_report(before, after):
    age_before = field_value(before['native']['fields'], 'SecondsSinceLaunch')
    age_after = field_value(after['native']['fields'], 'SecondsSinceLaunch')
    native_advance = age_after - age_before
    cursor_advance = field_value(after['controllerFields'], '_motorAge') - field_value(before['controllerFields'], '_motorAge')
    left, right = before['motors']['items'], after['motors']['items']
    report = {'nativeLaunchAgeBefore': age_before, 'nativeLaunchAgeAfter': age_after,
              'nativeAgeAdvance': native_advance, 'controllerCursorAdvance': cursor_advance, 'timers': [],
              'identitiesPreserved': [m['identity'] for m in left] == [m['identity'] for m in right]}
    passed = report['identitiesPreserved'] and native_advance >= -.05 and abs(cursor_advance - native_advance) <= .1
    for a, b in zip(left, right):
        burned = field_value(a['fields'], 'IsBurnedOut')
        if burned and not field_value(b['fields'], 'IsBurnedOut'):
            passed = False
        for name in ('TimeSincePrimed', 'TimeSinceFired'):
            start, end = field_value(a['fields'], name, True), field_value(b['fields'], name, True)
            if start is None or end is None:
                continue
            advance = end - start
            # Burned-out stages stop updating native timers. Live stages can
            # advance only with measured native launch age, never wall time.
            allowed = .05 if burned else max(0, native_advance) + .1
            valid = -.05 <= advance <= allowed
            report['timers'].append({'motor': a['identity'], 'field': name, 'before': start, 'after': end,
                                     'burnedOutBefore': burned, 'allowedAdvance': allowed, 'passed': valid})
            passed = passed and valid
    report['passed'] = bool(passed and report['timers'])
    return report


def launch_transient(run, powered=False, bomb=False, existing=None):
    old = set(existing or [o['id'] for o in run.world('transient')['objects']])
    if powered or bomb:
        launch_args = {'weapon': 'Mk83' if bomb else 'AIM9L'}
        if powered and hasattr(run, 'powered_release_velocity'):
            launch_args['velocity'] = run.powered_release_velocity
        run.save('native_launch_' + str(time.time_ns()), run.call('Host', 'release', **launch_args))
        kind = 'Munition'
    else:
        run.save('native_launch_' + str(time.time_ns()), run.call('Host', 'countermeasure', kind='chaff'))
        kind = 'Countermeasure'
    value = run.wait_value('transient_native_received_' + str(time.time_ns()), lambda: run.world('transient'),
        lambda s: any(o['id'] not in old and o['kind'] == kind and o['native']['state'] == 'alive'
                      and o['remaining'] is not None and o['remaining'] > run.options.audit_seconds + 2 for o in s['objects']), 10)
    return next(o for o in value['objects'] if o['id'] not in old and o['kind'] == kind and o['native']['state'] == 'alive'
                and o['remaining'] > run.options.audit_seconds + 2)


def late_effect_case(run):
    first = launch_transient(run, bomb=True)
    paths = sorted({field_value(first['native']['effectPaths'], name) for name in ('Air', 'Ground', 'Water')
                    if field_value(first['native']['effectPaths'], name, optional=True)})
    assert paths, 'No real native munition effect paths to observe'
    run.save('effect_observer_armed', run.world('transient', op='observe_effects', enabled=True, paths=paths))
    positive = run.wait_value('effect_observer_native_positive_control', lambda: run.world('transient', ids=[first['id']]),
        lambda s: s['effectObservation']['successes'] > 0, 45)
    observed = positive['effectObservation']
    assert observed['callbackErrors'] == observed['overflow'] == 0 and any(
        e['completed'] and e['createdInstance'] and any('ApplyMunition' in frame or 'ApplyTransientEffect' in frame
            for frame in e['callers']) for e in observed['events']), 'Observer did not prove a production-native allocation'
    second = launch_transient(run, bomb=True)
    object_id = second['id']
    # Preserve this record until the delayed terminal readback finishes. Other
    # WorldState updates remain enabled and the hold selects only this munition.
    run.save('late_effect_inventory_suppression', run.call('Client', 'suppress', types=[111]))
    run.save('terminal_hold_armed', run.world('terminal-hold', op='arm', object=object_id))
    try:
        held = run.wait_value('actual_terminal_frame_captured', lambda: run.world('terminal-hold'),
            lambda s: any(f['type'] == 110 for f in s['frames']), 45)
        assert held['overflow'] == held['expired'] == 0
        captured = next(f for f in held['frames'] if f['type'] == 110)
        assert captured['motion']['effect'] in paths and captured['motion']['eventId'] > 0 \
            and captured['motion']['terminal'] != 0, 'Captured terminal did not contain a real filtered native effect'
        time.sleep(.8)  # Explicitly beyond production's 0.5-second effect freshness window.
        before = run.save('late_effect_before_release', run.world('transient', ids=[object_id]))
        run.save('late_effect_original_frame_release', run.world('terminal-hold', op='release'))
        terminal = run.wait_value('late_effect_terminal_applied', lambda: run.world('transient', ids=[object_id]),
            lambda s: s['objects'][0]['recordPresent'] and field_value(s['objects'][0]['motion'], 'Terminal') != 0
                and s['objects'][0]['native']['state'] != 'alive', 8)
        accepted = terminal['objects'][0]
        assert transient_key(accepted) == (captured['record']['id'], captured['record']['version'], captured['record']['payloadSha256'])
        assert field_value(accepted['motion'], 'Effect') == captured['motion']['effect'] \
            and field_value(accepted['motion'], 'Event') == captured['motion']['eventId']
        delivery_age = field_value({'time': terminal['hostTime']}, 'time') - field_value(accepted['canonical'], 'CapturedAt')
        assert delivery_age > .5, 'Terminal was not demonstrably late in the live host clock'
        run.save('late_effect_measured_delivery_age', delivery_age)
        for _ in range(2):
            run.save('late_effect_duplicate_' + str(time.time_ns()), run.world('terminal-hold', op='replay'))
            time.sleep(1.1)
        final = run.save('late_effect_final', run.world('transient', ids=[object_id]))
        b, a = before['effectObservation'], final['effectObservation']
        assert b['generation'] == a['generation'] and a['callbackErrors'] == a['overflow'] == 0
        replayed = a['attempts'] - b['attempts']
        run.outcomes.append({'case': 'late_effect_original_terminal_and_duplicates', 'repaired': replayed == 0,
                             'nativeEffectInstantiationAttempts': replayed, 'positiveControl': True})
        if not run.options.expect_old:
            assert replayed == 0 and final['objects'][0]['native']['state'] != 'alive'
            assert field_value(final['objects'][0]['effects'], 'LastEffect') >= field_value(terminal['objects'][0]['motion'], 'Event')
        else:
            assert replayed > 0, 'Frozen build did not reproduce the late explosion; no before/after fix claim is supported'
    finally:
        run.save('terminal_hold_cleared', run.world('terminal-hold', op='clear'))
        run.save('effect_observer_final', run.world('transient', op='observe_effects', enabled=False))
        run.resume()


def transient_case(run):
    fault = run.options.fault or 'lifetime'
    if fault == 'late-effect':
        return late_effect_case(run)
    powered = fault in ('delete_controller', 'clear_source')
    if fault == 'delete_controller':
        # The original held, zero-speed launch hit terrain during the required
        # aged-motor audit. Set up a real native high-altitude release instead;
        # do not freeze/extend the munition or weaken its live-state assertions.
        host_peer = run.states()['Host']['local']
        fetch_aircraft = lambda: run.call('Host', 'consistency_aircraft', op='status', peer=host_peer)
        before_setup = run.save('powered_release_aircraft_before', fetch_aircraft())
        start_y = before_setup['native']['absolutePosition'][1]
        try:
            run.save('controlled_climb_started', run.call('Host', 'test_motion', enabled=True, velocity=[0, 300, 0]))
            raised = run.wait_value('actual_high_altitude_release_setup', fetch_aircraft,
                lambda s: s['native']['absolutePosition'][1] >= start_y + 1500, 15)
        finally:
            run.save('controlled_climb_stopped', run.call('Host', 'test_motion', enabled=False))
        x, y, z, w = raised['native']['rotation']
        direction = [2 * (x*z + y*w), 2 * (y*z - x*w), 1 - 2 * (x*x + y*y)]
        magnitude = math.sqrt(sum(v*v for v in direction))
        assert magnitude > .9 and all(math.isfinite(v) for v in direction)
        run.powered_release_velocity = [200 * v / magnitude for v in direction]
        run.save('powered_release_setup', {'nativeAltitude': raised['native']['absolutePosition'][1],
            'velocity': run.powered_release_velocity, 'boundary': 'Controlled native aircraft placement and synchronous native launch velocity; no projectile lifetime or canonical bytes changed'})
    initial = launch_transient(run, powered=powered)
    object_id = initial['id']
    fetch = lambda: run.world('transient', ids=[object_id])
    if fault == 'delete_controller':
        run.wait_value('aged_powered_native_control', fetch, lambda s: s['objects'][0]['native']['state'] == 'alive'
            and field_value(s['objects'][0]['native']['fields'], 'SecondsSinceLaunch') >= 5
            and bool(s['objects'][0]['motors'].get('items')), 12)
    if fault == 'expired':
        # Expiration needs the original accepted record to survive the host's
        # retirement inventory/remove; clocks continue. This is a separate control.
        run.save('expiry_application_suppression', run.call('Client', 'suppress', types=[110, 111, 113]))
    else:
        run.freeze()
    before = run.save('transient_accepted_before', fetch())
    original = before['objects'][0]
    assert transient_live_matches(original)
    key = transient_key(original)
    if not run.options.expect_old:
        before = run.wait_value('transient_verified_before', fetch,
            lambda s: transient_live_matches(s['objects'][0]) and transient_verified(s['objects'][0]), 5)
        original = before['objects'][0]
        assert transient_key(original) == key
    if fault == 'delete_controller':
        control_before = before
        time.sleep(1.1)
        before = run.save('healthy_motor_control_same_version', fetch())
        original = before['objects'][0]
        assert transient_key(original) == key and transient_live_matches(original)
        control = run.save('healthy_motor_timing_control', motor_delta_report(control_before['objects'][0], original))
        assert control['passed'], 'Native motor timing readback/control failed before corruption'
    if fault == 'expired':
        until = time.monotonic() + min(35, max(3, original['remaining'] + 5))
        values = []
        while time.monotonic() < until:
            state = fetch(); row = state['objects'][0]
            assert transient_key(row) == key
            values.append(state)
            if row['remaining'] < -1 and row['native']['state'] != 'alive':
                break
            time.sleep(.25)
        run.save('expired_unchanged_record_readback', values)
        expired = values[-1]['objects'][0]
        passed = expired['remaining'] < 0 and expired['native']['state'] != 'alive'
        if not run.options.expect_old:
            assert passed
        time.sleep(2)
        repeated = run.save('expired_same_version_no_recreation', fetch())
        assert transient_key(repeated['objects'][0]) == key
        if not run.options.expect_old:
            assert repeated['objects'][0]['native']['state'] != 'alive'
        run.outcomes.append({'case': 'expired_native_absence', 'repaired': passed, 'effectReplayClaim': False})
        run.resume()
        return
    assert original['remaining'] > run.options.audit_seconds + 1
    mutation = run.save('transient_native_corruption', run.world('transient', op='corrupt', ids=[object_id],
        mutation=fault, expectSession=before['session'], expectMatch=before['match'], expectVersion=key[1],
        expectInstance=original['native']['instance'], minRemaining=run.options.audit_seconds + 1))
    assert mutation['mutation']['state'] in ('applied', 'destroy_requested'), mutation['mutation']
    assert transient_key(mutation['objects'][0]) == key
    samples, recovered, defect, sustained = [], None, False, True
    deadline = time.monotonic() + run.options.audit_seconds
    while time.monotonic() < deadline:
        state = fetch(); row = state['objects'][0]
        assert transient_key(row) == key and row['remaining'] > 0, 'Accepted version changed or object expired during live repair proof'
        samples.append(state)
        if not transient_live_matches(row):
            defect = True
        watches = state['watches']
        if watches and any(w['native']['state'] != 'alive' or w['controller']['state'] == 'destroyed' for w in watches):
            defect = True
        healthy = transient_live_matches(row) and (fault != 'delete_component' or row['native']['instance'] != original['native']['instance']) \
            and (fault != 'delete_controller' or row['controller']['instance'] != original['controller']['instance'])
        if recovered is not None:
            first = recovered['objects'][0]
            sustained = sustained and healthy and all(row[facet]['instance'] == first[facet]['instance']
                for facet in ('native', 'root', 'controller'))
        elif healthy:
            recovered = state
        time.sleep(.15)
    run.save('transient_same_version_readbacks', samples)
    # Synchronous field corruption is also direct defect evidence, even if a
    # periodic audit repaired it before the next command poll.
    defect = defect or not transient_live_matches(mutation['mutation']['after'])
    assert defect, 'No actual native defect was observed'
    final_state = samples[-1]
    final = final_state['objects'][0]
    root_cleaned = fault != 'delete_component' or bool(final_state['watches']) and all(
        w['root']['state'] != 'alive' or not w['root']['activeInHierarchy'] for w in final_state['watches'])
    final_healthy = transient_live_matches(final)
    repaired = recovered is not None and sustained and final_healthy and root_cleaned
    outcome = {'case': fault, 'repaired': repaired, 'nativeFieldsCorrect': final_healthy,
               'sustainedAfterFirstRecovery': sustained, 'originalRootCleaned': root_cleaned,
               'nativeRecreated': final['native']['state'] == 'alive' and final['native']['instance'] != original['native']['instance']}
    if fault == 'delete_controller' and recovered is not None and final_healthy:
        outcome['motorTiming'] = run.save('repaired_motor_timing', motor_delta_report(original, final))
        repaired = outcome['repaired'] = repaired and outcome['motorTiming']['passed']
    run.outcomes.append(outcome)
    if not run.options.expect_old:
        assert repaired and transient_verified(final), outcome
        assert field_value(final['verification'], 'Repairs') > field_value(original['verification'], 'Repairs')
        if fault == 'delete_component':
            assert root_cleaned, 'Old native root survived as an orphan'
        else:
            assert original['native']['instance'] == final['native']['instance'], 'Field/controller repair replaced native munition unexpectedly'
    run.resume()
    def newer_or_terminal(state):
        row = state['objects'][0]
        return row['recordPresent'] and field_value(row['canonical'], 'Version') > key[1] \
            and (transient_live_matches(row) or field_value(row['motion'], 'Terminal') != 0 and row['native']['state'] != 'alive')
    run.wait_value('transient_newer_record_recovery', fetch, newer_or_terminal, 10)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', help='Existing owned Run.ps1 two-peer evidence directory')
    modes = parser.add_subparsers(dest='mode', required=True)
    dogfight = modes.add_parser('dogfight', help='Omit -Campaign when launching the two held peers')
    dogfight.add_argument('--case', required=True, choices=['scores', 'crater-matrix', 'crater-range', 'crater-extra',
        'crater-pool', 'crater-origin', 'building-hp', 'building-flags', 'building-missing', 'building-model', 'transient'])
    campaign = modes.add_parser('campaign', help='Launch -Campaign with stock T04; wait real friendly/enemy groups')
    campaign.add_argument('--case', required=True, choices=['runtime', 'actors'])
    for mode in (dogfight, campaign):
        mode.add_argument('--expect-old', action='store_true', help='Record actual frozen9C21 defects without pretending old build passes')
        mode.add_argument('--audit-seconds', type=float, default=5, help='Unchanged-version readback window (3..8s)')
        mode.add_argument('--fault', help='One campaign/transient defect (see per-case validation); defaults runtime-values/faction/lifetime')
    options = parser.parse_args()
    if not 3 <= options.audit_seconds <= 8:
        parser.error('--audit-seconds must be 3..8 (bounded native pending failures)')
    faults = {'runtime': {'runtime-values', 'objective', 'completion', 'target-state', 'target-presence'},
              'actors': {'faction', 'target', 'controller', 'required-part', 'body'},
              'transient': {'lifetime', 'delete_component', 'delete_controller', 'clear_source', 'expired', 'late-effect'}}
    if options.fault and options.fault not in faults.get(options.case, set()):
        parser.error('--fault for ' + options.case + ' must be one of ' + ', '.join(sorted(faults.get(options.case, set()))))
    run = WorldRun(options)
    print('Evidence: ' + str(run.path), flush=True)
    try:
        states = run.start(campaign=options.mode == 'campaign',
                           loadout='Strike' if options.case == 'transient' and options.fault == 'late-effect' else 'Air Superiority')
        run.save('consistency_initial_scores', {r: run.world('scores', r) for r in ROLES})
        if options.mode == 'campaign':
            source = states['Client']['local']
            provenance = stock_spawn_provenance(run, states['Host']['mission'])
            assert provenance.get('selection', {}).get('ArenaMissionName') == 'T04', ('Expected stock T04 arena', provenance)
            wait_native_sides(run, source, player(states['Host'], source)['life'], 120)
            campaign_case(run)
        elif options.case == 'scores':
            score_case(run)
        elif options.case.startswith('crater-'):
            crater_case(run)
        elif options.case.startswith('building-'):
            building_case(run)
        else:
            transient_case(run)
        run.save('outcomes', run.outcomes)
        run.save('final_states', run.states())
        run.save('faults_after', {r: run.call(r, 'runtime_faults') for r in ROLES})
        run.save('summary', {'completed': True, 'frozenComparison': options.expect_old, 'outcomes': run.outcomes,
                            'nativeExecutedByPreparationAgent': False, 'restorationOwnedByParent': True})
        print('Completed native observations; inspect measured outcomes and both engine logs.', flush=True)
    except Exception as error:
        run.save('outcomes', run.outcomes)
        run.failed(error)
        raise
    finally:
        primary_error = sys.exc_info()[0]
        cleanup_errors = []
        if options.mode == 'campaign':
            try:
                run.save('campaign_observers_detached', run.world('campaign', op='detach-observers'))
            except Exception as error:
                cleanup_errors.append('detach: ' + str(error))
        try:
            run.resume()
        except Exception as error:
            cleanup_errors.append('resume: ' + str(error))
        if cleanup_errors:
            run.save('cleanup_errors', cleanup_errors)
            if primary_error is None:
                raise RuntimeError('Native probe cleanup failed; parent must restore owned copies: ' + '; '.join(cleanup_errors))


if __name__ == '__main__':
    main()
