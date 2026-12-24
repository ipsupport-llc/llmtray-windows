using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLMTray.Core.Downloads;

public enum DownloadSource { HuggingFace, Kaggle }

/// <summary>A file in a remote model repository.</summary>
/// <param name="Sha256">Known for Hugging Face LFS files; Kaggle lists sizes only.</param>
public sealed record RemoteFile(string Name, long Size, string? Sha256 = null)
{
    public bool IsGguf => Name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase);
    public bool IsProjector => Name.Contains("mmproj", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A model to load, not one of the files published beside it: a vision projector, an MTP drafter, or the
    /// importance matrix the quantization was made with (<c>imatrix-….gguf</c>, <c>….imatrix.gguf</c>).
    /// </summary>
    public bool IsModel
    {
        get
        {
            var file = Name[(Name.LastIndexOf('/') + 1)..];
            return IsGguf && !IsProjector && !Models.ModelCatalog.IsDraft(file)
                && !file.StartsWith("imatrix", StringComparison.OrdinalIgnoreCase)
                && !file.EndsWith(".imatrix.gguf", StringComparison.OrdinalIgnoreCase);
        }
    }
}

/// <summary>Where models come from. Some networks reach only one of them (a corporate firewall).</summary>
public interface IModelSource
{
    DownloadSource Kind { get; }

    /// <summary>The files of a repository (HF: <c>publisher/repo</c>; Kaggle: <c>owner/model/framework/variation[/version]</c>).</summary>
    Task<IReadOnlyList<RemoteFile>> ListAsync(string repository, CancellationToken cancellationToken);

    /// <summary>
    /// The repository at its current version (HF: <c>repo@commit</c>; Kaggle:
    /// <c>…/variation/N</c>), so a listing and the downloads after it agree
    /// even if a new version is published in between.
    /// </summary>
    Task<string> PinAsync(string repository, CancellationToken cancellationToken);

    /// <summary>The download URL of one file.</summary>
    Task<Uri> FileUrlAsync(string repository, string file, CancellationToken cancellationToken);

    /// <summary>The models-folder subfolder files of this repository go to.</summary>
    string LocalFolder(string repository);

    /// <summary>A quick check that this network reaches the source.</summary>
    Task<bool> IsReachableAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Repositories with GGUF models matching the words, most downloaded first: a name, part of one, or
    /// <c>owner/words</c>. Each hit's <see cref="SearchHit.Repository"/> is what <see cref="ListAsync"/> takes.
    /// </summary>
    Task<IReadOnlyList<SearchHit>> SearchAsync(string query, CancellationToken cancellationToken);

    /// <summary>The chat models LLMTray's makers have published here as GGUF, newest first: asked live, so a new one needs no update.</summary>
    Task<IReadOnlyList<SearchHit>> OursAsync(CancellationToken cancellationToken);

    /// <summary>The architecture a GGUF file names in its header (its first bytes are read); null when it can't be told.</summary>
    Task<string?> ArchitectureAsync(string repository, string file, CancellationToken cancellationToken);
}

/// <summary>A repository found by a search; <see cref="Size"/> when the source says it.</summary>
/// <param name="Architecture">Its GGUF architecture (<c>lfm3</c>), when the source says it: what llama.cpp must know to load it.</param>
public sealed record SearchHit(string Repository, string Title, long? Downloads, long? Size = null, string? Architecture = null);

public sealed class HuggingFaceSource(HttpClient http, Uri? baseUri = null) : IModelSource
{
    readonly Uri root = baseUri ?? new Uri("https://huggingface.co/");

    public DownloadSource Kind => DownloadSource.HuggingFace;

    /// <summary><c>publisher/repo</c>, optionally <c>@revision</c>.</summary>
    static (string Repo, string Revision) Parse(string repository)
    {
        var at = repository.IndexOf('@');
        var repo = (at < 0 ? repository : repository[..at]).Trim().Trim('/');
        var revision = at < 0 ? "main" : repository[(at + 1)..].Trim();
        var parts = repo.Split('/');
        if (parts.Length != 2 || parts.Any(p => p.Length == 0 || p is "." or ".."))
        {
            throw new ArgumentException($"'{repository}' is not a Hugging Face repository (publisher/repo)");
        }
        return (repo, revision.Length == 0 ? "main" : revision);
    }

