using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.RegularExpressions;
using Cocona;
using Cocona.Builder;
using GitAutoSync.Core;
using GitAutoSync.Core.Config;
using Notifs;
using Tomlet;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using WindowsShortcutFactory;

namespace GitAutoSync.Console;

internal class Program
{
  private static async Task<int> Main(string[] args)
  {
    Log.Logger = new LoggerConfiguration()
      .Enrich.FromLogContext()
      .WriteTo.Console(
        outputTemplate:
        "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff} {Level:u3} {RepositoryName}] {Message:lj}{NewLine}{Exception}")
      .MinimumLevel.Debug()
      .CreateLogger();

    await ShellEnvironmentService.ResolveAsync();

    CoconaAppBuilder builder = CoconaApp.CreateBuilder(args, ConfigureCocona);
    builder.Host.UseSerilog();
    CoconaApp app = builder.Build();
    try
    {
      await app.RunAsync<Program>();
    }
    catch (OperationCanceledException)
    {
      Log.Logger.Information("GitAutoSync Console stopped");
      return 0;
    }
    catch (Exception ex)
    {
      Log.Logger.Error(ex, "Error while running GitAutoSync");
      return 1;
    }
    finally
    {
      await Log.CloseAndFlushAsync();
    }

    return 0;
  }

  private static void ConfigureCocona(CoconaAppOptions options)
  {
    options.EnableShellCompletionSupport = true;
  }

  public async Task RunAsync(
    [FromService] ILogger<Program> logger,
    [FromService] IServiceProvider sp,
    [Option] string? configFile = null,
    [Option] bool addToLogin = false,
    [Option(Description = "Notification mode: auto-desktop-first, auto-terminal-first, desktop-only, terminal-only, off")]
    string notificationMode = "auto-terminal-first",
    [Option(Description = "Terminal notification preference: auto, osc9-only, bel-only")]
    string terminalNotificationPreference = "auto",
    [FromService] CancellationToken cancellationToken = default)
  {
    logger.LogInformation("Starting GitAutoSync Console");
    logger.LogInformation("Resolving config file location");
    string baseDir = AppContext.BaseDirectory;
    string tomlConfigFile;
    if (string.IsNullOrWhiteSpace(configFile))
    {
      tomlConfigFile = Path.Combine(baseDir, "GitAutoSync.toml");
    }
    else if (Path.IsPathRooted(configFile))
    {
      tomlConfigFile = configFile;
    }
    else
    {
      tomlConfigFile = Path.Combine(baseDir, configFile);
    }

    logger.LogInformation("Config file location is: {ConfigFile}", tomlConfigFile);

    if (addToLogin)
    {
      logger.LogInformation("Adding to login");
      AddToLogin(logger, tomlConfigFile);
      return;
    }

    Config config = TomletMain.To<Config>(await File.ReadAllTextAsync(tomlConfigFile, cancellationToken));

    NotificationOptions notificationOptions = new()
    {
      Mode = ParseNotificationMode(notificationMode),
      TerminalPreference = ParseTerminalPreference(terminalNotificationPreference),
    };

    logger.LogInformation(
      "Notifications configured: mode={NotificationMode}, terminal={TerminalPreference}",
      notificationOptions.Mode,
      notificationOptions.TerminalPreference);

    List<GitAutoSyncDirectoryWorker> watchers = new();
    List<RepoConfig> repos = config.Repos
      .Where(repo => repo.MatchesHost()).ToList();

    try
    {
      logger.LogInformation("Starting {RepoCount} watchers", repos.Count);
      for (int i = 0; i < repos.Count; i++)
      {
        cancellationToken.ThrowIfCancellationRequested();
        RepoConfig repoConfig = repos[i];

        if (string.IsNullOrWhiteSpace(repoConfig.Path) || string.IsNullOrWhiteSpace(repoConfig.Name))
        {
          logger.LogWarning("Repo path or name is empty, skipping");
          continue;
        }

        ILogger<GitAutoSyncDirectoryWorker>? subLogger = sp.GetService<ILogger<GitAutoSyncDirectoryWorker>>();
        if (subLogger == null)
        {
          logger.LogError("Failed to get logger for GitAutoSyncDirectoryWorker");
          continue;
        }

        using (subLogger.BeginScope(new Dictionary<string, object> {{"RepositoryName", repoConfig.Name}}))
        {
          GitAutoSyncDirectoryWorker repoWatcher = new(subLogger, repoConfig.Name, repoConfig.Path, notificationOptions);
          watchers.Add(repoWatcher);
        }

        if (i < repos.Count - 1)
        {
          logger.LogInformation("Waiting 10 seconds before starting next watcher");
          await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
        }
      }

      while (!cancellationToken.IsCancellationRequested)
      {
        logger.LogInformation("GitAutoSync Console running, press Ctrl-C to quit");
        await Task.Delay(TimeSpan.FromHours(1), cancellationToken);
      }
    }
    finally
    {
      foreach (GitAutoSyncDirectoryWorker watcher in watchers)
      {
        watcher.Dispose();
      }
    }
  }

