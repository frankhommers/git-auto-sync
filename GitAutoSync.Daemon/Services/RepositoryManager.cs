using System.Collections.Concurrent;
using GitAutoSync.Core;
using GitAutoSync.Core.Config;
using GitAutoSync.Daemon.Models;
using Microsoft.Extensions.Logging;
using Tomlet;

namespace GitAutoSync.Daemon.Services;

public sealed class RepositoryManagerOptions
{
  public string ConfigPath { get; init; } = RepositoryManager.DefaultConfigPath;
  public bool AutoLoadOnStart { get; init; } = true;
  public bool AutoSaveOnChange { get; init; } = true;
}

public class RepositoryManager : IDisposable
{
  private readonly ConcurrentDictionary<string, RepositoryWorkerState> _workers = new();
  private readonly SemaphoreSlim _mutationLock = new(1, 1);
  private readonly ILoggerFactory _loggerFactory;
  private readonly EventBus _eventBus;
  private readonly RepositoryManagerOptions _options;

  public static readonly string DefaultConfigPath = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
    ".git-auto-sync",
    "config.toml");

  public RepositoryManager(
    ILoggerFactory loggerFactory,
    EventBus eventBus,
    RepositoryManagerOptions? options = null)
  {
    _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
    _eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
    _options = options ?? new RepositoryManagerOptions();

    if (_options.AutoLoadOnStart)
    {
      AutoLoadConfig();
    }
  }

  public Task<RepositoryInfo> AddRepositoryAsync(string path, string? name = null, List<string>? hosts = null)
  {
    return AddRepositoryInternalAsync(path, name, hosts, autoSave: _options.AutoSaveOnChange);
  }

  private async Task<RepositoryInfo> AddRepositoryInternalAsync(
    string path,
    string? name,
    List<string>? hosts,
    bool autoSave)
  {
    if (!Directory.Exists(path))
    {
      throw new DirectoryNotFoundException($"Repository path does not exist: {path}");
    }

    if (!Directory.Exists(Path.Combine(path, ".git")))
    {
      throw new InvalidOperationException($"Path is not a git repository: {path}");
    }

    string normalizedPath = Path.GetFullPath(path);
    string repoName = string.IsNullOrWhiteSpace(name) ? new DirectoryInfo(normalizedPath).Name : name;
    string id = Guid.NewGuid().ToString();

    RepositoryInfo info;
    await _mutationLock.WaitAsync().ConfigureAwait(false);
    try
    {
      if (_workers.Values.Any(s => PathEquals(s.Info.Path, normalizedPath)))
      {
        throw new InvalidOperationException($"Repository already exists at path: {normalizedPath}");
      }

      info = new RepositoryInfo
      {
        Id = id,
        Name = repoName,
        Path = normalizedPath,
        IsRunning = true,
        Status = "Running",
        LastActivity = DateTime.UtcNow,
      };

      GitAutoSyncDirectoryWorker worker = CreateWorker(info);
      RepositoryWorkerState state = new(info, worker, hosts is not null ? new List<string>(hosts) : new List<string>());

      if (!_workers.TryAdd(id, state))
      {
        worker.Dispose();
        throw new InvalidOperationException($"Failed to add repository: {repoName}");
      }
    }
    finally
    {
      _mutationLock.Release();
    }

    _eventBus.PublishRepositoryAdded(info);
    _eventBus.PublishStatusChange(id, true, "Running");
    _eventBus.PublishLog(repoName, "INFO", "Repository started");

    Serilog.Log.Information("Repository added and started: {Name} ({Id}) at {Path}", repoName, id, normalizedPath);

    if (autoSave)
    {
      await AutoSaveConfigAsync().ConfigureAwait(false);
    }

    return info;
  }

  public async Task StartRepositoryAsync(string id)
  {
    RepositoryInfo info;
    await _mutationLock.WaitAsync().ConfigureAwait(false);
    try
    {
      if (!_workers.TryGetValue(id, out RepositoryWorkerState? state))
      {
        throw new KeyNotFoundException($"Repository not found: {id}");
      }

      if (state.Info.IsRunning)
      {
        Serilog.Log.Warning("Repository {Id} is already running", id);
        return;
      }

      // Worker is disposed when a repository is stopped; recreate it before starting again.
      state.Worker = CreateWorker(state.Info);
      state.Info.IsRunning = true;
      state.Info.Status = "Running";
      state.Info.LastActivity = DateTime.UtcNow;
      info = state.Info;
    }
    finally
    {
      _mutationLock.Release();
    }

    _eventBus.PublishStatusChange(id, true, "Running");
    _eventBus.PublishLog(info.Name, "INFO", "Repository started");

    Serilog.Log.Information("Repository started: {Name} ({Id})", info.Name, id);
  }

  public async Task StopRepositoryAsync(string id)
  {
    RepositoryInfo info;
    await _mutationLock.WaitAsync().ConfigureAwait(false);
    try
    {
      if (!_workers.TryGetValue(id, out RepositoryWorkerState? state))
      {
        throw new KeyNotFoundException($"Repository not found: {id}");
      }

      if (!state.Info.IsRunning)
      {
        Serilog.Log.Warning("Repository {Id} is not running", id);
        return;
      }

      state.Worker.Dispose();
      state.Info.IsRunning = false;
      state.Info.Status = "Stopped";
      state.Info.LastActivity = DateTime.UtcNow;
      info = state.Info;
    }
    finally
    {
      _mutationLock.Release();
    }

    _eventBus.PublishStatusChange(id, false, "Stopped");
    _eventBus.PublishLog(info.Name, "INFO", "Repository stopped");

    Serilog.Log.Information("Repository stopped: {Id}", id);
  }

  public async Task StartAllAsync()
  {
    List<string> stoppedIds = _workers.Values
      .Where(s => !s.Info.IsRunning)
      .Select(s => s.Info.Id)
      .ToList();

    foreach (string id in stoppedIds)
    {
      await StartRepositoryAsync(id).ConfigureAwait(false);
    }
  }

  public async Task StopAllAsync()
  {
    List<string> runningIds = _workers.Values
      .Where(s => s.Info.IsRunning)
      .Select(s => s.Info.Id)
      .ToList();

    foreach (string id in runningIds)
    {
      await StopRepositoryAsync(id).ConfigureAwait(false);
    }
  }

  public async Task RemoveRepositoryAsync(string id)
  {
    RepositoryWorkerState? state;
    await _mutationLock.WaitAsync().ConfigureAwait(false);
    try
    {
      if (!_workers.TryRemove(id, out state))
      {
        throw new KeyNotFoundException($"Repository not found: {id}");
      }

      state.Worker.Dispose();
      state.Info.IsRunning = false;
      state.Info.Status = "Stopped";
    }
    finally
    {
      _mutationLock.Release();
    }

    _eventBus.PublishRepositoryRemoved(id);
    _eventBus.PublishLog(state.Info.Name, "INFO", "Repository removed");
    Serilog.Log.Information("Repository removed: {Id}", id);

    if (_options.AutoSaveOnChange)
    {
      await AutoSaveConfigAsync().ConfigureAwait(false);
    }
  }

  public IEnumerable<RepositoryInfo> GetRepositories()
  {
    return _workers.Values.Select(s => s.Info).ToList();
  }

  public RepositoryInfo? GetRepository(string id)
  {
    return _workers.TryGetValue(id, out RepositoryWorkerState? state) ? state.Info : null;
  }

  public Task LoadConfigAsync(string configPath)
  {
    return LoadConfigInternalAsync(configPath, autoSaveAfterLoad: _options.AutoSaveOnChange);
  }

  private async Task LoadConfigInternalAsync(string configPath, bool autoSaveAfterLoad)
  {
    if (!File.Exists(configPath))
    {
      throw new FileNotFoundException($"Config file not found: {configPath}");
    }

    string configContent = await File.ReadAllTextAsync(configPath).ConfigureAwait(false);
    Config config = TomletMain.To<Config>(configContent);

    int loadedCount = 0;
    int skippedCount = 0;

    foreach (RepoConfig repoConfig in config.Repos)
    {
      if (string.IsNullOrWhiteSpace(repoConfig.Path) || string.IsNullOrWhiteSpace(repoConfig.Name))
      {
        Serilog.Log.Warning("Skipping repo with empty path or name");
        skippedCount++;
        continue;
      }

      if (!repoConfig.MatchesHost())
      {
        Serilog.Log.Information("Skipping repo {Name} - hostname filter does not match", repoConfig.Name);
        skippedCount++;
        continue;
      }

      string normalizedPath = Path.GetFullPath(repoConfig.Path);
      if (_workers.Values.Any(s => PathEquals(s.Info.Path, normalizedPath)))
      {
        Serilog.Log.Information("Skipping repo {Name} - already loaded", repoConfig.Name);
        skippedCount++;
        continue;
      }

      try
      {
        await AddRepositoryInternalAsync(normalizedPath, repoConfig.Name, repoConfig.Hosts, autoSave: false)
          .ConfigureAwait(false);
        loadedCount++;
      }
      catch (Exception ex)
      {
        Serilog.Log.Error(ex, "Failed to load repository {Name} from config", repoConfig.Name);
        skippedCount++;
      }
    }

    if (autoSaveAfterLoad && loadedCount > 0 && !PathEquals(configPath, _options.ConfigPath))
    {
      await AutoSaveConfigAsync().ConfigureAwait(false);
    }

    Serilog.Log.Information(
      "Config loaded: {LoadedCount} repositories loaded, {SkippedCount} skipped",
      loadedCount,
      skippedCount);
  }

  public async Task SaveConfigAsync(string configPath)
  {
    string? dir = Path.GetDirectoryName(configPath);
    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
    {
      Directory.CreateDirectory(dir);
    }

    Config config = new()
    {
      Repos = _workers.Values.Select(s => new RepoConfig
      {
        Name = s.Info.Name,
        Path = s.Info.Path,
        Hosts = new List<string>(s.Hosts),
      }).ToList(),
    };

    string toml = TomletMain.TomlStringFrom(config);
    await File.WriteAllTextAsync(configPath, toml).ConfigureAwait(false);

    Serilog.Log.Information("Config saved to {ConfigPath} with {Count} repositories", configPath, config.Repos.Count);
  }

  private async Task AutoSaveConfigAsync()
  {
    try
    {
      await SaveConfigAsync(_options.ConfigPath).ConfigureAwait(false);
    }
    catch (Exception ex)
    {
      Serilog.Log.Warning(ex, "Failed to auto-save config");
    }
  }

  private void AutoLoadConfig()
  {
    try
    {
      if (!File.Exists(_options.ConfigPath))
      {
        return;
      }

      Serilog.Log.Information("Auto-loading config from {Path}", _options.ConfigPath);
      LoadConfigInternalAsync(_options.ConfigPath, autoSaveAfterLoad: false).GetAwaiter().GetResult();
    }
    catch (Exception ex)
    {
      Serilog.Log.Warning(ex, "Failed to auto-load config");
    }
  }

  private static bool PathEquals(string a, string b)
  {
    StringComparison comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
      ? StringComparison.OrdinalIgnoreCase
      : StringComparison.Ordinal;
    return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), comparison);
  }

  public void Dispose()
  {
    foreach (RepositoryWorkerState state in _workers.Values)
    {
      state.Worker.Dispose();
    }

    _workers.Clear();
    _mutationLock.Dispose();
  }

  private GitAutoSyncDirectoryWorker CreateWorker(RepositoryInfo info)
  {
    ILogger<GitAutoSyncDirectoryWorker> innerLogger = _loggerFactory.CreateLogger<GitAutoSyncDirectoryWorker>();
    ILogger<GitAutoSyncDirectoryWorker> forwardingLogger =
      new EventBusForwardingLogger<GitAutoSyncDirectoryWorker>(innerLogger, _eventBus, info);
    return new GitAutoSyncDirectoryWorker(forwardingLogger, info.Name, info.Path);
  }

  private sealed class RepositoryWorkerState(
    RepositoryInfo info,
    GitAutoSyncDirectoryWorker worker,
    List<string> hosts)
  {
    public RepositoryInfo Info { get; } = info;
    public GitAutoSyncDirectoryWorker Worker { get; set; } = worker;
    public List<string> Hosts { get; } = hosts;
  }

  private sealed class EventBusForwardingLogger<T>(
    ILogger<T> inner,
    EventBus eventBus,
    RepositoryInfo repoInfo) : ILogger<T>
  {
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

    public void Log<TState>(
      LogLevel logLevel,
      EventId eventId,
      TState state,
      Exception? exception,
      Func<TState, Exception?, string> formatter)
    {
      inner.Log(logLevel, eventId, state, exception, formatter);

      if (logLevel < LogLevel.Information)
      {
        return;
      }

      string message = formatter(state, exception);
      if (exception != null)
      {
        message = $"{message}: {exception.Message}";
      }

      string level = logLevel switch
      {
        LogLevel.Warning => "WARNING",
        LogLevel.Error or LogLevel.Critical => "ERROR",
        _ => "INFO",
      };

      repoInfo.LastActivity = DateTime.UtcNow;
      eventBus.PublishLog(repoInfo.Name, level, message);
    }
  }
}
