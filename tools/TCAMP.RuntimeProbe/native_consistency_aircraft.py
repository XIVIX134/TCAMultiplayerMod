"""Two-peer native aircraft consistency evidence, using already isolated games.

The parent owns Run.ps1, game/profile preparation and Restore.ps1 in finally.
This driver never launches, builds, installs, restarts or restores anything.
Run identical cases against frozen rev10 and candidate rev11. A baseline failure
is retained as FAIL, never converted to a native pass. Independent cases continue.

Examples (use fresh two-peer -HoldAircraft runs):
  python -B native_consistency_aircraft.py RUN --build baseline
  python -B native_consistency_aircraft.py RUN --build candidate --expected-sha256 HASH
  python -B native_consistency_aircraft.py RUN --build candidate --expected-sha256 HASH \
      --normal-mods --aircraft "F-16C 50" --owner-repair-seam

All delays below describe bounded observations, not production timeouts. Packet
suppression/capture happens after transport ACK, not on the UDP wire. Replaying
real stale bytes proves rejection of that frame; it does not isolate which of
the version/life/epoch checks rejected it. No invented packets or readiness gates.
"""

import argparse
import base64
import hashlib
import json
import math
import re
import sys
import time
import traceback
from pathlib import Path

from review_r3_support import ReviewRun, ROLES, player


BASELINE = '9C21DC0D085DA6D8C0CEA9D20FBAD6C8AB81FDD935DC7E4A6D8208529E9E1427'
WORLD_STATE = 110
HOLD_MAX_FRAMES, HOLD_MAX_BYTES, HOLD_MAX_SECONDS = 1024, 1048576, 30
ACTOR_FIELDS = ('alive', 'epoch', 'loadout', 'gunAmmo', 'flares', 'chaff', 'belt',
                'cursor', 'beltOnly', 'radarActive', 'radarTarget', 'stores',
                'gunInputSequence', 'countermeasureInputSequence', 'releaseInputSequence')
PREDICTIONS = ('predictedBullets', 'predictedCountermeasures', 'predictedMunitions')
CASES = ('ammo', 'store', 'belt_cursor', 'belt_composition', 'radar_registration',
         'radar_active', 'radar_lock', 'radar_inactive', 'damage_hp',
         'damage_destroyed', 'part', 'replica', 'pending_gun', 'pending_flare',
         'pending_chaff', 'pending_release', 'stale_epoch', 'stale_life',
         'owner_ammo', 'owner_store', 'owner_belt_cursor', 'owner_belt_composition', 'owner_damage_hp')
SEAM_CASES = ('owner_part', 'owner_damage_destroyed', 'owner_replica_and_missing_radar_target')


class PreconditionError(AssertionError):
    """No valid scenario was exercised; keep distinct from a measured regression."""


class NativeFailure(AssertionError):
    pass


def require(condition, message, error=NativeFailure):
    if not condition:
        raise error(message)


def covers(request, sequence):
    if not request or not sequence:
        return False
    return ((int(sequence) - int(request)) & 0xffffffff) < 0x80000000


def signature(value):
    return json.dumps(value, sort_keys=True, separators=(',', ':'))


def diagnostic_category(line):
    """Classification is descriptive: every matching diagnostic still fails."""
    if 'SteamApi_Init returned false' in line:
        return 'native_steam_initialization'
    if re.match(r'\s*(?:ERROR|WARNING): Shader\b', line, re.I):
        return 'native_rendering_diagnostic'
    if 'Could not find Attachpoint ' in line:
        return 'native_content_attachpoint_missing'
    if 'Could not set Discord activity!' in line or line.strip() == 'TransactionAborted':
        return 'native_discord_service_diagnostic'
    if re.search(r'Look rotation viewing vector is zero|LookRotation.*zero', line, re.I):
        return 'native_zero_vector_rotation'
    if re.search(r"Can't add component.*Rigidbody|already.*Rigidbody", line, re.I):
        return 'native_duplicate_rigidbody'
    if re.search(r'Exception|\[Error\s*:|\[Fatal\s*:|^\s*(?:ERROR|FATAL):|Debug:Log(?:Error|Assertion)', line, re.I):
        return 'error_or_exception_requires_review'
    if re.search(r'\[Warn(?:ing)?\s*:|\bwarning\b|\bassertion failed\b', line, re.I):
        return 'warning_requires_review'
    if 'Debug:LogWarning' in line:
        return 'native_unlabelled_warning_stack'
    return None


def identity(snapshot):
    return tuple(snapshot[k] for k in ('session', 'match', 'peer', 'life', 'epoch', 'actorId'))


def canonical(snapshot):
    actor = snapshot['canonical']['actor']
    damage = snapshot['canonical']['damage']
    return {'identity': identity(snapshot), 'actor': {k: actor.get(k) for k in ACTOR_FIELDS},
            'damage': None if damage is None else {k: damage[k] for k in ('id', 'version', 'actor', 'parts')},
            'scores': snapshot['scores'], 'selectedAircraft': snapshot['selectedAircraft'],
            'selectedLoadout': snapshot['selectedLoadout']}


def authority_signature(snapshot):
    result = canonical(snapshot)
    if result['damage']:
        result['damage'].pop('version')
    return result


def assert_pose_fuel(after, before):
    n, old = after['native'], before['native']
    require(n['enabled'] == old['enabled'], 'Repair did not restore original native component enabled state')
    require(n['type'] == old['type'], 'Repair replaced the active native aircraft type')
    elapsed = after['time'] - before['time']
    rates = (old['fuelDrainKgps'], n['fuelDrainKgps'])
    require(elapsed >= 0 and all(r is not None and math.isfinite(r) and r >= 0 for r in rates),
            'Native simulation time/fuel flow unavailable', PreconditionError)
    require(abs(rates[1] - rates[0]) <= max(.05, max(rates) * .1),
            'Native fuel flow changed substantially during held repair: ' + repr(rates), PreconditionError)
    burn = old['fuelKg'] - n['fuelKg']
    allowance = elapsed * max(rates) + .1
    fuel = {'beforeKg': old['fuelKg'], 'afterKg': n['fuelKg'], 'elapsedSimulationSeconds': elapsed,
            'beforeAfterDrainKgps': rates, 'measuredBurnKg': burn, 'maximumBurnKg': allowance,
            'floatToleranceKg': .1}
    require(-.1 <= burn <= allowance, 'Repair refilled/drained fuel beyond measured native flow: ' + signature(fuel))
    for field, tolerance in (('absolutePosition', .25), ('velocity', .05)):
        require(math.dist(n[field], old[field]) <= tolerance, 'Repair changed held ' + field)
    dot = abs(sum(a * b for a, b in zip(n['rotation'], old['rotation'])))
    require(dot >= .99999, 'Repair changed held rotation')
    return fuel


