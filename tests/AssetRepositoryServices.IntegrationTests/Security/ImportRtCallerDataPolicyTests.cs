using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.GraphQL.CkV2;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Newtonsoft.Json.Linq;
using Xunit;
using Helpers = Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Helpers;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Security;

/// <summary>
///     End to end: the ImportRt user path applies the caller's data-permission write rules. Real engine, real
///     MongoDB (the stored records are read with the repository's raw multi-id read), the data policies of
///     <see cref="MethodDataPermissionGraphQlTestFixture" /> on <c>AccessTestAccount</c> (owner = <c>RtCreatedBy</c>).
///     The caller context is built exactly as the controller and the job build it: subject, principal kind and roles from
///     the token (<see cref="Helpers.GetSecurityContext(ClaimsPrincipal?)" />). Covered here: an owner-scoped writer
///     cannot take over a foreign stored record (an upsert of its id), a caller without a Write grant cannot import the
///     type, an import without roles fails closed, an owner-scoped writer imports and updates its own records. The
///     runtime model has no <c>rtCreatedBy</c>, so a foreign owner value on an insert (message 10106) needs a type with a
///     declared owner attribute; the engine's <c>ImportRtModelCommandDataPolicyTests</c> cover it.
/// </summary>
[Collection(MethodDataPermissionCollection.Name)]
public class ImportRtCallerDataPolicyTests
{
    private const string Field = "assetRepositoryIntegrationTestAccessTestAccounts";
    private const string CkTypeId = MethodDataPermissionGraphQlTestFixture.CkTypeId;
    private const int ForbiddenMessageNumber = 4973;

    private readonly MethodDataPermissionGraphQlTestFixture _fixture;

    public ImportRtCallerDataPolicyTests(MethodDataPermissionGraphQlTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ClaimsPrincipal User(string sub, params string[] roles)
    {
        var claims = new List<Claim>
        {
            new("sub", sub), new("amr", "pwd"), new("scope", "octo_api openid"),
            new("tenant_id", _fixture.SystemTenantId)
        };
        claims.AddRange(roles.Select(r => new Claim("role", r)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    private ClaimsPrincipal OwnerScoped => User("import-owner-scoped", MethodDataPermissionGraphQlTestFixture.WriteOwnRole,
        MethodDataPermissionGraphQlTestFixture.ReadOwnRole);

    private ClaimsPrincipal ReadOnly => User("import-reader", MethodDataPermissionGraphQlTestFixture.ReadAllRole);

    private ClaimsPrincipal Creator => User("import-creator", MethodDataPermissionGraphQlTestFixture.WriteAllRole,
        MethodDataPermissionGraphQlTestFixture.ReadAllRole);

    /// <summary>What the controller sends and the job hands to the engine.</summary>
    private static RtImportCallerContext CallerOf(ClaimsPrincipal principal, bool withRoles = true)
    {
        var caller = Helpers.GetSecurityContext(principal);
        return withRoles
            ? RtImportCallerContext.UserInitiated(caller.SubjectId, caller.PrincipalKind, caller.Roles)
            : RtImportCallerContext.UserInitiated(caller.SubjectId, caller.PrincipalKind);
    }

    private async Task<string> CreateAccountAsync(ClaimsPrincipal creator)
    {
        var result = await _fixture.ExecuteGraphQlAsync($$"""
            mutation { runtime { {{Field}} { create(entities: [{ name: "acct-{{Guid.NewGuid():N}}" }]) { rtId } } } }
            """, user: creator);
        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().BeNullOrEmpty(json);
        return JObject.Parse(json).SelectToken($"data.runtime.{Field}.create[0].rtId")!.Value<string>()!;
    }

    // The runtime model schema has no rtCreatedBy: the owner of an AccessTestAccount (RtCreatedBy) is the stored creator
    // on an upsert, or the importing caller for a new record.
    private async Task ImportAsync(RtImportCallerContext caller, string rtId, string name)
    {
        var file = Path.Combine(Path.GetTempPath(), $"import-caller-policy-{Guid.NewGuid():N}.yaml");
        await File.WriteAllTextAsync(file, $"""
            $schema: https://schemas.meshmakers.cloud/runtime-model.schema.json
            dependencies:
              - AssetRepositoryIntegrationTest
            entities:
              - rtId: '{rtId}'
                ckTypeId: {CkTypeId}
                attributes:
                  - id: System/Name
                    value: '{name}'
            """, Encoding.UTF8, Ct);
        try
        {
            var command = _fixture.GetService<IImportRtModelCommand>();
            var repository = _fixture.GetSystemContext().GetSystemTenantRepository();
            await command.ImportAsCallerAsync(repository, file, ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert,
                caller, Ct);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private async Task<RtEntity?> StoredAsync(string rtId)
    {
        var repository = _fixture.GetSystemContext().GetSystemTenantRepository();
        using var session = await repository.GetSessionAsync();
        return await repository.GetRtEntityByRtIdAsync(session,
            new RtEntityId(new RtCkId<CkTypeId>(CkTypeId), OctoObjectId.Parse(rtId)));
    }

    private static string Fresh() => OctoObjectId.GenerateNewId().ToString();

    [Fact]
    public async Task OwnerScopedWriter_UpsertOverAForeignRecord_IsRefused_RecordUnchanged()
    {
        var foreignId = await CreateAccountAsync(Creator);
        var before = await StoredAsync(foreignId);

        var import = () => ImportAsync(CallerOf(OwnerScoped), foreignId, "taken-over");

        (await import.Should().ThrowAsync<ExchangeException>()).Which.MessageNumber
            .Should().Be(ForbiddenMessageNumber);
        var after = await StoredAsync(foreignId);
        after!.RtCreatedBy.Should().Be(before!.RtCreatedBy);
        after.GetAttributeValueOrDefault("Name").Should().Be(before.GetAttributeValueOrDefault("Name"));
    }

    [Fact]
    public async Task CallerWithoutWriteGrant_ImportsTheType_IsRefused_NothingWritten()
    {
        var rtId = Fresh();

        var import = () => ImportAsync(CallerOf(ReadOnly), rtId, "no-grant");

        (await import.Should().ThrowAsync<ExchangeException>()).Which.MessageNumber
            .Should().Be(ForbiddenMessageNumber);
        (await StoredAsync(rtId)).Should().BeNull();
    }

    [Fact]
    public async Task ImportWithoutRoles_FailsClosed_EvenForAWriterOfTheType()
    {
        var rtId = Fresh();

        var import = () => ImportAsync(CallerOf(Creator, withRoles: false), rtId, "no-roles");

        (await import.Should().ThrowAsync<ExchangeException>()).Which.MessageNumber
            .Should().Be(ForbiddenMessageNumber);
        (await StoredAsync(rtId)).Should().BeNull();
    }

    [Fact]
    public async Task OwnerScopedWriter_ImportsAndUpdatesItsOwnRecord_IsWritten()
    {
        var rtId = Fresh();
        var caller = CallerOf(OwnerScoped);

        await ImportAsync(caller, rtId, "own-v1");
        await ImportAsync(caller, rtId, "own-v2");

        var stored = await StoredAsync(rtId);
        stored.Should().NotBeNull();
        stored!.RtCreatedBy.Should().Be(caller.SubjectId);
        stored.GetAttributeValueOrDefault("Name").Should().Be("own-v2");
    }
}
