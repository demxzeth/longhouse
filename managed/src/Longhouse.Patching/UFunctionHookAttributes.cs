namespace Longhouse.Patching;

public enum UFunctionHookPhase
{
    Prefix = 0,
    Postfix = 1,
    Finalizer = 2
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class UFunctionHookAttribute : Attribute
{
    public string FullFunctionName { get; }
    public UFunctionHookPhase Phase { get; }
    public int Priority { get; }

    public UFunctionHookAttribute(
        string fullFunctionName,
        UFunctionHookPhase phase = UFunctionHookPhase.Prefix,
        int priority = 0)
    {
        FullFunctionName = fullFunctionName;
        Phase = phase;
        Priority = priority;
    }
}

public sealed class UFunctionHookContext
{
    public string FullFunctionName { get; }
    public nint UObject { get; }
    public nint UFunction { get; }
    public nint Params { get; }
    public bool SkipOriginal { get; set; }
    public Exception? Exception { get; set; }

    public UFunctionHookContext(string fullFunctionName, nint uobject, nint ufunction, nint @params)
    {
        FullFunctionName = fullFunctionName;
        UObject = uobject;
        UFunction = ufunction;
        Params = @params;
    }
}

public delegate void UFunctionHookHandler(UFunctionHookContext context);
