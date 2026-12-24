using System.Text.RegularExpressions;

namespace LLMTray.Core.Downloads;

/// <summary>One model of a repository's files: its file, or all the parts of a split model.</summary>
public sealed partial record ModelChoice(string Name, IReadOnlyList<RemoteFile> Parts)
{
    public long Size => Parts.Sum(p => p.Size);

    /// <summary>The models among a repository's files, smallest first: single files, and split models as one choice each.</summary>
    /// <param name="ours">In our repositories an <c>-assistant-</c> file is Gemma's drafter, not a model of its own.</param>
    public static IReadOnlyList<ModelChoice> Of(IReadOnlyList<RemoteFile> files, bool ours = false) =>
        files.Where(f => f.IsModel && !(ours && f.Name.Contains("-assistant-", StringComparison.OrdinalIgnoreCase)))
            .GroupBy(f => Shard().Match(f.Name) is { Success: true } m ? f.Name[..m.Index] : f.Name[..^".gguf".Length])
            .Select(g => new ModelChoice(g.Key, g.OrderBy(f => f.Name, StringComparer.Ordinal).ToList()))
            .OrderBy(c => c.Size).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>The vision projector to take with a model: the smallest, usually the q8 one, as good as f16.</summary>
    public static RemoteFile? Projector(IReadOnlyList<RemoteFile> files) =>
        files.Where(f => f.IsGguf && f.IsProjector).OrderBy(f => f.Size).FirstOrDefault();

    [GeneratedRegex(@"-\d{5}-of-\d{5}\.gguf\z", RegexOptions.IgnoreCase)]
    private static partial Regex Shard();
}
