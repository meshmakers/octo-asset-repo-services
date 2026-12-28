using System.Security.Claims;
using FakeItEasy;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.CkModelCatalog;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services;
using Meshmakers.Octo.Backend.AssetRepositoryServices.TenantApi.v1.Controllers;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects.ApiErrors;
using Meshmakers.Octo.ConstructionKit.Contracts.Serialization;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AssetRepositoryServices.UnitTests.TenantApi;

/// <summary>
///     AB#6392 — the ImportRt route hands the file to a bus command; the initiating caller travels with it so the
///     consumer can apply the blueprint-lock protection on their behalf. A caller without an identity is rejected,
///     never imported as if it were the system.
/// </summary>
public class ModelsControllerImportRtCallerTests
{
    private readonly ICommandClient<ImportRtCommandRequest> _importRtCommandClient =
        A.Fake<ICommandClient<ImportRtCommandRequest>>();

    private readonly IDistributedCacheService _distributedCache = A.Fake<IDistributedCacheService>();
    private readonly ModelsController _controller;

    public ModelsControllerImportRtCallerTests()
    {
        var systemContext = A.Fake<Meshmakers.Octo.Runtime.Contracts.MongoDb.ISystemContext>();
        A.CallTo(() => systemContext.IsTenantRegisteredAsync("test-tenant")).Returns(true);
        _controller = new ModelsController(
            _distributedCache,
            A.Fake<ICommandClient<ExportRtByQueryCommandRequest>>(),
            A.Fake<ICommandClient<ExportRtByDeepGraphCommandRequest>>(),
            _importRtCommandClient,
            A.Fake<ICommandClient<ImportCkCommandRequest>>(),
            A.Fake<ICommandClient<ImportCkBatchCommandRequest>>(),
            A.Fake<ICatalogService>(),
            A.Fake<ICkJsonSerializer>(),
            systemContext,
            A.Fake<Meshmakers.Octo.Runtime.Contracts.CkModelMigrations.ICkModelUpgradeService>(),
            A.Fake<Meshmakers.Octo.Runtime.Contracts.CkModelMigrations.ICkModelMigrationService>(),
            A.Fake<ICkModelLibraryStatusService>(),
            A.Fake<ILogger<ModelsController>>(),
            A.Fake<Meshmakers.Octo.ConstructionKit.Contracts.Serialization.ICkSerializer>(),
            A.Fake<Microsoft.AspNetCore.Authorization.IAuthorizationService>(),
            A.Fake<Meshmakers.Octo.Backend.AssetRepositoryServices.Services.CkModelValidation.ICkModelDraftValidator>());

        A.CallTo(() => _importRtCommandClient.GetResponse<JobCreatedResponse>(A<ImportRtCommandRequest>._))
            .Returns(new JobCreatedResponse("job-1"));
    }

