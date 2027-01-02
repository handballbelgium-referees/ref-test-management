using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class OperationalDiagnosticsTests
{
    // Independent of the catalog. A new code requires an intentional family and capture assertion.
    private static readonly (int Id, string Category, string Codes)[] Families =
    [
        (93801, "runtime", "STARTUP_FAILED CONFIG_INVALID DEPENDENCY_UNAVAILABLE DEPENDENCY_TIMEOUT UNEXPECTED"),
        (93802, "request", "REQUEST_FAILED VALIDATION_REFUSED CONCURRENCY_CONFLICT PERSISTENCE_FAILED WRITE_UNCONFIRMED"),
        (93803, "access", "IDENTITY_UNAVAILABLE PERMISSION_CHECK_FAILED SESSION_UNAVAILABLE SUBSCRIPTION_FAILED"),
        (93804, "delivery", "MAIL_REJECTED MAIL_FAILED DISPATCH_UNCERTAIN REPORT_REISSUE_REQUIRED DELIVERY_OBSOLETE RESULT_INCOMPLETE"),
        (93805, "jobs", "PAYLOAD_INVALID REPORT_UNBOUND RESULT_UNBOUND HANDLER_UNAVAILABLE LEASE_EXHAUSTED JOB_FAILED JOB_CANCELLED JOB_SUPERSEDED LEGACY_REVIEW"),
        (93806, "privacy", "VERIFICATION_FAILED EXPORT_FAILED EXPORT_LIMIT PRIVACY_PROCESSING_FAILED PRIVACY_REVIEW_REQUIRED RETENTION_FAILED"),
        (93807, "integrations", "LOGO_UNAVAILABLE QUESTIONS_UNAVAILABLE SCORING_UNAVAILABLE CLEANUP_FAILED"),
    ];

    [Fact]
    public void EveryEventIsClosedAndRenderedFromTrustedFields()
    {
        var codes = Enum.GetValues<DiagnosticCode>().ToDictionary(OperationalDiagnostic.NameOf);
        Assert.Equal(codes.Count, Families.Sum(f => f.Codes.Split(' ').Length));
        using var scope = DiagnosticReference.Begin();
        var reference = DiagnosticReference.Current.Value;
        Assert.True(Guid.TryParseExact(reference, "N", out _));
        foreach (var (id, category, names) in Families)
        foreach (var name in names.Split(' '))
        {
            Assert.True(codes.Remove(name, out var code));
            using var log = new DiagnosticCapture();
            OperationalDiagnostic.Write(log, code, DiagnosticOperation.Job, DiagnosticOutcome.RetryPending,
                LogLevel.Warning, JobType.ResultEmail, 2, 3, 429, 4, 125);
            Assert.False(log.Leaked);
            var entry = Assert.Single(log.Entries);
            Assert.Equal(id, entry.Id.Id);
            Assert.Equal(LogLevel.Warning, entry.Level);
            Assert.Null(entry.Exception);
            Assert.Empty(entry.Scopes);
            Assert.True(entry.Rendered.Contains($"category={category} code={name}", StringComparison.Ordinal));
            Assert.True(entry.Fields["{OriginalFormat}"] is string template && template.StartsWith($"category={category} code={{Code}}", StringComparison.Ordinal));
            Assert.Equal(11, entry.Fields.Count);
            Assert.True(Equals(name, entry.Fields["Code"]));
            Assert.True(Equals(reference, entry.Fields["Reference"]));
            Assert.True(Equals("Job", entry.Fields["Operation"]));
            Assert.True(Equals("RetryPending", entry.Fields["Outcome"]));
            Assert.True(Equals("ResultEmail", entry.Fields["Kind"]));
            Assert.Equal(2, entry.Fields["Attempt"]);
            Assert.Equal(3, entry.Fields["Limit"]);
            Assert.Equal(429, entry.Fields["Status"]);
            Assert.Equal(4, entry.Fields["Count"]);
            Assert.Equal(125, entry.Fields["DurationMs"]);
            Assert.False(JobDiagnosticCode.IsKnown(name + DiagnosticCapture.Marker));
        }
        Assert.Empty(codes);
    }

    [Fact]
    public void EachJobCodeIsCanonicalAndLookalikesAreRejected()
    {
        var expected = new HashSet<string>(StringComparer.Ordinal)
        {
            "DEPENDENCY_UNAVAILABLE", "DEPENDENCY_TIMEOUT", "CONCURRENCY_CONFLICT", "PERSISTENCE_FAILED",
            "WRITE_UNCONFIRMED", "MAIL_REJECTED", "MAIL_FAILED", "DISPATCH_UNCERTAIN",
            "REPORT_REISSUE_REQUIRED", "DELIVERY_OBSOLETE", "RESULT_INCOMPLETE", "PAYLOAD_INVALID",
            "REPORT_UNBOUND", "RESULT_UNBOUND", "HANDLER_UNAVAILABLE", "LEASE_EXHAUSTED",
            "JOB_FAILED", "JOB_CANCELLED", "JOB_SUPERSEDED", "LEGACY_REVIEW",
            "VERIFICATION_FAILED", "EXPORT_FAILED", "EXPORT_LIMIT", "PRIVACY_PROCESSING_FAILED",
            "PRIVACY_REVIEW_REQUIRED", "RETENTION_FAILED", "QUESTIONS_UNAVAILABLE", "SCORING_UNAVAILABLE",
            "CLEANUP_FAILED",
        };
        foreach (var field in typeof(JobDiagnosticCode).GetFields())
        {
            var code = Assert.IsType<string>(field.GetRawConstantValue());
            Assert.True(expected.Remove(code));
            Assert.True(JobDiagnosticCode.IsKnown(code));
            Assert.Equal(code, JobDiagnosticCode.Normalize(code));
            foreach (var other in new[] { code + " ", " " + code, code.ToLowerInvariant(), code + "\0", code + "\n" })
                Assert.False(JobDiagnosticCode.IsKnown(other));
        }
        Assert.Empty(expected);
        Assert.False(JobDiagnosticCode.IsKnown(null));
        Assert.False(JobDiagnosticCode.IsKnown("PLAUSIBLE_CODE"));
        foreach (var input in DiagnosticCapture.SyntheticInputs())
        {
            Assert.False(JobDiagnosticCode.IsKnown(input));
            Assert.True(JobDiagnosticCode.Normalize(input, input) == JobDiagnosticCode.JobFailed);
            Assert.True(JobDiagnosticCode.Normalize(input, JobDiagnosticCode.JobCancelled) == JobDiagnosticCode.JobCancelled);
        }
    }

    [Fact]
    public void OutOfRangeFactsNeverReachStructuredState()
    {
        using var log = new DiagnosticCapture();
        OperationalDiagnostic.Write(log, (DiagnosticCode)int.MaxValue, (DiagnosticOperation)999, (DiagnosticOutcome)999,
            (LogLevel)999, (JobType)999, -1, int.MaxValue, 600, -1, int.MaxValue);
        var entry = Assert.Single(log.Entries);
        Assert.Equal(93801, entry.Id.Id);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Equal("UNEXPECTED", entry.Fields["Code"]);
        Assert.Equal("Runtime", entry.Fields["Operation"]);
        Assert.Equal("Failed", entry.Fields["Outcome"]);
        foreach (var key in new[] { "Kind", "Attempt", "Limit", "Status", "Count", "DurationMs" })
            Assert.Null(entry.Fields[key]);
        foreach (var status in new[] { 99, 100, 599, 600 })
        {
            OperationalDiagnostic.Write(log, DiagnosticCode.MailRejected, DiagnosticOperation.Email, status: status);
            Assert.Equal(status is 100 or 599 ? status : (int?)null, log.Entries[^1].Fields["Status"]);
        }
    }

    [Fact]
    public void ClassificationNeverInspectsContentAndStopsOnMixedOrOversizedGraphs()
    {
        const DiagnosticCode fallback = DiagnosticCode.JobFailed;
        static DiagnosticCode Classify(Exception error) => OperationalDiagnostic.Classify(error, fallback);
        var fault = new TimeoutException(DiagnosticCapture.Marker);
        fault.Data[DiagnosticCapture.Marker] = new DiagnosticCapture.FormatterSpy();
        var wrapper = new Rtm938SentinelException(fault);
        Assert.Equal(DiagnosticCode.DependencyTimeout, Classify(new AggregateException(wrapper, wrapper, fault)));
        Assert.Equal(DiagnosticCode.DependencyTimeout, Classify(new Exception(null, new Exception(null, wrapper))));
        Assert.Equal(fallback, Classify(new Exception(null, new Exception(null, new Exception(null, wrapper)))));
        Assert.Equal(DiagnosticCode.DependencyTimeout, Classify(new AggregateException(Enumerable.Range(0, 7).Select(_ => new TimeoutException()))));
        Assert.Equal(fallback, Classify(new AggregateException(Enumerable.Range(0, 8).Select(_ => new TimeoutException()))));
        Assert.Equal(fallback, Classify(new AggregateException(fault, new DbUpdateException())));
        Assert.Equal(fallback, Classify(new AggregateException(fault, new Rtm938SentinelException(null))));
        Assert.Equal(DiagnosticCode.PersistenceFailed, Classify(new Rtm938SentinelException(new DbUpdateException())));
        Assert.Equal(DiagnosticCode.ConcurrencyConflict, Classify(new Rtm938SentinelException(new DbUpdateConcurrencyException())));
        Assert.Equal(fallback, Classify(new OperationCanceledException()));
        Assert.Equal(DiagnosticCode.Unexpected, OperationalDiagnostic.Classify(null, (DiagnosticCode)0));
        Assert.False(wrapper.Accessed);
    }

    [Fact]
    public async Task ReferencesAreNestedAndIsolatedAcrossParallelAndCancelledWork()
    {
        using var outer = DiagnosticReference.Begin();
        var original = DiagnosticReference.Current;
        var references = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            using var scope = DiagnosticReference.Begin();
            var current = DiagnosticReference.Current;
            await Task.Yield();
            Assert.Same(current, DiagnosticReference.Current);
            Assert.NotSame(original, current);
            return current.Value;
        }));
        Assert.Equal(8, references.Distinct().Count());
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            using var nested = DiagnosticReference.Begin();
            await Task.Yield();
            throw new OperationCanceledException();
        });
        Assert.Same(original, DiagnosticReference.Current);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<DiagnosticReference> child;
        DiagnosticReference retired;
        using (DiagnosticReference.Begin())
        {
            retired = DiagnosticReference.Current;
            child = Task.Run(async () => { await done.Task; return DiagnosticReference.Current; }, TestContext.Current.CancellationToken);
        }
        done.SetResult();
        Assert.NotSame(retired, await child);
        Assert.Same(original, DiagnosticReference.Current);
    }

    [Fact]
    public void DetectorCatchesNonAddressTextAndUnavailableLoggersDoNotEscape()
    {
        using var log = new DiagnosticCapture();
        log.LogWarning("Unsafe fixture {Value}", DiagnosticCapture.Marker);
        Assert.True(log.Leaked);
        OperationalDiagnostic.Write(null, DiagnosticCode.Unexpected, DiagnosticOperation.Runtime);
        OperationalDiagnostic.Write(new BrokenLogger(), DiagnosticCode.Unexpected, DiagnosticOperation.Runtime);
    }

    [Fact]
    public void CaptureRejectsUnknownStateAndMulticastFormattersWithoutInvocation()
    {
        using var capture = new DiagnosticCapture();
        var spy = new DiagnosticCapture.FormatterSpy();
        capture.Log(LogLevel.Error, default, spy, null, spy.Format);
        OperationalDiagnostic.Write(new ComposedLogger(capture, spy), DiagnosticCode.Unexpected, DiagnosticOperation.Runtime);
        Assert.False(spy.Attempted);
        Assert.Equal(2, capture.Entries.Length);
        Assert.All(capture.Entries, entry =>
        {
            Assert.True(entry.Leaked);
            Assert.Empty(entry.Fields);
            Assert.Empty(entry.Rendered);
        });
    }

    private sealed class ComposedLogger(ILogger target, DiagnosticCapture.FormatterSpy spy) : ILogger
    {
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Func<TState, Exception?, string> first = spy.Format;
            target.Log(logLevel, eventId, state, exception, first + formatter);
        }
    }

    private sealed class Rtm938SentinelException(Exception? inner) : Exception(null, inner)
    {
        public bool Accessed { get; private set; }
        private Exception Denied() { Accessed = true; return new InvalidOperationException(); }
        public override string Message => throw Denied();
        public override string StackTrace => throw Denied();
        public override System.Collections.IDictionary Data => throw Denied();
        public override string ToString() => throw Denied();
        public override int GetHashCode() => throw Denied();
    }

    private sealed class BrokenLogger : ILogger
    {
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => throw new InvalidOperationException();
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => throw new InvalidOperationException();
    }
}
