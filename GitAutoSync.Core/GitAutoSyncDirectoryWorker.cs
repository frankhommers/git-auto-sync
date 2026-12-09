using System.Text;
using System.Timers;
using CliWrap;
using Microsoft.Extensions.Logging;
using Notifs;

namespace GitAutoSync.Core;

public class GitAutoSyncDirectoryWorker : IDisposable
{
  private static readonly NotifyFilters WatchedNotifyFilters =
    NotifyFilters.Attributes |
    NotifyFilters.CreationTime |
    NotifyFilters.DirectoryName |
    NotifyFilters.FileName |
    NotifyFilters.LastWrite |
    NotifyFilters.Security |
    NotifyFilters.Size;

  private readonly ILogger<GitAutoSyncDirectoryWorker> _logger;
  private readonly string _repoName;
  private readonly DirectoryInfo _repoDir;
  private readonly DirectoryInfo _repoGitDir;
  private readonly System.Timers.Timer _afterFileSystemWatcherTimer;
  private readonly System.Timers.Timer _periodicTimer;
  private readonly object _queueLock = new();
  private readonly List<(string? filePath, EventType eventType)> _queue = new();
  private readonly SemaphoreSlim _gitSemaphore = new(1, 1);
  private readonly CancellationTokenSource _disposeCts = new();
  private readonly FileSystemWatcher _watcher;
  private readonly NotificationOptions? _notificationOptions;
  private int _disposed;

  public enum EventType
  {
    Created,
    Changed,
    Deleted,
    Renamed,
    ForcedCheck,
  }

  public GitAutoSyncDirectoryWorker(
    ILogger<GitAutoSyncDirectoryWorker> logger,
    string repoName,
    string repoPath,
    NotificationOptions? notificationOptions = null,
    TimeSpan? debounceDelay = null,
    TimeSpan? periodicInterval = null)
  {
    _logger = logger;
    _repoName = repoName;
    _notificationOptions = notificationOptions;
    logger.LogInformation("Initializing RepoFileSystemWatcher for {RepoName}", repoName);
    _repoDir = new DirectoryInfo(FileUtils.GetExactPathName(repoPath));
    _repoGitDir = new DirectoryInfo(FileUtils.GetExactPathName(Path.Combine(_repoDir.FullName, ".git")));
    if (!_repoGitDir.Exists)
    {
      throw new ArgumentException("Does not contain a .git directory.", nameof(repoPath));
    }

    _afterFileSystemWatcherTimer = new System.Timers.Timer(debounceDelay ?? TimeSpan.FromSeconds(5));
    _afterFileSystemWatcherTimer.Elapsed += AfterFileSystemWatcherTimerOnElapsed;
    _afterFileSystemWatcherTimer.AutoReset = false;

    _watcher = new FileSystemWatcher(_repoDir.FullName)
    {
      NotifyFilter = WatchedNotifyFilters,
      IncludeSubdirectories = true,
    };
    _watcher.Changed += WatcherOnChanged;
    _watcher.Created += WatcherOnCreated;
    _watcher.Deleted += WatcherOnDeleted;
    _watcher.Renamed += WatcherOnRenamed;
    _watcher.Error += WatcherOnError;
    _watcher.EnableRaisingEvents = true;

    Enqueue(null, EventType.ForcedCheck);

    _periodicTimer = new System.Timers.Timer(periodicInterval ?? TimeSpan.FromMinutes(5));
    _periodicTimer.Elapsed += PeriodicTimerOnElapsed;
    _periodicTimer.AutoReset = true;
    _periodicTimer.Start();
    StartOrRestartAfterFileSystemWatcherTimer();
  }

  private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

  public Task TriggerSyncAsync()
  {
    if (IsDisposed)
    {
      return Task.CompletedTask;
    }

    return SynchronizeAsync(new List<(string? filePath, EventType eventType)> { (null, EventType.ForcedCheck) });
  }

  private void PeriodicTimerOnElapsed(object? sender, ElapsedEventArgs e)
  {
    if (IsDisposed)
    {
      return;
    }

    _logger.LogInformation("Periodic timer enqueueing forced check event");
    Enqueue(null, EventType.ForcedCheck);
    SynchronizeIfNeeded();
  }

  private void StartOrRestartAfterFileSystemWatcherTimer()
  {
    lock (_queueLock)
    {
      if (IsDisposed)
      {
        return;
      }

      try
      {
        _afterFileSystemWatcherTimer.Stop();
        _afterFileSystemWatcherTimer.AutoReset = false;
        _afterFileSystemWatcherTimer.Start();
      }
      catch (ObjectDisposedException)
      {
        // Worker was disposed concurrently
      }
    }
  }

