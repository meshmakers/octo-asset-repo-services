using System.Collections.Concurrent;
using System.Security.Claims;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Observability;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Services.Infrastructure.Authorization;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;

/// <summary>How the asset repository treats a generic write of a deploy-deciding communication type without a writer role.</summary>
public enum CommunicationWriteAuthorizationMode
{
    /// <summary>The write goes ahead; the would-be refusal is logged and counted (default, the caller inventory).</summary>
    LogOnly,

    /// <summary>The write is refused with <see cref="CommunicationWriteRoleGuard.RoleRequiredErrorCode" />; nothing is written.</summary>
    Enforce
}

/// <summary>The kind of a write the guard judges (metric label <c>operation</c>).</summary>
internal enum CommunicationWriteOperation
{
    Create,
    Update,
    Delete,
    Association
}

/// <summary>
///     One write the guard judges: the CK type the caller named and whether the write can only hit exactly that type
///     (a create), or may hit a stored entity of a derived type as well (update, delete, association end).
/// </summary>
internal readonly record struct CommunicationWriteTarget(
    RtCkId<CkTypeId> CkTypeId,
    CommunicationWriteOperation Operation,
    bool ExactType);

/// <summary>
///     Thrown when a generic write of a deploy-deciding communication type is refused (AB#10464). Mapped to the GraphQL
///     error code <see cref="CommunicationWriteRoleGuard.RoleRequiredErrorCode" />; names the roles, never the caller or
///     an entity value.
/// </summary>
internal sealed class CommunicationWriteRoleRequiredException(string ckTypeId) : Exception(
    $"Access is denied: writing entities of type '{ckTypeId}' through the generic GraphQL API requires one of the roles " +
    $"'{CommonConstants.CommunicationManagementRole}', '{CommonConstants.TenantManagementRole}' in the tenant. " +
    "The token carries none of them; ask a tenant administrator to grant one.")
{
    /// <summary>The refused type (version-less full name).</summary>
    public string CkTypeId { get; } = ckTypeId;
}

/// <summary>
///     AB#10464: the generic GraphQL write paths refuse writes of the System.Communication types that decide what a
///     deploy installs or where it goes, unless the caller holds <c>CommunicationManagement</c> or
///     <c>TenantManagement</c> (the writer set of the communication controller's REST write policy, AB#10096). Staged by
///     <c>CommunicationWriteAuthorization:Mode</c> (<see cref="CommunicationWriteAuthorizationMode" />).
/// </summary>
/// <remarks>
///     <para>
///         <b>Invariant.</b> A caller that holds neither role changes no attribute and no association edge of a
///         <see cref="GuardedTypes">guarded type</see> (chart, chart version, repository, values, cluster-secret flag,
///         hosting site, <c>SecretDefaults</c>, repository URL and credentials, the adapter's service-account client and
///         issuer), and creates or deletes no such entity, through <c>runtime.runtimeEntities.create/update/delete</c>,
///         the typed <c>runtime.&lt;type&gt;.create/update</c> and the query-row <c>create/update/delete</c>.
///     </para>
///     <para>
///         Guarded is a type that is, or derives from, a type in <see cref="GuardedTypes" />; for writes that are not
///         exact (update, delete, association ends) also a type with such a derived type, because a write naming a base
///         type can hit a stored entity of a derived type (the engine's rule for <c>writeAccess</c>, AB#8574). An
///         association change is judged at both ends.
///     </para>
///     <para>
///         What it does not judge: system sessions and in-process callers without a principal (blueprint seeds, the
///         communication controller, operator and platform services write through the engine, not through this API),
///         the CK methods (their own role lists), <c>ImportRt</c> (the engine's default writer rule, AB#10093; follow-up
///         AB#10487 moves this guard into that rule). The scope gate (<c>GraphQl:EnforceMutationScope</c>) is
///         independent: it decides whether the token may mutate at all, this guard decides which roles may write these
///         types.
///     </para>
///     <para>
///         The mode is read from <see cref="IConfiguration" /> on every write, so a cluster switches without a restart.
///         Unset means <c>LogOnly</c>; a value that is neither <c>LogOnly</c> nor <c>Enforce</c> means <c>Enforce</c>
///         (fail closed) with a warning.
///     </para>
/// </remarks>
internal static class CommunicationWriteRoleGuard
{
    /// <summary>Configuration key of the mode; the same key as the communication controller's write policy.</summary>
    public const string ModeConfigurationKey = "CommunicationWriteAuthorization:Mode";

