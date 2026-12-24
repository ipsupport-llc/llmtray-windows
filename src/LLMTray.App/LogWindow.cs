using LLMTray.Core.Logs;
using LLMTray.Core.Runtime;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;

namespace LLMTray.App;

/// <summary>
/// The server log, as in the Mac app: llama-server's output read into
/// entries (colours removed, each request one row with its numbers), with
/// All / Requests / Problems, search, follow, and a status bar.
/// </summary>
sealed class LogWindow : Window
{
    const int MaxEntries = 3000;
    const long TailBytes = 4L << 20;

    readonly SelectorBar scopes = new();
    readonly SelectorBarItem all = new() { Text = L.T("All") };
    readonly SelectorBarItem requests = new() { Text = L.T("Requests") };
    readonly SelectorBarItem problems = new() { Text = L.T("Problems") };
    readonly TextBox search = new() { PlaceholderText = L.T("Search"), Width = 240 };
    readonly ToggleButton follow = new() { IsChecked = true, Content = new FontIcon { Glyph = "", FontSize = 14 } };
    readonly ListView list = new() { SelectionMode = ListViewSelectionMode.None };
    readonly Microsoft.UI.Xaml.Shapes.Ellipse dot = Ui.Dot(Ui.Gray, 7);
    readonly TextBlock statusText = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 360 };
    readonly TextBlock counts = new() { FontSize = 12 };
    readonly TextBlock shown = new() { FontSize = 12 };
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly HashSet<string> expanded = [];
    IReadOnlyList<LogEntry> entries = [];
    /// <summary>What the list holds: the rows' elements, or one line saying why there are none.</summary>
    readonly System.Collections.ObjectModel.ObservableCollection<UIElement> items = [];
    /// <summary>The rows shown, kept: a refresh adds the new ones and changes the texts of one that changed, in place.</summary>
    readonly List<EntryRow> rows = [];
    /// <summary>What each shown row is (<see cref="LogRows.Id"/>), in the same order.</summary>
    readonly List<string> rowIds = [];
    /// <summary>The status bar's counts as last drawn.</summary>
    (int Requests, int Errors, int Warnings)? drawnCounts;
    long lastLength = -1;
    DateTime lastWrite;
    /// <summary>Clear Log: what the file held then isn't shown (the file itself is the server's, still being written).</summary>
    long clearedAt;
    /// <summary>The log file Clear Log was for (the host counts them): a new run's file starts over, whatever its length.</summary>
    int clearedFile;

    public LogWindow()
    {
        Title = L.T("Server Log — LLMTray");
        SystemBackdrop = new MicaBackdrop();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));

        scopes.Items.Add(all);
        scopes.Items.Add(requests);
        scopes.Items.Add(problems);
        scopes.SelectedItem = all;
        list.ItemsSource = items;
        // Rows come and go as they are: no fading or sliding for every line of a log.
        list.ItemContainerTransitions = [];
        scopes.SelectionChanged += (_, _) => Render();
        search.TextChanged += (_, _) => Render();
        ToolTipService.SetToolTip(follow, L.T("Follow: keep the newest in view"));
        follow.Checked += (_, _) => ScrollToEnd();

        var more = new Button { Content = new FontIcon { Glyph = "", FontSize = 14 } };
        ToolTipService.SetToolTip(more, L.T("Copy, save or open"));
        // Glyphs say nothing to a screen reader: their tooltips are their names.
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(more, L.T("Copy, save or open"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(follow, L.T("Follow: keep the newest in view"));
        var menu = new MenuFlyout();
        menu.Items.Add(Item(L.T("Copy shown"), () => Copy(string.Join(Environment.NewLine, ShownEntries().SelectMany(Text)))));
        menu.Items.Add(Item(L.T("Copy the whole log"), () => Copy(ReadAll() ?? "")));
        menu.Items.Add(Item(L.T("Save Log…"), () => _ = SaveAsync()));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item(L.T("Clear Log"), ClearLog));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item(L.T("Open logs folder"), () => Ui.OpenFolder(Path.Combine(App.Current.DataFolder, "logs"))));
        menu.Items.Add(Item(L.T("Open the previous run's log"), () => Ui.Open(Path.Combine(App.Current.DataFolder, "logs", "llama-server.previous.log"))));
        more.Flyout = menu;

        var toolbar = new Grid { Padding = new Thickness(12, 8, 12, 8), ColumnSpacing = 10 };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolbar.Children.Add(scopes);
        var right = Ui.Horizontal(search, follow, more);
        Grid.SetColumn(right, 2);
        toolbar.Children.Add(right);

        var bar = new Grid { Padding = new Thickness(12, 6, 12, 8), ColumnSpacing = 14 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.Children.Add(Ui.Horizontal(dot, statusText));
        Grid.SetColumn(counts, 1);
        bar.Children.Add(counts);
        Grid.SetColumn(shown, 3);
        bar.Children.Add(shown);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(toolbar);
        var frame = new Border
        {
            Child = list,
            Margin = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(8),
            Background = Ui.CardBackground,
            BorderBrush = Ui.Stroke,
            BorderThickness = new Thickness(1),
        };
        Grid.SetRow(frame, 1);
        root.Children.Add(frame);
        Grid.SetRow(bar, 2);
        root.Children.Add(bar);
        Content = root;

        Size(980, 640);
        timer.Tick += (_, _) => Refresh();
        App.Current.HostChanged += OnHost;
        Closed += (_, _) => App.Current.HostChanged -= OnHost;
        // Closing hides it: the app keeps one log window.
        AppWindow.Closing += (sender, args) =>
        {
            timer.Stop();
            if (App.Current.Quitting || forCheck) return;
            args.Cancel = true;
            sender.Hide();
        };
        Activated += (_, e) =>
        {
            if (e.WindowActivationState != WindowActivationState.Deactivated && !timer.IsEnabled && !forCheck)
            {
                timer.Start();
                Refresh();
            }
        };
        RenderStatus();
    }

    void Size(int width, int height)
    {
        var scale = (Content as FrameworkElement)?.XamlRoot?.RasterizationScale ?? 0;
        if (scale <= 0) scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var w = (int)Math.Min(width * scale, area.Width * 0.95);
        var h = (int)Math.Min(height * scale, area.Height * 0.9);
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
    }

    /// <summary>Reads the log again when it changed (a new run starts a new file).</summary>
    void Refresh()
    {
        var file = App.Current.Host.LogFile;
        var info = new FileInfo(file);
        if (!info.Exists)
        {
            clearedAt = 0;
            entries = [];
            lastLength = -1;
            Render();
            return;
        }
        if (info.Length == lastLength && info.LastWriteTimeUtc == lastWrite) return;
        // A new run's file starts over: what was cleared was the old one's.
        if (clearedAt > 0 && (info.Length < clearedAt || App.Current.Host.LogGeneration != clearedFile)) clearedAt = 0;
        lastLength = info.Length;
        lastWrite = info.LastWriteTimeUtc;
        var parsed = LlamaLog.Parse(ReadTail(clearedAt).Split('\n'));
        entries = parsed.Count > MaxEntries ? parsed.Skip(parsed.Count - MaxEntries).ToList() : parsed;
        Render();
    }

    /// <summary>The whole log; null when it can't be read (not the same as an empty one).</summary>
    static string? ReadAll()
    {
        try
        {
            using var stream = new FileStream(App.Current.Host.LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The log's last few megabytes, from <paramref name="from"/> on at the earliest.</summary>
    static string ReadTail(long from)
    {
        try
        {
            using var stream = new FileStream(App.Current.Host.LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Min(stream.Length, Math.Max(from, stream.Length - TailBytes));
            // From inside a line (a byte earlier, in case it's just at one's start): the rest of it isn't a line,
            // and it would be another one every time the log grew.
            var inside = start > from;
            stream.Seek(inside ? start - 1 : start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            if (inside) reader.ReadLine();
            return reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    /// <summary>Clear Log (Mac): the list starts empty from here; the file, which the server writes, is left alone.</summary>
    void ClearLog()
    {
        try
        {
            var info = new FileInfo(App.Current.Host.LogFile);
            clearedFile = App.Current.Host.LogGeneration;
            clearedAt = info.Length;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }
        expanded.Clear();
        lastLength = -1;
        Refresh();
    }

    /// <summary>Save Log… (Mac): the whole log, into a file the user picks.</summary>
    /// <summary>Why the last Save Log… failed, shown in the status bar until the next one.</summary>
    string? saveError;

    async Task SaveAsync()
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = $"LLMTray-server-{DateTime.Now:yyyy-MM-ddTHH-mm-ss}" };
            picker.FileTypeChoices.Add(L.T("Log"), [".log"]);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            if (await picker.PickSaveFileAsync() is not { } file) return;
            // Trying again: a failure said before goes (not when the picker is only cancelled).
            saveError = null;
            // A log that can't be read isn't saved as an empty file over what's there.
            if (ReadAll() is not { } text) throw new IOException("the server log can't be read");
            await File.WriteAllTextAsync(file.Path, text);
            // A failure said before goes.
            Render();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            saveError = L.T("The log couldn't be saved");
            shown.Text = saveError;
            shown.Foreground = Ui.Red;
        }
    }

    IEnumerable<LogEntry> ShownEntries()
    {
        var query = search.Text.Trim();
        return entries.Where(e =>
            (scopes.SelectedItem == requests ? e.Kind == LogKind.Request
             : scopes.SelectedItem == problems ? e.IsProblem
             : true)
            && e.Matches(query));
    }

    /// <summary>
    /// The rows brought in line with the entries shown, changing as little as it can. While a model
    /// answers, its request's row changes every second and lines come after it: that row's texts change
    /// in place and the new lines are added; the rest isn't touched. (Every row from the request on was
    /// made again, so the log blinked and a selection or a place scrolled back to was lost.)
    /// </summary>
    void Render()
    {
        var visible = ShownEntries().ToList();
        var problemCount = entries.Count(e => e.IsProblem);
        var problemsText = problemCount > 0 ? L.F("Problems: {0}", problemCount) : L.T("Problems");
        if (problems.Text != problemsText) problems.Text = problemsText;
        if (rows.Count == 0) items.Clear();
        var changed = false;
        LogRows.Reconcile(rowIds, visible.Select(LogRows.Id).ToList(),
            at =>
            {
                rows.RemoveAt(at);
                items.RemoveAt(at);
            },
            at =>
            {
                var row = new EntryRow(this, visible[at]);
                rows.Insert(at, row);
                items.Insert(at, row.Element);
                changed = true;
            });
        for (var i = 0; i < rows.Count; i++) changed |= rows[i].Update(visible[i], expanded.Contains(rowIds[i]));
        if (rows.Count == 0)
        {
            items.Add(new TextBlock
            {
                Text = entries.Count == 0 ? L.T("No server log yet. It starts when a model loads.") : L.T("Nothing matches."),
                Foreground = Ui.Secondary,
                Margin = new Thickness(12),
            });
        }

        var errors = entries.Count(e => e.IsError);
        var warnings = problemCount - errors;
        var requestCount = entries.Count(e => e.Kind == LogKind.Request);
        if (drawnCounts != (requestCount, errors, warnings))
        {
            drawnCounts = (requestCount, errors, warnings);
            counts.Inlines.Clear();
            counts.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = L.F("Requests: {0}", requestCount) + "   ", Foreground = Ui.Secondary });
            counts.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = $"✕ {errors}   ", Foreground = errors > 0 ? Ui.Red : Ui.Secondary });
            counts.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = $"⚠ {warnings}", Foreground = warnings > 0 ? Ui.Orange : Ui.Secondary });
        }
        // A failed save stays said until the next try; then what's shown.
        shown.Text = saveError ?? (visible.Count != entries.Count ? L.F("{0} of {1} shown", visible.Count, entries.Count) : "");
        shown.Foreground = saveError is null ? Ui.Secondary : Ui.Red;
        if (changed && follow.IsChecked == true) ScrollToEnd();
    }

    void OnHost(HostState state) => RenderStatus();

    bool forCheck;

    /// <summary>
    /// CI's check (Screenshots.cs): a made-up request reports as it runs, with lines after it. Every row and
    /// every line of an opened request must stay the same object. A line for steady.txt, starting with FAIL when not.
    /// </summary>
    internal string SteadyCheck()
    {
        forCheck = true;
        timer.Stop();
        search.Text = "";
        List<string> log =
        [
            "0.01.000.000 I srv  start: the model is ready",
            "0.02.000.000 I slot launch_slot_: id  0 | task 7 | processing task, is_child = 0",
            "0.02.010.000 I srv  update_slots: working",
            "0.02.020.000 W srv  update_slots: a warning after the request",
        ];
        void Show()
        {
            entries = LlamaLog.Parse(log);
            Render();
        }
        Show();
        expanded.Add(rowIds[1]);
        Render();
        var before = items.ToList();
        var opened = ((StackPanel)((StackPanel)items[1]).Children[1]).Children.ToList();
        for (var i = 1; i <= 5; i++)
        {
            log.Add($"0.0{2 + i}.000.000 I slot print_timing: id  0 | task 7 | n_gen = {i * 50}, tg = 16.77 t/s");
            log.Add($"0.0{2 + i}.500.000 I srv  update_slots: line {i} after it");
            Show();
        }
        log.Add("0.08.000.000 I slot      release: id  0 | task 7 | stop processing: n_tokens = 270, truncated = 0");
        Show();
        var lines = ((StackPanel)((StackPanel)items[1]).Children[1]).Children;
        if (items.Count != before.Count + 5) return $"FAIL: server log: {items.Count} rows, not {before.Count + 5}";
        if (!before.SequenceEqual(items.Take(before.Count))) return "FAIL: server log: rows were made again while a request ran";
        if (lines.Count != opened.Count + 6 || !opened.SequenceEqual(lines.Take(opened.Count))) return "FAIL: server log: an opened request's lines were made again";
        return "ok: server log keeps its rows while a request runs";
    }

    /// <summary>The check's own window, not the app's one: closed, not hidden.</summary>
    internal void CloseAfterCheck()
    {
        forCheck = true;
        timer.Stop();
        Close();
    }

    void RenderStatus()
    {
        var (text, color) = Status.Of(App.Current.Host.State);
        statusText.Text = text;
        dot.Fill = color;
    }

    void ScrollToEnd()
    {
        if (items.Count > 0) list.ScrollIntoView(items[^1]);
    }

    /// <summary>One entry: time, a level mark, the message, a request's numbers; its lines when opened. Made once, then changed in place.</summary>
    sealed class EntryRow
    {
        readonly FontIcon? arrow;
        readonly TextBlock time = new() { FontFamily = Ui.Mono, FontSize = 12, Foreground = Ui.Tertiary };
        readonly TextBlock marker = new() { FontSize = 12 };
        readonly TextBlock message = new() { FontFamily = Ui.Mono, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        readonly TextBlock numbers = new() { FontFamily = Ui.Mono, FontSize = 12, Foreground = Ui.Secondary };
        readonly StackPanel lines = new();
        LogLevel? level;
        bool? problem;

        public EntryRow(LogWindow window, LogEntry entry)
        {
            var grid = new Grid { ColumnSpacing = 8, Padding = new Thickness(0, 2, 0, 2) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var cells = new FrameworkElement[] { time, marker, message, numbers };
            for (var i = 0; i < cells.Length; i++)
            {
                Grid.SetColumn(cells[i], i + 1);
                grid.Children.Add(cells[i]);
            }
            Element = grid;
            if (entry.Kind != LogKind.Request) return;
            message.FontWeight = FontWeights.SemiBold;
            arrow = new FontIcon { FontSize = 9, Foreground = Ui.Secondary };
            grid.Children.Add(arrow);
            var stack = new StackPanel();
            stack.Children.Add(grid);
            stack.Children.Add(lines);
            Element = stack;
            // A request is known by its first line: its summary changes as it runs.
            var id = LogRows.Id(entry);
            grid.Tapped += (_, _) =>
            {
                if (!window.expanded.Add(id)) window.expanded.Remove(id);
                var keep = window.follow.IsChecked;
                window.follow.IsChecked = false;
                window.Render();
                window.follow.IsChecked = keep;
            };
        }

        public UIElement Element { get; }

        /// <summary>Shows the entry as it is now, touching only what changed; whether anything it says did (Follow then keeps the newest in view).</summary>
        public bool Update(LogEntry entry, bool open)
        {
            var changed = Say(time, entry.Head.Time);
            changed |= Say(message, entry.Head.Message);
            changed |= Say(numbers, entry.Metrics ?? "");
            if (level != entry.Head.Level || problem != entry.IsError)
            {
                level = entry.Head.Level;
                problem = entry.IsError;
                (marker.Text, marker.Foreground) = entry switch
                {
                    { IsError: true } => ("✕", Ui.Red),
                    { Head.Level: LogLevel.Warning } => ("⚠", Ui.Orange),
                    { Kind: LogKind.Request } => ("↳", Ui.Accent),
                    { Head.Level: LogLevel.Debug } => ("·", Ui.Tertiary),
                    _ => ("", Ui.Secondary),
                };
                message.Foreground = entry.IsError ? Ui.Red : entry.Head.Level == LogLevel.Warning ? Ui.Orange : Ui.Resource<Brush>("TextFillColorPrimaryBrush", Ui.Secondary);
            }
            if (arrow is null) return changed;
            var glyph = open ? "\uE70D" : "\uE76C";
            if (arrow.Glyph != glyph) arrow.Glyph = glyph;
            // A request's lines only come: those there stay.
            var wanted = open ? entry.Lines.Count : 0;
            while (lines.Children.Count > wanted) lines.Children.RemoveAt(lines.Children.Count - 1);
            changed |= lines.Children.Count < wanted;
            for (var i = lines.Children.Count; i < wanted; i++)
            {
                lines.Children.Add(new TextBlock
                {
                    Text = $"{entry.Lines[i].Time}  {entry.Lines[i].Message}",
                    FontFamily = Ui.Mono,
                    FontSize = 11,
                    Foreground = Ui.Secondary,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                    Margin = new Thickness(22, 0, 0, 0),
                });
            }
            // The last one may have been read while it was being written.
            for (var i = 0; i < wanted; i++) changed |= Say((TextBlock)lines.Children[i], $"{entry.Lines[i].Time}  {entry.Lines[i].Message}");
            return changed;
        }

        static bool Say(TextBlock block, string text)
        {
            if (block.Text == text) return false;
            block.Text = text;
            return true;
        }
    }

    static IEnumerable<string> Text(LogEntry e) =>
        e.Kind == LogKind.Request
            ? new[] { $"{e.Head.Time} {e.Head.Message} {e.Metrics}" }.Concat(e.Lines.Select(l => $"  {l.Time} {l.Message}"))
            : [$"{e.Head.Time} {e.Head.Message}"];

    static MenuFlyoutItem Item(string text, Action click)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) => click();
        return item;
    }

    static void Copy(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern uint GetDpiForWindow(IntPtr hwnd);
}
