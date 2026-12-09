using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using GitAutoSync.GUI.ViewModels;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using GitAutoSync.GUI.Services;
using ReactiveUI;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Input;
using Timer = System.Timers.Timer;

namespace GitAutoSync.GUI.Views;

public partial class MainWindow : Window
{
  private NativeMenuItem? _startupMenuItem;
  private NativeMenuItem? _themeFollowSystem;
  private NativeMenuItem? _themeDark;
  private NativeMenuItem? _themeLight;
  private MainWindowViewModel? _subscribedViewModel;
  private bool _startMinimizedPending;

  public MainWindow() : this(false)
  {
  }

  public MainWindow(bool startMinimized)
  {
    InitializeComponent();
    _startMinimizedPending = startMinimized;
    ShowInTaskbar = !startMinimized;
    if (startMinimized)
    {
      MacOsActivationPolicy.SetAccessory();
    }
    else
    {
      MacOsActivationPolicy.SetRegular();
    }

    // Set window icon programmatically
    try
    {
      Stream iconAsset = AssetLoader.Open(new Uri("avares://GitAutoSync.GUI/Assets/app-icon.png"));
      Icon = new WindowIcon(new Bitmap(iconAsset));
    }
    catch
    {
      // Fallback if icon loading fails
    }

    // Set up native menu
    SetupNativeMenu();

    // Hook into multiple events to ensure UI initialization happens regardless of window state
    Opened += OnWindowOpened;
    Activated += OnWindowActivated;
    Loaded += OnWindowLoaded;

    // Monitor window state changes to refresh UI when restored from minimized
    PropertyChanged += OnWindowPropertyChanged;

    // Also use a timer as a fallback to ensure initialization happens even if events don't fire
    Timer initTimer = new(1000); // 1 second delay
    initTimer.Elapsed += (sender, e) =>
    {
      initTimer.Stop();
      initTimer.Dispose();
      Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => EnsureUIInitialized());
    };
    initTimer.Start();
  }

  private bool _uiInitialized = false;

  private void OnWindowOpened(object? sender, EventArgs e)
  {
    // Notify the ViewModel that the UI is fully loaded and ready
    EnsureUIInitialized();

    if (_startMinimizedPending)
    {
      _startMinimizedPending = false;
      ShowInTaskbar = false;
      Hide();
      MacOsActivationPolicy.SetAccessory();
    }
  }

  private void OnWindowActivated(object? sender, EventArgs e)
  {
    // Also try to initialize when window is activated (in case Opened didn't fire)
    EnsureUIInitialized();
  }

  private void OnWindowLoaded(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
  {
    // Initialize when window is loaded
    EnsureUIInitialized();
  }

  private void EnsureUIInitialized()
  {
    if (_uiInitialized)
    {
      return;
    }

    if (DataContext is MainWindowViewModel viewModel)
    {
      _uiInitialized = true;
      System.Diagnostics.Debug.WriteLine("UI initialization triggered - notifying ViewModel");
      viewModel.OnUIReady();
    }
    else
    {
      System.Diagnostics.Debug.WriteLine("UI initialization triggered but DataContext is not MainWindowViewModel");
      // If DataContext isn't set yet, wait a bit and try again
      Timer retryTimer = new(500) { AutoReset = false };
      retryTimer.Elapsed += (_, _) =>
      {
        retryTimer.Dispose();
        Avalonia.Threading.Dispatcher.UIThread.Post(EnsureUIInitialized);
      };
      retryTimer.Start();
    }
  }

  private void SetupNativeMenu()
  {
    try
    {
      // Only set up native menu on platforms that support it properly
      if (IsNativeMenuSupported())
      {
        CreateNativeMenu();
      }
      else
      {
        // Fallback for platforms where native menu might not work well
        CreateFallbackMenu();
      }
    }
    catch (Exception ex)
    {
      // If native menu setup fails, we'll just continue without it
      System.Diagnostics.Debug.WriteLine($"Failed to setup native menu: {ex.Message}");
    }
  }

  private bool IsNativeMenuSupported()
  {
    // Native menus work best on macOS, reasonably on Windows, and vary on Linux
    return RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ||
           RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
  }

  private void CreateNativeMenu()
  {
    List<NativeMenuItem> menuItems = new();

    // Create File menu
    NativeMenuItem fileMenu = new("File")
    {
      Menu = new NativeMenu
      {
        CreateMenuItem("Open Configuration...", "Ctrl+O", vm => vm.BrowseConfigCommand),
        CreateMenuItem("Save Configuration", "Ctrl+S", vm => vm.SaveConfigCommand),
      },
    };

    // Add Exit menu item only for non-macOS platforms
    if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
    {
      fileMenu.Menu.Add(new NativeMenuItemSeparator());
      fileMenu.Menu.Add(CreateExitMenuItem());
    }

    menuItems.Add(fileMenu);

    // Create Preferences/Options menu with startup toggle
    _startupMenuItem = new NativeMenuItem("Start at Login")
    {
      Command = ReactiveCommand.Create(() =>
      {
        if (DataContext is MainWindowViewModel vm)
        {
          vm.ToggleStartupCommand.Execute(null);
        }
      }),
      ToggleType = MenuItemToggleType.CheckBox,
    };

    // Theme submenu with radio-style toggles
    _themeFollowSystem = new NativeMenuItem("Follow system")
    {
      ToggleType = MenuItemToggleType.Radio,
      IsChecked = true,
      Command = ReactiveCommand.Create(() => SetTheme("Follow system")),
    };
    _themeDark = new NativeMenuItem("Dark")
    {
      ToggleType = MenuItemToggleType.Radio,
      Command = ReactiveCommand.Create(() => SetTheme("Dark")),
    };
    _themeLight = new NativeMenuItem("Light")
    {
      ToggleType = MenuItemToggleType.Radio,
      Command = ReactiveCommand.Create(() => SetTheme("Light")),
    };

    NativeMenuItem themeMenu = new("Theme")
    {
      Menu = new NativeMenu {_themeFollowSystem, _themeDark, _themeLight},
    };

    // Use "Preferences" on macOS, "Options" on other platforms
    string prefsMenuName = RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "Preferences" : "Options";
    NativeMenuItem prefsMenu = new(prefsMenuName)
    {
      Menu = new NativeMenu {_startupMenuItem, new NativeMenuItemSeparator(), themeMenu},
    };
    menuItems.Add(prefsMenu);

    // Create Help menu (About will be handled automatically by macOS)
    if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
    {
      NativeMenuItem aboutItem = new("About Git Auto Sync")
      {
        Command = ReactiveCommand.CreateFromTask(async () =>
        {
          AboutWindow aboutWindow = new();
          await aboutWindow.ShowDialog(this);
        }),
      };
      NativeMenuItem helpMenu = new("Help")
      {
        Menu = new NativeMenu { aboutItem },
      };
      menuItems.Add(helpMenu);
    }

    // Create menu bar
    NativeMenu menuBar = new();
    foreach (NativeMenuItem item in menuItems)
    {
      menuBar.Add(item);
    }

    // Set the native menu
    NativeMenu.SetMenu(this, menuBar);

    // Set up data context binding
    SetupDataContextBinding();
  }

  private void CreateFallbackMenu()
  {
    // For platforms where native menu doesn't work well,
    // we could add a menu bar to the window content or use other UI patterns
    // For now, we'll just skip the menu on these platforms
    System.Diagnostics.Debug.WriteLine("Native menu not supported on this platform, running without menu");
  }

  private NativeMenuItem CreateMenuItem(
    string header,
    string? gesture,
    Func<MainWindowViewModel, System.Windows.Input.ICommand> commandSelector)
  {
    NativeMenuItem menuItem = new(header)
    {
      Command = ReactiveCommand.Create(() =>
      {
        if (DataContext is MainWindowViewModel vm)
        {
          ICommand? command = commandSelector(vm);
          if (command?.CanExecute(null) == true)
          {
            command.Execute(null);
          }
        }
      }),
    };

    if (!string.IsNullOrEmpty(gesture))
    {
      try
      {
        menuItem.Gesture = KeyGesture.Parse(gesture);
      }
      catch
      {
        // Ignore gesture parsing errors
      }
    }

    return menuItem;
  }

  private NativeMenuItem CreateExitMenuItem()
  {
    NativeMenuItem exitItem = new("Exit")
    {
      Command = ReactiveCommand.Create(() =>
      {
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
          desktop.Shutdown();
        }
      }),
    };

    // Set platform-appropriate exit gesture
    try
    {
      if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
      {
        exitItem.Gesture = KeyGesture.Parse("Cmd+Q");
      }
      else
      {
        exitItem.Gesture = KeyGesture.Parse("Alt+F4");
      }
    }
    catch
    {
      // Ignore gesture parsing errors
    }

    return exitItem;
  }

  private void SetTheme(string themeMode)
  {
    if (DataContext is MainWindowViewModel vm)
    {
      vm.SelectedThemeMode = themeMode;
    }

    UpdateThemeMenuState(themeMode);
  }

  private void UpdateThemeMenuState(string themeMode)
  {
    if (_themeFollowSystem != null)
    {
      _themeFollowSystem.IsChecked = themeMode == "Follow system";
    }

    if (_themeDark != null)
    {
      _themeDark.IsChecked = themeMode == "Dark";
    }

    if (_themeLight != null)
    {
      _themeLight.IsChecked = themeMode == "Light";
    }
  }

  private void SetupDataContextBinding()
  {
    // Update menu items when DataContext changes
    DataContextChanged += OnDataContextChanged;

    // Set initial state if DataContext is already set
    OnDataContextChanged(this, EventArgs.Empty);
  }

  private void OnDataContextChanged(object? sender, EventArgs e)
  {
    if (_subscribedViewModel != null)
    {
      _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
      _subscribedViewModel = null;
    }

    if (DataContext is MainWindowViewModel vm)
    {
      _subscribedViewModel = vm;
      // Subscribe to property changes
      vm.PropertyChanged += OnViewModelPropertyChanged;

      // Set initial startup menu state
      UpdateStartupMenuState(vm.IsStartupEnabled);

      // Set initial theme menu state
      UpdateThemeMenuState(vm.SelectedThemeMode);
    }
  }

  private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
  {
    if (sender is MainWindowViewModel vm)
    {
      if (e.PropertyName == nameof(MainWindowViewModel.IsStartupEnabled))
      {
        UpdateStartupMenuState(vm.IsStartupEnabled);
      }
      else if (e.PropertyName == nameof(MainWindowViewModel.SelectedThemeMode))
      {
        UpdateThemeMenuState(vm.SelectedThemeMode);
      }
    }
  }

  private void UpdateStartupMenuState(bool isEnabled)
  {
    if (_startupMenuItem != null)
    {
      _startupMenuItem.IsChecked = isEnabled;
    }
  }

  private void OnWindowPropertyChanged(object? sender, Avalonia.AvaloniaPropertyChangedEventArgs e)
  {
    // When window state changes, especially when restored from minimized, refresh the UI
    if (e.Property.Name == nameof(WindowState))
    {
      if (WindowState != WindowState.Minimized)
      {
        // Window was restored from minimized, ensure UI is properly initialized
        EnsureUIInitialized();

        // Force a refresh of the DataContext bindings
        if (DataContext is MainWindowViewModel viewModel)
        {
          // Trigger property change notifications to refresh bindings
          Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
          {
            viewModel.RaisePropertyChanged(nameof(MainWindowViewModel.Repositories));
            viewModel.RaisePropertyChanged(nameof(MainWindowViewModel.TotalRepositories));
            viewModel.RaisePropertyChanged(nameof(MainWindowViewModel.ActiveRepositories));
            viewModel.RaisePropertyChanged(nameof(MainWindowViewModel.StatusMessage));
            viewModel.RaisePropertyChanged(nameof(MainWindowViewModel.CanStartAll));
            viewModel.RaisePropertyChanged(nameof(MainWindowViewModel.CanStopAll));
          });
        }
      }
    }
  }

  private bool _isQuitting;

  public void ForceClose()
  {
    _isQuitting = true;
    Close();
  }

  protected override void OnClosing(WindowClosingEventArgs e)
  {
    if (!_isQuitting)
    {
      // Hide window instead of closing (minimize to tray)
      e.Cancel = true;
      ShowInTaskbar = false;
      Hide();
      MacOsActivationPolicy.SetAccessory();
    }

    base.OnClosing(e);
  }

  private async void AboutButton_OnClick(object? sender, RoutedEventArgs e)
  {
    AboutWindow aboutWindow = new();
    await aboutWindow.ShowDialog(this);
  }

  private async void SettingsButton_OnClick(object? sender, RoutedEventArgs e)
  {
    if (DataContext is not MainWindowViewModel viewModel)
    {
      return;
    }

    SettingsWindow settingsWindow = new(viewModel.OpenWithApps);
    List<Models.OpenWithApp>? result =
      await settingsWindow.ShowDialog<List<Models.OpenWithApp>?>(this);

    if (result != null)
    {
      viewModel.UpdateOpenWithApps(result);
    }
  }
}