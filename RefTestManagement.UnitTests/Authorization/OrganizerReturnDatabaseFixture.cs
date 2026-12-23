using Handball.Belgium.RefTestManagement.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Independent connections to a unique database. Optional servers must be disposable local containers.</summary>
internal sealed class OrganizerReturnDatabaseFixture(string provider) : IAsyncDisposable
{
    private readonly string database = $"r81_{Guid.NewGuid():N}";
    private RefTestManagementContext? keeper;

    public void Configure(DbContextOptionsBuilder options)
    {
        if (provider == "SQLite")
        {
            options.UseSqlite($"Data Source={database};Mode=Memory;Cache=Shared;Pooling=False");
            return;
        }

        var port = int.Parse(Environment.GetEnvironmentVariable($"R81_{provider}_PORT")!);
        var secret = Environment.GetEnvironmentVariable("R81_DB_SECRET");
        if (string.IsNullOrEmpty(secret) || !secret.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new InvalidOperationException("Set a temporary alphanumeric fixture password.");
        switch (provider)
        {
            case "PG":
                options.UseNpgsql($"Host=127.0.0.1;Port={port};Database={database};Username=postgres;Password={secret};Pooling=false");
                break;
            case "MYSQL":
                options.UseMySQL($"Server=127.0.0.1;Port={port};Database={database};User=root;Password={secret};Pooling=false");
                break;
            case "MSSQL":
                options.UseSqlServer($"Server=127.0.0.1,{port};Database={database};User Id=sa;Password={secret};Pooling=false;TrustServerCertificate=True");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(provider));
        }
    }

    public RefTestManagementContext Open()
    {
        var builder = new DbContextOptionsBuilder<RefTestManagementContext>();
        Configure(builder);
        return new RefTestManagementContext(builder.Options);
    }

    public async Task InitializeAsync(CancellationToken ct)
    {
        keeper = Open();
        if (provider == "SQLite") await keeper.Database.OpenConnectionAsync(ct);
        await keeper.Database.EnsureCreatedAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (keeper is not null) await keeper.DisposeAsync();
        // Container databases disappear with the disposable server. Never drop an existing database.
    }
}
