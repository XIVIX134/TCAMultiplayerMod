"""Terminal campaign evidence using two already-running isolated native games.

Parent launch: Run.ps1 -Peers 2 -Campaign -HoldAircraft -ConsistencyWorld, with
matching empty managed profiles. Parent owns builds, launch and Restore.ps1.
This driver uses real campaign_hit / disconnect / reconnect / join_mission and
enabled native Sortie button callbacks. All campaign observations are passive.
No suppression, adapter calls, manufactured targets, or manual view receipts.

python -B native_consistency_terminal.py RUN --expected-sha256 EXACT_DLL_HASH
python -B native_consistency_terminal.py --self-test
"""

import argparse
import copy
import hashlib
import json
import math
import sys
import time
import traceback
import unittest
from pathlib import Path
from unittest import mock

from review_r3_support import ReviewRun, ROLES, player
from review_r3_campaign_scenario import stock_spawn_provenance
from native_consistency_aircraft import diagnostic_category


class SetupFailure(AssertionError):
    """Required native setup was not established; no repaired-outcome claim."""


class NativeFailure(AssertionError):
    """An established native scenario violated its asserted outcome."""


def require(condition, message, error=NativeFailure):
    if not condition:
        raise error(message)


def record_key(actor):
    r = actor['record']
    return (r['id'], r['version'], r['payloadHash'])


def actor_for(snapshot, entity):
    rows = [a for a in snapshot['actors'] if a['entity'] == entity]
    require(len(rows) <= 1, 'Repeated campaign entity in snapshot: ' + str(entity))
    return rows[0] if rows else None


def verified(actor):
    if not actor:
        return False
    r = actor['record']
    a = r['application']
    return (a['available'] is True and a['pending'] is False and a['deferred'] is False
            and a['verifiedVersion'] == r['version'] and r['version'] > 0
            and r['viewPresent'] is True and r['viewRecordId'] == r['id']
            and r['viewRecordVersion'] == r['version'] and r['appliedVersion'] == r['version']
            and a['failureSince'] == -1)


def absent(body):
    # A cleared registry pointer alone does not stand in for the retained allocation.
    return isinstance(body, dict) and body['unityNull'] is True and body['instance'] == 0


def terminal_errors(actor):
    """Independent raw readback; never call the production terminal matcher."""
    if actor is None:
        return ['retained canonical actor missing']
    c, t, s = actor['canonical'], actor['terminal'], actor['state']
    errors = []
    if c['alive'] is not False or (actor['record']['kind'] == 'Vehicle' and c['destroyed'] is not True):
        errors.append('canonical actor is not destroyed terminal state')
    if not t['available'] or not t['present'] or not s['tombstoned']:
        return errors + ['accepted terminal cleanup receipt/tombstone missing']
    p = t['packet']
    if p is None or p['entity'] != actor['entity'] or any(
            p[k] != c[k] for k in ('sequence', 'type', 'data', 'faction', 'coalition', 'alive', 'destroyed')):
        errors.append('terminal receipt differs from accepted packet')
    kind = actor['record']['kind']
    if kind == 'CampaignAircraft':
        bodies = [t[k] for k in ('aircraft', 'stateAircraft', 'spawnerAircraft')] + t['reverseOwnedAircraft']
        if not all(absent(b) for b in bodies) or actor['native']['instance'] != 0:
            errors.append('terminal aircraft allocation remains alive')
        if any(r['rootUnityNull'] is not True for r in actor['observedRoots']):
            errors.append('observed original aircraft root still exists')
    elif kind == 'Vehicle':
        if t['vehicleDiscoveryPending'] is not False:
            errors.append('terminal vehicle discovery incomplete')
        body = t['vehicle']
        if absent(body):
            if not all(absent(t[k]) for k in ('stateVehicle', 'boundVehicle')) or actor['native']['instance'] != 0:
                errors.append('current vehicle survives retained allocation cleanup')
            if any(r['rootUnityNull'] is not True for r in actor['observedRoots']):
                errors.append('observed original vehicle root still exists after component removal')
        else:
            target, damage = body['target'], body['primaryDamage']
            if any(r['rootUnityNull'] is not True and r['rootId'] != body['root'] for r in actor['observedRoots']):
                errors.append('a different observed original vehicle root survived beside the validated wreck')
            if (t['ownsVehicle'] is not True or s['ended'] is not True or t['stateDestroyed'] is not True
                    or body['enabled'] is not False or not target or target['destroyed'] is not True
                    or target['owner'] != body['instance'] or not damage or damage['destroyed'] is not True
                    or damage['owner'] != body['instance']):
                errors.append('retained vehicle is not an owned noncombat wreck')
            if actor['native']['instance'] != body['instance'] or any(t[k]['instance'] != body['instance'] for k in ('stateVehicle', 'boundVehicle')):
                errors.append('terminal vehicle binding changed')
            if body['puppets'] is None or any(p['enabled'] or p['vehicle'] != body['instance'] for p in body['puppets']):
                errors.append('terminal puppet is enabled or bound to another vehicle')
            if body['navigation'] is None or any(n['enabled'] is not False for n in body['navigation']):
                errors.append('terminal native navigation is enabled or unreadable')
    else:
        errors.append('unexpected campaign record kind')
    return errors


def terminal_ok(actor):
    return not terminal_errors(actor) and verified(actor)


def damage_key(row):
    """Freeze canonical damage only; native application receipts keep advancing."""
    r = row['record']
    return (r['id'], r['version'], r['owner'], r['life'], r['kind'], r['payloadHash'], row['actor'],
            tuple(sorted((p['key'], p['hp'], p['destroyed'], p['detached']) for p in row['parts'])))


def damage_errors(actor, pin, expected=None, *, host=False, terminal=True):
    """Independent Damage content/receipt checks, separate from legacy actor helpers.

    A returning destroyed client actor legitimately has no native damage body.
    Its content, current Damage application and terminal cleanup are all checked;
    only the host's retained managed primary is the authoritative HP readback.
    """
    if not actor:
        return ['damage actor missing']
    errors, r = [], actor['record']
    if (r['id'], r['life'], r['owner']) != (pin['actorId'], pin['life'], pin['owner']):
        errors.append('damage actor identity/life/owner changed')
    rows = actor.get('damage')
    if not isinstance(rows, list) or len(rows) != 1:
        return errors + ['expected exactly one current canonical Damage record']
    row, binding = rows[0], actor.get('damageBinding') or {}
    dr, parts = row['record'], row.get('parts')
    if (dr['id'], dr['kind'], dr['life'], dr['owner'], row.get('actor')) != (
            pin['damageId'], 'Damage', pin['life'], pin['owner'], pin['actorId']):
        errors.append('Damage id/kind/life/owner/decoded actor mismatch')
    if type(dr['version']) is not int or dr['version'] <= 0 or (terminal and dr['version'] <= pin['beforeVersion']):
        errors.append('terminal Damage did not advance original version')
    if not isinstance(parts, list) or not parts or any(
            not isinstance(p.get('key'), str) or not p['key'] or type(p.get('hp')) is not int
            or type(p.get('destroyed')) is not bool or type(p.get('detached')) is not bool for p in parts):
        return errors + ['Damage part readbacks missing/invalid']
    if len({p['key'] for p in parts}) != len(parts):
        errors.append('duplicate Damage part keys')
    primary = [p for p in parts if p['key'] == pin['primaryKey']]
    if len(primary) != 1:
        errors.append('pinned primary absent/duplicated in Damage')
    elif primary[0]['destroyed'] is not terminal or primary[0]['detached'] is not False:
        errors.append('primary Damage destruction/detachment differs from expected state')
    if host:
        hp = binding.get('primaryManagedHp')
        if (binding.get('identity'), binding.get('primaryKey')) != (pin['bindingIdentity'], pin['primaryKey']):
            errors.append('host primary binding changed or unreadable')
        if type(hp) is not int or binding.get('primaryManagedDestroyed') is not terminal:
            errors.append('host managed native primary state unreadable/not destroyed as expected')
        if len(primary) == 1 and primary[0]['hp'] != hp:
            errors.append('canonical primary HP differs from actual host managed native HP')
    elif not verified(row):
        errors.append('client current Damage application unverified')
    if expected is not None and row.get('actor') is not None and damage_key(row) != expected:
        errors.append('retained Damage id/version/life/owner/actor/bytes/parts changed')
    return errors


def pin_primary_damage(host, client):
    binding, rows = host.get('damageBinding') or {}, host.get('damage') or []
    primary_key = binding.get('primaryKey')
    require(isinstance(primary_key, str) and primary_key and binding.get('identity')
            and type(binding.get('primaryManagedHp')) is int
            and binding['primaryManagedHp'] == host['native']['hp'] > 0
            and binding.get('primaryManagedDestroyed') is False and len(rows) == 1,
            'Living host primary identity/native HP unavailable; updated passive probe required', SetupFailure)
    pin = {'actorId': host['record']['id'], 'life': host['record']['life'], 'owner': host['record']['owner'],
           'damageId': rows[0]['record']['id'], 'beforeVersion': rows[0]['record']['version'],
           'primaryKey': primary_key, 'beforeHp': binding['primaryManagedHp'], 'bindingIdentity': binding['identity']}
    errors = damage_errors(host, pin, host=True, terminal=False)
    if not errors:
        errors += damage_errors(client, pin, damage_key(rows[0]), terminal=False)
    require(not errors, 'Living primary Damage control invalid: ' + repr(errors), SetupFailure)
    client_binding = client.get('damageBinding') or {}
    require(client_binding.get('primaryKey') == primary_key
            and client_binding.get('primaryManagedHp') == binding['primaryManagedHp']
            and client_binding.get('primaryManagedDestroyed') is False,
            'Living client primary binding/native HP differs from actual host primary', SetupFailure)
    return pin


def joined_player_errors(states, lives):
    """InGame alone is not all-peer admission; callers must wait within a bound."""
    errors = []
    for role in ROLES:
        rows = states[role].get('players') or []
        if len(rows) != len(lives) or {p['peer'] for p in rows} != set(lives):
            errors.append(role + ' roster identities differ')
        for peer, life in lives.items():
            matches = [p for p in rows if p['peer'] == peer]
            if len(matches) != 1:
                errors.append(role + ' missing/duplicate peer ' + str(peer))
                continue
            p = matches[0]
            aircraft = p.get('aircraft') or {}
            bad = [k for k in ('alive', 'connected', 'loaded') if p.get(k) is not True]
            if p.get('joining') is not False:
                bad.append('joining')
            if p.get('life') != life:
                bad.append('life')
            if type(aircraft.get('instance')) is not int or aircraft['instance'] == 0:
                bad.append('native aircraft')
            if bad:
                errors.append(role + ' peer ' + str(peer) + ': ' + ', '.join(bad))
    return errors


