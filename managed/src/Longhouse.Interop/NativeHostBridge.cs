using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Longhouse.Interop;

/// <summary>
/// Safe managed wrapper over the native <see cref="LhHostApi"/> function table.
/// </summary>
public static unsafe class NativeHostBridge
{
    private static LhHostApi _hostApi;
    private static volatile bool _initialized;
    private static readonly ConcurrentDictionary<(string ModId, string Key), Action<bool>> _boolSettingCallbacks = new();
    private static readonly ConcurrentDictionary<(string ModId, string Key), Action<float>> _floatSettingCallbacks = new();
    private static readonly ConcurrentDictionary<(string ModId, string Key), Action<string>> _stringSettingCallbacks = new();
    private static readonly ConcurrentDictionary<(string ModId, string Key), Action<int, string>> _dropdownSettingCallbacks = new();
    private static readonly ConcurrentDictionary<(string ModId, string Key), nint> _buttonSettingTokens = new();
    private static readonly ConcurrentDictionary<nint, Action> _buttonSettingCallbacks = new();
    private static readonly ConcurrentDictionary<nint, Action<bool>> _modalClosedCallbacks = new();
    private static readonly ConcurrentDictionary<nint, Action> _gameThreadTasks = new();
    private static long _nextButtonToken;
    private static long _nextModalToken;
    private static long _nextTaskToken;
    private static Action<float>? _tickCallback;
    private static Action<int, int>? _keyCallback;
    private static Action<int, bool, LhKeyModifiers, bool>? _keyEventCallback;
    private static Action<LhTextInputEventKind, uint, string?>? _textInputCallback;

    public static bool IsInitialized => _initialized;

    public static LhStatus Initialize(LhHostApi* hostApi)
    {
        if (hostApi == null)
        {
            return LhStatus.InvalidArg;
        }

        if (hostApi->StructSize != (uint)sizeof(LhHostApi))
        {
            return LhStatus.InvalidArg;
        }

        if (hostApi->AbiVersion != AbiConstants.Version)
        {
            return LhStatus.InvalidArg;
        }

        _hostApi = *hostApi;
        _initialized = true;
        return LhStatus.Ok;
    }

    public static void Reset()
    {
        _initialized = false;
        _hostApi = default;
        _boolSettingCallbacks.Clear();
        _floatSettingCallbacks.Clear();
        _stringSettingCallbacks.Clear();
        _dropdownSettingCallbacks.Clear();
        _buttonSettingTokens.Clear();
        _buttonSettingCallbacks.Clear();
        _modalClosedCallbacks.Clear();
        _gameThreadTasks.Clear();
        _tickCallback = null;
        _keyCallback = null;
        _keyEventCallback = null;
        _textInputCallback = null;
    }

    public static void Log(LhLogLevel level, string category, string message)
    {
        if (!_initialized || _hostApi.Log == null)
        {
            return;
        }

        WithUtf8(category, pCat =>
            WithUtf8(message, pMsg => _hostApi.Log((int)level, pCat, pMsg)));
    }

    public static nuint GetGameBaseAddress()
        => _initialized && _hostApi.GetGameBaseAddress != null ? _hostApi.GetGameBaseAddress() : 0;

    public static nuint FindPattern(string moduleName, string idaPattern)
    {
        if (!_initialized || _hostApi.FindPattern == null)
        {
            return 0;
        }

        nuint result = 0;
        WithUtf8(moduleName, pMod =>
            WithUtf8(idaPattern, pPat => result = _hostApi.FindPattern(pMod, pPat)));
        return result;
    }

    public static LhStatus RegisterAddress(string name, nuint address)
    {
        if (!_initialized || _hostApi.RegisterAddress == null)
        {
            return LhStatus.NotInitialized;
        }

        int status = 0;
        WithUtf8(name, pName => status = _hostApi.RegisterAddress(pName, address));
        return (LhStatus)status;
    }

    public static nuint GetAddress(string name)
    {
        if (!_initialized || _hostApi.GetAddress == null)
        {
            return 0;
        }

        nuint result = 0;
        WithUtf8(name, pName => result = _hostApi.GetAddress(pName));
        return result;
    }

    public static nint GetGObjects()
        => _initialized && _hostApi.GetGObjects != null ? _hostApi.GetGObjects() : 0;

    public static nint GetGNames()
        => _initialized && _hostApi.GetGNames != null ? _hostApi.GetGNames() : 0;

    public static int GetObjectCount()
        => _initialized && _hostApi.GetObjectCount != null ? _hostApi.GetObjectCount() : 0;

    public static nint GetObjectByIndex(int index)
        => _initialized && _hostApi.GetObjectByIndex != null ? _hostApi.GetObjectByIndex(index) : 0;

    public static string GetObjectName(nint uobject)
    {
        if (!_initialized || _hostApi.GetObjectName == null || uobject == 0)
        {
            return string.Empty;
        }

        return ReadUtf8Buffer((buf, len) => _hostApi.GetObjectName(uobject, buf, len));
    }

    public static string GetObjectFullName(nint uobject)
    {
        if (!_initialized || _hostApi.GetObjectFullName == null || uobject == 0)
        {
            return string.Empty;
        }

        return ReadUtf8Buffer((buf, len) => _hostApi.GetObjectFullName(uobject, buf, len), initialSize: 512);
    }

