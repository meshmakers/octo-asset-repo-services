using GraphQL;
using GraphQL.Types;
using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.Blueprints;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Blueprints;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.BlueprintBackup;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Meshmakers.Octo.Services.Infrastructure.Authorization;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL;

/// <summary>
/// Write-side blueprint resolvers. Mounted under the <c>blueprints</c> field on the tenant
/// <c>OctoMutation</c> root. Mirrors the REST <see cref="TenantApi.v1.Controllers.BlueprintsController"/>
/// surface (install / applyUpdate / uninstall) but as typed GraphQL.
///
/// Each mutation enforces the <see cref="CommonConstants.AdminPanelManagementRole"/> role and, since AB#8529, the
/// <see cref="CommonConstants.DataModelManagementRole"/> role at field level (a blueprint installs and changes CK
/// models) — the AspNetCore policy on the GraphQL endpoint only verifies authentication, not the specific roles needed
/// for blueprint write operations. A missing <c>DataModelManagement</c> role is the error code
/// <c>DataModelManagementRequired</c>, like the REST <c>403</c>.
/// </summary>
[DoNotRegister]
internal sealed class BlueprintsMutation : ObjectGraphType
{
    private readonly ILogger<BlueprintsMutation> _logger;

    public BlueprintsMutation(ILogger<BlueprintsMutation> logger)
    {
        _logger = logger;
        Name = "BlueprintsMutation";
        Description = "Install, update and uninstall blueprints on the active tenant.";

        Field<BlueprintApplyResultDtoType>("install")
            .Description("Applies a blueprint to the tenant for the first time. With force=true, re-applies seed data via upsert (recovery path).")
            .Argument<NonNullGraphType<StringGraphType>>("blueprintId", "Fully-qualified blueprint id (Name-Version).")
            .Argument<BooleanGraphType>("force", "Re-apply seed data even if the same version is already recorded. Defaults to false.")
            .Argument<StringGraphType>("snapshot", "Whether the overwritten values must be saved first: Required, or AllowWithout to run also when they cannot be saved (there is then no way back). Default: Required where the installation has backups switched on; where it has not, nothing is saved and Required is refused.")
            .ResolveAsync(ResolveInstallAsync);

        Field<BlueprintApplyResultDtoType>("applyUpdate")
            .Description("Applies a blueprint update to the tenant. Conflict resolutions and dry-run are controlled by the input. Returns the resulting apply summary.")
            .Argument<NonNullGraphType<BlueprintUpdateRequestInputType>>("input", "Update parameters.")
            .ResolveAsync(ResolveApplyUpdateAsync);

        Field<BlueprintUninstallResultDtoType>("uninstall")
            .Description("Removes a blueprint from the tenant. With cascade=true, dependents are uninstalled first and orphan dependencies are auto-cleaned.")
            .Argument<NonNullGraphType<StringGraphType>>("blueprintName", "Blueprint name (without version).")
            .Argument<BooleanGraphType>("cascade", "Also uninstall dependents and orphan dependencies. Defaults to false.")
            .Argument<BooleanGraphType>("dryRun", "Change nothing; report which entities the uninstall would erase and which tenant-owned seed entities it would keep. Defaults to false.")
            .ResolveAsync(ResolveUninstallAsync);
    }

