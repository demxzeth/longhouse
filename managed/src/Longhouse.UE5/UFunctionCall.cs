using System.Runtime.InteropServices;
using Longhouse.Interop;

namespace Longhouse.UE5;

/// <summary>
/// Fluent, reflection-backed parameter builder and invoker for UE4/UE5 <c>UFunction</c> calls via <c>ProcessEvent</c>.
/// Uses <c>GetFunctionInfo</c> for parameter buffer sizing and <c>TryGetPropertyOffset</c> for field layout.
/// </summary>
public sealed unsafe class UFunctionCall : IDisposable
{
    public delegate bool PropertyResolver(string propName, out int offset, out int elementSize);
    public delegate void ProcessEventInvoker(nint target, nint function, nint parmsBuffer);

    private readonly nint _target;
    private readonly nint _function;
    private readonly int _parmsSize;
    private readonly int _returnOffset;
    private readonly PropertyResolver _propResolver;
    private readonly ProcessEventInvoker _invoker;
    private readonly byte[] _buffer;
    private readonly List<nint> _ownedAllocations = new();
    private bool _invoked;
    private bool _disposed;

    public bool IsValid { get; }
    public bool WasInvoked => _invoked;
    public int ParmsSize => _parmsSize;
    public int ReturnOffset => _returnOffset;

    public UFunctionCall(UObject? target, string functionName)
        : this(target, target != null && target.IsValid ? target.GetClass()?.FindFunction(functionName) : null)
    {
    }

    public UFunctionCall(UObject? target, UFunction? function)
    {
        if (target == null || !target.IsValid || function == null || !function.IsValid)
        {
            IsValid = false;
            _buffer = Array.Empty<byte>();
            _propResolver = NoOpPropResolver;
            _invoker = NoOpInvoker;
            _returnOffset = -1;
            return;
        }

        _target = target.Address;
        _function = function.Address;
        _propResolver = (string propName, out int offset, out int elementSize) =>
            NativeHostBridge.TryGetPropertyOffset(_function, propName, out offset, out elementSize);
        _invoker = NativeHostBridge.ProcessEvent;

        if (NativeHostBridge.TryGetFunctionInfo(_function, out int parmsSize, out _, out _, out int returnOffset))
        {
            _parmsSize = Math.Max(0, parmsSize);
            _returnOffset = returnOffset;
        }
        else
        {
            _parmsSize = 0;
            _returnOffset = -1;
        }

        _buffer = _parmsSize > 0 ? new byte[_parmsSize] : Array.Empty<byte>();
        IsValid = true;
    }

    /// <summary>
    /// Testable constructor allowing custom property resolution and ProcessEvent dispatch without a live native runtime.
    /// </summary>
    public UFunctionCall(
        nint target,
        nint function,
        int parmsSize,
        int returnOffset,
        PropertyResolver propResolver,
        ProcessEventInvoker invoker)
    {
        _target = target;
        _function = function;
        _parmsSize = Math.Max(0, parmsSize);
        _returnOffset = returnOffset;
        _propResolver = propResolver ?? throw new ArgumentNullException(nameof(propResolver));
        _invoker = invoker ?? throw new ArgumentNullException(nameof(invoker));
        _buffer = _parmsSize > 0 ? new byte[_parmsSize] : Array.Empty<byte>();
        IsValid = target != 0 && function != 0;
    }

    public static UFunctionCall Create(UObject? target, string functionName) => new(target, functionName);

    public static UFunctionCall Create(UObject? target, UFunction? function) => new(target, function);

    public UFunctionCall Set<T>(string paramName, T value) where T : unmanaged
    {
        if (!IsValid || _disposed || string.IsNullOrWhiteSpace(paramName))
        {
            return this;
        }

        if (!_propResolver(paramName, out int offset, out _))
        {
            return this;
        }

        int size = sizeof(T);
        if (offset < 0 || offset + size > _buffer.Length)
        {
            return this;
        }

        MemoryMarshal.Write(_buffer.AsSpan(offset, size), in value);
        return this;
    }

    public UFunctionCall SetFName(string paramName, FName fname)
        => Set(paramName, fname.RawValue);

    public UFunctionCall SetFName(string paramName, string name, bool allowCreate = true)
        => Set(paramName, FName.FindOrAdd(name, allowCreate).RawValue);

    public UFunctionCall SetObject(string paramName, UObject? obj)
        => Set(paramName, obj?.Address ?? 0);

    public UFunctionCall SetObject(string paramName, nint address)
        => Set(paramName, address);