    public static nint GetObjectClass(nint uobject)
        => _initialized && _hostApi.GetObjectClass != null && uobject != 0 ? _hostApi.GetObjectClass(uobject) : 0;

    public static nint GetClassSuper(nint uclass)
        => _initialized && _hostApi.GetClassSuper != null && uclass != 0 ? _hostApi.GetClassSuper(uclass) : 0;

    public static nint FindObject(string fullName)
    {
        if (!_initialized || _hostApi.FindObject == null)
        {
            return 0;
        }

        nint result = 0;
        WithUtf8(fullName, pName => result = _hostApi.FindObject(pName));
        return result;
    }

    public static nint FindClass(string className)
    {
        if (!_initialized || _hostApi.FindClass == null)
        {
            return 0;
        }

        nint result = 0;
        WithUtf8(className, pName => result = _hostApi.FindClass(pName));
        return result;
    }

    public static nint FindFunction(nint uclass, string funcName)
    {
        if (!_initialized || _hostApi.FindFunction == null || uclass == 0)
        {
            return 0;
        }

        nint result = 0;
        WithUtf8(funcName, pName => result = _hostApi.FindFunction(uclass, pName));
        return result;
    }

    public static string FNameToString(ulong fnameRaw)
    {
        if (!_initialized || _hostApi.FNameToString == null)
        {
            return string.Empty;
        }

        return ReadUtf8Buffer((buf, len) => _hostApi.FNameToString(fnameRaw, buf, len));
    }

    public static ulong StringToFName(string name)
    {
        if (!_initialized || _hostApi.StringToFName == null)
        {
            return 0;
        }

        ulong result = 0;
        WithUtf8(name, pName => result = _hostApi.StringToFName(pName));
        return result;
    }

    public static void ProcessEvent(nint uobject, nint ufunction, nint @params)
    {
        if (_initialized && _hostApi.ProcessEvent != null && uobject != 0 && ufunction != 0)
        {
            _hostApi.ProcessEvent(uobject, ufunction, @params);
        }
    }

    public static LhStatus RegisterUFunctionHook(
        string fullFunctionName,
        LhHookPhase phase,
        int priority,
        delegate* unmanaged[Cdecl]<nint, nint, nint, nint, int> callback,
        nint userData,
        out ulong handle)
    {
        handle = 0;
        if (!_initialized || _hostApi.RegisterUFunctionHook == null)
        {
            return LhStatus.NotInitialized;
        }

        ulong localHandle = 0;
        ulong* pHandle = &localHandle;
        int status = 0;
        WithUtf8(fullFunctionName, pName =>
            status = _hostApi.RegisterUFunctionHook(pName, (int)phase, priority, callback, userData, pHandle));
        handle = localHandle;
        return (LhStatus)status;
    }

    public static LhStatus UnregisterUFunctionHook(ulong handle)
    {
        if (!_initialized || _hostApi.UnregisterUFunctionHook == null)
        {
            return LhStatus.NotInitialized;
        }

        return (LhStatus)_hostApi.UnregisterUFunctionHook(handle);
    }

    public static LhStatus CreateNativeHook(nuint targetAddress, nint detourFn, out nint trampoline, out ulong handle)
    {
        trampoline = 0;
        handle = 0;
        if (!_initialized || _hostApi.CreateNativeHook == null)
        {
            return LhStatus.NotInitialized;
        }

        nint localTrampoline = 0;
        ulong localHandle = 0;
        int status = _hostApi.CreateNativeHook(targetAddress, detourFn, &localTrampoline, &localHandle);
        trampoline = localTrampoline;
        handle = localHandle;
        return (LhStatus)status;
    }

    public static LhStatus EnableNativeHook(ulong handle)
        => _initialized && _hostApi.EnableNativeHook != null
            ? (LhStatus)_hostApi.EnableNativeHook(handle)
            : LhStatus.NotInitialized;

    public static LhStatus DisableNativeHook(ulong handle)
        => _initialized && _hostApi.DisableNativeHook != null
            ? (LhStatus)_hostApi.DisableNativeHook(handle)
            : LhStatus.NotInitialized;

    public static LhStatus RemoveNativeHook(ulong handle)
        => _initialized && _hostApi.RemoveNativeHook != null
            ? (LhStatus)_hostApi.RemoveNativeHook(handle)
            : LhStatus.NotInitialized;

    public static LhStatus RegisterOverlayMod(string id, string name, string version, string? author = null)
    {
        if (!_initialized || _hostApi.RegisterOverlayMod == null)
        {
            return LhStatus.NotInitialized;
        }

        int status = 0;
        WithUtf8(id, pId =>
            WithUtf8(name, pName =>
                WithUtf8(version, pVer =>
                    WithUtf8(author ?? string.Empty, pAuthor =>
                        status = _hostApi.RegisterOverlayMod(pId, pName, pVer, pAuthor)))));
        return (LhStatus)status;
    }

    public static void SetOverlayStatus(string statusText)
    {
        if (!_initialized || _hostApi.SetOverlayStatus == null)
        {
            return;
        }

        WithUtf8(statusText, pStatus => _hostApi.SetOverlayStatus(pStatus));
    }

