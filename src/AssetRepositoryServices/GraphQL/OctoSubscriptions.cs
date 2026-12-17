using System.Reactive.Linq;
using GraphQL;
using GraphQL.Resolvers;
using GraphQL.Types;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Caches;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Enums;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Inputs;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Scalars;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL;

/// <summary>
///     Implements GraphQL subscriptions
/// </summary>
[DoNotRegister]
internal class OctoSubscriptions : ObjectGraphType<object>
{
    /// <summary>
    ///     Constructor
    /// </summary>
    /// <param name="graphTypesCache">The graph type cache</param>
    public OctoSubscriptions(IGraphTypesCache graphTypesCache)
    {
        foreach (var rtEntityDtoType in graphTypesCache.GetTypes())
            // ReSharper disable once VirtualMemberCallInConstructor
        {
            AddField(new FieldType
            {
                Name = $"{rtEntityDtoType.Name}Events",
                Arguments = new QueryArguments(
                    new QueryArgument<OctoObjectIdType> { Name = Statics.RtIdArg },
                    new QueryArgument<NonNullGraphType<ListGraphType<UpdateTypesDtoType>>>
                        { Name = Statics.UpdateTypesArg },
                    new QueryArgument<ListGraphType<FieldFilterDtoType>> { Name = Statics.FieldBeforeFilterArg },
                    new QueryArgument<ListGraphType<FieldFilterDtoType>> { Name = Statics.FieldFilterArg }
                ),
                ResolvedType =
                    new DynamicUpdateMessageDtoType<RtEntityUpdateItemDto>(
                        new RtEntityUpdateItemDtoType(rtEntityDtoType)),
                Resolver = new FuncFieldResolver<DynamicUpdateMessageDto<RtEntityUpdateItemDto>>(ResolveMessage),
                StreamResolver = new SourceStreamResolver<DynamicUpdateMessageDto<RtEntityUpdateItemDto>>(Subscribe)
            }).AddMetadata(Statics.CkId, rtEntityDtoType.CkTypeId.ToRtCkId().SemanticVersionedFullName);
        }
    }

    private IObservable<DynamicUpdateMessageDto<RtEntityUpdateItemDto>> Subscribe(IResolveFieldContext context)
    {
        var tenantContext = Helpers.GetTenantContext(context.UserContext);

        var ckId = context.FieldDefinition.GetMetadata<string>(Statics.CkId);
        var rtId = context.GetArgument<OctoObjectId?>(Statics.RtIdArg);

        // AB#4987 (K3 v1): change events bypass the data-permission read filter, so subscriptions on
        // protected types require a full-scope Read grant at subscribe time. Blocking here matches
        // the established synchronous style of this resolver (see messages.Result below).
        if (context.UserContext is GraphQlUserContext graphQlUserContext)
        {
            DataPermissionStreamGuard
                .EnsureSubscriptionAllowedAsync(context, graphQlUserContext, new RtCkId<CkTypeId>(ckId))
                .GetAwaiter().GetResult();
        }

        ICollection<FieldFilter>? beforeFieldFilters = null;
        ICollection<FieldFilter>? fieldFilters = null;
        if (context.TryGetArgument(Statics.FieldBeforeFilterArg,
                out IEnumerable<FieldFilterDto>? beforeFieldFilterDtoList))
        {
            beforeFieldFilters = new List<FieldFilter>();
            foreach (var beforeFieldFilterDto in beforeFieldFilterDtoList)
            {
                beforeFieldFilters.Add(
                    new FieldFilter(beforeFieldFilterDto.AttributePath.ToPascalCase(),
                        beforeFieldFilterDto.Operator.ToFieldFilterOperator(), beforeFieldFilterDto.ComparisonValue));
            }
        }

        if (context.TryGetArgument(Statics.FieldFilterArg, out IEnumerable<FieldFilterDto>? fieldFilterDtoList))
        {
            fieldFilters = new List<FieldFilter>();
            foreach (var fieldFilterDto in fieldFilterDtoList)
            {
                fieldFilters.Add(
                    new FieldFilter(fieldFilterDto.AttributePath.ToPascalCase(),
                        fieldFilterDto.Operator.ToFieldFilterOperator(), fieldFilterDto.ComparisonValue));
            }
        }

        // AB#5528: change-stream filters on a Secret attribute only support IS_NULL / IS_NOT_NULL. The
        // watch filter is evaluated outside the query path, so the GraphQL guard is the only check here.
        if (context.UserContext is GraphQlUserContext secretGuardContext)
        {
            var ckCacheService = context.GetCkCacheService();
            SecretQueryGuard.EnsureFilterable(ckCacheService, secretGuardContext.TenantId,
                new RtCkId<CkTypeId>(ckId), beforeFieldFilters);
            SecretQueryGuard.EnsureFilterable(ckCacheService, secretGuardContext.TenantId,
                new RtCkId<CkTypeId>(ckId), fieldFilters);
        }

        var updateTypeDtoList = context.GetArgument<ICollection<UpdateTypesDto>>(Statics.UpdateTypesArg);
        var updateType = UpdateTypes.Undefined;
        foreach (var updateTypeDto in updateTypeDtoList)
        {
            updateType |= (UpdateTypes)updateTypeDto;
        }

        var watchStreamFilter = new WatchStreamFilter
        {
            UpdateTypes = updateType,
            RtId = rtId,
            BeforeFieldFilterCriteria = beforeFieldFilters != null
                ? FieldFilterCriteria.Create().Fields(beforeFieldFilters)
                : null,
            FieldFilterCriteria = fieldFilters != null
                ? FieldFilterCriteria.Create().Fields(fieldFilters)
                : null
        };

        var tenantRepository = tenantContext.GetTenantRepository();

        // AB#10501: the repository judges the caller's read rule (data policies and the default reader rule) at
        // subscribe time too, as a second line behind the guard above; its refusal is the same FORBIDDEN error.
        IUpdateStream<RtEntity> stream;
        using (var session = tenantRepository.GetSession(Helpers.GetSecurityContext(context.UserContext)))
        {
            try
            {
                stream = tenantRepository.WatchRtEntitiesAsync(session, ckId, watchStreamFilter,
                    context.CancellationToken).GetAwaiter().GetResult();
            }
            catch (ReadAccessDeniedException e)
            {
                throw new ExecutionError(e.Message) { Code = Statics.GraphQlForbidden };
            }
        }

        var observable = stream.GetUpdates().Select(x => new DynamicUpdateMessageDto<RtEntityUpdateItemDto>
        {
            Items = new List<RtEntityUpdateItemDto>
            {
                new() { UserContext = x.Document, UpdateState = (UpdateTypesDto)x.UpdateType }
            }
        });

        return observable;
    }

    private DynamicUpdateMessageDto<RtEntityUpdateItemDto>? ResolveMessage(IResolveFieldContext context)
    {
        var message = context.Source as DynamicUpdateMessageDto<RtEntityUpdateItemDto>;

        return message;
    }
}