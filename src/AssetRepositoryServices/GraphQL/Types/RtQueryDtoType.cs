using AssetRepositoryServices.Resources;
using GraphQL;
using GraphQL.Builders;
using GraphQL.Types;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Enums;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Inputs;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Scalars;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using ZstdSharp.Unsafe;
using GraphQL.Types.Relay.DataObjects;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types;

/// <summary>
///     Implements the GraphQL type for <see cref="RtQueryDto" />.
/// </summary>
// ReSharper disable once ClassNeverInstantiated.Global
internal sealed class RtQueryDtoType : ObjectGraphType<RtQueryDto>
{
    private readonly ILogger<RtQueryDtoType> _logger;

    /// <summary>
    ///     Constructor
    /// </summary>
    public RtQueryDtoType(ILogger<RtQueryDtoType> logger)
    {
        _logger = logger;
        Name = "RtQuery";
        Description = AssetTexts.Graphql_RtQuery_Description;
        Field(d => d.QueryRtId, typeof(NonNullGraphType<OctoObjectIdType>));
        Field(d => d.AssociatedCkTypeId, typeof(NonNullGraphType<RtCkIdGraph<CkTypeId>>));
        Field(d => d.Columns, typeof(NonNullGraphType<ListGraphType<NonNullGraphType<RtQueryColumnType>>>));

        Connection<NonNullGraphType<RtQueryRowDtoType>>("Rows")
            .Argument<GlobalQueryOptionsDtoType>(Statics.OptionsArg,
                "Global options to apply to the query, for example to include archived items.")
            .Argument<OctoObjectIdType>(Statics.RtIdArg, "Returns the entity with the given rtId.")
            .Argument<ListGraphType<OctoObjectIdType>>(Statics.RtIdsArg,
                "Returns entities with the given rtIds.")
            .Argument<SearchFilterDtoType>(Statics.SearchFilterArg, "Filters items based on text search")
            .Argument<ResultAggregationInputDtoType>(Statics.AggregationsArg,
                AssetTexts.Graphql_Type_Filter_Aggregations_Description)
            .Argument<ListGraphType<SortDtoType>>(Statics.SortOrderArg, "Sort order for items")
            .Argument<NearGeospatialFilterDtoType>(Statics.GeoNearFilterArg,
                "Geospatial filter for items, that searches for items near a point")
            .Argument<ListGraphType<FieldFilterDtoType>>(Statics.FieldFilterArg,
                "Filters items based on field compare")
            .Argument<NavigationFilterModeDtoType>("navigationFilterMode",
                "Controls how navigation properties affect the result set. Default: FILTER")
            .ResolveAsync(ResolveRtQueryRowsAsync);
        Connection<NonNullGraphType<QueryAggregationResultType>>("Aggregations")
            .Argument<NonNullGraphType<ResultAggregationInputDtoType>>(Statics.AggregationsArg,
                AssetTexts.Graphql_Type_Filter_Aggregations_Description)
            .ResolveAsync(ResolveRtQueryAggregationAsync);
    }

