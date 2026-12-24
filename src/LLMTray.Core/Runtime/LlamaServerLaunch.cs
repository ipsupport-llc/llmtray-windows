using System.Globalization;
using LLMTray.Core.Models;

namespace LLMTray.Core.Runtime;

/// <summary>Options the user sets for llama-server: the model's profile (adr/0008).</summary>
/// <param name="ContextSize">0 lets llama-server pick: the model's own, cut to fit memory (<c>--fit</c>).</param>
/// <param name="KvCacheType">f16, q8_0 or q4_0 for the K and V caches.</param>
/// <param name="Parallel">Requests answered at once; 0: llama-server's own choice.</param>
/// <param name="ExtraArguments">More flags as the user wrote them, last.</param>
/// <param name="Draft">The MTP drafter to speculate with (adr/0029), or null.</param>
/// <param name="ExpertsOnDisk">Set only for a mixture-of-experts model: one that doesn't fit the graphics card reads its experts from the disk (adr/0033).</param>
public sealed record ServerOptions(int ContextSize = 0, string KvCacheType = "f16", int Parallel = 0, string ExtraArguments = "", string? Draft = null,
    bool ExpertsOnDisk = false);

/// <summary>The llama-server command line for one model (adr/0001).</summary>
public static class LlamaServerLaunch
{
    /// <summary>llama-server's flags (b13669) that choose a draft model.</summary>
    static readonly HashSet<string> DrafterFlags = new(StringComparer.Ordinal)
    {
        "-md", "--model-draft", "--spec-draft-model", "-hfd", "-hfrd", "--hf-repo-draft", "--spec-draft-hf",
    };

    /// <summary>
    /// Whether the extra arguments choose a draft model themselves: then the model's own isn't added.
    /// Long flags count with '_' for '-', as llama.cpp reads them.
    /// </summary>
    public static bool ChoosesDrafter(string? extraArguments) => HasFlag(extraArguments, DrafterFlags);

    /// <summary>Whether they choose the kind of speculation (<c>--spec-type</c>): then only that part of ours is left out.</summary>
    static bool ChoosesSpecType(string? extraArguments) => HasFlag(extraArguments, SpecTypeFlag);

    static readonly HashSet<string> SpecTypeFlag = new(StringComparer.Ordinal) { "--spec-type" };

    /// <summary>Whether they give the chat template: then the one in the model's file isn't used (llama.cpp's common_chat_templates_init).</summary>
    public static bool ChoosesTemplate(string? extraArguments)
    {
        var words = CommandLine.Split(extraArguments).ToList();
        // An empty one is none to llama.cpp: it takes the file's.
        return words.Select((w, i) => TemplateFlags.Contains(w.Replace('_', '-')) && i + 1 < words.Count && words[i + 1].Trim().Length > 0).LastOrDefault(used => used);
    }

    static readonly HashSet<string> TemplateFlags = new(StringComparer.Ordinal) { "--chat-template", "--chat-template-file" };

    static bool HasFlag(string? extraArguments, IReadOnlySet<string> flags) =>
        CommandLine.Split(extraArguments).Any(a =>
            flags.Contains(a.StartsWith("--", StringComparison.Ordinal) ? a.Replace('_', '-') : a));

    /// <summary>The environment variable llama-server reads its API key from.</summary>
    public const string ApiKeyVariable = "LLAMA_API_KEY";

    /// <summary>
    /// The flags that leave a model's experts on the disk (adr/0033), for one try to load it. llama.cpp decides
    /// itself: a model that fits the card loads as before. Nothing on the CPU: there the
    /// model file is mapped, and what isn't in the RAM is read from the disk anyway.
    /// </summary>
    public static IReadOnlyList<string> DiskArguments(ServerOptions options, ModelEntry model, LoadAttempt attempt)
    {
        if (!options.ExpertsOnDisk || attempt.Backend.Name == "cpu") return [];
        // For a built-in card llama.cpp reads the whole file into the RAM, which is what this is to avoid.
        // Only when the model is bigger than the card may use: a mapped one that fits would be there twice.
        // Cards that couldn't be listed may be built in; for others mapping is what llama.cpp does anyway.
        var mapped = attempt.Devices.Count == 0 || attempt.Devices.Any(d => DevicePlan.IsIntegrated(d.Description)) && model.SizeBytes > attempt.Devices.Sum(d => d.FreeMiB) << 20;
        return mapped ? ["--moe-cache-fit", "--load-mode", "mmap"] : ["--moe-cache-fit"];
    }

    /// <param name="disk"><see cref="DiskArguments"/>.</param>
    /// <param name="devices">The cards to run on (llama.cpp's names, "Vulkan0"); none: llama.cpp's own pick (adr/0028).</param>
    public static LaunchPlan Build(string serverExecutable, ModelEntry model, int port, string apiKey, string? logFile, ServerOptions options,
        IReadOnlyList<string>? devices = null, IReadOnlyList<string>? disk = null)
    {
        var args = new List<string>
        {
            "--model", model.FullPath,
            "--alias", model.Name,
            // Loopback only, on a port chosen at launch; the proxy is the way in.
            "--host", "127.0.0.1",
            "--port", port.ToString(CultureInfo.InvariantCulture),
            // The proxy serves the API; llama-server's own web page isn't offered.
            "--no-webui",
        };
        if (model.ProjectorPath is not null)
        {
            args.AddRange(["--mmproj", model.ProjectorPath]);
        }
        if (options.ContextSize > 0)
        {
            args.AddRange(["--ctx-size", options.ContextSize.ToString(CultureInfo.InvariantCulture)]);
        }
        if (options.KvCacheType is "q8_0" or "q4_0")
        {
            args.AddRange(["--cache-type-k", options.KvCacheType, "--cache-type-v", options.KvCacheType]);
        }
        if (options.Parallel > 0)
        {
            args.AddRange(["--parallel", options.Parallel.ToString(CultureInfo.InvariantCulture)]);
        }
        if (devices is { Count: > 0 })
        {
            args.AddRange(["--device", string.Join(",", devices)]);
        }
        if (disk is not null) args.AddRange(disk);
        if (logFile is not null)
        {
            args.AddRange(["--log-file", logFile]);
        }
        var extra = CommandLine.Split(options.ExtraArguments);
        // The model's MTP drafter, all of it on the GPU, three tokens ahead (adr/0029): measured on
        // Qwen 4, x1.57 on code, x1.22 on prose. Extra arguments that choose a drafter themselves win.
        if (options.Draft is { } draft && !ChoosesDrafter(options.ExtraArguments))
        {
            // Their own --spec-type (draft-mtp chained with ngram-mod, say) is kept, with our drafter.
            if (!ChoosesSpecType(options.ExtraArguments)) args.AddRange(["--spec-type", "draft-mtp"]);
            args.AddRange(["--model-draft", draft, "-ngld", "999", "--spec-draft-n-max", "3"]);
        }
        // Last, as written: a conflicting flag there is the user's call.
        args.AddRange(extra);
        // The key goes in the environment, not on the command line, where
        // any local process could read it.
        var env = new Dictionary<string, string> { [ApiKeyVariable] = apiKey };
        return new LaunchPlan(serverExecutable, args, env, logFile);
    }
}
