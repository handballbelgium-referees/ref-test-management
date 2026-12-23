using System.Net;
using System.Net.Http.Json;
using Handball.Belgium.RefTestManagement.Api.Services;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class StartupRoutingTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HealthAndServiceRoutesNeverReturnTheSpa(bool migrated)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddDbContextFactory<RefTestManagementContext>(options =>
            options.UseSqlite(connection, sql => sql.MigrationsAssembly("RefTestManagement.Migrations.SQLite")));
        builder.Services.AddSingleton<ApiReadiness>();
        await using var app = builder.Build();
        if (migrated)
        {
            var factory = app.Services.GetRequiredService<IDbContextFactory<RefTestManagementContext>>();
            await using var db = await factory.CreateDbContextAsync(ct);
            await db.Database.MigrateAsync(ct);
        }
        ApiReadiness.MapRoutes(app);
        app.MapGet("/Account/IsAuthenticated", () => false);
        app.MapFallback(() => Results.Content("shell", "text/html"));
        await app.StartAsync(ct);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(app.Urls.Single()) };
        using var live = await http.GetAsync("/health/live", ct);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.True(live.Headers.CacheControl?.NoStore);
        Assert.Empty(await live.Content.ReadAsStringAsync(ct));
        using var ready = await http.GetAsync("/health/ready", ct);
        Assert.True(ready.Headers.CacheControl?.NoStore);
        Assert.Equal(migrated ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        if (migrated)
        {
            Assert.Equal("application/json", ready.Content.Headers.ContentType?.MediaType);
            var data = await ready.Content.ReadFromJsonAsync<Dictionary<string, string>>(ct);
            Assert.Equal(ApiReadiness.Revision, data!["revision"]);
        }
        foreach (var path in new[] { "/health/typo", "/graphql/unknown", "/Account/missing" })
        {
            using var response = await http.GetAsync(path, ct);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        Assert.False(await http.GetFromJsonAsync<bool>("/Account/IsAuthenticated", ct));
        Assert.Equal("shell", await http.GetStringAsync("/ref-tests/example", ct));
    }
}