  private void AfterFileSystemWatcherTimerOnElapsed(object? sender, ElapsedEventArgs e)
  {
    SynchronizeIfNeeded();
  }

  private void SynchronizeIfNeeded()
  {
    List<(string? filePath, EventType eventType)> list;
    lock (_queueLock)
    {
      if (IsDisposed || _queue.Count == 0)
      {
        return;
      }

      list = new List<(string? filePath, EventType eventType)>(_queue);
      _queue.Clear();
    }

    _ = Task.Run(() => SynchronizeAsync(list));
  }

  private async Task<(CommandResult commandResult, string stdOut, string stdErr)> ExecuteGitAsync(
    IEnumerable<string> arguments,
    bool notifyOnError = true)
  {
    string[] argArray = arguments as string[] ?? arguments.ToArray();
    string displayArgs = string.Join(" ", argArray);
    _logger.LogInformation("Executing: git {Arguments}", displayArgs);
    StringBuilder sbStdOut = new();
    StringBuilder sbStdErr = new();
    CommandResult statusResult = await Cli
      .Wrap("git")
      .WithValidation(CommandResultValidation.None)
      .WithWorkingDirectory(_repoDir.FullName)
      .WithArguments(argArray)
      .WithStandardOutputPipe(PipeTarget.ToStringBuilder(sbStdOut))
      .WithStandardErrorPipe(PipeTarget.ToStringBuilder(sbStdErr))
      .ExecuteAsync(_disposeCts.Token)
      .ConfigureAwait(false);
    _logger.LogInformation("Status: {ExitCode}", statusResult.ExitCode);
    string stdOut = sbStdOut.ToString();
    string stdErr = sbStdErr.ToString();
    if (!string.IsNullOrWhiteSpace(stdOut))
    {
      _logger.LogDebug("Output: {Output}", stdOut);
    }

    if (!string.IsNullOrWhiteSpace(stdErr))
    {
      if (statusResult.ExitCode != 0)
      {
        _logger.LogError("Error: {StdErr}", stdErr);
      }
      else
      {
        _logger.LogDebug("Stderr: {StdErr}", stdErr);
      }
    }

    if (statusResult.ExitCode != 0 && notifyOnError)
    {
      _logger.LogError("Git error occurred, error executing git {Arguments}", displayArgs);
      await NotifySafeAsync("GitAutoSync", _repoName, $"Error executing git {displayArgs}").ConfigureAwait(false);
    }

    return (statusResult, stdOut, stdErr);
  }

  private async Task NotifySafeAsync(string title, string subtitle, string message)
  {
    try
    {
      await Notification.NotifyAsync(title, subtitle, message, _notificationOptions).ConfigureAwait(false);
    }
    catch (Exception ex)
    {
      _logger.LogDebug(ex, "Failed to send notification");
    }
  }

