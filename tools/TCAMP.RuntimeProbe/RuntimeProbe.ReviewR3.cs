using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Falcon.Damage;
using Falcon.Game2;
using Falcon.Game2.UI;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using Falcon.Vehicles;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;
using MultiplayerGameMode = TCAMultiplayer.Core.MultiplayerGameMode;
using MultiplayerTeam = TCAMultiplayer.Core.MultiplayerTeam;

namespace TCAMP.RuntimeProbe
{
    // Isolated test-copy helpers only. No production authority/state substitutes.
    public sealed partial class RuntimeProbe
    {
        private Target _reviewSource, _reviewVictim;
        private Damageable _reviewPrimary;
        private GameSession _reviewCampaignSession;
        private ulong _reviewSourcePeer, _reviewCampaignSessionId, _reviewSourceActor;
        private uint _reviewCampaignMatch, _reviewSourceLife, _reviewCampaignEntity;
        private int _reviewSourceInstance;
        private object _reviewCampaignResult;
        private sealed class ReviewHeldFrame
        {
            internal ulong From, Session, Player;
            internal uint Match, Life;
            internal byte[] Data;
            internal bool Released;
            internal int CapturedFrame;
        }
        private readonly List<ReviewHeldFrame> _reviewHeld = new List<ReviewHeldFrame>();
        private bool _reviewHoldEnabled, _reviewReplaying;
        private ulong _reviewHoldPlayer;
        private float _reviewHoldUntil;
        private int _reviewHoldOverflow, _reviewHoldExpired, _reviewReplays, _reviewRespawnCallbacks;
        private RespawnManager _reviewRespawnManager;
        private readonly List<object> _reviewRespawns = new List<object>();

        private void EnsureReviewTracking()
        {
            var manager = Read(_runner, "_respawnManager") as RespawnManager;
            if (ReferenceEquals(manager, _reviewRespawnManager)) return;
            if (_reviewRespawnManager != null) _reviewRespawnManager.OnPeerRespawned -= ObserveReviewRespawn;
            _reviewRespawnManager = manager;
            if (manager != null) manager.OnPeerRespawned += ObserveReviewRespawn;
        }

        private void ObserveReviewRespawn(ulong peer, string aircraft)
        {
            var session = Read(_runner, "_activeSession") as GameSession;
            if (session == null || peer != session.LocalPeerId) return;
            _reviewRespawnCallbacks++;
            if (_reviewRespawns.Count < 64)
                _reviewRespawns.Add(new { peer, aircraft, life = session.GetPlayer(peer)?.LifeId,
                    frame = Time.frameCount, phase = session.StateMachine.CurrentState.ToString() });
        }

        // Called only by PacketRouter.Route's test prefix: reliability has already
        // marked/ACKed this application frame. This is not wire loss/delay.
        private bool TryHoldReviewPacket(ulong fromPeerId, byte[] data)
        {
            if (_reviewReplaying || !_reviewHoldEnabled || data == null || data.Length == 0
                || data[0] != (byte)PacketType.Respawned) return false;
            var session = Read(_runner, "_activeSession") as GameSession;
            if (session == null || session.IsHost || fromPeerId != 1) return false;
            var (_, payload) = PacketSerializer.Deserialize(data);
            if (payload == null) return false;
            var packet = PacketSerializer.DeserializeAircraftChanged(payload);
            if (packet.PlayerId != _reviewHoldPlayer || packet.SessionId != session.SessionId
                || packet.MatchId != session.MatchId) return false;
            if (Time.realtimeSinceStartup > _reviewHoldUntil)
            { _reviewHoldExpired++; _reviewHoldEnabled = false; return false; }
            if (_reviewHeld.Count >= 64) { _reviewHoldOverflow++; return true; }
            _reviewHeld.Add(new ReviewHeldFrame { From = fromPeerId, Data = (byte[])data.Clone(),
                Session = packet.SessionId, Match = packet.MatchId, Life = packet.LifeId, Player = packet.PlayerId,
                CapturedFrame = Time.frameCount });
            return true;
        }

