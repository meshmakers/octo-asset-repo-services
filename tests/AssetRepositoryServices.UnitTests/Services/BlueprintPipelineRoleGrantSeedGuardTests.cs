using System.Security.Claims;
using FakeItEasy;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AssetRepositoryServices.UnitTests.Services;

/// <summary>
///     AB#6550 - a blueprint seed with a pipeline role grant for ALL adapters may only be installed, re-applied or
///     updated by a caller of the target tenant that holds UserManagement. Every entry point of a blueprint apply in this
///     service (REST <c>blueprints/apply</c> and <c>blueprints/updates/apply</c>, GraphQL <c>blueprints.install</c> and
///     <c>blueprints.applyUpdate</c>, the tenant create with a blueprint) reaches the engine's BlueprintService, which asks
///     this guard before it writes; the tests below give the guard the caller each entry point has. The bot's ImportRt
///     job is no blueprint apply and has no HTTP caller: the guard refuses there too, and the communication controller
///     ignores a grant that does not match the installed blueprint's seed (controller tests, abuse case A13).
/// </summary>
public class BlueprintPipelineRoleGrantSeedGuardTests
{
    private const string TenantId = "shop";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly IHttpContextAccessor _accessor = A.Fake<IHttpContextAccessor>();

    private BlueprintPipelineRoleGrantSeedGuard CreateGuard() =>
        new(_accessor, NullLogger<BlueprintPipelineRoleGrantSeedGuard>.Instance);

    private static ClaimsPrincipal Caller(string tokenTenant, params string[] roles) =>
        new(new ClaimsIdentity(
            new[] { new Claim("sub", "user-1"), new Claim("tenant_id", tokenTenant) }
                .Concat(roles.Select(r => new Claim("role", r))), "Bearer"));

    private void GivenHttpCaller(ClaimsPrincipal? principal)
    {
        if (principal == null)
        {
            A.CallTo(() => _accessor.HttpContext).Returns(null);
            return;
        }

        A.CallTo(() => _accessor.HttpContext).Returns(new DefaultHttpContext { User = principal });
    }

    private static RtEntityTcDto Grant(object? scope, string typeId = "System.Communication/PipelineRoleGrant")
    {
        var entity = new RtEntityTcDto
        {
            RtId = new OctoObjectId("6a0e000000000000000d0001"),
            CkTypeId = new RtCkId<CkTypeId>(typeId),
            RtWellKnownName = "app-pipeline-grant"
        };
        if (scope != null)
        {
            entity.Attributes.Add(new RtAttributeTcDto
            {
                Id = new RtCkId<CkAttributeId>("System.Communication/GrantScope"), Value = scope
            });
        }

        return entity;
    }

    private static BlueprintSeedGuardContext Seed(BlueprintSeedGuardOperation operation, params RtEntityTcDto[] entities) =>
        new()
        {
            TenantId = TenantId,
            RequestedBlueprintId = new BlueprintId("App-1.0.0"),
            BlueprintId = new BlueprintId("App-1.0.0"),
            Operation = operation,
            Entities = entities
        };

    [Theory]
    [InlineData(BlueprintSeedGuardOperation.Install)] // REST blueprints/apply, GraphQL blueprints.install
    [InlineData(BlueprintSeedGuardOperation.ReApply)] // REST blueprints/apply?force, GraphQL install(force)
    [InlineData(BlueprintSeedGuardOperation.Update)] // REST blueprints/updates/apply, GraphQL blueprints.applyUpdate
    public async Task AllAdaptersGrant_TenantCallerWithUserManagement_IsAllowed(BlueprintSeedGuardOperation operation)
    {
        GivenHttpCaller(Caller(TenantId, "DataModelManagement", "UserManagement"));

        var refusals = await CreateGuard().EvaluateAsync(Seed(operation, Grant("AllAdapters")), Ct);

        refusals.Should().BeEmpty();
    }

    [Theory]
    [InlineData(BlueprintSeedGuardOperation.Install)]
    [InlineData(BlueprintSeedGuardOperation.ReApply)]
    [InlineData(BlueprintSeedGuardOperation.Update)]
    public async Task AllAdaptersGrant_TenantCallerWithoutUserManagement_IsRefused(BlueprintSeedGuardOperation operation)
    {
        // A blueprint manager (DataModelManagement, AdminPanelManagement) without UserManagement.
        GivenHttpCaller(Caller(TenantId, "DataModelManagement", "AdminPanelManagement"));

        var refusals = await CreateGuard().EvaluateAsync(Seed(operation, Grant("AllAdapters")), Ct);

        var refusal = refusals.Should().ContainSingle().Subject;
        refusal.Reason.Should().Be(BlueprintPipelineRoleGrantSeedGuard.UserManagementRequiredReason);
        refusal.EntityKey.Should().Be("app-pipeline-grant");
        refusal.CkTypeId.Should().Be("System.Communication/PipelineRoleGrant");
        refusal.Message.Should().Contain("UserManagement");
    }

    [Fact]
    public async Task AllAdaptersGrant_TenantCreateByAParentAdministrator_IsRefused()
    {
        // CreateTimeBlueprintApplier: POST tenants?blueprintId= runs with the token of the parent (system) tenant.
        GivenHttpCaller(Caller("OctoSystem", "TenantManagement", "UserManagement"));

        var refusals = await CreateGuard().EvaluateAsync(Seed(BlueprintSeedGuardOperation.Install,
            Grant("AllAdapters")), Ct);

        refusals.Should().ContainSingle().Which.Reason.Should()
            .Be(BlueprintPipelineRoleGrantSeedGuard.NoTenantCallerReason);
    }

