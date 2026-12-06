using LLMTray.Core.Models;

namespace LLMTray.Core.Tests;

public sealed class ModelCatalogTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("llmtray-models-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    string Touch(string relative, int bytes = 10)
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        return path;
    }

    [Fact]
    public void ListsGgufFilesByName()
    {
        Touch("publisher/SmolLM2-GGUF/SmolLM2-Q4_0.gguf");
        Touch("publisher/gemma-GGUF/gemma-Q4_K_M.gguf");
        Touch("notes.txt");
        var catalog = ModelCatalog.Scan(root);
        Assert.Equal(["gemma-Q4_K_M", "SmolLM2-Q4_0"], catalog.Models.Select(m => m.Name));
        Assert.Equal("publisher/SmolLM2-GGUF/SmolLM2-Q4_0.gguf", catalog.Models[1].RelativePath);
        Assert.Equal("publisher/SmolLM2-GGUF", catalog.Models[1].Folder);
    }

    [Fact]
    public void ProjectorIsAttachedNotListed()
    {
        Touch("org/vl-GGUF/vl-Q4_K_M.gguf");
        var mmproj = Touch("org/vl-GGUF/mmproj-vl-f16.gguf");
        var model = Assert.Single(ModelCatalog.Scan(root).Models);
        Assert.Equal(mmproj, model.ProjectorPath);
    }

    [Fact]
    public void DrafterIsAttachedNotListed()
    {
        // adr/0029: our repositories name the MTP drafter mtp-<model>-<quant>.gguf, beside the model.
        Touch("org/q4-GGUF/Qwen4-35B-A3B-small.gguf");
        Touch("org/q4-GGUF/mmproj-Qwen4-35B-A3B-Q8_0.gguf");
        var mtp = Touch("org/q4-GGUF/mtp-Qwen4-35B-A3B-Q8_0.gguf");
        var model = Assert.Single(ModelCatalog.Scan(root).Models);
        Assert.Equal("Qwen4-35B-A3B-small", model.Name);
        Assert.Equal(mtp, model.DraftPath);
        Assert.EndsWith("mmproj-Qwen4-35B-A3B-Q8_0.gguf", model.ProjectorPath);
    }

    [Fact]
    public void ADrafterIsItsOwnModelsOnly()
    {
        // One folder, two models and alpha's drafter: beta doesn't take it. Two quants of one model share theirs.
        Touch("org/mix/alpha-Q4_K_M.gguf");
        Touch("org/mix/beta-Q4_K_M.gguf");
        var alpha = Touch("org/mix/mtp-alpha-Q8_0.gguf");
        Touch("org/q4/Qwen4-35B-A3B-jang.gguf");
        Touch("org/q4/Qwen4-35B-A3B-small.gguf");
        var qwen = Touch("org/q4/mtp-Qwen4-35B-A3B-Q8_0.gguf");
        var catalog = ModelCatalog.Scan(root);
        Assert.Equal(alpha, catalog.Models.Single(m => m.Name == "alpha-Q4_K_M").DraftPath);
        Assert.Null(catalog.Models.Single(m => m.Name == "beta-Q4_K_M").DraftPath);
        Assert.All(catalog.Models.Where(m => m.Folder == "org/q4"), m => Assert.Equal(qwen, m.DraftPath));
        // Deleting one quant keeps the drafter the other still uses; deleting alpha takes alpha's.
        Assert.DoesNotContain(qwen, catalog.FilesOf(catalog.Models.Single(m => m.Name == "Qwen4-35B-A3B-jang")));
        Assert.Contains(alpha, catalog.FilesOf(catalog.Models.Single(m => m.Name == "alpha-Q4_K_M")));
    }

    [Fact]
    public void SplitModelIsOneEntryWithAllShards()
    {
        Touch("org/big-GGUF/big-Q4_K_M-00001-of-00002.gguf", 100);
        Touch("org/big-GGUF/big-Q4_K_M-00002-of-00002.gguf", 50);
        var model = Assert.Single(ModelCatalog.Scan(root).Models);
        Assert.Equal("big-Q4_K_M", model.Name);
        Assert.Equal(150, model.SizeBytes);
        Assert.EndsWith("-00001-of-00002.gguf", model.FullPath);
    }

    [Fact]
    public void SameFileNameInTwoFoldersIsNamedByPath()
    {
        Touch("a/repo/model.gguf");
        Touch("b/repo/model.gguf");
        Assert.Equal(["a/repo/model", "b/repo/model"], ModelCatalog.Scan(root).Models.Select(m => m.Name));
    }

    [Fact]
    public void ResolvesByNamePathAndSingleModelFolder()
    {
        Touch("org/one-GGUF/one-Q4.gguf");
        Touch("org/two-GGUF/two-Q4.gguf");
        Touch("org/two-GGUF/two-Q8.gguf");
        var catalog = ModelCatalog.Scan(root);
        Assert.Equal("one-Q4", catalog.Resolve("one-Q4")?.Name);
        Assert.Equal("one-Q4", catalog.Resolve("ONE-q4")?.Name);
        Assert.Equal("two-Q8", catalog.Resolve("org/two-GGUF/two-Q8.gguf")?.Name);
        Assert.Equal("two-Q8", catalog.Resolve(@"org\two-GGUF\two-Q8")?.Name);
        Assert.Equal("one-Q4", catalog.Resolve("org/one-GGUF")?.Name);
        Assert.Equal("one-Q4", catalog.Resolve("one-GGUF")?.Name);
        // Two models in the folder: the folder alone is ambiguous.
        Assert.Null(catalog.Resolve("two-GGUF"));
        Assert.Null(catalog.Resolve("gpt-4o"));
        Assert.Null(catalog.Resolve(""));
    }

    [Fact]
    public void DeletingTakesAllShardsAndAProjectorNoOneElseUses()
    {
        var a = Touch("org/big-GGUF/big-00001-of-00002.gguf");
        var b = Touch("org/big-GGUF/big-00002-of-00002.gguf");
        var p = Touch("org/big-GGUF/mmproj-big.gguf");
        var catalog = ModelCatalog.Scan(root);
        Assert.Equal([a, b, p], catalog.FilesOf(catalog.Models.Single()));
    }

    [Fact]
    public void ASharedProjectorStays()
    {
        var q4 = Touch("org/vl-GGUF/vl-Q4.gguf");
        Touch("org/vl-GGUF/vl-Q8.gguf");
        Touch("org/vl-GGUF/mmproj-vl.gguf");
        var catalog = ModelCatalog.Scan(root);
        Assert.Equal([q4], catalog.FilesOf(catalog.Models.Single(m => m.Name == "vl-Q4")));
    }

    [Fact]
    public void MissingFolderIsEmpty()
    {
        Assert.Empty(ModelCatalog.Scan(Path.Combine(root, "nope")).Models);
    }

    [Fact]
    public void ARescanThatFindsTheSameIsNoChange()
    {
        var folder = root;
        var library = new ModelLibrary(() => folder);
        var changes = 0;
        library.Changed += _ => changes++;

        // Nothing there, as before the first look: no change.
        library.Rescan();
        Assert.Equal(0, changes);

        var model = Touch("org/a-GGUF/a-Q4.gguf");
        var first = library.Rescan();
        Assert.Equal(1, changes);
        // The same again (the tray menu, the command line): the catalog stays the one it was.
        Assert.Same(first, library.Rescan());
        Assert.Same(first, library.Current);
        Assert.Equal(1, changes);

        // Another size, a projector beside it, another model, another folder: each is a change.
        File.WriteAllBytes(model, new byte[20]);
        library.Rescan();
        Assert.Equal(2, changes);
        Touch("org/a-GGUF/mmproj-a.gguf");
        library.Rescan();
        Assert.Equal(3, changes);
        Touch("org/b-GGUF/b-Q4.gguf");
        library.Rescan();
        Assert.Equal(4, changes);
        folder = Path.Combine(root, "elsewhere");
        Assert.Empty(library.Rescan().Models);
        Assert.Equal(5, changes);
    }
}
