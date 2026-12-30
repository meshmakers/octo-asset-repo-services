using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Security;

/// <summary>
///     The saved previous values of blueprint updates (<c>System/BlueprintBackup.SnapshotJson</c>) are not readable and the
///     entities not writable through GraphQL, also for a tenant administrator. A real snapshot with a marker is stored;
///     no answer may contain the marker.
/// </summary>
[Collection(GraphQlMutatingCollection.Name)]
public class BlueprintSnapshotGraphQlTests : IAsyncLifetime
{
    private const string BackupType = "System/BlueprintBackup";
    private const string Marker = "MARKER-SNAPSHOT-4711";

    private static readonly ClaimsPrincipal Administrator = new(new ClaimsIdentity(
        new[]
            {
                CommonConstants.DataModelManagementRole, CommonConstants.TenantManagementRole,
                CommonConstants.AdminPanelManagementRole
            }.Select(r => new Claim("role", r))
            .Append(new Claim("sub", "administrator")).Append(new Claim("scope", CommonConstants.OctoApiFullAccess)),
        "Bearer", "name", "role"));

    private readonly GraphQlTestFixture _fixture;
    private readonly string _blueprint = $"SnapshotGraphQl{Guid.NewGuid():N}";
    private string _id = string.Empty;

    public BlueprintSnapshotGraphQlTests(GraphQlTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
    }

    private IBlueprintSnapshotStore Store => _fixture.GetService<IBlueprintSnapshotStore>();

    private string TenantId => _fixture.GetSystemContext().TenantId;

    public async ValueTask InitializeAsync() => _id = await Store.SaveAsync(TenantId, new BlueprintSnapshot
    {
        BlueprintName = _blueprint, FromVersion = "1.0.0", ToVersion = "2.0.0", Mode = "Full", CreatedAt = DateTime.UtcNow,
        Entities =
        [
            new BlueprintSnapshotEntity
            {
                CkTypeId = "Test/Thing", RtId = "67000099aaaa1111dddd0001",
                Attributes = [new BlueprintSnapshotAttribute { Name = "Text", HadValue = true, Before = JsonSerializer.SerializeToElement(Marker) }]
            }
        ]
    });

    public async ValueTask DisposeAsync() => await Store.PruneAsync(TenantId, _blueprint, 0, CancellationToken.None);

    [Fact]
    public async Task GenericQuery_FindsTheSnapshot_WithoutItsContent()
    {
        var json = await ExecuteAsync($$"""
            query { runtime { runtimeEntities(ckId: "{{BackupType}}", first: 100) {
              items { rtId attributes(first: 100) { items { attributeName value } } } } } }
            """, expectErrors: false);

        json.Should().Contain(_blueprint, "positive control: the entity is found");
        json.Should().NotContain("\"snapshotJson\"");
    }

    [Theory]
    [InlineData("attributes(attributeNames: [\"snapshotJson\"], first: 10) { items { attributeName value } }")]
    public async Task GenericQuery_AskingForTheContent_DoesNotReturnIt(string selection) =>
        await ExecuteAsync($$"""
            query { runtime { runtimeEntities(ckId: "{{BackupType}}", first: 100) { items { rtId {{selection}} } } } }
            """, expectErrors: null);

    [Theory]
    [InlineData("runtimeEntities(ckId: \"System/BlueprintBackup\", fieldFilter: [{ attributePath: \"snapshotJson\", operator: LIKE, comparisonValue: \"MARKER\" }]) { totalCount items { rtId } }")]
    [InlineData("runtimeEntities(ckId: \"System/BlueprintBackup\", sortOrder: [{ attributePath: \"snapshotJson\", sortOrder: ASCENDING }]) { totalCount items { rtId } }")]
    [InlineData("runtimeEntities(ckId: \"System/BlueprintBackup\", searchFilter: { type: ATTRIBUTE_FILTER, attributePaths: [\"snapshotJson\"], searchTerm: \"MARKER\" }) { totalCount items { rtId } }")]
    [InlineData("transientQuery { simple(ckId: \"System/BlueprintBackup\", columnPaths: [\"blueprintName\", \"snapshotJson\"]) { items { rows { items { cells { items { attributePath value } } } } } } }")]
    [InlineData("systemBlueprintBackup { items { snapshotJson } }")]
    public async Task EveryOtherReadOfTheContent_IsRefused(string field) =>
        await ExecuteAsync($"query {{ runtime {{ {field} }} }}", expectErrors: true);

    [Fact]
    public async Task CreateUpdateAndDelete_AreRefused_AndTheSnapshotStaysAsItWas()
    {
        var before = (await Store.ListAsync(TenantId, _blueprint, TestContext.Current.CancellationToken)).Count;

        await ExecuteAsync("mutation ($e: [RtEntityInput!]!) { runtime { runtimeEntities { create(entities: $e) { rtId } } } }", true,
            new { e = new[] { new { ckTypeId = BackupType, attributes = Attributes() } } });
        await ExecuteAsync("mutation ($e: [RtEntityUpdate!]!) { runtime { runtimeEntities { update(entities: $e) { rtId } } } }", true,
            new { e = new[] { new { rtId = _id, item = new { ckTypeId = BackupType, attributes = Attributes() } } } });
        await ExecuteAsync("mutation ($e: [RtEntityId!]!) { runtime { runtimeEntities { delete(entities: $e) } } }", true,
            new { e = new[] { new { rtId = _id, ckTypeId = BackupType } } });

        (await Store.ListAsync(TenantId, _blueprint, TestContext.Current.CancellationToken)).Should().HaveCount(before);
        var stored = await Store.GetAsync(TenantId, _id, TestContext.Current.CancellationToken);
        stored!.FromVersion.Should().Be("1.0.0");
        stored.Entities.Single().Attributes.Single().Before!.Value.GetString().Should().Be(Marker);
    }

    private object[] Attributes() =>
    [
        new { attributeName = "blueprintName", value = _blueprint }, new { attributeName = "blueprintVersion", value = "9.9.9" },
        new { attributeName = "createdAt", value = "2026-01-01T00:00:00Z" }
    ];

    private async Task<string> ExecuteAsync(string query, bool? expectErrors, object? variables = null)
    {
        var result = await _fixture.ExecuteGraphQlAsync(query, variables == null ? null : JsonSerializer.Serialize(variables), Administrator);
        var json = _fixture.SerializeGraphQl(result);
        json.Should().NotContain(Marker);
        switch (expectErrors)
        {
            case true:
                result.Errors.Should().NotBeNullOrEmpty(json);
                break;
            case false:
                result.Errors.Should().BeNullOrEmpty(json);
                break;
        }

        return json;
    }
}
