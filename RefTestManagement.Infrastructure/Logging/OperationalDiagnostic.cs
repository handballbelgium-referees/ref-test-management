using System.Data.Common;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Logging;

/// <summary>Values group by event family. Neither numeric values nor exception types are output.</summary>
public enum DiagnosticCode
{
    StartupFailed = 9380100,
    ConfigInvalid,
    DependencyUnavailable,
    DependencyTimeout,
    Unexpected,

    RequestFailed = 9380200,
    ValidationRefused,
    ConcurrencyConflict,
    PersistenceFailed,
    WriteUnconfirmed,

    IdentityUnavailable = 9380300,
    PermissionCheckFailed,
    SessionUnavailable,
    SubscriptionFailed,

    MailRejected = 9380400,
    MailFailed,
    DispatchUncertain,
    ReportReissueRequired,
    DeliveryObsolete,
    ResultIncomplete,

    PayloadInvalid = 9380500,
    ReportUnbound,
    ResultUnbound,
    HandlerUnavailable,
    LeaseExhausted,
    JobFailed,
    JobCancelled,
    JobSuperseded,
    LegacyReview,

    VerificationFailed = 9380600,
    ExportFailed,
    ExportLimit,
    PrivacyProcessingFailed,
    PrivacyReviewRequired,
    RetentionFailed,

    LogoUnavailable = 9380700,
    QuestionsUnavailable,
    ScoringUnavailable,
    CleanupFailed,
}

public enum DiagnosticOperation
{
    Runtime, Startup, Configuration, Database, Migration, Request, GraphQL, Mutation,
    Creation, Session, Approval, Reset, Deletion, Invitation, Results, Report, Email,
    Identity, Permission, TokenRefresh, Subscription, Redis, Job, Queue, Expiration,
    Verification, Export, Withdrawal, Privacy, Retention, Cleanup, Logo, Questions, Scoring,
    MailBaseUrl, MailLogoBaseUrl, MailBrevoApiUrl, MailApplicationOrigin, MailLogoOrigin, MailTrust
}

public enum DiagnosticOutcome
{
    Failed, Refused, Unconfirmed, RetryPending, Terminal, Cancelled, Superseded,
    Deferred, Quarantined, ReviewRequired, Unavailable, Conflict, Skipped, Completed, Accepted
}

/// <summary>Closed projection shared by trusted producers. Independent of delivery and retry decisions.</summary>
public sealed class OperationalDiagnostic
{
    private OperationalDiagnostic(DiagnosticCode code, DiagnosticOperation operation, DiagnosticOutcome outcome,
        DiagnosticReference reference, JobType? kind, int? attempt, int? limit, int? status, int? count, int? durationMs)
    {
        Code = Enum.IsDefined(code) ? code : DiagnosticCode.Unexpected;
        Operation = Enum.IsDefined(operation) ? operation : DiagnosticOperation.Runtime;
        Outcome = Enum.IsDefined(outcome) ? outcome : DiagnosticOutcome.Failed;
        Reference = reference;
        Kind = kind is { } known && Enum.IsDefined(known) ? kind : null;
        Attempt = attempt is >= 0 and <= 1_000_000 ? attempt : null;
        Limit = limit is >= 1 and <= 1_000_000 ? limit : null;
        Status = status is >= 100 and <= 599 ? status : null;
        Count = count is >= 0 ? count : null;
        DurationMs = durationMs is >= 0 and <= 86_400_000 ? durationMs : null;
    }

    public DiagnosticCode Code { get; }
    public int EventId => (int)Code / 100;
    public string Name => NameOf(Code);
    public DiagnosticOperation Operation { get; }
    public DiagnosticOutcome Outcome { get; }
    public DiagnosticReference Reference { get; }
    public JobType? Kind { get; }
    public int? Attempt { get; }
    public int? Limit { get; }
    public int? Status { get; }
    public int? Count { get; }
    public int? DurationMs { get; }

    public static string NameOf(DiagnosticCode code) =>
        JsonNamingPolicy.SnakeCaseUpper.ConvertName(Enum.IsDefined(code) ? code.ToString() : nameof(DiagnosticCode.Unexpected));

    public static void Write(ILogger? logger, DiagnosticCode code, DiagnosticOperation operation,
        DiagnosticOutcome outcome = DiagnosticOutcome.Failed, LogLevel level = LogLevel.Error,
        JobType? kind = null, int? attempt = null, int? limit = null, int? status = null, int? count = null,
        int? durationMs = null, DiagnosticReference? reference = null)
    {
        if (logger is null)
            return;

        try
        {
            var diagnostic = new OperationalDiagnostic(code, operation, outcome,
                reference ?? DiagnosticReference.Current, kind, attempt, limit, status, count, durationMs);
            DiagnosticEvents.Emit(logger, level is >= LogLevel.Trace and <= LogLevel.Critical ? level : LogLevel.Error, diagnostic);
        }
        catch (Exception)
        {
            // Diagnostics must never turn a committed write or accepted send into a retry.
        }
    }