        private object ReviewPacketHold(GameSession session, JObject command)
        {
            EnsureReviewTracking();
            string op = (string)command["op"] ?? "status";
            if (op == "arm")
            {
                if (session == null || session.IsHost) throw new InvalidOperationException("Arm on the real client only");
                if (_reviewHoldEnabled || _reviewHeld.Count != 0) throw new InvalidOperationException("Clear the prior capture first");
                _reviewHoldPlayer = (ulong?)command["peer"] ?? session.LocalPeerId;
                if (_reviewHoldPlayer != session.LocalPeerId) throw new InvalidOperationException("Only the local owner's Respawned can be held");
                int seconds = (int?)command["seconds"] ?? 30;
                if (seconds < 5 || seconds > 60) throw new ArgumentOutOfRangeException("seconds");
                _reviewHoldUntil = Time.realtimeSinceStartup + seconds; _reviewHoldEnabled = true;
                _reviewHoldOverflow = _reviewHoldExpired = _reviewReplays = 0;
            }
            else if (op == "release" || op == "replay")
            {
                if (session == null) throw new InvalidOperationException("No current real session/router");
                var connection = (ConnectionManager)Read(_runner, "_connection");
                _reviewHoldEnabled = false;
                int copies = (int?)command["copies"] ?? 1;
                if (copies < 1 || copies > 2) throw new ArgumentOutOfRangeException("copies");
                int index = (int?)command["index"] ?? 0;
                if (op == "replay" && (index < 0 || index >= _reviewHeld.Count)) throw new ArgumentOutOfRangeException("index");
                var selected = op == "replay" ? new[] { _reviewHeld[index] } : _reviewHeld.Where(f => !f.Released).ToArray();
                _reviewReplaying = true;
                try
                {
                    foreach (var frame in selected)
                        for (int copy = 0; copy < copies; copy++)
                        { connection.Router.Route(frame.From, (byte[])frame.Data.Clone()); _reviewReplays++; frame.Released = true; }
                }
                finally { _reviewReplaying = false; }
            }
            else if (op == "clear")
            { _reviewHoldEnabled = false; _reviewHeld.Clear(); _reviewHoldOverflow = _reviewHoldExpired = _reviewReplays = 0; }
            else if (op != "status") throw new ArgumentException("Unknown hold operation");
            return new { enabled = _reviewHoldEnabled, count = _reviewHeld.Count, overflow = _reviewHoldOverflow,
                expired = _reviewHoldExpired, replays = _reviewReplays, respawnCallbacks = _reviewRespawnCallbacks,
                frames = _reviewHeld.Select((f, i) => new { index = i, from = f.From, player = f.Player,
                    session = f.Session, match = f.Match, life = f.Life, bytes = f.Data.Length,
                    capturedFrame = f.CapturedFrame, released = f.Released }).ToArray(),
                boundary = "Original Respawned application bytes captured at PacketRouter after ACK; replay uses actual router, not wire retransmission" };
        }

        private object ReviewState(GameSession session)
        {
            EnsureReviewTracking();
            var scores = Read(_runner, "_scoreTracker") as ScoreTracker;
            return new { respawnCallbacks = _reviewRespawnCallbacks, respawns = _reviewRespawns.ToArray(),
                restoreAircraftOnJoin = session?.RestoreAircraftOnJoin,
                teamKills = scores == null ? null : Enumerable.Range(1, 4).Select(t => scores.GetTeamKills((MultiplayerTeam)t)).ToArray(),
                players = session?.Players.Values.Select(p => {
                    var aircraft = Aircraft(session, p.PeerId);
                    return new { peer = p.PeerId, life = p.LifeId, epoch = Read(p, "LoadoutEpoch"), alive = p.IsAlive,
                        team = (int)p.Team,
                        awaitingFirstAircraft = Read(p, "AwaitingFirstAircraft"), awaitingRespawn = p.IsAwaitingRespawn,
                        connected = p.IsConnected, joining = p.IsJoiningMission, selected = p.SelectedAircraft, loadout = p.SelectedLoadout,
                        nativeType = aircraft != null ? aircraft.Data.Name : null,
                        nativeLoadout = aircraft != null ? aircraft.Stores.LastLoadoutName : null,
                        nativeInstance = aircraft != null ? aircraft.GetInstanceID() : 0,
                        aircraft = AircraftSnapshot(aircraft), kills = p.Kills, deaths = p.Deaths, assists = p.Assists };
                }).ToArray() };
        }

        private object ReviewCatalog(JObject command)
        {
            string aircraft = (string)command["aircraft"] ?? "AV8B";
            return new { aircraft, gameModule = typeof(UniAircraft).Assembly.ManifestModule.ModuleVersionId,
                loadouts = Falcon.GameDataLoadouts.GetLoadoutsByAircraft(aircraft).Select(l => new {
                    name = l.Name, fuel = l.NormalizedFuel, stores = l.GetStoreCounts() }).ToArray() };
        }

