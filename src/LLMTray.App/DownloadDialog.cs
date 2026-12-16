using System.Text.RegularExpressions;
using LLMTray.Core.Downloads;
using LLMTray.Core.Setup;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMTray.App;

/// <summary>
/// "Get models": our models, pinned per source, or any repository's GGUF
/// files. Hugging Face or Kaggle, since some networks reach only one.
/// </summary>
sealed partial class DownloadDialog : ContentDialog
{
    readonly RadioButtons sources = new() { MaxColumns = 2 };
    readonly TextBlock reach = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    readonly ListView featured = new() { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 300 };
    readonly TextBox repository = new() { PlaceholderText = L.T("Search by name or owner, or type a full repository name") };
    /// <summary>What the field's words find (GGUF repositories only); picking one lists its files.</summary>
    readonly ListView found = new() { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 220, Visibility = Visibility.Collapsed };
    readonly Button list = new() { Content = L.T("List files") };
    readonly ListView files = new() { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 200 };
    readonly CheckBox projector = new() { Content = L.T("Also download the vision projector (mmproj)"), IsChecked = true, Visibility = Visibility.Collapsed };
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    readonly Expander other;
    readonly StackPanel panel = new() { Spacing = 10, MinWidth = 560 };
    readonly Dictionary<DownloadSource, bool?> reachable = new() { [DownloadSource.HuggingFace] = null, [DownloadSource.Kaggle] = null };
    /// <summary>Cancelled when the dialog closes: nothing it started touches it afterwards.</summary>
    readonly CancellationTokenSource closed = new();
    /// <summary>Bumped by every listing and every change that makes a listing stale.</summary>
    int generation;
    /// <summary>Bumped by every keystroke and every listing: a search answering late is dropped.</summary>
    int searches;
    /// <summary>The text a pick put in the field: its change (raised later) neither searches nor drops the listing.</summary>
    string? picked;
    bool userPickedSource;
    Listing? listing;

    /// <summary>What the featured list's marks were drawn from.</summary>
    string? followed;

    /// <summary>Which featured models run or wait, and the last result: a queue changed twice between two looks still differs.</summary>
    static string FollowKey(DownloadState d) =>
        string.Concat(FeaturedModels.All.Select(m => App.Current.Downloads.Has(m.Title) ? '1' : '0')) + $"|{d.LastDone}|{d.LastError}";

    /// <summary>A repository's files, pinned to the version they were listed at.</summary>
    sealed record Listing(DownloadSource Source, string Pinned, IReadOnlyList<RemoteFile> Files);

    /// <summary>One model in a listing: its file, or all shards of a split model.</summary>
    sealed record ModelChoice(string Name, IReadOnlyList<RemoteFile> Parts)
    {
        public long Size => Parts.Sum(p => p.Size);
    }

