using System.Collections.Concurrent;
using System.Reflection;

namespace Longhouse.Patching;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
public sealed class ManagedPatchAttribute : Attribute
{
    public Type TargetType { get; }
    public string MethodName { get; }

    public ManagedPatchAttribute(Type targetType, string methodName)
    {
        TargetType = targetType;
        MethodName = methodName;
    }
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class ManagedPrefixAttribute : Attribute
{
    public int Priority { get; }
    public ManagedPrefixAttribute(int priority = 0) => Priority = priority;
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class ManagedPostfixAttribute : Attribute
{
    public int Priority { get; }
    public ManagedPostfixAttribute(int priority = 0) => Priority = priority;
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class ManagedFinalizerAttribute : Attribute
{
    public int Priority { get; }
    public ManagedFinalizerAttribute(int priority = 0) => Priority = priority;
}

public sealed class ManagedPatchContext
{
    public object? Instance { get; }
    public object?[] Arguments { get; }
    public object? Result { get; set; }
    public bool SkipOriginal { get; set; }
    public Exception? Exception { get; set; }

    public ManagedPatchContext(object? instance, object?[] arguments)
    {
        Instance = instance;
        Arguments = arguments;
    }
}

public delegate void ManagedPatchCallback(ManagedPatchContext context);

/// <summary>
/// Extension point for plugging in an external managed detour backend (e.g. HarmonyX / MonoMod).
/// </summary>
public interface IManagedPatchBackend
{
    string Name { get; }
    void ApplyPatch(MethodBase target, MethodInfo? prefix, MethodInfo? postfix, MethodInfo? finalizer);
    void RemovePatches(MethodBase target);
}

/// <summary>
/// Level-2 managed-to-managed Harmony-style patch registry and pipeline executor.
/// </summary>
public sealed class ManagedPatchRegistry
{
    private sealed record PatchEntry(string OwnerId, int Priority, ManagedPatchCallback Callback);

    private sealed class MethodPatchSet
    {
        public readonly List<PatchEntry> Prefixes = new();
        public readonly List<PatchEntry> Postfixes = new();
        public readonly List<PatchEntry> Finalizers = new();
    }

    private readonly ConcurrentDictionary<MethodBase, MethodPatchSet> _patches = new();
    private readonly ConcurrentDictionary<string, HashSet<MethodBase>> _ownerBackendTargets = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private IManagedPatchBackend? _backend;

    public IManagedPatchBackend? Backend => _backend;

    public void SetBackend(IManagedPatchBackend backend)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
    }

    public void RegisterPrefix(string ownerId, MethodBase target, ManagedPatchCallback callback, int priority = 0)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(callback);

        lock (_gate)
        {
            var set = _patches.GetOrAdd(target, _ => new MethodPatchSet());
            set.Prefixes.Add(new PatchEntry(ownerId, priority, callback));
            set.Prefixes.Sort((a, b) => b.Priority.CompareTo(a.Priority));
        }
    }

    public void RegisterPostfix(string ownerId, MethodBase target, ManagedPatchCallback callback, int priority = 0)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(callback);

        lock (_gate)
        {
            var set = _patches.GetOrAdd(target, _ => new MethodPatchSet());
            set.Postfixes.Add(new PatchEntry(ownerId, priority, callback));
            set.Postfixes.Sort((a, b) => b.Priority.CompareTo(a.Priority));
        }
    }

    public void RegisterFinalizer(string ownerId, MethodBase target, ManagedPatchCallback callback, int priority = 0)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(callback);

