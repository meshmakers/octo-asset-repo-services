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
    ILogger<BlueprintPipelineRoleGrantSeedGuard> logger,
    IBlueprintGrantAdapterLookup adapterLookup) : IBlueprintSeedGuard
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

    /// <summary>Reason code when a grant names a platform role.</summary>
    internal const string PlatformRoleReason = "PlatformRole";

    /// <summary>Reason code when a grant names a role the same seed does not declare.</summary>
    internal const string ForeignRoleReason = "ForeignRole";

    /// <summary>Reason code when a grant names a role the seed declares more than once.</summary>
    internal const string AmbiguousRoleReason = "AmbiguousRole";

    /// <summary>Reason code when a grant names no role.</summary>
    internal const string EmptyRoleReason = "EmptyRoleName";

    /// <summary>Reason code of the warning for an adapter reference that matches no adapter of the tenant.</summary>
    internal const string UnmatchedAdapterReason = "UnmatchedAdapterReference";

    /// <summary>Reason code of the warning when the tenant's adapters could not be read.</summary>
    internal const string AdaptersUnreadableReason = "AdaptersUnreadable";

    /// <summary>Element name of the attribute that lists the granted roles.</summary>
    internal const string RolesAttributeName = "GrantedRoleNames";

    /// <summary>Element name of the attribute that lists the adapters of a ListedAdapters grant.</summary>
    internal const string AdapterReferencesAttributeName = "AdapterReferences";

    private const string IdentityModelName = "System.Identity";
    private const string RoleTypeName = "Role";
    private const string TenantIdClaimType = "tenant_id";

    /// <inheritdoc />
    public async Task<IReadOnlyList<BlueprintSeedGuardRefusal>> EvaluateAsync(BlueprintSeedGuardContext context,
        CancellationToken cancellationToken = default)
    {
        var grants = context.Entities
            .Where(e => BlueprintSeedElementIds.IsType(e, GrantModelName, GrantTypeName))
            .ToList();
        if (grants.Count == 0)
        {
            return [];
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
            return duplicateRefusals;
        }

        // Every grant, whatever its scope and caller: only the blueprint's own roles, never a platform role.
        var refusals = new List<BlueprintSeedGuardRefusal>();
        var seedRoles = context.Entities
            .Where(e => BlueprintSeedElementIds.IsType(e, IdentityModelName, RoleTypeName))
            .Select(SeedRole.From)
            .ToList();
        foreach (var grant in grants)
        {
            refusals.AddRange(JudgeRoles(grant, seedRoles).Select(r => Refusal(context, grant, r.Reason, r.Message)));
        }

        var allAdapterGrants = grants.Where(IsAllAdaptersGrant).ToList();
        if (allAdapterGrants.Count > 0)
        {
            var principal = httpContextAccessor.HttpContext?.User;
            var reason = CallerVerdict(principal, context.TenantId);
            if (reason == null)
            {
                logger.LogInformation(
                    "Blueprint {BlueprintId} declares {Count} pipeline role grant(s) for all adapters of tenant {TenantId}; the caller holds UserManagement",
                    context.BlueprintId, allAdapterGrants.Count, context.TenantId);
            }
            else
            {
                refusals.AddRange(allAdapterGrants.Select(e => Refusal(context, e, reason,
                    reason == NoTenantCallerReason
                        ? "a pipeline role grant for all adapters can only be installed by a caller of the tenant that holds " +
                          $"'{CommonConstants.UserManagementRole}'; this operation has no such caller (for example a tenant " +
                          "create or a background apply). Install the blueprint in the tenant itself."
                        : $"a pipeline role grant for all adapters needs the role '{CommonConstants.UserManagementRole}' " +
                          "(the grant reaches the service account every pipeline of an adapter shares). Ask a user " +
                          "administrator to install it, or declare the adapters the grant is for (ListedAdapters).")));
            }
        }

        if (refusals.Count == 0)
        {
            await ReportUnmatchedAdaptersAsync(context, grants, cancellationToken).ConfigureAwait(false);
        }

        return refusals;
    }

    /// <summary>
    ///     The refusals of one grant's role list: an empty list, a platform role (by the name the grant uses, or by the
    ///     name, normalized name or well-known name of the seed role it resolves to), a role the same seed does not
    ///     declare (another blueprint's role, a role of the tenant) and a name that matches more than one seed role. The
    ///     communication controller judges the grant again with the same platform list before it materialises a role.
    /// </summary>
    internal static IReadOnlyList<(string Role, string Reason, string Message)> JudgeRoles(RtEntityTcDto grant,
        IReadOnlyList<SeedRole> seedRoles)
    {
        var result = new List<(string, string, string)>();
        var attributes = BlueprintSeedElementIds.FindAttributes(grant, GrantModelName, RolesAttributeName);
        var names = attributes.Count == 0 ? [] : BlueprintSeedElementIds.ReadStrings(attributes[0].Value);
        if (names.Count == 0)
        {
            result.Add((string.Empty, EmptyRoleReason,
                "the pipeline role grant names no role. Declare the roles of this blueprint it hands out."));
            return result;
        }

        foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (BlueprintPlatformRoleNames.Contains(name))
            {
                result.Add((name, PlatformRoleReason,
                    $"the pipeline role grant names '{name}', a platform role; a blueprint grant can never hand it out."));
                continue;
            }

            var key = name.ToUpperInvariant();
            var matches = seedRoles
                .Where(r => r.Name?.ToUpperInvariant() == key || r.NormalizedName?.ToUpperInvariant() == key)
                .ToList();
            if (matches.Count == 0)
            {
                result.Add((name, ForeignRoleReason,
                    $"the pipeline role grant names '{name}', a role this blueprint's seed does not declare; a grant may " +
                    "only name roles of its own blueprint."));
                continue;
            }

            if (matches.Count > 1)
            {
                result.Add((name, AmbiguousRoleReason,
                    $"the pipeline role grant names '{name}', and the seed declares {matches.Count} roles of that name; " +
                    "a grant needs exactly one."));
                continue;
            }

            var role = matches[0];
            if (BlueprintPlatformRoleNames.Contains(role.Name) ||
                BlueprintPlatformRoleNames.Contains(role.NormalizedName) ||
                BlueprintPlatformRoleNames.Contains(role.WellKnownName))
            {
                result.Add((name, PlatformRoleReason,
                    $"the pipeline role grant names '{name}', a seed role that carries the name of a platform role " +
                    $"(name '{role.Name}', normalized name '{role.NormalizedName}'); a blueprint grant can never hand it out."));
            }
        }

        return result;
    }

    /// <summary>
    ///     A warning for every adapter reference of a ListedAdapters grant that matches no adapter of the tenant now (by
    ///     rtId or well-known name). The grant is installed anyway: the communication controller grants the role as soon
    ///     as such an adapter exists, and reports the reference on its passes until then.
    /// </summary>
    private async Task ReportUnmatchedAdaptersAsync(BlueprintSeedGuardContext context,
        IReadOnlyList<RtEntityTcDto> grants, CancellationToken cancellationToken)
    {
        var listed = grants
            .Where(g => !IsAllAdaptersGrant(g))
            .Select(g => (Grant: g, References: ReadAdapterReferences(g)))
            .Where(x => x.References.Count > 0)
            .ToList();
        if (listed.Count == 0)
        {
            return;
        }

        IReadOnlyList<BlueprintGrantAdapter>? adapters;
        try
        {
            adapters = await adapterLookup.GetAdaptersAsync(context.TenantId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e,
                "The adapters of tenant {TenantId} could not be read for the role grants of blueprint {BlueprintId}",
                context.TenantId, context.BlueprintId);
            adapters = null;
        }

        foreach (var (grant, references) in listed)
        {
            if (adapters == null)
            {
                context.AddWarning(Refusal(context, grant, AdaptersUnreadableReason,
                    "the adapters of the tenant could not be read, so the adapter references of the pipeline role grant " +
                    "were not checked; the role-grant status of the communication controller reports a reference that " +
                    "matches no adapter."));
                continue;
            }

            var unmatched = references
                .Where(r => !adapters.Any(a => string.Equals(a.RtId, r, StringComparison.Ordinal) ||
                                               string.Equals(a.WellKnownName, r, StringComparison.Ordinal)))
                .ToList();
            if (unmatched.Count > 0)
            {
                context.AddWarning(Refusal(context, grant, UnmatchedAdapterReason,
                    $"the pipeline role grant names adapter(s) {string.Join(", ", unmatched.Select(r => $"'{r}'"))} that " +
                    "match no adapter of this tenant (by rtId or well-known name); nothing is granted for them until such " +
                    "an adapter exists."));
            }
        }
    }

    private static IReadOnlyList<string> ReadAdapterReferences(RtEntityTcDto grant)
    {
        var attributes = BlueprintSeedElementIds.FindAttributes(grant, GrantModelName, AdapterReferencesAttributeName);
        return attributes.Count == 0 ? [] : BlueprintSeedElementIds.ReadStrings(attributes[0].Value);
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

    /// <summary>A <c>System.Identity/Role</c> entity of the seed: name, normalized name and well-known name.</summary>
    internal sealed record SeedRole(string? Name, string? NormalizedName, string? WellKnownName)
    {
        /// <summary>Reads the role from its seed entity (attributes qualified or not, versions ignored).</summary>
        public static SeedRole From(RtEntityTcDto entity) => new(
            Text(BlueprintSeedElementIds.FindAttributes(entity, "System", "Name")),
            Text(BlueprintSeedElementIds.FindAttributes(entity, IdentityModelName, "NormalizedName")),
            entity.RtWellKnownName);

        private static string? Text(IReadOnlyList<RtAttributeTcDto> attributes) =>
            attributes.Count == 0 ? null : attributes[0].Value?.ToString()?.Trim();
    }
}