  private static NotificationMode ParseNotificationMode(string input)
  {
    string normalized = input.Trim().ToLowerInvariant().Replace("_", "-");
    return normalized switch
    {
      "auto-desktop-first" => NotificationMode.AutoDesktopFirst,
      "auto-terminal-first" => NotificationMode.AutoTerminalFirst,
      "desktop-only" => NotificationMode.DesktopOnly,
      "terminal-only" => NotificationMode.TerminalOnly,
      "off" => NotificationMode.Off,
      _ => throw new Cocona.CommandExitedException(
        $"Invalid --notification-mode '{input}'. Expected: auto-desktop-first, auto-terminal-first, desktop-only, terminal-only, off.",
        2),
    };
  }

  private static TerminalNotificationPreference ParseTerminalPreference(string input)
  {
    string normalized = input.Trim().ToLowerInvariant().Replace("_", "-");
    return normalized switch
    {
      "auto" => TerminalNotificationPreference.Auto,
      "osc9-only" => TerminalNotificationPreference.Osc9Only,
      "bel-only" => TerminalNotificationPreference.BelOnly,
      _ => throw new Cocona.CommandExitedException(
        $"Invalid --terminal-notification-preference '{input}'. Expected: auto, osc9-only, bel-only.",
        2),
    };
  }

  private static void AddToLogin(ILogger<Program> logger, string configFile)
  {
    if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
    {
      AddToLoginWindows(logger, configFile);
      return;
    }

    if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
    {
      AddToLoginMacOS(logger, configFile);
      return;
    }

    throw new PlatformNotSupportedException("Add to login is only supported on Windows and macOS.");
  }

  private static void AddToLoginWindows(ILogger<Program> logger, string configFile)
  {
    logger.LogInformation("Adding to Windows login");
    string executable = Environment.ProcessPath ?? Assembly.GetExecutingAssembly().Location;
    WindowsShortcut shortcut = new()
    {
      Path = executable,
      ShowCommand = ProcessWindowStyle.Normal,
      Arguments = "--config-file \"" + configFile + "\"",
      Description = "GitAutoSync",
    };
    string shortcutPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "GitAutoSync.lnk");
    shortcut.Save(shortcutPath);
  }

  private static void AddToLoginMacOS(ILogger<Program> logger, string configFile)
  {
    string logFolder = Path.Combine(
      Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
      "Library",
      "Logs",
      "GitAutoSync");

    Directory.CreateDirectory(logFolder);
    string resourceName = "tools.franks.git-auto-sync";
    string plistFileName = $"{resourceName}.plist";
    string plistContent = GetEmbeddedResourceContents(plistFileName);
    string myExecutable = Environment.ProcessPath
                          ?? Regex.Replace(Assembly.GetExecutingAssembly().Location, @"\.dll$", "");
    plistContent = plistContent.Replace("{executablePath}", SecurityElement.Escape(myExecutable));
    plistContent = plistContent.Replace(
      "{stdErrLogFilename}",
      SecurityElement.Escape(Path.Combine(logFolder, "GitAutoSync.Error.log")));
    plistContent = plistContent.Replace(
      "{stdOutLogFilename}",
      SecurityElement.Escape(Path.Combine(logFolder, "GitAutoSync.log")));
    plistContent = plistContent.Replace("{configFile}", SecurityElement.Escape(configFile));
    string launchAgentsDir = Path.Combine(
      Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
      "Library",
      "LaunchAgents");
    Directory.CreateDirectory(launchAgentsDir);
    string plistFullFilename = Path.Combine(launchAgentsDir, plistFileName);
    logger.LogInformation(
      "Plist: Location: {PlistFullFilename}, content: {PlistContent}",
      plistFullFilename,
      plistContent);
    File.WriteAllText(plistFullFilename, plistContent);
  }

  private static string GetEmbeddedResourceContents(string resourceName, Assembly? assembly = null)
  {
    assembly ??= Assembly.GetExecutingAssembly();
    string fullResourceName = assembly.GetManifestResourceNames().Single(r =>
                                                                           r.EndsWith(
                                                                             $".{resourceName}",
                                                                             StringComparison.OrdinalIgnoreCase) ||
                                                                           r.Equals(
                                                                             resourceName,
                                                                             StringComparison.OrdinalIgnoreCase));
    using Stream? stream = assembly.GetManifestResourceStream(fullResourceName);
    if (stream == null)
    {
      throw new InvalidOperationException($"Resource '{resourceName}' not found");
    }

    using StreamReader reader = new(stream);
    return reader.ReadToEnd();
  }
}

