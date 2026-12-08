using FakeItEasy;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services;
using Meshmakers.Octo.Backend.AssetRepositoryServices.TenantApi.v1.Controllers;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.DisplayRules;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.TenantLifecycle;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Services.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace AssetRepositoryServices.UnitTests.TenantApi;

/// <summary>
///     <c>POST {tenantId}/v1/tenants/move</c>. The engine checks everything first as a dry run (reach of the
///     calling tenant included), then the scratch rule, then the move; every refusal answers problem details with its
///     code, status and step and moves nothing; the answer lists the identity links of former ancestors per item.
///     Client mirrors that a former ancestor still tracks in the moved tenants refuse the move before any
///     write, naming each; a dry run lists them.
/// </summary>
public class TenantsControllerMoveTests
{
    private const string OwnTenantId = "admin1";

    private readonly ISystemContext _systemContext = A.Fake<ISystemContext>();
    private readonly ITenantContext _tenantContext = A.Fake<ITenantContext>();
    private readonly ITenantCapabilityStateReader _capabilityStateReader = A.Fake<ITenantCapabilityStateReader>();
    private readonly IScratchTenantMarkerStore _scratchTenantMarkerStore = A.Fake<IScratchTenantMarkerStore>();
    private readonly TenantsController _controller;

    public TenantsControllerMoveTests()
    {
        var octoService = A.Fake<IOctoService>();
        A.CallTo(() => octoService.SystemContext).Returns(_systemContext);
        A.CallTo(() => _systemContext.TryFindTenantContextAsync(OwnTenantId)).Returns(_tenantContext);
        A.CallTo(() => _tenantContext.TenantId).Returns(OwnTenantId);
        A.CallTo(() => _scratchTenantMarkerStore.GetAsync(A<string>._)).Returns((ScratchTenantMarker?)null);

        _controller = new TenantsController(octoService, A.Fake<IDistributionEventHubService>(),
            A.Fake<ITenantLifecycleStore>(), A.Fake<ITenantSetupRetryStore>(), A.Fake<ILogger<TenantsController>>(),
            _capabilityStateReader, A.Fake<IDisplayRuleRecomputeService>(), _scratchTenantMarkerStore,
            Options.Create(new OctoSystemConfiguration()), A.Fake<ICreateTimeBlueprintApplier>());
        var httpContext = new DefaultHttpContext();
        httpContext.Request.RouteValues["tenantId"] = OwnTenantId;
        _controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
    }

    private static TenantMovePlan Plan(bool dryRun, bool moved, params string[] formerAncestors) =>
        Plan(dryRun, moved, formerAncestors, ["t1"]);

    private static TenantMovePlan Plan(bool dryRun, bool moved, string[] formerAncestors, string[] movedTenantIds) =>
        new("t1", "t1", "o1", "n1",
            [new TenantMoveRegistryChange("octosystem", "update", "platform row")],
            formerAncestors, movedTenantIds, dryRun, moved);

    private void EngineAnswers(params string[] formerAncestors) => EngineAnswersMoving(formerAncestors, ["t1"]);

    private void EngineAnswersMoving(string[] formerAncestors, string[] movedTenantIds)
    {
        A.CallTo(() => _tenantContext.MoveChildTenantAsync("t1", "n1", true))
            .Returns(Plan(true, false, formerAncestors, movedTenantIds));
        A.CallTo(() => _tenantContext.MoveChildTenantAsync("t1", "n1", false))
            .Returns(Plan(false, true, formerAncestors, movedTenantIds));
        foreach (var ancestor in formerAncestors)
        {
            Tracks(ancestor);
        }
    }

