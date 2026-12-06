using LLMTray.Core.Chat;
using MdBlock = LLMTray.Core.Chat.Block;
using MdRun = LLMTray.Core.Chat.Run;
using LLMTray.Core.Runtime;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.System;

namespace LLMTray.App;

/// <summary>
/// The chat, laid out like the Mac app's chat window: chats on the left
/// (new, temporary, search, by day), the conversation on the right (your
/// messages on the right, answers on the left with their thought process
/// folded, copy and numbers), Regenerate and tok/s above the composer.
/// </summary>
sealed partial class ChatWindow : Window
{
    readonly ChatClient chat;
    readonly ChatStore store;
    readonly ListView chats = new() { SelectionMode = ListViewSelectionMode.Single };
    readonly TextBox search = new() { PlaceholderText = L.T("Search chats") };
    readonly ToggleButton temporary = new() { Content = new FontIcon { Glyph = "", FontSize = 14 } };
    readonly TextBlock title = new() { FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    readonly ComboBox model = new() { MinWidth = 220, PlaceholderText = L.T("Choose a model") };
    readonly Microsoft.UI.Xaml.Shapes.Ellipse dot = Ui.Dot(Ui.Gray, 8);
    readonly TextBlock status = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly ProgressRing loading = new() { Width = 12, Height = 12, IsActive = false };
    /// <summary>Under the model picker: its size and where it runs, or why it isn't running.</summary>
    readonly TextBlock facts = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    readonly Button startStop = new();
    /// <summary>Above the composer while there's no model to talk to (Mac: the same): what to do, not an error after Send.</summary>
    readonly StackPanel noModel = new() { Orientation = Orientation.Horizontal, Spacing = 8, Visibility = Visibility.Collapsed, Margin = new Thickness(4, 0, 0, 4) };
    readonly ColumnDefinition sideColumn = new() { Width = new GridLength(260) };
    UIElement? sideFrame;
    /// <summary>When it last lost the front: a click on the tray icon takes it first.</summary>
    DateTime deactivatedAt;
    bool foreground;
    readonly ScrollViewer scroller = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    readonly StackPanel messages = new() { Spacing = 14, Padding = new Thickness(24, 16, 24, 16) };
    readonly Button regenerate = new() { Visibility = Visibility.Collapsed };
    readonly Button compact = new() { Visibility = Visibility.Collapsed };
    readonly TextBlock compactCaption = new() { Text = L.T("Compact"), FontSize = 12 };
    readonly TextBlock stats = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBox input = new()
    {
        PlaceholderText = L.T("Message…"),
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        MaxHeight = 220,
        MinHeight = 40,
        VerticalContentAlignment = VerticalAlignment.Center,
    };
    /// <summary>Thinking effort (adr/0011): shown for a model whose template thinks.</summary>
    readonly DropDownButton thinking = new();
    readonly Button send = new();
    readonly FontIcon sendIcon = new() { FontSize = 14 };
    bool rendering;
    /// <summary>Keep the newest in view: on after sending, off when the user scrolls up.</summary>
    bool follow = true;
    /// <summary>Thought process blocks the user opened, by message, kept across redraws.</summary>
    readonly HashSet<ChatMessage> openThoughts = [];
    bool renderQueued;
    int renderedCount = -1;
    int renderedEpoch = -1;
    int attachEpoch;

    public ChatWindow()
    {
        // The app's window (adr/0014): the chat.
        Title = "LLMTray";
        SystemBackdrop = new MicaBackdrop();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        store = App.Current.Chats;
        chat = new ChatClient(App.Current.Local, new Uri($"http://127.0.0.1:{Core.AppInfo.ProxyPort}/"), store);
        chat.Changed += () => DispatcherQueue.TryEnqueue(RenderSoon);
        store.Changed += _ => DispatcherQueue.TryEnqueue(RenderChats);
        App.Current.ChatLibrary.Changed += () => DispatcherQueue.TryEnqueue(RenderChats);
        App.Current.ProjectFilesChanged += UpdateProjectMark;
        // The rows' menus (Remember This Chat) and marks follow Memory and project files turned on or off:
        // drawn again only if what they show changed.
        App.Current.MemoryChanged += () => DispatcherQueue.TryEnqueue(RenderChats);
        App.Current.FoldersChanged += () => DispatcherQueue.TryEnqueue(RenderChats);

        Content = Layout();
        SetUpPictures((UIElement)Content);
        SetUpVoice();
        // Attach Current Tab (adr/0022): the window the user was in before LLMTray, noted as it happens.
        Interop.BrowserTab.TrackForeground();
        // Where it was last, or 1100 × 760 in the middle of the screen.
        Ui.Place(this, "chat", () => Size(1100, 760));

        search.TextChanged += (_, _) => RenderChats();
        chats.SelectionChanged += (_, _) =>
        {
            if (rendering) return;
            // Arrow keys move through every row; only a chat's row opens it (a project's row is opened by a click, Enter or Space).
            if (chats.SelectedItem is ListViewItem { Tag: ChatSummary summary })
            {
                if (summary.Id != chat.Id) chat.Load(summary.Id);
                input.Focus(FocusState.Programmatic);
            }
        };
        chats.IsItemClickEnabled = true;
        chats.ItemClick += (_, e) =>
        {
            // A row added as its own container may be reported as itself or as its content.
            var clicked = e.ClickedItem as ListViewItem ?? chats.Items.OfType<ListViewItem>().FirstOrDefault(i => ReferenceEquals(i.Content, e.ClickedItem));
            switch (clicked)
            {
                case ListViewItem { Tag: ChatProject project }:
                    // A project's row opens or closes its chats; it keeps the focus.
                    if (!collapsed.Remove(project.Id)) collapsed.Add(project.Id);
                    RenderChats();
                    // The row is new: focused once it's in the window, so Enter and the arrows go on from it.
                    if (chats.Items.OfType<ListViewItem>().FirstOrDefault(i => i.Tag is ChatProject p && p.Id == project.Id) is { } row)
                    {
                        void Focus(object sender, RoutedEventArgs _)
                        {
                            row.Loaded -= Focus;
                            row.Focus(FocusState.Keyboard);
                        }
                        if (row.IsLoaded) row.Focus(FocusState.Keyboard);
                        else row.Loaded += Focus;
                    }
                    break;
                case ListViewItem { Tag: "new-project" }:
                    _ = NewFromRowAsync();
                    break;
            }
        };
        ToolTipService.SetToolTip(temporary, L.T("Temporary chat: not saved"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(temporary, L.T("Temporary chat"));
        temporary.Click += (_, _) => chat.New(temporary.IsChecked == true);
        model.SelectionChanged += (_, _) =>
        {
            if (rendering) return;
            RenderStatus();
            RenderAttachNote();
            RenderThinking();
            RenderMic();
        };
        regenerate.Click += (_, _) => _ = chat.RegenerateAsync(Options());
        ToolTipService.SetToolTip(compact, L.T("Replace the middle of this chat with a summary the model writes, to save context"));
        compact.Click += (_, _) => _ = CompactAsync(retry: false);
        send.Click += (_, _) => SendOrStop();
        input.PreviewKeyDown += (_, e) =>
        {
            // Enter sends; Shift+Enter is a new line.
            if (e.Key != VirtualKey.Enter) return;
            var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            if (shift) return;
            e.Handled = true;
            SendOrStop();
        };
        ToolTipService.SetToolTip(thinking, L.T("Thinking effort: how long the model may think before it answers"));
        var efforts = new MenuFlyout();
        foreach (var effort in Enum.GetValues<ThinkingEffort>())
        {
            var item = new MenuFlyoutItem { Text = EffortName(effort), Tag = effort };
            item.Click += (_, _) =>
            {
                App.Current.UpdateSettings(App.Current.Settings with { ThinkingEffort = effort });
                RenderThinking();
            };
            efforts.Items.Add(item);
        }
        thinking.Flyout = efforts;
        App.Current.HostChanged += _ => OnHostReport();
        App.Current.ModelsChanged += OnModelsReport;
        // A list left alone while it was open follows once it closes, and with it all that reads its selection.
        model.DropDownClosed += (_, _) => { if (modelsWaiting) OnHostReport(); };
        App.Current.ThinkingStylesChanged += RenderThinking;
        // Closing the chat keeps LLMTray in the notification area; with no icon there, nothing
        // would bring it back, so then it quits.
        AppWindow.Closing += (sender, args) =>
        {
            if (App.Current.Quitting) return;
            args.Cancel = true;
            Ui.RememberPlace(this, "chat");
            if (App.Current.HasTrayIcon) sender.Hide();
            else _ = App.Current.QuitAsync();
        };

        // Keys: Ctrl+N a new chat, Ctrl+F search, Esc stops an answer.
        AddKey(VirtualKey.N, VirtualKeyModifiers.Control, NewChat);
        AddKey(VirtualKey.F, VirtualKeyModifiers.Control, () => search.Focus(FocusState.Keyboard));
        // Ctrl+, Settings, as on the Mac (⌘,).
        AddKey((VirtualKey)0xBC, VirtualKeyModifiers.Control, () => App.Current.ShowSettings());
        // Esc drops a recording under way first (adr/0023).
        AddKey(VirtualKey.Escape, VirtualKeyModifiers.None, () => { if (!DropRecording() && chat.Busy) chat.Stop(); });
        Activated += (_, e) =>
        {
            foreground = e.WindowActivationState != WindowActivationState.Deactivated;
            if (foreground) input.Focus(FocusState.Programmatic);
            else
            {
                deactivatedAt = DateTime.UtcNow;
                // Lost to the taskbar (the tray icon's click), not to another app.
                deactivatedToTaskbar = ForegroundIsTaskbar();
            }
        };
        if (Content is FrameworkElement root)
        {
            // Colours are picked per theme: draw everything again on a switch.
            root.ActualThemeChanged += (_, _) =>
            {
                renderedEpoch = -1;
                renderedChats = null;
                Render();
                RenderChats();
            };
        }
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(search, L.T("Search chats"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(chats, L.T("Chats"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(stats, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);

        RenderModels();
        RenderStatus();
        RenderThinking();
        RenderChats();
        Render();
    }

    static string EffortName(ThinkingEffort effort) => effort switch
    {
        ThinkingEffort.Off => L.T("Off"),
        ThinkingEffort.Low => L.T("Low"),
        ThinkingEffort.Medium => L.T("Medium"),
        _ => L.T("High"),
    };

    /// <summary>
    /// The host's report: it comes for a load and a stop, and also for every
    /// request's start and end (the chat's own, a title, memory, an agent on
    /// the API). Each part below sets something only when what it shows changed,
    /// so the header doesn't blink with every request (adr/0014).
    /// </summary>
    void OnHostReport()
    {
        RenderModels();
        RenderStatus();
        RenderThinking();
        RenderMic();
        RenderAttachNote();
    }

    /// <summary>The models folder was read and differs: the list, and what follows its selection.</summary>
    void OnModelsReport()
    {
        RenderModels();
        RenderThinking();
        RenderMic();
        RenderAttachNote();
    }

    /// <summary>
    /// The check behind "the header doesn't flicker" (Screenshots.cs, CI): the
    /// host and the library report again with nothing changed, as they do for
    /// every request; the picker's items and the buttons' icons must stay the
    /// same objects. A line for steady.txt, starting with FAIL when they don't.
    /// </summary>
    internal string SteadyCheck()
    {
        // The picker with its items, and the buttons with all that is in them.
        List<object> Parts() => [.. Ui.Elements(model), .. Ui.Elements(startStop), .. Ui.Elements(thinking), .. Ui.Elements(mic)];
        var app = App.Current;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            // Whatever really changed since the last drawing is drawn first; then nothing may be made again.
            OnHostReport();
            OnModelsReport();
            // What the header shows, the effort button's style (read from the model file in the background) included.
            var (host, catalog, thinkingShown) = (app.Host.State, app.Library.Current, renderedThinking);
            var before = new HashSet<object>(Parts(), ReferenceEqualityComparer.Instance);
            for (var i = 0; i < 5; i++)
            {
                OnHostReport();
                OnModelsReport();
            }
            var after = Parts();
            // A real change meanwhile (a model finished loading) is drawing, not flicker: looked at again.
            if (host != app.Host.State || !ReferenceEquals(catalog, app.Library.Current) || thinkingShown != renderedThinking) continue;
            var again = after.Count(part => !before.Contains(part));
            var ok = again == 0 && after.Count == before.Count;
            return $"{(ok ? "ok" : "FAIL")}: chat header: {again} of {after.Count} elements made again over 5 reports of the host and the models folder ({model.Items.Count} models listed)";
        }
        return "skipped: chat header: the model host kept changing";
    }

    string? renderedThinking;

    /// <summary>The effort picker: only for a model that thinks; its label says the current effort.</summary>
    void RenderThinking()
    {
        var app = App.Current;
        var picked = (model.SelectedItem as ComboBoxItem)?.Tag as string;
        var entry = picked is null ? app.Host.State.Model : app.Library.Current.Resolve(picked);
        var style = entry is null ? ThinkingStyle.None : app.ThinkingStyleOf(entry);
        var key = $"{style}|{app.Settings.ThinkingEffort}";
        if (key == renderedThinking) return;
        renderedThinking = key;
        thinking.Visibility = style == ThinkingStyle.None ? Visibility.Collapsed : Visibility.Visible;
        // Only the levels the model has (Qwen 4: no Medium), and the one that's sent.
        var offered = Thinking.Offered(style);
        if (thinking.Flyout is MenuFlyout menu)
        {
            foreach (var item in menu.Items)
            {
                if (item.Tag is ThinkingEffort e) item.Visibility = offered.Contains(e) ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        var effective = Thinking.Effective(style, app.Settings.ThinkingEffort);
        // Short on the button (a lightbulb and the level, Mac: the brain and the level); whole for screen readers.
        var label = L.F("Thinking effort: {0}", EffortName(effective));
        var shown = Ui.Horizontal(new FontIcon { Glyph = "\uEA80", FontSize = 13 }, new TextBlock { Text = EffortName(effective), FontSize = 12 });
        shown.Spacing = 6;
        thinking.Content = shown;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(thinking, label);
    }

    void AddKey(VirtualKey key, VirtualKeyModifiers modifiers, Action action)
    {
        var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
        accelerator.Invoked += (_, e) =>
        {
            action();
            e.Handled = true;
        };
        if (Content is not UIElement content) return;
        // No shortcut tooltip following the pointer over the whole window.
        content.KeyboardAcceleratorPlacementMode = Microsoft.UI.Xaml.Input.KeyboardAcceleratorPlacementMode.Hidden;
        content.KeyboardAccelerators.Add(accelerator);
    }

    public void NewChat()
    {
        temporary.IsChecked = false;
        chat.New();
        input.Focus(FocusState.Programmatic);
    }

    ChatOptions Options()
    {
        var picked = (model.SelectedItem as ComboBoxItem)?.Tag as string;
        var app = App.Current;
        // The model the answer comes from: the picked one, or whichever is loaded.
        var entry = picked is null ? app.Host.State.Model : app.Library.Current.Resolve(picked);
        return new ChatOptions(picked, Profile: app.Profiles.ResolvedFor(entry?.FullPath), Tools: app.Tools,
            Effort: app.Settings.ThinkingEffort, Style: entry is null ? ThinkingStyle.None : app.ThinkingStyleOf(entry),
            Count: (feature, model) => app.Telemetry.Record(feature, (model is null ? null : app.Library.Current.Resolve(model)?.FullPath) ?? app.Host.State.Model?.FullPath),
            Mcp: app.Mcp, Approve: AskAsync, Folders: app.Folders, AskFolder: AskFolderAsync, ReviewPlan: ReviewPlanAsync, Memory: app.Memory,
            // The chat's project's instructions, as they are now (an edit applies from the next message).
            ProjectInstructions: chat.Id is { } chatId && !chat.Temporary ? app.ChatLibrary.ProjectOf(chatId)?.Instructions : null,
            // Project files (adr/0021): the chat's project as it is when each call runs (a move refuses the rest of the turn).
            ProjectFiles: app.ProjectFiles,
            ProjectOfChat: chat.Id is { } fileChat && !chat.Temporary ? () => app.ChatLibrary.ProjectOf(fileChat)?.Id : null,
            // The running server's context, when it runs the model this message goes to; else unknown (the safe default).
            ContextTokens: entry is not null && app.Host.State.Model?.FullPath == entry.FullPath ? app.Host.ContextTokens : 0,
            PinShare: app.Settings.PinShare,
            PinRatios: app.PinRatios,
            ModelKey: entry?.FullPath,
            // A model that doesn't see gets the text of what was shown, also in earlier messages.
            SeesPictures: entry is null ? null : entry.ProjectorPath is not null,
            // A model that hears gets the recordings (adr/0023); one that doesn't, "(audio)".
            Hears: entry is null ? null : ModelHears(),
            // Documents (adr/0024): when switched on; the chat client leaves them out of a temporary chat.
            Documents: app.Settings.Documents ? Printer : null);
    }

    /// <summary>
    /// Runs a question on the UI thread and waits for its answer; a Stop
    /// closes the dialog. Nobody to ask (closing, another dialog): <paramref name="fallback"/>.
    /// </summary>
    Task<T> OnScreenAsync<T>(Func<ContentDialog> make, Func<ContentDialogResult, T> answer, T fallback, CancellationToken stopped)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                if (stopped.IsCancellationRequested)
                {
                    done.TrySetResult(fallback);
                    return;
                }
                Activate();
                var dialog = make();
                dialog.XamlRoot = Content.XamlRoot;
                using var closing = stopped.Register(() => DispatcherQueue.TryEnqueue(dialog.Hide));
                var result = await dialog.ShowAsync();
                done.TrySetResult(stopped.IsCancellationRequested ? fallback : answer(result));
            }
            catch (Exception)
            {
                done.TrySetResult(fallback);
            }
        }))
        {
            done.TrySetResult(fallback);
        }
        return done.Task;
    }

    /// <summary>
    /// The chat asks for a folder (adr/0016): which, to look or to propose
    /// changes, and for how long. No default button: Enter mustn't allow.
    /// </summary>
    Task<LLMTray.Core.Folders.FolderGrantChoice> AskFolderAsync(LLMTray.Core.Folders.FolderGrantRequest request, CancellationToken stopped)
    {
        var choices = new[]
        {
            (LLMTray.Core.Folders.FolderGrantChoice.Once, L.T("Only this time")),
            (LLMTray.Core.Folders.FolderGrantChoice.Hour, L.T("For an hour")),
            (LLMTray.Core.Folders.FolderGrantChoice.Chat, L.T("For this chat")),
            (LLMTray.Core.Folders.FolderGrantChoice.Always, L.T("Always")),
        };
        RadioButtons? lifetime = null;
        return OnScreenAsync(() =>
        {
            var change = request.Level == LLMTray.Core.Folders.FolderLevel.Change;
            var body = new StackPanel { Spacing = 10, MaxWidth = 520 };
            body.Children.Add(new TextBlock
            {
                Text = change
                    ? L.T("The chat wants to propose changes in this folder (new folders, moves, renames, the Recycle Bin). Each plan still waits for your approval.")
                    : L.T("The chat wants to look in this folder: names, sizes, dates, and short beginnings of text files."),
                TextWrapping = TextWrapping.Wrap,
            });
            body.Children.Add(new TextBlock { Text = App.Current.Folders.Places.Show(request.Folder), FontFamily = Ui.Mono, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            lifetime = new RadioButtons { Header = L.T("Allow") };
            foreach (var (_, label) in choices) lifetime.Items.Add(label);
            // The narrowest by default: more is the user's choice.
            lifetime.SelectedIndex = 0;
            body.Children.Add(lifetime);
            body.Children.Add(Ui.Caption(L.T("Folders and their access are listed in Settings › Tools, where you can revoke them.")));
            return new ContentDialog
            {
                Title = change ? L.T("Allow changes in this folder?") : L.T("Allow the chat to look in this folder?"),
                Content = new ScrollViewer { Content = body },
                PrimaryButtonText = L.T("Allow"),
                CloseButtonText = L.T("Don't Allow"),
                DefaultButton = ContentDialogButton.None,
            };
        }, result => result == ContentDialogResult.Primary && lifetime is { SelectedIndex: >= 0 and < 4 } r ? choices[r.SelectedIndex].Item1 : LLMTray.Core.Folders.FolderGrantChoice.Deny,
        LLMTray.Core.Folders.FolderGrantChoice.Deny, stopped);
    }

    /// <summary>
    /// The plan, item by item with ticks (adr/0016): Approve makes the ticked
    /// ones. A Recycle Bin item proposed right after reading, or named like a
    /// copy, starts unticked. No default button.
    /// </summary>
    Task<IReadOnlySet<int>?> ReviewPlanAsync(LLMTray.Core.Folders.ChangePlan plan, CancellationToken stopped)
    {
        var places = App.Current.Folders.Places;
        var boxes = new List<(CheckBox Box, int Id)>();
        return OnScreenAsync<IReadOnlySet<int>?>(() =>
        {
            var body = new StackPanel { Spacing = 8, MaxWidth = 620 };
            body.Children.Add(new TextBlock
            {
                Text = L.F("{0} changes. Nothing happens until you approve; the Recycle Bin keeps what's removed, and the change can be undone.", plan.Items.Count),
                TextWrapping = TextWrapping.Wrap,
            });
            foreach (var warning in plan.Warnings) body.Children.Add(Ui.Caption(warning, Ui.Orange));
            var list = new StackPanel { Spacing = 2 };
            foreach (var item in plan.Items)
            {
                var size = item.Size is long s && s > 0 ? $" ({(item.SizeAtLeast ? "≥ " : "")}{LLMTray.Core.Folders.FolderReader.Size(s)})" : "";
                var text = item.Op switch
                {
                    LLMTray.Core.Folders.ChangeOp.MakeDir => L.F("New folder {0}", places.Show(item.Path)),
                    LLMTray.Core.Folders.ChangeOp.Move => L.F("Move {0} → {1}", places.Show(item.Path), places.Show(item.To ?? "")) + size,
                    _ => L.F("To the Recycle Bin: {0}", places.Show(item.Path)) + size,
                };
                var risky = item.Op == LLMTray.Core.Folders.ChangeOp.Trash
                    && (item.AfterRead || LLMTray.Core.Folders.FolderTools.LooksLikeACopy(item.Path) is not null);
                var box = new CheckBox { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, IsChecked = !risky };
                boxes.Add((box, item.Id));
                list.Children.Add(box);
            }
            body.Children.Add(new ScrollViewer { Content = list, MaxHeight = 360 });
            return new ContentDialog
            {
                Title = L.T("Approve these changes?"),
                Content = body,
                PrimaryButtonText = L.T("Approve"),
                CloseButtonText = L.T("Cancel"),
                DefaultButton = ContentDialogButton.None,
            };
        }, result => result == ContentDialogResult.Primary ? boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Id).ToHashSet() : null, null, stopped);
    }

    /// <summary>
    /// Before an MCP call (adr/0012): the server, the tool and its arguments
    /// in full; Allow, Always Allow, More (Allow for This Chat, Always Allow
    /// Everything from the server) or Deny. The allowances only where they
    /// would hold (Mac adr/0027). No default button: Enter mustn't approve.
    /// </summary>
    Task<McpApproval> AskAsync(McpApprovalRequest request, CancellationToken stopped)
    {
        var done = new TaskCompletionSource<McpApproval>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                if (stopped.IsCancellationRequested)
                {
                    done.TrySetResult(McpApproval.Deny);
                    return;
                }
                Activate();
                var body = new StackPanel { Spacing = 8, MaxWidth = 520 };
                var what = request.Action is { } act ? $"{request.Tool} · {act}" : request.Tool;
                body.Children.Add(new TextBlock { Text = L.F("{0} wants to use {1}.", request.Server, what), TextWrapping = TextWrapping.Wrap });
                body.Children.Add(new TextBox
                {
                    Text = request.Arguments,
                    IsReadOnly = true,
                    TextWrapping = TextWrapping.Wrap,
                    AcceptsReturn = true,
                    FontFamily = Ui.Mono,
                    MaxHeight = 220,
                });
                if (request.ReadOnly == true) body.Children.Add(Ui.Caption(L.T("The server says this tool only reads.")));
                body.Children.Add(Ui.Caption(L.T("The server may do more than these arguments show.")));
                if (request.AllowedButAsked)
                {
                    body.Children.Add(Ui.Caption(L.T("Asked although you allowed it: this turn has read mail, files or the web, and this call can change things or goes to the web.")));
                }
                if (request.AfterOutsideText)
                {
                    body.Children.Add(Ui.Caption(L.T("Proposed right after reading outside text: check it."), Ui.Orange));
                }
                var dialog = new ContentDialog
                {
                    XamlRoot = Content.XamlRoot,
                    Title = L.T("Allow this tool call?"),
                    Content = new ScrollViewer { Content = body },
                    PrimaryButtonText = L.T("Allow"),
                    // Per action where the tool has them (Mac adr/0027): "Always Allow send".
                    SecondaryButtonText = !request.AllowancesHold ? "" : request.Action is { } a ? L.F("Always Allow {0}", a) : L.T("Always Allow"),
                    CloseButtonText = L.T("Deny"),
                    DefaultButton = ContentDialogButton.None,
                };
                // More: the other allowances, each closing the question with its answer.
                McpApproval? picked = null;
                if (request.AllowancesHold)
                {
                    var more = new MenuFlyout();
                    void Pick(string text, McpApproval answer)
                    {
                        var item = new MenuFlyoutItem { Text = text };
                        item.Click += (_, _) => picked = answer;
                        more.Items.Add(item);
                    }
                    Pick(request.Action is { } forChat ? L.F("Allow {0} for This Chat", forChat) : L.T("Allow for This Chat"), McpApproval.AllowForThisChat);
                    if (request.EverythingOffered) Pick(L.F("Always Allow Everything from {0}", request.Server), McpApproval.AllowServerAlways);
                    // The question closes once the menu has: not inside the item's own click, while the menu still closes.
                    more.Closed += (_, _) =>
                    {
                        if (picked is not null) dialog.Hide();
                    };
                    body.Children.Add(new DropDownButton { Content = L.T("More"), Flyout = more, HorizontalAlignment = HorizontalAlignment.Right });
                }
                // Stop closes the question with the turn: no dialog is left behind to block the next one.
                using var closing = stopped.Register(() => DispatcherQueue.TryEnqueue(() =>
                {
                    // Nothing picked from a menu left open: Stop answers Deny.
                    picked = null;
                    dialog.Hide();
                }));
                var result = await dialog.ShowAsync();
                done.TrySetResult(stopped.IsCancellationRequested ? McpApproval.Deny : picked ?? result switch
                {
                    ContentDialogResult.Primary => McpApproval.Allow,
                    ContentDialogResult.Secondary => McpApproval.AllowAlways,
                    _ => McpApproval.Deny,
                });
            }
            catch (Exception)
            {
                // Can't ask (another dialog open): not allowed.
                done.TrySetResult(McpApproval.Deny);
            }
        }))
        {
            // The window is closing: nobody to ask, so not allowed.
            done.TrySetResult(McpApproval.Deny);
        }
        return done.Task;
    }

