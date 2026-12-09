using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using GitAutoSync.GUI.Services;
using GitAutoSync.GUI.ViewModels;
using GitAutoSync.GUI.Views;
using Serilog;

namespace GitAutoSync.GUI;

public partial class App : Application
{
  private TrayIconManager? _trayIconManager;
  private DaemonLifecycle? _daemonLifecycle;
  private DaemonClient? _daemonClient;

  public override void Initialize()
  {
    AvaloniaXamlLoader.Load(this);
    Name = "Git Auto Sync";
  }

  public override void OnFrameworkInitializationCompleted()
  {
    if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
    {
      // Parse command line arguments
      string? configFilePath = null;
      bool autoStart = false;
      bool startMinimized = false;

      string[] args = Program.CommandLineArgs;
      for (int i = 0; i < args.Length; i++)
      {
        switch (args[i])
        {
          case "--config-file" when i + 1 < args.Length:
            configFilePath = args[i + 1];
            i++; // Skip next argument as it's the value
            break;
          case "--auto-start":
            autoStart = true;
            break;
          case "--minimized":
            startMinimized = true;
            break;
        }
      }

      desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

      // Initialize daemon services
      _daemonClient = new DaemonClient();
      DaemonWebSocketClient webSocketClient = new();

      // Ensure daemon is running BEFORE creating the ViewModel
      _daemonLifecycle = new DaemonLifecycle(_daemonClient);

      AppDomain.CurrentDomain.ProcessExit += (_, _) =>
      {
        _trayIconManager?.Dispose();
        _daemonLifecycle?.Dispose();
      };

      MainWindowViewModel viewModel = new(_daemonClient, webSocketClient, configFilePath, autoStart);

      MainWindow mainWindow = new(startMinimized)
      {
        DataContext = viewModel,
      };
      desktop.MainWindow = mainWindow;

      // Initialize tray icon
      _trayIconManager = new TrayIconManager();
      _trayIconManager.Initialize(desktop.MainWindow, _daemonClient);

      // Clean up on application exit
      desktop.ShutdownRequested += (_, _) =>
      {
        if (desktop.MainWindow is MainWindow mw)
        {
          mw.ForceClose();
        }
      };

      desktop.Exit += (_, _) =>
      {
        _trayIconManager?.Dispose();
        viewModel.Dispose();
        _daemonLifecycle?.Dispose();
        _daemonClient?.Dispose();
      };

      // Start daemon and connect ViewModel AFTER window is shown
      _ = InitializeDaemonAsync(viewModel);
    }

    base.OnFrameworkInitializationCompleted();
  }

  private async Task InitializeDaemonAsync(MainWindowViewModel viewModel)
  {
    try
    {
      bool daemonReady = await _daemonLifecycle!.EnsureDaemonRunningAsync();
      viewModel.OnDaemonReady(daemonReady);
    }
    catch (Exception ex)
    {
      Log.Error(ex, "Unexpected error while initializing daemon");
      viewModel.OnDaemonReady(false);
    }
  }

  private async void AboutMenuItem_OnClick(object? sender, EventArgs e)
  {
    try
    {
      if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
          desktop.MainWindow != null)
      {
        AboutWindow aboutWindow = new();
        await aboutWindow.ShowDialog(desktop.MainWindow);
      }
    }
    catch (Exception ex)
    {
      Log.Warning(ex, "Failed to open About window");
    }
  }

  private void QuitMenuItem_OnClick(object? sender, EventArgs e)
  {
    if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
    {
      if (desktop.MainWindow is MainWindow mw)
      {
        mw.ForceClose();
      }

      desktop.Shutdown();
    }
  }
}

