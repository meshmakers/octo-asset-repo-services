using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using GraphQL;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Security;

/// <summary>Own fixture instance: the default reader rule in Enforce must not reach the other GraphQL classes.</summary>
[CollectionDefinition(Name)]
public class DefaultReadEnforceCollection : ICollectionFixture<DefaultReadEnforceGraphQlTestFixture>
{
    public const string Name = "DefaultReadEnforce";
}

/// <summary>
///     AB#10501 / AB#11227: the default reader rule end to end in the asset repository (Enforce, no data policy). On every
///     GraphQL read path - the typed query, the generic query and the entity subscription - a role-less client and a client
///     with only unrelated roles read nothing (0 rows; the subscription is refused with FORBIDDEN), a client with a role of
///     the reader set (<c>TenantReader</c>) reads every row. The caller's own security context reaches the engine filter,
///     and the file system baseline resolver passes the rule through.
/// </summary>
[Collection(DefaultReadEnforceCollection.Name)]
public class DefaultReadRuleGraphQlTests
{
    private const string CustomerCkTypeId = "AssetRepositoryIntegrationTest/Customer";

    private const string CreateMutation = """
        mutation ($entities: [RtEntityInput!]!) {
          runtime { runtimeEntities { create(entities: $entities) { rtId } } }
        }
        """;

    private static readonly ClaimsPrincipal RoleLess = DefaultWriteEnforceGraphQlTestFixture.Client("roleless-reader");

    private static readonly ClaimsPrincipal UnrelatedRoles =
        DefaultWriteEnforceGraphQlTestFixture.Client("unrelated-reader", "FilesRead", "AgentSessionReporter");

    private static readonly ClaimsPrincipal Reader =
        DefaultWriteEnforceGraphQlTestFixture.Client("reader-client", "TenantReader");

    private readonly DefaultReadEnforceGraphQlTestFixture _fixture;

    public DefaultReadRuleGraphQlTests(DefaultReadEnforceGraphQlTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
    }

    public static TheoryData<string> RefusedCallers => ["role-less", "unrelated-roles"];

    private static ClaimsPrincipal CallerOf(string caller) => caller == "role-less" ? RoleLess : UnrelatedRoles;

    [Theory]
    [MemberData(nameof(RefusedCallers))]
    public async Task GenericQuery_WithoutReaderRole_ReadsNoRow(string caller)
    {
        var rtId = await CreateCustomerAsync($"DefaultRead_generic_{caller}");

        (await GenericRowsAsync(rtId, Reader)).Should().Be(1, "the reader sees the row (test is not vacuous)");
        (await GenericRowsAsync(rtId, CallerOf(caller))).Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(RefusedCallers))]
    public async Task TypedQuery_WithoutReaderRole_ReadsNoRow(string caller)
    {
        var rtId = await CreateCustomerAsync($"DefaultRead_typed_{caller}");

        (await TypedRowsAsync(rtId, Reader)).Should().Be(1, "the reader sees the row (test is not vacuous)");
        (await TypedRowsAsync(rtId, CallerOf(caller))).Should().Be(0);
    }

    [Fact]
    public async Task ReaderRole_ReadsEveryRow_OnBothQueryPaths()
    {
        var first = await CreateCustomerAsync("DefaultRead_reader_a");
        var second = await CreateCustomerAsync("DefaultRead_reader_b");

        (await GenericRowsAsync(first, Reader, second)).Should().Be(2);
        (await TypedRowsAsync(first, Reader, second)).Should().Be(2);
    }

    [Theory]
    [MemberData(nameof(RefusedCallers))]
    public async Task Subscription_WithoutReaderRole_IsRefused(string caller)
    {
        var result = await _fixture.ExecuteGraphQlAsync(Subscription, user: CallerOf(caller));

        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().NotBeNullOrEmpty(json);
        json.Should().Contain("Access denied").And.Contain("FORBIDDEN");
    }

    [Fact]
    public async Task Subscription_WithReaderRole_IsAccepted()
    {
        var result = await _fixture.ExecuteGraphQlAsync(Subscription, user: Reader);

        result.Errors.Should().BeNullOrEmpty(_fixture.SerializeGraphQl(result));
    }

    private const string Subscription = """
        subscription { assetRepositoryIntegrationTestCustomerEvents(updateTypes: [INSERT]) { items { updateState } } }
        """;

    private async Task<int> GenericRowsAsync(string rtId, ClaimsPrincipal caller, string? secondRtId = null)
    {
        var ids = secondRtId == null ? $"\"{rtId}\"" : $"\"{rtId}\", \"{secondRtId}\"";
        var result = await _fixture.ExecuteGraphQlAsync($$"""
            query { runtime { runtimeEntities(ckId: "{{CustomerCkTypeId}}", rtIds: [{{ids}}]) { items { rtId } } } }
            """, user: caller);
        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().BeNullOrEmpty(json);
        return JObject.Parse(json).SelectToken("data.runtime.runtimeEntities.items")!.Count();
    }

    private async Task<int> TypedRowsAsync(string rtId, ClaimsPrincipal caller, string? secondRtId = null)
    {
        var ids = secondRtId == null ? $"\"{rtId}\"" : $"\"{rtId}\", \"{secondRtId}\"";
        var result = await _fixture.ExecuteGraphQlAsync($$"""
            query { runtime { assetRepositoryIntegrationTestCustomer(rtIds: [{{ids}}]) { items { rtId } } } }
            """, user: caller);
        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().BeNullOrEmpty(json);
        return JObject.Parse(json).SelectToken("data.runtime.assetRepositoryIntegrationTestCustomer.items")!.Count();
    }

    private async Task<string> CreateCustomerAsync(string prefix)
    {
        var variables = JsonSerializer.Serialize(new
        {
            entities = new[]
            {
                new
                {
                    ckTypeId = CustomerCkTypeId,
                    rtWellKnownName = $"{prefix}_{Guid.NewGuid():N}",
                    attributes = new[]
                    {
                        new { attributeName = "firstName", value = "Read" },
                        new { attributeName = "lastName", value = "Customer" },
                        new { attributeName = "street", value = "Test Street 1" },
                        new { attributeName = "postalCode", value = "12345" },
                        new { attributeName = "city", value = "Test City" },
                        new { attributeName = "country", value = "Austria" }
                    }
                }
            }
        });
        var result = await _fixture.ExecuteGraphQlAsync(CreateMutation, variables, Reader);
        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().BeNullOrEmpty(json);
        return JObject.Parse(json).SelectToken("data.runtime.runtimeEntities.create[0].rtId")!.Value<string>()!;
    }
}
