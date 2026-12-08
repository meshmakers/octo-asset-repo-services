using System.ComponentModel.DataAnnotations;
using Asp.Versioning;
using Duende.IdentityModel;
using Meshmakers.Common.Shared;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects.ApiErrors;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.DisplayRules;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.TenantLifecycle;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Messages;
using Meshmakers.Octo.Services.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using MongoDB.Bson;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.TenantApi.v1.Controllers;

/// <summary>
///     REST Controller for tenant-scoped child tenant management.
///     Each tenant can manage its own child tenants through this API.
/// </summary>
/// <remarks>
///     AB#4497: the actions that create, attach, detach, clear, clear the cache of, delete, re-run the setup of or recompute the
///     display names of a child tenant need the tenant role <c>TenantManagement</c> of the caller in addition to the <c>octo_api</c> scope
///     (<see cref="AssetRepositoryServiceConstants.TenantAdministrationPolicy" />, <c>403</c> otherwise). Only the reads keep the scope-only policy.
/// </remarks>
[Authorize(AuthenticationSchemes = OidcConstants.AuthenticationSchemes.AuthorizationHeaderBearer)]
[Route("{tenantId:tenantId}/v{version:apiVersion}/[controller]")]
[ApiController]
[ApiVersion("1.0")]
public class TenantsController : ControllerBase
{
    private readonly IDistributionEventHubService _distributionEventHubService;
    private readonly ILogger<TenantsController> _logger;
    private readonly IOctoService _octoService;
    private readonly ITenantLifecycleStore _tenantLifecycleStore;
    private readonly ITenantSetupRetryStore _tenantSetupRetryStore;
    private readonly ITenantCapabilityStateReader _capabilityStateReader;
    private readonly IDisplayRuleRecomputeService _displayRuleRecomputeService;
    private readonly IScratchTenantMarkerStore _scratchTenantMarkerStore;
    private readonly IOptions<OctoSystemConfiguration> _systemConfiguration;
    private readonly ICreateTimeBlueprintApplier _createTimeBlueprintApplier;

    /// <summary>
    ///     Constructor
    /// </summary>
    public TenantsController(IOctoService octoService, IDistributionEventHubService distributionEventHubService,
        ITenantLifecycleStore tenantLifecycleStore, ITenantSetupRetryStore tenantSetupRetryStore,
        ILogger<TenantsController> logger, ITenantCapabilityStateReader capabilityStateReader,
        IDisplayRuleRecomputeService displayRuleRecomputeService,
        IScratchTenantMarkerStore scratchTenantMarkerStore,
        IOptions<OctoSystemConfiguration> systemConfiguration,
        ICreateTimeBlueprintApplier createTimeBlueprintApplier)
    {
        _systemConfiguration = systemConfiguration;
        _createTimeBlueprintApplier = createTimeBlueprintApplier;
        _scratchTenantMarkerStore = scratchTenantMarkerStore;
        _octoService = octoService;
        _distributionEventHubService = distributionEventHubService;
        _tenantLifecycleStore = tenantLifecycleStore;
        _tenantSetupRetryStore = tenantSetupRetryStore;
        _logger = logger;
        _capabilityStateReader = capabilityStateReader;
        _displayRuleRecomputeService = displayRuleRecomputeService;
    }

    private async Task<ITenantContext?> GetTenantContextAsync()
    {
        var tenantId = HttpContext.GetTenantId();
        if (string.IsNullOrEmpty(tenantId))
        {
            return null;
        }

        return await _octoService.SystemContext.TryFindTenantContextAsync(tenantId);
    }

    /// <summary>
    ///     Refuses to delete or detach a child tenant while Stream Data, Communication, Reporting or AI
    ///     Services is still enabled for it (AB#4255). Those capabilities own state outside the tenant
    ///     database — archives, adapters and pools, report storage, AI configuration — that the plain
    ///     metadata delete/detach would orphan. Returns the 409 to send, or null to proceed.
    /// </summary>
    /// <remarks>
    ///     Ordering matters. The read must run AFTER the ownership probe: it resolves the child and reads
    ///     its database, which for a tenant outside the caller's subtree would be an existence oracle
    ///     (AB#4763). On delete it must also run AFTER the Creating guard (resolving a half-built tenant
    ///     runs the CK auto-imports on it) and BEFORE the Deleting tombstone is written — a refused delete
    ///     must not leave a tombstone that blocks the tenant id for the settle window (AB#4829). A child
    ///     that vanished since the probe surfaces as <see cref="TenantException" /> with
    ///     <c>IsTenantNotFound</c>; any other read failure propagates, because an unreadable state is
    ///     never "disabled".
    /// </remarks>
    private async Task<IActionResult?> RefuseWhileCapabilitiesEnabledAsync(ITenantContext tenantContext,
        string childTenantId, string operation, string operationPastTense)
    {
        var enabled = await _capabilityStateReader.GetEnabledCapabilitiesAsync(tenantContext, childTenantId);
        if (enabled.Count == 0)
        {
            return null;
        }

        _logger.LogWarning("Rejected {Operation} of tenant '{TenantId}': capabilities still enabled: {Capabilities}",
            operation, childTenantId, string.Join(", ", enabled));

        return Conflict(new OperationFailedErrorDto(
            BuildCapabilityConflictMessage(childTenantId, operationPastTense, enabled)));
    }

    /// <summary>
    ///     Builds the message of the 409 a delete/detach answers while capabilities are still enabled.
    ///     Single line, ASCII only: the CLI prints the raw JSON body. Names only the enabled capabilities
    ///     and only their disable verbs; the octo-cli disable verbs act on the tenant of the active
    ///     context (there is no tenant argument), and the Studio has no toggle for AI Services.
    /// </summary>
    internal static string BuildCapabilityConflictMessage(string childTenantId, string operationPastTense,
        IReadOnlyList<TenantCapability> enabledCapabilities)
    {
        var names = string.Join(", ", enabledCapabilities.Select(c => c.DisplayName()));
        var verbs = string.Join(", ", enabledCapabilities.Select(GetDisableCommandName));
        var studioHint = enabledCapabilities.Any(c => c != TenantCapability.AiServices)
            ? $", or use Refinery Studio (General > Settings > Tenant Features) of tenant '{childTenantId}'"
            : string.Empty;

        return $"Tenant '{childTenantId}' cannot be {operationPastTense} while the following capabilities are " +
               $"still enabled: {names}. Disable them on tenant '{childTenantId}' first: run {verbs} with octo-cli " +
               $"in a context of that tenant (UseContext or --context){studioHint}. " +
               "If the tenant's data is still needed, create a backup with Dump before disabling.";
    }

    private static string GetDisableCommandName(TenantCapability capability)
    {
        return capability switch
        {
            TenantCapability.StreamData => "DisableStreamData",
            TenantCapability.Communication => "DisableCommunication",
            TenantCapability.Reporting => "DisableReporting",
            TenantCapability.AiServices => "DisableAi",
            _ => throw new ArgumentOutOfRangeException(nameof(capability), capability, null),
        };
    }

