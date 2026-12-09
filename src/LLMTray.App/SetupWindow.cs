using LLMTray.Core;
using LLMTray.Core.Downloads;
using LLMTray.Core.Runtime;
using LLMTray.Core.Setup;
using LLMTray.Core.Updates;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace LLMTray.App;

/// <summary>
/// The first-run wizard (adr/0010, Mac adr/0013): a few short steps, each
/// skippable; nothing is downloaded or turned on unless the user picks it.
/// It sets what Settings sets, through the same code. Closing it counts as
/// done; Settings › General › Set Up LLMTray… opens it again.
/// </summary>
sealed class SetupWindow : Window
{
    enum Step { Welcome, YourPc, ModelsFolder, ChatModel, Tools, Apps, Updates, Done }

    Step step = Step.Welcome;
    // As wide as the window's content, like the heading above it and the buttons below (Mac: the same).
    // No MaxWidth: with one, WinUI places the column by its content's width, so it moved from step to step.
    readonly StackPanel body = new() { Spacing = 10 };
    readonly TextBlock heading = new() { FontSize = 24, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock counter = new() { FontSize = 12 };
    readonly Button back = new() { Content = L.T("Back") };
    readonly Button skip = new() { Content = L.T("Skip") };
    readonly Button next = new();
    readonly ScrollViewer scroller = new();

    // What the user chose, applied on Finish (the chat model at once, as on the Mac).
    readonly HashSet<string> webTools = [];
    /// <summary>The tool switches flipped here (web tools by name; "folders", "projectFiles", "windows", "documents"):
    /// only these are applied on Finish, so a change made in Settings meanwhile stays.</summary>
    readonly HashSet<string> touched = [];
    /// <summary>The tools on this PC (adr/0016, 0021, 0022, 0024): on for a new install, shown as they are.</summary>
    bool folderTools = App.Current.Settings.FolderTools, projectFiles = App.Current.Settings.ProjectFiles,
        showWindows = App.Current.Settings.ShowWindows, documents = App.Current.Settings.Documents;
    bool? signIn;
    bool checkUpdates = App.Current.Settings.CheckForUpdates;
    /// <summary>Usage statistics, shown as they are (on for a new install); Finish applies a change.</summary>
    bool shareUsage = App.Current.Settings.ShareUsage == true;
    /// <summary>Bumped when Skip undoes the picks: a download lookup from before it is dropped.</summary>
    int picks;
    /// <summary>The downloads started here, by model title: only these get Cancel.</summary>
    readonly Dictionary<string, Core.Downloads.DownloadJob> jobs = [];
    UpdateChannel channel = App.Current.Updater.Channel;
    string? pickedTitle;
    string? hardware;
    long gpuMemory;
    bool finished;
    readonly HashSet<string> requested = [];
    // Opened at start for a PC with nothing to chat with yet (a fresh install, or back without a model): the chat
    // comes next. Opened later from the menu, closing just closes.
    readonly bool firstRun = SetupWizard.ShouldOpen(App.Current.Settings) || App.Current.SetupAtStart;
    // How things were when it opened: Skip puts a step back to them.
    readonly string openedFolder = App.Current.ModelsFolder;
    readonly HashSet<string> openedTools = [];
    readonly bool openedFolderTools = App.Current.Settings.FolderTools, openedProjectFiles = App.Current.Settings.ProjectFiles,
        openedShowWindows = App.Current.Settings.ShowWindows, openedDocuments = App.Current.Settings.Documents;
    readonly bool openedCheck = App.Current.Settings.CheckForUpdates;
    readonly UpdateChannel openedChannel = App.Current.Updater.Channel;
    bool? openedSignIn;
    readonly Action<DownloadState> downloadsChanged;
    readonly Action<DownloadJob, string?> downloadEnded;
    /// <summary>The download state the step is drawn from: the queue's, as of the last drawing.</summary>
    DownloadState downloads = DownloadState.Idle;
    /// <summary>What the model and last steps showed of the downloads: drawn again only when it changes, not for each progress report.</summary>
    string? renderedDownloads;
    /// <summary>The running download's percent on the model step, changed in place.</summary>
    TextBlock? percent;
    /// <summary>Why the last download couldn't start: shown under the suggestions until the next try or step.</summary>
    string? startError;
    /// <summary>The model already on this PC picked here with Use (its row says Selected at once, before it has loaded).</summary>
    string? usedLocal;

    public SetupWindow()
    {
        Title = L.T("Set Up LLMTray");
        SystemBackdrop = new MicaBackdrop();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        Content = Layout();
        Ui.Center(this, 780, 640, 620, 480);
        // A wizard: its page is laid out for this size, not for a whole screen.
        if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.IsMaximizable = false;
        back.Click += (_, _) => Go(step - 1);
        skip.Click += (_, _) =>
        {
            // On the first page it's Skip Setup: the window closes, as its X does (Mac: the same).
            if (step == Step.Welcome)
            {
                Close(applyChoices: false);
                base.Close();
                return;
            }
            Revert(step);
            Go(step + 1);
        };
        next.Click += (_, _) =>
        {
            if (step == Step.Done) Finish();
            else Go(step + 1);
        };
        AppWindow.Closing += (_, _) => Close(applyChoices: false);
        downloadsChanged = OnDownloads;
        App.Current.DownloadsChanged += downloadsChanged;
        // The queue raises Ended on its own thread, or inside Cancel on the caller's: always handled later, here.
        downloadEnded = (job, why) => DispatcherQueue.TryEnqueue(() => OnDownloadEnded(job, why));
        App.Current.Downloads.Ended += downloadEnded;
        Closed += (_, _) => Unsubscribe();
        _ = LoadHardwareAsync();
        _ = LoadSignInAsync();
        foreach (var on in App.Current.Profiles.ResolvedFor(null).EnabledTools)
        {
            webTools.Add(on);
            openedTools.Add(on);
        }
        Render();
    }

    /// <summary>Skip: the step as it was when setup opened.</summary>
    void Revert(Step skipped)
    {
        var app = App.Current;
        switch (skipped)
        {
            case Step.ModelsFolder when !app.Downloads.State.IsActive && requested.Count == 0
                && !string.Equals(app.ModelsFolder, openedFolder, StringComparison.OrdinalIgnoreCase):
                app.SetModelsFolder(openedFolder);
                break;
            case Step.ChatModel:
                // The pick is undone: its download stops and nothing loads by itself.
                // Nothing loads by itself first, so a download ending just now can't load it; then every
                // download asked for here, running or still waiting, stops (not someone else's of the same model).
                app.LoadWhenDownloaded(null, null);
                foreach (var job in jobs.Values) app.Downloads.Cancel(job);
                jobs.Clear();
                requested.Clear();
                // A lookup still running belongs to the skipped picks: it doesn't start when it ends.
                picks++;
                pickedTitle = null;
                usedLocal = null;
                startError = null;
                break;
            case Step.Tools:
                webTools.Clear();
                webTools.UnionWith(openedTools);
                folderTools = openedFolderTools;
                projectFiles = openedProjectFiles;
                showWindows = openedShowWindows;
                documents = openedDocuments;
                touched.Clear();
                break;
            case Step.Updates:
                signIn = openedSignIn;
                checkUpdates = openedCheck;
                channel = openedChannel;
                break;
        }
    }

    UIElement Layout()
    {
        var root = new Grid { Padding = new Thickness(32, 24, 32, 20), RowSpacing = 14 };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var top = new StackPanel { Spacing = 4 };
        counter.Foreground = Ui.Secondary;
        top.Children.Add(counter);
        top.Children.Add(heading);
        root.Children.Add(top);
        scroller.Content = body;
        Grid.SetRow(scroller, 1);
        root.Children.Add(scroller);
        next.Style = Ui.Resource<Style>("AccentButtonStyle", next.Style);
        skip.Style = Ui.Resource<Style>("SubtleButtonStyle", skip.Style);
        // Back and Skip on the left, the way on at the right (Mac: the same).
        var buttons = Ui.ButtonRow([back, skip], [next]);
        buttons.Padding = new Thickness(0);
        Grid.SetRow(buttons, 2);
        root.Children.Add(buttons);
        return root;
    }

    /// <summary>
    /// Every step photographed (Screenshots.cs): the window as it is, and the
    /// whole step where it is taller than the window. Back on the step it was on.
    /// </summary>
    internal async Task ScreenshotsAsync(string folder, Func<UIElement, string, Task> save)
    {
        if (Content is not UIElement content) return;
        var was = step;
        try
        {
            foreach (var each in Enum.GetValues<Step>())
            {
                Go(each);
                await Task.Delay(700);
                var name = $"setup-{(int)each}-{each.ToString().ToLowerInvariant()}";
                await save(content, Path.Combine(folder, name + ".png"));
                if (body.ActualHeight > scroller.ViewportHeight + 1) await save(body, Path.Combine(folder, name + "-full.png"));
            }
        }
        finally
        {
            Go(was);
        }
    }

    /// <summary>
    /// The check behind "the wizard doesn't flicker while a model downloads"
    /// (Screenshots.cs, CI): on the model step a made-up download of the first
    /// suggestion reports progress five times; every element of the step must
    /// stay the same object, with only the percent's text changing. A line for
    /// steady.txt, starting with FAIL when not. The step it was on comes back.
    /// </summary>
    internal string SteadyCheck()
    {
        var app = App.Current;
        var pick = SetupWizard.Picks(FeaturedModels.All, MemoryForModels(), app.Settings.DownloadSource)
            .FirstOrDefault(p => !SetupWizard.IsDownloaded(p.Model, app.ModelsFolder));
        if (pick is null) return "skipped: wizard model step: no suggestion to check with";
        var title = pick.Model.Title;
        if (app.Downloads.State.IsActive || requested.Count > 0) return "skipped: wizard model step: a real download is running";
        var was = step;
        var job = new DownloadJob(title, []);
        try
        {
            Go(Step.ChatModel);
            jobs[title] = job;
            requested.Add(title);
            OnDownloads(new DownloadState(job, 0, 1000, 0, null, null));
            var before = new HashSet<object>(Ui.Elements(body), ReferenceEqualityComparer.Instance);
            for (var i = 1; i <= 5; i++) OnDownloads(new DownloadState(job, i * 100, 1000, 0, null, null));
            var after = Ui.Elements(body);
            var again = after.Count(e => !before.Contains(e));
            var ok = again == 0 && after.Count == before.Count && percent?.Text == "50%";
            return $"{(ok ? "ok" : "FAIL")}: wizard model step: {again} of {after.Count} elements made again over 5 progress reports; the percent shows \"{percent?.Text}\"";
        }
        finally
        {
            jobs.Remove(title);
            requested.Remove(title);
            Go(was);
        }
    }

    /// <summary>
    /// Closed after the photographs that opened it, leaving no trace: setup
    /// isn't marked as done (the X would mark it) and no window opens after it.
    /// </summary>
    internal void CloseAfterScreenshots()
    {
        if (finished) return;
        finished = true;
        Unsubscribe();
        App.Current.SetupClosed(this, showWindow: false);
        base.Close();
    }

    void Go(Step to)
    {
        var target = (Step)Math.Clamp((int)to, 0, (int)Step.Done);
        if (target != step) startError = null;
        step = target;
        Render();
        scroller.ChangeView(null, 0, null, disableAnimation: true);
    }

    /// <summary>
    /// A report of the download queue. Progress alone changes the percent in
    /// place; the step is drawn again only when its rows change (a download
    /// began or ended, or its turn came). Drawn again for each report, four a
    /// second, the whole step flickered for as long as a model downloaded.
    /// </summary>
    void OnDownloads(DownloadState reported)
    {
        if (finished || step is not (Step.ChatModel or Step.Done)) return;
        if (DownloadsKey(reported) != renderedDownloads) Render(reported);
        else if (percent is not null) percent.Text = Percent(reported);
    }

    /// <summary>
    /// What the steps show, but for how far the running download is: the
    /// downloads, and the models here and the last one loaded, which may change
    /// meanwhile from the window or the tray (the catalog is a new object only
    /// when the folder's content changed).
    /// </summary>
    static string DownloadsKey(DownloadState d)
    {
        var app = App.Current;
        return $"{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(d.Current)}|{d.Current?.Title}|{d.Total is > 0}|{d.Queued}|{d.LastError}|{d.LastDone}"
            + $"|{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(app.Library.Current)}|{app.Settings.LastModel}|{app.ModelsFolder}";
    }

    /// <summary>The last model loaded, by the name the lists show (the setting holds its path in the models folder).</summary>
    static string? LastModelName() => App.Current.Library.Current.Resolve(App.Current.Settings.LastModel)?.Name;

    static string Percent(DownloadState d) => d.Total is long total && total > 0 ? $"{100 * d.Received / total}%" : "";

    /// <summary>
    /// One of this wizard's downloads ended. Finished or not, it's no longer
    /// asked for: a failed one, or one cancelled from the window's notice,
    /// offers Download again instead of a greyed "Selected" for good.
    /// </summary>
    void OnDownloadEnded(DownloadJob job, string? why)
    {
        if (finished) return;
        // Ours by the job itself, not its title; none when Cancel or Skip let go of it already.
        var title = jobs.FirstOrDefault(j => ReferenceEquals(j.Value, job)).Key;
        if (title is null) return;
        jobs.Remove(title);
        requested.Remove(title);
        if (why is not null && pickedTitle == title)
        {
            // It won't come: nothing waits to load it.
            App.Current.LoadWhenDownloaded(null, null);
            pickedTitle = null;
        }
        if (step is Step.ChatModel or Step.Done) Render();
    }

    /// <param name="reported">The download state a report brought; the queue's own otherwise.</param>
    void Render(DownloadState? reported = null)
    {
        downloads = reported ?? App.Current.Downloads.State;
        renderedDownloads = DownloadsKey(downloads);
        percent = null;
        body.Children.Clear();
        counter.Text = step is Step.Welcome or Step.Done ? "" : L.F("Step {0} of {1}", (int)step, (int)Step.Done - 1);
        back.Visibility = step == Step.Welcome ? Visibility.Collapsed : Visibility.Visible;
        skip.Visibility = step == Step.Done ? Visibility.Collapsed : Visibility.Visible;
        skip.Content = step == Step.Welcome ? L.T("Skip Setup") : L.T("Skip");
        ToolTipService.SetToolTip(skip, step == Step.Welcome
            ? L.T("Closes this window. Settings › General › Set Up LLMTray… opens it again.")
            : L.T("Puts this step back to how it was when setup opened, and goes on."));
        next.Content = step switch
        {
            Step.Welcome => L.T("Get Started"),
            Step.Done => L.T("Finish"),
            _ => L.T("Next"),
        };
        switch (step)
        {
            case Step.Welcome: Welcome(); break;
            case Step.YourPc: YourPc(); break;
            case Step.ModelsFolder: ModelsFolder(); break;
            case Step.ChatModel: ChatModel(); break;
            case Step.Tools: Tools(); break;
            case Step.Apps: Apps(); break;
            case Step.Updates: Updates(); break;
            case Step.Done: Done(); break;
        }
    }

    static TextBlock Line(string text, bool secondary = false) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        Foreground = secondary ? Ui.Secondary : Ui.Resource<Brush>("TextFillColorPrimaryBrush", Ui.Secondary),
    };

