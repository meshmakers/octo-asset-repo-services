namespace Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.Blueprints;

/// <summary>
///     Preview of changes that would be applied by a blueprint update
/// </summary>
public class BlueprintUpdatePreviewDto
{
    /// <summary>
    ///     Target version to update to
    /// </summary>
    public string TargetVersion { get; set; } = string.Empty;

    /// <summary>
    ///     Number of entities that would be added
    /// </summary>
    public int EntitiesToAdd { get; set; }

    /// <summary>
    ///     Number of entities that would be updated
    /// </summary>
    public int EntitiesToUpdate { get; set; }

    /// <summary>
    ///     Number of entities that would be deleted
    /// </summary>
    public int EntitiesToDelete { get; set; }

    /// <summary>
    ///     List of conflicts that would occur
    /// </summary>
    public List<BlueprintConflictDto> Conflicts { get; set; } = [];

    /// <summary>
    ///     List of warnings
    /// </summary>
    public List<string> Warnings { get; set; } = [];

    /// <summary>
    ///     Number of blueprint-managed entities the update would re-apply without changing a single
    ///     attribute (AB#5297). <see cref="EntitiesToUpdate" /> + this = the managed entities that
    ///     exist on the tenant.
    /// </summary>
    public int EntitiesUnchanged { get; set; }

    /// <summary>
    ///     One entry per entity counted in <see cref="EntitiesToUpdate" />: which attributes the
    ///     update would change, with the tenant's current value and the seed's value. This is the
    ///     list an operator reads before touching a production tenant (AB#5297, AB#5308).
    /// </summary>
    public List<BlueprintEntityChangeDto> Changes { get; set; } = [];

    /// <summary>
    ///     Attributes whose non-empty tenant value the seed would blank (AB#6315, incident AB#6310).
    ///     Without explicit confirmation the update keeps them (<c>AppliedOnUpdate</c> is
    ///     <c>false</c>). Descriptions only, never values.
    /// </summary>
    public List<BlueprintBlankedAttributeDto> BlankedAttributes { get; set; } = [];

    /// <summary>
    ///     Tenant-owned seed entities the update leaves untouched because the tenant still holds them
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

    /// <summary>
    ///     Whether the update can be undone, with one reason per cause; <c>null</c> when it was not judged. Without a
    ///     snapshot of the overwritten values the cause is <c>NoSnapshot</c>.
    /// </summary>
    public BlueprintReversibilityDto? Reversibility { get; set; }

    /// <summary>
    ///     Why no snapshot of the overwritten values can be saved. The update is then refused, unless it runs with
    ///     <c>Snapshot = AllowWithout</c>.
    /// </summary>
    public string? SnapshotError { get; set; }

    /// <summary>Attributes whose old value is not restorable. Identity only.</summary>
    public List<BlueprintNotRestorableAttributeDto> NotRestorable { get; set; } = [];
}

/// <summary>
///     A tenant-owned seed entity a blueprint update did not write (AB#6454): the tenant still holds
///     it (skipped) or deleted it (stays deleted). Identity only - tenant-owned entities may hold
///     credentials, so no attribute values travel.
/// </summary>
public class BlueprintTenantOwnedEntityDto
{
    /// <summary>Identity key of the seed entity: its well-known name, else its runtime id.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Construction-kit type of the entity.</summary>
    public string CkTypeId { get; set; } = string.Empty;

    /// <summary>Runtime id on the tenant; <c>null</c> for an entity the tenant deleted.</summary>
    public string? EntityId { get; set; }

    /// <summary>Well-known name of the entity, when the seed assigns one.</summary>
    public string? WellKnownName { get; set; }
}

/// <summary>
///     One attribute whose non-empty tenant value a blueprint update would blank (AB#6315). Values
///     are described by kind and size, never included - the attribute may hold credentials.
/// </summary>
public class BlueprintBlankedAttributeDto
{
    /// <summary>Runtime id of the entity.</summary>
    public string RtId { get; set; } = string.Empty;

