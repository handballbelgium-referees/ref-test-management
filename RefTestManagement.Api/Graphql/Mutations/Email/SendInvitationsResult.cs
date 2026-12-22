using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Email;

public class SendInvitationsResult
{
    public int TotalRequested { get; set; }
    /// <summary>Legacy count of items queued, not provider acceptance.</summary>
    public int SuccessfullySent { get; set; }
    public int QueuedCount => SuccessfullySent;
    [ID<RefTestDto>]
    public List<Guid> QueuedIds => [.. SentRefTests.Select(x => x.Id)];
    public int Failed { get; set; }
    public List<RefTestDto> SentRefTests { get; set; } = [];
    public List<SendInvitationError> Errors { get; set; } = [];
}

public class SendInvitationError
{
    public string Code => "QUEUE_REJECTED";
    [ID<RefTestDto>]
    public Guid RejectedId => RefTestId;
    public Guid RefTestId { get; set; }
    public User? User { get; set; }
    public string ErrorMessage { get; set; } = string.Empty;
}

