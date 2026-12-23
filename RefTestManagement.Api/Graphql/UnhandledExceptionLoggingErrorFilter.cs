using Handball.Belgium.RefTestManagement.Application.Abstractions;
using HotChocolate;
using HotChocolate.Execution;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;

namespace Handball.Belgium.RefTestManagement.Api.Graphql;

/// <summary>
/// Logs the real exception behind a GraphQL error before HotChocolate masks it in the client response.
/// </summary>
public sealed class UnhandledExceptionLoggingErrorFilter(
    ILogger<UnhandledExceptionLoggingErrorFilter> logger,
    IHttpContextAccessor httpContextAccessor) : IErrorFilter
{
    public IError OnError(IError error)
    {
        if (error.Exception is not null)
            logger.LogError(
                LogRedaction.MaskEmails(error.Exception),
                "Unhandled GraphQL resolver exception at path {Path}; correlationId={CorrelationId}",
                error.Path?.ToString() ?? "(none)",
                httpContextAccessor.HttpContext?.TraceIdentifier ?? "(none)");

        // Keep service details out of the result. Consumers still need to distinguish
        // a temporarily unavailable question bank from a missing assessment.
        if (error.Exception is RulesQuestionsUnavailableException && error.Code is null &&
            error.Path?.ToList() is ["refTest", "questions"])
            return ErrorBuilder.FromError(error)
                .SetMessage("Questions are temporarily unavailable.")
                .SetCode("QUESTIONS_UNAVAILABLE")
                .SetException(null)
                .Build();

        return error;
    }
}