def score_key(scores):
    return (tuple(sorted((p['peer'], p['kills'], p['deaths'], p['assists']) for p in scores['players'])),
            tuple(scores['teams']))


def native_elapsed(initial, current):
    times = [current[r]['unscaledTime'] - initial[r]['unscaledTime'] for r in ROLES]
    require(all(math.isfinite(t) and t >= 0 for t in times), 'Native unscaled clock reset or unreadable')
    return dict(zip(ROLES, times))


def baseline_terminal_errors(snapshot, keys):
    ready = snapshot['readiness']
    errors = []
    if ready['baselinePresent'] is not True:
        return ['actual join baseline absent']
    if (ready['session'], ready['match']) != (snapshot['session'], snapshot['match']) or ready['hasClock'] is not True:
        errors.append('join baseline scope/host clock is not current')
    for entity, key in keys.items():
        items = [i for i in ready['items'] or [] if i['id'] == key[0]]
        if len(items) != 1 or items[0]['version'] != key[1] or items[0]['retired'] is not False:
            errors.append('retained terminal record absent/changed/retired in actual baseline: ' + str(entity))
        actor = actor_for(snapshot, entity)
        if not actor or record_key(actor) != key or not terminal_ok(actor):
            errors.append('baseline terminal actor not currently native-verified: ' + str(entity))
    return errors


def baseline_inventory_errors(snapshot):
    """Baseline-version coverage; newer moving records can arrive after Ready."""
    ready = snapshot['readiness']
    if not ready['baselinePresent'] or not ready['hasClock'] or (ready['session'], ready['match']) != (snapshot['session'], snapshot['match']):
        return ['join scope/inventory/clock unavailable']
    items = {i['id']: i for i in ready['items']}
    if len(items) != len(ready['items']):
        return ['duplicate inventory IDs']
    errors = []
    for item in items.values():
        if item['retired']:
            continue
        current = item['recordVersion']
        if not item['recordPresent'] or not current or ((item['version'] - current) & 0xffffffff) in range(1, 0x80000000):
            errors.append({'id': item['id'], 'reason': 'missing/older canonical record'})
            continue
        if (item['session'], item['match']) != (snapshot['session'], snapshot['match']):
            errors.append({'id': item['id'], 'reason': 'canonical scope mismatch'})
        actor = items.get(item['damageActor']) if item['kind'] == 'Damage' else item
        if actor and actor['kind'] == 'Aircraft' and actor['owner'] == snapshot['localPeer']:
            continue  # Production restores this exact reserved owner after entry.
        verified_version = item['verifiedVersion']
        if (not item['viewPresent'] or item['viewRecordId'] != item['id'] or item['viewRecordVersion'] != current
                or not item['appliedVersion'] or ((item['version'] - item['appliedVersion']) & 0xffffffff) in range(1, 0x80000000)
                or item['pending'] is not False or item['deferred'] is not False or not verified_version
                or ((item['version'] - verified_version) & 0xffffffff) in range(1, 0x80000000)):
            errors.append({'id': item['id'], 'reason': 'required baseline native application not verified'})
    return errors


def baseline_damage_errors(snapshot, pins, damage_keys):
    errors = []
    ready = snapshot['readiness']
    if pins and (ready['baselinePresent'] is not True or ready['hasClock'] is not True
            or (ready['session'], ready['match']) != (snapshot['session'], snapshot['match'])):
        errors.append('Damage baseline scope/inventory/clock unavailable')
    for entity, pin in pins.items():
        key = damage_keys[entity]
        rows = [i for i in snapshot['readiness']['items'] or [] if i['id'] == pin['damageId']]
        if len(rows) != 1 or any(rows[0].get(k) != v for k, v in {
                'version': key[1], 'recordVersion': key[1], 'retired': False, 'recordPresent': True,
                'kind': 'Damage', 'owner': pin['owner'], 'life': pin['life'], 'damageActor': pin['actorId'],
                'session': snapshot['session'], 'match': snapshot['match']}.items()):
            errors.append('retained Damage absent/changed in actual baseline: ' + str(entity))
        errors += damage_errors(actor_for(snapshot, entity), pin, key)
    return errors


def observe_terminal_baseline(snapshot, keys, seen_verified, previous_baseline, damage_pins=None, damage_keys=None,
                              seen_damage_verified=None):
    ready = snapshot['readiness']
    baseline = ((ready['baselineIdentity'], ready['sequence'], ready['session'], ready['match'])
                if ready['baselinePresent'] else None)
    if baseline != previous_baseline:
        seen_verified.clear()  # Baseline acceptance intentionally invalidates views.
        if seen_damage_verified is not None:
            seen_damage_verified.clear()
    if baseline is not None:
        for entity, key in keys.items():
            actor = actor_for(snapshot, entity)
            if actor and record_key(actor) == key and terminal_ok(actor):
                seen_verified.add(entity)
            elif entity in seen_verified:
                raise NativeFailure('Returning terminal became living/missing/unverified after baseline readback')
            if damage_pins is not None:
                require(seen_damage_verified is not None, 'Independent Damage verification latch missing')
                if not damage_errors(actor, damage_pins[entity], damage_keys[entity]):
                    seen_damage_verified.add(entity)
                elif entity in seen_damage_verified:
                    raise NativeFailure('Returning Damage changed/disappeared/became unverified after baseline readback')
    return baseline


