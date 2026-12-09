using LLMTray.Core.Downloads;
using LLMTray.Core.Settings;
using LLMTray.Core.Setup;
using Xunit;

namespace LLMTray.Core.Tests;

public sealed class SetupTests
{
    const long GB = 1L << 30;

    [Fact]
    public void ANewInstallHasEveryToolOn()
    {
        var fresh = new AppSettings();
        Assert.True(fresh.FolderTools && fresh.ProjectFiles && fresh.ShowWindows && fresh.Documents);
        Assert.Equal(Tools.ToolCatalog.Entries.Select(e => e.Name), Profiles.ProfileStore.NewDefault().Tools.EnabledTools!);

        // An install from before keeps what its settings say: an update turns nothing on.
        var dir = Directory.CreateTempSubdirectory("llmtray-settings-").FullName;
        try
        {
            var file = Path.Combine(dir, "settings.json");
            File.WriteAllText(file, """{ "folderTools": false, "projectFiles": false, "showWindows": false, "documents": false }""");
            var old = new SettingsStore(file).Load();
            Assert.False(old.FolderTools || old.ProjectFiles || old.ShowWindows || old.Documents);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void OpensOnlyOnAFreshInstall()
    {
        Assert.True(SetupWizard.ShouldOpen(new AppSettings()));
        Assert.False(SetupWizard.ShouldOpen(new AppSettings { SetupCompleted = 1 }));
        Assert.False(SetupWizard.ShouldOpen(new AppSettings { LastModel = "gemma" }));
        // Closed without a model, back later with none: the wizard again, unless one is downloading.
        var closed = new AppSettings { SetupCompleted = 1 };
        Assert.True(SetupWizard.OpensAtStart(closed, models: 0, downloading: false, folderThere: true));
        Assert.False(SetupWizard.OpensAtStart(closed, models: 0, downloading: true, folderThere: true));
        Assert.False(SetupWizard.OpensAtStart(closed, models: 2, downloading: false, folderThere: true));
        // The models folder on a drive that isn't plugged in: its models are out of reach, not gone.
        Assert.False(SetupWizard.OpensAtStart(closed, models: 0, downloading: false, folderThere: false));
        Assert.True(SetupWizard.OpensAtStart(new AppSettings(), models: 2, downloading: false, folderThere: true));
    }

    [Theory]
    [InlineData(4, 4)]
    [InlineData(8, 8)]
    [InlineData(16, 16)]
    [InlineData(64, 32)]
    public void TiersGoByMemory(int gb, int tier) => Assert.Equal(tier, SetupWizard.MemoryTier(gb * GB - 1));

    [Fact]
    public void TheLadderLeadsWithTheTiersPick()
    {
        var eight = SetupWizard.Picks(FeaturedModels.All, 8 * GB, DownloadSource.HuggingFace);
        Assert.Equal("Gemma 4 E2B (QAT, phone size)", eight[0].Model.Title);
        Assert.Equal(SetupWizard.Fit.Recommended, eight[0].Fit);
        Assert.DoesNotContain(eight, p => p.Model.Title.StartsWith("Gemma 4 26B", StringComparison.Ordinal));
        Assert.All(eight.Skip(1), p => Assert.Equal(SetupWizard.Fit.Lighter, p.Fit));

        var big = SetupWizard.Picks(FeaturedModels.All, 32 * GB, DownloadSource.HuggingFace);
        Assert.StartsWith("Gemma 4 26B", big[0].Model.Title);

        var small = SetupWizard.Picks(FeaturedModels.All, 4 * GB, DownloadSource.HuggingFace);
        Assert.Equal("LFM2.5 1.2B Instruct", small[0].Model.Title);

        // Kaggle has only some: the ladder holds just those.
        var kaggle = SetupWizard.Picks(FeaturedModels.All, 8 * GB, DownloadSource.Kaggle);
        Assert.All(kaggle, p => Assert.True(p.Model.IsOn(DownloadSource.Kaggle)));
        Assert.Empty(SetupWizard.Picks(FeaturedModels.All, 1 * GB, DownloadSource.HuggingFace));
    }

    [Fact]
    public void ADownloadedModelIsRecognised()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmtray-setup-" + Guid.NewGuid().ToString("N"));
        try
        {
            var model = FeaturedModels.All[0];
            Assert.False(SetupWizard.IsDownloaded(model, root));
            var path = Path.Combine(root, model.Folder, model.File.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var f = File.Create(path)) f.SetLength(model.File.Size);
            Assert.True(SetupWizard.IsDownloaded(model, root));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
