using System.Text.Json;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTemplates;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class TemplateLifecycleTests
{
    private static readonly DateTime Start = new(2031, 1, 1, 8, 0, 0, DateTimeKind.Utc);

    private static ReusableExamConfiguration Fixed(int minutes = 30) =>
        new(new(ExamQuestionSelection.Fixed, 2, ["002", "001"]), minutes, InvitationMode.Scheduled, true);

    [Fact]
    public void NamesShareAnActiveKeyAcrossCaseWhitespaceAndUnicodeComposition()
    {
        var first = RefTestTemplate.Create("  E\u0301lite  ", Fixed(), Start);
        var second = RefTestTemplate.Create("élitE", Fixed(), Start);
        var other = RefTestTemplate.Create("Elite", Fixed(), Start);

        Assert.NotEqual(Guid.Empty, first.Id);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal("Élite", first.Name);
        Assert.Equal("ÉLITE", first.SearchName);
        Assert.Equal(first.SearchName, RefTestTemplate.NormalizeSearch("  éLite "));
        Assert.Equal(first.NameKey, second.NameKey);
        Assert.NotEqual(first.NameKey, other.NameKey);
        Assert.Equal(RefTestTemplate.NameKeyLength, first.NameKey.Length);
        Assert.Equal(Start, first.CreatedAtUtc);
        Assert.Equal(Start, first.UpdatedAtUtc);
        Assert.Null(first.RetiredAtUtc);
        Assert.Equal(1L, first.Version);
        CheckEvent<RefTestTemplateCreatedEvent>(first, "RefTestTemplateCreated",
            "Name", "Questions", "Duration", "Invitations", "Results", "Scoring", "Publication");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \u00a0 ")]
    [InlineData("\tEvening")]
    [InlineData("Evening\n")]
    [InlineData("A\0B")]
    public void InvalidNamesFailBeforeCreationOrUpdate(string invalid)
    {
        Assert.Throws<ArgumentException>(() => RefTestTemplate.Create(invalid, Fixed(), Start));
        var template = RefTestTemplate.Create("Morning", Fixed(), Start);
        template.ClearDomainEvents();
        Assert.Throws<ArgumentException>(() => template.Update(invalid, Fixed(45), Start.AddHours(1)));
        Assert.Equal("Morning", template.Name);
        Assert.Equal(Fixed(), template.Configuration);
        Assert.Equal(1L, template.Version);
        Assert.Empty(template.DomainEvents);
    }

    [Fact]
    public void LengthAppliesToTheTrimmedCanonicalLabel()
    {
        var maximum = new string('A', 99) + "e\u0301";
        var template = RefTestTemplate.Create($" {maximum} ", Fixed(), Start);
        Assert.Equal(100, template.Name.Length);
        Assert.Throws<ArgumentException>(() => RefTestTemplate.Create(maximum + "X", Fixed(), Start));
    }

    [Fact]
    public void EqualChoicesAreANoOpWhileDisplayOnlyRenamesAreAudited()
    {
        var template = RefTestTemplate.Create("Élite", Fixed(), Start);
        var key = template.NameKey;
        template.ClearDomainEvents();
        Assert.False(template.Update("  E\u0301lite ", Fixed(), Start.AddMinutes(1)));
        Assert.Empty(template.DomainEvents);
        Assert.Equal(Start, template.UpdatedAtUtc);
        Assert.Equal(1L, template.Version);
        Assert.True(template.Update("ÉLITE", Fixed(), Start.AddMinutes(2)));
        Assert.Equal("ÉLITE", template.Name);
        Assert.Equal(key, template.NameKey);
        Assert.Equal(2L, template.Version);
        CheckEvent<RefTestTemplateUpdatedEvent>(template, "RefTestTemplateUpdated", "Name");
    }

    [Fact]
    public void ReplacingChoicesDoesNotChangeTheEarlierDraftOrExposeValuesThroughAudit()
    {
        var template = RefTestTemplate.Create("Original", Fixed(), Start);
        var earlier = template.ForDraft();
        template.ClearDomainEvents();
        var updated = new ReusableExamConfiguration(new(ExamQuestionSelection.RandomPerParticipant, 5),
            45, InvitationMode.Disabled, false, new(71, 1, -1, 0, false, false),
            new(PublicationMode.Immediate, PublicationMode.Manual));
        Assert.True(template.Update("Replacement", updated, Start.AddMinutes(7)));
        Assert.Equal(Start, template.CreatedAtUtc);
        Assert.Equal(Start.AddMinutes(7), template.UpdatedAtUtc);
        Assert.Equal(2L, template.Version);
        Assert.Equal(Fixed(), earlier);
        Assert.Equal(updated, template.ForDraft());
        CheckEvent<RefTestTemplateUpdatedEvent>(template, "RefTestTemplateUpdated",
            "Name", "Questions", "Duration", "Invitations", "Results", "Scoring", "Publication");

        template.ClearDomainEvents();
        Assert.False(template.Update("Replacement", updated, Start.AddMinutes(8)));
        Assert.Empty(template.DomainEvents);
        Assert.Equal(2L, template.Version);
    }

    [Fact]
    public void RetirementBlocksNewDraftsAndChangesButReleasesTheName()
    {
        var template = RefTestTemplate.Create("Final", Fixed(), Start);
        var earlier = template.ForDraft();
        var activeKey = template.NameKey;
        template.ClearDomainEvents();
        Assert.True(template.Retire(Start.AddHours(2)));
        Assert.Equal(Start.AddHours(2), template.RetiredAtUtc);
        Assert.Equal(template.RetiredAtUtc, template.UpdatedAtUtc);
        Assert.Equal(2L, template.Version);
        Assert.False(template.Retire(Start.AddHours(3)));
        Assert.Throws<InvalidOperationException>(() => template.ForDraft());
        Assert.Throws<InvalidOperationException>(() => template.Update("Other", Fixed(), Start.AddHours(3)));
        Assert.Equal(Fixed(), earlier);
        CheckEvent<RefTestTemplateRetiredEvent>(template, "RefTestTemplateRetired", "Retirement");

        var replacement = RefTestTemplate.Create("FINAL", Fixed(45), Start.AddHours(3));
        Assert.Equal(activeKey, replacement.NameKey);
        Assert.NotEqual(template.NameKey, replacement.NameKey);
        replacement.Retire(Start.AddHours(4));
        Assert.NotEqual(template.NameKey, replacement.NameKey);
    }

    [Fact]
    public void MissingValuesAndAmbiguousTimesCannotAdvanceARevision()
    {
        var local = DateTime.SpecifyKind(Start, DateTimeKind.Unspecified);
        Assert.Throws<ArgumentException>(() => RefTestTemplate.Create("Exam", Fixed(), local));
        var template = RefTestTemplate.Create("Exam", Fixed(), Start);
        template.ClearDomainEvents();
        Assert.Throws<ArgumentNullException>(() => template.Update("Exam", null!, Start));
        Assert.Throws<ArgumentException>(() => template.Update("Exam", Fixed(60), local));
        Assert.Throws<ArgumentException>(() => template.Retire(local));
        Assert.Empty(template.DomainEvents);
        Assert.Equal(1L, template.Version);
        Assert.Null(template.RetiredAtUtc);
    }

    private static void CheckEvent<T>(RefTestTemplate template, string action, params string[] fields)
        where T : RefTestTemplateEvent
    {
        var change = Assert.IsType<T>(Assert.Single(template.DomainEvents));
        Assert.Equal(template.UpdatedAtUtc, change.OccurredAt);
        Assert.Equal(action, change.ActionName);
        Assert.Equal(JsonSerializer.Serialize(new { TemplateId = template.Id, Revision = template.Version, Fields = fields }),
            JsonSerializer.Serialize(change.GetChanges()));
    }
}
