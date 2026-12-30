using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Meshmakers.Octo.Runtime.Contracts.Exchange;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.Blueprints;

/// <summary>
///     Projects the engine's <see cref="BlueprintUpdatePreview" /> onto the wire DTO. Shared by the
///     REST controller and the GraphQL resolver so both surfaces carry the same picture (AB#5297,
///     AB#5308).
/// </summary>
/// <remarks>
///     Attribute values arrive in the engine's transport shape - scalars, <see cref="RtRecordTcDto" />,
///     lists of either. They are rendered to text here by hand, never through
///     <see cref="JsonSerializer" /> with default options: the transport DTOs carry converter
///     attributes that only resolve inside the engine's own serializer set, and serializing them
///     with anything else is exactly the 3.4.124 regression (AB#5297). Rendering by hand also keeps
///     the output stable for an operator: scalars verbatim, structures as compact JSON.
/// </remarks>
internal static class BlueprintUpdatePreviewMapper
{
    public static BlueprintUpdatePreviewDto ToDto(BlueprintUpdatePreview preview, string targetVersion)
    {
        return new BlueprintUpdatePreviewDto
        {
            TargetVersion = targetVersion,
            EntitiesToAdd = preview.EntitiesToAdd,
            EntitiesToUpdate = preview.EntitiesToUpdate,
            EntitiesUnchanged = preview.EntitiesUnchanged,
            EntitiesToDelete = preview.EntitiesToDelete,
            Conflicts = preview.Conflicts.Select(c => new BlueprintConflictDto
            {
                EntityId = c.EntityId,
                Description = c.Description,
                SuggestedResolution = c.SuggestedResolution.ToString()
            }).ToList(),
            Warnings = preview.Warnings.ToList(),
            Changes = preview.Changes.Select(ToDto).ToList(),
            BlankedAttributes = ToDtos(preview.BlankedAttributes),
            TenantOwnedSkipped = ToDtos(preview.TenantOwnedSkipped),
            TenantOwnedStaysDeleted = ToDtos(preview.TenantOwnedStaysDeleted),
            TenantOwnedRefreshed = ToDtos(preview.TenantOwnedRefreshed),
            TenantOwnedUpdateAvailable = ToDtos(preview.TenantOwnedUpdateAvailable),
            IsBlocked = preview.IsCkUpgradeBlocked,
            CkUpdateSet = preview.CkUpdateSet.ToList(),
            Blockers = ToDtos(preview.CkUpgradeBlockers),
            Reversibility = ToDto(preview.Reversibility),
            SnapshotError = preview.SnapshotError,
            NotRestorable = ToDtos(preview.NotRestorable)
        };
    }

    /// <summary>
    ///     AB#6315: projects the engine's apply result, including the blanking report.
    /// </summary>
    public static BlueprintUpdateResultDto ToDto(BlueprintUpdateResult result)
    {
        return new BlueprintUpdateResultDto
        {
            Success = result.Success,
            EntitiesAdded = result.EntitiesAdded,
            EntitiesUpdated = result.EntitiesUpdated,
            EntitiesUnchanged = result.EntitiesUnchanged,
            EntitiesDeleted = result.EntitiesDeleted,
            EntitiesSkipped = result.EntitiesSkipped,
            Warnings = result.Warnings.ToList(),
            BlankedAttributes = ToDtos(result.BlankedAttributes),
            ArchiveColumnsAdded = ToDtos(result.ArchiveColumnsAdded),
            ArchiveActivations = ToDtos(result.ArchiveActivations),
            TenantOwnedSkipped = ToDtos(result.TenantOwnedSkipped),
            TenantOwnedStaysDeleted = ToDtos(result.TenantOwnedStaysDeleted),
            TenantOwnedRefreshed = ToDtos(result.TenantOwnedRefreshed),
            TenantOwnedUpdateAvailable = ToDtos(result.TenantOwnedUpdateAvailable),
            IsBlocked = result.IsCkUpgradeBlocked,
            CkUpdateSet = result.CkUpdateSet.ToList(),
            Blockers = ToDtos(result.CkUpgradeBlockers),
            SnapshotId = result.SnapshotId,
            Reversibility = ToDto(result.Reversibility),
            NotRestorable = ToDtos(result.NotRestorable)
        };
    }

    /// <summary>
    ///     The verdict whether an operation can be undone; null when the engine did not judge it.
    /// </summary>
    public static BlueprintReversibilityDto? ToDto(BlueprintReversibility? reversibility)
    {
        return reversibility == null
            ? null
            : new BlueprintReversibilityDto
            {
                IsReversible = reversibility.IsReversible,
                Reasons = reversibility.Reasons.Select(r => new BlueprintIrreversibleReasonDto
                {
                    Cause = r.Cause.ToString(),
                    Subject = r.Subject,
                    Message = r.Message
                }).ToList()
            };
    }

