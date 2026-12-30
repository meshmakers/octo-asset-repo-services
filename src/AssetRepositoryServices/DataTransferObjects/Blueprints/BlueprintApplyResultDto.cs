namespace Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.Blueprints;

/// <summary>
///     Result of a blueprint apply operation.
/// </summary>
public class BlueprintApplyResultDto
{
    /// <summary>Whether the apply completed successfully.</summary>
    public bool Success { get; set; }

    /// <summary>Tenant the blueprint was applied to.</summary>
    public string TenantId { get; set; } = string.Empty;

    /// <summary>Fully-qualified blueprint id that was applied.</summary>
    public string BlueprintId { get; set; } = string.Empty;

    /// <summary>Application mode used: Initial or ReApply.</summary>
    public string ApplicationMode { get; set; } = string.Empty;

    /// <summary>Number of seed-data files that were imported.</summary>
    public int SeedDataFilesApplied { get; set; }

    /// <summary>CK models loaded as part of the application.</summary>
    public List<string> LoadedCkModels { get; set; } = [];

    /// <summary>Warnings raised during the operation.</summary>
    public List<string> Warnings { get; set; } = [];

    /// <summary>
    ///     Attributes a blueprint update would have blanked and what happened to each (AB#6315);
    ///     empty for an install.
    /// </summary>
    public List<BlueprintBlankedAttributeDto> BlankedAttributes { get; set; } = [];

    /// <summary>
    ///     Update only (AB#7997): columns the update added to activated archives, each with its outcome. Empty when none.
    /// </summary>
    public List<BlueprintArchiveColumnAdditionDto> ArchiveColumnsAdded { get; set; } = [];

    /// <summary>
    ///     AB#7991: the archives of the seed and what the operation did with each - new archives activated (or skipped
    ///     with a reason, or failed), pre-existing ones untouched - and for new rollups the backfill job. Empty when the
    ///     seed carries no archive.
    /// </summary>
    public List<BlueprintArchiveActivationDto> ArchiveActivations { get; set; } = [];


    /// <summary>
    ///     Tenant-owned seed entities an update leaves untouched because the tenant still holds them
    ///     (AB#6454, engine AB#6383). Identity only, never attribute values. Counted in the skipped total.
    /// </summary>
    public List<BlueprintTenantOwnedEntityDto> TenantOwnedSkipped { get; set; } = [];

    /// <summary>
    ///     Tenant-owned seed entities the tenant deleted and the update does not bring back (AB#6454).
    ///     <c>EntityId</c> is <c>null</c>. Counted in the skipped total.
    /// </summary>
    public List<BlueprintTenantOwnedEntityDto> TenantOwnedStaysDeleted { get; set; } = [];

    /// <summary>
    ///     Unedited tenant-owned seed entities that receive the new seed content (AB#8778): their compared content
    ///     equals what the seed of the installed version wrote. Not in <c>Safe</c> mode (it only adds; there they stay in
    ///     <c>TenantOwnedSkipped</c>). Identity only. Counted in the updated total.
    /// </summary>
    public List<BlueprintTenantOwnedEntityDto> TenantOwnedRefreshed { get; set; } = [];

    /// <summary>
    ///     Tenant-owned seed entities for which the target version brings new seed content but whose unedited state
    ///     is not proven (AB#8778): their content differs from the installed seed, or the comparison was not possible
    ///     (installed seed not readable, entity of another blueprint). Kept; also listed in <c>TenantOwnedSkipped</c>.
    ///     Identity only.
    /// </summary>
    public List<BlueprintTenantOwnedEntityDto> TenantOwnedUpdateAvailable { get; set; } = [];

    /// <summary>
    ///     True when the CK models of the update would break at least one installed model (tenant upgrade guard,
    ///     AB#6871). In a preview or a dry run it announces that a real update is refused with
    ///     <c>409 CK_UPGRADE_BLOCKED</c> unless it is forced; <see cref="Blockers" /> lists what breaks. Read-only
    ///     information, nothing was written.
    /// </summary>
    public bool IsBlocked { get; set; }

    /// <summary>
    ///     The CK models (full ids) the tenant upgrade guard judged as one set (AB#6871): the floors of the blueprint
    ///     the tenant does not hold in a satisfying-or-newer version. Empty when the guard did not run.
    /// </summary>
    public List<string> CkUpdateSet { get; set; } = [];

    /// <summary>
    ///     The installed models the CK update set breaks (AB#6871; same entries as the library status, AB#6868):
    ///     the blockers a caller forced past, or those a dry run reports. Empty when nothing breaks.
    /// </summary>
    public List<CkModelCatalog.CkUpgradeBlockerDto> Blockers { get; set; } = [];

    /// <summary>Update only: id of the snapshot of the overwritten values; <c>null</c> when none was saved.</summary>
    public string? SnapshotId { get; set; }

    /// <summary>
    ///     Update only: whether the update can be undone, with one reason per cause; <c>null</c> when it was not judged. Without a
    ///     snapshot of the overwritten values the cause is <c>NoSnapshot</c>.
    /// </summary>
    public BlueprintReversibilityDto? Reversibility { get; set; }

    /// <summary>Update only: attributes whose old value is not restorable. Identity only.</summary>
    public List<BlueprintNotRestorableAttributeDto> NotRestorable { get; set; } = [];

    /// <summary>
    ///     Install only: the snapshots of the installed blueprints the install changed. Empty when it changed none or
    ///     backups are switched off.
    /// </summary>
    public List<BlueprintSnapshotReferenceDto> Snapshots { get; set; } = [];
}
