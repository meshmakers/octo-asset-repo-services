using FakeItEasy;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.Blueprints;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.BlueprintBackup;
using Meshmakers.Octo.Backend.AssetRepositoryServices.TenantApi.v1.Controllers;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AssetRepositoryServices.UnitTests.TenantApi;

/// <summary>
///     The snapshot option of the blueprint endpoints: which mode the engine gets, what a refusal looks like and that the
///     verdict reaches the caller.
/// </summary>
public class BlueprintsControllerSnapshotTests
{
    private const string TenantId = "t";
    private const string Target = "Shop-2.0.0";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly IBlueprintService _service = A.Fake<IBlueprintService>();

    private BlueprintsController Controller(bool enabled)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.RouteValues["tenantId"] = TenantId;
        return new BlueprintsController(A.Fake<ITenantBlueprintHistory>(), _service, A.Fake<ITenantBlueprintInstallations>(),
            A.Fake<IAuthorizationService>(), NullLogger<BlueprintsController>.Instance,
            backupOptions: Options.Create(new BlueprintBackupOptions { Enabled = enabled }))
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }

    private static BlueprintUpdateRequestDto Update(string? snapshot = null, bool dryRun = false) =>
        new() { TargetVersion = Target, Snapshot = snapshot, DryRun = dryRun };

    private void GivenUpdateReturns(BlueprintUpdateResult result) => A.CallTo(() => _service.ApplyUpdateAsync(TenantId,
        A<BlueprintId>._, A<BlueprintUpdateMode>._, A<BlueprintUpdateOptions?>._, A<CancellationToken>._)).Returns(result);

    private void GivenInstallReturns(BlueprintApplicationResult result) => A.CallTo(() => _service.ApplyBlueprintAsync(TenantId,
        A<BlueprintId>._, A<BlueprintApplyOptions>._, A<CancellationToken>._)).Returns(result);

    private void GivenInstallFails(string message)
    {
        var messages = new OperationResult();
        messages.AddMessage(new OperationMessage(MessageLevel.Error, null, 77, message));
        GivenInstallReturns(BlueprintApplicationResult.Failed(messages));
    }

    private static BlueprintApplicationResult Installed() =>
        BlueprintApplicationResult.Success(TenantId, new BlueprintId(Target), [], [], 0, new OperationResult());

    [Theory]
    [InlineData(false, null, false, BlueprintSnapshotMode.Off)]
    [InlineData(false, "AllowWithout", false, BlueprintSnapshotMode.Off)]
    [InlineData(true, null, false, BlueprintSnapshotMode.Required)]
    [InlineData(true, null, true, BlueprintSnapshotMode.Required)]
    [InlineData(true, "AllowWithout", false, BlueprintSnapshotMode.AllowWithout)]
    public async Task UpdateAndInstall_PassTheModeToTheEngine(bool enabled, string? option, bool dryRun, BlueprintSnapshotMode expected)
    {
        GivenUpdateReturns(new BlueprintUpdateResult { Success = true });
        GivenInstallReturns(Installed());
        var controller = Controller(enabled);

        await controller.ApplyUpdate(Update(option, dryRun), Ct);
        await controller.Apply(new BlueprintApplyRequestDto { BlueprintId = Target, Snapshot = option }, Ct);

        A.CallTo(() => _service.ApplyUpdateAsync(TenantId, A<BlueprintId>._, A<BlueprintUpdateMode>._,
                A<BlueprintUpdateOptions?>.That.Matches(o => o!.Snapshot == expected && o.DryRun == dryRun), A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => _service.ApplyBlueprintAsync(TenantId, A<BlueprintId>._,
                A<BlueprintApplyOptions>.That.Matches(o => o.Snapshot == expected), A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(false, "Required")]
    [InlineData(true, "Off")]
    public async Task ARefusedOption_Is400_AndTheEngineIsNotAsked(bool enabled, string option)
    {
        var controller = Controller(enabled);

        (await controller.ApplyUpdate(Update(option), Ct)).Should().BeOfType<BadRequestObjectResult>();
        (await controller.PreviewUpdate(Update(option), Ct)).Should().BeOfType<BadRequestObjectResult>();
        (await controller.Apply(new BlueprintApplyRequestDto { BlueprintId = Target, Snapshot = option }, Ct))
            .Should().BeOfType<BadRequestObjectResult>();

        A.CallTo(_service).MustNotHaveHappened();
    }

    [Fact]
    public async Task WithBackupsOff_ThePreviewAsksTheEngineAsBefore()
    {
        await Controller(false).PreviewUpdate(Update(), Ct);

        A.CallTo(() => _service.PreviewUpdateAsync(TenantId, A<BlueprintId>._, BlueprintUpdateMode.Merge, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
        A.CallTo(_service).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task WithBackupsOn_ThePreviewJudgesWithTheOptionsOfTheUpdate_AndShowsTheVerdict()
    {
        A.CallTo(() => _service.PreviewUpdateAsync(TenantId, A<BlueprintId>._, BlueprintUpdateMode.Merge,
                A<BlueprintUpdateOptions>.That.Matches(o => o.Snapshot == BlueprintSnapshotMode.Required && o.AllowBlanking),
                A<CancellationToken>._))
            .Returns(new BlueprintUpdatePreview
            {
                Reversibility = Verdict(BlueprintIrreversibleCause.SnapshotTooLarge), SnapshotError = "too large",
                NotRestorable = [new BlueprintNotRestorableAttribute { EntityId = "1", CkTypeId = "T/X", AttributeName = "Password" }]
            });

        var result = await Controller(true)
            .PreviewUpdate(new BlueprintUpdateRequestDto { TargetVersion = Target, AllowBlanking = true }, Ct);

        var preview = result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<BlueprintUpdatePreviewDto>().Subject;
        AssertVerdict(preview.Reversibility, "SnapshotTooLarge");
        preview.SnapshotError.Should().Be("too large");
        preview.NotRestorable.Should().ContainSingle().Which.AttributeName.Should().Be("Password");
    }

    public static TheoryData<BlueprintIrreversibleCause> Causes => new(Enum.GetValues<BlueprintIrreversibleCause>());

    [Theory]
    [MemberData(nameof(Causes))]
    public async Task TheUpdateResult_ShowsEveryCause(BlueprintIrreversibleCause cause)
    {
        GivenUpdateReturns(new BlueprintUpdateResult { Success = true, SnapshotId = "s1", Reversibility = Verdict(cause) });

        var result = (await Controller(true).ApplyUpdate(Update(), Ct)).Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<BlueprintUpdateResultDto>().Subject;

        result.SnapshotId.Should().Be("s1");
        AssertVerdict(result.Reversibility, cause.ToString());
    }

    [Theory]
    [InlineData(BlueprintSnapshotErrorCodes.Running)]
    [InlineData(BlueprintSnapshotErrorCodes.Failed)]
    [InlineData(BlueprintSnapshotErrorCodes.TooLarge)]
    public async Task AnUpdateStoppedBecauseOfItsBackup_Is409WithTheCode(string code)
    {
        GivenUpdateReturns(new BlueprintUpdateResult { Success = false, SnapshotErrorCode = code, Errors = [$"{code}: text"] });

        AssertProblem(await Controller(true).ApplyUpdate(Update(), Ct), code);
    }

    [Theory]
    [InlineData("BLUEPRINT_UPDATE_RUNNING: text", BlueprintSnapshotErrorCodes.Running)]
    [InlineData("Failed to apply blueprint: BLUEPRINT_SNAPSHOT_FAILED: text", BlueprintSnapshotErrorCodes.Failed)]
    [InlineData("BLUEPRINT_SNAPSHOT_TOO_LARGE: text", BlueprintSnapshotErrorCodes.TooLarge)]
    public async Task AnInstallStoppedBecauseOfItsBackup_Is409WithTheCode(string message, string code)
    {
        GivenInstallFails(message);

        AssertProblem(await Controller(true).Apply(new BlueprintApplyRequestDto { BlueprintId = Target }, Ct), code);
    }

    [Fact]
    public async Task AnotherFailure_Stays400()
    {
        GivenInstallFails("seed mentions BLUEPRINT_SNAPSHOT_FAILED: text");
        GivenUpdateReturns(new BlueprintUpdateResult { Success = false, Errors = ["conflict"] });

        (await Controller(true).Apply(new BlueprintApplyRequestDto { BlueprintId = Target }, Ct))
            .Should().BeOfType<BadRequestObjectResult>();
        (await Controller(true).ApplyUpdate(Update(), Ct)).Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task AnInstall_ReportsTheSnapshotsOfTheBlueprintsItChanged()
    {
        var installed = Installed();
        installed.Snapshots =
        [
            new BlueprintSnapshotReference { SnapshotId = "s1", BlueprintName = "Shop", Reversibility = new BlueprintReversibility() }
        ];
        GivenInstallReturns(installed);

        var result = (await Controller(true).Apply(new BlueprintApplyRequestDto { BlueprintId = Target }, Ct))
            .Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<BlueprintApplyResultDto>().Subject;

        var snapshot = result.Snapshots.Should().ContainSingle().Subject;
        snapshot.SnapshotId.Should().Be("s1");
        snapshot.Reversibility.IsReversible.Should().BeTrue();
    }

    private static BlueprintReversibility Verdict(BlueprintIrreversibleCause cause) => new()
    {
        Reasons = [new BlueprintIrreversibleReason { Cause = cause, Subject = "subject", Message = "message" }]
    };

    private static void AssertVerdict(BlueprintReversibilityDto? verdict, string cause)
    {
        verdict.Should().NotBeNull();
        verdict!.IsReversible.Should().BeFalse();
        verdict.Reasons.Should().ContainSingle().Which.Should()
            .BeEquivalentTo(new BlueprintIrreversibleReasonDto { Cause = cause, Subject = "subject", Message = "message" });
    }

    private static void AssertProblem(IActionResult result, string code)
    {
        var answer = result.Should().BeOfType<ObjectResult>().Subject;
        answer.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        answer.ContentTypes.Should().Contain("application/problem+json");
        var problem = answer.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Extensions["code"].Should().Be(code);
        problem.Extensions["blueprintId"].Should().Be(Target);
        problem.Detail.Should().Contain("text");
    }
}
