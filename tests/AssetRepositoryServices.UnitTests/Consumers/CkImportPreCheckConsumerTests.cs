using System.Text;
using System.Text.Json;
using FakeItEasy;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Consumers;
using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.CkModelCatalog;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.CkImport;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.CkModelValidation;
using Meshmakers.Octo.Backend.AssetRepositoryServices.UpgradeGuard;
using Meshmakers.Octo.Common.DistributionEventHub.Consumers;
using Meshmakers.Octo.Common.DistributionEventHub.Payloads;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Serialization;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AssetRepositoryServices.UnitTests.Consumers;

/// <summary>
///     AB#10950: the bus pre-check of the bot's CK import methods runs the REST pre-checks (one shared service) and
///     answers with the cache keys of exactly the judged models, or a stable refusal code - nothing is cached on a refusal.
/// </summary>
public class CkImportPreCheckConsumerTests
{
    private const string Tenant = "t1";
    private const string Catalog = "PublicGitHub";

    private readonly ICatalogService _catalogService = A.Fake<ICatalogService>();
    private readonly IDistributedCacheService _cache = A.Fake<IDistributedCacheService>();
    private readonly ICkModelLibraryStatusService _libraryStatus = A.Fake<ICkModelLibraryStatusService>();
    private readonly ICkModelDraftValidator _draftValidator = A.Fake<ICkModelDraftValidator>();
    private readonly ISystemContext _systemContext = A.Fake<ISystemContext>();
    private readonly CkImportPreCheckConsumer _consumer;
    private int _cacheWrites;

    public CkImportPreCheckConsumerTests()
    {
        A.CallTo(() => _libraryStatus.GetInstalledSystemVersionsAsync(A<ITenantContext>._))
            .Returns(new Dictionary<string, CkVersion>());
        A.CallTo(() => _libraryStatus.CheckSystemCompatibilityAsync(A<CkModelId>._,
                A<Dictionary<string, CkVersion>>._, A<HashSet<string>>._, A<List<string>>._, A<CancellationToken>._))
            .Returns((true, (string?)null));
        A.CallTo(() => _libraryStatus.EvaluateUpdateSetBlockersAsync(A<string>._, A<IReadOnlyList<CkModelId>>._,
                A<CancellationToken>._))
            .Returns(Task.FromResult<IReadOnlyList<CkUpgradeBlockerDto>>([]));
        A.CallTo(() => _cache.CreateStreamAsync(A<string>._, A<Stream>._, A<string>._, A<string>._, A<TimeSpan?>._))
            .ReturnsLazily(() => $"key-{++_cacheWrites}");

        var service = new CkImportPreCheckService(_catalogService, A.Fake<ICkJsonSerializer>(),
            A.Fake<ICkSerializer>(), _cache, _systemContext, _libraryStatus, _draftValidator, NullLogger.Instance);
        _consumer = new CkImportPreCheckConsumer(service, _cache, NullLogger<CkImportPreCheckConsumer>.Instance);
    }

    [Fact]
    public void ConsumerEndpoint_ServesTheClassicSenderAddressOfTheBot()
    {
        // The bot sends with the static AddCommandClient (classic address, non-durable exchange). A plain shared
        // consumer declared a durable exchange of the same name and every request failed with PRECONDITION_FAILED
        // on the lane stack; the shared consumer must bridge the classic address.
        var options = CkImportPreCheckConsumer.EndpointOptions;

        options.MigratesLegacyCommand.Should().BeTrue();
        options.ExclusiveByDesignReason.Should().BeNull();
    }

    [Fact]
    public async Task Catalog_OneModel_IsAcceptedWithTheKeyOfTheJudgedModel()
    {
        SetupCatalogModel("Basic-2.0.0");

        var response = await _consumer.CheckAsync(CatalogRequest("Basic-2.0.0"));

        response.Accepted.Should().BeTrue();
        response.CacheKeys.Should().Equal("key-1");
        response.ModelIds.Should().Equal("Basic-2.0.0");
    }