    private async Task<object?> ResolveInstallAsync(IResolveFieldContext<object?> ctx)
    {
        try
        {
            if (!RequireBlueprintWriteRoles(ctx, "install")) return null;

            var blueprintIdRaw = ctx.GetArgument<string>("blueprintId");
            var force = ctx.GetArgument<bool?>("force") ?? false;
            if (string.IsNullOrWhiteSpace(blueprintIdRaw))
            {
                ctx.Errors.Add(new ExecutionError("blueprintId is required") { Code = "BAD_REQUEST" });
                return null;
            }

            BlueprintId blueprintId;
            try { blueprintId = new BlueprintId(blueprintIdRaw); }
            catch (ArgumentException e)
            {
                ctx.Errors.Add(new ExecutionError($"Invalid blueprintId: {e.Message}") { Code = "BAD_REQUEST" });
                return null;
            }

            if (!TryGetSnapshotMode(ctx, ctx.GetArgument<string?>("snapshot"), out var snapshotMode)) return null;

            var gql = (GraphQlUserContext)ctx.UserContext;
            var blueprintService = ctx.RequestServices!.GetRequiredService<IBlueprintService>();

            // AB#6871: the tenant upgrade guard applies to every surface; GraphQL has no force option (an override is
            // an API / octo-cli operation for data model managers).
            // A blueprint run reads and writes whole types: no runtime query time limit (batch path).
            using var noQueryTimeLimit = RuntimeQueryTimeLimit.Disable();
            var result = await blueprintService.ApplyBlueprintAsync(
                gql.TenantId, blueprintId,
                new BlueprintApplyOptions
                {
                    Force = force, CkUpgradeGuard = BlueprintCkUpgradeGuardMode.Enforce, Snapshot = snapshotMode
                },
                ctx.CancellationToken);

            if (!result.IsSuccess)
            {
                if (result.IsCkUpgradeBlocked)
                {
                    // AB#6935: one self-contained error (blockers in extensions); the field is nullable, so no second
                    // "cannot return null" error follows.
                    var blocked = CkUpgradeBlockedGraphQlError.Create(
                        blueprintId.FullName, result.CkUpdateSet, result.CkUpgradeBlockers);
                    blocked.Path = ctx.Path;
                    ctx.Errors.Add(blocked);
                    return null;
                }

                var errors = result.OperationResult.Messages
                    .Where(m => m.MessageLevel == MessageLevel.Error)
                    .Select(m => m.MessageText)
                    .ToList();
                ctx.Errors.Add(new ExecutionError(string.Join(", ",
                    errors.Count > 0 ? errors : new[] { "Blueprint apply failed" }))
                {
                    Code = BlueprintSnapshotError.CodeOf(result) ?? "OPERATION_FAILED"
                });
                return null;
            }

            return new BlueprintApplyResultDto
            {
                Success = true,
                TenantId = result.TenantId ?? gql.TenantId,
                BlueprintId = result.BlueprintId?.FullName ?? blueprintIdRaw,
                ApplicationMode = (force
                    ? BlueprintApplicationMode.ReApply
                    : BlueprintApplicationMode.Initial).ToString(),
                SeedDataFilesApplied = result.AppliedSeedDataFiles.Count,
                LoadedCkModels = result.LoadedCkModels.Select(m => m.ToString()).ToList(),
                ArchiveActivations = BlueprintUpdatePreviewMapper.ToDtos(result.ArchiveActivations),
                Snapshots = BlueprintUpdatePreviewMapper.ToDtos(result.Snapshots),
                Warnings = result.OperationResult.Messages
                    .Where(m => m.MessageLevel == MessageLevel.Warning)
                    .Select(m => m.MessageText)
                    .ToList()
            };
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Blueprint install failed");
            return ctx.HandleException(e);
        }
    }