    /// <summary>The ClientMirror rows <paramref name="trackingTenantId" /> keeps (client id, child tenant).</summary>
    private void Tracks(string trackingTenantId, params (string ClientId, string ChildTenantId)[] mirrors)
    {
        var context = A.Fake<ITenantContext>();
        var repository = A.Fake<ITenantRepository>();
        A.CallTo(() => _systemContext.TryFindTenantContextAsync(trackingTenantId)).Returns(context);
        A.CallTo(() => context.GetTenantRepositoryAsAdmin()).Returns(repository);
        A.CallTo(() => context.GetAdminSessionAsync()).Returns(A.Fake<IOctoAdminSession>());
        A.CallTo(() => repository.GetRtEntitiesByTypeAsync(A<IOctoSession>._, TenantMoveReport.ClientMirrorCkTypeId,
                A<RtEntityQueryOptions>._, null, null))
            .Returns(ResultSet(mirrors.Select(m => Entity(("ParentClientId", m.ClientId),
                ("ParentTenantId", trackingTenantId), ("ChildTenantId", m.ChildTenantId))).ToArray()));
    }

    private void RealMoveMustNotHaveHappened() =>
        A.CallTo(() => _tenantContext.MoveChildTenantAsync(A<string>._, A<string>._, false)).MustNotHaveHappened();

    private void EngineRefuses(string code, string step = TenantMoveSteps.Check) =>
        A.CallTo(() => _tenantContext.MoveChildTenantAsync(A<string>._, A<string>._, A<bool>._))
            .Throws(new TenantMoveException(code, step, $"refused: {code}"));

    private static ProblemDetails Problem(IActionResult result, int status)
    {
        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(status);
        objectResult.ContentTypes.Should().Contain("application/problem+json");
        return objectResult.Value.Should().BeOfType<ProblemDetails>().Subject;
    }

    [Fact]
    public async Task Move_ChecksAsDryRunFirst_ThenMoves_AndReturnsTheResult()
    {
        EngineAnswers();

        var result = await _controller.Move("t1", "n1");

        var dto = result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<TenantMoveResultDto>()
            .Subject;
        dto.Moved.Should().BeTrue();
        dto.DryRun.Should().BeFalse();
        dto.NewParentTenantId.Should().Be("n1");
        dto.RegistryChanges.Should().ContainSingle(c => c.Change == "update");
        A.CallTo(() => _tenantContext.MoveChildTenantAsync("t1", "n1", true)).MustHaveHappenedOnceExactly()
            .Then(A.CallTo(() => _tenantContext.MoveChildTenantAsync("t1", "n1", false)).MustHaveHappenedOnceExactly());
    }

    [Fact]
    public async Task Move_DryRun_NeverCallsTheRealMove()
    {
        EngineAnswers();

        var result = await _controller.Move("t1", "n1", dryRun: true);

        result.Should().BeOfType<OkObjectResult>().Subject.Value.As<TenantMoveResultDto>().DryRun.Should().BeTrue();
        A.CallTo(() => _tenantContext.MoveChildTenantAsync(A<string>._, A<string>._, false)).MustNotHaveHappened();
    }

    [Fact]
    public async Task Move_WhileCapabilitiesAreEnabled_IsNotRefused()
    {
        // Unlike detach a move keeps the tenant registered, so its archives, adapters and pools stay owned.
        EngineAnswers();
        A.CallTo(() => _capabilityStateReader.GetEnabledCapabilitiesAsync(A<ITenantContext>._, A<string>._))
            .Returns([TenantCapability.StreamData, TenantCapability.Communication]);

        var result = await _controller.Move("t1", "n1");

        result.Should().BeOfType<OkObjectResult>();
        A.CallTo(() => _capabilityStateReader.GetEnabledCapabilitiesAsync(A<ITenantContext>._, A<string>._))
            .MustNotHaveHappened();
    }

