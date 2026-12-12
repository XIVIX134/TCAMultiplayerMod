using System;
using System.Collections.Generic;
using System.Linq;
using Falcon.Damage;
using Falcon.Game2.Arena2;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using Falcon.Vehicles;
using HarmonyLib;
using TCAMultiplayer.Core;
using TCAMultiplayer.Patches;
using TCAMultiplayer.Protocol;
using UnityEngine;

namespace TCAMultiplayer.Sync
{
    internal sealed partial class NativeWorldReplication
    {
        private sealed class DamagePart
        {
            internal string Key;
            internal Damageable Damage;
            internal WingDamage Wing;
            internal bool WasWing;
            internal ushort Index;
            internal DamageBody Body;
            internal int InitialMaxHp;
            internal int LastHp;
            internal bool LastDestroyed;
            internal bool LastDetached;
        }
        private sealed class DamageBody
        {
            internal Component Root;
            internal Target Target;
            internal ulong Actor, RecordId;
            internal DamagePart[] Parts;
            internal Dictionary<string, DamagePart> ByKey;
            internal byte[] LastState;
            internal WorldDamageState LastDamageState;
            internal bool HasCaptured;
            internal bool LastPrimaryDestroyed;
            internal int CreatedFrame;
            internal Damageable Primary;
            internal ulong LastAttacker;
            internal string LastWeapon;
            internal double LastHitAt;
            internal string LastAiAttackerName;
            internal string LastAiWeapon;
            internal double LastAiHitAt;
            internal bool HasAiHit;
            internal bool TookCombatDamage;
            internal bool WasCriticallyDamaged;
            internal Dictionary<ulong, double> RecentAttackers;
            internal bool RestorePending;
        }
        private readonly Dictionary<ulong, DamageBody> _damageBodies = new Dictionary<ulong, DamageBody>();
        private readonly Dictionary<Damageable, DamagePart> _damageParts = new Dictionary<Damageable, DamagePart>();
        private readonly Dictionary<WingDamage, DamagePart> _damageWings = new Dictionary<WingDamage, DamagePart>();
        private readonly List<DamageBody> _damageBodyScratch = new List<DamageBody>(64);
        private readonly List<ulong> _criticalDamagePeerScratch = new List<ulong>(16);
        private static readonly System.Reflection.MethodInfo DestroyRandomParts = AccessTools.Method(typeof(UniAircraft), "DestroyPartsAtRandom");
        private static readonly System.Reflection.PropertyInfo RecentDamage =
            typeof(Damageable).GetProperty(nameof(Damageable.MostRecentDamage));
        private static readonly System.Reflection.FieldInfo AircraftDestroyedBy = AccessTools.Field(typeof(UniAircraft), "destroyedBy");
        internal event Action<ulong, string> LocalDamageConfirmed;
        internal event Action<DeathReportPacket> AuthoritativeDeath;
        // The campaign adapter owns native retirement/reacquisition. A repair
        // request must retain its accepted entity state and must not tombstone it.
        internal Func<WorldRecord, bool> RebuildLivingCampaignBody;
        internal Func<WorldRecord, UniAircraft, bool> RebuildLivingLocalAircraft;
        private readonly HashSet<(ulong, uint)> _reportedDeaths = new HashSet<(ulong, uint)>();

        // A canonical terminal actor is enough to end its exact life even if the
        // final native damage snapshot has not arrived. Native damage application
        // remains separate: the session owner routes this notification through
        // SpawnManager's existing husk cleanup and RespawnManager's normal flow.
        internal static bool ApplyCanonicalAircraftLoss(Core.GameSession session, WorldRecord record, Action<uint> localLoss,
            bool retired = false)
        {
            if (session.IsHost || record == null || record.Life == 0 || record.Kind != WorldObjectKind.Aircraft
                || !record.Scope.Equals(new WorldScope(session.SessionId, session.MatchId))) return false;
            var actor = WorldActorState.Deserialize(record.Payload);
            var player = session.GetPlayer(record.Owner);
            // Authoritative retirement is terminal too: its unordered delivery can
            // overtake the last Alive=false/damage record and tombstone that record.
            if (actor == null || (actor.Alive && !retired) || actor.Motion.PlayerId != record.Owner
                || player == null || player.LifeId != record.Life) return false;
            session.EndPlayerLife(record.Owner);
            // Spawning restores revalidate this scoped life in PluginRunner's
            // continuation before attaching controls, even if this view is already
            // stamped applied and never invokes this terminal branch again.
            if (record.Owner == session.LocalPeerId && session.StateMachine.CurrentState == Core.GameState.InGame)
                localLoss?.Invoke(record.Life);
            return true;
        }

        private void BindDamage(ulong id, Target target)
        {
            if (target == null) return;
            Component root = target.GetComponentInParent<UniAircraft>();
            if (root == null) root = target.GetComponentInParent<JVehicle2>();
            if (root == null) root = target;
            if (_damageBodies.TryGetValue(id, out var old) && old.Root != null
                && ReferenceEquals(old.Root, root) && ReferenceEquals(old.Target, target)) return;
            if (old != null)
                foreach (var part in old.Parts)
                {
                    if (!ReferenceEquals(part.Damage, null)) _damageParts.Remove(part.Damage);
                    if (!ReferenceEquals(part.Wing, null)) _damageWings.Remove(part.Wing);
                }
            var parts = root.GetComponentsInChildren<Damageable>(true);
            if (parts.Length == 0 || parts.Length > 256)
                throw new InvalidOperationException("Unsupported damage hierarchy: " + parts.Length + " parts on " + root.name);
            var body = new DamageBody { Actor = id, Root = root, Target = target, RecordId = old?.RecordId ?? 0, CreatedFrame = Time.frameCount,
                LastState = old?.LastState,
                RestorePending = _session.IsHost && old != null, LastAttacker = old?.LastAttacker ?? 0,
                LastWeapon = old?.LastWeapon, LastHitAt = old?.LastHitAt ?? 0,
                LastAiAttackerName = old?.LastAiAttackerName,
                LastAiWeapon = old?.LastAiWeapon,
                LastAiHitAt = old?.LastAiHitAt ?? 0,
                HasAiHit = old?.HasAiHit ?? false,
                TookCombatDamage = old?.TookCombatDamage ?? false,
                WasCriticallyDamaged = old?.WasCriticallyDamaged ?? false,
                RecentAttackers = old?.RecentAttackers };
            if (root is UniAircraft aircraft)
            {
                body.Primary = aircraft.Damage;
                ApplyOnlineCombatSettings(aircraft);
            }
            else if (root is JVehicle2 vehicle)
                body.Primary = parts.FirstOrDefault(d => ReferenceEquals(d, vehicle.Damage));
            body.Parts = parts.Select(d => new DamagePart { Body = body, Damage = d,
                InitialMaxHp = d.MaxHitpoints,
                Key = PartKey(root.transform, d.transform) + "#" + Array.IndexOf(d.GetComponents<Damageable>(), d),
                Wing = d.GetComponent<WingDamage>() }).OrderBy(p => p.Key, StringComparer.Ordinal).ToArray();
            body.ByKey = new Dictionary<string, DamagePart>();
            for (ushort i = 0; i < body.Parts.Length; i++)
            {
                var part = body.Parts[i]; part.Index = i; part.WasWing = part.Wing != null;
                body.ByKey.Add(part.Key, part); _damageParts[part.Damage] = part;
                if (part.Wing != null) _damageWings[part.Wing] = part;
            }
            _damageBodies[id] = body;
        }

        private void ForgetDamage(ulong actor)
        {
            if (!_damageBodies.TryGetValue(actor, out var body)) return;
            _damageBodies.Remove(actor);
            foreach (var part in body.Parts)
            {
                if (!ReferenceEquals(part.Damage, null)) _damageParts.Remove(part.Damage);
                if (!ReferenceEquals(part.Wing, null)) _damageWings.Remove(part.Wing);
            }
            if (_session.IsHost && body.RecordId != 0) World.Remove(Scope, body.RecordId);
        }

        private static string PartKey(Transform root, Transform part)
        {
            // Cache before any detach changes sibling ordinals. Names alone are not unique.
            var path = new List<string>();
            while (part != root && part != null)
            { path.Add(part.name + "[" + part.GetSiblingIndex() + "]"); part = part.parent; }
            path.Reverse();
            return string.Join("/", path);
        }

