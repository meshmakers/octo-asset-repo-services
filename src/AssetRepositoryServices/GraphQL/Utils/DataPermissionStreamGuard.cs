using GraphQL;

using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Repositories;

using Microsoft.Extensions.DependencyInjection;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;

/// <summary>
///     Stream-data type gate (AB#4973, decision F4): a stream-data read on a protected CK type is
///     rejected before any CrateDB SQL is built when the caller has no full Read grant. Stream rows
///     carry no creator, so an owned-only grant cannot be honored per row and denies stream reads
///     (conservative). Tenants without policies pass through untouched.
/// </summary>
internal static class DataPermissionStreamGuard
{
    /// <remarks>
    ///     AB#8559: before the data-policy check, the caller must hold a stream-data role (<c>StreamDataReader</c>,
    ///     <c>StreamDataWriter</c> or <c>StreamDataAdmin</c>), staged by <see cref="StreamDataReadRoleGate" />. Every
    ///     stream-data read resolver calls this method, so the role requirement covers all of them.
    /// </remarks>
    internal static Task EnsureStreamReadAllowedAsync(IResolveFieldContext ctx, GraphQlUserContext gql,
        RtCkId<CkTypeId> ckTypeId)
    {
        var gate = ctx.RequestServices?.GetService<StreamDataReadRoleGate>() ?? StreamDataReadRoleGate.Default;
        gate.EnsureAllowed(gql.User, Helpers.GetSecurityContext(gql), gql.TenantId,
            ctx.FieldDefinition?.Name ?? "unknown");

        return EnsureFullReadAllowedAsync(ctx, gql, ckTypeId, "stream data");
    }

    /// <summary>
    ///     Subscription gate (AB#4987, decision K3 v1): a WatchRtEntities subscription on a protected
    ///     CK type is rejected at subscribe time unless the caller has a full-scope Read grant. Change
    ///     events bypass the read filter, and an owned-only grant cannot be honored per event yet
    ///     (per-event RtCreatedBy filtering is the planned fast-follow), so OwnedOnly rejects too.
    ///     AuditOnly-only protection does not reject (log-first).
    /// </summary>
    internal static Task EnsureSubscriptionAllowedAsync(IResolveFieldContext ctx, GraphQlUserContext gql,
        RtCkId<CkTypeId> ckTypeId)
    {
        return EnsureFullReadAllowedAsync(ctx, gql, ckTypeId, "entity subscriptions");
    }

    private static async Task EnsureFullReadAllowedAsync(IResolveFieldContext ctx, GraphQlUserContext gql,
        RtCkId<CkTypeId> ckTypeId, string surface)
    {
        var securityContext = Helpers.GetSecurityContext(gql);
        if (securityContext.IsSystem)
        {
            return;
        }

        var resolver = ctx.RequestServices?.GetService<IDataPermissionResolver>();
        var ckCacheService = ctx.RequestServices?.GetService<ICkCacheService>();
        if (resolver == null || ckCacheService == null)
        {
            return;
        }

        var tenantRepository = gql.TenantContext.GetTenantRepository();
        await EnsureDefaultReaderRuleAllowsAsync(ctx, gql, tenantRepository, ckCacheService, securityContext,
            ckTypeId, surface).ConfigureAwait(false);

        var policyTable = await resolver.GetPolicyTableAsync(tenantRepository).ConfigureAwait(false);
        if (!policyTable.HasRules)
        {
            return;
        }

        var selfAndBase =
            RtDataPermissionCkTypeHelper.GetSelfAndBaseFullNames(ckCacheService, gql.TenantId, ckTypeId);
        var level = RtDataAccessEvaluator.Classify(policyTable, selfAndBase, RtDataAction.Read, securityContext,
            includeAuditOnlyPolicies: false);
        if (level is RtDataAccessLevel.Denied or RtDataAccessLevel.OwnedOnly)
        {
            throw new ExecutionError(
                $"Access denied: missing data permission 'Read' on '{ckTypeId.SemanticVersionedFullName}' for {surface}.")
            {
                Code = Statics.GraphQlForbidden
            };
        }
    }

    /// <summary>
    ///     AB#10501: the caller's read filter (data policies and the default reader rule) must let it read the type and
    ///     every type derived from it in full. Stream rows and change events cannot be filtered per row, so a type the
    ///     default reader rule denies in Enforce (a caller without a role of the type's reader set) rejects the request;
    ///     in AuditOnly the filter enforces nothing and the request passes. The check reads the filter the queries use,
    ///     so the guard and the query paths cannot drift apart.
    /// </summary>
    private static async Task EnsureDefaultReaderRuleAllowsAsync(IResolveFieldContext ctx, GraphQlUserContext gql,
        IRuntimeRepository tenantRepository, ICkCacheService ckCacheService, RtSecurityContext securityContext,
        RtCkId<CkTypeId> ckTypeId, string surface)
    {
        var filterFactory = ctx.RequestServices?.GetService<IDataSecurityFilterFactory>();
        if (filterFactory == null)
        {
            return;
        }

        var filter = await filterFactory.CreateAsync(tenantRepository, securityContext).ConfigureAwait(false);
        if (filter is not { HasEnforcement: true })
        {
            return;
        }

        var readTypes = ckCacheService.TryGetRtCkType(gql.TenantId, ckTypeId, out var typeGraph)
            ? typeGraph.GetAllDerivedTypes(true).Select(t => t.ToRtCkId().SemanticVersionedFullName)
            : [ckTypeId.SemanticVersionedFullName];
        var denied = readTypes.FirstOrDefault(t => !filter.IsFullyReadable(t));
        if (denied != null)
        {
            throw new ExecutionError(
                $"Access denied: missing read permission on '{denied}' for {surface}.")
            {
                Code = Statics.GraphQlForbidden
            };
        }
    }
}
