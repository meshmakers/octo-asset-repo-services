using System.Security.Claims;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Meshmakers.Octo.Services.Infrastructure.Authorization;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.Services;

/// <summary>
///     The asset repository's seed guard for blueprint role grants (engine <see cref="IBlueprintSeedGuard" />). A
///     <c>System.Communication/PipelineRoleGrant</c> with scope <c>AllAdapters</c> hands a role to the pipeline service
///     account of every adapter of the tenant, and that account is shared by every pipeline that runs there. Such a seed
///     may therefore only be installed, re-applied or updated by a caller who could grant the role by hand: a user or
///     client whose token was issued for the target tenant and carries <c>UserManagement</c>. Without an HTTP caller
///     (a background apply) or with a token of another tenant (the tenant create of a parent administrator) the seed is
///     refused, and the operation writes nothing.
/// </summary>
/// <remarks>
///     <para>
///         Fail closed on the scope: a grant whose scope is not plainly <c>ListedAdapters</c> counts as
///         <c>AllAdapters</c>. A grant with scope <c>ListedAdapters</c> needs no extra role: the communication controller
///         restricts it to the blueprint's own roles and to its own data before it materialises anything.
///     </para>
///     <para>
///         Types and attributes are recognised by the engine's <see cref="BlueprintSeedElementIds" />, the same
///         definition the communication controller uses when it compares a tenant grant with the installed seed. A grant
///         entity that sets one of its attributes more than once (for example two <c>GrantScope</c> ids, qualified and
///         unqualified or under two versions) is refused for every caller: which value the import keeps is not defined,
///         so the guard cannot judge it.
///     </para>
/// </remarks>
internal sealed class BlueprintPipelineRoleGrantSeedGuard(
    IHttpContextAccessor httpContextAccessor,
    ILogger<BlueprintPipelineRoleGrantSeedGuard> logger) : IBlueprintSeedGuard
{
    /// <summary>Model of the grant type.</summary>
    internal const string GrantModelName = "System.Communication";

    /// <summary>Element name of the grant type.</summary>
    internal const string GrantTypeName = "PipelineRoleGrant";

    /// <summary>Element name of the scope attribute.</summary>
    internal const string ScopeAttributeName = "GrantScope";

    /// <summary>Reason code when the caller does not hold UserManagement for the tenant.</summary>
    internal const string UserManagementRequiredReason = "UserManagementRequired";

    /// <summary>Reason code when no caller of the tenant is known (background apply, token of another tenant).</summary>
    internal const string NoTenantCallerReason = "NoTenantCaller";

    /// <summary>Reason code when a grant entity sets one of its attributes more than once.</summary>
    internal const string DuplicateAttributeReason = "DuplicateGrantAttribute";

    private const string TenantIdClaimType = "tenant_id";

    /// <inheritdoc />
    public Task<IReadOnlyList<BlueprintSeedGuardRefusal>> EvaluateAsync(BlueprintSeedGuardContext context,
        CancellationToken cancellationToken = default)
    {
        var grants = context.Entities
            .Where(e => BlueprintSeedElementIds.IsType(e, GrantModelName, GrantTypeName))
            .ToList();
        if (grants.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<BlueprintSeedGuardRefusal>>([]);
        }

        // Fail closed for every caller: a grant that sets an attribute twice cannot be judged.
        var duplicateRefusals = new List<BlueprintSeedGuardRefusal>();
        foreach (var grant in grants)
        {
            var duplicates = BlueprintSeedElementIds.FindDuplicateAttributes(grant, GrantModelName);
            if (duplicates.Count > 0)
            {
                duplicateRefusals.Add(Refusal(context, grant, DuplicateAttributeReason,
                    $"the pipeline role grant sets {string.Join(", ", duplicates)} more than once; which value applies " +
                    "is not defined, so the grant cannot be judged. Declare each attribute once."));
            }
        }

        if (duplicateRefusals.Count > 0)
        {
            return Task.FromResult<IReadOnlyList<BlueprintSeedGuardRefusal>>(duplicateRefusals);
        }

        var allAdapterGrants = grants.Where(IsAllAdaptersGrant).ToList();
        if (allAdapterGrants.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<BlueprintSeedGuardRefusal>>([]);
        }

        var principal = httpContextAccessor.HttpContext?.User;
        var reason = CallerVerdict(principal, context.TenantId);
        if (reason == null)
        {
            logger.LogInformation(
                "Blueprint {BlueprintId} declares {Count} pipeline role grant(s) for all adapters of tenant {TenantId}; the caller holds UserManagement",
                context.BlueprintId, allAdapterGrants.Count, context.TenantId);
            return Task.FromResult<IReadOnlyList<BlueprintSeedGuardRefusal>>([]);
        }

        IReadOnlyList<BlueprintSeedGuardRefusal> refusals = allAdapterGrants.Select(e => Refusal(context, e, reason,
            reason == NoTenantCallerReason
                ? "a pipeline role grant for all adapters can only be installed by a caller of the tenant that holds " +
                  $"'{CommonConstants.UserManagementRole}'; this operation has no such caller (for example a tenant " +
                  "create or a background apply). Install the blueprint in the tenant itself."
                : $"a pipeline role grant for all adapters needs the role '{CommonConstants.UserManagementRole}' " +
                  "(the grant reaches the service account every pipeline of an adapter shares). Ask a user " +
                  "administrator to install it, or declare the adapters the grant is for (ListedAdapters).")).ToList();
        return Task.FromResult(refusals);
    }

    private static BlueprintSeedGuardRefusal Refusal(BlueprintSeedGuardContext context, RtEntityTcDto entity,
        string reason, string message) => new()
    {
        BlueprintId = context.BlueprintId.FullName,
        CkTypeId = $"{GrantModelName}/{GrantTypeName}",
        EntityKey = entity.RtWellKnownName ?? entity.RtId.ToString(),
        Reason = reason,
        Message = message
    };

    /// <summary>
    ///     <c>null</c> when <paramref name="principal" /> may install an all-adapters grant into
    ///     <paramref name="tenantId" />, else the reason code.
    /// </summary>
    internal static string? CallerVerdict(ClaimsPrincipal? principal, string tenantId)
    {
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return NoTenantCallerReason;
        }

        var tokenTenant = principal.FindFirst(TenantIdClaimType)?.Value;
        if (string.IsNullOrWhiteSpace(tokenTenant) ||
            !string.Equals(tokenTenant.Trim(), tenantId, StringComparison.OrdinalIgnoreCase))
        {
            return NoTenantCallerReason;
        }

        return TenantRoleAuthorizationHandler.HasTenantRole(principal, CommonConstants.UserManagementRole)
            ? null
            : UserManagementRequiredReason;
    }

    /// <summary>
    ///     <c>true</c> for a grant entity with any scope attribute that is not plainly <c>ListedAdapters</c>. A grant
    ///     without a scope attribute is <c>ListedAdapters</c> (the CK default).
    /// </summary>
    internal static bool IsAllAdaptersGrant(RtEntityTcDto entity)
    {
        if (!BlueprintSeedElementIds.IsType(entity, GrantModelName, GrantTypeName))
        {
            return false;
        }

        return BlueprintSeedElementIds.FindAttributes(entity, GrantModelName, ScopeAttributeName)
            .Any(scope => IsAllAdaptersValue(scope.Value));
    }

    private static bool IsAllAdaptersValue(object? value) => value switch
    {
        null => false,
        string text when string.Equals(text.Trim(), "ListedAdapters", StringComparison.OrdinalIgnoreCase) ||
                         text.Trim() == "0" => false,
        int key => key != 0,
        long key => key != 0,
        _ => true
    };
}