        private bool ApplyNativeDamage(Damageable damage, DamageSource source, bool explosion)
        {
            if (!Active) return true;
            if (!ReferenceEquals(damage, null) && _damageParts.TryGetValue(damage, out var restoringPart)
                && World.Objects.TryGetValue(restoringPart.Body.Actor, out var restoringActor)
                && IsNativeActorRestoring(restoringActor.Owner)) return false;
            if (_session.IsHost)
            {
                if (WorldCombatPatch.InRemoteContact) return false;
                if (_damageParts.TryGetValue(damage, out var victimPart) && World.Objects.TryGetValue(victimPart.Body.Actor, out var victim))
                {
                    ulong attacker = ResolveAttackerPeer(source.SourceTarget);
                    if (victim.Kind == WorldObjectKind.Aircraft && _session.ShouldSuppressFriendlyPlayerDamage(attacker, victim.Owner))
                    {
                        if (source.IsCausedByWeapon && attacker != 0 && attacker != victim.Owner)
                            _scores?.RecordFriendlyFireHit(attacker, victim.Id);
                        return false;
                    }
                    if (source.IsCausedByWeapon && attacker != 0 && attacker != victim.Owner)
                    {
                        bool friendlyHit = victim.Kind == WorldObjectKind.Aircraft
                            && _session.ShouldTreatPlayerKillAsFriendly(attacker, victim.Owner);
                        if (friendlyHit)
                        {
                            _scores?.RecordFriendlyFireHit(attacker, victim.Id);
                        }
                        else
                        {
                            string resolvedWeapon = ResolveTrackedWeapon(
                                victimPart.Body.LastAttacker, victimPart.Body.LastWeapon,
                                _inputs.HostTime - victimPart.Body.LastHitAt,
                                attacker, source.Weapon);
                            victimPart.Body.LastAttacker = attacker;
                            victimPart.Body.LastWeapon = resolvedWeapon;
                            victimPart.Body.LastHitAt = _inputs.HostTime;
                            victimPart.Body.TookCombatDamage = true;
                            if (victimPart.Body.RecentAttackers == null)
                                victimPart.Body.RecentAttackers = new Dictionary<ulong, double>(4);
                            victimPart.Body.RecentAttackers[attacker] = _inputs.HostTime;

                            if (victim.Kind == WorldObjectKind.Aircraft)
                            {
                                float hpRatio = ReadBodyHpRatio(victimPart.Body);
                                Airmanship.RecordActivity(victim.Owner, victim.Life, combatDamage: true, hpRatio: hpRatio);
                            }
                            var attackerPlayer = _session.GetPlayer(attacker);
                            if (attackerPlayer != null && attackerPlayer.LifeId != 0)
                                Airmanship.RecordActivity(attacker, attackerPlayer.LifeId);

                            if (victim.Owner == _session.LocalPeerId) LocalDamageConfirmed?.Invoke(attacker, resolvedWeapon);
                        }
                    }
                    else if (source.IsCausedByWeapon && victim.Kind == WorldObjectKind.Aircraft)
                    {
                        // AI / SAM / flak weapon hit on a player aircraft counts as real combat damage
                        // (so ejecting safely after AI flak still awards Pilot Survived instead of Healthy Bailout,
                        // and dying to AI fire / SAM critical burn is attributed to the AI rather than -50 Self-Crash).
                        victimPart.Body.TookCombatDamage = true;
                        if (attacker == 0 && !ReferenceEquals(source.SourceTarget, victimPart.Body.Target))
                        {
                            string aiName = ResolveAiAttackerName(source.SourceTarget);
                            double sinceAi = victimPart.Body.HasAiHit
                                ? _inputs.HostTime - victimPart.Body.LastAiHitAt
                                : double.PositiveInfinity;
                            string aiWeapon = ResolveTrackedWeapon(1, victimPart.Body.LastAiWeapon, sinceAi, 1, source.Weapon);
                            if (!string.IsNullOrEmpty(aiName))
                                victimPart.Body.LastAiAttackerName = aiName;
                            if (!string.IsNullOrEmpty(aiWeapon))
                                victimPart.Body.LastAiWeapon = aiWeapon;
                            victimPart.Body.LastAiHitAt = _inputs.HostTime;
                            victimPart.Body.HasAiHit = true;
                        }
                        Airmanship.RecordActivity(victim.Owner, victim.Life, combatDamage: true, hpRatio: ReadBodyHpRatio(victimPart.Body));
                    }
                }
                return true;
            }
            if (source.IsCausedByWeapon || damage == null) return false;
            if (_damageParts.TryGetValue(damage, out var part)
                && World.Objects.TryGetValue(part.Body.Actor, out var actor)
                && actor.Kind == WorldObjectKind.Aircraft && actor.Owner == _session.LocalPeerId
                && actor.Life == _session.GetLocalPlayer()?.LifeId)
                SubmitEnvironmentDamage(part, Math.Min(Math.Max(0, source.Damage), damage.MaxHitpoints * 2), false);
            return false;
        }

        private bool AllowPlayerCombatHit(Target attacker, Target victim)
        {
            if (!Active || !_session.IsHost || attacker == null || victim == null || ReferenceEquals(attacker, victim))
                return false;
            ulong attackerPeer = ResolveAttackerPeer(attacker);
            ulong victimPeer = ResolveAttackerPeer(victim);
            if (attackerPeer == 0 || victimPeer == 0 || attackerPeer == victimPeer)
                return false;
            return !_session.ShouldSuppressFriendlyPlayerDamage(attackerPeer, victimPeer)
                && !_session.ShouldTreatPlayerKillAsFriendly(attackerPeer, victimPeer);
        }

        private bool IsRemotePlayerContact(Component native)
        {
            if (!Active || !_session.IsHost || native == null) return false;
            var aircraft = native as UniAircraft ?? native.GetComponentInParent<UniAircraft>();
            if (aircraft == null || !_remotes.IsRemoteTarget(aircraft.Target)) return false;
            // Pilotless ejected husks are no longer owner-simulated; let host physics finish them.
            if (aircraft.ArePilotsEjected) return false;
            return true;
        }

        private bool DetachNativePart(WingDamage wing)
        {
            if (!Active || _session.IsHost || DamagePatch.NetworkDamageDepth > 0) return true;
            if (_damageWings.TryGetValue(wing, out var part)
                && World.Objects.TryGetValue(part.Body.Actor, out var actor)
                && actor.Owner == _session.LocalPeerId && actor.Life == _session.GetLocalPlayer()?.LifeId)
                SubmitEnvironmentDamage(part, 0, true);
            return false;
        }

        private void SubmitEnvironmentDamage(DamagePart part, int damage, bool detach)
        {
            var w = PacketWriter.Acquire();
            w.Write(part.Body.Actor); w.Write(part.Key); w.Write(damage); w.Write(detach);
            _inputs.Submit(WorldInputKind.EnvironmentalHit, w.ToArray());
        }

        private void AcceptEnvironmentDamage(ulong peer, WorldInput input)
        {
            var r = PacketReader.Acquire(input.Payload);
            try
            {
                ulong id = r.ReadUInt64(); string key = r.ReadString(); int amount = r.ReadInt32(); bool detach = r.ReadBoolean();
                if (r.Position != r.Length || !World.Objects.TryGetValue(id, out var actor) || actor.Owner != peer
                    || actor.Life != input.Life || actor.Kind != WorldObjectKind.Aircraft
                    || !_damageBodies.TryGetValue(id, out var body) || !body.ByKey.TryGetValue(key, out var part)
                    || part.Damage == null || amount < 0 || amount > part.Damage.MaxHitpoints * 2)
                { _inputs.Reject(peer, input, WorldInputRejection.Invalid); return; }
                if (detach) { if (part.Wing != null) part.Wing.DestroyWing(); }
                else part.Damage.ApplyDamageFromImpact(new DamageSource(amount, int.MaxValue, 0, 0,
                    ResolveTarget(id), null, part.Damage.transform.position, false, "World"));
            }
            catch (System.IO.IOException) { _inputs.Reject(peer, input, WorldInputRejection.Invalid); }
            catch (FormatException) { _inputs.Reject(peer, input, WorldInputRejection.Invalid); }
            finally { r.Release(); }
        }

        private void CaptureDamage()
        {
            if (_damageBodies.Count == 0) return;
            _damageBodyScratch.Clear();
            foreach (var body in _damageBodies.Values)
                _damageBodyScratch.Add(body);
            for (int i = 0; i < _damageBodyScratch.Count; i++)
                CaptureDamage(_damageBodyScratch[i]);
            _damageBodyScratch.Clear();
        }

