using System.Diagnostics;
using FakeItEasy;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services;
using Meshmakers.Octo.Backend.AssetRepositoryServices.TenantApi.v1.Controllers;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Engine.BlueprintCatalogs;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.DisplayRules;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.TenantLifecycle;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Services.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Tenant;

/// <summary>
///     A tenant create with a blueprint (octo-cli <c>Create -b</c>) applies the blueprint only after the platform's base
///     blueprints are installed in the new tenant, so a starter-shaped blueprint - a service-account client with two roles
///     that the identity base blueprint seeds - ends with the client holding both roles. The real controller, engine,
///     blueprint service and MongoDB; <c>TestIdentityBaseBp</c> stands in for <c>System.Identity.Bootstrap</c> and a
///     background task stands in for the identity service, which applies it only after the tenant is committed.
///     Test blueprints: <c>TestBlueprints/blueprints/v1/TestIdentityBaseBp</c> and <c>StarterRolesBp</c>.
/// </summary>
[Collection(IdentitySeedBlueprintCollection.Name)]
public class CreateTimeBlueprintOrderTests(IdentitySeedBlueprintFixture fixture)
{
    private const int TestTimeoutMs = 240_000;
    private const string BaseBlueprintName = "TestIdentityBaseBp";
    private static readonly BlueprintId BaseBlueprint = new("TestIdentityBaseBp-1.0.0");
    private static readonly BlueprintId StarterBlueprint = new("StarterRolesBp-1.0.0");
    private static readonly RtCkId<CkTypeId> ClientCkType = new("System.Identity/Client");
    private static readonly OctoObjectId ClientRtId = new("67000099aaaa7790bbbb0101");

    private static readonly OctoObjectId[] RoleRtIds =
        [new("67000099aaaa7790bbbb000b"), new("67000099aaaa7790bbbb0003")];

