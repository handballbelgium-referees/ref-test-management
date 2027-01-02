using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.RefTests;

public sealed class AcceptPrivacyNoticeHandler(
    IPrivacyNoticeAcceptanceUnitOfWork unitOfWork,
    TimeProvider timeProvider)
{
    public Task<(RefTest Attempt, Guid? Receipt)> HandleAsync(
        string credential, PrivacyNoticeChoice? choice, CancellationToken cancellationToken) =>
        unitOfWork.AcceptAsync(credential, attempt =>
        {
            attempt.EnsureParticipantAccess();
            if (choice == null)
                throw new RefTestValidationException("Please review the current privacy notice before continuing.");
            if (choice.AttemptId != attempt.Id)
                throw new PrivacyNoticeChangedException();
            return choice;
        }, timeProvider, cancellationToken);
}
