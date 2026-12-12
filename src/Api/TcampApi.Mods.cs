using System;
using System.Collections.Generic;

namespace TCAMultiplayer.Api
{
    /// <summary>A required gameplay plugin registered through RegisterMod.</summary>
    public readonly struct ModDependency
    {
        public readonly string Id;
        public readonly Version MinimumVersion;
        public ModDependency(string id, Version minimumVersion)
        {
            if (!ModHandshakeRegistry.IsValidIdentifier(id)) throw new ArgumentException("Invalid mod id.", nameof(id));
            Id = id;
            MinimumVersion = minimumVersion ?? throw new ArgumentNullException(nameof(minimumVersion));
        }
    }

    public readonly struct TcampDiagnostics
    {
        public readonly int RegisteredMods, Channels, SyncedValues, MessagesDelivered, MessagesRejected, HandlerErrors;
        public readonly ulong PropertyRevision;
        public readonly bool WaitingForSnapshot;

        internal TcampDiagnostics(int mods, int values, ModChannelManager channels, ModPropertyStore properties)
        {
            RegisteredMods = mods;
            SyncedValues = values;
            Channels = channels.ChannelCount;
            MessagesDelivered = channels.Delivered;
            MessagesRejected = channels.Rejected;
            HandlerErrors = channels.HandlerErrors;
            PropertyRevision = properties.Revision;
            WaitingForSnapshot = properties.WaitingForSnapshot;
        }
    }

    public static partial class TcampApi
    {
        private sealed class ModRegistration : IDisposable
        {
            internal string Id;
            internal Version Version;
            internal ModDependency[] Requirements;
            internal IDisposable TagHandle;

            public void Dispose()
            {
                if (Mods.TryGetValue(Id, out var current) && current == this) Mods.Remove(Id);
                TagHandle?.Dispose();
                TagHandle = null;
            }
        }

        private static readonly SortedDictionary<string, ModRegistration> Mods =
            new SortedDictionary<string, ModRegistration>(StringComparer.Ordinal);

        /// <summary>Register before hosting or joining. Gameplay version mismatches fail the existing lobby handshake.</summary>
        public static IDisposable RegisterMod(string id, Version version, params ModDependency[] requirements)
        {
            if (!ModHandshakeRegistry.IsValidIdentifier(id)) throw new ArgumentException("Invalid mod id.", nameof(id));
            if (version == null) throw new ArgumentNullException(nameof(version));
            if (InSession) throw new InvalidOperationException("Register gameplay mods before joining or hosting.");
            if (Mods.ContainsKey(id)) throw new ArgumentException("This mod is already registered.", nameof(id));
            var required = (ModDependency[])(requirements ?? Array.Empty<ModDependency>()).Clone();
            foreach (var dep in required)
                if (dep.MinimumVersion == null || dep.Id == id)
                    throw new ArgumentException("Invalid or self-referencing dependency.", nameof(requirements));
            var registration = new ModRegistration { Id = id, Version = version, Requirements = required };
            Mods.Add(id, registration);
            registration.TagHandle = ModHandshakeRegistry.Register(id, version.ToString());
            return registration;
        }

        /// <summary>Check after all plugins have registered. A missing requirement blocks session creation.</summary>
        public static string[] GetModIssues()
        {
            var issues = new List<string>();
            foreach (var mod in Mods.Values)
                foreach (var dep in mod.Requirements)
                    if (!Mods.TryGetValue(dep.Id, out var found) || found.Version < dep.MinimumVersion)
                        issues.Add($"{mod.Id} requires {dep.Id} {dep.MinimumVersion} or newer (found {found?.Version.ToString() ?? "none"}).");
            return issues.ToArray();
        }

        public static TcampDiagnostics GetDiagnostics() => new TcampDiagnostics(Mods.Count, Values.Count, Channels, Properties);
    }
}
