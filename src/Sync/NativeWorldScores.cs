using System.Collections.Generic;
using System.Linq;
using Falcon.Game2;
using Falcon.Game2.Arena2;
using Falcon.UniversalAircraft;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using UnityEngine;

namespace TCAMultiplayer.Sync
{
    internal sealed partial class NativeWorldReplication
    {
        private ScoreTracker _scores;
        private ulong _scoreObject;
        private byte[] _lastScoreState;
        private double _nextScorePublish;
        internal readonly SortieAirmanshipTracker Airmanship = new SortieAirmanshipTracker();
        private float _airmanshipAccumDt;
        private readonly List<AirmanshipAward> _airmanshipAwardsScratch = new List<AirmanshipAward>(4);

        internal void SetScoreTracker(ScoreTracker scores)
        {
            _scores = scores;
            _scores.OnScoresChanged += CaptureScoreState;
        }

        private void CaptureScoreState()
        {
            if (!Active || !_session.IsHost || _scores == null) return;
            byte[] bytes = _scores.CaptureWorldScores().Serialize();
            if (_lastScoreState != null && bytes.SequenceEqual(_lastScoreState)) return;
            _lastScoreState = bytes;
            if (_scoreObject == 0) _scoreObject = World.Create(WorldObjectKind.Scores, _session.LocalPeerId, 0, "session-scores", bytes).Id;
            else World.Update(_scoreObject, bytes);
        }

        private bool ApplyScores(View view)
        {
            var state = WorldScoreState.Deserialize(view.Record.Payload);
            if (_scores == null || state == null) return false;
            if (_scores.WorldScoresMatch(state)) return true;
            MarkNativeMismatch(view);
            return _scores.ApplyWorldScores(state);
        }

        private void TickAirmanship(float deltaTime)
        {
            if (!_session.IsHost || _scores == null || deltaTime <= 0f) return;
            _airmanshipAccumDt += deltaTime;
            if (_airmanshipAccumDt < 0.25f) return;
            double dt = _airmanshipAccumDt;
            _airmanshipAccumDt = 0f;

            foreach (var kvp in _playerObjects)
            {
                ulong peer = kvp.Key;
                var player = _session.GetPlayer(peer);
                if (player == null || !player.IsAlive || player.IsAwaitingRespawn || player.LifeId == 0) continue;
                if (!World.Objects.TryGetValue(kvp.Value, out var record)) continue;
                var actor = ReadCachedActor(record);
                if (actor == null || !actor.Alive) continue;

                var aircraft = GetPlayerAircraft(peer);
                if (aircraft == null) continue;

                var m = actor.Motion;
                float speed = Mathf.Sqrt(m.VelX * m.VelX + m.VelY * m.VelY + m.VelZ * m.VelZ);
                bool wow = m.IsWeightOnWheels || (aircraft.LandingGear?.IsWeightOnWheels == true);
                bool atFriendlyAirfield = wow && IsAtFriendlyAirfield(aircraft);
                float hpRatio = ReadAircraftHpRatio(aircraft);
                float fuelRatio = ReadAircraftFuelRatio(aircraft);

                Airmanship.ObserveFlight(
                    peer, player.LifeId, dt, wow, speed, atFriendlyAirfield,
                    hpRatio, fuelRatio, _airmanshipAwardsScratch);
                for (int i = 0; i < _airmanshipAwardsScratch.Count; i++)
                {
                    var award = _airmanshipAwardsScratch[i];
                    _scores.AwardPoints(peer, award.Points, award.Label);
                }
            }
        }

        private static bool IsAtFriendlyAirfield(UniAircraft aircraft)
        {
            if (aircraft == null) return false;
            // Prefer native AtAirfield / StrategicTarget2 trigger when present (always populated near runway/ramp).
            if (aircraft.AtAirfield != null)
            {
                var st = aircraft.AtAirfield.GetComponentInParent<StrategicTarget2>();
                if (st == null || aircraft.Target == null || st.Coalition == aircraft.Target.Coalition)
                    return true;
                return false;
            }
            var hits = Physics.OverlapSphere(aircraft.transform.position,
                Mathf.Max(2f, aircraft.Wingspan * 0.5f), ~0, QueryTriggerInteraction.Collide);
            for (int i = 0; i < hits.Length; i++)
            {
                var c = hits[i];
                if (c == null || !c.isTrigger) continue;
                var st = c.GetComponentInParent<StrategicTarget2>();
                if (st?.Airfield == null) continue;
                if (aircraft.Target == null || st.Coalition == aircraft.Target.Coalition)
                    return true;
            }
            return false;
        }

        private static float ReadAircraftHpRatio(UniAircraft aircraft)
        {
            var d = aircraft?.Damage;
            if (d == null || d.MaxHitpoints <= 0) return 1f;
            return Mathf.Clamp01(d.HitPoints / (float)d.MaxHitpoints);
        }

        private static float ReadAircraftFuelRatio(UniAircraft aircraft)
        {
            var f = aircraft?.Fuel;
            if (f == null || f.MaxFuelWeightKg <= 0f) return -1f;
            return Mathf.Clamp01(f.CurrentFuelWeightKg / f.MaxFuelWeightKg);
        }
    }
}