    private async Task<object?> ResolveRtQueryAggregationAsync(IResolveConnectionContext<RtQueryDto> context)
    {
        try
        {
            _logger.LogDebug("GraphQL query handling for runtime aggregation started");

            var ckCacheService = context.GetCkCacheService();
            var sessionAccessor = context.GetSessionAccessor();

            var graphQlUserContext = (GraphQlUserContext)context.UserContext;

            if (context.Source is not { } rtQueryDto)
            {
                throw AssetRepositoryException.SourceNotSet();
            }

            if (rtQueryDto.UserContext is not QueryUserContext queryUserContext)
            {
                throw AssetRepositoryException.UserContextNotSet();
            }

            var tenantRepository = graphQlUserContext.TenantContext.GetTenantRepository();

            var offset = context.GetOffset();
            // The aggregation covers the entities the stored query selects, as its rows do.
            var queryOptions = context.GetQueryOptions(queryUserContext.CreateQueryOptions());
            SecretQueryGuard.EnsureQueryable(ckCacheService, tenantRepository.TenantId,
                rtQueryDto.AssociatedCkTypeId, queryOptions);

            var roleIdDirectionPairs = ApplyNavigation(ckCacheService, tenantRepository.TenantId, rtQueryDto,
                queryOptions);

            var resultSet = await tenantRepository.GetRtEntitiesGraphByTypeAsync(sessionAccessor.Session,
                rtQueryDto.AssociatedCkTypeId, queryOptions, roleIdDirectionPairs, offset,
                context.First);

            var aggregationResult = resultSet.AggregationResult;
            var fieldAggregationResult = resultSet.FieldAggregationResult;
            if (aggregationResult == null && !resultSet.Items.Any())
            {
                // A paged read over a navigation filter answers an empty page without an aggregation.
                var emptySet = new RtStatisticFunctions<RtEntity>(ckCacheService, tenantRepository.TenantId,
                    queryOptions.ResultAggregation, queryOptions.FieldAggregation);
                aggregationResult = emptySet.CalculateResultAggregation([]);
                fieldAggregationResult = emptySet.CalculateFieldAggregation([]);
            }

            if (aggregationResult == null)
            {
                throw AssetRepositoryException.AggregationResultNull();
            }

            _logger.LogDebug("GraphQL query handling returning data");
            return ConnectionUtils.ToOctoConnection([
                    new QueryAggregationResult(
                        resultSet.TotalCount,
                        aggregationResult.CountStatistics,
                        aggregationResult.MinStatistics,
                        aggregationResult.MaxStatistics,
                        aggregationResult.AvgStatistics,
                        aggregationResult.SumStatistics,
                        fieldAggregationResult)
                ]
                , context,
                0, 1, aggregationResult,
                fieldAggregationResult);
        }
        catch (Exception e)
        {
            return context.HandleException(e);
        }
    }

    /// <summary>
    ///     The navigation pairs of a stored query's columns and field filters, with the navigation filter mode they need
    ///     set on <paramref name="queryOptions" />. Shared by <c>rows</c> and <c>aggregations</c>, so both select the same
    ///     entities. Association meta filters (<c>::</c>) are taken out of the field filters and become the
    ///     count filter of their pair.
    /// </summary>
    private static List<NavigationPair> ApplyNavigation(ICkCacheService ckCacheService, string tenantId,
        RtQueryDto rtQueryDto, RtEntityQueryOptions queryOptions)
    {
        // RtPathEvaluator handles all paths uniformly — including :: association meta paths.
        // Association meta field filters (::) are extracted from queryOptions.FieldFilters,
        // tokenized into NavigationPairs with AssociationCountFilter, and removed from the filter list.
        var fieldFilters = queryOptions.FieldFilters ?? new List<FieldFilter>();
        var navigationPairs = RtPathEvaluator.TokenizeAndGetNavigationPairsByRtCkId(ckCacheService, tenantId,
            rtQueryDto.AssociatedCkTypeId, rtQueryDto.Columns.Select(column => column.AttributePath), fieldFilters);

        // For N:M column-only navigation pairs (no field filter, default totalCount >= 0)
        // and for value navigation across N-multiplicity associations (AB#4323),
        // use Include mode so entities without associations are not filtered out —
        // a Space without the selected sensor must still appear with a null cell.
        if (navigationPairs.Any(np =>
                np.AssociationCountFilter is { Operator: FieldFilterOperator.GreaterEqualThan, ComparisonValue: 0 } ||
                QueryColumnPathResolver.IsFirstMatchValueNavigation(np, ckCacheService, tenantId)))
        {
            queryOptions.UseNavigationFilterMode(NavigationFilterMode.Include);
        }

        return navigationPairs;
    }

