namespace TCAMultiplayer.Core
{
    public static class PluginMetadata
    {
        public const string Guid = "com.tcamp.mod";
        public const string Name = "TCAMP";
        public const string Version = "0.4.2-preview";
        public const string NetworkVersion = Version + "/2";
        public const string DisplayVersion = "0.4.2 preview";
        // BepInEx 5 parses System.Version, which cannot contain a prerelease suffix.
        public const string LoaderVersion = "0.4.2";
        public const string SupportedGameVersion = "0.18.2.1T";
        public const string SupportedSteamBuild = "25143682";
        public const string SupportedGameModuleId = "483b3962-4275-468c-8379-68682a482c9a";

        public static bool SupportsGameBuild(string gameVersion, System.Guid moduleId)
        {
            return gameVersion == SupportedGameVersion
                && moduleId.ToString("D") == SupportedGameModuleId;
        }
    }
}