    private async Task<object?> ResolveApplyUpdateAsync(IResolveFieldContext<object?> ctx)
    {
        try
        {
            if (!RequireBlueprintWriteRoles(ctx, "applyUpdate")) return null;

            var input = ctx.GetArgument<BlueprintUpdateRequestInputDto>("input");
            if (string.IsNullOrWhiteSpace(input.TargetVersion))
            {
                ctx.Errors.Add(new ExecutionError("targetVersion is required") { Code = "BAD_REQUEST" });
                return null;
            }

            var gql = (GraphQlUserContext)ctx.UserContext;
            var blueprintService = ctx.RequestServices!.GetRequiredService<IBlueprintService>();

            BlueprintId targetBlueprintId;
            try { targetBlueprintId = new BlueprintId(input.TargetVersion); }
            catch (ArgumentException e)
            {
                ctx.Errors.Add(new ExecutionError($"Invalid targetVersion: {e.Message}") { Code = "BAD_REQUEST" });
                return null;
            }

            if (!TryGetSnapshotMode(ctx, input.Snapshot, out var snapshotMode)) return null;
            var options = CreateUpdateOptions(input, snapshotMode);

            // A blueprint run reads and writes whole types: no runtime query time limit (batch path).
            using var noQueryTimeLimit = RuntimeQueryTimeLimit.Disable();
            var result = await blueprintService.ApplyUpdateAsync(
                gql.TenantId, targetBlueprintId, input.UpdateMode, options, ctx.CancellationToken);

            if (!result.Success)
            {
                if (result.IsCkUpgradeBlocked)
                {
                    var blocked = CkUpgradeBlockedGraphQlError.Create(
                        targetBlueprintId.FullName, result.CkUpdateSet, result.CkUpgradeBlockers);
                    blocked.Path = ctx.Path;
                    ctx.Errors.Add(blocked);
                    return null;
                }

                ctx.Errors.Add(new ExecutionError(string.Join(", ",
                    result.Errors.Count > 0 ? result.Errors : new[] { "Blueprint update failed" }))
                {
                    Code = result.SnapshotErrorCode ?? "OPERATION_FAILED"
                });
                return null;
            }

            return new BlueprintApplyResultDto
            {
                Success = true,
                TenantId = gql.TenantId,
                BlueprintId = input.TargetVersion,
                ApplicationMode = input.DryRun
                    ? "DryRun"
                    : BlueprintApplicationMode.Update.ToString(),
                SeedDataFilesApplied = result.EntitiesAdded + result.EntitiesUpdated,
                LoadedCkModels = [],
                Warnings = result.Warnings.ToList(),
                BlankedAttributes = BlueprintUpdatePreviewMapper.ToDtos(result.BlankedAttributes),
                ArchiveColumnsAdded = BlueprintUpdatePreviewMapper.ToDtos(result.ArchiveColumnsAdded),
                ArchiveActivations = BlueprintUpdatePreviewMapper.ToDtos(result.ArchiveActivations),
                TenantOwnedSkipped = BlueprintUpdatePreviewMapper.ToDtos(result.TenantOwnedSkipped),
                TenantOwnedStaysDeleted = BlueprintUpdatePreviewMapper.ToDtos(result.TenantOwnedStaysDeleted),
                TenantOwnedRefreshed = BlueprintUpdatePreviewMapper.ToDtos(result.TenantOwnedRefreshed),
                TenantOwnedUpdateAvailable = BlueprintUpdatePreviewMapper.ToDtos(result.TenantOwnedUpdateAvailable),
                // AB#6871: a dry run reports what a real update would be refused for.
                IsBlocked = result.IsCkUpgradeBlocked,
                CkUpdateSet = result.CkUpdateSet.ToList(),
                Blockers = BlueprintUpdatePreviewMapper.ToDtos(result.CkUpgradeBlockers),
                SnapshotId = result.SnapshotId,
                Reversibility = BlueprintUpdatePreviewMapper.ToDto(result.Reversibility),
                NotRestorable = BlueprintUpdatePreviewMapper.ToDtos(result.NotRestorable)
            };
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Blueprint applyUpdate failed");
            return ctx.HandleException(e);
        }
    }

