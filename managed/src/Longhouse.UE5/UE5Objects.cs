using System.Runtime.InteropServices;
using Longhouse.Interop;

namespace Longhouse.UE5;

[StructLayout(LayoutKind.Sequential)]
public struct FVector : IEquatable<FVector>
{
    public float X;
    public float Y;
    public float Z;

    public FVector(float x, float y, float z)
    {
        X = x;
        Y = y;
        Z = z;
    }

    public float LengthSquared => X * X + Y * Y + Z * Z;
    public float Length => MathF.Sqrt(LengthSquared);

    public static float DistanceSquared(FVector a, FVector b)
    {
        float dx = a.X - b.X;
        float dy = a.Y - b.Y;
        float dz = a.Z - b.Z;
        return dx * dx + dy * dy + dz * dz;
    }

    public static float Distance(FVector a, FVector b) => MathF.Sqrt(DistanceSquared(a, b));

    public static FVector operator +(FVector a, FVector b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static FVector operator -(FVector a, FVector b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static FVector operator *(FVector a, float s) => new(a.X * s, a.Y * s, a.Z * s);

    public bool Equals(FVector other) => X.Equals(other.X) && Y.Equals(other.Y) && Z.Equals(other.Z);
    public override bool Equals(object? obj) => obj is FVector other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(X, Y, Z);
    public override string ToString() => $"({X:F1}, {Y:F1}, {Z:F1})";
}

[StructLayout(LayoutKind.Sequential)]
public struct FRotator : IEquatable<FRotator>
{
    public float Pitch;
    public float Yaw;
    public float Roll;

    public FRotator(float pitch, float yaw, float roll)
    {
        Pitch = pitch;
        Yaw = yaw;
        Roll = roll;
    }

    public bool Equals(FRotator other) => Pitch.Equals(other.Pitch) && Yaw.Equals(other.Yaw) && Roll.Equals(other.Roll);
    public override bool Equals(object? obj) => obj is FRotator other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Pitch, Yaw, Roll);
    public override string ToString() => $"(P={Pitch:F1}, Y={Yaw:F1}, R={Roll:F1})";
}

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

    public bool WriteStringProperty(string propertyName, string value)
        => IsValid && NativeHostBridge.WriteObjectStringProperty(Address, propertyName, value);

    public bool TryGetArrayElementInfo(string propName, out int elementSize, out nint innerUStruct)
    {
        if (!IsValid)
        {
            elementSize = 0;
            innerUStruct = 0;
            return false;
        }

        return NativeHostBridge.TryGetArrayElementInfo(Address, propName, out elementSize, out innerUStruct);
    }

    public bool TryReadArrayElementRaw(string propName, int index, Span<byte> outBuffer)
        => IsValid && NativeHostBridge.TryReadArrayElementRaw(Address, propName, index, outBuffer);

    public byte[]? ReadArrayElementRaw(string propName, int index)
    {
        if (!TryGetArrayElementInfo(propName, out int elementSize, out _) || elementSize <= 0)
        {
            return null;
        }

        var buf = new byte[elementSize];
        return TryReadArrayElementRaw(propName, index, buf) ? buf : null;
    }

    public bool TryFindDataTableRow(FName rowName, out nint rowDataPtr, out nint rowUStruct)
    {
        if (!IsValid || rowName.IsNone)
        {
            rowDataPtr = 0;
            rowUStruct = 0;
            return false;
        }

        return NativeHostBridge.TryFindDataTableRow(Address, rowName.RawValue, out rowDataPtr, out rowUStruct);
    }

    public bool TryFindDataTableRow(string rowName, out nint rowDataPtr, out nint rowUStruct)
    {
        rowDataPtr = 0;
        rowUStruct = 0;
        if (!IsValid || string.IsNullOrWhiteSpace(rowName))
        {
            return false;
        }

        var fname = FName.FindOrAdd(rowName, allowCreate: false);
        if (!fname.IsNone && TryFindDataTableRow(fname, out rowDataPtr, out rowUStruct))
        {
            return true;
        }

        // GNames may store a row with different casing (e.g. 2.7.x `APPLE`).
        // Ask the engine to resolve the canonical case-insensitive FName and retry.
        fname = FName.FindOrAdd(rowName, allowCreate: true);
        if (fname.IsNone)
        {
            return false;
        }

        return TryFindDataTableRow(fname, out rowDataPtr, out rowUStruct);
    }

    public UFunctionCall Call(string functionName) => UFunctionCall.Create(this, functionName);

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

    public string? ExportMetadataJson(bool includeSuper)
        => IsValid ? NativeHostBridge.ExportClassMetadataEx(Address, includeSuper) : null;
}

public class UFunction : UObject
{
    public UFunction(nint address) : base(address) { }

    public bool TryGetInfo(out int parmsSize, out int numParms, out uint functionFlags, out int returnOffset)
    {
        if (!IsValid)
        {
            parmsSize = 0;
            numParms = 0;
            functionFlags = 0;
            returnOffset = -1;
            return false;
        }

        return NativeHostBridge.TryGetFunctionInfo(Address, out parmsSize, out numParms, out functionFlags, out returnOffset);
    }

    public bool TryGetPropertyOffset(string propName, out int offset, out int elementSize)
        => IsValid
            ? NativeHostBridge.TryGetPropertyOffset(Address, propName, out offset, out elementSize)
            : (offset = elementSize = 0) != 0;

    public void Invoke(UObject target, nint @params = 0)
        => target.ProcessEvent(this, @params);
}
