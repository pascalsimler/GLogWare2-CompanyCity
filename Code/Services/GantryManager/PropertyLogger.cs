using Serilog.Context;

namespace GantryManager;

/// <summary>
/// Wraps an ILogger and attaches a fixed property to every log entry.
/// </summary>
public sealed class PropertyLogger<T> : ILogger<T>
{
    private readonly ILogger _inner;
    private readonly string _name;
    private readonly object? _value;

    public PropertyLogger(ILogger inner, string name, object? value)
    {
        _inner = inner;
        _name = name;
        _value = value;
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => _inner.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel) => _inner.IsEnabled(logLevel);

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!_inner.IsEnabled(logLevel))
            return;

        using (LogContext.PushProperty(_name, _value))
        {
            _inner.Log(logLevel, eventId, state, exception, formatter);
        }
    }
}
