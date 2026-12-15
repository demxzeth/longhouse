namespace Longhouse.Butter;

public interface ICancellableEvent
{
    bool IsCancelled { get; set; }
}

public interface IEventBus
{
    IDisposable Subscribe<TEvent>(Action<TEvent> handler, int priority = 0);
    void Publish<TEvent>(TEvent evt);
}

public sealed class EventBus : IEventBus
{
    private sealed record Subscription(object DelegateObj, int Priority)
    {
        public bool IsDisposed { get; set; }
    }

    private sealed class SubscriptionToken : IDisposable
    {
        private readonly EventBus _bus;
        private readonly Type _eventType;
        private readonly Subscription _sub;
        private int _disposed;

        public SubscriptionToken(EventBus bus, Type eventType, Subscription sub)
        {
            _bus = bus;
            _eventType = eventType;
            _sub = sub;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _bus.Unsubscribe(_eventType, _sub);
            }
        }
    }

    private readonly Dictionary<Type, List<Subscription>> _subscriptions = new();
    private readonly object _gate = new();
    private readonly Action<Exception>? _onSubscriberError;

    public EventBus(Action<Exception>? onSubscriberError = null)
    {
        _onSubscriberError = onSubscriberError;
    }

    public IDisposable Subscribe<TEvent>(Action<TEvent> handler, int priority = 0)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var sub = new Subscription(handler, priority);

        lock (_gate)
        {
            if (!_subscriptions.TryGetValue(typeof(TEvent), out var list))
            {
                list = new List<Subscription>();
                _subscriptions[typeof(TEvent)] = list;
            }

            list.Add(sub);
            list.Sort((a, b) => b.Priority.CompareTo(a.Priority));
        }

        return new SubscriptionToken(this, typeof(TEvent), sub);
    }

    public void Publish<TEvent>(TEvent evt)
    {
        List<Subscription> snapshot;
        lock (_gate)
        {
            if (!_subscriptions.TryGetValue(typeof(TEvent), out var list) || list.Count == 0)
            {
                return;
            }

            snapshot = new List<Subscription>(list);
        }

        var cancellable = evt as ICancellableEvent;
        foreach (var sub in snapshot)
        {
            if (sub.IsDisposed)
            {
                continue;
            }

            if (cancellable is { IsCancelled: true })
            {
                break;
            }

            try
            {
                ((Action<TEvent>)sub.DelegateObj)(evt);
            }
            catch (Exception ex)
            {
                _onSubscriberError?.Invoke(ex);
            }
        }
    }

    private void Unsubscribe(Type eventType, Subscription sub)
    {
        lock (_gate)
        {
            sub.IsDisposed = true;
            if (_subscriptions.TryGetValue(eventType, out var list))
            {
                list.Remove(sub);
            }
        }
    }
}