    void Welcome()
    {
        heading.Text = L.T("Welcome to LLMTray");
        var logo = new Image
        {
            Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "Square150x150Logo.png"))),
            Width = 96,
            Height = 96,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        body.Children.Add(logo);
        foreach (var (glyph, text) in new[]
        {
            ("", L.T("Chat with language models that run on this PC.")),
            ("", L.T("Web search, news, Wikipedia, weather and more. The model's queries go to those services.")),
            ("", L.T("Let coding agents and scripts use your models.")),
        })
        {
            body.Children.Add(Ui.Horizontal(new FontIcon { Glyph = glyph, FontSize = 16 }, Line(text)));
        }
        body.Children.Add(Line(L.T("Models run on this PC. Your chats don't leave it; only the web tools reach the internet, and you can turn them off."), secondary: true));
        body.Children.Add(Line(L.T("The next steps set up a model and the tools it can use. Each one can be skipped; nothing is downloaded unless you choose it."), secondary: true));
    }

    void YourPc()
    {
        heading.Text = L.T("Your PC");
        var memory = TotalMemory();
        var free = FreeSpace(App.Current.ModelsFolder);
        body.Children.Add(Ui.Card(
            Ui.Row(L.T("Processor"), null, Ui.Value(ProcessorName() ?? "—")),
            Ui.Row(L.T("Memory"), null, Ui.Value(Ui.Size(memory))),
            // The cards (or why there are none) under the title, whole: beside it they were cut at 300 px.
            Ui.StackedRow(L.T("Graphics"), L.T("Vulkan when this PC has a GPU it can use, otherwise the CPU."),
                new TextBlock { Text = hardware ?? L.T("Checking…"), Foreground = Ui.Secondary, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }),
            Ui.Row(L.T("Free disk space"), App.Current.ModelsFolder, Ui.Value(free is long f ? Ui.Size(f) : "—")),
            Ui.Row(L.T("The runtime"), L.T("llama.cpp comes with LLMTray: nothing to install."), Ui.Value(L.T("Ready")))));
    }

    void ModelsFolder()
    {
        heading.Text = L.T("Models folder");
        var app = App.Current;
        var found = app.Library.Current.Models.Count;
        var lmStudio = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".lmstudio", "models");
        var downloading = app.Downloads.State.IsActive || requested.Count > 0;
        // The folder is the row's title, whole (it was cut at 300 px beside the heading's own words again).
        var choose = Ui.Button(L.T("Choose Another Folder…"), ChooseFolder);
        choose.IsEnabled = !downloading;
        var rows = new List<UIElement?>
        {
            Ui.StackedRow(found > 0 ? L.F("Models found: {0}", found) : L.T("No models in this folder yet. The next step offers some to download."), null,
                Ui.PathText(app.ModelsFolder), choose),
        };
        if (Directory.Exists(lmStudio) && !string.Equals(app.ModelsFolder, lmStudio, StringComparison.OrdinalIgnoreCase)
            && Directory.EnumerateFiles(lmStudio, "*.gguf", SearchOption.AllDirectories).Any())
        {
            var use = Ui.Button(L.T("Use"), () => { if (!app.Downloads.State.IsActive && requested.Count == 0) { app.SetModelsFolder(lmStudio); Render(); } });
            use.IsEnabled = !downloading;
            rows.Add(Ui.Row(L.F("{0} (LM Studio's, shared with it)", lmStudio), null, use));
        }
        body.Children.Add(Ui.Card(rows.ToArray()));
        if (downloading)
        {
            body.Children.Add(Ui.Caption(L.T("The chat model is downloading into this folder. Change it in Settings after setup, or pick another chat model first.")));
        }
    }

    async void ChooseFolder()
    {
        // A download goes into the folder it started in: no change meanwhile.
        if (App.Current.Downloads.State.IsActive || requested.Count > 0) return;
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null) App.Current.SetModelsFolder(folder.Path);
        }
        catch (Exception)
        {
            // The picker can't open (policy): the folder stays as it is.
        }
        Render();
    }

    void ChatModel()
    {
        heading.Text = L.T("A chat model");
        var app = App.Current;
        body.Children.Add(Line(L.T("Pick one to chat with. A download starts right away and goes on in the background."), secondary: true));

        // Where it comes from: some networks reach only one source.
        var source = new ComboBox { MinWidth = 180 };
        source.Items.Add(new ComboBoxItem { Content = "Hugging Face", Tag = DownloadSource.HuggingFace });
        source.Items.Add(new ComboBoxItem { Content = "Kaggle", Tag = DownloadSource.Kaggle });
        source.SelectedIndex = app.Settings.DownloadSource == DownloadSource.Kaggle ? 1 : 0;
        source.SelectionChanged += (_, _) =>
        {
            if (source.SelectedItem is ComboBoxItem { Tag: DownloadSource s }) app.SetDownloadSource(s);
            // Once the list has closed: it is part of what is drawn again.
            DispatcherQueue.TryEnqueue(() => { if (!finished && step == Step.ChatModel) Render(); });
        };
        body.Children.Add(Ui.Card(Ui.Row(L.T("Download from"), L.T("Some networks reach only one of them."), source)));

        var local = app.Library.Current.Models;
        if (local.Count > 0)
        {
            body.Children.Add(Ui.Section(L.T("Already on this PC")));
            body.Children.Add(Ui.Card(local.Take(8).Select(m => (UIElement)Ui.Row(m.Name, Ui.Size(m.SizeBytes),
                Ui.Button((usedLocal ?? LastModelName()) == m.Name ? L.T("Selected") : L.T("Use"), () =>
                {
                    // The latest pick wins: a download picked before doesn't load over it.
                    app.LoadWhenDownloaded(null, null);
                    _ = app.LoadAsync(m);
                    pickedTitle = m.Name;
                    usedLocal = m.Name;
                    Render();
                }))).ToArray()));
        }

        var picks = SetupWizard.Picks(FeaturedModels.All, MemoryForModels(), app.Settings.DownloadSource)
            .Where(p => !SetupWizard.IsDownloaded(p.Model, app.ModelsFolder)).ToList();
        body.Children.Add(Ui.Section(L.T("Download")));
        if (picks.Count == 0)
        {
            body.Children.Add(Ui.Card(Ui.Row(local.Count > 0
                ? L.T("The suggestions for this PC are already here.")
                : L.T("No suggestions for this PC's memory. Choose Get models… in the window for more."), null, null)));
        }
        else
        {
            body.Children.Add(Ui.Card(picks.Select(p =>
            {
                var fit = p.Fit switch
                {
                    SetupWizard.Fit.Recommended => L.T("Recommended"),
                    SetupWizard.Fit.Bigger => L.T("Bigger than the recommended one: better answers, but slower, with less memory left for other apps."),
                    _ => L.T("Lighter than the recommended one: faster and leaves memory to other apps, but its answers are simpler."),
                };
                var busy = downloads.Current?.Title == p.Model.Title;
                var ours = jobs.GetValueOrDefault(p.Model.Title);
                UIElement action;
                // Ours waiting comes first: another download of the same model (llmtray pull) may be the one running.
                if (ours is not null && app.Downloads.IsQueued(ours))
                {
                    action = Ui.Horizontal(Ui.Value(L.T("Waiting")), Ui.Button(L.T("Cancel"), () => CancelDownload(p.Model)));
                }
                else if (busy)
                {
                    // The percent has a cell of its own, wide enough for "100%": it changes in place
                    // (OnDownloads) and never moves the button beside it.
                    percent = new TextBlock { Text = Percent(downloads), Foreground = Ui.Secondary, MinWidth = 40, TextAlignment = TextAlignment.Right };
                    var shown = Ui.Horizontal(Ui.Value(L.T("Downloading")), percent);
                    // Cancel only for the download started here, not another of the same model.
                    if (ours is not null && ReferenceEquals(downloads.Current, ours)) shown.Children.Add(Ui.Button(L.T("Cancel"), () => CancelDownload(p.Model)));
                    action = shown;
                }
                else
                {
                    // Once asked for (queued, or its address being looked up), not again.
                    var button = Ui.Button(requested.Contains(p.Model.Title) ? L.T("Selected") : L.T("Download"), () => _ = DownloadAsync(p.Model),
                        accent: p.Fit == SetupWizard.Fit.Recommended);
                    button.IsEnabled = !requested.Contains(p.Model.Title);
                    action = button;
                }
                var row = Ui.Row($"{p.Model.Title} · {Ui.Size(p.Model.TotalSize)}", $"{L.T(p.Model.Note)} {fit}", action);
                return (UIElement)row;
            }).ToArray()));
            if (downloads.LastError is { } error) body.Children.Add(Ui.Caption(error, Ui.Red));
            if (startError is { } failed) body.Children.Add(Ui.Caption(failed, Ui.Red));
            if (downloads.IsActive) body.Children.Add(Ui.Caption(L.T("It goes on in the background: you can continue.")));
        }
    }

    /// <summary>A download asked for here stopped (its partial file stays for a resume) or taken out of the queue.</summary>
    void CancelDownload(FeaturedModel model)
    {
        var app = App.Current;
        if (pickedTitle == model.Title)
        {
            // Nothing loads by itself any more, before the cancel: a download ending just now doesn't load it.
            app.LoadWhenDownloaded(null, null);
            pickedTitle = null;
        }
        // One step in the queue: this job, whether it's running or waiting by now.
        if (jobs.Remove(model.Title, out var job)) app.Downloads.Cancel(job);
        requested.Remove(model.Title);
        Render();
    }

    async Task DownloadAsync(FeaturedModel model)
    {
        var app = App.Current;
        if (!requested.Add(model.Title)) return;
        var mine = picks;
        startError = null;
        // One folder for the whole download: where it lands is where it's looked for.
        var root = app.ModelsFolder;
        Render();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var job = await model.JobAsync(app.Sources[app.Settings.DownloadSource], root, timeout.Token);
            // Closed, or skipped while its address was looked up: not started after all.
            if (finished || mine != picks || !requested.Contains(model.Title)) return;
            pickedTitle = model.Title;
            usedLocal = null;
            // Loaded as soon as it's here: the one thing needed to chat.
            app.LoadWhenDownloaded(job, FeaturedModel.Inside(root, Path.Combine(model.Folder, model.File.Name)));
            jobs[model.Title] = job;
            app.Downloads.Enqueue(job);
        }
        catch (Exception e)
        {
            if (mine != picks) return;
            requested.Remove(model.Title);
            if (finished) return;
            // Kept and drawn with the step: added under it, the next drawing wiped it.
            startError = L.F("The download couldn't start: {0}", e.Message);
            Render();
            return;
        }
        Render();
    }

    void Tools()
    {
        heading.Text = L.T("Tools");
        body.Children.Add(Line(L.T("They need a model that can call tools. A new install has them all on: turn off what you don't want. Later: Settings › Tools, and the web tools in Settings › Profiles."), secondary: true));
        body.Children.Add(Ui.Section(L.T("On this PC")));
        body.Children.Add(Ui.Card(
            Ui.Row(L.T("Let the chat work in folders"), L.T("Only in folders you allow, and nothing changes until you approve the plan."),
                Ui.Toggle(folderTools, on => { folderTools = on; touched.Add("folders"); }, L.T("Let the chat work in folders"))),
            Ui.Row(L.T("Files in projects"), L.T("Documents added to a project are searched and quoted on this PC."),
                Ui.Toggle(projectFiles, on => { projectFiles = on; touched.Add("projectFiles"); }, L.T("Files in projects"))),
            Ui.Row(L.T("Show the model a window, the screen or a browser tab"), L.T("A picture of a window or the screen, or the current browser tab's text: only when you click."),
                Ui.Toggle(showWindows, on => { showWindows = on; touched.Add("windows"); }, L.T("Show the model a window, the screen or a browser tab"))),
            Ui.Row(L.T("Make documents"), L.T("PDFs with tables, charts and formulas, laid out on this PC."),
                Ui.Toggle(documents, on => { documents = on; touched.Add("documents"); }, L.T("Make documents")))));
        body.Children.Add(Ui.Section(L.T("Web tools")));
        body.Children.Add(Line(L.T("Web search, news, Wikipedia, weather and more. The model's queries go to those services."), secondary: true));
        var rows = new List<UIElement>();
        foreach (var tool in Core.Tools.ToolCatalog.Entries.Where(e => e.UsesNetwork))
        {
            var name = tool.Name;
            var toggle = Ui.Toggle(webTools.Contains(name), on =>
            {
                touched.Add(name);
                if (on) webTools.Add(name);
                else webTools.Remove(name);
            }, tool.Title);
            rows.Add(Ui.Row(MainWindow.ToolTitle(name, tool.Title), tool.Credit, toggle));
        }
        body.Children.Add(Ui.Card(rows.ToArray()));
    }

    void Apps()
    {
        heading.Text = L.T("Apps and agents");
        body.Children.Add(Line(L.T("Other apps reach your models through an OpenAI-compatible API on this PC."), secondary: true));
        var snippet = $"OPENAI_BASE_URL={AppInfo.ApiBaseUrl}";
        body.Children.Add(Ui.Card(
            Ui.Row(L.T("Point an app or agent at LLMTray:"), L.T("No API key is needed; if an app asks for one, any text works."),
                Ui.Horizontal(Ui.Value(snippet, mono: true), Ui.Button(L.T("Copy"), () =>
                {
                    var package = new DataPackage();
                    package.SetText(snippet);
                    Clipboard.SetContent(package);
                }))),
            Ui.Row(L.T("Port"), L.T("Only this PC can connect."), Ui.Value(AppInfo.ProxyPort.ToString(System.Globalization.CultureInfo.InvariantCulture)))));
    }

    void Updates()
    {
        heading.Text = L.T("Staying up to date");
        var startup = Ui.Toggle(signIn == true, on => signIn = on, L.T("Start LLMTray when you sign in"));
        startup.IsEnabled = signIn is not null;
        var check = Ui.Toggle(checkUpdates, on => checkUpdates = on, L.T("Check for updates automatically"));
        var channelBox = new ComboBox { MinWidth = 140 };
        channelBox.Items.Add(new ComboBoxItem { Content = L.T("Stable") });
        channelBox.Items.Add(new ComboBoxItem { Content = L.T("Beta") });
        channelBox.SelectedIndex = channel == UpdateChannel.Beta ? 1 : 0;
        channelBox.SelectionChanged += (_, _) => channel = channelBox.SelectedIndex == 1 ? UpdateChannel.Beta : UpdateChannel.Stable;
        var usage = Ui.Toggle(shareUsage, on => shareUsage = on, L.T("Share anonymous usage statistics"));
        // A Store copy (adr/0025): the Store updates it, so there's nothing to choose about updates.
        var store = App.Current.Updater.Kind == InstallKind.Store;
        body.Children.Add(Ui.Card(new UIElement?[]
        {
            Ui.Row(L.T("Start LLMTray when you sign in"), L.T("It starts in the notification area, without opening this window."), startup),
            store ? null : Ui.Row(L.T("Check for updates automatically"), null, check),
            store ? null : Ui.Row(L.T("Update channel"), L.T("Beta: pre-release builds with features still being tested."), channelBox),
            // The first report goes only after today ends: there's time to turn it off.
            Ui.Row(L.T("Share anonymous usage statistics"), MainWindow.UsageConsent, usage),
        }.OfType<UIElement>().ToArray()));
    }

    void Done()
    {
        heading.Text = L.T("Done");
        body.Children.Add(Line(L.T("Finish applies what you chose. You can change all of it later in Settings."), secondary: true));
        var rows = new List<UIElement>();
        rows.Add(Ui.Row(L.T("Chat model"), null, Ui.Value(pickedTitle ?? LastModelName() ?? "—")));
        if (downloads.Current is { } job)
        {
            rows.Add(Ui.Row(L.T("Downloads"), L.T("They run one at a time, shown in the window. You can close this window meanwhile."), Ui.Value(job.Title)));
        }
        // As Finish will leave them: the switches flipped here, the rest as they are now (Settings may have changed them).
        var now = App.Current.Settings;
        var local = new[]
            {
                (touched.Contains("folders") ? folderTools : now.FolderTools, L.T("Folders")),
                (touched.Contains("projectFiles") ? projectFiles : now.ProjectFiles, L.T("Project files")),
                (touched.Contains("windows") ? showWindows : now.ShowWindows, L.T("Windows and pages")),
                (touched.Contains("documents") ? documents : now.Documents, L.T("Documents")),
            }
            .Where(t => t.Item1).Select(t => t.Item2).ToList();
        rows.Add(Ui.Row(L.T("On this PC"), null, Ui.Value(local.Count == 0 ? L.T("Off") : local.Count == 4 ? L.T("All") : string.Join(", ", local))));
        var web = Core.Tools.ToolCatalog.Entries.Where(e => e.UsesNetwork).ToList();
        var enabled = WebToolsAfterFinish().ToHashSet();
        var tools = web.Where(e => enabled.Contains(e.Name)).Select(e => MainWindow.ToolTitle(e.Name, e.Title)).ToList();
        rows.Add(Ui.Row(L.T("Web tools"), null, Ui.Value(tools.Count == 0 ? L.T("Off") : tools.Count == web.Count ? L.T("All") : string.Join(", ", tools))));
        rows.Add(Ui.Row(L.T("Start LLMTray when you sign in"), null, Ui.Value(signIn == true ? L.T("On") : L.T("Off"))));
        if (App.Current.Updater.Kind != InstallKind.Store) rows.Add(Ui.Row(L.T("Update channel"), null, Ui.Value(channel == UpdateChannel.Beta ? L.T("Beta") : L.T("Stable"))));
        body.Children.Add(Ui.Card(rows.ToArray()));
    }

    void Finish()
    {
        var app = App.Current;
        // Only what was switched here: a change made in Settings while this was open stays.
        if (touched.Any(Core.Tools.ToolCatalog.UsesNetwork))
        {
            // On the Default profile, as Settings would.
            var after = WebToolsAfterFinish().ToList();
            app.Profiles.Update(Core.Profiles.Profile.DefaultId, p => p.Tools.EnabledTools = after);
        }
        if (touched.Contains("folders")) app.SetFolderTools(folderTools);
        // As shown: the embedder (635 MB) stays a choice in Settings; files are searched by their words until then.
        if (touched.Contains("projectFiles")) app.SetProjectFiles(projectFiles, fetchEmbedder: false);
        app.SetToolSwitches(touched.Contains("windows") ? showWindows : app.Settings.ShowWindows,
            touched.Contains("documents") ? documents : app.Settings.Documents);
        if (signIn is bool on) _ = SignInStartup.SetAsync(on);
        if (checkUpdates != app.Settings.CheckForUpdates) app.UpdateSettings(app.Settings with { CheckForUpdates = checkUpdates });
        if (shareUsage != (app.Settings.ShareUsage == true)) app.SetShareUsage(shareUsage);
        if (channel != app.Updater.Channel) app.Updater.SetChannel(channel);
        Close(applyChoices: true);
        // Really closed, not hidden: nothing of it stays behind.
        base.Close();
    }

    /// <summary>Default's tools as Finish leaves them: the web switches flipped here over the list as it is now.</summary>
    IEnumerable<string> WebToolsAfterFinish()
    {
        var now = App.Current.Profiles.ResolvedFor(null).EnabledTools;
        var flipped = touched.Where(Core.Tools.ToolCatalog.UsesNetwork).ToHashSet();
        return now.Where(t => !flipped.Contains(t)).Concat(flipped.Where(webTools.Contains)).Distinct();
    }

    void Close(bool applyChoices)
    {
        if (finished) return;
        finished = true;
        Unsubscribe();
        // Done either way: it doesn't open by itself again.
        var app = App.Current;
        app.UpdateSettings(app.Settings with { SetupCompleted = SetupWizard.Version });
        // On a first run the main window comes next; opened again later, closing just closes.
        app.SetupClosed(this, showWindow: firstRun || applyChoices);
    }

    void Unsubscribe()
    {
        App.Current.DownloadsChanged -= downloadsChanged;
        App.Current.Downloads.Ended -= downloadEnded;
    }

    async Task LoadSignInAsync()
    {
        try
        {
            signIn = await SignInStartup.IsOnAsync();
            openedSignIn = signIn;
        }
        catch (Exception)
        {
            signIn = null;
        }
        if (step == Step.Updates) Render();
    }

    async Task LoadHardwareAsync()
    {
        try
        {
            var gpu = App.Current.Runtimes.FirstOrDefault(b => b.Name != "cpu");
            var devices = gpu is null ? null : await LlamaDevices.ProbeAsync(gpu);
            hardware = devices is { Count: > 0 }
                ? string.Join(", ", devices.Select(d => d.TotalMiB > 0 ? $"{d.Description} ({Ui.Size(d.TotalMiB << 20)})" : d.Description))
                : L.T("None the runtime can use: models run on the CPU.");
            gpuMemory = devices is { Count: > 0 } ? devices.Max(d => d.TotalMiB) << 20 : 0;
        }
        catch (Exception)
        {
            hardware = L.T("None the runtime can use: models run on the CPU.");
        }
        DispatcherQueue.TryEnqueue(() => { if (!finished && step is Step.YourPc or Step.ChatModel) Render(); });
    }

    /// <summary>What a model may use: the larger of the PC's memory and its GPU's own.</summary>
    long MemoryForModels() => Math.Max(TotalMemory(), gpuMemory);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct MemoryStatus
    {
        public uint Length;
        public uint Load;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    /// <summary>The PC's physical memory (not the .NET heap's limit).</summary>
    static long TotalMemory()
    {
        var status = new MemoryStatus { Length = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref status) ? (long)status.TotalPhys : GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
    }

    static long? FreeSpace(string folder)
    {
        try
        {
            return Path.GetPathRoot(Path.GetFullPath(folder)) is { } root ? new DriveInfo(root).AvailableFreeSpace : null;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    static string? ProcessorName()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return (key?.GetValue("ProcessorNameString") as string)?.Trim();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
