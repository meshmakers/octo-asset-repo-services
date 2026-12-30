using GraphQL.Types;
using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.Blueprints;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Blueprints;

/// <summary>
/// GraphQL projection of <see cref="BlueprintUpdatePreviewDto"/>. The "what would change"
/// summary returned by <c>previewUpdate</c> — adds/updates/unchanged/deletes counts, warnings,
/// the per-entity conflict list the studio uses to drive its resolution UI, and the attribute-level
/// change list (AB#5297).
/// </summary>
// ReSharper disable once ClassNeverInstantiated.Global
internal sealed class BlueprintUpdatePreviewDtoType : ObjectGraphType<BlueprintUpdatePreviewDto>
{
    public BlueprintUpdatePreviewDtoType()
    {
        Name = "BlueprintUpdatePreview";
        Description = "Diff of a planned blueprint update — counts and conflicts, no side effects.";

        Field<NonNullGraphType<StringGraphType>>("targetVersion")
            .Description("Fully-qualified id of the target blueprint version.")
            .Resolve(ctx => ctx.Source!.TargetVersion);

        Field<NonNullGraphType<IntGraphType>>("entitiesToAdd")
            .Description("Number of entities the update would add.")
            .Resolve(ctx => ctx.Source!.EntitiesToAdd);

        Field<NonNullGraphType<IntGraphType>>("entitiesToUpdate")
            .Description("Number of entities the update would upsert.")
            .Resolve(ctx => ctx.Source!.EntitiesToUpdate);

        Field<NonNullGraphType<IntGraphType>>("entitiesToDelete")
            .Description("Number of entities the update would delete (Full mode only).")
            .Resolve(ctx => ctx.Source!.EntitiesToDelete);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<BlueprintConflictDtoType>>>>("conflicts")
            .Description("Per-entity conflicts the studio needs to resolve before the apply.")
            .Resolve(ctx => ctx.Source!.Conflicts);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<StringGraphType>>>>("warnings")
            .Description("Non-blocking warnings reported by the diff (e.g. mode-specific notices).")
            .Resolve(ctx => ctx.Source!.Warnings);

        Field<NonNullGraphType<IntGraphType>>("entitiesUnchanged")
            .Description("Number of blueprint-managed entities the update would re-apply without changing an attribute.")
            .Resolve(ctx => ctx.Source!.EntitiesUnchanged);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<BlueprintEntityChangeDtoType>>>>("changes")
            .Description("Attribute-level diff per entity counted in entitiesToUpdate - what the operator reads before applying.")
            .Resolve(ctx => ctx.Source!.Changes);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<BlueprintBlankedAttributeDtoType>>>>("blankedAttributes")
            .Description("Attributes whose non-empty tenant value the seed would blank (AB#6315). Without confirmation the update keeps them; confirm via allowBlanking / confirmedBlankings.")
            .Resolve(ctx => ctx.Source!.BlankedAttributes);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<BlueprintTenantOwnedEntityDtoType>>>>("tenantOwnedSkipped")
            .Description("Tenant-owned seed entities the update leaves untouched because the tenant still holds them (AB#6454). Identity only, no values.")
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
            .Description("Whether the update can be undone, with one reason per cause; null when it was not judged.")
            .Resolve(ctx => ctx.Source!.Reversibility);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<BlueprintNotRestorableAttributeDtoType>>>>("notRestorable")
            .Description("Attributes whose old value is not restorable: secrets stored as plain text, files of deleted entities. Identity only, no values.")
            .Resolve(ctx => ctx.Source!.NotRestorable);

        Field<StringGraphType>("snapshotError")
            .Description("Why the overwritten values cannot be saved. The update is then refused unless it runs with snapshot AllowWithout.")
            .Resolve(ctx => ctx.Source!.SnapshotError);
    }
}
