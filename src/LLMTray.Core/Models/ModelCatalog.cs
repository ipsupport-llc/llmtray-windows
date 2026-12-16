using System.Text.RegularExpressions;

namespace LLMTray.Core.Models;

/// <summary>
/// The GGUF models in one folder. The layout is LM Studio's and Hugging
/// Face's, <c>publisher/repo/file.gguf</c>, but any depth up to four works.
/// </summary>
public sealed partial class ModelCatalog
{
    public ModelCatalog(string root, IReadOnlyList<ModelEntry> models)
    {
        Root = root;
        Models = models;
    }

    public string Root { get; }
    public IReadOnlyList<ModelEntry> Models { get; }

    public static ModelCatalog Empty(string root) => new(root, []);

    /// <summary>Reads the folder. A missing folder is an empty catalog.</summary>
    public static ModelCatalog Scan(string root)
    {
        if (!Directory.Exists(root)) return Empty(root);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MaxRecursionDepth = 4,
            IgnoreInaccessible = true,
            MatchCasing = MatchCasing.CaseInsensitive,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        };
        var files = Directory.EnumerateFiles(root, "*.gguf", options)
            .Select(path => new FileInfo(path))
            .ToList();

        var found = new List<(string Stem, string Relative, string Full, string? Projector, long Size, string? Draft)>();
        foreach (var group in files.GroupBy(f => f.DirectoryName ?? "", StringComparer.OrdinalIgnoreCase))
        {
            var projectors = group.Where(f => IsProjector(f.Name)).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var projector = projectors.FirstOrDefault()?.FullName;
            // An MTP drafter is its model's, not a model to chat with (adr/0029).
            var drafts = group.Where(f => IsDraft(f.Name)).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var file in group.Where(f => !IsProjector(f.Name) && !IsDraft(f.Name)))
            {
                var shard = ShardPattern().Match(file.Name);
                string stem;
                long size = file.Length;
                if (shard.Success)
                {
                    // A split model is listed once, by its first shard.
                    if (shard.Groups["index"].Value != "00001") continue;
                    stem = file.Name[..shard.Index];
                    size = group.Where(f => ShardPattern().Match(f.Name) is { Success: true } m && f.Name[..m.Index] == stem)
                        .Sum(f => f.Length);
                }
                else
                {
                    stem = Path.GetFileNameWithoutExtension(file.Name);
                }
                var relative = Path.GetRelativePath(root, file.FullName).Replace('\\', '/');
                found.Add((stem, relative, file.FullName, projector, size, DraftFor(stem, drafts)));
            }
        }

        // The file name is the model's name; two files with the same name in
        // different folders are both named by their path instead.
        var duplicates = found.GroupBy(f => f.Stem, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var models = found
            .Select(f => new ModelEntry(
                duplicates.Contains(f.Stem) ? WithoutExtension(f.Relative) : f.Stem,
                f.Relative, f.Full, f.Projector, f.Size, f.Draft))
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new ModelCatalog(root, models);
    }

    /// <summary>
    /// The model a request's <c>model</c> field names: its name, then its
    /// path in the models folder (with or without <c>.gguf</c>), then its
    /// folder when that folder holds only one model. Nothing outside the
    /// models folder resolves.
    /// </summary>
    public ModelEntry? Resolve(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var byName = Models.FirstOrDefault(m => m.Name == name)
            ?? Models.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        if (byName is not null) return byName;

        var path = name.Replace('\\', '/').Trim('/');
        var byPath = Models.FirstOrDefault(m =>
            string.Equals(m.RelativePath, path, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(WithoutExtension(m.RelativePath), path, StringComparison.OrdinalIgnoreCase));
        if (byPath is not null) return byPath;

        var inFolder = Models.Where(m =>
            string.Equals(m.Folder, path, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(LastSegment(m.Folder), path, StringComparison.OrdinalIgnoreCase)).ToList();
        return inFolder.Count == 1 ? inFolder[0] : null;
    }

    /// <summary>The same model in this catalog (by file), after a rescan.</summary>
    public ModelEntry? Find(ModelEntry model) =>
        Models.FirstOrDefault(m => string.Equals(m.FullPath, model.FullPath, StringComparison.OrdinalIgnoreCase));

    /// <summary>The model's weights: the file, or every shard of a split one.</summary>
    public static IReadOnlyList<string> WeightsOf(string path)
    {
        var dir = Path.GetDirectoryName(path) ?? "";
        var name = Path.GetFileName(path);
        var shard = ShardPattern().Match(name);
        if (!shard.Success || !Directory.Exists(dir)) return [path];
        var stem = name[..shard.Index];
        return [.. Directory.EnumerateFiles(dir, "*.gguf")
            .Where(f => ShardPattern().Match(Path.GetFileName(f)) is { Success: true } m && Path.GetFileName(f).AsSpan(0, m.Index).Equals(stem, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.Ordinal)];
    }

    /// <summary>
    /// The files that go when a model is deleted: its weights (every shard)
    /// and its projector, unless another model in the folder uses it too.
    /// </summary>
    public IReadOnlyList<string> FilesOf(ModelEntry model)
    {
        var files = WeightsOf(model.FullPath).ToList();
        if (model.ProjectorPath is { } projector
            && !Models.Any(m => m != model && string.Equals(m.ProjectorPath, projector, StringComparison.OrdinalIgnoreCase)))
        {
            files.Add(projector);
        }
        // Its drafter too: hidden from the list, nothing else would ever remove it.
        if (model.DraftPath is { } draft
            && !Models.Any(m => m != model && string.Equals(m.DraftPath, draft, StringComparison.OrdinalIgnoreCase)))
        {
            files.Add(draft);
        }
        return files;
    }

    static bool IsProjector(string fileName) =>
        fileName.Contains("mmproj", StringComparison.OrdinalIgnoreCase);

    /// <summary>An MTP drafter, as our GGUF repositories name it: <c>mtp-&lt;model&gt;-&lt;quant&gt;.gguf</c>.</summary>
    public static bool IsDraft(string fileName) =>
        fileName.StartsWith("mtp-", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The drafter of a model in its folder: the one named for it, <c>mtp-&lt;model&gt;-&lt;quant&gt;.gguf</c>,
    /// whose model part begins the model's name (Qwen4-35B-A3B-small and -jang share
    /// mtp-Qwen4-35B-A3B-Q8_0.gguf); the longest such match, so a folder's other models don't take it.
    /// </summary>
    static string? DraftFor(string modelStem, IReadOnlyList<FileInfo> drafts) =>
        drafts.Select(d => (d.FullName, Base: DraftBase(d.Name)))
            .Where(d => d.Base.Length > 0 && modelStem.StartsWith(d.Base, StringComparison.OrdinalIgnoreCase)
                && (modelStem.Length == d.Base.Length || modelStem[d.Base.Length] is '-' or '.' or '_'))
            .OrderByDescending(d => d.Base.Length)
            .Select(d => d.FullName)
            .FirstOrDefault();

    /// <summary>mtp-Qwen4-35B-A3B-Q8_0.gguf → Qwen4-35B-A3B: without the prefix, the extension and the last part (its quant).</summary>
    static string DraftBase(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName)[4..];
        var dash = stem.LastIndexOf('-');
        return dash > 0 ? stem[..dash] : stem;
    }

    static string WithoutExtension(string relative) =>
        relative.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ? relative[..^5] : relative;

    static string LastSegment(string folder)
    {
        var i = folder.LastIndexOf('/');
        return i < 0 ? folder : folder[(i + 1)..];
    }

    [GeneratedRegex(@"-(?<index>\d{5})-of-\d{5}\.gguf\z", RegexOptions.IgnoreCase)]
    private static partial Regex ShardPattern();
}
