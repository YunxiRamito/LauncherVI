namespace LauncherVI.Engine;

// Only structured values cross the network. The destination resolves storage locations locally.
internal sealed record PresetData(int SchemaVersion, string RepositoryId, string GameVersion,
    string EndpointId, Dictionary<string, string> Settings);
