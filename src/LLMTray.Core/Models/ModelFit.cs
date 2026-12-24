using LLMTray.Core.Runtime;

namespace LLMTray.Core.Models;

/// <summary>The memory a model can use on this PC.</summary>
/// <param name="System">The PC's RAM, all of it, not what's free now.</param>
/// <param name="Cards">The own memory of the graphics cards models run on; 0 without one. A built-in card's is the RAM, so it isn't counted.</param>
/// <param name="LargestCard">The most any one card reports, a built-in one too: what the setup wizard goes by. 0 when models run on the CPU only.</param>
public sealed record PcMemory(long System, long Cards, long LargestCard)
{
    /// <param name="devices">The cards llama.cpp sees; null when they couldn't be listed.</param>
    /// <param name="runOn">Settings' "Run models on" (<see cref="DeviceChoice"/>).</param>
    public static PcMemory Of(long system, IReadOnlyList<GpuDevice>? devices, string runOn)
    {
        var all = runOn == DeviceChoice.Cpu ? [] : devices ?? [];
        var largest = all.Count == 0 ? 0 : all.Max(d => d.TotalMiB) << 20;
        var own = all.Where(d => !DevicePlan.IsIntegrated(d.Description)).ToList();
        // One chosen card; not connected now, the others take over (adr/0028).
        if (DeviceChoice.Find(runOn, all) is { } chosen) own = DevicePlan.IsIntegrated(chosen.Description) ? [] : [chosen];
        return new(system, own.Sum(d => d.TotalMiB) << 20, largest);
    }
}

/// <summary>
/// Whether a model is likely to fit this PC, by its size (Mac ModelFitLevel): said before
/// gigabytes are downloaded. An estimate: the context's memory isn't known beforehand.
/// </summary>
public enum ModelFitLevel { Fits, Tight, Unlikely }

public static class ModelFit
{
    /// <summary>
    /// The Mac's shares of the RAM (45 % and 70 %: Windows, other apps and the context need the rest),
    /// and most of a graphics card's own memory, which nothing much else needs. Together: llama.cpp
    /// puts what a card doesn't hold in the RAM.
    /// </summary>
    /// <param name="minMemoryGB">What we know a model of ours needs (0: nothing known): a PC that has it is never told it doesn't fit.</param>
    public static ModelFitLevel Of(long modelBytes, PcMemory pc, int minMemoryGB = 0)
    {
        var cards = pc.Cards * 0.85;
        if (modelBytes < pc.System * 0.45 + cards) return ModelFitLevel.Fits;
        if (modelBytes < pc.System * 0.70 + cards) return ModelFitLevel.Tight;
        var enough = minMemoryGB > 0 && Math.Max(pc.System, pc.LargestCard) / (double)(1L << 30) + 0.5 >= minMemoryGB;
        return enough ? ModelFitLevel.Tight : ModelFitLevel.Unlikely;
    }
}

/// <summary>What the running model's server takes now.</summary>
/// <param name="Ram">Its pages in the RAM, those of the model file it maps included.</param>
/// <param name="Card">The graphics cards' own memory.</param>
/// <param name="Shared">RAM the graphics cards use: a built-in one's memory.</param>
public sealed record MemoryInUse(long Ram, long Card, long Shared)
{
    /// <summary>The graphics memory to show: a built-in card has no memory of its own, so what it uses of the RAM.</summary>
    public long Graphics(string? device) => device is not null && DevicePlan.IsIntegrated(device) ? Card + Shared : Card;
}