    /// <summary>
    ///     The rows of a simple query whose selection needs no row - <c>totalCount</c> and/or <c>pageInfo</c> (and
    ///     <c>__typename</c>), see <see cref="ResolveConnectionContextExtensions.IsCountOrPageInfoOnlySelected" /> - are
    ///     counted on the server by <see cref="ITenantRepository.CountRtEntitiesGraphByTypeAsync" /> without loading
    ///     any document; <c>pageInfo</c> follows from that total and the paging arguments, as the item selection reports
    ///     it (<see cref="ConnectionUtils.ToCountOnlyOctoConnection{TSource, TParent}" />). Returns null when the item
    ///     query has to run: another field is selected, or the query aggregates (its count is the number of result
    ///     rows, not of entities). Used by the rows of persisted and of transient queries.
    /// </summary>
    internal static async Task<OctoConnection<RtSimpleQueryRowDto>?> TryCountRowsAsync<TSource>(
        IResolveConnectionContext<TSource> context, ITenantRepository tenantRepository, IOctoSession session,
        RtCkId<CkTypeId> ckTypeId, RtEntityQueryOptions queryOptions, ICollection<NavigationPair> navigationPairs,
        bool isAggregationQuery)
    {
        if (isAggregationQuery || !context.IsCountOrPageInfoOnlySelected())
        {
            return null;
        }

        var totalCount = await tenantRepository.CountRtEntitiesGraphByTypeAsync(session, ckTypeId, queryOptions,
            navigationPairs);
        return ConnectionUtils.ToCountOnlyOctoConnection<RtSimpleQueryRowDto, TSource>(context, totalCount);
    }