    public DownloadDialog()
    {
        Title = L.T("Get models");
        PrimaryButtonText = L.T("Download");
        CloseButtonText = L.T("Cancel");
        DefaultButton = ContentDialogButton.Primary;
        IsPrimaryButtonEnabled = false;
        Resources["ContentDialogMaxWidth"] = 720.0;

        sources.Items.Add("Hugging Face");
        sources.Items.Add("Kaggle");
        sources.SelectedIndex = App.Current.Settings.DownloadSource == DownloadSource.Kaggle ? 1 : 0;
        sources.SelectionChanged += (_, _) =>
        {
            App.Current.SetDownloadSource(Source);
            ResetCustom();
            RenderFeatured();
            RenderReach();
            // The other source's hits aren't this one's repositories.
            found.Items.Clear();
            found.Visibility = Visibility.Collapsed;
            _ = Guard(SearchSoonAsync);
        };
        sources.PointerPressed += (_, _) => userPickedSource = true;
        sources.KeyDown += (_, _) => userPickedSource = true;

        repository.TextChanged += (_, _) =>
        {
            if (picked is not null && repository.Text == picked) return;
            picked = null;
            ResetCustom();
            // Hits of the words before aren't picked by mistake while the new ones come.
            found.Visibility = Visibility.Collapsed;
            _ = Guard(SearchSoonAsync);
        };
        found.SelectionChanged += async (_, _) =>
        {
            if ((found.SelectedItem as ListViewItem)?.Tag is not (DownloadSource from, SearchHit hit) || from != Source) return;
            picked = hit.Repository;
            repository.Text = hit.Repository;
            found.Visibility = Visibility.Collapsed;
            await Guard(ListFilesAsync);
        };
        list.Click += async (_, _) => await Guard(ListFilesAsync);
        // Enter in the repository's field lists its files, as the button beside it does (it went to Download).
        repository.KeyDown += async (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            e.Handled = true;
            if (list.IsEnabled) await Guard(ListFilesAsync);
        };
        var repoRow = new Grid { ColumnSpacing = 8 };
        repoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        repoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        repoRow.Children.Add(repository);
        Grid.SetColumn(list, 1);
        repoRow.Children.Add(list);

        var custom = new StackPanel { Spacing = 8 };
        custom.Children.Add(repoRow);
        custom.Children.Add(found);
        custom.Children.Add(files);
        custom.Children.Add(projector);
        other = new Expander
        {
            Header = L.T("Another repository"),
            Content = custom,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };

        featured.SelectionChanged += (_, _) =>
        {
            if (featured.SelectedItem is not null) files.SelectedItem = null;
            UpdatePrimary();
        };
        files.SelectionChanged += (_, _) =>
        {
            if (files.SelectedItem is not null) featured.SelectedItem = null;
            UpdatePrimary();
        };

        panel.Children.Add(new TextBlock { Text = L.T("Source") });
        panel.Children.Add(sources);
        panel.Children.Add(reach);
        panel.Children.Add(new TextBlock { Text = L.T("Our models"), Margin = new Thickness(0, 6, 0, 0) });
        panel.Children.Add(featured);
        panel.Children.Add(other);
        panel.Children.Add(status);
        Content = new ScrollViewer { Content = panel };

        PrimaryButtonClick += OnDownload;
        Closed += (_, _) => closed.Cancel();
        // The marks follow the downloads while it's open: one that ends, fails or starts changes its row.
        void Follow(DownloadState d)
        {
            var key = FollowKey(d);
            if (key == followed) return;
            followed = key;
            var selected = (featured.SelectedItem as ListViewItem)?.Tag as FeaturedModel;
            RenderFeatured();
            if (selected is not null)
            {
                featured.SelectedItem = featured.Items.OfType<ListViewItem>().FirstOrDefault(i => ReferenceEquals(i.Tag, selected) && i.IsEnabled);
            }
        }
        followed = FollowKey(App.Current.Downloads.State);
        App.Current.DownloadsChanged += Follow;
        Closed += (_, _) => App.Current.DownloadsChanged -= Follow;
        RenderFeatured();
        RenderReach();
        Opened += async (_, _) => await Guard(CheckReachAsync);
    }

    DownloadSource Source => sources.SelectedIndex == 1 ? DownloadSource.Kaggle : DownloadSource.HuggingFace;

    /// <summary>CI's photograph of a search (Screenshots): Another repository open, an owner's name typed once the field is on screen, what it finds.</summary>
    internal async Task SearchScreenshotAsync(string words, string path, Func<UIElement, string, Task> save)
    {
        other.IsExpanded = true;
        await Task.Delay(800);
        repository.Text = words;
        for (var i = 0; i < 200 && found.Items.Count == 0 && status.Text.Length == 0; i++) await Task.Delay(250);
        await Task.Delay(500);
        await save(panel, path);
    }

    /// <summary>
    /// Every async handler goes through here: a failure is shown in the
    /// dialog, never thrown into the UI thread (which would end the app).
    /// </summary>
    async Task Guard(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (closed.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            if (!closed.IsCancellationRequested) status.Text = e.Message;
        }
    }

    async Task CheckReachAsync()
    {
        var hf = App.Current.Sources[DownloadSource.HuggingFace].IsReachableAsync(closed.Token);
        var kaggle = App.Current.Sources[DownloadSource.Kaggle].IsReachableAsync(closed.Token);
        reachable[DownloadSource.HuggingFace] = await hf;
        reachable[DownloadSource.Kaggle] = await kaggle;
        if (closed.IsCancellationRequested) return;
        // The chosen source is blocked here and the other isn't: switch,
        // unless the user has already picked one in this dialog.
        var other = Source == DownloadSource.HuggingFace ? DownloadSource.Kaggle : DownloadSource.HuggingFace;
        if (!userPickedSource && reachable[Source] == false && reachable[other] == true)
        {
            sources.SelectedIndex = other == DownloadSource.Kaggle ? 1 : 0;
        }
        RenderReach();
    }

