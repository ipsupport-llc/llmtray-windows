using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using LLMTray.Core.Downloads;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LLMTray.Core.Tests;

/// <summary>The downloader and both sources against an in-process stand-in for Hugging Face and Kaggle.</summary>
public sealed class DownloadTests : IAsyncDisposable
{
    static readonly byte[] Payload = RandomNumberGenerator.GetBytes(300_000);
    static readonly string PayloadSha = Convert.ToHexStringLower(SHA256.HashData(Payload));

    readonly string root = Directory.CreateTempSubdirectory("llmtray-dl-").FullName;
    readonly WebApplication app;
    readonly HttpClient http = new();
    int missingAsked;
    readonly Uri baseUri;
    bool honourRanges = true;
    int requests;

    public DownloadTests()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        app = builder.Build();
        app.Run(async context =>
        {
            Interlocked.Increment(ref requests);
            var path = context.Request.Path.Value!;
            switch (path)
            {
                case "/hf/api/models/pub/repo/tree/main":
                    context.Response.ContentType = "application/json";
                    if (!context.Request.Query.ContainsKey("cursor"))
                    {
                        // Page one links to page two, as the real API does.
                        context.Response.Headers["Link"] = $"<{context.Request.Path}?recursive=1&cursor=2>; rel=\"next\"";
                        await context.Response.WriteAsync(new JsonArray(
                            new JsonObject { ["type"] = "file", ["path"] = "m-Q4.gguf", ["size"] = Payload.Length, ["lfs"] = new JsonObject { ["oid"] = PayloadSha } },
                            new JsonObject { ["type"] = "directory", ["path"] = "docs" }).ToJsonString());
                        return;
                    }
                    await context.Response.WriteAsync(new JsonArray(
                        new JsonObject { ["type"] = "file", ["path"] = "README.md", ["size"] = 10 }).ToJsonString());
                    return;
                case "/hf/api/models/pub/repo/revision/main":
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(new JsonObject { ["sha"] = new string('a', 40) }.ToJsonString());
                    return;
                case "/hf/api/models":
                    // The search, as Hugging Face answers it; only GGUF repositories are asked for.
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(context.Request.Query["filter"] == "gguf" && context.Request.Query["search"] == "own/qw"
                        ? """[{"id":"own/Qwen-GGUF","downloads":1234},{"id":"own/qwen-small-GGUF"}]""" : "[]");
                    return;
                case "/kaggle/own/gated/gguf/v/get":
                    // A gated model: Kaggle's own JSON refusal.
                    context.Response.StatusCode = 403;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync("""{"message":"Permission denied"}""");
                    return;
                case "/kaggle/list" when context.Request.Query["owner"] == "ghost":
                    // An owner Kaggle doesn't know: it answers everyone's.
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync("""{"models":[{"ref":"big/mod","title":"Big","instances":[{"framework":"gguf","slug":"q4"}]}]}""");
                    return;
                case "/kaggle/list":
                    // Page one has no GGUF; page two does, as a broad query can answer.
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(context.Request.Query["owner"] != "own" || context.Request.Query["search"] != "mod"
                        ? """{"models":[]}"""
                        : context.Request.Query["pageToken"] == "p2"
                            ? """{"models":[{"ref":"own/mod","title":"Mod","instances":[{"framework":"gguf","slug":"var","totalUncompressedBytes":42},{"framework":"other","slug":"mlx"}]}]}"""
                            : """{"models":[{"ref":"own/other","title":"Other","instances":[{"framework":"other","slug":"mlx"}]}],"nextPageToken":"p2"}""");
                    return;
                case "/hf/api/models/owner/missing/revision/main":
                    // What Hugging Face answers for a repository that isn't there.
                    Interlocked.Increment(ref missingAsked);
                    context.Response.StatusCode = 401;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync("""{"error":"Invalid username or password."}""");
                    return;
                case "/hf/api/models/blocked/repo/tree/main":
                    context.Response.ContentType = "text/html";
                    await context.Response.WriteAsync("<html>Access denied by your organization</html>");
                    return;
                case "/blob/wrong-range.gguf":
                    context.Response.StatusCode = 206;
                    context.Response.Headers.ContentRange = $"bytes 0-{Payload.Length - 1}/{Payload.Length}";
                    await context.Response.Body.WriteAsync(Payload);
                    return;
                case "/blob/zipped.gguf":
                    context.Response.ContentType = "application/zip";
                    using (var zipped = new MemoryStream())
                    {
                        using (var zip = new System.IO.Compression.ZipArchive(zipped, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
                        {
                            await using var entry = zip.CreateEntry("m-Q4.gguf").Open();
                            await entry.WriteAsync(Payload);
                        }
                        await context.Response.Body.WriteAsync(zipped.ToArray());
                    }
                    return;
                case "/kaggle/own/mod/gguf/var/get":
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync("""{"versionNumber":3}""");
                    return;
                case "/kaggle/own/mod/gguf/var/3/files":
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(context.Request.Query.ContainsKey("page_token")
                        ? """{"files":[{"name":"mmproj-f16.gguf","size":5}],"nextPageToken":""}"""
                        : """{"files":[{"name":"m-Q4.gguf","size":300000}],"nextPageToken":"p2"}""");
                    return;
                case "/kaggle/own/mod/gguf/var/3/download/m-Q4.gguf":
                    // Kaggle answers with a redirect to signed storage.
                    context.Response.Redirect("/blob/m-Q4.gguf");
                    return;
                case "/blob/m-Q4.gguf":
                    await ServeAsync(context, Payload);
                    return;
                case "/blob/hang.gguf":
                    // Never answers: a download that runs until it's cancelled.
                    try
                    {
                        await Task.Delay(Timeout.Infinite, context.RequestAborted);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    return;
                default:
                    context.Response.StatusCode = 404;
                    return;
            }
        });
        app.StartAsync().GetAwaiter().GetResult();
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        baseUri = new Uri(addresses.First() + "/");
    }

    async Task ServeAsync(HttpContext context, byte[] data)
    {
        var range = context.Request.Headers.Range.ToString();
        if (honourRanges && range.StartsWith("bytes=", StringComparison.Ordinal))
        {
            var from = long.Parse(range["bytes=".Length..].TrimEnd('-'));
            if (from >= data.Length)
            {
                context.Response.StatusCode = 416;
                return;
            }
            context.Response.StatusCode = 206;
            context.Response.ContentLength = data.Length - from;
            context.Response.Headers.ContentRange = $"bytes {from}-{data.Length - 1}/{data.Length}";
            await context.Response.Body.WriteAsync(data.AsMemory((int)from));
            return;
        }
        context.Response.ContentLength = data.Length;
        await context.Response.Body.WriteAsync(data);
    }

    public async ValueTask DisposeAsync()
    {
        http.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
        Directory.Delete(root, recursive: true);
    }

    DownloadItem Item(string? sha = null, long? size = null) =>
        new(new Uri(baseUri, "blob/m-Q4.gguf"), Path.Combine(root, "pub", "repo", "m-Q4.gguf"), size ?? Payload.Length, sha ?? PayloadSha);

    [Fact]
    public async Task DownloadsAndChecks()
    {
        var item = Item();
        await new ModelDownloader(http).DownloadAsync(item, null, CancellationToken.None);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(item.Destination));
        Assert.False(File.Exists(item.Destination + ".part"));
    }

    [Fact]
    public async Task ResumesFromThePartialFile()
    {
        var item = Item();
        Directory.CreateDirectory(Path.GetDirectoryName(item.Destination)!);
        await File.WriteAllBytesAsync(item.Destination + ".part", Payload[..100_000]);
        var reports = new List<DownloadProgress>();
        await new ModelDownloader(http).DownloadAsync(item, new Recorder(reports), CancellationToken.None);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(item.Destination));
        // What was on disk is received but not read from the network: a speed counts only the rest.
        Assert.Equal(Payload.Length, reports[^1].Received);
        Assert.Equal(Payload.Length - 100_000, reports[^1].Fresh);
    }

