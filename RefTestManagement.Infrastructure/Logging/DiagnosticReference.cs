namespace Handball.Belgium.RefTestManagement.Infrastructure.Logging;

/// <summary>A short-lived, process-created reference. Never use client tracing or a business identifier.</summary>
public sealed class DiagnosticReference
{
    private static readonly AsyncLocal<Scope?> Ambient = new();

    private DiagnosticReference() { }

    public string Value { get; } = Guid.NewGuid().ToString("N");

    public static DiagnosticReference Current => Ambient.Value?.Active ?? new DiagnosticReference();

    public static IDisposable Begin()
    {
        var scope = new Scope(Ambient.Value);
        Ambient.Value = scope;
        return scope;
    }

    private sealed class Scope(Scope? parent) : IDisposable
    {
        // Invalidate copies inherited by fire-and-forget work, not just the current execution context.
        private DiagnosticReference? _active = new();
        public DiagnosticReference? Active => Volatile.Read(ref _active);

        public void Dispose()
        {
            Interlocked.Exchange(ref _active, null);
            if (ReferenceEquals(Ambient.Value, this))
                Ambient.Value = parent;
        }
    }
}
