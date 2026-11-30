# Legacy Mod Sync reference tests

These files preserve the previous folder-mirroring implementation and its baseline
tests. They are compiled only into the test assembly. Do not wire them back into
the plugin or use their delete/overwrite behavior as the desired product policy.

The production implementation is in `src/Compatibility/ModProfileManifest.cs`,
`ModContentStore.cs`, `ModManifestCollector.cs`, `ModProfileRuntime.cs` and related
helpers. New behavior is tested by `ModContentStoreTests`, `ModSyncTransferTests`,
`ModActivationJournalTests` and `ModJsonTests`.
