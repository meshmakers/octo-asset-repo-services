using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.Blueprints;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.Services.BlueprintBackup;

/// <summary>Reads the saved values of blueprint updates for a caller.</summary>
public interface IBlueprintSnapshotReader
{
    /// <summary>The snapshots of the tenant without their entities, newest first.</summary>
    Task<IReadOnlyList<BlueprintSnapshotDto>> ListAsync(string tenantId, string? blueprintName,
        CancellationToken cancellationToken);

    /// <summary>
    ///     One snapshot with a page of its entities as <paramref name="caller" /> may see them, or null when the tenant has
    ///     no snapshot with this id.
    /// </summary>
    Task<BlueprintSnapshotDetailsDto?> GetAsync(string tenantId, string snapshotId, RtSecurityContext caller, int skip,
        int take, CancellationToken cancellationToken);
}

/// <inheritdoc />
/// <remarks>
///     A snapshot opens no way to a value the caller could not read before. Every value is judged when it is read, by the
///     CK model installed now and by the read filter the queries of the caller use; what cannot be judged is withheld.
/// </remarks>
public sealed class BlueprintSnapshotReader(
    IBlueprintSnapshotStore store,
    IRuntimeRepositoryProvider repositoryProvider,
    IDataSecurityFilterFactory readFilters,
    ICkCacheService ckCache) : IBlueprintSnapshotReader
{
    // Members of a record and of an encrypted secret in the stored format.
    private const string RecordIdMember = "ckRecordId";
    private const string RecordAttributesMember = "attributes";
    private const string SecretEnvelopeMember = "secretEnvelope";

    /// <inheritdoc />
    public async Task<IReadOnlyList<BlueprintSnapshotDto>> ListAsync(string tenantId, string? blueprintName,
        CancellationToken cancellationToken) =>
        (await store.ListAsync(tenantId, blueprintName, cancellationToken).ConfigureAwait(false))
        .Select(s => Describe(s, new BlueprintSnapshotDto())).ToList();

    /// <inheritdoc />
    public async Task<BlueprintSnapshotDetailsDto?> GetAsync(string tenantId, string snapshotId, RtSecurityContext caller,
        int skip, int take, CancellationToken cancellationToken)
    {
        var snapshot = await store.GetAsync(tenantId, snapshotId, cancellationToken).ConfigureAwait(false);
        if (snapshot == null)
        {
            return null;
        }

        var repository = await repositoryProvider.GetRepositoryAsync(tenantId, cancellationToken).ConfigureAwait(false)
                         ?? throw new InvalidOperationException("The tenant has no runtime repository.");
        var filter = await readFilters.CreateAsync(repository, caller).ConfigureAwait(false);
        var types = new Dictionary<string, CkTypeGraph?>(StringComparer.Ordinal);

        // Null: the caller may not read every entity of the type, or the installed models do not know it.
        CkTypeGraph? ReadableType(string ckTypeId)
        {
            if (!types.TryGetValue(ckTypeId, out var type))
            {
                type = TryParse<CkTypeId>(ckTypeId, out var id) &&
                       ckCache.TryGetRtCkType(tenantId, id, out var graph) &&
                       (filter is not { HasEnforcement: true } || filter.IsFullyReadable(id.SemanticVersionedFullName))
                    ? graph
                    : null;
                types[ckTypeId] = type;
            }

            return type;
        }

        var details = Describe(snapshot, new BlueprintSnapshotDetailsDto { Skip = skip, Take = take });
        details.Entities = snapshot.Entities.Skip(skip).Take(take)
            .Select(e => ToDto(tenantId, e, ReadableType)).ToList();
        // Over the whole snapshot, not only this page: an incomplete one must never look complete.
        details.HiddenEntityCount = snapshot.Entities.Count(e => ReadableType(e.CkTypeId) == null);
        details.IsIncomplete = details.HiddenEntityCount > 0 ||
                               snapshot.Entities.Any(e => e.Associations.Any(a => !IsVisible(a, ReadableType)));
        return details;
    }

    private static T Describe<T>(BlueprintSnapshot snapshot, T dto) where T : BlueprintSnapshotDto
    {
        dto.SnapshotId = snapshot.Id;
        dto.BlueprintName = snapshot.BlueprintName;
        dto.FromVersion = snapshot.FromVersion;
        dto.ToVersion = snapshot.ToVersion;
        dto.Mode = snapshot.Mode;
        dto.CreatedAt = snapshot.CreatedAt;
        dto.State = snapshot.State.ToString();
        dto.EntityCount = snapshot.EntityCount;
        dto.CkModelsBefore = new Dictionary<string, string>(snapshot.CkModelsBefore);
        dto.CkModelsAfter = new Dictionary<string, string>(snapshot.CkModelsAfter);
        dto.Reversibility = BlueprintUpdatePreviewMapper.ToDto(snapshot.Reversibility)!;
        return dto;
    }

    private BlueprintSnapshotEntityDto ToDto(string tenantId, BlueprintSnapshotEntity entity,
        Func<string, CkTypeGraph?> readableType)
    {
        var dto = new BlueprintSnapshotEntityDto
        {
            CkTypeId = entity.CkTypeId, RtId = entity.RtId, Action = entity.Action.ToString()
        };
        if (readableType(entity.CkTypeId) is not { } type)
        {
            dto.IsHidden = true;
            return dto;
        }

        dto.WellKnownName = entity.WellKnownName;
        dto.StateBefore = entity.StateBefore?.ToString();
        dto.CreatedAt = entity.CreatedAt;
        dto.Attributes = entity.Attributes.Select(a => ToDto(tenantId, a, type)).ToList();
        dto.Associations = entity.Associations.Where(a => IsVisible(a, readableType))
            .Select(a => new BlueprintSnapshotAssociationDto
            {
                RoleId = a.RoleId,
                OriginCkTypeId = a.OriginCkTypeId,
                OriginRtId = a.OriginRtId,
                TargetCkTypeId = a.TargetCkTypeId,
                TargetRtId = a.TargetRtId,
                ExistedBefore = a.ExistedBefore,
                ExistsAfter = a.ExistsAfter
            }).ToList();
        dto.HiddenAssociationCount = entity.Associations.Count - dto.Associations.Count;
        return dto;
    }

    private static bool IsVisible(BlueprintSnapshotAssociation association, Func<string, CkTypeGraph?> readableType) =>
        readableType(association.OriginCkTypeId) != null && readableType(association.TargetCkTypeId) != null;

    private BlueprintSnapshotAttributeDto ToDto(string tenantId, BlueprintSnapshotAttribute saved, CkTypeGraph type)
    {
        var attribute = type.AllAttributes.Values.FirstOrDefault(a => a.AttributeName == saved.Name);
        var withheld = saved.IsProtected || !MayShow(tenantId, saved.Before, attribute) ||
                       !MayShow(tenantId, saved.Written, attribute);
        return new BlueprintSnapshotAttributeDto
        {
            Name = saved.Name,
            HadValue = saved.HadValue,
            IsWritten = saved.IsWritten,
            IsWithheld = withheld,
            IsOmitted = saved.IsOmitted,
            Before = withheld ? null : BlueprintUpdatePreviewMapper.FormatValue(saved.Before),
            Written = withheld ? null : BlueprintUpdatePreviewMapper.FormatValue(saved.Written)
        };
    }

    /// <summary>
    ///     Whether a saved value may be shown under the CK model installed now. An attribute can have become a Secret or
    ///     Hidden since the snapshot was taken, also as a member of a record.
    /// </summary>
    private bool MayShow(string tenantId, JsonElement? value, CkTypeAttributeGraph? attribute)
    {
        if (attribute is not { IsReadableOutsideMethod: true } || attribute.ValueType == AttributeValueTypesDto.Secret)
        {
            return false;
        }

        return value is not { } json || MayShow(tenantId, json,
            attribute.ValueType is AttributeValueTypesDto.Record or AttributeValueTypesDto.RecordArray);
    }

    private bool MayShow(string tenantId, JsonElement value, bool isRecord)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Array:
                return value.EnumerateArray().All(item => MayShow(tenantId, item, isRecord));
            case JsonValueKind.Object when value.TryGetProperty(SecretEnvelopeMember, out _):
                return false;
            case JsonValueKind.Object when isRecord:
                return TryGetRecord(tenantId, value, out var record, out var members) &&
                       members.EnumerateObject().All(m => MayShow(tenantId, m.Value,
                           record.AllAttributes.Values.FirstOrDefault(a => a.CkAttributeId.ToRtCkId().ToString() == m.Name)));
            case JsonValueKind.Object:
                // An attribute that was a record when it was saved and is none now cannot be judged.
                return !value.TryGetProperty(RecordIdMember, out _);
            default:
                return !isRecord || value.ValueKind == JsonValueKind.Null;
        }
    }

    private bool TryGetRecord(string tenantId, JsonElement value, [NotNullWhen(true)] out CkRecordGraph? record,
        out JsonElement members)
    {
        record = null;
        return value.TryGetProperty(RecordAttributesMember, out members) && members.ValueKind == JsonValueKind.Object &&
               value.TryGetProperty(RecordIdMember, out var id) && id.ValueKind == JsonValueKind.String &&
               TryParse<CkRecordId>(id.GetString(), out var recordId) &&
               ckCache.TryGetRtCkRecord(tenantId, recordId, out record);
    }

    private static bool TryParse<T>(string? text, [NotNullWhen(true)] out RtCkId<T>? id)
        where T : IComparable<T>, ICkElementId
    {
        id = null;
        try
        {
            id = string.IsNullOrWhiteSpace(text) ? null : new RtCkId<T>(text);
        }
        catch (Exception)
        {
            // Not an id: what it belongs to is withheld.
        }

        return id != null;
    }
}
