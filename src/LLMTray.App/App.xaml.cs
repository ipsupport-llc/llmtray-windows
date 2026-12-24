using LLMTray.App.Interop;
using System.Net;
using LLMTray.Core;
using LLMTray.Core.Downloads;
using LLMTray.Core.Models;
using LLMTray.Core.Proxy;
using LLMTray.Core.Runtime;
using LLMTray.Core.Settings;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace LLMTray.App;

public partial class App : Application
{
    MainWindow? window;
    AboutWindow? about;
    LogWindow? log;
    TrayIcon? tray;
    /// <summary>The icon the tray shows now (a file in Assets).</summary>
    string trayMark = "AppIcon.ico";
    JobObjectLauncher? launcher;
    ProxyServer? proxy;
    LLMTray.Core.Control.ControlServer? control;
    SettingsStore? settingsStore;
    DispatcherQueue? dispatcher;

    public App()
    {
        InitializeComponent();
        // A beta must not vanish on a bug: the error goes to the log and the app goes on.
        UnhandledException += (_, e) =>
        {
            LogError(e.Exception);
            e.Handled = true;
        };
    }

    void LogError(Exception error)
    {
        try
        {
            var log = Path.Combine(DataFolder.Length > 0 ? DataFolder : Path.GetTempPath(), "logs", "app-errors.log");
            Directory.CreateDirectory(Path.GetDirectoryName(log)!);
            File.AppendAllText(log, $"{DateTime.Now:O} {error}\n\n");
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// Runs on the UI thread, later. What draws in a window goes through here, not the queue itself:
    /// an exception in a queued callback skips UnhandledException and ends the app, and one still
    /// queued when Quit closes the windows would draw in a closed window, which throws. After that
    /// nothing runs; before, an error goes to the log.
    /// </summary>
    internal void Post(Action action) => Post(DispatcherQueuePriority.Normal, action);

    internal void Post(DispatcherQueuePriority priority, Action action) => dispatcher?.TryEnqueue(priority, () =>
    {
        if (windowsClosed) return;
        try
        {
            action();
        }
        catch (Exception e)
        {
            LogError(e);
        }
    });

    /// <summary>Quit has begun closing the windows (UI thread only).</summary>
    bool windowsClosed;

    public static new App Current => (App)Application.Current;

    public AppSettings Settings { get; private set; } = new();
    public ModelLibrary Library { get; private set; } = null!;
    public ModelHost Host { get; private set; } = null!;

    /// <summary>Per-model settings (adr/0008): profiles\ in the data folder.</summary>
    public LLMTray.Core.Profiles.ProfileManager Profiles { get; private set; } = null!;

    /// <summary>The user's MCP servers (adr/0012).</summary>
    public LLMTray.Core.Mcp.McpHub Mcp { get; private set; } = null!;
    /// <summary>Signing in to web MCP servers (adr/0015).</summary>
    public LLMTray.Core.Mcp.McpSignIn McpSignIn { get; private set; } = null!;

    /// <summary>The chat's tools (adr/0009); each profile switches them on.</summary>
    public LLMTray.Core.Tools.ToolBox Tools { get; private set; } = null!;
    /// <summary>Memory between chats (adr/0018).</summary>
    public LLMTray.Core.Memory.MemoryService Memory { get; private set; } = null!;
    public LLMTray.Core.Runtime.EmbedServer Embedder { get; private set; } = null!;
    public event Action? MemoryChanged;

    /// <summary>Where the embedding model is kept: the app's data, not the models folder (it isn't a chat model).</summary>
    public string EmbedderFile => Path.Combine(DataFolder, "embedder", LLMTray.Core.Runtime.EmbedModel.FileName);

    /// <summary>
    /// Downloads the embedding model memory needs (about 600 MB), with the
    /// other downloads, from the source chosen for models (Hugging Face or
    /// Kaggle). The same file either way, checked by its hash.
    /// </summary>
    public void DownloadEmbedder()
    {
        var url = LLMTray.Core.Runtime.EmbedModel.UrlFrom(Settings.DownloadSource);
        Downloads.Enqueue(new DownloadJob(L.T("Embedding model for memory (bge-m3)"),
            [new DownloadItem(url, EmbedderFile, LLMTray.Core.Runtime.EmbedModel.Size, LLMTray.Core.Runtime.EmbedModel.Sha256, Identity: url.ToString())]));
    }

    /// <summary>The chat's folder tools (adr/0016).</summary>
    public LLMTray.Core.Folders.FolderTools Folders { get; private set; } = null!;

    /// <summary>Project files (adr/0021): copies, their index and the background reading.</summary>
    public LLMTray.Core.ProjectFiles.ProjectFilesService ProjectFiles { get; private set; } = null!;

    /// <summary>Each model's bytes a token, learned from the server's counts: what sizes pinned files.</summary>
    public LLMTray.Core.ProjectFiles.PinTokenRatios PinRatios { get; private set; } = null!;

    /// <summary>A project's files changed (added, read, embedded, removed), on the UI thread.</summary>
    public event Action<Guid>? ProjectFilesChanged;
    public event Action? FoldersChanged;
    public string DataFolder { get; private set; } = "";

    /// <summary>The API's usage statistics (adr/0026): on this PC only, while turned on.</summary>
    public LLMTray.Core.Usage.UsageStore RequestStatistics { get; private set; } = null!;

    /// <summary>Why the API isn't served (port taken), or null.</summary>
    public string? ProxyError { get; private set; }

    public bool Quitting { get; private set; }

    /// <summary>Without the tray icon, closing the window must quit: nothing else would bring it back.</summary>
    public bool HasTrayIcon => tray?.IsAdded == true;

    public string ModelsFolder => Settings.ModelsFolder ?? AppPaths.DefaultModelsFolder;

    /// <summary>For downloads: the system proxy with the user's Windows credentials (corporate proxies).</summary>
    public HttpClient Web { get; } = CreateWebClient();
    public IReadOnlyDictionary<DownloadSource, IModelSource> Sources { get; private set; } = null!;
    public DownloadQueue Downloads { get; private set; } = null!;
    internal AppUpdater Updater { get; private set; } = null!;

    /// <summary>The saved chats (sessions/, the Mac app's layout).</summary>
    public LLMTray.Core.Chat.ChatStore Chats { get; private set; } = null!;
    /// <summary>Projects, pins, and which project a chat is in (sessions/library.json, as on the Mac).</summary>
    public LLMTray.Core.Chat.ChatLibraryStore ChatLibrary { get; private set; } = null!;

    /// <summary>For the app's own requests to its local API: no proxy, no timeout (answers stream).</summary>
    public HttpClient Local { get; } = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>The app's own requests to its API carry this, so usage statistics count only outside clients' (adr/0019).</summary>
    readonly string appToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

    /// <summary>Anonymous daily usage statistics (adr/0019).</summary>
    public LLMTray.Core.Telemetry.TelemetryService Telemetry { get; private set; } = null!;

    /// <summary>Usage statistics on or off. On: a new random install id. Off: the id and what wasn't sent are gone.</summary>
    public void SetShareUsage(bool on)
    {
        // Off: the setting first, so nothing counts after the counters go. On: from nothing, as a new install.
        if (!on) UpdateSettings(Settings with { ShareUsage = false, UsageId = null });
        Telemetry.Forget();
        if (on)
        {
            UpdateSettings(Settings with { ShareUsage = true, UsageId = Guid.NewGuid() });
            Telemetry.Touch();
        }
    }

    /// <summary>Reset ID: another random install id; what wasn't sent under the old one goes.</summary>
    public void ResetUsageId()
    {
        // The new id first: a count from now on is the new install's.
        UpdateSettings(Settings with { UsageId = Guid.NewGuid() });
        Telemetry.Forget();
        Telemetry.Touch();
    }

    /// <summary>This PC and this build, as a report says them: coarse, nothing that names the user.</summary>
    LLMTray.Core.Telemetry.TelemetryEnvironment UsageEnvironment()
    {
        var os = Environment.OSVersion.Version;
        var arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
            System.Runtime.InteropServices.Architecture.X64 => "amd64",
            _ => "other",
        };
        var memory = LLMTray.Core.Telemetry.TelemetryMemory.GB(GetPhysicallyInstalledSystemMemory(out var installed) ? installed : null,
            GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
        return new(Updater.Current?.DisplayVersion ?? "0.0.0-dev", $"{os.Major}.{os.Minor}.{os.Build}", memory, L.Current, arch);
    }

    /// <summary>The memory installed, in KB, as the firmware lists it.</summary>
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    static extern bool GetPhysicallyInstalledSystemMemory(out ulong totalMemoryInKilobytes);

    /// <summary>LLMTRAY_TELEMETRY_ENDPOINT, for development: only https, or http to this PC.</summary>
    static Uri? DevelopmentEndpoint() =>
        Environment.GetEnvironmentVariable("LLMTRAY_TELEMETRY_ENDPOINT") is { Length: > 0 } dev && Uri.TryCreate(dev, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ? uri : null;

    /// <summary>Its own client: the system proxy, no cookies, a short timeout, an honest agent.</summary>
    static HttpClient CreateTelemetryClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = true,
            DefaultProxyCredentials = CredentialCache.DefaultCredentials,
            UseCookies = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"LLMTray-Windows/{typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0"}");
        return client;
    }

    public event Action? ModelsChanged;
    public event Action<DownloadState>? DownloadsChanged;
    public event Action<HostState>? HostChanged;
    public event Action? ProfilesChanged;
    public event Action? McpChanged;

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        dispatcher = DispatcherQueue.GetForCurrentThread();
        // A tray app: closing its last window (the setup wizard on a first
        // run) mustn't end it; Quit does.
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
        DataFolder = FindDataFolder();
        settingsStore = new SettingsStore(Path.Combine(DataFolder, "settings.json"));
        // No settings yet: a new install (adr/0019: usage statistics on, shown in the wizard and Settings).
        var firstRun = !File.Exists(settingsStore.File);
        Settings = settingsStore.Load();
        // A new install starts with every tool on (adr/0009); one from before keeps what it had. Not when an older
        // package's data came over only in part (its settings still to come) or a Default is already there.
        var newInstall = firstRun && CarryOverFailed is null && !File.Exists(Path.Combine(DataFolder, "profiles", "default.json"));
        if (newInstall) UpdateSettings(Settings.ForNewInstall());
        if (Settings.ShareUsage is null)
        {
            // An install from before that never chose: an update never turns it on.
            UpdateSettings(Settings with { ShareUsage = firstRun, UsageId = firstRun ? Guid.NewGuid() : null });
        }
        // Before any window or menu: their text comes from here (adr/0006).
        L.Load(Settings.Language);
        if (Settings.ModelsFolder is null) Directory.CreateDirectory(AppPaths.DefaultModelsFolder);

        Library = new ModelLibrary(() => ModelsFolder);
        Library.Changed += _ => Post(() => ModelsChanged?.Invoke());
        Library.Rescan();

        Sources = new Dictionary<DownloadSource, IModelSource>
        {
            [DownloadSource.HuggingFace] = new HuggingFaceSource(Web),
            [DownloadSource.Kaggle] = new KaggleSource(Web),
        };
        Downloads = new DownloadQueue(new ModelDownloader(Web));
        Downloads.Changed += _ => Post(() => DownloadsChanged?.Invoke(Downloads.State));
        Downloads.Completed += job =>
        {
            Library.Rescan();
            // A model downloaded: a count only (adr/0019). Not the embedding model memory uses.
            // Nor a model's MTP drafter: no model to chat with.
            if (job.Items.Any(i => i.Destination.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) && !i.Destination.Contains("embedder", StringComparison.OrdinalIgnoreCase)
                && !ModelCatalog.IsDraft(Path.GetFileName(i.Destination))))
            {
                Telemetry?.Record(LLMTray.Core.Telemetry.TelemetryFeature.ModelDownload);
            }
            // The wizard's chat model: loaded once it's here.
            if (loadAfterDownload is { } seen && ReferenceEquals(seen.Job, job))
            {
                Post(() =>
                {
                    // Checked again on the UI thread, where the wizard changes it: a pick undone meanwhile doesn't load.
                    if (loadAfterDownload is not { } wanted || !ReferenceEquals(wanted.Job, job)) return;
                    loadAfterDownload = null;
                    if (Library.Current.Models.FirstOrDefault(m => string.Equals(Path.GetFullPath(m.FullPath), Path.GetFullPath(wanted.Path), StringComparison.OrdinalIgnoreCase)) is { } model)
                    {
                        _ = LoadAsync(model);
                    }
                });
            }
        };

