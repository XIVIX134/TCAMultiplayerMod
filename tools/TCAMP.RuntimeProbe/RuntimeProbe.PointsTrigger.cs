using System;
using System.Collections.Generic;
using System.Linq;
using Falcon.Damage;
using Falcon.Game2;
using Falcon.Game2.Arena2;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using Falcon.Vehicles;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Sync;
using UnityEngine;

namespace TCAMP.RuntimeProbe
{
    public sealed partial class RuntimeProbe
    {
        private object ExecutePointsTrigger(GameSession session, JObject command)
        {
            if (session == null || _runner == null)
                throw new InvalidOperationException("Session/runner unavailable");
            string op = (string)command["op"] ?? "";
            switch (op)
            {
                case "damage_peer":
                {
                    if (!session.IsHost) throw new InvalidOperationException("Host only");
                    ulong victimPeer = (ulong)command["victim"];
                    ulong attackerPeer = (ulong?)command["attacker"] ?? 0UL;
                    int amount = (int?)command["amount"] ?? 120;
                    string weapon = (string)command["weapon"] ?? "M61A1C";
                    var victimAc = Aircraft(session, victimPeer) ?? throw new InvalidOperationException("Victim aircraft missing");
                    var attackerAc = attackerPeer != 0 ? Aircraft(session, attackerPeer) : null;
                    var srcTarget = attackerAc?.Target;
                    victimAc.Damage.ApplyDamageFromImpact(new DamageSource(
                        amount, int.MaxValue, 0, 0, srcTarget, null, victimAc.transform.position, srcTarget != null, weapon));
                    return new { victim = victimPeer, attacker = attackerPeer, hp = victimAc.Damage.HitPoints, destroyed = victimAc.Damage.IsDestroyed };
                }
                case "crash_peer":
                {
                    if (!session.IsHost) throw new InvalidOperationException("Host only");
                    ulong victimPeer = (ulong)command["victim"];
                    var victimAc = Aircraft(session, victimPeer) ?? throw new InvalidOperationException("Victim aircraft missing");
                    int lethal = Math.Max(victimAc.Damage.HitPoints + 50, victimAc.Damage.MaxHitpoints + 50);
                    victimAc.Damage.ApplyDamageFromImpact(new DamageSource(
                        lethal, int.MaxValue, 0, 0, null, null, victimAc.transform.position, false, "World"));
                    return new { victim = victimPeer, hp = victimAc.Damage.HitPoints, destroyed = victimAc.Damage.IsDestroyed };
                }
                case "seed_airborne":
                {
                    if (!session.IsHost) throw new InvalidOperationException("Host only");
                    ulong peer = (ulong)command["peer"];
                    double seconds = (double?)command["seconds"] ?? 35.0;
                    bool participated = (bool?)command["participated"] ?? true;
                    bool damaged = (bool?)command["damaged"] ?? false;
                    float hpRatio = (float?)command["hpRatio"] ?? (damaged ? 0.55f : 1.0f);
                    var player = session.GetPlayer(peer) ?? throw new InvalidOperationException("Peer missing");
                    var world = Read(_runner, "_world") ?? throw new InvalidOperationException("World missing");
                    var airmanship = Read(world, "Airmanship") as SortieAirmanshipTracker
                        ?? throw new InvalidOperationException("Airmanship tracker missing");
                    var awards = new List<AirmanshipAward>();
                    if (participated)
                        airmanship.RecordActivity(peer, player.LifeId, combatDamage: damaged, hpRatio: hpRatio);
                    int steps = Math.Max(1, (int)Math.Ceiling(seconds / 2.0));
                    double stepDt = seconds / steps;
                    for (int i = 0; i < steps; i++)
                        airmanship.ObserveFlight(peer, player.LifeId, stepDt, false, 150f, false, hpRatio, 0.85f, awards);
                    return new { peer, life = player.LifeId, seededSeconds = seconds, participated, damaged, hpRatio };
                }
                case "deplete_ammo":
                {
                    var localAc = UniAircraft.Player ?? throw new InvalidOperationException("No local aircraft");
                    var gun = localAc.FireControl?.Gun;
                    if (gun != null && gun.Ammo > 20) gun.Ammo -= 20;
                    var fuel = localAc.Fuel;
                    if (fuel != null && fuel.MaxFuelWeightKg > 0f)
                        fuel.CurrentFuelWeightKg = fuel.MaxFuelWeightKg * 0.82f;
                    return new { ammo = gun?.Ammo, fuel = fuel?.CurrentFuelWeightKg };
                }
                case "complete_objective":
                {
                    if (!session.IsHost) throw new InvalidOperationException("Host only");
                    bool wantPrimary = (bool?)command["primary"] ?? true;
                    var campMgr = Read(_runner, "_campaignPvE") as CampaignPvEManager
                        ?? throw new InvalidOperationException("Campaign manager missing");
                    var rt = campMgr.Runtime ?? throw new InvalidOperationException("Campaign runtime missing");
                    var missionParams = Read(campMgr, "_missionParams");
                    var arena = Read(missionParams, "Arena") as ArenaMission;
                    var objs = arena?.Objectives;
                    if (objs == null || objs.Count == 0)
                        throw new InvalidOperationException("No campaign objectives loaded");
                    var completed = Traverse.Create(rt).Field("CompletedObjectives").GetValue<HashSet<string>>();
                    if (completed == null)
                    {
                        completed = new HashSet<string>();
                        Traverse.Create(rt).Field("CompletedObjectives").SetValue(completed);
                    }
                    var chosen = objs.FirstOrDefault(o => o != null && o.IsPrimary == wantPrimary && !completed.Contains(o.Name))
                        ?? objs.FirstOrDefault(o => o != null && !completed.Contains(o.Name));
                    if (chosen == null) return new { completed = false, reason = "none_remaining" };
                    completed.Add(chosen.Name);
                    return new { completed = true, name = chosen.Name, isPrimary = chosen.IsPrimary };
                }
                case "complete_mission":
                {
                    if (!session.IsHost) throw new InvalidOperationException("Host only");
                    var campMgr = Read(_runner, "_campaignPvE") as CampaignPvEManager
                        ?? throw new InvalidOperationException("Campaign manager missing");
                    var rt = campMgr.Runtime ?? throw new InvalidOperationException("Campaign runtime missing");
                    rt.CompletedReason = ArenaMissionCompleteReason.PrimaryObjectivesComplete;
                    Traverse.Create(rt).Property("IsMissionComplete").SetValue(true);
                    return new { missionComplete = true };
                }
                case "kill_ai_by_tier":
                {
                    if (!session.IsHost) throw new InvalidOperationException("Host only");
                    string tier = ((string)command["tier"] ?? "armor").ToLowerInvariant();
                    bool friendly = (bool?)command["friendly"] ?? false;
                    ulong killerPeer = (ulong?)command["killer"] ?? 1UL;
                    ulong assistPeer = (ulong?)command["assist"] ?? 0UL;
                    string weapon = (string)command["weapon"] ?? "GAU-12";
                    var killerAc = Aircraft(session, killerPeer) ?? throw new InvalidOperationException("Killer aircraft missing");
                    var assistAc = assistPeer != 0 ? Aircraft(session, assistPeer) : null;
                    var campaignWorld = Read(_runner, "_world") ?? throw new InvalidOperationException("World missing");
                    var entityIds = Read(campaignWorld, "_campaignObjects") as System.Collections.IDictionary;
                    var worldTargets = Read(campaignWorld, "_targets") as System.Collections.IDictionary;
                    if (entityIds == null || worldTargets == null) throw new InvalidOperationException("Campaign entities unavailable");

                    Target chosenTarget = null;
                    Damageable chosenDamage = null;
                    uint chosenId = 0;
                    byte chosenType = 0;
                    foreach (System.Collections.DictionaryEntry entry in entityIds)
                    {
                        uint eid = (uint)entry.Key;
                        object objId = entry.Value;
                        if (objId == null || !worldTargets.Contains(objId)) continue;
                        var t = worldTargets[objId] as Target;
                        if (t == null || t.IsDestroyed || !t.gameObject.activeInHierarchy) continue;
                        bool sameCoalition = killerAc.Target != null && t.Coalition == killerAc.Target.Coalition;
                        if (friendly != sameCoalition) continue;
                        byte tc = (byte)t.TargetType;
                        bool tierMatch = tier == "any"
                            || (tier == "air" && tc <= 3)
                            || (tier == "sam" && tc >= 4 && tc <= 6)
                            || (tier == "armor" && (tc == 7 || tc == 10))
                            || (tier == "soft" && (tc == 8 || tc == 9 || tc == 11));
                        if (!tierMatch) continue;
                        var ac = t.GetComponentInParent<UniAircraft>();
                        var veh = t.GetComponentInParent<JVehicle2>();
                        var dmg = ac != null ? ac.Damage : (veh != null ? veh.Damage : t.GetComponentInChildren<Damageable>());
                        if (dmg == null || dmg.IsDestroyed || dmg.MaxHitpoints <= 0) continue;
                        chosenTarget = t; chosenDamage = dmg; chosenId = eid; chosenType = tc;
                        break;
                    }
                    if (chosenDamage == null)
                        return new { found = false, tier, friendly };

                    if (assistAc?.Target != null && !friendly)
                    {
                        int chipDmg = Math.Max(1, Math.Min(chosenDamage.HitPoints - 1, chosenDamage.MaxHitpoints / 4));
                        if (chipDmg > 0)
                            chosenDamage.ApplyDamageFromImpact(new DamageSource(
                                chipDmg, int.MaxValue, 0, 0, assistAc.Target, null, chosenDamage.transform.position, true, "GAU-12"));
                    }
                    int killDmg = Math.Max(chosenDamage.HitPoints + 100, chosenDamage.MaxHitpoints + 100);
                    chosenDamage.ApplyDamageFromImpact(new DamageSource(
                        killDmg, int.MaxValue, 0, 0, killerAc.Target, null, chosenDamage.transform.position, true, weapon));
                    return new {
                        found = true, entity = chosenId, name = chosenTarget.DataName,
                        targetType = chosenType, expectedPoints = friendly ? ScorePoints.FriendlyFireKill : ScorePoints.ForCampaignTarget(chosenType),
                        friendly, destroyed = chosenDamage.IsDestroyed
                    };
                }
                default:
                    throw new ArgumentException("Unknown points_trigger op: " + op);
            }
        }
    }
}
