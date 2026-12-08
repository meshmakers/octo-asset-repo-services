using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Microsoft.AspNetCore.Mvc;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.TenantApi.v1.Controllers;

/// <summary>
///     The answer of a tenant move - the engine's plan or result, the client mirrors a former ancestor still tracks in
///     the moved tenants (they block the move), and the identity providers and mirrored clients of
///     the moved tenants that rely on a tenant which is no longer an ancestor afterwards. The move never changes them;
///     the report says per item what happens to it, so nothing changes silently.
/// </summary>
internal static class TenantMoveReport
{
    /// <summary>CK type of the "Login via parent tenant" identity providers (identity service).</summary>
    internal static readonly RtCkId<CkTypeId> OctoTenantIdentityProviderCkTypeId =
        new("System.Identity/OctoTenantIdentityProvider");

    /// <summary>CK type of the clients; a mirrored one carries the ancestor it was provisioned from.</summary>
    internal static readonly RtCkId<CkTypeId> ClientCkTypeId = new("System.Identity/Client");

    /// <summary>
    ///     CK type of the tracking rows a provisioning ancestor keeps per mirrored client and child tenant; the identity
    ///     service's mirror sync and reconciliation work from them.
    /// </summary>
    internal static readonly RtCkId<CkTypeId> ClientMirrorCkTypeId = new("System.Identity/ClientMirror");

    internal const string ProblemType = "https://schemas.meshmakers.cloud/errors/tenant-move";

    /// <summary>Builds the answer: the plan, the affected links found in the moved tenants and a summary line.</summary>
    public static async Task<TenantMoveResultDto> BuildAsync(ISystemContext systemContext,
        ICkCacheService? ckCacheService, TenantMovePlan plan, IReadOnlyList<TenantMoveTrackedMirrorDto> trackedMirrors,
        ILogger logger)
    {
        var result = new TenantMoveResultDto
        {
            DryRun = plan.DryRun,
            Moved = plan.Moved,
            TenantId = plan.TenantId,
            OldParentTenantId = plan.OldParentTenantId,
            NewParentTenantId = plan.NewParentTenantId,
            RegistryChanges = plan.RegistryChanges.Select(c => new TenantMoveRegistryChangeDto
            {
                RegistryTenantId = c.RegistryTenantId, Change = c.Change, Description = c.Description
            }).ToList(),
            FormerAncestors = plan.FormerAncestors.ToList(),
            MovedTenantIds = plan.MovedTenantIds.ToList(),
            TrackedMirrors = trackedMirrors.ToList()
        };
        var tracked = new HashSet<(string, string, string)>(trackedMirrors.Select(m =>
            (m.ClientId.ToLowerInvariant(), m.TrackingTenantId.ToLowerInvariant(), m.TenantId.ToLowerInvariant())));

        if (plan.FormerAncestors.Count > 0)
        {
            var formerAncestors = new HashSet<string>(plan.FormerAncestors, StringComparer.OrdinalIgnoreCase);
            foreach (var tenantId in plan.MovedTenantIds)
            {
                try
                {
                    result.AffectedLinks.AddRange(await FindAffectedLinksAsync(systemContext, ckCacheService,
                        tenantId, formerAncestors, tracked));
                }
                catch (Exception e)
                {
                    // Never silent: the tenant is named as unchecked, the move itself is not undone by a report.
                    logger.LogWarning(e,
                        "Could not read the identity providers and clients of tenant '{TenantId}' for the move report " +
                        "of tenant '{MovedTenantId}'", tenantId, plan.TenantId);
                    result.UncheckedTenantIds.Add(tenantId);
                }
            }
        }

        result.Summary = BuildSummary(result);
        return result;
    }

