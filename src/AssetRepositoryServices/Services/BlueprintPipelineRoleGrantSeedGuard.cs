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
///     Fail closed on the scope: a grant whose scope is not plainly <c>ListedAdapters</c> (absent, key 0) counts as
///     <c>AllAdapters</c>. A grant with scope <c>ListedAdapters</c> needs no extra role: the communication controller
///     restricts it to the blueprint's own roles and to its own data before it materialises anything.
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

    private const string TenantIdClaimType = "tenant_id";

    /// <inheritdoc />
    public Task<IReadOnlyList<BlueprintSeedGuardRefusal>> EvaluateAsync(BlueprintSeedGuardContext context,
        CancellationToken cancellationToken = default)
    {
        var allAdapterGrants = context.Entities.Where(IsAllAdaptersGrant).ToList();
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

        IReadOnlyList<BlueprintSeedGuardRefusal> refusals = allAdapterGrants.Select(e => new BlueprintSeedGuardRefusal
        {
            BlueprintId = context.BlueprintId.FullName,
            CkTypeId = $"{GrantModelName}/{GrantTypeName}",
            EntityKey = e.RtWellKnownName ?? e.RtId.ToString(),
            Reason = reason,
            Message = reason == NoTenantCallerReason
                ? "a pipeline role grant for all adapters can only be installed by a caller of the tenant that holds " +
                  $"'{CommonConstants.UserManagementRole}'; this operation has no such caller (for example a tenant " +
                  "create or a background apply). Install the blueprint in the tenant itself."
                : $"a pipeline role grant for all adapters needs the role '{CommonConstants.UserManagementRole}' " +
                  "(the grant reaches the service account every pipeline of an adapter shares). Ask a user " +
                  "administrator to install it, or declare the adapters the grant is for (ListedAdapters)."
        }).ToList();
        return Task.FromResult(refusals);
    }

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

    /// <summary><c>true</c> for a grant entity whose scope is not plainly <c>ListedAdapters</c>.</summary>
    internal static bool IsAllAdaptersGrant(RtEntityTcDto entity)
    {
        if (!IsElement(entity.CkTypeId.ToString(), GrantModelName, GrantTypeName))
        {
            return false;
        }

        var scope = entity.Attributes.FirstOrDefault(a => IsElement(a.Id.ToString(), GrantModelName, ScopeAttributeName));
        return scope?.Value switch
        {
            null => false,
            string text when string.Equals(text.Trim(), "ListedAdapters", StringComparison.OrdinalIgnoreCase) ||
                             text.Trim() == "0" => false,
            int key => key != 0,
            long key => key != 0,
            _ => true
        };
    }

    /// <summary>
    ///     Whether a CK id (<c>Model/Element</c>, <c>Model-1.2.3/Element-1</c>) names <paramref name="element" /> of
    ///     <paramref name="model" />, ignoring versions.
    /// </summary>
    internal static bool IsElement(string ckId, string model, string element)
    {
        var slash = ckId.IndexOf('/');
        if (slash < 0)
        {
            return false;
        }

        var modelPart = StripVersion(ckId[..slash], dotted: true);
        var elementPart = StripVersion(ckId[(slash + 1)..], dotted: false);
        return string.Equals(modelPart, model, StringComparison.Ordinal) &&
               string.Equals(elementPart, element, StringComparison.Ordinal);
    }

    private static string StripVersion(string value, bool dotted)
    {
        var dash = value.LastIndexOf('-');
        if (dash <= 0)
        {
            return value;
        }

        var suffix = value[(dash + 1)..];
        var isVersion = suffix.Length > 0 &&
                        suffix.All(c => char.IsDigit(c) || (dotted && c == '.'));
        return isVersion ? value[..dash] : value;
    }
}