    /// <summary>
    ///     Attributes whose old value is not restorable, identity only.
    /// </summary>
    public static List<BlueprintNotRestorableAttributeDto> ToDtos(IEnumerable<BlueprintNotRestorableAttribute> attributes)
    {
        return attributes.Select(a => new BlueprintNotRestorableAttributeDto
        {
            EntityId = a.EntityId,
            CkTypeId = a.CkTypeId,
            EntityWellKnownName = a.EntityWellKnownName,
            AttributeName = a.AttributeName
        }).ToList();
    }

    /// <summary>
    ///     The snapshots of the installed blueprints an install changed.
    /// </summary>
    public static List<BlueprintSnapshotReferenceDto> ToDtos(IEnumerable<BlueprintSnapshotReference> snapshots)
    {
        return snapshots.Select(s => new BlueprintSnapshotReferenceDto
        {
            SnapshotId = s.SnapshotId,
            BlueprintName = s.BlueprintName,
            Reversibility = ToDto(s.Reversibility)!
        }).ToList();
    }

    /// <summary>
    ///     AB#7997: the columns a blueprint update added to activated archives.
    /// </summary>
    public static List<BlueprintArchiveColumnAdditionDto> ToDtos(IEnumerable<RtImportArchiveColumnAddition> additions)
    {
        return additions.Select(a => new BlueprintArchiveColumnAdditionDto
        {
            ArchiveRtId = a.ArchiveRtId.ToString(),
            ArchiveWellKnownName = a.ArchiveWellKnownName,
            Column = a.Column,
            IsComputed = a.IsComputed,
            BackfillJobRtId = a.BackfillJobRtId?.ToString(),
            Error = a.Error
        }).ToList();
    }

    /// <summary>
    ///     AB#7991: the archives of a blueprint seed and what the install or update did with each.
    /// </summary>
    public static List<BlueprintArchiveActivationDto> ToDtos(IEnumerable<BlueprintArchiveActivation> activations)
    {
        return activations.Select(a => new BlueprintArchiveActivationDto
        {
            ArchiveRtId = a.ArchiveRtId,
            WellKnownName = a.WellKnownName,
            CkTypeId = a.CkTypeId,
            BlueprintId = a.BlueprintId,
            IsRollup = a.IsRollup,
            Outcome = a.Outcome.ToString(),
            Reason = a.Reason,
            Backfill = a.Backfill.ToString(),
            BackfillJobRtId = a.BackfillJobRtId,
            BackfillReason = a.BackfillReason
        }).ToList();
    }

    /// <summary>
    ///     AB#6871: the blockers of the tenant upgrade guard as the DTO the library status and the import refusal use
    ///     (one shape for every surface).
    /// </summary>
    public static List<CkModelCatalog.CkUpgradeBlockerDto> ToDtos(IEnumerable<BlueprintCkUpgradeBlocker> blockers)
    {
        return blockers.Select(b => new CkModelCatalog.CkUpgradeBlockerDto
        {
            Dependent = b.Dependent,
            Update = b.Update,
            Kind = b.Kind,
            Subject = b.Subject,
            Code = b.Code,
            Message = b.Message,
            DependentIsInUpdateSet = b.DependentIsInUpdateSet,
            SuggestedDependentUpdate = b.SuggestedDependentUpdate,
            ResolveHint = b.ResolveHint
        }).ToList();
    }

    /// <summary>
    ///     AB#6315: the blanking report as DTOs. Descriptions only - the engine never hands values over.
    /// </summary>
    public static List<BlueprintBlankedAttributeDto> ToDtos(IEnumerable<BlueprintBlankedAttribute> blanked)
    {
        return blanked.Select(b => new BlueprintBlankedAttributeDto
        {
            RtId = b.RtId,
            CkTypeId = b.CkTypeId,
            AttributeName = b.AttributeName,
            Reason = b.Reason,
            CurrentSummary = b.CurrentSummary,
            IncomingSummary = b.IncomingSummary,
            AppliedOnUpdate = b.AppliedOnUpdate
        }).ToList();
    }

    /// <summary>
    ///     AB#6454: tenant-owned seed entities an update did not write, identity only.
    /// </summary>
    public static List<BlueprintTenantOwnedEntityDto> ToDtos(IEnumerable<BlueprintTenantOwnedEntity> entities)
    {
        return entities.Select(e => new BlueprintTenantOwnedEntityDto
        {
            Key = e.Key,
            CkTypeId = e.CkTypeId,
            EntityId = e.EntityId,
            WellKnownName = e.WellKnownName
        }).ToList();
    }

