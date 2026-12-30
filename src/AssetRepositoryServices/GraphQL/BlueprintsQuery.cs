using GraphQL;
using GraphQL.Types;
using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.Blueprints;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Blueprints;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.BlueprintBackup;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Engine.BlueprintCatalogs;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL;

/// <summary>
/// Read-side blueprint resolvers. Mounted under the <c>blueprints</c> field on the tenant
/// <c>OctoQuery</c> root. Delegates to <see cref="IBlueprintCatalogManager"/> for catalog
/// discovery and <see cref="IBlueprintService"/> / <see cref="ITenantBlueprintHistory"/> /
/// <see cref="ITenantBlueprintInstallations"/> for
/// tenant-scoped state — same wiring as the REST <c>BlueprintsController</c>, just exposed
/// as typed GraphQL instead of REST DTOs.
/// </summary>
[DoNotRegister]
internal sealed class BlueprintsQuery : ObjectGraphType
{
    private readonly ILogger<BlueprintsQuery> _logger;

    public BlueprintsQuery(ILogger<BlueprintsQuery> logger)
    {
        _logger = logger;
        Name = "BlueprintsQuery";
        Description = "Blueprint catalog discovery + tenant-scoped installation and history queries.";

        Field<NonNullGraphType<BlueprintListResponseDtoType>>("list")
            .Description("Paged list of all blueprints across the configured catalogs.")
            .Argument<IntGraphType>("skip", "Number of items to skip. Defaults to 0.")
            .Argument<IntGraphType>("take", "Page size. Defaults to 20.")
            .ResolveAsync(ResolveListAsync);

        Field<NonNullGraphType<BlueprintListResponseDtoType>>("search")
            .Description("Paged blueprint search across the configured catalogs.")
            .Argument<NonNullGraphType<StringGraphType>>("query", "Search term to match against blueprint id / description.")
            .Argument<IntGraphType>("skip", "Number of items to skip. Defaults to 0.")
            .Argument<IntGraphType>("take", "Page size. Defaults to 20.")
            .ResolveAsync(ResolveSearchAsync);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<BlueprintCatalogDtoType>>>>("catalogs")
            .Description("Configured catalog sources — local, public GitHub, private GitHub. Used by the studio's catalog filter dropdown.")
            .Resolve(ResolveCatalogs);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<BlueprintInstallationDtoType>>>>("installations")
            .Description("Blueprints currently installed on the tenant.")
            .ResolveAsync(ResolveInstallationsAsync);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<BlueprintHistoryItemDtoType>>>>("history")
            .Description("Append-only audit log of blueprint operations on the tenant.")
            .ResolveAsync(ResolveHistoryAsync);

        Field<BlueprintHistoryItemDtoType>("current")
            .Description(
                "Most recent history entry. Without blueprintName this is the blueprint applied "
                + "last, whichever one that is; with it, the entry of that blueprint. Null when "
                + "the tenant has no blueprint at all, or when the named blueprint was never "
                + "applied to it.")
            .Argument<StringGraphType>("blueprintName",
                "Restrict to one blueprint (name without the version suffix). A tenant can host several blueprints concurrently.")
            .ResolveAsync(ResolveCurrentAsync);

        Field<NonNullGraphType<BlueprintUpdateInfoDtoType>>("updateInfo")
            .Description(
                "Available updates for an installed blueprint. Without blueprintName the blueprint "
                + "applied last is described. This field is never null: a blueprint that is not "
                + "installed on the tenant yields an empty result (currentBlueprintId and "
                + "currentVersion null, hasUpdate false, availableVersions empty) rather than null, "
                + "so check currentBlueprintId to tell 'not installed' from 'installed, no update'.")
            .Argument<StringGraphType>("blueprintName",
                "Blueprint to describe (name without the version suffix).")
            .ResolveAsync(ResolveUpdateInfoAsync);

        Field<NonNullGraphType<BlueprintUpdatePreviewDtoType>>("previewUpdate")
            .Description("Diff a candidate update without applying it. Mode and target version come from the input.")
            .Argument<NonNullGraphType<BlueprintUpdateRequestInputType>>("input", "Update parameters.")
            .ResolveAsync(ResolvePreviewUpdateAsync);
    }

    private async Task<object?> ResolveListAsync(IResolveFieldContext<object?> ctx)
    {
        try
        {
            var skip = ctx.GetArgument<int?>("skip") ?? 0;
            var take = ctx.GetArgument<int?>("take") ?? 20;

            var catalogManager = ctx.RequestServices!.GetRequiredService<IBlueprintCatalogManager>();
            var result = await catalogManager.ListAsync(skip, take, cancellationToken: ctx.CancellationToken);

            return MapToListResponse(catalogManager, result.Items, result.TotalCount, skip, take,
                ctx.CancellationToken);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Blueprint list failed");
            return ctx.HandleException(e);
        }
    }

