using Falcon.UniversalAircraft;
using UnityEngine;

namespace TCAMultiplayer.Patches
{
    /// <summary>Prepares the native view cache before attaching a newly spawned local aircraft.</summary>
    internal static class PlayerCameraSetup
    {
        internal static void PrepareViewable(UniAircraft aircraft)
        {
            if (aircraft == null || aircraft.Viewable == null) return;
            var view = aircraft.Viewable;
            if (!NeedsInitialStats(view.Forward, view.Up)) return;

            // In 0.18.2.1T Awake leaves these cached axes at zero until the first
            // UniAircraft.FixedUpdate. SetNewPlayerAircraft attaches the chase
            // camera synchronously and reads both axes before that update runs.
            // Fill the cache through its native API; do not advance flight physics
            // or replace camera rotation, input, settings or target selection.
            view.UpdateStats(aircraft.transform.position,
                aircraft.Rigidbody != null ? aircraft.Rigidbody.velocity : view.Velocity,
                view.Acceleration, view.G);
        }

        internal static bool NeedsInitialStats(Vector3 forward, Vector3 up)
        {
            // Only the untouched native cache needs initialization. Preserve a
            // cache that has already been populated by the native aircraft loop.
            return forward.sqrMagnitude == 0f && up.sqrMagnitude == 0f;
        }
    }
}
