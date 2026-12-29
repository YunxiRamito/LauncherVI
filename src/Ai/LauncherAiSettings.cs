using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LauncherVI.Engine;
using LauncherVI.Mcp;

namespace LauncherVI.Ai;

internal enum AiServiceMode
{
    Official,
    Custom
}

internal enum AiCustomProtocol
{
    OpenAi,
    Anthropic,
    Gemini
}

internal sealed record AiProviderPreset(
    string Id,
    string DisplayName,
    AiCustomProtocol Protocol,
    string BaseUrl,
    string SuggestedModel,
    bool RequiresApiKey = true);

internal sealed record LauncherAiSettings
{
    public AiServiceMode Mode { get; init; } = AiServiceMode.Official;
    public AiCustomProtocol CustomProtocol { get; init; } = AiCustomProtocol.OpenAi;
    public string CustomBaseUrl { get; init; } = "https://api.deepseek.com";
    /// <summary>DPAPI-encrypted Base64 ciphertext. Never stores plaintext API keys.</summary>
    public string CustomApiKeyProtected { get; init; } = string.Empty;
    public string CustomModel { get; init; } = "deepseek-chat";
    public bool ShowHomeQuickButton { get; init; } = true;
    public bool AllowLauncherTools { get; init; } = true;
    public bool AllowExtraInstall { get; init; }
    public bool AllowWebsiteMcp { get; init; } = true;
    public McpFileAccessMode FileAccessMode { get; init; } = McpFileAccessMode.Ask;

    [JsonIgnore]
    public bool HasCustomApiKey => !string.IsNullOrWhiteSpace(CustomApiKeyProtected);

    internal static readonly LauncherAiSettings Defaults = new();

    internal static readonly IReadOnlyList<AiProviderPreset> Presets = Array.AsReadOnly(new[]
    {
        new AiProviderPreset("deepseek", "DeepSeek", AiCustomProtocol.OpenAi, "https://api.deepseek.com", "deepseek-chat"),
        new AiProviderPreset("openai", "OpenAI", AiCustomProtocol.OpenAi, "https://api.openai.com", "gpt-4o-mini"),
        new AiProviderPreset("anthropic", "Anthropic", AiCustomProtocol.Anthropic, "https://api.anthropic.com", "claude-3-5-sonnet-latest"),
        new AiProviderPreset("gemini", "Gemini", AiCustomProtocol.Gemini, "https://generativelanguage.googleapis.com", "gemini-2.5-flash"),
        new AiProviderPreset("ollama", "Ollama", AiCustomProtocol.OpenAi, "http://127.0.0.1:11434", "qwen2.5:7b", RequiresApiKey: false),
    });

