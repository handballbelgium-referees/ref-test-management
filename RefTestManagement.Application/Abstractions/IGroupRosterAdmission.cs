using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;

namespace Handball.Belgium.RefTestManagement.Application.Abstractions;

/// <summary>
/// Optional capability of the unit of work that will persist a new exam. Verify sources now,
/// then refresh live access before the transaction and check sources again inside the write.
/// </summary>
public interface IGroupRosterAdmission
{
    Task PrepareGroupRosterAsync(GroupRosterSelection selection, Func<CancellationToken, Task> reauthorize,
        CancellationToken ct);
}