    void RenderReach()
    {
        // One whole sentence per source and state: translations can reorder them.
        static string Line(string source, bool? ok) => ok switch
        {
            true => L.F("{0}: reachable.", source),
            false => L.F("{0}: not reachable from this network.", source),
            null => L.F("{0}: checking…", source),
        };
        reach.Text = Line("Hugging Face", reachable[DownloadSource.HuggingFace]) + " " + Line("Kaggle", reachable[DownloadSource.Kaggle]);
        repository.PlaceholderText = Source == DownloadSource.Kaggle
            ? L.T("owner/model/gguf/variation (from the Kaggle model's page)")
            : L.T("publisher/repo, a GGUF repository");
    }

    void RenderFeatured()
    {
        featured.Items.Clear();
        var app = App.Current;
        var root = app.ModelsFolder;
        var free = FreeAt(root);
        foreach (var model in FeaturedModels.All)
        {
            var on = model.IsOn(Source);
            // What's already here or on its way says so before Download is pressed (Mac: the same marks).
            var here = SetupWizard.IsDownloaded(model, root);
            var coming = app.Downloads.Has(model.Title);
            var text = new StackPanel { Padding = new Thickness(0, 6, 0, 6) };
            var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            title.Children.Add(new TextBlock { Text = $"{model.Title}   {MainWindow.FormatSize(model.TotalSize)}" });
            if (on && Publisher.IsOurs(Source, model.Repository(Source))) title.Children.Add(Ours());
            if (here || coming)
            {
                title.Children.Add(new TextBlock { Text = here ? L.T("Downloaded") : L.T("Downloading"), FontSize = 12, Foreground = Ui.Green, VerticalAlignment = VerticalAlignment.Center });
            }
            text.Children.Add(title);
            var note = on ? L.F("{0} License: {1}.", L.T(model.Note), model.License) : L.F("Not on {0} yet.", Source == DownloadSource.Kaggle ? "Kaggle" : "Hugging Face");
            text.Children.Add(new TextBlock { Text = note, FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap });
            // Too big for the disk: said in the list, not only after Download. What's still needed counts,
            // not the whole size: a download that stopped halfway resumes.
            var fits = here || free is not long f || StillNeeded(model, root) <= f;
            if (on && !fits) text.Children.Add(Ui.Caption(L.T("Not enough free disk space for this model."), Ui.Red));
            var usable = on && !here && !coming && fits;
            featured.Items.Add(new ListViewItem { Content = text, Tag = model, IsEnabled = usable, Opacity = on ? 1 : 0.5 });
        }
        UpdatePrimary();
    }

    /// <summary>The mark of a model LLMTray's makers published (Mac: checkmark.seal.fill).</summary>
    static FontIcon Ours()
    {
        var mark = new FontIcon { Glyph = "\uE930", FontSize = 13, Foreground = Ui.Accent, VerticalAlignment = VerticalAlignment.Center };
        var text = L.T("Published by IPSupport, the makers of LLMTray");
        ToolTipService.SetToolTip(mark, text);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(mark, text);
        return mark;
    }

    /// <summary>What a featured model still needs on the disk: its files' sizes, less what's here of them.</summary>
    static long StillNeeded(FeaturedModel model, string root) =>
        (model.Projector is { } p ? new[] { model.File, p } : [model.File]).Sum(f =>
        {
            var path = FeaturedModel.Inside(root, Path.Combine(model.Folder, f.Name));
            if (File.Exists(path) && new FileInfo(path).Length == f.Size) return 0L;
            var part = path + ".part";
            return File.Exists(part) ? Math.Max(0, f.Size - new FileInfo(part).Length) : f.Size;
        });

