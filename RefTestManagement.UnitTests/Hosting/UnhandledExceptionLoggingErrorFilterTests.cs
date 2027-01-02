using Handball.Belgium.RefTestManagement.Api.Graphql;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using HotChocolate;
using HotChocolate.Execution;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public class UnhandledExceptionLoggingErrorFilterTests
{
    [Fact]
    public async Task RequestExecutorCanActivateGraphQlErrorFilters()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services
            .AddGraphQLServer()
            .AddQueryType<SchemaQuery>()
            .AddApplicationService<ILogger<UnhandledExceptionLoggingErrorFilter>>()
            .AddApplicationService<ILogger<ConcurrencyErrorFilter>>()
            .AddErrorFilter<ConcurrencyErrorFilter>()
            .AddErrorFilter<UnhandledExceptionLoggingErrorFilter>();

        await using var provider = services.BuildServiceProvider();
        var executorProvider = provider.GetRequiredService<IRequestExecutorProvider>();

        var executor = await executorProvider.GetExecutorAsync(
            Assert.Single(executorProvider.SchemaNames),
            TestContext.Current.CancellationToken);

        Assert.NotNull(executor);
    }

    [Fact]
    public void UnexpectedErrorsAreRebuiltAndShareOnlyTheServerReference()
    {
        using var capture = new DiagnosticCapture();
        using var factory = LoggerFactory.Create(b => b.AddProvider(capture));
        var filter = new UnhandledExceptionLoggingErrorFilter(
            factory.CreateLogger<UnhandledExceptionLoggingErrorFilter>());
        using var scope = DiagnosticReference.Begin();
        var reference = DiagnosticReference.Current.Value;
        foreach (var input in DiagnosticCapture.SyntheticInputs())
        {
            var fault = ErrorBuilder.New().SetMessage(input).SetCode(input).SetExtension("extra", input)
                .SetException(new InvalidOperationException(input)).Build();
            var handled = filter.OnError(fault);
            Assert.Null(handled.Exception);
            Assert.True(handled.Message == MutationErrorHandling.GenericFailure);
            Assert.True(handled.Extensions is null or { Count: 0 });
        }

        Assert.False(capture.Leaked);
        Assert.Equal(DiagnosticCapture.SyntheticInputs().Count(), capture.Entries.Length);
        Assert.All(capture.Entries, entry =>
        {
            Assert.Null(entry.Exception);
            Assert.Equal(93802, entry.Id.Id);
            Assert.True(Equals("REQUEST_FAILED", entry.Fields["Code"]));
            Assert.True(Equals("GraphQL", entry.Fields["Operation"]));
            Assert.True(Equals(reference, entry.Fields["Reference"]));
        });
    }

    public sealed class SchemaQuery
    {
        public string Value() => "value";
    }
}

public class MutationErrorHandlingTests
{
    [Fact]
    public void GetUserSafeMessage_PreservesDeliberateValidationMessages()
    {
        const string expected = "A rejection reason is required.";
        var exception = new RefTestValidationException(expected);

        Assert.Equal(expected, MutationErrorHandling.GetUserSafeMessage(exception));
    }

    [Fact]
    public void GetUserSafeMessage_UsesStableMessageForUnexpectedExceptionText()
    {
        const string sentinel = "Sensitive SQL: SELECT * FROM dbo.Users WHERE email = 'john.doe@example.com';";
        var exception = new InvalidOperationException(sentinel);

        var message = MutationErrorHandling.GetUserSafeMessage(exception);

        Assert.Equal(MutationErrorHandling.GenericFailure, message);
        Assert.DoesNotContain(sentinel, message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownValidationTextNeverReachesTheParticipant()
    {
        foreach (var failure in new Exception[]
                 {
                     new ArgumentException(DiagnosticCapture.Marker),
                     new RefTestValidationException(DiagnosticCapture.Marker),
                     new HostileValidation()
                 })
            Assert.True(MutationErrorHandling.GetUserSafeMessage(failure) == MutationErrorHandling.GenericFailure);
    }

    private sealed class HostileValidation() : RefTestValidationException(DiagnosticCapture.Marker)
    {
        public override string Message => throw new InvalidOperationException();
    }

    [Fact]
    public void GetUserSafeMessage_UsesNotFoundMessageForNotFoundExceptions()
    {
        var exception = new RefTestNotFoundException(Guid.NewGuid());

        Assert.Equal(MutationErrorHandling.NotFoundFailure, MutationErrorHandling.GetUserSafeMessage(exception));
    }
}
