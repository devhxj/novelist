using System.Collections.Concurrent;
using AwAUI;
using AwAUI.Threading;
using Novelist.Core.Bridge;

namespace Novelist.App.Desktop;

/// <summary>
/// 进程内事件总线：实现 <see cref="IBridgeEventSink"/>，替代 Photino WebMessage 推送，
/// 直接在进程内将强类型事件分派给 AwAUI 订阅者，并在绑定 UI Dispatcher 后自动切回 UI 线程。
/// </summary>
public sealed class InProcessAppEventBus : IBridgeEventSink
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<long, Action<object?>>> _subscribers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, Action<string, object?>> _wildcardSubscribers = new();
    private long _nextId;
    private volatile IDispatcher? _dispatcher;

    public void AttachDispatcher(IDispatcher? dispatcher)
    {
        _dispatcher = dispatcher;
    }

    public IDisposable Subscribe(string eventName, Action<object?> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        ArgumentNullException.ThrowIfNull(handler);

        var id = Interlocked.Increment(ref _nextId);
        var bucket = _subscribers.GetOrAdd(eventName, static _ => new ConcurrentDictionary<long, Action<object?>>());
        bucket[id] = handler;

        return new Subscription(() =>
        {
            if (_subscribers.TryGetValue(eventName, out var existing))
            {
                existing.TryRemove(id, out _);
            }
        });
    }

    public IDisposable Subscribe<TPayload>(string eventName, Action<TPayload> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Subscribe(eventName, payload =>
        {
            if (payload is TPayload typed)
            {
                handler(typed);
            }
        });
    }

    public IDisposable SubscribeAll(Action<string, object?> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var id = Interlocked.Increment(ref _nextId);
        _wildcardSubscribers[id] = handler;
        return new Subscription(() => _wildcardSubscribers.TryRemove(id, out _));
    }

    public ValueTask EmitAsync(string name, object? payload, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(name))
        {
            return ValueTask.CompletedTask;
        }

        Action<object?>[]? exactHandlers = null;
        if (_subscribers.TryGetValue(name, out var bucket) && !bucket.IsEmpty)
        {
            exactHandlers = bucket.Values.ToArray();
        }

        Action<string, object?>[]? wildHandlers = _wildcardSubscribers.IsEmpty
            ? null
            : _wildcardSubscribers.Values.ToArray();

        if (exactHandlers is null && wildHandlers is null)
        {
            return ValueTask.CompletedTask;
        }

        var dispatcher = _dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.Post(() => DispatchLocal(name, payload, exactHandlers, wildHandlers));
        }
        else
        {
            DispatchLocal(name, payload, exactHandlers, wildHandlers);
        }

        return ValueTask.CompletedTask;
    }

    private static void DispatchLocal(
        string name,
        object? payload,
        Action<object?>[]? exactHandlers,
        Action<string, object?>[]? wildHandlers)
    {
        if (exactHandlers is not null)
        {
            foreach (var handler in exactHandlers)
            {
                try
                {
                    handler(payload);
                }
                catch (Exception ex)
                {
                    DesktopLaunchLog.Write($"Event subscriber failed for '{name}'.", ex);
                }
            }
        }

        if (wildHandlers is not null)
        {
            foreach (var handler in wildHandlers)
            {
                try
                {
                    handler(name, payload);
                }
                catch (Exception ex)
                {
                    DesktopLaunchLog.Write($"Wildcard event subscriber failed for '{name}'.", ex);
                }
            }
        }
    }

    private sealed class Subscription(Action unsubscribe) : IDisposable
    {
        private Action? _unsubscribe = unsubscribe;

        public void Dispose()
        {
            Interlocked.Exchange(ref _unsubscribe, null)?.Invoke();
        }
    }
}