    sealed class Recorder(List<DownloadProgress> into) : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value) => into.Add(value);
    }

    [Fact]
    public async Task StartsOverWhenTheServerIgnoresTheRange()
    {
        honourRanges = false;
        var item = Item();
        Directory.CreateDirectory(Path.GetDirectoryName(item.Destination)!);
        await File.WriteAllBytesAsync(item.Destination + ".part", Payload[..100_000]);
        await new ModelDownloader(http).DownloadAsync(item, null, CancellationToken.None);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(item.Destination));
    }

    [Fact]
    public async Task ADamagedFileIsRemoved()
    {
        var item = Item(sha: new string('0', 64));
        var e = await Assert.ThrowsAsync<DownloadException>(() => new ModelDownloader(http).DownloadAsync(item, null, CancellationToken.None));
        Assert.Contains("damaged", e.Message);
        Assert.False(File.Exists(item.Destination));
        Assert.False(File.Exists(item.Destination + ".part"));
    }

    [Fact]
    public async Task AWrongSizeIsRefusedBeforeDownloading()
    {
        var item = Item(size: 123);
        await Assert.ThrowsAsync<DownloadException>(() => new ModelDownloader(http).DownloadAsync(item, null, CancellationToken.None));
        Assert.False(File.Exists(item.Destination));
    }

    [Fact]
    public async Task AFileAlreadyThereIsKept()
    {
        var item = Item();
        Directory.CreateDirectory(Path.GetDirectoryName(item.Destination)!);
        await File.WriteAllBytesAsync(item.Destination, Payload);
        var before = requests;
        await new ModelDownloader(http).DownloadAsync(item, null, CancellationToken.None);
        Assert.Equal(before, requests);
    }

    [Fact]
    public async Task HuggingFaceListsFilesWithHashes()
    {
        var hf = new HuggingFaceSource(http, new Uri(baseUri, "hf/"));
        var files = await hf.ListAsync("pub/repo", CancellationToken.None);
        Assert.Equal(["m-Q4.gguf", "README.md"], files.Select(f => f.Name));
        Assert.Equal(PayloadSha, files[0].Sha256);
        Assert.Equal(new Uri(baseUri, "hf/pub/repo/resolve/abc123/m-Q4.gguf"), await hf.FileUrlAsync("pub/repo@abc123", "m-Q4.gguf", CancellationToken.None));
        Assert.Equal("pub/repo", hf.LocalFolder("pub/repo@abc123"));
        Assert.Equal($"pub/repo@{new string('a', 40)}", await hf.PinAsync("pub/repo", CancellationToken.None));
        Assert.Throws<ArgumentException>(() => hf.LocalFolder("../x"));
        Assert.Throws<ArgumentException>(() => hf.LocalFolder("just-a-name"));
    }

    [Fact]
    public async Task KaggleFindsTheLatestVersionPagesAndRedirects()
    {
        var kaggle = new KaggleSource(http, new Uri(baseUri, "kaggle/"));
        var files = await kaggle.ListAsync("own/mod/gguf/var", CancellationToken.None);
        Assert.Equal(["m-Q4.gguf", "mmproj-f16.gguf"], files.Select(f => f.Name));
        Assert.Equal("own/mod-var", kaggle.LocalFolder("own/mod/gguf/var/3"));
        Assert.Equal("own/mod/gguf/var/3", await kaggle.PinAsync("own/mod/gguf/var", CancellationToken.None));

        var url = await kaggle.FileUrlAsync("own/mod/gguf/var", "m-Q4.gguf", CancellationToken.None);
        var item = Item() with { Url = url };
        await new ModelDownloader(http).DownloadAsync(item, null, CancellationToken.None);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(item.Destination));
        Assert.Throws<ArgumentException>(() => kaggle.LocalFolder("own/mod"));
    }

    [Fact]
    public async Task SearchesFindGgufRepositoriesAListingTakes()
    {
        var hf = new HuggingFaceSource(http, new Uri(baseUri, "hf/"));
        var hits = await hf.SearchAsync(" own/qw ", CancellationToken.None);
        Assert.Equal(["own/Qwen-GGUF", "own/qwen-small-GGUF"], hits.Select(h => h.Repository));
        Assert.Equal(1234, hits[0].Downloads);
        Assert.Null(hits[1].Downloads);
        Assert.Empty(await hf.SearchAsync("  ", CancellationToken.None));

        var kaggle = new KaggleSource(http, new Uri(baseUri, "kaggle/"));
        // "owner/words" keeps to that owner even when Kaggle answers everyone's.
        Assert.Empty(await kaggle.SearchAsync("ghost/mod", CancellationToken.None));
        var found = await kaggle.SearchAsync("own/mod", CancellationToken.None);
        // Only the GGUF variation (from the second page), as the handle a listing takes.
        var hit = Assert.Single(found);
        Assert.Equal("own/mod/gguf/var", hit.Repository);
        Assert.Equal("Mod · var", hit.Title);
        Assert.Equal(42, hit.Size);
        Assert.Equal(["m-Q4.gguf", "mmproj-f16.gguf"], (await kaggle.ListAsync(await kaggle.PinAsync(hit.Repository, CancellationToken.None), CancellationToken.None)).Select(f => f.Name));
    }

    [Fact]
    public async Task AMissingRepositoryIsSaidToBeNotFound()
    {
        var hf = new HuggingFaceSource(http, new Uri(baseUri, "hf/"));
        var e = await Assert.ThrowsAsync<DownloadException>(() => hf.PinAsync("owner/missing", CancellationToken.None));
        Assert.StartsWith("Not found.", e.Message);
        // The 401 route answered it, not the fixture's default 404.
        Assert.Equal(1, missingAsked);

        // Kaggle's 403 is a refusal (a gated model), not a missing one; its missing ones name Kaggle's form.
        var kaggle = new KaggleSource(http, new Uri(baseUri, "kaggle/"));
        var gated = await Assert.ThrowsAsync<DownloadException>(() => kaggle.PinAsync("own/gated/gguf/v", CancellationToken.None));
        Assert.Contains("refused", gated.Message);
        var missing = await Assert.ThrowsAsync<DownloadException>(() => kaggle.PinAsync("own/none/gguf/v", CancellationToken.None));
        Assert.Contains("owner/model/gguf/variation", missing.Message);
    }

    [Fact]
    public async Task AFirewallPageIsReportedNotThrownAsJson()
    {
        var hf = new HuggingFaceSource(http, new Uri(baseUri, "hf/"));
        var e = await Assert.ThrowsAsync<DownloadException>(() => hf.ListAsync("blocked/repo", CancellationToken.None));
        Assert.Contains("firewall", e.Message);
    }

    [Fact]
    public async Task AResumeAtTheWrongPlaceStartsOver()
    {
        var item = Item() with { Url = new Uri(baseUri, "blob/wrong-range.gguf") };
        Directory.CreateDirectory(Path.GetDirectoryName(item.Destination)!);
        await File.WriteAllBytesAsync(item.Destination + ".part", Payload[..100_000]);
        await Assert.ThrowsAsync<DownloadException>(() => new ModelDownloader(http).DownloadAsync(item, null, CancellationToken.None));
        Assert.False(File.Exists(item.Destination + ".part"));
    }

    [Fact]
    public async Task APartialFileFromAnotherVersionIsNotResumed()
    {
        var item = Item() with { Identity = "pub/repo@v2/m-Q4.gguf" };
        Directory.CreateDirectory(Path.GetDirectoryName(item.Destination)!);
        // Junk from "v1" that a blind resume would keep in front of v2's tail.
        await File.WriteAllBytesAsync(item.Destination + ".part", new byte[100_000]);
        await File.WriteAllTextAsync(item.Destination + ".part.source", "pub/repo@v1/m-Q4.gguf");
        await new ModelDownloader(http).DownloadAsync(item, null, CancellationToken.None);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(item.Destination));
        Assert.False(File.Exists(item.Destination + ".part.source"));
    }

    [Fact]
    public async Task AZippedFileIsUnpacked()
    {
        var item = Item() with { Url = new Uri(baseUri, "blob/zipped.gguf") };
        await new ModelDownloader(http).DownloadAsync(item, null, CancellationToken.None);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(item.Destination));
    }

    [Fact]
    public async Task TheQueueRunsJobsAndReports()
    {
        var queue = new DownloadQueue(new ModelDownloader(http));
        var done = new TaskCompletionSource<DownloadJob>();
        queue.Completed += j => done.TrySetResult(j);
        queue.Enqueue(new DownloadJob("m", [Item()]));
        var job = await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("m", job.Title);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (queue.State.IsActive && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.Equal("m", queue.State.LastDone);
        Assert.Null(queue.State.LastError);
    }

    [Fact]
    public async Task TheQueueCountsOnlyNetworkBytesAsTransferred()
    {
        var item = Item();
        Directory.CreateDirectory(Path.GetDirectoryName(item.Destination)!);
        await File.WriteAllBytesAsync(item.Destination + ".part", Payload[..100_000]);
        var queue = new DownloadQueue(new ModelDownloader(http));
        long most = 0, received = 0;
        queue.Changed += st => { if (st.IsActive) { most = Math.Max(most, st.Transferred); received = Math.Max(received, st.Received); } };
        var done = new TaskCompletionSource<DownloadJob>();
        queue.Completed += j => done.TrySetResult(j);
        queue.Enqueue(new DownloadJob("m", [item]));
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // The resumed file's first 100 000 bytes were on disk: received, not transferred.
        Assert.Equal(Payload.Length, received);
        Assert.Equal(Payload.Length - 100_000, most);
    }

    [Fact]
    public async Task AJobIsCancelledAloneWhereverItIs()
    {
        var queue = new DownloadQueue(new ModelDownloader(http));
        var ended = new List<(DownloadJob Job, string? Why)>();
        var done = new TaskCompletionSource<DownloadJob>();
        queue.Ended += (j, why) => { lock (ended) ended.Add((j, why)); };
        queue.Completed += j => done.TrySetResult(j);
        var hang = Item() with { Url = new Uri(baseUri, "blob/hang.gguf"), Destination = Path.Combine(root, "hang.gguf"), Size = null, Sha256 = null };
        var slow = new DownloadJob("slow", [hang]);
        var second = new DownloadJob("second", [Item() with { Destination = Path.Combine(root, "second.gguf") }]);
        var otherSecond = new DownloadJob("second", [Item() with { Destination = Path.Combine(root, "other.gguf") }]);
        queue.Enqueue(slow);
        queue.Enqueue(second);
        queue.Enqueue(otherSecond);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!ReferenceEquals(queue.State.Current, slow) && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.Same(slow, queue.State.Current);

        Assert.True(queue.IsQueued(second));
        Assert.True(queue.Cancel(second));
        Assert.False(queue.Cancel(second));
        Assert.False(queue.IsQueued(second));
        // Another job of the same title (someone else's) stays.
        Assert.True(queue.IsQueued(otherSecond));
        Assert.Equal(1, queue.State.Queued);
        lock (ended) Assert.Contains(ended, e => ReferenceEquals(e.Job, second) && e.Why is not null);

        // The running one.
        Assert.True(queue.Cancel(slow));
        var job = await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Same(otherSecond, job);
        Assert.False(File.Exists(Path.Combine(root, "second.gguf")));
    }

    [Fact]
    public async Task AFailedDownloadCanBeRetried()
    {
        var queue = new DownloadQueue(new ModelDownloader(http));
        var hang = Item() with { Url = new Uri(baseUri, "blob/hang.gguf"), Destination = Path.Combine(root, "retry.gguf"), Size = null, Sha256 = null };
        var job = new DownloadJob("again", [hang]);
        async Task Until(Func<DownloadState, bool> done)
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (!done(queue.State) && DateTime.UtcNow < deadline) await Task.Delay(10);
            Assert.True(done(queue.State));
        }

        Assert.False(queue.Retry());
        queue.Enqueue(job);
        await Until(s => ReferenceEquals(s.Current, job));
        queue.Cancel(job);
        await Until(s => !s.IsActive);
        // Cancelled (or failed): its error shows, and it can start again.
        Assert.Same(job, queue.State.LastFailed);
        Assert.NotNull(queue.State.LastError);

        Assert.True(queue.Retry());
        Assert.Null(queue.State.LastFailed);
        Assert.Null(queue.State.LastError);
        await Until(s => ReferenceEquals(s.Current, job));
        Assert.False(queue.Retry());

        queue.Cancel(job);
        await Until(s => !s.IsActive);
        // Closing the notice forgets it.
        queue.Dismiss();
        Assert.Null(queue.State.LastFailed);
        Assert.False(queue.Retry());
    }

    [Fact]
    public void FeaturedModelsArePinned()
    {
        Assert.NotEmpty(FeaturedModels.All);
        foreach (var m in FeaturedModels.All)
        {
            Assert.Matches("^[0-9a-f]{64}$", m.File.Sha256);
            Assert.True(m.File.Size > 0);
            Assert.True(m.IsOn(DownloadSource.HuggingFace) || m.IsOn(DownloadSource.Kaggle));
            Assert.Matches("^roman220220/", m.Folder);
            if (m.HuggingFace is { } hf) Assert.Matches("^[0-9a-f]{40}$", hf.Revision);
            if (m.Kaggle is { } k) Assert.Equal(5, k.Handle.Split('/').Length);
        }
        Assert.Contains(FeaturedModels.All, m => m.IsOn(DownloadSource.Kaggle));
    }

    [Fact]
    public void ADrafterIsFetchedOnlyWhenAskedForAndMissing()
    {
        // adr/0029: Qwen 4's MTP drafter, pinned like the model, named so the catalog attaches it.
        var qwen = Assert.Single(FeaturedModels.All, m => m.Draft is not null);
        Assert.Matches("^[0-9a-f]{64}$", qwen.Draft!.Sha256);
        Assert.True(LLMTray.Core.Models.ModelCatalog.IsDraft(qwen.Draft.Name));
        var model = new LLMTray.Core.Models.ModelEntry("q", $"{qwen.Folder}/{qwen.File.Name}", Path.Combine("C:", qwen.Folder, qwen.File.Name), null, qwen.File.Size);
        Assert.Same(qwen, FeaturedModels.Of(model));
        Assert.Same(qwen, FeaturedModels.DraftToFetch(true, model));
        Assert.Null(FeaturedModels.DraftToFetch(false, model));
        Assert.Null(FeaturedModels.DraftToFetch(true, model with { DraftPath = "mtp-x.gguf" }));
        Assert.True(FeaturedModel.IsDraftTitle(qwen.DraftTitle));
        Assert.False(FeaturedModel.IsDraftTitle(qwen.Title));
        // A model we don't feature: nothing to fetch.
        Assert.Null(FeaturedModels.DraftToFetch(true, model with { RelativePath = "other/x/x.gguf", FullPath = Path.Combine("C:", "other", "x", "x.gguf") }));
    }
}

public sealed class EmbedModelSourceTests
{
    [Fact]
    public void TheEmbedderComesFromTheChosenSource()
    {
        var hf = LLMTray.Core.Runtime.EmbedModel.UrlFrom(LLMTray.Core.Downloads.DownloadSource.HuggingFace);
        var kaggle = LLMTray.Core.Runtime.EmbedModel.UrlFrom(LLMTray.Core.Downloads.DownloadSource.Kaggle);
        Assert.Equal("huggingface.co", hf.Host);
        Assert.Equal("www.kaggle.com", kaggle.Host);
        // The same file under the same name, pinned to a version on both.
        Assert.EndsWith("/" + LLMTray.Core.Runtime.EmbedModel.FileName, hf.AbsolutePath);
        Assert.EndsWith("/1/download/" + LLMTray.Core.Runtime.EmbedModel.FileName, kaggle.AbsolutePath);
    }
}