        Updater = new AppUpdater(dispatcher, Web, DataFolder);
        Chats = new LLMTray.Core.Chat.ChatStore(Path.Combine(DataFolder, "sessions"));
        ChatLibrary = new LLMTray.Core.Chat.ChatLibraryStore(Path.Combine(DataFolder, "sessions"));
        ChatLibrary.Prune(Chats.Present());

        Profiles = new LLMTray.Core.Profiles.ProfileManager(
            new LLMTray.Core.Profiles.ProfileStore(Path.Combine(DataFolder, "profiles")), () => Settings.ContextSize, () =>
            {
                // Once: a Default made later in this run (the user deleted a broken one) gets the built-in tools.
                var fresh = newInstall;
                newInstall = false;
                return fresh;
            });
        Profiles.Changed += () => Post(() =>
        {
            ProfilesChanged?.Invoke();
            // Speculative decoding turned on for the loaded model: its drafter is fetched now.
            if (Host?.State is { Status: HostStatus.Loading or HostStatus.Running, Model: { } loaded }) FetchDraft(loaded);
        });
        var webFetch = new LLMTray.Core.Tools.WebFetch(Web,
            $"LLMTray-Windows/{typeof(App).Assembly.GetName().Version?.ToString(3) ?? "dev"} (https://github.com/ipsupport-llc/llmtray-windows)");
        Tools = new LLMTray.Core.Tools.ToolBox(LLMTray.Core.Tools.ToolCatalog.MakeTools(), enabled =>
        {
            // "Here" for the time and weather: the PC's own zone and region, nothing looked up.
            var region = System.Globalization.RegionInfo.CurrentRegion;
            var zone = TimeZoneInfo.Local.HasIanaId ? TimeZoneInfo.Local.Id
                : TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, region.TwoLetterISORegionName, out var iana) ? iana
                : "UTC";
            return new LLMTray.Core.Tools.ToolContext(enabled, webFetch, zone, region.TwoLetterISORegionName, !region.IsMetric);
        });

        Folders = MakeFolders();
        launcher = new JobObjectLauncher();
        var mcpStore = new LLMTray.Core.Mcp.McpServerStore(Path.Combine(DataFolder, "mcp-servers.json"));
        // MCP requests and sign-ins follow no redirects (a token must not be carried elsewhere) and keep no cookies.
        var mcpWeb = CreateWebClient(redirects: false);
        Secrets = new ProtectedSecrets(Path.Combine(DataFolder, "secrets"));
        McpSignIn = new LLMTray.Core.Mcp.McpSignIn(mcpStore, Secrets,
            new LLMTray.Core.Mcp.OAuthHttp(mcpWeb), url => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose());
        Mcp = new LLMTray.Core.Mcp.McpHub(mcpStore, mcpWeb, typeof(App).Assembly.GetName().Version?.ToString(3) ?? "dev", DataFolder, JobObjectLauncher.Own,
            signIn: McpSignIn);
        Mcp.Changed += () => Post(() => McpChanged?.Invoke());
        McpSignIn.Changed += () => Post(() => McpChanged?.Invoke());
        mcpStore.Changed += () => Post(() => McpChanged?.Invoke());
        var runtimeRoot = RuntimeRoot;
        // The model as the folder has it now: a drafter downloaded since it was listed counts (adr/0029).
        Host = new ModelHost(launcher, () => LlamaRuntime.Find(runtimeRoot), OptionsOf,
            Path.Combine(DataFolder, "logs"), deviceChoice: () => Settings.RunOn)
        {
            // adr/0030: data hidden in a model's files, commands or hidden instructions in its chat template.
            Check = new ModelCheck(hash => Settings.AllowedTemplates?.Contains(hash) == true).Check,
        };
        Host.Refused += r => Post(() => OnRefused(r));
        // The state is read again when the UI thread gets to it: events from
        // different threads can arrive out of order.
        Host.StateChanged += _ => Post(() => OnHostChanged(Host.State));

        // Memory (adr/0018): its reading is background work every request preempts; its vectors come
        // from a second llama-server on the CPU.
        var background = new LLMTray.Core.Runtime.BackgroundWork(Host);
        Host.BeforeSwitch = background.Preempt;
        Embedder = new LLMTray.Core.Runtime.EmbedServer(launcher, () => LlamaRuntime.Find(runtimeRoot).FirstOrDefault(b => b.Name == "cpu")?.ServerPath,
            EmbedderFile, Path.Combine(DataFolder, "logs", "embed-server.log"));
        Memory = new LLMTray.Core.Memory.MemoryService(Path.Combine(DataFolder, "memory"), background,
            () => Embedder.IsInstalled ? Embedder : null, () => LLMTray.Core.Memory.MemoryService.LanguageName(L.Current), () => Host.State.Model?.Name);
        Memory.Changed += () => Post(() => MemoryChanged?.Invoke());
        Downloads.Completed += _ => Memory.Poke();
        Host.StateChanged += _ => Memory.Poke();

        // Project files (adr/0021): read by the app's own exe in a confined process, embedded on the same CPU embedder,
        // waiting while a request runs.
        ProjectFiles = new LLMTray.Core.ProjectFiles.ProjectFilesService(Path.Combine(DataFolder, "projects"), () => Settings.ProjectFiles,
            () => Embedder.IsInstalled ? Embedder : null,
            new LLMTray.Core.ProjectFiles.ChildProcessReader(Interop.ReaderProcesses.Start), () => background.IsForegroundActive,
            pictures: new Interop.PictureDecoding.ChildDecoder());
        ProjectFiles.Changed += project => Post(() => ProjectFilesChanged?.Invoke(project));
        PinRatios = new LLMTray.Core.ProjectFiles.PinTokenRatios(Path.Combine(DataFolder, "pin-ratios.json"));
        Downloads.Completed += _ => ProjectFiles.Poke();

        RequestStatistics = new LLMTray.Core.Usage.UsageStore(Path.Combine(DataFolder, "usage.json"));
        Telemetry = new LLMTray.Core.Telemetry.TelemetryService(Path.Combine(DataFolder, "telemetry.json"), CreateTelemetryClient(),
            () => Settings is { ShareUsage: true, UsageId: not null }, () => Settings.ShareUsage == true ? Settings.UsageId : null, UsageEnvironment,
            endpoint: DevelopmentEndpoint(),
            // Nothing goes before the setup wizard (which shows the choice) was finished or closed once.
            maySend: () => Settings.SetupCompleted is not null);
        // Off: whatever a crash left behind goes too.
        if (Settings.ShareUsage != true) Telemetry.Forget();
        Telemetry.Touch();
        Local.DefaultRequestHeaders.Add(ProxyServer.AppHeader, appToken);
        proxy = new ProxyServer(Host, Library)
        {
            ProfileOf = m => Profiles.ResolvedFor(m.FullPath),
            AppToken = appToken,
            Background = background,
            OutsideRequest = model => Telemetry.Record(LLMTray.Core.Telemetry.TelemetryFeature.ApiServer, model.FullPath),
            // Kept on this PC only (adr/0026), while the user has them on.
            CountsUsage = () => Settings.KeepRequestStatistics,
            UsageRecorded = (model, stats) => RequestStatistics.Record(stats, model.Name, DateTime.Now),
            // The API key (adr/0027): read per request, the key from memory.
            Access = () => Settings.RequireApiKey ? new ApiAccess(true, Settings.ApiKeyOnlyFromOtherDevices, apiKey) : ApiAccess.Open,
        };
        if (Settings.RequireApiKey) ReadApiKey();
        try
        {
            await proxy.StartAsync(Settings.ListensOnNetwork);
        }
        catch (IOException)
        {
            ProxyError = L.F("Port {0} is in use by another program, so LLMTray's API is off. Close that program and restart LLMTray.", AppInfo.ProxyPort);
        }

        // llmtray's way in (adr/0013): this user's pipe, always on while the app runs.
        var controlLog = Path.Combine(DataFolder, "logs", "control.log");
        control = new LLMTray.Core.Control.ControlServer(new ControlCommands(this, dispatcher).HandleAsync, log: line =>
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(controlLog)!);
                File.AppendAllText(controlLog, $"{DateTimeOffset.Now:O} {line}{Environment.NewLine}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        });
        control.Start();

        tray = new TrayIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"), "LLMTray");
        // A left click shows the chat, or hides it when it's already in front (Mac: the popover).
        tray.Activated += ToggleChat;
        tray.Menu = TrayMenu;
        // Setup run by hand asks through the tray's window (the chat's only hides). Posted: quitting destroys that window.
        tray.CloseRequested += () => Post(() => _ = QuitAsync());
        if (!tray.IsAdded) RetryTray();

        // Started at sign-in: only the tray icon until the user opens the chat.
        // A fresh install opens the setup wizard instead (adr/0010).
        if (!SignInStartup.StartedInBackground())
        {
            if (LLMTray.Core.Setup.SetupWizard.OpensAtStart(Settings, Library.Current.Models.Count, Downloads.State.IsActive, Directory.Exists(ModelsFolder))
                && !Environment.GetCommandLineArgs().Contains("--no-setup")) ShowSetup(atStart: true);
            else ShowChat();
        }
        ListenForSecondLaunch();
        // For screenshots in CI and for support: open the log or Settings at start, or photograph every window.
        var commandLine = Environment.GetCommandLineArgs();
        if (commandLine.Contains("--show-log")) ShowLog();
        if (commandLine.Contains("--show-settings")) ShowSettings();
        // The tray panel became the chat (adr/0014): an old shortcut still shows something.
        if (commandLine.Contains("--show-popover")) ShowChat();
        if (Array.IndexOf(commandLine, "--screenshots") is var at and >= 0 && at + 1 < commandLine.Length)
        {
            _ = Screenshots.TakeAsync(commandLine[at + 1]);
        }
        Updater.Start();

        if (Settings.LoadLastModelOnStart && Settings.LastModel is { } last && Library.Current.Resolve(last) is { } model)
        {
            // Nobody pressed anything: at sign-in no window opens for it, the chat shows the notice.
            await LoadAsync(model, ask: false);
        }
    }

    /// <summary>The app's window (adr/0014): the chat.</summary>
    public void ShowWindow() => ShowChat();

    /// <summary>Settings, on a tab if given.</summary>
    public void ShowSettings(string? page = null)
    {
        if (Quitting) return;
        window ??= new MainWindow();
        window.AppWindow.Show();
        window.Activate();
        if (page is not null) window.ShowPage(page);
    }

    internal MainWindow? SettingsWindow => window;

    internal SetupWindow? SetupWizardWindow => setupWindow;

    internal AboutWindow? About => about;

    ModelsWindow? models;

    /// <summary>Get models (adr/0031): one window of its own, whatever it was opened from.</summary>
    internal ModelsWindow? ShowModels()
    {
        if (Quitting) return null;
        if (models is null)
        {
            var opened = models = new ModelsWindow();
            opened.Closed += (_, _) =>
            {
                if (models == opened) models = null;
            };
        }
        models.AppWindow.Show();
        models.Activate();
        return models;
    }

    public void ShowAbout()
    {
        if (Quitting) return;
        if (about is null)
        {
            about = new AboutWindow();
            about.Closed += (_, _) => about = null;
        }
        about.AppWindow.Show();
        about.Activate();
    }

    ChatWindow? chatWindow;
    SetupWindow? setupWindow;
    (LLMTray.Core.Downloads.DownloadJob Job, string Path)? loadAfterDownload;

    /// <summary>llama.cpp's builds inside the app.</summary>
    public static string RuntimeRoot => Path.Combine(AppContext.BaseDirectory, "runtime", "llama");

    public IReadOnlyList<LlamaBackend> Runtimes => LlamaRuntime.Find(RuntimeRoot);

    /// <summary>The first-run wizard (also from Settings › General and the tray menu).</summary>
    /// <summary>The wizard was opened at start for a PC with nothing to chat with: closing it leads to the chat.</summary>
    internal bool SetupAtStart { get; private set; }

    public void ShowSetup() => ShowSetup(atStart: false);

    void ShowSetup(bool atStart)
    {
        if (Quitting) return;
        if (setupWindow is null) SetupAtStart = atStart;
        setupWindow ??= new SetupWindow();
        setupWindow.AppWindow.Show();
        setupWindow.Activate();
    }

    internal void SetupClosed(SetupWindow closed, bool showWindow)
    {
        if (setupWindow == closed)
        {
            setupWindow = null;
            SetupAtStart = false;
        }
        // After a first run: the chat, open before the wizard goes.
        if (showWindow) ShowChat();
    }

    /// <summary>Loads the model at <paramref name="path"/> once <paramref name="job"/> has downloaded it; nulls forget it.</summary>
    public void LoadWhenDownloaded(LLMTray.Core.Downloads.DownloadJob? job, string? path) =>
        loadAfterDownload = job is null || path is null ? null : (job, path);

    /// <summary>The chat window; a new chat in it when asked.</summary>
    public void ShowChat(bool newChat = false)
    {
        if (Quitting) return;
        chatWindow ??= new ChatWindow();
        chatWindow.AppWindow.Show();
        chatWindow.Activate();
        if (newChat) chatWindow.NewChat();
    }

    internal ChatWindow? Chat => chatWindow;

    /// <summary>The tray icon's left click: the chat shown, or hidden when it's already in front.</summary>
    void ToggleChat()
    {
        if (chatWindow is { } open && open.AppWindow.IsVisible && open.IsForeground)
        {
            Ui.RememberPlace(open, "chat");
            open.AppWindow.Hide();
            return;
        }
        ShowChat();
    }

    readonly Dictionary<string, (DateTime Written, LLMTray.Core.Chat.ThinkingStyle Style)> thinkingStyles = new(StringComparer.OrdinalIgnoreCase);

    readonly HashSet<string> readingStyles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised (on the UI thread) when a model's thinking style has been read.</summary>
    public event Action? ThinkingStylesChanged;

    /// <summary>
    /// Whether a model thinks, from the chat template in its GGUF header,
    /// cached until the file changes. Never reads on the caller's thread: a
    /// model not read yet is None until <see cref="ThinkingStylesChanged"/>.
    /// A file that couldn't be read isn't cached, so it's tried again.
    /// </summary>
    public LLMTray.Core.Chat.ThinkingStyle ThinkingStyleOf(ModelEntry model)
    {
        DateTime written;
        try
        {
            written = File.GetLastWriteTimeUtc(model.FullPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return LLMTray.Core.Chat.ThinkingStyle.None;
        }
        lock (thinkingStyles)
        {
            if (thinkingStyles.TryGetValue(model.FullPath, out var hit) && hit.Written == written) return hit.Style;
            if (!readingStyles.Add(model.FullPath)) return LLMTray.Core.Chat.ThinkingStyle.None;
        }
        var path = model.FullPath;
        _ = Task.Run(() =>
        {
            var read = LLMTray.Core.Licenses.GgufMetadata.TryReadStrings(path, ["tokenizer.chat_template"]);
            lock (thinkingStyles)
            {
                readingStyles.Remove(path);
                if (read is not null) thinkingStyles[path] = (written, LLMTray.Core.Chat.Thinking.Style(read.GetValueOrDefault("tokenizer.chat_template")));
            }
            if (read is not null) Post(() => ThinkingStylesChanged?.Invoke());
        });
        return LLMTray.Core.Chat.ThinkingStyle.None;
    }

    public void ShowLog()
    {
        if (Quitting) return;
        log ??= new LogWindow();
        log.AppWindow.Show();
        log.Activate();
    }

    /// <summary>The last model that wasn't loaded for what's in its files (adr/0030), until it's answered: the windows' notice.</summary>
    public ModelRefusal? Refused { get; private set; }
    public event Action? RefusedChanged;

    void OnRefused(ModelRefusal refusal) => SetRefused(refusal);

    /// <summary>Opens the question for what was asked for in the app. A request from outside gets the reason as its
    /// answer and the windows show the notice: it can't put a dialog in front of another one.</summary>
    void AskByHand()
    {
        // From the tray menu with no window open: there'd be nothing to see.
        if (chatWindow?.AppWindow.IsVisible != true && window?.AppWindow.IsVisible != true) ShowChat();
        if (chatWindow is { } chat && chat.AppWindow.IsVisible && (chat.IsForeground || window?.AppWindow.IsVisible != true)) _ = AskInAsync(chat.Content);
        else if (window is { } settings && settings.AppWindow.IsVisible) _ = AskInAsync(settings.Content);
    }

    async Task AskInAsync(UIElement content)
    {
        // A window just made has no root for a dialog until it's drawn. Not for ever: the notice is there too.
        for (var i = 0; i < 50 && content.XamlRoot is null; i++) await Task.Delay(100);
        if (content.XamlRoot is { } root) await AskAboutRefusedAsync(root);
    }

    void SetRefused(ModelRefusal? refusal)
    {
        Refused = refusal;
        RefusedChanged?.Invoke();
    }

    public void DismissRefused() => SetRefused(null);

    public async Task AskAboutRefusedAsync(XamlRoot root)
    {
        if (Refused is not { } refusal) return;
        bool load;
        try
        {
            load = await ModelQuestion.AskAsync(root, refusal);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Another dialog is open in that window: the notice stays, with its button.
            return;
        }
        if (Refused == refusal) SetRefused(null);
        if (!load || refusal.TemplateHash is not { } hash) return;
        UpdateSettings(Settings with { AllowedTemplates = [.. (Settings.AllowedTemplates ?? []).Where(h => h != hash), hash] });
        // Refused at a restart: it still runs, with its old settings.
        if (Host.State is { Status: HostStatus.Running, Model: { } still } && still.FullPath == refusal.Model.FullPath) await RestartAsync();
        else await LoadAsync(refusal.Model);
    }

    /// <summary>Loads a model the user asked for. Gives why it wasn't loaded, or null.</summary>
    public async Task<string?> LoadAsync(ModelEntry model, bool ask = true)
    {
        try
        {
            await Host.LoadAsync(model);
            return null;
        }
        catch (ModelLoadException e)
        {
            // The host's state carries the message, unless another model runs on.
            if (ask) AskIfRefused(model);
            return e.Message;
        }
    }

    /// <summary>The refusal was posted to this thread before the exception came back to it.</summary>
    void AskIfRefused(ModelEntry model) => Post(() =>
    {
        if (Refused?.Model.FullPath == model.FullPath) AskByHand();
    });

    public Task StopAsync() => Host.StopAsync();

    /// <summary>
    /// The loaded model's profile asks for other launch settings than it
    /// runs with: the window offers a restart (never automatic: it would cut
    /// requests off).
    /// </summary>
    public bool RestartNeeded
    {
        get
        {
            if (Host.State is not { Status: HostStatus.Running, Model: { } model } || Host.RunningOptions is not { } running) return false;
            var wanted = OptionsOf(model);
            // The drafter that didn't load here (adr/0029): asking again would fail the same way. Another one would be new.
            if (Host.DraftLeftOut is { } left && string.Equals(wanted.Draft, left, StringComparison.OrdinalIgnoreCase)) wanted = wanted with { Draft = null };
            return running != wanted;
        }
    }

    /// <summary>The model as the models folder lists it now (its drafter may have arrived since), else as given.</summary>
    ModelEntry Fresh(ModelEntry model) =>
        Library.Current.Models.FirstOrDefault(m => string.Equals(m.FullPath, model.FullPath, StringComparison.OrdinalIgnoreCase)) ?? model;

    readonly HashSet<string> draftsFetched = new(StringComparer.Ordinal);

    /// <summary>
    /// The MTP drafter a model's profile asks for and the folder lacks (adr/0029): queued once per
    /// run of the app, from the download source chosen in Settings when the model is there. The model
    /// runs without it meanwhile; once it's in, the window offers the restart that uses it.
    /// </summary>
    async void FetchDraft(ModelEntry model)
    {
        // On, and not overridden by a drafter of the extra arguments' own: the same test as the launch.
        var resolved = Profiles.ResolvedFor(model.FullPath);
        var wanted = resolved.MtpDrafter && !LlamaServerLaunch.ChoosesDrafter(resolved.LlamaServerArgs);
        var featured = LLMTray.Core.Downloads.FeaturedModels.DraftToFetch(wanted, Fresh(model));
        // Once per model file (another models folder's copy is another), and not while one is queued.
        if (featured is null || Downloads.Has(featured.DraftTitle) || !draftsFetched.Add(model.FullPath)) return;
        var source = featured.IsOn(Settings.DownloadSource) ? Settings.DownloadSource
            : featured.IsOn(DownloadSource.HuggingFace) ? DownloadSource.HuggingFace : DownloadSource.Kaggle;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            if (await featured.DraftJobAsync(Sources[source], model.FullPath, timeout.Token) is { } job) Downloads.Enqueue(job);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Not asked again in this run: the host's state changes with every request, and a source
            // that's down would be asked each time. The next start of the app tries again.
        }
    }

    public async Task RestartAsync()
    {
        if (Host.State is not { Status: HostStatus.Running, Model: { } model }) return;
        try
        {
            await Host.RestartAsync(Fresh(model));
        }
        catch (ModelLoadException)
        {
            // The host's state carries the message; the window shows it.
            AskIfRefused(model);
        }
    }

    /// <summary>What a load of this model starts with: its profile, and the settings for every model.</summary>
    ServerOptions OptionsOf(ModelEntry model) =>
        Profiles.ResolvedFor(model.FullPath).OptionsFor(Fresh(model)) with { ExpertsOnDisk = Settings.ExpertsOnDisk && HasExperts(model) };

    readonly System.Collections.Concurrent.ConcurrentDictionary<(string Path, long Size), bool> experts = new();

    /// <summary>Read from the file's header once; a model without experts loads the same whatever the setting, and offers no restart.</summary>
    bool HasExperts(ModelEntry model) =>
        experts.GetOrAdd((model.FullPath, model.SizeBytes), key => LLMTray.Core.Licenses.GgufMetadata.HasExperts(key.Path));

    /// <summary>Settings › Server (adr/0033): used from the next load, which tries the graphics card again.</summary>
    public void SetExpertsOnDisk(bool on)
    {
        if (Settings.ExpertsOnDisk == on) return;
        UpdateSettings(Settings with { ExpertsOnDisk = on });
        Host.ForgetWhatWorked();
        // The bar that offers a restart follows, as for a profile's change.
        ProfilesChanged?.Invoke();
    }

    /// <summary>Settings › Models › "Run models on" (adr/0028): used from the next load; the next load starts over from the chosen device.</summary>
    public void SetRunOn(string choice)
    {
        if (Settings.RunOn == choice) return;
        UpdateSettings(Settings with { RunOn = choice });
        Host.ForgetWhatWorked();
    }

    public void SetDownloadSource(DownloadSource source)
    {
        if (Settings.DownloadSource != source) UpdateSettings(Settings with { DownloadSource = source });
    }

    /// <summary>
    /// The folder tools: the user's usual folders by name; Windows, Program
    /// Files, ProgramData, AppData and LLMTray's own files never granted.
    /// </summary>
    LLMTray.Core.Folders.FolderTools MakeFolders()
    {
        static string Special(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        var home = Special(Environment.SpecialFolder.UserProfile);
        var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Downloads"] = LLMTray.Core.Folders.WindowsFolderPlatform.Downloads(),
            ["Documents"] = Special(Environment.SpecialFolder.MyDocuments),
            ["Desktop"] = Special(Environment.SpecialFolder.DesktopDirectory),
            ["Pictures"] = Special(Environment.SpecialFolder.MyPictures),
            ["Music"] = Special(Environment.SpecialFolder.MyMusic),
            ["Videos"] = Special(Environment.SpecialFolder.MyVideos),
        };
        var denied = new[]
        {
            Special(Environment.SpecialFolder.Windows), Special(Environment.SpecialFolder.ProgramFiles), Special(Environment.SpecialFolder.ProgramFilesX86),
            Special(Environment.SpecialFolder.CommonApplicationData), Special(Environment.SpecialFolder.ApplicationData),
            Special(Environment.SpecialFolder.LocalApplicationData), DataFolder, AppContext.BaseDirectory,
        }.Where(d => d.Length > 0).ToList();
        var places = new LLMTray.Core.Folders.FolderPlaces(home, known, denied);
        var platform = new LLMTray.Core.Folders.WindowsFolderPlatform();
        var grants = new LLMTray.Core.Folders.FolderGrants(Path.Combine(DataFolder, "folder-grants.json"), places);
        var changes = new LLMTray.Core.Folders.FolderChanges(Path.Combine(DataFolder, "folder-journal"), places, platform);
        grants.Changed += () => Post(() => FoldersChanged?.Invoke());
        changes.Changed += () => Post(() => FoldersChanged?.Invoke());
        var tools = new LLMTray.Core.Folders.FolderTools(places, grants, new LLMTray.Core.Folders.FolderReader(places, platform), changes, platform, () => Settings.FolderTools);
        tools.Ran += () => Post(() => FoldersChanged?.Invoke());
        return tools;
    }

    public void SetProjectFiles(bool on, bool fetchEmbedder = true)
    {
        if (Settings.ProjectFiles != on) UpdateSettings(Settings with { ProjectFiles = on });
        // The embedder is what makes search by meaning; words work without it.
        if (on && fetchEmbedder && !Embedder.IsInstalled) DownloadEmbedder();
        ProjectFiles.Poke();
        FoldersChanged?.Invoke();
    }

    /// <summary>Windows and pages, and documents (Settings › Tools): saved, and an open Tools page follows.</summary>
    public void SetToolSwitches(bool showWindows, bool documents)
    {
        if (Settings.ShowWindows == showWindows && Settings.Documents == documents) return;
        UpdateSettings(Settings with { ShowWindows = showWindows, Documents = documents });
        FoldersChanged?.Invoke();
    }

    public void SetFolderTools(bool on)
    {
        if (Settings.FolderTools != on) UpdateSettings(Settings with { FolderTools = on });
        FoldersChanged?.Invoke();
    }

    static HttpClient CreateWebClient(bool redirects = true)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = redirects,
            UseCookies = redirects,
            UseProxy = true,
            DefaultProxyCredentials = CredentialCache.DefaultCredentials,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(20),
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var version = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0";
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"LLMTray-Windows/{version}");
        return client;
    }

    public void SetModelsFolder(string? folder)
    {
        UpdateSettings(Settings with { ModelsFolder = folder });
        Library.Rescan();
    }

    /// <summary>What the running model takes now; null while none runs, or before it was looked at.</summary>
    internal MemoryInUse? ModelMemory { get; private set; }

    /// <summary>On the UI thread, when the figures changed as they're shown.</summary>
    internal event Action? ModelMemoryChanged;

    Microsoft.UI.Dispatching.DispatcherQueueTimer? memoryTimer;
    bool readingMemory;

    /// <summary>The PC's memory and its cards' (asked once per run): what models are marked by.</summary>
    internal async Task<PcMemory> PcMemoryAsync() =>
        PcMemory.Of(Interop.ProcessMemory.Installed(), await Host.DevicesAsync(), Settings.RunOn);

    /// <summary>"RAM 3.1 GB · GPU 5.2 GB", or null when it isn't known.</summary>
    internal string? ModelMemoryText(HostState state)
    {
        if (state.Status != HostStatus.Running || ModelMemory is not { } used) return null;
        var ram = L.F("RAM {0}", Ui.Size(used.Ram));
        return state.Backend != "cpu" && used.Graphics(state.Device) is > 0 and var graphics ? ram + " · " + L.F("GPU {0}", Ui.Size(graphics)) : ram;
    }

    /// <summary>Every three seconds while a model runs, and only when a window that shows it is open.</summary>
    void FollowModelMemory(HostState state)
    {
        if (state.Status != HostStatus.Running)
        {
            memoryTimer?.Stop();
            if (ModelMemory is null) return;
            ModelMemory = null;
            ModelMemoryChanged?.Invoke();
            return;
        }
        if (memoryTimer is null)
        {
            memoryTimer = dispatcher!.CreateTimer();
            memoryTimer.Interval = TimeSpan.FromSeconds(3);
            memoryTimer.Tick += (_, _) => _ = ReadModelMemoryAsync();
        }
        if (memoryTimer.IsRunning) return;
        memoryTimer.Start();
        _ = ReadModelMemoryAsync();
    }

    async Task ReadModelMemoryAsync()
    {
        if (readingMemory || Quitting) return;
        if (chatWindow?.AppWindow.IsVisible != true && window?.AppWindow.IsVisible != true) return;
        if (Host.ServerProcessId is not { } id) return;
        readingMemory = true;
        try
        {
            var used = await Task.Run(() => Interop.ProcessMemory.Of(id));
            // Another model's server, or none, by now.
            if (Quitting || Host.ServerProcessId != id) return;
            var before = ModelMemoryText(Host.State);
            ModelMemory = used;
            if (ModelMemoryText(Host.State) != before) ModelMemoryChanged?.Invoke();
        }
        catch (Exception e)
        {
            // A figure that couldn't be read isn't worth the app.
            LogError(e);
        }
        finally
        {
            readingMemory = false;
        }
    }

    void OnHostChanged(HostState state)
    {
        FollowModelMemory(state);
        if (state.Status is HostStatus.Loading or HostStatus.Running && state.Model is { } loading) FetchDraft(loading);
        // It was begun, so it passed: its settings or its file changed. (One refused at a restart runs on.)
        if (state.Status == HostStatus.Loading && Refused is { } refused && state.Model?.FullPath == refused.Model.FullPath) SetRefused(null);
        if (state.Status == HostStatus.Running && state.Model is { } model && Settings.LastModel != model.RelativePath)
        {
            UpdateSettings(Settings with { LastModel = model.RelativePath });
        }
        // The icon says it too (Mac: the menu bar icon's colour): green running, orange loading, red stopped by
        // an error; the plain icon when nothing is loaded.
        var mark = state.Status switch
        {
            HostStatus.Running => "Tray-running.ico",
            HostStatus.Loading => "Tray-loading.ico",
            HostStatus.Failed => "Tray-failed.ico",
            _ => "AppIcon.ico",
        };
        if (mark != trayMark)
        {
            trayMark = mark;
            tray?.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", mark));
        }
        tray?.SetTooltip(state.Status switch
        {
            HostStatus.Running when state.ActiveRequests > 0 => L.F("LLMTray: {0} (working)", state.Model?.Name),
            HostStatus.Running => L.F("LLMTray: {0}", state.Model?.Name),
            HostStatus.Loading => L.F("LLMTray: loading {0}", state.Model?.Name),
            HostStatus.Failed => L.T("LLMTray: the model stopped"),
            _ => L.T("LLMTray: no model loaded"),
        });
        HostChanged?.Invoke(state);
    }

    ProtectedSecrets Secrets { get; set; } = null!;
    const string ApiKeyName = "api-key";
    volatile string? apiKey;

    /// <summary>The API key clients are asked for (adr/0027), DPAPI-protected; null while none was made or it can't be read.</summary>
    public string? ApiKey => apiKey;

    /// <summary>A key is saved but Windows can't decrypt it now: every outside client the rule asks is refused.</summary>
    public bool ApiKeyUnreadable { get; private set; }

    /// <summary>Whether the API listens on the network now.</summary>
    public bool ProxyOnNetwork => proxy?.OnNetwork == true;

    /// <summary>Whether LLMTray's API holds its port now.</summary>
    public bool ProxyListening => proxy?.Listening == true && ProxyError is null;

    readonly SemaphoreSlim networkChange = new(1, 1);

    /// <summary>The per-run token LLMTray's own requests carry: the CLI gets it over this user's pipe.</summary>
    internal string AppToken => appToken;

    /// <summary>Reads the key again (Settings opened).</summary>
    public void ReadApiKey()
    {
        apiKey = Secrets.Get(ApiKeyName);
        ApiKeyUnreadable = apiKey is null && Secrets.Has(ApiKeyName);
    }

    /// <summary>The key, made and saved first if there's none yet, never over one that's there but can't be read now.</summary>
    public string? EnsureApiKey()
    {
        ReadApiKey();
        if (apiKey is not null) return apiKey;
        return ApiKeyUnreadable ? null : NewApiKey();
    }

    /// <summary>A new key replaces the old one: clients using it get 401. Null when it couldn't be saved.</summary>
    public string? NewApiKey()
    {
        var key = ApiKeyCheck.Generate();
        try
        {
            Secrets.Set(ApiKeyName, key);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        apiKey = key;
        ApiKeyUnreadable = false;
        return key;
    }

    /// <summary>
    /// The proxy listens as the settings say: on the network or loopback
    /// only. Requests under way are cut off by the change.
    /// </summary>
    public async Task ApplyNetworkAsync()
    {
        if (proxy is null) return;
        // One change at a time, each to the settings as they are when it runs: the last toggle wins.
        await networkChange.WaitAsync();
        try
        {
            var wanted = Settings.ListensOnNetwork;
            if (proxy.OnNetwork == wanted && ProxyError is null) return;
            try
            {
                await proxy.RestartAsync(wanted);
                ProxyError = null;
            }
            catch (Exception e)
            {
                ProxyError = e is IOException
                    ? L.F("Port {0} is in use by another program, so LLMTray's API is off. Close that program and restart LLMTray.", AppInfo.ProxyPort)
                    : e.Message;
            }
        }
        finally
        {
            networkChange.Release();
        }
    }

    internal void UpdateSettings(AppSettings settings)
    {
        Settings = settings;
        try
        {
            settingsStore?.Save(settings);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// The tray icon's right-click menu (adr/0014), the Mac quick menu's
    /// lines: what's running, the chat, a model, the server, Settings, Help,
    /// About, Quit.
    /// </summary>
    IReadOnlyList<TrayMenuItem> TrayMenu()
    {
        var state = Host.State;
        var running = state.Status is HostStatus.Running or HostStatus.Loading;
        var (status, _) = Status.Of(state);
        var items = new List<TrayMenuItem>
        {
            // The status line: the log when something went wrong.
            new(status, state.Status == HostStatus.Failed ? ShowLog : null, Enabled: state.Status == HostStatus.Failed),
            TrayMenuItem.Separator,
            new(L.T("Open Chat"), () => ShowChat()),
            new(L.T("New Chat"), () => ShowChat(newChat: true)),
        };
        var models = Library.Rescan().Models;
        var choices = models.Take(30).Select(model => new TrayMenuItem(model.Name, () => _ = LoadAsync(model),
            Checked: running && state.Model?.FullPath == model.FullPath)).ToList();
        if (models.Count == 0) choices.Add(new(L.T("No models in the models folder"), Enabled: false));
        choices.Add(TrayMenuItem.Separator);
        choices.Add(new(L.T("Get Models…"), () => ShowModels()));
        items.Add(new(L.T("Select Model"), Items: choices));
        items.Add(TrayMenuItem.Separator);
        if (running) items.Add(new(L.T("Stop the model"), () => _ = StopAsync()));
        else if (Settings.LastModel is { } last && Library.Current.Resolve(last) is { } lastModel) items.Add(new(L.F("Load {0}", lastModel.Name), () => _ = LoadAsync(lastModel)));
        items.Add(new(L.T("Server Log…"), ShowLog));
        items.Add(TrayMenuItem.Separator);
        items.Add(new(L.T("Settings…"), () => ShowSettings()));
        var help = new List<TrayMenuItem>();
        if (Updater.CanUpdate)
        {
            help.Add(Updater.Available is { } update
                ? new(L.F("Install LLMTray {0}", update.Tag.DisplayVersion), () => _ = Updater.InstallAsync(), Enabled: !Updater.Busy)
                : new(L.T("Check for Updates…"), () => { ShowSettings("updates"); _ = Updater.CheckAsync(manual: true); }, Enabled: !Updater.Busy));
        }
        help.Add(new(L.T("Set Up LLMTray…"), ShowSetup));
        help.Add(TrayMenuItem.Separator);
        help.Add(new(L.T("Report a Bug…"), ReportBug));
        help.Add(new(L.T("LLMTray on GitHub"), () => Ui.Open("https://github.com/ipsupport-llc/llmtray-windows")));
        items.Add(new(L.T("Help"), Items: help));
        items.Add(new(L.T("About LLMTray"), ShowAbout));
        items.Add(TrayMenuItem.Separator);
        items.Add(new(L.T("Quit LLMTray"), () => _ = QuitAsync()));
        return items;
    }

    /// <summary>
    /// A new issue on GitHub with what a bug report needs about this copy
    /// (Mac: the same): the version, how it's installed, Windows, the
    /// processor, the model running. Nothing about the user or their chats.
    /// </summary>
    void ReportBug()
    {
        var os = Environment.OSVersion.Version;
        var host = Host.State;
        var body = string.Join("\n", [
            "**What happened**", "", "", "**What you expected**", "", "",
            "---",
            $"LLMTray {Updater.Current?.DisplayVersion ?? "dev"} ({Updater.Kind}, {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture})",
            $"Windows {os.Major}.{os.Minor}.{os.Build}",
            // The model's state and where it runs, not its name: a file's name can be private.
            $"Model: {(host.Model is not null ? $"{host.Status}, {host.Backend ?? "-"}" : "none loaded")}",
        ]);
        Ui.Open("https://github.com/ipsupport-llc/llmtray-windows/issues/new?body=" + Uri.EscapeDataString(body));
    }

    public async Task QuitAsync()
    {
        if (Quitting) return;
        // The windows open where they are now next time (those already closed noted it then).
        if (chatWindow is { } chat && chat.AppWindow.IsVisible) Ui.RememberPlace(chat, "chat");
        if (window is { } settings && settings.AppWindow.IsVisible) Ui.RememberPlace(settings, "settings");
        if (models is { } getting) Ui.RememberPlace(getting, "models");
        Quitting = true;
        memoryTimer?.Stop();
        try
        {
            tray?.Dispose();
            Program.ShowEvent.Set();
            if (control is not null) await control.DisposeAsync();
            if (proxy is not null) await proxy.DisposeAsync();
            RequestStatistics?.Dispose();
            if (Telemetry is not null) await Telemetry.DisposeAsync();
            if (Memory is not null) await Memory.DisposeAsync();
            if (ProjectFiles is not null) await ProjectFiles.DisposeAsync();
            if (Embedder is not null) await Embedder.DisposeAsync();
            await Host.DisposeAsync();
            // Servers are asked to end; the job ends whatever doesn't.
            if (Mcp is not null)
            {
                try
                {
                    await Mcp.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (TimeoutException)
                {
                }
            }
        }
        finally
        {
            // Closing the job ends every child, a model still loading included.
            launcher?.Dispose();
            windowsClosed = true;
            about?.Close();
            models?.Close();
            log?.Close();
            chatWindow?.Close();
            window?.Close();
            Exit();
        }
    }

    /// <summary>Explorer may not take the icon yet (sign-in): try again for a minute.</summary>
    void RetryTray()
    {
        var attempts = 0;
        var timer = dispatcher!.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(2);
        timer.Tick += (t, _) =>
        {
            if (tray is null || tray.TryAdd() || ++attempts >= 30) t.Stop();
        };
        timer.Start();
    }

    /// <summary>Another launch sets the event (Program.Main): show the window.</summary>
    void ListenForSecondLaunch()
    {
        var showEvent = Program.ShowEvent;
        var thread = new Thread(() =>
        {
            while (showEvent.WaitOne() && !Quitting)
            {
                Post(ShowWindow);
            }
        })
        { IsBackground = true, Name = "LLMTray second launch" };
        thread.Start();
    }

    /// <summary>The package's local folder; a plain AppData folder when run unpackaged (development).</summary>
    /// <summary>The earlier package (another publisher) whose data this one took over, while it's still installed (adr/0017).</summary>
    public string? OldPackage { get; private set; }

    static string FindDataFolder()
    {
        string folder;
        try
        {
            folder = Windows.Storage.ApplicationData.Current.LocalFolder.Path;
            Current.OldPackage = CarryOver(folder);
        }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LLMTray");
        }
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>Why some of the earlier package's data couldn't be copied yet, when it couldn't: the chat says not to remove it yet.</summary>
    public string? CarryOverFailed { get; private set; }

    /// <summary>
    /// The data of the older LLMTray package of another publisher, copied in
    /// on this package's first start (adr/0017, DataCarryOver). Returns that
    /// package's folder name while it's still installed, so the chat can say
    /// to remove it.
    /// </summary>
    static string? CarryOver(string folder)
    {
        var id = Windows.ApplicationModel.Package.Current.Id;
        var packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
        var result = LLMTray.Core.Setup.DataCarryOver.Run(folder, packages, id.Name, id.FamilyName);
        Current.CarryOverFailed = result.Failed;
        return result.OldPackage;
    }
}