    [Fact(Timeout = TestTimeoutMs)]
    public async Task CreateWithBlueprint_AppliesItAfterTheIdentityBase_AndTheClientHoldsBothRoles()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenantId = NewTenantId("cbo");
        try
        {
            // Identity hears of the tenant only after the create committed, and takes a moment to seed the roles.
            var identity = IdentitySetsUpAfterCommitAsync(tenantId, TimeSpan.FromSeconds(2), ct);

            var result = await CreateController(TimeSpan.FromSeconds(60))
                .Post(tenantId, blueprintId: StarterBlueprint.FullName);
            await identity;

            result.Should().BeOfType<NoContentResult>();
            (await AssignedRoleTargetsAsync(tenantId, ct)).Should().BeEquivalentTo(RoleRtIds,
                "the client of the blueprint holds both roles of the base blueprint");
            (await fixture.GetBlueprintInstallations().GetByBlueprintNameAsync(tenantId, StarterBlueprint.Name, ct))
                .Should().NotBeNull();
        }
        finally
        {
            await fixture.DropTenantAsync(tenantId);
        }
    }

    [Fact(Timeout = TestTimeoutMs)]
    public async Task CreateWithBlueprint_WhenTheIdentityBaseDoesNotArrive_Is503_AndTheTenantItCreatedIsGone()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenantId = NewTenantId("cbn");
        try
        {
            var result = await CreateController(TimeSpan.FromSeconds(2))
                .Post(tenantId, blueprintId: StarterBlueprint.FullName);

            result.Should().BeOfType<ObjectResult>().Which.StatusCode
                .Should().Be(StatusCodes.Status503ServiceUnavailable);
            ct.IsCancellationRequested.Should().BeFalse();
            (await fixture.GetSystemContext().IsTenantRegisteredAsync(tenantId))
                .Should().BeFalse("no half-set-up tenant is left behind");
        }
        finally
        {
            await fixture.DropTenantAsync(tenantId);
        }
    }

    [Fact(Timeout = TestTimeoutMs)]
    public async Task CreateWithoutBlueprint_DoesNotWait_AndTheLaterInstallGivesTheClientBothRoles()
    {
        // The MCP starter path: create_tenant without a blueprint, then install_blueprint once identity set the tenant
        // up. The create does not wait for anything, and the later install is not touched by the order fix.
        var ct = TestContext.Current.CancellationToken;
        var tenantId = NewTenantId("cbm");
        try
        {
            var watch = Stopwatch.StartNew();
            var result = await CreateController(TimeSpan.FromSeconds(60)).Post(tenantId);
            watch.Stop();

            result.Should().BeOfType<NoContentResult>();
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30),
                "a create without a blueprint never waits for the base blueprints (wait configured to 60 s)");
            (await fixture.GetBlueprintInstallations().GetByBlueprintNameAsync(tenantId, BaseBlueprintName, ct))
                .Should().BeNull("nothing applied a blueprint");

            (await fixture.GetBlueprintService().ApplyBlueprintAsync(tenantId, BaseBlueprint, false, ct))
                .IsSuccess.Should().BeTrue();
            var install = await fixture.GetBlueprintService().ApplyBlueprintAsync(tenantId, StarterBlueprint, false, ct);

            install.IsSuccess.Should().BeTrue(Messages(install.OperationResult));
            (await AssignedRoleTargetsAsync(tenantId, ct)).Should().BeEquivalentTo(RoleRtIds);
        }
        finally
        {
            await fixture.DropTenantAsync(tenantId);
        }
    }

    [Fact(Timeout = TestTimeoutMs)]
    public async Task BlueprintAppliedBeforeTheIdentityBase_FailsLoudlyWith175_AndWritesNoClient()
    {
        // The order of the bug: the role targets do not exist yet. The engine no longer drops the edges silently.
        var ct = TestContext.Current.CancellationToken;
        var tenantId = await fixture.CreateTenantAsync("cbl");
        try
        {
            var result = await fixture.GetBlueprintService().ApplyBlueprintAsync(tenantId, StarterBlueprint, false, ct);

            result.IsSuccess.Should().BeFalse();
            var refusals = result.OperationResult.Messages.Where(m => m.MessageNumber == 175).ToList();
            refusals.Should().HaveCount(2);
            refusals.Should().OnlyContain(m => m.MessageText.Contains("System.Identity/AssignedRole"));
            refusals.Select(m => m.MessageText).Should()
                .Contain(t => t.Contains(RoleRtIds[0].ToString()))
                .And.Contain(t => t.Contains(RoleRtIds[1].ToString()));
            (await ClientExistsAsync(tenantId, ct)).Should().BeFalse("nothing of the blueprint is written");
            (await fixture.GetBlueprintInstallations().GetByBlueprintNameAsync(tenantId, StarterBlueprint.Name, ct))
                .Should().BeNull("the blueprint is not recorded as installed");
        }
        finally
        {
            await fixture.DropTenantAsync(tenantId);
        }
    }

    private static string NewTenantId(string prefix) => $"{prefix}{Guid.NewGuid():N}"[..20];

    private TenantsController CreateController(TimeSpan baseBlueprintWait)
    {
        var systemContext = fixture.GetSystemContext();
        var octoService = A.Fake<IOctoService>();
        A.CallTo(() => octoService.SystemContext).Returns(systemContext);
        var lifecycle = A.Fake<ITenantLifecycleStore>();
        A.CallTo(() => lifecycle.GetAsync(A<string>._, A<CancellationToken>._)).Returns((TenantLifecycleRecord?)null);
        var markers = A.Fake<IScratchTenantMarkerStore>();
        A.CallTo(() => markers.GetAsync(A<string>._)).Returns((ScratchTenantMarker?)null);

        var applier = new CreateTimeBlueprintApplier(fixture.GetBlueprintService(),
            fixture.GetService<IBlueprintCatalogManager>(), fixture.GetBlueprintInstallations(),
            Options.Create(new CreateTimeBlueprintOptions
            {
                BaseBlueprintNames = [BaseBlueprintName],
                BaseBlueprintWait = baseBlueprintWait,
                PollInterval = TimeSpan.FromMilliseconds(250)
            }),
            NullLogger<CreateTimeBlueprintApplier>.Instance);

        var controller = new TenantsController(octoService, A.Fake<IDistributionEventHubService>(), lifecycle,
            A.Fake<ITenantSetupRetryStore>(), NullLogger<TenantsController>.Instance,
            A.Fake<ITenantCapabilityStateReader>(), A.Fake<IDisplayRuleRecomputeService>(), markers,
            Options.Create(new OctoSystemConfiguration()), applier);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.RouteValues["tenantId"] = systemContext.TenantId;
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    /// <summary>The identity service: sets the tenant up once it is registered (after the create's commit).</summary>
    private async Task IdentitySetsUpAfterCommitAsync(string tenantId, TimeSpan setupTime, CancellationToken ct)
    {
        await Task.Yield();
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!await fixture.GetSystemContext().IsTenantRegisteredAsync(tenantId))
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the create registers the tenant");
            await Task.Delay(100, ct);
        }

        await Task.Delay(setupTime, ct);
        var result = await fixture.GetBlueprintService().ApplyBlueprintAsync(tenantId, BaseBlueprint, false, ct);
        result.IsSuccess.Should().BeTrue(Messages(result.OperationResult));
    }

    private async Task<bool> ClientExistsAsync(string tenantId, CancellationToken ct)
    {
        var repository = await fixture.GetRuntimeRepositoryProvider().GetRepositoryAsync(tenantId, ct);
        using var session = await repository!.GetSessionAsync();
        var clients = await repository.GetRtEntitiesByIdAsync(session, ClientCkType, [ClientRtId],
            RtEntityQueryOptions.Create());
        return clients.Items.Any();
    }

    private async Task<List<OctoObjectId>> AssignedRoleTargetsAsync(string tenantId, CancellationToken ct)
    {
        var repository = await fixture.GetRuntimeRepositoryProvider().GetRepositoryAsync(tenantId, ct);
        repository.Should().NotBeNull();
        using var session = await repository!.GetSessionAsync();
        var client = (await repository.GetRtEntitiesByIdAsync(session, ClientCkType, [ClientRtId],
            RtEntityQueryOptions.Create())).Items.Single();
        var associations = await repository.GetRtAssociationsAsync(session, [client.ToRtEntityId()],
            RtAssociationExtendedQueryOptions.Create(GraphDirections.Outbound, 0, 50));
        return associations[client.ToRtEntityId()].Items
            .Where(a => a.AssociationRoleId != null &&
                        a.AssociationRoleId.SemanticVersionedFullName.EndsWith("/AssignedRole", StringComparison.Ordinal))
            .Select(a => a.TargetRtId)
            .ToList();
    }

    private static string Messages(OperationResult result) =>
        string.Join("; ", result.Messages.Select(m => $"[{m.MessageNumber}] {m.MessageText}"));
}