    /// <summary>Compacts the chat; with <paramref name="retry"/>, the question that didn't fit is asked again after.</summary>
    async Task CompactAsync(bool retry)
    {
        var options = Options();
        // The chat and question this is for: the retry happens only if they're still on screen.
        var epoch = chat.Epoch;
        var question = chat.Messages.LastOrDefault(m => m.Role == "user");
        var problem = await chat.CompactAsync(options);
        if (problem is not null)
        {
            DispatcherQueue.TryEnqueue(() => stats.Text = L.T(problem));
            return;
        }
        if (!retry || chat.Epoch != epoch || chat.Messages.LastOrDefault(m => m.Role == "user") != question) return;
        // Only now, with the summary in: the failed answer goes and the question is asked again.
        if (chat.Messages.LastOrDefault() is { Role: "assistant", ContextFull: true }) chat.DropFailedAnswer();
        await chat.RegenerateAsync(options);
    }

    void SendOrStop()
    {
        if (chat.Busy)
        {
            chat.Stop();
            return;
        }
        // While the chat is being compacted nothing is sent: the draft stays. Nor while a tab is being read:
        // the message would go without the page it's about.
        if (chat.Compacting || attachingTab) return;
        // No model to talk to: nothing goes (the line above the field says what to do). Sent, it came back
        // as "No model is loaded" in red, which read as a broken app.
        if (!CanChat) return;
        var text = input.Text;
        if (string.IsNullOrWhiteSpace(text) && pending.Count == 0 && pendingShared.Count == 0 && pendingAudio.Count == 0 && recorder is null) return;
        // Send stops a recording still going and sends it too.
        var audios = TakeAudio();
        if (string.IsNullOrWhiteSpace(text) && pending.Count == 0 && pendingShared.Count == 0 && audios.Count == 0) return;
        input.Text = "";
        var images = pending.ToList();
        var shared = TakeShared(images);
        pending.Clear();
        RenderAttachments();
        follow = true;
        _ = chat.SendAsync(text, Options(), images, shared, audios);
    }