    /// <summary>
    ///     AB#6315: wire confirmation to engine option. Pairs with an empty id or attribute are
    ///     dropped, never widened to "allow all".
    /// </summary>
    public static List<BlueprintBlankingConfirmation>? ToConfirmations(
        IEnumerable<BlueprintBlankingConfirmationDto>? confirmations)
    {
        return confirmations?
            .Where(c => !string.IsNullOrWhiteSpace(c.RtId) && !string.IsNullOrWhiteSpace(c.AttributeName))
            .Select(c => new BlueprintBlankingConfirmation { RtId = c.RtId, AttributeName = c.AttributeName })
            .ToList();
    }

    private static BlueprintEntityChangeDto ToDto(BlueprintEntityChange change)
    {
        return new BlueprintEntityChangeDto
        {
            EntityId = change.EntityId,
            EntityWellKnownName = change.EntityWellKnownName,
            EntityDisplayName = change.EntityDisplayName,
            EntityCkTypeId = change.EntityCkTypeId,
            Note = change.Note,
            Attributes = change.Attributes.Select(a => new BlueprintAttributeChangeDto
            {
                AttributeName = a.AttributeName,
                OldValue = FormatValue(a.OldValue),
                NewValue = FormatValue(a.NewValue)
            }).ToList()
        };
    }

    /// <summary>
    ///     Renders a transport-shaped attribute value for display. Scalars come back verbatim
    ///     (invariant culture, ISO-8601 for dates, base64 for binaries), records and lists as
    ///     compact JSON, anything unknown as its <c>ToString()</c>. A <see cref="JsonElement" />
    ///     follows the same split: a string token is a scalar and comes back unquoted like any other
    ///     string, every other token kind is emitted as its raw JSON. Never throws: a value that
    ///     cannot be rendered is not a reason to lose the whole preview.
    /// </summary>
    internal static string? FormatValue(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case string s:
                return s;
            case bool b:
                return b ? "true" : "false";
            case DateTime dt:
                return dt.ToString("o", CultureInfo.InvariantCulture);
            case DateTimeOffset dto:
                return dto.ToString("o", CultureInfo.InvariantCulture);
            case byte[] bytes:
                return Convert.ToBase64String(bytes);
            case JsonElement je:
                return je.ValueKind == JsonValueKind.String ? je.GetString() : je.GetRawText();
            case IFormattable f:
                return f.ToString(null, CultureInfo.InvariantCulture);
            case RtRecordTcDto:
            case IEnumerable:
                try
                {
                    using var stream = new MemoryStream();
                    using (var writer = new Utf8JsonWriter(stream))
                    {
                        WriteStructure(writer, value);
                    }

                    return Encoding.UTF8.GetString(stream.ToArray());
                }
                catch (Exception)
                {
                    return value.ToString();
                }
            default:
                return value.ToString();
        }
    }

    private static void WriteStructure(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string s:
                writer.WriteStringValue(s);
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case byte or sbyte or short or ushort or int or uint or long or ulong:
                // Every integral CLR width the engine may hand over stays a JSON number; decimal
                // holds all of them exactly (ulong.MaxValue < decimal.MaxValue).
                writer.WriteNumberValue(Convert.ToDecimal(value, CultureInfo.InvariantCulture));
                break;
            case double d:
                writer.WriteNumberValue(d);
                break;
            case float f:
                writer.WriteNumberValue(f);
                break;
            case decimal m:
                writer.WriteNumberValue(m);
                break;
            case JsonElement je:
                je.WriteTo(writer);
                break;
            case byte[] bytes:
                // Binary CK attributes travel as byte[]; without this case IEnumerable would spell
                // them out byte by byte. Base64 is how JSON carries binaries anyway.
                writer.WriteBase64StringValue(bytes);
                break;
            case RtRecordTcDto record:
                writer.WriteStartObject();
                writer.WriteString("ckRecordId", record.CkRecordId?.ToString());
                foreach (var attribute in record.Attributes)
                {
                    writer.WritePropertyName(attribute.Id?.ToString() ?? string.Empty);
                    WriteStructure(writer, attribute.Value);
                }

                writer.WriteEndObject();
                break;
            case IEnumerable items:
                writer.WriteStartArray();
                foreach (var item in items)
                {
                    WriteStructure(writer, item);
                }

                writer.WriteEndArray();
                break;
            default:
                writer.WriteStringValue(FormatValue(value));
                break;
        }
    }
}
