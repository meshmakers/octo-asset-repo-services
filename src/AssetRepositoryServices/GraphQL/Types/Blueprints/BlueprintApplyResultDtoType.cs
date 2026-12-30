using GraphQL.Types;
using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.Blueprints;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Blueprints;

/// <summary>
/// GraphQL projection of <see cref="BlueprintApplyResultDto"/>. Outcome of an
/// <c>installBlueprint</c> mutation.
/// </summary>
// ReSharper disable once ClassNeverInstantiated.Global
internal sealed class BlueprintApplyResultDtoType : ObjectGraphType<BlueprintApplyResultDto>
{
    public BlueprintApplyResultDtoType()
    {
        Name = "BlueprintApplyResult";
        Description = "Result of installing a blueprint on a tenant.";

        Field<NonNullGraphType<BooleanGraphType>>("success")
            .Description("True when the install completed without errors.")
            .Resolve(ctx => ctx.Source!.Success);

        Field<NonNullGraphType<StringGraphType>>("tenantId")
            .Description("Tenant the blueprint was applied to.")
            .Resolve(ctx => ctx.Source!.TenantId);

        Field<NonNullGraphType<StringGraphType>>("blueprintId")
            .Description("Fully-qualified blueprint id that was applied.")
            .Resolve(ctx => ctx.Source!.BlueprintId);

        Field<NonNullGraphType<StringGraphType>>("applicationMode")
            .Description("Application mode used: Initial or ReApply.")
            .Resolve(ctx => ctx.Source!.ApplicationMode);

        Field<NonNullGraphType<IntGraphType>>("seedDataFilesApplied")
            .Description("Number of seed-data files imported as part of the apply.")
            .Resolve(ctx => ctx.Source!.SeedDataFilesApplied);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<StringGraphType>>>>("loadedCkModels")
            .Description("CK model dependencies loaded into the tenant by this apply.")
            .Resolve(ctx => ctx.Source!.LoadedCkModels);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<StringGraphType>>>>("warnings")
            .Description("Non-blocking warnings produced during the apply.")
            .Resolve(ctx => ctx.Source!.Warnings);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<BlueprintBlankedAttributeDtoType>>>>("blankedAttributes")
            .Description("Update only (AB#6315): attributes the seed would have blanked and what happened to each (appliedOnUpdate false = tenant value kept). Empty for an install.")
            .Resolve(ctx => ctx.Source!.BlankedAttributes);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<BlueprintArchiveColumnAdditionDtoType>>>>("archiveColumnsAdded")
            .Description("Update only (AB#7997): columns the update added to activated archives (ingested through ADD COLUMN, computed with a queued backfill job), each with its outcome. Empty for an install.")
            .Resolve(ctx => ctx.Source!.ArchiveColumnsAdded);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<BlueprintArchiveActivationDtoType>>>>("archiveActivations")
            .Description("AB#7991: the archives of the seed and what the install or update did with each (new archives activated, skipped with a reason, or failed; pre-existing ones untouched) and the backfill job of each new rollup.")
            .Resolve(ctx => ctx.Source!.ArchiveActivations);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<BlueprintTenantOwnedEntityDtoType>>>>("tenantOwnedSkipped")
            .Description("Update only (AB#6454): tenant-owned seed entities the update left untouched because the tenant still holds them. Empty for an install. Identity only, no values.")
            .Resolve(ctx => ctx.Source!.TenantOwnedSkipped);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<BlueprintTenantOwnedEntityDtoType>>>>("tenantOwnedStaysDeleted")
            .Description("Tenant-owned seed entities the tenant deleted and the update does not bring back (AB#6454). entityId is null. Identity only, no values.")
            .Resolve(ctx => ctx.Source!.TenantOwnedStaysDeleted);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<BlueprintTenantOwnedEntityDtoType>>>>("tenantOwnedRefreshed")
            .Description("Unedited tenant-owned seed entities that receive the new seed content (AB#8778): their compared content equals what the installed version's seed wrote. Not in Safe mode. Identity only, no values.")
            .Resolve(ctx => ctx.Source!.TenantOwnedRefreshed);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<BlueprintTenantOwnedEntityDtoType>>>>("tenantOwnedUpdateAvailable")
            .Description("Tenant-owned seed entities for which the target version brings new seed content but whose unedited state is not proven - content differs from the installed seed, or the comparison was not possible (AB#8778). Kept; also listed in tenantOwnedSkipped. Identity only, no values.")
            .Resolve(ctx => ctx.Source!.TenantOwnedUpdateAvailable);

        Field<NonNullGraphType<BooleanGraphType>>("isBlocked")
            .Description("AB#6871: true when the CK models of the update would break an installed model. Read-only information; a real update is refused with CK_UPGRADE_BLOCKED while true.")
            .Resolve(ctx => ctx.Source!.IsBlocked);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<StringGraphType>>>>("ckUpdateSet")
            .Description("AB#6871: the CK models (full ids) the tenant upgrade guard judged as one set.")
            .Resolve(ctx => ctx.Source!.CkUpdateSet);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<BlueprintCkUpgradeBlockerDtoType>>>>("blockers")
            .Description("AB#6871: the installed models the CK update set would break (same entries as the library status).")
            .Resolve(ctx => ctx.Source!.Blockers);

        Field<BlueprintReversibilityDtoType>("reversibility")
            .Description("Update only: Whether the update can be undone, with one reason per cause; null when it was not judged.")
            .Resolve(ctx => ctx.Source!.Reversibility);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<BlueprintNotRestorableAttributeDtoType>>>>("notRestorable")
            .Description("Update only: Attributes whose old value is not restorable: secrets stored as plain text, files of deleted entities. Identity only, no values.")
            .Resolve(ctx => ctx.Source!.NotRestorable);

        Field<StringGraphType>("snapshotId")
            .Description("Update only: id of the snapshot of the overwritten values; null when none was saved.")
            .Resolve(ctx => ctx.Source!.SnapshotId);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<BlueprintSnapshotReferenceDtoType>>>>("snapshots")
            .Description("Install only: the snapshots of the installed blueprints the install changed.")
            .Resolve(ctx => ctx.Source!.Snapshots);
    }
}
