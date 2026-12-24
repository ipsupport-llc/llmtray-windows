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
}
