using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.Backend.AssetRepositoryServices.TenantApi.v1.Controllers;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Tenant;

/// <summary>
///     AB#9631, abuse case 6: the move report reads the real <c>System.Identity</c> entities of a tenant (CK model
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
                    await repository.InsertOneRtEntityAsync(session, entity);
                }

                await session.CommitTransactionAsync();
            }

            var links = await TenantMoveReport.FindAffectedLinksAsync(fixture.GetSystemContext(), tenantId,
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