    private async Task<object?> ResolveRtQueryRowsAsync(IResolveConnectionContext<RtQueryDto?> context)
    {
        try
        {
            _logger.LogDebug("GraphQL query handling for runtime rows started");

            var ckCacheService = context.GetCkCacheService();
            var sessionAccessor = context.GetSessionAccessor();
            var graphQlUserContext = (GraphQlUserContext)context.UserContext;

            if (context.Source is not { } rtQueryDto)
            {
                throw AssetRepositoryException.SourceNotSet();
            }

            if (rtQueryDto.UserContext is not QueryUserContext queryUserContext)
            {
                throw AssetRepositoryException.UserContextNotSet();
            }

            var tenantRepository = graphQlUserContext.TenantContext.GetTenantRepository();

            var offset = context.GetOffset();
            // Use query options from the persistent query definition, then enhance with runtime options. Every field
            // (also every alias of rows) works on its own options.
            var queryOptions = context.GetQueryOptions(queryUserContext.CreateQueryOptions());
            SecretQueryGuard.EnsureQueryable(ckCacheService, tenantRepository.TenantId,
                rtQueryDto.AssociatedCkTypeId, queryOptions);

            // Apply navigation filter mode if specified
            var navigationFilterMode = context.GetArgument<NavigationFilterMode?>("navigationFilterMode");
            if (navigationFilterMode.HasValue)
            {
                queryOptions.UseNavigationFilterMode(navigationFilterMode.Value);
            }

            // For aggregation queries, paging is applied in-memory to the results, not server-side
            var isAggregationQuery = queryUserContext.RtPersistentQuery is RtAggregationRtQuery
                                     or RtGroupingAggregationRtQuery;

            if (queryUserContext.RtPersistentQuery is RtAggregationRtQuery)
            {
                var aggregateResult = queryOptions.AggregateResult();

                // Add aggregation definitions to query options
                foreach (var tuple in queryUserContext.CkTypeQueryColumns)
                {
                    AddAggregationToResult(aggregateResult, tuple);
                }
            }
            else if (queryUserContext.RtPersistentQuery is RtGroupingAggregationRtQuery)
            {
                if (queryUserContext.GroupByColumns == null || queryUserContext.GroupByColumns.Count == 0)
                {
                    throw AssetRepositoryException.GroupByColumnPathsRequired();
                }

                var aggregateFieldGroupBy = queryOptions.AggregateFieldGroupBy(queryUserContext.GroupByColumns.Select(c => c.Path).ToArray());

                // Add aggregation definitions to query options
                foreach (var tuple in queryUserContext.CkTypeQueryColumns)
                {
                    AddAggregationToGroupBy(aggregateFieldGroupBy, tuple);
                }
            }

            var columnPaths = rtQueryDto.Columns.Select(column => column.AttributePath);

            // The rows read only the attributes of their columns (and group-by columns) when every path of the
            // query is a plain root attribute; any other path reads every attribute (fail open).
            context.SelectColumnAttributes(queryOptions, columnPaths
                .Concat(queryUserContext.CkTypeQueryColumns.Select(c => c.Item1.Path))
                .Concat(queryUserContext.GroupByColumns?.Select(c => c.Path) ?? []),
                ckCacheService.GetRtCkType(tenantRepository.TenantId, rtQueryDto.AssociatedCkTypeId));

            var roleIdDirectionPairs = ApplyNavigation(ckCacheService, tenantRepository.TenantId, rtQueryDto,
                queryOptions);

            var countOnly = await TryCountRowsAsync(context, tenantRepository, sessionAccessor.Session,
                rtQueryDto.AssociatedCkTypeId, queryOptions, roleIdDirectionPairs, isAggregationQuery);
            if (countOnly != null)
            {
                _logger.LogDebug("GraphQL query handling returning the total count only");
                return countOnly;
            }

            // For aggregation queries, don't pass paging parameters to the database query. AB#8896: the rows of a
            // simple query are counted only when the selection needs the total.
            var resultSet = await tenantRepository.GetRtEntitiesGraphByTypeAsync(sessionAccessor.Session,
                rtQueryDto.AssociatedCkTypeId, queryOptions, roleIdDirectionPairs,
                isAggregationQuery ? null : offset,
                isAggregationQuery ? null : context.First,
                isAggregationQuery || context.IsTotalCountNeeded());


            if (queryUserContext.RtPersistentQuery is RtAggregationRtQuery aggregationRtQuery)
            {
                _logger.LogDebug("GraphQL query handling returning aggregation data");

                if (resultSet.AggregationResult == null)
                {
                    throw AssetRepositoryException.AggregationResultNull();
                }

                return ConnectionUtils.ToConnection(
                [
                    RtAggregationQueryRowDtoType.CreateRtQueryRowDto(tenantRepository.TenantId,
                        aggregationRtQuery.QueryCkTypeId, resultSet.AggregationResult,
                        queryUserContext.CkTypeQueryColumns)
                ], context, 0, 1);
            }

            if (queryUserContext.RtPersistentQuery is RtGroupingAggregationRtQuery groupingAggregationRtQuery)
            {
                _logger.LogDebug("GraphQL query handling returning grouping aggregation data");

                if (resultSet.FieldAggregationResult == null)
                {
                    throw AssetRepositoryException.FieldAggregationResultNull();
                }

                var fieldAggregationResults = resultSet.FieldAggregationResult.ToList();
                var totalCount = fieldAggregationResults.Count;
                var currentOffset = offset.GetValueOrDefault(0);

                // Apply paging to field aggregation results
                var pagedResults = fieldAggregationResults
                    .Skip(currentOffset)
                    .Take(context.First ?? totalCount)
                    .Select(fieldAggResult =>
                        RtGroupingAggregationQueryRowDtoType.CreateRtQueryRowDto(tenantRepository.TenantId,
                            groupingAggregationRtQuery.QueryCkTypeId, fieldAggResult,
                            queryUserContext.CkTypeQueryColumns));

                return ConnectionUtils.ToConnection(pagedResults, context,
                    totalCount > 0 ? currentOffset : 0, totalCount);
            }

            _logger.LogDebug("GraphQL query handling returning data");
            var items = resultSet.Items.ToList();
            var total = ConnectionUtils.TotalCoveringThePage(resultSet.TotalCount, offset.GetValueOrDefault(0),
                items.Count);
            return ConnectionUtils.ToConnection(
                items.Select((entity, _) =>
                    RtSimpleQueryRowDtoType.CreateRtQueryRowDto(tenantRepository.TenantId, entity,
                        queryUserContext.CkTypeQueryColumns)), context,
                total > 0 ? offset.GetValueOrDefault(0) : 0, total);
        }
        catch (Exception e)
        {
            return context.HandleException(e);
        }
    }

