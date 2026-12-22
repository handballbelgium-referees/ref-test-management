using Handball.Belgium.RefTestManagement.Infrastructure.Logging;

namespace Handball.Belgium.RefTestManagement.Infrastructure.IhfRules;

/// <summary>
/// Measure sends inside the resilience pipeline. The generated GraphQL client shares
/// its HttpClient between operations, so mark only the async flow invoking calculateScore.
/// </summary>
internal sealed class ScoringAttemptHandler : DelegatingHandler
{
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly AsyncLocal<bool> Scoring = new();
    internal static bool IsScoring => Scoring.Value;

    internal static async Task<T> InvokeAsync<T>(Func<Task<T>> execute)
    {
        var previous = Scoring.Value;
        Scoring.Value = true;
        ScoringDiagnostics.Record("invocation");
        try
        {
            return await execute();
        }
        finally
        {
            Scoring.Value = previous;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (!IsScoring) return await base.SendAsync(request, ct);
        ScoringDiagnostics.Record("http_attempt");
        try
        {
            var response = await base.SendAsync(request, ct);
            ScoringDiagnostics.Record((int)response.StatusCode switch
            {
                429 => "http_429",
                >= 500 => "http_5xx",
                >= 400 => "http_4xx",
                >= 300 => "http_3xx",
                _ => "http_2xx"
            });
            return response;
        }
        catch (OperationCanceledException)
        {
            ScoringDiagnostics.Record("http_cancelled_or_timeout");
            throw;
        }
        catch (HttpRequestException)
        {
            ScoringDiagnostics.Record("http_transport_error");
            throw;
        }
    }
}