class TerminalRun(ReviewRun):
    def __init__(self, options):
        self.options, self.phase = options, 'setup'
        self.keys, self.targets, self.log_marks = {}, [], {}
        self.damage_pins, self.damage_keys = {}, {}
        self.damage_required = False  # Enabled by hit_targets; inherited component controls do not claim this coverage.
        self.scope, self.lives, self.score_baseline = None, {}, None
        self.outcomes, self.samples = [], []
        self.root = Path(options.directory).resolve(strict=True)
        filename = 'native-consistency-terminal-' + str(time.time_ns()) + '.json'
        self.path, self.evidence = self.root / filename, {}
        try:
            super().__init__(self.root, filename)
            require(self.evidence['build']['Hash'].lower() == options.expected_sha256.lower(),
                    'Build receipt differs from --expected-sha256', SetupFailure)
            self.evidence['boundary'] = {
                'nativeExecution': True, 'physicalProjectileTest': False, 'stimulus': 'host ApplyDebugDamage via campaign_hit',
                'statusCallsPassive': True, 'packetSuppression': False, 'restorationOwnedByParent': True,
                'noClaim': ['Internet/Steam', 'performance', 'unobserved frames', 'natural-aircraft content outside observed interval']}
            self.save('driver', {'path': str(Path(__file__).resolve()), 'sha256': hashlib.sha256(Path(__file__).read_bytes()).hexdigest(),
                                 'options': vars(options), 'command': sys.argv})
            provenance = {}
            for receipt in self.receipts:
                role, directory = receipt['Role'], Path(receipt['Directory'])
                files = {'probe': (directory / 'BepInEx/plugins/TCAMP.RuntimeProbe.dll', receipt['ProbeSha256']),
                         'isolation': (directory / 'BepInEx/patchers/TCAMP.TestIsolation.dll', receipt['IsolationSha256']),
                         'game': (directory / 'Arena_Data/Managed/Assembly-CSharp.dll',
                                  '5DA3CCAAF1E10502EED0812A20BBE255B2C8B2566672D79193661441A80D9D8B')}
                provenance[role] = {}
                for name, (path, expected) in files.items():
                    actual = hashlib.sha256(path.read_bytes()).hexdigest()
                    provenance[role][name] = {'path': str(path), 'sha256': actual}
                    require(actual == expected.lower(), 'Installed ' + role + ' ' + name + ' hash differs', SetupFailure)
                for path in (self.root / role / 'unity.log', directory / 'BepInEx/LogOutput.log'):
                    require(path.is_file(), 'Native log unavailable: ' + str(path), SetupFailure)
                    raw = path.read_bytes()
                    self.log_marks[str(path)] = {'byte': len(raw), 'prefixSha256': hashlib.sha256(raw).hexdigest()}
            self.save('runtime_provenance', provenance)
            self.save('runtime_log_start', self.log_marks)
        except Exception as exc:
            self.save('failure', {'classification': 'SETUP_FAILURE', 'phase': self.phase,
                                  'type': type(exc).__name__, 'message': str(exc)})
            raise

    def call(self, role, action, **args):
        # Every raw response remains in probe.py's unique immutable receipt file.
        return super().call(role, action, **args)

    def campaign(self, role):
        selected = {'entity': self.targets[0]['entity']} if self.targets else {}
        if len(self.targets) > 1:
            selected['otherEntity'] = self.targets[1]['entity']
        value = self.call(role, 'consistency_world', domain='campaign', op='observe', **selected)
        require(value.get('terminalSchema') == 1 and isinstance(value.get('readiness'), dict),
                'Missing passive terminal/readiness schema 1; rebuild probe', SetupFailure)
        require(value.get('suppressedTypes') == [], 'Pre-existing packet suppression invalidates this control', SetupFailure)
        return value

    def sample(self, stage, client_campaign=True):
        ss = self.states()
        campaigns = {'Host': self.campaign('Host')}
        if client_campaign and ss['Client'].get('state') in ('Loading', 'CatchingUp', 'Spawning', 'InGame') \
                and ss['Client'].get('match') == ss['Host'].get('match'):
            campaigns['Client'] = self.campaign('Client')
        sample = {'stage': stage, 'wall': time.monotonic(), 'states': {r: {
            k: s.get(k) for k in ('state', 'local', 'session', 'match', 'mission', 'joinProgress',
                                'canReconnect', 'scenes', 'players', 'heldForStateTest', 'frame', 'realtime')}
            for r, s in ss.items()}, 'campaigns': campaigns}
        self.samples.append(sample)
        self.save('samples', self.samples)
        return sample

    def wait(self, stage, fetch, predicate, seconds, error=NativeFailure):
        deadline, last = time.monotonic() + seconds, None
        while time.monotonic() < deadline:
            last = fetch()
            if predicate(last):
                return self.save(stage, last)
            time.sleep(.25)
        self.save('failed_' + stage, last)
        raise error(stage + ' did not satisfy actual conditions within ' + str(seconds) + ' wall seconds')

    def sortie(self, role):
        buttons = self.call(role, 'buttons')
        matches = [b for b in buttons if '/SortieButton[' in b['path'] and b['enabled']]
        require(len(matches) == 1, 'No unique enabled native Sortie button for ' + role, SetupFailure)
        self.save(self.phase + '_' + role + '_sortie_button', matches[0])
        self.save(self.phase + '_' + role + '_sortie_click', self.call(role, 'click', target=matches[0]['id']))

    def bootstrap(self):
        self.wait('connected', self.states, lambda ss: all(
            s.get('state') in ('HostingLobby', 'ClientLobby', 'Loading', 'Spawning', 'InGame')
            and len(s.get('players') or []) == 2 for s in ss.values()), 90, SetupFailure)
        self.verify_mods()
        states = self.states()
        self.mission_name = states['Host'].get('mission')
        provenance = stock_spawn_provenance(self, self.mission_name)
        require(provenance.get('selection', {}).get('ArenaMissionName') == 'T04'
                and all(s.get('mission') == self.mission_name and s.get('heldForStateTest') is True for s in states.values()),
                'Requires actual T04 with -HoldAircraft on both peers', SetupFailure)
        if all(states[r]['state'] in ('HostingLobby', 'ClientLobby') for r in ROLES):
            for role in ROLES:
                self.call(role, 'ready')
            self.wait('ready_roster', self.states, lambda ss: all(p['ready'] for p in ss['Host']['players']), 30, SetupFailure)
            self.save('host_start', self.call('Host', 'start'))
        for role in ROLES:
            self.wait(role + '_briefing_or_flight', lambda: self.call(role, 'status'),
                      lambda s: s.get('state') in ('Spawning', 'InGame'), 90, SetupFailure)
            if self.call(role, 'status')['state'] != 'InGame':
                self.wait(role + '_sortie_enabled', lambda: self.call(role, 'buttons'),
                          lambda bs: any('/SortieButton[' in b['path'] and b['enabled'] for b in bs), 30, SetupFailure)
                self.sortie(role)
        states = self.wait('initial_flight', self.states, lambda ss: all(s.get('state') == 'InGame'
            and len(s.get('players') or []) == 2 and all(p['alive'] and p['aircraft'] for p in s['players'])
            for s in ss.values()), 90, SetupFailure)
        self.scope = (states['Host']['session'], states['Host']['match'])
        self.host_peer, self.client_peer = states['Host']['local'], states['Client']['local']
        self.lives = {p['peer']: p['life'] for p in states['Host']['players']}
        self.host_aircraft_instance = player(states['Host'], self.host_peer)['aircraft']['instance']
        self.host_aircraft_instances = {p['peer']: p['aircraft']['instance'] for p in states['Host']['players']}
        require(all(self.lives.values()), 'Initial host-issued lives missing', SetupFailure)
        self.save('initial_scope_lives', {'scope': self.scope, 'lives': self.lives})
        self.save('faults_before', {r: self.call(r, 'runtime_faults') for r in ROLES})
        self.sample('passive_schema_available')

    def continuity(self, sample, admitted=True):
        ss, cs = sample['states'], sample['campaigns']
        host = ss['Host']
        require((host['session'], host['match']) == self.scope and host['mission'] == self.mission_name
                and host['state'] == 'InGame', 'Host changed mission/session or left flight')
        for peer, life in self.lives.items():
            p = player(host, peer)
            require(p['life'] == life and p['alive'] and p['aircraft'], 'Reserved host life/aircraft changed: ' + str(peer))
            require(p['aircraft']['instance'] == self.host_aircraft_instances[peer],
                    'Reserved host native aircraft allocation changed: ' + str(peer))
        require(player(host, self.host_peer)['aircraft']['instance'] == self.host_aircraft_instance,
                'Host native aircraft allocation changed during terminal control/return')
        require(cs['Host']['runtime']['completed'] is False, 'Native mission completed during bounded control')
        for role, camp in cs.items():
            require((camp['session'], camp['match']) == self.scope, 'Campaign scope changed')
            if self.score_baseline is not None and (role == 'Host' or admitted):
                require(score_key(camp['scores']) == self.score_baseline, 'Personal/team scores changed during ' + self.phase)
        if admitted:
            require('Client' in cs and ss['Client']['state'] == 'InGame'
                    and (ss['Client']['session'], ss['Client']['match']) == self.scope,
                    'Healthy client left its admitted mission')
            require(ss['Client']['local'] == self.client_peer, 'Client logical identity changed')
            errors = joined_player_errors(ss, self.lives)
            require(not errors, 'Admitted player/life/native aircraft changed: ' + repr(errors))

    def select_targets(self):
        self.phase = 'target_setup'
        deadline, vehicle, aircraft = time.monotonic() + self.options.target_wait_seconds, None, None
        aircraft_deadline = None
        census, natural_aircraft_seen = [], False
        while time.monotonic() < deadline:
            sample = self.sample('natural_target_discovery')
            self.continuity(sample)
            host, client = sample['campaigns']['Host'], sample['campaigns']['Client']
            # Read the actual host world binding. The legacy review candidate API
            # resolves aircraft through the client spawner and misses host AI.
            candidates = [{'entity': a['entity'], 'name': a['canonical']['data'],
                           'invincible': a['native']['invincible'], 'multiplier': a['native']['damageMultiplier'],
                           'hp': a['native']['hp']} for a in host['actors'] if a['canonical']['alive']
                          and a['native']['instance'] and a['native']['primaryDestroyed'] is False]
            natural_aircraft_seen = natural_aircraft_seen or any(a['record']['kind'] == 'CampaignAircraft'
                and a['canonical']['alive'] and a['native']['instance'] for a in host['actors'])
            rows = []
            for candidate in candidates:
                actor = actor_for(host, candidate['entity'])
                replica = actor_for(client, candidate['entity'])
                if not actor:
                    continue
                rows.append({'candidate': candidate, 'kind': actor['record']['kind'],
                             'clientPresent': bool(replica), 'clientVerified': bool(replica and verified(replica))})
                if (candidate['invincible'] is not False or candidate['multiplier'] is None or candidate['multiplier'] <= 0
                        or candidate['hp'] is None or candidate['hp'] <= 0
                        or not actor['canonical']['alive'] or not replica or not replica['canonical']['alive']
                        or not replica['native']['instance'] or not verified(replica)):
                    continue
                choice = {'entity': candidate['entity'], 'kind': actor['record']['kind'], 'candidate': candidate,
                          'host': actor, 'client': replica}
                if choice['kind'] == 'Vehicle' and (vehicle is None or candidate['name'] == 'M113'):
                    vehicle = choice
                if choice['kind'] == 'CampaignAircraft' and aircraft is None:
                    aircraft = choice
            census.append({'wall': sample['wall'], 'unscaledTime': host['unscaledTime'],
                           'simulationTime': host['simulationTime'], 'actors': rows})
            self.save('natural_target_census', census)
            if vehicle and aircraft_deadline is None:
                aircraft_deadline = min(deadline, time.monotonic() + self.options.aircraft_wait_seconds)
            if vehicle and (aircraft or time.monotonic() >= aircraft_deadline):
                break
            time.sleep(.5)
        require(vehicle is not None, 'No real living native vehicle with verified client replica in discovery window', SetupFailure)
        require(aircraft is not None or not natural_aircraft_seen,
                'Natural host campaign aircraft exists but no damageable, verified client control was established; aircraft coverage is not an absence skip', SetupFailure)
        self.targets = [vehicle] + ([aircraft] if aircraft else [])
        self.save('selected_natural_targets', self.targets)
        self.save('aircraft_coverage', {'status': 'SELECTED' if aircraft else 'UNSUPPORTED',
            'reason': 'Natural campaign aircraft observed' if aircraft else
                      'No damageable living CampaignAircraft with a verified native client replica during bounded natural census',
            'forcedSceneContent': False, 'wallSeconds': census[-1]['wall'] - census[0]['wall'],
            'nativeSimulationSeconds': census[-1]['simulationTime'] - census[0]['simulationTime']})

    def hit_targets(self):
        self.phase = 'native_terminal_hit'
        self.damage_required = True
        for target in self.targets:
            entity = target['entity']
            before = self.sample('before_hit_' + str(entity))
            self.continuity(before)
            old = actor_for(before['campaigns']['Host'], entity)
            replica = actor_for(before['campaigns']['Client'], entity)
            require(old and old['canonical']['alive'] and old['native']['instance']
                    and replica and replica['canonical']['alive'] and replica['native']['instance'] and verified(replica),
                    'Selected native target ceased to be living/bound before hit', SetupFailure)
            pin = self.damage_pins[entity] = pin_primary_damage(old, replica)
            self.save('pinned_primary_damage', self.damage_pins)
            receipt = self.call('Host', 'campaign_hit', entity=entity, amount=10000)
            self.save('native_host_hit_' + str(entity), receipt)

            def terminal(sample):
                self.continuity(sample)
                for role, camp in sample['campaigns'].items():
                    self.assert_terminals(camp, role)  # Earlier targets cannot regress while the next settles.
                h = actor_for(sample['campaigns']['Host'], entity)
                c = actor_for(sample['campaigns']['Client'], entity)
                host_dead = h and h['canonical']['alive'] is False \
                    and (h['record']['kind'] == 'CampaignAircraft' or h['canonical']['destroyed'] is True) \
                    and (h['native']['instance'] == 0 or (h['native']['target'] and h['native']['target']['destroyed']))
                errors = damage_errors(h, pin, host=True)
                if not errors:
                    errors += damage_errors(c, pin, damage_key(h['damage'][0]))
                self.save('terminal_damage_progress_' + str(entity), {'errors': errors})
                return host_dead and c and record_key(h) == record_key(c) and terminal_ok(c) and not errors

            after = self.wait('terminal_verified_' + str(entity), lambda: self.sample('terminal_settling_' + str(entity)),
                              terminal, 30)
            self.keys[entity] = record_key(actor_for(after['campaigns']['Client'], entity))
            self.damage_keys[entity] = damage_key(actor_for(after['campaigns']['Host'], entity)['damage'][0])
            self.save('retained_damage_keys', self.damage_keys)
            require(self.keys[entity][0] == old['record']['id'] and self.keys[entity][1] > old['record']['version'],
                    'Native destruction did not update the original canonical object')
        self.wait('score_convergence_after_hits', lambda: {r: self.call(r, 'consistency_world', domain='scores', op='status') for r in ROLES},
                  lambda pair: all(v['canonical'] and score_key(v['actual']) == score_key(v['canonical'])
                                   == score_key(pair['Host']['actual']) for v in pair.values()), 20)
        sample = self.sample('terminal_control_baseline')
        self.score_baseline = score_key(sample['campaigns']['Host']['scores'])
        for role, camp in sample['campaigns'].items():
            self.assert_terminals(camp, role)
        self.save('retained_terminal_keys', self.keys)
        self.save('retained_score_totals', self.score_baseline)

    def assert_terminals(self, camp, role):
        for entity, key in self.keys.items():
            actor = actor_for(camp, entity)
            require(actor is not None and record_key(actor) == key,
                    role + ' terminal record identity/version/bytes changed or disappeared: ' + str(entity))
            require(actor['canonical']['alive'] is False
                    and (actor['record']['kind'] == 'CampaignAircraft' or actor['canonical']['destroyed'] is True),
                    role + ' terminal record became living')
            if role == 'Client':
                require(terminal_ok(actor), 'Client terminal native/readback verification failed: ' + repr(terminal_errors(actor)))
            # Other scenario drivers reuse terminal cleanup without invoking our
            # before-hit primary pinning. They make no retained-Damage claim.
            if self.damage_required or self.damage_pins:
                require(entity in self.damage_pins and entity in self.damage_keys, 'Missing pinned terminal Damage expectation')
                errors = damage_errors(actor, self.damage_pins[entity], self.damage_keys[entity], host=role == 'Host')
                require(not errors, role + ' retained terminal Damage failed: ' + repr(errors))

    def dwell(self, stage, require_baseline=False):
        self.phase = stage
        if self.damage_required:
            require(self.keys and set(self.keys) == set(self.damage_pins) == set(self.damage_keys),
                    'Required terminal Damage inventory missing/partial')
        start = self.sample(stage + '_start')
        self.continuity(start)
        for role, camp in start['campaigns'].items():
            self.assert_terminals(camp, role)
        initial = start['campaigns']
        checks = {e: actor_for(initial['Client'], e)['record']['application']['checks'] for e in self.keys}
        damage_checks = {e: actor_for(initial['Client'], e)['damage'][0]['record']['application'] for e in self.damage_keys}
        roots = {e: {(v['componentId'], v['rootId']) for v in actor_for(initial['Client'], e)['observedRoots']}
                 for e in self.keys}
        until = time.monotonic() + self.options.control_wall_timeout
        last, elapsed = start, {r: 0 for r in ROLES}
        while time.monotonic() < until:
            last = self.sample(stage + '_control')
            self.continuity(last)
            for role, camp in last['campaigns'].items():
                self.assert_terminals(camp, role)
            for entity in self.keys:
                observed = {(v['componentId'], v['rootId']) for v in actor_for(last['campaigns']['Client'], entity)['observedRoots']}
                require(observed <= roots[entity], 'A new native allocation appeared for an already verified terminal entity')
            if require_baseline:
                require(not baseline_terminal_errors(last['campaigns']['Client'], self.keys)
                        and not baseline_damage_errors(last['campaigns']['Client'], self.damage_pins, self.damage_keys),
                        'Returning baseline terminal state lost verification')
            elapsed = native_elapsed(initial, last['campaigns'])
            advanced = all(actor_for(last['campaigns']['Client'], e)['record']['application']['checks'] >= n + 2
                           and actor_for(last['campaigns']['Client'], e)['record']['application']['verifiedAt']
                           > actor_for(initial['Client'], e)['record']['application']['verifiedAt'] for e, n in checks.items())
            advanced = advanced and all(
                actor_for(last['campaigns']['Client'], e)['damage'][0]['record']['application']['checks'] >= a['checks'] + 2
                and actor_for(last['campaigns']['Client'], e)['damage'][0]['record']['application']['verifiedAt'] > a['verifiedAt']
                for e, a in damage_checks.items())
            if min(elapsed.values()) >= self.options.control_seconds and advanced:
                break
            time.sleep(.5)
        else:
            raise NativeFailure('Healthy control did not accumulate required native unscaled seconds and real periodic audits')
        self.save(stage + '_receipt', {'status': 'PASS', 'unscaledSeconds': elapsed,
            'requiredUnscaledSeconds': self.options.control_seconds, 'minimumChecksPerTarget': 2,
            'keys': self.keys, 'damageKeys': self.damage_keys, 'damageVerified': bool(self.damage_keys),
            'hostLives': self.lives, 'scoreTotals': self.score_baseline,
            'wallSeconds': last['wall'] - start['wall']})
        self.outcomes.append({'stage': stage, 'status': 'PASS', 'unscaledSeconds': elapsed})

    def reconnect(self):
        self.phase = 'same_session_reconnect'
        before = self.sample('before_actual_disconnect')
        self.continuity(before)
        for role, camp in before['campaigns'].items():
            self.assert_terminals(camp, role)
        original_baseline = before['campaigns']['Client']['readiness']
        self.save('actual_disconnect', self.call('Client', 'disconnect'))

        def disconnected(sample):
            self.continuity(sample, admitted=False)
            self.assert_terminals(sample['campaigns']['Host'], 'Host')
            return (not player(sample['states']['Host'], self.client_peer)['connected']
                    and sample['states']['Client']['canReconnect'] is True
                    and sample['states']['Client']['state'] not in ('InGame', 'Spawning', 'Loading', 'CatchingUp')
                    and not any(s in ('G2Arena', 'ArenaGame') or 'FlightGame' in s for s in sample['states']['Client']['scenes']))

        self.wait('actual_disconnected_and_native_scene_clean', lambda: self.sample('disconnect_cleanup', False), disconnected, 60)
        self.save('actual_reconnect', self.call('Client', 'reconnect'))

        def rejoined(sample):
            self.continuity(sample, admitted=False)
            self.assert_terminals(sample['campaigns']['Host'], 'Host')
            client = sample['states']['Client']
            return (client['state'] == 'ClientLobby' and client['local'] == self.client_peer
                    and client['session'] == self.scope[0] and player(sample['states']['Host'], self.client_peer)['connected'])

        self.wait('same_session_returning_lobby', lambda: self.sample('reconnect_lobby', False), rejoined, 60)
        self.verify_mods()
        # Subscribe the passive transition observer BEFORE the native join starts;
        # this retains CatchingUp and its exit even when polling misses a frame.
        armed = self.save('return_passive_observer_armed', self.campaign('Client'))
        self.save('actual_join_mission', self.call('Client', 'join_mission'))
        observed = {'states': [], 'operations': [], 'baselineObserved': False, 'terminalVerifiedBeforeSortie': False,
                    'admissionConvergence': []}
        deadline = time.monotonic() + self.options.join_timeout
        seen_verified, clicked, observed_baseline = set(), False, None
        seen_damage_verified = set()
        while time.monotonic() < deadline:
            sample = self.sample('return_catchup')
            self.continuity(sample, admitted=False)
            self.assert_terminals(sample['campaigns']['Host'], 'Host')
            state = sample['states']['Client']['state']
            if state not in observed['states']:
                observed['states'].append(state)
            require(state not in ('Respawning', 'ReturningToLobby', 'Disconnected'), 'Return failed or incorrectly entered respawn: ' + str(state))
            camp = sample['campaigns'].get('Client')
            if camp:
                ready = camp['readiness']
                require(camp['localPeer'] == self.client_peer, 'Returning campaign logical identity changed')
                require(camp['transitionOverflow'] == camp['transitionErrors'] == 0, 'Passive transition observer lost evidence')
                operation = ready['operation']
                if operation and operation not in observed['operations']:
                    observed['operations'].append(operation)
                if ready['baselinePresent']:
                    observed['baselineObserved'] = True
                    require((ready['session'], ready['match']) == self.scope, 'Return baseline has stale scope')
                observed_baseline = observe_terminal_baseline(camp, self.keys, seen_verified, observed_baseline,
                                                              self.damage_pins or None, self.damage_keys, seen_damage_verified)
                # Do not demand a transient CatchingUp sample: the native loop may
                # enter between polls. The actual retained inventory is mandatory.
                admitted = ready['readySent'] is True or state in ('Spawning', 'InGame')
                if admitted:
                    errors = baseline_terminal_errors(camp, self.keys) + baseline_damage_errors(camp, self.damage_pins, self.damage_keys)
                    require(not errors, 'False terminal readiness/admission: ' + repr(errors))
                    require(score_key(camp['scores']) == self.score_baseline, 'Returning native scores differ from canonical retained totals')
                    observed['terminalVerifiedBeforeSortie'] = True
                if state == 'Spawning' and not clicked:
                    buttons = self.call('Client', 'buttons')
                    if any('/SortieButton[' in b['path'] and b['enabled'] for b in buttons):
                        self.sortie('Client')
                        clicked = True
                if state == 'InGame':
                    client = sample['states']['Client']
                    require(client['local'] == self.client_peer and (client['session'], client['match']) == self.scope
                            and client['mission'] == self.mission_name, 'Returning flight identity/mission scope changed')
                    for p in client.get('players') or []:
                        if p['peer'] in self.lives:
                            require(p['life'] == self.lives[p['peer']] and p['alive'] is True,
                                    'Returning flight changed reserved life/alive state')
                    require(observed['baselineObserved'] and observed['terminalVerifiedBeforeSortie'],
                            'Return reached flight without retained native baseline proof')
                    # The observer may reset its list on Loading as match 0 becomes
                    # the reserved match. Use native event stamps, not list length.
                    def stamp(t):
                        return (t['frame'], t['unscaledTime'], t['before'], t['after'])
                    prior = {stamp(t) for t in armed['transitions']}
                    transitions = [t for t in camp['transitions'] if t['frame'] >= armed['frame']
                                   and t['unscaledTime'] >= armed['unscaledTime'] and stamp(t) not in prior]
                    entered = [t for t in transitions if t['after'] == 'CatchingUp']
                    exited = [t for t in transitions if t['before'] == 'CatchingUp' and t['after'] == 'Spawning']
                    require(entered and exited, 'Actual CatchingUp transition receipts missing')
                    require(transitions.index(entered[-1]) < transitions.index(exited[-1]),
                            'Latest CatchingUp operation has no subsequent exit')
                    operation = entered[-1]['snapshot']['readiness']['operation']
                    require(type(operation) is int and operation > 0, 'No scoped native join operation at CatchingUp')
                    require(all((t['snapshot']['session'], t['snapshot']['match']) == self.scope
                                and t['snapshot']['localPeer'] == self.client_peer
                                for t in (entered[-1], exited[-1])), 'Actual CatchingUp receipts have stale scope')
                    require(all(exited[-1]['snapshot']['readiness'][k] == ready[k]
                                for k in ('baselineIdentity', 'sequence', 'session', 'match')),
                            'Actual CatchingUp exit belongs to a different accepted baseline')
                    require(not baseline_terminal_errors(exited[-1]['snapshot'], self.keys),
                            'Terminal state was not actually native-verified at CatchingUp exit')
                    require(not baseline_damage_errors(exited[-1]['snapshot'], self.damage_pins, self.damage_keys),
                            'Terminal Damage content/application differs at actual CatchingUp exit')
                    require(not baseline_inventory_errors(exited[-1]['snapshot']),
                            'Native join inventory was not ready at actual CatchingUp exit: '
                            + repr(baseline_inventory_errors(exited[-1]['snapshot'])))
                    observed['catchupTransitions'] = {'entered': entered[-1], 'exited': exited[-1]}
                    errors = joined_player_errors(sample['states'], self.lives)
                    observed['admissionConvergence'].append({'wall': sample['wall'], 'errors': errors})
                    if not errors and time.monotonic() < deadline:
                        self.continuity(sample)
                        break
            self.save('return_progress', observed)
            time.sleep(.25)
        else:
            self.save('failed_return_convergence', {'progress': observed, 'lastSample': sample})
            raise NativeFailure('Actual reconnect/join did not catch up and enter within bounded wall deadline')
        self.save('return_receipt', dict(observed, status='PASS', initialBaseline=original_baseline,
                    enabledSortieCallbackUsed=clicked, sameHostLife=self.lives[self.host_peer],
                    sameReturningLife=self.lives[self.client_peer], retainedTerminalKeys=self.keys,
                    retainedDamageKeys=self.damage_keys))
        self.outcomes.append({'stage': 'same_session_reconnect', 'status': 'PASS'})

    def log_receipt(self):
        findings, receipts = [], []
        for name, mark in self.log_marks.items():
            raw = Path(name).read_bytes()
            require(len(raw) >= mark['byte'] and hashlib.sha256(raw[:mark['byte']]).hexdigest() == mark['prefixSha256'],
                    'Native log was replaced/truncated: ' + name)
            # Scan complete file so a split token at the initial boundary cannot
            # disappear. Startup diagnostics are retained separately, never waived.
            cursor, diagnostics = 0, []
            lines = raw.splitlines(keepends=True)
            decoded = [line.decode('utf-8-sig', errors='replace').rstrip('\r\n') for line in lines]
            for index, (line, text) in enumerate(zip(lines, decoded)):
                category = diagnostic_category(text)
                if category:
                    item = {'path': name, 'byte': cursor, 'category': category, 'text': text,
                            'duringDriver': cursor + len(line) > mark['byte'],
                            'context': decoded[max(0, index - 3):index + 4]}
                    diagnostics.append(item)
                    if item['duringDriver']:
                        findings.append(item)
                cursor += len(line)
            receipts.append({'path': name, 'bytes': len(raw), 'sha256': hashlib.sha256(raw).hexdigest(),
                             'driverStartByte': mark['byte'], 'diagnostics': diagnostics})
        self.save('native_logs', receipts)
        self.save('new_runtime_diagnostics', findings)
        require(not findings, 'New Unity/BepInEx diagnostics require review; native controls do not waive them')

    def finish_checks(self):
        scores = self.save('final_canonical_scores', {r: self.call(r, 'consistency_world', domain='scores', op='status') for r in ROLES})
        require(all(v['canonical'] and score_key(v['actual']) == score_key(v['canonical']) == self.score_baseline
                    for v in scores.values()), 'Final canonical and actual scores differ from retained baseline')
        faults = self.save('faults_after', {r: self.call(r, 'runtime_faults') for r in ROLES})
        initial = self.evidence['faults_before']
        require(all(not {k: v for k, v in faults[r].items() if v > initial[r].get(k, 0)} for r in ROLES),
                'New native runtime fault counter: ' + repr(faults))
        self.log_receipt()