        lock (_gate)
        {
            var set = _patches.GetOrAdd(target, _ => new MethodPatchSet());
            set.Finalizers.Add(new PatchEntry(ownerId, priority, callback));
            set.Finalizers.Sort((a, b) => b.Priority.CompareTo(a.Priority));
        }
    }

    public void PatchAll(string ownerId, Assembly assembly)
    {
        foreach (var type in assembly.GetTypes())
        {
            var classPatch = type.GetCustomAttribute<ManagedPatchAttribute>();
            if (classPatch == null)
            {
                continue;
            }

            var targetMethod = classPatch.TargetType.GetMethod(
                classPatch.MethodName,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                ?? throw new MissingMethodException(classPatch.TargetType.FullName, classPatch.MethodName);

            MethodInfo? prefix = null;
            MethodInfo? postfix = null;
            MethodInfo? finalizer = null;

            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            {
                if (method.GetCustomAttribute<ManagedPrefixAttribute>() is { } preAttr)
                {
                    if (IsContextCallback(method))
                    {
                        RegisterPrefix(ownerId, targetMethod, method.CreateDelegate<ManagedPatchCallback>(), preAttr.Priority);
                    }
                    else
                    {
                        prefix = method;
                    }
                }
                else if (method.GetCustomAttribute<ManagedPostfixAttribute>() is { } postAttr)
                {
                    if (IsContextCallback(method))
                    {
                        RegisterPostfix(ownerId, targetMethod, method.CreateDelegate<ManagedPatchCallback>(), postAttr.Priority);
                    }
                    else
                    {
                        postfix = method;
                    }
                }
                else if (method.GetCustomAttribute<ManagedFinalizerAttribute>() is { } finAttr)
                {
                    if (IsContextCallback(method))
                    {
                        RegisterFinalizer(ownerId, targetMethod, method.CreateDelegate<ManagedPatchCallback>(), finAttr.Priority);
                    }
                    else
                    {
                        finalizer = method;
                    }
                }
            }

            if (prefix != null || postfix != null || finalizer != null)
            {
                _backend?.ApplyPatch(targetMethod, prefix, postfix, finalizer);
                lock (_gate)
                {
                    var targets = _ownerBackendTargets.GetOrAdd(ownerId, _ => new HashSet<MethodBase>());
                    targets.Add(targetMethod);
                }
            }
        }
    }

    private static bool IsContextCallback(MethodInfo method)
    {
        var parameters = method.GetParameters();
        return method.ReturnType == typeof(void)
            && parameters.Length == 1
            && parameters[0].ParameterType == typeof(ManagedPatchContext);
    }

    public void UnpatchOwner(string ownerId)
    {
        List<MethodBase>? backendTargets = null;
        lock (_gate)
        {
            foreach (var set in _patches.Values)
            {
                set.Prefixes.RemoveAll(e => e.OwnerId == ownerId);
                set.Postfixes.RemoveAll(e => e.OwnerId == ownerId);
                set.Finalizers.RemoveAll(e => e.OwnerId == ownerId);
            }

            if (_ownerBackendTargets.TryRemove(ownerId, out var setTargets))
            {
                backendTargets = setTargets.ToList();
            }
        }

        if (backendTargets != null && _backend != null)
        {
            foreach (var target in backendTargets)
            {
                _backend.RemovePatches(target);
            }
        }
    }

    public object? Invoke(MethodBase target, object? instance, params object?[] args)
    {
        List<PatchEntry> prefixes;
        List<PatchEntry> postfixes;
        List<PatchEntry> finalizers;

        lock (_gate)
        {
            if (!_patches.TryGetValue(target, out var set))
            {
                return target.Invoke(instance, args);
            }

            prefixes = new List<PatchEntry>(set.Prefixes);
            postfixes = new List<PatchEntry>(set.Postfixes);
            finalizers = new List<PatchEntry>(set.Finalizers);
        }

        var ctx = new ManagedPatchContext(instance, args);

        try
        {
            foreach (var pre in prefixes)
            {
                pre.Callback(ctx);
            }

            if (!ctx.SkipOriginal)
            {
                ctx.Result = target.Invoke(instance, ctx.Arguments);
            }

            foreach (var post in postfixes)
            {
                post.Callback(ctx);
            }
        }
        catch (TargetInvocationException tie) when (tie.InnerException != null)
        {
            ctx.Exception = tie.InnerException;
            RunFinalizers(finalizers, ctx);
            if (ctx.Exception != null)
            {
                throw ctx.Exception;
            }
        }
        catch (Exception ex)
        {
            ctx.Exception = ex;
            RunFinalizers(finalizers, ctx);
            if (ctx.Exception != null)
            {
                throw;
            }
        }

        return ctx.Result;
    }

    private static void RunFinalizers(List<PatchEntry> finalizers, ManagedPatchContext ctx)
    {
        foreach (var fin in finalizers)
        {
            fin.Callback(ctx);
        }
    }
}
