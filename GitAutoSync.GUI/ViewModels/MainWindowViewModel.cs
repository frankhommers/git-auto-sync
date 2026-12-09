using System.Collections.ObjectModel;
using ReactiveUI;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using GitAutoSync.Core;
using Serilog;
using ILogger = Serilog.ILogger;
using GitAutoSync.GUI.Commands;
using System.Windows.Input;
using System.Runtime.InteropServices;
using System.Reflection;
using System.Text;
using GitAutoSync.GUI.Services;
using GitAutoSync.GUI.Models;
using System.Diagnostics;
using System.Text.Json;
using Avalonia.Input.Platform;

namespace GitAutoSync.GUI.ViewModels;

public class MainWindowViewModel : ViewModelBase
{
  private string _configFilePath = "";
  private string _statusMessage = "Ready";
  private bool _isRunning = false;
  private RepositoryViewModel? _selectedRepository;
  private bool _isStartupEnabled = false;
  private string _selectedThemeMode = "Follow system";

  private readonly IStartupManager _startupManager;
  private readonly DaemonClient _daemonClient;
  private readonly DaemonWebSocketClient _webSocketClient;

  private bool _uiReady = false;
  private bool _shouldAutoStart = false;
  private readonly string? _explicitConfigFilePath;

  private static readonly string DefaultDaemonConfigPath = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
    ".git-auto-sync",
    "config.toml");

  private static readonly string SettingsFilePath = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
    ".config", "GitAutoSync", "settings.json");

  public ObservableCollection<RepositoryViewModel> Repositories { get; } = new();
  public ObservableCollection<LogEntryViewModel> LogEntries { get; } = new();
  public ObservableCollection<string> ThemeModes { get; } = new() {"Follow system", "Dark", "Light"};
  public ObservableCollection<OpenWithApp> OpenWithApps { get; } = new();

  public string RevealButtonText =>
    RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "Reveal in Finder"
    : RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "Reveal in Explorer"
    : "Reveal in Files";

  public string ConfigFilePath
  {
    get => _configFilePath;
    set
    {
      if (Dispatcher.UIThread.CheckAccess())
      {
        this.RaiseAndSetIfChanged(ref _configFilePath, value);
      }
      else
      {
        Dispatcher.UIThread.Post(() => this.RaiseAndSetIfChanged(ref _configFilePath, value));
      }
    }
  }

  public string StatusMessage
  {
    get => _statusMessage;
    set
    {
      if (Dispatcher.UIThread.CheckAccess())
      {
        this.RaiseAndSetIfChanged(ref _statusMessage, value);
      }
      else
      {
        Dispatcher.UIThread.Post(() => this.RaiseAndSetIfChanged(ref _statusMessage, value));
      }
    }
  }

  public bool IsRunning
  {
    get => _isRunning;
    set
    {
      if (Dispatcher.UIThread.CheckAccess())
      {
        this.RaiseAndSetIfChanged(ref _isRunning, value);
      }
      else
      {
        Dispatcher.UIThread.Post(() => this.RaiseAndSetIfChanged(ref _isRunning, value));
      }
    }
  }

  public RepositoryViewModel? SelectedRepository
  {
    get => _selectedRepository;
    set => this.RaiseAndSetIfChanged(ref _selectedRepository, value);
  }

  public string SelectedThemeMode
  {
    get => _selectedThemeMode;
    set
    {
      this.RaiseAndSetIfChanged(ref _selectedThemeMode, value);
      ApplyTheme(value);
      SaveAppSettings();
    }
  }

  private bool _canStartAll = false;
  private bool _canStopAll = false;
  private int _activeRepositories = 0;
  private int _totalRepositories = 0;

  public bool CanStartAll
  {
    get => _canStartAll;
    private set
    {
      if (Dispatcher.UIThread.CheckAccess())
      {
        this.RaiseAndSetIfChanged(ref _canStartAll, value);
      }
      else
      {
        Dispatcher.UIThread.Post(() => this.RaiseAndSetIfChanged(ref _canStartAll, value));
      }
    }
  }

  public bool IsStartupEnabled
  {
    get => _isStartupEnabled;
    private set
    {
      if (Dispatcher.UIThread.CheckAccess())
      {
        this.RaiseAndSetIfChanged(ref _isStartupEnabled, value);
      }
      else
      {
        Dispatcher.UIThread.Post(() => this.RaiseAndSetIfChanged(ref _isStartupEnabled, value));
      }
    }
  }

  public bool CanStopAll
  {
    get => _canStopAll;
    private set
    {
      if (Dispatcher.UIThread.CheckAccess())
      {
        this.RaiseAndSetIfChanged(ref _canStopAll, value);
      }
      else
      {
        Dispatcher.UIThread.Post(() => this.RaiseAndSetIfChanged(ref _canStopAll, value));
      }
    }
  }

  public int ActiveRepositories
  {
    get => _activeRepositories;
    private set
    {
      if (Dispatcher.UIThread.CheckAccess())
      {
        this.RaiseAndSetIfChanged(ref _activeRepositories, value);
      }
      else
      {
        Dispatcher.UIThread.Post(() => this.RaiseAndSetIfChanged(ref _activeRepositories, value));
      }
    }
  }

  public int TotalRepositories
  {
    get => _totalRepositories;
    private set
    {
      if (Dispatcher.UIThread.CheckAccess())
      {
        this.RaiseAndSetIfChanged(ref _totalRepositories, value);
      }
      else
      {
        Dispatcher.UIThread.Post(() => this.RaiseAndSetIfChanged(ref _totalRepositories, value));
      }
    }
  }

  // Commands
  public ICommand BrowseConfigCommand { get; }
  public ICommand SaveConfigCommand { get; }
  public ICommand AddRepoCommand { get; }
  public ICommand StartAllCommand { get; }
  public ICommand StopAllCommand { get; }
  public ICommand StartRepoCommand { get; }
  public ICommand StopRepoCommand { get; }
  public ICommand RemoveRepoCommand { get; }
  public ICommand RevealRepoCommand { get; }
  public ICommand OpenWithCommand { get; }
  public ICommand ClearLogCommand { get; }
  public ICommand ToggleStartupCommand { get; }
  public ICommand CopyLogCommand { get; }
  public ICommand OpenSponsorLinkCommand { get; }

  public MainWindowViewModel(
    DaemonClient daemonClient,
    DaemonWebSocketClient webSocketClient,
    string? configFilePath = null,
    bool autoStart = false)
  {
    // Store auto-start flag for later use when UI is ready
    _shouldAutoStart = autoStart;
    _explicitConfigFilePath = string.IsNullOrWhiteSpace(configFilePath) ? null : configFilePath;

    // Initialize daemon services
    _daemonClient = daemonClient;
    _webSocketClient = webSocketClient;

    // Initialize startup manager
    _startupManager = new StartupManager();

    // Initialize config path - use provided path or the daemon's default config path
    ConfigFilePath = _explicitConfigFilePath ?? DefaultDaemonConfigPath;

    // Initialize commands - use thread-safe commands to avoid threading issues
    BrowseConfigCommand = new ThreadSafeCommand(BrowseConfig);
    SaveConfigCommand = new ThreadSafeCommand(SaveConfig);
    AddRepoCommand = new ThreadSafeCommand(AddRepository);
    StartAllCommand = new ThreadSafeCommand(StartAll, () => CanStartAll);
    StopAllCommand = new ThreadSafeCommand(StopAll, () => CanStopAll);
    StartRepoCommand = new ThreadSafeCommand<RepositoryViewModel>(async repo =>
    {
      if (repo != null)
      {
        await StartRepository(repo);
      }
    });
    StopRepoCommand = new ThreadSafeCommand<RepositoryViewModel>(async repo =>
    {
      if (repo != null)
      {
        await StopRepository(repo);
      }
    });
    RemoveRepoCommand = new ThreadSafeCommand<RepositoryViewModel>(async repo =>
    {
      if (repo != null)
      {
        await RemoveRepository(repo);
      }
    });
    RevealRepoCommand = new ThreadSafeCommand<RepositoryViewModel>(async repo =>
    {
      if (repo != null)
      {
        await RevealRepository(repo);
      }
    });
    OpenWithCommand = new ThreadSafeCommand<OpenWithApp>(app =>
    {
      if (app != null)
      {
        OpenRepositoryWith(app);
      }
    });
    ClearLogCommand = new ThreadSafeCommand(ClearLog);
    ToggleStartupCommand = new ThreadSafeCommand(ToggleStartup);
    CopyLogCommand = new ThreadSafeCommand(CopyLog);
    OpenSponsorLinkCommand = new ThreadSafeCommand(OpenSponsorLink);

    // Subscribe to collection changes to update computed properties
    Repositories.CollectionChanged += (_, _) =>
    {
      if (Dispatcher.UIThread.CheckAccess())
      {
        UpdateComputedProperties();
      }
      else
      {
        Dispatcher.UIThread.Post(UpdateComputedProperties);
      }
    };

    // Setup WebSocket event handling
    _webSocketClient.EventReceived += OnDaemonEvent;

    // Setup logging
    SetupLogging();

    // Initialize computed properties
    UpdateComputedProperties();

    AddLogEntry("INFO", "Application", "Git Auto Sync started");
    AddLogEntry("INFO", "Daemon", "Waiting for daemon to start...");

    LoadAppSettings();
  }

  public void OnDaemonReady(bool daemonReady)
  {
    _ = Task.Run(async () =>
    {
      if (!daemonReady)
      {
        AddLogEntry("ERROR", "Daemon", "Failed to start daemon. Retrying...");

        // Retry connecting to daemon with backoff
        for (int attempt = 1; attempt <= 5; attempt++)
        {
          await Task.Delay(attempt * 1000);
          if (await _daemonClient.IsHealthyAsync())
          {
            AddLogEntry("INFO", "Daemon", $"Daemon became available on retry {attempt}");
            daemonReady = true;
            break;
          }
        }

        if (!daemonReady)
        {
          AddLogEntry("ERROR", "Daemon", "Daemon is not available. Please restart the application.");
          StatusMessage = "Daemon unavailable";
          return;
        }
      }

      AddLogEntry("INFO", "Daemon", "Daemon is running, connecting...");

      try
      {
        await _webSocketClient.ConnectAsync();
        AddLogEntry("INFO", "Daemon", "Connected to daemon WebSocket");
      }
      catch (Exception ex)
      {
        AddLogEntry("WARNING", "Daemon", $"WebSocket connection failed: {ex.Message}");
      }

      if (!string.IsNullOrEmpty(_explicitConfigFilePath))
      {
        try
        {
          if (File.Exists(_explicitConfigFilePath))
          {
            await _daemonClient.LoadConfigAsync(_explicitConfigFilePath);
            AddLogEntry("INFO", "Config", $"Loaded config from {_explicitConfigFilePath}");
          }
          else
          {
            AddLogEntry("WARNING", "Config", $"Specified config file not found: {_explicitConfigFilePath}");
          }
        }
        catch (Exception ex)
        {
          AddLogEntry("ERROR", "Config", $"Failed to load specified config: {ex.Message}");
        }
      }

      try
      {
        await LoadRepositoriesFromDaemon();
      }
      catch (Exception ex)
      {
        AddLogEntry("ERROR", "Daemon", $"Failed to load repositories: {ex.Message}");
      }

      try
      {
        await CheckStartupStatus();
      }
      catch (Exception ex)
      {
        AddLogEntry("WARNING", "Daemon", $"Failed to check startup status: {ex.Message}");
      }

      StatusMessage = "Connected to daemon";
    });
  }

  private void SetupLogging()
  {
    Log.Logger = new LoggerConfiguration()
      .Enrich.FromLogContext()
      .WriteTo.Console()
      .WriteTo.Sink(new GuiLogSink(this))
      .MinimumLevel.Debug()
      .CreateLogger();
  }

  private async Task LoadRepositoriesFromDaemon()
  {
    try
    {
      List<RepositoryDto> repos = await _daemonClient.GetRepositoriesAsync();

      await Dispatcher.UIThread.InvokeAsync(() =>
      {
        Repositories.Clear();

        foreach (RepositoryDto repoDto in repos)
        {
          RepositoryViewModel repoVm = new(repoDto.Name, repoDto.Path)
          {
            Id = repoDto.Id,
            IsRunning = repoDto.IsRunning,
            Status = repoDto.Status,
            LastActivity = repoDto.LastActivity?.ToLocalTime().ToString("HH:mm:ss") ?? "",
          };
          Repositories.Add(repoVm);
        }

        StatusMessage = $"Loaded {Repositories.Count} repositories from daemon";
        UpdateComputedProperties();

        // Force property change notifications
        this.RaisePropertyChanged(nameof(Repositories));
        this.RaisePropertyChanged(nameof(TotalRepositories));
        this.RaisePropertyChanged(nameof(CanStartAll));
        this.RaisePropertyChanged(nameof(StatusMessage));
      });

      AddLogEntry("INFO", "Daemon", $"Loaded {Repositories.Count} repositories from daemon");
    }
    catch (Exception ex)
    {
      AddLogEntry("ERROR", "Daemon", $"Failed to load repositories from daemon: {ex.Message}");
    }
  }

  private void OnDaemonEvent(object? sender, DaemonEventArgs e)
  {
    DaemonEvent evt = e.Event;

    Dispatcher.UIThread.InvokeAsync(() =>
    {
      try
      {
        switch (evt.Type)
        {
          case "status":
            HandleStatusChanged(evt.Data);
            break;
          case "log":
            HandleDaemonLog(evt.Data);
            break;
          case "repository_added":
            HandleRepositoryAdded(evt.Data);
            break;
          case "repository_removed":
            HandleRepositoryRemoved(evt.Data);
            break;
        }
      }
      catch (Exception ex)
      {
        AddLogEntry("ERROR", "WebSocket", $"Error handling event: {ex.Message}");
      }
    });
  }

  private void HandleStatusChanged(JsonElement data)
  {
    string? id = GetStringProperty(data, "repositoryId") ?? GetStringProperty(data, "id");
    if (string.IsNullOrEmpty(id))
    {
      return;
    }

    RepositoryViewModel? repo = Repositories.FirstOrDefault(r => r.Id == id);
    if (repo is null)
    {
      return;
    }

    bool? isRunning = GetBoolProperty(data, "isRunning");
    string? status = GetStringProperty(data, "status");

    if (isRunning.HasValue)
    {
      repo.IsRunning = isRunning.Value;
    }

    if (!string.IsNullOrEmpty(status))
    {
      repo.Status = status;
    }

    repo.LastActivity = DateTime.Now.ToString("HH:mm:ss");
    UpdateComputedProperties();
  }

  private void HandleDaemonLog(JsonElement data)
  {
    string repository = GetStringProperty(data, "repository") ?? "Daemon";
    string level = (GetStringProperty(data, "level") ?? "INFO").ToUpperInvariant();
    string message = GetStringProperty(data, "message") ?? "";

    RepositoryViewModel? repo = Repositories.FirstOrDefault(r =>
      string.Equals(r.Name, repository, StringComparison.OrdinalIgnoreCase));
    if (repo != null)
    {
      repo.LastActivity = DateTime.Now.ToString("HH:mm:ss");
    }

    AddLogEntry(level, repository, message);
  }

  private void HandleRepositoryAdded(JsonElement data)
  {
    string id = GetStringProperty(data, "id") ?? "";
    if (string.IsNullOrEmpty(id) || Repositories.Any(r => r.Id == id))
    {
      return;
    }

    string name = GetStringProperty(data, "name") ?? "";
    string path = GetStringProperty(data, "path") ?? "";
    bool isRunning = GetBoolProperty(data, "isRunning") ?? true;
    string status = GetStringProperty(data, "status") ?? (isRunning ? "Running" : "Stopped");

    RepositoryViewModel repoVm = new(name, path)
    {
      Id = id,
      IsRunning = isRunning,
      Status = status,
      LastActivity = DateTime.Now.ToString("HH:mm:ss"),
    };
    Repositories.Add(repoVm);
    UpdateComputedProperties();
  }

  private void HandleRepositoryRemoved(JsonElement data)
  {
    string? id = GetStringProperty(data, "repositoryId") ?? GetStringProperty(data, "id");
    RepositoryViewModel? repo = Repositories.FirstOrDefault(r => r.Id == id);
    if (repo != null)
    {
      Repositories.Remove(repo);
      UpdateComputedProperties();
    }
  }

  private static string? GetStringProperty(JsonElement element, string propertyName)
  {
    if (element.ValueKind != JsonValueKind.Object)
    {
      return null;
    }

    if (element.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.String)
    {
      return prop.GetString();
    }

    foreach (JsonProperty jsonProp in element.EnumerateObject())
    {
      if (string.Equals(jsonProp.Name, propertyName, StringComparison.OrdinalIgnoreCase) &&
          jsonProp.Value.ValueKind == JsonValueKind.String)
      {
        return jsonProp.Value.GetString();
      }
    }

    return null;
  }

  private static bool? GetBoolProperty(JsonElement element, string propertyName)
  {
    if (element.ValueKind != JsonValueKind.Object)
    {
      return null;
    }

    if (element.TryGetProperty(propertyName, out JsonElement prop) &&
        (prop.ValueKind == JsonValueKind.True || prop.ValueKind == JsonValueKind.False))
    {
      return prop.GetBoolean();
    }

    foreach (JsonProperty jsonProp in element.EnumerateObject())
    {
      if (string.Equals(jsonProp.Name, propertyName, StringComparison.OrdinalIgnoreCase) &&
          (jsonProp.Value.ValueKind == JsonValueKind.True || jsonProp.Value.ValueKind == JsonValueKind.False))
      {
        return jsonProp.Value.GetBoolean();
      }
    }

    return null;
  }

  private async Task BrowseConfig()
  {
    TopLevel? topLevel = TopLevel.GetTopLevel(
      App.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime
        desktop
        ? desktop.MainWindow
        : null);

    if (topLevel != null)
    {
      IReadOnlyList<IStorageFile> files = await topLevel.StorageProvider.OpenFilePickerAsync(
        new FilePickerOpenOptions
        {
          Title = "Select Configuration File",
          AllowMultiple = false,
          FileTypeFilter = new[]
          {
            new FilePickerFileType("TOML Files") {Patterns = new[] {"*.toml"}},
            new FilePickerFileType("All Files") {Patterns = new[] {"*"}},
          },
        });

      if (files.Count > 0)
      {
        await Dispatcher.UIThread.InvokeAsync(() => { ConfigFilePath = files[0].Path.LocalPath; });
        _ = LoadConfigurationFromFile();
      }
    }
  }

  private async Task LoadConfigurationFromFile()
  {
    try
    {
      if (!File.Exists(ConfigFilePath))
      {
        await Dispatcher.UIThread.InvokeAsync(() => { StatusMessage = "Config file not found"; });
        AddLogEntry("ERROR", "Config", $"Config file not found: {ConfigFilePath}");
        return;
      }

      // Stop all running workers before loading new config
      await StopAll();

      // Load config via daemon API
      await _daemonClient.LoadConfigAsync(ConfigFilePath);

      // Reload repositories from daemon
      await LoadRepositoriesFromDaemon();

      AddLogEntry("INFO", "Config", $"Loaded {Repositories.Count} repositories via daemon");
    }
    catch (Exception ex)
    {
      await Dispatcher.UIThread.InvokeAsync(() => { StatusMessage = $"Error loading config: {ex.Message}"; });
      AddLogEntry("ERROR", "Config", $"Error loading config: {ex.Message}");
    }
  }

  private async Task AddRepository()
  {
    TopLevel? topLevel = TopLevel.GetTopLevel(
      App.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime
        desktop
        ? desktop.MainWindow
        : null);

    if (topLevel != null)
    {
      IReadOnlyList<IStorageFolder> folders = await topLevel.StorageProvider.OpenFolderPickerAsync(
        new FolderPickerOpenOptions
        {
          Title = "Select Repository Folder",
          AllowMultiple = false,
        });

      if (folders.Count > 0)
      {
        string folderPath = folders[0].Path.LocalPath;
        string gitPath = Path.Combine(folderPath, ".git");

        if (!Directory.Exists(gitPath))
        {
          await Dispatcher.UIThread.InvokeAsync(() => { StatusMessage = "Selected folder is not a git repository"; });
          AddLogEntry("ERROR", "Repository", "Selected folder is not a git repository");
          return;
        }

        string repoName = new DirectoryInfo(folderPath).Name;

        try
        {
          RepositoryDto? repoDto = await _daemonClient.AddRepositoryAsync(repoName, folderPath);
          if (repoDto != null)
          {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
              if (!Repositories.Any(r => r.Id == repoDto.Id))
              {
                RepositoryViewModel repoVm = new(repoDto.Name, repoDto.Path)
                {
                  Id = repoDto.Id,
                  IsRunning = repoDto.IsRunning,
                  Status = repoDto.Status,
                  LastActivity = repoDto.LastActivity?.ToLocalTime().ToString("HH:mm:ss") ?? DateTime.Now.ToString("HH:mm:ss"),
                };
                Repositories.Add(repoVm);
              }

              StatusMessage = $"Added repository: {repoName}";
              UpdateComputedProperties();
            });

            AddLogEntry("INFO", "Repository", $"Added repository: {repoName}");
          }
        }
        catch (Exception ex)
        {
          AddLogEntry("ERROR", "Repository", $"Failed to add repository: {ex.Message}");
        }
      }
    }
  }

  private async Task StartAll()
  {
    try
    {
      StatusMessage = "Starting all repositories...";

      await _daemonClient.StartAllAsync();

      await Dispatcher.UIThread.InvokeAsync(() =>
      {
        string now = DateTime.Now.ToString("HH:mm:ss");
        foreach (RepositoryViewModel repo in Repositories)
        {
          repo.IsRunning = true;
          repo.Status = "Running";
          repo.LastActivity = now;
        }

        UpdateComputedProperties();
      });

      StatusMessage = "All repositories started";
      AddLogEntry("INFO", "Daemon", "All repositories started");

      // Reconcile with daemon state to avoid stale UI if any repository failed to transition.
      await LoadRepositoriesFromDaemon();
    }
    catch (Exception ex)
    {
      IsRunning = false;
      AddLogEntry("ERROR", "Daemon", $"Failed to start all repositories: {ex.Message}");
    }
  }

  private async Task StopAll()
  {
    try
    {
      StatusMessage = "Stopping all repositories...";

      await _daemonClient.StopAllAsync();

      await Dispatcher.UIThread.InvokeAsync(() =>
      {
        string now = DateTime.Now.ToString("HH:mm:ss");
        foreach (RepositoryViewModel repo in Repositories)
        {
          repo.IsRunning = false;
          repo.Status = "Stopped";
          repo.LastActivity = now;
        }

        UpdateComputedProperties();
      });

      StatusMessage = "All repositories stopped";
      AddLogEntry("INFO", "Daemon", "All repositories stopped");

      // Reconcile with daemon state to avoid stale UI if any repository failed to transition.
      await LoadRepositoriesFromDaemon();
    }
    catch (Exception ex)
    {
      AddLogEntry("ERROR", "Daemon", $"Failed to stop all repositories: {ex.Message}");
    }
  }

  private async Task StartRepository(RepositoryViewModel repo)
  {
    try
    {
      if (string.IsNullOrEmpty(repo.Id))
      {
        AddLogEntry("ERROR", repo.Name, "Repository ID is missing");
        return;
      }

      await _daemonClient.StartRepositoryAsync(repo.Id);
      await Dispatcher.UIThread.InvokeAsync(() =>
      {
        repo.IsRunning = true;
        repo.Status = "Running";
        repo.LastActivity = DateTime.Now.ToString("HH:mm:ss");
        UpdateComputedProperties();
      });
      AddLogEntry("INFO", repo.Name, "Repository started");
    }
    catch (Exception ex)
    {
      AddLogEntry("ERROR", repo.Name, $"Failed to start: {ex.Message}");
    }
  }

  private async Task StopRepository(RepositoryViewModel repo)
  {
    try
    {
      if (string.IsNullOrEmpty(repo.Id))
      {
        AddLogEntry("ERROR", repo.Name, "Repository ID is missing");
        return;
      }

      await _daemonClient.StopRepositoryAsync(repo.Id);
      await Dispatcher.UIThread.InvokeAsync(() =>
      {
        repo.IsRunning = false;
        repo.Status = "Stopped";
        repo.LastActivity = DateTime.Now.ToString("HH:mm:ss");
        UpdateComputedProperties();
      });
      AddLogEntry("INFO", repo.Name, "Repository stopped");
    }
    catch (Exception ex)
    {
      AddLogEntry("ERROR", repo.Name, $"Failed to stop: {ex.Message}");
    }
  }

  private async Task RemoveRepository(RepositoryViewModel repo)
  {
    try
    {
      if (string.IsNullOrEmpty(repo.Id))
      {
        AddLogEntry("ERROR", repo.Name, "Repository ID is missing");
        return;
      }

      await _daemonClient.RemoveRepositoryAsync(repo.Id);

      await Dispatcher.UIThread.InvokeAsync(() =>
      {
        Repositories.Remove(repo);
        UpdateComputedProperties();
      });

      AddLogEntry("INFO", repo.Name, "Repository removed");
    }
    catch (Exception ex)
    {
      AddLogEntry("ERROR", repo.Name, $"Failed to remove: {ex.Message}");
    }
  }

  private async Task RevealRepository(RepositoryViewModel repo)
  {
    try
    {
      if (!Directory.Exists(repo.Path))
      {
        AddLogEntry("ERROR", repo.Name, $"Folder not found: {repo.Path}");
        return;
      }

      if (App.Current?.ApplicationLifetime
            is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop
          && desktop.MainWindow is { } window
          && TopLevel.GetTopLevel(window)?.Launcher is { } launcher)
      {
        await launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(repo.Path));
        AddLogEntry("INFO", repo.Name, $"Revealed in file manager: {repo.Path}");
      }
    }
    catch (Exception ex)
    {
      AddLogEntry("ERROR", repo.Name, $"Failed to reveal folder: {ex.Message}");
    }
  }

  private void OpenRepositoryWith(OpenWithApp app)
  {
    RepositoryViewModel? repo = SelectedRepository;
    if (repo is null)
    {
      return;
    }

    if (!OpenWithCommandParser.TryParse(app.Command, repo.Path, out string fileName, out List<string> arguments))
    {
      AddLogEntry("ERROR", repo.Name, $"Invalid 'Open with' command for {app.Name}");
      return;
    }

    try
    {
      ProcessStartInfo startInfo = new(fileName)
      {
        UseShellExecute = false,
        // Run with the repository as working directory so cwd-based CLIs
        // (e.g. Fork's "fork open") target the right repo.
        WorkingDirectory = repo.Path,
      };
      foreach (string argument in arguments)
      {
        startInfo.ArgumentList.Add(argument);
      }

      Process.Start(startInfo);
      AddLogEntry("INFO", repo.Name, $"Opened in {app.Name}");
    }
    catch (Exception ex)
    {
      AddLogEntry("ERROR", repo.Name, $"Failed to open in {app.Name}: {ex.Message}");
    }
  }

  public void UpdateOpenWithApps(IEnumerable<OpenWithApp> apps)
  {
    void Apply()
    {
      OpenWithApps.Clear();
      foreach (OpenWithApp app in apps.Take(AppSettingsStore.MaxOpenWithApps))
      {
        OpenWithApps.Add(app);
      }

      SaveAppSettings();
    }

    if (Dispatcher.UIThread.CheckAccess())
    {
      Apply();
    }
    else
    {
      Dispatcher.UIThread.Post(Apply);
    }
  }

  private async Task CopyLog()
  {
    try
    {
      IClipboard? clipboard = TopLevel.GetTopLevel(
        App.Current?.ApplicationLifetime is
          Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop
          ? desktop.MainWindow
          : null)?.Clipboard;

      if (clipboard != null)
      {
        string logText = BuildLogText();
        await clipboard.SetTextAsync(logText);
        AddLogEntry("INFO", "Application", "Log copied to clipboard");
      }
    }
    catch (Exception ex)
    {
      AddLogEntry("ERROR", "Application", $"Failed to copy log: {ex.Message}");
    }
  }

  private void ClearLog()
  {
    LogEntries.Clear();
    AddLogEntry("INFO", "Application", "Log cleared");
  }

  private async Task OpenSponsorLink()
  {
    try
    {
      if (Avalonia.Application.Current?.ApplicationLifetime
          is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop
          && desktop.MainWindow is { } window)
      {
        var topLevel = TopLevel.GetTopLevel(window);
        if (topLevel?.Launcher is { } launcher)
        {
          await launcher.LaunchUriAsync(new Uri("https://ko-fi.com/frankhommers"));
        }
      }
    }
    catch
    {
      // Browser launch failed
    }
  }

  private async Task CheckStartupStatus()
  {
    try
    {
      IsStartupEnabled = await _startupManager.IsEnabledAsync();
    }
    catch (Exception ex)
    {
      AddLogEntry("WARNING", "Startup", $"Failed to check startup status: {ex.Message}");
    }
  }

  private async Task ToggleStartup()
  {
    try
    {
      if (!_startupManager.IsSupported)
      {
        StatusMessage = _startupManager.GetStatusMessage();
        AddLogEntry("ERROR", "Startup", _startupManager.GetStatusMessage());
        return;
      }

      if (IsStartupEnabled)
      {
        // Disabling startup - no config file needed
        bool success = await _startupManager.DisableAsync();
        if (success)
        {
          IsStartupEnabled = false;
          StatusMessage = "Startup on login disabled";
          AddLogEntry("INFO", "Startup", "Startup on login disabled successfully");
        }
        else
        {
          StatusMessage = "Failed to disable startup on login";
          AddLogEntry("ERROR", "Startup", "Failed to disable startup on login");
        }
      }
      else
      {
        // Enabling startup - config file is required
        if (string.IsNullOrEmpty(ConfigFilePath) || !File.Exists(ConfigFilePath))
        {
          StatusMessage = "Please load a configuration file first";
          AddLogEntry("ERROR", "Startup", "Cannot set up startup without a valid configuration file");
          return;
        }

        bool success = await _startupManager.EnableAsync(ConfigFilePath);
        if (success)
        {
          IsStartupEnabled = true;
          StatusMessage = "Startup on login enabled";
          AddLogEntry("INFO", "Startup", "Startup on login enabled successfully");
        }
        else
        {
          StatusMessage = "Failed to enable startup on login";
          AddLogEntry("ERROR", "Startup", "Failed to enable startup on login");
        }
      }
    }
    catch (Exception ex)
    {
      StatusMessage = $"Startup toggle failed: {ex.Message}";
      AddLogEntry("ERROR", "Startup", $"Startup toggle failed: {ex.Message}");
    }
  }

  private void UpdateComputedProperties()
  {
    // This method will be called from UI thread or marshaled to UI thread
    if (Dispatcher.UIThread.CheckAccess())
    {
      TotalRepositories = Repositories.Count;
      ActiveRepositories = Repositories.Count(r => r.IsRunning);
      IsRunning = ActiveRepositories > 0;
      CanStartAll = TotalRepositories > 0 && ActiveRepositories < TotalRepositories;
      CanStopAll = ActiveRepositories > 0;

      // Notify commands that CanExecute might have changed
      ((ThreadSafeCommand) StartAllCommand).RaiseCanExecuteChanged();
      ((ThreadSafeCommand) StopAllCommand).RaiseCanExecuteChanged();
    }
    else
    {
      Dispatcher.UIThread.InvokeAsync(() =>
      {
        TotalRepositories = Repositories.Count;
        ActiveRepositories = Repositories.Count(r => r.IsRunning);
        IsRunning = ActiveRepositories > 0;
        CanStartAll = TotalRepositories > 0 && ActiveRepositories < TotalRepositories;
        CanStopAll = ActiveRepositories > 0;

        // Notify commands that CanExecute might have changed
        ((ThreadSafeCommand) StartAllCommand).RaiseCanExecuteChanged();
        ((ThreadSafeCommand) StopAllCommand).RaiseCanExecuteChanged();
      });
    }
  }

  public void AddLogEntry(string level, string repository, string message)
  {
    LogEntryViewModel entry = new()
    {
      Timestamp = DateTime.Now,
      Level = level,
      Repository = repository,
      Message = message,
    };

    // Ensure this is always called on UI thread
    if (Dispatcher.UIThread.CheckAccess())
    {
      AddLogEntryToCollection(entry);
    }
    else
    {
      Dispatcher.UIThread.InvokeAsync(() => AddLogEntryToCollection(entry));
    }
  }

  private void AddLogEntryToCollection(LogEntryViewModel entry)
  {
    LogEntries.Insert(0, entry);

    // Keep only last 1000 entries
    while (LogEntries.Count > 1000)
    {
      LogEntries.RemoveAt(LogEntries.Count - 1);
    }
  }

  private string BuildLogText()
  {
    StringBuilder sb = new();
    foreach (LogEntryViewModel e in LogEntries)
    {
      sb.AppendLine($"{e.Timestamp:HH:mm:ss} {e.Level,-7} {e.Repository,-15} {e.Message}");
    }

    return sb.ToString();
  }

  private async Task SaveConfig()
  {
    try
    {
      if (string.IsNullOrEmpty(ConfigFilePath))
      {
        // If no config file is loaded, we need a path first
        AddLogEntry("ERROR", "Config", "No configuration file path set. Please use 'Open Configuration' first.");
        return;
      }

      // Save config via daemon API
      await _daemonClient.SaveConfigAsync(ConfigFilePath);
      AddLogEntry("INFO", "Config", $"Configuration saved to {ConfigFilePath} via daemon");
    }
    catch (Exception ex)
    {
      AddLogEntry("ERROR", "Config", $"Failed to save configuration: {ex.Message}");
    }
  }

  private async Task AutoStartMonitoringAsync()
  {
    try
    {
      AddLogEntry("INFO", "AutoStart", "Auto-start monitoring requested...");

      // Check if UI is ready first
      if (!_uiReady)
      {
        AddLogEntry("WARNING", "AutoStart", "UI not ready yet, auto-start may be delayed");
      }

      // First check if repositories are already loaded
      if (Repositories.Count > 0)
      {
        AddLogEntry("INFO", "AutoStart", $"Found {Repositories.Count} repositories already loaded");

        if (CanStartAll && !IsRunning)
        {
          AddLogEntry("INFO", "AutoStart", $"Auto-starting monitoring for {Repositories.Count} repositories");
          await StartAll();
          return;
        }
        else if (IsRunning)
        {
          AddLogEntry("INFO", "AutoStart", "Monitoring already running, auto-start not needed");
          return;
        }
        else
        {
          AddLogEntry(
            "WARNING",
            "AutoStart",
            "Cannot start monitoring - repositories loaded but start conditions not met");
          return;
        }
      }

      // Wait for config to load by checking repository count periodically
      AddLogEntry("INFO", "AutoStart", "Waiting for configuration to load...");
      int attempts = 0;
      const int maxAttempts = 30; // Wait up to 30 seconds

      while (attempts < maxAttempts)
      {
        await Task.Delay(1000); // Wait 1 second
        attempts++;

        if (Repositories.Count > 0)
        {
          AddLogEntry(
            "INFO",
            "AutoStart",
            $"Configuration loaded with {Repositories.Count} repositories after {attempts} seconds");

          // Config loaded, now check if we can start
          if (CanStartAll && !IsRunning)
          {
            AddLogEntry("INFO", "AutoStart", $"Auto-starting monitoring for {Repositories.Count} repositories");
            await StartAll();
            return;
          }
          else if (IsRunning)
          {
            AddLogEntry("INFO", "AutoStart", "Monitoring already running, auto-start not needed");
            return;
          }
        }
      }

      // Timeout reached
      AddLogEntry("WARNING", "AutoStart", "Auto-start timeout: No repositories loaded or unable to start monitoring");
    }
    catch (Exception ex)
    {
      AddLogEntry("ERROR", "AutoStart", $"Failed to auto-start monitoring: {ex.Message}");
    }
  }

  public void OnUIReady()
  {
    _uiReady = true;

    AddLogEntry("INFO", "Application", "UI ready");

    // If auto-start was requested, start monitoring
    if (_shouldAutoStart)
    {
      AddLogEntry("INFO", "Application", "UI ready, checking for auto-start...");
      _ = Task.Run(async () =>
      {
        // Give a small delay to ensure everything is fully initialized
        await Task.Delay(500);
        await AutoStartMonitoringAsync();
      });
    }
  }

  private static void ApplyTheme(string themeMode)
  {
    if (Application.Current is null)
    {
      return;
    }

    Application.Current.RequestedThemeVariant = themeMode switch
    {
      "Dark" => ThemeVariant.Dark,
      "Light" => ThemeVariant.Light,
      _ => ThemeVariant.Default,
    };
  }

  private void SaveAppSettings()
  {
    try
    {
      AppSettings settings = new()
      {
        ThemeMode = SelectedThemeMode,
        OpenWithApps = OpenWithApps.ToList(),
      };

      AppSettingsStore.Save(SettingsFilePath, settings);
    }
    catch (Exception ex)
    {
      AddLogEntry("WARNING", "Settings", $"Could not save settings: {ex.Message}");
    }
  }

  public void LoadAppSettings()
  {
    try
    {
      AppSettings settings = AppSettingsStore.Load(SettingsFilePath);

      if (!string.IsNullOrEmpty(settings.ThemeMode))
      {
        _selectedThemeMode = settings.ThemeMode;
        this.RaisePropertyChanged(nameof(SelectedThemeMode));
        ApplyTheme(settings.ThemeMode);
      }

      OpenWithApps.Clear();
      foreach (OpenWithApp app in settings.OpenWithApps)
      {
        OpenWithApps.Add(app);
      }
    }
    catch (Exception ex)
    {
      AddLogEntry("WARNING", "Settings", $"Could not load settings: {ex.Message}");
    }
  }

  public void Dispose()
  {
    _webSocketClient.EventReceived -= OnDaemonEvent;
    _webSocketClient.Dispose();
  }
}