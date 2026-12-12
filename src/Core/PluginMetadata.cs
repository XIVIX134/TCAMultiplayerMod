namespace TCAMultiplayer.Core
{
    public static class PluginMetadata
    {
        public const string Guid = "com.tcamp.mod";
        public const string Name = "TCAMP";
        public const string Version = ReleaseMetadata.Version;
        public const string GameBranch = ReleaseMetadata.GameBranch;
        public const string NetworkVersion = "TCAMP/" + ReleaseMetadata.Version + "/" + ReleaseMetadata.NetworkRevision + "/" + ReleaseMetadata.GameVersion + "/" + ReleaseMetadata.GameModuleId;
        public const string DisplayVersion = Version;
        // BepInEx 5 requires a numeric System.Version.
        public const string LoaderVersion = ReleaseMetadata.NumericVersion;
        public const string SupportedGameVersion = ReleaseMetadata.GameVersion;
        public const string SupportedSteamBuild = ReleaseMetadata.SteamBuild;
        public const string SupportedGameModuleId = ReleaseMetadata.GameModuleId;
        public const string SupportedGameSha256 = ReleaseMetadata.GameSha256;

        public static string NetworkVersionFor(string gameVersion, System.Guid moduleId)
        {
            // Catalog approval can add game builds without recompiling this DLL. Admission must still
            // identify the actual running game rather than the original compile-time target, and
            // requires an exact TCAMP version match so older/newer mod versions never mix in a lobby.
            string baseVersion = "TCAMP/" + ReleaseMetadata.Version + "/" + ReleaseMetadata.NetworkRevision + "/" + gameVersion + "/" + moduleId.ToString("D");
            return Api.ModHandshakeRegistry.AppendToNetworkVersion(baseVersion);
        }

        public static bool SupportsGameBuild(string gameVersion, System.Guid moduleId)
        {
            return gameVersion == SupportedGameVersion
                && moduleId.ToString("D") == SupportedGameModuleId;
        }
    }
}