    /// <summary>Inspect types only. Ambiguous or truncated graphs keep the caller's boundary-specific code.</summary>
    public static DiagnosticCode Classify(Exception? error, DiagnosticCode fallback)
    {
        if (!Enum.IsDefined(fallback))
            fallback = DiagnosticCode.Unexpected;
        if (error is null)
            return fallback;

        const int nodeLimit = 8;
        var pending = new Queue<(Exception Error, int Level)>();
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance) { error };
        pending.Enqueue((error, 1));
        DiagnosticCode? found = null;
        while (pending.TryDequeue(out var item))
        {
            var known = item.Error switch
            {
                DbUpdateConcurrencyException => DiagnosticCode.ConcurrencyConflict,
                DbUpdateException or DbException => DiagnosticCode.PersistenceFailed,
                TimeoutException => DiagnosticCode.DependencyTimeout,
                _ => (DiagnosticCode?)null
            };
            if (known.HasValue)
            {
                if (found.HasValue && found != known)
                    return fallback;
                found = known;
                continue;
            }

            if (item.Error is AggregateException aggregate)
            {
                var children = aggregate.InnerExceptions;
                if (children.Count > nodeLimit || children.Count == 0)
                    return fallback;
                foreach (var child in children)
                    if (!Add(child, item.Level))
                        return fallback;
            }
            else if (item.Error.InnerException is not { } inner || !Add(inner, item.Level))
                return fallback;
        }

        return found ?? fallback;

        bool Add(Exception child, int level)
        {
            if (!seen.Add(child))
                return true;
            if (level >= 4 || seen.Count > nodeLimit)
                return false;
            pending.Enqueue((child, level + 1));
            return true;
        }
    }
}

internal static partial class DiagnosticEvents
{
    private const string Template = "code={Code} operation={Operation} outcome={Outcome} ref={Reference} " +
        "kind={Kind} attempt={Attempt} limit={Limit} status={Status} count={Count} durationMs={DurationMs}";

    private delegate void Writer(ILogger logger, LogLevel level, string code, string operation, string outcome,
        string reference, string? kind, int? attempt, int? limit, int? status, int? count, int? durationMs);

    internal static void Emit(ILogger logger, LogLevel level, OperationalDiagnostic value)
    {
        Writer write = value.EventId switch
        {
            93801 => Runtime,
            93802 => Request,
            93803 => Access,
            93804 => Delivery,
            93805 => Jobs,
            93806 => Privacy,
            93807 => Integrations,
            _ => Runtime
        };
        write(logger, level, value.Name, value.Operation.ToString(), value.Outcome.ToString(), value.Reference.Value,
            value.Kind?.ToString(), value.Attempt, value.Limit, value.Status, value.Count, value.DurationMs);
    }

    [LoggerMessage(EventId = 93801, Message = "category=runtime " + Template)]
    private static partial void Runtime(ILogger logger, LogLevel level, string code, string operation, string outcome,
        string reference, string? kind, int? attempt, int? limit, int? status, int? count, int? durationMs);

    [LoggerMessage(EventId = 93802, Message = "category=request " + Template)]
    private static partial void Request(ILogger logger, LogLevel level, string code, string operation, string outcome,
        string reference, string? kind, int? attempt, int? limit, int? status, int? count, int? durationMs);

    [LoggerMessage(EventId = 93803, Message = "category=access " + Template)]
    private static partial void Access(ILogger logger, LogLevel level, string code, string operation, string outcome,
        string reference, string? kind, int? attempt, int? limit, int? status, int? count, int? durationMs);

    [LoggerMessage(EventId = 93804, Message = "category=delivery " + Template)]
    private static partial void Delivery(ILogger logger, LogLevel level, string code, string operation, string outcome,
        string reference, string? kind, int? attempt, int? limit, int? status, int? count, int? durationMs);

    [LoggerMessage(EventId = 93805, Message = "category=jobs " + Template)]
    private static partial void Jobs(ILogger logger, LogLevel level, string code, string operation, string outcome,
        string reference, string? kind, int? attempt, int? limit, int? status, int? count, int? durationMs);

    [LoggerMessage(EventId = 93806, Message = "category=privacy " + Template)]
    private static partial void Privacy(ILogger logger, LogLevel level, string code, string operation, string outcome,
        string reference, string? kind, int? attempt, int? limit, int? status, int? count, int? durationMs);

    [LoggerMessage(EventId = 93807, Message = "category=integrations " + Template)]
    private static partial void Integrations(ILogger logger, LogLevel level, string code, string operation, string outcome,
        string reference, string? kind, int? attempt, int? limit, int? status, int? count, int? durationMs);
}