        private void CaptureDamage(DamageBody body, Damageable destroyedPrimary = null)
        {
            bool terminal = !ReferenceEquals(destroyedPrimary, null)
                && ReferenceEquals(body.Primary, destroyedPrimary) && destroyedPrimary.IsDestroyed;
            // Only the verified primary callback may outlive its native root or
            // precede Start. A missing replica still needs its canonical state.
            if (!terminal && (body.Root == null || body.RestorePending || Time.frameCount <= body.CreatedFrame)) return;
            if (!World.Objects.TryGetValue(body.Actor, out var actor)) return;
            if (!terminal && actor.Kind == WorldObjectKind.Aircraft && IsNativeActorRestorePending(actor.Owner)) return;
            bool primaryDestroyed = !ReferenceEquals(body.Primary, null) && body.Primary.IsDestroyed;
            if (!terminal && !primaryDestroyed && body.Root is UniAircraft critAircraft && critAircraft.IsCriticallyDamaged)
                body.WasCriticallyDamaged = true;

            // Fast zero-allocation dirty check for unchanged bodies (eliminates ~730/s
            // Deserialize + Serialize + SequenceEqual passes on quiet campaign units).
            if (!terminal && body.HasCaptured && body.RecordId != 0 && World.Objects.ContainsKey(body.RecordId)
                && body.LastDamageState != null && primaryDestroyed == body.LastPrimaryDestroyed)
            {
                bool dirty = false;
                var prev = body.LastDamageState;
                ulong atk = prev.Attacker;
                ulong atkPeer = prev.AttackerPeer;
                string wpn = prev.Weapon;
                var rootTransform = body.Root.transform;
                for (int i = 0; i < body.Parts.Length; i++)
                {
                    var part = body.Parts[i];
                    var damage = part.Damage;
                    bool readable = damage != null;
                    int hp = readable ? damage.HitPoints : 0;
                    bool destroyed = readable ? damage.IsDestroyed : true;
                    bool detached = part.WasWing && (part.Wing == null || !part.Wing.transform.IsChildOf(rootTransform));
                    if (hp != part.LastHp || destroyed != part.LastDestroyed || detached != part.LastDetached)
                    { dirty = true; break; }
                    if (readable && damage.MostRecentDamage.IsCausedByWeapon)
                    {
                        ulong hitAtk = ResolveTargetId(damage.MostRecentDamage.SourceTarget);
                        ulong hitPeer = ResolveAttackerPeer(damage.MostRecentDamage.SourceTarget);
                        atk = hitAtk;
                        atkPeer = hitPeer;
                        wpn = ResolveTrackedWeapon(body.LastAttacker, body.LastWeapon, _inputs.HostTime - body.LastHitAt,
                            hitPeer, damage.MostRecentDamage.Weapon);
                    }
                }
                if (!dirty && atk == prev.Attacker && atkPeer == prev.AttackerPeer
                    && string.Equals(wpn ?? "", prev.Weapon ?? "", StringComparison.Ordinal))
                    return;
            }

            var accepted = body.LastDamageState ?? WorldDamageState.Deserialize(body.LastState);
            var previous = terminal || primaryDestroyed ? accepted : null;
            // Restoring surviving HP does not replay the original native hit.
            // Preserve its accepted attribution until a real native weapon hit
            // supplies newer metadata; reconstruction alone is not new damage.
            var state = new WorldDamageState { Actor = body.Actor, Parts = new WorldDamageState.Part[body.Parts.Length],
                Attacker = accepted?.Attacker ?? 0, AttackerPeer = accepted?.AttackerPeer ?? 0, Weapon = accepted?.Weapon ?? "" };
            if (primaryDestroyed)
                state.AircraftDestructionReason = previous?.AircraftDestructionReason ?? WorldDamageState.NoAircraftDestructionReason;
            // DestroyedBy is a managed field getter. The verified primary event
            // follows native Destroy, so use the cached wrapper without Unity's
            // fake-null check or any hierarchy/transform access.
            if (terminal && body.Root is UniAircraft aircraft)
            {
                byte reason = (byte)aircraft.DestroyedBy;
                if (WorldDamageState.IsAircraftDestructionReason(reason)) state.AircraftDestructionReason = reason;
            }
            for (int i = 0; i < body.Parts.Length; i++)
            {
                var part = body.Parts[i]; var damage = part.Damage;
                WorldDamageState.Part saved = null;
                if (previous != null && previous.Parts != null)
                {
                    if (i < previous.Parts.Length && previous.Parts[i].Key == part.Key) saved = previous.Parts[i];
                    else
                    {
                        for (int j = 0; j < previous.Parts.Length; j++)
                            if (previous.Parts[j].Key == part.Key) { saved = previous.Parts[j]; break; }
                    }
                }
                // OnAnythingDestroyed runs after the native Destroy request.
                // These cached Damageable properties are managed fields, even
                // when Unity's overloaded null test reports a dead object. Do
                // not query transforms/hierarchy anywhere on this terminal path.
                bool readable = terminal ? !ReferenceEquals(damage, null) : damage != null;
                int hp = readable ? damage.HitPoints : saved?.Hp ?? 0;
                bool destroyed = readable ? damage.IsDestroyed : terminal ? saved?.Destroyed ?? false : true;
                bool detached = part.WasWing && (terminal ? saved?.Detached ?? false
                    : part.Wing == null || !part.Wing.transform.IsChildOf(body.Root.transform));
                state.Parts[i] = new WorldDamageState.Part { Key = part.Key, Hp = hp, Destroyed = destroyed, Detached = detached };
                if (readable && damage.MostRecentDamage.IsCausedByWeapon)
                {
                    ulong hitPeer = ResolveAttackerPeer(damage.MostRecentDamage.SourceTarget);
                    state.Attacker = ResolveTargetId(damage.MostRecentDamage.SourceTarget);
                    state.AttackerPeer = hitPeer;
                    state.Weapon = ResolveTrackedWeapon(body.LastAttacker, body.LastWeapon, _inputs.HostTime - body.LastHitAt,
                        hitPeer, damage.MostRecentDamage.Weapon);
                }
            }
            byte[] payload = state.Serialize();
            bool unchanged = body.LastState != null && body.LastState.Length == payload.Length;
            if (unchanged)
            {
                for (int i = 0; i < payload.Length; i++)
                    if (body.LastState[i] != payload[i]) { unchanged = false; break; }
            }
            // Cache observed part values even when payload matches (e.g., first pass after restore).
            body.LastDamageState = state;
            body.LastPrimaryDestroyed = primaryDestroyed;
            body.HasCaptured = true;
            for (int i = 0; i < body.Parts.Length; i++)
            {
                body.Parts[i].LastHp = state.Parts[i].Hp;
                body.Parts[i].LastDestroyed = state.Parts[i].Destroyed;
                body.Parts[i].LastDetached = state.Parts[i].Detached;
            }
            if (unchanged) return;
            body.LastState = payload;
            // Damage records are queued reliably by WorldSyncChannel.OnChanged.
            if (body.RecordId == 0)
                body.RecordId = World.CreateOwned(WorldObjectKind.Damage, actor.Owner, actor.Life, actor.Archetype, payload, cachedParsed: state).Id;
            else if (World.Objects.ContainsKey(body.RecordId))
                World.UpdateOwned(body.RecordId, payload, cachedParsed: state);
        }