    /// <summary>Construction-kit type of the entity.</summary>
    public string CkTypeId { get; set; } = string.Empty;

    /// <summary>Attribute name as stored.</summary>
    public string AttributeName { get; set; } = string.Empty;

    /// <summary>
    ///     Why the seed counts as blanking: <c>SeedEmpty</c> (empty value, or a JSON text emptying a
    ///     string the tenant filled), <c>SeedOmitted</c> (attribute not declared by the seed) or
    ///     <c>ResetToDefault</c> (current value differs from the CK default; the incoming value is the
    ///     default, AB#6395).
    /// </summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>What the tenant holds, e.g. <c>string (223 chars)</c>.</summary>
    public string? CurrentSummary { get; set; }

    /// <summary>What the seed carries, e.g. <c>string (110 chars)</c>, <c>empty string</c>, <c>omitted</c>.</summary>
    public string? IncomingSummary { get; set; }

    /// <summary>
    ///     <c>false</c>: the update keeps the tenant value. <c>true</c>: the update blanked it (only on
    ///     an apply result, only when confirmed). Always <c>false</c> in a preview.
    /// </summary>
    public bool AppliedOnUpdate { get; set; }
}

/// <summary>
///     Explicit confirmation that one attribute of one entity may be blanked (AB#6315). Take the
///     values from the preview's <c>BlankedAttributes</c>.
/// </summary>
public class BlueprintBlankingConfirmationDto
{
    /// <summary>Runtime id of the entity.</summary>
    public string RtId { get; set; } = string.Empty;

    /// <summary>Attribute name (case-insensitive).</summary>
    public string AttributeName { get; set; } = string.Empty;
}

/// <summary>
///     An entity the update would change, with its attribute-level diff.
/// </summary>
public class BlueprintEntityChangeDto
{
    /// <summary>
    ///     Runtime id of the entity.
    /// </summary>
    public string EntityId { get; set; } = string.Empty;

    /// <summary>
    ///     Well-known name of the entity, when the seed assigns one.
    /// </summary>
    public string? EntityWellKnownName { get; set; }

    /// <summary>
    ///     Display name of the entity on the tenant, when it has one.
    /// </summary>
    public string? EntityDisplayName { get; set; }

    /// <summary>
    ///     Construction-kit type of the entity.
    /// </summary>
    public string EntityCkTypeId { get; set; } = string.Empty;

    /// <summary>
    ///     The attributes that differ. Empty when <see cref="Note" /> explains why the entity is
    ///     counted without an attribute list.
    /// </summary>
    public List<BlueprintAttributeChangeDto> Attributes { get; set; } = [];

    /// <summary>
    ///     Set when the engine could not compare the entity attribute by attribute (type not in the
    ///     CK cache, conversion failure) and counts it as changed to stay on the safe side.
    /// </summary>
    public string? Note { get; set; }
}

/// <summary>
///     One attribute the update would change.
/// </summary>
public class BlueprintAttributeChangeDto
{
    /// <summary>
    ///     Attribute name as declared on the CK type.
    /// </summary>
    public string AttributeName { get; set; } = string.Empty;

    /// <summary>
    ///     The tenant's current value, rendered as text: scalars verbatim, records and lists as JSON.
    ///     <c>null</c> when the tenant has no value.
    /// </summary>
    public string? OldValue { get; set; }

    /// <summary>
    ///     The seed's value the update would write, rendered the same way. <c>null</c> when the
    ///     seed clears the attribute.
    /// </summary>
    public string? NewValue { get; set; }
}

/// <summary>
///     Represents a conflict during blueprint update
/// </summary>
public class BlueprintConflictDto
{
    /// <summary>
    ///     Entity ID that has a conflict
    /// </summary>
    public string EntityId { get; set; } = string.Empty;

    /// <summary>
    ///     Description of the conflict
    /// </summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>
    ///     Suggested resolution
    /// </summary>
    public string? SuggestedResolution { get; set; }
}
