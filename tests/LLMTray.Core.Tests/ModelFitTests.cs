using LLMTray.Core.Downloads;
using LLMTray.Core.Models;
using LLMTray.Core.Runtime;
using LLMTray.Core.Setup;
using Xunit;

namespace LLMTray.Core.Tests;

public class ModelFitTests
{
    const long GB = 1L << 30;

    static GpuDevice Card(string id, string name, long gb) => new(id, name, gb * 1024, gb * 1024);

    [Fact]
    public void MarkedByRamAndTheCardsTogether()
    {
        var ram = PcMemory.Of(16 * GB, null, DeviceChoice.Automatic);
        Assert.Equal(ModelFitLevel.Fits, ModelFit.Of(7 * GB, ram));
        Assert.Equal(ModelFitLevel.Tight, ModelFit.Of(10 * GB, ram));
        Assert.Equal(ModelFitLevel.Unlikely, ModelFit.Of(12 * GB, ram));
        // A card adds its own memory: llama.cpp puts the rest in the RAM.
        var card = PcMemory.Of(16 * GB, [Card("Vulkan0", "NVIDIA GeForce RTX 4070", 12)], DeviceChoice.Automatic);
        Assert.Equal(ModelFitLevel.Fits, ModelFit.Of(12 * GB, card));
        Assert.Equal(ModelFitLevel.Unlikely, ModelFit.Of(30 * GB, card));
    }

    [Fact]
    public void ABuiltInCardAddsNothingAndCpuOnlyIgnoresCards()
    {
        var both = new[] { Card("Vulkan0", "Intel(R) UHD Graphics 770", 16), Card("Vulkan1", "NVIDIA GeForce RTX 4070", 12) };
        Assert.Equal(12 * GB, PcMemory.Of(32 * GB, both, DeviceChoice.Automatic).Cards);
        Assert.Equal(0, PcMemory.Of(32 * GB, both, DeviceChoice.Cpu).Cards);
        // Nor does what the wizard goes by, when models run on the CPU only.
        Assert.Equal(ModelFitLevel.Unlikely, ModelFit.Of(12 * GB, PcMemory.Of(8 * GB, both, DeviceChoice.Cpu), minMemoryGB: 16));
        Assert.Equal(0, PcMemory.Of(32 * GB, both, DeviceChoice.Card(both[0], both)).Cards);
        Assert.Equal(16 * GB, PcMemory.Of(32 * GB, both, DeviceChoice.Automatic).LargestCard);
    }

    [Fact]
    public void WhatTheWizardOffersIsNeverMarkedTooBig()
    {
        foreach (var source in new[] { DownloadSource.HuggingFace, DownloadSource.Kaggle })
        {
            foreach (var gb in new[] { 4, 6, 8, 12, 16, 24, 32, 40, 64 })
            {
                foreach (var pc in new[]
                {
                    PcMemory.Of(gb * GB, null, DeviceChoice.Automatic),
                    PcMemory.Of(8 * GB, [Card("Vulkan0", "NVIDIA GeForce RTX 4090", gb)], DeviceChoice.Automatic),
                })
                {
                    foreach (var pick in SetupWizard.Picks(FeaturedModels.All, Math.Max(pc.System, pc.LargestCard), source))
                    {
                        Assert.True(ModelFit.Of(pick.Model.TotalSize, pc, pick.Model.MinMemoryGB) != ModelFitLevel.Unlikely, $"{pick.Model.Title} on {gb} GB");
                    }
                }
            }
        }
    }

    [Fact]
    public void ABuiltInCardsMemoryIsTheRamItUses()
    {
        var used = new MemoryInUse(3 * GB, 1 * GB, 4 * GB);
        Assert.Equal(1 * GB, used.Graphics("NVIDIA GeForce RTX 4070"));
        Assert.Equal(5 * GB, used.Graphics("Intel(R) UHD Graphics 770"));
    }

    [Fact]
    public void ExpertsOnDiskIsAskedOfTheCardsOnly()
    {
        var model = new ModelEntry("moe", "moe.gguf", "/m/moe.gguf", null, 20 * GB);
        var gpu = new LlamaBackend("vulkan", "s");
        var on = new ServerOptions(ExpertsOnDisk: true);
        var card = new[] { Card("Vulkan0", "NVIDIA GeForce RTX 4070", 12) };
        var builtIn = new[] { Card("Vulkan0", "Intel(R) UHD Graphics 770", 16) };
        Assert.Empty(LlamaServerLaunch.DiskArguments(new ServerOptions(), model, new LoadAttempt(gpu, card, card)));
        Assert.Empty(LlamaServerLaunch.DiskArguments(on, model, new LoadAttempt(new LlamaBackend("cpu", "s"), [], [])));
        Assert.Equal(["--moe-cache-fit"], LlamaServerLaunch.DiskArguments(on, model, new LoadAttempt(gpu, card, card)));
        // A built-in card: mapped only when it's bigger than the card may use.
        Assert.Equal(["--moe-cache-fit", "--load-mode", "mmap"], LlamaServerLaunch.DiskArguments(on, model, new LoadAttempt(gpu, builtIn, builtIn)));
        Assert.Equal(["--moe-cache-fit"], LlamaServerLaunch.DiskArguments(on, model with { SizeBytes = 8 * GB }, new LoadAttempt(gpu, builtIn, builtIn)));
        // The user's own flags come after ours, so they win.
        var args = LlamaServerLaunch.Build("s", model, 1, "k", null, on with { ExtraArguments = "--load-mode none" }, ["Vulkan0"], ["--moe-cache-fit"]).Arguments.ToList();
        Assert.True(args.IndexOf("--moe-cache-fit") > 0 && args.IndexOf("--moe-cache-fit") < args.IndexOf("--load-mode"));
    }

    [Fact]
    public void AMixtureOfExpertsIsToldByItsHeader()
    {
        var path = Path.GetTempFileName();
        try
        {
            void Write(uint? experts)
            {
                using var w = new BinaryWriter(File.Create(path));
                void Key(string key, uint type)
                {
                    w.Write((ulong)key.Length);
                    w.Write(System.Text.Encoding.UTF8.GetBytes(key));
                    w.Write(type);
                }
                w.Write(0x46554747u);
                w.Write(3u);
                w.Write(0UL);
                w.Write(experts is null ? 1UL : 2UL);
                Key("qwen4exp.block_count", 4);
                w.Write(40u);
                if (experts is not { } n) return;
                Key("qwen4exp.expert_count", 4);
                w.Write(n);
            }
            Write(128);
            Assert.True(Licenses.GgufMetadata.HasExperts(path));
            Write(0);
            Assert.False(Licenses.GgufMetadata.HasExperts(path));
            Write(null);
            Assert.False(Licenses.GgufMetadata.HasExperts(path));
        }
        finally
        {
            File.Delete(path);
        }
        Assert.False(Licenses.GgufMetadata.HasExperts(path));
    }
}