        private bool ApplyDamageState(View view)
        {
            var state = view.Record.CachedParsed as WorldDamageState;
            if (state == null)
            {
                state = WorldDamageState.Deserialize(view.Record.Payload);
                if (state != null) view.Record.CachedParsed = state;
            }
            if (state == null) return false;
            if (!World.Objects.TryGetValue(state.Actor, out var actor)) return World.IsRetired(state.Actor);
            if (actor.Life != view.Record.Life || actor.Owner != view.Record.Owner) return false;
            if ((!_damageBodies.TryGetValue(state.Actor, out var existing) || existing.Root == null)
                && actor.Kind == WorldObjectKind.Aircraft && actor.Owner == _session.LocalPeerId)
                TryBindLocalDamageBody(actor);
            if (!_damageBodies.TryGetValue(state.Actor, out var body) || body.Root == null)
            {
                // A destroyed actor intentionally has no live native replica on late entry.
                // Its final authoritative record still prevents resurrecting it.
                if (actor.Kind == WorldObjectKind.Vehicle || actor.Kind == WorldObjectKind.CampaignAircraft)
                {
                    CampaignEntityStatePacket entity;
                    if (actor.CachedParsed is CampaignEntityStatePacket cachedCamp) entity = cachedCamp;
                    else
                    {
                        entity = PacketSerializer.DeserializeCampaignEntityState(actor.Payload);
                        if (entity.EntityId != 0) actor.CachedParsed = entity;
                    }
                    return entity.EntityId != 0 && !entity.IsAlive;
                }
                if (actor.Kind == WorldObjectKind.Aircraft)
                {
                    var cachedActor = actor.CachedParsed as WorldActorState ?? WorldActorState.Deserialize(actor.Payload);
                    if (cachedActor != null && actor.CachedParsed == null) actor.CachedParsed = cachedActor;
                    return cachedActor?.Alive == false;
                }
                return false;
            }
            // WingDamage.Start binds its aircraft/rigidbody. Detaching during the spawn frame
            // otherwise unparents half the part before native DestroyWing throws.
            if (Time.frameCount <= body.CreatedFrame) return false;
            // Native replacement invalidates the shared application receipt, not
            // the canonical one-shot notification watermark for this version.
            if (!ReferenceEquals(view.Native, body.Root)) view.Native = body.Root;
            if (state.Parts.Length != body.Parts.Length)
                throw new InvalidOperationException("Damage hierarchy differs for " + view.Record.Archetype);
            bool terminalPrimary = false;
            for (int i = 0; i < state.Parts.Length; i++)
            {
                var p = state.Parts[i];
                if (!body.ByKey.TryGetValue(p.Key, out var boundPart))
                    throw new InvalidOperationException("Damage hierarchy differs for " + view.Record.Archetype);
                if (!terminalPrimary && !ReferenceEquals(body.Primary, null) && p.Destroyed && !p.Detached
                    && ReferenceEquals(boundPart.Damage, body.Primary))
                    terminalPrimary = true;
            }
            if (!_session.IsHost) body.RecordId = view.Record.Id;
            bool matches = DamageMatches(body, state, terminalPrimary, out bool rebuildRequired);
            if (!matches) MarkNativeMismatch(view);
            // A terminal primary always reaches native destruction, including
            // an ejected owner hull with missing parts. Living inverse damage
            // requires native reconstruction: HP assignment cannot undo callbacks.
            if (rebuildRequired && !terminalPrimary)
            {
                if (actor.Kind == WorldObjectKind.Aircraft)
                {
                    if (WorldActorState.Deserialize(actor.Payload)?.Alive != true) return false;
                    if (actor.Owner == _session.LocalPeerId)
                    {
                        RebuildLivingLocalAircraft?.Invoke(actor, body.Root as UniAircraft);
                        return false;
                    }
                    _remotes.RemovePeerForLife(actor.Owner, actor.Life);
                    view.Native = null;
                }
                else if (actor.Kind == WorldObjectKind.Vehicle || actor.Kind == WorldObjectKind.CampaignAircraft)
                {
                    var entity = PacketSerializer.DeserializeCampaignEntityState(actor.Payload);
                    if (entity.EntityId != 0 && entity.IsAlive) RebuildLivingCampaignBody?.Invoke(actor);
                }
                return false;
            }
            if (matches)
            {
                if (view.AppliedVersion != view.Record.Version && actor.Owner == _session.LocalPeerId && state.Attacker != 0)
                    LocalDamageConfirmed?.Invoke(state.AttackerPeer, state.Weapon);
                view.AppliedVersion = view.Record.Version;
                return true;
            }
            DamagePatch.NetworkDamageDepth++;
            try
            {
                // A preceding part impact/detachment can mirror lethal damage
                // into the primary. Install its canonical presentation before
                // any native mutation, but only for a verified terminal primary.
                if (terminalPrimary && body.Primary != null && !body.Primary.IsDestroyed && body.Root is UniAircraft aircraft
                    && WorldDamageState.IsAircraftDestructionReason(state.AircraftDestructionReason))
                {
                    if (AircraftDestroyedBy == null) throw new InvalidOperationException("Native aircraft destruction reason field missing");
                    AircraftDestroyedBy.SetValue(aircraft, (UniAircraft.DestructionReason)state.AircraftDestructionReason);
                }
                // Destruction invokes native events and mirrors. Apply the complete HP state afterward.
                foreach (var snapshot in state.Parts)
                {
                    var part = body.ByKey[snapshot.Key];
                    if (snapshot.Detached && part.Wing != null && body.Root != null && part.Wing.transform.IsChildOf(body.Root.transform))
                        part.Wing.DestroyWing();
                    if (snapshot.Destroyed && part.Damage != null && !part.Damage.IsDestroyed
                        && (!snapshot.Detached || !ReferenceEquals(part.Damage, body.Primary)))
                    {
                        var d = part.Damage;
                        bool invincible = d.IsInvincible; float multiplier = d.DifficultyMultiplier;
                        d.IsInvincible = false; d.DifficultyMultiplier = 1;
                        try
                        {
                            d.ApplyDamageFromImpact(new DamageSource(Math.Max(1, d.HitPoints + 1), int.MaxValue, 0, 0,
                                ResolveTarget(state.Attacker), null, d.transform.position, state.Attacker != 0, state.Weapon ?? "World"));
                        }
                        finally { if (d != null) { d.IsInvincible = invincible; d.DifficultyMultiplier = multiplier; } }
                    }
                }
                foreach (var snapshot in state.Parts)
                {
                    var damage = body.ByKey[snapshot.Key].Damage;
                    if (damage != null) damage.HitPoints = snapshot.Hp;
                }
            }
            finally { DamagePatch.NetworkDamageDepth--; }
            if (!DamageMatches(body, state, terminalPrimary, out _)) return false;
            if (view.AppliedVersion != view.Record.Version && actor.Owner == _session.LocalPeerId && state.Attacker != 0)
                LocalDamageConfirmed?.Invoke(state.AttackerPeer, state.Weapon);
            view.AppliedVersion = view.Record.Version;
            return true;
        }

        private static bool DamageMatches(DamageBody body, WorldDamageState state, bool terminalPrimary, out bool rebuildRequired)
        {
            rebuildRequired = false;
            // The primary callback may destroy the entire Unity hierarchy in the
            // same call. Only verified managed primary/reason fields are safe
            // to read afterwards; do not touch a fake-null root's transforms.
            if (terminalPrimary && !ReferenceEquals(body.Primary, null) && body.Primary.IsDestroyed)
                return !WorldDamageState.IsAircraftDestructionReason(state.AircraftDestructionReason)
                    || (body.Root is UniAircraft ended && (byte)ended.DestroyedBy == state.AircraftDestructionReason);
            if (body.Root == null) { rebuildRequired = true; return false; }
            bool matches = true;
            foreach (var snapshot in state.Parts)
            {
                var part = body.ByKey[snapshot.Key];
                bool attached = part.WasWing && part.Wing != null && part.Wing.transform.IsChildOf(body.Root.transform);
                if (part.WasWing && !snapshot.Detached && !attached) { rebuildRequired = true; matches = false; }
                if (part.Damage == null && !snapshot.Destroyed && !snapshot.Detached) { rebuildRequired = true; matches = false; }
                if (part.Damage != null && part.Damage.IsDestroyed && !snapshot.Destroyed) rebuildRequired = true;
                if (part.Damage != null && (part.Damage.HitPoints != snapshot.Hp || part.Damage.IsDestroyed != snapshot.Destroyed)) matches = false;
                if (part.WasWing && attached == snapshot.Detached) matches = false;
            }
            return matches;
        }

        private void StepRemoteCriticalDamage(float deltaTime)
        {
            if (!_session.IsHost || _playerObjects.Count <= 1) return;
            _criticalDamagePeerScratch.Clear();
            foreach (ulong peer in _playerObjects.Keys)
                if (peer != _session.LocalPeerId) _criticalDamagePeerScratch.Add(peer);
            for (int i = 0; i < _criticalDamagePeerScratch.Count; i++)
            {
                var aircraft = _remotes.GetAircraft(_criticalDamagePeerScratch[i]);
                if (aircraft != null && !aircraft.enabled && aircraft.IsCriticallyDamaged && !aircraft.Damage.IsDestroyed)
                    DestroyRandomParts.Invoke(aircraft, new object[] { deltaTime });
            }
            _criticalDamagePeerScratch.Clear();
        }

        private ulong ResolveAttackerPeer(Target source)
        {
            ulong actor = ResolveTargetId(source);
            return _actorOwners.TryGetValue(actor, out ulong peer) ? peer : 0;
        }

        internal ulong ResolveCampaignAttackerPeer(Target source)
        {
            if (!Active || !_session.IsHost || !Scope.Equals(new WorldScope(_session.SessionId, _session.MatchId))) return 0;
            // Resolve against retained canonical identity/ownership, never the
            // currently flying replica. Retirement keeps this mapping for weapons
            // already in flight; match reset clears it. Campaign actors map to 0.
            ulong peer = ResolveAttackerPeer(source);
            return _session.GetPlayer(peer) != null ? peer : 0;
        }

        private void OnAuthoritativeDestruction(DestroyedEvent destroyed)
        {
            if (!Active || !_session.IsHost || !Scope.Equals(new WorldScope(_session.SessionId, _session.MatchId))
                || ReferenceEquals(destroyed.Destroyed, null) || !_damageParts.TryGetValue(destroyed.Destroyed, out var part)
                || !ReferenceEquals(part.Body.Primary, destroyed.Destroyed) || !destroyed.Destroyed.IsDestroyed
                || !World.Objects.TryGetValue(part.Body.Actor, out var actor) || actor.Kind != WorldObjectKind.Aircraft
                || _session.GetPlayer(actor.Owner)?.LifeId != actor.Life) return;
            // Capture even if ejection already reported this life. Death/score
            // deduplication must not suppress the later native hull destruction.
            CaptureDamage(part.Body, destroyed.Destroyed);
            PublishPlayerDeath(part.Body, destroyed.DamageSource);
        }

        internal static bool IsGenericSecondaryWeapon(string weapon)
        {
            return string.IsNullOrEmpty(weapon)
                || string.Equals(weapon, "Fire", StringComparison.OrdinalIgnoreCase)
                || string.Equals(weapon, "World", StringComparison.OrdinalIgnoreCase)
                || string.Equals(weapon, "Ground", StringComparison.OrdinalIgnoreCase)
                || string.Equals(weapon, "Water", StringComparison.OrdinalIgnoreCase)
                || string.Equals(weapon, "Terrain", StringComparison.OrdinalIgnoreCase)
                || string.Equals(weapon, "Unknown", StringComparison.OrdinalIgnoreCase);
        }

