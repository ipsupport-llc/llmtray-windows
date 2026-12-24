using LLMTray.Core.Downloads;
using LLMTray.Core.Runtime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LLMTray.App;

/// <summary>
/// The notices a window shows above its content (adr/0014): an update ready,
/// the Restart Server bar, a download in progress. The chat window shows all
/// three; Settings the last two. Each changes in place as its state does.
/// </summary>
sealed class Notices
{
    public StackPanel Panel { get; } = new() { Spacing = 6 };

    readonly InfoBar update = new() { IsClosable = true, IsOpen = false };
    readonly Button install = new();
    readonly InfoBar restart = new() { IsClosable = false, IsOpen = false, Severity = InfoBarSeverity.Informational };
    readonly Button restartButton = new();
    /// <summary>A model that wasn't loaded for what's in its files (adr/0030).</summary>
    readonly InfoBar refused = new() { IsClosable = true, IsOpen = false, Severity = InfoBarSeverity.Warning };
    readonly Border download = new()
    {
        Padding = new Thickness(14, 10, 14, 10),
        CornerRadius = new CornerRadius(8),
        Visibility = Visibility.Collapsed,
        BorderThickness = new Thickness(1),
    };
    readonly TextBlock downloadText = new() { TextWrapping = TextWrapping.Wrap };
    readonly ProgressBar downloadProgress = new() { Maximum = 1000 };
    readonly Button downloadButton = new();
    /// <summary>A failed or cancelled download starts again from here (Mac: Retry); its partial files resume.</summary>
    readonly Button retryButton = new() { Visibility = Visibility.Collapsed };
    /// <summary>A failure is marked as one: before, it looked like a finished download.</summary>
    readonly FontIcon downloadIcon = new() { FontSize = 16, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
    /// <summary>The chat's last folder change (adr/0016), with Undo.</summary>
    readonly InfoBar folders = new() { IsClosable = true, IsOpen = false, Severity = InfoBarSeverity.Success };
    readonly Button undo = new();
    /// <summary>The plan whose notice is shown or was closed.</summary>
    string? foldersShown;
    readonly bool updates;
    /// <summary>The version whose notice the user closed: it stays closed for that version.</summary>
    string? dismissed;

    public Notices(bool updates)
    {
        this.updates = updates;
        var app = App.Current;
        install.Content = L.T("Install and restart");
        // While the update downloads, the same button cancels it.
        install.Click += (_, _) =>
        {
            if (app.Updater.Downloading) app.Updater.CancelInstall();
            else _ = app.Updater.InstallAsync();
        };
        update.ActionButton = install;
        // Closed by the user: stays closed until something new happens.
        update.Closed += (_, _) => dismissed = app.Updater.Available?.Tag.DisplayVersion;
        restartButton.Content = L.T("Restart Server");
        restartButton.Click += (_, _) => _ = app.RestartAsync();
        restart.ActionButton = restartButton;
        restart.Title = L.T("Restart Server");

        var review = new Button { Content = L.T("Details…") };
        review.Click += (_, _) => _ = app.AskAboutRefusedAsync(Panel.XamlRoot);
        refused.ActionButton = review;
        refused.CloseButtonClick += (_, _) => app.DismissRefused();

        download.Background = Ui.CardBackground;
        download.BorderBrush = Ui.Stroke;
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(downloadIcon);
        var lines = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        lines.Children.Add(downloadText);
        lines.Children.Add(downloadProgress);
        Grid.SetColumn(lines, 1);
        grid.Children.Add(lines);
        retryButton.Content = L.T("Retry");
        retryButton.Click += (_, _) => app.Downloads.Retry();
        downloadButton.VerticalAlignment = VerticalAlignment.Center;
        downloadButton.Click += (_, _) =>
        {
            if (app.Downloads.State.IsActive) app.Downloads.CancelCurrent();
            else app.Downloads.Dismiss();
        };
        var buttons = Ui.Horizontal(retryButton, downloadButton);
        Grid.SetColumn(buttons, 2);
        grid.Children.Add(buttons);
        download.Child = grid;

        undo.Content = L.T("Undo");
        undo.Click += async (_, _) =>
        {
            if (foldersShown is not { } plan) return;
            undo.IsEnabled = false;
            var result = await app.Folders.Changes.UndoAsync(plan, p =>
                app.Folders.Grants.Standing().Where(g => app.Folders.Places.Inside(p, g.Path)).Select(g => g.Path).FirstOrDefault()
                ?? (Path.GetDirectoryName(p) is { } parent && app.Folders.Places.CanGrant(parent) ? parent : null));
            folders.Severity = result.Failed > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
            folders.Title = result.Failed > 0 ? L.F("Undone {0}; {1} couldn't be", result.Done, result.Failed) : L.F("Undone: {0} changes", result.Done);
            folders.Message = result.Failed > 0 ? string.Join("\n", result.Lines.Where(l => l.StartsWith("Not undone", StringComparison.Ordinal)).Take(5)) : "";
            // What couldn't be undone yet can be tried again.
            folders.ActionButton = result.Failed > 0 ? undo : null;
            undo.IsEnabled = result.Failed > 0;
        };
        folders.ActionButton = undo;
        if (updates && app.OldPackage is not null)
        {
            // The earlier package (another publisher) is still installed: its data is copied, it can go.
            var settings = new Button { Content = L.T("Open Settings › Apps") };
            settings.Click += (_, _) => Ui.Open("ms-settings:appsfeatures");
            settings.Visibility = app.CarryOverFailed is null ? Visibility.Visible : Visibility.Collapsed;
            Panel.Children.Add(new InfoBar
            {
                IsOpen = true,
                IsClosable = true,
                Severity = app.CarryOverFailed is null ? InfoBarSeverity.Informational : InfoBarSeverity.Warning,
                Title = L.T("The older LLMTray is still installed"),
                Message = app.CarryOverFailed is { } why
                    ? L.F("This version is signed by a new publisher, so Windows keeps the old one beside it. Its settings and chats couldn't be copied over ({0}): keep the old LLMTray for now.", why)
                    : L.T("This version is signed by a new publisher, so Windows keeps the old one beside it. Your settings and chats were copied over: remove the old LLMTray in Settings › Apps."),
                ActionButton = settings,
            });
        }
        if (updates)
        {
            Panel.Children.Add(update);
            Panel.Children.Add(folders);
            app.FoldersChanged += RenderFolders;
        }
        Panel.Children.Add(refused);
        Panel.Children.Add(restart);
        Panel.Children.Add(download);

        if (updates) app.Updater.Changed += RenderUpdate;
        app.HostChanged += _ => RenderRestart();
        app.ProfilesChanged += RenderRestart;
        app.RefusedChanged += RenderRefused;
        app.DownloadsChanged += RenderDownload;
        // A drafter that arrived while the model runs (the folder rescanned) asks for the restart that uses it (adr/0029).
        app.ModelsChanged += RenderRestart;
        RenderUpdate();
        RenderRestart();
        RenderRefused();
        RenderDownload(app.Downloads.State);
    }

    void RenderRefused()
    {
        if (App.Current.Refused is { } r)
        {
            refused.Title = ModelQuestion.Title(r);
            refused.Message = L.F("{0} wasn't loaded.", r.Model.Name);
        }
        refused.IsOpen = App.Current.Refused is not null;
    }

    /// <summary>A plan the chat just ran: what it did, and Undo.</summary>
    void RenderFolders()
    {
        var result = App.Current.Folders.LastResult;
        if (result is null || result.Done == 0 || result.PlanId == foldersShown) return;
        foldersShown = result.PlanId;
        folders.Severity = result.Failed > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success;
        folders.Title = L.F("{0} changes made in your files", result.Done);
        folders.Message = result.Failed > 0 ? L.T("It stopped at a failure; the rest weren't made.") : L.T("Moved items can go back; the Recycle Bin keeps what was removed.");
        folders.ActionButton = undo;
        undo.IsEnabled = true;
        folders.IsOpen = true;
    }

    void RenderUpdate()
    {
        if (!updates) return;
        var updater = App.Current.Updater;
        // Closed for this version: back for another one, or while it's being installed.
        if (updater.Available is { } found && (found.Tag.DisplayVersion != dismissed || updater.Busy))
        {
            update.Severity = InfoBarSeverity.Success;
            update.Title = L.F("LLMTray {0} is available", found.Tag.DisplayVersion);
            update.Message = updater.Status ?? L.F("{0}. LLMTray closes, updates and opens again.", Ui.Size(found.Package.Size));
            install.Visibility = updater.ScoopManaged ? Visibility.Collapsed : Visibility.Visible;
            var label = updater.Downloading ? L.T("Cancel") : L.T("Install and restart");
            if (install.Content as string != label) install.Content = label;
            install.IsEnabled = !updater.Busy || updater.Downloading;
            if (updater.ScoopManaged && updater.Status is null) update.Message = L.T("Installed with Scoop: quit LLMTray, then run \"scoop update llmtray\".");
            if (!update.IsOpen) update.IsOpen = true;
        }
        else
        {
            update.IsOpen = false;
        }
    }

    /// <summary>The loaded model's profile, or a setting for every model, changed how it's launched: a restart applies it (never automatic).</summary>
    void RenderRestart()
    {
        var app = App.Current;
        var state = app.Host.State;
        if (app.RestartNeeded && state.Model is { } model)
        {
            restart.Message = L.F("{0} runs with the launch settings it started with. Restart it to use the new ones; requests in progress are cut off.", model.Name);
            restartButton.IsEnabled = !state.IsBusy;
            if (!restart.IsOpen) restart.IsOpen = true;
        }
        else
        {
            restart.IsOpen = false;
        }
    }

    /// <summary>The running download's speed, for the time it still needs.</summary>
    readonly DownloadRate rate = new();
    /// <summary>Samples the speed every second while a download runs: a stall shows as it falls, not frozen at the last report.</summary>
    Microsoft.UI.Dispatching.DispatcherQueueTimer? ticks;

    /// <summary>"2 h 5 min left", "12 min left": whole minutes, rounded up.</summary>
    static string TimeLeft(TimeSpan left)
    {
        var minutes = (int)Math.Ceiling(left.TotalMinutes);
        if (minutes <= 1) return L.T("About a minute left");
        return minutes >= 60 ? L.F("{0} h {1} min left", minutes / 60, minutes % 60) : L.F("{0} min left", minutes);
    }

    void RenderDownload(DownloadState d)
    {
        rate.Add(d.Current, d.Transferred);
        if (d.Current is not null && ticks is null)
        {
            ticks = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
            ticks.Interval = TimeSpan.FromSeconds(1);
            ticks.Tick += (_, _) => RenderDownload(App.Current.Downloads.State);
            // Off the screen (Settings closed): no ticks; the next download report starts them again.
            Panel.Unloaded += (_, _) => ticks.Stop();
        }
        if (d.Current is not null) { if (ticks?.IsRunning == false) ticks.Start(); }
        else ticks?.Stop();
        if (d.Current is { } job)
        {
            var line = d.Total is long t && t > 0
                ? L.F("Downloading {0}: {1} of {2}", job.Title, Ui.Size(d.Received), Ui.Size(t))
                : L.F("Downloading {0}: {1}", job.Title, Ui.Size(d.Received));
            // Under 1 KB/s it would read 0 KB/s: a stall shows by the time left going away.
            if (rate.BytesPerSecond is double speed && speed >= 1024) line += " · " + L.F("{0}/s", Ui.Size((long)speed));
            if (d.Sized && rate.Left(d.Received, d.Total) is { } left) line += " · " + TimeLeft(left);
            if (d.Queued > 0) line += " · " + L.F("Queued: {0}", d.Queued);
            downloadText.Text = line;
            downloadProgress.IsIndeterminate = d.Total is null;
            downloadProgress.Value = d.Total is long all && all > 0 ? 1000.0 * d.Received / all : 0;
            downloadProgress.Visibility = Visibility.Visible;
            SetIfChanged(downloadButton, L.T("Cancel"));
            ShowState(null, false);
        }
        else if (d.LastError is { } error)
        {
            downloadText.Text = error;
            downloadProgress.Visibility = Visibility.Collapsed;
            SetIfChanged(downloadButton, L.T("Close"));
            // Red, with the error mark: it read like a finished download.
            ShowState("\uEA39", d.LastFailed is not null, Ui.Red);
        }
        else if (d.LastDone is { } done)
        {
            downloadText.Text = LLMTray.Core.Downloads.FeaturedModel.IsDraftTitle(done)
                ? L.F("{0} is downloaded. Restart the model to use it.", done)
                : L.F("{0} is downloaded. Choose Load, or name it in a request.", done);
            downloadProgress.Visibility = Visibility.Collapsed;
            SetIfChanged(downloadButton, L.T("Close"));
            ShowState("\uE930", false, Ui.Green);
        }
        else
        {
            download.Visibility = Visibility.Collapsed;
            return;
        }
        download.Visibility = Visibility.Visible;
    }

    /// <summary>The notice's mark, colour and Retry for a state; set only when they change (this runs four times a second).</summary>
    void ShowState(string? glyph, bool retry, Brush? color = null)
    {
        var state = $"{glyph}|{retry}";
        if (state == shownState) return;
        shownState = state;
        downloadIcon.Visibility = glyph is null ? Visibility.Collapsed : Visibility.Visible;
        if (glyph is not null) downloadIcon.Glyph = glyph;
        if (color is not null) downloadIcon.Foreground = color;
        // The error's text in red too; anything else in the normal colour.
        if (glyph == "\uEA39") downloadText.Foreground = Ui.Red;
        else downloadText.ClearValue(TextBlock.ForegroundProperty);
        retryButton.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
    }

    string? shownState;

    static void SetIfChanged(Button button, string text)
    {
        if (button.Content as string != text) button.Content = text;
    }
}