    public UFunctionCall SetString(string paramName, string value)
    {
        if (!IsValid || _disposed || string.IsNullOrWhiteSpace(paramName))
        {
            return this;
        }

        if (!_propResolver(paramName, out int offset, out int elementSize))
        {
            return this;
        }

        if (offset < 0 || offset + elementSize > _buffer.Length)
        {
            return this;
        }

        value ??= string.Empty;

        // UE4.27 FText is 24 bytes; FString (TArray<wchar_t>) is 16 bytes on Win64.
        if (elementSize == 24)
        {
            NativeHostBridge.StringToFText(value, _buffer.AsSpan(offset, 24));
        }
        else if (elementSize == 16)
        {
            if (value.Length == 0)
            {
                _buffer.AsSpan(offset, 16).Clear();
            }
            else
            {
                int charCount = value.Length + 1; // include NUL terminator
                nint mem = Marshal.AllocHGlobal(charCount * sizeof(char));
                _ownedAllocations.Add(mem);
                fixed (char* src = value)
                {
                    Buffer.MemoryCopy(src, (void*)mem, charCount * sizeof(char), value.Length * sizeof(char));
                }

                ((char*)mem)[value.Length] = '\0';

                MemoryMarshal.Write(_buffer.AsSpan(offset, 8), in mem);
                MemoryMarshal.Write(_buffer.AsSpan(offset + 8, 4), in charCount);
                MemoryMarshal.Write(_buffer.AsSpan(offset + 12, 4), in charCount);
            }
        }

        return this;
    }

    public UFunctionCall Invoke()
    {
        TryInvoke();
        return this;
    }

    public bool TryInvoke()
    {
        if (!IsValid || _disposed)
        {
            return false;
        }

        if (_buffer.Length == 0)
        {
            _invoker(_target, _function, 0);
        }
        else
        {
            fixed (byte* pBuf = _buffer)
            {
                _invoker(_target, _function, (nint)pBuf);
            }
        }

        _invoked = true;
        return true;
    }

    public T GetResult<T>(string? paramName = null) where T : unmanaged
        => TryGetResult<T>(out var value, paramName) ? value : default;

    public bool TryGetResult<T>(out T value, string? paramName = null) where T : unmanaged
    {
        value = default;
        if (!IsValid || _disposed)
        {
            return false;
        }

        int offset = ResolveResultOffset(paramName, out _);
        int size = sizeof(T);
        if (offset < 0 || offset + size > _buffer.Length)
        {
            return false;
        }

        value = MemoryMarshal.Read<T>(_buffer.AsSpan(offset, size));
        return true;
    }

    public bool TryGetRawBytes(string? paramName, Span<byte> destination, out int bytesCopied)
    {
        bytesCopied = 0;
        if (!IsValid || _disposed || destination.IsEmpty)
        {
            return false;
        }

        int offset = ResolveResultOffset(paramName, out int elementSize);
        if (offset < 0 || offset >= _buffer.Length)
        {
            return false;
        }

        int available = _buffer.Length - offset;
        int limit = elementSize > 0 ? elementSize : destination.Length;
        int toCopy = Math.Min(destination.Length, Math.Min(limit, available));
        if (toCopy <= 0)
        {
            return false;
        }

        _buffer.AsSpan(offset, toCopy).CopyTo(destination);
        bytesCopied = toCopy;
        return bytesCopied > 0;
    }

    public bool TryReadRawBytesAt(int offset, Span<byte> destination)
    {
        if (!IsValid || _disposed || destination.IsEmpty || offset < 0 || offset > _buffer.Length - destination.Length)
        {
            return false;
        }

        _buffer.AsSpan(offset, destination.Length).CopyTo(destination);
        return true;
    }

    public UObject? GetObjectResult(string? paramName = null)
    {
        if (TryGetResult<nint>(out nint ptr, paramName) && ptr != 0)
        {
            return new UObject(ptr);
        }

        return null;
    }

    public string? GetStringResult(string? paramName = null)
    {
        if (!IsValid || _disposed)
        {
            return null;
        }

        int offset = ResolveResultOffset(paramName, out int elementSize);
        if (offset < 0)
        {
            return null;
        }

        if (elementSize == 24 && offset + 24 <= _buffer.Length)
        {
            return NativeHostBridge.FTextToString(_buffer.AsSpan(offset, 24));
        }

        if ((elementSize == 16 || elementSize == 0) && offset + 16 <= _buffer.Length)
        {
            nint dataPtr = MemoryMarshal.Read<nint>(_buffer.AsSpan(offset, 8));
            int num = MemoryMarshal.Read<int>(_buffer.AsSpan(offset + 8, 4));
            if (dataPtr == 0 || num <= 0)
            {
                return string.Empty;
            }

            int len = Math.Max(0, num - 1);
            return Marshal.PtrToStringUni(dataPtr, len);
        }

        return null;
    }

    private int ResolveResultOffset(string? paramName, out int elementSize)
    {
        elementSize = 0;
        if (!string.IsNullOrWhiteSpace(paramName))
        {
            return _propResolver(paramName, out int offset, out elementSize) ? offset : -1;
        }

        if (_returnOffset >= 0)
        {
            if (_propResolver("ReturnValue", out int rvOffset, out int rvSize) && rvOffset == _returnOffset)
            {
                elementSize = rvSize;
            }

            return _returnOffset;
        }

        return _propResolver("ReturnValue", out int fallbackOffset, out elementSize) ? fallbackOffset : -1;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        for (int i = 0; i < _ownedAllocations.Count; i++)
        {
            if (_ownedAllocations[i] != 0)
            {
                Marshal.FreeHGlobal(_ownedAllocations[i]);
            }
        }

        _ownedAllocations.Clear();
    }

    private static bool NoOpPropResolver(string propName, out int offset, out int elementSize)
    {
        offset = 0;
        elementSize = 0;
        return false;
    }

    private static void NoOpInvoker(nint target, nint function, nint parmsBuffer) { }
}
