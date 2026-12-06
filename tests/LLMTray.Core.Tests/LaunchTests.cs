using LLMTray.Core.Models;
using LLMTray.Core.Runtime;

namespace LLMTray.Core.Tests;

public class LaunchTests
{
    static readonly ModelEntry Model = new("m-Q4", "org/m/m-Q4.gguf", @"C:\models\org\m\m-Q4.gguf", null, 1);

    [Fact]
    public void ServerArgumentsKeepTheKeyOffTheCommandLine()
    {
        var plan = LlamaServerLaunch.Build(@"C:\app\llama-server.exe", Model, 50123, "secret", @"C:\logs\s.log", new ServerOptions());
        Assert.DoesNotContain("secret", plan.Arguments);
        Assert.Equal("secret", plan.Environment[LlamaServerLaunch.ApiKeyVariable]);
        Assert.Equal(
            ["--model", Model.FullPath, "--alias", "m-Q4", "--host", "127.0.0.1", "--port", "50123", "--no-webui", "--log-file", @"C:\logs\s.log"],
            plan.Arguments);
    }

    [Fact]
    public void ProjectorAndContextWhenSet()
    {
        var model = Model with { ProjectorPath = @"C:\models\org\m\mmproj.gguf" };
        var plan = LlamaServerLaunch.Build("s", model, 1, "k", null, new ServerOptions(ContextSize: 16384));
        Assert.Contains("--mmproj", plan.Arguments);
        Assert.Equal("16384", plan.Arguments[plan.Arguments.ToList().IndexOf("--ctx-size") + 1]);
        Assert.DoesNotContain("--log-file", plan.Arguments);
    }

    [Fact]
    public void TheDrafterWhenAsked()
    {
        // adr/0029: the line measured on Qwen 4.
        var plan = LlamaServerLaunch.Build("s", Model, 1, "k", null, new ServerOptions(Draft: @"C:\models\org\m\mtp-m.gguf"));
        var args = plan.Arguments.ToList();
        Assert.Equal("draft-mtp", args[args.IndexOf("--spec-type") + 1]);
        Assert.Equal(@"C:\models\org\m\mtp-m.gguf", args[args.IndexOf("--model-draft") + 1]);
        Assert.Equal("999", args[args.IndexOf("-ngld") + 1]);
        Assert.Equal("3", args[args.IndexOf("--spec-draft-n-max") + 1]);
        Assert.DoesNotContain("--model-draft", LlamaServerLaunch.Build("s", Model, 1, "k", null, new ServerOptions()).Arguments);
        // A drafter chosen in the extra arguments wins: ours isn't added beside it.
        var own = LlamaServerLaunch.Build("s", Model, 1, "k", null, new ServerOptions(ExtraArguments: "-md other.gguf", Draft: @"C:\m\mtp-m.gguf")).Arguments.ToList();
        Assert.DoesNotContain("--model-draft", own);
        Assert.Contains("other.gguf", own);
    }

    [Theory]
    [InlineData("--spec-draft-model x.gguf")]
    [InlineData("--model_draft x.gguf")]
    [InlineData("-hfd org/repo")]
    public void ExtraArgumentsThatChooseADrafterWin(string extra)
    {
        Assert.True(LlamaServerLaunch.ChoosesDrafter(extra));
        Assert.DoesNotContain("draft-mtp", LlamaServerLaunch.Build("s", Model, 1, "k", null, new ServerOptions(ExtraArguments: extra, Draft: @"C:\m\mtp-m.gguf")).Arguments);
        Assert.False(LlamaServerLaunch.ChoosesDrafter("--no-mmap -c 4096"));
    }

    [Fact]
    public void TheirSpecTypeKeepsOurDrafter()
    {
        // --spec-type picks the kind of speculation, not the file: theirs stays, our drafter goes with it.
        var args = LlamaServerLaunch.Build("s", Model, 1, "k", null, new ServerOptions(ExtraArguments: "--spec-type draft-mtp,ngram-mod", Draft: @"C:\m\mtp-m.gguf")).Arguments.ToList();
        Assert.Single(args, a => a == "--spec-type");
        Assert.Equal("draft-mtp,ngram-mod", args[args.IndexOf("--spec-type") + 1]);
        Assert.Contains(@"C:\m\mtp-m.gguf", args);
        Assert.False(LlamaServerLaunch.ChoosesDrafter("--spec-type ngram-simple"));
    }

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("two words", "\"two words\"")]
    [InlineData("", "\"\"")]
    [InlineData(@"C:\Program Files\x\", "\"C:\\Program Files\\x\\\\\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData(@"a\\""b", "\"a\\\\\\\\\\\"b\"")]
    [InlineData(@"C:\no\spaces", @"C:\no\spaces")]
    public void QuotesLikeTheCRuntimeSplits(string arg, string expected)
    {
        Assert.Equal("x " + expected, CommandLine.Join("x", [arg]));
    }

    [Fact]
    public void ParsesListDevices()
    {
        const string output = """
            load_backend: loaded Vulkan backend from C:\app\ggml-vulkan.dll
            Available devices:
              Vulkan0: NVIDIA GeForce RTX 4070 (12282 MiB, 11034 MiB free)
              Vulkan1: AMD Radeon(TM) Graphics (512 MiB, 400 MiB free)
            """;
        var devices = LlamaDevices.Parse(output);
        Assert.Equal(2, devices.Count);
        Assert.Equal(new GpuDevice("Vulkan0", "NVIDIA GeForce RTX 4070", 12282, 11034), devices[0]);
        Assert.Equal("AMD Radeon(TM) Graphics", devices[1].Description);
        Assert.Empty(LlamaDevices.Parse("Available devices:\n  (none)\n"));
    }
}