  private async Task SynchronizeAsync(List<(string? filePath, EventType eventType)> list)
  {
    if (IsDisposed)
    {
      return;
    }

    bool acquired = false;
    try
    {
      await _gitSemaphore.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
      acquired = true;

      bool mustProcess = false;
      if (list.Any(s => s.eventType == EventType.ForcedCheck))
      {
        mustProcess = true;
      }
      else
      {
        bool hasNonGitChanges = list
          .Where(x => !string.IsNullOrWhiteSpace(x.filePath))
          .Any(x => !FileUtils.IsDescendantOfDirectory(_repoGitDir.FullName, x.filePath!));

        if (hasNonGitChanges)
        {
          mustProcess = true;
        }
      }

      if (!mustProcess)
      {
        return;
      }

      _logger.LogInformation("Checking local status");
      (_, string gitStatusOutput, _) = await ExecuteGitAsync(["status", "--porcelain"]).ConfigureAwait(false);
      List<(string status, string filePath)> changedOutgoingFiles = ParseStatusOutput(gitStatusOutput);
      _logger.LogInformation("Local: {FileCount} files changed", changedOutgoingFiles.Count);

      _logger.LogInformation("Fetching remote status");
      await ExecuteGitAsync(["fetch", "--prune", "--all", "--force", "--verbose"]).ConfigureAwait(false);

      (bool hasUpstream, int aheadCount, int behindCount) = await GetAheadBehindAsync().ConfigureAwait(false);
      if (hasUpstream)
      {
        _logger.LogInformation("Remote divergence: ahead={Ahead}, behind={Behind}", aheadCount, behindCount);
      }
      else
      {
        _logger.LogInformation("No upstream tracking branch configured; pull/push sync skipped");
      }

      string commitMessage = string.Empty;
      bool createdCommit = false;
      if (changedOutgoingFiles.Count > 0)
      {
        await ExecuteGitAsync(["add", "--all"]).ConfigureAwait(false);

        (_, gitStatusOutput, _) = await ExecuteGitAsync(["status", "--porcelain"]).ConfigureAwait(false);
        changedOutgoingFiles = ParseStatusOutput(gitStatusOutput);

        if (changedOutgoingFiles.Count > 0)
        {
          commitMessage = BuildCommitMessage(changedOutgoingFiles);
          (CommandResult commitResult, _, _) =
            await ExecuteGitAsync(["commit", "-m", commitMessage]).ConfigureAwait(false);
          createdCommit = commitResult.ExitCode == 0;
        }
      }

      if (hasUpstream && behindCount > 0)
      {
        (CommandResult commandResult, string stdOut, string stdErr) pullResult =
          await ExecuteGitAsync(["pull", "--rebase", "--autostash", "--stat"]).ConfigureAwait(false);
        if (pullResult.commandResult.ExitCode != 0)
        {
          _logger.LogWarning("Pull with rebase failed");
          await NotifySafeAsync(
            "GitAutoSync",
            _repoName,
            $"Pull/rebase failed (stdout: {pullResult.stdOut}, stderr: {pullResult.stdErr})").ConfigureAwait(false);
          return;
        }

        if (!string.IsNullOrWhiteSpace(pullResult.stdOut))
        {
          await NotifySafeAsync(
            "GitAutoSync",
            "Synchronized (rebase) files from remote to local",
            pullResult.stdOut).ConfigureAwait(false);
        }

        (hasUpstream, aheadCount, behindCount) = await GetAheadBehindAsync().ConfigureAwait(false);
      }

      bool shouldPush = createdCommit || (hasUpstream && aheadCount > 0);
      if (hasUpstream && shouldPush)
      {
        (CommandResult commandResult, string stdOut, string stdErr) pushResult =
          await ExecuteGitAsync(["push", "--verbose"]).ConfigureAwait(false);
        if (pushResult.commandResult.ExitCode != 0)
        {
          _logger.LogWarning("Push failed");
          await NotifySafeAsync(
            "GitAutoSync",
            _repoName,
            $"Push failed (stdout: {pushResult.stdOut}, stderr: {pushResult.stdErr})").ConfigureAwait(false);
        }
        else
        {
          await NotifySafeAsync(
            "GitAutoSync",
            _repoName,
            $"Synchronized (push) files from local to remote {commitMessage}").ConfigureAwait(false);
        }
      }
    }
    catch (OperationCanceledException) when (IsDisposed || _disposeCts.IsCancellationRequested)
    {
      _logger.LogDebug("Synchronization canceled because worker is shutting down");
    }
    catch (Exception ex)
    {
      _logger.LogError(ex, "Unexpected error during synchronization for {RepoName}", _repoName);
    }
    finally
    {
      if (acquired)
      {
        try
        {
          _gitSemaphore.Release();
        }
        catch (ObjectDisposedException)
        {
          // Worker was disposed concurrently
        }
      }
    }
  }

  private async Task<(bool hasUpstream, int aheadCount, int behindCount)> GetAheadBehindAsync()
  {
    (CommandResult commandResult, string stdOut, string stdErr) upstreamResult =
      await ExecuteGitAsync(["rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}"], false)
        .ConfigureAwait(false);

    if (upstreamResult.commandResult.ExitCode != 0)
    {
      return (false, 0, 0);
    }

    (CommandResult commandResult, string stdOut, string stdErr) divergenceResult =
      await ExecuteGitAsync(["rev-list", "--left-right", "--count", "HEAD...@{u}"], false)
        .ConfigureAwait(false);

    if (divergenceResult.commandResult.ExitCode != 0)
    {
      return (false, 0, 0);
    }

    if (!TryParseAheadBehind(divergenceResult.stdOut, out int aheadCount, out int behindCount))
    {
      _logger.LogWarning("Could not parse rev-list output: '{Output}'", divergenceResult.stdOut.Trim());
      return (false, 0, 0);
    }

    return (true, aheadCount, behindCount);
  }