        internal static string ResolveTrackedWeapon(
            ulong previousAttacker, string previousWeapon, double secondsSincePreviousHit,
            ulong newAttacker, string newWeapon, double attributionWindowSeconds = 8.0)
        {
            if (IsGenericSecondaryWeapon(newWeapon)
                && previousAttacker != 0
                && (newAttacker == 0 || newAttacker == previousAttacker)
                && secondsSincePreviousHit >= 0 && secondsSincePreviousHit <= attributionWindowSeconds
                && !IsGenericSecondaryWeapon(previousWeapon))
            {
                return previousWeapon;
            }
            return newWeapon;
        }

        internal const double StandardAttributionWindowSeconds = 8.0;
        internal const double CriticalBurnAttributionWindowSeconds = 30.0;

        private static string ResolveAiAttackerName(Target sourceTarget)
        {
            if (ReferenceEquals(sourceTarget, null)) return null;
            if (!string.IsNullOrWhiteSpace(sourceTarget.DataName))
                return sourceTarget.DataName.Trim();
            if (sourceTarget != null && !string.IsNullOrWhiteSpace(sourceTarget.name))
                return sourceTarget.name.Trim();
            return null;
        }

        internal static void ResolvePlayerDeathAttribution(
            ulong victimPeer,
            ulong rawDirectAttackerPeer,
            bool directAttackerIsValidPlayer,
            string sourceWeapon,
            bool sourceIsWeapon,
            string sourceAiName,
            ulong lastPlayerAttacker,
            bool lastPlayerIsValid,
            string lastPlayerWeapon,
            double sinceLastPlayerHit,
            bool hasAiHit,
            string lastAiAttackerName,
            string lastAiWeapon,
            double sinceLastAiHit,
            bool wasCriticallyDamaged,
            out ulong killerId,
            out string weaponName,
            out string reason)
        {
            double window = wasCriticallyDamaged ? CriticalBurnAttributionWindowSeconds : StandardAttributionWindowSeconds;
            bool selfWeaponHit = rawDirectAttackerPeer == victimPeer;
            ulong directKiller = (rawDirectAttackerPeer != 0 && !selfWeaponHit && directAttackerIsValidPlayer)
                ? rawDirectAttackerPeer : 0;

            bool hasValidRecentPlayer = lastPlayerAttacker != 0
                && lastPlayerAttacker != victimPeer
                && lastPlayerIsValid
                && sinceLastPlayerHit >= 0
                && sinceLastPlayerHit <= window;

            bool hasDirectAiFatal = !selfWeaponHit
                && directKiller == 0
                && (sourceIsWeapon || !string.IsNullOrEmpty(sourceAiName) || !IsGenericSecondaryWeapon(sourceWeapon));
            bool hasRecentAiHit = hasAiHit
                && (!string.IsNullOrEmpty(lastAiAttackerName) || !string.IsNullOrEmpty(lastAiWeapon))
                && sinceLastAiHit >= 0
                && sinceLastAiHit <= window;

            if (directKiller != 0)
            {
                string resolved = ResolveTrackedWeapon(lastPlayerAttacker, lastPlayerWeapon, sinceLastPlayerHit,
                    directKiller, sourceWeapon, window);
                killerId = directKiller;
                weaponName = string.IsNullOrEmpty(resolved) ? "World" : resolved;
                reason = "killed";
                return;
            }

            // If a human player recently damaged (or critically lit) this aircraft, credit them
            // unless a direct AI weapon hit or a more recent AI hit was actually responsible.
            bool aiHitMoreRecent = hasRecentAiHit && (!hasValidRecentPlayer || sinceLastAiHit < sinceLastPlayerHit);
            if (hasValidRecentPlayer && !(sourceIsWeapon && !selfWeaponHit) && !aiHitMoreRecent)
            {
                string resolved = ResolveTrackedWeapon(lastPlayerAttacker, lastPlayerWeapon, sinceLastPlayerHit,
                    0, sourceWeapon, window);
                if (IsGenericSecondaryWeapon(resolved) && !IsGenericSecondaryWeapon(lastPlayerWeapon))
                    resolved = lastPlayerWeapon;
                else if (string.IsNullOrEmpty(resolved))
                    resolved = lastPlayerWeapon;
                killerId = lastPlayerAttacker;
                weaponName = string.IsNullOrEmpty(resolved) ? "World" : resolved;
                reason = "killed";
                return;
            }

            if (hasDirectAiFatal || hasRecentAiHit)
            {
                string aiName = !string.IsNullOrEmpty(sourceAiName)
                    ? sourceAiName
                    : (!string.IsNullOrEmpty(lastAiAttackerName) ? lastAiAttackerName : "Enemy");
                string aiWeapon = !IsGenericSecondaryWeapon(sourceWeapon)
                    ? sourceWeapon
                    : (!IsGenericSecondaryWeapon(lastAiWeapon)
                        ? lastAiWeapon
                        : (string.IsNullOrEmpty(sourceWeapon) ? "Enemy" : sourceWeapon));
                killerId = 0;
                weaponName = aiWeapon;
                reason = DeathReportPacket.EncodeAiKillReason(aiName);
                return;
            }

            killerId = 0;
            weaponName = string.IsNullOrEmpty(sourceWeapon) ? "World" : sourceWeapon;
            reason = "terrain/self";
        }

        private void PublishPlayerDeath(DamageBody body, DamageSource source)
        {
            if (!World.Objects.TryGetValue(body.Actor, out var actor) || actor.Kind != WorldObjectKind.Aircraft
                || _session.GetPlayer(actor.Owner)?.LifeId != actor.Life || !_reportedDeaths.Add((actor.Owner, actor.Life))) return;
            ulong rawDirectAttacker = ResolveAttackerPeer(source.SourceTarget);
            string sourceAiName = (rawDirectAttacker == 0 && !ReferenceEquals(source.SourceTarget, body.Target))
                ? ResolveAiAttackerName(source.SourceTarget) : null;
            double sinceLastPlayerHit = body.LastAttacker != 0 ? _inputs.HostTime - body.LastHitAt : double.PositiveInfinity;
            double sinceLastAiHit = body.HasAiHit ? _inputs.HostTime - body.LastAiHitAt : double.PositiveInfinity;
            ResolvePlayerDeathAttribution(
                victimPeer: actor.Owner,
                rawDirectAttackerPeer: rawDirectAttacker,
                directAttackerIsValidPlayer: rawDirectAttacker != 0 && _session.GetPlayer(rawDirectAttacker) != null,
                sourceWeapon: source.Weapon,
                sourceIsWeapon: source.IsCausedByWeapon,
                sourceAiName: sourceAiName,
                lastPlayerAttacker: body.LastAttacker,
                lastPlayerIsValid: body.LastAttacker != 0 && _session.GetPlayer(body.LastAttacker) != null,
                lastPlayerWeapon: body.LastWeapon,
                sinceLastPlayerHit: sinceLastPlayerHit,
                hasAiHit: body.HasAiHit,
                lastAiAttackerName: body.LastAiAttackerName,
                lastAiWeapon: body.LastAiWeapon,
                sinceLastAiHit: sinceLastAiHit,
                wasCriticallyDamaged: body.WasCriticallyDamaged,
                out ulong killer,
                out string weapon,
                out string reason);
            AuthoritativeDeath?.Invoke(new DeathReportPacket { VictimId = actor.Owner, LifeId = actor.Life,
                KillerId = killer, WeaponName = weapon, Reason = reason });
            AwardPlayerAssists(body, actor.Owner, killer);
            if (actor.Owner == _session.LocalPeerId)
                LocalAircraftLossConfirmed?.Invoke(actor.Life);
        }

        private void AwardPlayerAssists(DamageBody body, ulong victimPeer, ulong killerPeer)
        {
            if (_scores == null || body?.RecentAttackers == null || body.RecentAttackers.Count == 0) return;
            string victimName = _session.GetPlayer(victimPeer)?.PlayerName ?? $"Player_{victimPeer}";
            double now = _inputs.HostTime;
            foreach (var kvp in body.RecentAttackers)
            {
                ulong assistPeer = kvp.Key;
                if (assistPeer == 0 || assistPeer == victimPeer || assistPeer == killerPeer) continue;
                if (now - kvp.Value > Game.ScorePoints.AssistWindowSeconds) continue;
                if (_session.GetPlayer(assistPeer) == null) continue;
                if (_session.ShouldTreatPlayerKillAsFriendly(assistPeer, victimPeer)) continue;
                _scores.RecordAssist(assistPeer, victimPeer, victimName, Game.ScorePoints.PlayerKillAssist, "Kill Assist");
            }
        }

