using FakeItEasy;
using FluentAssertions;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services;
using Meshmakers.Octo.Backend.AssetRepositoryServices.TenantApi.v1.Controllers;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects.ApiErrors;
using System.Security.Claims;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.DisplayRules;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.TenantLifecycle;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.TenantOwnership;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Messages;
using Meshmakers.Octo.Services.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace AssetRepositoryServices.UnitTests.TenantApi;

public class TenantsControllerTests
{
    private const string OwnTenantId = "maco";
    private const string OwnDatabase = "maco_db";

    private readonly IOctoService _octoService;
    private readonly ISystemContext _systemContext;
    private readonly ITenantContext _tenantContext;
    private readonly ITenantLifecycleStore _tenantLifecycleStore;
    private readonly ITenantSetupRetryStore _tenantSetupRetryStore;
    private readonly ITenantCapabilityStateReader _capabilityStateReader;
    private readonly IDisplayRuleRecomputeService _displayRuleRecomputeService;
    private readonly IDistributionEventHubService _distributionEventHubService = A.Fake<IDistributionEventHubService>();
    private readonly IScratchTenantMarkerStore _scratchTenantMarkerStore;
    private readonly OctoSystemConfiguration _systemConfiguration = new();
    private readonly ICreateTimeBlueprintApplier _createTimeBlueprintApplier = A.Fake<ICreateTimeBlueprintApplier>();
    private readonly TenantsController _controller;

    public TenantsControllerTests()
    {
        _octoService = A.Fake<IOctoService>();
        _systemContext = A.Fake<ISystemContext>();
        _tenantContext = A.Fake<ITenantContext>();

        A.CallTo(() => _octoService.SystemContext).Returns(_systemContext);
        A.CallTo(() => _systemContext.TryFindTenantContextAsync(OwnTenantId)).Returns(_tenantContext);
        A.CallTo(() => _tenantContext.TenantId).Returns(OwnTenantId);
        A.CallTo(() => _tenantContext.DatabaseName).Returns(OwnDatabase);
        A.CallTo(() => _tenantContext.GetAdminSessionAsync()).Returns(A.Fake<IOctoAdminSession>());

        _tenantLifecycleStore = A.Fake<ITenantLifecycleStore>();
        _tenantSetupRetryStore = A.Fake<ITenantSetupRetryStore>();

        // Default: no capability enabled, so the guard (AB#4255) lets every existing scenario through.
        _capabilityStateReader = A.Fake<ITenantCapabilityStateReader>();
        A.CallTo(() => _capabilityStateReader.GetEnabledCapabilitiesAsync(A<ITenantContext>._, A<string>._))
            .Returns(Array.Empty<TenantCapability>());

        _displayRuleRecomputeService = A.Fake<IDisplayRuleRecomputeService>();
        // FakeItEasy hands out a dummy marker for a Task<ScratchTenantMarker?> by default; "no marker" is the rule.
        _scratchTenantMarkerStore = A.Fake<IScratchTenantMarkerStore>();
        A.CallTo(() => _scratchTenantMarkerStore.GetAsync(A<string>._)).Returns((ScratchTenantMarker?)null);

        _controller = new TenantsController(
            _octoService,
            _distributionEventHubService,
            _tenantLifecycleStore,
            _tenantSetupRetryStore,
            A.Fake<ILogger<TenantsController>>(),
            _capabilityStateReader,
            _displayRuleRecomputeService,
            _scratchTenantMarkerStore,
            Options.Create(_systemConfiguration),
            _createTimeBlueprintApplier);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.RouteValues["tenantId"] = OwnTenantId;
        _controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
    }

    private void SetupChildTenants(long totalCount, params OctoTenant[] items)
    {
        var resultSet = A.Fake<IResultSet<OctoTenant>>();
        A.CallTo(() => resultSet.Items).Returns(items);
        A.CallTo(() => resultSet.TotalCount).Returns(totalCount);
        A.CallTo(() => _tenantContext.GetChildTenantsAsync(A<IOctoAdminSession>._, A<int?>._, A<int?>._))
            .Returns(resultSet);
    }

    [Fact]
    public async Task Get_ReturnsEmptyPage_WhenTenantHasNoChildren()
    {
        SetupChildTenants(0);

        var paged = await GetPaged(new PagingParams { Skip = 0, Take = 100 });

        paged.List.Should().BeEmpty();
        paged.TotalCount.Should().Be(0);
    }

    [Fact]
    public async Task Get_ReturnsOnlyChildTenants_AndNeverTheOwnTenant()
    {
        SetupChildTenants(2,
            new OctoTenant("child-a", "child-a-db"),
            new OctoTenant("child-b", "child-b-db"));

        var paged = await GetPaged(new PagingParams { Skip = 0, Take = 100 });

        paged.List.Select(t => t.TenantId).Should().Equal("child-a", "child-b");
        paged.List.Select(t => t.TenantId).Should().NotContain(OwnTenantId);
        paged.TotalCount.Should().Be(2);
    }

    [Fact]
    public async Task Get_PassesPagingThroughUnchanged()
    {
        SetupChildTenants(20, new OctoTenant("child-a", "child-a-db"));

        await GetPaged(new PagingParams { Skip = 5, Take = 10 });

        A.CallTo(() => _tenantContext.GetChildTenantsAsync(A<IOctoAdminSession>._, 5, 10))
            .MustHaveHappened();
    }

    [Fact]
    public async Task Get_ReturnsAllChildren_WhenNotPaged()
    {
        SetupChildTenants(2,
            new OctoTenant("child-a", "child-a-db"),
            new OctoTenant("child-b", "child-b-db"));

        var result = await _controller.Get((PagingParams?)null);

        var list = result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeAssignableTo<IEnumerable<TenantDto>>().Subject.ToList();
        list.Select(t => t.TenantId).Should().Equal("child-a", "child-b");
    }

    // --- Installation-wide registry endpoint (AB#5151 / AB#5129) ---

    private const string SystemTenantId = "octosystem";

    /// <summary>
    ///     Makes the fixture's caller the system tenant and stocks the platform-wide registry.
    /// </summary>
    private void SetupSystemTenantWithRegistry(long totalCount, params OctoTenant[] registry)
    {
        _controller.ControllerContext.HttpContext.Request.RouteValues["tenantId"] = SystemTenantId;
        A.CallTo(() => _systemContext.TenantId).Returns(SystemTenantId);
        A.CallTo(() => _systemContext.GetAdminSessionAsync()).Returns(A.Fake<IOctoAdminSession>());

        var resultSet = A.Fake<IResultSet<OctoTenant>>();
        A.CallTo(() => resultSet.Items).Returns(registry);
        A.CallTo(() => resultSet.TotalCount).Returns(totalCount);
        A.CallTo(() => _systemContext.GetAllTenantsAsync(A<IOctoAdminSession>._, A<int?>._, A<int?>._))
            .Returns(resultSet);
    }

