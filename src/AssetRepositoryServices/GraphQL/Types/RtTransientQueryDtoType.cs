using AssetRepositoryServices.Resources;
using GraphQL.Builders;
using GraphQL.Types;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Inputs;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Scalars;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types;

/// <summary>
///     Implements the GraphQL type for <see cref="RtTransientQueryDto" />.
/// </summary>
// ReSharper disable once ClassNeverInstantiated.Global
internal sealed class RtTransientQueryDtoType : ObjectGraphType<RtTransientQueryDto>
{
    private readonly ILogger<RtTransientQueryDtoType> _logger;

    /// <summary>
    ///     Constructor
    /// </summary>
    public RtTransientQueryDtoType(ILogger<RtTransientQueryDtoType> logger)
    {
        _logger = logger;
        Name = "RtTransientQuery";
        Description = AssetTexts.Graphql_RtQuery_Description;
        Field(d => d.AssociatedCkTypeId, typeof(NonNullGraphType<RtCkIdGraph<CkTypeId>>));
        Field(d => d.Columns, typeof(NonNullGraphType<ListGraphType<NonNullGraphType<RtQueryColumnType>>>));

        Connection<NonNullGraphType<QueryAggregationResultType>>("Aggregations")
            .Argument<NonNullGraphType<ResultAggregationInputDtoType>>(Statics.AggregationsArg,
                AssetTexts.Graphql_Type_Filter_Aggregations_Description)
            .ResolveAsync(ResolveRtQueryAggregationAsync);
        Connection<NonNullGraphType<RtQueryRowDtoType>>("Rows")
            .ResolveAsync(ResolveRtQueryRowsAsync);
    }

    private async Task<object?> ResolveRtQueryAggregationAsync(IResolveConnectionContext<RtTransientQueryDto?> context)
    {
        try
        {
            _logger.LogDebug("GraphQL query handling for runtime aggregation started");
            var ckCacheService = context.GetCkCacheService();
            var sessionAccessor = context.GetSessionAccessor();

            var graphQlUserContext = (GraphQlUserContext)context.UserContext;

            if (context.Source is not { } rtTransientQueryDto)
            {
                throw AssetRepositoryException.SourceNotSet();
            }

            if (rtTransientQueryDto.UserContext is not QueryUserContext queryUserContext)
            {
                throw AssetRepositoryException.UserContextNotSet();
            }

            var tenantRepository = graphQlUserContext.TenantContext.GetTenantRepository();

            var offset = context.GetOffset();
            // Every field works on its own options (AB#11212): nothing a sibling field adds leaks into this read.
            var queryOptions = context.GetQueryOptions(queryUserContext.CreateQueryOptions());
            SecretQueryGuard.EnsureQueryable(ckCacheService, tenantRepository.TenantId,
                rtTransientQueryDto.AssociatedCkTypeId, queryOptions);

            var columnPaths = rtTransientQueryDto.Columns.Select(column => column.AttributePath);
            var fieldFilterPaths = queryOptions.FieldFilters?.Select(ff => ff.AttributePath) ?? [];
            var roleIdDirectionPairs = RtPathEvaluator.TokenizeAndGetNavigationPairsByRtCkId(ckCacheService,
                tenantRepository.TenantId, rtTransientQueryDto.AssociatedCkTypeId,
                columnPaths.Concat(fieldFilterPaths));

            var resultSet = await tenantRepository.GetRtEntitiesGraphByTypeAsync(sessionAccessor.Session,
                rtTransientQueryDto.AssociatedCkTypeId, queryOptions,
                roleIdDirectionPairs, offset, context.First);

            if (resultSet.AggregationResult == null)
            {
                throw AssetRepositoryException.AggregationResultNull();
            }


            _logger.LogDebug("GraphQL query handling returning data");
            return ConnectionUtils.ToOctoConnection([
                    new QueryAggregationResult(
                        resultSet.TotalCount,
                        resultSet.AggregationResult.CountStatistics,
                        resultSet.AggregationResult.MinStatistics,
                        resultSet.AggregationResult.MaxStatistics,
                        resultSet.AggregationResult.AvgStatistics,
                        resultSet.AggregationResult.SumStatistics,
                        resultSet.FieldAggregationResult)
                ]
                , context,
                0, 1, resultSet.AggregationResult,
                resultSet.FieldAggregationResult);
        }
        catch (Exception e)
        {
            return context.HandleException(e);
        }
    }

