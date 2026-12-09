using System.Collections.Concurrent;
using GitAutoSync.Daemon.Models;
using Serilog;

namespace GitAutoSync.Daemon.Services;

public class EventBus
{
  private readonly ConcurrentDictionary<Guid, Func<DaemonEvent, Task>> _subscribers = new();

  public IDisposable Subscribe(Func<DaemonEvent, Task> handler)
  {
    ArgumentNullException.ThrowIfNull(handler);
    Guid id = Guid.NewGuid();
    _subscribers[id] = handler;
    return new Subscription(this, id);
  }

  public async Task PublishAsync(DaemonEvent ev)
  {
    List<Task> tasks = new();
    foreach (KeyValuePair<Guid, Func<DaemonEvent, Task>> entry in _subscribers)
    {
      tasks.Add(InvokeSubscriberSafelyAsync(entry.Value, ev));
    }

    await Task.WhenAll(tasks).ConfigureAwait(false);
  }

  public void PublishLog(string repository, string level, string message)
  {
    DaemonEvent ev = new(
      "log",
      DateTime.UtcNow,
      new LogEventData(repository, level, message));

    _ = PublishAsync(ev);
  }

  public void PublishStatusChange(string repositoryId, bool isRunning, string status)
  {
    DaemonEvent ev = new(
      "status",
      DateTime.UtcNow,
      new StatusEventData(repositoryId, isRunning, status));

    _ = PublishAsync(ev);
  }

  public void PublishRepositoryAdded(RepositoryInfo info)
  {
    DaemonEvent ev = new(
      "repository_added",
      DateTime.UtcNow,
      new RepositoryAddedEventData(info.Id, info.Name, info.Path, info.IsRunning, info.Status));

    _ = PublishAsync(ev);
  }

  public void PublishRepositoryRemoved(string repositoryId)
  {
    DaemonEvent ev = new(
      "repository_removed",
      DateTime.UtcNow,
      new RepositoryRemovedEventData(repositoryId));

    _ = PublishAsync(ev);
  }

  private static async Task InvokeSubscriberSafelyAsync(Func<DaemonEvent, Task> handler, DaemonEvent ev)
  {
    try
    {
      await handler(ev).ConfigureAwait(false);
    }
    catch (Exception ex)
    {
      Log.Warning(ex, "EventBus subscriber threw an exception while handling event {EventType}", ev.Type);
    }
  }

  private sealed class Subscription(EventBus bus, Guid id) : IDisposable
  {
    public void Dispose()
    {
      bus._subscribers.TryRemove(id, out _);
    }
  }
}
