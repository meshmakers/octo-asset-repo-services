using FakeItEasy;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.CkIndexStates;
using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.CkModelCatalog;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.CkModelValidation;
using Meshmakers.Octo.Backend.AssetRepositoryServices.TenantApi.v1.Controllers;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Serialization;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.CkModelMigrations;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AssetRepositoryServices.UnitTests.TenantApi;

/// <summary>The HTTP side of the index states: the counts in LibraryStatus and the parameters of IndexStates.</summary>
public class ModelsControllerIndexStatesTests
{
    private readonly ICkModelLibraryStatusService _libraryStatusService = A.Fake<ICkModelLibraryStatusService>();
    private readonly ICkIndexStateService _indexStateService = A.Fake<ICkIndexStateService>();
    private readonly ModelsController _controller;

    public ModelsControllerIndexStatesTests()
    {
        _controller = new ModelsController(
            A.Fake<IDistributedCacheService>(),
            A.Fake<ICommandClient<ExportRtByQueryCommandRequest>>(),
            A.Fake<ICommandClient<ExportRtByDeepGraphCommandRequest>>(),
            A.Fake<ICommandClient<ImportRtCommandRequest>>(),
            A.Fake<ICommandClient<ImportCkCommandRequest>>(),
            A.Fake<ICommandClient<ImportCkBatchCommandRequest>>(),
            A.Fake<ICatalogService>(),
            A.Fake<ICkJsonSerializer>(),
            A.Fake<ISystemContext>(),
            A.Fake<ICkModelUpgradeService>(),
            A.Fake<ICkModelMigrationService>(),
            _libraryStatusService,
            A.Fake<ILogger<ModelsController>>(),
            A.Fake<ICkSerializer>(),
            A.Fake<IAuthorizationService>(),
            A.Fake<ICkModelDraftValidator>());
        var httpContext = new DefaultHttpContext();
        httpContext.Request.RouteValues["tenantId"] = "test-tenant";
        _controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
    }

    [Fact]
    public async Task LibraryStatus_AnswersWithTheIndexCounts()
    {
        var status = new CkModelLibraryStatusResponseDto
        {
            Items = [new CkModelLibraryStatusItemDto { Name = "Energy" }]
        };
        A.CallTo(() => _libraryStatusService.GetLibraryStatusAsync("test-tenant", A<CancellationToken>._))
            .Returns(status);
        A.CallTo(() => _indexStateService.AddIndexCountsAsync("test-tenant", status, A<CancellationToken>._))
            .Invokes(() => status.Items[0].FailedIndexCount = 2);

        var result = await _controller.GetLibraryStatus(_indexStateService, TestContext.Current.CancellationToken);

        result.Should().BeOfType<OkObjectResult>().Subject.Value.Should()
            .BeOfType<CkModelLibraryStatusResponseDto>().Subject.Items[0].FailedIndexCount.Should().Be(2);
    }

    [Fact]
    public async Task IndexStates_HandsTheParametersToTheService()
    {
        var answer = new CkIndexStatesResponseDto { EvaluatedTypeCount = 1 };
        var type = new RtCkId<CkTypeId>("Energy/Meter");
        A.CallTo(() => _indexStateService.GetIndexStatesAsync("test-tenant", "Energy",
                A<RtCkId<CkTypeId>?>.That.Matches(t => type.Equals(t)),
                A<IReadOnlyCollection<CkDeclaredIndexState>?>.That.Matches(s =>
                    s!.SequenceEqual(new[] { CkDeclaredIndexState.Failed, CkDeclaredIndexState.Missing })),
                A<CancellationToken>._))
            .Returns(answer);

        var result = await _controller.GetIndexStates(_indexStateService, "Energy", "Energy/Meter",
            ["failed", "Missing"], TestContext.Current.CancellationToken);

        result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeSameAs(answer);
    }

    [Theory]
    [InlineData(null, "broken")]
    [InlineData("no type id", null)]
    public async Task IndexStates_RefusesAnUnreadableParameter(string? ckTypeId, string? state)
    {
        var result = await _controller.GetIndexStates(_indexStateService, null, ckTypeId,
            state == null ? null : [state], TestContext.Current.CancellationToken);

        result.Should().BeOfType<BadRequestObjectResult>();
        A.CallTo(_indexStateService).MustNotHaveHappened();
    }
}
