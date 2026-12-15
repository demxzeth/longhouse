using Longhouse.Interop;

namespace Longhouse.UE5;

public readonly struct FName : IEquatable<FName>
{
    public ulong RawValue { get; }

    public uint ComparisonIndex => (uint)(RawValue & 0xFFFFFFFF);
    public uint Number => (uint)(RawValue >> 32);
    public bool IsNone => RawValue == 0;

    public static FName None => default;

    public FName(ulong rawValue)
    {
        RawValue = rawValue;
    }

    public FName(string name)
    {
        RawValue = NativeHostBridge.StringToFName(name);
    }

    public static FName FindOrAdd(string name, bool allowCreate = true)
        => new(NativeHostBridge.FNameFindOrAdd(name, allowCreate));

    public override string ToString()
        => IsNone ? "None" : NativeHostBridge.FNameToString(RawValue);

    public bool Equals(FName other) => RawValue == other.RawValue;
    public override bool Equals(object? obj) => obj is FName other && Equals(other);
    public override int GetHashCode() => RawValue.GetHashCode();
    public static bool operator ==(FName left, FName right) => left.Equals(right);
    public static bool operator !=(FName left, FName right) => !left.Equals(right);
}