    public async Task<IReadOnlyList<RemoteFile>> ListAsync(string repository, CancellationToken cancellationToken)
    {
        var (repo, revision) = Parse(repository);
        var files = new List<RemoteFile>();
        Uri? url = new Uri(root, $"api/models/{Escape(repo)}/tree/{Uri.EscapeDataString(revision)}?recursive=1");
        // The tree comes in pages, linked by the Link header's rel="next".
        while (url is not null)
        {
            var (json, next) = await GetJsonPageAsync(http, url, cancellationToken, refusalIsMissing: true).ConfigureAwait(false);
            files.AddRange(Shape(url, () => json.AsArray()
                .OfType<JsonObject>()
                .Where(f => f["type"]?.GetValue<string>() == "file")
                .Select(f => new RemoteFile(
                    f["path"]!.GetValue<string>(),
                    f["size"]?.GetValue<long>() ?? 0,
                    f["lfs"]?["oid"]?.GetValue<string>())).ToList()));
            url = next;
        }
        return files;
    }

    public async Task<string> PinAsync(string repository, CancellationToken cancellationToken)
    {
        var (repo, revision) = Parse(repository);
        if (revision.Length == 40 && revision.All(Uri.IsHexDigit)) return $"{repo}@{revision}";
        var info = await GetJsonAsync(http, new Uri(root, $"api/models/{Escape(repo)}/revision/{Uri.EscapeDataString(revision)}"), cancellationToken, refusalIsMissing: true)
            .ConfigureAwait(false);
        var sha = Shape(root, () => info["sha"]?.GetValue<string>()) ?? throw new DownloadException("Hugging Face didn't name the repository's current commit");
        return $"{repo}@{sha}";
    }

    public Task<Uri> FileUrlAsync(string repository, string file, CancellationToken cancellationToken)
    {
        var (repo, revision) = Parse(repository);
        var path = Escape(file);
        return Task.FromResult(new Uri(root, $"{Escape(repo)}/resolve/{Uri.EscapeDataString(revision)}/{path}"));
    }

    public string LocalFolder(string repository) => Parse(repository).Repo;

