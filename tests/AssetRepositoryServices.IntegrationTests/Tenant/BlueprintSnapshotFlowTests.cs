using System.Security.Claims;
using System.Text.Json;
using FakeItEasy;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.Blueprints;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.BlueprintBackup;
using Meshmakers.Octo.Backend.AssetRepositoryServices.TenantApi.v1.Controllers;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Tenant;

/// <summary>
///     Blueprint updates with saved previous values, end to end through the controllers, the engine and a MongoDB tenant.
///     Blueprint <c>SnapshotFlowBp</c>: 2.0.0 changes the street of a customer and drops one of two credentials, so a
///     <c>Full</c> update deletes an entity that holds a Secret.
/// </summary>
[Collection(BlueprintUpdateFlowCollection.Name)]
public class BlueprintSnapshotFlowTests(BlueprintUpdateFlowFixture fixture)
{
    private const int TestTimeoutMs = 180_000;
    private const string V1 = "SnapshotFlowBp-1.0.0";
    private const string V2 = "SnapshotFlowBp-2.0.0";
    private const string CustomerRtId = "67000099aaaa1111cccc0001";
    private const string DroppedRtId = "67000099aaaa1111cccc0003";
    private const string TenantStreet = "Tenant Street 4711";
    private const string Password = "fake-pw-marker-4711";

