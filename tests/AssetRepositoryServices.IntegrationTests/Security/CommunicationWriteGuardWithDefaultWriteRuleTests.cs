using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using GraphQL;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Security;

/// <summary>
///     <see cref="CommunicationWriteGuardFixture" /> with the engine's default writer rule in <c>Enforce</c>
///     and no data policy: both guards active at the same time.
/// </summary>
// ReSharper disable once ClassNeverInstantiated.Global
public class CommunicationWriteGuardWithDefaultWriteEnforceFixture : CommunicationWriteGuardFixture
{
    protected override RtDefaultWriteMode BroadMode => RtDefaultWriteMode.Enforce;
}

/// <summary>Own fixture instance: both guards in Enforce must not reach the other GraphQL classes.</summary>
[CollectionDefinition(Name)]
public class CommunicationWriteGuardWithDefaultWriteRuleCollection
    : ICollectionFixture<CommunicationWriteGuardWithDefaultWriteEnforceFixture>
{
    public const string Name = "CommunicationWriteGuardWithDefaultWriteRule";
}

/// <summary>
///     The communication write guard and the engine's default writer rule together, both in
///     <c>Enforce</c>. The default writer set is wider than the communication writers (it holds <c>Development</c> and
///     <c>DataModelManagement</c>), so the communication guard must still refuse such a caller on a guarded type, the
///     default writer rule must still refuse a role-less caller on an ungoverned type the communication guard does not
///     judge, and a communication writer passes both.
/// </summary>
[Collection(CommunicationWriteGuardWithDefaultWriteRuleCollection.Name)]
public class CommunicationWriteGuardWithDefaultWriteRuleTests : IAsyncLifetime
{
    private const string ApplicationType = "System.Communication/Application";
    private const string CustomerType = "AssetRepositoryIntegrationTest/Customer";
    private const string DefaultWriteRefusedMessageNumber = "178";

    private const string CreateMutation = """
        mutation ($entities: [RtEntityInput!]!) { runtime { runtimeEntities { create(entities: $entities) { rtId } } } }
        """;

    private const string UpdateMutation = """
        mutation ($entities: [RtEntityUpdate!]!) { runtime { runtimeEntities { update(entities: $entities) { rtId } } } }
        """;

    private readonly CommunicationWriteGuardWithDefaultWriteEnforceFixture _fixture;
    private string _applicationRtId = string.Empty;

    public CommunicationWriteGuardWithDefaultWriteRuleTests(CommunicationWriteGuardWithDefaultWriteEnforceFixture fixture,
        ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
    }