    private void SignIn(params Claim[] claims)
    {
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(claims.Length == 0 ? new ClaimsIdentity() : new ClaimsIdentity(claims, "test"))
        };
        httpContext.Request.RouteValues["tenantId"] = "test-tenant";
        _controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
    }

    private Task<IActionResult> ImportAsync()
    {
        return _controller.ImportRt(ImportStrategyDto.Upsert, A.Fake<IFormFile>());
    }

    [Fact]
    public async Task ImportRt_PassesTheInitiatingSubjectToTheCommand()
    {
        SignIn(new Claim("sub", "user-sub-1"));

        var result = await ImportAsync();

        result.Should().BeOfType<OkObjectResult>();
        A.CallTo(() => _importRtCommandClient.GetResponse<JobCreatedResponse>(
                A<ImportRtCommandRequest>.That.Matches(r =>
                    r.TenantId == "test-tenant" && r.ImportStrategy == ImportStrategy.Upsert &&
                    r.InitiatedBySubjectId == "user-sub-1")))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task ImportRt_PassesTheCallersRolesToTheCommand()
    {
        // The job applies the caller's data-permission write rules, so the roles travel with it.
        SignIn(new Claim("sub", "user-sub-1"), new Claim("role", "NoteOwner"), new Claim(ClaimTypes.Role, "Analyst"));

        await ImportAsync();

        A.CallTo(() => _importRtCommandClient.GetResponse<JobCreatedResponse>(
                A<ImportRtCommandRequest>.That.Matches(r =>
                    r.InitiatedByRoleNames != null && r.InitiatedByRoleNames.Count == 2 &&
                    r.InitiatedByRoleNames.Contains("NoteOwner") && r.InitiatedByRoleNames.Contains("Analyst"))))
            .MustHaveHappenedOnceExactly();
    }

    // The token's client id travels with the job, so the import's log lines name the client, never the sub.
    [Fact]
    public async Task ImportRt_PassesTheTokensClientId_NeverTheSubAsClient()
    {
        SignIn(new Claim("sub", "user-sub-1"), new Claim("client_id", "octo-studio"));

        await ImportAsync();

        A.CallTo(() => _importRtCommandClient.GetResponse<JobCreatedResponse>(
                A<ImportRtCommandRequest>.That.Matches(r =>
                    r.InitiatedBySubjectId == "user-sub-1" && r.InitiatedByClientId == "octo-studio")))
            .MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("forged'\nclient")]
    public async Task ImportRt_TokenWithoutALoggableClientId_PassesNone(string? clientId)
    {
        SignIn(clientId == null
            ? [new Claim("sub", "user-sub-1")]
            : [new Claim("sub", "user-sub-1"), new Claim("client_id", clientId)]);

        await ImportAsync();

        A.CallTo(() => _importRtCommandClient.GetResponse<JobCreatedResponse>(
                A<ImportRtCommandRequest>.That.Matches(r => r.InitiatedByClientId == null)))
            .MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData("sub")]
    [InlineData("client_id")]
    public async Task ImportRt_CallerWithoutRoles_SendsAnEmptyRoleList_NotNull(string subjectClaim)
    {
        // An empty list is a caller without roles; null would mean "producer passes no roles".
        SignIn(new Claim(subjectClaim, "caller-1"));

        await ImportAsync();

        A.CallTo(() => _importRtCommandClient.GetResponse<JobCreatedResponse>(
                A<ImportRtCommandRequest>.That.Matches(r =>
                    r.InitiatedByRoleNames != null && r.InitiatedByRoleNames.Count == 0)))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task ImportRt_ClientCredentialsToken_UsesTheClientIdAsSubject()
    {
        SignIn(new Claim("client_id", "pipeline-client"));

        await ImportAsync();

        A.CallTo(() => _importRtCommandClient.GetResponse<JobCreatedResponse>(
                A<ImportRtCommandRequest>.That.Matches(r => r.InitiatedBySubjectId == "pipeline-client")))
            .MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData("user", RtPrincipalKind.Interactive)]
    [InlineData("client", RtPrincipalKind.Client)]
    [InlineData("delegated", RtPrincipalKind.Client)]
    public async Task ImportRt_SendsThePrincipalKindOfTheToken(string shape, RtPrincipalKind expected)
    {
        // AB#8705: the job hands the kind to the engine (writeAccess, AB#8574)
        switch (shape)
        {
            case "user":
                SignIn(new Claim("sub", "user-sub-1"));
                break;
            case "client":
                SignIn(new Claim("client_id", "pipeline-client"));
                break;
            default:
                SignIn(new Claim("sub", "user-sub-1"), new Claim("act", "pipeline-sa"),
                    new Claim("amr", "delegation"));
                break;
        }

        await ImportAsync();

        A.CallTo(() => _importRtCommandClient.GetResponse<JobCreatedResponse>(
                A<ImportRtCommandRequest>.That.Matches(r => r.InitiatedByPrincipalKind == expected)))
            .MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(false)] // not authenticated
    [InlineData(true)] // authenticated, but neither sub nor client_id
    public async Task ImportRt_CallerWithoutIdentity_IsRejected_AndNothingIsCachedOrSent(bool authenticated)
    {
        if (authenticated)
        {
            SignIn(new Claim("scope", "assets"));
        }
        else
        {
            SignIn();
        }

        var result = await ImportAsync();

        var unauthorized = result.Should().BeOfType<UnauthorizedObjectResult>().Subject;
        unauthorized.Value.Should().BeOfType<OperationFailedErrorDto>();
        A.CallTo(() => _importRtCommandClient.GetResponse<JobCreatedResponse>(A<ImportRtCommandRequest>._))
            .MustNotHaveHappened();
        A.CallTo(_distributedCache).MustNotHaveHappened();
    }
}
