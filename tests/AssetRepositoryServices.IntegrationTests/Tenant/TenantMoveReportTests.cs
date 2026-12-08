using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.Backend.AssetRepositoryServices.TenantApi.v1.Controllers;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Tenant;

/// <summary>
///     Abuse case 6 of the tenant move (and the ClientMirror tracking rows of a former ancestor that block it): the move report reads the real <c>System.Identity</c> entities of a tenant (CK model
///     snapshot System.Identity-3.0.0) and lists exactly the OctoTenant identity providers and mirrored clients that name a
///     former ancestor - by the attribute names the identity service writes (<c>ParentTenantId</c>,
///     <c>ProvisionedByParentTenantId</c>, <c>Name</c>, <c>ClientId</c>, <c>IsEnabled</c>).
/// </summary>
[Collection(IdentitySeedBlueprintCollection.Name)]
public class TenantMoveReportTests(IdentitySeedBlueprintFixture fixture)
{
    [Fact(Timeout = 240_000)]
    public async Task FindAffectedLinks_ListsProvidersAndMirrorsOfFormerAncestors_Only()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenantId = await fixture.CreateTenantAsync("mvrep");
        try
        {
            var tenant = await fixture.GetSystemContext().FindTenantContextAsync(tenantId);
            var op = new OperationResult();
            await tenant.ImportCkModelAsync(new CkModelId(SystemIdentitySnapshotCkModel.ModelFullName), op);
            op.HasErrors.Should().BeFalse(string.Join("; ", op.Messages.Select(m => m.MessageText)));

            var providerOfFormer = NewEntity(TenantMoveReport.OctoTenantIdentityProviderCkTypeId,
                ("Name", "ParentTenant_former"), ("ParentTenantId", "former"), ("IsEnabled", false));
            var providerOfKept = NewEntity(TenantMoveReport.OctoTenantIdentityProviderCkTypeId,
                ("Name", "ParentTenant_kept"), ("ParentTenantId", "kept"), ("IsEnabled", true));
            var mirrorOfFormer = NewEntity(TenantMoveReport.ClientCkTypeId,
                ("ClientId", "former-app"), ("ProvisionedByParentTenantId", "former"), ("Enabled", true));
            var ownClient = NewEntity(TenantMoveReport.ClientCkTypeId, ("ClientId", "own-app"), ("Enabled", true));

            var repository = await fixture.GetRuntimeRepositoryProvider().GetRepositoryAsync(tenantId, ct);
            using (var session = await repository!.GetSessionAsync())
            {
                session.StartTransaction();
                foreach (var entity in new[] { providerOfFormer, providerOfKept, mirrorOfFormer, ownClient })
                {
                    // The identity service writes every mandatory attribute; the report reads only a few of them.
                    await FillMandatoryAttributesAsync(repository, entity);
                    await repository.InsertOneRtEntityAsync(session, entity);
                }

                await session.CommitTransactionAsync();
            }

            var links = await TenantMoveReport.FindAffectedLinksAsync(fixture.GetSystemContext(),
                fixture.GetService<ICkCacheService>(), tenantId,
                new HashSet<string>(["former"], StringComparer.OrdinalIgnoreCase));

            links.Should().HaveCount(2);
            var provider = links.Single(l => l.Type == TenantMoveAffectedLinkDto.OctoTenantIdentityProviderType);
            provider.Name.Should().Be("ParentTenant_former");
            provider.Id.Should().Be(providerOfFormer.RtId.ToString());
            provider.TenantId.Should().Be(tenantId);
            provider.FormerAncestorTenantId.Should().Be("former");
            provider.Effect.Should().StartWith("Disabled already.");
            var mirror = links.Single(l => l.Type == TenantMoveAffectedLinkDto.MirroredClientType);
            mirror.Name.Should().Be("former-app");
            mirror.Id.Should().Be(mirrorOfFormer.RtId.ToString());
        }
        finally
        {
            await fixture.DropTenantAsync(tenantId);
        }
    }

    [Fact(Timeout = 240_000)]
    public async Task FindTrackedMirrors_ReadsTheClientMirrorRowsOfTheFormerAncestor_ForMovedTenantsOnly()
    {
        // The refusal reads the tracking rows identity's mirror sync and reconciliation work from
        // (System.Identity/ClientMirror in the ancestor), by the attribute names identity writes.
        var ct = TestContext.Current.CancellationToken;
        var ancestorId = await fixture.CreateTenantAsync("mvanc");
        try
        {
            var ancestor = await fixture.GetSystemContext().FindTenantContextAsync(ancestorId);
            var op = new OperationResult();
            await ancestor.ImportCkModelAsync(new CkModelId(SystemIdentitySnapshotCkModel.ModelFullName), op);
            op.HasErrors.Should().BeFalse(string.Join("; ", op.Messages.Select(m => m.MessageText)));

            var rowOfMoved = NewEntity(TenantMoveReport.ClientMirrorCkTypeId, ("ParentClientId", "anc-app"),
                ("ParentTenantId", ancestorId), ("ChildTenantId", "Moved-Child"), ("SecretHashVersion", 1L));
            var rowOfOther = NewEntity(TenantMoveReport.ClientMirrorCkTypeId, ("ParentClientId", "anc-app"),
                ("ParentTenantId", ancestorId), ("ChildTenantId", "other-child"), ("SecretHashVersion", 1L));

            var repository = await fixture.GetRuntimeRepositoryProvider().GetRepositoryAsync(ancestorId, ct);
            using (var session = await repository!.GetSessionAsync())
            {
                session.StartTransaction();
                foreach (var entity in new[] { rowOfMoved, rowOfOther })
                {
                    await FillMandatoryAttributesAsync(repository, entity);
                    await repository.InsertOneRtEntityAsync(session, entity);
                }

                await session.CommitTransactionAsync();
            }

            var mirrors = await TenantMoveReport.FindTrackedMirrorsAsync(fixture.GetSystemContext(),
                fixture.GetService<ICkCacheService>(), [ancestorId], ["moved-child", "moved-grandchild"]);

            var mirror = mirrors.Should().ContainSingle().Subject;
            mirror.ClientId.Should().Be("anc-app");
            mirror.TrackingTenantId.Should().Be(ancestorId);
            mirror.TenantId.Should().Be("moved-child");
        }
        finally
        {
            await fixture.DropTenantAsync(ancestorId);
        }
    }

    /// <summary>Gives every mandatory attribute without a default a neutral value of its type, as identity would.</summary>
    private static async Task FillMandatoryAttributesAsync(IRuntimeRepository repository, RtEntity entity)
    {
        var graph = await repository.GetCkTypeGraphAsync(entity.CkTypeId!);
        foreach (var attribute in graph.AllAttributes.Values)
        {
            if (attribute.IsOptional || attribute.DefaultValues is { Count: > 0 } ||
                attribute.AutoIncrementReference != null || entity.GetAttributeValueOrDefault(attribute.AttributeName) != null)
            {
                continue;
            }

            object? value = attribute.ValueType switch
            {
                AttributeValueTypesDto.String => "x",
                AttributeValueTypesDto.Integer => 0L,
                AttributeValueTypesDto.Double => 0d,
                AttributeValueTypesDto.Boolean => false,
                AttributeValueTypesDto.DateTime => DateTime.UtcNow,
                AttributeValueTypesDto.DateTimeOffset => DateTimeOffset.UtcNow,
                AttributeValueTypesDto.TimeSpan => TimeSpan.FromMinutes(5),
                AttributeValueTypesDto.StringArray => new List<string>(),
                AttributeValueTypesDto.IntegerArray => new List<long>(),
                AttributeValueTypesDto.RecordArray => new List<RtRecord>(),
                AttributeValueTypesDto.Enum => 0,
                _ => throw new InvalidOperationException(
                    $"The test cannot fill the mandatory attribute '{attribute.AttributeName}' of type " +
                    $"{attribute.ValueType}; extend FillMandatoryAttributesAsync.")
            };
            entity.SetAttributeRawValue(attribute.AttributeName, value);
        }
    }

    private static RtEntity NewEntity(RtCkId<CkTypeId> ckTypeId, params (string Name, object Value)[] attributes)
    {
        var entity = new RtEntity(ckTypeId, OctoObjectId.GenerateNewId());
        foreach (var (name, value) in attributes)
        {
            entity.SetAttributeRawValue(name, value);
        }

        return entity;
    }
}
