using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using GitAutoSync.Daemon.Services;
using GitAutoSync.GUI;
using GitAutoSync.GUI.Models;
using GitAutoSync.GUI.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace GitAutoSync.Tests;

public class IsolatedDaemonFactory : WebApplicationFactory<GitAutoSync.Daemon.Program>
{
    public string TempRoot { get; } = Path.Combine(Path.GetTempPath(), "git-auto-sync-tests-" + Guid.NewGuid().ToString("N"));
    public string ConfigPath => Path.Combine(TempRoot, "config.toml");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        Directory.CreateDirectory(TempRoot);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<RepositoryManagerOptions>();
            services.AddSingleton(new RepositoryManagerOptions
            {
                ConfigPath = ConfigPath,
                AutoLoadOnStart = false,
                AutoSaveOnChange = true,
            });
        });
    }

    public string CreateTempGitRepo(string folderName)
    {
        string repoPath = Path.Combine(TempRoot, folderName);
        Directory.CreateDirectory(repoPath);

        ProcessStartInfo psi = new("git")
        {
            WorkingDirectory = repoPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("init");

        using Process process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start git init");
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"git init failed with exit code {process.ExitCode}");
        }

        return repoPath;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && Directory.Exists(TempRoot))
        {
            try
            {
                Directory.Delete(TempRoot, recursive: true);
            }
            catch
            {
                // Best effort cleanup
            }
        }
    }
}

public class DaemonIntegrationTests : IClassFixture<IsolatedDaemonFactory>
{
    private readonly IsolatedDaemonFactory _factory;
    private readonly HttpClient _client;

    public DaemonIntegrationTests(IsolatedDaemonFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task HealthCheck_ReturnsOk()
    {
        HttpResponseMessage response = await _client.GetAsync("/health");
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task AddStopStartRemove_RepositoryLifecycle_WorksEndToEnd()
    {
        string repoPath = _factory.CreateTempGitRepo("lifecycle-" + Guid.NewGuid().ToString("N")[..6]);
        string repoName = "lifecycle-repo";

        // Add
        AddRepositoryRequest request = new(repoName, repoPath);
        HttpResponseMessage addResponse = await _client.PostAsJsonAsync(
            "/api/repositories",
            request,
            AppJsonContext.Default.AddRepositoryRequest);

        Assert.Equal(HttpStatusCode.Created, addResponse.StatusCode);
        string body = await addResponse.Content.ReadAsStringAsync();
        RepositoryDto? dto = JsonSerializer.Deserialize(body, AppJsonContext.Default.RepositoryDto);
        Assert.NotNull(dto);
        Assert.Equal(repoName, dto!.Name);
        Assert.True(dto.IsRunning);
        Assert.Equal("Running", dto.Status);

        // Duplicate add returns 400
        HttpResponseMessage duplicateResponse = await _client.PostAsJsonAsync(
            "/api/repositories",
            request,
            AppJsonContext.Default.AddRepositoryRequest);
        Assert.Equal(HttpStatusCode.BadRequest, duplicateResponse.StatusCode);

        // Stop
        HttpResponseMessage stopResponse = await _client.PostAsync($"/api/repositories/{dto.Id}/stop", null);
        Assert.Equal(HttpStatusCode.NoContent, stopResponse.StatusCode);

        RepositoryDto? stopped = await _client.GetFromJsonAsync(
            $"/api/repositories/{dto.Id}",
            AppJsonContext.Default.RepositoryDto);
        Assert.NotNull(stopped);
        Assert.False(stopped!.IsRunning);
        Assert.Equal("Stopped", stopped.Status);

        // Start
        HttpResponseMessage startResponse = await _client.PostAsync($"/api/repositories/{dto.Id}/start", null);
        Assert.Equal(HttpStatusCode.NoContent, startResponse.StatusCode);

        RepositoryDto? started = await _client.GetFromJsonAsync(
            $"/api/repositories/{dto.Id}",
            AppJsonContext.Default.RepositoryDto);
        Assert.NotNull(started);
        Assert.True(started!.IsRunning);

        // Remove
        HttpResponseMessage deleteResponse = await _client.DeleteAsync($"/api/repositories/{dto.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);

        HttpResponseMessage afterDelete = await _client.GetAsync($"/api/repositories/{dto.Id}");
        Assert.Equal(HttpStatusCode.NotFound, afterDelete.StatusCode);
    }

    [Fact]
    public async Task WebSocket_BroadcastsCamelCaseEvents_DeserializableByGuiContext()
    {
        var wsClient = _factory.Server.CreateWebSocketClient();
        using WebSocket socket = await wsClient.ConnectAsync(new Uri(_factory.Server.BaseAddress, "/ws"), CancellationToken.None);

        string repoPath = _factory.CreateTempGitRepo("ws-" + Guid.NewGuid().ToString("N")[..6]);
        AddRepositoryRequest request = new("ws-repo", repoPath);
        HttpResponseMessage addResponse = await _client.PostAsJsonAsync(
            "/api/repositories",
            request,
            AppJsonContext.Default.AddRepositoryRequest);
        addResponse.EnsureSuccessStatusCode();
        RepositoryDto? added = await addResponse.Content.ReadFromJsonAsync(AppJsonContext.Default.RepositoryDto);
        Assert.NotNull(added);

        try
        {
            List<DaemonEvent> receivedEvents = new();
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
            byte[] buffer = new byte[4096];

            while (!cts.IsCancellationRequested && receivedEvents.Count < 3)
            {
                WebSocketReceiveResult result = await socket.ReceiveAsync(buffer, cts.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                string json = Encoding.UTF8.GetString(buffer, 0, result.Count);
                DaemonEvent? ev = JsonSerializer.Deserialize(json, AppJsonContext.Default.DaemonEvent);
                Assert.NotNull(ev);
                Assert.False(string.IsNullOrEmpty(ev!.Type));
                receivedEvents.Add(ev);
            }

            Assert.Contains(receivedEvents, e => e.Type == "repository_added");
            Assert.Contains(receivedEvents, e => e.Type == "status");
            Assert.Contains(receivedEvents, e => e.Type == "log");
        }
        finally
        {
            await _client.DeleteAsync($"/api/repositories/{added!.Id}");
            if (socket.State == WebSocketState.Open)
            {
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
            }
        }
    }

    [Fact]
    public void GUI_Serializer_ProducesCorrectCamelCaseJson()
    {
        AddRepositoryRequest request = new("test", "/some/path");
        string json = JsonSerializer.Serialize(request, AppJsonContext.Default.AddRepositoryRequest);

        Assert.Contains("\"name\"", json);
        Assert.Contains("\"path\"", json);
        Assert.DoesNotContain("\"Name\"", json);
        Assert.DoesNotContain("\"Path\"", json);
    }
}