  internal static bool TryParseAheadBehind(string output, out int aheadCount, out int behindCount)
  {
    aheadCount = 0;
    behindCount = 0;

    if (string.IsNullOrWhiteSpace(output))
    {
      return false;
    }

    string[] parts = output.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length < 2)
    {
      return false;
    }

    return int.TryParse(parts[0], out aheadCount) && int.TryParse(parts[1], out behindCount);
  }

  internal static List<(string status, string filePath)> ParseStatusOutput(string statusOutput)
  {
    if (string.IsNullOrWhiteSpace(statusOutput))
    {
      return new List<(string status, string filePath)>();
    }

    string[] lines = statusOutput.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
    List<(string status, string filePath)> changedFiles = new();

    foreach (string line in lines)
    {
      if (line.Length < 4)
      {
        continue;
      }

      string status = line[..2];
      if (status == "!!")
      {
        continue; // Skip ignored files
      }

      string filePath = line[3..];
      changedFiles.Add((status, filePath));
    }

    return changedFiles;
  }

  internal static string BuildCommitMessage(List<(string status, string filePath)> changedFiles)
  {
    if (changedFiles.Count == 0)
    {
      return "Auto commit";
    }

    StringBuilder sb = new();
    bool first = true;
    foreach ((string status, string filePath) in changedFiles)
    {
      if (first)
      {
        first = false;
      }
      else
      {
        sb.Append(", ");
      }

      sb.Append($"{status.ToUpperInvariant().Trim()} {filePath.Trim()}");
    }

    return sb.ToString();
  }

  private void Enqueue(string? filePath, EventType eventType)
  {
    lock (_queueLock)
    {
      if (IsDisposed)
      {
        return;
      }

      (string? filePath, EventType eventType) item = (filePath, eventType);
      if (!_queue.Contains(item))
      {
        _queue.Add(item);
      }
    }
  }

  private void WatcherOnError(object sender, ErrorEventArgs e)
  {
    if (IsDisposed)
    {
      return;
    }

    _logger.LogWarning(e.GetException(), "File watcher error; scheduling forced check");
    Enqueue(null, EventType.ForcedCheck);
    StartOrRestartAfterFileSystemWatcherTimer();
  }

  private void WatcherOnRenamed(object sender, RenamedEventArgs e)
  {
    if (IsDisposed || IsGitFile(e.FullPath))
    {
      return;
    }

    _logger.LogDebug("File rename detected: {FullPath}", e.FullPath);
    Enqueue(e.FullPath, EventType.Renamed);
    StartOrRestartAfterFileSystemWatcherTimer();
  }

  private void WatcherOnDeleted(object sender, FileSystemEventArgs e)
  {
    if (IsDisposed || IsGitFile(e.FullPath))
    {
      return;
    }

    _logger.LogDebug("File delete detected: {FullPath}", e.FullPath);
    Enqueue(e.FullPath, EventType.Deleted);
    StartOrRestartAfterFileSystemWatcherTimer();
  }

  private void WatcherOnCreated(object sender, FileSystemEventArgs e)
  {
    if (IsDisposed || IsGitFile(e.FullPath))
    {
      return;
    }

    _logger.LogDebug("File create detected: {FullPath}", e.FullPath);
    Enqueue(e.FullPath, EventType.Created);
    StartOrRestartAfterFileSystemWatcherTimer();
  }

  private void WatcherOnChanged(object sender, FileSystemEventArgs e)
  {
    if (IsDisposed || IsGitFile(e.FullPath))
    {
      return;
    }

    _logger.LogDebug("File change detected: {FullPath}", e.FullPath);
    Enqueue(e.FullPath, EventType.Changed);
    StartOrRestartAfterFileSystemWatcherTimer();
  }

  private bool IsGitFile(string path)
  {
    return FileUtils.IsDescendantOfDirectory(_repoGitDir.FullName, path);
  }

  public void Dispose()
  {
    Dispose(true);
    GC.SuppressFinalize(this);
  }

  protected virtual void Dispose(bool disposing)
  {
    if (!disposing || Interlocked.Exchange(ref _disposed, 1) != 0)
    {
      return;
    }

    _watcher.EnableRaisingEvents = false;
    _watcher.Dispose();

    lock (_queueLock)
    {
      _afterFileSystemWatcherTimer.Stop();
      _afterFileSystemWatcherTimer.Dispose();
      _queue.Clear();
    }

    _periodicTimer.Stop();
    _periodicTimer.Dispose();

    try
    {
      _disposeCts.Cancel();
    }
    catch (ObjectDisposedException)
    {
      // Already disposed
    }

    _disposeCts.Dispose();
  }
}

