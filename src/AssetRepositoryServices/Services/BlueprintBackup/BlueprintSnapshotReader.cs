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
    /// <summary>
    ///     The snapshots of the tenant without their entities, newest first, with the verdict as <paramref name="caller" />
    ///     may see it.
    /// </summary>
    Task<IReadOnlyList<BlueprintSnapshotDto>> ListAsync(string tenantId, string? blueprintName, RtSecurityContext caller,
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

    // The base type of the archives the engine names in a verdict.
    private const string ArchiveModel = "System.StreamData";
    private const string ArchiveType = "Archive";

    /// <inheritdoc />
    public async Task<IReadOnlyList<BlueprintSnapshotDto>> ListAsync(string tenantId, string? blueprintName,
        RtSecurityContext caller, CancellationToken cancellationToken)
    {
        var snapshots = await store.ListAsync(tenantId, blueprintName, cancellationToken).ConfigureAwait(false);
        if (snapshots.Count == 0)
        {
            return [];
        }

        var filter = await CreateFilterAsync(tenantId, caller, cancellationToken).ConfigureAwait(false);
        var mayNameArchives = MayNameArchives(tenantId, filter);
        return snapshots.Select(s => Describe(s, new BlueprintSnapshotDto(), mayNameArchives)).ToList();
    }

    /// <inheritdoc />
    public async Task<BlueprintSnapshotDetailsDto?> GetAsync(string tenantId, string snapshotId, RtSecurityContext caller,
        int skip, int take, CancellationToken cancellationToken)
    {
        var snapshot = await store.GetAsync(tenantId, snapshotId, cancellationToken).ConfigureAwait(false);
        if (snapshot == null)
        {
            return null;
        }

        var filter = await CreateFilterAsync(tenantId, caller, cancellationToken).ConfigureAwait(false);
        var types = new Dictionary<string, CkTypeGraph?>(StringComparer.Ordinal);

        // Null: the caller may not read every entity of the type, or the installed models do not know it.
        CkTypeGraph? ReadableType(string ckTypeId)
        {
            if (!types.TryGetValue(ckTypeId, out var type))
            {
                type = TryParse<CkTypeId>(ckTypeId, out var id) &&
                       ckCache.TryGetRtCkType(tenantId, id, out var graph) && IsReadable(filter, id)
                    ? graph
                    : null;
                types[ckTypeId] = type;
            }

            return type;
        }

        var details = Describe(snapshot, new BlueprintSnapshotDetailsDto { Skip = skip, Take = take },
            MayNameArchives(tenantId, filter));
        details.Entities = snapshot.Entities.Skip(skip).Take(take)
            .Select(e => ToDto(tenantId, e, ReadableType)).ToList();
        // Over the whole snapshot, not only this page: an incomplete one must never look complete.
        details.HiddenEntityCount = snapshot.Entities.Count(e => ReadableType(e.CkTypeId) == null);
        details.IsIncomplete = details.HiddenEntityCount > 0 ||
                               snapshot.Entities.Any(e => e.Associations.Any(a => !IsVisible(a, ReadableType)));
        return details;
    }

    private async Task<RtDataSecurityQueryFilter?> CreateFilterAsync(string tenantId, RtSecurityContext caller,
        CancellationToken cancellationToken)
    {
        var repository = await repositoryProvider.GetRepositoryAsync(tenantId, cancellationToken).ConfigureAwait(false)
                         ?? throw new InvalidOperationException("The tenant has no runtime repository.");
        return await readFilters.CreateAsync(repository, caller).ConfigureAwait(false);
    }

    private static bool IsReadable(RtDataSecurityQueryFilter? filter, RtCkId<CkTypeId> type) =>
        filter is not { HasEnforcement: true } || filter.IsFullyReadable(type.SemanticVersionedFullName);

    /// <summary>
    ///     Whether the verdict may name an archive. The snapshot does not say of which type the named archive is, so the
    ///     caller must be able to read every archive type; without a known one the name stays out.
    /// </summary>
    private bool MayNameArchives(string tenantId, RtDataSecurityQueryFilter? filter)
    {
        if (filter is not { HasEnforcement: true })
        {
            return true;
        }

        var archives = ckCache.GetCkTypes(tenantId).Where(t => t.GetBaseTypes(true).Any(b =>
            string.Equals(b.ModelId.Name, ArchiveModel, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(b.ElementId.Name, ArchiveType, StringComparison.Ordinal))).ToList();
        return archives.Count > 0 && archives.All(t => IsReadable(filter, t.CkTypeId.ToRtCkId()));
    }

    private static T Describe<T>(BlueprintSnapshot snapshot, T dto, bool mayNameArchives) where T : BlueprintSnapshotDto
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
        if (!mayNameArchives)
        {
            foreach (var reason in dto.Reversibility.Reasons.Where(r => r.Cause == nameof(BlueprintIrreversibleCause.ArchiveChange)))
            {
                reason.Subject = string.Empty;
                reason.Message = "The update changes an archive with a table in a way that cannot be changed back. " +
                                 "You may not read every archive type, so the archive is not named.";
            }
        }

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
