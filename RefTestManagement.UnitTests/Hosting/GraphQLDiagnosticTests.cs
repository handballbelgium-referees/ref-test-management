using System.Net.Http.Json;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Api.Graphql;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Hosting;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using HotChocolate;
using HotChocolate.Types;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class GraphQLDiagnosticTests
{
    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public async Task HttpResponseAndConsoleHaveIndependentProjections(string environment)
    {
        var ct = TestContext.Current.CancellationToken;
        using var capture = new DiagnosticCapture();
        var builder = OperationalLogging.CreateApiBuilder(["--environment=" + environment], capture.Stdout, capture.Stderr);
        builder.WebHost.UseTestServer();
        var graphQl = builder.Services.AddGraphQLServer().AddQueryType<Faults>().AddMutationType<TypedMutation>()
            .AddQueryConventions()
            .AddMutationConventions()
            .AddApplicationService<ILogger<ConcurrencyErrorFilter>>()
            .AddApplicationService<ILogger<UnhandledExceptionLoggingErrorFilter>>();
        UnhandledExceptionLoggingErrorFilter.Register(graphQl);
        await using var app = builder.Build();
        OperationalLogging.UseRequestBoundary(app);
        app.MapGraphQL();
        await app.StartAsync(ct);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Input", DiagnosticCapture.Marker);

        async Task<JsonElement> ErrorAsync(string query, object? variables = null)
        {
            using var response = await client.PostAsJsonAsync("/graphql", new { query, variables }, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            Assert.False(DiagnosticCapture.ContainsMarker(body));
            Assert.False(body.Contains("stackTrace", StringComparison.OrdinalIgnoreCase));
            Assert.False(body.Contains("exception", StringComparison.OrdinalIgnoreCase));
            Assert.False(body.Contains("ref=", StringComparison.Ordinal));
            using var json = JsonDocument.Parse(body);
            return Assert.Single(json.RootElement.GetProperty("errors").EnumerateArray()).Clone();
        }

        var error = await ErrorAsync("{ chosenAlias: broken }");
        Assert.Equal(MutationErrorHandling.GenericFailure, error.GetProperty("message").GetString());
        Assert.Equal("chosenAlias", error.GetProperty("path")[0].GetString());
        Assert.True(capture.Error.Contains("code=REQUEST_FAILED", StringComparison.Ordinal));
        var conflict = await ErrorAsync("{ conflict }");
        Assert.Equal("CONCURRENT_MODIFICATION", conflict.GetProperty("extensions").GetProperty("code").GetString());
        Assert.Equal(ConcurrencyErrorFilter.Guidance, conflict.GetProperty("message").GetString());
        var invalid = await ErrorAsync("query Test($input: Int!) { echo(value: $input) }",
            new { input = DiagnosticCapture.Mailbox });
        Assert.True(invalid.TryGetProperty("message", out _));
        var nested = await ErrorAsync("{ nested }");
        Assert.Equal("FEATURE_DISABLED", nested.GetProperty("extensions").GetProperty("code").GetString());
        Assert.Equal(MutationErrorHandling.GenericFailure, nested.GetProperty("message").GetString());
        var unknown = await ErrorAsync("{ " + DiagnosticCapture.Marker + " }");
        Assert.True(unknown.TryGetProperty("locations", out _));
        foreach (var missing in new[] { true, false })
        {
            const string mutation = """
                mutation Check($input: CheckTypedInput!) {
                  checkTyped(input: $input) {
                    errors {
                      __typename
                      ... on RefTestNotFoundError { message }
                      ... on RefTestValidationError { message }
                    }
                  }
                }
                """;
            using var response = await client.PostAsJsonAsync("/graphql",
                new { query = mutation, variables = new { input = new { missing } } }, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            using var json = JsonDocument.Parse(body);
            var typed = Assert.Single(json.RootElement.GetProperty("data").GetProperty("checkTyped")
                .GetProperty("errors").EnumerateArray());
            Assert.Equal(missing ? "RefTestNotFoundError" : "RefTestValidationError",
                typed.GetProperty("__typename").GetString());
            Assert.False(body.Contains(TypedMutation.UnknownId.ToString(), StringComparison.OrdinalIgnoreCase));
            Assert.False(DiagnosticCapture.ContainsMarker(body));
            Assert.True(typed.GetProperty("message").GetString() == (missing
                ? MutationErrorHandling.NotFoundFailure : MutationErrorHandling.GenericFailure));
        }
        await app.StopAsync(ct);
        Assert.False(capture.Leaked);
        Assert.False(capture.Error.Contains("chosenAlias", StringComparison.Ordinal));
        Assert.False(capture.Output.Contains("chosenAlias", StringComparison.Ordinal));
        Assert.Equal(1, capture.Output.Split("code=CONCURRENCY_CONFLICT").Length - 1);
        Assert.False(capture.Error.Contains("code=CONCURRENCY_CONFLICT", StringComparison.Ordinal));
    }

    [Fact]
    public void ConflictAndRosterErrorsLoseAllUnreviewedExtensions()
    {
        using var capture = new DiagnosticCapture();
        using var factory = LoggerFactory.Create(b => b.AddProvider(capture));
        var first = new ConcurrencyErrorFilter(factory.CreateLogger<ConcurrencyErrorFilter>());
        var last = new UnhandledExceptionLoggingErrorFilter(factory.CreateLogger<UnhandledExceptionLoggingErrorFilter>());
        using var scope = DiagnosticReference.Begin();
        var conflict = ErrorBuilder.New().SetMessage(DiagnosticCapture.Marker)
            .SetExtension("hidden", new DiagnosticCapture.FormatterSpy())
            .SetException(new Exception(DiagnosticCapture.Marker, new DbUpdateConcurrencyException(DiagnosticCapture.Marker)))
            .Build();
        var handled = last.OnError(first.OnError(conflict));
        Assert.Null(handled.Exception);
        Assert.Equal(ConcurrencyErrorFilter.ErrorCode, handled.Code);
        Assert.Equal(ConcurrencyErrorFilter.Guidance, handled.Message);
        Assert.False(handled.Extensions?.ContainsKey("hidden"));
        var entry = Assert.Single(capture.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.True(Equals(DiagnosticReference.Current.Value, entry.Fields["Reference"]));
        Assert.True(Equals("CONCURRENCY_CONFLICT", entry.Fields["Code"]));

        var roster = ErrorBuilder.New().SetMessage(DiagnosticCapture.Marker).SetCode(GroupRosterException.ReviewRequired)
            .SetExtension("problems", new Dictionary<string, object>[]
            {
                new() { ["code"] = RosterValidation.Duplicate, ["positions"] = new[] { 0, 1 }, ["extra"] = DiagnosticCapture.Mailbox },
                new() { ["code"] = RosterValidation.InvalidKey, ["positions"] = new[] { int.MaxValue } },
                new() { ["code"] = DiagnosticCapture.Marker, ["positions"] = new[] { 0 } }
            }).Build();
        var safe = last.OnError(first.OnError(roster));
        Assert.Equal(GroupRosterException.ReviewRequired, safe.Code);
        var problem = Assert.Single(Assert.IsType<Dictionary<string, object>[]>(safe.Extensions!["problems"]));
        Assert.Equal(2, problem.Count);
        Assert.Equal(RosterValidation.Duplicate, problem["code"]);
        Assert.Equal([0, 1], Assert.IsType<int[]>(problem["positions"]));
        Assert.False(capture.Leaked);
    }

    public sealed class TypedMutation
    {
        internal static readonly Guid UnknownId = Guid.NewGuid();

        [Error<RefTestNotFoundException>]
        [Error<RefTestValidationException>]
        public string CheckTyped(bool missing)
        {
            if (missing) throw new RefTestNotFoundException(UnknownId);
            throw new RefTestValidationException(DiagnosticCapture.Marker);
        }
    }

    public sealed class Faults
    {
        public string Broken() => throw new AggregateException(new InvalidOperationException(DiagnosticCapture.Mailbox));
        public string Conflict() => throw new DbUpdateConcurrencyException(DiagnosticCapture.Marker);
        public int Echo(int value) => value;
        public string Nested() => throw new GraphQLException(ErrorBuilder.New()
            .SetMessage(DiagnosticCapture.Marker).SetCode("FEATURE_DISABLED")
            .SetExtension("internal", new { secret = DiagnosticCapture.Marker }).Build());
    }
}
