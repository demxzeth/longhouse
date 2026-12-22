using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Longhouse.Core;
using Longhouse.Interop;

namespace Longhouse.Patching;

public sealed class UFunctionHookRegistration : IDisposable
{
    private readonly Action _onDispose;
    private int _disposed;

    public string FullFunctionName { get; }
    public UFunctionHookPhase Phase { get; }
    public int Priority { get; }
    public ulong NativeHandle { get; }

    internal UFunctionHookRegistration(
        string fullFunctionName,
        UFunctionHookPhase phase,
        int priority,
        ulong nativeHandle,
        Action onDispose)
    {
        FullFunctionName = fullFunctionName;
        Phase = phase;
        Priority = priority;
        NativeHandle = nativeHandle;
        _onDispose = onDispose;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _onDispose();
        }
    }
}

/// <summary>
/// Manages Level-1 UE5 ProcessEvent hooks ([UFunctionHook]) and bridges them to native LhHostApi.
/// </summary>
public sealed unsafe class UFunctionHookRegistry
{
    private sealed class HookEntry
    {
        public required string OwnerId { get; init; }
        public required string FullFunctionName { get; init; }
        public required UFunctionHookPhase Phase { get; init; }
        public required int Priority { get; init; }
        public required UFunctionHookHandler Handler { get; init; }
        public ulong NativeHandle { get; set; }
        public GCHandle SelfHandle { get; set; }
        public ILogger? Logger { get; init; }
    }

    private readonly ConcurrentDictionary<string, List<HookEntry>> _entriesByFunc = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly ILogger _logger;

    public UFunctionHookRegistry(ILogger? logger = null)
    {
        _logger = logger ?? new LonghouseLogger("Longhouse.Patching.UE5");
    }

    public UFunctionHookRegistration Register(
        string ownerId,
        string fullFunctionName,
        UFunctionHookPhase phase,
        UFunctionHookHandler handler,
        int priority = 0)
    {
        if (string.IsNullOrWhiteSpace(fullFunctionName))
            throw new ArgumentException("FullFunctionName cannot be empty.", nameof(fullFunctionName));
        ArgumentNullException.ThrowIfNull(handler);

        var entry = new HookEntry
        {
            OwnerId = ownerId,
            FullFunctionName = fullFunctionName,
            Phase = phase,
            Priority = priority,
            Handler = handler,
            Logger = _logger
        };

        if (NativeHostBridge.IsInitialized && phase == UFunctionHookPhase.Finalizer)
        {
            throw new NotSupportedException("Finalizer hooks are not supported natively via ProcessEvent.");
        }

        // Native ProcessEvent supports Prefix and Postfix; Finalizer runs in managed dispatch tests only.
        ulong nativeHandle = 0;
        if (NativeHostBridge.IsInitialized && phase is UFunctionHookPhase.Prefix or UFunctionHookPhase.Postfix)
        {
            entry.SelfHandle = GCHandle.Alloc(entry);
            var nativePhase = phase == UFunctionHookPhase.Prefix ? LhHookPhase.Prefix : LhHookPhase.Postfix;
            var status = NativeHostBridge.RegisterUFunctionHook(
                fullFunctionName,
                nativePhase,
                priority,
                &NativeProcessEventTrampoline,
                GCHandle.ToIntPtr(entry.SelfHandle),
                out nativeHandle);

            if (status != LhStatus.Ok)
            {
                entry.SelfHandle.Free();
                _logger.Warn($"Failed to register native UFunction hook '{fullFunctionName}': {status}");
                return new UFunctionHookRegistration(fullFunctionName, phase, priority, 0, static () => { });
            }

            entry.NativeHandle = nativeHandle;
        }

        lock (_gate)
        {
            var list = _entriesByFunc.GetOrAdd(fullFunctionName, _ => new List<HookEntry>());
            list.Add(entry);
            list.Sort((a, b) => b.Priority.CompareTo(a.Priority));
        }

        return new UFunctionHookRegistration(fullFunctionName, phase, priority, nativeHandle, () => Unregister(entry));
    }

