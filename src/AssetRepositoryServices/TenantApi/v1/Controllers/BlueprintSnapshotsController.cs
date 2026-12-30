using System.ComponentModel.DataAnnotations;
using Asp.Versioning;
using Duende.IdentityModel;
using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.Blueprints;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.BlueprintBackup;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.Files;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects.ApiErrors;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.TenantApi.v1.Controllers;

/// <summary>
///     Read access to the values blueprint updates overwrote (<c>System/BlueprintBackup</c>). Read only: a snapshot is
///     written by an update and deleted by retention, uninstall or with the tenant, never by a client.
/// </summary>
/// <remarks>
///     The token must belong to the tenant of the route, also while the tenant gate of the service only logs. No answer
///     and no log line carries saved content except the values an authorized caller asked for.
/// </remarks>
[Authorize(AuthenticationSchemes = OidcConstants.AuthenticationSchemes.AuthorizationHeaderBearer)]
[Route("{tenantId:tenantId}/v{version:apiVersion}/blueprints/snapshots")]
[ApiController]
[ApiVersion("1.0")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class BlueprintSnapshotsController(
    IBlueprintSnapshotReader snapshots,
    ILogger<BlueprintSnapshotsController> logger) : ControllerBase
{
    /// <summary>The code of the 403 answer for a token of another tenant.</summary>
    internal const string TenantMismatchCode = "TenantMismatch";

    /// <summary>Largest page of entities.</summary>
    internal const int MaxTake = 1000;

    // GET {tenantId}/v1/blueprints/snapshots?blueprintName=
    /// <summary>
    ///     Lists the saved previous values of blueprint updates, newest first, without their entities.
    ///     <para>
    ///         Requires the data model management policy: scope <c>octo_api</c> and the tenant role
    ///         <c>DataModelManagement</c>.
    ///     </para>
    /// </summary>
    /// <param name="blueprintName">Optional name of one blueprint (without version)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    [HttpGet]
    [Authorize(AssetRepositoryServiceConstants.DataModelManagementPolicy)]
    [ProducesResponseType(typeof(IEnumerable<BlueprintSnapshotDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(OperationFailedErrorDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(InternalServerErrorDto), StatusCodes.Status500InternalServerError)]
    public Task<IActionResult> List([FromQuery] string? blueprintName = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(async tenantId => Ok(await snapshots.ListAsync(tenantId,
            string.IsNullOrWhiteSpace(blueprintName) ? null : blueprintName.Trim(),
            GraphQL.Helpers.GetSecurityContext(HttpContext.User), cancellationToken)));

    // GET {tenantId}/v1/blueprints/snapshots/{snapshotId}?skip=&take=
    /// <summary>
    ///     Shows one snapshot: per entity and attribute the value before the update and the value it wrote.
    ///     <para>
    ///         Secrets and other attributes no generic read returns are only named (<c>isWithheld</c>). Entities whose type
    ///         the caller may not read are only counted and identified; <c>isIncomplete</c> then is <c>true</c>.
    ///     </para>
    /// </summary>
    /// <param name="snapshotId">Id of the snapshot</param>
    /// <param name="skip">Entities to skip</param>
    /// <param name="take">Largest number of entities to return (at most 1000)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    [HttpGet("{snapshotId}")]
    [Authorize(AssetRepositoryServiceConstants.DataModelManagementPolicy)]
    [ProducesResponseType(typeof(BlueprintSnapshotDetailsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(OperationFailedErrorDto), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(OperationFailedErrorDto), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(InternalServerErrorDto), StatusCodes.Status500InternalServerError)]
    public Task<IActionResult> Get([Required] string snapshotId, [FromQuery] int skip = 0, [FromQuery] int take = 100,
        CancellationToken cancellationToken = default) =>
        RunAsync(async tenantId =>
        {
            if (skip < 0 || take is < 1 or > MaxTake)
            {
                return BadRequest(new OperationFailedErrorDto($"skip must not be negative and take must be 1 to {MaxTake}."));
            }

            var snapshot = OctoObjectId.TryParse(snapshotId, out _)
                ? await snapshots.GetAsync(tenantId, snapshotId, GraphQL.Helpers.GetSecurityContext(HttpContext.User), skip,
                    take, cancellationToken)
                : null;
            return snapshot == null
                ? NotFound(new OperationFailedErrorDto("The tenant has no blueprint snapshot with this id."))
                : Ok(snapshot);
        });

    private async Task<IActionResult> RunAsync(Func<string, Task<IActionResult>> read)
    {
        var tenantId = HttpContext.GetTenantId();
        if (string.IsNullOrEmpty(tenantId))
        {
            return BadRequest(new OperationFailedErrorDto("TenantId is required"));
        }

        if (FilesTenantGuard.FindMismatch(HttpContext.User, tenantId, includeServiceTokens: true) is { } mismatch)
        {
            logger.LogWarning(
                "Blueprint snapshots of tenant '{TenantId}' refused (403): the token of client '{ClientId}' was issued for tenant '{TokenTenantId}'",
                tenantId, mismatch.ClientId, mismatch.TokenTenantId);
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                message = $"Access is denied: the token was not issued for tenant '{tenantId}'. Sign in to the tenant.",
                code = TenantMismatchCode
            });
        }

        try
        {
            return await read(tenantId);
        }
        catch (Exception e) when (e is OperationCanceledException or TenantException ||
                                  RuntimeQueryTimeoutError.TryFind(e, out _))
        {
            // Answered by the pipeline: 404 for a missing tenant, 504 for the query time limit.
            throw;
        }
        catch (Exception e)
        {
            // The text of the exception may quote the content of the snapshot, so neither log nor answer carries it.
            logger.LogError("Reading blueprint snapshots of tenant '{TenantId}' failed: {ErrorType}{NewLine}{StackTrace}",
                tenantId, e.GetType().FullName, Environment.NewLine, e.StackTrace);
            return StatusCode(StatusCodes.Status500InternalServerError,
                new InternalServerErrorDto("The blueprint snapshots could not be read, see the service log."));
        }
    }
}
