using System.Security.Claims;
using FakeItEasy;
using FluentAssertions;
using Meshmakers.Common.Shared;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AssetRepositoryServices.UnitTests.GraphQL;

/// <summary>
///     The guard judges the stored type of an update, delete or association end whose named type is not guarded: the
///     engine writes by id in the collection root, whatever type the caller names.
/// </summary>
public class CommunicationWriteRoleGuardStoredTypeTests
{
    private const string TenantId = "meshtest";
    private static readonly RtCkId<CkTypeId> Pipeline = new("System.Communication/Pipeline");
    private static readonly RtCkId<CkTypeId> DeploymentSite = new("System.Communication/DeploymentSite");

    private readonly ICkCacheService _ckCache = A.Fake<ICkCacheService>();

    [Fact]
    public async Task AStoredGuardedEntity_NamedAsAnUnguardedType_IsRefused()
    {
        var rtId = OctoObjectId.GenerateNewId();
        var reader = new FixedReader(new RtEntity { RtId = rtId, CkTypeId = DeploymentSite });

        var refused = await CommunicationWriteRoleGuard.FindRefusedByStoredTypeAsync(_ckCache, reader, TenantId,
            [new CommunicationWriteTarget(Pipeline, CommunicationWriteOperation.Delete, false, rtId)],
            NullLogger.Instance);

        refused.Should().NotBeNull();
        // the error names the type the caller named; the stored type is kept for the server log only
        refused!.Value.CkTypeId.Should().Be(Pipeline);
        refused.Value.StoredCkTypeId.Should().Be(DeploymentSite);
        refused.Value.Operation.Should().Be(CommunicationWriteOperation.Delete);
    }

    [Fact]
    public async Task AStoredUnguardedEntity_IsNotRefused()
    {
        var rtId = OctoObjectId.GenerateNewId();
        var reader = new FixedReader(new RtEntity { RtId = rtId, CkTypeId = Pipeline });
        // the named and the stored type are the same, so no cache lookup decides

        var refused = await CommunicationWriteRoleGuard.FindRefusedByStoredTypeAsync(_ckCache, reader, TenantId,
            [new CommunicationWriteTarget(Pipeline, CommunicationWriteOperation.Update, false, rtId)],
            NullLogger.Instance);

        refused.Should().BeNull();
    }

    // Fail closed: a stored type the CK cache cannot resolve (a model in ResolveFailed may derive from a guarded type).
    [Fact]
    public async Task AStoredTypeTheCacheCannotResolve_IsRefused()
    {
        var rtId = OctoObjectId.GenerateNewId();
        var customWorkload = new RtCkId<CkTypeId>("Customer.Workloads/EdgeAdapter");
        var reader = new FixedReader(new RtEntity { RtId = rtId, CkTypeId = customWorkload });

        var refused = await CommunicationWriteRoleGuard.FindRefusedByStoredTypeAsync(_ckCache, reader, TenantId,
            [new CommunicationWriteTarget(Pipeline, CommunicationWriteOperation.Update, false, rtId)],
            NullLogger.Instance);

        refused.Should().NotBeNull();
        refused!.Value.StoredCkTypeId.Should().Be(customWorkload);
    }

    // Fail closed: a stored entity without a type is judged as a guarded write.
    [Fact]
    public async Task AStoredEntityWithoutAType_IsRefused()
    {
        var rtId = OctoObjectId.GenerateNewId();
        var reader = new FixedReader(new RtEntity { RtId = rtId, CkTypeId = null });

        var refused = await CommunicationWriteRoleGuard.FindRefusedByStoredTypeAsync(_ckCache, reader, TenantId,
            [new CommunicationWriteTarget(Pipeline, CommunicationWriteOperation.Delete, false, rtId)],
            NullLogger.Instance);

        refused.Should().NotBeNull();
    }

    // Fail closed: a stored type that cannot be read is judged as a guarded write.
    [Fact]
    public async Task AFailedRead_IsARefusal()
    {
        var rtId = OctoObjectId.GenerateNewId();

        var refused = await CommunicationWriteRoleGuard.FindRefusedByStoredTypeAsync(_ckCache, new ThrowingReader(),
            TenantId, [new CommunicationWriteTarget(Pipeline, CommunicationWriteOperation.Update, false, rtId)],
            NullLogger.Instance);

        refused.Should().NotBeNull();
    }