    /// <summary>Stable GraphQL error code of a refusal (the same code as the communication controller's REST 403).</summary>
    public const string RoleRequiredErrorCode = "CommunicationManagementRequired";

    /// <summary>The tenant roles that may write a guarded type; any one of them suffices.</summary>
    public static readonly IReadOnlyList<string> WriterRoles =
        [CommonConstants.CommunicationManagementRole, CommonConstants.TenantManagementRole];

    /// <summary>
    ///     The types that decide what a deploy installs or where it goes (version-less ids). Their derived types are
    ///     guarded through the hierarchy, so Adapter, Application (with <c>SecretDefaults</c>), AdapterPool and every
    ///     type another model derives from DeployableWorkload are covered without being listed.
    /// </summary>
    /// <remarks>
    ///     <list type="bullet">
    ///         <item><c>DeployableWorkload</c>: chart, chart version, values, cluster-secret flag, ingress, the
    ///         <c>HelmRepository</c> and <c>Hosts</c> associations.</item>
    ///         <item><c>DeploymentSite</c>: the site a workload is installed on.</item>
    ///         <item><c>HelmRepositoryConfiguration</c>: repository URL and credentials the chart is pulled with.</item>
    ///         <item><c>ServiceAccountConfiguration</c>: client id, secret and issuer projected into an adapter's deploy
    ///         (an issuer set by an attacker would receive the client secret).</item>
    ///     </list>
    ///     Pipeline configuration types (MQTT, SFTP, SAP, ...) and runtime state types (pipeline executions,
    ///     statistics, triggers) are not listed: they decide no deploy; the default writer rule (AB#10093) covers them.
    /// </remarks>
    public static readonly IReadOnlyList<RtCkId<CkTypeId>> GuardedTypes =
    [
        new("System.Communication/DeployableWorkload"),
        new("System.Communication/DeploymentSite"),
        new("System.Communication/HelmRepositoryConfiguration"),
        new("System.Communication/ServiceAccountConfiguration")
    ];

    private const int MaxLogEntries = 10_000;
    private static readonly TimeSpan LogOnlyLogInterval = TimeSpan.FromMinutes(10);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> LastLogged = new(StringComparer.Ordinal);

    /// <summary>
    ///     Judges the writes of one mutation and throws <see cref="CommunicationWriteRoleRequiredException" /> when the
    ///     mode is Enforce and the caller lacks a writer role for a guarded type. Reads mode and logger from
    ///     <paramref name="services" /> (the request services of the GraphQL execution; may be null in test hosts).
    /// </summary>
    internal static void EnsureAllowed(IServiceProvider? services, ICkCacheService ckCacheService, string tenantId,
        ClaimsPrincipal? user, RtSecurityContext securityContext, IEnumerable<CommunicationWriteTarget> targets)
    {
        var logger = services?.GetService<ILoggerFactory>()?.CreateLogger(typeof(CommunicationWriteRoleGuard)) ??
                     NullLogger.Instance;
        var mode = ResolveMode(services?.GetService<IConfiguration>()?[ModeConfigurationKey], logger);
        var refused = FindRefused(ckCacheService, tenantId, user, securityContext, targets);
        if (refused == null)
        {
            return;
        }

        Report(refused.Value, mode, tenantId, user!, logger, TimeProvider.System.GetUtcNow());
        if (mode == CommunicationWriteAuthorizationMode.Enforce)
        {
            throw new CommunicationWriteRoleRequiredException(refused.Value.CkTypeId.FullName);
        }
    }