    public static RtQueryDto CreateRtQueryDto(RtAggregationRtQuery rtAggregationRtQuery,
        IReadOnlyList<Tuple<CkTypeQueryColumn, AggregationTypesDto>> ckTypeQueryColumns)
    {
        // A factory, not one options object: every field of the query (rows with its aliases) builds its own
        // options, so siblings never share one mutable object.
        RtEntityQueryOptions CreateQueryOptions()
        {
            var queryOptions = RtEntityQueryOptions.Create();
            if (rtAggregationRtQuery.FieldFilter != null)
            {
                foreach (var fieldFilter in rtAggregationRtQuery.FieldFilter)
                {
                    queryOptions.FieldFilter(fieldFilter.AttributePath.ToPascalCase(),
                        StreamDataGraphQlMapper.MapCkFieldFilterOperator(fieldFilter.Operator),
                        fieldFilter.ComparisonValue);
                }
            }

            if (rtAggregationRtQuery.NavigationFilterMode.HasValue)
            {
                queryOptions.UseNavigationFilterMode(
                    (NavigationFilterMode)(int)rtAggregationRtQuery.NavigationFilterMode.Value);
            }

            return queryOptions;
        }

        var rtQueryDto = new RtQueryDto
        {
            QueryRtId = rtAggregationRtQuery.RtId,
            AssociatedCkTypeId = rtAggregationRtQuery.QueryCkTypeId,
            Columns = ckTypeQueryColumns.Select(c => RtQueryColumnType.CreateRtQueryColumnDto(c.Item1, c.Item2))
                .ToList(),
            UserContext = new QueryUserContext(rtAggregationRtQuery, CreateQueryOptions, ckTypeQueryColumns)
        };

        return rtQueryDto;
    }

    public static RtQueryDto CreateRtQueryDto(RtSimpleRtQuery rtQuery,
        IReadOnlyList<Tuple<CkTypeQueryColumn, AggregationTypesDto>> ckTypeQueryColumns)
    {
        // A factory, not one options object: every field of the query (rows with its aliases) builds its own
        // options, so siblings never share one mutable object.
        RtEntityQueryOptions CreateQueryOptions()
        {
            var queryOptions = RtEntityQueryOptions.Create();
            if (rtQuery.FieldFilter != null)
            {
                foreach (var fieldFilter in rtQuery.FieldFilter)
                {
                    queryOptions.FieldFilter(fieldFilter.AttributePath.ToPascalCase(),
                        StreamDataGraphQlMapper.MapCkFieldFilterOperator(fieldFilter.Operator),
                        fieldFilter.ComparisonValue);
                }
            }

            if (rtQuery.Sorting != null)
            {
                foreach (var sort in rtQuery.Sorting)
                {
                    queryOptions.SortOrder(sort.AttributePath.ToPascalCase(), (SortOrders)sort.SortOrder);
                }
            }

            if (rtQuery.NavigationFilterMode.HasValue)
            {
                queryOptions.UseNavigationFilterMode(
                    (NavigationFilterMode)(int)rtQuery.NavigationFilterMode.Value);
            }

            return queryOptions;
        }

        var rtQueryDto = new RtQueryDto
        {
            QueryRtId = rtQuery.RtId,
            AssociatedCkTypeId = rtQuery.QueryCkTypeId,
            Columns = ckTypeQueryColumns
                .Select(c => RtQueryColumnType.CreateRtQueryColumnDto(c.Item1, c.Item2)).ToList(),
            UserContext = new QueryUserContext(rtQuery, CreateQueryOptions, ckTypeQueryColumns)
        };

        return rtQueryDto;
    }

    private static void AddAggregationToResult(AggregationInput aggregateResult,
        Tuple<CkTypeQueryColumn, AggregationTypesDto> tuple)
    {
        switch (tuple.Item2)
        {
            case AggregationTypesDto.Count:
                aggregateResult.CountAttributePaths(tuple.Item1.Path);
                break;
            case AggregationTypesDto.Minimum:
                aggregateResult.MinAttributePaths(tuple.Item1.Path);
                break;
            case AggregationTypesDto.Maximum:
                aggregateResult.MaxAttributePaths(tuple.Item1.Path);
                break;
            case AggregationTypesDto.Average:
                aggregateResult.AvgAttributePaths(tuple.Item1.Path);
                break;
            case AggregationTypesDto.Sum:
                aggregateResult.SumAttributePaths(tuple.Item1.Path);
                break;
            default:
                throw AssetRepositoryException.AggregationTypeUnknown(tuple.Item2);
        }
    }

