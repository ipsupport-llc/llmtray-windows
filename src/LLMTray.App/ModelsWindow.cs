using LLMTray.Core.Downloads;
using LLMTray.Core.Models;
using LLMTray.Core.Setup;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LLMTray.App;

/// <summary>
/// "Get models" (adr/0031, Mac HFBrowserView): a window of its own beside the
/// chat. Our models as our account has them now, or everyone's GGUF
/// repositories by search, in one list; every model has its own Download,
/// which turns into its progress. Hugging Face or Kaggle, since some networks
/// reach only one.
/// </summary>
sealed class ModelsWindow : Window
{
    readonly SelectorBar scopes = new();
    readonly SelectorBarItem ours = new() { Text = L.T("Our models") };
    readonly SelectorBarItem everyone = new() { Text = L.T("All models") };
    readonly ComboBox sources = new() { MinWidth = 150 };
    readonly TextBox search = new();
    readonly TextBlock facts = Ui.Caption("");
    readonly TextBlock reach = Ui.Caption("", Ui.Orange);
    readonly ProgressBar busy = new() { IsIndeterminate = true, Visibility = Visibility.Collapsed };
    readonly ListView list = new() { SelectionMode = ListViewSelectionMode.None, Padding = new Thickness(0, 4, 0, 4) };
    readonly TextBlock note = new() { TextWrapping = TextWrapping.Wrap, Foreground = Ui.Secondary };
    readonly Button elsewhere = new() { Content = L.T("All models"), Visibility = Visibility.Collapsed };
    readonly StackPanel nothing = new() { Spacing = 10, Margin = new Thickness(16), Visibility = Visibility.Collapsed };
    readonly Dictionary<DownloadSource, bool?> reachable = [];
    /// <summary>Our models per source, asked once while the window is open: their rows keep what was opened in them.</summary>
    readonly Dictionary<DownloadSource, List<Repository>> published = [];
    /// <summary>Cancelled when the window closes: nothing it started touches it afterwards.</summary>
    readonly CancellationTokenSource closed = new();
    List<Repository> shown = [];
    /// <summary>Bumped by every change of what's asked for: an answer that comes late is dropped.</summary>
    int asked;
    bool userPickedSource;
    /// <summary>This PC's memory, once its cards are known: models are marked by it. Null: no marks yet.</summary>
    PcMemory? pc;

