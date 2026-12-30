namespace Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.Blueprints;

/// <summary>
///     Whether a blueprint update can be undone, with one reason per cause.
/// </summary>
public class BlueprintReversibilityDto
{
    /// <summary>True when nothing speaks against undoing the update.</summary>
    public bool IsReversible { get; set; }

    /// <summary>The causes why it cannot be undone; empty when it can.</summary>
    public List<BlueprintIrreversibleReasonDto> Reasons { get; set; } = [];
}

/// <summary>
///     One cause why a blueprint update cannot be undone.
/// </summary>
public class BlueprintIrreversibleReasonDto
{
    /// <summary>
    ///     <c>CkMigration</c>, <c>MigrationMode</c>, <c>ArchiveChange</c>, <c>PreviousVersionRejectsCkModel</c>,
    ///     <c>PreviousVersionUnavailable</c>, <c>SnapshotTooLarge</c> or <c>NoSnapshot</c>. Clients must tolerate values
    ///     they do not know.
    /// </summary>
    public string Cause { get; set; } = string.Empty;

    /// <summary>What it concerns (CK model, archive, blueprint); never a value of the tenant.</summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary>English explanation for the operator.</summary>
    public string Message { get; set; } = string.Empty;
}

/// <summary>
///     An attribute whose old value is not restorable: a secret stored as plain text or a file of a deleted entity.
///     Identity only, never the value.
/// </summary>
public class BlueprintNotRestorableAttributeDto
{
    /// <summary>Runtime id of the entity.</summary>
    public string EntityId { get; set; } = string.Empty;

    /// <summary>Construction-kit type of the entity.</summary>
    public string CkTypeId { get; set; } = string.Empty;

    /// <summary>Well-known name of the entity, when it has one.</summary>
    public string? EntityWellKnownName { get; set; }

    /// <summary>Name of the attribute.</summary>
    public string AttributeName { get; set; } = string.Empty;
}

/// <summary>
///     The snapshot of one installed blueprint an install changed.
/// </summary>
public class BlueprintSnapshotReferenceDto
{
    /// <summary>Id of the snapshot; <c>null</c> when none was saved.</summary>
    public string? SnapshotId { get; set; }

    /// <summary>Name of the blueprint (without version).</summary>
    public string BlueprintName { get; set; } = string.Empty;

    /// <summary>Whether the change of this blueprint can be undone.</summary>
    public BlueprintReversibilityDto Reversibility { get; set; } = new();
}

/// <summary>
///     The saved previous values of one blueprint update, without its entities.
/// </summary>
public class BlueprintSnapshotDto
{
    /// <summary>Id of the snapshot.</summary>
    public string SnapshotId { get; set; } = string.Empty;

    /// <summary>Name of the blueprint (without version).</summary>
    public string BlueprintName { get; set; } = string.Empty;

    /// <summary>Version in effect before the update.</summary>
    public string FromVersion { get; set; } = string.Empty;

    /// <summary>Version the update installed.</summary>
    public string ToVersion { get; set; } = string.Empty;

    /// <summary>Update mode, or <c>Install</c> for an install over an installed version.</summary>
    public string Mode { get; set; } = string.Empty;

    /// <summary>When the snapshot was taken (UTC).</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary><c>Completed</c>, or <c>Pending</c> while the update runs and after it failed.</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>Number of entities the update adds, changes or deletes.</summary>
    public int EntityCount { get; set; }

    /// <summary>Versions of the CK models the update declares, before it.</summary>
    public Dictionary<string, string> CkModelsBefore { get; set; } = [];

    /// <summary>Versions of the same CK models after the update.</summary>
    public Dictionary<string, string> CkModelsAfter { get; set; } = [];

    /// <summary>Whether the update can be undone.</summary>
    public BlueprintReversibilityDto Reversibility { get; set; } = new();
}