        internal IEnumerable<ulong> ResolveCampaignAssists(uint entityId, ulong killerPeer)
        {
            if (!Active || !_session.IsHost || !_campaignObjects.TryGetValue(entityId, out ulong objId)
                || !_damageBodies.TryGetValue(objId, out var body) || body.RecentAttackers == null)
                yield break;
            double now = _inputs.HostTime;
            foreach (var kvp in body.RecentAttackers)
            {
                ulong assistPeer = kvp.Key;
                if (assistPeer == 0 || assistPeer == killerPeer) continue;
                if (now - kvp.Value > Game.ScorePoints.AssistWindowSeconds) continue;
                if (_session.GetPlayer(assistPeer) == null) continue;
                yield return assistPeer;
            }
        }

        private static float ReadBodyHpRatio(DamageBody body)
        {
            var primary = body?.Primary;
            if (ReferenceEquals(primary, null) || primary == null || primary.MaxHitpoints <= 0) return 1f;
            return Mathf.Clamp01(primary.HitPoints / (float)primary.MaxHitpoints);
        }

        internal void HandleRemoteDeathReport(DeathReportPacket report)
        {
            if (!Active || !_session.IsHost || report.LifeId == 0) return;
            var victimPlayer = _session.GetPlayer(report.VictimId);
            if (victimPlayer == null || victimPlayer.LifeId != report.LifeId
                || _reportedDeaths.Contains((report.VictimId, report.LifeId))) return;

            WorldRecord actor = null;
            DamageBody body = null;
            bool hasBoundBody = _playerObjects.TryGetValue(report.VictimId, out ulong id)
                && World.Objects.TryGetValue(id, out actor)
                && actor.Life == report.LifeId
                && _damageBodies.TryGetValue(id, out body);

            if (!hasBoundBody)
            {
                // A player can eject or crash before their host replica/damage body
                // finishes binding (or during a rebuild). Confirm the loss
                // authoritatively without trusting any client-claimed killer so
                // IsLossConfirmed never stays permanently false and blocks respawn.
                bool isEjection = DeathReportPacket.IsEjectionReason(report.Reason);
                _reportedDeaths.Add((report.VictimId, report.LifeId));
                AuthoritativeDeath?.Invoke(new DeathReportPacket
                {
                    VictimId = report.VictimId,
                    KillerId = 0,
                    LifeId = report.LifeId,
                    WeaponName = isEjection ? "Ejection" : "World",
                    Reason = isEjection ? DeathReportPacket.ReasonHealthyEjected : "terrain/self"
                });
                if (report.VictimId == _session.LocalPeerId)
                    LocalAircraftLossConfirmed?.Invoke(report.LifeId);
                return;
            }

            if (DeathReportPacket.IsEjectionReason(report.Reason))
            {
                if (body.Primary == null || body.Primary.IsDestroyed)
                {
                    // Hull destruction raced the ejection report before death was
                    // published. Finalize the authoritative death rather than
                    // silently dropping the report and wedging IsLossConfirmed.
                    PublishPlayerDeath(body, default);
                    return;
                }
                ulong forcedKiller = 0;
                double sinceHit = _inputs.HostTime - body.LastHitAt;
                double ejectWindow = body.WasCriticallyDamaged
                    ? CriticalBurnAttributionWindowSeconds
                    : Game.ScorePoints.ForcedEjectionWindowSeconds;
                if (body.LastAttacker != 0
                    && body.LastAttacker != actor.Owner
                    && sinceHit <= ejectWindow
                    && _session.GetPlayer(body.LastAttacker) != null
                    && !_session.ShouldTreatPlayerKillAsFriendly(body.LastAttacker, actor.Owner))
                {
                    forcedKiller = body.LastAttacker;
                }

                bool healthyBailout = forcedKiller == 0
                    && !body.TookCombatDamage
                    && (body.Primary == null || body.Primary.MaxHitpoints <= 0 || body.Primary.HitPoints >= body.Primary.MaxHitpoints);

                report.KillerId = forcedKiller;
                report.Reason = healthyBailout ? DeathReportPacket.ReasonHealthyEjected : DeathReportPacket.ReasonEjected;
                if (forcedKiller != 0)
                    report.WeaponName = !IsGenericSecondaryWeapon(body.LastWeapon) ? body.LastWeapon : "Combat";

                _reportedDeaths.Add((actor.Owner, actor.Life));
                PublishEjectionEffects(body, actor);
                AuthoritativeDeath?.Invoke(report);
                if (forcedKiller != 0) AwardPlayerAssists(body, actor.Owner, forcedKiller);
                if (actor.Owner == _session.LocalPeerId)
                    LocalAircraftLossConfirmed?.Invoke(actor.Life);
                return;
            }
            // Owners may report losing their own aircraft; they never choose the killer.
            // Native host damage (including the recent real attacker) determines the result.
            if (body.Primary != null && !body.Primary.IsDestroyed)
                body.Primary.ApplyDamageFromImpact(new DamageSource(Math.Max(1, body.Primary.HitPoints + 1), int.MaxValue, 0, 0,
                    null, null, body.Primary.transform.position, false, "World"));
            else PublishPlayerDeath(body, default);
        }

        private void PublishEjectionEffects(DamageBody body, WorldRecord actor)
        {
            var motion = WorldActorState.Deserialize(actor.Payload).Motion;
            var aircraft = body.Root as UniAircraft;
            const byte reason = AircraftDestructionVfxPacket.ReasonPilotsEjected;
            if (aircraft != null)
            {
                _origin.LocalToAbsolute(aircraft.transform.position, out motion.PosX, out motion.PosY, out motion.PosZ);
                var rotation = aircraft.transform.rotation;
                motion.RotX = rotation.x; motion.RotY = rotation.y; motion.RotZ = rotation.z; motion.RotW = rotation.w;
            }
            var packet = new AircraftDestructionVfxPacket { SessionId = Scope.Session, MatchId = Scope.Match, LifeId = actor.Life,
                VictimId = actor.Owner, PosX = motion.PosX, PosY = motion.PosY, PosZ = motion.PosZ,
                RotX = motion.RotX, RotY = motion.RotY, RotZ = motion.RotZ, RotW = motion.RotW,
                VelX = motion.VelX, VelY = motion.VelY, VelZ = motion.VelZ, DestructionReason = reason };
            if (actor.Owner != _session.LocalPeerId && aircraft != null)
                _remotes.PlayPeerDeath(actor.Owner, aircraft.transform.position, aircraft.transform.rotation, reason, aircraft.Rigidbody.velocity);
            _connection.BroadcastReliable(PacketSerializer.Serialize(PacketType.AircraftDestructionVfx, PacketSerializer.SerializeAircraftDestructionVfx(packet)));
        }

        // ── Host-validated Airfield Repair & Refuel (Modding API Pillar 5) ──

        internal const double AirfieldRepairCooldownSeconds = 3.0;
        private const double AirfieldRepairTimeoutSeconds = 5.0;
        private readonly Dictionary<ulong, double> _lastAirfieldRepairAt = new Dictionary<ulong, double>();
        // The request owns its lifetime even when the API caller omits the callback.
        internal sealed class AirfieldRepairRequest
        {
            internal WorldScope Scope;
            internal uint Life, Epoch, Sequence;
            internal double Deadline;
            internal Action<bool, string> Callback;
            internal bool IsCurrent(WorldScope scope, PlayerInfo player, double now)
                => Scope.Equals(scope) && player != null && player.IsAlive && !player.IsAwaitingRespawn
                    && Life == player.LifeId && Epoch == player.LoadoutEpoch && now <= Deadline;

            internal bool Matches(WorldInputResult result, bool synchronousHost)
                => result != null && result.Kind == WorldInputKind.AirfieldRepair && Scope.Equals(result.Scope)
                    && Life == result.Life && Epoch == result.LoadoutEpoch && result.Sequence != 0
                    && (Sequence == result.Sequence || (Sequence == 0 && synchronousHost));
        }

        private AirfieldRepairRequest _pendingAirfieldRepair, _refuelAfterRebuild;

        private void ResetAirfieldRepair()
        {
            _lastAirfieldRepairAt.Clear();
            _refuelAfterRebuild = null;
            CompletePendingAirfieldRepair(false, "Airfield repair cancelled");
        }

        private void UpdateAirfieldRepair()
        {
            if (_pendingAirfieldRepair == null && _refuelAfterRebuild == null) return;
            var player = _session.GetLocalPlayer();
            double now = _inputs.HostTime;
            if (_refuelAfterRebuild != null)
            {
                if (!_refuelAfterRebuild.IsCurrent(Scope, player, now)) _refuelAfterRebuild = null;
                else if (LocalRepairPending?.Invoke() != true)
                {
                    _refuelAfterRebuild = null;
                    var current = _localAircraft();
                    if (current != null) RefillAircraftFuel(current);
                }
            }
            if (_pendingAirfieldRepair != null && !_pendingAirfieldRepair.IsCurrent(Scope, player, now))
                CompletePendingAirfieldRepair(false, now > _pendingAirfieldRepair.Deadline
                    ? "Airfield repair request timed out" : "Aircraft life or loadout changed");
        }