    static long? FreeAt(string folder)
    {
        try
        {
            var path = Path.GetPathRoot(Path.GetFullPath(folder));
            return path is null ? null : new DriveInfo(path).AvailableFreeSpace;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    void ResetCustom()
    {
        generation++;
        files.Items.Clear();
        listing = null;
        projector.Visibility = Visibility.Collapsed;
        list.IsEnabled = true;
        UpdatePrimary();
    }

    /// <summary>The field's words searched a moment after typing stops; two letters at least.</summary>
    async Task SearchSoonAsync()
    {
        var mine = ++searches;
        var query = repository.Text.Trim();
        var kind = Source;
        if (query.Length < 2)
        {
            // Nothing to search: neither the hits nor the message of earlier words stay.
            found.Items.Clear();
            found.Visibility = Visibility.Collapsed;
            status.Text = "";
            return;
        }
        await Task.Delay(400, closed.Token);
        if (mine != searches) return;
        IReadOnlyList<SearchHit> hits;
        try
        {
            hits = await App.Current.Sources[kind].SearchAsync(query, closed.Token);
        }
        catch (Exception) when (mine != searches || repository.Text.Trim() != query)
        {
            // Typed past, or a listing came after it: its failure is nobody's news.
            return;
        }
        // The field's change event comes later than the change: the text itself says whether these hits are still for it.
        if (mine != searches || closed.IsCancellationRequested || repository.Text.Trim() != query) return;
        found.Items.Clear();
        foreach (var hit in hits)
        {
            // Not Kaggle's size: it's every file of the variation together, not the one model a listing offers.
            var about = hit.Downloads is long n ? L.F("{0} downloads", n.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)) : "";
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            line.Children.Add(new TextBlock { Text = hit.Title });
            if (Publisher.IsOurs(kind, hit.Repository)) line.Children.Add(Ours());
            if (about.Length > 0) line.Children.Add(new TextBlock { Text = about, Foreground = Ui.Secondary });
            var item = new ListViewItem { Content = line, Tag = (kind, hit) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item, about.Length == 0 ? hit.Title : $"{hit.Title}, {about}");
            found.Items.Add(item);
        }
        found.Visibility = hits.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        status.Text = hits.Count > 0 ? "" : L.T("No GGUF models found. A full repository name can still be listed.");
    }

    async Task ListFilesAsync()
    {
        var repo = repository.Text.Trim();
        if (repo.Length == 0) return;
        // A search still on its way doesn't cover the listing.
        searches++;
        ResetCustom();
        var mine = generation;
        var kind = Source;
        var source = App.Current.Sources[kind];
        status.Text = L.T("Listing files…");
        list.IsEnabled = false;
        try
        {
            // Pinned first: the files listed are the files downloaded.
            string pinned;
            try
            {
                pinned = await source.PinAsync(repo, closed.Token);
                // A name, not words: the hits of earlier words go (unless the field moved on meanwhile).
                if (mine == generation && repository.Text.Trim() == repo) found.Visibility = Visibility.Collapsed;
            }
            catch (ArgumentException)
            {
                // Words, not a name: searched again (the listing dropped a search on its way); its hits replace the hint.
                _ = Guard(SearchSoonAsync);
                throw new DownloadException(kind == DownloadSource.Kaggle
                    ? L.T("Pick a model from the list, or type its full name: owner/model/gguf/variation.")
                    : L.T("Pick a repository from the list, or type its full name: owner/model."));
            }
            var remote = await source.ListAsync(pinned, closed.Token);
            if (mine != generation || closed.IsCancellationRequested || repository.Text.Trim() != repo) return;
            listing = new Listing(kind, pinned, remote);
        }
        catch (Exception) when (mine != generation || repository.Text.Trim() != repo)
        {
            // Another listing or a change came since: this one's failure isn't shown over it.
            return;
        }
        finally
        {
            if (mine == generation) list.IsEnabled = true;
        }
        var choices = Choices(listing.Files);
        foreach (var choice in choices)
        {
            var parts = choice.Parts.Count > 1 ? "   " + L.F("Parts: {0}", choice.Parts.Count) : "";
            files.Items.Add(new ListViewItem { Content = $"{choice.Name}   {MainWindow.FormatSize(choice.Size)}{parts}", Tag = choice });
        }
        projector.Visibility = listing.Files.Any(f => f.IsGguf && f.IsProjector) ? Visibility.Visible : Visibility.Collapsed;
        status.Text = choices.Count == 0 ? L.T("No GGUF models in this repository.") : "";
    }

    /// <summary>The models in a listing: single files, and split models as one choice with all their shards.</summary>
    static List<ModelChoice> Choices(IReadOnlyList<RemoteFile> remote)
    {
        var models = remote.Where(f => f.IsGguf && !f.IsProjector).ToList();
        var choices = new List<ModelChoice>();
        foreach (var group in models.GroupBy(f => Shard().Match(f.Name) is { Success: true } m ? f.Name[..m.Index] : f.Name))
        {
            var parts = group.OrderBy(f => f.Name, StringComparer.Ordinal).ToList();
            var name = parts.Count > 1 || Shard().IsMatch(parts[0].Name) ? group.Key : Path.GetFileNameWithoutExtension(parts[0].Name);
            choices.Add(new ModelChoice(name, parts));
        }
        return choices.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    void UpdatePrimary() =>
        IsPrimaryButtonEnabled = featured.SelectedItem is ListViewItem { Tag: FeaturedModel } || files.SelectedItem is ListViewItem { Tag: ModelChoice };

    async void OnDownload(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            var job = await BuildJobAsync();
            if (job is null)
            {
                args.Cancel = true;
                return;
            }
            var need = StillNeeded(job);
            if (Free(job) is long free && need > free)
            {
                status.Text = L.F("Not enough disk space: {0} more needed, {1} free.", MainWindow.FormatSize(need), MainWindow.FormatSize(free));
                args.Cancel = true;
                return;
            }
            App.Current.Downloads.Enqueue(job);
        }
        catch (Exception e)
        {
            status.Text = e.Message;
            args.Cancel = true;
        }
        finally
        {
            deferral.Complete();
        }
    }

    async Task<DownloadJob?> BuildJobAsync()
    {
        var root = App.Current.ModelsFolder;
        // Building URLs is quick (no network for pinned repositories); bounded anyway.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(closed.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        if (featured.SelectedItem is ListViewItem { Tag: FeaturedModel model })
        {
            var source = App.Current.Sources[Source];
            var repo = model.Repository(Source);
            var items = new List<DownloadItem>();
            foreach (var f in model.Projector is { } p ? new[] { model.File, p } : [model.File])
            {
                var url = await source.FileUrlAsync(repo, f.Name, timeout.Token);
                items.Add(new DownloadItem(url, Inside(root, Path.Combine(model.Folder, f.Name)), f.Size, f.Sha256, $"{repo}/{f.Name}"));
            }
            return new DownloadJob(model.Title, items);
        }
        if (files.SelectedItem is ListViewItem { Tag: ModelChoice choice } && listing is { } l)
        {
            var source = App.Current.Sources[l.Source];
            var folder = source.LocalFolder(l.Pinned);
            var chosen = choice.Parts.ToList();
            if (projector.Visibility == Visibility.Visible && projector.IsChecked == true)
            {
                // The smallest projector: usually the q8 one, as good as f16 for vision.
                chosen.Add(l.Files.Where(f => f.IsGguf && f.IsProjector).OrderBy(f => f.Size).First());
            }
            var items = new List<DownloadItem>();
            foreach (var f in chosen)
            {
                var url = await source.FileUrlAsync(l.Pinned, f.Name, timeout.Token);
                items.Add(new DownloadItem(url, Inside(root, Path.Combine(folder, f.Name)), f.Size > 0 ? f.Size : null, f.Sha256, $"{l.Pinned}/{f.Name}"));
            }
            return new DownloadJob(choice.Name, items);
        }
        return null;
    }

    /// <summary>A path in the models folder; a remote name can't point outside it.</summary>
    static string Inside(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
        {
            throw new DownloadException(L.F("'{0}' would land outside the models folder", relative));
        }
        return full;
    }

    /// <summary>Bytes still to come: files already here and partial files count as had.</summary>
    static long StillNeeded(DownloadJob job) => job.Items.Sum(item =>
    {
        var size = item.Size ?? 0;
        if (File.Exists(item.Destination) && new FileInfo(item.Destination).Length == size) return 0;
        var part = item.Destination + ".part";
        return File.Exists(part) ? Math.Max(0, size - new FileInfo(part).Length) : size;
    });

    static long? Free(DownloadJob job)
    {
        try
        {
            var path = Path.GetPathRoot(job.Items[0].Destination);
            return path is null ? null : new DriveInfo(path).AvailableFreeSpace;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"-\d{5}-of-\d{5}\.gguf\z", RegexOptions.IgnoreCase)]
    private static partial Regex Shard();
}