    [Fact]
    public async Task WithoutAReader_AnUnguardedNamedWriteIsRefused()
    {
        var refused = await CommunicationWriteRoleGuard.FindRefusedByStoredTypeAsync(_ckCache, null, TenantId,
            [new CommunicationWriteTarget(Pipeline, CommunicationWriteOperation.Delete, false,
                OctoObjectId.GenerateNewId())], NullLogger.Instance);

        refused.Should().NotBeNull();
    }

    // A create names the type it creates (exact), and a target without an id has nothing stored: no read.
    [Fact]
    public async Task CreatesAndTargetsWithoutId_AreNotRead()
    {
        var refused = await CommunicationWriteRoleGuard.FindRefusedByStoredTypeAsync(_ckCache, new ThrowingReader(),
            TenantId,
            [
                new CommunicationWriteTarget(Pipeline, CommunicationWriteOperation.Create, true),
                new CommunicationWriteTarget(Pipeline, CommunicationWriteOperation.Update, false)
            ], NullLogger.Instance);

        refused.Should().BeNull();
    }

    // The target end of an edge is judged on its own: an unguarded origin does not carry a guarded target through.
    [Fact]
    public async Task AnEdgeToAGuardedTarget_IsRefusedAtTheTargetEnd()
    {
        var association = new AssociationUpdateInfo(new RtEntityId(Pipeline, OctoObjectId.GenerateNewId()),
            new RtEntityId(DeploymentSite, OctoObjectId.GenerateNewId()),
            new RtCkId<CkAssociationRoleId>("System.Communication/Executes"), AssociationModOptionsDto.Create);
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("client_id", "roleless"), new Claim("scope", "octo_api")],
            "Bearer"));

        var refused = CommunicationWriteRoleGuard.FindRefused(_ckCache, TenantId, user,
            RtSecurityContext.ForUser(null, null), CommunicationWriteRoleGuard.TargetsOf([], [association]));

        refused.Should().NotBeNull();
        refused!.Value.CkTypeId.Should().Be(DeploymentSite);
        refused.Value.Operation.Should().Be(CommunicationWriteOperation.Association);
        await Task.CompletedTask;
    }

    // An edge end that names an unguarded sibling type but is stored as a guarded type is refused (origin or target).
    [Fact]
    public async Task AnEdgeEndStoredAsAGuardedType_IsRefused()
    {
        var storedSite = OctoObjectId.GenerateNewId();
        var association = new AssociationUpdateInfo(new RtEntityId(Pipeline, storedSite),
            new RtEntityId(Pipeline, OctoObjectId.GenerateNewId()),
            new RtCkId<CkAssociationRoleId>("System.Communication/SendsDataTo"), AssociationModOptionsDto.Create);
        var reader = new FixedReader(new RtEntity { RtId = storedSite, CkTypeId = DeploymentSite });

        var refused = await CommunicationWriteRoleGuard.FindRefusedByStoredTypeAsync(_ckCache, reader, TenantId,
            CommunicationWriteRoleGuard.TargetsOf([], [association]).ToList(), NullLogger.Instance);

        refused.Should().NotBeNull();
        refused!.Value.StoredCkTypeId.Should().Be(DeploymentSite);
        refused.Value.Operation.Should().Be(CommunicationWriteOperation.Association);
    }

    private sealed class FixedReader(params RtEntity[] entities) : IStoredEntityReader
    {
        public Task<IReadOnlyList<RtEntity>> ReadAsync(RtCkId<CkTypeId> namedCkTypeId,
            IReadOnlyCollection<OctoObjectId> rtIds) =>
            Task.FromResult<IReadOnlyList<RtEntity>>(entities.Where(e => rtIds.Contains(e.RtId)).ToList());
    }

    private sealed class ThrowingReader : IStoredEntityReader
    {
        public Task<IReadOnlyList<RtEntity>> ReadAsync(RtCkId<CkTypeId> namedCkTypeId,
            IReadOnlyCollection<OctoObjectId> rtIds) => throw new InvalidOperationException("database unreachable");
    }
}
