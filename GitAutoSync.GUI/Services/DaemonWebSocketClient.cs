using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Serilog;

namespace GitAutoSync.GUI.Services;

public class DaemonWebSocketClient : IDisposable
{
  private ClientWebSocket? _webSocket;
  private CancellationTokenSource? _cancellationTokenSource;
  private int _disposed;
  private const string WebSocketUrl = "ws://127.0.0.1:52847/ws";

  public event EventHandler<DaemonEventArgs>? EventReceived;

  public async Task ConnectAsync()
  {
    await DisconnectInternalAsync();

    _cancellationTokenSource = new CancellationTokenSource();
    _webSocket = new ClientWebSocket();

    await _webSocket.ConnectAsync(new Uri(WebSocketUrl), _cancellationTokenSource.Token);

    CancellationToken token = _cancellationTokenSource.Token;
    _ = Task.Run(() => ReceiveAndReconnectLoopAsync(token), token);
  }

  private async Task ReceiveAndReconnectLoopAsync(CancellationToken cancellationToken)
  {
    int reconnectAttempt = 0;

    while (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
    {
      if (_webSocket is not { State: WebSocketState.Open })
      {
        reconnectAttempt++;
        TimeSpan delay = TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Min(reconnectAttempt, 5))));
        try
        {
          await Task.Delay(delay, cancellationToken);
          _webSocket?.Dispose();
          _webSocket = new ClientWebSocket();
          await _webSocket.ConnectAsync(new Uri(WebSocketUrl), cancellationToken);
          reconnectAttempt = 0;
          Log.Information("Reconnected to daemon WebSocket");
        }
        catch (OperationCanceledException)
        {
          break;
        }
        catch (Exception ex)
        {
          Log.Debug(ex, "WebSocket reconnect attempt {Attempt} failed", reconnectAttempt);
          continue;
        }
      }

      try
      {
        await ReceiveMessagesAsync(_webSocket, cancellationToken);
      }
      catch (OperationCanceledException)
      {
        break;
      }
      catch (Exception ex)
      {
        Log.Warning(ex, "WebSocket connection interrupted; will attempt to reconnect");
      }
    }
  }

  private async Task ReceiveMessagesAsync(ClientWebSocket socket, CancellationToken cancellationToken)
  {
    byte[] buffer = new byte[1024 * 4];

    while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
    {
      using MemoryStream ms = new();
      WebSocketReceiveResult result;

      do
      {
        result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);

        if (result.MessageType == WebSocketMessageType.Close)
        {
          if (socket.State == WebSocketState.CloseReceived)
          {
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None);
          }

          return;
        }

        if (result.Count > 0)
        {
          ms.Write(buffer, 0, result.Count);
        }
      } while (!result.EndOfMessage);

      if (result.MessageType != WebSocketMessageType.Text || ms.Length == 0)
      {
        continue;
      }

      string message = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int) ms.Length);
      try
      {
        DaemonEvent? daemonEvent = JsonSerializer.Deserialize(message, AppJsonContext.Default.DaemonEvent);
        if (daemonEvent != null && !string.IsNullOrEmpty(daemonEvent.Type))
        {
          EventReceived?.Invoke(this, new DaemonEventArgs(daemonEvent));
        }
      }
      catch (JsonException ex)
      {
        Log.Warning(ex, "Failed to deserialize daemon WebSocket event");
      }
    }
  }

  public Task DisconnectAsync()
  {
    return DisconnectInternalAsync();
  }

  private async Task DisconnectInternalAsync()
  {
    CancellationTokenSource? cts = Interlocked.Exchange(ref _cancellationTokenSource, null);
    ClientWebSocket? socket = Interlocked.Exchange(ref _webSocket, null);

    if (cts != null)
    {
      try
      {
        cts.Cancel();
      }
      catch (ObjectDisposedException)
      {
      }

      cts.Dispose();
    }

    if (socket != null)
    {
      try
      {
        if (socket.State == WebSocketState.Open)
        {
          using CancellationTokenSource closeCts = new(TimeSpan.FromSeconds(2));
          await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", closeCts.Token);
        }
      }
      catch
      {
        // Best-effort close
      }
      finally
      {
        socket.Dispose();
      }
    }
  }

  public void Dispose()
  {
    if (Interlocked.Exchange(ref _disposed, 1) != 0)
    {
      return;
    }

    CancellationTokenSource? cts = Interlocked.Exchange(ref _cancellationTokenSource, null);
    ClientWebSocket? socket = Interlocked.Exchange(ref _webSocket, null);

    if (cts != null)
    {
      try
      {
        cts.Cancel();
      }
      catch (ObjectDisposedException)
      {
      }

      cts.Dispose();
    }

    socket?.Dispose();
  }
}

public record DaemonEvent(string Type, DateTime Timestamp, JsonElement Data);

public class DaemonEventArgs : EventArgs
{
  public DaemonEvent Event { get; }

  public DaemonEventArgs(DaemonEvent ev)
  {
    Event = ev;
  }
}
