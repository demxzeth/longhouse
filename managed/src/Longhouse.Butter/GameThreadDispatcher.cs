using Longhouse.Interop;

namespace Longhouse.Butter;

public interface IGameThreadDispatcher
{
    void Enqueue(Action action);
    Task InvokeAsync(Action action);
    Task<T> InvokeAsync<T>(Func<T> func);
}

public sealed class GameThreadDispatcher : IGameThreadDispatcher
{
    private readonly Action<Action>? _customRunner;
    private readonly bool _allowInlineFallback;

    public GameThreadDispatcher(Action<Action>? customRunner = null, bool allowInlineFallback = false)
    {
        _customRunner = customRunner;
        _allowInlineFallback = allowInlineFallback;
    }

    public void Enqueue(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (_customRunner != null)
        {
            _customRunner(action);
            return;
        }

        if (NativeHostBridge.IsInitialized)
        {
            var status = NativeHostBridge.EnqueueGameThreadTask(action);
            if (status == LhStatus.Ok)
            {
                return;
            }
        }

        if (!_allowInlineFallback)
        {
            throw new InvalidOperationException(
                "Cannot dispatch to GameThread because NativeHostBridge is not initialized.");
        }

        action();
    }

    public Task InvokeAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Enqueue(() =>
        {
            try
            {
                action();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        return tcs.Task;
    }

    public Task<T> InvokeAsync<T>(Func<T> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        Enqueue(() =>
        {
            try
            {
                tcs.TrySetResult(func());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        return tcs.Task;
    }
}