    [Fact]
    public async Task Catalog_SeveralModels_AreJudgedAsOneSetInOrder()
    {
        SetupCatalogModel("Basic-2.0.0");
        SetupCatalogModel("Energy-1.0.0");

        var response = await _consumer.CheckAsync(CatalogRequest("Basic-2.0.0", "Energy-1.0.0"));

        response.Accepted.Should().BeTrue();
        response.CacheKeys.Should().Equal("key-1", "key-2");
        response.ModelIds.Should().Equal("Basic-2.0.0", "Energy-1.0.0");
        A.CallTo(() => _libraryStatus.EvaluateUpdateSetBlockersAsync(Tenant,
                A<IReadOnlyList<CkModelId>>.That.Matches(s => s.Count == 2), A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData("System-2.0.0")]
    [InlineData("system.identity-3.0.0")]
    public async Task Catalog_ServiceManagedModel_IsRefusedBeforeAnythingIsLoadedOrCached(string modelId)
    {
        var response = await _consumer.CheckAsync(CatalogRequest("Basic-2.0.0", modelId));

        response.Accepted.Should().BeFalse();
        response.ErrorCode.Should().Be(CkImportPreCheckResponse.ServiceManagedCode);
        response.Details.Should().ContainSingle();
        A.CallTo(() => _catalogService.GetAsync(A<string>._, A<CkModelId>._, A<OperationResult>._,
            A<CancellationToken?>._)).MustNotHaveHappened();
        _cacheWrites.Should().Be(0);
    }

    [Fact]
    public async Task Catalog_ContentThatIsServiceManaged_IsRefused()
    {
        // The requested id looks harmless, the catalog content is System: judged by the content.
        A.CallTo(() => _catalogService.GetAsync(Catalog, A<CkModelId>._, A<OperationResult>._,
                A<CancellationToken?>._))
            .Returns(new CkCompiledModelRoot { ModelId = new CkModelId("System", "2.0.0") });

        var response = await _consumer.CheckAsync(CatalogRequest("Harmless-1.0.0"));

        response.ErrorCode.Should().Be(CkImportPreCheckResponse.ServiceManagedCode);
        _cacheWrites.Should().Be(0);
    }

    [Fact]
    public async Task Catalog_UpgradeBlocked_IsRefusedWithTheBlockers_AndForcedIsAccepted()
    {
        SetupCatalogModel("Basic-3.0.0");
        A.CallTo(() => _libraryStatus.EvaluateUpdateSetBlockersAsync(Tenant, A<IReadOnlyList<CkModelId>>._,
                A<CancellationToken>._))
            .Returns(Task.FromResult<IReadOnlyList<CkUpgradeBlockerDto>>(
            [
                new CkUpgradeBlockerDto { Dependent = "Energy-1.0.0", Update = "Basic-3.0.0" }
            ]));

        var refused = await _consumer.CheckAsync(CatalogRequest("Basic-3.0.0"));
        refused.ErrorCode.Should().Be(CkImportPreCheckResponse.UpgradeBlockedCode);
        refused.Details.Should().ContainSingle().Which.Should().Contain("Energy-1.0.0");
        refused.Message.Should().Contain("Nothing was imported");
        _cacheWrites.Should().Be(0);

        var forced = await _consumer.CheckAsync(CatalogRequest("Basic-3.0.0") with { ForceBreakingUpdate = true });
        forced.Accepted.Should().BeTrue();
        forced.CacheKeys.Should().Equal("key-1");
    }

    [Fact]
    public async Task Catalog_UpgradeBlocked_CarriesTheSameBlockersAndUpdateSetAsTheRestRefusal()
    {
        // AB#10950: the method answer carries every blocker with the members of the REST 409 problem details.
        var blockers = new List<CkUpgradeBlockerDto>
        {
            new()
            {
                Dependent = "Energy-1.0.0", Update = "Basic-3.0.0", Kind = "DependencyPin",
                Subject = "Basic-[2.0,3.0)", Code = "CK_PIN_UNSATISFIED", Message = "Energy-1.0.0 pins Basic-[2.0,3.0).",
                DependentIsInUpdateSet = false, SuggestedDependentUpdate = "Energy-2.0.0",
                ResolveHint = "Import Energy-2.0.0 in the same set."
            },
            new()
            {
                Dependent = "Basic.Ext-1.0.0", Update = "Basic-3.0.0", Kind = "ElementReference",
                Subject = "Basic/Asset-1", Code = "CK_ELEMENT_REMOVED", Message = "Basic/Asset-1 is removed.",
                DependentIsInUpdateSet = true
            }
        };
        SetupCatalogModel("Basic-3.0.0");
        A.CallTo(() => _libraryStatus.EvaluateUpdateSetBlockersAsync(Tenant, A<IReadOnlyList<CkModelId>>._,
                A<CancellationToken>._))
            .Returns(Task.FromResult<IReadOnlyList<CkUpgradeBlockerDto>>(blockers));

        var refused = await _consumer.CheckAsync(CatalogRequest("Basic-3.0.0"));

        var rest = CkUpgradeBlockedError.CreateProblem(["Basic-3.0.0"], blockers);
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        JsonSerializer.Serialize(refused.Blockers, web).Should()
            .Be(JsonSerializer.Serialize(rest.Extensions["blockers"], web));
        refused.UpdateSet.Should().Equal((IReadOnlyList<string>)rest.Extensions["updateSet"]!);
        refused.Message.Should().Be(rest.Detail);
    }

    [Fact]
    public async Task Catalog_SystemIncompatible_IsRefused()
    {
        SetupCatalogModel("Basic-2.0.0");
        A.CallTo(() => _libraryStatus.CheckSystemCompatibilityAsync(A<CkModelId>._,
                A<Dictionary<string, CkVersion>>._, A<HashSet<string>>._, A<List<string>>._, A<CancellationToken>._))
            .Returns((false, (string?)"needs System 3"));

        var response = await _consumer.CheckAsync(CatalogRequest("Basic-2.0.0"));

        response.ErrorCode.Should().Be(CkImportPreCheckResponse.SystemIncompatibleCode);
        response.Message.Should().Contain("needs System 3");
        _cacheWrites.Should().Be(0);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Catalog_MissingModel_IsRefusedAsNotFound(int count)
    {
        SetupCatalogModel("Basic-2.0.0");
        A.CallTo(() => _catalogService.GetAsync(Catalog,
                A<CkModelId>.That.Matches(m => m.FullName == "Missing-1.0.0"), A<OperationResult>._,
                A<CancellationToken?>._))
            .Returns((CkCompiledModelRoot?)null);
        var ids = count == 1 ? new[] { "Missing-1.0.0" } : new[] { "Basic-2.0.0", "Missing-1.0.0" };

        var response = await _consumer.CheckAsync(CatalogRequest(ids));

        response.ErrorCode.Should().Be(CkImportPreCheckResponse.CatalogModelNotFoundCode);
        _cacheWrites.Should().Be(0);
    }

    [Fact]
    public async Task Catalog_WithoutCatalogNameOrModels_IsInvalid()
    {
        (await _consumer.CheckAsync(new CkImportPreCheckRequest(Tenant, CkImportPreCheckKind.Catalog)
                { ModelIds = ["Basic-2.0.0"] }))
            .ErrorCode.Should().Be(CkImportPreCheckResponse.InvalidCode);
        (await _consumer.CheckAsync(new CkImportPreCheckRequest(Tenant, CkImportPreCheckKind.Catalog)
                { CatalogName = Catalog, ModelIds = [" "] }))
            .ErrorCode.Should().Be(CkImportPreCheckResponse.InvalidCode);
    }

    [Fact]
    public async Task File_StagedUploadOfTheTenant_IsReadAndNeverDeleted()
    {
        var bytes = Encoding.UTF8.GetBytes("{}");
        A.CallTo(() => _cache.GetCacheStreamByIdAsync(Tenant, "staged-1")).ReturnsLazily(() =>
            new CacheStream { Stream = new MemoryStream(bytes), ContentType = "application/json", FileName = "m.json" });
        var compiled = new CkCompiledModelRoot { ModelId = new CkModelId("Basic", "2.0.0") };
        A.CallTo(() => _draftValidator.TryCompileSourceAsync(A<byte[]>._, "m.json", A<string?>._,
                A<CancellationToken>._))
            .Returns(new CkModelSourceCompilation(compiled, new CkModelValidationResponseDto()));

        var response = await _consumer.CheckAsync(FileRequest("staged-1"));

        response.Accepted.Should().BeTrue();
        response.CacheKeys.Should().Equal("key-1");
        response.ModelIds.Should().Equal("Basic-2.0.0");
        A.CallTo(() => _draftValidator.TryCompileSourceAsync(A<byte[]>.That.IsSameSequenceAs(bytes), "m.json",
            "application/json", A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _cache.DeleteCacheStreamAsync(A<string>.Ignored!, A<string>.Ignored!)).MustNotHaveHappened();
    }

    [Fact]
    public async Task File_KeyNotInTheTenantsCache_IsInvalid()
    {
        A.CallTo(() => _cache.GetCacheStreamByIdAsync(Tenant, "foreign")).Returns((CacheStream?)null);

        var response = await _consumer.CheckAsync(FileRequest("foreign"));

        response.ErrorCode.Should().Be(CkImportPreCheckResponse.InvalidCode);
        _cacheWrites.Should().Be(0);
    }

    [Fact]
    public async Task File_LargerThanTheRestLimit_IsInvalid_WithoutCompiling()
    {
        A.CallTo(() => _cache.GetCacheStreamByIdAsync(Tenant, "big")).ReturnsLazily(() => new CacheStream
        {
            Stream = new MemoryStream(new byte[CkImportPreCheckConsumer.MaxStagedUploadBytes + 1]),
            ContentType = "application/json"
        });

        var response = await _consumer.CheckAsync(FileRequest("big"));

        response.ErrorCode.Should().Be(CkImportPreCheckResponse.InvalidCode);
        A.CallTo(() => _draftValidator.TryCompileSourceAsync(A<byte[]>._, A<string>._, A<string?>._,
            A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task File_DraftWithCompileErrors_IsRefusedWithTheFindings()
    {
        A.CallTo(() => _cache.GetCacheStreamByIdAsync(Tenant, "draft")).ReturnsLazily(() =>
            new CacheStream { Stream = new MemoryStream([1, 2, 3]), ContentType = "application/zip" });
        var findings = new CkModelValidationResponseDto
        {
            Errors = [new CkModelValidationMessageDto { MessageNumber = 42, Message = "broken type" }]
        };
        A.CallTo(() => _draftValidator.TryCompileSourceAsync(A<byte[]>._, A<string>._, A<string?>._,
                A<CancellationToken>._))
            .Returns(new CkModelSourceCompilation(null, findings));

        var response = await _consumer.CheckAsync(FileRequest("draft"));

        response.ErrorCode.Should().Be(CkImportPreCheckResponse.CompileFailedCode);
        response.Details.Should().ContainSingle().Which.Should().Be("[42] broken type");
        _cacheWrites.Should().Be(0);
    }

    [Fact]
    public async Task File_DraftWithCompileErrors_CarriesTheSameFindingsAsTheRestRefusal()
    {
        // AB#10950: the method answer carries every finding with the members of the REST 400 problem details.
        A.CallTo(() => _cache.GetCacheStreamByIdAsync(Tenant, "draft")).ReturnsLazily(() =>
            new CacheStream { Stream = new MemoryStream([1, 2, 3]), ContentType = "application/zip" });
        var findings = new CkModelValidationResponseDto
        {
            Errors = Enumerable.Range(1, CkImportPreCheckConsumer.MaxDetails + 2).Select(i =>
                new CkModelValidationMessageDto
                {
                    MessageNumber = 40 + i, Level = "Error", File = $"types/t{i}.yaml", ElementPath = $"M/T{i}-1",
                    Message = $"broken type {i}", Parameters = new Dictionary<string, string> { ["type"] = $"T{i}" }
                }).ToList(),
            Warnings = [new CkModelValidationMessageDto { MessageNumber = 7, Level = "Warning", Message = "unused" }]
        };
        A.CallTo(() => _draftValidator.TryCompileSourceAsync(A<byte[]>._, A<string>._, A<string?>._,
                A<CancellationToken>._))
            .Returns(new CkModelSourceCompilation(null, findings));

        var refused = await _consumer.CheckAsync(FileRequest("draft"));

        var rest = CkModelCompileFailedError.CreateProblem("m.json", findings);
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        JsonSerializer.Serialize(refused.CompileErrors, web).Should()
            .Be(JsonSerializer.Serialize(rest.Extensions["errors"], web));
        JsonSerializer.Serialize(refused.CompileWarnings, web).Should()
            .Be(JsonSerializer.Serialize(rest.Extensions["warnings"], web));
        refused.FileName.Should().Be((string)rest.Extensions["fileName"]!);
        refused.Message.Should().Be(rest.Detail);
        refused.Details.Should().HaveCount(CkImportPreCheckConsumer.MaxDetails);
    }

    [Fact]
    public async Task File_CompiledServiceManagedDraft_IsRefused()
    {
        A.CallTo(() => _cache.GetCacheStreamByIdAsync(Tenant, "sys")).ReturnsLazily(() =>
            new CacheStream { Stream = new MemoryStream([1]), ContentType = "application/zip" });
        A.CallTo(() => _draftValidator.TryCompileSourceAsync(A<byte[]>._, A<string>._, A<string?>._,
                A<CancellationToken>._))
            .Returns(new CkModelSourceCompilation(
                new CkCompiledModelRoot { ModelId = new CkModelId("System.Bot", "3.10.0") },
                new CkModelValidationResponseDto()));

        var response = await _consumer.CheckAsync(FileRequest("sys"));

        response.ErrorCode.Should().Be(CkImportPreCheckResponse.ServiceManagedCode);
        response.Details.Should().Equal("System.Bot-3.10.0");
        _cacheWrites.Should().Be(0);
    }

    [Fact]
    public async Task File_WithoutStagedKey_IsInvalid()
    {
        var response = await _consumer.CheckAsync(
            new CkImportPreCheckRequest(Tenant, CkImportPreCheckKind.File) { FileName = "m.json" });

        response.ErrorCode.Should().Be(CkImportPreCheckResponse.InvalidCode);
    }

    [Fact]
    public async Task Consume_UnreadableFile_AnswersInvalidInsteadOfFaulting()
    {
        A.CallTo(() => _cache.GetCacheStreamByIdAsync(Tenant, "bad")).ReturnsLazily(() =>
            new CacheStream { Stream = new MemoryStream([1]), ContentType = "application/json" });
        A.CallTo(() => _draftValidator.TryCompileSourceAsync(A<byte[]>._, A<string>._, A<string?>._,
                A<CancellationToken>._))
            .Throws(new InvalidOperationException("not a CK model"));
        var context = A.Fake<IDistributedContext<CkImportPreCheckRequest>>();
        A.CallTo(() => context.Message).Returns(FileRequest("bad"));

        await _consumer.ConsumeAsync(context);

        A.CallTo(() => context.RespondAsync(A<CkImportPreCheckResponse>.That.Matches(r =>
                !r.Accepted && r.ErrorCode == CkImportPreCheckResponse.InvalidCode && r.Message == "not a CK model")))
            .MustHaveHappenedOnceExactly();
    }

    private static CkImportPreCheckRequest CatalogRequest(params string[] modelIds) =>
        new(Tenant, CkImportPreCheckKind.Catalog) { CatalogName = Catalog, ModelIds = modelIds };

    private static CkImportPreCheckRequest FileRequest(string key) =>
        new(Tenant, CkImportPreCheckKind.File) { StagedCacheKey = key, FileName = "m.json", CallerDescription = "u1" };

    private void SetupCatalogModel(string fullName)
    {
        var id = new CkModelId(fullName);
        A.CallTo(() => _catalogService.GetAsync(Catalog, A<CkModelId>.That.Matches(m => m.FullName == fullName),
                A<OperationResult>._, A<CancellationToken?>._))
            .Returns(new CkCompiledModelRoot { ModelId = id });
    }
}
