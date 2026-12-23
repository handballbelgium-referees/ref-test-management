using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using HotChocolate.Execution;
using HotChocolate.Types;
using HotChocolate.Types.Relay;
using Microsoft.Extensions.DependencyInjection;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class RefTestRouteIdentityTests
{
    // Keep the UI route fixtures tied to the application's configured ID serializer.
    [Theory]
    [InlineData("00112233-4455-6677-8899-aabbccddeeff", "UmVmVGVzdDozIhEAVUR3ZoiZqrvM3e7_")]
    [InlineData("a4d11111-2222-3333-4444-555555555555", "UmVmVGVzdDoREdGkIiIzM0REVVVVVVVV")]
    [InlineData("fbfbfbfb-fbfb-fbfb-fbfb-fbfbfbfbfbfb", "UmVmVGVzdDr7-_v7-_v7-_v7-_v7-_v7")]
    public async Task LegacyAndCurrentLinksIdentifyTheSameAssessment(string legacy, string expected)
    {
        await using var services = AuthorizationSchemaTests.BuildApiSchemaProvider();
        var provider = services.GetRequiredService<IRequestExecutorProvider>();
        var executor = await provider.GetExecutorAsync(Assert.Single(provider.SchemaNames),
            TestContext.Current.CancellationToken);
        var type = executor.Schema.Types.GetType<ObjectType>("RefTest");
        Assert.Equal(typeof(RefTestDto), type.RuntimeType);
        var serializer = executor.Schema.Services.GetRequiredService<INodeIdSerializer>();
        var id = Guid.Parse(legacy);
        Assert.Equal(expected, serializer.Format(type.Name, id));
        var parsed = serializer.Parse(expected, typeof(Guid));
        Assert.Equal(type.Name, parsed.TypeName);
        Assert.Equal(id, parsed.InternalId);
    }
}