    private async Task<object?> ResolveSearchAsync(IResolveFieldContext<object?> ctx)
    {
        try
        {
            var query = ctx.GetArgument<string>("query");
            var skip = ctx.GetArgument<int?>("skip") ?? 0;
            var take = ctx.GetArgument<int?>("take") ?? 20;

            var catalogManager = ctx.RequestServices!.GetRequiredService<IBlueprintCatalogManager>();
            var result = await catalogManager.SearchAsync(query, skip, take, cancellationToken: ctx.CancellationToken);

            return MapToListResponse(catalogManager, result.Items, result.TotalCount, skip, take,
                ctx.CancellationToken);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Blueprint search failed");
            return ctx.HandleException(e);
        }
    }

    private static object ResolveCatalogs(IResolveFieldContext<object?> ctx)
    {
        var catalogManager = ctx.RequestServices!.GetRequiredService<IBlueprintCatalogManager>();
        return catalogManager.GetCatalogList()
            .Select(t => new BlueprintCatalogDto { Name = t.Item1, Description = t.Item2 })
            .ToList();
    }

    private async Task<object?> ResolveInstallationsAsync(IResolveFieldContext<object?> ctx)
    {
        try
        {
            var gql = (GraphQlUserContext)ctx.UserContext;
            var installations = ctx.RequestServices!.GetRequiredService<ITenantBlueprintInstallations>();

            var rows = await installations.GetInstalledAsync(gql.TenantId, ctx.CancellationToken);
            return rows.Select(r => new BlueprintInstallationDto
            {
                BlueprintId = r.BlueprintId.FullName,
                InstalledAt = r.InstalledAt,
                LastUpdatedAt = r.LastUpdatedAt,
                IsDependency = r.IsDependency,
                ResolvedDependencies = r.ResolvedDependencies.Select(d => d.FullName).ToList(),
                SeedDataChecksum = r.SeedDataChecksum
            }).ToList();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Blueprint installations query failed");
            return ctx.HandleException(e);
        }
    }

    private async Task<object?> ResolveHistoryAsync(IResolveFieldContext<object?> ctx)
    {
        try
        {
            var gql = (GraphQlUserContext)ctx.UserContext;
            var history = ctx.RequestServices!.GetRequiredService<ITenantBlueprintHistory>();

            var entries = await history.GetHistoryAsync(gql.TenantId, ctx.CancellationToken);
            return entries.Select(MapHistoryItem).ToList();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Blueprint history query failed");
            return ctx.HandleException(e);
        }
    }

    /// <summary>
    /// Maps a blank <c>blueprintName</c> argument to <c>null</c> ("not provided") and trims the
    /// rest, so the optional argument stays optional however the client sends it.
    /// </summary>
    private static string? NormalizeBlueprintName(string? blueprintName)
    {
        return string.IsNullOrWhiteSpace(blueprintName) ? null : blueprintName.Trim();
    }

    private async Task<object?> ResolveCurrentAsync(IResolveFieldContext<object?> ctx)
    {
        try
        {
            var gql = (GraphQlUserContext)ctx.UserContext;
            var history = ctx.RequestServices!.GetRequiredService<ITenantBlueprintHistory>();
            // A blank argument means "not provided": the engine rejects a blank name as a
            // caller bug, and that would surface as a GraphQL error instead of the fallback.
            var blueprintName = NormalizeBlueprintName(ctx.GetArgument<string?>("blueprintName"));

            var current = blueprintName == null
                ? await history.GetCurrentAsync(gql.TenantId, ctx.CancellationToken)
                : await history.GetCurrentByBlueprintNameAsync(
                    gql.TenantId, blueprintName, ctx.CancellationToken);

            return current == null ? null : MapHistoryItem(current);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Blueprint current query failed");
            return ctx.HandleException(e);
        }
    }

    private async Task<object?> ResolveUpdateInfoAsync(IResolveFieldContext<object?> ctx)
    {
        try
        {
            var gql = (GraphQlUserContext)ctx.UserContext;
            var blueprintService = ctx.RequestServices!.GetRequiredService<IBlueprintService>();
            var blueprintName = NormalizeBlueprintName(ctx.GetArgument<string?>("blueprintName"));

            // A read-only preview keeps the runtime query time limit: a time-out ends as ASSET1008.
            var info = await blueprintService.GetUpdateInfoAsync(
                gql.TenantId, blueprintName, ctx.CancellationToken);
            return new BlueprintUpdateInfoDto
            {
                CurrentBlueprintId = info?.CurrentVersion.FullName,
                CurrentVersion = info?.CurrentVersion.Version.ToString(),
                RecommendedVersion = info?.RecommendedVersion?.FullName,
                HasUpdate = info?.RecommendedVersion != null,
                AvailableVersions = info?.AvailableVersions.Select(v => v.FullName).ToList() ?? []
            };
        }
        catch (Exception e) when (RuntimeQueryTimeoutError.TryFind(e, out _))
        {
            // HandleException answers ASSET1008 and logs the time-out once as a warning.
            return ctx.HandleException(e);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Blueprint updateInfo query failed");
            return ctx.HandleException(e);
        }
    }

