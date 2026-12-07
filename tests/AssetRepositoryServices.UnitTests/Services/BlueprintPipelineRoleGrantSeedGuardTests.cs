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
    private readonly IBlueprintGrantAdapterLookup _adapters = A.Fake<IBlueprintGrantAdapterLookup>();

    public BlueprintPipelineRoleGrantSeedGuardTests()
    {
        A.CallTo(() => _adapters.GetAdaptersAsync(A<string>._, A<CancellationToken>._))
            .Returns(Task.FromResult<IReadOnlyList<BlueprintGrantAdapter>>(
                [new BlueprintGrantAdapter("6a0e000000000000000a0001", "mesh-adapter")]));
    }

    private BlueprintPipelineRoleGrantSeedGuard CreateGuard() =>
        new(_accessor, NullLogger<BlueprintPipelineRoleGrantSeedGuard>.Instance, _adapters);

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
        // The blueprint's own role (declared by the seed, see Seed), so the role rules pass unless a test changes them.
        entity.Attributes.Add(new RtAttributeTcDto
        {
            Id = new RtCkId<CkAttributeId>("System.Communication/GrantedRoleNames"), Value = new List<object> { "ShopReader" }
        });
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
            // Every seed of these tests declares the role its grants name.
            Entities = [..entities, SeedRoleEntity("ShopReader")]
        };

    private static RtEntityTcDto SeedRoleEntity(string name, string? normalizedName = null, string? wellKnownName = null)
    {
        var entity = new RtEntityTcDto
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = new RtCkId<CkTypeId>("System.Identity/Role"),
            RtWellKnownName = wellKnownName ?? name
        };
        entity.Attributes.Add(new RtAttributeTcDto { Id = new RtCkId<CkAttributeId>("System/Name"), Value = name });
        entity.Attributes.Add(new RtAttributeTcDto
        {
            Id = new RtCkId<CkAttributeId>("System.Identity/NormalizedName"),
            Value = normalizedName ?? name.ToUpperInvariant()
        });
        return entity;
    }

    private static RtEntityTcDto WithRoles(RtEntityTcDto grant, params string[] roles)
    {
        grant.Attributes.RemoveAll(a => a.Id.ToString().EndsWith("GrantedRoleNames", StringComparison.Ordinal));
        grant.Attributes.Add(new RtAttributeTcDto
        {
            Id = new RtCkId<CkAttributeId>("System.Communication/GrantedRoleNames"), Value = roles.Cast<object>().ToList()
        });
        return grant;
    }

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

    // --- F1: a grant names only roles its own seed declares, never a platform role (every caller, every scope).

    [Theory]
    [InlineData("TenantAdmin")]
    [InlineData("UserManagement")]
    [InlineData("BlueprintManagement")]
    [InlineData("CommunicationManagement")]
    [InlineData("usermanagement")]
    public async Task GrantNamingAPlatformRole_IsRefusedForAUserManagementCaller(string role)
    {
        GivenHttpCaller(Caller(TenantId, "UserManagement"));

        var refusals = await CreateGuard().EvaluateAsync(
            Seed(BlueprintSeedGuardOperation.Install, WithRoles(Grant("ListedAdapters"), role)), Ct);

        var refusal = Assert.Single(refusals);
        Assert.Equal(BlueprintPipelineRoleGrantSeedGuard.PlatformRoleReason, refusal.Reason);
        Assert.Contains(role, refusal.Message);
    }

    [Fact]
    public async Task GrantNamingAPlatformRole_SeededByTheBlueprintItself_IsRefused()
    {
        GivenHttpCaller(Caller(TenantId, "UserManagement"));

        var refusals = await CreateGuard().EvaluateAsync(
            Seed(BlueprintSeedGuardOperation.Install, WithRoles(Grant("ListedAdapters"), "UserManagement"),
                SeedRoleEntity("UserManagement")), Ct);

        Assert.Equal(BlueprintSeedGuardRefusalReasons(refusals), [BlueprintPipelineRoleGrantSeedGuard.PlatformRoleReason]);
    }

    [Fact]
    public async Task GrantNamingALookAlikeRole_WhoseNormalizedNameIsAPlatformRole_IsRefused()
    {
        GivenHttpCaller(Caller(TenantId, "UserManagement"));

        var refusals = await CreateGuard().EvaluateAsync(
            Seed(BlueprintSeedGuardOperation.Install, WithRoles(Grant("ListedAdapters"), "AppLook"),
                SeedRoleEntity("AppLook", normalizedName: "USERMANAGEMENT")), Ct);

        Assert.Equal(BlueprintSeedGuardRefusalReasons(refusals), [BlueprintPipelineRoleGrantSeedGuard.PlatformRoleReason]);
    }

    [Fact]
    public async Task GrantNamingARoleTheSeedDoesNotDeclare_IsRefusedAsForeignRole()
    {
        GivenHttpCaller(Caller(TenantId, "UserManagement"));

        // OtherAppReader is another blueprint's role (or a role of the tenant): this seed does not declare it.
        var refusals = await CreateGuard().EvaluateAsync(
            Seed(BlueprintSeedGuardOperation.Install, WithRoles(Grant("AllAdapters"), "ShopReader", "OtherAppReader")),
            Ct);

        var refusal = Assert.Single(refusals);
        Assert.Equal(BlueprintPipelineRoleGrantSeedGuard.ForeignRoleReason, refusal.Reason);
        Assert.Contains("OtherAppReader", refusal.Message);
    }

    [Fact]
    public async Task GrantNamingARoleTheSeedDeclaresTwice_IsRefusedAsAmbiguous()
    {
        GivenHttpCaller(Caller(TenantId, "UserManagement"));

        var refusals = await CreateGuard().EvaluateAsync(
            Seed(BlueprintSeedGuardOperation.Install, Grant("ListedAdapters"), SeedRoleEntity("shopreader")), Ct);

        Assert.Equal(BlueprintSeedGuardRefusalReasons(refusals), [BlueprintPipelineRoleGrantSeedGuard.AmbiguousRoleReason]);
    }

    [Fact]
    public async Task GrantWithoutRoles_IsRefused()
    {
        GivenHttpCaller(Caller(TenantId, "UserManagement"));

        var refusals = await CreateGuard().EvaluateAsync(
            Seed(BlueprintSeedGuardOperation.Install, WithRoles(Grant("ListedAdapters"))), Ct);

        Assert.Equal(BlueprintSeedGuardRefusalReasons(refusals), [BlueprintPipelineRoleGrantSeedGuard.EmptyRoleReason]);
    }

    [Fact]
    public async Task RoleRefusals_AndTheCallerRefusal_AreAllReported()
    {
        GivenHttpCaller(Caller(TenantId));

        var refusals = await CreateGuard().EvaluateAsync(
            Seed(BlueprintSeedGuardOperation.Install, WithRoles(Grant("AllAdapters"), "TenantAdmin")), Ct);

        Assert.Equal(
            [BlueprintPipelineRoleGrantSeedGuard.PlatformRoleReason, BlueprintPipelineRoleGrantSeedGuard.UserManagementRequiredReason],
            BlueprintSeedGuardRefusalReasons(refusals));
    }

    [Fact]
    public void ControllerAndGuard_ShareOnePlatformRoleList()
    {
        foreach (var role in new[] { "TenantAdmin", "UserManagement", "BlueprintManagement", "StreamDataReader" })
        {
            Assert.True(BlueprintPlatformRoleNames.Contains(role));
        }
    }

    // --- F2: an adapter reference that matches no adapter of the tenant is a warning of the install result.

    private static RtEntityTcDto WithAdapters(RtEntityTcDto grant, params string[] references)
    {
        grant.Attributes.Add(new RtAttributeTcDto
        {
            Id = new RtCkId<CkAttributeId>("System.Communication/AdapterReferences"),
            Value = references.Cast<object>().ToList()
        });
        return grant;
    }

    [Fact]
    public async Task ListedGrant_UnmatchedAdapterReferences_AreReportedAsWarningsAndTheSeedPasses()
    {
        GivenHttpCaller(Caller(TenantId));
        var context = Seed(BlueprintSeedGuardOperation.Install,
            WithAdapters(Grant("ListedAdapters"), "mesh-adapter", "6a0e000000000000000a0001", "NoSuchAdapter",
                "6a0e000000000000000a0999"));

        var refusals = await CreateGuard().EvaluateAsync(context, Ct);

        Assert.Empty(refusals);
        var warning = Assert.Single(context.Warnings);
        Assert.Equal(BlueprintPipelineRoleGrantSeedGuard.UnmatchedAdapterReason, warning.Reason);
        Assert.Contains("'NoSuchAdapter'", warning.Message);
        Assert.Contains("'6a0e000000000000000a0999'", warning.Message);
        Assert.DoesNotContain("'mesh-adapter'", warning.Message);
    }

    [Fact]
    public async Task ListedGrant_AllReferencesMatch_NoWarning()
    {
        GivenHttpCaller(Caller(TenantId));
        var context = Seed(BlueprintSeedGuardOperation.Install, WithAdapters(Grant("ListedAdapters"), "mesh-adapter"));

        Assert.Empty(await CreateGuard().EvaluateAsync(context, Ct));
        Assert.Empty(context.Warnings);
    }

    [Fact]
    public async Task ListedGrant_AdaptersUnreadable_WarnsAndDoesNotRefuse()
    {
        GivenHttpCaller(Caller(TenantId));
        A.CallTo(() => _adapters.GetAdaptersAsync(A<string>._, A<CancellationToken>._))
            .Throws(new InvalidOperationException("mongo down"));
        var context = Seed(BlueprintSeedGuardOperation.Install, WithAdapters(Grant("ListedAdapters"), "mesh-adapter"));

        Assert.Empty(await CreateGuard().EvaluateAsync(context, Ct));
        Assert.Equal(BlueprintPipelineRoleGrantSeedGuard.AdaptersUnreadableReason, Assert.Single(context.Warnings).Reason);
    }

    [Fact]
    public async Task RefusedSeed_IsNotCheckedForAdapters()
    {
        GivenHttpCaller(Caller(TenantId));
        var context = Seed(BlueprintSeedGuardOperation.Install,
            WithAdapters(WithRoles(Grant("ListedAdapters"), "TenantAdmin"), "NoSuchAdapter"));

        Assert.NotEmpty(await CreateGuard().EvaluateAsync(context, Ct));
        Assert.Empty(context.Warnings);
        A.CallTo(() => _adapters.GetAdaptersAsync(A<string>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    private static List<string> BlueprintSeedGuardRefusalReasons(IReadOnlyList<BlueprintSeedGuardRefusal> refusals) =>
        refusals.Select(r => r.Reason).ToList();
}
