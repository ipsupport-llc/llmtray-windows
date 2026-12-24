namespace LLMTray.Core.Downloads;

/// <summary>Who published a repository, by the account in its name as the source gives it.</summary>
public static class Publisher
{
    /// <summary>Our accounts.</summary>
    public const string HuggingFace = "roman220220", Kaggle = "romanromenskyi";

    /// <summary>
    /// Ours, so it can be marked in the lists. A mark only: a model of ours is checked like any other
    /// (adr/0030), and a folder's name on the disk proves nothing.
    /// </summary>
    public static bool IsOurs(DownloadSource source, string? repository) =>
        repository?.StartsWith((source == DownloadSource.Kaggle ? Kaggle : HuggingFace) + "/", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// A model of ours without what every one of our names repeats: <c>roman220220/LFM3-1.7B-GGUF-jang-imatrix</c>
    /// and <c>LFM3-1.7B — IPSupport · jang-imatrix</c> are both LFM3-1.7B. A variation that says more stays.
    /// </summary>
    public static string ShortTitle(DownloadSource source, SearchHit hit)
    {
        if (source == DownloadSource.HuggingFace)
        {
            var name = hit.Repository[(hit.Repository.IndexOf('/') + 1)..];
            var end = name.IndexOf("-GGUF", StringComparison.OrdinalIgnoreCase);
            return end > 0 ? name[..end] : name;
        }
        var parts = hit.Title.Split(" · ");
        var title = parts[0];
        var brand = title.IndexOf(" — IPSupport", StringComparison.Ordinal);
        if (brand > 0) title = title[..brand];
        return parts.Length < 2 || parts[1] == "jang-imatrix" ? title : $"{title} · {parts[1]}";
    }
}
