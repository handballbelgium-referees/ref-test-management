using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class LocalLogoPackagingTests
{
    [Theory]
    [InlineData("api")]
    [InlineData("worker")]
    public async Task ComposeHostsUseTheTrackedPngWithoutANetworkCall(string host)
    {
        var ct = TestContext.Current.CancellationToken;
        var root = SettingsCatalogDocumentationTests.RepositoryRoot();
        var lines = await File.ReadAllLinesAsync(Path.Combine(root, "compose.local.yaml"), ct);
        var index = Array.IndexOf(lines, $"  {host}:");
        Assert.True(index >= 0);
        var service = lines.Skip(index + 1).TakeWhile(line => string.IsNullOrWhiteSpace(line) ||
            line.StartsWith("    ", StringComparison.Ordinal)).Select(line => line.Trim()).ToArray();
        const string app = "https://localhost:7039";
        Assert.Contains("EmailConfiguration__BaseUrl: " + app, service);
        Assert.Contains("EmailTrust__ApplicationOrigin: " + app, service);
        Assert.Contains("EmailConfiguration__LogoBaseUrl: \"\"", service);
        Assert.Contains("EmailTrust__LogoOrigin: \"\"", service);
        Assert.DoesNotContain(service, line => line.StartsWith("EmailConfiguration__LogoBaseUrl: http"));

        var policy = EmailDestinationPolicy.Validate(app, "", "https://api.brevo.com/v3", app, "", true);
        using var wire = new Offline();
        using var client = new HttpClient(wire);
        var logo = new LogoService(NullLogger<LogoService>.Instance, policy, client);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => logo.GetLogoBytesAsync(new CancellationToken(true)));
        var expected = await File.ReadAllBytesAsync(Path.Combine(root, "RefTestManagement.Ui", "public", "RefTest-logo.png"), ct);
        var actual = await logo.GetLogoBytesAsync(ct);
        Assert.NotEmpty(expected);
        Assert.True(expected.AsSpan().SequenceEqual(actual));
        Assert.Same(actual, await logo.GetLogoBytesAsync(ct));
        Assert.Equal(0, wire.Calls);
    }

    private sealed class Offline : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            throw new InvalidOperationException();
        }
    }
}
