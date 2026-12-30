using FakeItEasy;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.CkModelCatalog;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.UnitTests.Services;

/// <summary>The list of the declared index states and the counts of the library status.</summary>
public class CkIndexStateServiceTests
{
    private const string TenantId = "test-tenant";

    private readonly ITenantContext _tenantContext = A.Fake<ITenantContext>();
    private readonly CkIndexStateService _sut;

    public CkIndexStateServiceTests()
    {
        var systemContext = A.Fake<ISystemContext>();
        A.CallTo(() => systemContext.FindTenantContextAsync(TenantId)).Returns(_tenantContext);
        _sut = new CkIndexStateService(systemContext, NullLogger<CkIndexStateService>.Instance);
    }

    [Fact]
    public async Task StateFilter_RestrictsTheItems_AndNotTheCounts()
    {
        Returns(Type("Energy-1.0.0", "Meter", CkDeclaredIndexState.Applied, CkDeclaredIndexState.Failed),
            Type("Basic-2.0.0", "Asset", CkDeclaredIndexState.Missing, null));

        var result = await _sut.GetIndexStatesAsync(TenantId, null, null, [CkDeclaredIndexState.Failed],
            TestContext.Current.CancellationToken);

        (result.EvaluatedTypeCount, result.FailedCount, result.MissingCount, result.UnknownCount).Should()
            .Be((2, 1, 1, 1));
        result.Items.Should().ContainSingle().Which.State.Should().Be("failed");

        var all = await _sut.GetIndexStatesAsync(TenantId, null, null, [], TestContext.Current.CancellationToken);
        all.Items.Select(i => i.State).Should().Equal("applied", "failed", "missing", null);
    }

    [Fact]
    public async Task ModelAndType_AreHandedToTheEngine_InOneCall()
    {
        var type = new RtCkId<CkTypeId>("Energy/Meter");
        Returns();

        await _sut.GetIndexStatesAsync(TenantId, "Energy", type, null, TestContext.Current.CancellationToken);

        A.CallTo(() => _tenantContext.GetIndexStatesAsync(
                A<CkIndexStateFilter?>.That.Matches(f => f!.ModelName == "Energy" && type.Equals(f.RtCkTypeId)),
                A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task LibraryStatus_GetsTheCountsPerInstalledAvailableModel_AndNothingElseChanges()
    {
        Returns(Type("Energy-1.0.0", "Meter", CkDeclaredIndexState.Failed, CkDeclaredIndexState.Missing),
            Type("Energy-1.0.0", "Grid", CkDeclaredIndexState.Failed, CkDeclaredIndexState.Applied));
        var status = new CkModelLibraryStatusResponseDto
        {
            Items =
            [
                Row("Energy", "1.0.0", "Available"), Row("Basic", "2.0.0", "Available"),
                Row("Broken", "1.0.0", "ResolveFailed"), Row("CatalogOnly", null, null)
            ]
        };

        await _sut.AddIndexCountsAsync(TenantId, status, TestContext.Current.CancellationToken);

        status.Items.Select(i => (i.FailedIndexCount, i.MissingIndexCount)).Should()
            .Equal((2, 1), (0, 0), (null, null), (null, null));
        status.Items.Select(i => i.ModelState).Should().Equal("Available", "Available", "ResolveFailed", null);
        status.Items.Should().OnlyContain(i => !i.NeedsAction && !i.IsBlocked);
    }

    [Fact]
    public async Task LibraryStatus_StaysWithoutCounts_WhenTheIndexesCannotBeRead()
    {
        A.CallTo(() => _tenantContext.GetIndexStatesAsync(A<CkIndexStateFilter?>._, A<CancellationToken>._))
            .Throws(new TimeoutException("server selection"));
        var status = new CkModelLibraryStatusResponseDto { Items = [Row("Energy", "1.0.0", "Available")] };

        await _sut.AddIndexCountsAsync(TenantId, status, TestContext.Current.CancellationToken);

        status.Items[0].FailedIndexCount.Should().BeNull();
        status.Items[0].MissingIndexCount.Should().BeNull();
    }

    /// <summary>A 0 next to an unread collection would call a model healthy that nobody could check.</summary>
    [Fact]
    public async Task LibraryStatus_ShowsNoZero_WhenACollectionOfTheModelCouldNotBeRead()
    {
        Returns(Type("Unread-1.0.0", "A", CkDeclaredIndexState.Applied, null),
            Type("Partly-1.0.0", "B", CkDeclaredIndexState.Failed, null),
            Type("Healthy-1.0.0", "C", CkDeclaredIndexState.Applied),
            new CkTypeIndexStates(new CkId<CkTypeId>("Hidden-1.0.0/E"), new CkModelId("Hidden-1.0.0"),
                [new CkDeclaredIndex("E_0", IndexTypes.Ascending, ["Name"], false, CkDeclaredIndexState.Missing, null, null, 2,
                    [new CkDeclaredIndexCollection("E1", "E_0", CkDeclaredIndexState.Missing, null, null),
                        new CkDeclaredIndexCollection("E2", "E_0", null, null, null)])]),
            new CkTypeIndexStates(new CkId<CkTypeId>("Unused-1.0.0/D"), new CkModelId("Unused-1.0.0"),
                [new CkDeclaredIndex(null, IndexTypes.Ascending, ["Name"], false, null, null, null, 0, [])]));
        var status = new CkModelLibraryStatusResponseDto
        {
            Items =
            [
                Row("Unread", "1.0.0", "Available"), Row("Partly", "1.0.0", "Available"),
                Row("Healthy", "1.0.0", "Available"), Row("Unused", "1.0.0", "Available"),
                Row("Hidden", "1.0.0", "Available")
            ]
        };

        await _sut.AddIndexCountsAsync(TenantId, status, TestContext.Current.CancellationToken);

        status.Items.Select(i => (i.FailedIndexCount, i.MissingIndexCount)).Should()
            .Equal((null, null), (1, null), (0, 0), (0, 0), (null, 1));
    }

    [Theory]
    [InlineData("failed", CkDeclaredIndexState.Failed)]
    [InlineData("MISSING", CkDeclaredIndexState.Missing)]
    [InlineData("applied", CkDeclaredIndexState.Applied)]
    [InlineData("0", null)]
    [InlineData("broken", null)]
    [InlineData(null, null)]
    public void StateParameter_AcceptsOnlyTheNames(string? value, CkDeclaredIndexState? expected) =>
        CkIndexStateService.FromWire(value).Should().Be(expected);

    private void Returns(params CkTypeIndexStates[] types) =>
        A.CallTo(() => _tenantContext.GetIndexStatesAsync(A<CkIndexStateFilter?>._, A<CancellationToken>._))
            .Returns(types);

    private static CkTypeIndexStates Type(string model, string type, params CkDeclaredIndexState?[] states) =>
        new(new CkId<CkTypeId>($"{model}/{type}"), new CkModelId(model),
            states.Select((state, i) => new CkDeclaredIndex($"{type}_{i}", IndexTypes.Ascending, ["Name"], false, state,
                null, null, 1, [])).ToList());

    private static CkModelLibraryStatusItemDto Row(string name, string? installedVersion, string? state) =>
        new() { Name = name, InstalledVersion = installedVersion, ModelState = state };
}