    /// <summary>
    ///     Lenient parsing of the mode: unset means LogOnly (the staged default), an unknown value means Enforce.
    /// </summary>
    internal static CommunicationWriteAuthorizationMode ResolveMode(string? configured, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return CommunicationWriteAuthorizationMode.LogOnly;
        }

        if (Enum.TryParse<CommunicationWriteAuthorizationMode>(configured.Trim(), true, out var mode) &&
            Enum.IsDefined(mode))
        {
            return mode;
        }

        logger.LogWarning(
            "Invalid {Key} value (expected LogOnly or Enforce); generic writes of deploy-deciding communication types use Enforce (AB#10464)",
            ModeConfigurationKey);
        return CommunicationWriteAuthorizationMode.Enforce;
    }

    /// <summary>
    ///     The first write the caller may not make, or null: system contexts, callers without a principal and holders
    ///     of a writer role pass; otherwise the first target whose type is guarded.
    /// </summary>
    internal static CommunicationWriteTarget? FindRefused(ICkCacheService ckCacheService, string tenantId,
        ClaimsPrincipal? user, RtSecurityContext securityContext, IEnumerable<CommunicationWriteTarget> targets)
    {
        if (securityContext.IsSystem || user == null || HasWriterRole(user))
        {
            return null;
        }

        var judged = new Dictionary<(RtCkId<CkTypeId>, bool), bool>();
        foreach (var target in targets)
        {
            var key = (target.CkTypeId, target.ExactType);
            if (!judged.TryGetValue(key, out var guarded))
            {
                guarded = IsGuarded(ckCacheService, tenantId, target.CkTypeId, target.ExactType);
                judged[key] = guarded;
            }

            if (guarded)
            {
                return target;
            }
        }

        return null;
    }

    /// <summary>Whether the principal carries one of <see cref="WriterRoles" /> (either role claim spelling).</summary>
    internal static bool HasWriterRole(ClaimsPrincipal user) =>
        WriterRoles.Any(role => TenantRoleAuthorizationHandler.HasTenantRole(user, role));

    /// <summary>
    ///     Whether a write naming <paramref name="ckTypeId" /> touches a guarded type: the type or one of its base types
    ///     is listed, or (not exact) one of its derived types is guarded. A type unknown to the tenant's CK cache is
    ///     judged by its id alone; the write path reports it.
    /// </summary>
    internal static bool IsGuarded(ICkCacheService ckCacheService, string tenantId, RtCkId<CkTypeId> ckTypeId,
        bool exactType)
    {
        if (SelfOrBaseListed(ckCacheService, tenantId, ckTypeId))
        {
            return true;
        }

        if (exactType || !ckCacheService.TryGetRtCkType(tenantId, ckTypeId, out var typeGraph) || typeGraph == null)
        {
            return false;
        }

        return typeGraph.GetAllDerivedTypes(false)
            .Any(derived => SelfOrBaseListed(ckCacheService, tenantId, derived.ToRtCkId()));
    }

    /// <summary>Whether the type or a type along its base chain is listed in <see cref="GuardedTypes" />.</summary>
    private static bool SelfOrBaseListed(ICkCacheService ckCacheService, string tenantId, RtCkId<CkTypeId> ckTypeId)
    {
        if (IsListed(ckTypeId))
        {
            return true;
        }

        if (!ckCacheService.TryGetRtCkType(tenantId, ckTypeId, out var graph) || graph == null)
        {
            return false;
        }

        var baseCkTypeId = graph.DerivedFromCkTypeId;
        while (baseCkTypeId != null)
        {
            if (IsListed(baseCkTypeId.ToRtCkId()))
            {
                return true;
            }

            if (!ckCacheService.TryGetCkType(tenantId, baseCkTypeId, out var baseGraph) || baseGraph == null)
            {
                return false;
            }

            baseCkTypeId = baseGraph.DerivedFromCkTypeId;
        }

        return false;
    }

    /// <summary>The targets of entity changes and association edges of one change set.</summary>
    internal static IEnumerable<CommunicationWriteTarget> TargetsOf(
        IEnumerable<EntityUpdateInfo<RtEntity>> entityUpdateInfos, IEnumerable<AssociationUpdateInfo> associations)
    {
        foreach (var info in entityUpdateInfos)
        {
            yield return info.ModOption switch
            {
                EntityModOptions.Insert => new CommunicationWriteTarget(info.CkTypeId,
                    CommunicationWriteOperation.Create, ExactType: true),
                EntityModOptions.Delete => new CommunicationWriteTarget(info.CkTypeId,
                    CommunicationWriteOperation.Delete, ExactType: false),
                _ => new CommunicationWriteTarget(info.CkTypeId, CommunicationWriteOperation.Update, ExactType: false)
            };
        }

        foreach (var association in associations)
        {
            yield return new CommunicationWriteTarget(association.Origin.CkTypeId,
                CommunicationWriteOperation.Association, ExactType: false);
            yield return new CommunicationWriteTarget(association.Target.CkTypeId,
                CommunicationWriteOperation.Association, ExactType: false);
        }
    }

    // Model id and type name, without the element version: a later element version (DeployableWorkload-2) stays guarded.
    private static bool IsListed(RtCkId<CkTypeId> ckTypeId) =>
        GuardedTypes.Any(g => string.Equals(g.ModelId, ckTypeId.ModelId, StringComparison.Ordinal) &&
                              string.Equals(g.ElementId.Name, ckTypeId.ElementId.Name, StringComparison.Ordinal));

    private static void Report(CommunicationWriteTarget refused, CommunicationWriteAuthorizationMode mode,
        string tenantId, ClaimsPrincipal user, ILogger logger, DateTimeOffset now)
    {
        var principalKind = user.HasClaim(c => c.Type == "sub" || c.Type == ClaimTypes.NameIdentifier)
            ? "user"
            : "service";
        var operation = refused.Operation.ToString().ToLowerInvariant();
        // Ids only: never a token, a name, an e-mail address or an entity value.
        var subject = user.FindFirst("sub")?.Value ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var clientId = user.FindFirst("client_id")?.Value;
        var ckTypeId = refused.CkTypeId.FullName;

        if (mode == CommunicationWriteAuthorizationMode.Enforce)
        {
            CommunicationWriteGuardMetrics.Record(CommunicationWriteGuardMetrics.OutcomeDenied, operation,
                principalKind);
            logger.LogWarning(
                "Refused a generic {Operation} of '{CkTypeId}' in tenant {TenantId} without a writer role: subject {Subject} / client {ClientId}, required any of [{RequiredRoles}] (AB#10464)",
                operation, ckTypeId, tenantId, subject, clientId, string.Join(",", WriterRoles));
            return;
        }

        CommunicationWriteGuardMetrics.Record(CommunicationWriteGuardMetrics.OutcomeWouldDeny, operation,
            principalKind);
        if (!ShouldLog(string.Join('\u001f', tenantId, subject ?? "", clientId ?? "", ckTypeId, operation), now))
        {
            return;
        }

        // LogOnly: this line is the caller inventory a cluster is switched to Enforce from.
        logger.LogWarning(
            "Generic {Operation} of '{CkTypeId}' in tenant {TenantId} without a writer role would be refused when {Key} is Enforce: subject {Subject} / client {ClientId}, required any of [{RequiredRoles}] (AB#10464)",
            operation, ckTypeId, tenantId, ModeConfigurationKey, subject, clientId, string.Join(",", WriterRoles));
    }

    private static bool ShouldLog(string key, DateTimeOffset now)
    {
        if (LastLogged.TryGetValue(key, out var last) && now - last < LogOnlyLogInterval)
        {
            return false;
        }

        if (LastLogged.Count >= MaxLogEntries)
        {
            // Bounded memory: forgetting the window only means one extra line per caller.
            LastLogged.Clear();
        }

        LastLogged[key] = now;
        return true;
    }
}
