using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using GitAutoSync.GUI.Models;
using Serilog;

namespace GitAutoSync.GUI.Services;

public class DaemonClient : IDisposable
{
  private readonly HttpClient _httpClient;
  private const string BaseUrl = "http://127.0.0.1:52847";
  private const int MaxRetryAttempts = 3;

  public DaemonClient()
  {
    _httpClient = new HttpClient
    {
      BaseAddress = new Uri(BaseUrl),
      Timeout = TimeSpan.FromSeconds(30),
    };
  }

  public async Task<bool> IsHealthyAsync(bool retry = true)
  {
    try
    {
      using HttpResponseMessage response = await SendWithRetryAsync(
        () => new HttpRequestMessage(HttpMethod.Get, "/health"),
        "health check",
        maxAttempts: retry ? MaxRetryAttempts : 1);
      return response.IsSuccessStatusCode;
    }
    catch
    {
      return false;
    }
  }

  public async Task<List<RepositoryDto>> GetRepositoriesAsync()
  {
    using HttpResponseMessage response = await SendWithRetryAsync(
      () => new HttpRequestMessage(HttpMethod.Get, "/api/repositories"),
      "get repositories");
    await EnsureSuccessOrThrowAsync(response);
    return await response.Content.ReadFromJsonAsync(AppJsonContext.Default.ListRepositoryDto) ??
           new List<RepositoryDto>();
  }

  public async Task<RepositoryDto?> AddRepositoryAsync(string name, string path)
  {
    AddRepositoryRequest request = new(name, path);
    string json = JsonSerializer.Serialize(request, AppJsonContext.Default.AddRepositoryRequest);
    Log.Debug("POST /api/repositories Body: {Json}", json);

    using HttpResponseMessage response = await SendWithRetryAsync(
      () => new HttpRequestMessage(HttpMethod.Post, "/api/repositories")
      {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
      },
      "add repository",
      maxAttempts: 1);
    Log.Debug("POST /api/repositories Response: {StatusCode}", (int) response.StatusCode);

    await EnsureSuccessOrThrowAsync(response);
    return await response.Content.ReadFromJsonAsync(AppJsonContext.Default.RepositoryDto);
  }

  public async Task RemoveRepositoryAsync(string id)
  {
    using HttpResponseMessage response = await SendWithRetryAsync(
      () => new HttpRequestMessage(HttpMethod.Delete, $"/api/repositories/{Uri.EscapeDataString(id)}"),
      "remove repository");
    await EnsureSuccessOrThrowAsync(response);
  }

  public async Task StartRepositoryAsync(string id)
  {
    using HttpResponseMessage response = await SendWithRetryAsync(
      () => new HttpRequestMessage(HttpMethod.Post, $"/api/repositories/{Uri.EscapeDataString(id)}/start"),
      "start repository");
    await EnsureSuccessOrThrowAsync(response);
  }

  public async Task StopRepositoryAsync(string id)
  {
    using HttpResponseMessage response = await SendWithRetryAsync(
      () => new HttpRequestMessage(HttpMethod.Post, $"/api/repositories/{Uri.EscapeDataString(id)}/stop"),
      "stop repository");
    await EnsureSuccessOrThrowAsync(response);
  }

  public async Task StartAllAsync()
  {
    using HttpResponseMessage response = await SendWithRetryAsync(
      () => new HttpRequestMessage(HttpMethod.Post, "/api/repositories/start-all"),
      "start all repositories");
    await EnsureSuccessOrThrowAsync(response);
  }

  public async Task StopAllAsync()
  {
    using HttpResponseMessage response = await SendWithRetryAsync(
      () => new HttpRequestMessage(HttpMethod.Post, "/api/repositories/stop-all"),
      "stop all repositories");
    await EnsureSuccessOrThrowAsync(response);
  }

  public async Task LoadConfigAsync(string configPath)
  {
    LoadConfigRequest request = new(configPath);
    string json = JsonSerializer.Serialize(request, AppJsonContext.Default.LoadConfigRequest);
    using HttpResponseMessage response = await SendWithRetryAsync(
      () => new HttpRequestMessage(HttpMethod.Post, "/api/config/load")
      {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
      },
      "load config",
      maxAttempts: 1);
    await EnsureSuccessOrThrowAsync(response);
  }

  public async Task SaveConfigAsync(string configPath)
  {
    SaveConfigRequest request = new(configPath);
    string json = JsonSerializer.Serialize(request, AppJsonContext.Default.SaveConfigRequest);
    using HttpResponseMessage response = await SendWithRetryAsync(
      () => new HttpRequestMessage(HttpMethod.Post, "/api/config/save")
      {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
      },
      "save config");
    await EnsureSuccessOrThrowAsync(response);
  }

  private async Task<HttpResponseMessage> SendWithRetryAsync(
    Func<HttpRequestMessage> requestFactory,
    string operation,
    int maxAttempts = MaxRetryAttempts)
  {
    Exception? lastException = null;

    for (int attempt = 1; attempt <= maxAttempts; attempt++)
    {
      try
      {
        using HttpRequestMessage request = requestFactory();
        HttpResponseMessage response = await _httpClient.SendAsync(request);

        if (!ShouldRetry(response.StatusCode) || attempt == maxAttempts)
        {
          return response;
        }

        TimeSpan delay = GetRetryDelay(attempt);
        Log.Warning(
          "Daemon {Operation} attempt {Attempt}/{MaxAttempts} returned {StatusCode}, retrying in {DelayMs}ms",
          operation,
          attempt,
          maxAttempts,
          (int) response.StatusCode,
          (int) delay.TotalMilliseconds);
        response.Dispose();
        await Task.Delay(delay);
      }
      catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
      {
        lastException = ex;
        if (attempt == maxAttempts)
        {
          break;
        }

        TimeSpan delay = GetRetryDelay(attempt);
        Log.Warning(
          ex,
          "Daemon {Operation} attempt {Attempt}/{MaxAttempts} failed, retrying in {DelayMs}ms",
          operation,
          attempt,
          maxAttempts,
          (int) delay.TotalMilliseconds);
        await Task.Delay(delay);
      }
    }

    throw new HttpRequestException($"Failed to {operation} after {maxAttempts} attempts", lastException);
  }

  private static bool ShouldRetry(HttpStatusCode statusCode)
  {
    return statusCode == HttpStatusCode.RequestTimeout ||
           statusCode == HttpStatusCode.TooManyRequests ||
           (int) statusCode >= 500;
  }

  private static TimeSpan GetRetryDelay(int attempt)
  {
    return TimeSpan.FromMilliseconds(250 * Math.Pow(2, attempt - 1));
  }

  private static async Task EnsureSuccessOrThrowAsync(HttpResponseMessage response)
  {
    if (response.IsSuccessStatusCode)
    {
      return;
    }

    string errorBody = await response.Content.ReadAsStringAsync();
    throw new HttpRequestException($"Daemon returned {(int) response.StatusCode}: {errorBody}");
  }

  public void Dispose()
  {
    _httpClient.Dispose();
  }
}

public record LoadConfigRequest(string Path);

public record SaveConfigRequest(string Path);