    // MARK: Layout

    UIElement Layout()
    {
        // Sidebar
        var newChat = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        newChat.Content = Ui.Horizontal(new FontIcon { Glyph = "", FontSize = 14 }, new TextBlock { Text = L.T("New chat") });
        newChat.Click += (_, _) => NewChat();
        var top = new Grid { ColumnSpacing = 6 };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.Children.Add(newChat);
        Grid.SetColumn(temporary, 1);
        top.Children.Add(temporary);
        var sidebar = new Grid { Padding = new Thickness(10, 12, 10, 10), RowSpacing = 8 };
        sidebar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        sidebar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        sidebar.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        sidebar.Children.Add(top);
        Grid.SetRow(search, 1);
        sidebar.Children.Add(search);
        Grid.SetRow(chats, 2);
        sidebar.Children.Add(chats);
        sideFrame = new Border { Child = sidebar, Background = Ui.Resource<Brush>("LayerFillColorDefaultBrush", Ui.CardBackground), BorderBrush = Ui.Stroke, BorderThickness = new Thickness(0, 0, 1, 0) };

        // Header (adr/0014, Mac ChatHeaderView): the chat and the server on one line,
        // the model and what to do with it on the next, the notices under them.
        var sideToggle = Ui.IconButton("\uE700", L.T("Show or hide the chats"), ToggleSidebar);
        var settings = Ui.IconButton("\uE713", L.T("Settings"), () => App.Current.ShowSettings());
        var server = Ui.Horizontal(dot, status, loading);
        server.Spacing = 6;
        ToolTipService.SetToolTip(server, L.T("Server log"));
        var serverButton = new Button { Content = server, Style = Ui.Resource<Style>("SubtleButtonStyle", null!), Padding = new Thickness(8, 4, 8, 4) };
        serverButton.Click += (_, _) => App.Current.ShowLog();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(serverButton, L.T("Server log"));
        var first = new Grid { ColumnSpacing = 6 };
        first.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        first.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        first.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        first.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        first.Children.Add(sideToggle);
        Grid.SetColumn(title, 1);
        first.Children.Add(title);
        Grid.SetColumn(serverButton, 2);
        first.Children.Add(serverButton);
        Grid.SetColumn(settings, 3);
        first.Children.Add(settings);

        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(model, L.T("Model"));
        var getModels = Ui.IconButton("\uE896", L.T("Get models…"), () => _ = GetModelsAsync());
        startStop.Style = Ui.Resource<Style>("SubtleButtonStyle", null!);
        startStop.Click += (_, _) => StartOrStop();
        facts.Foreground = Ui.Secondary;
        var second = new Grid { ColumnSpacing = 8 };
        second.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        second.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        second.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        second.Children.Add(model);
        Grid.SetColumn(facts, 1);
        second.Children.Add(facts);
        var actions = Ui.Horizontal(getModels, startStop);
        actions.Spacing = 2;
        Grid.SetColumn(actions, 2);
        second.Children.Add(actions);

        var header = new StackPanel { Padding = new Thickness(12, 8, 12, 8), Spacing = 6 };
        header.Children.Add(first);
        header.Children.Add(second);
        noticesPanel = new Notices(updates: true).Panel;
        noticesPanel.Margin = new Thickness(16, 0, 16, 4);
        header.Children.Add(noticesPanel);

        // In a Grid: the ScrollViewer by itself puts a column narrower than the window at its right edge.
        scroller.Content = new Grid { Children = { messages } };
        // Scrolling up to read stops following the answer; back at the end follows again.
        scroller.ViewChanged += (_, e) =>
        {
            if (!e.IsIntermediate) follow = scroller.VerticalOffset >= scroller.ScrollableHeight - 40;
        };

        // Above the composer: Regenerate and Compact (the numbers are under each answer).
        var bar = new Grid { Padding = new Thickness(30, 0, 24, 0) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        // As on the Mac: small grey labels with an icon, no button frame.
        foreach (var action in new[] { regenerate, compact })
        {
            action.Style = Ui.Resource<Style>("SubtleButtonStyle", action.Style);
            action.Padding = new Thickness(6, 2, 6, 2);
            action.MinHeight = 0;
            action.Foreground = Ui.Secondary;
        }
        regenerate.Content = TurnAction("\uE72C", L.T("Regenerate"));
        compact.Content = TurnAction("\uE73F", compactCaption);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(regenerate, L.T("Regenerate"));
        var turn = Ui.Horizontal(regenerate, compact);
        turn.Spacing = 4;
        bar.Children.Add(turn);
        stats.Foreground = Ui.Secondary;
        Grid.SetColumn(stats, 1);
        bar.Children.Add(stats);

        // The composer (Mac ChatComposer): one card, the message on top, under it the
        // attach button on the left and thinking and Send on the right, all on one line.
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(input, L.T("Message"));
        input.BorderThickness = new Thickness(0);
        input.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        input.Padding = new Thickness(4, 6, 4, 6);
        input.MinHeight = 0;
        foreach (var key in new[] { "TextControlBackgroundFocused", "TextControlBackgroundPointerOver", "TextControlBackground" })
        {
            input.Resources[key] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
        foreach (var key in new[] { "TextControlBorderThemeThicknessFocused", "TextControlBorderThemeThickness" })
        {
            input.Resources[key] = new Thickness(0);
        }
        var subtle = Ui.Resource<Style>("SubtleButtonStyle", attach.Style);
        attach.Style = subtle;
        attach.VerticalAlignment = VerticalAlignment.Center;
        thinking.VerticalAlignment = VerticalAlignment.Center;
        thinking.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        thinking.BorderThickness = new Thickness(0);
        thinking.FontSize = 12;
        send.Style = Ui.Resource<Style>("AccentButtonStyle", send.Style);
        send.VerticalAlignment = VerticalAlignment.Center;
        send.Width = 34;
        send.Height = 34;
        send.Padding = new Thickness(0);
        send.CornerRadius = new CornerRadius(17);
        var tools = new Grid();
        tools.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tools.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        tools.Children.Add(attach);
        var right = Ui.Horizontal(thinking, mic, send);
        right.Spacing = 6;
        Grid.SetColumn(right, 1);
        tools.Children.Add(right);
        // Pictures waiting to be sent sit above the message.
        var card = new StackPanel { Spacing = 4 };
        card.Children.Add(attachments);
        card.Children.Add(attachNote);
        card.Children.Add(recordingBar);
        card.Children.Add(input);
        card.Children.Add(tools);
        var frame = new Border
        {
            Child = card,
            Background = Ui.CardBackground,
            BorderBrush = Ui.Stroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 6, 8, 6),
        };
        noModel.Children.Add(new FontIcon { Glyph = "\uE7B8", FontSize = 14, Foreground = Ui.Secondary, VerticalAlignment = VerticalAlignment.Center });
        noModel.Children.Add(new TextBlock { Text = L.T("No chat model yet."), Foreground = Ui.Secondary, VerticalAlignment = VerticalAlignment.Center });
        noModel.Children.Add(Ui.Button(L.T("Get a Model…"), () => App.Current.ShowSetup()));
        var composerColumn = new StackPanel();
        composerColumn.Children.Add(noModel);
        composerColumn.Children.Add(frame);
        var composer = new Border { Child = composerColumn, Padding = new Thickness(24, 4, 24, 16) };

        var main = new Grid();
        main.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        main.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        main.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        main.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        main.Children.Add(header);
        Grid.SetRow(scroller, 1);
        main.Children.Add(scroller);
        Grid.SetRow(bar, 2);
        main.Children.Add(bar);
        Grid.SetRow(composer, 3);
        main.Children.Add(composer);

        var root = new Grid();
        root.ColumnDefinitions.Add(sideColumn);
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(sideFrame);
        Grid.SetColumn(main, 1);
        root.Children.Add(main);
        return root;
    }

    /// <summary>Regenerate and Compact above the composer: an icon and a caption.</summary>
    static StackPanel TurnAction(string glyph, string text) => TurnAction(glyph, new TextBlock { Text = text, FontSize = 12 });

    static StackPanel TurnAction(string glyph, TextBlock caption)
    {
        var label = Ui.Horizontal(new FontIcon { Glyph = glyph, FontSize = 12 }, caption);
        label.Spacing = 5;
        return label;
    }

    // MARK: Rendering

    void RenderSoon()
    {
        if (renderQueued) return;
        renderQueued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            renderQueued = false;
            Render();
        });
    }

    void Render()
    {
        if (attachEpoch != chat.Epoch)
        {
            // Another chat (new, loaded, temporary): pictures waiting to go were the last one's.
            attachEpoch = chat.Epoch;
            ClearAttachments();
        }
        title.Text = chat.Temporary ? L.T("Temporary chat") : chat.Title.Length > 0 ? chat.Title : L.T("New chat");
        temporary.IsChecked = chat.Temporary;

        if (chat.Messages.Count == 0)
        {
            messages.Children.Clear();
            renderedCount = 0;
            live = null;
            var empty = new StackPanel { Spacing = 6, Margin = new Thickness(0, 120, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
            empty.Children.Add(new TextBlock { Text = chat.Temporary ? L.T("A temporary chat") : L.T("Ask anything"), FontSize = 22, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
            empty.Children.Add(Ui.Caption(chat.Temporary
                ? L.T("Nothing of it is saved: it's gone when you start another chat.")
                : L.T("Answers come from the model on this PC. Your chats stay here.")));
            messages.Children.Add(empty);
        }
        else
        {
            // Only the changed tail is drawn again: the answer being written.
            if (renderedEpoch != chat.Epoch || renderedCount < 0 || renderedCount > chat.Messages.Count || messages.Children.Count != renderedCount)
            {
                messages.Children.Clear();
                renderedCount = 0;
            }
            var from = Math.Max(0, renderedCount - 1);
            var lastMessage = chat.Messages[^1];
            if (renderedCount == chat.Messages.Count && live is { } answer && answer.Message == lastMessage && lastMessage.Streaming && answer.Update())
            {
                // The answer being written grows in place: nothing on screen is made again.
            }
            else
            {
                while (messages.Children.Count > from) messages.Children.RemoveAt(messages.Children.Count - 1);
                live = null;
                for (var i = from; i < chat.Messages.Count; i++)
                {
                    var message = chat.Messages[i];
                    var isLast = i == chat.Messages.Count - 1;
                    // In place while it can show all of it; otherwise drawn whole (an MCP record, an error, a picture).
                    if (isLast && message.Streaming && message.Role == "assistant" && !message.IsSummary
                        && new LiveAnswer(this, message) is var candidate && candidate.Update())
                    {
                        live = candidate;
                        messages.Children.Add(candidate.Root);
                    }
                    else
                    {
                        messages.Children.Add(MessageView(message, isLast));
                    }
                }
            }
            renderedCount = chat.Messages.Count;
            renderedEpoch = chat.Epoch;
        }

        var last = chat.Messages.LastOrDefault();
        regenerate.Visibility = CanChat && !chat.Busy && !chat.Compacting && last is { Role: "assistant" } ? Visibility.Visible : Visibility.Collapsed;
        compact.Visibility = !chat.Busy && ChatClient.CompactionRange(chat.Messages) is not null ? Visibility.Visible : Visibility.Collapsed;
        compact.IsEnabled = !chat.Compacting;
        // The caption names the button for screen readers too.
        compactCaption.Text = chat.Compacting ? L.T("Compacting…") : L.T("Compact");
        // The numbers are under the answer itself; the bar keeps only a compaction's problem.
        if (!chat.Compacting && last is { Role: "assistant" }) stats.Text = "";
        // One icon, its glyph changed in place: this runs for every piece of an answer.
        var sendGlyph = chat.Busy ? "" : "";
        if (sendIcon.Glyph != sendGlyph) sendIcon.Glyph = sendGlyph;
        if (!ReferenceEquals(send.Content, sendIcon)) send.Content = sendIcon;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(send, chat.Busy ? L.T("Stop") : L.T("Send"));
        ToolTipService.SetToolTip(send, chat.Busy ? L.T("Stop") : L.T("Send (Enter)"));
        // Asked again when it runs: the user may have started scrolling up meanwhile.
        if (follow) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { if (follow) scroller.ChangeView(null, scroller.ScrollableHeight, null, disableAnimation: true); });
        RenderChatsSelection();
    }

    UIElement MessageView(ChatMessage message, bool isLast)
    {
        if (message.Role == "user")
        {
            var bubble = new Border
            {
                Background = Ui.Resource<Brush>("AccentFillColorDefaultBrush", Ui.Accent),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12, 8, 12, 8),
                HorizontalAlignment = HorizontalAlignment.Right,
                MaxWidth = 640,
                Child = new TextBlock
                {
                    Text = message.Content,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                    Foreground = Ui.Resource<Brush>("TextOnAccentFillColorPrimaryBrush", Ui.CardBackground),
                },
            };
            var copyMenu = new MenuFlyout();
            var copyItem = new MenuFlyoutItem { Text = L.T("Copy") };
            copyItem.Click += (_, _) => Copy(message.Content);
            copyMenu.Items.Add(copyItem);
            var shareItem = new MenuFlyoutItem { Text = L.T("Share…") };
            shareItem.Click += (_, _) => ShareText(message.Content);
            copyMenu.Items.Add(shareItem);
            bubble.ContextFlyout = copyMenu;
            var you = new StackPanel { Spacing = 3, HorizontalAlignment = HorizontalAlignment.Right };
            you.Children.Add(new TextBlock { Text = L.T("You"), FontSize = 12, Foreground = Ui.Secondary, HorizontalAlignment = HorizontalAlignment.Right });
            if (PicturesView(message, HorizontalAlignment.Right) is { } pictures) you.Children.Add(pictures);
            if (AudioView(message, HorizontalAlignment.Right) is { } spoken) you.Children.Add(spoken);
            if (message.Content.Length > 0) you.Children.Add(bubble);
            foreach (var shown in message.Shared)
            {
                // What the user showed the model with this message (Mac adr/0030).
                var showed = Ui.Caption(L.F("Showed the model: {0}", shown.Heading));
                showed.HorizontalAlignment = HorizontalAlignment.Right;
                showed.TextTrimming = TextTrimming.CharacterEllipsis;
                showed.MaxWidth = 640;
                if (shown.Text is { } seen) ToolTipService.SetToolTip(showed, seen.Length > 600 ? seen[..600] + "…" : seen);
                you.Children.Add(showed);
            }
            if (message.ProjectFilesAdded.Count > 0)
            {
                // What the model was told came with this message (how many and which kinds; the names are for the user).
                var names = string.Join(", ", message.ProjectFilesAdded.Take(LLMTray.Core.ProjectFiles.ProjectFilesNote.ShownNames).Select(LLMTray.Core.ProjectFiles.ProjectFilesNote.Clean))
                    + (message.ProjectFilesAdded.Count > LLMTray.Core.ProjectFiles.ProjectFilesNote.ShownNames ? "…" : "");
                var told = Ui.Caption(L.F("Told the model about new project files: {0}", names));
                told.TextWrapping = TextWrapping.Wrap;
                told.MaxLines = 2;
                told.HorizontalAlignment = HorizontalAlignment.Right;
                told.MaxWidth = 640;
                you.Children.Add(told);
            }
            return you;
        }

        var stack = new StackPanel { Spacing = 6 };
        if (message.IsSummary)
        {
            // Compaction's stand-in for the messages it replaced.
            stack.Children.Add(Ui.Horizontal(new FontIcon { Glyph = "\uE8C6", FontSize = 12, Foreground = Ui.Secondary },
                new TextBlock { Text = L.T("Summary of earlier messages"), FontSize = 12, Foreground = Ui.Secondary }));
            stack.Children.Add(new Border
            {
                Child = new TextBlock { Text = message.Content, TextWrapping = TextWrapping.Wrap, FontStyle = Windows.UI.Text.FontStyle.Italic, IsTextSelectionEnabled = true, Foreground = Ui.Secondary },
                BorderBrush = Ui.Stroke,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 10, 14, 10),
            });
            return stack;
        }
        stack.Children.Add(Who(message));

        if (message.Reasoning.Length > 0)
        {
            var thought = new TextBlock
            {
                Text = message.Reasoning.Trim(),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Foreground = Ui.Secondary,
                FontSize = 13,
            };
            var thinkingNow = message.Streaming && message.Content.Length == 0;
            var expander = new Expander
            {
                Header = thinkingNow ? L.T("Thinking…") : L.T("Thought process"),
                Content = thought,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                IsExpanded = openThoughts.Contains(message),
            };
            expander.Expanding += (_, _) => openThoughts.Add(message);
            expander.Collapsed += (_, _) => openThoughts.Remove(message);
            stack.Children.Add(expander);
        }

        if (message.Content.Length > 0 || (message.Streaming && message.Reasoning.Length == 0))
        {
            var body = new StackPanel { Spacing = 8 };
            if (message.Content.Length == 0)
            {
                body.Children.Add(new ProgressRing { IsActive = true, Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Left });
            }
            foreach (var block in Markdown.Parse(message.Content)) body.Children.Add(BlockView(block));
            stack.Children.Add(new Border
            {
                Child = body,
                Background = Ui.CardBackground,
                BorderBrush = Ui.Stroke,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 10, 14, 10),
            });
        }

        if (PicturesView(message, HorizontalAlignment.Left) is { } made) stack.Children.Add(made);
        if (AudioView(message, HorizontalAlignment.Left) is { } music) stack.Children.Add(music);
        if (DocumentsView(message) is { } documents) stack.Children.Add(documents);

        if (message.Activity is { } activity)
        {
            var doing = Ui.Horizontal(new ProgressRing { IsActive = true, Width = 14, Height = 14 }, Ui.Caption(Activity(activity)));
            stack.Children.Add(doing);
        }

        if (message.Error is { } error)
        {
            stack.Children.Add(Ui.Caption(error, Ui.Red));
            // The chat outgrew the model's context: a summary of its middle makes room.
            if (message.ContextFull && isLast && !chat.Busy && ChatClient.CompactionRange(chat.Messages) is not null)
            {
                stack.Children.Add(Ui.Button(L.T("Compact the chat and try again"), () => _ = CompactAsync(retry: true), accent: true));
            }
        }

        if (message.McpCalls.Count > 0) stack.Children.Add(McpCallsView(message));

        if (!message.Streaming && message.Sources.Count > 0)
        {
            // Where the tools' facts came from, with the credit their services ask for.
            var sources = new StackPanel { Spacing = 2 };
            sources.Children.Add(Ui.Caption(L.T("Sources")));
            foreach (var source in message.Sources)
            {
                var line = Ui.Caption(source);
                line.IsTextSelectionEnabled = true;
                sources.Children.Add(line);
            }
            stack.Children.Add(sources);
        }

        if (!message.Streaming && message.Citations.Count > 0) stack.Children.Add(CitationsView(message));

        if (!message.Streaming && message.Content.Length > 0)
        {
            var copy = new Button { Content = Ui.Horizontal(new FontIcon { Glyph = "", FontSize = 12 }, new TextBlock { Text = L.T("Copy"), FontSize = 12 }) };
            copy.Style = Ui.Resource<Style>("SubtleButtonStyle", copy.Style);
            copy.Click += (_, _) => Copy(message.Content);
            var share = new Button { Content = Ui.Horizontal(new FontIcon { Glyph = "\uE72D", FontSize = 12 }, new TextBlock { Text = L.T("Share…"), FontSize = 12 }) };
            share.Style = copy.Style;
            share.Click += (_, _) => ShareText(message.Content);
            var actions = Ui.Horizontal(copy, share);
            if (message.Stats is { } s && s.Summary() is { Length: > 0 } summary)
            {
                var info = Ui.Caption(summary);
                info.VerticalAlignment = VerticalAlignment.Center;
                actions.Children.Add(info);
            }
            stack.Children.Add(actions);
        }
        return stack;
    }

    /// <summary>What each MCP call did, as approved: saved with the answer.</summary>
    static UIElement McpCallsView(ChatMessage message)
    {
        var calls = new StackPanel { Spacing = 2 };
        foreach (var call in message.McpCalls)
        {
            var outcome = call.Outcome switch
            {
                "done" => L.T("done"),
                "failed" => L.T("failed"),
                "denied" => L.T("denied"),
                "unknown" => L.T("outcome unknown"),
                _ => L.T("not sent"),
            };
            var line = Ui.Caption($"{call.Server} · {call.Tool} {call.Arguments} — {outcome}",
                call.Outcome is "done" ? null : call.Outcome == "denied" ? Ui.Gray : Ui.Orange);
            line.IsTextSelectionEnabled = true;
            line.MaxLines = 3;
            line.TextTrimming = TextTrimming.CharacterEllipsis;
            calls.Children.Add(line);
        }
        return calls;
    }

    /// <summary>The app's mark, decoded once for every answer (a new image per answer would blink in).</summary>
    static Microsoft.UI.Xaml.Media.Imaging.BitmapImage? mark;

    static UIElement Who(ChatMessage message) => Ui.Horizontal(
        new Image { Source = mark ??= new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "Square44x44Logo.png"))), Width = 16, Height = 16 },
        new TextBlock { Text = message.Model ?? L.T("Assistant"), FontSize = 12, Foreground = Ui.Secondary });

    LiveAnswer? live;

    /// <summary>
    /// The answer being written, changed in place as it grows (Mac: the
    /// bubble updates, nothing blinks): its name line, thoughts, text,
    /// waiting ring and tool line are made once and kept; only the last
    /// paragraph or two of the text are made again. Anything else showing
    /// up mid-answer (an error, an MCP record, a picture) draws it whole.
    /// </summary>
    sealed class LiveAnswer(ChatWindow window, ChatMessage message)
    {
        public ChatMessage Message { get; } = message;
        UIElement? calls;
        int callsShown;
        public StackPanel Root { get; } = new() { Spacing = 6 };
        readonly UIElement who = Who(message);
        Expander? thought;
        TextBlock? thoughtText;
        Border? card;
        readonly StackPanel body = new() { Spacing = 8 };
        readonly ProgressRing waiting = new() { IsActive = true, Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Left };
        TextBlock? doingText;
        UIElement? doing;
        /// <summary>The blocks drawn, one view each in <c>body</c>.</summary>
        IReadOnlyList<MdBlock> shown = [];

        /// <summary>False when the answer now needs drawing whole.</summary>
        public bool Update()
        {
            var m = Message;
            // Only what this view draws: an error or a picture needs the whole view.
            if (m.Error is not null || m.Images.Count > 0 || !m.Streaming) return false;
            var parts = new List<UIElement> { who };
            if (m.Reasoning.Length > 0)
            {
                if (thought is null)
                {
                    thoughtText = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Foreground = Ui.Secondary, FontSize = 13 };
                    thought = new Expander
                    {
                        Content = thoughtText,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        IsExpanded = window.openThoughts.Contains(m),
                    };
                    thought.Expanding += (_, _) => window.openThoughts.Add(m);
                    thought.Collapsed += (_, _) => window.openThoughts.Remove(m);
                }
                var header = m.Content.Length == 0 ? L.T("Thinking…") : L.T("Thought process");
                if (!Equals(thought.Header, header)) thought.Header = header;
                var reasoning = m.Reasoning.Trim();
                if (thoughtText!.Text != reasoning) thoughtText.Text = reasoning;
                parts.Add(thought);
            }
            if (m.Content.Length > 0 || m.Reasoning.Length == 0)
            {
                card ??= new Border
                {
                    Child = body,
                    Background = Ui.CardBackground,
                    BorderBrush = Ui.Stroke,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(14, 10, 14, 10),
                };
                if (m.Content.Length == 0)
                {
                    if (body.Children.Count != 1 || body.Children[0] != waiting)
                    {
                        body.Children.Clear();
                        body.Children.Add(waiting);
                        shown = [];
                    }
                }
                else
                {
                    if (body.Children.Count > 0 && body.Children[0] == waiting)
                    {
                        body.Children.Clear();
                        shown = [];
                    }
                    // Each block keeps its view: one that's the same stays, one that grew (the last
                    // paragraph, a code block being written) is changed in place, and only one of
                    // another kind is made again. Made again every 50 ms, the end of an answer blinked.
                    var parsed = Markdown.Parse(m.Content);
                    while (body.Children.Count > parsed.Count) body.Children.RemoveAt(body.Children.Count - 1);
                    for (var i = 0; i < parsed.Count; i++)
                    {
                        if (i < shown.Count && i < body.Children.Count)
                        {
                            if (Markdown.Same(shown[i], parsed[i]) || UpdateBlockView(body.Children[i], parsed[i])) continue;
                            body.Children[i] = BlockView(parsed[i]);
                        }
                        else if (i < body.Children.Count)
                        {
                            body.Children[i] = BlockView(parsed[i]);
                        }
                        else
                        {
                            body.Children.Add(BlockView(parsed[i]));
                        }
                    }
                    shown = parsed;
                }
                parts.Add(card);
            }
            if (m.Activity is { } activity)
            {
                if (doing is null)
                {
                    doingText = Ui.Caption("");
                    doing = Ui.Horizontal(new ProgressRing { IsActive = true, Width = 14, Height = 14 }, doingText);
                }
                doingText!.Text = Activity(activity);
                parts.Add(doing);
            }
            if (m.McpCalls.Count > 0)
            {
                // The records of MCP calls, made again only when one is added.
                if (calls is null || callsShown != m.McpCalls.Count)
                {
                    calls = McpCallsView(m);
                    callsShown = m.McpCalls.Count;
                }
                parts.Add(calls);
            }
            // Only a part coming or going changes the column, and the others stay where they are
            // (taken out and put back, an open thought would lose its place and selection).
            for (var i = Root.Children.Count - 1; i >= 0; i--)
            {
                if (!parts.Contains(Root.Children[i])) Root.Children.RemoveAt(i);
            }
            for (var i = 0; i < parts.Count; i++)
            {
                if (i < Root.Children.Count && Root.Children[i] == parts[i]) continue;
                Root.Children.Insert(i, parts[i]);
            }
            return true;
        }
    }

    /// <summary>What the answer shows while a tool runs.</summary>
    static string Activity(string tool) => tool.ToLowerInvariant() switch
    {
        "mcp" => L.T("Starting MCP servers…"),
        "approval" => L.T("Waiting for your answer…"),
        "web_search" => L.T("Searching…"),
        "get_weather" => L.T("Checking the weather…"),
        "calculate" => L.T("Calculating…"),
        "convert_currency" => L.T("Checking exchange rates…"),
        "get_country_info" => L.T("Looking up the country…"),
        "get_current_time" => L.T("Checking the time…"),
        _ => L.F("Using {0}…", tool),
    };

    static UIElement BlockView(MdBlock block)
    {
        switch (block)
        {
            case MdBlock.Heading h:
            {
                var heading = Text(h.Runs, size: h.Level switch { 1 => 22, 2 => 19, 3 => 16, _ => 14 }, bold: true);
                heading.Tag = $"heading{h.Level}";
                return heading;
            }
            case MdBlock.Paragraph p:
            {
                var paragraph = Text(p.Runs);
                paragraph.Tag = "paragraph";
                return paragraph;
            }
            case MdBlock.Quote q:
                return new Border
                {
                    BorderBrush = Ui.Stroke,
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    Padding = new Thickness(10, 0, 0, 0),
                    Child = Text(q.Runs, secondary: true),
                    Tag = "quote",
                };
            case MdBlock.List l:
            {
                var list = new StackPanel { Spacing = 3 };
                for (var i = 0; i < l.Items.Count; i++)
                {
                    var row = new Grid { ColumnSpacing = 6 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.Children.Add(new TextBlock { Text = l.Ordered ? $"{l.Start + i}." : "•", HorizontalAlignment = HorizontalAlignment.Right, Foreground = Ui.Secondary });
                    var text = Text(l.Items[i]);
                    Grid.SetColumn(text, 1);
                    row.Children.Add(text);
                    list.Children.Add(row);
                }
                return list;
            }
            case MdBlock.Code c:
            {
                var code = new TextBlock { Text = c.Text, FontFamily = Ui.Mono, FontSize = 13, IsTextSelectionEnabled = true };
                var copy = new Button { Content = new FontIcon { Glyph = "", FontSize = 12 }, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
                copy.Style = Ui.Resource<Style>("SubtleButtonStyle", copy.Style);
                ToolTipService.SetToolTip(copy, L.T("Copy the code"));
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(copy, L.T("Copy the code"));
                // What's shown when clicked: the block may have grown since it was made.
                copy.Click += (_, _) => Copy(code.Text);
                var grid = new Grid();
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                grid.Children.Add(Ui.Caption(c.Language.Length > 0 ? c.Language : "code"));
                grid.Children.Add(copy);
                // A long block scrolls inside itself instead of filling the conversation.
                var scroll = new ScrollViewer
                {
                    Content = code,
                    MaxHeight = 480,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollMode = ScrollMode.Auto,
                };
                Grid.SetRow(scroll, 1);
                grid.Children.Add(scroll);
                return new Border
                {
                    Child = grid,
                    Background = Ui.Resource<Brush>("SubtleFillColorSecondaryBrush", Ui.CardBackground),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 6, 10, 8),
                    // What changes as it's written (UpdateBlockView).
                    Tag = new CodeView(c.Language, code),
                };
            }
            case MdBlock.Table t:
            {
                var grid = new Grid { ColumnSpacing = 16, RowSpacing = 4 };
                var columns = Math.Max(t.Header.Count, t.Rows.Count == 0 ? 0 : t.Rows.Max(r => r.Count));
                for (var c = 0; c < columns; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var all = new List<IReadOnlyList<string>> { t.Header };
                all.AddRange(t.Rows);
                for (var r = 0; r < all.Count; r++)
                {
                    grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    for (var c = 0; c < all[r].Count && c < columns; c++)
                    {
                        var cell = Text(Markdown.Inline(all[r][c]), bold: r == 0);
                        Grid.SetRow(cell, r);
                        Grid.SetColumn(cell, c);
                        grid.Children.Add(cell);
                    }
                }
                return new ScrollViewer { Content = grid, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Auto };
            }
            default:
                return new Microsoft.UI.Xaml.Shapes.Rectangle { Height = 1, Fill = Ui.Stroke, Margin = new Thickness(0, 4, 0, 4) };
        }
    }

    /// <summary>A code block's view: its language and the text that grows.</summary>
    sealed record CodeView(string Language, TextBlock Code);

    /// <summary>
    /// The view of a block changed in place to show <paramref name="next"/>, when
    /// it's of the same kind: text of a paragraph, heading or quote, a code
    /// block's code. False when it has to be made again.
    /// </summary>
    static bool UpdateBlockView(UIElement view, MdBlock next)
    {
        switch (next)
        {
            case MdBlock.Paragraph p when view is TextBlock { Tag: "paragraph" } text:
                Fill(text, p.Runs);
                return true;
            case MdBlock.Heading h when view is TextBlock { Tag: string tag } text && tag == $"heading{h.Level}":
                Fill(text, h.Runs);
                return true;
            case MdBlock.Quote q when view is Border { Tag: "quote", Child: TextBlock text }:
                Fill(text, q.Runs);
                return true;
            case MdBlock.Code c when view is Border { Tag: CodeView code } && code.Language == c.Language:
                if (code.Code.Text != c.Text) code.Code.Text = c.Text;
                return true;
            default:
                return false;
        }
    }

    static TextBlock Text(IReadOnlyList<MdRun> runs, double size = 14, bool bold = false, bool secondary = false)
    {
        var block = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = size };
        if (bold) block.FontWeight = FontWeights.SemiBold;
        if (secondary) block.Foreground = Ui.Secondary;
        Fill(block, runs);
        return block;
    }

    /// <summary>The block's text, as runs: what was there before goes.</summary>
    static void Fill(TextBlock block, IReadOnlyList<MdRun> runs)
    {
        block.Inlines.Clear();
        foreach (var run in runs)
        {
            Inline inline;
            var text = new Microsoft.UI.Xaml.Documents.Run { Text = run.Text };
            if (run.Bold) text.FontWeight = FontWeights.SemiBold;
            if (run.Italic) text.FontStyle = Windows.UI.Text.FontStyle.Italic;
            if (run.Strike) text.TextDecorations = Windows.UI.Text.TextDecorations.Strikethrough;
            if (run.Code)
            {
                text.FontFamily = Ui.Mono;
                text.Foreground = Ui.Accent;
            }
            if (run.Link is { } link && Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            {
                var hyperlink = new Hyperlink { NavigateUri = uri };
                hyperlink.Inlines.Add(text);
                inline = hyperlink;
            }
            else
            {
                inline = text;
            }
            block.Inlines.Add(inline);
        }
    }

    string? renderedStatus;
    bool? lastCanChat;

    /// <summary>A model a send goes to (Mac canChat): the one in the picker, which a send names, or the one running.</summary>
    bool CanChat => App.Current.Host.State is { Status: HostStatus.Running or HostStatus.Loading }
        || (model.SelectedItem as ComboBoxItem)?.Tag is string picked && App.Current.Library.Current.Resolve(picked) is not null;
    readonly FontIcon startStopIcon = new() { FontSize = 14 };

    void RenderStatus()
    {
        var app = App.Current;
        var host = app.Host.State;
        var (text, color) = Status.Of(host);
        // What's running and where, or why not; the API's address when nothing is.
        var problem = host.Status == HostStatus.Failed ? host.Message : app.ProxyError;
        var running = host.Status is HostStatus.Running or HostStatus.Loading ? host.Model : null;
        var line = new List<string>();
        if (running is not null) line.Add(Ui.Size(running.SizeBytes));
        // Somewhere else than chosen (adr/0028): where, and why.
        if (host.Note is { } note && running is not null) line.Add(note);
        else if (Status.Device(host) is { } device) line.Add(device);
        if (line.Count == 0) line.Add(L.F("API at {0}", Core.AppInfo.ApiBaseUrl));
        var shown = problem ?? string.Join(" · ", line);
        // Start the picked model, or stop the one running.
        var stop = running is not null;
        var enabled = stop || PickedOrLast() is not null;
        // Everything this shows: nothing is set again while it's the same (the host reports each request).
        var key = $"{host.Status}|{host.ActiveRequests > 0}|{text}|{problem is null}|{shown}|{stop}|{enabled}|{CanChat}";
        if (key == renderedStatus) return;
        renderedStatus = key;
        // The same test as Send's.
        var canChat = CanChat;
        noModel.Visibility = canChat ? Visibility.Collapsed : Visibility.Visible;
        // Regenerate follows too (not on the first drawing: the window isn't built yet).
        var changed = lastCanChat is not null && canChat != lastCanChat;
        lastCanChat = canChat;
        if (changed) Render();
        status.Text = text;
        dot.Fill = color;
        loading.IsActive = host.Status == HostStatus.Loading;
        loading.Visibility = loading.IsActive ? Visibility.Visible : Visibility.Collapsed;
        facts.Text = shown;
        facts.Foreground = problem is null ? Ui.Secondary : Ui.Red;
        ToolTipService.SetToolTip(facts, shown);
        // One icon, its glyph changed in place.
        startStopIcon.Glyph = stop ? "\uE71A" : "\uE768";
        if (!ReferenceEquals(startStop.Content, startStopIcon)) startStop.Content = startStopIcon;
        var tip = stop ? L.T("Unload the model") : L.T("Load the model");
        ToolTipService.SetToolTip(startStop, tip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(startStop, tip);
        startStop.IsEnabled = enabled;
    }

    /// <summary>The model in the picker, or the last one loaded.</summary>
    Core.Models.ModelEntry? PickedOrLast()
    {
        var catalog = App.Current.Library.Current;
        var name = (model.SelectedItem as ComboBoxItem)?.Tag as string ?? App.Current.Settings.LastModel;
        return name is null ? null : catalog.Resolve(name);
    }

    void StartOrStop()
    {
        var host = App.Current.Host.State;
        if (host.Status is HostStatus.Running or HostStatus.Loading) _ = App.Current.StopAsync();
        else if (PickedOrLast() is { } entry) _ = App.Current.LoadAsync(entry);
    }

    void ToggleSidebar()
    {
        var shown = sideColumn.Width.Value > 0;
        sideColumn.Width = new GridLength(shown ? 0 : 260);
        if (sideFrame is not null) sideFrame.Visibility = shown ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>In front now, or was until the click on the tray icon (the taskbar) took the front from it.</summary>
    public bool IsForeground => foreground
        // It lost the front to the taskbar, and the taskbar still has it: this very click on the icon.
        || (deactivatedToTaskbar && ForegroundIsTaskbar() && DateTime.UtcNow - deactivatedAt < TimeSpan.FromSeconds(10));

    bool deactivatedToTaskbar;

    static bool ForegroundIsTaskbar()
    {
        var name = new System.Text.StringBuilder(64);
        return GetClassNameW(GetForegroundWindow(), name, name.Capacity) > 0
            && name.ToString() is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "NotifyIconOverflowWindow" or "TopLevelWindowForOverflowXamlIsland";
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int GetClassNameW(IntPtr hwnd, System.Text.StringBuilder name, int capacity);

    /// <summary>Get models (Mac: the header's download button): the download window over the chat.</summary>
    public async Task GetModelsAsync()
    {
        try
        {
            AppWindow.Show();
            Activate();
            var dialog = new DownloadDialog { XamlRoot = Content.XamlRoot };
            await dialog.ShowAsync();
        }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // Another dialog is open: the user finishes that one first.
        }
    }

    string? renderedModels;
    /// <summary>The list changed while it was open: it's made again when it closes.</summary>
    bool modelsWaiting;

    void RenderModels()
    {
        var models = App.Current.Library.Current.Models;
        var loaded = App.Current.Host.State is { Status: HostStatus.Running or HostStatus.Loading, Model: { } m } ? m.Name : null;
        // The list is made again only when the models or the loaded one changed, and never under an
        // open list: the host reports every request's start and end, and a rescan may find the same.
        var key = string.Join("\n", models.Select(e => e.Name)) + "\n\n" + loaded;
        // Back to what's shown while the list was open: nothing waits any more.
        if (key == renderedModels) modelsWaiting = false;
        if (key != renderedModels && model.IsDropDownOpen)
        {
            modelsWaiting = true;
        }
        else if (key != renderedModels)
        {
            renderedModels = key;
            modelsWaiting = false;
            rendering = true;
            try
            {
                var picked = (model.SelectedItem as ComboBoxItem)?.Tag as string;
                model.Items.Clear();
                foreach (var entry in models)
                {
                    model.Items.Add(new ComboBoxItem { Content = entry.Name, Tag = entry.Name });
                }
                // What a send goes to, always shown: the picked one, the loaded one, the last one, or the first.
                // A list with models and nothing in it read as "no model" while the Load button had one.
                var last = App.Current.Library.Current.Resolve(App.Current.Settings.LastModel)?.Name;
                // The first that's still in the list: a picked model deleted or in another folder falls through.
                var want = new[] { picked, loaded, last, models.FirstOrDefault()?.Name }.FirstOrDefault(n => n is not null && models.Any(e => e.Name == n));
                model.SelectedItem = model.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == want);
                model.PlaceholderText = model.Items.Count == 0 ? L.T("No models yet: Get models (↓)") : L.T("Choose a model");
            }
            finally
            {
                rendering = false;
            }
        }
        // Load follows the picker as it is now.
        RenderStatus();
    }

    /// <summary>Projects whose chats are hidden in the sidebar (open by default).</summary>
    readonly HashSet<Guid> collapsed = [];

    static ListViewItem Header(string text) => new()
    {
        Content = new TextBlock { Text = text, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Ui.Secondary },
        IsEnabled = false,
        MinHeight = 28,
    };

    /// <summary>
    /// The sidebar (Mac adr/0006): pinned chats, then projects with their
    /// chats, then the rest by date. A search lists every match by date.
    /// </summary>
    /// <summary>What the sidebar shows, as of its last drawing: drawn again only when it differs.</summary>
    string? renderedChats;

    void RenderChats()
    {
        rendering = true;
        try
        {
            var query = search.Text.Trim();
            var library = App.Current.ChatLibrary;
            var (projects, pinned, map) = library.Read(l => (l.Projects.ToList(), l.Pinned.ToList(), new Dictionary<Guid, Guid>(l.ProjectOfChat)));
            var every = store.List();
            var all = every.Where(c => query.Length == 0
                || c.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || c.Preview.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();
            // An answer saved in the chat already on top, a search that matches the same: nothing to draw again
            // (the list was emptied and filled after every answer and every key typed).
            var key = string.Join("\n", [
                // What the rows' menus and marks depend on besides the chats: Memory on (Remember This Chat), project files on.
                query, $"{library.Unreadable}|{library.SaveFailed}|{App.Current.Memory.Settings.Enabled}|{App.Current.Settings.ProjectFiles}",
                // Instructions too: a project's menu holds the project as it was drawn.
                string.Join(",", projects.Select(p => $"{p.Id}:{p.Name}:{collapsed.Contains(p.Id)}:{p.Instructions.GetHashCode()}")),
                string.Join(",", pinned), string.Join(",", map.Select(kv => $"{kv.Key}>{kv.Value}")),
                .. all.Select(c => $"{c.Id}|{c.Title}|{c.Preview}|{Group(c.UpdatedAt)}"), every.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            if (key == renderedChats)
            {
                rendering = false;
                RenderChatsSelection();
                return;
            }
            renderedChats = key;
            chats.Items.Clear();
            projectMarks.Clear();
            if (query.Length == 0)
            {
                var pins = pinned.Select(id => all.FirstOrDefault(c => c.Id == id)).OfType<ChatSummary>().ToList();
                if (pins.Count > 0)
                {
                    chats.Items.Add(Header(L.T("Pinned")));
                    foreach (var c in pins) chats.Items.Add(ChatItem(c, projects, pinned: true, indent: false));
                }
                chats.Items.Add(Header(L.T("Projects")));
                if (library.Unreadable)
                {
                    chats.Items.Add(new ListViewItem { Content = Ui.Caption(L.T("The projects file couldn't be read, so changes to projects and pins aren't saved. A copy of it is kept beside it.")), IsEnabled = false });
                }
                else if (library.SaveFailed)
                {
                    chats.Items.Add(new ListViewItem { Content = Ui.Caption(L.T("Changes to projects and pins couldn't be saved.")), IsEnabled = false });
                }
                foreach (var project in projects.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    var open = !collapsed.Contains(project.Id);
                    chats.Items.Add(ProjectItem(project, open));
                    if (!open) continue;
                    foreach (var c in all.Where(c => map.GetValueOrDefault(c.Id) == project.Id && !pinned.Contains(c.Id)))
                    {
                        chats.Items.Add(ChatItem(c, projects, pinned: false, indent: true));
                    }
                }
                chats.Items.Add(new ListViewItem
                {
                    Content = Ui.Horizontal(new FontIcon { Glyph = "\uE710", FontSize = 12, Foreground = Ui.Secondary }, new TextBlock { Text = L.T("New Project…"), Foreground = Ui.Secondary }),
                    Tag = "new-project",
                    MinHeight = 32,
                });
                // The rest by date: not pinned, in no project that's there.
                all = all.Where(c => !pinned.Contains(c.Id) && !(map.TryGetValue(c.Id, out var p) && projects.Any(x => x.Id == p))).ToList();
            }
            string? group = null;
            foreach (var c in all)
            {
                var g = Group(c.UpdatedAt);
                if (g != group)
                {
                    group = g;
                    chats.Items.Add(Header(g));
                }
                chats.Items.Add(ChatItem(c, projects, pinned: pinned.Contains(c.Id), indent: false));
            }
            if (all.Count == 0)
            {
                // Search: nothing matched. Otherwise only when there's no chat at all (project chats and pins are above).
                if (query.Length > 0) chats.Items.Add(new ListViewItem { Content = Ui.Caption(L.T("No chat matches.")), IsEnabled = false });
                else if (every.Count == 0) chats.Items.Add(new ListViewItem { Content = Ui.Caption(L.T("Your chats appear here.")), IsEnabled = false });
            }
        }
        finally
        {
            rendering = false;
        }
        RenderChatsSelection();
    }

    ListViewItem ProjectItem(ChatProject project, bool open)
    {
        // While its files are read: a small ring; a mark when some couldn't be (adr/0021).
        var ring = new ProgressRing { Width = 12, Height = 12, MinWidth = 12, MinHeight = 12, IsActive = false, Visibility = Visibility.Collapsed };
        var warning = new FontIcon { Glyph = "\uE7BA", FontSize = 12, Foreground = Ui.Secondary, Visibility = Visibility.Collapsed };
        var item = new ListViewItem
        {
            Content = Ui.Horizontal(new FontIcon { Glyph = open ? "\uE838" : "\uE8B7", FontSize = 13 }, new TextBlock { Text = project.Name, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeights.SemiBold }, ring, warning),
            Tag = project,
            MinHeight = 32,
        };
        projectMarks[project.Id] = (ring, warning, item);
        UpdateProjectMark(project.Id);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item, L.F("Project {0}", project.Name));
        var menu = new MenuFlyout();
        var start = new MenuFlyoutItem { Text = L.T("New Chat in Project") };
        start.Click += (_, _) => NewChatIn(project.Id);
        var files = new MenuFlyoutItem { Text = L.T("Files…") };
        files.Click += async (_, _) => await ProjectFilesAsync(project);
        var instructions = new MenuFlyoutItem { Text = L.T("Instructions…") };
        instructions.Click += async (_, _) => await ProjectInstructionsAsync(project);
        var rename = new MenuFlyoutItem { Text = L.T("Rename…") };
        rename.Click += async (_, _) => await RenameProjectAsync(project);
        var delete = new MenuFlyoutItem { Text = L.T("Delete Project…") };
        delete.Click += async (_, _) => await DeleteProjectAsync(project);
        menu.Items.Add(start);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(files);
        menu.Items.Add(instructions);
        menu.Items.Add(rename);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(delete);
        item.ContextFlyout = menu;
        return item;
    }

    ListViewItem ChatItem(ChatSummary c, IReadOnlyList<ChatProject> projects, bool pinned, bool indent)
    {
        var item = new ListViewItem
        {
            Content = new TextBlock { Text = c.Title, TextTrimming = TextTrimming.CharacterEllipsis },
            Tag = c,
            Padding = indent ? new Thickness(28, 0, 12, 0) : new Thickness(12, 0, 12, 0),
        };
        ToolTipService.SetToolTip(item, c.Preview.Length > 0 ? c.Preview : c.Title);
        var menu = new MenuFlyout();
        var rename = new MenuFlyoutItem { Text = L.T("Rename…") };
        rename.Click += async (_, _) => await RenameAsync(c);
        menu.Items.Add(rename);
        var pin = new MenuFlyoutItem { Text = pinned ? L.T("Unpin") : L.T("Pin") };
        pin.Click += (_, _) => App.Current.ChatLibrary.SetPinned(c.Id, !pinned);
        menu.Items.Add(pin);
        // Move to a project, or out of one.
        var move = new MenuFlyoutSubItem { Text = L.T("Move to Project") };
        var current = App.Current.ChatLibrary.ProjectOf(c.Id);
        foreach (var project in projects.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var to = new ToggleMenuFlyoutItem { Text = project.Name, IsChecked = current?.Id == project.Id };
            to.Click += (_, _) => App.Current.ChatLibrary.Move(c.Id, project.Id);
            move.Items.Add(to);
        }
        if (projects.Count > 0) move.Items.Add(new MenuFlyoutSeparator());
        var newProject = new MenuFlyoutItem { Text = L.T("New Project…") };
        newProject.Click += async (_, _) => await NewProjectAsync(c.Id);
        move.Items.Add(newProject);
        if (current is not null)
        {
            var none = new MenuFlyoutItem { Text = L.T("Remove from Project") };
            none.Click += (_, _) => App.Current.ChatLibrary.Move(c.Id, null);
            move.Items.Add(none);
        }
        menu.Items.Add(move);
        if (App.Current.Memory.Settings.Enabled)
        {
            // "Don't remember this chat" (adr/0018): nothing more is learned from it.
            var remember = new ToggleMenuFlyoutItem { Text = L.T("Remember This Chat"), IsChecked = !App.Current.Memory.IsOptedOut(c.Id) };
            remember.Click += (_, _) => App.Current.Memory.SetOptedOut(c.Id, !remember.IsChecked, forgetLearned: false);
            menu.Items.Add(remember);
        }
        var delete = new MenuFlyoutItem { Text = L.T("Delete") };
        delete.Click += async (_, _) => await DeleteAsync(c);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(delete);
        item.ContextFlyout = menu;
        return item;
    }

    /// <summary>A new chat that starts in <paramref name="project"/>: mapped before its first message, so that message already has its instructions.</summary>
    void NewChatIn(Guid project)
    {
        temporary.IsChecked = false;
        chat.New();
        App.Current.ChatLibrary.Move(chat.EnsureId(), project);
        collapsed.Remove(project);
        RenderChats();
        input.Focus(FocusState.Programmatic);
    }

    async Task<string?> AskTextAsync(string title, string text, string placeholder, bool multiline, string primary)
    {
        var box = new TextBox
        {
            Text = text, PlaceholderText = placeholder, AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            MinWidth = 420, MinHeight = multiline ? 160 : 0, MaxHeight = multiline ? 360 : double.PositiveInfinity,
        };
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = title,
            Content = box,
            PrimaryButtonText = primary,
            CloseButtonText = L.T("Cancel"),
            DefaultButton = multiline ? ContentDialogButton.None : ContentDialogButton.Primary,
        };
        try
        {
            return await dialog.ShowAsync() == ContentDialogResult.Primary ? box.Text : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    async Task NewFromRowAsync()
    {
        await NewProjectAsync(null);
        // Made or cancelled, the selection goes back to the open chat.
        RenderChatsSelection();
    }

    /// <summary>A new project; <paramref name="moving"/>: a chat that goes into it.</summary>
    async Task NewProjectAsync(Guid? moving)
    {
        if (await AskTextAsync(L.T("New Project"), "", L.T("Name"), multiline: false, L.T("Create")) is not { } name || name.Trim().Length == 0) return;
        var project = App.Current.ChatLibrary.AddProject(name);
        if (moving is { } chatId) App.Current.ChatLibrary.Move(chatId, project.Id);
    }

    async Task RenameProjectAsync(ChatProject project)
    {
        if (await AskTextAsync(L.T("Rename Project"), project.Name, L.T("Name"), multiline: false, L.T("Rename")) is { } name) App.Current.ChatLibrary.RenameProject(project.Id, name);
    }

    async Task ProjectInstructionsAsync(ChatProject project)
    {
        var text = await AskTextAsync(L.F("Instructions for {0}", project.Name), project.Instructions,
            L.T("What every chat in this project should know or do: the subject, the style, what to avoid. Sent with each message."), multiline: true, L.T("Save"));
        if (text is not null) App.Current.ChatLibrary.SetInstructions(project.Id, text);
    }

    async Task DeleteProjectAsync(ChatProject project)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = L.T("Delete this project?"),
            Content = L.T("Its chats stay, back among the recents; the project's instructions and files are deleted."),
            PrimaryButtonText = L.T("Delete Project"),
            CloseButtonText = L.T("Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        try
        {
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                App.Current.ChatLibrary.DeleteProject(project.Id);
                // Its copies and index go too (a deletion record first, finished at the next launch if cut short).
                App.Current.ProjectFiles.DeleteProject(project.Id);
            }
        }
        catch (Exception)
        {
        }
    }

    void RenderChatsSelection()
    {
        rendering = true;
        try
        {
            chats.SelectedItem = chats.Items.OfType<ListViewItem>().FirstOrDefault(i => i.Tag is ChatSummary s && s.Id == chat.Id);
        }
        finally
        {
            rendering = false;
        }
    }

    static string Group(DateTimeOffset when)
    {
        var day = when.ToLocalTime().Date;
        var today = DateTime.Today;
        if (day == today) return L.T("Today");
        if (day == today.AddDays(-1)) return L.T("Yesterday");
        if (day > today.AddDays(-7)) return L.T("Previous 7 days");
        if (day > today.AddDays(-30)) return L.T("Previous 30 days");
        return L.T("Older");
    }

    async Task RenameAsync(ChatSummary c)
    {
        var box = new TextBox { Text = c.Title };
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = L.T("Rename chat"),
            Content = box,
            PrimaryButtonText = L.T("Rename"),
            CloseButtonText = L.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(box.Text)) return;
            if (c.Id == chat.Id) chat.Rename(box.Text);
            else store.Rename(c.Id, box.Text);
        }
        catch (Exception)
        {
            // Another dialog is open: nothing renamed.
        }
    }

    async Task DeleteAsync(ChatSummary c)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = L.F("Delete “{0}”?", c.Title),
            Content = L.T("The chat is removed from this PC."),
            PrimaryButtonText = L.T("Delete"),
            CloseButtonText = L.T("Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            if (c.Id == chat.Id) chat.New();
            store.Delete(c.Id);
            App.Current.ChatLibrary.Forget(c.Id);
            // What was learned only from it goes too (adr/0018).
            App.Current.Memory.ChatDeleted(c.Id);
        }
        catch (Exception)
        {
        }
    }

    static void Copy(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
    }

    void Size(int width, int height)
    {
        var scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        if (scale <= 0) scale = 1;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var w = (int)Math.Min(width * scale, area.Width * 0.95);
        var h = (int)Math.Min(height * scale, area.Height * 0.95);
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)Math.Min(640 * scale, w);
            presenter.PreferredMinimumHeight = (int)Math.Min(480 * scale, h);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern uint GetDpiForWindow(IntPtr hwnd);
}
