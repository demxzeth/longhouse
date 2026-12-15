using Longhouse.Interop;

namespace Longhouse.Patching;

/// <summary>
/// Safe wrapper for a native function detour registered via <see cref="NativeHostBridge.CreateNativeHook"/>.
/// </summary>
public sealed class NativeHookHandle : IDisposable
{
    private int _disposed;

    public ulong Handle { get; }
    public nuint TargetAddress { get; }
    public nint Trampoline { get; }
    public bool IsEnabled { get; private set; }

    private NativeHookHandle(ulong handle, nuint targetAddress, nint trampoline)
    {
        Handle = handle;
        TargetAddress = targetAddress;
        Trampoline = trampoline;
    }

    public static LhStatus Create(nuint targetAddress, nint detourFn, out NativeHookHandle? hook)
    {
        hook = null;
        var status = NativeHostBridge.CreateNativeHook(targetAddress, detourFn, out var trampoline, out var handle);
        if (status != LhStatus.Ok)
        {
            return status;
        }

        hook = new NativeHookHandle(handle, targetAddress, trampoline);
        return LhStatus.Ok;
    }

    public LhStatus Enable()
    {
        var status = NativeHostBridge.EnableNativeHook(Handle);
        if (status == LhStatus.Ok)
        {
            IsEnabled = true;
        }
        return status;
    }

    public LhStatus Disable()
    {
        var status = NativeHostBridge.DisableNativeHook(Handle);
        if (status == LhStatus.Ok)
        {
            IsEnabled = false;
        }
        return status;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && Handle != 0)
        {
            if (IsEnabled)
            {
                NativeHostBridge.DisableNativeHook(Handle);
                IsEnabled = false;
            }
            NativeHostBridge.RemoveNativeHook(Handle);
        }
    }
}
