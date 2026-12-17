namespace LLMTray.Core.Downloads;

/// <summary>Who published a repository, by the account in its name as the source gives it.</summary>
public static class Publisher
{
    /// <summary>
    /// Ours, so it can be marked in the lists. A mark only: a model of ours is checked like any other
    /// (adr/0030), and a folder's name on the disk proves nothing.
    /// </summary>
    public static bool IsOurs(DownloadSource source, string? repository) =>
        repository?.StartsWith(source == DownloadSource.Kaggle ? "romanromenskyi/" : "roman220220/", StringComparison.OrdinalIgnoreCase) == true;
}