def assert_no_rollback(after, before):
    require(covers(before['acceptedVersion'], after['acceptedVersion']), 'Replay regressed accepted actor version')
    for field in ('gunInputSequence', 'countermeasureInputSequence', 'releaseInputSequence'):
        previous = before['canonical']['actor'].get(field)
        if previous:
            require(covers(previous, after['canonical']['actor'].get(field)), 'Replay regressed actor ' + field)
    old, current = before['input']['coverage'], after['input']['coverage']
    if old is not None:
        require(current is not None and tuple(current[k] for k in ('session', 'match', 'life', 'epoch'))
                == tuple(old[k] for k in ('session', 'match', 'life', 'epoch')), 'Replay changed input coverage scope')
        for field in ('gun', 'countermeasure', 'release'):
            if old[field]:
                require(covers(old[field], current[field]), 'Replay regressed positive ' + field + ' coverage')


def store_counts(native):
    return {int(s['station']): (s['type'], s['liveCount']) for s in native['stores']}


def live_weapon(weapon):
    return (weapon['present'] and weapon['active'] and weapon['attached']
            and not weapon['launched'] and not weapon['jettisoned'] and not weapon['exploded'])


def resource_signature(snapshot):
    n = snapshot['native']
    return {'identity': identity(snapshot), 'gun': n.get('gunAmmo'), 'flares': n.get('flares'),
            'chaff': n.get('chaff'), 'stores': store_counts(n), 'belt': n.get('belt'),
            'parts': [{k: p[k] for k in ('key', 'present', 'hp', 'destroyed', 'attached')}
                      for p in n['parts']], 'scores': snapshot['scores'],
            'selection': (snapshot['selectedAircraft'], snapshot['selectedLoadout'])}


def native_errors(snapshot, rounds, candidate=False, radar=True):
    """Direct readback; queue length or cached application alone cannot pass."""
    errors = []
    n, a = snapshot['native'], snapshot['canonical']['actor']
    if not n['present'] or a is None:
        return ['native aircraft or canonical actor absent']
    for key in ('gunAmmo', 'flares', 'chaff'):
        if a[key] >= 0 and n[key] != a[key]:
            errors.append(f'{key}: native={n[key]} canonical={a[key]}')
    if n['loadout'] != a['loadout']:
        errors.append('native loadout differs from canonical')
    if n['gunAmmo'] is not None and a['gunAmmo'] >= 0:
        b = n['belt']
        if (n.get('beltSelection') or '') != a['belt']:
            errors.append('native belt selector differs from canonical')
        if not b or (b['name'], b['cursor']) != (a['belt'], a['cursor']):
            errors.append('native belt name/cursor differs from canonical')
        if not b or b['rounds'] != rounds:
            errors.append('native belt composition differs from fresh native catalogue')
        if b and rounds and b['next'] != rounds[a['cursor'] % len(rounds)]:
            errors.append('native next bullet differs from canonical cursor/composition')
    expected = {int(s['station']): s for s in a['stores']}
    observed = {int(s['station']): s for s in n['stores']}
    if len(observed) != len(n['stores']) or set(observed) != set(expected):
        errors.append('native station identities differ from canonical')
    for station, wanted in expected.items():
        actual = observed.get(station)
        if actual is None:
            continue
        live = [w for w in actual['weapons'] if live_weapon(w)]
        if (not actual['queueReadable'] or actual['liveCount'] != len(live)
                or len(live) != wanted['count'] or actual['queueCount'] != wanted['count']
                or any(w['type'] != wanted['type'] for w in live)
                or (wanted['count'] and actual['orphaned'])):
            errors.append(f'station {station}: live={len(live)} queue={actual["queueCount"]} expected={wanted["count"]}')
        ids = [w['instance'] for w in live]
        if len(ids) != len(set(ids)):
            errors.append(f'station {station}: repeated native weapon reference')
    groups = n['selection']['groups']
    for station, wanted in expected.items():
        memberships = [g for g in groups if station in g['stations']]
        if wanted['count'] and (len(memberships) != 1 or memberships[0]['name'] != wanted['type']):
            errors.append(f'station {station}: native weapon-group membership differs')
        if not wanted['count'] and memberships:
            errors.append(f'station {station}: empty launcher remains in selectable group')
    for group in groups:
        if len(group['stations']) != len(set(group['stations'])) or any(s not in expected for s in group['stations']):
            errors.append('native weapon group has duplicate/unbound launcher')
    damage = snapshot['canonical']['damage']
    if damage is None:
        errors.append('canonical damage record absent')
    else:
        parts = {p['key']: p for p in n['parts']}
        for wanted in damage['parts']:
            actual = parts.get(wanted['key'])
            if wanted['detached']:
                if actual and actual['wingPresent'] and actual['attached']:
                    errors.append('canonical detached part is attached: ' + wanted['key'])
                continue
            if actual is None or not actual['present']:
                errors.append('required native part missing: ' + wanted['key'])
                continue
            if (abs(actual['hp'] - wanted['hp']) > .01 or actual['destroyed'] != wanted['destroyed']
                    or (actual['wingRequired'] and (not actual['wingPresent'] or not actual['attached']))):
                errors.append('native part HP/flags/presence differs: ' + wanted['key'])
    if radar and snapshot['peer'] != snapshot['local']:
        r = n['radar']
        if not r['present']:
            errors.append('native remote radar missing')
        else:
            if r['ownerInstance'] != n['targetInstance']:
                errors.append('native radar bound to wrong own target')
            if r['active'] != a['radarActive'] or r['activeRegistrations'] != int(a['radarActive']):
                errors.append('native radar active flag/registration differs')
            if r['targetActor'] != a['radarTarget']:
                errors.append('native radar target actor differs')
            if a['radarTarget'] and (not r['targetInstance'] or not r['lockedRegistration']):
                errors.append('native radar lock target/registration absent')
    if candidate:
        app = snapshot['application']
        if not app or not app['isVerified'] or app['verifiedVersion'] != snapshot['acceptedVersion']:
            errors.append('current actor native verification absent')
        if snapshot['nativeLoadoutEpoch'] != a['epoch']:
            errors.append('native loadout epoch not verified')
        if damage and (not damage['application'] or not damage['application']['isVerified']):
            errors.append('current damage native verification absent')
    return errors


