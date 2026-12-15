using Longhouse.Interop;

namespace Longhouse.UE5;

public class UObject
{
    public nint Address { get; }
    public bool IsValid => Address != 0;

    public UObject(nint address)
    {
        Address = address;
    }

    public static int TotalObjectCount => NativeHostBridge.GetObjectCount();

    public static UObject? GetByIndex(int index)
    {
        nint ptr = NativeHostBridge.GetObjectByIndex(index);
        return ptr != 0 ? new UObject(ptr) : null;
    }

    public static UObject? Find(string fullName)
    {
        nint ptr = NativeHostBridge.FindObject(fullName);
        return ptr != 0 ? new UObject(ptr) : null;
    }

    public string GetName()
        => IsValid ? NativeHostBridge.GetObjectName(Address) : string.Empty;

    public string GetFullName()
        => IsValid ? NativeHostBridge.GetObjectFullName(Address) : string.Empty;

    public UClass? GetClass()
    {
        if (!IsValid)
        {
            return null;
        }

        nint cls = NativeHostBridge.GetObjectClass(Address);
        return cls != 0 ? new UClass(cls) : null;
    }

    public bool IsA(UClass targetClass)
    {
        if (!IsValid || !targetClass.IsValid)
        {
            return false;
        }

        var current = GetClass();
        while (current != null && current.IsValid)
        {
            if (current.Address == targetClass.Address)
            {
                return true;
            }

            current = current.GetSuperClass();
        }

        return false;
    }

    public void ProcessEvent(UFunction function, nint @params = 0)
    {
        if (IsValid && function.IsValid)
        {
            NativeHostBridge.ProcessEvent(Address, function.Address, @params);
        }
    }

    public bool TryGetProperty<T>(string propName, out T value) where T : unmanaged
    {
        if (!IsValid)
        {
            value = default;
            return false;
        }

        return NativeHostBridge.ReadProperty(Address, propName, out value);
    }

    public bool TrySetProperty<T>(string propName, T value) where T : unmanaged
        => IsValid && NativeHostBridge.WriteProperty(Address, propName, value);

    public UObject? GetObjectProperty(string propName)
    {
        if (TryGetProperty<nint>(propName, out nint ptr) && ptr != 0)
        {
            return new UObject(ptr);
        }

        return null;
    }

    public LhStatus SetWidgetText(string text)
        => IsValid ? NativeHostBridge.SetWidgetText(Address, text) : LhStatus.InvalidArg;

    public string? GetWidgetText()
        => IsValid ? NativeHostBridge.GetWidgetText(Address) : null;

    public bool TryGetStringProperty(string propertyName, out string value)
    {
        if (!IsValid)
        {
            value = string.Empty;
            return false;
        }

        return NativeHostBridge.TryReadObjectStringProperty(Address, propertyName, out value);
    }

    public static string? FTextToString(ReadOnlySpan<byte> ftextBytes)
        => NativeHostBridge.FTextToString(ftextBytes);

    public static UObject? CreateWidget(UObject worldContext, UClass widgetClass, UObject? owningPlayer = null)
    {
        if (!worldContext.IsValid || !widgetClass.IsValid)
        {
            return null;
        }

        nint ptr = NativeHostBridge.CreateWidget(
            worldContext.Address,
            widgetClass.Address,
            owningPlayer?.Address ?? 0);
        return ptr != 0 ? new UObject(ptr) : null;
    }

    public UObject? AddChild(UObject childWidget)
    {
        if (!IsValid || !childWidget.IsValid)
        {
            return null;
        }

        nint slotPtr = NativeHostBridge.AddChildToPanel(Address, childWidget.Address);
        return slotPtr != 0 ? new UObject(slotPtr) : null;
    }

    public int GetArrayCount(string propName)
        => IsValid ? NativeHostBridge.GetArrayPropertyCount(Address, propName) : -1;

    public UObject? GetObjectArrayElement(string propName, int index)
    {
        if (!IsValid)
        {
            return null;
        }

        nint ptr = NativeHostBridge.GetArrayPropertyElement(Address, propName, index, elementSize: nint.Size);
        return ptr != 0 ? new UObject(ptr) : null;
    }

    public IReadOnlyList<UObject> GetObjectArray(string propName)
    {
        int count = GetArrayCount(propName);
        if (count <= 0)
        {
            return Array.Empty<UObject>();
        }

        var result = new List<UObject>(count);
        for (int i = 0; i < count; i++)
        {
            var elem = GetObjectArrayElement(propName, i);
            if (elem != null)
            {
                result.Add(elem);
            }
        }

        return result;
    }

    public bool InvokeNoParams(string funcName)
    {
        var fn = GetClass()?.FindFunction(funcName);
        if (fn == null || !fn.IsValid)
        {
            return false;
        }

        ProcessEvent(fn, 0);
        return true;
    }

    public unsafe bool InvokeWithFText(string funcName, string text)
    {
        var fn = GetClass()?.FindFunction(funcName);
        if (fn == null || !fn.IsValid)
        {
            return false;
        }

        byte* ftextBuf = stackalloc byte[24];
        new Span<byte>(ftextBuf, 24).Clear();
        if (NativeHostBridge.StringToFText(text, new Span<byte>(ftextBuf, 24)) != LhStatus.Ok)
        {
            return false;
        }

        ProcessEvent(fn, (nint)ftextBuf);
        return true;
    }

    public override string ToString() => IsValid ? GetFullName() : "<null UObject>";
}

public class UClass : UObject
{
    public UClass(nint address) : base(address) { }

    public static new UClass? Find(string className)
    {
        nint ptr = NativeHostBridge.FindClass(className);
        return ptr != 0 ? new UClass(ptr) : null;
    }

    public UClass? GetSuperClass()
    {
        if (!IsValid)
        {
            return null;
        }

        nint superPtr = NativeHostBridge.GetClassSuper(Address);
        return superPtr != 0 ? new UClass(superPtr) : null;
    }

    public UFunction? FindFunction(string functionName)
    {
        if (!IsValid)
        {
            return null;
        }

        nint fnPtr = NativeHostBridge.FindFunction(Address, functionName);
        return fnPtr != 0 ? new UFunction(fnPtr) : null;
    }

    public bool TryGetPropertyOffset(string propName, out int offset, out int elementSize)
        => IsValid
            ? NativeHostBridge.TryGetPropertyOffset(Address, propName, out offset, out elementSize)
            : (offset = elementSize = 0) != 0;

    public string? ExportMetadataJson()
        => IsValid ? NativeHostBridge.ExportClassMetadata(Address) : null;
}

public class UFunction : UObject
{
    public UFunction(nint address) : base(address) { }

    public void Invoke(UObject target, nint @params = 0)
        => target.ProcessEvent(this, @params);
}