    /// <summary>
    ///     The OctoTenant identity providers whose parent and the mirrored clients whose provisioning ancestor is one of
    ///     <paramref name="formerAncestors" />, in <paramref name="tenantId" />. Read with the admin repository; a tenant
    ///     whose loaded CK models do not know one of the two types has none of it (each type is read on its own). Any
    ///     other read failure (e.g. a CK cache that is not loaded) propagates, so the tenant is reported as unchecked.
    /// </summary>
    internal static async Task<IReadOnlyList<TenantMoveAffectedLinkDto>> FindAffectedLinksAsync(
        ISystemContext systemContext, ICkCacheService? ckCacheService, string tenantId,
        IReadOnlySet<string> formerAncestors,
        IReadOnlySet<(string ClientId, string TrackingTenantId, string TenantId)>? tracked = null)
    {
        var tenantContext = await systemContext.TryFindTenantContextAsync(tenantId)
                            ?? throw new InvalidOperationException($"Tenant '{tenantId}' could not be resolved.");
        var repository = tenantContext.GetTenantRepositoryAsAdmin();
        using var session = await tenantContext.GetAdminSessionAsync();
        var links = new List<TenantMoveAffectedLinkDto>();

        var providers = await ReadAllOfTypeAsync(repository, session, ckCacheService, tenantId,
            OctoTenantIdentityProviderCkTypeId);
        foreach (var provider in providers)
        {
            var parent = provider.GetAttributeValueOrDefault("ParentTenantId") as string;
            if (string.IsNullOrWhiteSpace(parent) || !formerAncestors.Contains(parent.Trim()))
            {
                continue;
            }

            var enabled = provider.GetAttributeValueOrDefault("IsEnabled") as bool? ?? false;
            links.Add(new TenantMoveAffectedLinkDto
            {
                TenantId = tenantId,
                Type = TenantMoveAffectedLinkDto.OctoTenantIdentityProviderType,
                Id = provider.RtId.ToString(),
                Name = provider.GetAttributeValueOrDefault("Name") as string ?? string.Empty,
                FormerAncestorTenantId = parent.Trim().ToLowerInvariant(),
                Effect = DescribeProviderEffect(parent.Trim().ToLowerInvariant(), enabled)
            });
        }

        var clients = await ReadAllOfTypeAsync(repository, session, ckCacheService, tenantId, ClientCkTypeId);
        foreach (var client in clients)
        {
            var source = client.GetAttributeValueOrDefault("ProvisionedByParentTenantId") as string;
            if (string.IsNullOrWhiteSpace(source) || !formerAncestors.Contains(source.Trim()))
            {
                continue;
            }

            var clientId = client.GetAttributeValueOrDefault("ClientId") as string ?? string.Empty;
            var formerAncestor = source.Trim().ToLowerInvariant();
            var isTracked = tracked != null &&
                            tracked.Contains((clientId.ToLowerInvariant(), formerAncestor, tenantId.ToLowerInvariant()));
            links.Add(new TenantMoveAffectedLinkDto
            {
                TenantId = tenantId,
                Type = TenantMoveAffectedLinkDto.MirroredClientType,
                Id = client.RtId.ToString(),
                Name = clientId,
                FormerAncestorTenantId = formerAncestor,
                Effect = DescribeClientEffect(formerAncestor, tenantId, clientId, isTracked)
            });
        }

        return links;
    }