    private static ClaimsPrincipal Token(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "Bearer"));

    private static ClaimsPrincipal RoleLessClient() => Token(("client_id", "probe-noroles"), ("scope", "octo_api"));

    /// <summary>A default writer that is no communication writer.</summary>
    private static ClaimsPrincipal DevelopmentUser() =>
        Token(("sub", "65f0c0ffee65f0c0ffee1050"), ("amr", "pwd"), ("scope", "octo_api"), ("role", "Development"));

    /// <summary>A default writer that models data (DataModelManagement), no communication writer.</summary>
    private static ClaimsPrincipal DataModelManager() =>
        Token(("sub", "65f0c0ffee65f0c0ffee1052"), ("amr", "pwd"), ("scope", "octo_api"), ("role", "DataModelManagement"));

    private static ClaimsPrincipal CommunicationManagerClient() =>
        Token(("client_id", "pipeline-sa-test"), ("scope", "octo_api"), ("role", "CommunicationManagement"));

    private static ClaimsPrincipal TenantManager() =>
        Token(("sub", "65f0c0ffee65f0c0ffee1051"), ("amr", "pwd"), ("scope", "octo_api"), ("role", "TenantManagement"));

    public async ValueTask InitializeAsync()
    {
        _fixture.SetMode("Enforce");
        var result = await _fixture.ExecuteGraphQlAsync(CreateMutation, Serialize(new
        {
            entities = new[] { ApplicationEntity($"app-{Guid.NewGuid():N}"[..12]) }
        }), TenantManager());
        AssertAllowed(result);
        _applicationRtId = JObject.Parse(_fixture.SerializeGraphQl(result))
            .SelectToken("data.runtime.runtimeEntities.create[0].rtId")!.Value<string>()!;
    }

    public ValueTask DisposeAsync()
    {
        _fixture.SetMode(null);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task DefaultWriter_WithoutCommunicationRole_IsRefusedByTheCommunicationGuard()
    {
        var result = await UpdateApplicationAsync(DevelopmentUser(), "injected-chart");

        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().NotBeNullOrEmpty(json);
        result.Errors!.Select(e => e.Code).Should().Contain(CommunicationWriteAuthorization.RoleRequiredErrorCode, json);
        (await ReadChartNameAsync()).Should().Be("legit-chart");
    }

    // AB#10487 abuse case 1: a DataModelManagement holder (broad writer) cannot change a workload generically.
    [Fact]
    public async Task DataModelManager_IsRefusedOnAGuardedType_WithTheStableCode_AndNothingChanges()
    {
        var result = await UpdateApplicationAsync(DataModelManager(), "injected-chart");

        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().NotBeNullOrEmpty(json);
        result.Errors!.Select(e => e.Code).Should().Contain(CommunicationWriteAuthorization.RoleRequiredErrorCode, json);
        JObject.Parse(json).SelectTokens("$..extensions.OctoDetails[*].message").Select(t => t.Value<string>())
            .Should().Contain(d => d!.StartsWith("179:"), json);
        (await ReadChartNameAsync()).Should().Be("legit-chart");
    }

    [Fact]
    public async Task RoleLessClient_IsRefusedOnAGuardedType_AndNothingChanges()
    {
        var result = await UpdateApplicationAsync(RoleLessClient(), "injected-chart");

        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().NotBeNullOrEmpty(json);
        result.Errors!.Select(e => e.Code).Should().Contain(CommunicationWriteAuthorization.RoleRequiredErrorCode, json);
        (await ReadChartNameAsync()).Should().Be("legit-chart");
    }

    [Fact]
    public async Task RoleLessClient_OnAnUngovernedType_IsStillRefusedByTheDefaultWriterRule()
    {
        var result = await _fixture.ExecuteGraphQlAsync(CreateMutation, Serialize(new
        {
            entities = new[] { CustomerEntity() }
        }), RoleLessClient());

        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().NotBeNullOrEmpty(json);
        result.Errors!.Select(e => e.Code).Should().NotContain(CommunicationWriteAuthorization.RoleRequiredErrorCode, json);
        JObject.Parse(json).SelectTokens("$..extensions.OctoDetails[*].message").Select(t => t.Value<string>())
            .Should().Contain(d => d!.StartsWith(DefaultWriteRefusedMessageNumber + ":"), json);
    }

    [Fact]
    public async Task DefaultWriter_OnAnUngovernedType_IsNotJudgedByTheCommunicationGuard()
    {
        AssertAllowed(await _fixture.ExecuteGraphQlAsync(CreateMutation, Serialize(new
        {
            entities = new[] { CustomerEntity() }
        }), DevelopmentUser()));
    }

    [Fact]
    public async Task CommunicationWriter_PassesBothGuards()
    {
        AssertAllowed(await UpdateApplicationAsync(CommunicationManagerClient(), "approved-chart"));

        (await ReadChartNameAsync()).Should().Be("approved-chart");
    }

    // ---- helpers ----

    private static object ApplicationEntity(string name) => new
    {
        ckTypeId = ApplicationType,
        attributes = new (string Name, object? Value)[]
            {
                ("name", name), ("chartName", "legit-chart"), ("chartVersion", "1.2.0"), ("deploymentState", 0),
                ("receivesClusterSecrets", false), ("ingressEnabled", false), ("lifecycleMode", 0),
                ("idleTimeoutMinutes", 30), ("lifecycleState", 0), ("onDemandCapable", false)
            }
            .Select(a => new { attributeName = a.Name, value = a.Value }).ToArray()
    };

    private static object CustomerEntity() => new
    {
        ckTypeId = CustomerType,
        attributes = new (string Name, object? Value)[]
            {
                ("name", $"cust-{Guid.NewGuid():N}"), ("firstName", "A"), ("lastName", "B"), ("street", "S 1"),
                ("postalCode", "1234"), ("city", "C"), ("country", "Austria")
            }
            .Select(a => new { attributeName = a.Name, value = a.Value }).ToArray()
    };

    private Task<ExecutionResult> UpdateApplicationAsync(ClaimsPrincipal user, string chartName) =>
        _fixture.ExecuteGraphQlAsync(UpdateMutation, Serialize(new
        {
            entities = new[]
            {
                new
                {
                    rtId = _applicationRtId,
                    item = new
                    {
                        ckTypeId = ApplicationType,
                        attributes = new[] { new { attributeName = "chartName", value = (object?)chartName } }
                    }
                }
            }
        }), user);

    private async Task<string?> ReadChartNameAsync()
    {
        var result = await _fixture.ExecuteGraphQlAsync($$"""
            query { runtime { runtimeEntities(ckId: "{{ApplicationType}}", rtIds: ["{{_applicationRtId}}"]) { items {
              attributes(attributeNames: ["chartName"]) { items { attributeName value } } } } } }
            """, user: TenantManager());
        AssertAllowed(result);
        return JObject.Parse(_fixture.SerializeGraphQl(result))
            .SelectToken("data.runtime.runtimeEntities.items[0].attributes.items[0].value")?.ToString();
    }

    private void AssertAllowed(ExecutionResult result) =>
        result.Errors.Should().BeNullOrEmpty(_fixture.SerializeGraphQl(result));

    private static string Serialize(object value) => JsonSerializer.Serialize(value);
}