    public static void ShowOverlayToast(string text, int severity = 0, float durationSeconds = 8f)
    {
        if (!_initialized || _hostApi.ShowOverlayToast == null || string.IsNullOrEmpty(text))
        {
            return;
        }

        float clampedDuration = float.IsFinite(durationSeconds) && durationSeconds > 0f ? durationSeconds : 8f;
        WithUtf8(text, pText => _hostApi.ShowOverlayToast(pText, severity, clampedDuration));
    }

    public static void SetOverlayBanner(string text, bool visible)
    {
        if (!_initialized || _hostApi.SetOverlayBanner == null)
        {
            return;
        }

        WithUtf8(text ?? string.Empty, pText => _hostApi.SetOverlayBanner(pText, visible ? 1 : 0));
    }

    public static void UpsertOverlayToast(string key, string text, int severity = 0, float durationSeconds = 8f)
    {
        if (!_initialized || string.IsNullOrEmpty(text))
        {
            return;
        }

        float clampedDuration = float.IsFinite(durationSeconds) && durationSeconds > 0f ? durationSeconds : 8f;
        if (_hostApi.UpsertOverlayToast == null)
        {
            ShowOverlayToast(text, severity, clampedDuration);
            return;
        }

        WithUtf8(key ?? string.Empty, pKey =>
            WithUtf8(text, pText => _hostApi.UpsertOverlayToast(pKey, pText, severity, clampedDuration)));
    }

    public static void DismissOverlayToast(string key)
    {
        if (!_initialized || _hostApi.DismissOverlayToast == null || string.IsNullOrEmpty(key))
        {
            return;
        }

        WithUtf8(key, pKey => _hostApi.DismissOverlayToast(pKey));
    }

    public static LhStatus ShowOverlayModal(
        string id,
        string title,
        IReadOnlyList<string> pages,
        string primaryBtnLabel,
        string closeBtnLabel,
        Action<bool>? onClosed = null)
    {
        if (!_initialized || _hostApi.ShowOverlayModal == null || pages == null || pages.Count == 0)
        {
            return LhStatus.NotInitialized;
        }

        string joinedPages = string.Join("\x1E", pages);
        nint token = 0;
        delegate* unmanaged[Cdecl]<int, nint, void> cb = null;
        if (onClosed != null)
        {
            token = (nint)Interlocked.Increment(ref _nextModalToken);
            _modalClosedCallbacks[token] = onClosed;
            cb = &OnNativeModalClosed;
        }

        int status = 0;
        WithUtf8(id ?? string.Empty, pId =>
            WithUtf8(title ?? string.Empty, pTitle =>
                WithUtf8(joinedPages, pPages =>
                    WithUtf8(primaryBtnLabel ?? string.Empty, pPrimary =>
                        WithUtf8(closeBtnLabel ?? string.Empty, pClose =>
                            status = _hostApi.ShowOverlayModal(pId, pTitle, pPages, pPrimary, pClose, cb, token))))));

        if (status != (int)LhStatus.Ok && token != 0)
        {
            _modalClosedCallbacks.TryRemove(token, out _);
        }

        return (LhStatus)status;
    }

    public static void CloseOverlayModal()
    {
        if (!_initialized || _hostApi.CloseOverlayModal == null)
        {
            return;
        }

        _hostApi.CloseOverlayModal();
    }