    private async Task<object?> ResolveUninstallAsync(IResolveFieldContext<object?> ctx)
    {
        try
        {
            if (!RequireBlueprintWriteRoles(ctx, "uninstall")) return null;

            var blueprintName = ctx.GetArgument<string>("blueprintName");
            var cascade = ctx.GetArgument<bool?>("cascade") ?? false;
            var dryRun = ctx.GetArgument<bool?>("dryRun") ?? false;
            if (string.IsNullOrWhiteSpace(blueprintName))
            {
                ctx.Errors.Add(new ExecutionError("blueprintName is required") { Code = "BAD_REQUEST" });
                return null;
            }

            var gql = (GraphQlUserContext)ctx.UserContext;
            var blueprintService = ctx.RequestServices!.GetRequiredService<IBlueprintService>();

            // A blueprint run reads and writes whole types: no runtime query time limit (batch path).
            using var noQueryTimeLimit = RuntimeQueryTimeLimit.Disable();
            var result = dryRun
                ? await blueprintService.PreviewUninstallAsync(gql.TenantId, blueprintName, cascade, ctx.CancellationToken)
                : await blueprintService.UninstallAsync(gql.TenantId, blueprintName, cascade, ctx.CancellationToken);

            return BlueprintUninstallResultMapper.ToDto(result);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Blueprint uninstall failed");
            return ctx.HandleException(e);
        }
    }

    /// <summary>The engine options of an update input. The preview judges with the same options as the update.</summary>
    internal static BlueprintUpdateOptions CreateUpdateOptions(BlueprintUpdateRequestInputDto input,
        BlueprintSnapshotMode snapshotMode) => new()
    {
        DryRun = input.DryRun,
        AllowBlanking = input.AllowBlanking,
        ConfirmedBlankings = BlueprintUpdatePreviewMapper.ToConfirmations(
            input.ConfirmedBlankings?.Select(c => new BlueprintBlankingConfirmationDto
                { RtId = c.RtId, AttributeName = c.AttributeName })),
        // AB#6871: the tenant upgrade guard applies to every surface; GraphQL has no force option.
        CkUpgradeGuard = BlueprintCkUpgradeGuardMode.Enforce,
        ConflictResolutions = input.ConflictResolutions is { Count: > 0 }
            ? input.ConflictResolutions.ToDictionary(r => r.EntityId,
                r => Enum.Parse<ConflictResolution>(r.Resolution, ignoreCase: true))
            : null,
        Snapshot = snapshotMode
    };

    /// <summary>The snapshot mode of the request under the host configuration; adds the error when it is refused.</summary>
    internal static bool TryGetSnapshotMode(IResolveFieldContext<object?> ctx, string? requested,
        out BlueprintSnapshotMode mode)
    {
        var options = ctx.RequestServices?.GetService<IOptions<BlueprintBackupOptions>>()?.Value ??
                      new BlueprintBackupOptions();
        if (options.TryGetMode(requested, out mode, out var error))
        {
            return true;
        }

        ctx.Errors.Add(new ExecutionError(error!) { Code = "BAD_REQUEST" });
        return false;
    }

    private static bool RequireBlueprintWriteRoles(IResolveFieldContext<object?> ctx, string operation)
    {
        var gql = (GraphQlUserContext)ctx.UserContext;
        if (gql.User?.IsInRole(CommonConstants.AdminPanelManagementRole) != true)
        {
            ctx.Errors.Add(new ExecutionError(
                $"Blueprint {operation} requires the '{CommonConstants.AdminPanelManagementRole}' role.")
            {
                Code = Statics.GraphQlForbidden,
            });
            return false;
        }

        // AB#8529: a blueprint changes the tenant's data model, the same right as the REST DataModelManagementPolicy.
        if (gql.User == null ||
            !TenantRoleAuthorizationHandler.HasTenantRole(gql.User, CommonConstants.DataModelManagementRole))
        {
            ctx.Errors.Add(new ExecutionError(
                $"Access is denied: blueprint {operation} requires the role '{CommonConstants.DataModelManagementRole}' " +
                "in the tenant. The token carries no such role; ask a tenant administrator to grant it.")
            {
                Code = AssetRepositoryServiceConstants.DataModelManagementRequiredCode,
            });
            return false;
        }

        return true;
    }
}
