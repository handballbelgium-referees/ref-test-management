using Handball.Belgium.RefTestManagement.Infrastructure.Logging;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Jobs;

/// <summary>
/// A terminal payload or delivery condition. The worker uses the exception type to decide
/// whether to retry and the bounded reason only to describe the outcome.
/// </summary>
public class JobPayloadException : Exception
{
    public DiagnosticCode Reason { get; }

    public JobPayloadException(DiagnosticCode reason = DiagnosticCode.PayloadInvalid)
        : base("The job cannot be processed.")
    {
        Reason = reason switch
        {
            DiagnosticCode.DispatchUncertain or DiagnosticCode.ResultIncomplete or
            DiagnosticCode.DeliveryObsolete or DiagnosticCode.VerificationFailed or
            DiagnosticCode.ExportLimit or DiagnosticCode.ExportFailed or
            DiagnosticCode.PrivacyReviewRequired => reason,
            _ => DiagnosticCode.PayloadInvalid
        };
    }

    // Older callers supply prose, job identifiers or parser exceptions. Discard these inputs
    // completely, even when the message happens to look like a valid code.
    public JobPayloadException(string message) : this() { }
    public JobPayloadException(string message, Exception innerException) : this() { }
}
