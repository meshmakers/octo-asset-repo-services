using System.Text.Json;

using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.CkIndexStates;
using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.CkModelCatalog;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.Services;

/// <summary>Reads which declared indexes of a tenant exist, failed or are missing.</summary>
public interface ICkIndexStateService
{
    /// <summary>
    ///     The declared indexes of a tenant, optionally of one model (name without version) or one type (id without
    ///     versions), restricted to <paramref name="states" /> when given. One engine call for the whole selection.
    /// </summary>
    Task<CkIndexStatesResponseDto> GetIndexStatesAsync(string tenantId, string? modelName, RtCkId<CkTypeId>? ckTypeId,
        IReadOnlyCollection<CkDeclaredIndexState>? states, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Adds the number of failed and missing indexes to the installed <c>Available</c> models of a library status. The
    ///     counts are extra information: when they cannot be read in time they stay null and the status is still answered.
    /// </summary>
    Task AddIndexCountsAsync(string tenantId, CkModelLibraryStatusResponseDto status,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class CkIndexStateService(ISystemContext systemContext, ILogger<CkIndexStateService> logger)
    : ICkIndexStateService
{
    /// <summary>How long a library status waits for the index counts.</summary>
    private static readonly TimeSpan LibraryStatusTimeLimit = TimeSpan.FromSeconds(15);

    /// <inheritdoc />
    public async Task<CkIndexStatesResponseDto> GetIndexStatesAsync(string tenantId, string? modelName,
        RtCkId<CkTypeId>? ckTypeId, IReadOnlyCollection<CkDeclaredIndexState>? states,
        CancellationToken cancellationToken = default)
    {
        var tenantContext = await systemContext.FindTenantContextAsync(tenantId);
        var types = await tenantContext.GetIndexStatesAsync(
            new CkIndexStateFilter { ModelName = modelName, RtCkTypeId = ckTypeId }, cancellationToken);

        return new CkIndexStatesResponseDto
        {
            EvaluatedTypeCount = types.Count,
            FailedCount = Count(types, CkDeclaredIndexState.Failed),
            MissingCount = Count(types, CkDeclaredIndexState.Missing),
            UnknownCount = types.Sum(t => t.Indexes.Count(i => i.State == null && HasUnreadCollection(i))),
            Items = types.SelectMany(t => t.Indexes
                    .Where(i => states is not { Count: > 0 } || (i.State is { } state && states.Contains(state)))
                    .Select(i => ToDto(t, i)))
                .ToList()
        };
    }

    /// <inheritdoc />
    public async Task AddIndexCountsAsync(string tenantId, CkModelLibraryStatusResponseDto status,
        CancellationToken cancellationToken = default)
    {
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeLimit.CancelAfter(LibraryStatusTimeLimit);
        try
        {
            var tenantContext = await systemContext.FindTenantContextAsync(tenantId);
            var types = await tenantContext.GetIndexStatesAsync(null, timeLimit.Token).WaitAsync(timeLimit.Token);
            var byModel = types.ToLookup(t => t.CkModelId.FullName, StringComparer.Ordinal);
            foreach (var item in status.Items.Where(i =>
                         i.InstalledVersion != null && i.ModelState == nameof(ModelState.Available)))
            {
                var ofModel = byModel[$"{item.Name}-{item.InstalledVersion}"].ToList();
                // A 0 says that there is none. With an unread collection nobody can say that; what was found still counts.
                var unknown = ofModel.Any(t => t.Indexes.Any(HasUnreadCollection));
                item.FailedIndexCount = KnownCount(Count(ofModel, CkDeclaredIndexState.Failed), unknown);
                item.MissingIndexCount = KnownCount(Count(ofModel, CkDeclaredIndexState.Missing), unknown);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                                   ex is not TenantException { IsTenantNotFound: true })
        {
            logger.LogWarning(ex, "The library status of tenant '{TenantId}' is answered without index counts", tenantId);
        }
    }

    /// <summary>The spelling of a state in the response and in the <c>state</c> parameter.</summary>
    internal static string? ToWire(CkDeclaredIndexState? state) => state?.ToString().ToLowerInvariant();

    /// <summary>Reads a value of the <c>state</c> parameter; null for an unknown one.</summary>
    internal static CkDeclaredIndexState? FromWire(string? state) =>
        Enum.GetValues<CkDeclaredIndexState>().Cast<CkDeclaredIndexState?>()
            .FirstOrDefault(known => string.Equals(ToWire(known), state, StringComparison.OrdinalIgnoreCase));

    private static int Count(IEnumerable<CkTypeIndexStates> types, CkDeclaredIndexState state) =>
        types.Sum(t => t.Indexes.Count(i => i.State == state));

    /// <summary>
    ///     Whether the indexes of a collection that needs the index could not be read. Its state can still be failed or
    ///     missing because of another collection. An index no collection needs has none.
    /// </summary>
    private static bool HasUnreadCollection(CkDeclaredIndex index) =>
        index.CollectionCount > 0 && (index.State == null || index.AffectedCollections.Any(c => c.State == null));

    private static int? KnownCount(int count, bool unknown) => count == 0 && unknown ? null : count;

    private static CkIndexStateItemDto ToDto(CkTypeIndexStates type, CkDeclaredIndex index) => new()
    {
        CkModelId = type.CkModelId.FullName,
        CkTypeId = type.CkTypeId.ToRtCkId().ToString(),
        Name = index.Name,
        IndexType = JsonNamingPolicy.CamelCase.ConvertName(index.IndexType.ToString()),
        Fields = index.Fields.ToList(),
        IsUnique = index.IsUnique,
        State = ToWire(index.State),
        ErrorText = index.ErrorText,
        RecordedAt = index.RecordedAt,
        CollectionCount = index.CollectionCount,
        AffectedCollections = index.AffectedCollections.Select(c => new CkIndexStateCollectionDto
        {
            CollectionName = c.CollectionName,
            IndexName = c.IndexName,
            State = ToWire(c.State),
            ErrorText = c.ErrorText,
            RecordedAt = c.RecordedAt
        }).ToList()
    };
}