def parser():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument('directory', nargs='?', help='Existing owned two-peer Run.ps1 evidence directory')
    p.add_argument('--expected-sha256', help='Exact current candidate plugin hash; required for a native run')
    p.add_argument('--target-wait-seconds', type=float, default=150, help='Bounded natural target discovery wall deadline (30..180)')
    p.add_argument('--aircraft-wait-seconds', type=float, default=30, help='Extra natural aircraft discovery after vehicle (0..60 wall seconds)')
    p.add_argument('--control-seconds', type=float, default=36, help='Required native unscaled seconds for EACH of two healthy controls (>35..60)')
    p.add_argument('--control-wall-timeout', type=float, default=150, help='Bounded wall deadline for each native control (60..240)')
    p.add_argument('--join-timeout', type=float, default=150, help='Actual return catch-up wall deadline (30..175)')
    p.add_argument('--self-test', action='store_true', help='Only pure Python offline helper tests; no probe/game commands')
    return p


def main():
    p = parser()
    options = p.parse_args()
    if options.self_test:
        return 0 if unittest.TextTestRunner(verbosity=2).run(unittest.defaultTestLoader.loadTestsFromTestCase(OfflineTests)).wasSuccessful() else 1
    if not options.directory or not options.expected_sha256 or len(options.expected_sha256) != 64 \
            or any(c not in '0123456789abcdefABCDEF' for c in options.expected_sha256):
        p.error('directory and exact 64-hex --expected-sha256 are required')
    for valid, message in ((30 <= options.target_wait_seconds <= 180, 'target wait must be 30..180'),
            (0 <= options.aircraft_wait_seconds <= 60, 'aircraft wait must be 0..60'),
            (35 < options.control_seconds <= 60, 'control seconds must be strictly greater than 35 and at most 60'),
            (60 <= options.control_wall_timeout <= 240, 'control wall timeout must be 60..240'),
            (30 <= options.join_timeout <= 175, 'join timeout must be 30..175')):
        if not valid:
            p.error(message)
    run, failure, cleanup = None, None, []
    try:
        run = TerminalRun(options)
        print('Evidence: ' + str(run.path), flush=True)
        run.bootstrap()
        run.select_targets()
        run.hit_targets()
        run.dwell('healthy_terminal_control')
        run.reconnect()
        run.dwell('returned_terminal_control', require_baseline=True)
        run.finish_checks()
    except Exception as exc:
        failure = {'classification': 'SETUP_FAILURE' if isinstance(exc, SetupFailure) or run is None
                   or run.phase in ('setup', 'target_setup') else 'NATIVE_FAILURE',
                   'phase': run.phase if run else 'initialization', 'type': type(exc).__name__,
                   'message': str(exc), 'traceback': traceback.format_exc()}
        if run:
            run.save('failure', failure)
        print(json.dumps(failure, indent=2), flush=True)
    finally:
        if run:
            # The sole observer subscription is diagnostic; do not reset sessions,
            # clear authority, or repair a failed run while collecting its evidence.
            try:
                run.save('client_observers_detached', run.call('Client', 'consistency_world', domain='campaign', op='detach-observers'))
            except Exception as exc:
                cleanup.append(str(exc))
            try:
                run.log_receipt()
            except Exception as exc:
                cleanup.append(str(exc))
            run.save('cleanup', {'errors': cleanup, 'parentMustRestore': True,
                                  'hostObserverReleasedByParentProcessRestoration': True})
            run.save('summary', {'status': 'PASS' if failure is None and not cleanup else 'FAIL',
                'failure': failure, 'outcomes': run.outcomes, 'targets': run.targets,
                'aircraftCoverage': run.evidence.get('aircraft_coverage'), 'cleanupErrors': cleanup,
                'restorationOwnedByParent': True, 'nativeRunNotPerformedDuringPreparation': True})
    return 0 if failure is None and not cleanup else 1


