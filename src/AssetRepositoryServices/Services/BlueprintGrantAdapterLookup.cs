using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.Services;

/// <summary>One adapter of a tenant as a pipeline role grant names it: rtId and well-known name.</summary>
internal sealed record BlueprintGrantAdapter(string RtId, string? WellKnownName);

/// <summary>
///     Reads the adapters of a tenant for <see cref="BlueprintPipelineRoleGrantSeedGuard" />, which reports an adapter
///     reference of a pipeline role grant that matches no adapter (AB#6550). Read only.
/// </summary>
internal interface IBlueprintGrantAdapterLookup
{
    /// <summary>
    ///     Every <c>System.Communication/Adapter</c> of the tenant; empty when the tenant does not exist yet (a tenant
    ///     create) or has no adapter. Throws when the adapters cannot be read.
    /// </summary>
    Task<IReadOnlyList<BlueprintGrantAdapter>> GetAdaptersAsync(string tenantId, CancellationToken cancellationToken);
}

/// <inheritdoc />
internal sealed class BlueprintGrantAdapterLookup(ISystemContext systemContext) : IBlueprintGrantAdapterLookup
{
    private static readonly RtCkId<CkTypeId> AdapterTypeId = new("System.Communication/Adapter");

    /// <inheritdoc />
    public async Task<IReadOnlyList<BlueprintGrantAdapter>> GetAdaptersAsync(string tenantId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var tenantContext = await systemContext.TryFindTenantContextAsync(tenantId);
        if (tenantContext == null)
        {
            return [];
        }

        var repository = tenantContext.GetTenantRepository();
        var session = repository.GetSession();
        var resultSet = await repository.GetRtEntitiesByTypeAsync(session, AdapterTypeId, RtEntityQueryOptions.Create());
        return resultSet.Items.Select(a => new BlueprintGrantAdapter(a.RtId.ToString(), a.RtWellKnownName)).ToList();
    }
}