    [Fact]
    public async Task AllAdaptersGrant_WithoutAnHttpCaller_IsRefused()
    {
        // Background applies (bot job, hosted services) carry no HTTP context.
        GivenHttpCaller(null);

        var refusals = await CreateGuard().EvaluateAsync(Seed(BlueprintSeedGuardOperation.Install,
            Grant("AllAdapters")), Ct);

        refusals.Should().ContainSingle().Which.Reason.Should()
            .Be(BlueprintPipelineRoleGrantSeedGuard.NoTenantCallerReason);
    }

    [Fact]
    public async Task AllAdaptersGrant_UnauthenticatedPrincipal_IsRefused()
    {
        GivenHttpCaller(new ClaimsPrincipal(new ClaimsIdentity()));

        var refusals = await CreateGuard().EvaluateAsync(Seed(BlueprintSeedGuardOperation.Install,
            Grant("AllAdapters")), Ct);

        refusals.Should().ContainSingle().Which.Reason.Should()
            .Be(BlueprintPipelineRoleGrantSeedGuard.NoTenantCallerReason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("ListedAdapters")]
    [InlineData("0")]
    [InlineData(0)]
    public async Task ListedAdaptersGrant_NeedsNoUserManagement(object? scope)
    {
        GivenHttpCaller(Caller(TenantId, "DataModelManagement"));

        var refusals = await CreateGuard().EvaluateAsync(Seed(BlueprintSeedGuardOperation.Install, Grant(scope)), Ct);

        refusals.Should().BeEmpty();
    }

    [Theory]
    [InlineData("AllAdapters")]
    [InlineData("allAdapters")]
    [InlineData(1)]
    [InlineData(1L)]
    [InlineData("1")]
    [InlineData("SomethingNew")]
    public async Task AnyScopeThatIsNotPlainlyListed_CountsAsAllAdapters(object scope)
    {
        GivenHttpCaller(Caller(TenantId, "DataModelManagement"));

        var refusals = await CreateGuard().EvaluateAsync(Seed(BlueprintSeedGuardOperation.Install, Grant(scope)), Ct);

        refusals.Should().ContainSingle();
    }

    [Theory]
    [InlineData("System.Communication-4.27.0/PipelineRoleGrant-1")]
    [InlineData("System.Communication/PipelineRoleGrant")]
    public async Task VersionedGrantTypeIds_AreRecognised(string typeId)
    {
        GivenHttpCaller(null);

        var refusals = await CreateGuard().EvaluateAsync(Seed(BlueprintSeedGuardOperation.Install,
            Grant("AllAdapters", typeId)), Ct);

        refusals.Should().ContainSingle();
    }

    [Theory]
    [InlineData("Shop/PipelineRoleGrant")]
    [InlineData("System.Communication/Adapter")]
    public async Task OtherTypes_AreNotJudged(string typeId)
    {
        GivenHttpCaller(null);

        var refusals = await CreateGuard().EvaluateAsync(Seed(BlueprintSeedGuardOperation.Install,
            Grant("AllAdapters", typeId)), Ct);

        refusals.Should().BeEmpty();
    }

    // ------------------------------------------------------------ duplicate attributes (fail closed)

    private static RtEntityTcDto WithAttribute(RtEntityTcDto entity, string attributeId, object value)
    {
        entity.Attributes.Add(new RtAttributeTcDto { Id = new RtCkId<CkAttributeId>(attributeId), Value = value });
        return entity;
    }

    [Fact]
    public async Task DuplicateAllAdaptersGrant_WithoutUserManagement_IsRefused()
    {
        // The first GrantScope says ListedAdapters, a second id of the same attribute (another version) says
        // AllAdapters. Reading only the first would let a caller without UserManagement install an all-adapters grant.
        GivenHttpCaller(Caller(TenantId, "DataModelManagement"));
        var grant = WithAttribute(Grant("ListedAdapters"), "System.Communication-4.27.0/GrantScope", "AllAdapters");

        var refusals = await CreateGuard().EvaluateAsync(Seed(BlueprintSeedGuardOperation.Install, grant), Ct);

        var refusal = refusals.Should().ContainSingle().Subject;
        refusal.Reason.Should().Be(BlueprintPipelineRoleGrantSeedGuard.DuplicateAttributeReason);
        refusal.Message.Should().Contain("GrantScope");
    }

    [Fact]
    public async Task DuplicateGrantAttribute_IsRefusedEvenForAUserManagementCaller()
    {
        // Which value the import keeps is not defined, so nobody can install such a grant.
        GivenHttpCaller(Caller(TenantId, "DataModelManagement", "UserManagement"));
        var grant = WithAttribute(WithAttribute(Grant("ListedAdapters"), "System.Communication/GrantedRoleNames",
            new List<object> { "ShopReader" }), "System.Communication-4.27.0/GrantedRoleNames",
            new List<object> { "ShopWriter" });

        var refusals = await CreateGuard().EvaluateAsync(Seed(BlueprintSeedGuardOperation.Install, grant), Ct);

        refusals.Should().ContainSingle().Which.Reason.Should()
            .Be(BlueprintPipelineRoleGrantSeedGuard.DuplicateAttributeReason);
    }

    [Fact]
    public async Task AllAdaptersScopeUnderAVersionedAttributeId_IsRecognised()
    {
        // The guard reads the same ids as the controller's seed comparison (BlueprintSeedElementIds).
        GivenHttpCaller(Caller(TenantId, "DataModelManagement"));
        var grant = WithAttribute(Grant(null), "System.Communication-4.27.0/GrantScope", "AllAdapters");

        var refusals = await CreateGuard().EvaluateAsync(Seed(BlueprintSeedGuardOperation.Install, grant), Ct);

        refusals.Should().ContainSingle().Which.Reason.Should()
            .Be(BlueprintPipelineRoleGrantSeedGuard.UserManagementRequiredReason);
    }
}
