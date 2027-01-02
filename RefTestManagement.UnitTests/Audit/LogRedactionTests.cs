using System.Reflection;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Prove that progress events cannot accept a job identifier or free-form diagnostic.</summary>
public sealed class LogRedactionTests
{
    [Fact]
    public void PublicProgressMethodsAcceptOnlyClosedInputs()
    {
        var methods = typeof(ServiceLoggerMessages).GetMethods(
            BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly);
        Assert.NotEmpty(methods);
        foreach (var method in methods)
        {
            foreach (var parameter in method.GetParameters())
            {
                var type = parameter.ParameterType;
                Assert.True(type == typeof(ILogger) || type == typeof(JobType) || type == typeof(int) ||
                            (type == typeof(string) && parameter.Name is "serviceName" or "resourceType"));
            }
        }

        using var capture = new DiagnosticCapture();
        foreach (var input in DiagnosticCapture.SyntheticInputs().Append("BackgroundJobService ").Append("Jobs\n"))
        {
            ServiceLoggerMessages.LogServiceStarting(capture, input);
            ServiceLoggerMessages.LogServiceStopping(capture, input);
            ServiceLoggerMessages.LogCleanupStarting(capture, input, 7);
            ServiceLoggerMessages.LogCleanupCompleted(capture, input, 1);
            ServiceLoggerMessages.LogCleanupBatchLimitReached(capture, input, 10);
        }

        ServiceLoggerMessages.LogJobCompleted(capture, (JobType)999);
        ServiceLoggerMessages.LogJobEnqueued(capture, (JobType)999);
        ServiceLoggerMessages.LogProcessingJob(capture, (JobType)999, 1, 2);
        ServiceLoggerMessages.LogProcessingJob(capture, JobType.ResultEmail, -1, 2);
        ServiceLoggerMessages.LogProcessingJob(capture, JobType.ResultEmail, 1, int.MaxValue);
        ServiceLoggerMessages.LogJobsFound(capture, -1);
        Assert.Empty(capture.Entries);
    }

    [Fact]
    public void JobProgressUsesOnlyKindAndBoundedAttemptFacts()
    {
        using var capture = new DiagnosticCapture();
        ServiceLoggerMessages.LogJobEnqueued(capture, JobType.ResultEmail);
        ServiceLoggerMessages.LogProcessingJob(capture, JobType.ResultEmail, 2, 3);
        ServiceLoggerMessages.LogJobCompleted(capture, JobType.ResultEmail);
        Assert.False(capture.Leaked);
        Assert.Equal(3, capture.Entries.Length);
        Assert.All(capture.Entries, entry =>
        {
            Assert.Null(entry.Exception);
            Assert.Empty(entry.Scopes);
            Assert.True(entry.Fields["jobType"] is JobType.ResultEmail or "ResultEmail");
            Assert.All(entry.Fields.Keys, key =>
                Assert.True(key is "{OriginalFormat}" or "jobType" or "attempt" or "maxAttempts"));
        });
        var progress = capture.Entries[1];
        Assert.Equal(2, progress.Fields["attempt"]);
        Assert.Equal(3, progress.Fields["maxAttempts"]);
        Assert.Equal("Processing job of type {jobType} (attempt {attempt}/{maxAttempts})", progress.Fields["{OriginalFormat}"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ThrowingProgressLoggerCannotInterruptTheWorker(bool failAtCheck)
    {
        var logger = new FailingLogger(failAtCheck);
        ServiceLoggerMessages.LogServiceStarting(logger, "BackgroundJobService");
        ServiceLoggerMessages.LogJobsFound(logger, 1);
        ServiceLoggerMessages.LogJobEnqueued(logger, JobType.ResultEmail);
        ServiceLoggerMessages.LogProcessingJob(logger, JobType.ResultEmail, 1, 3);
        ServiceLoggerMessages.LogJobCompleted(logger, JobType.ResultEmail);
        ServiceLoggerMessages.LogCleanupCompleted(logger, "Jobs", 5);
        ServiceLoggerMessages.LogServiceStopping(logger, "BackgroundJobService");
        Assert.Equal(7, logger.Failures);
    }

    private sealed class FailingLogger(bool failAtCheck) : ILogger
    {
        public int Failures { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => !failAtCheck || Fail();

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Fail();

        private bool Fail()
        {
            Failures++;
            throw new InvalidOperationException(DiagnosticCapture.Marker);
        }
    }
}
