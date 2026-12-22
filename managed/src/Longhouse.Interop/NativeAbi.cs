using System.Runtime.InteropServices;

namespace Longhouse.Interop;

public static class AbiConstants
{
    public const uint Version = 0x00000100u;
}

public enum LhStatus : int
{
    Ok = 0,
    InvalidArg = -1,
    NotFound = -2,
    AlreadyExists = -3,
    NotInitialized = -4,
    HookFailed = -5,
    Internal = -6
}

public enum LhLogLevel : int
{
    Trace = 0,
    Debug = 1,
    Info = 2,
    Warn = 3,
    Error = 4,
    Fatal = 5
}

public enum LhHookPhase : int
{
    Prefix = 0,
    Postfix = 1
}

[Flags]
public enum LhKeyModifiers : int
{
    None = 0,
    Shift = 1 << 0,
    Control = 1 << 1,
    Alt = 1 << 2
}

public enum LhTextInputEventKind : int
{
    Char = 0,
    Backspace = 1,
    Enter = 2,
    Escape = 3,
    PasteUtf8 = 4,
    FocusLost = 5,
    ArrowUp = 6,
    ArrowDown = 7
}

// TODO - Coop: LhNetMode and Co-Op ABI functions will be added when Co-Op support is implemented.

/// <summary>
/// C ABI host function table matching <c>native/include/longhouse/abi.h</c> (<c>LhHostApi</c>).
/// All strings are UTF-8 null-terminated.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct LhHostApi
{
    public uint StructSize;
    public uint AbiVersion;

    // Logging
    public delegate* unmanaged[Cdecl]<int, byte*, byte*, void> Log;

    // Module & AOB / Address Registry
    public delegate* unmanaged[Cdecl]<nuint> GetGameBaseAddress;
    public delegate* unmanaged[Cdecl]<byte*, byte*, nuint> FindPattern;
    public delegate* unmanaged[Cdecl]<byte*, nuint, int> RegisterAddress;
    public delegate* unmanaged[Cdecl]<byte*, nuint> GetAddress;

    // UE5 Core Globals & Reflection
    public delegate* unmanaged[Cdecl]<nint> GetGObjects;
    public delegate* unmanaged[Cdecl]<nint> GetGNames;
    public delegate* unmanaged[Cdecl]<int> GetObjectCount;
    public delegate* unmanaged[Cdecl]<int, nint> GetObjectByIndex;
    public delegate* unmanaged[Cdecl]<nint, byte*, int, int> GetObjectName;
    public delegate* unmanaged[Cdecl]<nint, byte*, int, int> GetObjectFullName;
    public delegate* unmanaged[Cdecl]<nint, nint> GetObjectClass;
    public delegate* unmanaged[Cdecl]<nint, nint> GetClassSuper;
    public delegate* unmanaged[Cdecl]<byte*, nint> FindObject;
    public delegate* unmanaged[Cdecl]<byte*, nint> FindClass;
    public delegate* unmanaged[Cdecl]<nint, byte*, nint> FindFunction;
    public delegate* unmanaged[Cdecl]<ulong, byte*, int, int> FNameToString;
    public delegate* unmanaged[Cdecl]<byte*, ulong> StringToFName;
    public delegate* unmanaged[Cdecl]<nint, nint, nint, void> ProcessEvent;

    // ProcessEvent UFunction Hooking
    public delegate* unmanaged[Cdecl]<byte*, int, int, delegate* unmanaged[Cdecl]<nint, nint, nint, nint, int>, nint, ulong*, int> RegisterUFunctionHook;
    public delegate* unmanaged[Cdecl]<ulong, int> UnregisterUFunctionHook;

    // Native Function Hooking
    public delegate* unmanaged[Cdecl]<nuint, nint, nint*, ulong*, int> CreateNativeHook;
    public delegate* unmanaged[Cdecl]<ulong, int> EnableNativeHook;
    public delegate* unmanaged[Cdecl]<ulong, int> DisableNativeHook;
    public delegate* unmanaged[Cdecl]<ulong, int> RemoveNativeHook;

    // In-game Overlay
    public delegate* unmanaged[Cdecl]<byte*, byte*, byte*, byte*, int> RegisterOverlayMod;
    public delegate* unmanaged[Cdecl]<byte*, void> SetOverlayStatus;

    // Mod Configuration Menu (MCM) Settings
    public delegate* unmanaged[Cdecl]<byte*, byte*, byte*, int, delegate* unmanaged[Cdecl]<byte*, byte*, int, nint, void>, nint, int> RegisterModBoolSetting;
    public delegate* unmanaged[Cdecl]<byte*, byte*, byte*, float, float, float, float, delegate* unmanaged[Cdecl]<byte*, byte*, float, nint, void>, nint, int> RegisterModFloatSetting;

    // FProperty, FText & GameThread Task Queue (0.1.0)
    public delegate* unmanaged[Cdecl]<nint, byte*, int*, int*, int> GetPropertyOffset;
    public delegate* unmanaged[Cdecl]<nint, byte*, void*, int, int> ReadObjectProperty;
    public delegate* unmanaged[Cdecl]<nint, byte*, void*, int, int> WriteObjectProperty;
    public delegate* unmanaged[Cdecl]<byte*, void*, int, int> StringToFText;
    public delegate* unmanaged[Cdecl]<nint, byte*, int> SetWidgetText;
    public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<nint, void>, nint, int> EnqueueGameThreadTask;

    // MCM String/Dropdown & FText/String Reading (0.1.0)
    public delegate* unmanaged[Cdecl]<byte*, byte*, byte*, byte*, int, delegate* unmanaged[Cdecl]<byte*, byte*, byte*, nint, void>, nint, int> RegisterModStringSetting;
    public delegate* unmanaged[Cdecl]<byte*, byte*, byte*, byte*, int, delegate* unmanaged[Cdecl]<byte*, byte*, int, byte*, nint, void>, nint, int> RegisterModDropdownSetting;
    public delegate* unmanaged[Cdecl]<void*, byte*, int, int> FTextToString;
    public delegate* unmanaged[Cdecl]<nint, byte*, int, int> GetWidgetText;
    public delegate* unmanaged[Cdecl]<nint, byte*, byte*, int, int> ReadObjectStringProperty;

    // UMG Creation, TArray, Diagnostics & Metadata Export (0.1.0)
    public delegate* unmanaged[Cdecl]<nint, nint, nint, nint> CreateWidget;
    public delegate* unmanaged[Cdecl]<nint, nint, nint> AddChildToPanel;
    public delegate* unmanaged[Cdecl]<nint, byte*, int> GetArrayPropertyCount;
    public delegate* unmanaged[Cdecl]<nint, byte*, int, int, nint> GetArrayPropertyElement;
    public delegate* unmanaged[Cdecl]<byte*, byte*, byte*, byte*, byte*, int> RegisterModDiagnostic;
    public delegate* unmanaged[Cdecl]<nint, byte*, int, int> ExportClassMetadata;

    // Reverse Callbacks (0.1.0 Hardening)
    public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<float, nint, void>, nint, int> RegisterTickCallback;
    public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<int, int, nint, void>, nint, int> RegisterKeyCallback;

    // Wave 1+2 Extended Reflection, DataTable & Text Input Capture (0.1.0)
    public delegate* unmanaged[Cdecl]<nint, int*, int*, uint*, int*, int> GetFunctionInfo;
    public delegate* unmanaged[Cdecl]<nint, int, nint*, int, int> FindLiveInstances;
    public delegate* unmanaged[Cdecl]<nint, byte*, int*, nint*, int> GetArrayElementInfo;
    public delegate* unmanaged[Cdecl]<nint, byte*, int, void*, int, int> ReadArrayElementRaw;
    public delegate* unmanaged[Cdecl]<nint, byte*, byte*, int> WriteObjectStringProperty;
    public delegate* unmanaged[Cdecl]<nint, ulong, nint*, nint*, int> FindDataTableRow;
    public delegate* unmanaged[Cdecl]<int, delegate* unmanaged[Cdecl]<int, uint, byte*, nint, void>, nint, int> SetTextInputCapture;
    public delegate* unmanaged[Cdecl]<byte*, int, ulong> FNameFindOrAdd;
    public delegate* unmanaged[Cdecl]<nint, int, byte*, int, int> ExportClassMetadataEx;

    // Overlay Notifications (Toast & Banner)
    public delegate* unmanaged[Cdecl]<byte*, int, float, void> ShowOverlayToast;
    public delegate* unmanaged[Cdecl]<byte*, int, void> SetOverlayBanner;

    // MCM Button Settings
    public delegate* unmanaged[Cdecl]<byte*, byte*, byte*, byte*, byte*, delegate* unmanaged[Cdecl]<nint, void>, nint, int> RegisterModButtonSetting;

    // Keyed Toasts, Modal Wizard & MCM Categories
    public delegate* unmanaged[Cdecl]<byte*, byte*, int, float, void> UpsertOverlayToast;
    public delegate* unmanaged[Cdecl]<byte*, void> DismissOverlayToast;
    public delegate* unmanaged[Cdecl]<byte*, byte*, byte*, byte*, byte*, delegate* unmanaged[Cdecl]<int, nint, void>, nint, int> ShowOverlayModal;
    public delegate* unmanaged[Cdecl]<void> CloseOverlayModal;
    public delegate* unmanaged[Cdecl]<byte*, byte*, byte*, int> SetModSettingCategory;
}
