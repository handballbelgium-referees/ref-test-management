using Handball.Belgium.RefTestManagement.Infrastructure.Logging;

namespace Handball.Belgium.RefTestManagement.Infrastructure.IhfRules;

/// <summary>
/// Measure sends inside the resilience pipeline. The generated GraphQL client shares
/// its HttpClient between operations, so mark only the async flow invoking calculateScore.
/// </summary>
internal sealed class ScoringAttemptHandler : DelegatingHandler
{
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private sealed class Invocation
    {
        public bool Redirected { get; set; }
    }

    private static readonly AsyncLocal<Invocation?> Scoring = new();
    internal static bool IsScoring => Scoring.Value is not null;

    internal static async Task<T> InvokeAsync<T>(Func<Task<T>> execute)
    {
        var previous = Scoring.Value;
        var invocation = new Invocation();
        Scoring.Value = invocation;
        ScoringDiagnostics.Record("invocation");
        try
        {
            // The generated client may convert a handler exception into a GraphQL
            // error result. Retain the transport classification in this invocation.
            var result = await execute();
            if (invocation.Redirected) throw new ScoringRedirectException();
            return result;
        }
        catch (Exception ex) when (invocation.Redirected && ex is not ScoringRedirectException)
        {
            throw new ScoringRedirectException();
        }
        finally
        {
            Scoring.Value = previous;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (Scoring.Value is not { } invocation) return await base.SendAsync(request, ct);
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
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                invocation.Redirected = true;
                response.Dispose();
                throw new ScoringRedirectException();
            }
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