    // GET {tenantId}/v1/tenants
    /// <summary>
    ///     Returns all child tenants of the current tenant. Supplying paging parameters returns a
    ///     <see cref="PagedResult{T}" /> plus an <c>X-Pagination</c> header; omitting them returns the
    ///     plain list.
    /// </summary>
    [HttpGet]
    [Authorize(AssetRepositoryServiceConstants.TenantAssetApiReadOnlyPolicy)]
    [ProducesResponseType(typeof(IEnumerable<TenantDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(OperationFailedErrorDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(InternalServerErrorDto), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> Get([FromQuery] PagingParams? pagingParams)
    {
        try
        {
            var tenantContext = await GetTenantContextAsync();
            if (tenantContext == null)
            {
                return BadRequest(new OperationFailedErrorDto("TenantId is required"));
            }

            using var session = await tenantContext.GetAdminSessionAsync();
            session.StartTransaction();

            var result = await tenantContext.GetChildTenantsAsync(session, pagingParams?.Skip, pagingParams?.Take);
            var children = await CreateTenantDtosWithScratchAsync(result.Items);

            if (pagingParams != null)
            {
                var pagedResult = new PagedResult<TenantDto>(children,
                    pagingParams.Skip, pagingParams.Take, result.TotalCount);

                Response.Headers.Append("X-Pagination", pagedResult.GetHeader().ToJson());

                await session.CommitTransactionAsync();

                return Ok(pagedResult);
            }

            await session.CommitTransactionAsync();

            return Ok(children);
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new InternalServerErrorDto(ex.Message));
        }
    }

    // GET {tenantId}/v1/tenants/descendants
    /// <summary>
    ///     Returns EVERY descendant tenant of the current tenant — children, grandchildren
    ///     and so on — each entry carrying its <see cref="TenantDto.ParentTenantId" /> so the
    ///     caller sees the tree (AB#5151). The tree is established by WALKING the child
    ///     tenant contexts level by level rather than reading any single registry: the system
    ///     tenant's database doubles as the global registry and holds deeper descendants
    ///     too, so a flat registry read cannot distinguish children from grandchildren.
    ///     Deliberately a separate route (not a query flag on the child listing), so a
    ///     caller against an older service fails loudly with 404 instead of silently
    ///     receiving only the direct children.
    /// </summary>
    [HttpGet("descendants")]
    [Authorize(AssetRepositoryServiceConstants.TenantAssetApiReadOnlyPolicy)]
    [ProducesResponseType(typeof(IEnumerable<TenantDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(OperationFailedErrorDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(InternalServerErrorDto), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetDescendants()
    {
        try
        {
            var tenantId = HttpContext.GetTenantId();
            var tenantContext = await GetTenantContextAsync();
            if (tenantContext == null || string.IsNullOrEmpty(tenantId))
            {
                return BadRequest(new OperationFailedErrorDto("TenantId is required"));
            }

            var result = new List<TenantDto>();
            // Guards against registry cycles (a corrupted registry must degrade to a
            // partial listing, never to an endless walk) and against a tenant reachable
            // through two paths being listed twice.
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { tenantId };
            var queue = new Queue<(ITenantContext Context, string TenantId)>();
            queue.Enqueue((tenantContext, tenantId));

            while (queue.Count > 0)
            {
                var (context, parentId) = queue.Dequeue();

                using var session = await context.GetAdminSessionAsync();
                session.StartTransaction();
                var children = await context.GetDirectChildTenantsAsync(session);
                await session.CommitTransactionAsync();

                foreach (var child in children.Items)
                {
                    if (!visited.Add(child.TenantId))
                    {
                        continue;
                    }

                    var dto = await CreateTenantDtoWithScratchAsync(child);
                    dto.ParentTenantId = parentId;
                    result.Add(dto);

                    // A child whose context cannot be resolved (e.g. mid-creation or
                    // mid-delete) is listed but its subtree is not walked.
                    var childContext = await context.TryGetChildTenantContextAsync(child.TenantId);
                    if (childContext != null)
                    {
                        queue.Enqueue((childContext, child.TenantId));
                    }
                }
            }

            return Ok(result);
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new InternalServerErrorDto(ex.Message));
        }
    }

    // GET {tenantId}/v1/tenants/all
    /// <summary>
    ///     Returns every tenant registered on the installation, regardless of its logical parent.
    ///     Only answered on the system tenant; any other tenant receives 403.
    /// </summary>
    /// <remarks>
    ///     The plain tenants list returns DIRECT children only (AB#5025), so since the introduction of
    ///     nested tenant hierarchies it no longer describes the installation. Roll-out tooling that
    ///     enumerated child tenants of the system tenant silently skipped every sub-tenant and every
    ///     re-parented tenant (AB#5151, AB#5129). The system tenant's database doubles as the
    ///     platform-wide routing registry, so this endpoint can serve the full universe from there.
    ///     Restricted to the system tenant because the registry names every tenant of the
    ///     installation — on any other tenant that would be an existence oracle (AB#4763). The 403 is
    ///     deliberate (not a reason-free 404): it reveals nothing about other tenants and tells the
    ///     operator exactly what to do.
    /// </remarks>
    [HttpGet("all")]
    [Authorize(AssetRepositoryServiceConstants.TenantAssetApiReadOnlyPolicy)]
    [ProducesResponseType(typeof(IEnumerable<TenantDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(OperationFailedErrorDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(OperationFailedErrorDto), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(InternalServerErrorDto), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetAll([FromQuery] PagingParams? pagingParams)
    {
        try
        {
            var tenantId = HttpContext.GetTenantId();
            if (string.IsNullOrEmpty(tenantId))
            {
                return BadRequest(new OperationFailedErrorDto("TenantId is required"));
            }

            var systemContext = _octoService.SystemContext;
            if (tenantId.NormalizeString() != systemContext.TenantId)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new OperationFailedErrorDto(
                    "The installation-wide tenant registry is only available on the system tenant. " +
                    "Use a context of the system tenant, or query the direct children of this tenant instead."));
            }

            using var session = await systemContext.GetAdminSessionAsync();
            session.StartTransaction();

            var result = await systemContext.GetAllTenantsAsync(session, pagingParams?.Skip, pagingParams?.Take);

            if (pagingParams != null)
            {
                var pagedResult = new PagedResult<TenantDto>(result.Items.Select(CreateTenantDto),
                    pagingParams.Skip, pagingParams.Take, result.TotalCount);

                Response.Headers.Append("X-Pagination", pagedResult.GetHeader().ToJson());

                await session.CommitTransactionAsync();

                return Ok(pagedResult);
            }

            await session.CommitTransactionAsync();

            return Ok(result.Items.Select(CreateTenantDto));
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new InternalServerErrorDto(ex.Message));
        }
    }

    // GET {tenantId}/v1/tenants/self
    /// <summary>
    ///     Returns the current (own) tenant of the request, including its database name.
    /// </summary>
    /// <remarks>
    ///     A tenant's own <see cref="TenantDto.Database" /> is only resolvable server-side: the tenant
    ///     registry entry describing it lives in its parent's database (and in the system database),
    ///     never in its own, so neither the tenants list nor the runtime GraphQL surface of this tenant
    ///     can supply it. This endpoint exists so a tenant owner can back up and restore the tenant they
    ///     are currently in without access to the parent tenant.
    /// </remarks>
    [HttpGet("self")]
    [Authorize(AssetRepositoryServiceConstants.TenantAssetApiReadOnlyPolicy)]
    [ProducesResponseType(typeof(TenantDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(OperationFailedErrorDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(InternalServerErrorDto), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetSelf()
    {
        try
        {
            var tenantContext = await GetTenantContextAsync();
            if (tenantContext == null)
            {
                return BadRequest(new OperationFailedErrorDto("TenantId is required"));
            }

            var ownTenant = new TenantDto
            {
                TenantId = tenantContext.TenantId,
                Database = tenantContext.DatabaseName
            };

            return Ok(ownTenant);
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new InternalServerErrorDto(ex.Message));
        }
    }

    // GET {tenantId}/v1/tenants/{id}
    /// <summary>
    ///     Returns a child tenant by its tenant ID
    /// </summary>
    /// <param name="id">ID of the child tenant</param>
    [HttpGet("{id}")]
    [Authorize(AssetRepositoryServiceConstants.TenantAssetApiReadOnlyPolicy)]
    [ProducesResponseType(typeof(TenantDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(OperationFailedErrorDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(InternalServerErrorDto), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> Get([Required] string id)
    {
        try
        {
            var tenantContext = await GetTenantContextAsync();
            if (tenantContext == null)
            {
                return BadRequest(new OperationFailedErrorDto("TenantId is required"));
            }

            using var session = await tenantContext.GetAdminSessionAsync();
            session.StartTransaction();

            // Only a child the platform registry confirms; a stale or forged row of this tenant's own registry
            // answers like a missing tenant.
            var octoTenant = await tenantContext.TryGetChildTenantAsync(session, id);
            if (octoTenant == null)
            {
                return NotFound();
            }

            await session.CommitTransactionAsync();
            return Ok(await CreateTenantDtoWithScratchAsync(octoTenant));
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new InternalServerErrorDto(ex.Message));
        }
    }

    // POST: {tenantId}/v1/tenants?tenantId=abc&databaseName=xyz&blueprintId=MyBlueprint-1.0.0
    /// <summary>
    ///     Creates a new child tenant, optionally with a blueprint applied
    /// </summary>
    /// <param name="childTenantId">ID of the child tenant to create</param>
    /// <param name="databaseName">
    ///     Name of the database. Optional (AB#8797): without it the database is named after the tenant id, prefixed
    ///     with the instance's tenant-database prefix when one is configured (<c>System:TenantDatabasePrefix</c>,
    ///     <see cref="TenantDatabaseNames.DeriveDefault" />). With a prefix configured, an explicit name that does not
    ///     start with it is refused with the generic conflict (<c>409</c>).
    /// </param>
    /// <param name="blueprintId">
    ///     Optional catalog blueprint to apply. An unknown blueprint is refused (400) before anything is created. The
    ///     tenant is committed first; the blueprint is applied once the platform's base blueprints are installed in it
    ///     (<see cref="CreateTimeBlueprintOptions" />, default the identity seed, waited for up to 30 s), so its role
    ///     assignments find their roles. When they do not arrive in time (503) or the apply fails (400), the tenant this
    ///     request created is deleted again.
    /// </param>
    /// <param name="scratch">
    ///     Opt-in (AB#7192): create the tenant as a scratch tenant. Only a client-credentials token of this tenant with the
    ///     role <c>TenantManagement</c> is accepted (<c>403</c> otherwise). The tenant records the creating client and
    ///     identity makes that client's mirror administrator (<c>TenantOwners</c>) of the new tenant, so an agent can work in
    ///     it and clean it up without a human login. The client has to be flagged <c>AutoProvisionInChildTenants</c>, or it
    ///     has no mirror in the child and gets nothing. Without the flag nothing changes.
    /// </param>
    [HttpPost]
    [Authorize(AssetRepositoryServiceConstants.TenantAdministrationPolicy)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(OperationFailedErrorDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ForbiddenErrorDto), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(OperationFailedErrorDto), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(InternalServerErrorDto), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> Post(
        [Required] string childTenantId,
        string? databaseName = null,
        string? blueprintId = null,
        bool scratch = false)
    {
        if (string.IsNullOrWhiteSpace(databaseName))
        {
            databaseName = TenantDatabaseNames.DeriveDefault(_systemConfiguration.Value.TenantDatabasePrefix,
                childTenantId);
        }

        // AB#7192: the marker is written BEFORE the tenant exists (identity sets a tenant up the moment it is created and
        // must find it then) and removed again when the create fails. Never touches the marker of a tenant that exists.
        var markerWritten = false;
        ScratchTenantMarker? writtenMarker = null;
        var created = false;
        var normalizedChildTenantId = childTenantId.NormalizeString();
        try
        {
            var tenantContext = await GetTenantContextAsync();
            if (tenantContext == null)
            {
                return BadRequest(new OperationFailedErrorDto("TenantId is required"));
            }

            ScratchTenantMarker? scratchMarker = null;
            if (scratch)
            {
                var refusal = ScratchTenantMarker.TryCreateForCaller(User, tenantContext.TenantId, out scratchMarker);
                if (refusal != null)
                {
                    _logger.LogWarning("Refused scratch creation of tenant '{TenantId}' in '{ParentTenantId}': {Reason}",
                        normalizedChildTenantId, tenantContext.TenantId, refusal);
                    return StatusCode(StatusCodes.Status403Forbidden, new ForbiddenErrorDto(refusal));
                }
            }

            // Serialize against an in-flight deletion: if the lifecycle store still records this tenant as
            // Deleting, its database drop has not finished yet. Surface a 409 instead of letting the
            // create proceed and fail later on "database already exists" (AB#4348 Phase 3).
            // The body is the engine's generic tenant-id conflict, reused verbatim so the two cannot
            // drift apart: the lifecycle store is platform-global and this endpoint takes any tenant id,
            // so a distinguishable "deletion in progress" answer would let any caller probe the state of
            // tenants they cannot see (AB#4763). The real state is logged instead.
            var normalizedTenantId = childTenantId.NormalizeString();
            var existingLifecycle = await _tenantLifecycleStore.GetAsync(normalizedTenantId);
            if (existingLifecycle is { State: TenantLifecycleState.Deleting })
            {
                _logger.LogWarning(
                    "Rejected creation of tenant '{TenantId}' because its deletion is still in progress. " +
                    "The caller only sees a generic conflict message.", normalizedTenantId);

                return Conflict(new OperationFailedErrorDto(
                    TenantException.TenantIdNotAvailable(childTenantId).Message));
            }

            // The marker of an existing tenant is not ours to touch: a create of a taken id answers the engine's
            // generic conflict, and a stale marker of a tenant that is gone must not hand its creator the new one.
            var alreadyRegistered = await _octoService.SystemContext.IsTenantRegisteredAsync(normalizedChildTenantId);
            if (scratchMarker != null && alreadyRegistered)
            {
                return Conflict(new OperationFailedErrorDto(
                    TenantException.TenantIdNotAvailable(childTenantId).Message));
            }

            if (scratchMarker != null)
            {
                await _scratchTenantMarkerStore.SetAsync(normalizedChildTenantId, scratchMarker);
                markerWritten = true;
                writtenMarker = scratchMarker;
            }
            else if (!alreadyRegistered)
            {
                await _scratchTenantMarkerStore.DeleteAsync(normalizedChildTenantId);
            }

            // the blueprint is applied only after the tenant is committed and the platform's base blueprints
            // (identity roles) are installed - identity hears of the tenant only after the commit, so a blueprint applied
            // inside the create transaction found none of the roles it assigns. An unknown blueprint is refused before
            // anything is created.
            BlueprintId? bpId = null;
            if (!string.IsNullOrEmpty(blueprintId))
            {
                bpId = new BlueprintId(blueprintId);
                if (!await _createTimeBlueprintApplier.ExistsAsync(bpId))
                {
                    return BadRequest(new OperationFailedErrorDto(
                        $"Blueprint application failed: blueprint '{bpId.FullName}' was not found in the registered " +
                        "catalogs; no tenant was created."));
                }
            }

            using var session = await tenantContext.GetAdminSessionAsync();
            session.StartTransaction();

            try
            {
                await tenantContext.CreateChildTenantAsync(session, databaseName, childTenantId);
                await session.CommitTransactionAsync();
            }
            catch
            {
                // Abort so the octosystem tenant entries inserted in this transaction are rolled
                // back (AB#1958). The engine rolls back the tenant database/user only when it
                // created them itself, and writes the failure to the event log — a create rejected
                // because the name was already taken leaves the existing database untouched
                // (AB#4762).
                try
                {
                    await session.AbortTransactionAsync();
                }
                catch
                {
                    // The driver may have already aborted the transaction - ignore.
                }

                throw;
            }

            created = true;
            if (bpId != null)
            {
                var (refusal, tenantKept) = await ApplyCreateTimeBlueprintAsync(tenantContext, childTenantId,
                    normalizedChildTenantId, bpId);
                if (refusal != null)
                {
                    // The tenant this request created is removed again (never one that existed before: a taken id
                    // failed the create above), and its marker goes with it - unless the removal failed and the
                    // tenant is still there.
                    created = tenantKept;
                    return refusal;
                }
            }

            return NoContent();
        }
        catch (TenantException e) when (e.IsConflict)
        {
            // Tenant or its database already exists. For the database case this is often a previous
            // deletion still completing its async drop (or an orphaned database) rather than a genuine
            // clash — surface it as a retryable 409 with an actionable message instead of a 400 that
            // reads like a permanent name conflict (AB#4348).
            return Conflict(new OperationFailedErrorDto(e.Message));
        }
        catch (PersistenceException e)
        {
            return BadRequest(new OperationFailedErrorDto(e.Message));
        }
        catch (ArgumentException e)
        {
            return BadRequest(new OperationFailedErrorDto(e.Message));
        }
        catch (InvalidOperationException e)
        {
            return BadRequest(new OperationFailedErrorDto(e.Message));
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new InternalServerErrorDto(ex.Message));
        }
        finally
        {
            if (markerWritten && !created && writtenMarker != null)
            {
                await RemoveMarkerOfFailedCreateAsync(normalizedChildTenantId, writtenMarker);
            }
        }
    }

    /// <summary>
    ///     The blueprint step of a create, after the tenant is committed. Waits until the platform's base blueprints are
    ///     installed in the new tenant (bounded, <see cref="CreateTimeBlueprintOptions" />), then applies the blueprint.
    ///     When the base blueprints do not arrive in time (503) or the wait or the apply fails (400), the tenant this
    ///     request created is deleted again, so no half-set-up tenant is left behind. Returns no refusal on success;
    ///     <c>TenantKept</c> is true when the tenant still exists (success, or a roll-back that failed).
    /// </summary>
    private async Task<(IActionResult? Refusal, bool TenantKept)> ApplyCreateTimeBlueprintAsync(
        ITenantContext tenantContext, string childTenantId, string normalizedChildTenantId, BlueprintId blueprintId)
    {
        // The request's own token is not used: a client that gives up (ingress timeout) must not leave the tenant
        // between the steps. Every wait is bounded by the options.
        string failure;
        try
        {
            var missing = await _createTimeBlueprintApplier.WaitForBaseBlueprintsAsync(normalizedChildTenantId,
                CancellationToken.None);
            if (missing.Count > 0)
            {
                var (removed, removal) =
                    await RollBackCreatedTenantAsync(tenantContext, childTenantId, normalizedChildTenantId);
                return (StatusCode(StatusCodes.Status503ServiceUnavailable, new ServiceUnavailableErrorDto(
                    $"Blueprint application failed: the platform has not set up tenant '{childTenantId}' in time " +
                    $"(not installed yet: {string.Join(", ", missing)}), so blueprint '{blueprintId.FullName}' was " +
                    $"not applied. {removal} Retry the create in a few minutes.")), !removed);
            }

            var result = await _createTimeBlueprintApplier.ApplyAsync(normalizedChildTenantId, blueprintId,
                CancellationToken.None);
            if (result.IsSuccess)
            {
                _logger.LogInformation(
                    "Blueprint {BlueprintId} applied to new tenant '{TenantId}': {EntitiesCreated} entities created",
                    blueprintId, normalizedChildTenantId, result.EntitiesCreated);
                return (null, true);
            }

            var messages = result.OperationResult?.Messages?
                .Where(m => m.MessageLevel >= MessageLevel.Error)
                .Select(m => m.MessageText).ToList() ?? [];
            failure = messages.Count > 0 ? string.Join(", ", messages) : "the blueprint service reported a failure";
        }
        catch (Exception e)
        {
            // A failed read of the installed blueprints or a failed apply: the tenant goes, as for every other failure.
            _logger.LogError(e, "The blueprint step of new tenant '{TenantId}' failed ({BlueprintId})",
                normalizedChildTenantId, blueprintId);
            failure = e.Message;
        }

        var (rolledBack, rollBackText) =
            await RollBackCreatedTenantAsync(tenantContext, childTenantId, normalizedChildTenantId);
        return (BadRequest(new OperationFailedErrorDto($"Blueprint application failed: {failure}. {rollBackText}")),
            !rolledBack);
    }

    /// <summary>
    ///     Deletes the tenant this request created (its create succeeded in this request) after its blueprint step
    ///     failed, and says what happened in one sentence for the error message. The capability and lifecycle guards of
    ///     <see cref="Delete" /> do not apply: the tenant is the caller's own, seconds old, and the services that set it
    ///     up right now stop at the tombstone. <c>Removed</c> is false when the delete failed and the tenant is left.
    /// </summary>
    private async Task<(bool Removed, string Text)> RollBackCreatedTenantAsync(ITenantContext tenantContext,
        string childTenantId, string normalizedChildTenantId)
    {
        try
        {
            var dropPending = await DeleteChildTenantCoreAsync(tenantContext, childTenantId, normalizedChildTenantId,
                overrideForeignOwnership: false);
            _logger.LogWarning("Rolled back the create of tenant '{TenantId}' after its blueprint step failed{Pending}",
                normalizedChildTenantId, dropPending != null ? " (database drop pending)" : string.Empty);
            return (true, $"The tenant '{childTenantId}' was removed again; its id is free once the deletion has " +
                          "settled (about two minutes).");
        }
        catch (Exception e)
        {
            _logger.LogError(e, "The create of tenant '{TenantId}' could not be rolled back after its blueprint step " +
                                "failed; the tenant is left without the blueprint", normalizedChildTenantId);
            return (false, $"The tenant '{childTenantId}' could not be removed again ({e.Message}); delete it " +
                           "before you retry.");
        }
    }

    /// <summary>503 body: the platform did not finish a step the request depends on in time.</summary>
    private sealed class ServiceUnavailableErrorDto(string message)
        : ApiErrorDto(System.Net.HttpStatusCode.ServiceUnavailable, nameof(System.Net.HttpStatusCode.ServiceUnavailable),
            message);

    // POST: {tenantId}/v1/tenants/attach?childTenantId=abc&databaseName=xyz
    /// <summary>
    ///     Attaches an existing database as a child tenant
    /// </summary>
    /// <param name="childTenantId">ID of the child tenant</param>
    /// <param name="databaseName">Name of the database (must exist)</param>
    [HttpPost("attach")]
    [Authorize(AssetRepositoryServiceConstants.TenantAdministrationPolicy)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(OperationFailedErrorDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(OperationFailedErrorDto), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(InternalServerErrorDto), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> Attach([Required] string childTenantId, [Required] string databaseName)
    {
        try
        {
            var tenantContext = await GetTenantContextAsync();
            if (tenantContext == null)
            {
                return BadRequest(new OperationFailedErrorDto("TenantId is required"));
            }

            // Same Deleting guard as Post (AB#4829): during the delete's settle window the tenant id
            // is tombstoned. An attach that slipped in here registered a tenant whose live tombstone
            // made every service's setup skip silently — and nothing requeued that setup once the
            // sweep later removed the tombstone. The reply reuses the engine's generic tenant-id
            // conflict for the same no-existence-oracle reason as Post (AB#4763).
            var normalizedChildTenantId = childTenantId.NormalizeString();
            var attachLifecycle = await _tenantLifecycleStore.GetAsync(normalizedChildTenantId);
            if (attachLifecycle is { State: TenantLifecycleState.Deleting })
            {
                _logger.LogWarning(
                    "Rejected attach of tenant '{TenantId}' because its deletion is still settling. " +
                    "The caller only sees a generic conflict message.", normalizedChildTenantId);

                return Conflict(new OperationFailedErrorDto(
                    TenantException.TenantIdNotAvailable(childTenantId).Message));
            }

            // AB#7192: an attach never makes a scratch tenant. A marker left behind by a tenant of this id that is gone
            // is dropped, so its creator does not get the attached tenant.
            if (!await _octoService.SystemContext.IsTenantRegisteredAsync(normalizedChildTenantId))
            {
                await _scratchTenantMarkerStore.DeleteAsync(normalizedChildTenantId);
            }

            using var session = await tenantContext.GetAdminSessionAsync();
            session.StartTransaction();

            await tenantContext.AttachChildTenantAsync(session, databaseName, childTenantId);
            await session.CommitTransactionAsync();
            return NoContent();
        }
        catch (TenantException e) when (e.IsConflict)
        {
            // Same mapping as Post: attach shares both namespaces with create, so an identical
            // condition must not answer with a different status code (AB#4763).
            return Conflict(new OperationFailedErrorDto(e.Message));
        }
        catch (PersistenceException e)
        {
            return BadRequest(new OperationFailedErrorDto(e.Message));
        }
        catch (ArgumentException e)
        {
            // The namespace gate rejects a format-invalid tenant id or database name with an
            // ArgumentException before any conflict check. Same mapping as Post — without this
            // branch the identical invalid input answered 400 on create but 500 on attach.
            return BadRequest(new OperationFailedErrorDto(e.Message));
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new InternalServerErrorDto(ex.Message));
        }
    }

    // POST: {tenantId}/v1/tenants/detach?childTenantId=abc
    /// <summary>
    ///     Detaches a child tenant (keeps the database)
    /// </summary>
    /// <param name="childTenantId">ID of the child tenant</param>
    [HttpPost("detach")]
    [Authorize(AssetRepositoryServiceConstants.TenantAdministrationPolicy)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(OperationFailedErrorDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(OperationFailedErrorDto), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(InternalServerErrorDto), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> Detach([Required] string childTenantId)
    {
        try
        {
            var tenantContext = await GetTenantContextAsync();
            if (tenantContext == null)
            {
                return BadRequest(new OperationFailedErrorDto("TenantId is required"));
            }

            // Same ownership probe as Delete (AB#4763): a tenant outside the caller's subtree answers a
            // reason-free 404. Before AB#4255 the engine's "does not exist" surfaced here as a 400 naming
            // the tenant, and the capability read below must never run for a foreign tenant.
            using (var probeSession = await tenantContext.GetAdminSessionAsync())
            {
                probeSession.StartTransaction();
                var isChild = await tenantContext.IsChildTenantExistingAsync(probeSession, childTenantId);
                await probeSession.CommitTransactionAsync();

                if (!isChild)
                {
                    return NotFound();
                }
            }

            // AB#4255: a detached tenant keeps its database but loses its registry entry, so adapters,
            // pools and archives it still owns would be orphaned exactly as on delete.
            var capabilityConflict =
                await RefuseWhileCapabilitiesEnabledAsync(tenantContext, childTenantId, "detach", "detached");
            if (capabilityConflict != null)
            {
                return capabilityConflict;
            }

            using var session = await tenantContext.GetAdminSessionAsync();
            session.StartTransaction();

            await tenantContext.DetachChildTenantAsync(session, childTenantId);
            await session.CommitTransactionAsync();
            await RemoveScratchMarkerAsync(childTenantId.NormalizeString());
            return NoContent();
        }
        catch (TenantException e) when (e.IsConflict)
        {
            // TenantException derives from PersistenceException, so the branch below used to swallow a
            // conflict into a 400 — the same defect Attach had (AB#4763).
            return Conflict(new OperationFailedErrorDto(e.Message));
        }
        catch (TenantException e) when (e.IsTenantNotFound)
        {
            // The child vanished between the ownership probe and the detach (concurrent delete).
            return NotFound();
        }
        catch (PersistenceException e)
        {
            return BadRequest(new OperationFailedErrorDto(e.Message));
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new InternalServerErrorDto(ex.Message));
        }
    }

    // POST: {tenantId}/v1/tenants/move?childTenantId=abc&newParentTenantId=def&dryRun=false
    /// <summary>
    ///     Moves a tenant under another parent tenant, keeping all its data
    /// </summary>
    /// <remarks>
    ///     The calling tenant (the route's) must administer both the tenant's current parent and the new parent: each is
    ///     the calling tenant itself or one of its registered children; the system tenant administers every tenant. The
    ///     platform registry row of the tenant, the old parent's child row and the new parent's child row change in one
    ///     transaction; the tenant's database, capabilities, adapters and clients are not touched (no 409 while
    ///     capabilities are enabled). The move is refused (<c>409</c>,
    ///     <see cref="TenantMoveProblemCodes.MirroredClientsTracked" />) while a tenant that is an ancestor before the
    ///     move and not after it tracks client mirrors in the moved tenants; the problem details name every mirror
    ///     (<c>mirrors</c>), the admin unprovisions them in that tenant first. When those tracking rows cannot be read the
    ///     move is refused as well (<c>500</c>, <see cref="TenantMoveProblemCodes.Failed" />). The answer lists the
    ///     identity providers and mirrored clients of the moved tenants that name a former ancestor, with the effect per
    ///     item; the move does not change them. With <c>dryRun=true</c> nothing is written and the answer lists the
    ///     blocking mirrors in <c>trackedMirrors</c>. Refusals answer problem details with a <c>code</c>
    ///     (<see cref="TenantMoveProblemCodes" />), the <c>message</c> and the <c>step</c>; nothing is changed.
    /// </remarks>
    /// <param name="childTenantId">The tenant to move</param>
    /// <param name="newParentTenantId">The new parent (the system tenant id makes it top-level)</param>
    /// <param name="dryRun">When true, returns the plan without writing</param>
    [HttpPost("move")]
    [Authorize(AssetRepositoryServiceConstants.TenantAdministrationPolicy)]
    [ProducesResponseType(typeof(TenantMoveResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> Move([Required] string childTenantId, [Required] string newParentTenantId,
        bool dryRun = false)
    {
        var tenantContext = await GetTenantContextAsync();
        if (tenantContext == null)
        {
            return BadRequest(new OperationFailedErrorDto("TenantId is required"));
        }

        try
        {
            // Every check of the engine runs first (reach of the calling tenant included), so the scratch check below
            // reveals nothing about a tenant the caller does not administer.
            var plan = await tenantContext.MoveChildTenantAsync(childTenantId, newParentTenantId, dryRun: true);

            // The scratch record is honoured only while it names the tenant's actual parent; a move would
            // orphan the creator's TenantOwners grant.
            var scratchMarker = await _scratchTenantMarkerStore.GetAsync(plan.TenantId);
            if (scratchMarker != null && string.Equals(scratchMarker.ParentTenantId.Trim(), plan.OldParentTenantId,
                    StringComparison.OrdinalIgnoreCase))
            {
                return TenantMoveReport.CreateProblemResult(TenantMoveErrorCodes.ScratchTenant, TenantMoveSteps.Check,
                    $"Tenant '{plan.TenantId}' is a scratch tenant of '{plan.OldParentTenantId}'; moving it would orphan " +
                    "the TenantOwners grant of the client that created it. Delete it and create a new tenant under " +
                    $"'{plan.NewParentTenantId}' instead. Nothing was changed.");
            }

            // A former ancestor that still tracks client mirrors in the moved tenants would keep its
            // access (identity's reconciliation has no subtree check), so the move is refused before any write. Unreadable
            // tracking rows refuse it too (fail-closed).
            var ckCacheService = HttpContext.RequestServices?.GetService<ICkCacheService>();
            IReadOnlyList<TenantMoveTrackedMirrorDto> trackedMirrors;
            try
            {
                trackedMirrors = await TenantMoveReport.FindTrackedMirrorsAsync(_octoService.SystemContext,
                    ckCacheService, plan.FormerAncestors, plan.MovedTenantIds);
            }
            catch (TenantMoveMirrorCheckException e)
            {
                _logger.LogError(e, "Move of tenant '{TenantId}' under '{NewParentTenantId}' refused: the client mirrors " +
                                    "tracked by former ancestor '{AncestorTenantId}' could not be read",
                    plan.TenantId, plan.NewParentTenantId, e.TenantId);
                return TenantMoveReport.CreateProblemResult(TenantMoveErrorCodes.Failed, TenantMoveSteps.Check,
                    $"The client mirrors that former ancestor '{e.TenantId}' tracks could not be read, so the move of " +
                    $"tenant '{plan.TenantId}' is refused until they can be checked. Nothing was changed.");
            }

            if (trackedMirrors.Count > 0 && !dryRun)
            {
                return TenantMoveReport.CreateMirroredClientsRefusal(plan, trackedMirrors);
            }

            if (!dryRun)
            {
                plan = await tenantContext.MoveChildTenantAsync(childTenantId, newParentTenantId, dryRun: false);
            }

            return Ok(await TenantMoveReport.BuildAsync(_octoService.SystemContext, ckCacheService, plan,
                trackedMirrors, _logger));
        }
        catch (TenantMoveException e)
        {
            if (TenantMoveReport.StatusOf(e.Code) >= StatusCodes.Status500InternalServerError)
            {
                _logger.LogError(e, "Move of tenant '{TenantId}' under '{NewParentTenantId}' failed ({Code}, step {Step})",
                    childTenantId, newParentTenantId, e.Code, e.Step);
            }

            return TenantMoveReport.CreateProblemResult(e.Code, e.Step, e.Message);
        }
        catch (ArgumentException e)
        {
            return BadRequest(new OperationFailedErrorDto(e.Message));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Move of tenant '{TenantId}' under '{NewParentTenantId}' failed unexpectedly",
                childTenantId, newParentTenantId);
            return StatusCode(StatusCodes.Status500InternalServerError, new InternalServerErrorDto(ex.Message));
        }
    }

    // PUT: {tenantId}/v1/tenants/clear?childTenantId=abc
    /// <summary>
    ///     Clears the content of a child tenant
    /// </summary>
    /// <param name="childTenantId">ID of the child tenant</param>
    [HttpPut("clear")]
    [Authorize(AssetRepositoryServiceConstants.TenantAdministrationPolicy)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(OperationFailedErrorDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(OperationFailedErrorDto), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(InternalServerErrorDto), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> Clear([Required] string childTenantId)
    {
        try
        {
            var tenantContext = await GetTenantContextAsync();
            if (tenantContext == null)
            {
                return BadRequest(new OperationFailedErrorDto("TenantId is required"));
            }

            using var session = await tenantContext.GetAdminSessionAsync();
            session.StartTransaction();

            await tenantContext.ClearChildTenantAsync(session, childTenantId);
            await session.CommitTransactionAsync();
            return Ok();
        }
        catch (TenantException e) when (e.IsConflict)
        {
            // AB#8807: the engine refuses to clear a database another OctoMesh instance owns or registers with
            // the uniform conflict of AB#4763 - the same 409 as Delete, Attach and Detach, not a 400.
            return Conflict(new OperationFailedErrorDto(e.Message));
        }
        catch (TenantException e)
        {
            return BadRequest(new OperationFailedErrorDto(e.Message));
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new InternalServerErrorDto(ex.Message));
        }
    }

    // PUT: {tenantId}/v1/tenants/clearCache?childTenantId=abc
    /// <summary>
    ///     Clears the caches of a child tenant
    /// </summary>
    /// <param name="childTenantId">ID of the child tenant</param>
    [HttpPut("clearCache")]
    [Authorize(AssetRepositoryServiceConstants.TenantAdministrationPolicy)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(OperationFailedErrorDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(InternalServerErrorDto), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> ClearCache([Required] string childTenantId)
    {
        try
        {
            var tenantContext = await GetTenantContextAsync();
            if (tenantContext == null)
            {
                return BadRequest(new OperationFailedErrorDto("TenantId is required"));
            }

            // The update events reach every service of the platform: only for the caller's own tenant, a confirmed
            // child, or (system tenant) any tenant.
            if (!await IsOwnTenantOrConfirmedChildAsync(tenantContext, childTenantId))
            {
                return NotFound();
            }

            var correlationId = Guid.NewGuid();
            await _distributionEventHubService.PublishAsync(
                new PreUpdateTenant(childTenantId, correlationId, DateTime.Now));
            await Task.Delay(2000);
            await _distributionEventHubService.PublishAsync(
                new PosUpdateTenant(childTenantId, correlationId, DateTime.Now));

            return Ok("Cache cleared");
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new InternalServerErrorDto(ex.Message));
        }
    }

    // PUT: {tenantId}/v1/tenants/recomputeDisplayNames?childTenantId=abc&ckTypeId=Model/Type
    /// <summary>
    ///     Recomputes the engine-computed display fields (rtDisplayName / rtDisplayDescription) of the
    ///     tenant itself or one of its child tenants (AB#5945). Enqueues durable, idempotent display-rule
    ///     sweep tasks that the sweep background service processes asynchronously; only entities whose
    ///     stored value differs from the rule's result are written.
    /// </summary>
    /// <param name="childTenantId">ID of the tenant to repair (the calling tenant or one of its descendants)</param>
    /// <param name="ckTypeId">Optional CK type id to restrict the recompute to; all rule-bearing types when omitted</param>
    /// <returns>The enqueued sweep keys (fully versioned CK type ids)</returns>
    [HttpPut("recomputeDisplayNames")]
    [Authorize(AssetRepositoryServiceConstants.TenantAdministrationPolicy)]
    [ProducesResponseType(typeof(IReadOnlyList<string>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(OperationFailedErrorDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(InternalServerErrorDto), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> RecomputeDisplayNames([Required] string childTenantId,
        [FromQuery] string? ckTypeId = null)
    {
        try
        {
            var tenantContext = await GetTenantContextAsync();
            if (tenantContext == null)
            {
                return BadRequest(new OperationFailedErrorDto("TenantId is required"));
            }

            // Scope: the calling tenant itself or one of its descendants - never an unrelated tenant.
            var targetTenantId = childTenantId.NormalizeString();
            if (targetTenantId != tenantContext.TenantId &&
                await tenantContext.TryGetChildTenantContextAsync(targetTenantId) == null)
            {
                return NotFound();
            }

            var sweepKeys = await _displayRuleRecomputeService.EnqueueRecomputeAsync(targetTenantId, ckTypeId,
                HttpContext.RequestAborted);
            return Ok(sweepKeys);
        }
        catch (ArgumentException e)
        {
            return BadRequest(new OperationFailedErrorDto(e.Message));
        }
        catch (TenantException e)
        {
            return BadRequest(new OperationFailedErrorDto(e.Message));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Display name recompute for tenant '{ChildTenantId}' failed", childTenantId);
            return StatusCode(StatusCodes.Status500InternalServerError, new InternalServerErrorDto(ex.Message));
        }
    }

    // DELETE: {tenantId}/v1/tenants?childTenantId=abc
    /// <summary>
    ///     Deletes a child tenant
    /// </summary>
    /// <remarks>
    ///     A delete whose tenant database belongs to another OctoMesh instance on the same MongoDB server (its
    ///     ownership marker names another instance, or another instance's system database registers it) is refused
    ///     with the uniform 409 "Database name '...' is not available." before anything is deleted; the owner is in
    ///     the server log only (AB#8807, AB#4763).
    /// </remarks>
    /// <param name="childTenantId">ID of the child tenant</param>
    /// <param name="overrideForeignOwnership">
    ///     Deliberate administrator override of that refusal for a database that only carries the marker of another
    ///     instance (an orphaned marker: no other instance registers it): the delete drops it, and the service logs
    ///     the override as a warning naming the owner. Another instance's system database and a database another
    ///     instance still registers are never dropped. Default false.
    /// </param>
    [HttpDelete]
    [Authorize(AssetRepositoryServiceConstants.TenantAdministrationPolicy)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(OperationFailedErrorDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(OperationFailedErrorDto), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(InternalServerErrorDto), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> Delete([Required] string childTenantId,
        [FromQuery] bool overrideForeignOwnership = false)
    {
        var normalizedTenantId = childTenantId.NormalizeString();
        try
        {
            var tenantContext = await GetTenantContextAsync();
            if (tenantContext == null)
            {
                return BadRequest(new OperationFailedErrorDto("TenantId is required"));
            }

            // The row may be stale: the tenant was deleted elsewhere (e.g. from the system tenant), or its id now
            // belongs to a tenant under another parent. Then remove just that row of the caller's own registry and
            // stop: no lifecycle tombstone, no events, no database drop, no scratch-marker or retry cleanup. All of
            // those are keyed by the tenant id or the database name and would hit whatever tenant uses them today.
            // Checked BEFORE the platform-global lifecycle store, which for a reused id describes the other tenant.
            // It touches nothing but the caller's own registry, so it may run before the ownership probe.
            using (var staleSession = await tenantContext.GetAdminSessionAsync())
            {
                staleSession.StartTransaction();
                var removedStaleEntry = await tenantContext.RemoveStaleChildTenantEntryAsync(staleSession, childTenantId);
                await staleSession.CommitTransactionAsync();

                if (removedStaleEntry)
                {
                    _logger.LogWarning(
                        "Delete of tenant '{TenantId}' from '{ParentTenantId}' removed a stale child entry only; the " +
                        "tenant was not registered as its child any more", normalizedTenantId,
                        tenantContext.TenantId);
                    return Ok();
                }
            }

            // Establish that the tenant is ours BEFORE consulting the platform-global lifecycle store or writing
            // the tombstone. That store knows every tenant on the platform, so reading it first leaked the
            // provisioning state of tenants outside the caller's subtree (AB#4763); and a tombstone written for a
            // tenant that is not ours would let the settle sweep drop a database that no tenant claims. The
            // probe answers true only for a child the platform registry confirms - a row of the caller's own
            // registry alone (forged, or a tenant that lost its platform row and waits for the reconcile) is not
            // enough.
            using (var probeSession = await tenantContext.GetAdminSessionAsync())
            {
                probeSession.StartTransaction();
                var isChild = await tenantContext.IsChildTenantExistingAsync(probeSession, childTenantId);
                await probeSession.CommitTransactionAsync();

                if (!isChild)
                {
                    return NotFound();
                }
            }

            // Q2: refuse to delete a tenant that is still being created. The reconciler drives a stalled
            // Creating tenant to Active or Failed, at which point the operator can retry the delete
            // (AB#4348 Phase 3).
            var lifecycle = await _tenantLifecycleStore.GetAsync(normalizedTenantId);
            if (lifecycle is { State: TenantLifecycleState.Creating })
            {
                return Conflict(new OperationFailedErrorDto(
                    $"Tenant '{childTenantId}' is still being created. Retry the delete once it is active or failed."));
            }

            // Q3 (AB#4255): refuse while Stream Data, Communication, Reporting or AI Services is still
            // enabled. Ordered after the ownership probe and the Creating guard, and before the tombstone
            // below — see RefuseWhileCapabilitiesEnabledAsync for why each of the three matters.
            var capabilityConflict =
                await RefuseWhileCapabilitiesEnabledAsync(tenantContext, childTenantId, "delete", "deleted");
            if (capabilityConflict != null)
            {
                return capabilityConflict;
            }

            var dropPending = await DeleteChildTenantCoreAsync(tenantContext, childTenantId, normalizedTenantId,
                overrideForeignOwnership);
            if (dropPending != null)
            {
                // Uniform conflict text for the refusal itself; the reason is in the engine's log.
                return Conflict(new OperationFailedErrorDto(
                    $"{dropPending.Message} Tenant '{childTenantId}' was deleted, but its database was not dropped and is " +
                    "left untouched. The deletion stays pending until the database conflict is resolved; until " +
                    "then the tenant id cannot be used again."));
            }

            return Ok();
        }
        catch (TenantException e) when (e.IsConflict)
        {
            // AB#8807: the database belongs to another OctoMesh instance. The engine refused before the record
            // deletion, so the tenant is still fully registered and the settle sweep rolls the tombstone back.
            return Conflict(new OperationFailedErrorDto(e.Message));
        }
        catch (TenantException e)
        {
            // Any tombstone written above deliberately stays (AB#4829): the settle sweep arbitrates a
            // failed delete — it rolls the tombstone back when the tenant is still fully registered
            // (the delete died before its metadata commit) and completes the delete when the registry
            // entry is gone, including the re-drop of a half-deleted database. Until then a re-create
            // of the tenant id answers a retryable 409.
            return NotFound(e.Message);
        }
        catch (Exception ex)
        {
            // See the TenantException branch — the sweep arbitrates, the tombstone stays.
            return StatusCode(StatusCodes.Status500InternalServerError, new InternalServerErrorDto(ex.Message));
        }
    }



    /// <summary>
    ///     The delete of a child tenant the caller may delete (checked by the caller): durable tombstone, metadata deletion,
    ///     database drop, scratch marker and setup retries. Shared by <see cref="Delete" /> and
    ///     the roll-back of a create whose blueprint step failed. Returns the refusal of the database drop when
    ///     the database belongs to another instance by now (the tenant record is gone, the delete stays pending); null when
    ///     the tenant is deleted.
    /// </summary>
    private async Task<TenantException?> DeleteChildTenantCoreAsync(ITenantContext tenantContext, string childTenantId,
        string normalizedTenantId, bool overrideForeignOwnership)
    {
        // Mark the tenant as being deleted (durable tombstone) BEFORE dropping its database, so a
        // concurrent Create serializes against it and returns a retryable 409 instead of racing the
        // async drop.
        await _tenantLifecycleStore.MarkDeletingAsync(normalizedTenantId);

        using var session = await tenantContext.GetAdminSessionAsync();
        session.StartTransaction();

        // Two-phase delete: remove the tenant metadata records first and COMMIT them, then drop
        // the physical database. Dropping the database while the tenant record is still visible
        // to other sessions leaves a window in which a concurrent tenant-resolve re-creates the
        // database via CK-model auto-import (it still finds the committed record), resurrecting
        // the just-dropped database and poisoning an immediately following tenant Create
        // (e.g. re-running om_initialize_tenant). Committing the record deletion first makes the
        // subsequent resolve fail with "tenant does not exist", so the drop is final.
        // dropStreamData: this is the one caller that removes the tenant for good, so the CrateDB
        // tables of its archives go with the database. A restore over an existing tenant
        // only swaps the database and keeps them.
        var deletion = await tenantContext.DeleteChildTenantMetadataAsync(session, childTenantId,
            dropStreamData: true, overrideForeignOwnership: overrideForeignOwnership);

        // the tombstone holds the database name and the foreign marker the metadata guard granted the
        // ownership override for BEFORE the metadata deletion commits. A delete interrupted between that commit
        // and the drop is then finished by the settle sweep with the same decision - for exactly that marker: the
        // engine re-checks at every drop and refuses a database another instance re-created under the same name. Should the commit fail, the tenant stays registered and the sweep rolls the tombstone back.
        await _tenantLifecycleStore.EnsureDeletingAsync(normalizedTenantId, deletion.DatabaseName,
            deletion.CorrelationId, deletion.OverriddenForeignMarker);
        await session.CommitTransactionAsync();
        try
        {
            await tenantContext.DropTenantDatabaseAsync(deletion, childTenantId);
        }
        catch (TenantException e) when (e.IsDatabaseDropPending)
        {
            // the metadata deletion is committed, but the database belongs to another OctoMesh instance
            // by now, so the engine refused the drop and left the database untouched. The tenant record is gone;
            // the tombstone stays and the settle sweep retries the drop while it is pending.
            _logger.LogWarning(
                "Deleted the records of tenant '{TenantId}', but the drop of its database was refused; the delete " +
                "stays pending (tombstone) until the database conflict is resolved", normalizedTenantId);
            return e;
        }

        await RemoveScratchMarkerAsync(normalizedTenantId);

        // Take the tenant's pending setup retries with it. Otherwise every service's retry loop
        // keeps calling SetupAsync for a tenant that no longer exists, and that setup re-creates
        // the database as an empty CkModel+SysLock shell seconds after the drop. The
        // create path no longer reclaims such a shell, so the leftover would permanently block its
        // own database name behind a deliberately reason-free conflict.
        // Ordered BEFORE the tombstone removal below: the tombstone is what blocks a re-create of
        // this tenant id, so removing it first would open a window in which a re-created tenant
        // still had the old tenant's retry entries driving setup against it.
        try
        {
            var removedRetries = await _tenantSetupRetryStore.ClearAllForTenantAsync(normalizedTenantId);
            if (removedRetries > 0)
            {
                _logger.LogInformation(
                    "Removed {Count} pending setup-retry entries of deleted tenant '{TenantId}'",
                    removedRetries, normalizedTenantId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Deleted tenant '{TenantId}' but failed to clear its setup-retry entries; a background " +
                "retry may re-create its database as an orphan", normalizedTenantId);
        }

        // The tombstone deliberately STAYS: events and setups already in flight across
        // the platform can re-seed retry rows and resurrect the just-dropped database as an empty
        // shell for up to the settle period, and the create path never reclaims such
        // a leftover — it would permanently block its own database name. EnsureDeleting upserts the
        // tombstone (covering legacy tenants MarkDeleting skipped), records the database name the
        // sweep needs for a re-drop, and restamps the settle clock to start at the drop. The
        // reconciler's settle sweep then completes the delete (re-drop, retry-row clear, tombstone
        // removal) roughly 90–120 s later; until then a re-create of this tenant id answers a
        // retryable 409 via the Deleting guard above. Best-effort: the delete itself has already
        // happened, and MarkDeleting's tombstone still stands for the sweep.
        try
        {
            await _tenantLifecycleStore.EnsureDeletingAsync(normalizedTenantId, deletion.DatabaseName,
                deletion.CorrelationId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Deleted tenant '{TenantId}' but failed to restamp its settle tombstone; the sweep " +
                "completes with whatever the tombstone holds", normalizedTenantId);
        }

        return null;
    }

    // GET: {tenantId}/v1/tenants/lifecycle?childTenantId=abc
    /// <summary>
    ///     Returns the durable provisioning lifecycle state of a child tenant, or 404 when the tenant is
    ///     not a child of the current tenant or has no lifecycle record (e.g. a legacy tenant created
    ///     before lifecycle tracking) — AB#4348.
    /// </summary>
    /// <remarks>
    ///     The child check is what keeps the generic conflict messages on create and delete meaningful:
    ///     the lifecycle store is platform-global, so without it a caller could take the deliberately
    ///     reason-free "Tenant ID is already in use" and then read the colliding tenant's database name,
    ///     last error and lease owner from here (AB#4763). Mirrors the check in <see cref="Get(string)" />.
    /// </remarks>
    /// <param name="childTenantId">ID of the child tenant</param>
    [HttpGet("lifecycle")]
    [Authorize(AssetRepositoryServiceConstants.TenantAssetApiReadOnlyPolicy)]
    [ProducesResponseType(typeof(TenantLifecycleDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(OperationFailedErrorDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(InternalServerErrorDto), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetLifecycle([Required] string childTenantId)
    {
        try
        {
            var tenantContext = await GetTenantContextAsync();
            if (tenantContext == null)
            {
                return BadRequest(new OperationFailedErrorDto("TenantId is required"));
            }

            using (var session = await tenantContext.GetAdminSessionAsync())
            {
                session.StartTransaction();
                var isChild = await tenantContext.IsChildTenantExistingAsync(session, childTenantId);
                await session.CommitTransactionAsync();

                if (!isChild)
                {
                    return NotFound();
                }
            }

            var record = await _tenantLifecycleStore.GetAsync(childTenantId.NormalizeString());
            if (record == null)
            {
                return NotFound();
            }

            return Ok(CreateLifecycleDto(record));
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new InternalServerErrorDto(ex.Message));
        }
    }

    // POST: {tenantId}/v1/tenants/rerunSetup?childTenantId=abc
    /// <summary>
    ///     Operator safety valve: re-opens a tenant's provisioning (resets it to Creating, clears the
    ///     attempt budget / last error / lease) so the background reconciler drives it to completion.
    ///     Returns the updated lifecycle state, or 404 when the tenant has no lifecycle record (AB#4348) or is
    ///     neither the caller's own tenant nor a child the platform registry confirms (the system tenant may
    ///     re-open any tenant).
    /// </summary>
    /// <param name="childTenantId">ID of the child tenant</param>
    [HttpPost("rerunSetup")]
    [Authorize(AssetRepositoryServiceConstants.TenantAdministrationPolicy)]
    [ProducesResponseType(typeof(TenantLifecycleDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(InternalServerErrorDto), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> ReRunSetup([Required] string childTenantId)
    {
        try
        {
            var tenantContext = await GetTenantContextAsync();
            if (tenantContext == null)
            {
                return BadRequest(new OperationFailedErrorDto("TenantId is required"));
            }

            // The lifecycle store is platform-global: without this check an administrator of any tenant re-opened
            // the provisioning of any other tenant by its id. Anything outside the caller's reach answers like a
            // missing tenant.
            if (!await IsOwnTenantOrConfirmedChildAsync(tenantContext, childTenantId))
            {
                return NotFound();
            }

            var normalizedTenantId = childTenantId.NormalizeString();
            var record = await _tenantLifecycleStore.RequeueForReconcileAsync(normalizedTenantId);
            if (record == null)
            {
                return NotFound();
            }

            return Ok(CreateLifecycleDto(record));
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new InternalServerErrorDto(ex.Message));
        }
    }

    /// <summary>
    ///     True when the caller of <paramref name="tenantContext" /> may act on <paramref name="childTenantId" /> through
    ///     a platform-global store or event (lifecycle requeue, cache events): its own tenant, a child the platform
    ///     registry confirms (<see cref="ITenantContext.IsChildTenantExistingAsync" />), or any tenant when the caller is
    ///     the system tenant (the platform operator, also for a create that failed before its registry rows existed).
    /// </summary>
    private async Task<bool> IsOwnTenantOrConfirmedChildAsync(ITenantContext tenantContext, string childTenantId)
    {
        var normalizedTenantId = childTenantId.NormalizeString();
        var callerTenantId = tenantContext.TenantId.NormalizeString();
        if (normalizedTenantId == callerTenantId ||
            callerTenantId == _systemConfiguration.Value.SystemTenantId.NormalizeString())
        {
            return true;
        }

        using var probeSession = await tenantContext.GetAdminSessionAsync();
        probeSession.StartTransaction();
        var isChild = await tenantContext.IsChildTenantExistingAsync(probeSession, childTenantId);
        await probeSession.CommitTransactionAsync();
        return isChild;
    }

    private static TenantLifecycleDto CreateLifecycleDto(TenantLifecycleRecord record)
    {
        return new TenantLifecycleDto
        {
            TenantId = record.TenantId,
            DatabaseName = record.DatabaseName,
            State = record.State.ToString(),
            Phase = record.Phase.ToString(),
            AttemptCount = record.AttemptCount,
            LastError = record.LastError,
            CreatedUtc = record.CreatedUtc,
            LastTransitionUtc = record.LastTransitionUtc,
            LeaseOwner = record.LeaseOwner,
            LeaseUntil = record.LeaseUntil
        };
    }

    private static TenantDto CreateTenantDto(OctoTenant octoTenant)
    {
        return new TenantDto
        {
            TenantId = octoTenant.TenantId,
            Database = octoTenant.DatabaseName,
            ParentTenantId = octoTenant.ParentTenantId
        };
    }

    /// <summary>
    ///     The tenant as a DTO, with the scratch marker (AB#7192) when it is a scratch tenant. A marker that cannot be
    ///     read leaves the DTO plain: the marker is information here, never a reason to fail the listing.
    /// </summary>
    private async Task<TenantDto> CreateTenantDtoWithScratchAsync(OctoTenant octoTenant)
    {
        var dto = CreateTenantDto(octoTenant);
        try
        {
            var marker = await _scratchTenantMarkerStore.GetAsync(octoTenant.TenantId.NormalizeString());
            if (marker != null)
            {
                dto.IsScratch = true;
                dto.ScratchCreatorClientId = marker.CreatorClientId;
                dto.ScratchCreatedAtUtc = marker.CreatedAtUtc;
                dto.ScratchAccessRevoked = marker.RevokedAtUtc != null;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the scratch marker of tenant '{TenantId}'", octoTenant.TenantId);
        }

        return dto;
    }

    private async Task<List<TenantDto>> CreateTenantDtosWithScratchAsync(IEnumerable<OctoTenant> tenants)
    {
        var dtos = new List<TenantDto>();
        foreach (var tenant in tenants)
        {
            dtos.Add(await CreateTenantDtoWithScratchAsync(tenant));
        }

        return dtos;
    }

    /// <summary>
    ///     Takes back the marker of a create that failed: a compare-and-delete that removes the stored marker only when it is
    ///     exactly the one this request wrote (creator client and creation time). A parallel request that wrote its own
    ///     marker for the same tenant id, or a tenant that exists after all, keeps its marker, whether or not the id is
    ///     registered at that moment.
    /// </summary>
    private async Task RemoveMarkerOfFailedCreateAsync(string normalizedTenantId, ScratchTenantMarker writtenMarker)
    {
        try
        {
            await _scratchTenantMarkerStore.DeleteIfMatchesAsync(normalizedTenantId, writtenMarker);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Could not remove the scratch marker of tenant '{TenantId}' after a failed create; it is replaced by the " +
                "next create of that id", normalizedTenantId);
        }
    }

    /// <summary>
    ///     Removes the marker of a tenant that is gone (deleted, detached). Best-effort: the tenant is already gone, and a
    ///     marker that outlives it is ignored by identity (it only honours a marker whose parent is the tenant's actual
    ///     parent) and removed by the next create of that id.
    /// </summary>
    private async Task RemoveScratchMarkerAsync(string normalizedTenantId)
    {
        try
        {
            await _scratchTenantMarkerStore.DeleteAsync(normalizedTenantId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not remove the scratch marker of tenant '{TenantId}'", normalizedTenantId);
        }
    }
}
