using System;
using System.Reflection;
using System.Text;
using Falcon.Weapons;
using HarmonyLib;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Patches
{
    /// <summary>
    /// Deep-profiler instrumentation for the native bullet simulation.
    /// Bullet2Manager.FixedUpdate steps EVERY pooled bullet (machine-gun,
    /// tank, anti-air, aircraft pools) each physics tick — when thousands of
    /// rounds are alive this is a top FPS suspect that no mod-side timing
    /// could see. The prefix/postfix pair feeds its cost into PerfProbe, and
    /// CountActiveBullets() lets the 2s report show pool occupancy.
    /// </summary>
    [HarmonyPatch(typeof(Bullet2Manager), "FixedUpdate")]
    internal static class BulletPerfPatch
    {
        [HarmonyPrefix]
        private static void Prefix(out long __state)
        {
            // Skip the Stopwatch call entirely when profiling is off; the
            // DisabledProbe sentinel is discarded by PerfProbe.End* methods.
            __state = PerfProbe.Enabled ? PerfProbe.Begin() : PerfProbe.DisabledProbe;
        }

        [HarmonyPostfix]
        private static void Postfix(long __state)
        {
            PerfProbe.EndBulletSim(__state);
        }

        // ── pool occupancy (report-time only, reflection cached) ─────

        private static readonly string[] PoolFieldNames =
            { "MachineGunBullets", "TankShells", "AntiAir", "Aircraft" };
        private static readonly string[] PoolLabels = { "mg", "tank", "aa", "air" };
        private static FieldInfo[] _poolFields;
        private static FieldInfo _spawnedBulletsField;
        private static PropertyInfo _dataProperty;
        private static FieldInfo _dataField;

        /// <summary>Formatted active-round counts per pool, e.g. "mg=120 tank=8 aa=640 air=32".</summary>
        public static string CountActiveBullets()
        {
            try
            {
                var manager = Bullet2Manager.Instance;
                if (manager == null)
                    return "bullets=(no manager)";

                if (_poolFields == null)
                {
                    _poolFields = new FieldInfo[PoolFieldNames.Length];
                    for (int i = 0; i < PoolFieldNames.Length; i++)
                        _poolFields[i] = typeof(Bullet2Manager).GetField(PoolFieldNames[i],
                            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                }

                var sb = new StringBuilder(64);
                sb.Append("bullets:");
                for (int i = 0; i < _poolFields.Length; i++)
                {
                    int count = CountPool(_poolFields[i]?.GetValue(manager));
                    sb.Append($" {PoolLabels[i]}={(count < 0 ? "?" : count.ToString())}");
                }
                return sb.ToString();
            }
            catch (Exception ex)
            {
                return $"bullets=(err {ex.Message})";
            }
        }

        private static int CountPool(object pool)
        {
            if (pool == null)
                return -1;

            if (_spawnedBulletsField == null)
                _spawnedBulletsField = pool.GetType().GetField("SpawnedBullets",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            var ring = _spawnedBulletsField?.GetValue(pool);
            if (ring == null)
                return -1;

            if (_dataProperty == null && _dataField == null)
            {
                _dataProperty = ring.GetType().GetProperty("Data",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (_dataProperty == null)
                    _dataField = ring.GetType().GetField("Data",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            }
            var data = (_dataProperty != null
                ? _dataProperty.GetValue(ring, null)
                : _dataField?.GetValue(ring)) as Bullet2[];
            if (data == null)
                return -1;

            int active = 0;
            for (int i = 0; i < data.Length; i++)
                if (data[i] != null && data[i].IsActive)
                    active++;
            return active;
        }
    }
}