class AircraftRun(ReviewRun):
    def __init__(self, options):
        self.options, self.phase = options, 'setup'
        self.rows, self.samples, self.log_offsets = [], [], {}
        self.log_findings, self.log_windows = {}, []
        root = Path(options.directory).resolve(strict=True)
        require(not (root / options.output).exists(), 'Evidence output already exists; use a fresh --output', PreconditionError)
        super().__init__(root, options.output)
        self.save('invocation', vars(options))
        self.save('sourceSha256', hashlib.sha256(Path(__file__).read_bytes()).hexdigest())
        expected = BASELINE if options.build == 'baseline' else options.expected_sha256
        require(self.evidence['build']['Hash'].upper() == expected.upper(), 'Wrong exact build SHA256', PreconditionError)
        for role in ROLES:
            receipt = next(r for r in self.receipts if r['Role'] == role)
            for path in (root / role / 'unity.log', Path(receipt['Directory']) / 'BepInEx/LogOutput.log'):
                require(path.is_file(), 'Required runtime log absent: ' + str(path), PreconditionError)
                self.log_offsets[str(path)] = path.stat().st_size
        self.log_cursors = dict(self.log_offsets)
        self.save('log_initial_offsets', self.log_offsets)

    def save(self, stage, value):
        return super().save(self.phase + '/' + stage, value)

    def flush(self):
        super().save('phases', self.rows)

    def verify_mods(self):
        if not self.options.normal_mods:
            return super().verify_mods()
        for role in ROLES:
            self.wait_value(role + '_verified_mods', lambda role=role: self.call(role, 'mod_sync_status'),
                            lambda s: len(s.get('players') or []) == 2 and all(p['verified'] for p in s['players']), 60)
        profiles = self.save('normal_profiles', {r: self.call(r, 'mod_profile_status') for r in ROLES})
        signatures = []
        for p in profiles.values():
            require(p['active'] is None and p['complete'] and not p['error'] and not p['changed'],
                    'Normal user mod profile is not loaded and stable', PreconditionError)
            require(any(m['loaded'] for m in p['mods']), '--normal-mods requires actual loaded user mods', PreconditionError)
            require(all(not m['error'] and (not m['enabled'] or m['loaded']) for m in p['mods']),
                    'Enabled mod failed to load', PreconditionError)
            signatures.append(sorted((m['name'], m['enabled'], m['loaded'], m['error']) for m in p['mods']))
        require(signatures[0] == signatures[1], 'Normal mod manifests differ between peers', PreconditionError)

    def snap(self, role, peer):
        result = self.call(role, 'consistency_aircraft', op='status', peer=peer)
        revision = '10' if self.options.build == 'baseline' else '11'
        require(result['networkVersion'].startswith('TCAMP/' + revision + '/'),
                'Loaded runtime network revision differs from selected build', PreconditionError)
        return result

    def collect(self, peer):
        return {r: self.snap(r, peer) for r in ROLES}

    def observe(self, label, fetch, predicate, seconds=None):
        start = time.monotonic()
        samples = []
        try:
            while True:
                value = fetch()
                samples.append({'elapsed': time.monotonic() - start, 'value': value})
                self.save(label, samples)
                if predicate(value):
                    return value
                if time.monotonic() - start >= (seconds or self.options.timeout):
                    raise NativeFailure(label + ' did not meet native criteria')
                time.sleep(.15)
        finally:
            self.save(label, samples)

    def clear_delivery(self):
        # Generic suppression precedes the specific capture prefix. Clear it
        # before release so replay counters cannot stand in for real delivery.
        self.call('Client', 'suppress', types=[])
        self.call('Client', 'consistency_hold', op='clear')

    def fresh(self, spawn=0):
        self.clear_delivery()
        states = self.states('before_fresh_flight')
        if any(s['state'] not in ('HostingLobby', 'ClientLobby') for s in states.values()):
            self.save('deliberate_fresh_setup', {'reason': 'Fresh independent case; also handles launcher eight-second autostart'})
            self.call('Host', 'return')
        self.until('fresh_lobby', lambda ss: all(s['state'] in ('HostingLobby', 'ClientLobby')
                   and not s['records'] for s in ss.values()))
        for role in ROLES:
            self.call(role, 'hold', enabled=True)
        initial = self.start(spawn=spawn, aircraft=self.options.aircraft, loadout=self.options.loadout)
        require(all(s['heldForStateTest'] for s in initial.values()), 'Run requires held aircraft', PreconditionError)
        self.host_peer, self.owner_peer = initial['Host']['local'], initial['Client']['local']
        self.rounds = {}
        for role in ROLES:
            belts = self.save(role + '_fresh_belts', self.call(role, 'ammo_belts'))
            for belt in belts:
                values = [r['name'] for r in belt['rounds']]
                if belt['name'] in self.rounds:
                    require(self.rounds[belt['name']] == values, 'Native belt catalogue differs between peers', PreconditionError)
                self.rounds[belt['name']] = values
        return initial

    def belt_rounds(self, snapshot):
        actor = snapshot['canonical']['actor']
        if actor is None or not snapshot['native']['present']:
            return []  # native_errors still rejects missing state; bounded waits retry.
        name = actor['belt']
        require(not name or name in self.rounds, 'Canonical belt absent from fresh native catalogue', PreconditionError)
        if name:
            return self.rounds[name]
        default = snapshot['native'].get('gunDefaultBulletResolved')
        require(default is not None or snapshot['canonical']['actor']['gunAmmo'] < 0,
                'Empty-name native belt has no resolved default projectile', PreconditionError)
        return [default] if default is not None else []

    def settled(self, peer, stage='settled'):
        def ready(ss):
            # The authority has no client View/Application receipt. Its actual
            # native/canonical fields still have to agree.
            return all(s['native']['present'] and s['canonical']['actor'] is not None
                       and not native_errors(s, self.belt_rounds(s),
                       self.options.build == 'candidate' and role == 'Client') for role, s in ss.items())
        return self.observe(stage, lambda: self.collect(peer), ready)

    def queue_distinct(self, peer):
        role = 'Client' if peer == self.owner_peer else 'Host'
        self.call(role, 'selection', aircraft='AV8B', loadout='Clean')
        self.until('queued_next_flight', lambda ss: all(
            (player(s, peer)['selected'], player(s, peer)['loadout']) == ('AV8B', 'Clean') for s in ss.values()))

    def freeze(self, peer):
        self.save('suppression', self.call('Client', 'suppress', types=[WORLD_STATE]))
        baseline = self.observe('fixed_version_ready', lambda: self.snap('Client', peer),
                                lambda s: not native_errors(s, self.belt_rounds(s), self.options.build == 'candidate'))
        require(baseline['acceptedVersion'] > 0, 'No accepted actor record', PreconditionError)
        return baseline

    def unchanged(self, actual, before):
        require(actual['acceptedVersion'] == before['acceptedVersion'], 'Accepted version advanced during suppressed audit')
        require(canonical(actual) == canonical(before), 'Canonical state, scope, queued selection or scores changed')

    def stability(self, before, seconds=2.3, radar_clock=None):
        start, samples = time.monotonic(), []
        deadline = start + max(seconds, self.options.timeout)
        while True:
            s = self.snap('Client', before['peer'])
            samples.append(s)
            self.save('stable_audits', samples)
            self.unchanged(s, before)
            errors = native_errors(s, self.belt_rounds(s), self.options.build == 'candidate')
            require(not errors, '; '.join(errors))
            if radar_clock is not None:
                require(s['native']['radar']['lastLockTime'] == radar_clock, 'Healthy radar audit refreshed lock age')
            audited = (self.options.build != 'candidate' or
                       s['application']['checks'] >= before['application']['checks'] + 2)
            if time.monotonic() - start >= seconds and audited:
                break
            require(time.monotonic() < deadline, 'Did not observe two current-version native audits within bounded deadline')
            time.sleep(.2)
        if self.options.build == 'candidate':
            require(samples[-1]['application']['checks'] >= before['application']['checks'] + 2,
                    'Did not observe two current-version native audits')
        return samples[-1]

    def fault_case(self, name):
        owner_fault = name.startswith('owner_')
        name = name.removeprefix('owner_')
        self.fresh(spawn=1 if name.startswith('belt_') else 0)
        self.checkpoint_logs('fresh_flight_setup')
        peer = self.owner_peer if owner_fault else self.host_peer
        action_role = 'Client' if owner_fault else 'Host'
        if name.startswith('belt_'):
            choices = [(name, rounds) for name, rounds in self.rounds.items() if len(rounds) >= 2]
            require(choices, 'No actual multi-round belt for cursor/composition case', PreconditionError)
            belt, _ = max(choices, key=lambda item: len(set(item[1])))
            for role in ROLES:
                self.call(role, 'hold', enabled=False)
            self.until('actual_belt_runway_eligibility', lambda ss: all(
                player(ss[r], ss[r]['local'])['aircraft']['canRearm'] for r in ROLES), 45)
            for role in ROLES:
                self.call(role, 'hold', enabled=True)
            self.save('actual_native_belt_selection', self.call(action_role, 'select_belt', name=belt))
            self.observe('selected_belt_accepted', lambda: self.collect(peer), lambda ss: all(
                s['canonical']['actor']['belt'] == belt for s in ss.values()))
        if name in ('store', 'part', 'replica', 'damage_destroyed'):
            self.save('actual_gun_consumption', self.call(action_role, 'gun_once'))
            self.call(action_role, 'countermeasure', kind='flare')
            self.call(action_role, 'countermeasure', kind='chaff')
            spent = self.settled(peer, 'actual_consumption_settled')['Host']
            weapons = sorted({w['type'] for s in spent['native']['stores'] for w in s['weapons'] if live_weapon(w)})
            require(weapons, 'No real store for spent-inventory control', PreconditionError)
            release = self.save('actual_store_consumption', self.call(action_role, 'release', weapon=self.options.weapon or weapons[0]))
            require(release['launched'], 'Host native control release failed', PreconditionError)
        if name.startswith('radar_'):
            active = name != 'radar_inactive'
            args = {'active': active}
            if active:
                args['target'] = self.owner_peer
            self.call('Host', 'radar', **args)
            self.observe('host_radar_intent', lambda: self.collect(peer), lambda ss: all(
                s['canonical']['actor']['radarActive'] == active
                and bool(s['canonical']['actor']['radarTarget']) == active for s in ss.values()))
        self.settled(peer)
        self.queue_distinct(peer)
        before = self.freeze(peer)
        host_before = self.save('host_invariants_before_fault', self.snap('Host', peer))
        if name.startswith('radar_'):
            self.stability(before, radar_clock=before['native']['radar']['lastLockTime'])
        component, _, mode = name.partition('_')
        if name == 'radar_inactive':
            mode = 'active'
        args = {'op': 'inject', 'peer': peer, 'component': component}
        if owner_fault and name in ('part', 'replica', 'damage_destroyed'):
            require(self.options.owner_repair_seam, 'Destructive owner repair requires --owner-repair-seam', PreconditionError)
            args['allowOwner'] = True
        if mode:
            args['mode'] = mode
        self.checkpoint_logs('before_fault_injection')
        injection = self.save('injection', self.call('Client', 'consistency_aircraft', **args))
        self.checkpoint_logs('native_fault_injection')
        old, altered = injection['before'], injection['after']
        self.unchanged(old, before)
        self.unchanged(altered, before)
        if component != 'replica':
            require(old['native']['instance'] == altered['native']['instance'], 'Fault replaced whole native aircraft', PreconditionError)
        errors = native_errors(altered, self.belt_rounds(before), False)
        require(bool(errors), 'Fault did not produce a directly observed native mismatch', PreconditionError)
        self.save('injected_native_mismatches', errors)

        def repaired(s):
            self.unchanged(s, before)
            return (not native_errors(s, self.belt_rounds(before), self.options.build == 'candidate')
                    and (not owner_fault or s['native']['enabled'] == before['native']['enabled']))

        after = self.observe('same_version_repair', lambda: self.snap('Client', peer), repaired)
        if component in ('replica', 'part') or name == 'damage_destroyed':
            require(after['native']['instance'] != before['native']['instance'], 'Missing native body/part was not reconstructed')
        else:
            require(after['native']['instance'] == before['native']['instance'], 'Ordinary field repair replaced whole native aircraft')
        self.save('native_pose_fuel_preservation', assert_pose_fuel(after, before))
        require(after['native']['selection'] == before['native']['selection'],
                'Repair changed native selected weapon/group queue order')
        if name == 'radar_registration':
            require(after['native']['radar']['lastLockTime'] == before['native']['radar']['lastLockTime'],
                    'Registration-only repair refreshed radar lock age')
        self.stability(after, radar_clock=(after['native']['radar']['lastLockTime'] if name.startswith('radar_') else None))
        host_after = self.save('host_invariants_after_repair', self.snap('Host', peer))
        require(authority_signature(host_after) == authority_signature(host_before),
                'Client corruption/repair changed host canonical scope, resources, damage, selection or scores')
        return {'repairedSameAcceptedVersion': before['acceptedVersion'], 'observedFault': errors,
                'instanceBefore': before['native']['instance'], 'instanceAfter': after['native']['instance']}

    def hold_ok(self, hold):
        require(hold['overflow'] == 0 and hold['expired'] == 0, 'Actor hold overflowed or expired', PreconditionError)
        require((hold['maxFrames'], hold['maxBytes'], hold['maxSeconds'])
                == (HOLD_MAX_FRAMES, HOLD_MAX_BYTES, HOLD_MAX_SECONDS),
                'Probe/driver hold limits differ; use the matching probe build', PreconditionError)
        require(0 <= hold['count'] <= HOLD_MAX_FRAMES and 0 <= hold['bytes'] <= HOLD_MAX_BYTES,
                'Actor hold exceeded capture bounds', PreconditionError)
        require(hold['count'] == len(hold['frames']) and hold['bytes'] == sum(f['bytes'] for f in hold['frames']),
                'Actor capture frame/byte receipt is inconsistent', PreconditionError)
        require([f['index'] for f in hold['frames']] == list(range(hold['count']))
                and all(re.fullmatch('[0-9a-fA-F]{64}', f.get('sha256', '')) for f in hold['frames']),
                'Actor capture index/hash provenance missing', PreconditionError)
        for raw in hold.get('rawFrames', []):
            data = base64.b64decode(raw['base64'], validate=True)
            frame = hold['frames'][raw['index']]
            require(len(data) == raw['bytes'] == frame['bytes'] and data[0] == WORLD_STATE
                    and hashlib.sha256(data).hexdigest().upper() == raw['sha256'] == frame['sha256'],
                    'Original actor bytes do not match capture receipt', PreconditionError)
        return hold

    def hold_status(self):
        # Preserve the overflowing/expired receipt too; validation must not erase
        # the exact boundary that invalidated a fixture.
        return self.hold_ok(self.save('latest_hold_status', self.call('Client', 'consistency_hold', op='status')))

    def replay_checked(self, label, index):
        receipt = self.save(label, self.call('Client', 'consistency_hold', op='replay', index=index, copies=2))
        self.hold_ok(receipt)
        before, after = receipt['replayBefore'], receipt['replayAfter']
        require(before is not None and after is not None, 'Atomic replay receipt unavailable', PreconditionError)
        require(receipt['actorRecordsBefore'] == receipt['actorRecordsAfter'],
                'Actual stale/duplicate replay changed accepted aircraft inventory before another network dispatch')
        require(after['acceptedVersion'] == before['acceptedVersion'], 'Actual replay changed accepted actor version')
        require(canonical(after) == canonical(before), 'Actual replay changed canonical state synchronously')
        require(resource_signature(after) == resource_signature(before), 'Actual replay changed native resources synchronously')
        assert_no_rollback(after, before)
        return receipt

    def exercise(self, kind, before):
        args = {'op': 'exercise', 'peer': self.owner_peer}
        field, record_kind, pred = 'gunInputSequence', 'Bullet', PREDICTIONS[0]
        amount = 1
        if kind == 'gun':
            args['nativeAction'] = 'gun_once'
            info = next(g for g in self.call('Client', 'gun_info') if g['peer'] == self.owner_peer)
            amount = 1 if info['sequential'] else len(info['barrels'])
        elif kind in ('flare', 'chaff'):
            args.update(nativeAction='countermeasure', kind=kind)
            field, record_kind, pred = 'countermeasureInputSequence', 'Countermeasure', PREDICTIONS[1]
        else:
            weapons = sorted({w['type'] for s in before['native']['stores'] for w in s['weapons'] if live_weapon(w)})
            require(bool(weapons), 'No actual native store available for release', PreconditionError)
            weapon = self.options.weapon or weapons[0]
            require(weapon in weapons, 'Requested release weapon absent from native inventory', PreconditionError)
            args.update(nativeAction='release', weapon=weapon)
            field, record_kind, pred = 'releaseInputSequence', 'Munition', PREDICTIONS[2]
        receipt = self.save('atomic_native_exercise', self.call('Client', 'consistency_aircraft', **args))
        if kind == 'release':
            require(receipt['nativeResponse']['launched'], 'Native release did not launch', PreconditionError)
        predictions = [p for p in receipt['after']['input'][pred]
                       if p['life'] == before['life'] and p['epoch'] == before['epoch']]
        require(predictions and all(p['request'] for p in predictions), 'Atomic native action has no scoped prediction', PreconditionError)
        require(identity(receipt['after']) == identity(before), 'Native action changed scope')
        return receipt, field, record_kind, pred, predictions, amount

    def pending_case(self, kind, fresh=True, retain_failure=False):
        if fresh:
            self.fresh()
        peer = self.owner_peer
        initial = self.settled(peer)['Client']
        self.checkpoint_logs('fresh_setup_and_settling')
        self.call('Client', 'suppress', types=[])
        self.call('Client', 'consistency_hold', op='clear')
        self.call('Host', 'probe_observations', clear=True)
        self.call('Client', 'probe_observations', clear=True)
        self.save('hold_armed', self.call('Client', 'consistency_hold', op='arm', peer=peer, seconds=30))
        before = self.save('before_input', self.snap('Client', peer))
        receipt, field, record_kind, pred, predictions, amount = self.exercise(kind, before)
        self.checkpoint_logs('native_exercise')
        requests = {p['request'] for p in predictions}
        started = time.monotonic()
        confirmations = {}
        observed = []
        failures = []
        host_after = None
        hold = None
        settled_since = None

        def pending_errors(client, host):
            errors = []
            expected = host['canonical']['actor']
            resource = {'gun': 'gunAmmo', 'flare': 'flares', 'chaff': 'chaff'}.get(kind)
            if resource:
                wanted = before['native'][resource] - amount
                if expected[resource] != wanted:
                    errors.append(f'Host actual consumption {resource}={expected[resource]} expected={wanted}')
                if client['native'][resource] != wanted:
                    errors.append(f'Confirmed {resource} refilled/double-consumed while actor held: {client["native"][resource]} expected={wanted}')
            else:
                spent = sum(s['count'] for s in before['canonical']['actor']['stores']) - sum(s['count'] for s in expected['stores'])
                if spent != 1:
                    errors.append(f'Expected one real store release, host consumption={spent}')
                actual = {station: count for station, (_, count) in store_counts(client['native']).items()}
                if actual != {int(s['station']): s['count'] for s in expected['stores']}:
                    errors.append('Confirmed released store restored or removed twice while actor held')
            if self.options.build == 'candidate':
                coverage = client['input']['coverage']
                key = {'gunInputSequence': 'gun', 'countermeasureInputSequence': 'countermeasure', 'releaseInputSequence': 'release'}[field]
                if (not coverage or tuple(coverage[k] for k in ('session', 'match', 'life', 'epoch'))
                        != tuple(before[k] for k in ('session', 'match', 'life', 'epoch'))
                        or not all(covers(r, coverage[key]) for r in requests)
                        or covers(coverage[key], client['canonical']['actor'][field])):
                    errors.append('No real positive confirmation ahead of held actor budget sequence')
                app = client['application']
                if (not app or app['isVerified'] or not app['pending'] or not app['deferred']
                        or app['verifiedVersion'] != 0 or app['failureSince'] != -1
                        or app['checks'] <= before['application']['checks']):
                    errors.append('Uncovered actor budget reported verified or lacked deferred audit')
            return errors

        # --pending-seconds=8 with --timeout=6 must still permit the full dwell.
        # The observation remains <=12s, inside the unchanged 30s hold lifetime.
        while time.monotonic() - started < min(12, max(self.options.timeout, self.options.pending_seconds + 2)):
            client = self.snap('Client', peer)
            host_after = self.snap('Host', peer)
            hold = self.hold_status()
            events = self.call('Client', 'probe_observations')
            for r in client['input']['confirmedRecords']:
                if (r['kind'] == record_kind and r['owner'] == peer and r['life'] == before['life']
                        and r['epoch'] == before['epoch'] and r['request'] in requests and r['source'] == before['actorId']):
                    confirmations[r['id']] = r
            observed.append({'elapsed': time.monotonic() - started, 'client': client, 'host': host_after,
                             'hold': hold, 'observations': events, 'confirmed': list(confirmations.values())})
            self.save('pending_samples', observed)
            require(client['acceptedVersion'] == before['acceptedVersion'], 'Held actor accepted version advanced')
            require(identity(client) == identity(before), 'Pending action changed aircraft scope')
            positive = requests <= {r['request'] for r in confirmations.values()}
            # A positive record must also have materialized on the client. Births
            # survive projectile removal, so a short-lived bullet cannot erase proof.
            births = events['births']
            materialized = all(any(b['id'] == rid and b['createdFrame'] >= 0 for b in births)
                               for rid in confirmations) if confirmations else False
            empty = all(not client['input'][p] for p in PREDICTIONS)
            audited = (self.options.build != 'candidate' or (client['application']
                       and client['application']['checks'] > before['application']['checks']))
            observed[-1]['dwellPrerequisites'] = {'positive': positive, 'nativeCreated': materialized,
                                                'predictionsEmpty': empty, 'audited': bool(audited)}
            if positive and materialized and empty and audited:
                if settled_since is None:
                    settled_since = time.monotonic()
                current_errors = pending_errors(client, host_after)
                for error in current_errors:
                    if error not in failures:
                        failures.append(error)
                observed[-1]['invariantFailures'] = current_errors
                observed[-1]['confirmedEmptyDwellSeconds'] = time.monotonic() - settled_since
                self.save('pending_samples', observed)
                if time.monotonic() - settled_since >= self.options.pending_seconds:
                    break
            else:
                settled_since = None
            time.sleep(.12)
        require(confirmations and requests <= {r['request'] for r in confirmations.values()},
                'No matching positive authoritative projectile confirmation', PreconditionError)
        require(materialized, 'Confirmed projectile never observed as native materialized', PreconditionError)
        require(empty, 'Predictions did not settle within bounded hold observation', PreconditionError)
        require(settled_since is not None and time.monotonic() - settled_since >= self.options.pending_seconds,
                'No complete continuous confirmation/materialization/empty-prediction audit dwell')
        held = observed[-1]['client']
        self.save('pending_invariant_failures', failures)
        require(hold['count'] > 1 and len({f['version'] for f in hold['frames']}) > 1,
                'Hold did not capture distinct actual actor versions', PreconditionError)
        released = self.save('released_original_actor_bytes', self.call('Client', 'consistency_hold', op='release', copies=2, reverse=True))
        self.hold_ok(released)
        settled = self.settled(peer, 'after_actor_release')['Client']
        if self.options.build == 'candidate':
            require(all(covers(r, settled['canonical']['actor'][field]) for r in requests), 'Released actor did not cover actual request')
        require(settled['scores'] == before['scores'], 'Non-hit resource action changed score totals')
        self.call('Client', 'suppress', types=[])
        replay_before = self.snap('Client', peer)
        frames = released['frames']
        require(all((f['session'], f['match'], f['peer'], f['life'], f['epoch'], f['id']) == identity(before)
                    for f in frames), 'Captured actor scope differs from exercised native aircraft')
        oldest = min(frames, key=lambda f: (f['version'] - before['acceptedVersion']) & 0xffffffff)
        newest = max(frames, key=lambda f: (f['version'] - before['acceptedVersion']) & 0xffffffff)
        require(oldest['version'] != newest['version'] and covers(oldest['version'], newest['version'])
                and covers(newest['version'], replay_before['acceptedVersion']), 'Replay frames do not prove distinct older accepted versions')
        require({0, oldest['index'], newest['index']} <= {f['index'] for f in released.get('rawFrames', [])},
                'First/stale/newer original actor bytes missing from release receipt', PreconditionError)
        self.replay_checked('duplicate_replay', newest['index'])
        self.replay_checked('stale_version_replay', oldest['index'])
        replay_after = self.settled(peer, 'after_duplicate_stale')['Client']
        require(resource_signature(replay_after) == resource_signature(replay_before),
                'Duplicate/stale captured bytes changed scope, resources, damage, selection or scores')
        assert_no_rollback(replay_after, replay_before)
        self.save('pending_result', {'positiveConfirmations': list(confirmations.values()), 'requests': sorted(requests),
                                    'failures': failures, 'historicalAppliedVersion': held['appliedVersion'],
                                    'readiness': held['readiness'], 'oldestFrame': oldest, 'newestFrame': newest})
        if not retain_failure:
            require(not failures, '; '.join(failures))
        return {'positiveConfirmations': list(confirmations.values()), 'heldSeconds': observed[-1]['elapsed'],
                'confirmedEmptyDwellSeconds': observed[-1]['confirmedEmptyDwellSeconds'],
                'capturedFrames': hold['count'], 'replayIndex': oldest['index'], 'failures': failures}

    def stale_case(self, kind):
        self.fresh(spawn=1 if kind == 'epoch' else 0)
        capture = self.pending_case('flare', fresh=False, retain_failure=True)
        peer = self.owner_peer
        before = self.snap('Client', peer)
        if kind == 'epoch':
            for role in ROLES:
                self.call(role, 'hold', enabled=False)
            self.until('actual_runway_eligibility', lambda ss: all(
                player(ss[r], ss[r]['local'])['aircraft']['canRearm'] for r in ROLES), 45)
            for role in ROLES:
                self.call(role, 'hold', enabled=True)
            self.call('Client', 'open_rearm')
            self.wait_value('actual_rearm_open', lambda: self.call('Client', 'review_rearm'), lambda s: s['menuOpen'])
            self.call('Client', 'review_rearm', op='control', control='select_loadout')
            self.wait_value('actual_selector', lambda: self.call('Client', 'review_rearm'),
                            lambda s: s['selectorOpen'] and any(o['text'] == 'Clean' and o['enabled'] for o in s['options']))
            self.save('actual_clean_callback', self.call('Client', 'review_rearm', op='choose', name='Clean'))
            self.wait_value('selection_closed', lambda: self.call('Client', 'review_rearm'), lambda s: s['menuOpen'] and not s['selectorOpen'])
            self.call('Client', 'review_rearm', op='control', control='resume')
            self.observe('host_epoch_advanced', lambda: self.collect(peer), lambda ss: all(
                s['life'] == before['life'] and s['epoch'] == before['epoch'] + 1
                and s['canonical']['actor'] and s['canonical']['actor']['loadout'] == 'Clean' for s in ss.values()), 30)
        else:
            self.call('Host', 'hit', peer=peer, source=self.host_peer, amount=100000)
            self.until('actual_loss', lambda ss: ss['Client']['state'] == 'Respawning'
                       and all(not player(s, peer)['alive'] for s in ss.values()))
            self.request_ready_respawn('Client', 'real_cooldown_respawn')
            self.observe('host_issued_next_life', lambda: self.collect(peer), lambda ss: all(
                s['life'] == before['life'] + 1 and s['native']['present'] for s in ss.values()), 65)
        stable = self.settled(peer, 'before_stale_scope')['Client']
        self.replay_checked('stale_scope_replay', capture['replayIndex'])
        after = self.settled(peer, 'after_stale_scope')['Client']
        require(resource_signature(after) == resource_signature(stable), 'Old captured scope changed new native aircraft')
        assert_no_rollback(after, stable)
        self.save('stale_scope_result', {'scope': kind, 'before': identity(before), 'after': identity(after),
                                       'replayedOriginalBytes': True, 'retainedCausalFailures': capture['failures']})
        require(not capture['failures'], 'Stale replay completed; earlier causal failures retained: ' + '; '.join(capture['failures']))
        return {'scope': kind, 'before': identity(before), 'after': identity(after), 'replayedOriginalBytes': True}

    def owner_case(self):
        self.fresh()
        peer = self.owner_peer
        self.call('Host', 'radar', active=True, target=peer)
        self.settled(self.host_peer, 'remote_lock_settled')
        # Spend real resources so reconstruction cannot pass by refilling defaults.
        self.call('Client', 'gun_once')
        self.call('Client', 'countermeasure', kind='flare')
        self.settled(peer)
        self.queue_distinct(peer)
        owner = self.freeze(peer)
        host_before = self.save('host_owner_invariants_before', self.snap('Host', peer))
        radar_before = self.save('dependent_radar_before', self.snap('Client', self.host_peer))
        require(radar_before['native']['radar']['targetInstance'] == owner['native']['targetInstance'] != 0,
                'No real dependent lock to owner target', PreconditionError)
        fault = self.save('owner_replica_injection', self.call('Client', 'consistency_aircraft',
                         op='inject', peer=peer, component='replica', allowOwner=True))
        require(not fault['after']['native']['present'], 'Owner replica deletion did not occur', PreconditionError)
        dependencies = fault['injection']['dependentRadarsAfter']
        require(any(d['peer'] == self.host_peer and d['radar']['targetInstance'] == 0 for d in dependencies),
                'Atomic injection did not prove missing native radar target', PreconditionError)

        def restored(s):
            self.unchanged(s, owner)
            return s['native']['present'] and not native_errors(s, self.belt_rounds(owner), self.options.build == 'candidate')

        after = self.observe('same_life_owner_reconstructed', lambda: self.snap('Client', peer), restored, 20)
        n, old = after['native'], owner['native']
        require(n['instance'] != old['instance'] and n['targetInstance'] != old['targetInstance'], 'Owner native objects were not replaced')
        self.save('owner_pose_fuel_preservation', assert_pose_fuel(after, owner))
        require(n['selection'] == old['selection'], 'Owner rebuild changed native selected weapon/group queue order')
        radar_after = self.observe('dependent_radar_rebound', lambda: self.snap('Client', self.host_peer),
            lambda s: s['native']['radar']['targetInstance'] == n['targetInstance']
            and s['native']['radar']['targetActor'] == owner['actorId']
            and not native_errors(s, self.belt_rounds(s), self.options.build == 'candidate'), 15)
        self.unchanged(radar_after, radar_before)
        self.stability(after)
        host_after = self.save('host_owner_invariants_after', self.snap('Host', peer))
        require(authority_signature(host_after) == authority_signature(host_before), 'Owner rebuild changed host canonical state')
        return {'sameLife': after['life'], 'sameEpoch': after['epoch'], 'oldInstance': old['instance'],
                'newInstance': n['instance'], 'newTargetInstance': n['targetInstance'], 'queuedNext': ['AV8B', 'Clean']}

    def phase_run(self, name, action):
        self.checkpoint_logs('between_phases')
        self.phase = name
        row = {'name': name, 'status': 'RUNNING', 'startedUtc': time.strftime('%Y-%m-%dT%H:%M:%SZ', time.gmtime())}
        self.rows.append(row)
        self.flush()
        faults = None
        try:
            faults = {r: self.call(r, 'runtime_faults') for r in ROLES}
            row['result'] = action()
            row['status'] = 'PASS'
        except Exception as exc:
            row.update(status='PRECONDITION_FAILED' if isinstance(exc, PreconditionError) else 'FAIL',
                       errorType=type(exc).__name__, error=str(exc), traceback=traceback.format_exc())
            self.save('failure_before_cleanup', dict(row))
        finally:
            try:
                later = self.save('runtime_faults_after', {r: self.call(r, 'runtime_faults') for r in ROLES})
                if faults is not None:
                    added = {r: {k: v - faults[r].get(k, 0) for k, v in later[r].items()
                                 if v > faults[r].get(k, 0)} for r in ROLES}
                    row['runtimeFaultDelta'] = added
                    if any(added.values()) and row['status'] == 'PASS':
                        row.update(status='FAIL', error='New runtime faults: ' + signature(added))
                self.checkpoint_logs('action_and_observation')
            except Exception as exc:
                row['diagnosticCollectionError'] = str(exc)
                row['status'] = 'FAIL'
            try:
                self.clear_delivery()
                self.checkpoint_logs('delivery_cleanup')
            except Exception as exc:
                row['cleanupError'] = str(exc)
                row['status'] = 'FAIL'
            if name == 'unity_and_bepinex_logs' and any(self.log_findings.values()):
                row.update(status='FAIL', error='New Unity/BepInEx diagnostics; see runtime_log_diagnostics')
            row['finishedUtc'] = time.strftime('%Y-%m-%dT%H:%M:%SZ', time.gmtime())
            self.flush()
            print(name + ': ' + row['status'] + (' - ' + row['error'] if 'error' in row else ''), flush=True)
        return row['status'] == 'PASS'

    def checkpoint_logs(self, stage):
        """Record byte windows; delayed log writes are observed, not causally attributed."""
        for name, offset in self.log_cursors.items():
            path = Path(name)
            require(path.is_file() and path.stat().st_size >= offset, 'Runtime log disappeared/truncated: ' + name)
            with path.open('rb') as stream:
                stream.seek(offset)
                data = stream.read()
            # Leave an incomplete line for the next checkpoint so split writes
            # cannot hide an Exception/Warning token at a byte-window boundary.
            end = len(data) if stage == 'final_scan' else data.rfind(b'\n') + 1
            complete = data[:end]
            lines = complete.splitlines(keepends=True)
            cursor = offset
            window = {'path': name, 'phase': self.phase, 'stage': stage,
                      'startByte': offset, 'endByte': offset + end,
                      'observedUtc': time.strftime('%Y-%m-%dT%H:%M:%SZ', time.gmtime())}
            self.log_windows.append(window)
            decoded = [line.decode('utf-8-sig', errors='replace').rstrip('\r\n') for line in lines]
            for index, (raw, line) in enumerate(zip(lines, decoded)):
                category = diagnostic_category(line)
                if category:
                    self.log_findings.setdefault(name, []).append(dict(window, byteOffset=cursor,
                        text=line, category=category, disposition='FAIL_REQUIRES_REVIEW',
                        context=decoded[max(0, index - 12):index + 5]))
                cursor += len(raw)
            self.log_cursors[name] = offset + end
        self.save('runtime_log_windows', self.log_windows)
        # A common top-level key survives early fatal errors as well as phase failures.
        super().save('runtime_log_diagnostics', self.log_findings)

    def inspect_logs(self):
        self.checkpoint_logs('final_scan')
        self.save('runtime_log_findings', {name: [row['text'] for row in rows]
                                         for name, rows in self.log_findings.items()})
        require(not any(self.log_findings.values()), 'New Unity/BepInEx diagnostics; see runtime_log_diagnostics')


