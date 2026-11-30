using System;
using System.Collections.Generic;

namespace TCAMultiplayer.Game
{
    /// <summary>
    /// Central point values, AI target tier mapping, and pure sortie airmanship
    /// rules for TCAMP's host-authoritative Points system alongside K/D.
    /// Kept engine-free so every rule and anti-farm guard is directly unit-testable.
    /// </summary>
    public static class ScorePoints
    {
        // Player vs. Player combat
        public const int FullAirKill = 100;
        public const int ForcedEjection = 60;
        public const int PilotSurvivedEjection = 25;
        public const int PlayerKillAssist = 35;

        // Campaign / AI enemies (by Falcon.Targeting.TargetType)
        public const int AiAirKill = 75;            // Fighter(0), Attacker(1), Bomber(2), Rotary(3)
        public const int AiAirDefenseKill = 60;     // SAM(4), AAA(5), Radar(6)
        public const int AiArmorOrShipKill = 40;    // Armor(7), Ship(10)
        public const int AiSoftOrStaticKill = 20;   // Vehicle(8), Structure(9), None(11)
        public const int AiKillAssist = 20;

        // Campaign objectives
        public const int SecondaryObjective = 100;
        public const int PrimaryObjective = 200;
        public const int MissionVictory = 300;

        // Good airmanship (anti-farm protected, 1x per qualifying sortie)
        public const int SafeLanding = 50;
        public const int DamagedReturnBonus = 50;
        public const int RefuelAndRearm = 30;

        // Penalties (negative points)
        public const int FriendlyFireKill = -150;
        public const int FriendlyFireHit = -25;
        public const int SelfCrash = -50;
        public const int HealthyJetBailout = -25;

        // Attribution / cooldown windows
        public const double ForcedEjectionWindowSeconds = 10.0;
        public const double AssistWindowSeconds = 15.0;
        public const double FriendlyFireHitCooldownSeconds = 3.0;
        public const double MinSortieAirborneSeconds = 30.0;
        public const float DamagedReturnHpRatioThreshold = 0.75f;
        public const float SafeLandingMaxSpeedMetersPerSecond = 18.0f; // ~35 kt
        public const float AirborneMinSpeedMetersPerSecond = 25.0f;
        public const float TakeoffResetAirborneSeconds = 5.0f;
        public const float FriendlyAirfieldRadiusMeters = 1200.0f;
        public const float MinFuelFractionBurnedForParticipation = 0.03f;
        public const float MinDepletedFuelRatioForRearm = 0.97f;

        /// <summary>
        /// Map a native <c>Falcon.Targeting.TargetType</c> byte code to its AI point reward.
        /// </summary>
        public static int ForCampaignTarget(byte targetTypeCode)
        {
            switch (targetTypeCode)
            {
                case 0: // Fighter
                case 1: // Attacker
                case 2: // Bomber
                case 3: // Rotary
                    return AiAirKill;
                case 4: // SAM
                case 5: // AAA
                case 6: // Radar
                    return AiAirDefenseKill;
                case 7:  // Armor
                case 10: // Ship
                    return AiArmorOrShipKill;
                default: // Vehicle(8), Structure(9), None(11)
                    return AiSoftOrStaticKill;
            }
        }