    private static readonly RtCkId<CkTypeId> CustomerType = new("AssetRepositoryIntegrationTest/Customer");
    private static readonly RtCkId<CkTypeId> CredentialType = new("AssetRepositoryIntegrationTest/ServiceCredential");
    private static readonly RtCkId<CkTypeId> BackupType = new("System/BlueprintBackup");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact(Timeout = TestTimeoutMs)]
    public async Task FullUpdate_SavesTheOldValues_AndShowsThemWithoutTheSecret()
    {
        await RunAsync("sn-full", TestContext.Current.CancellationToken, async tenantId =>
        {
            var controller = Blueprints(tenantId, enabled: true);
            var preview = Ok<BlueprintUpdatePreviewDto>(await controller.PreviewUpdate(Request("Full"), Ct));
            preview.Reversibility!.IsReversible.Should().BeTrue(Text(preview.Reversibility));
            (await BackupCountAsync(tenantId)).Should().Be(0, "a preview saves nothing");
            var dryRun = Ok<BlueprintUpdateResultDto>(await controller.ApplyUpdate(Request("Full", dryRun: true), Ct));
            dryRun.Reversibility!.IsReversible.Should().BeTrue(Text(dryRun.Reversibility));
            dryRun.SnapshotId.Should().BeNull();

            var result = Ok<BlueprintUpdateResultDto>(await controller.ApplyUpdate(Request("Full"), Ct));

            result.Reversibility!.IsReversible.Should().BeTrue(Text(result.Reversibility));
            var listed = Ok<IReadOnlyList<BlueprintSnapshotDto>>(await Snapshots(tenantId).List(cancellationToken: Ct))
                .Should().ContainSingle().Subject;
            listed.Should().BeEquivalentTo(new
            {
                result.SnapshotId, BlueprintName = "SnapshotFlowBp", FromVersion = "1.0.0", ToVersion = "2.0.0", Mode = "Full",
                State = "Completed"
            });
            Ok<IReadOnlyList<BlueprintSnapshotDto>>(await Snapshots(tenantId).List("Other", Ct)).Should().BeEmpty();

            var snapshot = Ok<BlueprintSnapshotDetailsDto>(await Snapshots(tenantId).Get(result.SnapshotId!, cancellationToken: Ct));
            snapshot.IsIncomplete.Should().BeFalse();
            var street = snapshot.Entities.Single(e => e.RtId == CustomerRtId).Attributes.Single(a => a.Name == "Street");
            street.Before.Should().Be(TenantStreet);
            street.Written.Should().Be("Seed Street 2");
            var dropped = snapshot.Entities.Single(e => e.RtId == DroppedRtId);
            dropped.Action.Should().Be("Deleted");
            dropped.Attributes.Single(a => a.Name == "Name").Before.Should().Be("dropped");
            var password = dropped.Attributes.Single(a => a.Name == "Password");
            password.Should().BeEquivalentTo(new { HadValue = true, IsWithheld = true, Before = (string?)null, Written = (string?)null });

            // The stored backup does hold the encrypted value, so the answer without it is no accident.
            var stored = await fixture.GetService<IBlueprintSnapshotStore>().GetAsync(tenantId, result.SnapshotId!, Ct);
            var envelope = stored!.Entities.Single(e => e.RtId == DroppedRtId).Attributes.Single(a => a.Name == "Password")
                .Before!.Value.GetProperty("secretEnvelope").GetString();
            envelope.Should().NotBeNullOrEmpty().And.NotContain(Password);
            JsonSerializer.Serialize(snapshot).Should().NotContain(envelope!).And.NotContain(Password);
        });
    }

    [Fact(Timeout = TestTimeoutMs)]
    public async Task WithBackupsOff_TheUpdateRunsAsBefore_AndSavesNothing()
    {
        await RunAsync("sn-off", TestContext.Current.CancellationToken, async tenantId =>
        {
            var result = Ok<BlueprintUpdateResultDto>(await Blueprints(tenantId, enabled: false).ApplyUpdate(Request("Merge"), Ct));

            result.Success.Should().BeTrue();
            result.SnapshotId.Should().BeNull();
            result.Reversibility!.Reasons.Should().ContainSingle().Which.Cause.Should().Be("NoSnapshot");
            (await BackupCountAsync(tenantId)).Should().Be(0);
            (await ReadStreetAsync(tenantId)).Should().Be("Seed Street 2");
        });
    }

    [Fact(Timeout = TestTimeoutMs)]
    public async Task ABackupThatCannotBeSaved_StopsTheUpdate_UnlessTheOperatorAllowsIt()
    {
        await RunAsync("sn-large", TestContext.Current.CancellationToken, async tenantId =>
        {
            var limits = fixture.GetService<IOptions<BlueprintSnapshotOptions>>().Value;
            var limit = limits.MaxTotalBytes;
            limits.MaxTotalBytes = 10;
            try
            {
                var controller = Blueprints(tenantId, enabled: true);

                var refused = (await controller.ApplyUpdate(Request("Merge"), Ct)).Should().BeOfType<ObjectResult>().Subject;

                refused.StatusCode.Should().Be(StatusCodes.Status409Conflict);
                refused.Value.Should().BeOfType<ProblemDetails>().Subject.Extensions["code"].Should().Be("BLUEPRINT_SNAPSHOT_TOO_LARGE");
                (await ReadStreetAsync(tenantId)).Should().Be(TenantStreet, "nothing was changed");

                var allowed = Ok<BlueprintUpdateResultDto>(await controller.ApplyUpdate(Request("Merge", "AllowWithout"), Ct));

                allowed.SnapshotId.Should().BeNull();
                allowed.Reversibility!.Reasons.Should().Contain(r => r.Cause == "NoSnapshot");
                allowed.Warnings.Should().Contain(w => w.Contains("No backup, no way back"));
                (await ReadStreetAsync(tenantId)).Should().Be("Seed Street 2");
            }
            finally
            {
                limits.MaxTotalBytes = limit;
            }
        });
    }

    [Fact(Timeout = TestTimeoutMs)]
    public async Task ASnapshotOfAnotherTenant_IsNotFound()
    {
        await RunAsync("sn-ten-b", TestContext.Current.CancellationToken, async tenantB =>
        {
            var id = Ok<BlueprintUpdateResultDto>(await Blueprints(tenantB, enabled: true).ApplyUpdate(Request("Merge"), Ct)).SnapshotId!;
            await RunAsync("sn-ten-a", TestContext.Current.CancellationToken, async tenantA =>
            {
                (await Snapshots(tenantA).Get(id, cancellationToken: Ct)).Should().BeOfType<NotFoundObjectResult>();
                Ok<IReadOnlyList<BlueprintSnapshotDto>>(await Snapshots(tenantA).List(cancellationToken: Ct)).Should().BeEmpty();
            });
            Ok<BlueprintSnapshotDetailsDto>(await Snapshots(tenantB).Get(id, cancellationToken: Ct)).SnapshotId.Should().Be(id);
        });
    }

    [Fact(Timeout = TestTimeoutMs)]
    public async Task ForcedInstall_SavesTheValuesToo_AndTheConfiguredNumberIsKept()
    {
        await RunAsync("sn-keep", TestContext.Current.CancellationToken, async tenantId =>
        {
            var limits = fixture.GetService<IOptions<BlueprintSnapshotOptions>>().Value;
            var keep = limits.KeepPerBlueprint;
            limits.KeepPerBlueprint = 2;
            try
            {
                var ids = new List<string>();
                for (var i = 0; i < 3; i++)
                {
                    await SetAsync(tenantId, CustomerType, CustomerRtId, "Street", $"Edited {i}");
                    var applied = Ok<BlueprintApplyResultDto>(await Blueprints(tenantId, enabled: true)
                        .Apply(new BlueprintApplyRequestDto { BlueprintId = V1, Force = true }, Ct));
                    ids.Add(applied.Snapshots.Should().ContainSingle().Subject.SnapshotId!);
                }

                var left = Ok<IReadOnlyList<BlueprintSnapshotDto>>(await Snapshots(tenantId).List("SnapshotFlowBp", Ct));

                left.Select(s => s.SnapshotId).Should().Equal(ids[2], ids[1]);
                left.Should().OnlyContain(s => s.Mode == "Install");
            }
            finally
            {
                limits.KeepPerBlueprint = keep;
            }
        });
    }

    private async Task RunAsync(string prefix, CancellationToken cancellationToken, Func<string, Task> test)
    {
        var tenantId = await fixture.CreateTenantAsync(prefix);
        try
        {
            var applied = await fixture.GetBlueprintService().ApplyBlueprintAsync(tenantId, new BlueprintId(V1), false, cancellationToken);
            applied.IsSuccess.Should().BeTrue(string.Join("; ", applied.OperationResult.Messages.Select(m => m.MessageText)));
            await SetAsync(tenantId, CustomerType, CustomerRtId, "Street", TenantStreet);
            await SetAsync(tenantId, CredentialType, DroppedRtId, "Password", Password);
            await test(tenantId);
        }
        finally
        {
            await fixture.DropTenantAsync(tenantId);
        }
    }

    private async Task SetAsync(string tenantId, RtCkId<CkTypeId> type, string rtId, string attribute, string value)
    {
        var repository = (await fixture.GetRuntimeRepositoryProvider().GetRepositoryAsync(tenantId, Ct))!;
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var entity = (await repository.GetRtEntitiesByIdAsync(session, type, [new OctoObjectId(rtId)], RtEntityQueryOptions.Create()))
            .Items.Single();
        entity.SetAttributeRawValue(attribute, value);
        await repository.ReplaceOneRtEntityByIdAsync(session, type, entity.RtId, entity);
        await session.CommitTransactionAsync();
    }

    private async Task<string?> ReadStreetAsync(string tenantId) =>
        (await ReadAsync(tenantId, CustomerType)).Single().GetAttributeStringValueOrDefault("Street");

    private async Task<int> BackupCountAsync(string tenantId) => (await ReadAsync(tenantId, BackupType)).Count;

    private async Task<List<RtEntity>> ReadAsync(string tenantId, RtCkId<CkTypeId> type)
    {
        var repository = (await fixture.GetRuntimeRepositoryProvider().GetRepositoryAsync(tenantId, Ct))!;
        using var session = await repository.GetSessionAsync();
        return (await repository.GetRtEntitiesByTypeAsync(session, type, RtEntityQueryOptions.Create())).Items.ToList();
    }

    private static BlueprintUpdateRequestDto Request(string mode, string? snapshot = null, bool dryRun = false) =>
        new() { TargetVersion = V2, UpdateMode = mode, Snapshot = snapshot, DryRun = dryRun };

    private BlueprintsController Blueprints(string tenantId, bool enabled) => InTenant(tenantId, new BlueprintsController(
        fixture.GetBlueprintHistory(), fixture.GetBlueprintService(), fixture.GetBlueprintInstallations(),
        A.Fake<IAuthorizationService>(), NullLogger<BlueprintsController>.Instance,
        backupOptions: Options.Create(new BlueprintBackupOptions { Enabled = enabled })));

    private BlueprintSnapshotsController Snapshots(string tenantId) => InTenant(tenantId,
        new BlueprintSnapshotsController(fixture.GetService<IBlueprintSnapshotReader>(),
            NullLogger<BlueprintSnapshotsController>.Instance));

    private static T InTenant<T>(string tenantId, T controller) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                Request = { RouteValues = { ["tenantId"] = tenantId } },
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "operator"), new Claim("tenant_id", tenantId)], "Bearer"))
            }
        };
        return controller;
    }

    private static T Ok<T>(IActionResult result) where T : class =>
        result.Should().BeOfType<OkObjectResult>((result as ObjectResult)?.Value is { } v ? JsonSerializer.Serialize(v) : "")
            .Subject.Value.Should().BeAssignableTo<T>().Subject;

    private static string Text(BlueprintReversibilityDto verdict) => string.Join("; ", verdict.Reasons.Select(r => $"{r.Cause}: {r.Message}"));
}
