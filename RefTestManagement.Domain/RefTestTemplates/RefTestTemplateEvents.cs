using System.Collections.Immutable;
using Handball.Belgium.RefTestManagement.Domain.Events;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Domain.RefTestTemplates;

/// <summary>Only stable change categories may be included in the staff audit stream.</summary>
public enum TemplateField { Name, Questions, Duration, Invitations, Results, Scoring, Publication, Retirement }

public abstract record RefTestTemplateEvent(Guid TemplateId, long Revision, ImmutableArray<TemplateField> Fields)
    : DomainEventBase
{
    public override object GetChanges() => new { TemplateId, Revision, Fields = Fields.Select(f => f.ToString()).ToArray() };
}

public sealed record RefTestTemplateCreatedEvent(Guid TemplateId, long Revision)
    : RefTestTemplateEvent(TemplateId, Revision, [TemplateField.Name, TemplateField.Questions, TemplateField.Duration,
        TemplateField.Invitations, TemplateField.Results, TemplateField.Scoring, TemplateField.Publication])
{
    public override string ActionName => "RefTestTemplateCreated";
}

public sealed record RefTestTemplateUpdatedEvent(Guid TemplateId, long Revision, ImmutableArray<TemplateField> Fields)
    : RefTestTemplateEvent(TemplateId, Revision, Fields)
{
    public override string ActionName => "RefTestTemplateUpdated";

    internal static ImmutableArray<TemplateField> ChangedFields(bool renamed, ReusableExamConfiguration previous,
        ReusableExamConfiguration current)
    {
        var fields = ImmutableArray.CreateBuilder<TemplateField>();
        if (renamed) fields.Add(TemplateField.Name);
        if (previous.Questions != current.Questions) fields.Add(TemplateField.Questions);
        if (previous.MaxTimeInMinutes != current.MaxTimeInMinutes) fields.Add(TemplateField.Duration);
        if (previous.InvitationMode != current.InvitationMode) fields.Add(TemplateField.Invitations);
        if (previous.SendAutomatedResults != current.SendAutomatedResults) fields.Add(TemplateField.Results);
        if (previous.ScoringOverride != current.ScoringOverride) fields.Add(TemplateField.Scoring);
        if (previous.PublicationOverride != current.PublicationOverride) fields.Add(TemplateField.Publication);
        return fields.ToImmutable();
    }
}

public sealed record RefTestTemplateRetiredEvent(Guid TemplateId, long Revision)
    : RefTestTemplateEvent(TemplateId, Revision, [TemplateField.Retirement])
{
    public override string ActionName => "RefTestTemplateRetired";
}