    [Fact]
    public async Task GetAll_ReturnsTheFullRegistry_IncludingNestedAndReparentedTenants()
    {
        // The plain list returns direct children only (AB#5025); the workload roll-outs need the
        // installation universe — sub-tenants and re-parented tenants included (AB#5151, AB#5129).
        SetupSystemTenantWithRegistry(3,
            new OctoTenant("direct-child", "direct-child-db"),
            new OctoTenant("nested-under-direct-child", "nested-db"),
            new OctoTenant("reparented", "reparented-db"));

        var result = await _controller.GetAll(null);

        var list = result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeAssignableTo<IEnumerable<TenantDto>>().Subject.ToList();
        list.Select(t => t.TenantId).Should().Equal("direct-child", "nested-under-direct-child", "reparented");

        // The registry read must come from the system context, not from the per-tenant child list.
        A.CallTo(() => _tenantContext.GetChildTenantsAsync(A<IOctoAdminSession>._, A<int?>._, A<int?>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task GetAll_ShowsTheParentOfEveryNestedTenant()
    {
        SetupSystemTenantWithRegistry(3,
            new OctoTenant("top", "top-db", SystemTenantId),
            new OctoTenant("child", "child-db", "top"),
            new OctoTenant("grandchild", "grandchild-db", "child"));

        var result = await _controller.GetAll(null);

        var list = result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeAssignableTo<IEnumerable<TenantDto>>().Subject.ToList();
        list.Select(t => (t.TenantId, t.ParentTenantId)).Should().Equal(
            ("top", SystemTenantId), ("child", "top"), ("grandchild", "child"));
    }

    [Fact]
    public async Task GetAll_ShowsTheParentOfEveryNestedTenant_WhenPaged()
    {
        SetupSystemTenantWithRegistry(1, new OctoTenant("child", "child-db", "top"));

        var result = await _controller.GetAll(new PagingParams { Skip = 0, Take = 10 });

        result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<PagedResult<TenantDto>>().Subject
            .List.Should().ContainSingle(t => t.TenantId == "child" && t.ParentTenantId == "top");
    }

    [Fact]
    public async Task GetAll_LeavesTheParentEmpty_ForATenantWithoutParent()
    {
        SetupSystemTenantWithRegistry(2,
            new OctoTenant("root", "root-db"),
            new OctoTenant("child", "child-db", "root"));

        var result = await _controller.GetAll(null);

        var list = result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeAssignableTo<IEnumerable<TenantDto>>().Subject.ToList();
        list.Single(t => t.TenantId == "root").ParentTenantId.Should().BeNull();
        list.Single(t => t.TenantId == "child").ParentTenantId.Should().Be("root");
    }

    [Fact]
    public async Task GetAll_Returns403_OnAnyOtherTenant_WithoutTouchingTheRegistry()
    {
        // The registry names every tenant of the installation — on a non-system tenant that would be
        // an existence oracle (AB#4763). The 403 carries guidance but no tenant data.
        A.CallTo(() => _systemContext.TenantId).Returns(SystemTenantId);

        var result = await _controller.GetAll(null);

        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        objectResult.Value.Should().BeOfType<OperationFailedErrorDto>().Subject
            .Message.Should().Contain("system tenant");
        A.CallTo(() => _systemContext.GetAllTenantsAsync(A<IOctoAdminSession>._, A<int?>._, A<int?>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task GetAll_PassesPagingThroughUnchanged()
    {
        SetupSystemTenantWithRegistry(20, new OctoTenant("direct-child", "direct-child-db"));

        var result = await _controller.GetAll(new PagingParams { Skip = 5, Take = 10 });

        result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<PagedResult<TenantDto>>().Subject
            .TotalCount.Should().Be(20);
        A.CallTo(() => _systemContext.GetAllTenantsAsync(A<IOctoAdminSession>._, 5, 10))
            .MustHaveHappened();
    }

    [Fact]
    public async Task GetSelf_ReturnsCurrentTenantWithItsDatabaseName()
    {
        var result = await _controller.GetSelf();

        result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<TenantDto>().Subject
            .Should().Match<TenantDto>(t => t.TenantId == OwnTenantId && t.Database == OwnDatabase);
    }

    [Fact]
    public async Task GetSelf_DoesNotQueryTheChildTenantRegistry()
    {
        SetupChildTenants(1, new OctoTenant("child-a", "child-a-db"));

        await _controller.GetSelf();

        A.CallTo(() => _tenantContext.GetChildTenantsAsync(A<IOctoAdminSession>._, A<int?>._, A<int?>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task GetSelf_ReturnsBadRequest_WhenRouteCarriesNoTenant()
    {
        _controller.ControllerContext.HttpContext.Request.RouteValues.Remove("tenantId");

        var result = await _controller.GetSelf();

        result.Should().BeOfType<BadRequestObjectResult>();
    }

    private async Task<PagedResult<TenantDto>> GetPaged(PagingParams pagingParams)
    {
        var result = await _controller.Get(pagingParams);
        return result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<PagedResult<TenantDto>>().Subject;
    }

    // --- Namespace conflicts and lifecycle disclosure (AB#4762 / AB#4763) ---

    private static string GenericTenantIdConflict(string tenantId) =>
        TenantException.TenantIdNotAvailable(tenantId).Message;

    /// <summary>
    ///     An own, active child tenant whose capability flags read as <paramref name="enabled" />.
    /// </summary>
    private void SetupOwnChild(string childTenantId, params TenantCapability[] enabled)
    {
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, childTenantId))
            .Returns(true);
        A.CallTo(() => _tenantLifecycleStore.GetAsync(childTenantId, A<CancellationToken>._))
            .Returns((TenantLifecycleRecord?)null);
        A.CallTo(() => _capabilityStateReader.GetEnabledCapabilitiesAsync(_tenantContext, childTenantId))
            .Returns(enabled);
    }

    [Fact]
    public async Task Post_ReturnsGenericConflict_WhenTenantIsBeingDeleted()
    {
        const string childTenantId = "child-a";
        A.CallTo(() => _tenantLifecycleStore.GetAsync(childTenantId, A<CancellationToken>._))
            .Returns(new TenantLifecycleRecord { TenantId = childTenantId, State = TenantLifecycleState.Deleting });

        var result = await _controller.Post(childTenantId, "child-a-db");

        // Must be indistinguishable from "the id is taken by a tenant you cannot see": the lifecycle
        // store is platform-global, so a distinguishable answer would be an existence oracle.
        var error = result.Should().BeOfType<ConflictObjectResult>().Subject
            .Value.Should().BeOfType<OperationFailedErrorDto>().Subject;
        error.Message.Should().Be(GenericTenantIdConflict(childTenantId));
        error.Message.Should().NotContain("deletion");
    }

    [Fact]
    public async Task Delete_ReturnsNotFound_ForATenantOutsideTheOwnSubtree()
    {
        const string foreignTenantId = "somebody-elses-tenant";
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, foreignTenantId))
            .Returns(false);

        var result = await _controller.Delete(foreignTenantId);

        result.Should().BeOfType<NotFoundResult>();

        // Ownership must be settled before the platform-global lifecycle store is consulted, otherwise
        // the reply exposes the provisioning state of a tenant the caller cannot see (AB#4763).
        A.CallTo(() => _tenantLifecycleStore.GetAsync(A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task Delete_OfAStaleEntry_RemovesOnlyThatEntry_AndTouchesNothingKeyedByTheTenantId()
    {
        // AB#6759: the tenant was deleted from the system tenant (or its id now belongs to a tenant under another
        // parent); the caller's registry still lists it. The delete must answer 200 instead of 500 and must not drop
        // a database, fire events, tombstone the id or clear its scratch marker / retries — those would hit the
        // tenant that uses the id or the database today.
        const string staleTenantId = "stale-child";
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, staleTenantId))
            .Returns(true);
        A.CallTo(() => _tenantContext.RemoveStaleChildTenantEntryAsync(A<IOctoAdminSession>._, staleTenantId))
            .Returns(true);

        var result = await _controller.Delete(staleTenantId);

        result.Should().BeOfType<OkResult>();
        A.CallTo(() => _tenantContext.RemoveStaleChildTenantEntryAsync(A<IOctoAdminSession>._, staleTenantId))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => _tenantContext.DeleteChildTenantMetadataAsync(A<IOctoAdminSession>._, A<string>._, A<bool>._, A<bool>._))
            .MustNotHaveHappened();
        A.CallTo(() => _tenantContext.DropTenantDatabaseAsync(A<TenantDeletionHandle>._, A<string>._))
            .MustNotHaveHappened();
        A.CallTo(() => _tenantLifecycleStore.GetAsync(A<string>._, A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => _tenantLifecycleStore.MarkDeletingAsync(A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        A.CallTo(() => _tenantLifecycleStore.EnsureDeletingAsync(A<string>._, A<string>._, A<Guid>._,
            A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => _tenantSetupRetryStore.ClearAllForTenantAsync(A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        A.CallTo(() => _scratchTenantMarkerStore.DeleteAsync(A<string>._)).MustNotHaveHappened();
        A.CallTo(() => _capabilityStateReader.GetEnabledCapabilitiesAsync(A<ITenantContext>._, A<string>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task Delete_OfALiveChild_RunsTheFullDelete()
    {
        // The stale probe answers false for a live child: the regular two-phase delete follows.
        const string childTenantId = "live-child";
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, childTenantId))
            .Returns(true);
        A.CallTo(() => _tenantContext.RemoveStaleChildTenantEntryAsync(A<IOctoAdminSession>._, childTenantId))
            .Returns(false);
        A.CallTo(() => _tenantLifecycleStore.GetAsync(childTenantId, A<CancellationToken>._))
            .Returns((TenantLifecycleRecord?)null);
        A.CallTo(() => _tenantContext.DeleteChildTenantMetadataAsync(A<IOctoAdminSession>._, childTenantId, true, false))
            .Returns(new TenantDeletionHandle("live-child-db", Guid.NewGuid()));

        var result = await _controller.Delete(childTenantId);

        result.Should().BeOfType<OkResult>();
        A.CallTo(() => _tenantContext.DropTenantDatabaseAsync(A<TenantDeletionHandle>._, childTenantId))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Delete_ReturnsConflict_WhenAnOwnChildIsStillBeingCreated()
    {
        const string childTenantId = "child-a";
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, childTenantId))
            .Returns(true);
        A.CallTo(() => _tenantLifecycleStore.GetAsync(childTenantId, A<CancellationToken>._))
            .Returns(new TenantLifecycleRecord { TenantId = childTenantId, State = TenantLifecycleState.Creating });

        var result = await _controller.Delete(childTenantId);

        // The caller owns this tenant, so the reason is safe to state — and "already in use" would be
        // nonsense as the answer to a delete.
        var error = result.Should().BeOfType<ConflictObjectResult>().Subject
            .Value.Should().BeOfType<OperationFailedErrorDto>().Subject;
        error.Message.Should().Contain("still being created");
    }

    /// <summary>
    ///     AB#4829 review follow-up. Attach lacked the Deleting guard Post has: during the ~2 min
    ///     settle window an attach of the deleted tenant id succeeded and registered a tenant whose
    ///     live tombstone made every service's setup skip silently — with nothing ever requeueing
    ///     that setup once the sweep later removed the tombstone.
    /// </summary>
    [Fact]
    public async Task Attach_ReturnsGenericConflict_WhenTenantIsBeingDeleted()
    {
        const string childTenantId = "child-a";
        A.CallTo(() => _tenantLifecycleStore.GetAsync(childTenantId, A<CancellationToken>._))
            .Returns(new TenantLifecycleRecord { TenantId = childTenantId, State = TenantLifecycleState.Deleting });

        var result = await _controller.Attach(childTenantId, "child-a-db");

        var error = result.Should().BeOfType<ConflictObjectResult>().Subject
            .Value.Should().BeOfType<OperationFailedErrorDto>().Subject;
        error.Message.Should().Be(GenericTenantIdConflict(childTenantId));
        error.Message.Should().NotContain("deletion");
        A.CallTo(() => _tenantContext.AttachChildTenantAsync(A<IOctoAdminSession>._, A<string>._, A<string>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task Attach_MapsConflictTo409_LikePost()
    {
        A.CallTo(() => _tenantContext.AttachChildTenantAsync(A<IOctoAdminSession>._, "child-a-db", "child-a"))
            .Throws(TenantException.DatabaseNameNotAvailable("child-a-db"));

        var result = await _controller.Attach("child-a", "child-a-db");

        // TenantException derives from PersistenceException, so without the dedicated branch this
        // identical condition answered 400 on attach and 409 on create.
        result.Should().BeOfType<ConflictObjectResult>();
    }

    [Fact]
    public async Task Attach_MapsFormatValidationTo400_LikePost()
    {
        // The namespace gate throws ArgumentException for a format-invalid tenant id or database
        // name, before any conflict check. Attach must map it to 400 like Post — without its own
        // ArgumentException branch, the identical invalid input fell through to the generic
        // catch and answered 500.
        A.CallTo(() => _tenantContext.AttachChildTenantAsync(A<IOctoAdminSession>._, "bad$db", "child-a"))
            .Throws(new ArgumentException("Database name 'bad$db' is invalid."));

        var result = await _controller.Attach("child-a", "bad$db");

        result.Should().BeOfType<BadRequestObjectResult>().Subject
            .Value.Should().BeOfType<OperationFailedErrorDto>();
    }

    [Fact]
    public async Task Delete_LeavesTheSettleTombstone_ForTheSweep()
    {
        // AB#4829: events and setups already in flight can re-seed retry rows and resurrect the
        // dropped database for up to the settle period, and since AB#4762 nothing reclaims such a
        // shell. The delete therefore ends with an upserted Deleting tombstone (EnsureDeleting also
        // covers legacy tenants and records the database name the sweep needs to re-drop); the
        // reconciler's settle sweep completes the delete once the period has passed.
        const string childTenantId = "child-a";
        var correlationId = Guid.NewGuid();
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, childTenantId))
            .Returns(true);
        A.CallTo(() => _tenantLifecycleStore.GetAsync(childTenantId, A<CancellationToken>._))
            .Returns((TenantLifecycleRecord?)null);
        A.CallTo(() => _tenantContext.DeleteChildTenantMetadataAsync(A<IOctoAdminSession>._, childTenantId, true, false))
            .Returns(new TenantDeletionHandle("child-a-db", correlationId));

        var result = await _controller.Delete(childTenantId);

        result.Should().BeOfType<OkResult>();
        A.CallTo(() => _tenantSetupRetryStore.ClearAllForTenantAsync(childTenantId, A<CancellationToken>._))
            .MustHaveHappened();
        A.CallTo(() => _tenantLifecycleStore.EnsureDeletingAsync(childTenantId, "child-a-db", correlationId,
                A<CancellationToken>._))
            .MustHaveHappened();
        A.CallTo(() => _tenantLifecycleStore.RemoveAsync(A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        // Delete is the caller that removes the tenant for good: its archives' CrateDB tables go with
        // the database (dropStreamData: true, AB#4255).
        A.CallTo(() => _tenantContext.DeleteChildTenantMetadataAsync(A<IOctoAdminSession>._, childTenantId, true, false))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Delete_SucceedsEvenIfTheSettleTombstoneWriteFails()
    {
        // The metadata is committed and the database dropped at that point - the delete HAS happened.
        // MarkDeleting's tombstone still stands for the sweep; only the clock restamp / database name
        // is lost, which the sweep tolerates.
        const string childTenantId = "child-a";
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, childTenantId))
            .Returns(true);
        A.CallTo(() => _tenantLifecycleStore.GetAsync(childTenantId, A<CancellationToken>._))
            .Returns((TenantLifecycleRecord?)null);
        A.CallTo(() => _tenantContext.DeleteChildTenantMetadataAsync(A<IOctoAdminSession>._, childTenantId, true, false))
            .Returns(new TenantDeletionHandle("child-a-db", Guid.NewGuid()));
        A.CallTo(() => _tenantLifecycleStore.EnsureDeletingAsync(A<string>._, A<string?>._, A<Guid>._,
                A<CancellationToken>._))
            .ThrowsAsync(new TimeoutException("store down"));

        var result = await _controller.Delete(childTenantId);

        result.Should().BeOfType<OkResult>();
    }

    [Fact]
    public async Task Delete_KeepsTheTombstone_WhenTheDeleteFails()
    {
        // A failed delete leaves the tombstone for the settle sweep to arbitrate (AB#4829): tenant
        // still registered -> rollback; registry entry gone -> completion, including the re-drop of a
        // half-deleted database. Removing it here re-opened the tenant id while the tenant's state was
        // undefined - and when the drop had already happened, left an orphan that permanently blocked
        // its own database name.
        const string childTenantId = "child-a";
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, childTenantId))
            .Returns(true);
        A.CallTo(() => _tenantLifecycleStore.GetAsync(childTenantId, A<CancellationToken>._))
            .Returns((TenantLifecycleRecord?)null);
        A.CallTo(() => _tenantContext.DeleteChildTenantMetadataAsync(A<IOctoAdminSession>._, childTenantId, true, false))
            .Throws(new InvalidOperationException("mongo down"));

        var result = await _controller.Delete(childTenantId);

        result.Should().BeOfType<ObjectResult>().Subject.StatusCode.Should().Be(500);
        A.CallTo(() => _tenantLifecycleStore.RemoveAsync(A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task Delete_ReturnsTheUniformConflict_WhenTheDatabaseBelongsToAnotherInstance()
    {
        // AB#8807: the engine refuses a database another OctoMesh instance owns or registers before the record
        // deletion, with the reason-free conflict of AB#4763. The endpoint answers 409 with that text, not 404,
        // and drops nothing.
        const string childTenantId = "child-a";
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, childTenantId))
            .Returns(true);
        A.CallTo(() => _tenantLifecycleStore.GetAsync(childTenantId, A<CancellationToken>._))
            .Returns((TenantLifecycleRecord?)null);
        A.CallTo(() => _tenantContext.DeleteChildTenantMetadataAsync(A<IOctoAdminSession>._, childTenantId, true, false))
            .Throws(TenantException.DatabaseNameNotAvailable("child-a-db"));

        var result = await _controller.Delete(childTenantId);

        var error = result.Should().BeOfType<ConflictObjectResult>().Subject
            .Value.Should().BeOfType<OperationFailedErrorDto>().Subject;
        error.Message.Should().Be("Database name 'child-a-db' is not available.");
        A.CallTo(() => _tenantContext.DropTenantDatabaseAsync(A<TenantDeletionHandle>._, A<string>._))
            .MustNotHaveHappened();
        A.CallTo(() => _scratchTenantMarkerStore.DeleteAsync(A<string>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task Delete_PassesTheDeliberateOwnershipOverride_ToTheEngine()
    {
        const string childTenantId = "child-a";
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, childTenantId))
            .Returns(true);
        A.CallTo(() => _tenantLifecycleStore.GetAsync(childTenantId, A<CancellationToken>._))
            .Returns((TenantLifecycleRecord?)null);
        A.CallTo(() => _tenantContext.DeleteChildTenantMetadataAsync(A<IOctoAdminSession>._, childTenantId, true, true))
            .Returns(new TenantDeletionHandle("child-a-db", Guid.NewGuid()));

        var result = await _controller.Delete(childTenantId, overrideForeignOwnership: true);

        result.Should().BeOfType<OkResult>();
        A.CallTo(() => _tenantContext.DeleteChildTenantMetadataAsync(A<IOctoAdminSession>._, childTenantId, true, true))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => _tenantContext.DropTenantDatabaseAsync(A<TenantDeletionHandle>._, childTenantId))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Delete_RecordsTheGrantedOwnershipOverride_InTheTombstone_BeforeTheDatabaseDrop()
    {
        // AB#8807: a delete interrupted after its metadata commit is finished by the settle sweep from the
        // tombstone, so the override the engine granted is recorded there before the commit and the drop.
        const string childTenantId = "child-a";
        var correlationId = Guid.NewGuid();
        var overridden = new TenantOwnershipMarkerIdentity("octosystemgone",
            new DateTime(2026, 11, 11, 10, 15, 30, 123, DateTimeKind.Utc));
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, childTenantId))
            .Returns(true);
        A.CallTo(() => _tenantLifecycleStore.GetAsync(childTenantId, A<CancellationToken>._))
            .Returns((TenantLifecycleRecord?)null);
        A.CallTo(() => _tenantContext.DeleteChildTenantMetadataAsync(A<IOctoAdminSession>._, childTenantId, true, true))
            .Returns(new TenantDeletionHandle("child-a-db", correlationId) { OverriddenForeignMarker = overridden });

        var result = await _controller.Delete(childTenantId, overrideForeignOwnership: true);

        result.Should().BeOfType<OkResult>();
        A.CallTo(() => _tenantLifecycleStore.EnsureDeletingAsync(childTenantId, "child-a-db", correlationId,
                overridden, A<CancellationToken>._)).MustHaveHappenedOnceExactly()
            .Then(A.CallTo(() => _tenantContext.DropTenantDatabaseAsync(
                A<TenantDeletionHandle>.That.Matches(h => h.OverriddenForeignMarker == overridden), childTenantId))
                .MustHaveHappenedOnceExactly());
    }

    [Fact]
    public async Task Delete_ReportsAPendingDelete_WhenTheDropIsRefusedAfterTheRecordDeletion()
    {
        // AB#8807: another instance claimed the database after the metadata commit. The record is gone, the
        // database is left untouched and the tombstone stays - the answer says so instead of claiming that
        // nothing was deleted. The refusal itself keeps the uniform text of AB#4763.
        const string childTenantId = "child-a";
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, childTenantId))
            .Returns(true);
        A.CallTo(() => _tenantLifecycleStore.GetAsync(childTenantId, A<CancellationToken>._))
            .Returns((TenantLifecycleRecord?)null);
        A.CallTo(() => _tenantContext.DeleteChildTenantMetadataAsync(A<IOctoAdminSession>._, childTenantId, true, false))
            .Returns(new TenantDeletionHandle("child-a-db", Guid.NewGuid()));
        A.CallTo(() => _tenantContext.DropTenantDatabaseAsync(A<TenantDeletionHandle>._, childTenantId))
            .Throws(TenantException.DatabaseDropRefused("child-a-db"));

        var result = await _controller.Delete(childTenantId);

        var error = result.Should().BeOfType<ConflictObjectResult>().Subject
            .Value.Should().BeOfType<OperationFailedErrorDto>().Subject;
        error.Message.Should().StartWith("Database name 'child-a-db' is not available.");
        error.Message.Should().Contain("Tenant 'child-a' was deleted, but its database was not dropped");
        error.Message.Should().Contain("The deletion stays pending");
        error.Message.Should().NotContainAny("instance", "owner");
        A.CallTo(() => _tenantLifecycleStore.RemoveAsync(A<string>._, A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => _scratchTenantMarkerStore.DeleteAsync(A<string>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task GetLifecycle_ReturnsNotFound_ForATenantOutsideTheOwnSubtree()
    {
        const string foreignTenantId = "somebody-elses-tenant";
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, foreignTenantId))
            .Returns(false);

        var result = await _controller.GetLifecycle(foreignTenantId);

        result.Should().BeOfType<NotFoundResult>();

        // Without this gate the generic conflict above is pointless: the caller would simply read the
        // colliding tenant's database name and last error from here (AB#4763).
        A.CallTo(() => _tenantLifecycleStore.GetAsync(A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task GetLifecycle_ReturnsRecord_ForAnOwnChildTenant()
    {
        const string childTenantId = "child-a";
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, childTenantId))
            .Returns(true);
        A.CallTo(() => _tenantLifecycleStore.GetAsync(childTenantId, A<CancellationToken>._))
            .Returns(new TenantLifecycleRecord { TenantId = childTenantId, State = TenantLifecycleState.Active });

        var result = await _controller.GetLifecycle(childTenantId);

        result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<TenantLifecycleDto>().Subject
            .TenantId.Should().Be(childTenantId);
    }

    // --- Capability guard on delete / detach (AB#4255) ---

    [Fact]
    public async Task Delete_ReturnsConflict_WhenAChildCapabilityIsStillEnabled()
    {
        // Communication and Reporting own adapters/pools and report storage outside the tenant
        // database; a plain metadata delete would orphan them. The reply names exactly the enabled
        // capabilities, their disable verbs and the Dump-first advice.
        const string childTenantId = "child-a";
        SetupOwnChild(childTenantId, TenantCapability.Communication, TenantCapability.Reporting);

        var result = await _controller.Delete(childTenantId);

        var error = result.Should().BeOfType<ConflictObjectResult>().Subject
            .Value.Should().BeOfType<OperationFailedErrorDto>().Subject;
        error.Message.Should().Contain("cannot be deleted")
            .And.Contain("Communication, Reporting")
            .And.Contain("DisableCommunication, DisableReporting")
            .And.Contain("Dump")
            .And.Contain("Tenant Features")
            .And.NotContain("Stream Data");
        A.CallTo(() => _tenantLifecycleStore.MarkDeletingAsync(A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        A.CallTo(() => _tenantContext.DeleteChildTenantMetadataAsync(A<IOctoAdminSession>._, A<string>._, A<bool>._, A<bool>._))
            .MustNotHaveHappened();
        A.CallTo(() => _tenantContext.DropTenantDatabaseAsync(A<TenantDeletionHandle>._, A<string>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task Delete_ReturnsConflict_NamingEveryEnabledCapability_InFixedOrder()
    {
        const string childTenantId = "child-a";
        SetupOwnChild(childTenantId, TenantCapability.StreamData, TenantCapability.Communication,
            TenantCapability.Reporting, TenantCapability.AiServices);

        var result = await _controller.Delete(childTenantId);

        var error = result.Should().BeOfType<ConflictObjectResult>().Subject
            .Value.Should().BeOfType<OperationFailedErrorDto>().Subject;
        error.Message.Should().Contain("Stream Data, Communication, Reporting, AI Services")
            .And.Contain("DisableStreamData, DisableCommunication, DisableReporting, DisableAi");
    }

    [Fact]
    public async Task Delete_NamesAiServicesWithoutStudioHint_WhenOnlyThatFlagIsLeft()
    {
        // The Studio's Tenant Features panel has no AI toggle, so pointing there would be a dead end.
        const string childTenantId = "child-a";
        SetupOwnChild(childTenantId, TenantCapability.AiServices);

        var result = await _controller.Delete(childTenantId);

        var error = result.Should().BeOfType<ConflictObjectResult>().Subject
            .Value.Should().BeOfType<OperationFailedErrorDto>().Subject;
        error.Message.Should().Contain("AI Services").And.Contain("DisableAi").And.NotContain("Tenant Features");
    }

    [Fact]
    public async Task Delete_LeavesNoTombstone_WhenRefusedForEnabledCapabilities()
    {
        // A refused delete must not tombstone the tenant id: the settle window would block the id
        // (and the sweep would arbitrate a delete that never happened) for ~2 min (AB#4829).
        const string childTenantId = "child-a";
        SetupOwnChild(childTenantId, TenantCapability.StreamData);

        await _controller.Delete(childTenantId);

        A.CallTo(() => _tenantLifecycleStore.MarkDeletingAsync(A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        A.CallTo(() => _tenantLifecycleStore.EnsureDeletingAsync(A<string>._, A<string?>._, A<Guid>._,
                A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task Delete_DoesNotReadCapabilities_ForATenantOutsideTheOwnSubtree()
    {
        // The read resolves the child and opens its database - for a foreign tenant that would be an
        // existence oracle, so it must stay behind the ownership probe (AB#4763).
        const string foreignTenantId = "somebody-elses-tenant";
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, foreignTenantId))
            .Returns(false);

        var result = await _controller.Delete(foreignTenantId);

        result.Should().BeOfType<NotFoundResult>();
        A.CallTo(() => _capabilityStateReader.GetEnabledCapabilitiesAsync(A<ITenantContext>._, A<string>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task Delete_DoesNotReadCapabilities_WhileTheChildIsStillBeingCreated()
    {
        // Resolving a half-built tenant runs the CK auto-imports on it; the Creating guard answers first.
        const string childTenantId = "child-a";
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, childTenantId))
            .Returns(true);
        A.CallTo(() => _tenantLifecycleStore.GetAsync(childTenantId, A<CancellationToken>._))
            .Returns(new TenantLifecycleRecord { TenantId = childTenantId, State = TenantLifecycleState.Creating });

        var result = await _controller.Delete(childTenantId);

        result.Should().BeOfType<ConflictObjectResult>().Subject
            .Value.Should().BeOfType<OperationFailedErrorDto>().Subject
            .Message.Should().Contain("still being created");
        A.CallTo(() => _capabilityStateReader.GetEnabledCapabilitiesAsync(A<ITenantContext>._, A<string>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task Delete_Returns500AndWritesNoTombstone_WhenTheCapabilityStateCannotBeRead()
    {
        // An unreadable state is never "disabled": the delete does not proceed, and nothing is
        // tombstoned because nothing was deleted.
        const string childTenantId = "child-a";
        SetupOwnChild(childTenantId);
        A.CallTo(() => _capabilityStateReader.GetEnabledCapabilitiesAsync(_tenantContext, childTenantId))
            .Throws(new InvalidOperationException("mongo down"));

        var result = await _controller.Delete(childTenantId);

        result.Should().BeOfType<ObjectResult>().Subject.StatusCode.Should().Be(500);
        A.CallTo(() => _tenantLifecycleStore.MarkDeletingAsync(A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        A.CallTo(() => _tenantContext.DeleteChildTenantMetadataAsync(A<IOctoAdminSession>._, A<string>._, A<bool>._, A<bool>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task Delete_ReturnsNotFound_WhenTheChildVanishesBeforeTheCapabilityRead()
    {
        // Concurrent delete between the ownership probe and the read: the reader throws the engine's
        // not-found, which the existing TenantException branch maps to 404 - no tombstone written.
        const string childTenantId = "child-a";
        SetupOwnChild(childTenantId);
        A.CallTo(() => _capabilityStateReader.GetEnabledCapabilitiesAsync(_tenantContext, childTenantId))
            .Throws(TenantException.TenantDoesNotExist(childTenantId));

        var result = await _controller.Delete(childTenantId);

        result.Should().BeOfType<NotFoundObjectResult>();
        A.CallTo(() => _tenantLifecycleStore.MarkDeletingAsync(A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task Detach_ReturnsNotFound_ForATenantOutsideTheOwnSubtree()
    {
        // Detach used to let the engine answer a 400 naming the tenant; it now shares Delete's
        // reason-free 404 (AB#4763) and never reads a foreign tenant's capabilities.
        const string foreignTenantId = "somebody-elses-tenant";
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, foreignTenantId))
            .Returns(false);

        var result = await _controller.Detach(foreignTenantId);

        result.Should().BeOfType<NotFoundResult>();
        A.CallTo(() => _tenantContext.DetachChildTenantAsync(A<IOctoAdminSession>._, A<string>._))
            .MustNotHaveHappened();
        A.CallTo(() => _capabilityStateReader.GetEnabledCapabilitiesAsync(A<ITenantContext>._, A<string>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task Detach_ReturnsConflict_WhenAChildCapabilityIsStillEnabled()
    {
        // A detached tenant keeps its database but loses its registry entry - the archives it still
        // owns would be orphaned exactly as on delete.
        const string childTenantId = "child-a";
        SetupOwnChild(childTenantId, TenantCapability.StreamData);

        var result = await _controller.Detach(childTenantId);

        var error = result.Should().BeOfType<ConflictObjectResult>().Subject
            .Value.Should().BeOfType<OperationFailedErrorDto>().Subject;
        error.Message.Should().Contain("cannot be detached")
            .And.Contain("Stream Data")
            .And.Contain("DisableStreamData")
            .And.Contain("Dump");
        A.CallTo(() => _tenantContext.DetachChildTenantAsync(A<IOctoAdminSession>._, A<string>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task Detach_ReturnsNoContent_WhenAllCapabilitiesAreDisabled()
    {
        const string childTenantId = "child-a";
        SetupOwnChild(childTenantId);

        var result = await _controller.Detach(childTenantId);

        result.Should().BeOfType<NoContentResult>();
        A.CallTo(() => _tenantContext.DetachChildTenantAsync(A<IOctoAdminSession>._, childTenantId))
            .MustHaveHappened();
    }

    [Fact]
    public async Task Detach_MapsConflictTo409_LikeAttach()
    {
        // TenantException derives from PersistenceException, so the 400 branch used to swallow it.
        const string childTenantId = "child-a";
        SetupOwnChild(childTenantId);
        A.CallTo(() => _tenantContext.DetachChildTenantAsync(A<IOctoAdminSession>._, childTenantId))
            .Throws(TenantException.TenantIdNotAvailable(childTenantId));

        var result = await _controller.Detach(childTenantId);

        result.Should().BeOfType<ConflictObjectResult>().Subject
            .Value.Should().BeOfType<OperationFailedErrorDto>();
    }

    [Fact]
    public async Task Clear_ReturnsTheUniformConflict_WhenTheDatabaseBelongsToAnotherInstance()
    {
        // AB#8807: clearing goes through the same ownership guard as delete; its conflict answers 409 like Delete,
        // not the 400 of a plain persistence failure.
        const string childTenantId = "child-a";
        A.CallTo(() => _tenantContext.ClearChildTenantAsync(A<IOctoAdminSession>._, childTenantId))
            .Throws(TenantException.DatabaseNameNotAvailable("child-a-db"));

        var result = await _controller.Clear(childTenantId);

        var error = result.Should().BeOfType<ConflictObjectResult>().Subject
            .Value.Should().BeOfType<OperationFailedErrorDto>().Subject;
        error.Message.Should().Be("Database name 'child-a-db' is not available.");
    }

    [Fact]
    public async Task Clear_MapsPersistenceFailureTo400()
    {
        const string childTenantId = "child-a";
        A.CallTo(() => _tenantContext.ClearChildTenantAsync(A<IOctoAdminSession>._, childTenantId))
            .Throws(TenantException.TenantDoesNotExist(childTenantId));

        var result = await _controller.Clear(childTenantId);

        result.Should().BeOfType<BadRequestObjectResult>().Subject
            .Value.Should().BeOfType<OperationFailedErrorDto>();
    }

    [Fact]
    public async Task Detach_MapsTenantNotFoundTo404_WhenTheChildVanishesMidFlight()
    {
        const string childTenantId = "child-a";
        SetupOwnChild(childTenantId);
        A.CallTo(() => _tenantContext.DetachChildTenantAsync(A<IOctoAdminSession>._, childTenantId))
            .Throws(TenantException.TenantDoesNotExist(childTenantId));

        var result = await _controller.Detach(childTenantId);

        result.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task Detach_MapsPersistenceFailureTo400()
    {
        // A flag-less TenantException (neither conflict nor not-found) is a plain persistence failure.
        const string childTenantId = "child-a";
        SetupOwnChild(childTenantId);
        A.CallTo(() => _tenantContext.DetachChildTenantAsync(A<IOctoAdminSession>._, childTenantId))
            .Throws(TenantException.TenantDatabaseDoesNotExist("child-a-db"));

        var result = await _controller.Detach(childTenantId);

        result.Should().BeOfType<BadRequestObjectResult>().Subject
            .Value.Should().BeOfType<OperationFailedErrorDto>();
    }

    [Fact]
    public void BuildCapabilityConflictMessage_IsTheOperatorContract()
    {
        // The CLI prints this string raw, so wording, order and the context-based guidance (the
        // octo-cli disable verbs take no tenant argument) are part of the contract.
        var message = TenantsController.BuildCapabilityConflictMessage("child-a", "deleted",
            [TenantCapability.Communication, TenantCapability.Reporting]);

        message.Should().Be(
            "Tenant 'child-a' cannot be deleted while the following capabilities are still enabled: " +
            "Communication, Reporting. Disable them on tenant 'child-a' first: run DisableCommunication, " +
            "DisableReporting with octo-cli in a context of that tenant (UseContext or --context), or use " +
            "Refinery Studio (General > Settings > Tenant Features) of tenant 'child-a'. " +
            "If the tenant's data is still needed, create a backup with Dump before disabling.");
        message.Should().NotContain("-tid");
        message.Should().Match(m => m.All(c => c < 128), "the CLI prints the raw JSON body");
    }
    // AB#5945: recomputeDisplayNames - scoped to the own tenant or a descendant.

    [Fact]
    public async Task RecomputeDisplayNames_OwnTenant_EnqueuesAndReturnsSweepKeys()
    {
        A.CallTo(() => _displayRuleRecomputeService.EnqueueRecomputeAsync(OwnTenantId, null, A<CancellationToken>._))
            .Returns(new[] { "Test-1.0.0/Location-1" });

        var result = await _controller.RecomputeDisplayNames(OwnTenantId);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeEquivalentTo(new[] { "Test-1.0.0/Location-1" });
    }

    [Fact]
    public async Task RecomputeDisplayNames_ChildTenant_PassesTypeFilterThrough()
    {
        A.CallTo(() => _tenantContext.TryGetChildTenantContextAsync("child")).Returns(A.Fake<ITenantContext>());

        var result = await _controller.RecomputeDisplayNames("Child", "Meshmakers.Accounting/FiscalYear");

        result.Should().BeOfType<OkObjectResult>();
        A.CallTo(() => _displayRuleRecomputeService.EnqueueRecomputeAsync("child",
                "Meshmakers.Accounting/FiscalYear", A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task RecomputeDisplayNames_UnrelatedTenant_Returns404_WithoutEnqueueing()
    {
        A.CallTo(() => _tenantContext.TryGetChildTenantContextAsync("other")).Returns((ITenantContext?)null);

        var result = await _controller.RecomputeDisplayNames("other");

        result.Should().BeOfType<NotFoundResult>();
        A.CallTo(() => _displayRuleRecomputeService.EnqueueRecomputeAsync(A<string>._, A<string?>._,
            A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task RecomputeDisplayNames_UnknownType_Returns400()
    {
        A.CallTo(() => _displayRuleRecomputeService.EnqueueRecomputeAsync(OwnTenantId, "X/Nope", A<CancellationToken>._))
            .Throws(new ArgumentException("CK type 'X/Nope' does not exist"));

        var result = await _controller.RecomputeDisplayNames(OwnTenantId, "X/Nope");

        result.Should().BeOfType<BadRequestObjectResult>();
    }

    // --- AB#7192: scratch tenants ---

    private const string CreatorClientId = "agent-client";

    private void SignInAsServiceToken(string? tenantId = OwnTenantId, string? clientId = CreatorClientId)
    {
        var claims = new List<Claim>();
        if (tenantId != null)
        {
            claims.Add(new Claim("tenant_id", tenantId));
        }

        if (clientId != null)
        {
            claims.Add(new Claim("client_id", clientId));
        }

        _controller.ControllerContext.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
    }

    private void SignInAsUser()
    {
        _controller.ControllerContext.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", "user-1"), new Claim("tenant_id", OwnTenantId), new Claim("client_id", "octo-cli")],
            "Bearer"));
    }

    [Fact]
    public async Task Post_Scratch_ByAUserToken_Is403_AndWritesNoMarkerAndCreatesNothing()
    {
        SignInAsUser();

        var result = await _controller.Post("child-a", "child-a-db", scratch: true);

        var forbidden = result.Should().BeOfType<ObjectResult>().Subject;
        forbidden.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        var body = forbidden.Value.Should().BeOfType<ForbiddenErrorDto>().Subject;
        body.StatusCode.Should().Be(403, "the body agrees with the HTTP status");
        body.Message.Should().Contain("client-credentials");
        A.CallTo(() => _scratchTenantMarkerStore.SetAsync(A<string>._, A<ScratchTenantMarker>._)).MustNotHaveHappened();
        A.CallTo(() => _tenantContext.CreateChildTenantAsync(A<IOctoAdminSession>._, A<string>._, A<string>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task Post_Scratch_ByAServiceTokenOfAnotherTenant_Is403()
    {
        SignInAsServiceToken(tenantId: "some-other-tenant");

        var result = await _controller.Post("child-a", "child-a-db", scratch: true);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        A.CallTo(() => _scratchTenantMarkerStore.SetAsync(A<string>._, A<ScratchTenantMarker>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task Post_Scratch_ByAServiceTokenWithoutTenantClaim_Is403()
    {
        SignInAsServiceToken(tenantId: null);

        var result = await _controller.Post("child-a", "child-a-db", scratch: true);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task Post_Scratch_ByAServiceTokenWithoutClientId_Is403()
    {
        SignInAsServiceToken(clientId: null);

        var result = await _controller.Post("child-a", "child-a-db", scratch: true);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task Post_Scratch_ByAServiceTokenOfTheParent_RecordsTheCreator_BeforeTheTenantExists()
    {
        SignInAsServiceToken();
        ScratchTenantMarker? written = null;
        A.CallTo(() => _scratchTenantMarkerStore.SetAsync("child-a", A<ScratchTenantMarker>._))
            .Invokes((string _, ScratchTenantMarker m) => written = m);

        var result = await _controller.Post("Child-A", "child-a-db", scratch: true);

        result.Should().BeOfType<NoContentResult>();
        written.Should().NotBeNull();
        written!.ParentTenantId.Should().Be(OwnTenantId);
        written.CreatorClientId.Should().Be(CreatorClientId);
        written.CreatedAtUtc.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
        written.GrantedAtUtc.Should().BeNull();
        written.RevokedAtUtc.Should().BeNull();
        // Identity sets the tenant up the moment it is created and must find the marker then.
        A.CallTo(() => _scratchTenantMarkerStore.SetAsync("child-a", A<ScratchTenantMarker>._))
            .MustHaveHappened()
            .Then(A.CallTo(() => _tenantContext.CreateChildTenantAsync(A<IOctoAdminSession>._, "child-a-db",
                "Child-A")).MustHaveHappened());
    }

    [Fact]
    public async Task Post_Scratch_ForATakenTenantId_IsTheGenericConflict_AndLeavesTheExistingMarkerAlone()
    {
        SignInAsServiceToken();
        A.CallTo(() => _systemContext.IsTenantRegisteredAsync("child-a")).Returns(true);

        var result = await _controller.Post("child-a", "child-a-db", scratch: true);

        result.Should().BeOfType<ConflictObjectResult>().Subject.Value.Should()
            .BeOfType<OperationFailedErrorDto>().Subject.Message.Should().Be(GenericTenantIdConflict("child-a"));
        A.CallTo(() => _scratchTenantMarkerStore.SetAsync(A<string>._, A<ScratchTenantMarker>._)).MustNotHaveHappened();
        A.CallTo(() => _scratchTenantMarkerStore.DeleteAsync(A<string>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task Post_Scratch_WhenTheCreateFails_RemovesTheMarkerAgain()
    {
        SignInAsServiceToken();
        A.CallTo(() => _tenantContext.CreateChildTenantAsync(A<IOctoAdminSession>._, A<string>._, A<string>._))
            .Throws(new InvalidOperationException("boom"));

        var result = await _controller.Post("child-a", "child-a-db", scratch: true);

        result.Should().BeOfType<BadRequestObjectResult>();
        A.CallTo(() => _scratchTenantMarkerStore.DeleteIfMatchesAsync("child-a",
            A<ScratchTenantMarker>.That.Matches(m => m.CreatorClientId == CreatorClientId))).MustHaveHappened();
        A.CallTo(() => _scratchTenantMarkerStore.DeleteAsync(A<string>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task Post_WithoutTheFlag_WritesNoMarker_AndClearsAStaleOneOfAGoneTenant()
    {
        SignInAsServiceToken();

        var result = await _controller.Post("child-a", "child-a-db");

        result.Should().BeOfType<NoContentResult>();
        A.CallTo(() => _scratchTenantMarkerStore.SetAsync(A<string>._, A<ScratchTenantMarker>._)).MustNotHaveHappened();
        A.CallTo(() => _scratchTenantMarkerStore.DeleteAsync("child-a")).MustHaveHappened();
    }

    [Fact]
    public async Task Post_WithoutTheFlag_ForARegisteredTenantId_TouchesNoMarker()
    {
        A.CallTo(() => _systemContext.IsTenantRegisteredAsync("child-a")).Returns(true);

        await _controller.Post("child-a", "child-a-db");

        A.CallTo(() => _scratchTenantMarkerStore.DeleteAsync(A<string>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task Post_WithoutADatabaseName_AndWithoutAPrefix_NamesTheDatabaseAfterTheTenantId()
    {
        var result = await _controller.Post("Child-A");

        result.Should().BeOfType<NoContentResult>();
        A.CallTo(() => _tenantContext.CreateChildTenantAsync(A<IOctoAdminSession>._, "child-a", "Child-A"))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Post_WithoutADatabaseName_PrefixesTheDatabaseWithTheInstancePrefix()
    {
        _systemConfiguration.TenantDatabasePrefix = "S2_";

        var result = await _controller.Post("meshtest");

        result.Should().BeOfType<NoContentResult>();
        A.CallTo(() => _tenantContext.CreateChildTenantAsync(A<IOctoAdminSession>._, "s2_meshtest", "meshtest"))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Post_WithADatabaseName_PassesItOnUnchanged_EvenWithAPrefix()
    {
        // The engine decides about an explicit name (refused without the prefix); the controller never rewrites it.
        _systemConfiguration.TenantDatabasePrefix = "s2_";

        await _controller.Post("meshtest", "Own-Name");

        A.CallTo(() => _tenantContext.CreateChildTenantAsync(A<IOctoAdminSession>._, "Own-Name", "meshtest"))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Post_WhenTheEngineRefusesTheName_AnswersTheGenericConflict()
    {
        _systemConfiguration.TenantDatabasePrefix = "s2_";
        A.CallTo(() => _tenantContext.CreateChildTenantAsync(A<IOctoAdminSession>._, "meshtest", "meshtest"))
            .ThrowsAsync(TenantException.DatabaseNameNotAvailable("meshtest"));

        var result = await _controller.Post("meshtest", "meshtest");

        var error = result.Should().BeOfType<ConflictObjectResult>().Subject
            .Value.Should().BeOfType<OperationFailedErrorDto>().Subject;
        error.Message.Should().Be(TenantException.DatabaseNameNotAvailable("meshtest").Message);
        error.Message.Should().NotContain("s2_");
    }

    [Fact]
    public async Task Delete_RemovesTheScratchMarker()
    {
        const string childTenantId = "child-a";
        SetupOwnChild(childTenantId);

        var result = await _controller.Delete(childTenantId);

        result.Should().BeOfType<OkResult>();
        A.CallTo(() => _scratchTenantMarkerStore.DeleteAsync(childTenantId)).MustHaveHappened();
    }

    [Fact]
    public async Task Delete_Refused_KeepsTheScratchMarker()
    {
        const string childTenantId = "child-a";
        SetupOwnChild(childTenantId, TenantCapability.StreamData);

        var result = await _controller.Delete(childTenantId);

        result.Should().BeOfType<ConflictObjectResult>();
        A.CallTo(() => _scratchTenantMarkerStore.DeleteAsync(A<string>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task Detach_RemovesTheScratchMarker()
    {
        const string childTenantId = "child-a";
        SetupOwnChild(childTenantId);

        var result = await _controller.Detach(childTenantId);

        result.Should().BeOfType<NoContentResult>();
        A.CallTo(() => _scratchTenantMarkerStore.DeleteAsync(childTenantId)).MustHaveHappened();
    }

    [Fact]
    public async Task Get_Children_ShowsTheScratchMarker_OnlyOnTheScratchTenant()
    {
        SetupChildTenants(2, new OctoTenant("child-a", "child-a-db"), new OctoTenant("child-b", "child-b-db"));
        var createdAt = new DateTime(2026, 10, 22, 9, 0, 0, DateTimeKind.Utc);
        A.CallTo(() => _scratchTenantMarkerStore.GetAsync("child-a")).Returns(new ScratchTenantMarker
        {
            ParentTenantId = OwnTenantId, CreatorClientId = CreatorClientId, CreatedAtUtc = createdAt,
            RevokedAtUtc = createdAt.AddHours(1)
        });

        var result = await _controller.Get((PagingParams?)null);

        var list = result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeAssignableTo<IEnumerable<TenantDto>>().Subject.ToList();
        var scratch = list.Single(t => t.TenantId == "child-a");
        scratch.IsScratch.Should().BeTrue();
        scratch.ScratchCreatorClientId.Should().Be(CreatorClientId);
        scratch.ScratchCreatedAtUtc.Should().Be(createdAt);
        scratch.ScratchAccessRevoked.Should().BeTrue();
        var plain = list.Single(t => t.TenantId == "child-b");
        plain.IsScratch.Should().BeFalse();
        plain.ScratchCreatorClientId.Should().BeNull();
    }

    [Fact]
    public async Task Get_Children_StillListsWhenTheMarkerCannotBeRead()
    {
        SetupChildTenants(1, new OctoTenant("child-a", "child-a-db"));
        A.CallTo(() => _scratchTenantMarkerStore.GetAsync(A<string>._)).Throws(new InvalidOperationException("db"));

        var result = await _controller.Get((PagingParams?)null);

        result.Should().BeOfType<OkObjectResult>().Subject.Value.Should()
            .BeAssignableTo<IEnumerable<TenantDto>>().Subject.Should().ContainSingle()
            .Which.IsScratch.Should().BeFalse();
    }

    [Fact]
    public async Task Get_ById_ShowsTheScratchMarker()
    {
        A.CallTo(() => _tenantContext.TryGetChildTenantAsync(A<IOctoAdminSession>._, "child-a"))
            .Returns(new OctoTenant("child-a", "child-a-db"));
        A.CallTo(() => _scratchTenantMarkerStore.GetAsync("child-a")).Returns(new ScratchTenantMarker
        {
            ParentTenantId = OwnTenantId, CreatorClientId = CreatorClientId, CreatedAtUtc = DateTime.UtcNow
        });

        var result = await _controller.Get("child-a");

        var dto = result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<TenantDto>().Subject;
        dto.IsScratch.Should().BeTrue();
        dto.ScratchAccessRevoked.Should().BeFalse();
    }

    [Fact]
    public async Task Attach_OfAGoneTenantId_DropsAStaleScratchMarker()
    {
        var result = await _controller.Attach("child-a", "child-a-db");

        result.Should().BeOfType<NoContentResult>();
        A.CallTo(() => _scratchTenantMarkerStore.DeleteAsync("child-a")).MustHaveHappened();
        A.CallTo(() => _scratchTenantMarkerStore.SetAsync(A<string>._, A<ScratchTenantMarker>._)).MustNotHaveHappened();
    }

    // ---- create with a blueprint ------------------------------------------------------

    private static readonly BlueprintId StarterBlueprint = new("Starter-1.0.0");

    private void GivenBlueprintStep(IReadOnlyList<string>? missingBaseBlueprints = null,
        BlueprintApplicationResult? applyResult = null)
    {
        A.CallTo(() => _createTimeBlueprintApplier.ExistsAsync(A<BlueprintId>._)).Returns(true);
        A.CallTo(() => _createTimeBlueprintApplier.WaitForBaseBlueprintsAsync(A<string>._, A<CancellationToken>._))
            .Returns(missingBaseBlueprints ?? Array.Empty<string>());
        A.CallTo(() => _createTimeBlueprintApplier.ApplyAsync(A<string>._, A<BlueprintId>._, A<CancellationToken>._))
            .Returns(applyResult ?? BlueprintApplicationResult.Success("child-a", StarterBlueprint, [], [], 3,
                new OperationResult()));
        A.CallTo(() => _tenantContext.DeleteChildTenantMetadataAsync(A<IOctoAdminSession>._, A<string>._, true, false))
            .Returns(new TenantDeletionHandle("child-a-db", Guid.NewGuid()));
    }

    private void AssertTheCreatedTenantWasNotDeleted()
    {
        A.CallTo(() => _tenantLifecycleStore.MarkDeletingAsync(A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        A.CallTo(() => _tenantContext.DeleteChildTenantMetadataAsync(A<IOctoAdminSession>._, A<string>._, A<bool>._,
            A<bool>._)).MustNotHaveHappened();
        A.CallTo(() => _tenantContext.DropTenantDatabaseAsync(A<TenantDeletionHandle>._, A<string>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task Post_WithoutBlueprint_NeitherWaitsNorApplies()
    {
        // The MCP starter path creates without a blueprint and installs it in a later call: the create stays as it was.
        var result = await _controller.Post("child-a", "child-a-db");

        result.Should().BeOfType<NoContentResult>();
        A.CallTo(() => _tenantContext.CreateChildTenantAsync(A<IOctoAdminSession>._, "child-a-db", "child-a"))
            .MustHaveHappenedOnceExactly();
        A.CallTo(_createTimeBlueprintApplier).MustNotHaveHappened();
    }

    [Fact]
    public async Task Post_WithBlueprint_CommitsTheTenant_WaitsForTheBaseBlueprints_ThenApplies()
    {
        GivenBlueprintStep();
        var session = A.Fake<IOctoAdminSession>();
        A.CallTo(() => _tenantContext.GetAdminSessionAsync()).Returns(session);

        var result = await _controller.Post("Child-A", "child-a-db", StarterBlueprint.FullName);

        result.Should().BeOfType<NoContentResult>();
        // The blueprint never runs inside the create transaction any more.
        A.CallTo(() => _tenantContext.CreateChildTenantAsync(A<IOctoAdminSession>._, A<string>._, A<string>._,
            A<BlueprintId?>._)).MustNotHaveHappened();
        A.CallTo(() => _tenantContext.CreateChildTenantAsync(session, "child-a-db", "Child-A"))
            .MustHaveHappenedOnceExactly()
            .Then(A.CallTo(() => session.CommitTransactionAsync()).MustHaveHappened())
            .Then(A.CallTo(() => _createTimeBlueprintApplier.WaitForBaseBlueprintsAsync("child-a",
                A<CancellationToken>._)).MustHaveHappenedOnceExactly())
            .Then(A.CallTo(() => _createTimeBlueprintApplier.ApplyAsync("child-a", StarterBlueprint,
                A<CancellationToken>._)).MustHaveHappenedOnceExactly());
        AssertTheCreatedTenantWasNotDeleted();
    }

    [Fact]
    public async Task Post_WithAnUnknownBlueprint_Is400_AndCreatesNothing()
    {
        GivenBlueprintStep();
        A.CallTo(() => _createTimeBlueprintApplier.ExistsAsync(A<BlueprintId>._)).Returns(false);

        var result = await _controller.Post("child-a", "child-a-db", "Nope-1.0.0");

        result.Should().BeOfType<BadRequestObjectResult>().Subject.Value.Should().BeOfType<OperationFailedErrorDto>()
            .Subject.Message.Should().Contain("Blueprint application failed").And.Contain("Nope-1.0.0")
            .And.Contain("no tenant was created");
        A.CallTo(() => _tenantContext.CreateChildTenantAsync(A<IOctoAdminSession>._, A<string>._, A<string>._))
            .MustNotHaveHappened();
        A.CallTo(() => _createTimeBlueprintApplier.ApplyAsync(A<string>._, A<BlueprintId>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task Post_WithBlueprint_WhenTheBaseBlueprintsDoNotArrive_Is503_AndDeletesTheTenantItCreated()
    {
        GivenBlueprintStep(missingBaseBlueprints: ["System.Identity.Bootstrap"]);

        var result = await _controller.Post("child-a", "child-a-db", StarterBlueprint.FullName);

        var unavailable = result.Should().BeOfType<ObjectResult>().Subject;
        unavailable.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        var body = unavailable.Value.Should().BeAssignableTo<ApiErrorDto>().Subject;
        body.StatusCode.Should().Be(503, "the body agrees with the HTTP status");
        body.Message.Should().Contain("System.Identity.Bootstrap").And.Contain("was removed again")
            .And.Contain("Retry");
        A.CallTo(() => _createTimeBlueprintApplier.ApplyAsync(A<string>._, A<BlueprintId>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        A.CallTo(() => _tenantLifecycleStore.MarkDeletingAsync("child-a", A<CancellationToken>._))
            .MustHaveHappenedOnceExactly()
            .Then(A.CallTo(() => _tenantContext.DeleteChildTenantMetadataAsync(A<IOctoAdminSession>._, "child-a", true,
                false)).MustHaveHappenedOnceExactly())
            .Then(A.CallTo(() => _tenantContext.DropTenantDatabaseAsync(A<TenantDeletionHandle>._, "child-a"))
                .MustHaveHappenedOnceExactly());
    }

    [Fact]
    public async Task Post_WithBlueprint_WhenTheApplyFails_Is400WithTheEngineMessage_AndDeletesTheTenantItCreated()
    {
        var failed = new OperationResult();
        failed.AddMessage(new OperationMessage(MessageLevel.Error, null, 175,
            "Blueprint apply refused: the identity association 'System.Identity/AssignedRole' ..."));
        GivenBlueprintStep(applyResult: BlueprintApplicationResult.Failed(failed));

        var result = await _controller.Post("child-a", "child-a-db", StarterBlueprint.FullName);

        result.Should().BeOfType<BadRequestObjectResult>().Subject.Value.Should().BeOfType<OperationFailedErrorDto>()
            .Subject.Message.Should().StartWith("Blueprint application failed: Blueprint apply refused")
            .And.Contain("was removed again");
        A.CallTo(() => _tenantContext.DeleteChildTenantMetadataAsync(A<IOctoAdminSession>._, "child-a", true, false))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => _tenantContext.DropTenantDatabaseAsync(A<TenantDeletionHandle>._, "child-a"))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Post_WithBlueprint_WhenTheApplyThrows_Is400_AndDeletesTheTenantItCreated()
    {
        GivenBlueprintStep();
        A.CallTo(() => _createTimeBlueprintApplier.ApplyAsync(A<string>._, A<BlueprintId>._, A<CancellationToken>._))
            .Throws(new InvalidOperationException("catalog gone"));

        var result = await _controller.Post("child-a", "child-a-db", StarterBlueprint.FullName);

        result.Should().BeOfType<BadRequestObjectResult>().Subject.Value.Should().BeOfType<OperationFailedErrorDto>()
            .Subject.Message.Should().Contain("catalog gone").And.Contain("was removed again");
        A.CallTo(() => _tenantContext.DropTenantDatabaseAsync(A<TenantDeletionHandle>._, "child-a"))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Post_WithBlueprint_ForATakenTenantId_IsTheConflict_AndNeverDeletesTheExistingTenant()
    {
        // Only a tenant this request created is rolled back: a create of a taken id fails before the blueprint step.
        GivenBlueprintStep(missingBaseBlueprints: ["System.Identity.Bootstrap"]);
        A.CallTo(() => _tenantContext.CreateChildTenantAsync(A<IOctoAdminSession>._, A<string>._, A<string>._))
            .Throws(TenantException.TenantIdNotAvailable("child-a"));

        var result = await _controller.Post("child-a", "child-a-db", StarterBlueprint.FullName);

        result.Should().BeOfType<ConflictObjectResult>();
        A.CallTo(() => _createTimeBlueprintApplier.WaitForBaseBlueprintsAsync(A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        A.CallTo(() => _createTimeBlueprintApplier.ApplyAsync(A<string>._, A<BlueprintId>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        AssertTheCreatedTenantWasNotDeleted();
    }

    [Fact]
    public async Task Post_WithBlueprint_WhenTheRollBackFails_SaysTheTenantIsLeftAndHasToBeDeleted()
    {
        GivenBlueprintStep(missingBaseBlueprints: ["System.Identity.Bootstrap"]);
        A.CallTo(() => _tenantContext.DeleteChildTenantMetadataAsync(A<IOctoAdminSession>._, A<string>._, true, false))
            .Throws(new InvalidOperationException("mongo down"));

        var result = await _controller.Post("child-a", "child-a-db", StarterBlueprint.FullName);

        var unavailable = result.Should().BeOfType<ObjectResult>().Subject;
        unavailable.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        unavailable.Value.Should().BeAssignableTo<ApiErrorDto>().Subject.Message.Should()
            .Contain("could not be removed again").And.Contain("mongo down").And.Contain("delete it");
    }

    [Fact]
    public async Task Post_WithBlueprint_WhenTheWaitThrows_Is400_AndDeletesTheTenantItCreated()
    {
        GivenBlueprintStep();
        A.CallTo(() => _createTimeBlueprintApplier.WaitForBaseBlueprintsAsync(A<string>._, A<CancellationToken>._))
            .Throws(new InvalidOperationException("installations unreadable"));

        var result = await _controller.Post("child-a", "child-a-db", StarterBlueprint.FullName);

        result.Should().BeOfType<BadRequestObjectResult>().Subject.Value.Should().BeOfType<OperationFailedErrorDto>()
            .Subject.Message.Should().Contain("installations unreadable").And.Contain("was removed again");
        A.CallTo(() => _createTimeBlueprintApplier.ApplyAsync(A<string>._, A<BlueprintId>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        A.CallTo(() => _tenantContext.DropTenantDatabaseAsync(A<TenantDeletionHandle>._, "child-a"))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Post_ScratchWithBlueprint_WhenTheRollBackFails_KeepsTheMarkerOfTheTenantThatIsLeft()
    {
        SignInAsServiceToken();
        GivenBlueprintStep(missingBaseBlueprints: ["System.Identity.Bootstrap"]);
        A.CallTo(() => _tenantContext.DeleteChildTenantMetadataAsync(A<IOctoAdminSession>._, A<string>._, true, false))
            .Throws(new InvalidOperationException("mongo down"));

        var result = await _controller.Post("child-a", "child-a-db", StarterBlueprint.FullName, scratch: true);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        // The tenant is still registered, so it keeps its creator and scratch handling.
        A.CallTo(() => _scratchTenantMarkerStore.DeleteIfMatchesAsync(A<string>._, A<ScratchTenantMarker>._))
            .MustNotHaveHappened();
        A.CallTo(() => _scratchTenantMarkerStore.DeleteAsync(A<string>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task Post_ScratchWithBlueprint_WhenTheTenantIsRolledBack_RemovesItsMarker()
    {
        SignInAsServiceToken();
        GivenBlueprintStep(missingBaseBlueprints: ["System.Identity.Bootstrap"]);

        var result = await _controller.Post("child-a", "child-a-db", StarterBlueprint.FullName, scratch: true);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        A.CallTo(() => _scratchTenantMarkerStore.DeleteIfMatchesAsync("child-a", A<ScratchTenantMarker>._))
            .MustHaveHappened();
    }

    // --- Child rows the platform registry does not confirm (forged, or lost their platform row) ---

    [Fact]
    public async Task Get_ById_OfARowThePlatformRegistryDoesNotConfirm_Returns404()
    {
        // The engine answers null for a row of the caller's own registry that the platform registry does not
        // register as its child (e.g. a forged row naming another tenant's database).
        A.CallTo(() => _tenantContext.TryGetChildTenantAsync(A<IOctoAdminSession>._, "forged"))
            .Returns((OctoTenant?)null);

        var result = await _controller.Get("forged");

        result.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task Delete_OfAnUnconfirmedRow_Returns404_AndWritesNoTombstone()
    {
        // A forged row naming a database registered to nobody is not stale by the lenient rule (it may be a tenant
        // that lost its platform row), and the strict probe does not confirm it either. The delete must stop before
        // the tombstone: the settle sweep would otherwise drop the database the tombstone names.
        const string forged = "forged";
        A.CallTo(() => _tenantContext.RemoveStaleChildTenantEntryAsync(A<IOctoAdminSession>._, forged))
            .Returns(false);
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, forged)).Returns(false);

        var result = await _controller.Delete(forged);

        result.Should().BeOfType<NotFoundResult>();
        A.CallTo(() => _tenantLifecycleStore.GetAsync(A<string>._, A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => _tenantLifecycleStore.MarkDeletingAsync(A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        A.CallTo(() => _tenantContext.DeleteChildTenantMetadataAsync(A<IOctoAdminSession>._, A<string>._, A<bool>._,
            A<bool>._)).MustNotHaveHappened();
        A.CallTo(() => _capabilityStateReader.GetEnabledCapabilitiesAsync(A<ITenantContext>._, A<string>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task Delete_RemovesAStaleRow_BeforeTheOwnershipProbe()
    {
        // The stale removal touches only the caller's own registry, so it runs first; the strict probe would
        // answer false for a stale row and the row could never be cleaned up.
        const string stale = "stale-child";
        A.CallTo(() => _tenantContext.RemoveStaleChildTenantEntryAsync(A<IOctoAdminSession>._, stale)).Returns(true);
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, stale)).Returns(false);

        var result = await _controller.Delete(stale);

        result.Should().BeOfType<OkResult>();
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, A<string>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task ReRunSetup_OfAnUnrelatedTenant_Returns404_AndRequeuesNothing()
    {
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, "somebody-else"))
            .Returns(false);

        var result = await _controller.ReRunSetup("somebody-else");

        result.Should().BeOfType<NotFoundResult>();
        A.CallTo(() => _tenantLifecycleStore.RequeueForReconcileAsync(A<string>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task ReRunSetup_OfAConfirmedChild_Requeues()
    {
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, "Child-A")).Returns(true);
        A.CallTo(() => _tenantLifecycleStore.RequeueForReconcileAsync("child-a", A<CancellationToken>._))
            .Returns(new TenantLifecycleRecord { TenantId = "child-a", State = TenantLifecycleState.Creating });

        var result = await _controller.ReRunSetup("Child-A");

        result.Should().BeOfType<OkObjectResult>();
        A.CallTo(() => _tenantLifecycleStore.RequeueForReconcileAsync("child-a", A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task ReRunSetup_OfTheOwnTenant_RequeuesWithoutTheChildProbe()
    {
        A.CallTo(() => _tenantLifecycleStore.RequeueForReconcileAsync(OwnTenantId, A<CancellationToken>._))
            .Returns(new TenantLifecycleRecord { TenantId = OwnTenantId, State = TenantLifecycleState.Creating });

        var result = await _controller.ReRunSetup(OwnTenantId);

        result.Should().BeOfType<OkObjectResult>();
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, A<string>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task ClearCache_OfAnUnrelatedTenant_Returns404_AndPublishesNoEvent()
    {
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, "somebody-else"))
            .Returns(false);

        var result = await _controller.ClearCache("somebody-else");

        result.Should().BeOfType<NotFoundResult>();
        A.CallTo(() => _distributionEventHubService.PublishAsync(A<PreUpdateTenant>._, A<CancellationToken?>._)).MustNotHaveHappened();
        A.CallTo(() => _distributionEventHubService.PublishAsync(A<PosUpdateTenant>._, A<CancellationToken?>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task ClearCache_OfAConfirmedChild_PublishesTheUpdateEvents()
    {
        A.CallTo(() => _tenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, "child-a")).Returns(true);

        var result = await _controller.ClearCache("child-a");

        result.Should().BeOfType<OkObjectResult>();
        A.CallTo(() => _distributionEventHubService.PublishAsync(A<PreUpdateTenant>._, A<CancellationToken?>._)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _distributionEventHubService.PublishAsync(A<PosUpdateTenant>._, A<CancellationToken?>._)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task ReRunSetup_FromTheSystemTenant_MayRequeueAnyTenant()
    {
        // The platform operator re-opens also a create that failed before its registry rows were written.
        var systemTenantId = _systemConfiguration.SystemTenantId;
        var systemTenantContext = A.Fake<ITenantContext>();
        A.CallTo(() => systemTenantContext.TenantId).Returns(systemTenantId);
        A.CallTo(() => _systemContext.TryFindTenantContextAsync(systemTenantId)).Returns(systemTenantContext);
        _controller.ControllerContext.HttpContext.Request.RouteValues["tenantId"] = systemTenantId;
        A.CallTo(() => _tenantLifecycleStore.RequeueForReconcileAsync("orphan", A<CancellationToken>._))
            .Returns(new TenantLifecycleRecord { TenantId = "orphan", State = TenantLifecycleState.Creating });

        var result = await _controller.ReRunSetup("orphan");

        result.Should().BeOfType<OkObjectResult>();
        A.CallTo(() => systemTenantContext.IsChildTenantExistingAsync(A<IOctoAdminSession>._, A<string>._))
            .MustNotHaveHappened();
    }
}
