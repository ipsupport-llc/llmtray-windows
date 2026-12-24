using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLMTray.Core.Downloads;

public sealed record FeaturedFile(string Name, long Size, string Sha256);
public sealed record HuggingFaceRef(string Repo, string Revision);
public sealed record KaggleRef(string Handle);

/// <summary>
/// One of our models offered in the download window, pinned to an exact
/// file (size and SHA-256) on each source that has it. The same bytes land
/// in the same folder whichever source they came from.
/// </summary>
/// <param name="MinMemoryGB">Memory (GPU or system) it needs to run well.</param>
/// <param name="RecommendedFor">The memory tiers it's the first pick for (Setup.MemoryTier).</param>
/// <param name="Draft">Its MTP drafter (adr/0029): downloaded only for a profile that has speculative decoding on.</param>
public sealed record FeaturedModel(
    string Title,
    string Note,
    string Folder,
    string License,
    FeaturedFile File,
    FeaturedFile? Projector,
    HuggingFaceRef? HuggingFace,
    KaggleRef? Kaggle,
    int MinMemoryGB = 0,
    IReadOnlyList<int>? RecommendedFor = null,
    FeaturedFile? Draft = null)
{
    /// <summary>The download queue's title for its drafter.</summary>
    public string DraftTitle => $"{Title}: MTP drafter";

    /// <summary>
    /// Its drafter alone, beside the model's file wherever that is (the models folder may have
    /// changed since it was loaded), size and SHA-256 checked.
    /// </summary>
    public async Task<DownloadJob?> DraftJobAsync(IModelSource source, string modelFile, CancellationToken cancellationToken)
    {
        if (Draft is not { } d) return null;
        var folder = Path.GetDirectoryName(Path.GetFullPath(modelFile)) ?? throw new DownloadException("the model has no folder");
        var repo = Repository(source.Kind);
        var url = await source.FileUrlAsync(repo, d.Name, cancellationToken).ConfigureAwait(false);
        return new DownloadJob(DraftTitle, [new DownloadItem(url, Inside(folder, d.Name), d.Size, d.Sha256, $"{repo}/{d.Name}")]);
    }

    /// <summary>Whether a download queue title is a drafter's: done, it isn't a model to load.</summary>
    public static bool IsDraftTitle(string title) => title.EndsWith(": MTP drafter", StringComparison.Ordinal);

    public long TotalSize => File.Size + (Projector?.Size ?? 0);

    public bool IsOn(DownloadSource source) => source switch
    {
        DownloadSource.HuggingFace => HuggingFace is not null,
        DownloadSource.Kaggle => Kaggle is not null,
        _ => false,
    };

    /// <summary>Whether a repository found on a source is this model's, whatever version either names.</summary>
    public bool Is(DownloadSource source, string repository) => source switch
    {
        DownloadSource.HuggingFace => string.Equals(HuggingFace?.Repo, repository.Split('@')[0], StringComparison.OrdinalIgnoreCase),
        DownloadSource.Kaggle => Kaggle is { } k && string.Equals(string.Join('/', k.Handle.Split('/').Take(4)), string.Join('/', repository.Split('/').Take(4)), StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    /// <summary>
    /// The download: the model file and its projector from <paramref name="source"/>,
    /// into <c>&lt;root&gt;\&lt;folder&gt;</c>, size and SHA-256 checked.
    /// </summary>
    public async Task<DownloadJob> JobAsync(IModelSource source, string root, CancellationToken cancellationToken)
    {
        var repo = Repository(source.Kind);
        var items = new List<DownloadItem>();
        foreach (var f in Projector is { } p ? new[] { File, p } : [File])
        {
            var url = await source.FileUrlAsync(repo, f.Name, cancellationToken).ConfigureAwait(false);
            items.Add(new DownloadItem(url, Inside(root, Path.Combine(Folder, f.Name)), f.Size, f.Sha256, $"{repo}/{f.Name}"));
        }
        return new DownloadJob(Title, items);
    }

    /// <summary>A path inside the models folder, never outside it.</summary>
    public static string Inside(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
        {
            throw new DownloadException($"'{relative}' would land outside the models folder");
        }
        return full;
    }

    /// <summary>The repository string the source understands.</summary>
    public string Repository(DownloadSource source) => source switch
    {
        DownloadSource.HuggingFace => $"{HuggingFace!.Repo}@{HuggingFace.Revision}",
        DownloadSource.Kaggle => Kaggle!.Handle,
        _ => throw new ArgumentOutOfRangeException(nameof(source)),
    };
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(List<FeaturedModel>))]
internal sealed partial class FeaturedJson : JsonSerializerContext;

public static class FeaturedModels
{
    static readonly Lazy<IReadOnlyList<FeaturedModel>> all = new(Load);

    public static IReadOnlyList<FeaturedModel> All => all.Value;

    /// <summary>The featured model a downloaded file is, by its folder and file name.</summary>
    public static FeaturedModel? Of(Models.ModelEntry model) =>
        All.FirstOrDefault(f => string.Equals(f.Folder, model.Folder, StringComparison.OrdinalIgnoreCase)
            && string.Equals(f.File.Name, Path.GetFileName(model.FullPath), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The featured model whose MTP drafter this model needs fetched: speculative decoding on in
    /// its profile, a drafter known for it, and none beside it yet (adr/0029). Null otherwise.
    /// </summary>
    public static FeaturedModel? DraftToFetch(bool mtpOn, Models.ModelEntry model) =>
        mtpOn && model.DraftPath is null && Of(model) is { Draft: not null } featured ? featured : null;

    static IReadOnlyList<FeaturedModel> Load()
    {
        using var stream = typeof(FeaturedModels).Assembly.GetManifestResourceStream("LLMTray.Core.featured-models.json")
            ?? throw new InvalidOperationException("featured-models.json is not embedded");
        return JsonSerializer.Deserialize(stream, FeaturedJson.Default.ListFeaturedModel) ?? [];
    }
}