/// <summary>
///     One snapshot with a page of its entities, as the caller may see them.
/// </summary>
public class BlueprintSnapshotDetailsDto : BlueprintSnapshotDto
{
    /// <summary>
    ///     True when the snapshot holds entities or associations the caller may not see: it is <b>not shown completely</b>.
    ///     Covers the whole snapshot, not only this page.
    /// </summary>
    public bool IsIncomplete { get; set; }

    /// <summary>Number of entities of the whole snapshot whose content the caller may not see.</summary>
    public int HiddenEntityCount { get; set; }

    /// <summary>Number of entities skipped before this page.</summary>
    public int Skip { get; set; }

    /// <summary>Largest number of entities in this page.</summary>
    public int Take { get; set; }

    /// <summary>The entities of this page; <c>EntityCount</c> is the number of all.</summary>
    public List<BlueprintSnapshotEntityDto> Entities { get; set; } = [];
}

/// <summary>
///     One entity of a snapshot.
/// </summary>
public class BlueprintSnapshotEntityDto
{
    /// <summary>Construction-kit type of the entity.</summary>
    public string CkTypeId { get; set; } = string.Empty;

    /// <summary>Runtime id of the entity.</summary>
    public string RtId { get; set; } = string.Empty;

    /// <summary>What the update did with it: <c>Changed</c>, <c>Added</c> or <c>Deleted</c>.</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>
    ///     True when the caller may not read the type of the entity, or the installed CK models do not know it: only type,
    ///     id and action are shown.
    /// </summary>
    public bool IsHidden { get; set; }

    /// <summary>Well-known name before the update.</summary>
    public string? WellKnownName { get; set; }

    /// <summary>State before the update when the entity was not active.</summary>
    public string? StateBefore { get; set; }

    /// <summary>Creation time of a deleted entity.</summary>
    public DateTime? CreatedAt { get; set; }

    /// <summary>The attributes the update changed (a deleted entity: all it held).</summary>
    public List<BlueprintSnapshotAttributeDto> Attributes { get; set; } = [];

    /// <summary>The associations the update added, replaced or removed.</summary>
    public List<BlueprintSnapshotAssociationDto> Associations { get; set; } = [];

    /// <summary>Number of associations not shown because the caller may not read the type at an end.</summary>
    public int HiddenAssociationCount { get; set; }
}

/// <summary>
///     One attribute of a snapshot entity.
/// </summary>
public class BlueprintSnapshotAttributeDto
{
    /// <summary>Attribute name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Whether the entity held the attribute before the update.</summary>
    public bool HadValue { get; set; }

    /// <summary>Whether the update wrote the attribute.</summary>
    public bool IsWritten { get; set; }

    /// <summary>
    ///     True when the values are not shown: a Secret, an attribute no generic read returns, or one the installed CK
    ///     models do not know. <see cref="HadValue" /> still tells that a value was set.
    /// </summary>
    public bool IsWithheld { get; set; }

    /// <summary>True when the old value was not saved and cannot be restored.</summary>
    public bool IsOmitted { get; set; }

    /// <summary>The value before the update: scalars verbatim, records and lists as JSON.</summary>
    public string? Before { get; set; }

    /// <summary>The value the update wrote, rendered the same way.</summary>
    public string? Written { get; set; }
}

/// <summary>
///     One association of a snapshot entity.
/// </summary>
public class BlueprintSnapshotAssociationDto
{
    /// <summary>Association role.</summary>
    public string RoleId { get; set; } = string.Empty;

    /// <summary>Construction-kit type of the origin.</summary>
    public string OriginCkTypeId { get; set; } = string.Empty;

    /// <summary>Runtime id of the origin.</summary>
    public string OriginRtId { get; set; } = string.Empty;

    /// <summary>Construction-kit type of the target.</summary>
    public string TargetCkTypeId { get; set; } = string.Empty;

    /// <summary>Runtime id of the target.</summary>
    public string TargetRtId { get; set; } = string.Empty;

    /// <summary>Whether it existed before the update.</summary>
    public bool ExistedBefore { get; set; }

    /// <summary>Whether it exists after the update.</summary>
    public bool ExistsAfter { get; set; }
}
