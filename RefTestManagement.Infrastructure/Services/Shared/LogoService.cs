using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Services;

public class LogoService(ILogger<LogoService> logger, EmailDestinationPolicy destinations, HttpClient httpClient) : ILogoService
{
    private byte[]? _cachedLogoBytes;

    public async Task<byte[]?> GetLogoBytesAsync(CancellationToken cancellationToken = default)
    {
        if (_cachedLogoBytes != null)
            return _cachedLogoBytes;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _cachedLogoBytes = destinations.Logo is { } url
                ? await httpClient.GetByteArrayAsync(url, cancellationToken)
                : await ReadBundledLogoAsync(cancellationToken);
            return _cachedLogoBytes;
        }
        // A missing logo degrades the document; a cancelled caller must still stop.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            OperationalDiagnostic.Write(logger, DiagnosticCode.LogoUnavailable, DiagnosticOperation.Logo,
                DiagnosticOutcome.Unavailable, LogLevel.Warning,
                status: ex is HttpRequestException { StatusCode: { } status } ? (int)status : null);
            return null;
        }
    }

    private static async Task<byte[]> ReadBundledLogoAsync(CancellationToken cancellationToken)
    {
        using var resource = typeof(LogoService).Assembly.GetManifestResourceStream("RefTest-logo.png")
            ?? throw new InvalidOperationException("The bundled logo is unavailable.");
        using var buffer = new MemoryStream();
        await resource.CopyToAsync(buffer, cancellationToken);
        return buffer.ToArray();
    }

    public async Task<string> GetLogoAsBase64Async(CancellationToken cancellationToken = default)
    {
        var logoBytes = await GetLogoBytesAsync(cancellationToken);
        return logoBytes != null ? Convert.ToBase64String(logoBytes) : string.Empty;
    }
}
