using System.Reflection;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;

namespace Handball.Belgium.RefTestManagement.Api.Services;

/// <summary>Coalesce public probes so they cannot create unbounded concurrent database work.</summary>
internal sealed class ApiReadiness(IServiceScopeFactory scopes, ILogger<ApiReadiness> logger)
{
    internal static readonly string Revision = typeof(ApiReadiness).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+').Last() ?? "unknown";

    private readonly Lock _gate = new();
    private Task<bool>? _probe;
    private DateTime _nextProbe;

    public async Task<bool> CheckAsync()
    {
        Task<bool> current;
        lock (_gate)
        {
            if (_probe is null || (_probe.IsCompleted && DateTime.UtcNow >= _nextProbe))
            {
                _nextProbe = DateTime.UtcNow.AddSeconds(3);
                _probe = ProbeAsync();
            }
            current = _probe;
        }

        // Some providers may ignore cancellation while opening a connection.
        try
        {
            return await current.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private async Task<bool> ProbeAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var token = deadline.Token;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var factory = services.GetRequiredService<IDbContextFactory<RefTestManagementContext>>();
            await using var db = await factory.CreateDbContextAsync(token);
            // Checking the migration history also verifies database connectivity.
            if (!db.Database.GetMigrations().Any() || (await db.Database.GetPendingMigrationsAsync(token)).Any())
            {
                logger.LogWarning("API readiness failed at schema verification");
                return false;
            }

            if (services.GetService<IConnectionMultiplexer>() is { } redis)
                await redis.GetDatabase().PingAsync().WaitAsync(token);

            return true;
        }
        catch (Exception error)
        {
            logger.LogWarning("API readiness dependency check failed ({FailureType})", error.GetType().Name);
            return false;
        }
    }
}
