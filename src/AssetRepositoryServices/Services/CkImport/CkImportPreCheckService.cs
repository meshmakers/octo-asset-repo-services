using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.CkModelCatalog;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.CkModelValidation;
using Meshmakers.Octo.Backend.AssetRepositoryServices.UpgradeGuard;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Serialization;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Microsoft.Extensions.Logging;
using CkCompiledModelRoot = Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects.CkCompiledModelRoot;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.Services.CkImport;

/// <summary>Outcome kinds of a CK import pre-check.</summary>
public enum CkImportPreCheckStatus
{
    /// <summary>The import may be queued with <see cref="CkImportPreCheckResult.CacheKeys" />.</summary>
    Accepted,

    /// <summary>A source draft does not compile.</summary>
    CompileFailed,

    /// <summary>A service-managed model (<c>System</c>, <c>System.*</c>) is part of the import.</summary>
    ServiceManaged,

    /// <summary>The import would break installed models and is not forced.</summary>
    UpgradeBlocked,

    /// <summary>A model needs a System version the tenant does not have.</summary>
    SystemIncompatible,

    /// <summary>A catalog model was not found.</summary>
    CatalogModelNotFound,

    /// <summary>The catalog lookup reported errors, or nothing was left to import.</summary>
    Invalid
}

/// <summary>
///     Result of <see cref="ICkImportPreCheckService" />: accepted with the cache keys of exactly the judged models, or
///     refused with the facts the REST endpoints and the bus consumer turn into their own error shapes.
/// </summary>
public sealed record CkImportPreCheckResult
{
    /// <summary>The outcome.</summary>
    public required CkImportPreCheckStatus Status { get; init; }

    /// <summary><c>true</c> when the import may be queued.</summary>
    public bool Accepted => Status == CkImportPreCheckStatus.Accepted;

    /// <summary>Accepted: cache keys of the judged models, in import order.</summary>
    public IReadOnlyList<string> CacheKeys { get; init; } = [];

    /// <summary>Accepted: full names of the models that are imported, in import order.</summary>
    public IReadOnlyList<string> ModelIds { get; init; } = [];

    /// <summary>A refusal message for <see cref="CkImportPreCheckStatus.SystemIncompatible" />, <c>CatalogModelNotFound</c> and <c>Invalid</c>.</summary>
    public string? Message { get; init; }

    /// <summary><see cref="CkImportPreCheckStatus.CompileFailed" />: the compile findings.</summary>
    public CkModelValidationResponseDto? CompileFindings { get; init; }

    /// <summary><see cref="CkImportPreCheckStatus.ServiceManaged" />: the refused models.</summary>
    public IReadOnlyList<string> ServiceManagedModels { get; init; } = [];

    /// <summary><see cref="CkImportPreCheckStatus.UpgradeBlocked" />: the requested update set.</summary>
    public IReadOnlyList<string> UpdateSet { get; init; } = [];

    /// <summary><see cref="CkImportPreCheckStatus.UpgradeBlocked" />: the installed models the update would break.</summary>
    public IReadOnlyList<CkUpgradeBlockerDto> Blockers { get; init; } = [];

    internal static CkImportPreCheckResult Accept(IReadOnlyList<string> cacheKeys, IReadOnlyList<string> modelIds) =>
        new() { Status = CkImportPreCheckStatus.Accepted, CacheKeys = cacheKeys, ModelIds = modelIds };

    internal static CkImportPreCheckResult Refuse(CkImportPreCheckStatus status, string message) =>
        new() { Status = status, Message = message };

    internal static CkImportPreCheckResult RefuseServiceManaged(IReadOnlyList<string> models) =>
        new() { Status = CkImportPreCheckStatus.ServiceManaged, ServiceManagedModels = models };

    internal static CkImportPreCheckResult RefuseUpgrade(IReadOnlyList<string> updateSet,
        IReadOnlyList<CkUpgradeBlockerDto> blockers) =>
        new() { Status = CkImportPreCheckStatus.UpgradeBlocked, UpdateSet = updateSet, Blockers = blockers };
}

