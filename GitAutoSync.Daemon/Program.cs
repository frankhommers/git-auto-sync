using GitAutoSync.Daemon.Api;
using GitAutoSync.Daemon.Services;
using Serilog;

string logDirectory = OperatingSystem.IsMacOS()
  ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Logs", "GitAutoSync")
  : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".git-auto-sync", "logs");
Directory.CreateDirectory(logDirectory);

Log.Logger = new LoggerConfiguration()
  .WriteTo.Console()
  .WriteTo.File(Path.Combine(logDirectory, "daemon-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14)
  .CreateLogger();

try
{
  Log.Information("Git Auto Sync Daemon starting...");

  await GitAutoSync.Core.ShellEnvironmentService.ResolveAsync();

  WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

  builder.Host.UseSerilog();

  // Register services
  builder.Services.AddSingleton(new RepositoryManagerOptions());
  builder.Services.AddSingleton<RepositoryManager>();
  builder.Services.AddSingleton<EventBus>();
  builder.Services.AddSingleton<WebSocketHandler>();
  builder.Services.AddSingleton<GitAutoSync.Core.IStartupManager, GitAutoSync.Core.StartupManager>();
  builder.Services.AddSingleton<StartupService>();

  WebApplication app = builder.Build();

  app.UseWebSockets();

  app.Map(
    "/ws",
    async context =>
    {
      WebSocketHandler handler = context.RequestServices.GetRequiredService<WebSocketHandler>();
      await handler.HandleWebSocketAsync(context);
    });

  // Health check endpoint
  string daemonVersion = typeof(GitAutoSync.Daemon.Program).Assembly.GetName().Version?.ToString() ?? "unknown";
  app.MapGet("/health", () => Results.Ok(new {status = "healthy", version = daemonVersion}));

  // Map API endpoints
  app.MapRepositoriesEndpoints();
  app.MapStartupEndpoints();
  app.MapConfigEndpoints();

  app.Run();
}
catch (Exception ex)
{
  Log.Fatal(ex, "Daemon terminated unexpectedly");
}
finally
{
  Log.CloseAndFlush();
}

// Required for WebApplicationFactory in integration tests
namespace GitAutoSync.Daemon
{
  public partial class Program
  {
  }
}