    internal LauncherAiSettings Normalized()
    {
        AiServiceMode mode = Enum.IsDefined(Mode) ? Mode : AiServiceMode.Official;
        AiCustomProtocol proto = Enum.IsDefined(CustomProtocol) ? CustomProtocol : AiCustomProtocol.OpenAi;
        string baseUrl = (CustomBaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (baseUrl.Length > 512)
            baseUrl = baseUrl[..512];
        string model = (CustomModel ?? string.Empty).Trim();
        if (model.Length > 160)
            model = model[..160];
        string protectedKey = (CustomApiKeyProtected ?? string.Empty).Trim();

        return this with
        {
            Mode = mode,
            FileAccessMode = Enum.IsDefined(FileAccessMode) ? FileAccessMode : McpFileAccessMode.Ask,
            CustomProtocol = proto,
            CustomBaseUrl = baseUrl,
            CustomModel = model,
            CustomApiKeyProtected = protectedKey
        };
    }

    internal string GetDecryptedApiKey() => LauncherAiSecretStore.UnprotectFromBase64(CustomApiKeyProtected);

    private bool SameEndpoint(LauncherAiSettings other) =>
        CustomProtocol == other.CustomProtocol &&
        string.Equals(CustomBaseUrl, other.CustomBaseUrl, StringComparison.Ordinal);

    internal bool SameConversationOwner(LauncherAiSettings other, long? currentUid, long? nextUid) =>
        Mode == other.Mode && (Mode == AiServiceMode.Official
            ? currentUid == nextUid
            : SameEndpoint(other) && CustomApiKeyProtected == other.CustomApiKeyProtected);

    internal LauncherAiSettings WithCustomProvider(AiCustomProtocol protocol, string baseUrl, string model, string password)
    {
        var draft = (this with { CustomProtocol = protocol, CustomBaseUrl = baseUrl, CustomModel = model }).Normalized();
        // Neither a saved secret nor an uncommitted password belongs to a different endpoint.
        if (!SameEndpoint(draft))
            return draft with { CustomApiKeyProtected = string.Empty };
        return string.IsNullOrWhiteSpace(password) ? draft : draft.WithPlaintextApiKey(password);
    }

    internal LauncherAiSettings WithPlaintextApiKey(string? plaintextApiKey)
    {
        string trimmed = (plaintextApiKey ?? string.Empty).Trim();
        return this with
        {
            CustomApiKeyProtected = string.IsNullOrEmpty(trimmed)
                ? string.Empty
                : LauncherAiSecretStore.ProtectToBase64(trimmed)
        };
    }

    /// <summary>
    /// Sanitized JSON snapshot safe for MCP <c>get_all_settings</c> and diagnostics.
    /// NEVER emits <see cref="CustomApiKeyProtected"/> or plaintext keys.
    /// </summary>
    internal JsonObject ToSanitizedJson() => new()
    {
        ["mode"] = Mode.ToString(),
        ["customProtocol"] = CustomProtocol.ToString(),
        ["customBaseUrl"] = CustomBaseUrl,
        ["customModel"] = CustomModel,
        ["hasCustomApiKey"] = HasCustomApiKey,
        ["showHomeQuickButton"] = ShowHomeQuickButton,
        ["allowLauncherTools"] = AllowLauncherTools,
        ["allowExtraInstall"] = AllowExtraInstall,
        ["allowWebsiteMcp"] = AllowWebsiteMcp,
        ["fileAccessMode"] = FileAccessMode.ToString()
    };
}

internal static class LauncherAiSettingsStore
{
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    internal static event EventHandler<LauncherAiSettings>? SettingsChanged;

    internal static string FilePath => Path.Combine(LauncherPaths.DataDir, "ai-settings.json");

    internal static LauncherAiSettings Load(string? overridePath = null)
    {
        TryLoad(out var settings, overridePath);
        return settings;
    }

    // A first run has no file. A locked, malformed or unreadable file cannot
    // be used as a grant, even though the settings UI still needs its defaults.
    internal static bool TryLoad(out LauncherAiSettings settings, string? overridePath = null)
    {
        settings = LauncherAiSettings.Defaults;
        lock (Gate)
        {
            try
            {
                string json = File.ReadAllText(overridePath ?? FilePath, Encoding.UTF8);
                var parsed = JsonSerializer.Deserialize<LauncherAiSettings>(json, JsonOptions);
                if (parsed is null) return false;
                settings = parsed.Normalized();
                return true;
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or
                InvalidOperationException or JsonException or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                return false;
            }
        }
    }

    internal static LauncherAiSettings Save(LauncherAiSettings settings, string? overridePath = null)
    {
        var normalized = settings.Normalized();
        string path = overridePath ?? FilePath;
        lock (Gate)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(normalized, JsonOptions);
            string tmpPath = path + ".tmp";
            string bakPath = path + ".bak";

            File.WriteAllText(tmpPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            if (File.Exists(path))
            {
                try
                {
                    File.Copy(path, bakPath, overwrite: true);
                }
                catch
                {
                    // Best-effort backup.
                }
            }
            File.Move(tmpPath, path, overwrite: true);
        }

        if (overridePath is null)
            SettingsChanged?.Invoke(null, normalized);
        return normalized;
    }
}
