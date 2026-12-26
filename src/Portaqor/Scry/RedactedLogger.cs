using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Portaqor.Scry;

/// <summary>
/// The logger of handlers and of Portaqor itself. Nobody can know what a handler writes, and an exception or a text from outside can hold anything, so
/// everything is cleaned before a provider gets it. No call site has to remember it.
/// </summary>
internal class RedactedLogger(ILogger inner, IRedactor redactor) : ILogger
{
    private static readonly Func<State, Exception?, string> Format = static (state, _) => state.Message;

    /// <summary>
    /// Gives every class of the assembly that asks for an <see cref="ILogger{TCategoryName}"/> one that cleans. The loggers of the host stay as they are.
    /// </summary>
    public static void Register(IServiceCollection services, Assembly assembly)
    {
        var asked = from type in assembly.GetTypes()
                    from constructor in type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    from parameter in constructor.GetParameters()
                    where parameter.ParameterType.IsGenericType && parameter.ParameterType.GetGenericTypeDefinition() == typeof(ILogger<>)
                    select parameter.ParameterType;
        foreach (var logger in asked.Distinct()) services.AddSingleton(logger, typeof(RedactedLogger<>).MakeGenericType(logger.GetGenericArguments()));
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => state switch
    {
        // Portaqor makes it from IDs and registered names, and the capture for the staff page finds the call by it.
        LogScope => inner.BeginScope(state),
        IEnumerable<KeyValuePair<string, object?>> named => inner.BeginScope(new State(Line(state.ToString() ?? ""), Clean(named))),
        IEnumerable<KeyValuePair<string, string>> texts => inner.BeginScope(
            new State(Line(state.ToString() ?? ""), Clean(texts.Select(pair => new KeyValuePair<string, object?>(pair.Key, pair.Value))))),
        _ => inner.BeginScope(Line(state.ToString() ?? "")),
    };

    public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!inner.IsEnabled(logLevel)) return;
        var values = state is IEnumerable<KeyValuePair<string, object?>> named ? Clean(named) : [];
        var cleaned = exception switch
        {
            null or RedactedException => exception,
            _ => new RedactedException($"{exception.GetType().Name}: {Line(exception.Message)}", redactor.Describe(exception)),
        };
        inner.Log(logLevel, eventId, new State(Line(formatter(state, exception)), values), cleaned, Format);
    }

    private List<KeyValuePair<string, object?>> Clean(IEnumerable<KeyValuePair<string, object?>> named) =>
        [.. named.Select(pair => new KeyValuePair<string, object?>(pair.Key, IsPlain(pair.Value) ? pair.Value : Line(pair.Value!.ToString() ?? "")))];

    /// <summary>These cannot hold a secret, and telemetry can compare them.</summary>
    private static bool IsPlain(object? value) =>
        value is null or bool or Guid or DateTime or DateTimeOffset or DateOnly or TimeOnly or TimeSpan or Enum || (value.GetType().IsPrimitive && value is not char);

    /// <summary>A line break in a value could invent another entry in a text log.</summary>
    private string Line(string text) => redactor.Redact(text).ReplaceLineEndings("\\n");

    private sealed class State(string message, List<KeyValuePair<string, object?>> values) : IReadOnlyList<KeyValuePair<string, object?>>
    {
        public string Message => message;

        public int Count => values.Count;

        public KeyValuePair<string, object?> this[int index] => values[index];

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => values.GetEnumerator();

        public override string ToString() => message;

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}

/// <summary><see cref="RedactedLogger"/> under the category of a class of Portaqor.</summary>
internal sealed class RedactedLogger<T>(ILoggerFactory loggers, IRedactor redactor) : RedactedLogger(loggers.CreateLogger<T>(), redactor), ILogger<T>;