    private static void AddAggregationToGroupBy(FieldAggregationInput aggregateFieldGroupBy,
        Tuple<CkTypeQueryColumn, AggregationTypesDto> tuple)
    {
        switch (tuple.Item2)
        {
            case AggregationTypesDto.Count:
                aggregateFieldGroupBy.CountAttributePaths(tuple.Item1.Path);
                break;
            case AggregationTypesDto.Minimum:
                aggregateFieldGroupBy.MinAttributePaths(tuple.Item1.Path);
                break;
            case AggregationTypesDto.Maximum:
                aggregateFieldGroupBy.MaxAttributePaths(tuple.Item1.Path);
                break;
            case AggregationTypesDto.Average:
                aggregateFieldGroupBy.AvgAttributePaths(tuple.Item1.Path);
                break;
            case AggregationTypesDto.Sum:
                aggregateFieldGroupBy.SumAttributePaths(tuple.Item1.Path);
                break;
            default:
                throw AssetRepositoryException.AggregationTypeUnknown(tuple.Item2);
        }
    }

    public static RtQueryDto CreateRtQueryDto(RtGroupingAggregationRtQuery rtGroupingAggregationRtQuery,
        IReadOnlyList<Tuple<CkTypeQueryColumn, AggregationTypesDto>> ckTypeQueryColumns,
        IReadOnlyList<CkTypeQueryColumn> groupByColumns)
    {
        // A factory, not one options object: every field of the query (rows with its aliases) builds its own
        // options, so siblings never share one mutable object.
        RtEntityQueryOptions CreateQueryOptions()
        {
            var queryOptions = RtEntityQueryOptions.Create();
            if (rtGroupingAggregationRtQuery.FieldFilter != null)
            {
                foreach (var fieldFilter in rtGroupingAggregationRtQuery.FieldFilter)
                {
                    queryOptions.FieldFilter(fieldFilter.AttributePath.ToPascalCase(),
                        StreamDataGraphQlMapper.MapCkFieldFilterOperator(fieldFilter.Operator),
                        fieldFilter.ComparisonValue);
                }
            }

            if (rtGroupingAggregationRtQuery.NavigationFilterMode.HasValue)
            {
                queryOptions.UseNavigationFilterMode(
                    (NavigationFilterMode)(int)rtGroupingAggregationRtQuery.NavigationFilterMode.Value);
            }

            return queryOptions;
        }

        // Build columns list: groupBy columns first, then aggregation columns
        var columns = new List<RtQueryColumnDto>();
        columns.AddRange(groupByColumns.Select(RtQueryColumnType.CreateGroupByColumnDto));
        columns.AddRange(ckTypeQueryColumns.Select(c => RtQueryColumnType.CreateRtQueryColumnDto(c.Item1, c.Item2)));

        var rtQueryDto = new RtQueryDto
        {
            QueryRtId = rtGroupingAggregationRtQuery.RtId,
            AssociatedCkTypeId = rtGroupingAggregationRtQuery.QueryCkTypeId,
            Columns = columns,
            UserContext = new QueryUserContext(rtGroupingAggregationRtQuery, CreateQueryOptions, ckTypeQueryColumns, groupByColumns)
        };

        return rtQueryDto;
    }

    private class QueryUserContext(
        RtPersistentQuery rtPersistentQuery,
        Func<RtEntityQueryOptions> createQueryOptions,
        IReadOnlyList<Tuple<CkTypeQueryColumn, AggregationTypesDto>> ckTypeQueryColumns,
        IReadOnlyList<CkTypeQueryColumn>? groupByColumns = null)
    {
        public RtPersistentQuery RtPersistentQuery { get; } = rtPersistentQuery;

        /// <summary>
        ///     New, independent options of the persistent query definition - one per field resolver.
        /// </summary>
        public RtEntityQueryOptions CreateQueryOptions() => createQueryOptions();

        public IReadOnlyList<Tuple<CkTypeQueryColumn, AggregationTypesDto>> CkTypeQueryColumns { get; } =
            ckTypeQueryColumns;

        public IReadOnlyList<CkTypeQueryColumn>? GroupByColumns { get; } = groupByColumns;
    }
}