    public IReadOnlyList<UFunctionHookRegistration> RegisterFromAssembly(string ownerId, Assembly assembly)
    {
        var registrations = new List<UFunctionHookRegistration>();
        foreach (var type in assembly.GetTypes())
        {
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            {
                var attrs = method.GetCustomAttributes<UFunctionHookAttribute>();
                foreach (var attr in attrs)
                {
                    try
                    {
                        var del = method.CreateDelegate<UFunctionHookHandler>();
                        registrations.Add(Register(ownerId, attr.FullFunctionName, attr.Phase, del, attr.Priority));
                    }
                    catch (Exception ex)
                    {
                        _logger.Error($"Failed to bind [UFunctionHook] on '{type.FullName}.{method.Name}': {ex.Message}");
                    }
                }
            }
        }

        return registrations;
    }

    /// <summary>
    /// Managed dispatch helper (also used in tests without native ProcessEvent).
    /// </summary>
    public bool DispatchManaged(
        string fullFunctionName,
        nint uobject,
        nint ufunction,
        nint @params,
        Action? originalCall = null)
    {
        List<HookEntry> snapshot;
        lock (_gate)
        {
            if (!_entriesByFunc.TryGetValue(fullFunctionName, out var list) || list.Count == 0)
            {
                originalCall?.Invoke();
                return true;
            }

            snapshot = new List<HookEntry>(list);
        }

        var ctx = new UFunctionHookContext(fullFunctionName, uobject, ufunction, @params);

        try
        {
            foreach (var entry in snapshot)
            {
                if (entry.Phase == UFunctionHookPhase.Prefix)
                {
                    entry.Handler(ctx);
                }
            }

            if (!ctx.SkipOriginal)
            {
                originalCall?.Invoke();
            }

            foreach (var entry in snapshot)
            {
                if (entry.Phase == UFunctionHookPhase.Postfix)
                {
                    entry.Handler(ctx);
                }
            }
        }
        catch (Exception ex)
        {
            ctx.Exception = ex;
            bool handled = false;
            foreach (var entry in snapshot)
            {
                if (entry.Phase == UFunctionHookPhase.Finalizer)
                {
                    entry.Handler(ctx);
                    handled = ctx.Exception == null;
                }
            }

            if (!handled)
            {
                throw;
            }
        }

        return !ctx.SkipOriginal;
    }

    private void Unregister(HookEntry entry)
    {
        lock (_gate)
        {
            if (_entriesByFunc.TryGetValue(entry.FullFunctionName, out var list))
            {
                list.Remove(entry);
            }
        }

        try
        {
            if (entry.NativeHandle != 0 && NativeHostBridge.IsInitialized)
            {
                var status = NativeHostBridge.UnregisterUFunctionHook(entry.NativeHandle);
                if (status != LhStatus.Ok)
                {
                    _logger.Warn($"UnregisterUFunctionHook('{entry.FullFunctionName}', handle={entry.NativeHandle}) returned {status}.");
                }
            }
        }
        finally
        {
            // Free GCHandle only after native UnregisterUFunctionHook has returned.
            if (entry.SelfHandle.IsAllocated)
            {
                entry.SelfHandle.Free();
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int NativeProcessEventTrampoline(nint uobject, nint ufunction, nint @params, nint userData)
    {
        if (userData == 0)
        {
            return 0;
        }

        var handle = GCHandle.FromIntPtr(userData);
        if (handle.Target is not HookEntry entry)
        {
            return 0;
        }

        var ctx = new UFunctionHookContext(entry.FullFunctionName, uobject, ufunction, @params);
        try
        {
            entry.Handler(ctx);
            return ctx.SkipOriginal ? 1 : 0;
        }
        catch (Exception ex)
        {
            try
            {
                entry.Logger?.Error($"Unhandled exception in UFunction hook '{entry.FullFunctionName}' (owner='{entry.OwnerId}'): {ex}");
            }
            catch
            {
                // Swallow logger failures to prevent unwinding into native C++.
            }

            return 0;
        }
    }
}