    [Theory]
    [InlineData(TenantMoveErrorCodes.TenantManagementRequired, StatusCodes.Status403Forbidden)]
    [InlineData(TenantMoveErrorCodes.SystemTenant, StatusCodes.Status400BadRequest)]
    [InlineData(TenantMoveErrorCodes.TargetIsTenant, StatusCodes.Status400BadRequest)]
    [InlineData(TenantMoveErrorCodes.Cycle, StatusCodes.Status409Conflict)]
    [InlineData(TenantMoveErrorCodes.AlreadyChild, StatusCodes.Status409Conflict)]
    [InlineData(TenantMoveErrorCodes.TenantNotFound, StatusCodes.Status404NotFound)]
    [InlineData(TenantMoveErrorCodes.NewParentNotFound, StatusCodes.Status404NotFound)]
    [InlineData(TenantMoveErrorCodes.OwnedByAnotherInstance, StatusCodes.Status409Conflict)]
    [InlineData(TenantMoveErrorCodes.ConcurrentChange, StatusCodes.Status409Conflict)]
    public async Task Move_Refused_AnswersProblemDetailsWithCodeAndStep_AndMovesNothing(string code, int status)
    {
        EngineRefuses(code);

        var result = await _controller.Move("t1", "n1");

        var problem = Problem(result, status);
        problem.Extensions["code"].Should().Be(code);
        problem.Extensions["step"].Should().Be(TenantMoveSteps.Check);
        problem.Extensions["message"].Should().Be($"refused: {code}");
        A.CallTo(() => _tenantContext.MoveChildTenantAsync(A<string>._, A<string>._, false)).MustNotHaveHappened();
    }

    [Theory]
    [InlineData(TenantMoveErrorCodes.Failed, TenantMoveSteps.NewParentRow)]
    [InlineData(TenantMoveErrorCodes.OutcomeUnknown, TenantMoveSteps.Commit)]
    public async Task Move_FailedStep_Answers500NamingTheStep(string code, string step)
    {
        A.CallTo(() => _tenantContext.MoveChildTenantAsync("t1", "n1", true)).Returns(Plan(true, false));
        A.CallTo(() => _tenantContext.MoveChildTenantAsync("t1", "n1", false))
            .Throws(new TenantMoveException(code, step, "failed"));

        var result = await _controller.Move("t1", "n1");

        var problem = Problem(result, StatusCodes.Status500InternalServerError);
        problem.Extensions["code"].Should().Be(code);
        problem.Extensions["step"].Should().Be(step);
    }

    [Fact]
    public async Task Move_OfAScratchTenantOfItsCurrentParent_IsRefused_AndMovesNothing()
    {
        EngineAnswers();
        A.CallTo(() => _scratchTenantMarkerStore.GetAsync("t1")).Returns(new ScratchTenantMarker
        {
            ParentTenantId = "o1", CreatorClientId = "agent", CreatedAtUtc = DateTime.UtcNow
        });

        var result = await _controller.Move("t1", "n1");

        Problem(result, StatusCodes.Status409Conflict).Extensions["code"].Should()
            .Be(TenantMoveErrorCodes.ScratchTenant);
        A.CallTo(() => _tenantContext.MoveChildTenantAsync(A<string>._, A<string>._, false)).MustNotHaveHappened();
    }

