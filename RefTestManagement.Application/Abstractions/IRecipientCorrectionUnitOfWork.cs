using Handball.Belgium.RefTestManagement.Application.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.Abstractions;

/// <summary>Isolated transaction for details, privacy work, invitation retirement and audit evidence.</summary>
public interface IRecipientCorrectionUnitOfWork
{
    Task<RecipientCorrectionResult> ExecuteAsync(RecipientCorrection command, CancellationToken cancellationToken);
}
