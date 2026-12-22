using System.Runtime.InteropServices;

namespace Longhouse.Butter;

[Flags]
public enum KeyModifiers
{
    None = 0,
    Shift = 1 << 0,
    Control = 1 << 1,
    Alt = 1 << 2
}

public sealed record HotkeyBinding(string Id, int VirtualKey, KeyModifiers Modifiers, Action Callback);

public sealed record HoldHotkeyBinding(
    string Id,
    int VirtualKey,
    KeyModifiers Modifiers,
    Action OnPressed,
    Action OnReleased);

public interface IHotkeyService
{
    IDisposable Register(string id, int virtualKey, KeyModifiers modifiers, Action callback);
    IDisposable RegisterHold(string id, int virtualKey, KeyModifiers modifiers, Action onPressed, Action onReleased);
    bool ProcessKeyEvent(int virtualKey, KeyModifiers modifiers);
    bool ProcessKeyEvent(int virtualKey, KeyModifiers modifiers, bool isDown);
    void ReleaseAllHeld();
    bool IsKeyDown(int virtualKey);
    bool IsComboDown(int virtualKey, bool requireAlt = false, bool requireCtrl = false, bool requireShift = false);
}

public sealed class HotkeyService : IHotkeyService
{
    private sealed class Token : IDisposable
    {
        private readonly Action _onDispose;
        private int _disposed;

        public Token(Action onDispose)
        {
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

    private sealed class HoldState
    {
        public HoldHotkeyBinding Binding { get; }
        public bool IsHeld { get; set; }

        public HoldState(HoldHotkeyBinding binding)
        {
            Binding = binding;
        }
    }

    private readonly List<HotkeyBinding> _bindings = new();
    private readonly List<HoldState> _holdBindings = new();
    private readonly object _gate = new();

    public IDisposable Register(string id, int virtualKey, KeyModifiers modifiers, Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var binding = new HotkeyBinding(id, virtualKey, modifiers, callback);
        lock (_gate)
        {
            _bindings.Add(binding);
        }

        return new Token(() => Unregister(binding));
    }

    public IDisposable RegisterHold(
        string id,
        int virtualKey,
        KeyModifiers modifiers,
        Action onPressed,
        Action onReleased)
    {
        ArgumentNullException.ThrowIfNull(onPressed);
        ArgumentNullException.ThrowIfNull(onReleased);
        var state = new HoldState(new HoldHotkeyBinding(id, virtualKey, modifiers, onPressed, onReleased));
        lock (_gate)
        {
            _holdBindings.Add(state);
        }

        return new Token(() => UnregisterHold(state));
    }

    public bool ProcessKeyEvent(int virtualKey, KeyModifiers modifiers)
        => ProcessKeyEvent(virtualKey, modifiers, isDown: true);

    public bool ProcessKeyEvent(int virtualKey, KeyModifiers modifiers, bool isDown)
    {
        if (isDown)
        {
            List<HotkeyBinding> pressMatches;
            List<Action> holdPressed = new();

            lock (_gate)
            {
                pressMatches = _bindings
                    .Where(b => b.VirtualKey == virtualKey && b.Modifiers == modifiers)
                    .ToList();

                foreach (var hold in _holdBindings)
                {
                    if (!hold.IsHeld && hold.Binding.VirtualKey == virtualKey && hold.Binding.Modifiers == modifiers)
                    {
                        hold.IsHeld = true;
                        holdPressed.Add(hold.Binding.OnPressed);
                    }
                }
            }

            foreach (var match in pressMatches)
            {
                match.Callback();
            }

            foreach (var cb in holdPressed)
            {
                cb();
            }

            return pressMatches.Count > 0 || holdPressed.Count > 0;
        }
        else
        {
            List<Action> holdReleased = new();

            lock (_gate)
            {
                foreach (var hold in _holdBindings)
                {
                    // Match on VirtualKey regardless of current modifiers so releasing a modifier
                    // before the main key still cleanly ends the hold state.
                    if (hold.IsHeld && hold.Binding.VirtualKey == virtualKey)
                    {
                        hold.IsHeld = false;
                        holdReleased.Add(hold.Binding.OnReleased);
                    }
                }
            }

            foreach (var cb in holdReleased)
            {
                cb();
            }

            return holdReleased.Count > 0;
        }
    }

    public void ReleaseAllHeld()
    {
        List<Action> toRelease = new();

        lock (_gate)
        {
            foreach (var hold in _holdBindings)
            {
                if (hold.IsHeld)
                {
                    hold.IsHeld = false;
                    toRelease.Add(hold.Binding.OnReleased);
                }
            }
        }

        foreach (var cb in toRelease)
        {
            cb();
        }
    }

    public bool IsKeyDown(int virtualKey)
    {
        if (!OperatingSystem.IsWindows() || virtualKey <= 0 || virtualKey > 0xFF)
        {
            return false;
        }

        try
        {
            return (GetAsyncKeyState(virtualKey) & 0x8000) != 0;
        }
        catch
        {
            return false;
        }
    }

    public bool IsComboDown(int virtualKey, bool requireAlt = false, bool requireCtrl = false, bool requireShift = false)
    {
        if (!IsKeyDown(virtualKey))
        {
            return false;
        }

        const int VkShift = 0x10;
        const int VkControl = 0x11;
        const int VkMenu = 0x12;

        if (requireAlt && !IsKeyDown(VkMenu))
        {
            return false;
        }

        if (requireCtrl && !IsKeyDown(VkControl))
        {
            return false;
        }

        if (requireShift && !IsKeyDown(VkShift))
        {
            return false;
        }

        return true;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private void Unregister(HotkeyBinding binding)
    {
        lock (_gate)
        {
            _bindings.Remove(binding);
        }
    }

    private void UnregisterHold(HoldState state)
    {
        bool wasHeld;
        lock (_gate)
        {
            wasHeld = state.IsHeld;
            state.IsHeld = false;
            _holdBindings.Remove(state);
        }

        if (wasHeld)
        {
            state.Binding.OnReleased();
        }
    }
}