        public static string FormatDelta(int delta)
        {
            return delta >= 0 ? "+" + delta : delta.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    public struct AirmanshipAward
    {
        public int Points;
        public string Label;

        public AirmanshipAward(int points, string label)
        {
            Points = points;
            Label = label;
        }
    }

    /// <summary>
    /// Host-authoritative per-(PeerId, LifeId) sortie airmanship tracker.
    /// Prevents runway touch-and-go farming, zero-effort landings, enemy-airfield
    /// landings, and duplicate/full-loadout rearm spam.
    /// </summary>
    public sealed class SortieAirmanshipTracker
    {
        private sealed class SortieState
        {
            public uint LifeId;
            public double AirborneSeconds;
            public double PostLandingAirborneSeconds;
            public bool Participated;
            public bool TookCombatDamage;
            public float LowestHpRatio = 1f;
            public float InitialFuelRatio = -1f;
            public bool LandingAwarded;
            public bool RearmAwarded;
            public bool NeedsTakeoffReset;
        }

        private readonly Dictionary<ulong, SortieState> _states = new Dictionary<ulong, SortieState>();

        public void Clear() => _states.Clear();
        public void RemovePeer(ulong peerId) => _states.Remove(peerId);

        public void ResetLife(ulong peerId, uint lifeId)
        {
            if (peerId == 0 || lifeId == 0) return;
            _states[peerId] = new SortieState { LifeId = lifeId };
        }

        private SortieState GetOrCreate(ulong peerId, uint lifeId)
        {
            if (!_states.TryGetValue(peerId, out var state) || state.LifeId != lifeId)
            {
                state = new SortieState { LifeId = lifeId };
                _states[peerId] = state;
            }
            return state;
        }

        /// <summary>Record weapon firing, countermeasure deployment, or combat damage participation.</summary>
        public void RecordActivity(ulong peerId, uint lifeId, bool combatDamage = false, float hpRatio = 1f)
        {
            if (peerId == 0 || lifeId == 0) return;
            var s = GetOrCreate(peerId, lifeId);
            s.Participated = true;
            if (combatDamage)
            {
                s.TookCombatDamage = true;
                if (hpRatio >= 0f && hpRatio < s.LowestHpRatio)
                    s.LowestHpRatio = hpRatio;
            }
        }

        /// <summary>
        /// Advance one host observation tick for a live player aircraft.
        /// Returns any earned landing / damaged-return awards (at most once per qualifying sortie).
        /// </summary>
        public void ObserveFlight(
            ulong peerId,
            uint lifeId,
            double dtSeconds,
            bool isWeightOnWheels,
            float speedMetersPerSecond,
            bool atFriendlyAirfield,
            float hpRatio,
            float fuelRatio,
            List<AirmanshipAward> awardsOut)
        {
            awardsOut.Clear();
            if (peerId == 0 || lifeId == 0 || dtSeconds <= 0.0 || dtSeconds > 5.0) return;
            var s = GetOrCreate(peerId, lifeId);

            if (hpRatio >= 0f && hpRatio < s.LowestHpRatio)
                s.LowestHpRatio = hpRatio;

            if (fuelRatio >= 0f)
            {
                if (s.InitialFuelRatio < 0f) s.InitialFuelRatio = fuelRatio;
                else if (s.InitialFuelRatio - fuelRatio >= ScorePoints.MinFuelFractionBurnedForParticipation)
                    s.Participated = true;
            }

            if (!isWeightOnWheels && speedMetersPerSecond >= ScorePoints.AirborneMinSpeedMetersPerSecond)
            {
                if (s.NeedsTakeoffReset)
                {
                    s.PostLandingAirborneSeconds += dtSeconds;
                    if (s.PostLandingAirborneSeconds >= ScorePoints.TakeoffResetAirborneSeconds)
                    {
                        // Aircraft genuinely took off for a fresh sortie; re-arm landing & rearm eligibility.
                        s.AirborneSeconds = s.PostLandingAirborneSeconds;
                        s.PostLandingAirborneSeconds = 0.0;
                        s.LandingAwarded = false;
                        s.RearmAwarded = false;
                        s.NeedsTakeoffReset = false;
                        s.Participated = false;
                        s.TookCombatDamage = false;
                        s.LowestHpRatio = hpRatio >= 0f ? hpRatio : 1f;
                        s.InitialFuelRatio = fuelRatio;
                    }
                }
                else
                {
                    s.AirborneSeconds += dtSeconds;
                }
                return;
            }

            if (s.NeedsTakeoffReset)
            {
                s.PostLandingAirborneSeconds = 0.0;
                return;
            }

            // Evaluate safe runway landing on a friendly airfield.
            if (isWeightOnWheels && speedMetersPerSecond <= ScorePoints.SafeLandingMaxSpeedMetersPerSecond)
            {
                if (atFriendlyAirfield
                    && !s.LandingAwarded
                    && s.AirborneSeconds >= ScorePoints.MinSortieAirborneSeconds
                    && s.Participated)
                {
                    s.LandingAwarded = true;
                    s.NeedsTakeoffReset = true;
                    s.AirborneSeconds = 0.0;
                    s.PostLandingAirborneSeconds = 0.0;
                    awardsOut.Add(new AirmanshipAward(ScorePoints.SafeLanding, "Safe Landing"));
                    if (s.TookCombatDamage && s.LowestHpRatio < ScorePoints.DamagedReturnHpRatioThreshold)
                        awardsOut.Add(new AirmanshipAward(ScorePoints.DamagedReturnBonus, "Damaged Return"));
                }
                else if (s.AirborneSeconds > 0.0)
                {
                    // Touching down without qualifying ends that flight leg so idle airborne time
                    // or back-to-back short hops cannot be retroactively cashed in on the runway.
                    s.AirborneSeconds = 0.0;
                }
            }
        }

        /// <summary>
        /// Evaluate a host-validated runway rearm/refuel.
        /// Awards <see cref="ScorePoints.RefuelAndRearm"/> at most once per sortie and only
        /// when ammo, stores/countermeasures, fuel, or hull HP were actually depleted.
        /// </summary>
        public bool TryAwardRearm(ulong peerId, uint lifeId, bool ammoOrStoresDepleted, float fuelRatio, float hpRatio)
        {
            if (peerId == 0 || lifeId == 0) return false;
            var s = GetOrCreate(peerId, lifeId);
            if (s.RearmAwarded) return false;

            bool fuelDepleted = fuelRatio >= 0f && fuelRatio < ScorePoints.MinDepletedFuelRatioForRearm;
            bool hullDamaged = hpRatio >= 0f && hpRatio < 0.99f;
            if (!ammoOrStoresDepleted && !fuelDepleted && !hullDamaged)
                return false;

            s.RearmAwarded = true;
            s.NeedsTakeoffReset = true;
            return true;
        }
    }
}
