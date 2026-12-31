using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;

/// <summary>Echo the reviewed defaults and their revision. Older clients may omit the entire echo.</summary>
public sealed record ExpectedPublicationDefaultsInput(PublicationMode Score, PublicationMode Review, int Revision);

/// <summary>Only the two rules are configurable. The server owns provenance and all release facts.</summary>
public sealed record RefTestPublicationInput(PublicationMode Score, PublicationMode Review)
{
    internal static PublicationReview ToReview(ExpectedPublicationDefaultsInput? expected, RefTestPublicationInput? custom) =>
        new(expected is null ? null : new PublicationRules(expected.Score, expected.Review), expected?.Revision,
            custom is null ? null : new PublicationRules(custom.Score, custom.Review));
}