    /// <summary>
    ///     The client mirrors that <paramref name="formerAncestors" /> track in <paramref name="movedTenantIds" />: their
    ///     <c>ClientMirror</c> rows, the source the identity service's mirror sync and reconciliation work from (a mirror
    ///     deleted in the child but still tracked counts, the reconciliation would re-create it). Read with the admin
    ///     repository of each former ancestor; an ancestor whose loaded CK models do not know the type tracks none. Any
    ///     other failure throws <see cref="TenantMoveMirrorCheckException" /> naming the ancestor: the caller refuses the
    ///     move (fail-closed).
    /// </summary>
    internal static async Task<IReadOnlyList<TenantMoveTrackedMirrorDto>> FindTrackedMirrorsAsync(
        ISystemContext systemContext, ICkCacheService? ckCacheService, IReadOnlyList<string> formerAncestors,
        IReadOnlyList<string> movedTenantIds)
    {
        var moved = new HashSet<string>(movedTenantIds.Select(t => t.Trim()), StringComparer.OrdinalIgnoreCase);
        var mirrors = new List<TenantMoveTrackedMirrorDto>();
        foreach (var ancestor in formerAncestors)
        {
            try
            {
                var ancestorContext = await systemContext.TryFindTenantContextAsync(ancestor)
                                      ?? throw new InvalidOperationException($"Tenant '{ancestor}' could not be resolved.");
                var repository = ancestorContext.GetTenantRepositoryAsAdmin();
                using var session = await ancestorContext.GetAdminSessionAsync();
                var rows = await ReadAllOfTypeAsync(repository, session, ckCacheService, ancestor, ClientMirrorCkTypeId);
                foreach (var row in rows)
                {
                    var child = row.GetAttributeValueOrDefault("ChildTenantId") as string;
                    if (string.IsNullOrWhiteSpace(child) || !moved.Contains(child.Trim()))
                    {
                        continue;
                    }

                    mirrors.Add(new TenantMoveTrackedMirrorDto
                    {
                        ClientId = row.GetAttributeValueOrDefault("ParentClientId") as string ?? string.Empty,
                        TrackingTenantId = ancestor.Trim().ToLowerInvariant(),
                        TenantId = child.Trim().ToLowerInvariant()
                    });
                }
            }
            catch (Exception e)
            {
                throw new TenantMoveMirrorCheckException(ancestor, e);
            }
        }

        return mirrors
            .OrderBy(m => m.TrackingTenantId, StringComparer.Ordinal)
            .ThenBy(m => m.TenantId, StringComparer.Ordinal)
            .ThenBy(m => m.ClientId, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    ///     The refusal of a move while former ancestors track client mirrors in the moved tenants: <c>409</c>, code
    ///     <see cref="TenantMoveProblemCodes.MirroredClientsTracked" />, every mirror in the message and in <c>mirrors</c>.
    /// </summary>
    internal static ObjectResult CreateMirroredClientsRefusal(TenantMovePlan plan,
        IReadOnlyList<TenantMoveTrackedMirrorDto> mirrors)
    {
        var result = CreateProblemResult(TenantMoveProblemCodes.MirroredClientsTracked, TenantMoveSteps.Check,
            DescribeMirrorRefusal(plan, mirrors));
        ((ProblemDetails)result.Value!).Extensions["mirrors"] = mirrors;
        return result;
    }

    internal static string DescribeMirrorRefusal(TenantMovePlan plan, IReadOnlyList<TenantMoveTrackedMirrorDto> mirrors) =>
        $"Tenant '{plan.TenantId}' cannot move from '{plan.OldParentTenantId}' to '{plan.NewParentTenantId}': " +
        $"{mirrors.Count} client mirror(s) in the moved tenants are still tracked by a tenant that would no longer be " +
        "an ancestor, which would keep its access after the move: " +
        string.Join("; ", mirrors.Select(m =>
            $"client '{m.ClientId}' tracked by '{m.TrackingTenantId}' in '{m.TenantId}'")) +
        ". Unprovision each in a context of its tracking tenant first (UnprovisionClientFromTenant -id <clientId> " +
        "-ctid <tenantId>), then move again. Nothing was changed.";

    /// <summary>
    ///     All entities of a CK type; none only when the tenant's CK cache is loaded and does not know the type. A cache
    ///     that is not loaded (e.g. during a CK import) is no answer: the exception reaches the caller.
    /// </summary>
    private static async Task<IEnumerable<RtEntity>> ReadAllOfTypeAsync(ITenantRepository repository,
        IOctoSession session, ICkCacheService? ckCacheService, string tenantId, RtCkId<CkTypeId> ckTypeId)
    {
        try
        {
            return (await repository.GetRtEntitiesByTypeAsync(session, ckTypeId, RtEntityQueryOptions.Create())).Items;
        }
        catch (CkCacheException) when (ckCacheService != null && ckCacheService.IsTenantLoaded(tenantId) &&
                                       !ckCacheService.TryGetRtCkType(tenantId, ckTypeId, out _))
        {
            return [];
        }
    }

    internal static string DescribeProviderEffect(string formerAncestor, bool enabled) =>
        (enabled ? string.Empty : "Disabled already. ") +
        $"Not changed by the move. '{formerAncestor}' is no longer an ancestor: under CrossTenantAncestry=Enforce the " +
        "identity service refuses this login and leaves it off the login page; under Warn it keeps working and every " +
        "use is logged as 'would be denied'. Point it at a current ancestor or delete it.";

    /// <remarks>
    ///     The identity service's mirror reconciliation works from the tracking rows the provisioning ancestor keeps and
    ///     has no subtree check: it would keep syncing a tracked mirror after the move and re-create it when it is
    ///     deleted in the child, while removing a mirror (unprovision) is refused outside the ancestor's subtree. So a
    ///     tracked mirror blocks the move; an untracked one (no row any more) is an ordinary client of the tenant.
    /// </remarks>
    internal static string DescribeClientEffect(string formerAncestor, string tenantId, string clientId, bool tracked) =>
        tracked
            ? $"Blocks the move: '{formerAncestor}' still tracks this mirror and would keep its access after the move " +
              $"(the identity service would keep syncing it and re-create it if deleted in '{tenantId}', and " +
              $"'{formerAncestor}' could no longer unprovision it). Unprovision it first in a context of " +
              $"'{formerAncestor}' (UnprovisionClientFromTenant -id {clientId} -ctid {tenantId})."
            : $"Not changed by the move. '{formerAncestor}' no longer tracks this mirror, so nothing syncs or re-creates " +
              $"it from there: it stays in '{tenantId}' as an ordinary client with its roles and secrets. Delete it in " +
              $"'{tenantId}' if it is no longer needed.";

    private static string BuildSummary(TenantMoveResultDto result)
    {
        var verb = result.DryRun ? "would move" : result.Moved ? "moved" : "did not move";
        var summary = $"{verb} tenant '{result.TenantId}' from '{result.OldParentTenantId}' to " +
                      $"'{result.NewParentTenantId}' ({result.MovedTenantIds.Count} tenant(s) with its descendants); " +
                      $"{result.AffectedLinks.Count} identity link(s) rely on a former ancestor";
        if (result.TrackedMirrors.Count > 0)
        {
            summary += $"; refused while {result.TrackedMirrors.Count} client mirror(s) are tracked by a former " +
                       "ancestor - unprovision them first";
        }

        if (result.UncheckedTenantIds.Count > 0)
        {
            summary += $"; identity links of {result.UncheckedTenantIds.Count} tenant(s) could not be checked";
        }

        return summary + ".";
    }

    /// <summary>The HTTP status of a refused or failed move.</summary>
    internal static int StatusOf(string code) => code switch
    {
        TenantMoveErrorCodes.SystemTenant or TenantMoveErrorCodes.TargetIsTenant => StatusCodes.Status400BadRequest,
        TenantMoveErrorCodes.TenantManagementRequired => StatusCodes.Status403Forbidden,
        TenantMoveErrorCodes.TenantNotFound or TenantMoveErrorCodes.NewParentNotFound => StatusCodes.Status404NotFound,
        TenantMoveErrorCodes.Cycle or TenantMoveErrorCodes.AlreadyChild or TenantMoveErrorCodes.OwnedByAnotherInstance
            or TenantMoveErrorCodes.ScratchTenant or TenantMoveErrorCodes.ConcurrentChange
            or TenantMoveProblemCodes.MirroredClientsTracked =>
            StatusCodes.Status409Conflict,
        _ => StatusCodes.Status500InternalServerError
    };

    /// <summary>The problem details answer (<c>application/problem+json</c>) with <c>code</c>, <c>message</c>, <c>step</c>.</summary>
    internal static ObjectResult CreateProblemResult(string code, string step, string message)
    {
        var status = StatusOf(code);
        var problem = new ProblemDetails
        {
            Type = ProblemType,
            Title = code == TenantMoveErrorCodes.OutcomeUnknown
                ? "The outcome of the tenant move is unknown"
                : "The tenant was not moved",
            Status = status,
            Detail = message
        };
        problem.Extensions["code"] = code;
        problem.Extensions["message"] = message;
        problem.Extensions["step"] = step;
        return new ObjectResult(problem) { StatusCode = status, ContentTypes = { "application/problem+json" } };
    }
}

/// <summary>The client mirrors a former ancestor tracks could not be read; the move is refused (fail-closed).</summary>
internal sealed class TenantMoveMirrorCheckException(string tenantId, Exception inner)
    : Exception($"The client mirrors tracked by tenant '{tenantId}' could not be read.", inner)
{
    public string TenantId { get; } = tenantId;
}