/// <summary>
///     The pre-checks of a CK import, shared by the REST endpoints <c>Models/ImportCk</c>, <c>ImportFromCatalog</c>,
///     <c>ImportFromCatalogBatch</c> and the bus consumer of <c>CkImportPreCheckRequest</c> (the bot service's import
///     methods, AB#10950): draft compile, refusal of service-managed models, system compatibility, tenant upgrade guard and
///     catalog lookup. Only an accepted check writes into the distributed cache, and it writes exactly the judged models,
///     so the import job can never see another model than the one judged here. Invalid input (an unreadable model file)
///     throws <see cref="InvalidOperationException" />, as on the REST path before.
/// </summary>
public interface ICkImportPreCheckService
{
    /// <summary>Judges an uploaded CK model file (compiled model, or a zip of a source draft).</summary>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="upload">The bytes of the upload (not empty).</param>
    /// <param name="fileName">The original file name.</param>
    /// <param name="contentType">The content type of the upload, when known.</param>
    /// <param name="forceBreakingUpdate">Import even if installed models break; the caller's role was checked before.</param>
    /// <param name="callerDescription">Who asked, for the log lines (never a token).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<CkImportPreCheckResult> CheckFileAsync(string tenantId, byte[] upload, string fileName, string? contentType,
        bool forceBreakingUpdate, string callerDescription, CancellationToken cancellationToken);

    /// <summary>Judges one model of a catalog (the checks of <c>Models/ImportFromCatalog</c>).</summary>
    Task<CkImportPreCheckResult> CheckCatalogModelAsync(string tenantId, string catalogName, string modelId,
        bool forceBreakingUpdate, string callerDescription, CancellationToken cancellationToken);

    /// <summary>Judges several models of a catalog as one set (the checks of <c>Models/ImportFromCatalogBatch</c>).</summary>
    Task<CkImportPreCheckResult> CheckCatalogBatchAsync(string tenantId, string catalogName,
        IReadOnlyList<string> modelIds, bool forceBreakingUpdate, string callerDescription,
        CancellationToken cancellationToken);
}

