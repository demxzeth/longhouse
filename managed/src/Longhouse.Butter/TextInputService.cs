using System.Text;
using Longhouse.Interop;

namespace Longhouse.Butter;

public sealed record TextInputCaptureOptions(
    string InitialText = "",
    int MaxLength = 256,
    bool AllowPaste = true,
    bool EndOnEnter = true,
    bool EndOnEscape = true,
    bool EndOnFocusLost = true);

public interface ITextInputSessionHandler
{
    void OnTextChanged(string currentText);
    void OnSubmitted(string finalText);
    void OnCancelled(string currentText);
    void OnArrowUp() { }
    void OnArrowDown() { }
}

public interface ITextInputService
{
    bool IsCapturing { get; }
    string CurrentText { get; }
    IDisposable BeginCapture(TextInputCaptureOptions options, ITextInputSessionHandler handler);
    void EndCapture(bool cancel = true);
}

public sealed class TextInputService : ITextInputService
{
    private sealed class SessionToken : IDisposable
    {
        private readonly TextInputService _service;
        private readonly long _sessionId;
        private int _disposed;

        public SessionToken(TextInputService service, long sessionId)
        {
            _service = service;
            _sessionId = sessionId;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _service.EndCaptureIfSession(_sessionId, cancel: true);
            }
        }
    }

    private readonly Func<bool, Action<LhTextInputEventKind, uint, string?>?, LhStatus> _nativeCaptureSetter;
    private readonly object _gate = new();
    private readonly StringBuilder _buffer = new();
    private TextInputCaptureOptions? _options;
    private ITextInputSessionHandler? _handler;
    private long _sessionId;
    private bool _isCapturing;

    public bool IsCapturing
    {
        get
        {
            lock (_gate)
            {
                return _isCapturing;
            }
        }
    }

    public string CurrentText
    {
        get
        {
            lock (_gate)
            {
                return _buffer.ToString();
            }
        }
    }

    public TextInputService(
        Func<bool, Action<LhTextInputEventKind, uint, string?>?, LhStatus>? nativeCaptureSetter = null)
    {
        _nativeCaptureSetter = nativeCaptureSetter ?? NativeHostBridge.SetTextInputCapture;
    }

    public IDisposable BeginCapture(TextInputCaptureOptions options, ITextInputSessionHandler handler)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(handler);

        ITextInputSessionHandler? previousHandler = null;
        string previousText = string.Empty;
        long newSessionId;

        lock (_gate)
        {
            if (_isCapturing)
            {
                previousHandler = _handler;
                previousText = _buffer.ToString();
            }

            _sessionId++;
            newSessionId = _sessionId;
            _options = options;
            _handler = handler;
            _buffer.Clear();

            string initial = options.InitialText ?? string.Empty;
            if (options.MaxLength > 0 && initial.Length > options.MaxLength)
            {
                initial = initial[..options.MaxLength];
            }

            _buffer.Append(initial);
            _isCapturing = true;
        }

        if (previousHandler != null)
        {
            previousHandler.OnCancelled(previousText);
        }

        _nativeCaptureSetter(true, OnNativeTextInputEvent);
        return new SessionToken(this, newSessionId);
    }

    public void EndCapture(bool cancel = true)
    {
        ITextInputSessionHandler? handler;
        string text;

        lock (_gate)
        {
            if (!_isCapturing)
            {
                return;
            }

            _isCapturing = false;
            handler = _handler;
            text = _buffer.ToString();
            _handler = null;
            _options = null;
        }

        _nativeCaptureSetter(false, null);

        if (cancel && handler != null)
        {
            handler.OnCancelled(text);
        }
    }

    private void EndCaptureIfSession(long sessionId, bool cancel)
    {
        ITextInputSessionHandler? handler = null;
        string text = string.Empty;
        bool ended = false;

        lock (_gate)
        {
            if (!_isCapturing || _sessionId != sessionId)
            {
                return;
            }

            _isCapturing = false;
            ended = true;
            handler = _handler;
            text = _buffer.ToString();
            _handler = null;
            _options = null;
        }

        if (ended)
        {
            _nativeCaptureSetter(false, null);
            if (cancel && handler != null)
            {
                handler.OnCancelled(text);
            }
        }
    }

    internal void OnNativeTextInputEvent(LhTextInputEventKind kind, uint charOrVk, string? utf8Payload)
    {
        ITextInputSessionHandler? handler;
        TextInputCaptureOptions? options;
        string snapshot;
        bool shouldDisableNative = false;

        lock (_gate)
        {
            if (!_isCapturing || _handler == null || _options == null)
            {
                return;
            }

            handler = _handler;
            options = _options;

            switch (kind)
            {
                case LhTextInputEventKind.Char:
                {
                    string addition = !string.IsNullOrEmpty(utf8Payload)
                        ? utf8Payload
                        : (charOrVk >= 0x20 && charOrVk <= 0x10FFFF && !(charOrVk >= 0xD800 && charOrVk <= 0xDFFF)
                            ? char.ConvertFromUtf32((int)charOrVk)
                            : string.Empty);

                    if (addition.Length == 0)
                    {
                        return;
                    }

                    AppendWithLimit(_buffer, addition, options.MaxLength);
                    snapshot = _buffer.ToString();
                    break;
                }

                case LhTextInputEventKind.Backspace:
                {
                    if (_buffer.Length == 0)
                    {
                        return;
                    }

                    _buffer.Length--;
                    snapshot = _buffer.ToString();
                    break;
                }

                case LhTextInputEventKind.PasteUtf8:
                {
                    if (!options.AllowPaste || string.IsNullOrEmpty(utf8Payload))
                    {
                        return;
                    }

                    string sanitized = utf8Payload.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');
                    AppendWithLimit(_buffer, sanitized, options.MaxLength);
                    snapshot = _buffer.ToString();
                    break;
                }

                case LhTextInputEventKind.Enter:
                {
                    snapshot = _buffer.ToString();
                    if (options.EndOnEnter)
                    {
                        _isCapturing = false;
                        _handler = null;
                        _options = null;
                        shouldDisableNative = true;
                    }

                    break;
                }

                case LhTextInputEventKind.Escape:
                {
                    snapshot = _buffer.ToString();
                    if (options.EndOnEscape)
                    {
                        _isCapturing = false;
                        _handler = null;
                        _options = null;
                        shouldDisableNative = true;
                    }

                    break;
                }

                case LhTextInputEventKind.FocusLost:
                {
                    snapshot = _buffer.ToString();
                    if (options.EndOnFocusLost)
                    {
                        _isCapturing = false;
                        _handler = null;
                        _options = null;
                        shouldDisableNative = true;
                    }

                    break;
                }

                case LhTextInputEventKind.ArrowUp:
                case LhTextInputEventKind.ArrowDown:
                {
                    snapshot = _buffer.ToString();
                    break;
                }

                default:
                    return;
            }
        }

        if (shouldDisableNative)
        {
            _nativeCaptureSetter(false, null);
        }

        switch (kind)
        {
            case LhTextInputEventKind.Char:
            case LhTextInputEventKind.Backspace:
            case LhTextInputEventKind.PasteUtf8:
                handler.OnTextChanged(snapshot);
                break;

            case LhTextInputEventKind.Enter:
                handler.OnSubmitted(snapshot);
                break;

            case LhTextInputEventKind.Escape:
            case LhTextInputEventKind.FocusLost:
                handler.OnCancelled(snapshot);
                break;

            case LhTextInputEventKind.ArrowUp:
                handler.OnArrowUp();
                break;

            case LhTextInputEventKind.ArrowDown:
                handler.OnArrowDown();
                break;
        }
    }

    private static void AppendWithLimit(StringBuilder buffer, string addition, int maxLength)
    {
        if (maxLength <= 0)
        {
            buffer.Append(addition);
            return;
        }

        int remaining = maxLength - buffer.Length;
        if (remaining <= 0)
        {
            return;
        }

        if (addition.Length <= remaining)
        {
            buffer.Append(addition);
        }
        else
        {
            buffer.Append(addition, 0, remaining);
        }
    }
}
