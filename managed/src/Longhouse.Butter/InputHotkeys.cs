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

public interface IHotkeyService
{
    IDisposable Register(string id, int virtualKey, KeyModifiers modifiers, Action callback);
    bool ProcessKeyEvent(int virtualKey, KeyModifiers modifiers);
}

public sealed class HotkeyService : IHotkeyService
{
    private sealed class Token : IDisposable
    {
        private readonly HotkeyService _service;
        private readonly HotkeyBinding _binding;
        private int _disposed;

        public Token(HotkeyService service, HotkeyBinding binding)
        {
            _service = service;
            _binding = binding;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _service.Unregister(_binding);
            }
        }
    }

    private readonly List<HotkeyBinding> _bindings = new();
    private readonly object _gate = new();

    public IDisposable Register(string id, int virtualKey, KeyModifiers modifiers, Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var binding = new HotkeyBinding(id, virtualKey, modifiers, callback);
        lock (_gate)
        {
            _bindings.Add(binding);
        }

        return new Token(this, binding);
    }

    public bool ProcessKeyEvent(int virtualKey, KeyModifiers modifiers)
    {
        List<HotkeyBinding> matches;
        lock (_gate)
        {
            matches = _bindings
                .Where(b => b.VirtualKey == virtualKey && b.Modifiers == modifiers)
                .ToList();
        }

        foreach (var match in matches)
        {
            match.Callback();
        }

        return matches.Count > 0;
    }

    private void Unregister(HotkeyBinding binding)
    {
        lock (_gate)
        {
            _bindings.Remove(binding);
        }
    }
}