    /// <summary>An API answer of an unexpected shape is reported, not thrown as a crash.</summary>
    internal static T Shape<T>(Uri url, Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception e) when (e is InvalidOperationException or NullReferenceException or FormatException)
        {
            throw Errors.NotTheApi(url);
        }
    }

    internal static string Escape(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    public Task<bool> IsReachableAsync(CancellationToken cancellationToken) =>
        Reachability.CheckAsync(http, new Uri(root, "api/models?limit=1"), cancellationToken);

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(string query, CancellationToken cancellationToken)
    {
        query = query.Trim();
        if (query.Length == 0) return [];
        // Its search matches the whole id, so "owner/part" and a bare owner both find their repositories.
        return await FindAsync($"search={Uri.EscapeDataString(query)}&sort=downloads&direction=-1&limit=30", cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SearchHit>> OursAsync(CancellationToken cancellationToken) =>
        await FindAsync($"author={Publisher.HuggingFace}&sort=createdAt&direction=-1&limit=100", cancellationToken).ConfigureAwait(false);

    /// <summary>GGUF repositories only, and of those not the image, speech and embedding models: nothing here can chat with them.</summary>
    async Task<IReadOnlyList<SearchHit>> FindAsync(string query, CancellationToken cancellationToken)
    {
        var url = new Uri(root, $"api/models?{query}&filter=gguf&expand[]=downloads&expand[]=pipeline_tag&expand[]=gguf");
        var json = await GetJsonAsync(http, url, cancellationToken).ConfigureAwait(false);
        return Shape(url, () => json.AsArray().OfType<JsonObject>()
            .Select(m => (Id: m["id"]!.GetValue<string>(), Downloads: m["downloads"]?.GetValue<long>(),
                Task: m["pipeline_tag"]?.GetValue<string>(), Architecture: (m["gguf"] as JsonObject)?["architecture"]?.GetValue<string>()))
            .Where(m => ChatModels.CanChat(m.Task, m.Architecture))
            .Select(m => new SearchHit(m.Id, m.Id, m.Downloads, null, m.Architecture))
            .ToList());
    }

    public async Task<string?> ArchitectureAsync(string repository, string file, CancellationToken cancellationToken) =>
        await GgufHeader.ArchitectureAsync(http, await FileUrlAsync(repository, file, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

    /// <summary>How a source names a repository, for "not found" (Hugging Face's form by default).</summary>
    internal const string HubForm = "owner/model-GGUF", KaggleForm = "owner/model/gguf/variation";

    /// <param name="refusalIsMissing">Hugging Face: a 401/403 from the API is how it answers a repository that isn't there.
    /// Elsewhere (Kaggle) it's a refusal: a gated model, terms not accepted.</param>
    internal static async Task<JsonNode> GetJsonAsync(HttpClient http, Uri url, CancellationToken cancellationToken,
        bool refusalIsMissing = false, string form = HubForm) =>
        (await GetJsonPageAsync(http, url, cancellationToken, refusalIsMissing, form).ConfigureAwait(false)).Json;

    internal static async Task<(JsonNode Json, Uri? Next)> GetJsonPageAsync(HttpClient http, Uri url, CancellationToken cancellationToken,
        bool refusalIsMissing = false, string form = HubForm)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        HttpResponseMessage response;
        try
        {
            response = await http.GetAsync(url, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new DownloadException($"{url.Host} didn't answer in 45 s (blocked by a firewall?). Try the other source.");
        }
        using var owned = response;
        Errors.ThrowIfProxyAuth(response);
        var refused = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
        // A gateway's denial page (not the API's JSON) is reported as not reaching the source.
        if (refused && response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true)
        {
            throw Errors.NotTheApi(url);
        }
        // Hugging Face answers a repository that isn't there (or is private) with 401, not 404.
        if (response.StatusCode == HttpStatusCode.NotFound || (refused && refusalIsMissing))
        {
            throw new DownloadException($"Not found. Check the full name, like {form}; private repositories aren't supported.");
        }
        if (refused)
        {
            throw new DownloadException($"{url.Host} refused it ({(int)response.StatusCode}): the model may need its terms accepted on the website, or be private.");
        }
        response.EnsureSuccessStatusCode();
        Uri? next = null;
        if (response.Headers.TryGetValues("Link", out var links))
        {
            foreach (var link in links.SelectMany(l => l.Split(',')))
            {
                var parts = link.Split(';');
                if (parts.Length > 1 && parts.Skip(1).Any(p => p.Trim() == "rel=\"next\""))
                {
                    var target = parts[0].Trim().TrimStart('<').TrimEnd('>');
                    if (Uri.TryCreate(url, target, out var resolved) && resolved.Host == url.Host) next = resolved;
                }
            }
        }
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            var json = await JsonNode.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false)
                ?? throw Errors.NotTheApi(url);
            return (json, next);
        }
        catch (JsonException)
        {
            throw Errors.NotTheApi(url);
        }
    }
}

/// <summary>Kaggle Models: public models download without an account.</summary>
public sealed class KaggleSource(HttpClient http, Uri? baseUri = null) : IModelSource
{
    readonly Uri root = baseUri ?? new Uri("https://www.kaggle.com/api/v1/models/");

    public DownloadSource Kind => DownloadSource.Kaggle;

    sealed record Handle(string Owner, string Model, string Framework, string Variation, int? Version)
    {
        public string Instance => HuggingFaceSource.Escape($"{Owner}/{Model}/{Framework}/{Variation}");
    }

    static Handle Parse(string repository)
    {
        var parts = repository.Trim().Trim('/').Split('/');
        if (parts.Length is < 4 or > 5 || parts.Any(p => p.Length == 0 || p is "." or ".."))
        {
            throw new ArgumentException($"'{repository}' is not a Kaggle model (owner/model/framework/variation[/version])");
        }
        int? version = null;
        if (parts.Length == 5)
        {
            if (!int.TryParse(parts[4], out var v) || v < 1) throw new ArgumentException($"'{parts[4]}' is not a version number");
            version = v;
        }
        return new Handle(parts[0], parts[1], parts[2], parts[3], version);
    }

    async Task<string> VersionedAsync(Handle h, CancellationToken cancellationToken)
    {
        if (h.Version is int v) return $"{h.Instance}/{v}";
        var info = await HuggingFaceSource.GetJsonAsync(http, new Uri(root, $"{h.Instance}/get"), cancellationToken, form: HuggingFaceSource.KaggleForm).ConfigureAwait(false);
        var latest = HuggingFaceSource.Shape(root, () => info["versionNumber"]?.GetValue<int>()) ?? throw new DownloadException("Kaggle didn't say which version is current");
        return $"{h.Instance}/{latest}";
    }

    public async Task<string> PinAsync(string repository, CancellationToken cancellationToken)
    {
        var h = Parse(repository);
        if (h.Version is not null) return $"{h.Owner}/{h.Model}/{h.Framework}/{h.Variation}/{h.Version}";
        var versioned = await VersionedAsync(h, cancellationToken).ConfigureAwait(false);
        return $"{h.Owner}/{h.Model}/{h.Framework}/{h.Variation}/{versioned[(versioned.LastIndexOf('/') + 1)..]}";
    }

    public async Task<IReadOnlyList<RemoteFile>> ListAsync(string repository, CancellationToken cancellationToken)
    {
        var versioned = await VersionedAsync(Parse(repository), cancellationToken).ConfigureAwait(false);
        var files = new List<RemoteFile>();
        string? token = null;
        do
        {
            var url = new Uri(root, $"{versioned}/files" + (token is null ? "" : $"?page_token={Uri.EscapeDataString(token)}"));
            var page = await HuggingFaceSource.GetJsonAsync(http, url, cancellationToken, form: HuggingFaceSource.KaggleForm).ConfigureAwait(false);
            files.AddRange(HuggingFaceSource.Shape(url, () => (page["files"]?.AsArray().OfType<JsonObject>() ?? [])
                .Select(f => new RemoteFile(f["name"]!.GetValue<string>(), f["size"]?.GetValue<long>() ?? 0)).ToList()));
            token = HuggingFaceSource.Shape(url, () => page["nextPageToken"]?.GetValue<string>());
        }
        while (!string.IsNullOrEmpty(token));
        return files;
    }

    public async Task<Uri> FileUrlAsync(string repository, string file, CancellationToken cancellationToken)
    {
        var versioned = await VersionedAsync(Parse(repository), cancellationToken).ConfigureAwait(false);
        return new Uri(root, $"{versioned}/download/{HuggingFaceSource.Escape(file)}");
    }

    public string LocalFolder(string repository)
    {
        var h = Parse(repository);
        return $"{h.Owner}/{h.Model}-{h.Variation}";
    }

    public Task<bool> IsReachableAsync(CancellationToken cancellationToken) =>
        Reachability.CheckAsync(http, new Uri(root, "romanromenskyi/gemma-4-e2b-it-ipsupport/get"), cancellationToken);

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(string query, CancellationToken cancellationToken)
    {
        query = query.Trim().Trim('/');
        if (query.Length == 0) return [];
        // "owner/words" looks in one account; a bare word is searched everywhere (an owner's name included).
        var slash = query.IndexOf('/');
        var (owner, words) = slash < 0 ? ((string?)null, query) : (query[..slash], query[(slash + 1)..].Split('/')[0]);
        var query0 = $"list?search={Uri.EscapeDataString(words)}&sortBy=downloadCount&pageSize=50"
            + (owner is null ? "" : $"&owner={Uri.EscapeDataString(owner)}");
        return await FindAsync(query0, owner, 30, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SearchHit>> OursAsync(CancellationToken cancellationToken) =>
        // Kaggle doesn't say what a model is for: of our own we know by the name.
        (await FindAsync($"list?owner={Publisher.Kaggle}&sortBy=publishTime&pageSize=50", Publisher.Kaggle, 200, cancellationToken).ConfigureAwait(false))
            .Where(h => ChatModels.IsOurChat(h.Repository))
            // Its publishTime order is oldest first: turned around by model, each one's variations as they are.
            .GroupBy(h => string.Join('/', h.Repository.Split('/').Take(2))).Reverse().SelectMany(g => g).ToList();

    public async Task<string?> ArchitectureAsync(string repository, string file, CancellationToken cancellationToken) =>
        await GgufHeader.ArchitectureAsync(http, await FileUrlAsync(repository, file, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

    async Task<IReadOnlyList<SearchHit>> FindAsync(string query0, string? owner, int most, CancellationToken cancellationToken)
    {
        var hits = new List<SearchHit>();
        string? token = null;
        // Most models aren't GGUF: a few pages, so a match past the first 50 is still found.
        for (var page = 0; page < 4 && hits.Count < most; page++)
        {
            var url = new Uri(root, query0 + (token is null ? "" : $"&pageToken={Uri.EscapeDataString(token)}"));
            List<SearchHit> found;
            try
            {
                var json = await HuggingFaceSource.GetJsonAsync(http, url, cancellationToken, form: HuggingFaceSource.KaggleForm).ConfigureAwait(false);
                // One hit per GGUF variation: that's what a listing takes. "owner/…" keeps to that owner: Kaggle
                // ignores an owner it doesn't know and answers everyone's.
                found = HuggingFaceSource.Shape(url, () => (json["models"]?.AsArray().OfType<JsonObject>() ?? [])
                    .Where(m => owner is null || m["ref"]!.GetValue<string>().StartsWith(owner + "/", StringComparison.OrdinalIgnoreCase))
                    .SelectMany(m => (m["instances"]?.AsArray().OfType<JsonObject>() ?? [])
                        .Where(i => string.Equals(i["framework"]?.GetValue<string>(), "gguf", StringComparison.OrdinalIgnoreCase))
                        .Select(i => new SearchHit(
                            $"{m["ref"]!.GetValue<string>()}/gguf/{i["slug"]!.GetValue<string>()}",
                            $"{m["title"]?.GetValue<string>() ?? m["ref"]!.GetValue<string>()} · {i["slug"]!.GetValue<string>()}",
                            null,
                            i["totalUncompressedBytes"]?.GetValue<long>())))
                    .ToList());
                token = HuggingFaceSource.Shape(url, () => json["nextPageToken"]?.GetValue<string>());
            }
            catch (Exception e) when (page > 0 && hits.Count > 0 && e is DownloadException or HttpRequestException)
            {
                // A later page failing doesn't take away what the earlier ones found; with none found yet,
                // "nothing" wouldn't be the answer, so the failure is shown.
                break;
            }
            hits.AddRange(found);
            if (string.IsNullOrEmpty(token)) break;
        }
        return hits;
    }
}

static class Reachability
{
    /// <summary>
    /// Reachable: the source's API answered, whatever the status, in JSON.
    /// A firewall's page (HTML), a proxy sign-in (407) or silence is not.
    /// </summary>
    public static async Task<bool> CheckAsync(HttpClient http, Uri url, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            return response.StatusCode != HttpStatusCode.ProxyAuthenticationRequired
                && response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            return false;
        }
    }
}

public sealed class DownloadException(string message) : Exception(message);

static class Errors
{
    public static void ThrowIfProxyAuth(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
        {
            throw new DownloadException("The network's proxy asks for a sign-in LLMTray can't give (only Windows sign-in is passed on). Ask IT to allow the model hosts, or use the other source.");
        }
    }

    /// <summary>Anything but JSON from an API is a firewall or proxy page.</summary>
    public static DownloadException NotTheApi(Uri url) =>
        new($"{url.Host} answered with something other than its API (a firewall or proxy page?). Try the other source.");
}