    public static LhStatus SetModSettingCategory(string modId, string key, string category)
    {
        if (!_initialized || _hostApi.SetModSettingCategory == null
            || string.IsNullOrWhiteSpace(modId) || string.IsNullOrWhiteSpace(key))
        {
            return LhStatus.NotInitialized;
        }

        int status = 0;
        WithUtf8(modId, pMod =>
            WithUtf8(key, pKey =>
                WithUtf8(category ?? string.Empty, pCat =>
                    status = _hostApi.SetModSettingCategory(pMod, pKey, pCat))));
        return (LhStatus)status;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnNativeModalClosed(int completedTour, nint userData)
    {
        if (_modalClosedCallbacks.TryRemove(userData, out var cb))
        {
            try
            {
                cb(completedTour != 0);
            }
            catch
            {
                // Prevent managed exceptions from unwinding into native C++.
            }
        }
    }

    public static LhStatus RegisterModButtonSetting(
        string modId,
        string key,
        string label,
        string? category,
        string? tooltip,
        Action onClicked)
    {
        ArgumentNullException.ThrowIfNull(onClicked);

        nint token = (nint)Interlocked.Increment(ref _nextButtonToken);
        if (_buttonSettingTokens.TryGetValue((modId, key), out nint oldToken))
        {
            _buttonSettingCallbacks.TryRemove(oldToken, out _);
        }

        _buttonSettingTokens[(modId, key)] = token;
        _buttonSettingCallbacks[token] = onClicked;

        if (!_initialized || _hostApi.RegisterModButtonSetting == null)
        {
            return LhStatus.NotInitialized;
        }

        int status = 0;
        delegate* unmanaged[Cdecl]<nint, void> cb = &OnNativeButtonClicked;
        WithUtf8(modId, pMod =>
            WithUtf8(key, pKey =>
                WithUtf8(label, pLabel =>
                    WithUtf8(category ?? string.Empty, pCat =>
                        WithUtf8(tooltip ?? string.Empty, pTip =>
                            status = _hostApi.RegisterModButtonSetting(pMod, pKey, pLabel, pCat, pTip, cb, token))))));
        return (LhStatus)status;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnNativeButtonClicked(nint userData)
    {
        if (_buttonSettingCallbacks.TryGetValue(userData, out var cb))
        {
            try
            {
                cb();
            }
            catch
            {
                // Prevent managed exceptions from unwinding into native C++.
            }
        }
    }

    public static LhStatus RegisterModBoolSetting(
        string modId,
        string key,
        string label,
        bool defaultValue,
        Action<bool>? onChanged = null)
    {
        if (onChanged != null)
        {
            _boolSettingCallbacks[(modId, key)] = onChanged;
        }

        if (!_initialized || _hostApi.RegisterModBoolSetting == null)
        {
            return LhStatus.NotInitialized;
        }

        int status = 0;
        delegate* unmanaged[Cdecl]<byte*, byte*, int, nint, void> cb = &OnNativeBoolSettingChanged;
        WithUtf8(modId, pMod =>
            WithUtf8(key, pKey =>
                WithUtf8(label, pLabel =>
                    status = _hostApi.RegisterModBoolSetting(pMod, pKey, pLabel, defaultValue ? 1 : 0, cb, 0))));
        return (LhStatus)status;
    }

    public static LhStatus RegisterModFloatSetting(
        string modId,
        string key,
        string label,
        float defaultValue,
        float minValue,
        float maxValue,
        float step,
        Action<float>? onChanged = null)
    {
        if (onChanged != null)
        {
            _floatSettingCallbacks[(modId, key)] = onChanged;
        }

        if (!_initialized || _hostApi.RegisterModFloatSetting == null)
        {
            return LhStatus.NotInitialized;
        }

        int status = 0;
        delegate* unmanaged[Cdecl]<byte*, byte*, float, nint, void> cb = &OnNativeFloatSettingChanged;
        WithUtf8(modId, pMod =>
            WithUtf8(key, pKey =>
                WithUtf8(label, pLabel =>
                    status = _hostApi.RegisterModFloatSetting(pMod, pKey, pLabel, defaultValue, minValue, maxValue, step, cb, 0))));
        return (LhStatus)status;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnNativeBoolSettingChanged(byte* modIdPtr, byte* keyPtr, int newValue, nint userData)
    {
        string? modId = Marshal.PtrToStringUTF8((nint)modIdPtr);
        string? key = Marshal.PtrToStringUTF8((nint)keyPtr);
        if (modId != null && key != null && _boolSettingCallbacks.TryGetValue((modId, key), out var cb))
        {
            try
            {
                cb(newValue != 0);
            }
            catch
            {
                // Prevent managed exceptions from unwinding into native C++
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnNativeFloatSettingChanged(byte* modIdPtr, byte* keyPtr, float newValue, nint userData)
    {
        string? modId = Marshal.PtrToStringUTF8((nint)modIdPtr);
        string? key = Marshal.PtrToStringUTF8((nint)keyPtr);
        if (modId != null && key != null && _floatSettingCallbacks.TryGetValue((modId, key), out var cb))
        {
            try
            {
                cb(newValue);
            }
            catch
            {
                // Prevent managed exceptions from unwinding into native C++
            }
        }
    }

    public static bool TryGetPropertyOffset(nint ustruct, string propName, out int offset, out int elementSize)
    {
        offset = 0;
        elementSize = 0;
        if (!_initialized || _hostApi.GetPropertyOffset == null || ustruct == 0 || string.IsNullOrWhiteSpace(propName))
        {
            return false;
        }

        int localOffset = 0;
        int localSize = 0;
        int* pOffset = &localOffset;
        int* pSize = &localSize;
        int status = (int)LhStatus.NotFound;
        WithUtf8(propName, pName => status = _hostApi.GetPropertyOffset(ustruct, pName, pOffset, pSize));
        offset = localOffset;
        elementSize = localSize;
        return status == (int)LhStatus.Ok;
    }

    public static bool ReadProperty<T>(nint uobject, string propName, out T value) where T : unmanaged
    {
        value = default;
        if (!_initialized || _hostApi.ReadObjectProperty == null || uobject == 0 || string.IsNullOrWhiteSpace(propName))
        {
            return false;
        }

        T localValue = default;
        T* pVal = &localValue;
        int size = sizeof(T);
        int status = (int)LhStatus.NotFound;
        WithUtf8(propName, pName => status = _hostApi.ReadObjectProperty(uobject, pName, pVal, size));
        if (status == (int)LhStatus.Ok)
        {
            value = localValue;
            return true;
        }

        return false;
    }

    public static bool WriteProperty<T>(nint uobject, string propName, T value) where T : unmanaged
    {
        if (!_initialized || _hostApi.WriteObjectProperty == null || uobject == 0 || string.IsNullOrWhiteSpace(propName))
        {
            return false;
        }

        T localValue = value;
        T* pVal = &localValue;
        int size = sizeof(T);
        int status = (int)LhStatus.NotFound;
        WithUtf8(propName, pName => status = _hostApi.WriteObjectProperty(uobject, pName, pVal, size));
        return status == (int)LhStatus.Ok;
    }

    public static LhStatus StringToFText(string utf8Text, Span<byte> outFTextBuffer)
    {
        if (!_initialized || _hostApi.StringToFText == null)
        {
            return LhStatus.NotInitialized;
        }

        if (outFTextBuffer.IsEmpty)
        {
            return LhStatus.InvalidArg;
        }

        int status = (int)LhStatus.Internal;
        int len = outFTextBuffer.Length;
        fixed (byte* pOut = outFTextBuffer)
        {
            byte* capturedOut = pOut;
            WithUtf8(utf8Text, pText => status = _hostApi.StringToFText(pText, capturedOut, len));
        }

        return (LhStatus)status;
    }

    public static LhStatus SetWidgetText(nint widgetPtr, string utf8Text)
    {
        if (!_initialized || _hostApi.SetWidgetText == null)
        {
            return LhStatus.NotInitialized;
        }

        if (widgetPtr == 0)
        {
            return LhStatus.InvalidArg;
        }

        int status = (int)LhStatus.Internal;
        WithUtf8(utf8Text, pText => status = _hostApi.SetWidgetText(widgetPtr, pText));
        return (LhStatus)status;
    }

    public static LhStatus EnqueueGameThreadTask(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (!_initialized || _hostApi.EnqueueGameThreadTask == null)
        {
            return LhStatus.NotInitialized;
        }

        nint token = (nint)Interlocked.Increment(ref _nextTaskToken);
        _gameThreadTasks[token] = action;
        int status = _hostApi.EnqueueGameThreadTask(&OnNativeGameThreadTask, token);
        if (status != (int)LhStatus.Ok)
        {
            _gameThreadTasks.TryRemove(token, out _);
        }

        return (LhStatus)status;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnNativeGameThreadTask(nint userData)
    {
        if (_gameThreadTasks.TryRemove(userData, out var action))
        {
            try
            {
                action();
            }
            catch
            {
                // Prevent managed exceptions from unwinding into native C++
            }
        }
    }

    public static LhStatus RegisterModStringSetting(
        string modId,
        string key,
        string label,
        string defaultValue,
        bool isPassword = false,
        Action<string>? onChanged = null)
    {
        if (onChanged != null)
        {
            _stringSettingCallbacks[(modId, key)] = onChanged;
        }

        if (!_initialized || _hostApi.RegisterModStringSetting == null)
        {
            return LhStatus.NotInitialized;
        }

        int status = 0;
        delegate* unmanaged[Cdecl]<byte*, byte*, byte*, nint, void> cb = &OnNativeStringSettingChanged;
        WithUtf8(modId, pMod =>
            WithUtf8(key, pKey =>
                WithUtf8(label, pLabel =>
                    WithUtf8(defaultValue, pDef =>
                        status = _hostApi.RegisterModStringSetting(pMod, pKey, pLabel, pDef, isPassword ? 1 : 0, cb, 0)))));
        return (LhStatus)status;
    }

    public static LhStatus RegisterModDropdownSetting(
        string modId,
        string key,
        string label,
        IReadOnlyList<string> options,
        int defaultIndex,
        Action<int, string>? onChanged = null)
    {
        if (onChanged != null)
        {
            _dropdownSettingCallbacks[(modId, key)] = onChanged;
        }

        if (!_initialized || _hostApi.RegisterModDropdownSetting == null)
        {
            return LhStatus.NotInitialized;
        }

        string joined = string.Join("|", options);
        int status = 0;
        delegate* unmanaged[Cdecl]<byte*, byte*, int, byte*, nint, void> cb = &OnNativeDropdownSettingChanged;
        WithUtf8(modId, pMod =>
            WithUtf8(key, pKey =>
                WithUtf8(label, pLabel =>
                    WithUtf8(joined, pOpts =>
                        status = _hostApi.RegisterModDropdownSetting(pMod, pKey, pLabel, pOpts, defaultIndex, cb, 0)))));
        return (LhStatus)status;
    }

    public static string? FTextToString(ReadOnlySpan<byte> ftextBytes)
    {
        if (!_initialized || _hostApi.FTextToString == null || ftextBytes.IsEmpty)
        {
            return null;
        }

        fixed (byte* pFText = ftextBytes)
        {
            void* capturedFText = pFText;
            return ReadUtf8Buffer((buf, len) => _hostApi.FTextToString(capturedFText, buf, len), initialSize: 512);
        }
    }

    public static string? GetWidgetText(nint widget)
    {
        if (!_initialized || _hostApi.GetWidgetText == null || widget == 0)
        {
            return null;
        }

        return ReadUtf8Buffer((buf, len) => _hostApi.GetWidgetText(widget, buf, len), initialSize: 512);
    }

    public static bool TryReadObjectStringProperty(nint uobject, string propName, out string value)
    {
        value = string.Empty;
        if (!_initialized || _hostApi.ReadObjectStringProperty == null || uobject == 0 || string.IsNullOrWhiteSpace(propName))
        {
            return false;
        }

        bool ok = false;
        string captured = string.Empty;
        WithUtf8(propName, pName =>
        {
            byte* localBuf = stackalloc byte[512];
            int needed = _hostApi.ReadObjectStringProperty(uobject, pName, localBuf, 512);
            if (needed >= 0)
            {
                if (needed < 512)
                {
                    captured = Encoding.UTF8.GetString(localBuf, needed);
                    ok = true;
                }
                else
                {
                    int largerSize = needed + 1;
                    byte[] heap = new byte[largerSize];
                    fixed (byte* pHeap = heap)
                    {
                        int actual = _hostApi.ReadObjectStringProperty(uobject, pName, pHeap, largerSize);
                        if (actual >= 0)
                        {
                            captured = Encoding.UTF8.GetString(pHeap, Math.Min(actual, largerSize - 1));
                            ok = true;
                        }
                    }
                }
            }
        });

        value = captured;
        return ok;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnNativeStringSettingChanged(byte* modIdPtr, byte* keyPtr, byte* newValuePtr, nint userData)
    {
        string? modId = Marshal.PtrToStringUTF8((nint)modIdPtr);
        string? key = Marshal.PtrToStringUTF8((nint)keyPtr);
        string newValue = Marshal.PtrToStringUTF8((nint)newValuePtr) ?? string.Empty;
        if (modId != null && key != null && _stringSettingCallbacks.TryGetValue((modId, key), out var cb))
        {
            try
            {
                cb(newValue);
            }
            catch
            {
                // Prevent managed exceptions from unwinding into native C++
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnNativeDropdownSettingChanged(byte* modIdPtr, byte* keyPtr, int newIndex, byte* newOptionPtr, nint userData)
    {
        string? modId = Marshal.PtrToStringUTF8((nint)modIdPtr);
        string? key = Marshal.PtrToStringUTF8((nint)keyPtr);
        string newOption = Marshal.PtrToStringUTF8((nint)newOptionPtr) ?? string.Empty;
        if (modId != null && key != null && _dropdownSettingCallbacks.TryGetValue((modId, key), out var cb))
        {
            try
            {
                cb(newIndex, newOption);
            }
            catch
            {
                // Prevent managed exceptions from unwinding into native C++
            }
        }
    }

    public static nint CreateWidget(nint worldContext, nint widgetClass, nint owningPlayer = 0)
        => _initialized && _hostApi.CreateWidget != null && worldContext != 0 && widgetClass != 0
            ? _hostApi.CreateWidget(worldContext, widgetClass, owningPlayer)
            : 0;

    public static nint AddChildToPanel(nint panelWidget, nint childWidget)
        => _initialized && _hostApi.AddChildToPanel != null && panelWidget != 0 && childWidget != 0
            ? _hostApi.AddChildToPanel(panelWidget, childWidget)
            : 0;

    public static int GetArrayPropertyCount(nint uobject, string propName)
    {
        if (!_initialized || _hostApi.GetArrayPropertyCount == null || uobject == 0 || string.IsNullOrWhiteSpace(propName))
        {
            return -1;
        }

        int count = -1;
        WithUtf8(propName, pName => count = _hostApi.GetArrayPropertyCount(uobject, pName));
        return count;
    }

    public static nint GetArrayPropertyElement(nint uobject, string propName, int index, int elementSize = 8)
    {
        if (!_initialized || _hostApi.GetArrayPropertyElement == null || uobject == 0 || string.IsNullOrWhiteSpace(propName) || index < 0)
        {
            return 0;
        }

        nint result = 0;
        WithUtf8(propName, pName => result = _hostApi.GetArrayPropertyElement(uobject, pName, index, elementSize));
        return result;
    }

    public static LhStatus RegisterModDiagnostic(
        string modId,
        string modName,
        string version,
        string statusText,
        string? errorMessage = null)
    {
        if (!_initialized || _hostApi.RegisterModDiagnostic == null)
        {
            return LhStatus.NotInitialized;
        }

        int status = 0;
        WithUtf8(modId, pId =>
            WithUtf8(modName, pName =>
                WithUtf8(version, pVer =>
                    WithUtf8(statusText, pStatus =>
                        WithUtf8(errorMessage ?? string.Empty, pErr =>
                            status = _hostApi.RegisterModDiagnostic(pId, pName, pVer, pStatus, pErr))))));
        return (LhStatus)status;
    }

    public static string? ExportClassMetadata(nint uclass)
    {
        if (!_initialized || _hostApi.ExportClassMetadata == null || uclass == 0)
        {
            return null;
        }

        return ReadUtf8Buffer((buf, len) => _hostApi.ExportClassMetadata(uclass, buf, len), initialSize: 4096);
    }

    // TODO - Coop: GetNetMode, GetPlayerCount, SendInBandChatMessage will be added when Co-Op support is implemented.

    public static LhStatus RegisterTickCallback(Action<float> callback)
    {
        _tickCallback = callback ?? throw new ArgumentNullException(nameof(callback));
        if (!_initialized || _hostApi.RegisterTickCallback == null)
        {
            return LhStatus.NotInitialized;
        }

        return (LhStatus)_hostApi.RegisterTickCallback(&OnNativeTick, 0);
    }

    public static LhStatus RegisterKeyCallback(Action<int, int> callback)
    {
        _keyCallback = callback ?? throw new ArgumentNullException(nameof(callback));
        _keyEventCallback = null;
        if (!_initialized || _hostApi.RegisterKeyCallback == null)
        {
            return LhStatus.NotInitialized;
        }

        return (LhStatus)_hostApi.RegisterKeyCallback(&OnNativeKey, 0);
    }

    public static LhStatus RegisterKeyCallback(Action<int, bool, LhKeyModifiers, bool> callback)
    {
        _keyEventCallback = callback ?? throw new ArgumentNullException(nameof(callback));
        _keyCallback = null;
        if (!_initialized || _hostApi.RegisterKeyCallback == null)
        {
            return LhStatus.NotInitialized;
        }

        return (LhStatus)_hostApi.RegisterKeyCallback(&OnNativeKey, 0);
    }

    public static bool TryGetFunctionInfo(
        nint ufunction,
        out int parmsSize,
        out int numParms,
        out uint functionFlags,
        out int returnOffset)
    {
        parmsSize = 0;
        numParms = 0;
        functionFlags = 0;
        returnOffset = -1;
        if (!_initialized || _hostApi.GetFunctionInfo == null || ufunction == 0)
        {
            return false;
        }

        int localParmsSize = 0;
        int localNumParms = 0;
        uint localFlags = 0;
        int localReturnOffset = -1;
        int status = _hostApi.GetFunctionInfo(
            ufunction,
            &localParmsSize,
            &localNumParms,
            &localFlags,
            &localReturnOffset);
        if (status == (int)LhStatus.Ok)
        {
            parmsSize = localParmsSize;
            numParms = localNumParms;
            functionFlags = localFlags;
            returnOffset = localReturnOffset;
            return true;
        }

        return false;
    }

    public static nint[] FindLiveInstances(nint targetUClass, bool requirePersistentLevel = true, int maxObjects = 4096)
    {
        if (!_initialized || _hostApi.FindLiveInstances == null || targetUClass == 0 || maxObjects <= 0)
        {
            return Array.Empty<nint>();
        }

        var buffer = new nint[maxObjects];
        fixed (nint* pBuf = buffer)
        {
            int count = _hostApi.FindLiveInstances(targetUClass, requirePersistentLevel ? 1 : 0, pBuf, maxObjects);
            if (count <= 0)
            {
                return Array.Empty<nint>();
            }

            int actual = Math.Min(count, maxObjects);
            if (actual == buffer.Length)
            {
                return buffer;
            }

            var trimmed = new nint[actual];
            Array.Copy(buffer, trimmed, actual);
            return trimmed;
        }
    }

    public static bool TryGetArrayElementInfo(
        nint uobject,
        string propName,
        out int elementSize,
        out nint innerUStruct)
    {
        elementSize = 0;
        innerUStruct = 0;
        if (!_initialized || _hostApi.GetArrayElementInfo == null || uobject == 0 || string.IsNullOrWhiteSpace(propName))
        {
            return false;
        }

        int localElemSize = 0;
        nint localInnerStruct = 0;
        int* pSize = &localElemSize;
        nint* pStruct = &localInnerStruct;
        int status = (int)LhStatus.NotFound;
        WithUtf8(propName, pName => status = _hostApi.GetArrayElementInfo(uobject, pName, pSize, pStruct));
        if (status == (int)LhStatus.Ok)
        {
            elementSize = localElemSize;
            innerUStruct = localInnerStruct;
            return true;
        }

        return false;
    }

    public static bool TryReadArrayElementRaw(nint uobject, string propName, int index, Span<byte> outBuffer)
    {
        if (!_initialized || _hostApi.ReadArrayElementRaw == null || uobject == 0 ||
            string.IsNullOrWhiteSpace(propName) || index < 0 || outBuffer.IsEmpty)
        {
            return false;
        }

        int status = (int)LhStatus.NotFound;
        int len = outBuffer.Length;
        fixed (byte* pOut = outBuffer)
        {
            byte* capturedOut = pOut;
            WithUtf8(propName, pName => status = _hostApi.ReadArrayElementRaw(uobject, pName, index, capturedOut, len));
        }

        return status == (int)LhStatus.Ok;
    }

    public static bool WriteObjectStringProperty(nint uobject, string propName, string utf8Value)
    {
        if (!_initialized || _hostApi.WriteObjectStringProperty == null || uobject == 0 || string.IsNullOrWhiteSpace(propName))
        {
            return false;
        }

        int status = (int)LhStatus.NotFound;
        WithUtf8(propName, pName =>
            WithUtf8(utf8Value ?? string.Empty, pVal =>
                status = _hostApi.WriteObjectStringProperty(uobject, pName, pVal)));
        return status == (int)LhStatus.Ok;
    }

    public static bool TryFindDataTableRow(
        nint udatatable,
        ulong rowFName,
        out nint rowDataPtr,
        out nint rowUStruct)
    {
        rowDataPtr = 0;
        rowUStruct = 0;
        if (!_initialized || _hostApi.FindDataTableRow == null || udatatable == 0 || rowFName == 0)
        {
            return false;
        }

        nint localData = 0;
        nint localStruct = 0;
        int status = _hostApi.FindDataTableRow(udatatable, rowFName, &localData, &localStruct);
        if (status == (int)LhStatus.Ok && localData != 0)
        {
            rowDataPtr = localData;
            rowUStruct = localStruct;
            return true;
        }

        return false;
    }

    public static LhStatus SetTextInputCapture(
        bool enabled,
        Action<LhTextInputEventKind, uint, string?>? callback)
    {
        _textInputCallback = enabled ? callback : null;
        if (!_initialized || _hostApi.SetTextInputCapture == null)
        {
            return LhStatus.NotInitialized;
        }

        delegate* unmanaged[Cdecl]<int, uint, byte*, nint, void> nativeCb = enabled ? &OnNativeTextInput : null;
        int status = _hostApi.SetTextInputCapture(enabled ? 1 : 0, nativeCb, 0);
        if (status != (int)LhStatus.Ok && enabled)
        {
            _textInputCallback = null;
        }

        return (LhStatus)status;
    }

    public static ulong FNameFindOrAdd(string name, bool allowCreate = true)
    {
        if (!_initialized || string.IsNullOrWhiteSpace(name))
        {
            return 0;
        }

        if (_hostApi.FNameFindOrAdd != null)
        {
            ulong result = 0;
            WithUtf8(name, pName => result = _hostApi.FNameFindOrAdd(pName, allowCreate ? 1 : 0));
            return result;
        }

        return StringToFName(name);
    }

    public static string? ExportClassMetadataEx(nint uclass, bool includeSuper)
    {
        if (!_initialized || uclass == 0)
        {
            return null;
        }

        if (_hostApi.ExportClassMetadataEx != null)
        {
            return ReadUtf8Buffer((buf, len) => _hostApi.ExportClassMetadataEx(uclass, includeSuper ? 1 : 0, buf, len), initialSize: 4096);
        }

        return ExportClassMetadata(uclass);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnNativeTick(float deltaSeconds, nint userData)
    {
        try
        {
            _tickCallback?.Invoke(deltaSeconds);
        }
        catch
        {
            // Prevent managed exceptions from unwinding into native C++
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnNativeKey(int virtualKey, int keyFlags, nint userData)
    {
        try
        {
            var rawCb = _keyCallback;
            if (rawCb != null)
            {
                rawCb(virtualKey, keyFlags);
                return;
            }

            var evCb = _keyEventCallback;
            if (evCb != null)
            {
                bool isFocusLost = keyFlags == -1;
                bool isDown = !isFocusLost && (keyFlags & 1) != 0;
                var modifiers = LhKeyModifiers.None;
                if (!isFocusLost)
                {
                    if ((keyFlags & 2) != 0) modifiers |= LhKeyModifiers.Control;
                    if ((keyFlags & 4) != 0) modifiers |= LhKeyModifiers.Shift;
                    if ((keyFlags & 8) != 0) modifiers |= LhKeyModifiers.Alt;
                }

                evCb(virtualKey, isDown, modifiers, isFocusLost);
            }
        }
        catch
        {
            // Prevent managed exceptions from unwinding into native C++
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnNativeTextInput(int eventKind, uint charOrVk, byte* utf8PayloadPtr, nint userData)
    {
        try
        {
            var cb = _textInputCallback;
            if (cb != null)
            {
                string? payload = utf8PayloadPtr != null ? Marshal.PtrToStringUTF8((nint)utf8PayloadPtr) : null;
                cb((LhTextInputEventKind)eventKind, charOrVk, payload);
            }
        }
        catch
        {
            // Prevent managed exceptions from unwinding into native C++
        }
    }

    private delegate void Utf8Action(byte* ptr);

    private static void WithUtf8(string? value, Utf8Action action)
    {
        if (value is null)
        {
            action(null);
            return;
        }

        int maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length) + 1;
        if (maxBytes <= 512)
        {
            byte* buf = stackalloc byte[maxBytes];
            int written = Encoding.UTF8.GetBytes(value.AsSpan(), new Span<byte>(buf, maxBytes - 1));
            buf[written] = 0;
            action(buf);
        }
        else
        {
            nint ptr = Marshal.StringToCoTaskMemUTF8(value);
            try
            {
                action((byte*)ptr);
            }
            finally
            {
                Marshal.ZeroFreeCoTaskMemUTF8(ptr);
            }
        }
    }

    private delegate int Utf8FillDelegate(byte* buffer, int bufferSize);

    private static string ReadUtf8Buffer(Utf8FillDelegate filler, int initialSize = 256)
    {
        byte* buf = stackalloc byte[initialSize];
        int needed = filler(buf, initialSize);
        if (needed <= 0)
        {
            return string.Empty;
        }

        // Native writers follow snprintf semantics: return full UTF-8 byte length (excluding NUL).
        // If needed < initialSize, the entire string fit in buf.
        if (needed < initialSize)
        {
            return Encoding.UTF8.GetString(buf, needed);
        }

        int largerSize = needed + 1;
        byte[] heap = new byte[largerSize];
        fixed (byte* pHeap = heap)
        {
            int actual = filler(pHeap, largerSize);
            return actual > 0 ? Encoding.UTF8.GetString(pHeap, Math.Min(actual, largerSize - 1)) : string.Empty;
        }
    }
}