        private object ReviewRearm(JObject command)
        {
            var flight = FlightGame.Instance;
            var dialog = flight != null ? flight.RearmRefuel : null;
            var multi = dialog != null ? Read(dialog, "MultiSelect") as MultiSelectDialog : null;
            string op = (string)command["op"] ?? "status";
            if (op == "control")
            {
                if (dialog == null || !dialog.gameObject.activeInHierarchy) throw new InvalidOperationException("Native rearm menu is not open");
                string control = (string)command["control"];
                string field = control == "select_loadout" ? "SelectLoadoutButton" : control == "resume" ? "ResumeButton"
                    : control == "refill" ? "RearmRefuelButton" : throw new ArgumentException("Unknown rearm control");
                var button = Read(dialog, field) as Button;
                if (button == null || !button.gameObject.activeInHierarchy || !button.interactable)
                    throw new InvalidOperationException("Native menu control unavailable");
                button.onClick.Invoke(); // Exact native listener; no LoadLoadout/refill substitute.
            }
            else if (op == "choose")
            {
                if (multi == null || !multi.gameObject.activeInHierarchy) throw new InvalidOperationException("Native loadout selector is not open");
                string name = (string)command["name"];
                var buttons = Read(multi, "listButtons") as List<Button>;
                var button = buttons?.SingleOrDefault(b => b != null && b.gameObject.activeInHierarchy && b.interactable
                    && b.GetComponentInChildren<TMPro.TextMeshProUGUI>().text == name);
                if (button == null) throw new InvalidOperationException("Requested loadout is not on the current native selector page");
                button.onClick.Invoke(); // Native callback completes selection and calls Stores.LoadLoadout.
            }
            else if (op != "status") throw new ArgumentException("Unknown rearm operation");
            return new { canRearm = flight != null && flight.GetIsRearmAllowed(),
                menuOpen = dialog != null && dialog.gameObject.activeInHierarchy,
                selectorOpen = multi != null && multi.gameObject.activeInHierarchy,
                options = multi != null && Read(multi, "listButtons") is List<Button> choices
                    ? choices.Where(b => b != null && b.gameObject.activeInHierarchy).Select(b => new {
                        text = b.GetComponentInChildren<TMPro.TextMeshProUGUI>().text, enabled = b.interactable }).ToArray() : null,
                nativeLoadout = UniAircraft.Player != null ? UniAircraft.Player.Stores.LastLoadoutName : null,
                boundary = "Live native rearm/menu Button.onClick callbacks; no eligibility, loadout, epoch or refill state injection" };
        }

        private static Damageable ReviewPrimary(Target target)
        {
            if (target == null) return null;
            var aircraft = target.GetComponentInParent<UniAircraft>();
            if (aircraft != null) return aircraft.Damage;
            var vehicle = target.GetComponentInParent<JVehicle2>();
            return vehicle != null ? vehicle.Damage : null;
        }