def arguments(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('directory')
    parser.add_argument('--build', required=True, choices=('baseline', 'candidate'))
    parser.add_argument('--expected-sha256')
    parser.add_argument('--normal-mods', action='store_true')
    parser.add_argument('--aircraft', default='AV8B')
    parser.add_argument('--loadout', default='Air Superiority')
    parser.add_argument('--weapon', help='Exact fresh native weapon name for release (default: first available)')
    parser.add_argument('--cases', nargs='+', choices=CASES + SEAM_CASES)
    parser.add_argument('--owner-repair-seam', action='store_true', help='Also delete/rebuild actual owner with dependent radar lock')
    parser.add_argument('--timeout', type=float, default=10)
    parser.add_argument('--pending-seconds', type=float, default=4)
    parser.add_argument('--output', default='native-consistency-aircraft.json')
    options = parser.parse_args(argv)
    if options.build == 'candidate' and not re.fullmatch('[0-9a-fA-F]{64}', options.expected_sha256 or ''):
        parser.error('candidate requires exact --expected-sha256 from parent build receipt')
    if not 6 <= options.timeout <= 20 or not 4 <= options.pending_seconds <= 8:
        parser.error('use --timeout 6..20 and --pending-seconds 4..8; capture bound is 30 seconds')
    if Path(options.output).name != options.output:
        parser.error('--output must be a filename inside the supplied run')
    if options.aircraft == 'F-16C 50' and not options.normal_mods:
        parser.error('F-16C 50 requires matching --normal-mods')
    if options.cases is None:
        options.cases = list(CASES + (SEAM_CASES if options.owner_repair_seam else ()))
    if any(c in SEAM_CASES for c in options.cases) and not options.owner_repair_seam:
        parser.error('destructive owner cases require explicit --owner-repair-seam')
    return options


def main(argv=None):
    options = arguments(argv)
    run = None
    try:
        run = AircraftRun(options)
        run.until('connected', lambda ss: all(len(s.get('players') or []) == 2 for s in ss.values()))
        run.verify_mods()
        catalog = {}
        for role in ROLES:
            names = run.save(role + '_aircraft_catalog', run.call(role, 'aircraft_catalog'))
            require(options.aircraft in names and 'AV8B' in names, 'Exact requested aircraft absent from native catalogue', PreconditionError)
            catalog[role] = {}
            for aircraft in dict.fromkeys(('AV8B', options.aircraft)):
                value = run.call(role, 'review_catalog', aircraft=aircraft)
                catalog[role][aircraft] = value
                loadouts = {l['name'] for l in value['loadouts']}
                require({'Clean', 'Air Superiority'} <= loadouts,
                        'Fresh native catalogue lacks required Clean/Air Superiority: ' + aircraft, PreconditionError)
                if aircraft == options.aircraft:
                    require(options.loadout in loadouts, 'Requested loadout absent', PreconditionError)
        run.save('fresh_review_catalogs', catalog)
        require(catalog['Host'] == catalog['Client'], 'Native aircraft/loadout catalogues differ', PreconditionError)
        for name in options.cases:
            if name == 'owner_replica_and_missing_radar_target':
                action = run.owner_case
            elif name.startswith('pending_'):
                action = lambda name=name: run.pending_case(name.removeprefix('pending_'))
            elif name.startswith('stale_'):
                action = lambda name=name: run.stale_case(name.removeprefix('stale_'))
            else:
                action = lambda name=name: run.fault_case(name)
            run.phase_run(name, action)
        run.phase_run('unity_and_bepinex_logs', run.inspect_logs)
        run.phase = 'final'
        passed = all(r['status'] == 'PASS' for r in run.rows)
        run.save('summary', {'passed': passed, 'build': options.build,
                 'counts': {s: sum(r['status'] == s for r in run.rows) for s in ('PASS', 'FAIL', 'PRECONDITION_FAILED')},
                 'restoration': 'Parent must execute Restore.ps1 in finally, including failed baseline runs',
                 'limits': 'Two native local peers; after-ACK application faults; no Internet/Steam/performance claim'})
        print(str(run.path), flush=True)
        return 0 if passed else 1
    except Exception as exc:
        if run is not None:
            run.save('fatal', {'type': type(exc).__name__, 'message': str(exc), 'traceback': traceback.format_exc()})
            try:
                run.clear_delivery()
            except Exception as cleanup:
                run.save('fatal_cleanup', str(cleanup))
        else:
            # ReviewRun may fail while checking receipts; preserve that failure
            # without overwriting an earlier successful/failed evidence report.
            root = Path(options.directory)
            if root.is_dir():
                path = root / ('aircraft-bootstrap-failure-' + str(time.time_ns()) + '.json')
                path.write_text(json.dumps({'type': type(exc).__name__, 'message': str(exc)}, indent=2), encoding='utf-8')
        traceback.print_exc()
        return 2


if __name__ == '__main__':
    sys.exit(main())