        internal bool SubmitAirfieldRepair(Action<bool, string> onResult)
        {
            if (!Active || _session.StateMachine.CurrentState != GameState.InGame)
            {
                InvokeAirfieldRepairCallback(onResult, false, "Multiplayer world is not active");
                return false;
            }
            if (LocalRepairPending?.Invoke() == true || _pendingAirfieldRepair != null)
            {
                InvokeAirfieldRepairCallback(onResult, false, "Aircraft repair already in progress");
                return false;
            }
            var player = _session.GetLocalPlayer();
            var aircraft = _localAircraft();
            if (player == null || player.LifeId == 0 || player.LoadoutEpoch == 0 || !player.IsAlive
                || player.IsAwaitingRespawn || aircraft == null)
            {
                InvokeAirfieldRepairCallback(onResult, false, "No living local aircraft");
                return false;
            }

            byte needsFuelFlag = AircraftNeedsFuel(aircraft) ? (byte)1 : (byte)0;
            var request = new AirfieldRepairRequest
            {
                Scope = Scope, Life = player.LifeId, Epoch = player.LoadoutEpoch, Callback = onResult,
                Deadline = _inputs.HostTime + AirfieldRepairTimeoutSeconds
            };
            _pendingAirfieldRepair = request;
            try
            {
                // The host can complete inline, including a callback that submits a new request.
                request.Sequence = _inputs.Submit(WorldInputKind.AirfieldRepair, new[] { needsFuelFlag });
                return request.Sequence != 0;
            }
            finally
            {
                if (request.Sequence == 0 && ReferenceEquals(_pendingAirfieldRepair, request))
                    CompletePendingAirfieldRepair(false, "Cannot submit airfield repair right now");
            }
        }

        private void OnWorldInputAccepted(WorldInputResult result)
        {
            var request = _pendingAirfieldRepair;
            if (request == null || !request.Matches(result, _session.IsHost)
                || !request.IsCurrent(Scope, _session.GetLocalPlayer(), _inputs.HostTime)) return;

            // If a rebuild has already captured the fuel level, completing the swap
            // restores that sample. Apply this grant once to the verified replacement.
            if (LocalRepairPending?.Invoke() == true)
            {
                request.Deadline = _inputs.HostTime + AirfieldRepairTimeoutSeconds;
                _refuelAfterRebuild = request;
            }
            else
            {
                var local = _localAircraft();
                if (local != null) RefillAircraftFuel(local);
            }
            CompletePendingAirfieldRepair(true, "Aircraft repair and refuel approved");
        }

        private void HandleAirfieldRepairRejected(WorldInputResult result)
        {
            if (_pendingAirfieldRepair?.Matches(result, _session.IsHost) == true)
                CompletePendingAirfieldRepair(false, DescribeAirfieldRepairRejection(result.Reason));
        }

        private void CompletePendingAirfieldRepair(bool success, string message)
        {
            var request = _pendingAirfieldRepair;
            _pendingAirfieldRepair = null;
            InvokeAirfieldRepairCallback(request?.Callback, success, message);
        }

        private static void InvokeAirfieldRepairCallback(Action<bool, string> callback, bool success, string message)
        {
            if (callback == null) return;
            try { callback(success, message); }
            catch (Exception ex) { Log.Warning("API", "Airfield repair callback threw: " + ex.Message); }
        }

        private static string DescribeAirfieldRepairRejection(WorldInputRejection reason)
        {
            switch (reason)
            {
                case WorldInputRejection.NotReady: return "Repair not ready or on cooldown";
                case WorldInputRejection.Invalid: return "Must be stopped on an airfield and require repair or fuel";
                case WorldInputRejection.Life: return "Aircraft life is no longer active";
                case WorldInputRejection.Loadout: return "Aircraft loadout changed";
                case WorldInputRejection.Phase: return "Session is not in flight";
                case WorldInputRejection.NativeFailure: return "Native aircraft repair failed";
                default: return "Airfield repair rejected (" + reason + ")";
            }
        }

        internal static WorldInputRejection ValidateAirfieldRepair(
            WorldScope scope,
            ulong peer,
            PlayerInfo player,
            WorldRecord record,
            WorldInput input,
            string nativeAircraft,
            bool atAirfield,
            bool needsRepair,
            double now,
            double lastRepairAt,
            out WorldActorState actor)
        {
            actor = null;
            if (player == null || record == null || input == null) return WorldInputRejection.NotReady;
            if (!scope.IsValid || !scope.Equals(input.Scope) || !scope.Equals(record.Scope)
                || record.Kind != WorldObjectKind.Aircraft || record.Owner != peer || player.PeerId != peer
                || input.Life == 0 || record.Life != input.Life || player.LifeId != input.Life
                || !player.IsAlive || player.IsAwaitingRespawn)
                return WorldInputRejection.Life;
            actor = WorldActorState.Deserialize(record.Payload);
            if (actor == null || !actor.Alive || actor.Motion.PlayerId != peer || input.LoadoutEpoch == 0
                || actor.LoadoutEpoch != input.LoadoutEpoch || player.LoadoutEpoch != input.LoadoutEpoch)
                return WorldInputRejection.Loadout;
            if (string.IsNullOrWhiteSpace(record.Archetype) || string.IsNullOrWhiteSpace(nativeAircraft)
                || !string.Equals(record.Archetype, nativeAircraft, StringComparison.OrdinalIgnoreCase))
                return WorldInputRejection.NotReady;
            if (input.Payload == null || input.Payload.Length > 1 || (input.Payload.Length == 1 && input.Payload[0] > 1))
                return WorldInputRejection.Invalid;
            if (!double.IsNaN(lastRepairAt) && !double.IsInfinity(lastRepairAt)
                && (double.IsNaN(now) || double.IsInfinity(now) || now - lastRepairAt < AirfieldRepairCooldownSeconds))
                return WorldInputRejection.NotReady;
            var motion = actor.Motion;
            float speed2 = motion.VelX * motion.VelX + motion.VelY * motion.VelY + motion.VelZ * motion.VelZ;
            // Positive comparisons reject NaN/Infinity at the native eligibility boundary.
            if (!motion.IsWeightOnWheels || !(speed2 < 1f) || !(motion.Throttle < 0.05f) || !atAirfield || !needsRepair)
                return WorldInputRejection.Invalid;
            return WorldInputRejection.None;
        }

        private void AcceptAirfieldRepair(ulong peer, WorldInput input)
        {
            var player = _session.GetPlayer(peer);
            var aircraft = GetPlayerAircraft(peer);
            if (player == null || ReferenceEquals(aircraft, null) || aircraft == null
                || !_playerObjects.TryGetValue(peer, out ulong id) || !World.Objects.TryGetValue(id, out var record)
                || !_damageBodies.TryGetValue(id, out var body) || body.Root == null)
            {
                _inputs.Reject(peer, input, WorldInputRejection.NotReady);
                return;
            }

            bool atAirfield = aircraft.AtAirfield != null || Physics.OverlapSphere(
                aircraft.transform.position,
                Mathf.Max(1f, aircraft.Wingspan * 0.5f),
                ~0,
                QueryTriggerInteraction.Collide)
                .Any(c => c.isTrigger && c.GetComponentInParent<StrategicTarget2>()?.Airfield != null);

            bool hasPartDamage = false;
            bool needsRebuild = false;
            var rootTransform = body.Root.transform;
            for (int i = 0; i < body.Parts.Length; i++)
            {
                var part = body.Parts[i];
                bool detached = part.WasWing && (part.Wing == null || !part.Wing.transform.IsChildOf(rootTransform));
                if (detached || part.Damage == null || part.Damage.IsDestroyed)
                {
                    hasPartDamage = true;
                    needsRebuild = true;
                }
                else if (part.Damage.HitPoints < part.Damage.MaxHitpoints)
                {
                    hasPartDamage = true;
                }
            }

            bool clientRequestedRefuel = input.Payload != null && input.Payload.Length == 1 && input.Payload[0] == 1;
            bool localNeedsFuel = peer == _session.LocalPeerId && AircraftNeedsFuel(aircraft);
            bool needsRepair = hasPartDamage || needsRebuild || localNeedsFuel
                || (peer != _session.LocalPeerId && clientRequestedRefuel);

            double now = _inputs.HostTime;
            double lastRepairAt = _lastAirfieldRepairAt.TryGetValue(peer, out double last) ? last : double.NaN;
            var rejection = ValidateAirfieldRepair(
                Scope, peer, player, record, input,
                aircraft.Data?.Name, atAirfield, needsRepair, now, lastRepairAt, out _);
            if (rejection != WorldInputRejection.None)
            {
                _inputs.Reject(peer, input, rejection);
                return;
            }

            try
            {
                ApplyHostAircraftRepair(peer, id, record, aircraft, body, needsRebuild, hasPartDamage);
                _lastAirfieldRepairAt[peer] = now;
                _inputs.Acknowledge(peer, input);
                Log.Info("WORLD-COMBAT", $"Airfield repair accepted peer={peer} life={player.LifeId} rebuild={needsRebuild}");
            }
            catch (Exception ex)
            {
                Log.Warning("WORLD-COMBAT", "Airfield repair failed: " + ex.Message);
                _inputs.Reject(peer, input, WorldInputRejection.NativeFailure);
            }
        }