        private object ReviewCampaign(GameSession session, JObject command)
        {
            if (session == null || !session.IsHost || session.GameMode != MultiplayerGameMode.CampaignPvE)
                throw new InvalidOperationException("Requires the real campaign host");
            string op = (string)command["op"] ?? "status";
            if (op == "candidates")
            {
                var source = Aircraft(session, (ulong)command["source"]);
                if (source == null || source.Target == null) throw new InvalidOperationException("Source absent");
                object entities = Read(_runner, "_campaignEntities");
                var ids = new HashSet<uint>();
                var rows = new List<object>();
                foreach (string table in new[] { "_hostVehicles", "_hostAircraft" })
                    if (Read(entities, table) is IDictionary entries)
                        foreach (DictionaryEntry entry in entries)
                        {
                            uint id = (uint)Read(entry.Value, "EntityId");
                            if (!ids.Add(id)) continue;
                            var target = ((CampaignEntityStateManager)entities).GetTarget(id);
                            var primary = ReviewPrimary(target);
                            if (target == null || primary == null || primary.IsDestroyed) continue;
                            rows.Add(new { entity = id, name = target.DataName,
                                coalition = target.Coalition.ToString(), friendly = target.Coalition == source.Target.Coalition,
                                hp = primary.HitPoints, invincible = primary.IsInvincible,
                                multiplier = primary.DifficultyMultiplier, position = Coordinates(target.transform.position) });
                        }
                return rows;
            }
            if (op == "capture")
            {
                ulong peer = (ulong)command["source"]; uint entity = (uint)command["entity"];
                var aircraft = Aircraft(session, peer);
                var target = ((CampaignEntityStateManager)Read(_runner, "_campaignEntities")).GetTarget(entity);
                var primary = ReviewPrimary(target);
                if (aircraft == null || aircraft.Target == null || session.GetPlayer(peer) == null
                    || primary == null || primary.IsDestroyed || primary.IsInvincible || primary.DifficultyMultiplier <= 0)
                    throw new InvalidOperationException("Source/primary is not ready for native damage");
                object world = Read(_runner, "_world");
                ulong actor = (ulong)AccessTools.Method(world.GetType(), "ResolveTargetId")
                    .Invoke(world, new object[] { aircraft.Target });
                if (actor == 0) throw new InvalidOperationException("Source not registered in canonical world");
                _reviewSource = aircraft.Target; _reviewSourceInstance = aircraft.Target.GetInstanceID();
                _reviewVictim = target; _reviewPrimary = primary; _reviewCampaignSession = session;
                _reviewSourcePeer = peer; _reviewCampaignEntity = entity; _reviewSourceActor = actor;
                _reviewCampaignSessionId = session.SessionId; _reviewCampaignMatch = session.MatchId;
                _reviewSourceLife = session.GetPlayer(peer).LifeId; _reviewCampaignResult = null;
            }
            if (op == "hit")
            {
                if (!ReferenceEquals(session, _reviewCampaignSession) || session.SessionId != _reviewCampaignSessionId
                    || session.MatchId != _reviewCampaignMatch || ReferenceEquals(_reviewSource, null)
                    || _reviewPrimary == null || _reviewPrimary.IsDestroyed || session.GetPlayer(_reviewSourcePeer) == null)
                    throw new InvalidOperationException("Held scenario no longer belongs to this live match");
                bool sourceUnityNull = _reviewSource == null;
                if (((bool?)command["requireDestroyed"] ?? true) && !sourceUnityNull)
                    throw new InvalidOperationException("Source is still native-live; wait for Object.Destroy");
                int events = 0; bool sameSource = false, eventUnityNull = false, weapon = false;
                string eventWeapon = null;
                Action<DestroyedEvent> observe = evt => {
                    if (!ReferenceEquals(evt.Destroyed, _reviewPrimary)) return;
                    events++; sameSource = ReferenceEquals(evt.DamageSource.SourceTarget, _reviewSource);
                    eventUnityNull = evt.DamageSource.SourceTarget == null;
                    weapon = evt.DamageSource.IsCausedByWeapon; eventWeapon = evt.DamageSource.Weapon;
                };
                string sourceCoalition = _reviewSource.Coalition.ToString();
                object tracker = Read(_runner, "_campaignKillTracker");
                ulong resolved = (ulong)AccessTools.Method(tracker.GetType(), "ResolveKillerPeerId")
                    .Invoke(tracker, new object[] { _reviewSource, _reviewVictim, _reviewCampaignEntity });
                int before = session.GetPlayer(_reviewSourcePeer).Kills;
                Damageable.OnAnythingDestroyed += observe;
                try
                {
                    _reviewPrimary.ApplyDamageFromImpact(new DamageSource(Math.Max(1, _reviewPrimary.HitPoints + 1),
                        int.MaxValue, 0, 0, _reviewSource, null, _reviewPrimary.transform.position, true, "R3 held source"));
                }
                finally { Damageable.OnAnythingDestroyed -= observe; }
                _reviewCampaignResult = new { peer = _reviewSourcePeer, entity = _reviewCampaignEntity, actor = _reviewSourceActor,
                    originalLife = _reviewSourceLife, currentLife = session.GetPlayer(_reviewSourcePeer).LifeId,
                    sourceUnityNull, sourceReferenceNull = ReferenceEquals(_reviewSource, null), sourceCoalition,
                    resolved, fatalEvents = events, sameSourceReference = sameSource, eventSourceUnityNull = eventUnityNull,
                    causedByWeapon = weapon, eventWeapon, beforeKills = before, afterKills = session.GetPlayer(_reviewSourcePeer).Kills,
                    boundary = "Real native ApplyDamageFromImpact and fatal callback; direct damage injection, no physical projectile flight" };
                return _reviewCampaignResult;
            }
            else if (op != "capture" && op != "status") throw new ArgumentException("Unknown campaign operation");
            return new { captured = !ReferenceEquals(_reviewSource, null), sourceUnityNull = _reviewSource == null,
                sourceReferenceNull = ReferenceEquals(_reviewSource, null), oldSourceInstance = _reviewSourceInstance,
                peer = _reviewSourcePeer, entity = _reviewCampaignEntity, actor = _reviewSourceActor,
                originalLife = _reviewSourceLife, currentLife = session.GetPlayer(_reviewSourcePeer)?.LifeId,
                sourceCoalition = ReferenceEquals(_reviewSource, null) ? null : _reviewSource.Coalition.ToString(),
                victimCoalition = _reviewVictim != null ? _reviewVictim.Coalition.ToString() : null,
                result = _reviewCampaignResult };
        }
    }
}
