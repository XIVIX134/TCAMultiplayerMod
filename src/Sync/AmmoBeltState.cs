using System;
using System.Collections.Generic;
using System.Reflection;
using Falcon;
using Falcon.Stores;
using Falcon.Weapons;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Sync
{
    // Adapter for the exact native managed belt. No shot/damage ledger: the native
    // belt remains the source of progression and WorldActorState is its snapshot.
    internal static class AmmoBeltState
    {
        private static readonly FieldInfo Cursor = typeof(AmmoBelt).GetField("Index", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo Contents = typeof(AmmoBelt).GetField("Data", BindingFlags.Instance | BindingFlags.NonPublic);

        internal static bool TryRead(AmmoBelt belt, out string name, out int cursor)
        {
            name = belt?.GetName() ?? ""; cursor = -1;
            if (belt == null || Cursor == null || Contents == null || name.Length > 256) return false;
            var data = Contents.GetValue(belt) as List<BulletData>;
            int index = (int)Cursor.GetValue(belt);
            if (data == null || data.Count == 0 || data.Count > 65536 || index < 0 || index >= data.Count) return false;
            cursor = index; return true;
        }

        internal static bool TrySetCursor(AmmoBelt belt, int cursor, int predictedShots = 0)
        {
            if (!TryRead(belt, out _, out _) || cursor < 0 || predictedShots < 0) return false;
            var data = (List<BulletData>)Contents.GetValue(belt);
            if (cursor >= data.Count) return false;
            Cursor.SetValue(belt, (int)(((long)cursor + predictedShots) % data.Count));
            return true;
        }

        internal static bool TryCreate(string aircraft, Gun2 gun, string name, out AmmoBelt belt)
        {
            belt = null;
            return gun != null && TryCreate(aircraft, gun.GunData?.Bullet, name,
                GameDataLoadouts.AircraftToAmmoBeltSelections, GameDataBullets.GetByName, out belt);
        }

        // The native catalogue and bullet resolver are explicit so validation can
        // be tested without creating Unity objects or loading personal game data.
        internal static bool TryCreate(string aircraft, string nativeBullet, string name,
            IReadOnlyDictionary<string, List<AmmoBeltSelection>> catalogue, Func<string, BulletData> resolve, out AmmoBelt belt)
        {
            belt = null;
            if (string.IsNullOrEmpty(aircraft) || name == null || name.Length > 256 || catalogue == null || resolve == null) return false;
            catalogue.TryGetValue(aircraft, out var available);
            // Gun2 constructs this single-projectile belt when an aircraft has no
            // named selections. Never substitute a different aircraft's catalogue.
            if (name.Length == 0)
            {
                if (available != null && available.Count > 0) return false;
                var bullet = string.IsNullOrEmpty(nativeBullet) ? null : resolve(nativeBullet);
                if (bullet == null) return false;
                belt = new AmmoBelt("", new[] { bullet });
                return true;
            }
            var selection = available?.Find(item => item != null && item.Name == name);
            if (selection?.Ammo == null) return false;
            var data = new List<BulletData>();
            foreach (string item in selection.Ammo)
            {
                var bullet = string.IsNullOrEmpty(item) ? null : resolve(item);
                if (bullet != null) data.Add(bullet); // Same missing-entry filtering as native GetAmmoBelt.
            }
            if (data.Count == 0 || data.Count > 65536) return false;
            belt = new AmmoBelt(name, data);
            return TryRead(belt, out _, out _);
        }

        internal static bool PredictionMatches(Bullet2 prediction, string canonicalArchetype)
            => prediction != null && prediction.Data != null && PredictionMatches(prediction.Data.Name, canonicalArchetype);

        internal static bool PredictionMatches(string predictedArchetype, string canonicalArchetype)
            => !string.IsNullOrEmpty(predictedArchetype) && string.Equals(predictedArchetype, canonicalArchetype, StringComparison.Ordinal);

        internal static int RearmCursor(WorldActorState previous, string requestedBelt, bool beltOnly)
            => beltOnly || requestedBelt != previous.AmmoBelt ? 0 : previous.AmmoBeltCursor;

        // Resolve a requested ammo belt strictly against the spawned aircraft's own
        // native catalogue so a mission recommendation (e.g., an AV8B belt on a modded
        // fighter) never silently leaves a named-belt aircraft on an unnamed default belt.
        internal static string ResolveBeltNameForAircraft(string aircraft, string requestedBelt)
            => ResolveBeltNameForAircraft(aircraft, requestedBelt,
                GameDataLoadouts.AircraftToAmmoBeltSelections, GameDataLoadouts.GetDefaultAmmoBeltName);

        internal static string ResolveBeltNameForAircraft(string aircraft, string requestedBelt,
            IReadOnlyDictionary<string, List<AmmoBeltSelection>> catalogue, Func<string, string> defaultBelt)
        {
            if (string.IsNullOrEmpty(aircraft) || catalogue == null) return "";
            if (!catalogue.TryGetValue(aircraft, out var available) || available == null || available.Count == 0)
                return "";
            bool HasUsableBelt(string candidate) => !string.IsNullOrWhiteSpace(candidate)
                && available.Exists(item => item != null && item.Name == candidate && item.Ammo != null && item.Ammo.Count > 0);
            if (HasUsableBelt(requestedBelt))
                return requestedBelt;
            string fallback = defaultBelt != null ? defaultBelt(aircraft) : null;
            if (HasUsableBelt(fallback))
                return fallback;
            var first = available.Find(item => item != null && !string.IsNullOrWhiteSpace(item.Name) && item.Ammo != null && item.Ammo.Count > 0);
            return first?.Name ?? "";
        }
    }
}
