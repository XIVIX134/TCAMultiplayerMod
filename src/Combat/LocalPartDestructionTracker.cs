using System;
using System.Collections.Generic;

namespace TCAMultiplayer.Combat
{
    /// <summary>
    /// Pure (Unity-free) bookkeeping for local part-destruction sync:
    ///  - which destructible parts belong to the CURRENT local aircraft,
    ///    registered by GameObject instance id at hook time so membership
    ///    survives the native unparent-before-destroy race (WingDamage.DestroyWing
    ///    detaches the part BEFORE the global Damageable destroyed event fires,
    ///    which breaks transform.IsChildOf(aircraft) checks), and
    ///  - which parts have already been broadcast this life (the wing
    ///    destroyed event and the global Damageable fallback both fire for a
    ///    single part loss). Dedupe is keyed by GameObject instance id so
    ///    duplicate-NAMED parts each report their own loss; a name-keyed set
    ///    remains as fallback for callers that could not resolve an id.
    /// Reset whenever the local aircraft changes, respawns, or despawns.
    /// </summary>
    public sealed class LocalPartDestructionTracker
    {
        private readonly HashSet<int> _localPartInstanceIds = new HashSet<int>();
        private readonly HashSet<int> _reportedPartIds = new HashSet<int>();
        private readonly HashSet<string> _reportedPartNames = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>Number of parts registered for the current local aircraft.</summary>
        public int RegisteredPartCount => _localPartInstanceIds.Count;

        /// <summary>Remember a destructible part of the current local aircraft.</summary>
        public void RegisterLocalPart(int instanceId) => _localPartInstanceIds.Add(instanceId);

        /// <summary>True when the instance id belongs to the current local aircraft's parts.</summary>
        public bool IsRegisteredLocalPart(int instanceId) => _localPartInstanceIds.Contains(instanceId);

        /// <summary>
        /// Name-only fallback overload; equivalent to an unresolved instance id.
        /// </summary>
        public bool TryMarkReported(string partName) => TryMarkReported(partName, 0);

        /// <summary>
        /// True the first time a part is reported for this life; false for
        /// duplicates and null/empty names. With a real instance id (non-zero)
        /// dedupe is per-object, so a second part sharing the same NAME still
        /// reports. instanceId 0 means "unresolved" (part destroyed
        /// mid-callback) and degrades to once-per-name semantics.
        /// </summary>
        public bool TryMarkReported(string partName, int instanceId)
        {
            if (string.IsNullOrEmpty(partName)) return false;
            if (instanceId != 0)
            {
                bool first = _reportedPartIds.Add(instanceId);
                _reportedPartNames.Add(partName); // keep name fallback in sync
                return first;
            }
            return _reportedPartNames.Add(partName);
        }

        /// <summary>Clear registrations and the per-life dedupe sets (aircraft changed/respawned).</summary>
        public void Reset()
        {
            _localPartInstanceIds.Clear();
            _reportedPartIds.Clear();
            _reportedPartNames.Clear();
        }
    }
}
