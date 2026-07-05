namespace TCAMultiplayer.Game
{
    /// <summary>
    /// What a local-aircraft destruction event turned out to be once the
    /// native call stack unwound (see DeathClassifier).
    /// </summary>
    public enum AircraftLossKind
    {
        /// <summary>Critical burn phase: aircraft still exists, pilot may yet eject. Report nothing.</summary>
        Undetermined,

        /// <summary>Pilots ejected: aircraft lost, pilot survives. No death/kill, no campaign pilot cost.</summary>
        Ejection,

        /// <summary>The pilot went down with the aircraft. Normal death report.</summary>
        PilotDeath
    }

    /// <summary>
    /// Pure classification of native aircraft destruction events.
    ///
    /// Native OnAircraftDestroyed fires in three situations that all look the
    /// same at event time: the aircraft going critical (burning, HP &gt; 0),
    /// the final hull destruction, and EjectPilots() — which raises the event
    /// BEFORE setting ArePilotsEjected. They can only be told apart after the
    /// current call stack unwinds (same trick ExplosionSyncSystem uses), so
    /// the caller defers one frame, samples the aircraft state, and feeds the
    /// booleans here.
    /// </summary>
    public static class DeathClassifier
    {
        /// <param name="pilotsEjected">ArePilotsEjected after the one-frame defer.</param>
        /// <param name="aircraftAlive">Unity-alive after the defer (FinalDestroyAircraft destroys the GameObject).</param>
        /// <param name="hullDestroyed">Primary Damageable missing or IsDestroyed after the defer.</param>
        /// <param name="finalDestroyEvent">True when triggered by Damageable.OnAnythingDestroyed for the hull (unambiguous final destruction).</param>
        public static AircraftLossKind Classify(
            bool pilotsEjected,
            bool aircraftAlive,
            bool hullDestroyed,
            bool finalDestroyEvent)
        {
            // Native: an ejected pilot is safe even if the empty husk crashes later.
            if (pilotsEjected)
                return AircraftLossKind.Ejection;

            // Hull finally destroyed with the pilot still aboard: a real death.
            if (finalDestroyEvent)
                return AircraftLossKind.PilotDeath;

            // Critical burn: aircraft still exists and the hull is intact — the
            // pilot may still eject (or die when the wreck finally explodes).
            // Wait for the next event instead of reporting a premature death.
            if (aircraftAlive && !hullDestroyed)
                return AircraftLossKind.Undetermined;

            // Aircraft gone (or hull destroyed) within the same frame without an
            // ejection: the pilot died.
            return AircraftLossKind.PilotDeath;
        }
    }
}
