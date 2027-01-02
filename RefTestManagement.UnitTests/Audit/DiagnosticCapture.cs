using System.Collections.Concurrent;
using System.Globalization;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>
/// Captures direct calls and factory-created loggers. Pass the two isolated writers to the
/// application sink so that parallel tests never have to replace the process console.
/// </summary>
internal sealed class DiagnosticCapture : ILogger, ILoggerProvider, ISupportExternalScope
{
    public const string Marker = "Rtm938Sentinel";
    public const string Domain = "rtm938domain.invalid";
    public const string Mailbox = Marker + "@" + Domain;

    public static bool ContainsMarker(string? value) =>
        value is not null && (value.Contains(Marker, StringComparison.OrdinalIgnoreCase) ||
                              value.Contains(Domain, StringComparison.OrdinalIgnoreCase));

    public static IEnumerable<string> SyntheticInputs()
    {
        yield return Marker;
        yield return Mailbox;
        yield return Domain;
        yield return new string('界', 8192) + Marker;
        yield return "first\r\n" + Marker + "\nlast";
        yield return "{" + Marker + ":O}";
        yield return "query " + Marker + "($" + Marker + ": String!)";
        yield return "{\"variables\":{\"value\":\"" + Marker + "\"}}";
        yield return "https://" + Domain + "/start?key=" + Marker;
        yield return "{\"response\":\"" + Marker + "\"}";
    }

    private readonly ConcurrentQueue<Entry> _entries = new();
    private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();
    private readonly StringWriter _output = new(CultureInfo.InvariantCulture);
    private readonly StringWriter _error = new(CultureInfo.InvariantCulture);

    public DiagnosticCapture()
    {
        Stdout = TextWriter.Synchronized(_output);
        Stderr = TextWriter.Synchronized(_error);
    }

    public TextWriter Stdout { get; }
    public TextWriter Stderr { get; }
    public string Output { get { lock (Stdout) return _output.ToString(); } }
    public string Error { get { lock (Stderr) return _error.ToString(); } }
    public Entry[] Entries => _entries.ToArray();
    public bool Leaked => _entries.Any(e => e.Leaked) || ContainsMarker(Output) || ContainsMarker(Error);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;
    public ILogger CreateLogger(string categoryName) => new CategoryLogger(this, categoryName);
    public IDisposable BeginScope<TState>(TState state) where TState : notnull => _scopes.Push(state);
    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) =>
        Capture(string.Empty, logLevel, eventId, state, exception, formatter);

    private void Capture<TState>(string category, LogLevel level, EventId id, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var leaked = exception is not null || ContainsMarker(category) || ContainsMarker(id.Name);
        var scopes = new List<object?>();
        _scopes.ForEachScope((scope, target) => target.Add(scope), scopes);
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
        var rendered = string.Empty;

        // Never call a user formatter, enumerate arbitrary state or ask a captured object for
        // its string representation. The generated logger uses its own struct for larger events.
        if (state is IReadOnlyList<KeyValuePair<string, object?>> pairs &&
            (state.GetType() == typeof(LoggerMessageState) || state.GetType().Assembly == typeof(ILogger).Assembly) &&
            formatter.HasSingleTarget && KnownLogger(formatter.Method.DeclaringType))
        {
            foreach (var (key, value) in pairs)
            {
                if (ContainsMarker(key) || Unsafe(value) || !fields.TryAdd(key, value))
                    leaked = true;
            }

            if (!leaked)
            {
                try
                {
                    rendered = formatter(state, null);
                    leaked = ContainsMarker(rendered);
                }
                catch
                {
                    leaked = true;
                }
            }
        }
        else
        {
            leaked = true;
        }

        leaked |= scopes.Any(Unsafe);
        // Retain presence and counts only on unsafe samples. Even a failed assertion must not
        // render an exception, formatter state, category or scope supplied by a test.
        _entries.Enqueue(new Entry(leaked ? new EventId(id.Id) : id, level,
            leaked ? string.Empty : category, exception is null ? null : new Exception("Unexpected exception slot"),
            leaked ? new Dictionary<string, object?>() : fields, leaked ? string.Empty : rendered,
            leaked ? new object?[scopes.Count] : scopes.ToArray(), leaked));
    }

    private static bool KnownLogger(Type? type) =>
        type?.Assembly == typeof(ILogger).Assembly || type?.Assembly == typeof(OperationalDiagnostic).Assembly;

    private static bool Unsafe(object? value) => value switch
    {
        null or bool or byte or short or int or long or uint or ulong or double or decimal or Guid => false,
        string text => ContainsMarker(text),
        Enum item => !Enum.IsDefined(item.GetType(), item) || ContainsMarker(Enum.GetName(item.GetType(), item)),
        _ => true
    };

    public void Dispose()
    {
        Stdout.Dispose();
        Stderr.Dispose();
    }

    internal sealed record Entry(EventId Id, LogLevel Level, string Category, Exception? Exception,
        IReadOnlyDictionary<string, object?> Fields, string Rendered, object?[] Scopes, bool Leaked)
    {
        public override string ToString() => "Captured diagnostic";
    }

    private sealed class CategoryLogger(DiagnosticCapture owner, string category) : ILogger
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => owner.BeginScope(state);
        public bool IsEnabled(LogLevel logLevel) => owner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            owner.Capture(category, logLevel, eventId, state, exception, formatter);
    }

    /// <summary>A swallowed exception still leaves evidence that a forbidden access occurred.</summary>
    internal sealed class FormatterSpy
    {
        public bool Attempted { get; private set; }
        public string Value => Fail();
        public override string ToString() => Fail();
        public string Format<T>(T state, Exception? exception) => Fail();

        private string Fail()
        {
            Attempted = true;
            throw new InvalidOperationException("Unexpected diagnostic formatting.");
        }
    }
}