    [Fact]
    public async Task Move_WithAStaleScratchRecordOfAnotherParent_Moves()
    {
        // The record is honoured only while it names the actual parent; a stale one orphans nothing.
        EngineAnswers();
        A.CallTo(() => _scratchTenantMarkerStore.GetAsync("t1")).Returns(new ScratchTenantMarker
        {
            ParentTenantId = "someone-else", CreatorClientId = "agent", CreatedAtUtc = DateTime.UtcNow
        });

        var result = await _controller.Move("t1", "n1");

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task Move_ListsTheIdentityLinksOfFormerAncestors_PerItemWithItsEffect()
    {
        EngineAnswers("o1");
        var movedTenant = A.Fake<ITenantContext>();
        var repository = A.Fake<ITenantRepository>();
        A.CallTo(() => _systemContext.TryFindTenantContextAsync("t1")).Returns(movedTenant);
        A.CallTo(() => movedTenant.GetTenantRepositoryAsAdmin()).Returns(repository);
        A.CallTo(() => movedTenant.GetAdminSessionAsync()).Returns(A.Fake<IOctoAdminSession>());

        var providerOfFormer = Entity(("Name", "ParentTenant_o1"), ("ParentTenantId", "o1"), ("IsEnabled", true));
        var providerOfNew = Entity(("Name", "ParentTenant_n1"), ("ParentTenantId", "n1"), ("IsEnabled", true));
        var mirrored = Entity(("ClientId", "o1-app"), ("ProvisionedByParentTenantId", "O1"));
        var ownClient = Entity(("ClientId", "own-app"));
        A.CallTo(() => repository.GetRtEntitiesByTypeAsync(A<IOctoSession>._,
                TenantMoveReport.OctoTenantIdentityProviderCkTypeId, A<RtEntityQueryOptions>._, null, null))
            .Returns(ResultSet(providerOfFormer, providerOfNew));
        A.CallTo(() => repository.GetRtEntitiesByTypeAsync(A<IOctoSession>._, TenantMoveReport.ClientCkTypeId,
                A<RtEntityQueryOptions>._, null, null))
            .Returns(ResultSet(mirrored, ownClient));

        var result = await _controller.Move("t1", "n1");

        var dto = result.Should().BeOfType<OkObjectResult>().Subject.Value.As<TenantMoveResultDto>();
        dto.FormerAncestors.Should().Equal("o1");
        dto.AffectedLinks.Should().HaveCount(2);
        var provider = dto.AffectedLinks.Single(l => l.Type == TenantMoveAffectedLinkDto.OctoTenantIdentityProviderType);
        provider.Name.Should().Be("ParentTenant_o1");
        provider.FormerAncestorTenantId.Should().Be("o1");
        provider.Id.Should().Be(providerOfFormer.RtId.ToString());
        provider.Effect.Should().Contain("Enforce").And.Contain("Warn");
        var client = dto.AffectedLinks.Single(l => l.Type == TenantMoveAffectedLinkDto.MirroredClientType);
        client.Name.Should().Be("o1-app");
        client.FormerAncestorTenantId.Should().Be("o1");
        // Untracked by o1 (no ClientMirror row): an ordinary client of t1 after the move.
        client.Effect.Should().Contain("no longer tracks this mirror").And.Contain("ordinary client");
        dto.UncheckedTenantIds.Should().BeEmpty();
        dto.Summary.Should().Contain("2 identity link(s)");
    }

    [Fact]
    public async Task Move_WhenATenantsIdentityDataCannotBeRead_NamesItAsUnchecked()
    {
        EngineAnswers("o1");
        A.CallTo(() => _systemContext.TryFindTenantContextAsync("t1")).Returns((ITenantContext?)null);

        var result = await _controller.Move("t1", "n1");

        var dto = result.Should().BeOfType<OkObjectResult>().Subject.Value.As<TenantMoveResultDto>();
        dto.Moved.Should().BeTrue();
        dto.UncheckedTenantIds.Should().Equal("t1");
        dto.Summary.Should().Contain("could not be checked");
    }

    [Fact]
    public async Task Move_WhenTheFormerParentTracksAMirror_IsRefusedNamingIt_AndMovesNothing()
    {
        EngineAnswers("o1");
        Tracks("o1", ("o1-app", "t1"), ("o1-app", "elsewhere"));

        var result = await _controller.Move("t1", "n1");

        var problem = Problem(result, StatusCodes.Status409Conflict);
        problem.Extensions["code"].Should().Be(TenantMoveProblemCodes.MirroredClientsTracked);
        problem.Extensions["step"].Should().Be(TenantMoveSteps.Check);
        var mirror = problem.Extensions["mirrors"].Should().BeAssignableTo<IReadOnlyList<TenantMoveTrackedMirrorDto>>()
            .Subject.Should().ContainSingle().Subject;
        mirror.ClientId.Should().Be("o1-app");
        mirror.TrackingTenantId.Should().Be("o1");
        mirror.TenantId.Should().Be("t1");
        problem.Detail.Should().Contain("client 'o1-app' tracked by 'o1' in 't1'")
            .And.Contain("UnprovisionClientFromTenant").And.Contain("Nothing was changed");
        RealMoveMustNotHaveHappened();
    }

    [Fact]
    public async Task Move_WhenAHigherFormerAncestorTracksAMirrorInADescendant_IsRefused_AndMovesNothing()
    {
        EngineAnswersMoving(["o1", "g1"], ["t1", "t2"]);
        Tracks("g1", ("g1-app", "t2"));

        var result = await _controller.Move("t1", "n1");

        var problem = Problem(result, StatusCodes.Status409Conflict);
        problem.Extensions["code"].Should().Be(TenantMoveProblemCodes.MirroredClientsTracked);
        problem.Detail.Should().Contain("client 'g1-app' tracked by 'g1' in 't2'");
        RealMoveMustNotHaveHappened();
    }

    [Fact]
    public async Task Move_MirrorsTrackedByAnAncestorThatStaysAnAncestor_DoNotBlock()
    {
        // c1 is an ancestor before and after the move (not in FormerAncestors): its mirrors keep a valid owner.
        EngineAnswers("o1");
        Tracks("c1", ("c1-app", "t1"));

        var result = await _controller.Move("t1", "n1");

        var dto = result.Should().BeOfType<OkObjectResult>().Subject.Value.As<TenantMoveResultDto>();
        dto.Moved.Should().BeTrue();
        dto.TrackedMirrors.Should().BeEmpty();
        A.CallTo(() => _systemContext.TryFindTenantContextAsync("c1")).MustNotHaveHappened();
    }

    [Fact]
    public async Task Move_WithoutTrackedMirrorsInTheMovedTenants_Moves()
    {
        EngineAnswers("o1");
        Tracks("o1", ("o1-app", "sibling"));

        var result = await _controller.Move("t1", "n1");

        var dto = result.Should().BeOfType<OkObjectResult>().Subject.Value.As<TenantMoveResultDto>();
        dto.Moved.Should().BeTrue();
        dto.TrackedMirrors.Should().BeEmpty();
        A.CallTo(() => _tenantContext.MoveChildTenantAsync("t1", "n1", false)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Move_DryRun_ListsTheTrackedMirrors_AndWritesNothing()
    {
        EngineAnswersMoving(["o1", "g1"], ["t1", "t2"]);
        Tracks("o1", ("o1-app", "t1"));
        Tracks("g1", ("g1-app", "t2"));

        var result = await _controller.Move("t1", "n1", dryRun: true);

        var dto = result.Should().BeOfType<OkObjectResult>().Subject.Value.As<TenantMoveResultDto>();
        dto.DryRun.Should().BeTrue();
        dto.TrackedMirrors.Select(m => $"{m.ClientId}|{m.TrackingTenantId}|{m.TenantId}").Should()
            .Equal("g1-app|g1|t2", "o1-app|o1|t1");
        dto.Summary.Should().Contain("refused while 2 client mirror(s) are tracked");
        RealMoveMustNotHaveHappened();
    }

    [Fact]
    public async Task Move_WhenAFormerAncestorsTrackingRowsCannotBeRead_IsRefused_AndMovesNothing()
    {
        EngineAnswers("o1");
        A.CallTo(() => _systemContext.TryFindTenantContextAsync("o1")).Returns((ITenantContext?)null);

        var result = await _controller.Move("t1", "n1");

        var problem = Problem(result, StatusCodes.Status500InternalServerError);
        problem.Extensions["code"].Should().Be(TenantMoveErrorCodes.Failed);
        problem.Detail.Should().Contain("'o1'").And.Contain("Nothing was changed");
        RealMoveMustNotHaveHappened();
    }

    private static RtEntity Entity(params (string Name, object Value)[] attributes)
    {
        var entity = new RtEntity { RtId = OctoObjectId.GenerateNewId() };
        foreach (var (name, value) in attributes)
        {
            entity.SetAttributeRawValue(name, value);
        }

        return entity;
    }

    private static IResultSet<RtEntity> ResultSet(params RtEntity[] items)
    {
        var resultSet = A.Fake<IResultSet<RtEntity>>();
        A.CallTo(() => resultSet.Items).Returns(items);
        A.CallTo(() => resultSet.TotalCount).Returns(items.Length);
        return resultSet;
    }
}
