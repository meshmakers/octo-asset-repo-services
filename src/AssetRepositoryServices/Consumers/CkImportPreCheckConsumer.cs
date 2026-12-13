using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.CkModelCatalog;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.CkImport;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.CkModelValidation;
using Meshmakers.Octo.Backend.AssetRepositoryServices.UpgradeGuard;
using Meshmakers.Octo.Common.DistributionEventHub.Consumers;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.Consumers;

/// <summary>
///     Answers <see cref="CkImportPreCheckRequest" /> (AB#10950): the bot service's CK import methods
///     (<c>System.Bot/TenantRepository.ImportCk-1</c>, <c>ImportFromCatalog-1</c>) ask for the pre-checks of the REST
///     endpoints <c>Models/ImportCk</c>, <c>ImportFromCatalog</c> and <c>ImportFromCatalogBatch</c>, run by the same
///     <see cref="ICkImportPreCheckService" />. An accepted answer carries the cache keys of exactly the judged models; the
///     bot queues the import only with them. The staged upload of a file import is only read here, never deleted (the
///     sender deletes it). The role checks (data model management, <c>forceBreakingUpdate</c>) are the sender's: the
///     method declares the roles of the REST endpoints.
/// </summary>
/// <remarks>
///     Safe under competing consumers: no state between messages; every replica reads the shared distributed cache and
///     catalogs and writes new cache keys only.
/// </remarks>
internal sealed class CkImportPreCheckConsumer(
    ICkImportPreCheckService preCheck,
    IDistributedCacheService distributedCache,
    ILogger<CkImportPreCheckConsumer> logger) : IDistributedConsumer<CkImportPreCheckRequest>
{
    /// <summary>
    ///     Endpoint options of this consumer. The bot service sends with the static <c>AddCommandClient</c> to the
    ///     classic address, so the shared consumer must serve that address
    ///     (<see cref="CommandConsumerOptions.MigratesLegacyCommand" />); as a plain shared consumer it declared a
    ///     durable exchange of the same name and every request failed with PRECONDITION_FAILED.
    /// </summary>
    internal static readonly CommandConsumerOptions EndpointOptions = new() { MigratesLegacyCommand = true };

    /// <summary>
    ///     Largest staged CK upload judged: the request body limit of <c>Models/ImportCk</c> (Kestrel's default, the
    ///     endpoint sets none), so the method accepts no bigger model file than REST does.
    /// </summary>
    public const long MaxStagedUploadBytes = 30_000_000;

    /// <summary>Most refusal details sent back.</summary>
    public const int MaxDetails = 50;

    private const string UnknownCaller = "bot method (caller not described)";

    /// <inheritdoc />
    public async Task ConsumeAsync(IDistributedContext<CkImportPreCheckRequest> context)
    {
        CkImportPreCheckResponse response;
        try
        {
            response = await CheckAsync(context.Message);
        }
        catch (InvalidOperationException invalid)
        {
            // The REST endpoints answer these with 400 and the message (an unreadable model file).
            response = CkImportPreCheckResponse.Refuse(CkImportPreCheckResponse.InvalidCode, invalid.Message);
        }

        if (!response.Accepted)
        {
            logger.LogInformation("CK import pre-check of tenant '{TenantId}' ({Kind}) refused: {Code}",
                context.Message.TenantId, context.Message.Kind, response.ErrorCode);
        }

        await context.RespondAsync(response);
    }

    internal async Task<CkImportPreCheckResponse> CheckAsync(CkImportPreCheckRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.TenantId))
        {
            return Invalid("TenantId is required");
        }

        var caller = string.IsNullOrWhiteSpace(request.CallerDescription) ? UnknownCaller : request.CallerDescription;
        return request.Kind switch
        {
            CkImportPreCheckKind.File => await CheckFileAsync(request, caller),
            CkImportPreCheckKind.Catalog => await CheckCatalogAsync(request, caller),
            _ => Invalid($"Unknown pre-check kind '{request.Kind}'")
        };
    }

    private async Task<CkImportPreCheckResponse> CheckFileAsync(CkImportPreCheckRequest request, string caller)
    {
        if (string.IsNullOrWhiteSpace(request.StagedCacheKey) || string.IsNullOrWhiteSpace(request.FileName))
        {
            return Invalid("StagedCacheKey and FileName are required");
        }

        // Read in the tenant's scope only: a key of another tenant is not found.
        var staged = await distributedCache.GetCacheStreamByIdAsync(request.TenantId, request.StagedCacheKey);
        if (staged == null)
        {
            return Invalid("The staged CK model upload was not found.");
        }

        byte[] upload;
        await using (staged.Stream)
        {
            upload = await ReadBoundedAsync(staged.Stream);
        }

        if (upload.Length == 0)
        {
            return Invalid("A CK model file is required.");
        }

        if (upload.LongLength > MaxStagedUploadBytes)
        {
            return Invalid($"The CK model file is larger than {MaxStagedUploadBytes} bytes.");
        }

        var contentType = string.IsNullOrWhiteSpace(request.ContentType) ? staged.ContentType : request.ContentType;
        var result = await preCheck.CheckFileAsync(request.TenantId, upload, request.FileName, contentType,
            request.ForceBreakingUpdate, caller, CancellationToken.None);
        return ToResponse(result, request.FileName);
    }

    private async Task<CkImportPreCheckResponse> CheckCatalogAsync(CkImportPreCheckRequest request, string caller)
    {
        var modelIds = request.ModelIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToList();
        if (string.IsNullOrWhiteSpace(request.CatalogName) || modelIds.Count == 0)
        {
            return Invalid("CatalogName and at least one ModelId are required");
        }

        // One model: the checks of Models/ImportFromCatalog; several: those of Models/ImportFromCatalogBatch.
        var result = modelIds.Count == 1
            ? await preCheck.CheckCatalogModelAsync(request.TenantId, request.CatalogName, modelIds[0],
                request.ForceBreakingUpdate, caller, CancellationToken.None)
            : await preCheck.CheckCatalogBatchAsync(request.TenantId, request.CatalogName, modelIds,
                request.ForceBreakingUpdate, caller, CancellationToken.None);
        return ToResponse(result, fileName: null);
    }

    /// <summary>Maps a pre-check result to the bus answer, with the messages of the REST problem details.</summary>
    internal static CkImportPreCheckResponse ToResponse(CkImportPreCheckResult result, string? fileName)
    {
        switch (result.Status)
        {
            case CkImportPreCheckStatus.Accepted:
                return CkImportPreCheckResponse.Accept(result.CacheKeys, result.ModelIds);
            case CkImportPreCheckStatus.CompileFailed:
                var findings = result.CompileFindings!;
                var refusedName = fileName ?? "the upload";
                return CkImportPreCheckResponse.RefuseCompileFailed(
                    CkModelCompileFailedError.CreateProblem(refusedName, findings).Detail!, refusedName,
                    findings.Errors.Select(ToContract).ToList(), findings.Warnings.Select(ToContract).ToList(),
                    findings.Errors.Take(MaxDetails).Select(e => $"[{e.MessageNumber}] {e.Message}").ToList());
            case CkImportPreCheckStatus.ServiceManaged:
                return CkImportPreCheckResponse.Refuse(CkImportPreCheckResponse.ServiceManagedCode,
                    DetailOf(ServiceManagedImportGuard.CreateResult(result.ServiceManagedModels)),
                    result.ServiceManagedModels.Take(MaxDetails).ToList());
            case CkImportPreCheckStatus.UpgradeBlocked:
                var message = fileName != null
                    ? DetailOf(CkUpgradeBlockedError.CreateFileImportResult(fileName, result.UpdateSet, result.Blockers))
                    : CkUpgradeBlockedError.CreateProblem(result.UpdateSet, result.Blockers).Detail!;
                return CkImportPreCheckResponse.RefuseUpgradeBlocked(message, result.UpdateSet,
                    result.Blockers.Select(ToContract).ToList(),
                    result.Blockers.Take(MaxDetails).Select(CkImportPreCheckService.DescribeBlocker).ToList());
            case CkImportPreCheckStatus.SystemIncompatible:
                return CkImportPreCheckResponse.Refuse(CkImportPreCheckResponse.SystemIncompatibleCode,
                    result.Message ?? "Import blocked");
            case CkImportPreCheckStatus.CatalogModelNotFound:
                return CkImportPreCheckResponse.Refuse(CkImportPreCheckResponse.CatalogModelNotFoundCode,
                    result.Message ?? "Catalog model not found");
            default:
                return Invalid(result.Message ?? "The CK import was refused.");
        }
    }

    /// <summary>
    ///     AB#10950: one compile finding with every member of the REST refusal's <c>errors</c>/<c>warnings</c>, so a
    ///     method caller prints the same list (all findings, as REST; only the short texts of <c>Details</c> are capped).
    /// </summary>
    internal static CkImportCompileFinding ToContract(CkModelValidationMessageDto finding) => new()
    {
        MessageNumber = finding.MessageNumber,
        Level = finding.Level,
        File = finding.File,
        ElementPath = finding.ElementPath,
        Message = finding.Message,
        Parameters = new Dictionary<string, string>(finding.Parameters)
    };

    /// <summary>
    ///     AB#10950: one blocker with every member of the REST refusal's <c>blockers</c>, so a method caller prints the
    ///     same list (all blockers, as REST; only the short texts of <c>Details</c> are capped).
    /// </summary>
    internal static CkImportUpgradeBlocker ToContract(CkUpgradeBlockerDto blocker) => new()
    {
        Dependent = blocker.Dependent,
        Update = blocker.Update,
        Kind = blocker.Kind,
        Subject = blocker.Subject,
        Code = blocker.Code,
        Message = blocker.Message,
        DependentIsInUpdateSet = blocker.DependentIsInUpdateSet,
        SuggestedDependentUpdate = blocker.SuggestedDependentUpdate,
        ResolveHint = blocker.ResolveHint
    };

    private static CkImportPreCheckResponse Invalid(string message) =>
        CkImportPreCheckResponse.Refuse(CkImportPreCheckResponse.InvalidCode, message);

    private static string DetailOf(ObjectResult result) => ((ProblemDetails)result.Value!).Detail!;

    /// <summary>Reads at most one byte more than <see cref="MaxStagedUploadBytes" />, so an oversized upload is never held whole.</summary>
    private static async Task<byte[]> ReadBoundedAsync(Stream stream)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxStagedUploadBytes)
            {
                break;
            }
        }

        return buffer.ToArray();
    }
}