    private async Task<object?> ResolvePreviewUpdateAsync(IResolveFieldContext<object?> ctx)
    {
        try
        {
            var input = ctx.GetArgument<BlueprintUpdateRequestInputDto>("input");
            if (string.IsNullOrWhiteSpace(input.TargetVersion))
            {
                ctx.Errors.Add(new ExecutionError("TargetVersion is required") { Code = "BAD_REQUEST" });
                return null;
            }

            var gql = (GraphQlUserContext)ctx.UserContext;
            var blueprintService = ctx.RequestServices!.GetRequiredService<IBlueprintService>();

            var targetBlueprintId = new BlueprintId(input.TargetVersion);
            // A read-only preview keeps the runtime query time limit: a time-out ends as ASSET1008. Only a time-out while
            // the backup is planned does not: the engine reports it as snapshotError, and the update has no such limit.
            if (!BlueprintsMutation.TryGetSnapshotMode(ctx, input.Snapshot, out var snapshotMode)) return null;
            var preview = snapshotMode == BlueprintSnapshotMode.Off
                ? await blueprintService.PreviewUpdateAsync(
                    gql.TenantId, targetBlueprintId, input.UpdateMode, ctx.CancellationToken)
                : await blueprintService.PreviewUpdateAsync(
                    gql.TenantId, targetBlueprintId, input.UpdateMode,
                    BlueprintsMutation.CreateUpdateOptions(input, snapshotMode), ctx.CancellationToken);

            return BlueprintUpdatePreviewMapper.ToDto(preview, input.TargetVersion);
        }
        catch (Exception e) when (RuntimeQueryTimeoutError.TryFind(e, out _))
        {
            // HandleException answers ASSET1008 and logs the time-out once as a warning.
            return ctx.HandleException(e);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Blueprint previewUpdate failed");
            return ctx.HandleException(e);
        }
    }

    /// <summary>
    /// Upper bound of concurrent manifest fetches per list/search response when dependencies are selected.
    /// </summary>
    internal const int MaxConcurrentManifestFetches = 8;

    internal static BlueprintListResponseDto MapToListResponse(
        IBlueprintCatalogManager catalogManager,
        IEnumerable<BlueprintCatalogResultItem> items, int totalCount, int skip, int take,
        CancellationToken cancellationToken)
    {
        // The catalog listing carries only id/description/catalog; the declared dependencies live in the
        // full blueprint manifest, which a catalog may have to fetch remotely (one HTTP GET per blueprint on
        // GitHub catalogs, and GetAsync is not cached there). So the manifest is resolved lazily per item —
        // only when blueprintDependencies / ckModelDependencies is selected (see BlueprintDtoType) — and
        // with bounded parallelism shared by all items of this response (AB#6306).
        var throttle = new SemaphoreSlim(MaxConcurrentManifestFetches);
        var dtos = new List<BlueprintDto>();
        foreach (var item in items)
        {
            var blueprintId = item.BlueprintId;
            dtos.Add(new BlueprintListItem(() =>
                LoadDependenciesAsync(catalogManager, blueprintId, throttle, cancellationToken))
            {
                Id = blueprintId.FullName,
                Name = blueprintId.Name,
                Version = blueprintId.Version.ToString(),
                Description = item.Description,
                CatalogName = item.CatalogName
            });
        }

        return new BlueprintListResponseDto
        {
            Items = dtos,
            TotalCount = totalCount,
            Skip = skip,
            Take = take
        };
    }

    private static async Task<BlueprintDependencies> LoadDependenciesAsync(
        IBlueprintCatalogManager catalogManager, BlueprintId blueprintId, SemaphoreSlim throttle,
        CancellationToken cancellationToken)
    {
        await throttle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var meta = await catalogManager
                .TryGetAsync(blueprintId, new OperationResult(), cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            return meta == null
                ? BlueprintDependencies.Empty
                : new BlueprintDependencies(
                    meta.BlueprintDependencies?.Select(d => d.FullName).ToList() ?? [],
                    meta.CkModelDependencies?.Select(d => d.FullName).ToList() ?? []);
        }
        finally
        {
            throttle.Release();
        }
    }

    private static BlueprintHistoryItemDto MapHistoryItem(TenantBlueprintInfo entry)
    {
        return new BlueprintHistoryItemDto
        {
            BlueprintId = entry.BlueprintId.FullName,
            AppliedAt = entry.AppliedAt,
            ApplicationMode = entry.ApplicationMode.ToString(),
            PreviousVersion = entry.PreviousVersion?.FullName,
            EntitiesCreated = entry.EntitiesCreated,
            EntitiesUpdated = entry.EntitiesUpdated,
            EntitiesDeleted = entry.EntitiesDeleted,
            SeedDataChecksum = entry.SeedDataChecksum
        };
    }
}
