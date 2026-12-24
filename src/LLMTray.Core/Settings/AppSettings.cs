using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLMTray.Core.Settings;

/// <summary>The user's settings, kept as JSON in the app's data folder.</summary>
public sealed record AppSettings
{
    /// <summary>null: the default folder (<see cref="AppPaths.DefaultModelsFolder"/>).</summary>
    public string? ModelsFolder { get; init; }

    /// <summary>The model to load when the app starts: the last one loaded.</summary>
    public string? LastModel { get; init; }

    public bool LoadLastModelOnStart { get; init; } = true;

    /// <summary>Chat templates the user chose to load anyway (adr/0030), by their SHA-256: not asked about again.</summary>
    public IReadOnlyList<string>? AllowedTemplates { get; init; }

    /// <summary>Where each window was ("chat", "settings"): it opens there again.</summary>
    public IReadOnlyDictionary<string, WindowPlace>? WindowPlaces { get; init; }

    /// <summary>Where the download window gets models: some networks reach only one source.</summary>
    public Downloads.DownloadSource DownloadSource { get; init; } = Downloads.DownloadSource.HuggingFace;

    /// <summary>The app's language ("de", "pt-BR", …); null: Windows' display language.</summary>
    public string? Language { get; init; }

    /// <summary>null: beta when running a beta, else stable (the Mac app's default).</summary>
    public Updates.UpdateChannel? UpdateChannel { get; init; }

    /// <summary>Check at start and every 12 hours.</summary>
    public bool CheckForUpdates { get; init; } = true;

    /// <summary>The first-run wizard's version once it was finished or closed (adr/0010); null: never.</summary>
    public int? SetupCompleted { get; init; }

    /// <summary>How much thinking models think in the chat (adr/0011): High is as long as they take.</summary>
    public Chat.ThinkingEffort ThinkingEffort { get; init; } = Chat.ThinkingEffort.High;

    /// <summary>The chat may work in folders the user grants (adr/0016): on for a new install (<see cref="ForNewInstall"/>); still no folder until one is granted.</summary>
    public bool FolderTools { get; init; }

    /// <summary>Files in projects, searched by the chat (adr/0021): on for a new install; the embedder is downloaded only when asked.</summary>
    public bool ProjectFiles { get; init; }

    /// <summary>The composer may show the model a window or the screen (adr/0022): on for a new install; nothing is taken until a click.</summary>
    public bool ShowWindows { get; init; }

    /// <summary>Documents (adr/0024): the chat may make PDFs with charts (make_document). On for a new install.</summary>
    public bool Documents { get; init; }

    /// <summary>
    /// A first run's settings (adr/0009): every tool on. Only when there was no settings.json: a file from an
    /// older version that lacks a key reads it as off, so an update turns nothing on.
    /// </summary>
    public AppSettings ForNewInstall() => this with { FolderTools = true, ProjectFiles = true, ShowWindows = true, Documents = true };

    /// <summary>How much of a model's context a project's pinned files may take together (10–90%).</summary>
    public double PinShare { get; init; } = 0.5;

    /// <summary>
    /// Share anonymous usage statistics (adr/0019): on for a new install, never
    /// turned on by an update (null: an install from before that never chose).
    /// </summary>
    public bool? ShareUsage { get; init; }

    /// <summary>The random install id reports carry while sharing is on; a new one each time it's turned on.</summary>
    public Guid? UsageId { get; init; }

    /// <summary>
    /// Usage statistics of the API (adr/0026): requests and tokens per model, client and day, kept on
    /// this PC only and never sent. Off until turned on; nothing to do with <see cref="ShareUsage"/>.
    /// </summary>
    public bool KeepRequestStatistics { get; init; }

    /// <summary>0: llama-server picks (the model's own context, cut to fit memory).</summary>
    public int ContextSize { get; init; }

    /// <summary>Clients must send the API key (adr/0027): off until turned on. The key itself is kept DPAPI-protected, not here.</summary>
    public bool RequireApiKey { get; init; }

    /// <summary>Apps on this PC go without the key; only other devices need it.</summary>
    public bool ApiKeyOnlyFromOtherDevices { get; init; } = true;

    /// <summary>The user's choice to let devices on the network in; it takes effect only with the key required.</summary>
    public bool AllowNetwork { get; init; }

    /// <summary>Whether the API listens on the network: on Windows only with the key required (adr/0027).</summary>
    [JsonIgnore]
    public bool ListensOnNetwork => AllowNetwork && RequireApiKey;

    /// <summary>Settings › Models › "Run models on" (adr/0028): <see cref="Runtime.DeviceChoice"/>'s auto, all, cpu or card:&lt;name&gt;.</summary>
    public string RunOn { get; init; } = Runtime.DeviceChoice.Automatic;

    /// <summary>A mixture-of-experts model bigger than the graphics memory keeps its experts in the file and the most used ones on the card (adr/0033).</summary>
    public bool ExpertsOnDisk { get; init; }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJson : JsonSerializerContext;

/// <summary>Reads and writes <c>settings.json</c>.</summary>
public sealed class SettingsStore(string file)
{
    public string File { get; } = file;

    /// <summary>The saved settings; defaults when the file is missing or unreadable.</summary>
    public AppSettings Load()
    {
        try
        {
            using var stream = System.IO.File.OpenRead(File);
            return JsonSerializer.Deserialize(stream, SettingsJson.Default.AppSettings) ?? new AppSettings();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new AppSettings();
        }
    }

    /// <summary>Written to a temporary file and moved into place, so a crash never leaves half a file.</summary>
    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        var temp = File + ".tmp";
        System.IO.File.WriteAllText(temp, JsonSerializer.Serialize(settings, SettingsJson.Default.AppSettings));
        System.IO.File.Move(temp, File, overwrite: true);
    }
}

/// <summary>Where things live.</summary>
public static class AppPaths
{
    /// <summary><c>%USERPROFILE%\.llmtray\models</c> (adr/0001).</summary>
    public static string DefaultModelsFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".llmtray", "models");
}