    private async Task<object?> ResolveRtQueryRowsAsync(IResolveConnectionContext<RtTransientQueryDto?> context)
    {
        try
        {
            _logger.LogDebug("GraphQL query handling for runtime rows started");

            var ckCacheService = context.GetCkCacheService();
            var sessionAccessor = context.GetSessionAccessor();

            var graphQlUserContext = (GraphQlUserContext)context.UserContext;

            if (context.Source is not { } rtTransientQueryDto)
            {
                throw AssetRepositoryException.SourceNotSet();
            }

            if (rtTransientQueryDto.UserContext is not QueryUserContext queryUserContext)
            {
                throw AssetRepositoryException.UserContextNotSet();
            }

            var tenantRepository = graphQlUserContext.TenantContext.GetTenantRepository();

            var offset = context.GetOffset();
            // The groups of a grouping aggregation are paged in memory after the read (the read itself is unpaged).
            var groupOffset = offset;
            var first = context.First;
            // Every field works on its own options (AB#11212): the aggregation specs, attribute selection and
            // navigation filter mode of these rows never reach a sibling field's read, and theirs never reach this one.
            var queryOptions = queryUserContext.CreateQueryOptions();

            if (queryUserContext.QueryType == QueryType.Aggregation)
            {
                offset = null;
                first = null;
                var aggregateResult = queryOptions.AggregateResult();

                // Add aggregation definitions to query options
                foreach (var tuple in queryUserContext.CkTypeQueryColumns)
                {
                    AddAggregationToResult(aggregateResult, tuple);
                }
            }
            else if (queryUserContext.QueryType == QueryType.GroupingAggregation)
            {
                offset = null;
                first = null;
                if (queryUserContext.GroupByColumns == null)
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

            var columnPaths = rtTransientQueryDto.Columns.Select(column => column.AttributePath);

            // The rows read only the attributes of their columns (and group-by columns) when every path of the
            // query is a plain root attribute; any other path reads every attribute (fail open).
            context.SelectColumnAttributes(queryOptions, columnPaths
                .Concat(queryUserContext.CkTypeQueryColumns.Select(c => c.Item1.Path))
                .Concat(queryUserContext.GroupByColumns?.Select(c => c.Path) ?? []),
                ckCacheService.GetRtCkType(tenantRepository.TenantId, rtTransientQueryDto.AssociatedCkTypeId));

            var fieldFilters = queryOptions.FieldFilters ?? new List<FieldFilter>();
            var roleIdDirectionPairs = RtPathEvaluator.TokenizeAndGetNavigationPairsByRtCkId(ckCacheService,
                tenantRepository.TenantId, rtTransientQueryDto.AssociatedCkTypeId,
                columnPaths, fieldFilters);

            // For N:M column-only navigation pairs (no field filter, default totalCount >= 0)
            // and for value navigation across N-multiplicity associations (AB#4323),
            // use Include mode so entities without associations are not filtered out
            if (roleIdDirectionPairs.Any(np =>
                    np.AssociationCountFilter is { Operator: FieldFilterOperator.GreaterEqualThan, ComparisonValue: 0 } ||
                    QueryColumnPathResolver.IsFirstMatchValueNavigation(np, ckCacheService,
                        tenantRepository.TenantId)))
            {
                queryOptions.UseNavigationFilterMode(NavigationFilterMode.Include);
            }

            // A selection of totalCount and/or pageInfo alone is answered from a server-side count; no row is loaded.
            var countOnly = await RtQueryDtoType.TryCountRowsAsync(context, tenantRepository, sessionAccessor.Session,
                rtTransientQueryDto.AssociatedCkTypeId, queryOptions, roleIdDirectionPairs,
                queryUserContext.QueryType != QueryType.Standard);
            if (countOnly != null)
            {
                _logger.LogDebug("GraphQL query handling returning the total count only");
                return countOnly;
            }

            // AB#8896: the rows of a standard query are counted only when the selection needs the total.
            var resultSet = await tenantRepository.GetRtEntitiesGraphByTypeAsync(sessionAccessor.Session,
                rtTransientQueryDto.AssociatedCkTypeId, queryOptions,
                roleIdDirectionPairs, offset, first,
                queryUserContext.QueryType != QueryType.Standard || context.IsTotalCountNeeded());

            if (queryUserContext.QueryType == QueryType.Aggregation)
            {
                _logger.LogDebug("GraphQL query handling returning aggregation data");

                if (resultSet.AggregationResult == null)
                {
                    throw AssetRepositoryException.AggregationResultNull();
                }

                return ConnectionUtils.ToConnection(
                [
                    RtAggregationQueryRowDtoType.CreateRtQueryRowDto(tenantRepository.TenantId,
                        rtTransientQueryDto.AssociatedCkTypeId, resultSet.AggregationResult,
                        queryUserContext.CkTypeQueryColumns)
                ], context, 0, 1);
            }

            if (queryUserContext.QueryType == QueryType.GroupingAggregation)
            {
                _logger.LogDebug("GraphQL query handling returning grouping aggregation data");

                if (resultSet.FieldAggregationResult == null)
                {
                    throw AssetRepositoryException.FieldAggregationResultNull();
                }

                var fieldAggregationResults = resultSet.FieldAggregationResult.ToList();
                var totalCount = fieldAggregationResults.Count;
                var currentOffset = groupOffset.GetValueOrDefault(0);

                // Apply paging to field aggregation results
                var pagedResults = fieldAggregationResults
                    .Skip(currentOffset)
                    .Take(context.First ?? totalCount)
                    .Select(fieldAggResult =>
                        RtGroupingAggregationQueryRowDtoType.CreateRtQueryRowDto(tenantRepository.TenantId,
                            rtTransientQueryDto.AssociatedCkTypeId, fieldAggResult,
                            queryUserContext.CkTypeQueryColumns));

                return ConnectionUtils.ToConnection(pagedResults, context,
                    totalCount > 0 ? currentOffset : 0, totalCount);
            }

            _logger.LogDebug("GraphQL query handling returning data");
            var items = resultSet.Items.ToList();
            var total = ConnectionUtils.TotalCoveringThePage(resultSet.TotalCount, offset.GetValueOrDefault(0),
                items.Count);
            return ConnectionUtils.ToOctoConnection(
                items.Select((entity, _) =>
                    RtSimpleQueryRowDtoType.CreateRtQueryRowDto(tenantRepository.TenantId, entity,
                        queryUserContext.CkTypeQueryColumns)), context,
                total > 0 ? offset.GetValueOrDefault(0) : 0, total,
                resultSet.AggregationResult, resultSet.FieldAggregationResult);
        }
        catch (Exception e)
        {
            return context.HandleException(e);
        }
    }

    public static RtTransientQueryDto CreateTransientRtQueryDto(QueryType queryType, RtCkId<CkTypeId> ckTypeId,
        Func<RtEntityQueryOptions> createQueryOptions,
        IReadOnlyList<Tuple<CkTypeQueryColumn, AggregationTypesDto>> ckTypeQueryColumns,
        IReadOnlyList<CkTypeQueryColumn>? groupByColumns = null)
    {
        var columns = new List<RtQueryColumnDto>();

        // For grouping aggregation, add the groupBy columns first
        if (queryType == QueryType.GroupingAggregation && groupByColumns != null)
        {
            columns.AddRange(groupByColumns.Select(RtQueryColumnType.CreateGroupByColumnDto));
        }

        // Then add the aggregation columns
        columns.AddRange(ckTypeQueryColumns.Select(c => RtQueryColumnType.CreateRtQueryColumnDto(c.Item1, c.Item2)));

        var rtTransientQueryDto = new RtTransientQueryDto
        {
            AssociatedCkTypeId = ckTypeId,
            Columns = columns,
            UserContext = new QueryUserContext(queryType, createQueryOptions, ckTypeQueryColumns, groupByColumns)
        };

        return rtTransientQueryDto;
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

    private class QueryUserContext(
        QueryType queryType,
        Func<RtEntityQueryOptions> createQueryOptions,
        IReadOnlyList<Tuple<CkTypeQueryColumn, AggregationTypesDto>> ckTypeQueryColumns,
        IReadOnlyList<CkTypeQueryColumn>? groupByColumns = null)
    {
        public QueryType QueryType { get; } = queryType;

        /// <summary>
        ///     New, independent options of the transient query's own arguments - one per field resolver (AB#11212).
        /// </summary>
        public RtEntityQueryOptions CreateQueryOptions() => createQueryOptions();

        public IReadOnlyList<Tuple<CkTypeQueryColumn, AggregationTypesDto>> CkTypeQueryColumns { get; } = ckTypeQueryColumns;
        public IReadOnlyList<CkTypeQueryColumn>? GroupByColumns { get; } = groupByColumns;
    }

    internal enum QueryType
    {
        Standard,
        Aggregation,
        GroupingAggregation
    }
}