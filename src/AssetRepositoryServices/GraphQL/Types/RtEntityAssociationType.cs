using AssetRepositoryServices.Resources;
using GraphQL;
using GraphQL.Builders;
using GraphQL.DataLoader;
using GraphQL.Types;
using Meshmakers.Common.Shared;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Caches;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Inputs;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Scalars;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

#pragma warning disable 1591

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types;

[DoNotRegister]
internal class RtEntityAssociationType : ObjectGraphType
{
    private readonly GraphDirections _graphDirection;
    private readonly RtCkId<CkTypeId> _originCkId;
    private readonly RtCkId<CkAssociationRoleId> _roleId;

    public RtEntityAssociationType(string name, string description, IGraphTypesCache entityDtoCache,
        IEnumerable<RtEntityDtoType> rtEntityDtoTypes, RtCkId<CkTypeId> originCkId, RtCkId<CkAssociationRoleId> roleId,
        GraphDirections graphDirection)
    {
        _originCkId = originCkId;
        _roleId = roleId;
        _graphDirection = graphDirection;
        ArgumentValidation.ValidateString(nameof(name), name);
        ArgumentValidation.ValidateString(nameof(description), description);

        Name = name;
        Description = description;

        foreach (var rtEntityDtoType in rtEntityDtoTypes)
        {
            this.Connection<object?, IGraphType, RtEntityDto>(entityDtoCache, rtEntityDtoType, rtEntityDtoType.Name)
                .AddMetadata(Statics.CkId, rtEntityDtoType.CkTypeId.ToRtCkId())
                // No multiplicity is known here, so the guard treats the connection as to-many.
                .AddMetadata(Statics.NestedNavigation, RuntimeQueryEntryPoint.NestedTypedNavigation)
                .Argument<OctoObjectIdType>(Statics.RtIdArg, "Returns the entity with the given rtId.")
                .Argument<ListGraphType<OctoObjectIdType>>(Statics.RtIdsArg,
                    "Returns entities with the given rtIds.")
                .Argument<SearchFilterDtoType>(Statics.SearchFilterArg, "Filters items based on text search")
                .Argument<ListGraphType<SortDtoType>>(Statics.SortOrderArg, "Sort order for items")
                .Argument<ListGraphType<FieldFilterDtoType>>(Statics.FieldFilterArg,
                    "Filters items based on field compare")
                .Argument<ResultAggregationInputDtoType>(Statics.AggregationsArg,
                    AssetTexts.Graphql_Type_Filter_AttributeNameContainsFilter_Description)
                .Resolve(ResolveRtEntitiesQuery);
        }
    }

    private object ResolveRtEntitiesQuery(IResolveConnectionContext<RtEntityDto> ctx)
    {
        var targetCkId = ctx.GetMetadataValue<RtCkId<CkTypeId>>(Statics.CkId);
        var offset = ctx.GetOffset();
        // The targets are read with the attributes their own selection set asks for.
        var queryOptions = ctx.SelectRequestedAttributes(ctx.GetQueryOptions());
        // CK v2 (review H1): the repository does not know Hidden - guard before the options reach it.
        AccessQueryGuard.EnsureQueryOptionsAllowed(ctx.GetCkCacheService(), ((GraphQlUserContext)ctx.UserContext).TenantId,
            targetCkId, queryOptions);

        ctx.TryGetArgument(Statics.RtIdArg, out OctoObjectId? key);
        ctx.TryGetArgument(Statics.RtIdsArg, null, out IEnumerable<OctoObjectId>? keys);
        var keysList = keys?.Select(x => x).ToList();
        if (key != null)
        {
            keysList ??= new List<OctoObjectId>();
            keysList.Add(key.Value);
        }

        var sessionAccessor = ctx.GetSessionAccessor();

        var dataLoaderAccessor = ctx.RequestServices?.GetRequiredService<IDataLoaderContextAccessor>();
        if (dataLoaderAccessor?.Context == null)
        {
            throw AssetRepositoryException.DataLoaderContextUnavailable();
        }

        var graphQlContext = (GraphQlUserContext)ctx.UserContext;
        var tenantRepository = graphQlContext.TenantContext.GetTenantRepository();
        // totalCount alone asks for the count-only form (take 0), which loads no target.
        var take = ctx.GetAssociationTake();
        // Cache key covers all query parameters, see AB#4532
        var cacheKey =
            $"AssocTyped_{_originCkId}_{targetCkId}_{_roleId}_{_graphDirection}_{offset}_{take}_{QueryOptionsBatchKey.Create(queryOptions)}_{string.Join(",", keysList?.Select(k => k.ToString()) ?? [])}";

        var loader = dataLoaderAccessor.Context.GetOrAddBatchLoader<RtEntityId, IResultSet<RtEntity>>(
            cacheKey, async rtIds =>
                await tenantRepository.GetRtAssociationTargetsAsync(sessionAccessor.Session,
                    rtIds.Select(x => x.RtId), _originCkId, _roleId, targetCkId, _graphDirection, keysList,
                    queryOptions, offset, take)
        );

        var dataLoaderResult = loader.LoadAsync(ctx.Source.ToRtEntityId());

        return dataLoaderResult.Then(resultSet => take == 0
            ? ConnectionUtils.ToCountOnlyOctoConnection<RtEntityDto, RtEntityDto>(ctx, resultSet.TotalCount)
            : ConnectionUtils.ToNestedOctoConnection(
                resultSet.Items.Select(RtEntityDtoType.CreateRtEntityDto), ctx,
                offset.GetValueOrDefault(0), (int)resultSet.TotalCount,
                resultSet.AggregationResult, resultSet.FieldAggregationResult));
    }
}