class OfflineTests(unittest.TestCase):
    """Adversarial readback tests; synthetic inputs are never native evidence."""
    def setUp(self):
        empty = {'referenceNull': False, 'unityNull': True, 'instance': 0}
        canonical = {'sequence': 9, 'type': 2, 'data': 'M113', 'faction': 'Blue', 'coalition': 1,
                     'alive': False, 'destroyed': True}
        self.actor = {'entity': 7, 'canonical': canonical, 'state': {'tombstoned': True, 'ended': True},
            'record': {'id': 42, 'version': 5, 'payloadHash': 'a' * 64, 'kind': 'Vehicle', 'viewPresent': True,
                       'viewRecordId': 42, 'viewRecordVersion': 5, 'appliedVersion': 5,
                       'application': {'available': True, 'pending': False, 'deferred': False, 'verifiedVersion': 5, 'failureSince': -1}},
            'native': {'instance': 0}, 'observedRoots': [{'rootUnityNull': True}],
            'terminal': {'available': True, 'present': True, 'packet': dict(canonical, entity=7),
                'vehicleDiscoveryPending': False, 'ownsVehicle': True, 'stateDestroyed': True,
                **{k: copy.deepcopy(empty) for k in ('vehicle', 'aircraft', 'stateAircraft', 'stateVehicle', 'boundVehicle', 'spawnerAircraft')},
                'reverseOwnedAircraft': []}}

    def test_completed_native_cleanup_can_pass(self):
        self.assertTrue(terminal_ok(self.actor))

    def test_tombstone_alone_cannot_pass(self):
        self.actor['terminal']['present'] = False
        self.assertFalse(terminal_ok(self.actor))

    def test_delayed_destroy_not_completed(self):
        self.actor['terminal']['vehicle'].update(unityNull=False, instance=10, enabled=True, target=None, primaryDamage=None,
                                                puppets=[], navigation=[])
        self.assertFalse(terminal_ok(self.actor))

    def test_registry_clear_does_not_hide_live_allocation(self):
        self.actor['terminal']['boundVehicle'].update(unityNull=False, instance=10)
        self.assertFalse(terminal_ok(self.actor))

    def test_discovery_pending_never_ready(self):
        self.actor['terminal']['vehicleDiscoveryPending'] = True
        self.assertFalse(terminal_ok(self.actor))

    def test_stale_or_deferred_receipt_never_ready(self):
        for key, value in (('pending', True), ('deferred', True), ('verifiedVersion', 4)):
            actor = copy.deepcopy(self.actor)
            actor['record']['application'][key] = value
            self.assertFalse(terminal_ok(actor))

    def test_terminal_descriptor_must_match(self):
        self.actor['terminal']['packet']['sequence'] = 8
        self.assertFalse(terminal_ok(self.actor))

    def test_aircraft_requires_every_owned_allocation_absent(self):
        self.actor['record']['kind'] = 'CampaignAircraft'
        self.actor['canonical']['destroyed'] = self.actor['terminal']['packet']['destroyed'] = False
        self.assertTrue(terminal_ok(self.actor))
        self.actor['terminal']['reverseOwnedAircraft'] = [{'unityNull': False, 'instance': 10}]
        self.assertFalse(terminal_ok(self.actor))

    def test_component_only_destruction_cannot_hide_live_root(self):
        self.actor['observedRoots'][0]['rootUnityNull'] = False
        self.assertFalse(terminal_ok(self.actor))

    def test_wreck_checks_native_combat_facets(self):
        body = {'unityNull': False, 'instance': 10, 'root': 11, 'enabled': False, 'target': {'destroyed': True, 'owner': 10},
                'primaryDamage': {'destroyed': True, 'owner': 10}, 'puppets': [{'enabled': False, 'vehicle': 10}],
                'navigation': [{'enabled': False}]}
        for name in ('vehicle', 'boundVehicle', 'stateVehicle'):
            self.actor['terminal'][name] = copy.deepcopy(body)
        self.actor['native']['instance'] = 10
        self.assertTrue(terminal_ok(self.actor))
        self.actor['terminal']['vehicle']['navigation'][0]['enabled'] = True
        self.assertFalse(terminal_ok(self.actor))

    def test_old_root_cannot_survive_beside_replacement_wreck(self):
        body = {'unityNull': False, 'instance': 10, 'root': 11, 'enabled': False, 'target': {'destroyed': True, 'owner': 10},
                'primaryDamage': {'destroyed': True, 'owner': 10}, 'puppets': [], 'navigation': []}
        for name in ('vehicle', 'boundVehicle', 'stateVehicle'):
            self.actor['terminal'][name] = copy.deepcopy(body)
        self.actor['native']['instance'] = 10
        self.actor['observedRoots'] = [{'rootUnityNull': False, 'rootId': 12}, {'rootUnityNull': False, 'rootId': 11}]
        self.assertFalse(terminal_ok(self.actor))
        self.actor['observedRoots'][0]['rootUnityNull'] = True
        self.assertTrue(terminal_ok(self.actor))

    def test_actual_baseline_must_contain_terminal(self):
        snap = {'session': 1, 'match': 2, 'actors': [self.actor], 'readiness': {
            'baselinePresent': True, 'session': 1, 'match': 2, 'hasClock': True,
            'items': [{'id': 42, 'version': 5, 'retired': False}]}}
        keys = {7: record_key(self.actor)}
        self.assertEqual([], baseline_terminal_errors(snap, keys))
        snap['readiness']['items'] = []
        self.assertTrue(baseline_terminal_errors(snap, keys))

    def test_changed_bytes_or_new_life_cannot_pass_baseline(self):
        snap = {'session': 1, 'match': 2, 'actors': [self.actor], 'readiness': {
            'baselinePresent': True, 'session': 1, 'match': 2, 'hasClock': True,
            'items': [{'id': 42, 'version': 5, 'retired': False}]}}
        keys = {7: record_key(self.actor)}
        self.actor['record']['payloadHash'] = 'b' * 64
        self.assertTrue(baseline_terminal_errors(snap, keys))

    def test_wall_time_cannot_substitute_native_unscaled_time(self):
        before = {r: {'unscaledTime': 10, 'wall': 0} for r in ROLES}
        after = {r: {'unscaledTime': 11, 'wall': 100} for r in ROLES}
        self.assertEqual({'Host': 1, 'Client': 1}, native_elapsed(before, after))

    def test_raw_baseline_current_receipts_and_local_exemption(self):
        item = {'id': 42, 'version': 5, 'retired': False, 'recordPresent': True, 'recordVersion': 5,
                'session': 1, 'match': 2, 'kind': 'Vehicle', 'owner': 1, 'damageActor': None,
                'viewPresent': True, 'viewRecordId': 42, 'viewRecordVersion': 5, 'appliedVersion': 5,
                'pending': False, 'deferred': False, 'verifiedVersion': 5}
        snap = {'session': 1, 'match': 2, 'localPeer': 2, 'readiness': {'baselinePresent': True,
                'hasClock': True, 'session': 1, 'match': 2, 'items': [item]}}
        self.assertEqual([], baseline_inventory_errors(snap))
        item.update(recordVersion=6, viewRecordVersion=6)
        self.assertEqual([], baseline_inventory_errors(snap))  # Baseline 5 completed before update 6 arrived.
        item.update(recordVersion=5, viewRecordVersion=5)
        item['pending'] = True
        self.assertTrue(baseline_inventory_errors(snap))
        item.update(kind='Aircraft', owner=2)
        self.assertEqual([], baseline_inventory_errors(snap))
        item['owner'] = 1
        self.assertTrue(baseline_inventory_errors(snap))

    def test_live_terminal_packet_or_pending_failure_never_passes(self):
        self.actor['canonical']['alive'] = True
        self.assertFalse(terminal_ok(self.actor))
        self.actor['canonical']['alive'] = False
        self.actor['record']['application']['failureSince'] = 100
        self.assertFalse(terminal_ok(self.actor))

    def test_baseline_acceptance_may_invalidate_early_terminal_receipt(self):
        snap = {'actors': [self.actor], 'readiness': {'baselinePresent': False, 'baselineIdentity': 0,
                'sequence': 0, 'session': 1, 'match': 2}}
        keys, seen = {7: record_key(self.actor)}, set()
        baseline = observe_terminal_baseline(snap, keys, seen, None)
        self.assertEqual(set(), seen)
        snap['readiness'].update(baselinePresent=True, baselineIdentity=25, sequence=6)
        self.actor['record']['application']['pending'] = True
        baseline = observe_terminal_baseline(snap, keys, seen, baseline)
        self.assertEqual(set(), seen)
        self.actor['record']['application']['pending'] = False
        baseline = observe_terminal_baseline(snap, keys, seen, baseline)
        self.assertEqual({7}, seen)
        self.actor['record']['application']['pending'] = True
        with self.assertRaises(NativeFailure):
            observe_terminal_baseline(snap, keys, seen, baseline)

    def damage_fixture(self):
        actor = copy.deepcopy(self.actor)
        actor['record'].update(owner=1, life=0)
        row = {'record': copy.deepcopy(actor['record']), 'actor': 42,
               'parts': [{'key': '#0', 'hp': -9900, 'destroyed': True, 'detached': False}]}
        row['record'].update(id=47, kind='Damage', version=2, payloadHash='d' * 64,
                             viewRecordId=47, viewRecordVersion=2, appliedVersion=2)
        row['record']['application'].update(verifiedVersion=2, checks=10, verifiedAt=10)
        actor['damage'] = [row]
        actor['damageBinding'] = {'identity': 100, 'primaryKey': '#0',
                                  'primaryManagedHp': -9900, 'primaryManagedDestroyed': True}
        pin = {'actorId': 42, 'life': 0, 'owner': 1, 'damageId': 47, 'beforeVersion': 1,
               'primaryKey': '#0', 'beforeHp': 100, 'bindingIdentity': 100}
        return actor, copy.deepcopy(actor), pin, damage_key(row)

    def test_actual_negative_hp_matches_without_clamping(self):
        h, c, pin, key = self.damage_fixture()
        self.assertEqual([], damage_errors(h, pin, key, host=True))
        self.assertEqual([], damage_errors(c, pin, key))
        h['damage'][0]['parts'][0]['hp'] = 0
        self.assertTrue(damage_errors(h, pin, host=True))

    def test_old_hp100_false_cannot_pass_even_with_verified_receipts(self):
        h, c, pin, key = self.damage_fixture()
        for actor in (h, c):
            actor['damage'][0]['parts'][0].update(hp=100, destroyed=False)
        self.assertTrue(verified(c['damage'][0]))
        self.assertTrue(damage_errors(h, pin, host=True))
        self.assertTrue(damage_errors(c, pin, key))

    def test_current_damage_rejects_wrong_actor_life_id_owner_version_bytes_parts(self):
        h, c, pin, key = self.damage_fixture()
        mutations = [('actor', None, 43), ('record', 'id', 48), ('record', 'life', 1),
                     ('record', 'owner', 2), ('record', 'version', 1), ('record', 'version', 3),
                     ('record', 'payloadHash', 'b' * 64), ('record', 'kind', 'Vehicle'),
                     ('part', 'hp', 100), ('part', 'destroyed', False), ('part', 'detached', True),
                     ('part', 'key', 'wrong')]
        for target, field, value in mutations:
            with self.subTest(target=target, field=field, value=value):
                actor = copy.deepcopy(c)
                row = actor['damage'][0]
                if target == 'actor':
                    row['actor'] = value
                else:
                    (row['record'] if target == 'record' else row['parts'][0])[field] = value
                self.assertTrue(damage_errors(actor, pin, key))
        for field in ('id', 'life', 'owner'):
            actor = copy.deepcopy(c)
            actor['record'][field] += 1
            self.assertTrue(damage_errors(actor, pin, key))

    def test_host_native_primary_must_be_destroyed_and_exact(self):
        h, c, pin, key = self.damage_fixture()
        for field, value in (('primaryManagedDestroyed', False), ('primaryManagedHp', 100),
                             ('primaryManagedHp', None), ('primaryKey', 'wrong'), ('identity', 101)):
            with self.subTest(field=field, value=value):
                actor = copy.deepcopy(h)
                actor['damageBinding'][field] = value
                self.assertTrue(damage_errors(actor, pin, key, host=True))

    def test_damage_current_application_cannot_be_pending_deferred_or_stale(self):
        h, c, pin, key = self.damage_fixture()
        for field, value in (('pending', True), ('deferred', True), ('verifiedVersion', 1),
                             ('failureSince', 10), ('available', False)):
            actor = copy.deepcopy(c)
            actor['damage'][0]['record']['application'][field] = value
            self.assertTrue(damage_errors(actor, pin, key))
        for field, value in (('viewRecordId', 48), ('viewRecordVersion', 1), ('appliedVersion', 1),
                             ('viewPresent', False)):
            actor = copy.deepcopy(c)
            actor['damage'][0]['record'][field] = value
            self.assertTrue(damage_errors(actor, pin, key))

    def test_missing_duplicate_or_unreadable_damage_never_passes(self):
        h, c, pin, key = self.damage_fixture()
        for rows in (None, [], c['damage'] * 2):
            actor = copy.deepcopy(c)
            actor['damage'] = rows
            self.assertTrue(damage_errors(actor, pin, key))
        for parts in (None, [], c['damage'][0]['parts'] * 2,
                      [{'key': '#0', 'hp': None, 'destroyed': True, 'detached': False}]):
            actor = copy.deepcopy(c)
            actor['damage'][0]['parts'] = parts
            self.assertTrue(damage_errors(actor, pin, key))
        del c['damage'][0]['actor']
        self.assertTrue(damage_errors(c, pin, key))

    def test_returning_terminal_can_have_no_damage_body_but_must_have_content(self):
        h, c, pin, key = self.damage_fixture()
        c['damageBinding'] = {'identity': 0, 'primaryKey': None, 'primaryManagedHp': None,
                              'primaryManagedDestroyed': None, 'parts': None}
        self.assertTrue(terminal_ok(c))
        self.assertEqual([], damage_errors(c, pin, key))
        c['damage'][0]['parts'][0]['hp'] = 100
        self.assertTrue(damage_errors(c, pin, key))

    def test_before_hit_pin_uses_actual_primary_identity(self):
        h, c, pin, key = self.damage_fixture()
        for actor in (h, c):
            actor['native']['hp'] = 100
            actor['damageBinding'].update(primaryManagedHp=100, primaryManagedDestroyed=False)
            actor['damage'][0]['parts'][0].update(hp=100, destroyed=False)
            actor['damage'][0]['record'].update(version=1, viewRecordVersion=1, appliedVersion=1)
            actor['damage'][0]['record']['application']['verifiedVersion'] = 1
        self.assertEqual(pin, pin_primary_damage(h, c))
        h['damageBinding']['primaryKey'] = 'guessed-child'
        with self.assertRaises(SetupFailure):
            pin_primary_damage(h, c)

    def return_fixture(self):
        h, c, pin, key = self.damage_fixture()
        scores = {'players': [{'peer': p, 'kills': 0, 'deaths': 0, 'assists': 0} for p in (1, 2)], 'teams': [0, 0]}
        items = [{'id': r['id'], 'version': r['version'], 'retired': False, 'recordPresent': True,
                  'recordVersion': r['version'], 'session': 1, 'match': 2, 'kind': r['kind'],
                  'owner': r['owner'], 'life': r['life'], 'damageActor': 42 if r['kind'] == 'Damage' else None,
                  'viewPresent': True, 'viewRecordId': r['id'], 'viewRecordVersion': r['version'],
                  'appliedVersion': r['version'], 'pending': False, 'deferred': False, 'verifiedVersion': r['version']}
                 for r in (c['record'], c['damage'][0]['record'])]
        camp = {'session': 1, 'match': 2, 'localPeer': 2, 'actors': [c], 'scores': scores, 'frame': 100, 'unscaledTime': 10,
                'runtime': {'completed': False}, 'transitionOverflow': 0, 'transitionErrors': 0,
                'readiness': {'baselinePresent': True, 'hasClock': True, 'baselineIdentity': 25,
                              'sequence': 6, 'session': 1, 'match': 2, 'operation': 0,
                              'readySent': True, 'items': items}}
        entry, leave = copy.deepcopy(camp), copy.deepcopy(camp)
        entry['readiness']['operation'] = 123
        camp['transitions'] = [{'before': 'Loading', 'after': 'CatchingUp', 'snapshot': entry, 'frame': 110, 'unscaledTime': 11},
                               {'before': 'CatchingUp', 'after': 'Spawning', 'snapshot': leave, 'frame': 120, 'unscaledTime': 12}]
        states = {role: {'state': 'InGame', 'local': i, 'session': 1, 'match': 2, 'mission': 'T04',
                         'players': [{'peer': p, 'life': 1, 'alive': True, 'connected': True,
                                      'joining': False, 'loaded': True, 'aircraft': {'instance': -10 * p}}
                                     for p in (1, 2)]} for role, i in zip(ROLES, (1, 2))}
        host = copy.deepcopy(camp)
        host['actors'] = [h]
        return {'wall': 0, 'states': states, 'campaigns': {'Host': host, 'Client': camp}}, pin, key

    def test_baseline_damage_requires_exact_retained_inventory_and_readback(self):
        sample, pin, key = self.return_fixture()
        camp = sample['campaigns']['Client']
        self.assertEqual([], baseline_damage_errors(camp, {7: pin}, {7: key}))
        for field, value in (('version', 1), ('recordVersion', 3), ('damageActor', 43),
                             ('life', 1), ('owner', 2), ('retired', True), ('session', 2)):
            damaged = copy.deepcopy(camp)
            damaged['readiness']['items'][1][field] = value
            self.assertTrue(baseline_damage_errors(damaged, {7: pin}, {7: key}))
        camp['actors'][0]['damage'][0]['parts'][0]['hp'] = 100
        self.assertTrue(baseline_damage_errors(camp, {7: pin}, {7: key}))

    def test_damage_catchup_latch_allows_initial_invalidation_but_not_regression(self):
        sample, pin, key = self.return_fixture()
        camp, seen, damage_seen = sample['campaigns']['Client'], set(), set()
        keys = {7: record_key(camp['actors'][0])}
        app = camp['actors'][0]['damage'][0]['record']['application']
        app['pending'] = True
        baseline = observe_terminal_baseline(camp, keys, seen, None, {7: pin}, {7: key}, damage_seen)
        self.assertEqual({7}, seen)
        self.assertEqual(set(), damage_seen)
        app['pending'] = False
        baseline = observe_terminal_baseline(camp, keys, seen, baseline, {7: pin}, {7: key}, damage_seen)
        self.assertEqual({7}, damage_seen)
        camp['actors'][0]['damage'][0]['parts'][0]['hp'] = 100
        with self.assertRaises(NativeFailure):
            observe_terminal_baseline(camp, keys, seen, baseline, {7: pin}, {7: key}, damage_seen)

    def test_actor_and_damage_catchup_latches_are_independent(self):
        for pending_kind in ('actor', 'damage'):
            with self.subTest(pending=pending_kind):
                sample, pin, key = self.return_fixture()
                camp, seen, damage_seen = sample['campaigns']['Client'], set(), set()
                actor = camp['actors'][0]
                apps = {'actor': actor['record']['application'], 'damage': actor['damage'][0]['record']['application']}
                apps[pending_kind]['pending'] = True
                keys = {7: record_key(actor)}
                baseline = observe_terminal_baseline(camp, keys, seen, None, {7: pin}, {7: key}, damage_seen)
                self.assertEqual({7} if pending_kind == 'damage' else set(), seen)
                self.assertEqual({7} if pending_kind == 'actor' else set(), damage_seen)
                apps['damage' if pending_kind == 'actor' else 'actor']['pending'] = True
                with self.assertRaises(NativeFailure):
                    observe_terminal_baseline(camp, keys, seen, baseline, {7: pin}, {7: key}, damage_seen)
                camp['readiness']['baselineIdentity'] += 1
                observe_terminal_baseline(camp, keys, seen, baseline, {7: pin}, {7: key}, damage_seen)
                self.assertEqual(set(), seen)
                self.assertEqual(set(), damage_seen)

    def offline_return(self, returning):
        """Exercise the real reconnect loop using a virtual clock and in-memory IO."""
        initial, pin, key = self.return_fixture()
        run = object.__new__(TerminalRun)
        run.options, run.phase = argparse.Namespace(join_timeout=1), 'offline'
        run.scope, run.mission_name, run.lives = (1, 2), 'T04', {1: 1, 2: 1}
        run.host_peer, run.client_peer, run.host_aircraft_instance = 1, 2, -10
        run.host_aircraft_instances = {1: -10, 2: -20}
        run.damage_required = True
        run.keys, run.damage_pins, run.damage_keys = {7: record_key(initial['campaigns']['Client']['actors'][0])}, {7: pin}, {7: key}
        run.score_baseline = score_key(initial['campaigns']['Host']['scores'])
        run.evidence, run.outcomes, run.samples = {}, [], []
        clock, count = [0.], [0]

        def sample(stage, client_campaign=True):
            clock[0] += .1
            if stage == 'return_catchup':
                result = copy.deepcopy(returning[min(count[0], len(returning) - 1)])
                count[0] += 1
            else:
                result = copy.deepcopy(initial)
                if stage == 'disconnect_cleanup':
                    result['states']['Host']['players'][1]['connected'] = False
                    result['states']['Client'].update(state='MainMenu', canReconnect=True, scenes=[])
                elif stage == 'reconnect_lobby':
                    result['states']['Client']['state'] = 'ClientLobby'
            result.update(wall=clock[0], stage=stage)
            run.samples.append(result)
            return result

        run.sample, run.call = sample, mock.Mock(return_value={})
        run.verify_mods = mock.Mock()
        armed = copy.deepcopy(initial['campaigns']['Client'])
        armed['transitions'] = []
        run.campaign = mock.Mock(return_value=armed)
        run.save = lambda stage, value: run.evidence.setdefault(stage, copy.deepcopy(value))
        return run, clock, count

    def execute_offline_return(self, run, clock):
        with mock.patch.object(time, 'monotonic', side_effect=lambda: clock[0]), \
                mock.patch.object(time, 'sleep', side_effect=lambda dt: clock.__setitem__(0, clock[0] + dt)):
            run.reconnect()

    def test_transient_host_joining_waits_for_all_peer_acknowledgement(self):
        healthy, _, _ = self.return_fixture()
        joining = copy.deepcopy(healthy)
        joining['states']['Host']['players'][1]['joining'] = True
        self.assertTrue(joined_player_errors(joining['states'], {1: 1, 2: 1}))
        run, clock, count = self.offline_return([joining, healthy])
        self.execute_offline_return(run, clock)
        self.assertEqual(2, count[0])
        progress = run.evidence['return_receipt']['admissionConvergence']
        self.assertTrue(progress[0]['errors'])
        self.assertEqual([], progress[-1]['errors'])
        self.assertEqual('PASS', run.outcomes[-1]['status'])

    def test_permanent_host_joining_fails_within_bound_and_retains_raw_sample(self):
        joining, _, _ = self.return_fixture()
        joining['states']['Host']['players'][1]['joining'] = True
        run, clock, count = self.offline_return([joining])
        with self.assertRaisesRegex(NativeFailure, 'bounded wall deadline'):
            self.execute_offline_return(run, clock)
        self.assertLessEqual(count[0], 4)
        self.assertEqual([], run.outcomes)
        self.assertNotIn('return_receipt', run.evidence)
        self.assertTrue(run.evidence['failed_return_convergence']['lastSample']['states']['Host']['players'][1]['joining'])

    def test_all_peer_flags_lives_and_native_allocations_required(self):
        healthy, _, _ = self.return_fixture()
        for role in ROLES:
            for index in (0, 1):
                for field, value in (('life', 2), ('connected', False), ('alive', False),
                                     ('joining', True), ('loaded', False), ('aircraft', {'instance': 0})):
                    with self.subTest(role=role, peer=index, field=field):
                        sample = copy.deepcopy(healthy)
                        sample['states'][role]['players'][index][field] = value
                        self.assertTrue(joined_player_errors(sample['states'], {1: 1, 2: 1}))
        for rows in ([], healthy['states']['Client']['players'][:1], healthy['states']['Client']['players'] * 2):
            sample = copy.deepcopy(healthy)
            sample['states']['Client']['players'] = rows
            self.assertTrue(joined_player_errors(sample['states'], {1: 1, 2: 1}))

    def test_acknowledgement_wait_cannot_waive_wrong_client_life(self):
        wrong, _, _ = self.return_fixture()
        healthy = copy.deepcopy(wrong)
        wrong['states']['Host']['players'][1]['joining'] = True
        wrong['states']['Client']['players'][1]['life'] = 2
        run, clock, count = self.offline_return([wrong, healthy])
        with self.assertRaisesRegex(NativeFailure, 'reserved life/alive'):
            self.execute_offline_return(run, clock)
        self.assertEqual(1, count[0])

    def test_joining_wait_never_waives_actual_catchup_exit_damage(self):
        sample, _, _ = self.return_fixture()
        sample['states']['Host']['players'][1]['joining'] = True
        sample['campaigns']['Client']['transitions'][-1]['snapshot']['actors'][0]['damage'][0]['parts'][0]['hp'] = 100
        run, clock, count = self.offline_return([sample])
        with self.assertRaisesRegex(NativeFailure, 'actual CatchingUp exit'):
            self.execute_offline_return(run, clock)
        self.assertEqual(1, count[0])
        self.assertNotIn('return_receipt', run.evidence)

    def test_joining_wait_never_waives_current_damage_or_missing_transitions(self):
        for damage in (True, False):
            sample, _, _ = self.return_fixture()
            sample['states']['Host']['players'][1]['joining'] = True
            if damage:
                sample['campaigns']['Client']['actors'][0]['damage'][0]['parts'][0]['hp'] = 100
            else:
                sample['campaigns']['Client']['transitions'] = []
            run, clock, count = self.offline_return([sample])
            with self.assertRaises(NativeFailure):
                self.execute_offline_return(run, clock)
            self.assertEqual(1, count[0])

    def test_existing_terminal_only_consumers_keep_actor_checks(self):
        sample, _, _ = self.return_fixture()
        run, _, _ = self.offline_return([sample])
        run.damage_pins, run.damage_keys = {}, {}
        run.damage_required = False
        del sample['campaigns']['Client']['actors'][0]['damage']
        run.assert_terminals(sample['campaigns']['Client'], 'Client')
        sample['campaigns']['Client']['actors'][0]['terminal']['present'] = False
        with self.assertRaises(NativeFailure):
            run.assert_terminals(sample['campaigns']['Client'], 'Client')

    def test_actual_catchup_receipts_must_belong_to_current_scope_and_baseline(self):
        for kind in ('scope', 'localPeer', 'baseline', 'ordering', 'operation', 'null_operation', 'inventory', 'old_frame', 'old_receipts'):
            with self.subTest(kind=kind):
                sample, _, _ = self.return_fixture()
                transitions = sample['campaigns']['Client']['transitions']
                if kind == 'scope':
                    transitions[0]['snapshot']['session'] = 99
                elif kind == 'localPeer':
                    transitions[0]['snapshot']['localPeer'] = 99
                elif kind == 'baseline':
                    transitions[-1]['snapshot']['readiness']['baselineIdentity'] = 99
                elif kind == 'ordering':
                    transitions.reverse()
                elif kind in ('operation', 'null_operation'):
                    transitions[0]['snapshot']['readiness']['operation'] = 0 if kind == 'operation' else None
                elif kind == 'inventory':
                    transitions[-1]['snapshot']['readiness']['items'][1]['pending'] = True
                elif kind == 'old_frame':
                    transitions[0]['frame'] = 90
                run, clock, count = self.offline_return([sample])
                if kind == 'old_receipts':
                    run.campaign.return_value['transitions'] = copy.deepcopy(transitions)
                with self.assertRaises(NativeFailure):
                    self.execute_offline_return(run, clock)
                self.assertEqual(1, count[0])

    def offline_control(self, stage, *, corrupt=None, damage_audits=True, claim_damage=True):
        initial, _, _ = self.return_fixture()
        run, clock, count = self.offline_return([initial])
        run.options.control_wall_timeout, run.options.control_seconds = 60, 36
        if not claim_damage:
            run.damage_pins, run.damage_keys = {}, {}
            run.damage_required = False

        def sample(label):
            result = copy.deepcopy(initial)
            step = count[0]
            count[0] += 1
            clock[0] += .1
            result['wall'] = clock[0]
            for camp in result['campaigns'].values():
                camp['unscaledTime'] = 10 + 18 * step
                actor = camp['actors'][0]
                actor['observedRoots'][0].update(componentId=10, rootId=11)
                actor['record']['application'].update(checks=10 + step, verifiedAt=10 + step)
                actor['damage'][0]['record']['application'].update(
                    checks=10 + (step if damage_audits else 0), verifiedAt=10 + (step if damage_audits else 0))
                if not claim_damage:
                    del actor['damage']
            if step and corrupt:
                corrupt(result)
            run.samples.append(result)
            return result

        run.sample = sample
        with mock.patch.object(time, 'monotonic', side_effect=lambda: clock[0]), \
                mock.patch.object(time, 'sleep', side_effect=lambda dt: clock.__setitem__(0, clock[0] + dt)):
            run.dwell(stage, require_baseline=stage == 'returned_terminal_control')
        return run

    def test_both_controls_require_stable_damage_and_fresh_native_audits(self):
        for stage in ('healthy_terminal_control', 'returned_terminal_control'):
            with self.subTest(stage=stage):
                run = self.offline_control(stage)
                self.assertTrue(run.evidence[stage + '_receipt']['damageVerified'])
                self.assertEqual({'Host': 36, 'Client': 36}, run.outcomes[-1]['unscaledSeconds'])
                for role in ROLES:
                    def corrupt(s, role=role):
                        s['campaigns'][role]['actors'][0]['damage'][0]['parts'][0]['hp'] = 100
                    with self.assertRaisesRegex(NativeFailure, 'retained terminal Damage'):
                        self.offline_control(stage, corrupt=corrupt)
                with self.assertRaisesRegex(NativeFailure, 'real periodic audits'):
                    self.offline_control(stage, damage_audits=False)

    def test_terminal_only_inherited_controls_do_not_newly_require_damage(self):
        for stage in ('healthy_terminal_control', 'returned_terminal_control'):
            run = self.offline_control(stage, claim_damage=False)
            self.assertFalse(run.evidence[stage + '_receipt']['damageVerified'])

    def test_terminal_only_inherited_reconnect_needs_no_damage_fields(self):
        sample, _, _ = self.return_fixture()
        camp = sample['campaigns']['Client']
        for snapshot in [camp] + [t['snapshot'] for t in camp['transitions']]:
            del snapshot['actors'][0]['damage']
            del snapshot['actors'][0]['damageBinding']
        run, clock, _ = self.offline_return([sample])
        run.damage_required = False
        run.damage_pins, run.damage_keys = {}, {}
        self.execute_offline_return(run, clock)
        self.assertEqual({}, run.evidence['return_receipt']['retainedDamageKeys'])

    def test_required_terminal_damage_cannot_be_disabled_by_empty_or_partial_pins(self):
        for mapping in ('damage_pins', 'damage_keys'):
            sample, _, _ = self.return_fixture()
            run, _, _ = self.offline_return([sample])
            setattr(run, mapping, {})
            with self.assertRaisesRegex(NativeFailure, 'Missing pinned terminal Damage expectation'):
                run.assert_terminals(sample['campaigns']['Client'], 'Client')
            with self.assertRaisesRegex(NativeFailure, 'inventory missing/partial'):
                run.dwell('healthy_terminal_control')

    def test_reserved_host_aircraft_cannot_change_but_client_may_rebuild(self):
        sample, _, _ = self.return_fixture()
        run, _, _ = self.offline_return([sample])
        sample['states']['Client']['players'][1]['aircraft']['instance'] = -200
        run.continuity(sample)
        sample['states']['Host']['players'][1]['aircraft']['instance'] = -200
        with self.assertRaisesRegex(NativeFailure, 'Reserved host native aircraft allocation changed'):
            run.continuity(sample, admitted=False)


if __name__ == '__main__':
    sys.exit(main())
