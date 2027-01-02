using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.Abstractions;

public interface IPrivacyNoticeAcceptanceUnitOfWork
{
    /// <summary>Resolve the credential before evaluating the choice, including after a lost write.</summary>
    Task<(RefTest Attempt, Guid? Receipt)> AcceptAsync(string credential, Func<RefTest, PrivacyNoticeChoice> validate,
        TimeProvider clock, CancellationToken cancellationToken);
}
