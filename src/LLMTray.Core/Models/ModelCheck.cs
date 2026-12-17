using System.Security.Cryptography;
using System.Text;
using LLMTray.Core.Runtime;

namespace LLMTray.Core.Models;

/// <summary>Why a model isn't loaded (adr/0030).</summary>
/// <param name="Message">For the API's answer and the status line; the window words its own question.</param>
/// <param name="HiddenFile">The file with data no part of the model owns: never loaded. Null: the template is what's asked about.</param>
/// <param name="TemplateHash">Kept when the user loads it anyway.</param>
public sealed record ModelRefusal(ModelEntry Model, string Message, string? HiddenFile, long HiddenBytes, IReadOnlyList<TemplateFinding> Findings, string? TemplateHash)
{
    /// <summary>The user may load it all the same.</summary>
    public bool CanAllow => HiddenFile is null && TemplateHash is not null;
}

/// <summary>
/// Checks a model's files before llama-server gets them (adr/0030): data hidden beside the weights, in
/// any of its files, and a chat template with commands or hidden instructions. Read once per file.
/// </summary>
public sealed class ModelCheck(Func<string, bool> isAllowed)
{
    sealed record Seen(long HiddenBytes, IReadOnlyList<TemplateFinding> Findings, string? TemplateHash, bool TooLong);

    readonly Dictionary<(string Path, DateTime Written, long Length), Seen> seen = [];

    public ModelRefusal? Check(ModelEntry model, ServerOptions options)
    {
        var weights = ModelCatalog.WeightsOf(model.FullPath);
        foreach (var file in weights.Append(model.ProjectorPath).Append(options.Draft).OfType<string>())
        {
            var name = Path.GetFileName(file);
            if (Look(file) is not { } odd) continue;
            if (odd.TooLong) return new(model, $"{model.Name} wasn't loaded: the header of {name} is too long to check.", null, 0, [new(TemplateFindingKind.Unreadable, "", [])], null);
            if (odd.HiddenBytes > 0)
            {
                return new(model, $"{model.Name} wasn't loaded: {name} has {odd.HiddenBytes:N0} bytes of data beside the model's weights that nothing in it uses. Malware has been hidden this way.",
                    name, odd.HiddenBytes, [], null);
            }
        }
        if (LlamaServerLaunch.ChoosesTemplate(options.ExtraArguments)) return null;
        // llama.cpp takes the template from the first file.
        if (Look(model.FullPath) is not { Findings.Count: > 0, TemplateHash: { } hash } found || isAllowed(hash)) return null;
        return new(model, $"{model.Name} wasn't loaded: its chat template {Why(found.Findings)}. Open LLMTray to see it and decide.", null, 0, found.Findings, hash);
    }

    static string Why(IReadOnlyList<TemplateFinding> findings) =>
        findings.Any(f => f.Kind == TemplateFindingKind.Command) ? "contains a command"
        : findings.Any(f => f.Kind == TemplateFindingKind.Encoded) ? "has encoded or invisible text in it"
        : findings.Any(f => f.Kind == TemplateFindingKind.Trigger) ? "adds hidden instructions to some messages"
        : "couldn't be checked";

    Seen? Look(string path)
    {
        (string, DateTime, long) key;
        try
        {
            // A link's own time and size say nothing of the file behind it.
            var info = File.ResolveLinkTarget(path, returnFinalTarget: true) as FileInfo ?? new FileInfo(path);
            if (!info.Exists) return null;
            key = (path, info.LastWriteTimeUtc, info.Length);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        lock (seen) if (seen.TryGetValue(key, out var known)) return known;
        // Not a GGUF it can read: llama-server says so itself. Not kept: the file may only be busy.
        if (GgufLayout.TryRead(path) is not { } layout) return null;
        // The one for speech isn't used here.
        var templates = layout.Templates.Where(t => !t.Key.EndsWith(".tts", StringComparison.Ordinal)).OrderBy(t => t.Key, StringComparer.Ordinal).ToList();
        var findings = TemplateCheck.Check([.. templates.Select(t => t.Value)]);
        var hash = templates.Count == 0 ? null
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(templates.Select(t => $"{t.Key}\0{t.Value.Length}\0{t.Value}")))));
        var now = new Seen(layout.HiddenBytes, findings, hash, layout.TooLong);
        lock (seen) seen[key] = now;
        return now;
    }
}
