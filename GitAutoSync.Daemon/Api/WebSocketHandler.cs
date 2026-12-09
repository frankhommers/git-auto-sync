using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using GitAutoSync.Daemon.Models;
using GitAutoSync.Daemon.Services;

namespace GitAutoSync.Daemon.Api;

public class WebSocketHandler : IDisposable
{
  private static readonly JsonSerializerOptions JsonOptions = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
  };

  private readonly ConcurrentDictionary<Guid, ClientConnection> _sockets = new();
  private readonly IDisposable _subscription;
  private readonly ILogger<WebSocketHandler> _logger;

  public WebSocketHandler(EventBus eventBus, ILogger<WebSocketHandler> logger)
  {
    _logger = logger;
    _subscription = eventBus.Subscribe(BroadcastEventAsync);
  }

  public async Task HandleWebSocketAsync(HttpContext context)
  {
    if (!context.WebSockets.IsWebSocketRequest)
    {
      context.Response.StatusCode = 400;
      return;
    }

    WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
    Guid clientId = Guid.NewGuid();
    ClientConnection connection = new(socket);
    _sockets[clientId] = connection;
    _logger.LogInformation("WebSocket client connected ({ClientId}). Total clients: {Count}", clientId, _sockets.Count);

    try
    {
      byte[] buffer = new byte[1024 * 4];
      CancellationToken cancellationToken = context.RequestAborted;
      while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
      {
        WebSocketReceiveResult result = await socket.ReceiveAsync(
          new ArraySegment<byte>(buffer),
          cancellationToken);

        if (result.MessageType == WebSocketMessageType.Close)
        {
          await connection.CloseSafelyAsync(WebSocketCloseStatus.NormalClosure, "Closing");
          break;
        }
      }
    }
    catch (OperationCanceledException)
    {
      // Client or host shutting down
    }
    catch (WebSocketException ex)
    {
      _logger.LogDebug(ex, "WebSocket client {ClientId} disconnected abruptly", clientId);
    }
    catch (Exception ex)
    {
      _logger.LogError(ex, "WebSocket error for client {ClientId}", clientId);
    }
    finally
    {
      if (_sockets.TryRemove(clientId, out ClientConnection? removed))
      {
        await removed.CloseSafelyAsync(WebSocketCloseStatus.NormalClosure, "Disconnected");
        removed.Dispose();
      }

      _logger.LogInformation(
        "WebSocket client disconnected ({ClientId}). Total clients: {Count}",
        clientId,
        _sockets.Count);
    }
  }

  private async Task BroadcastEventAsync(DaemonEvent ev)
  {
    if (_sockets.IsEmpty)
    {
      return;
    }

    string json = JsonSerializer.Serialize(ev, JsonOptions);
    byte[] bytes = Encoding.UTF8.GetBytes(json);
    ArraySegment<byte> buffer = new(bytes);

    foreach (KeyValuePair<Guid, ClientConnection> entry in _sockets)
    {
      bool sent = await entry.Value.SendAsync(buffer).ConfigureAwait(false);
      if (!sent && _sockets.TryRemove(entry.Key, out ClientConnection? dead))
      {
        dead.Dispose();
      }
    }
  }

  public void Dispose()
  {
    _subscription.Dispose();
    foreach (KeyValuePair<Guid, ClientConnection> entry in _sockets)
    {
      if (_sockets.TryRemove(entry.Key, out ClientConnection? conn))
      {
        conn.Dispose();
      }
    }
  }

  private sealed class ClientConnection(WebSocket socket) : IDisposable
  {
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private int _disposed;

    public async Task<bool> SendAsync(ArraySegment<byte> buffer)
    {
      if (Volatile.Read(ref _disposed) != 0 || socket.State != WebSocketState.Open)
      {
        return false;
      }

      bool acquired = false;
      try
      {
        await _sendLock.WaitAsync().ConfigureAwait(false);
        acquired = true;

        if (Volatile.Read(ref _disposed) != 0 || socket.State != WebSocketState.Open)
        {
          return false;
        }

        await socket.SendAsync(buffer, WebSocketMessageType.Text, true, CancellationToken.None)
          .ConfigureAwait(false);
        return true;
      }
      catch
      {
        return false;
      }
      finally
      {
        if (acquired)
        {
          try
          {
            _sendLock.Release();
          }
          catch (ObjectDisposedException)
          {
            // Disposed concurrently
          }
        }
      }
    }

    public async Task CloseSafelyAsync(WebSocketCloseStatus status, string description)
    {
      if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
      {
        return;
      }

      try
      {
        await socket.CloseAsync(status, description, CancellationToken.None).ConfigureAwait(false);
      }
      catch
      {
        // Best effort close
      }
    }

    public void Dispose()
    {
      if (Interlocked.Exchange(ref _disposed, 1) != 0)
      {
        return;
      }

      try
      {
        socket.Dispose();
      }
      catch
      {
        // Ignore dispose errors
      }
    }
  }
}