    public ModelsWindow()
    {
        Title = L.T("Get models") + " — LLMTray";
        SystemBackdrop = new MicaBackdrop();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));

        scopes.Items.Add(ours);
        scopes.Items.Add(everyone);
        scopes.SelectedItem = ours;
        sources.Items.Add("Hugging Face");
        sources.Items.Add("Kaggle");
        sources.SelectedIndex = App.Current.Settings.DownloadSource == DownloadSource.Kaggle ? 1 : 0;
        AutomationProperties.SetName(sources, L.T("Source"));
        nothing.Children.Add(note);
        nothing.Children.Add(elsewhere);

        var top = new Grid { ColumnSpacing = 10 };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.Children.Add(scopes);
        Grid.SetColumn(sources, 1);
        top.Children.Add(sources);
        var head = new StackPanel { Spacing = 8, Padding = new Thickness(16, 10, 16, 8) };
        foreach (var part in new UIElement[] { top, search, facts, reach }) head.Children.Add(part);

        var inside = new Grid();
        inside.Children.Add(list);
        inside.Children.Add(nothing);
        busy.VerticalAlignment = VerticalAlignment.Top;
        inside.Children.Add(busy);
        var frame = new Border
        {
            Child = inside,
            Margin = new Thickness(16, 0, 16, 16),
            CornerRadius = new CornerRadius(8),
            Background = Ui.CardBackground,
            BorderBrush = Ui.Stroke,
            BorderThickness = new Thickness(1),
        };
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(head);
        Grid.SetRow(frame, 1);
        root.Children.Add(frame);
        Content = root;
        Ui.Place(this, "models", () => Ui.Center(this, 820, 720, 560, 420));

        scopes.SelectionChanged += (_, _) =>
        {
            Show([], null);
            Ask();
        };
        sources.DropDownOpened += (_, _) => userPickedSource = true;
        sources.KeyDown += (_, _) => userPickedSource = true;
        sources.SelectionChanged += (_, _) =>
        {
            App.Current.SetDownloadSource(Source);
            RenderReach();
            // The other source's hits aren't this one's: nothing of them is left to press while the new ones come.
            Show([], null);
            Ask();
        };
        search.TextChanged += (_, _) => Ask(typing: true);
        search.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            e.Handled = true;
            Ask(entered: true);
        };
        elsewhere.Click += (_, _) => scopes.SelectedItem = everyone;

        App.Current.DownloadsChanged += OnDownloads;
        App.Current.ModelsChanged += OnModels;
        // Back from Explorer, where files may have been deleted: the free space is looked at again.
        Activated += (_, e) =>
        {
            if (e.WindowActivationState != WindowActivationState.Deactivated && !IsClosed)
            {
                OnModels();
                // Or from Settings, where models may run on another card now.
                if (pc is not null) _ = LookAtPcAsync();
            }
        };
        AppWindow.Closing += (_, _) =>
        {
            if (!App.Current.Quitting) Ui.RememberPlace(this, "models");
        };
        Closed += (_, _) =>
        {
            closed.Cancel();
            App.Current.DownloadsChanged -= OnDownloads;
            App.Current.ModelsChanged -= OnModels;
        };
        RenderReach();
        RenderFacts();
        Ask();
        _ = CheckReachAsync();
        _ = LookAtPcAsync();
    }

    /// <summary>Marks every model by this PC's memory, and puts the recommended one first.</summary>
    async Task LookAtPcAsync()
    {
        try
        {
            var found = await App.Current.PcMemoryAsync();
            if (IsClosed || found == pc) return;
            pc = found;
            foreach (var row in published.Values.SelectMany(r => r).Concat(shown).Distinct()) row.RenderFit();
            // In "All models" nothing is ordered by it.
            if (scopes.SelectedItem == ours) Ask();
        }
        catch (Exception)
        {
            // Unknown: the models stay unmarked.
        }
    }

    /// <summary>The setup wizard's pick for this PC, on this source; null while its memory isn't known.</summary>
    FeaturedModel? Recommended(DownloadSource kind) => pc is not { } known ? null
        : SetupWizard.Picks(FeaturedModels.All, Math.Max(known.System, known.LargestCard), kind).FirstOrDefault(p => p.Fit == SetupWizard.Fit.Recommended)?.Model;

    /// <summary>The recommended one first; the rest as they were.</summary>
    List<Repository> RecommendedFirst(List<Repository> rows, DownloadSource kind)
    {
        var pick = Recommended(kind);
        return pick is null ? rows : [.. rows.OrderBy(r => r.Featured == pick ? 0 : 1)];
    }

    DownloadSource Source => sources.SelectedIndex == 1 ? DownloadSource.Kaggle : DownloadSource.HuggingFace;

    bool IsClosed => closed.IsCancellationRequested;

    void OnDownloads(DownloadState state)
    {
        foreach (var row in shown) row.Update(state, disk: false);
    }

    /// <summary>The models folder changed: a download that ended, a model deleted, another folder.</summary>
    void OnModels()
    {
        RenderFacts();
        foreach (var row in shown) row.Update(App.Current.Downloads.State, disk: true);
    }

    void RenderFacts()
    {
        // Said, since nobody can tell otherwise: whatever is listed or found here is GGUF.
        var text = L.T("Only GGUF models are listed: the format LLMTray runs.");
        if (Free() is long free) text += "  ·  " + L.F("Free on disk: {0} · your models: {1}", Ui.Size(free), Ui.Size(App.Current.Library.Current.Models.Sum(m => m.SizeBytes)));
        facts.Text = text;
    }

    static long? Free()
    {
        try
        {
            return Path.GetPathRoot(Path.GetFullPath(App.Current.ModelsFolder)) is { } root ? new DriveInfo(root).AvailableFreeSpace : null;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    async Task CheckReachAsync()
    {
        try
        {
            var hf = App.Current.Sources[DownloadSource.HuggingFace].IsReachableAsync(closed.Token);
            var kaggle = App.Current.Sources[DownloadSource.Kaggle].IsReachableAsync(closed.Token);
            reachable[DownloadSource.HuggingFace] = await hf;
            reachable[DownloadSource.Kaggle] = await kaggle;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (IsClosed) return;
        // The chosen source is blocked here and the other isn't: switch, unless the user has picked one in this window.
        var other = Source == DownloadSource.HuggingFace ? DownloadSource.Kaggle : DownloadSource.HuggingFace;
        if (!userPickedSource && reachable[Source] == false && reachable[other] == true) sources.SelectedIndex = other == DownloadSource.Kaggle ? 1 : 0;
        RenderReach();
    }

    /// <summary>Only what's wrong: a source that can be reached needs no line.</summary>
    void RenderReach()
    {
        var blocked = new[] { (DownloadSource.HuggingFace, "Hugging Face"), (DownloadSource.Kaggle, "Kaggle") }
            .Where(s => reachable.GetValueOrDefault(s.Item1) == false).Select(s => L.F("{0}: not reachable from this network.", s.Item2)).ToList();
        reach.Text = string.Join(" ", blocked);
        reach.Visibility = blocked.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>What the scope, the source and the words ask for now.</summary>
    void Ask(bool typing = false, bool entered = false) => _ = AskAsync(typing, entered);

    async Task AskAsync(bool typing, bool entered)
    {
        var mine = ++asked;
        var kind = Source;
        var words = search.Text.Trim();
        search.PlaceholderText = scopes.SelectedItem == ours ? L.T("Search our models") : L.T("Search by name or owner, or type a full repository name");
        try
        {
            if (scopes.SelectedItem == ours) await ShowOursAsync(mine, kind, words);
            else await FindAsync(mine, kind, words, typing, entered);
        }
        catch (OperationCanceledException) when (IsClosed)
        {
        }
        catch (Exception e)
        {
            // Every failure is shown here, never thrown into the UI thread (which would end the app).
            if (!IsClosed && mine == asked) Show([], e.Message);
        }
        finally
        {
            if (!IsClosed && mine == asked) busy.Visibility = Visibility.Collapsed;
        }
    }

    async Task ShowOursAsync(int mine, DownloadSource kind, string words)
    {
        string? problem = null;
        if (!published.TryGetValue(kind, out var rows))
        {
            // The ones the app knows at once (or all there is, when the account can't be asked), then the account's own list.
            var known = FeaturedModels.All.Where(m => m.IsOn(kind)).ToList();
            rows = known.Select(m => new Repository(this, kind, null, m)).ToList();
            Show(Matching(RecommendedFirst(rows, kind), words), null);
            busy.Visibility = Visibility.Visible;
            try
            {
                var hits = await App.Current.Sources[kind].OursAsync(closed.Token);
                if (IsClosed) return;
                var live = hits.Select(h => new Repository(this, kind, h, known.FirstOrDefault(m => m.Is(kind, h.Repository)))).ToList();
                // Newest first; what this version can't run goes under what it can.
                rows = [.. live.Where(r => r.Runs), .. rows.Where(r => !live.Any(l => l.Featured == r.Featured)), .. live.Where(r => !r.Runs)];
                // Asked twice (typed while the first was on its way): the first answer's rows stay, with what was opened in them.
                if (!published.TryAdd(kind, rows)) rows = published[kind];
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                problem = e.Message;
            }
            // Typed or switched meanwhile: that one shows them.
            if (mine != asked || IsClosed) return;
        }
        var match = Matching(RecommendedFirst(rows, kind), words);
        Show(match, match.Count == 0 ? problem ?? L.T("Nothing matches.") : null, offerEveryone: match.Count == 0 && words.Length > 0);
        if (problem is not null && match.Count > 0)
        {
            reach.Text = problem;
            reach.Visibility = Visibility.Visible;
        }
        // A model with one file is downloaded from its row: which it is, and its size, only the files say.
        foreach (var row in published.GetValueOrDefault(kind) ?? [])
        {
            if (mine != asked || IsClosed) return;
            if (row is { Runs: true, Featured: null }) await row.ListAsync();
        }
    }

    static List<Repository> Matching(List<Repository> rows, string words)
    {
        var each = words.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return rows.Where(r => each.All(w => r.Words.Contains(w, StringComparison.CurrentCultureIgnoreCase))).ToList();
    }

    async Task FindAsync(int mine, DownloadSource kind, string words, bool typing, bool entered)
    {
        if (words.Length < 2)
        {
            Show([], L.T("Type a model's name, an owner, or owner/name."));
            return;
        }
        // A moment after typing stops, not at every key.
        if (typing) await Task.Delay(400, closed.Token);
        if (mine != asked) return;
        busy.Visibility = Visibility.Visible;
        nothing.Visibility = Visibility.Collapsed;
        var source = App.Current.Sources[kind];
        var named = IsName(source, words);
        // A Kaggle handle or an HF revision is one exact repository, which a search would answer with its other versions.
        var exact = named && (kind == DownloadSource.Kaggle || words.Contains('@'));
        var hits = exact ? [] : (await source.SearchAsync(words, closed.Token)).ToList();
        if (mine != asked || IsClosed) return;
        // A full name that wasn't found (a repository without the GGUF tag) can still be listed: when nothing else was, or on Enter.
        if (named && (hits.Count == 0 || (entered && !hits.Any(h => string.Equals(h.Repository, words, StringComparison.OrdinalIgnoreCase)))))
        {
            hits.Insert(0, new SearchHit(words, words, null));
        }
        var rows = hits.Select(h => new Repository(this, kind, h, exact ? null : FeaturedModels.All.FirstOrDefault(m => m.Is(kind, h.Repository)))).ToList();
        Show(rows, rows.Count == 0 ? L.T("No GGUF models found. A full repository name can still be listed.") : null);
    }

    static bool IsName(IModelSource source, string words)
    {
        try
        {
            return !words.Contains(' ') && source.LocalFolder(words).Length > 0;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    void Show(List<Repository> rows, string? message, bool offerEveryone = false)
    {
        note.Text = message ?? "";
        elsewhere.Visibility = offerEveryone ? Visibility.Visible : Visibility.Collapsed;
        nothing.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        if (rows.SequenceEqual(shown)) return;
        shown = rows;
        list.Items.Clear();
        foreach (var row in rows)
        {
            row.Update(App.Current.Downloads.State, disk: true);
            list.Items.Add(row.Item);
        }
    }

    /// <summary>CI's photographs (Screenshots): our models, one's files opened, a search; live, against the source the app is set to.</summary>
    internal async Task ScreenshotsAsync(string folder, Func<UIElement, string, Task> save)
    {
        async Task Until(Func<bool> ready)
        {
            for (var i = 0; i < 120 && !ready(); i++) await Task.Delay(250);
            await Task.Delay(700);
        }
        await Until(() => published.TryGetValue(Source, out var rows) && rows.All(r => !r.Runs || r.Featured is not null || r.IsListed));
        await save(Content, Path.Combine(folder, "models-ours.png"));
        if (shown.FirstOrDefault(r => r.HasChoices) is { } many)
        {
            await many.OpenAsync();
            await Until(() => true);
            await save(Content, Path.Combine(folder, "models-files.png"));
        }
        search.Text = "lfm3";
        await Until(() => true);
        await save(Content, Path.Combine(folder, "models-ours-search.png"));
        scopes.SelectedItem = everyone;
        await Until(() => shown.Count > 0 && shown.Any(r => r.Featured is null && published.GetValueOrDefault(Source)?.Contains(r) != true));
        await save(Content, Path.Combine(folder, "models-search.png"));
    }

    /// <summary>One repository in the list: its name, what's known of it, and its models to download.</summary>
    sealed class Repository
    {
        readonly ModelsWindow window;
        readonly DownloadSource kind;
        readonly string name;
        readonly bool isOurs;
        readonly Grid head = new() { ColumnSpacing = 12 };
        readonly TextBlock about = Ui.Caption("");
        readonly StackPanel marks = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
        readonly List<(FitMark Mark, long Size)> choiceMarks = [];
        /// <summary>The size its row is marked by: the model's, or its smallest build's.</summary>
        long size;
        readonly StackPanel files = new() { Spacing = 6, Margin = new Thickness(12, 8, 0, 4), Visibility = Visibility.Collapsed };
        readonly CheckBox projector = new() { Content = L.T("Also download the vision projector (mmproj)"), IsChecked = true };
        readonly Button open = new();
        readonly List<Download> downloads = [];
        readonly string facts;
        string? architecture;
        Task? listing;

        public Repository(ModelsWindow window, DownloadSource kind, SearchHit? hit, FeaturedModel? featured)
        {
            this.window = window;
            this.kind = kind;
            Featured = featured;
            name = hit?.Repository ?? featured!.Repository(kind).Split('@')[0];
            architecture = hit?.Architecture;
            isOurs = Publisher.IsOurs(kind, name);
            var title = featured?.Title ?? (isOurs ? Publisher.ShortTitle(kind, hit!) : hit!.Title);
            Words = $"{title} {name}";

            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            line.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            if (isOurs) line.Children.Add(Ours());
            line.Children.Add(marks);
            var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(line);
            text.Children.Add(about);
            var said = new List<string>();
            if (featured is not null)
            {
                said.Add(Ui.Size(featured.TotalSize));
                size = featured.TotalSize;
                said.Add(L.F("{0} License: {1}.", L.T(featured.Note), featured.License));
            }
            if (hit?.Downloads is long n) said.Add(L.F("{0} downloads", n.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)));
            facts = string.Join(" · ", said);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.Children.Add(text);
            Grid.SetColumn(actions, 1);
            head.Children.Add(actions);
            Actions = actions;
            if (featured is not null)
            {
                Add(actions, new Download(window, () => Wanted(featured), token => featured.JobAsync(App.Current.Sources[kind], App.Current.ModelsFolder, token)));
            }
            open.Content = L.T("List files");
            open.Click += (_, _) => _ = ToggleAsync();
            actions.Children.Add(open);
            projector.Click += (_, _) => Update(App.Current.Downloads.State, disk: true);

            var all = new StackPanel { Padding = new Thickness(4, 10, 4, 10) };
            all.Children.Add(head);
            all.Children.Add(files);
            Item = new ListViewItem { Content = all, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(Item, title);
            RenderAbout();
            RenderFit();
        }

        StackPanel Actions { get; }
        public FeaturedModel? Featured { get; }
        public ListViewItem Item { get; }
        /// <summary>What a search among our models looks in.</summary>
        public string Words { get; }
        public bool Runs => ChatModels.Runs(architecture);
        public bool IsListed => listing?.IsCompleted == true;
        public bool HasChoices => Runs && Featured is null && IsListed && downloads.Count > 1;

        void Add(Panel to, Download download)
        {
            downloads.Add(download);
            to.Children.Add(download.Element);
            download.Update(App.Current.Downloads.State, disk: true);
        }

        void RenderAbout(string? also = null)
        {
            // Said before gigabytes are downloaded for nothing.
            about.Text = Runs ? string.Join(" · ", new[] { also, facts }.Where(t => !string.IsNullOrEmpty(t)))
                : L.T("Needs a newer LLMTray: the llama.cpp in this one doesn't know this model yet.");
            about.Foreground = Runs ? Ui.Secondary : Ui.Orange;
            about.Visibility = about.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (Runs) return;
            Actions.Visibility = Visibility.Collapsed;
            files.Visibility = Visibility.Collapsed;
        }

        /// <summary>How it fits this PC, and whether it's the one for it: once the PC's memory and the model's size are known.</summary>
        public void RenderFit()
        {
            marks.Children.Clear();
            if (window.pc is not { } pc || !Runs) return;
            if (Featured is not null && Featured == window.Recommended(kind)) marks.Children.Add(Ui.Caption(L.T("Recommended for this PC"), Ui.Accent));
            if (size > 0)
            {
                var mark = new FitMark();
                mark.Show(ModelFit.Of(size, pc, Featured?.MinMemoryGB ?? 0));
                marks.Children.Add(mark.Element);
            }
            foreach (var (mark, bytes) in choiceMarks) mark.Show(ModelFit.Of(bytes, pc, bytes == Featured?.TotalSize ? Featured.MinMemoryGB : 0));
        }

        public void Update(DownloadState state, bool disk)
        {
            foreach (var download in downloads) download.Update(state, disk);
        }

        Task ToggleAsync()
        {
            if (files.Visibility == Visibility.Collapsed) return OpenAsync();
            files.Visibility = Visibility.Collapsed;
            return Task.CompletedTask;
        }

        public Task OpenAsync()
        {
            files.Visibility = Visibility.Visible;
            return ListAsync();
        }

        /// <summary>Its models, asked once; again after a failure.</summary>
        public Task ListAsync() => listing ??= ReadAsync();

        async Task ReadAsync()
        {
            files.Children.Clear();
            files.Children.Add(Ui.Caption(L.T("Listing files…")));
            try
            {
                var source = App.Current.Sources[kind];
                // Pinned first: the files listed are the files downloaded.
                var pinned = await source.PinAsync(name, window.closed.Token);
                var remote = await source.ListAsync(pinned, window.closed.Token);
                var choices = ModelChoice.Of(remote, isOurs);
                // Kaggle doesn't say what a file is: its own first bytes do.
                if (architecture is null && choices.Count > 0) architecture = await source.ArchitectureAsync(pinned, choices[0].Parts[0].Name, window.closed.Token);
                if (window.IsClosed) return;
                files.Children.Clear();
                choiceMarks.Clear();
                RenderAbout();
                if (Runs)
                {
                    Render(source, pinned, remote, choices);
                    // With the projector, as it's downloaded unless that's unchecked.
                    if (Featured is null && choices.Count > 0) size = choices.Min(c => c.Size) + (ModelChoice.Projector(remote)?.Size ?? 0);
                }
                RenderFit();
            }
            catch (OperationCanceledException) when (window.IsClosed)
            {
            }
            catch (Exception e)
            {
                if (window.IsClosed) return;
                listing = null;
                files.Children.Clear();
                files.Children.Add(Ui.Caption(e.Message, Ui.Red));
            }
        }

        void Render(IModelSource source, string pinned, IReadOnlyList<RemoteFile> remote, IReadOnlyList<ModelChoice> choices)
        {
            if (choices.Count == 0)
            {
                files.Children.Add(Ui.Caption(L.T("No GGUF models in this repository.")));
                return;
            }
            // A model of ours has one folder, whichever source it comes from.
            var folder = Featured?.Folder ?? source.LocalFolder(pinned);
            var eyes = ModelChoice.Projector(remote);
            Download Of(ModelChoice choice)
            {
                IReadOnlyList<RemoteFile> Files() => eyes is not null && projector.IsChecked == true ? [.. choice.Parts, eyes] : choice.Parts;
                return new Download(window, () => Files().Select(f => (FeaturedModel.Inside(App.Current.ModelsFolder, Path.Combine(folder, f.Name)), f.Size)).ToList(), async token =>
                {
                    var root = App.Current.ModelsFolder;
                    var items = new List<DownloadItem>();
                    foreach (var f in Files())
                    {
                        var path = FeaturedModel.Inside(root, Path.Combine(folder, f.Name));
                        // Kaggle gives no hash for the downloader to know a file by, so it would fetch again what is here:
                        // the weights when only the projector failed, or the projector its other builds share (or bring now).
                        if (f.Sha256 is null && (Download.IsHere([(path, f.Size)]) || (ReferenceEquals(f, eyes) && App.Current.Downloads.Find(path) is not null))) continue;
                        var url = await source.FileUrlAsync(pinned, f.Name, token);
                        items.Add(new DownloadItem(url, path, f.Size > 0 ? f.Size : null, f.Sha256, $"{pinned}/{f.Name}"));
                    }
                    return new DownloadJob(choice.Name, items);
                });
            }
            if (Featured is null && choices.Count == 1)
            {
                // Nothing to choose: downloaded from the row itself. Only its projector can be left out.
                if (eyes is null)
                {
                    open.Visibility = Visibility.Collapsed;
                    files.Visibility = Visibility.Collapsed;
                }
                else
                {
                    files.Children.Add(projector);
                }
                RenderAbout(Ui.Size(choices[0].Size + (eyes?.Size ?? 0)));
                Add(Actions, Of(choices[0]));
                return;
            }
            if (Featured is null) RenderAbout($"{Ui.Size(choices[0].Size)} – {Ui.Size(choices[^1].Size)}");
            foreach (var choice in choices)
            {
                var row = new Grid { ColumnSpacing = 12 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var parts = choice.Parts.Count > 1 ? "  ·  " + L.F("Parts: {0}", choice.Parts.Count) : "";
                var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                text.Children.Add(new TextBlock { Text = choice.Name, TextWrapping = TextWrapping.Wrap });
                var fit = new FitMark();
                choiceMarks.Add((fit, choice.Size + (eyes?.Size ?? 0)));
                text.Children.Add(Ui.Horizontal(Ui.Caption(Ui.Size(choice.Size) + parts), fit.Element));
                row.Children.Add(text);
                var cell = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(cell, 1);
                row.Children.Add(cell);
                Add(cell, Of(choice));
                files.Children.Add(row);
            }
            if (eyes is not null) files.Children.Add(projector);
        }

        static List<(string, long)> Wanted(FeaturedModel model) =>
            (model.Projector is { } p ? new[] { model.File, p } : [model.File])
                .Select(f => (FeaturedModel.Inside(App.Current.ModelsFolder, Path.Combine(model.Folder, f.Name)), f.Size)).ToList();

        /// <summary>The mark of a model LLMTray's makers published (Mac: checkmark.seal.fill).</summary>
        static FontIcon Ours()
        {
            var mark = new FontIcon { Glyph = "\uE930", FontSize = 13, Foreground = Ui.Accent, VerticalAlignment = VerticalAlignment.Center };
            var text = L.T("Published by IPSupport, the makers of LLMTray");
            ToolTipService.SetToolTip(mark, text);
            AutomationProperties.SetName(mark, text);
            return mark;
        }
    }

    /// <summary>A dot and a word: how a model fits this PC (Mac: the coloured dot). Empty until it's known.</summary>
    sealed class FitMark
    {
        readonly Microsoft.UI.Xaml.Shapes.Ellipse dot = new() { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };
        readonly TextBlock word = Ui.Caption("");

        public FitMark()
        {
            word.TextWrapping = TextWrapping.NoWrap;
            Element.Children.Add(dot);
            Element.Children.Add(word);
        }

        public StackPanel Element { get; } = new() { Orientation = Orientation.Horizontal, Spacing = 5, Visibility = Visibility.Collapsed };

        public void Show(ModelFitLevel level)
        {
            var (text, help, color) = level switch
            {
                ModelFitLevel.Fits => (L.T("Fits"), L.T("Fits this PC comfortably."), Ui.Green),
                ModelFitLevel.Tight => (L.T("Tight"), L.T("Fits, but close other apps: it may leave little room for a long context."), Ui.Orange),
                _ => (L.T("Too big"), L.T("Bigger than this PC's memory holds: it may not load, or answer very slowly."), Ui.Red),
            };
            dot.Fill = color;
            word.Text = text;
            word.Foreground = color;
            ToolTipService.SetToolTip(Element, help);
            Element.Visibility = Visibility.Visible;
        }
    }

    /// <summary>One model's download: its button, then its progress with Cancel, then that it's here.</summary>
    sealed class Download
    {
        enum State { Offered, Starting, Waiting, Coming, Here, TooBig }

        readonly ModelsWindow window;
        readonly Func<IReadOnlyList<(string Path, long Size)>> files;
        readonly Func<CancellationToken, Task<DownloadJob>> build;
        readonly ProgressBar bar = new() { Width = 110, VerticalAlignment = VerticalAlignment.Center };
        readonly TextBlock percent = new() { FontSize = 12, MinWidth = 34, Foreground = Ui.Secondary, VerticalAlignment = VerticalAlignment.Center };
        readonly StackPanel line = new() { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        readonly TextBlock problem = Ui.Caption("", Ui.Red);
        State? state;
        DownloadJob? job;
        bool starting;

        public Download(ModelsWindow window, Func<IReadOnlyList<(string Path, long Size)>> files, Func<CancellationToken, Task<DownloadJob>> build)
        {
            this.window = window;
            this.files = files;
            this.build = build;
            problem.MaxWidth = 260;
            problem.Visibility = Visibility.Collapsed;
            Element.Children.Add(line);
            Element.Children.Add(problem);
        }

        public StackPanel Element { get; } = new() { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };

        /// <summary>Called four times a second while anything downloads: the disk is looked at only when asked, or when this one's download began or ended.</summary>
        public void Update(DownloadState now, bool disk)
        {
            try
            {
                var wanted = files();
                var found = App.Current.Downloads.Find(wanted[0].Path);
                var changed = !ReferenceEquals(found, job);
                var ended = changed && found is null ? job : null;
                job = found;
                if (found is not null)
                {
                    var coming = ReferenceEquals(now.Current, found);
                    Render(coming ? State.Coming : State.Waiting);
                    if (!coming) return;
                    bar.IsIndeterminate = now.Total is not > 0;
                    if (now.Total is long total and > 0)
                    {
                        bar.Value = 100.0 * now.Received / total;
                        percent.Text = $"{100 * now.Received / total}%";
                    }
                    return;
                }
                if (ended is not null && ReferenceEquals(now.LastFailed, ended)) Say(now.LastError);
                if (!changed && !disk && state is not null) return;
                Render(starting ? State.Starting : IsHere(wanted) ? State.Here : Free() is long free && Needed(wanted) > free ? State.TooBig : State.Offered);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or DownloadException or ArgumentException)
            {
                Say(e.Message);
            }
        }

        void Say(string? text)
        {
            problem.Text = text ?? "";
            problem.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>Made again only when what it is changes: a press never lands on a button being replaced.</summary>
        void Render(State next)
        {
            if (state == next) return;
            state = next;
            if (next is State.Waiting or State.Coming or State.Here) Say(null);
            line.Children.Clear();
            switch (next)
            {
                case State.Offered:
                    line.Children.Add(Ui.Button(L.T("Download"), () => _ = StartAsync()));
                    break;
                case State.Starting:
                    var pressed = Ui.Button(L.T("Download"), () => { });
                    pressed.IsEnabled = false;
                    line.Children.Add(pressed);
                    break;
                case State.Waiting:
                    line.Children.Add(Ui.Value(L.T("Waiting")));
                    line.Children.Add(Ui.Button(L.T("Cancel"), Cancel));
                    break;
                case State.Coming:
                    percent.Text = "";
                    line.Children.Add(bar);
                    line.Children.Add(percent);
                    line.Children.Add(Ui.Button(L.T("Cancel"), Cancel));
                    break;
                case State.Here:
                    line.Children.Add(new TextBlock { Text = L.T("Downloaded"), Foreground = Ui.Green, VerticalAlignment = VerticalAlignment.Center });
                    break;
                case State.TooBig:
                    var big = Ui.Caption(L.T("Not enough free disk space for this model."), Ui.Red);
                    big.MaxWidth = 200;
                    line.Children.Add(big);
                    break;
            }
        }

        void Cancel()
        {
            if (job is { } running) App.Current.Downloads.Cancel(running);
        }

        async Task StartAsync()
        {
            if (starting) return;
            starting = true;
            Say(null);
            Render(State.Starting);
            string? failure = null;
            try
            {
                // Building the addresses is quick; bounded anyway. Not ended by closing the window: the download was asked for.
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                var next = await build(timeout.Token);
                var wanted = next.Items.Select(i => (i.Destination, i.Size ?? 0)).ToList();
                // As it is now, with what waits before it: the space may have gone since the row was drawn.
                // Only what goes to the same drive: the models folder may have been moved since those were queued.
                var drive = Path.GetPathRoot(Path.GetFullPath(App.Current.ModelsFolder));
                var before = App.Current.Downloads.Jobs.Sum(j => Needed(j.Items.Where(i => string.Equals(Path.GetPathRoot(i.Destination), drive, StringComparison.OrdinalIgnoreCase))
                    .Select(i => (i.Destination, i.Size ?? 0)).ToList()));
                if (Free() - before is long free && Needed(wanted) is var need && need > free)
                {
                    failure = L.F("Not enough disk space: {0} more needed, {1} free.", Ui.Size(need), Ui.Size(Math.Max(0, free)));
                }
                else if (wanted.Count > 0 && App.Current.Downloads.Find(wanted[0].Destination) is null)
                {
                    App.Current.Downloads.Enqueue(next);
                }
            }
            catch (Exception e)
            {
                failure = e.Message;
            }
            starting = false;
            if (window.IsClosed) return;
            Update(App.Current.Downloads.State, disk: true);
            if (failure is not null) Say(failure);
        }

        internal static bool IsHere(IReadOnlyList<(string Path, long Size)> wanted) =>
            wanted.All(f => new FileInfo(f.Path) is { Exists: true } info && (f.Size <= 0 || info.Length == f.Size));

        /// <summary>Bytes still to come: files already here and partial files count as had.</summary>
        static long Needed(IReadOnlyList<(string Path, long Size)> wanted) => wanted.Sum(f =>
        {
            if (new FileInfo(f.Path) is { Exists: true } whole && whole.Length == f.Size) return 0L;
            return new FileInfo(f.Path + ".part") is { Exists: true } part ? Math.Max(0, f.Size - part.Length) : f.Size;
        });
    }
}
