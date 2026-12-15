using Longhouse.Interop;

namespace Longhouse.Core;

public interface ILogger
{
    void Log(LhLogLevel level, string message);
    void Trace(string message) => Log(LhLogLevel.Trace, message);
    void Debug(string message) => Log(LhLogLevel.Debug, message);
    void Info(string message) => Log(LhLogLevel.Info, message);
    void Warn(string message) => Log(LhLogLevel.Warn, message);
    void Error(string message) => Log(LhLogLevel.Error, message);
    void Fatal(string message) => Log(LhLogLevel.Fatal, message);
}

public sealed class LonghouseLogger : ILogger
{
    private readonly string _category;
    private readonly Action<LhLogLevel, string, string>? _sink;

    public LonghouseLogger(string category, Action<LhLogLevel, string, string>? sink = null)
    {
        _category = string.IsNullOrWhiteSpace(category) ? "Longhouse" : category;
        _sink = sink;
    }

    public void Log(LhLogLevel level, string message)
    {
        if (NativeHostBridge.IsInitialized)
        {
            NativeHostBridge.Log(level, _category, message);
        }

        _sink?.Invoke(level, _category, message);
    }
}