        private void ApplyHostAircraftRepair(
            ulong peer,
            ulong actorId,
            WorldRecord record,
            UniAircraft aircraft,
            DamageBody body,
            bool needsRebuild,
            bool hasPartDamage)
        {
            if (needsRebuild)
            {
                // Reserve the existing same-life factory before changing canonical HP.
                if (peer == _session.LocalPeerId && RebuildLivingLocalAircraft?.Invoke(record, aircraft) != true)
                    throw new InvalidOperationException("Cannot start same-life aircraft repair");
                ClearCombatDamageAttribution(body);
                var pristine = new WorldDamageState
                {
                    Actor = actorId,
                    Parts = new WorldDamageState.Part[body.Parts.Length],
                    Attacker = 0,
                    AttackerPeer = 0,
                    Weapon = "",
                    AircraftDestructionReason = WorldDamageState.NoAircraftDestructionReason
                };
                for (int i = 0; i < body.Parts.Length; i++)
                {
                    var part = body.Parts[i];
                    int maxHp = part.Damage != null
                        ? Math.Max(part.InitialMaxHp, part.Damage.MaxHitpoints)
                        : part.InitialMaxHp;
                    pristine.Parts[i] = new WorldDamageState.Part
                    {
                        Key = part.Key,
                        Hp = maxHp,
                        Destroyed = false,
                        Detached = false
                    };
                    part.LastHp = maxHp;
                    part.LastDestroyed = false;
                    part.LastDetached = false;
                }

                byte[] payload = pristine.Serialize();
                body.LastState = payload;
                body.LastDamageState = pristine;
                body.LastPrimaryDestroyed = false;
                body.HasCaptured = true;
                if (body.RecordId == 0)
                    body.RecordId = World.CreateOwned(WorldObjectKind.Damage, record.Owner, record.Life, record.Archetype, payload, cachedParsed: pristine).Id;
                else if (World.Objects.ContainsKey(body.RecordId))
                    World.UpdateOwned(body.RecordId, payload, cachedParsed: pristine);

                if (peer != _session.LocalPeerId)
                    _remotes.RemovePeerForLife(peer, record.Life);
            }
            else
            {
                if (hasPartDamage)
                {
                    if (RecentDamage?.GetSetMethod(true) == null)
                        throw new InvalidOperationException("Native damage history cannot be reset");
                    DamagePatch.NetworkDamageDepth++;
                    try
                    {
                        for (int i = 0; i < body.Parts.Length; i++)
                        {
                            var damage = body.Parts[i].Damage;
                            if (damage == null || damage.IsDestroyed) continue;
                            // CaptureDamage reads every part, including ones that were
                            // already at full HP, to attribute the last accepted hit.
                            RecentDamage.SetValue(damage, default(DamageSource));
                            if (damage.HitPoints < damage.MaxHitpoints)
                                damage.HitPoints = damage.MaxHitpoints;
                        }
                    }
                    finally
                    {
                        DamagePatch.NetworkDamageDepth--;
                    }
                    ClearCombatDamageAttribution(body);
                    body.HasCaptured = false;
                    body.LastDamageState = null;
                    body.LastState = null;
                    CaptureDamage(body);
                }
            }
        }

        /// <summary>
        /// Host-authoritative aircraft repair (ground or in-flight) through TCAMP's unified
        /// canonical damage &amp; same-life rebuild pipeline.
        /// </summary>
        internal bool HostTryRepairAircraft(ulong peerId, bool allowStructuralRebuild)
        {
            if (!Active || !_session.IsHost || peerId == 0)
                return false;
            var player = _session.GetPlayer(peerId);
            if (player == null || !player.IsAlive || player.IsAwaitingRespawn || player.LifeId == 0)
                return false;
            if (IsNativeActorRestoring(peerId))
                return false;
            if (!_playerObjects.TryGetValue(peerId, out ulong id) || !World.Objects.TryGetValue(id, out var record)
                || record.Kind != WorldObjectKind.Aircraft || record.Owner != peerId || record.Life != player.LifeId)
                return false;
            var aircraft = GetPlayerAircraft(peerId);
            if (ReferenceEquals(aircraft, null) || aircraft == null
                || !_damageBodies.TryGetValue(id, out var body) || body.Root == null)
                return false;

            bool hasPartDamage = false;
            bool needsRebuild = false;
            var rootTransform = body.Root.transform;
            for (int i = 0; i < body.Parts.Length; i++)
            {
                var part = body.Parts[i];
                bool detached = part.WasWing && (part.Wing == null || !part.Wing.transform.IsChildOf(rootTransform));
                if (detached || part.Damage == null || part.Damage.IsDestroyed)
                {
                    hasPartDamage = true;
                    needsRebuild = true;
                }
                else if (part.Damage.HitPoints < part.Damage.MaxHitpoints)
                {
                    hasPartDamage = true;
                }
            }

            if (needsRebuild && !allowStructuralRebuild)
                return false;
            if (!hasPartDamage && !needsRebuild)
                return true;

            try
            {
                ApplyHostAircraftRepair(peerId, id, record, aircraft, body, needsRebuild, hasPartDamage);
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning("WORLD-COMBAT", $"HostTryRepairAircraft failed peer={peerId}: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Host-authoritative hull damage injection through TCAMP's canonical damage &amp; death pipeline.
        /// </summary>
        internal bool HostTryApplyDamage(ulong victimPeerId, int damageAmount, ulong attackerPeerId, string weaponName)
        {
            if (!Active || !_session.IsHost || victimPeerId == 0 || damageAmount <= 0)
                return false;
            var victim = _session.GetPlayer(victimPeerId);
            if (victim == null || !victim.IsAlive || victim.IsAwaitingRespawn || victim.LifeId == 0)
                return false;
            if (IsNativeActorRestoring(victimPeerId))
                return false;
            if (!_playerObjects.TryGetValue(victimPeerId, out ulong id) || !World.Objects.TryGetValue(id, out var record)
                || record.Kind != WorldObjectKind.Aircraft || record.Owner != victimPeerId || record.Life != victim.LifeId)
                return false;
            if (!_damageBodies.TryGetValue(id, out var body) || body.Root == null
                || body.Primary == null || body.Primary.IsDestroyed)
                return false;

            int maxAllowed = Math.Max(1, body.Primary.MaxHitpoints * 2);
            int clamped = Math.Min(damageAmount, maxAllowed);
            Target attackerTarget = attackerPeerId != 0 ? GetPlayerAircraft(attackerPeerId)?.Target : null;
            string cleanWeapon = string.IsNullOrWhiteSpace(weaponName) ? "Mod" : weaponName.Trim();
            if (cleanWeapon.Length > 48) cleanWeapon = cleanWeapon.Substring(0, 48);

            try
            {
                body.Primary.ApplyDamageFromImpact(new DamageSource(
                    clamped,
                    int.MaxValue,
                    0,
                    0,
                    attackerTarget,
                    null,
                    body.Primary.transform.position,
                    attackerPeerId != 0,
                    cleanWeapon));
                CaptureDamage(body);
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning("WORLD-COMBAT", $"HostTryApplyDamage failed victim={victimPeerId}: {ex.Message}");
                return false;
            }
        }

        private static void ClearCombatDamageAttribution(DamageBody body)
        {
            body.LastAttacker = 0;
            body.LastWeapon = null;
            body.LastHitAt = 0;
            body.LastAiAttackerName = null;
            body.LastAiWeapon = null;
            body.LastAiHitAt = 0;
            body.HasAiHit = false;
            body.TookCombatDamage = false;
            body.WasCriticallyDamaged = false;
            body.RecentAttackers?.Clear();
        }

        private static bool AircraftNeedsFuel(UniAircraft aircraft)
        {
            var fuel = aircraft?.Fuel;
            if (fuel == null) return false;
            if (fuel.MaxFuelWeightKg > 0f && fuel.CurrentFuelWeightKg < fuel.MaxFuelWeightKg * 0.995f)
                return true;
            if (fuel.ExternalTanks != null)
            {
                foreach (var tank in fuel.ExternalTanks)
                {
                    if (tank != null && tank.MaxFuelWeightKg > 0f && tank.CurrentFuelWeightKg < tank.MaxFuelWeightKg * 0.995f)
                        return true;
                }
            }
            return false;
        }

        private static void RefillAircraftFuel(UniAircraft aircraft)
        {
            var fuel = aircraft?.Fuel;
            if (fuel == null) return;
            if (fuel.MaxFuelWeightKg > 0f)
                fuel.CurrentFuelWeightKg = fuel.MaxFuelWeightKg;
            if (fuel.ExternalTanks != null)
            {
                foreach (var tank in fuel.ExternalTanks)
                {
                    if (tank != null && tank.MaxFuelWeightKg > 0f)
                        tank.CurrentFuelWeightKg = tank.MaxFuelWeightKg;
                }
            }
        }
    }
}