/// <inheritdoc />
public sealed class CkImportPreCheckService(
    ICatalogService catalogService,
    ICkJsonSerializer ckJsonSerializer,
    ICkSerializer ckSerializer,
    IDistributedCacheService distributedCache,
    ISystemContext systemContext,
    ICkModelLibraryStatusService libraryStatusService,
    ICkModelDraftValidator draftValidator,
    ILogger logger) : ICkImportPreCheckService
{
    /// <summary>How long the judged models stay in the distributed cache.</summary>
    public static readonly TimeSpan CacheExpiry = TimeSpan.FromHours(1);

    /// <inheritdoc />
    public async Task<CkImportPreCheckResult> CheckFileAsync(string tenantId, byte[] upload, string fileName,
        string? contentType, bool forceBreakingUpdate, string callerDescription, CancellationToken cancellationToken)
    {
        // A zip with ckModel.yaml is a source draft: compiled here on the path of ValidateCk (same extraction
        // limits, same compiler); only the compiled model is judged and cached, so the job reads a compiled model.
        var source = await draftValidator.TryCompileSourceAsync(upload, fileName, contentType, cancellationToken);
        if (source is { Model: null })
        {
            return new CkImportPreCheckResult
            {
                Status = CkImportPreCheckStatus.CompileFailed, CompileFindings = source.Findings
            };
        }

        var compiled = source?.Model ?? await ReadCompiledModelAsync(upload, fileName, contentType);

        // Service-managed models (System, System.*) are never imported by a caller - before anything is
        // cached or queued, whatever the version and whoever calls, forceBreakingUpdate included.
        var serviceManaged = source != null
            ? FindServiceManagedInCompiled(compiled)
            : await FindServiceManagedInUploadAsync(upload, contentType, compiled);
        if (serviceManaged.Count > 0)
        {
            LogServiceManagedRefusal(tenantId, serviceManaged, "ImportCk", callerDescription);
            return CkImportPreCheckResult.RefuseServiceManaged(serviceManaged);
        }

        // AB#6966: tenant upgrade guard - before anything is cached or queued.
        var blockers = await libraryStatusService.EvaluateFileImportBlockersAsync(tenantId, [compiled],
            cancellationToken);
        var updateSet = new List<string> { compiled.ModelId.FullName };
        if (blockers.Count > 0)
        {
            if (!forceBreakingUpdate)
            {
                return CkImportPreCheckResult.RefuseUpgrade(updateSet, blockers.ToList());
            }

            logger.LogWarning(
                "Forced breaking CK update on tenant {TenantId} by {Caller}: file import {File} of {UpdateSet} breaks {BlockerCount} installed model(s): {Blockers}",
                tenantId, callerDescription, fileName, string.Join(", ", updateSet), blockers.Count,
                DescribeBlockers(blockers));
        }

        var cacheKey = source != null
            ? await SerializeModelToCacheAsync(tenantId, compiled)
            : await AddUploadToCacheAsync(tenantId, upload, fileName, contentType);
        return CkImportPreCheckResult.Accept([cacheKey], updateSet);
    }

    /// <inheritdoc />
    public async Task<CkImportPreCheckResult> CheckCatalogModelAsync(string tenantId, string catalogName,
        string modelId, bool forceBreakingUpdate, string callerDescription, CancellationToken cancellationToken)
    {
        var ckModelId = new CkModelId(modelId);

        // Service-managed models are never imported by a caller (requested id first, content below).
        if (ServiceManagedImportGuard.IsServiceManaged(ckModelId.Name))
        {
            LogServiceManagedRefusal(tenantId, [ckModelId.FullName], "ImportFromCatalog", callerDescription);
            return CkImportPreCheckResult.RefuseServiceManaged([ckModelId.FullName]);
        }

        var operationResult = new OperationResult();
        var compiledModel = await catalogService.GetAsync(catalogName, ckModelId, operationResult);
        if (compiledModel == null)
        {
            return CkImportPreCheckResult.Refuse(CkImportPreCheckStatus.CatalogModelNotFound,
                $"Model '{modelId}' not found in catalog '{catalogName}'");
        }

        // Judged by the content that is cached and imported, not by the requested id.
        if (ServiceManagedImportGuard.IsServiceManaged(compiledModel.ModelId?.Name))
        {
            LogServiceManagedRefusal(tenantId, [compiledModel.ModelId!.FullName], "ImportFromCatalog",
                callerDescription);
            return CkImportPreCheckResult.RefuseServiceManaged([compiledModel.ModelId.FullName]);
        }

        if (operationResult.HasErrors || operationResult.HasFatalErrors)
        {
            return CkImportPreCheckResult.Refuse(CkImportPreCheckStatus.Invalid,
                string.Join("; ", operationResult.Messages.Select(m => m.MessageText)));
        }

        // Check system dependency compatibility
        var tenantContext = await systemContext.FindTenantContextAsync(tenantId);
        var sysVersions = await libraryStatusService.GetInstalledSystemVersionsAsync(tenantContext);
        var (isCompatible, incompatibilityReason) = await libraryStatusService.CheckSystemCompatibilityAsync(
            ckModelId, sysVersions, new HashSet<string>(), new List<string>(), CancellationToken.None);
        if (!isCompatible)
        {
            return CkImportPreCheckResult.Refuse(CkImportPreCheckStatus.SystemIncompatible,
                $"Import blocked: {incompatibilityReason}");
        }

        // AB#6870: tenant upgrade guard - before anything is cached or queued.
        var refusal = await EnforceUpgradeGuardAsync(tenantId, [ckModelId], forceBreakingUpdate, callerDescription,
            cancellationToken);
        if (refusal != null)
        {
            return refusal;
        }

        var cacheKey = await SerializeModelToCacheAsync(tenantId, compiledModel);
        return CkImportPreCheckResult.Accept([cacheKey], [compiledModel.ModelId?.FullName ?? ckModelId.FullName]);
    }

    /// <inheritdoc />
    public async Task<CkImportPreCheckResult> CheckCatalogBatchAsync(string tenantId, string catalogName,
        IReadOnlyList<string> modelIds, bool forceBreakingUpdate, string callerDescription,
        CancellationToken cancellationToken)
    {
        // One service-managed model refuses the whole batch, before anything is loaded, cached or queued.
        var requestedServiceManaged = modelIds.Select(id => new CkModelId(id))
            .Where(id => ServiceManagedImportGuard.IsServiceManaged(id.Name)).Select(id => id.FullName).ToList();
        if (requestedServiceManaged.Count > 0)
        {
            LogServiceManagedRefusal(tenantId, requestedServiceManaged, "ImportFromCatalogBatch", callerDescription);
            return CkImportPreCheckResult.RefuseServiceManaged(requestedServiceManaged);
        }

        // Pre-check system compatibility for all models
        var tenantContext = await systemContext.FindTenantContextAsync(tenantId);
        var sysVersions = await libraryStatusService.GetInstalledSystemVersionsAsync(tenantContext);
        foreach (var modelId in modelIds)
        {
            var (isCompatible, reason) = await libraryStatusService.CheckSystemCompatibilityAsync(
                new CkModelId(modelId), sysVersions, new HashSet<string>(), new List<string>(), CancellationToken.None);
            if (!isCompatible)
            {
                return CkImportPreCheckResult.Refuse(CkImportPreCheckStatus.SystemIncompatible,
                    $"Import blocked for '{modelId}': {reason}");
            }
        }

        // Load every model first, judge the whole set with the tenant upgrade guard (AB#6870), and only then
        // cache: a refused set leaves nothing behind (no cache entry, no job, no partial import).
        var compiledModels = new List<CkCompiledModelRoot>();
        foreach (var modelId in modelIds)
        {
            var compiledModel = await catalogService.GetAsync(catalogName, new CkModelId(modelId),
                new OperationResult());
            if (compiledModel == null)
            {
                return CkImportPreCheckResult.Refuse(CkImportPreCheckStatus.CatalogModelNotFound,
                    $"Model '{modelId}' not found in catalog '{catalogName}'");
            }

            compiledModels.Add(compiledModel);
        }

        // Judged by the content that is cached and imported, not by the requested ids.
        var loadedServiceManaged = compiledModels
            .Where(m => ServiceManagedImportGuard.IsServiceManaged(m.ModelId?.Name))
            .Select(m => m.ModelId!.FullName).ToList();
        if (loadedServiceManaged.Count > 0)
        {
            LogServiceManagedRefusal(tenantId, loadedServiceManaged, "ImportFromCatalogBatch", callerDescription);
            return CkImportPreCheckResult.RefuseServiceManaged(loadedServiceManaged);
        }

        var refusal = await EnforceUpgradeGuardAsync(tenantId, compiledModels.Select(m => m.ModelId).ToList(),
            forceBreakingUpdate, callerDescription, cancellationToken);
        if (refusal != null)
        {
            return refusal;
        }

        // Cache all models upfront; the caller submits a single batch job that imports them sequentially (parallel
        // jobs would resolve dependencies against models still in "Importing" state).
        var cacheKeys = new List<string>();
        foreach (var compiledModel in compiledModels)
        {
            cacheKeys.Add(await SerializeModelToCacheAsync(tenantId, compiledModel));
        }

        if (cacheKeys.Count == 0)
        {
            return CkImportPreCheckResult.Refuse(CkImportPreCheckStatus.Invalid, "No models were imported");
        }

        return CkImportPreCheckResult.Accept(cacheKeys, compiledModels.Select(m => m.ModelId.FullName).ToList());
    }

    private async Task<CkImportPreCheckResult?> EnforceUpgradeGuardAsync(string tenantId,
        IReadOnlyList<CkModelId> updateSet, bool forceBreakingUpdate, string callerDescription,
        CancellationToken cancellationToken)
    {
        var blockers = await libraryStatusService.EvaluateUpdateSetBlockersAsync(tenantId, updateSet,
            cancellationToken);
        if (blockers.Count == 0)
        {
            return null;
        }

        var requested = updateSet.Select(m => m.FullName).ToList();
        if (forceBreakingUpdate)
        {
            logger.LogWarning(
                "Forced breaking CK update on tenant {TenantId} by {Caller}: importing {UpdateSet} breaks {BlockerCount} installed model(s): {Blockers}",
                tenantId, callerDescription, string.Join(", ", requested), blockers.Count, DescribeBlockers(blockers));
            return null;
        }

        return CkImportPreCheckResult.RefuseUpgrade(requested, blockers.ToList());
    }

    /// <summary>One line per blocker, as the WARN of a forced update and the details of a bus refusal show it.</summary>
    internal static string DescribeBlocker(CkUpgradeBlockerDto b) => $"{b.Dependent} [{b.Kind} {b.Subject}] by {b.Update}";

    private static string DescribeBlockers(IEnumerable<CkUpgradeBlockerDto> blockers) =>
        string.Join("; ", blockers.Select(DescribeBlocker));

    private async Task<string> SerializeModelToCacheAsync(string tenantId, CkCompiledModelRoot compiledModel)
    {
        await using var memoryStream = new MemoryStream();
        await using var streamWriter = new StreamWriter(memoryStream, leaveOpen: true);
        await ckJsonSerializer.SerializeAsync(streamWriter, compiledModel);
        await streamWriter.FlushAsync();
        memoryStream.Position = 0;

        var fileName = $"{compiledModel.ModelId.FullName}.json";
        return await distributedCache.CreateStreamAsync(tenantId, memoryStream, "application/json", fileName,
            CacheExpiry);
    }

    private async Task<string> AddUploadToCacheAsync(string tenantId, byte[] upload, string fileName,
        string? contentType)
    {
        await using var memoryStream = new MemoryStream(upload, writable: false);
        return await distributedCache.CreateStreamAsync(tenantId, memoryStream, contentType ?? string.Empty, fileName,
            CacheExpiry);
    }

    private async Task<CkCompiledModelRoot> ReadCompiledModelAsync(byte[] upload, string fileName,
        string? contentType) =>
        await CkModelFileReader.ReadCompiledModelAsync(ckSerializer, new MemoryStream(upload, writable: false),
            fileName, CkModelFileReader.IsZip(contentType));

    private async Task<IReadOnlyList<string>> FindServiceManagedInUploadAsync(byte[] upload, string? contentType,
        CkCompiledModelRoot compiled)
    {
        var ids = new List<CkModelId>();
        if (compiled.ModelId != null)
        {
            ids.Add(compiled.ModelId);
        }

        if (CkModelFileReader.IsZip(contentType) || CkModelFileReader.LooksLikeZip(upload))
        {
            ids.AddRange(await CkModelFileReader.ReadZipEntryModelIdsAsync(ckSerializer, upload));
        }

        return ids.Where(id => ServiceManagedImportGuard.IsServiceManaged(id.Name)).Select(id => id.FullName)
            .Distinct(StringComparer.Ordinal).ToList();
    }

    private static IReadOnlyList<string> FindServiceManagedInCompiled(CkCompiledModelRoot compiled) =>
        compiled.ModelId != null && ServiceManagedImportGuard.IsServiceManaged(compiled.ModelId.Name)
            ? [compiled.ModelId.FullName]
            : [];

    private void LogServiceManagedRefusal(string tenantId, IReadOnlyCollection<string> models, string operation,
        string callerDescription) =>
        logger.LogWarning(
            "Refused {Operation} of service-managed CK model(s) {Models} on tenant {TenantId} by {Caller}",
            operation, string.Join(", ", models), tenantId, callerDescription);
}
