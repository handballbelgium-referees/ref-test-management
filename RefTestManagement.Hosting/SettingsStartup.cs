using Handball.Belgium.RefTestManagement.Application.Settings;

namespace Handball.Belgium.RefTestManagement.Hosting;

/// <summary>One process-wide snapshot for worker throughput and host observations only.</summary>
public sealed class SettingsStartup(IServiceScopeFactory scopeFactory, HostingMode mode)
{
    private SettingsSnapshot? _snapshot;

    internal string Role => mode.ToString();

    internal SettingsSnapshot Snapshot => _snapshot ??
        throw new InvalidOperationException("Application settings have not been initialized.");

    /// <summary>Read once after the database is ready, before any hosted services start.</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (_snapshot is not null)
            return;

        await using var scope = scopeFactory.CreateAsyncScope();
        var reader = scope.ServiceProvider.GetRequiredService<ISettingsReader>();
        var snapshot = await reader.ReadAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.CompareExchange(ref _snapshot, snapshot, null);
    }
}
