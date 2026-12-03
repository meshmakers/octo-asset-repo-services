using GraphQL;
using GraphQL.Types;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Mapping;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Methods;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.RequestHandling;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Inputs;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types;

// ReSharper disable once ClassNeverInstantiated.Global
internal sealed class RtQueryMutation : RtMutationBase
{
    public RtQueryMutation()
    {
        Name = "RtQueryMutations";


        Field<ListGraphType<NonNullGraphType<RtQueryRowDtoType>>>("create")
            .Description("Create entities of a runtime query.")
            .Argument<NonNullGraphType<ListGraphType<NonNullGraphType<RtQueryRowDtoInputType>>>>(Statics.EntitiesArg)
            .ResolveAsync(ResolveInsert);
        Field<ListGraphType<NonNullGraphType<RtQueryRowDtoType>>>("update")
            .Description("Updates entities of a runtime query.")
            .Argument<NonNullGraphType<ListGraphType<NonNullGraphType<RtQueryRowDtoUpdateType>>>>(Statics.EntitiesArg)
            .ResolveAsync(ResolveUpdate);
        Field<BooleanGraphType>("delete")
            .Description("Deletes entities of a runtime query.")
            .Argument<NonNullGraphType<ListGraphType<NonNullGraphType<RtEntityIdType>>>>(Statics.EntitiesArg)
            .ResolveAsync(ResolveDelete);
    }

    private async Task<object?> ResolveInsert(IResolveFieldContext<object?> context)
    {
        try
        {
            var ckCacheService = context.GetCkCacheService();
            var sessionAccessor = context.GetSessionAccessor();

            if (context.Parent == null)
            {
                throw AssetRepositoryException.ParentUnavailable();
            }

            var tenantContext = Helpers.GetTenantContext(context.UserContext);
            var tenantRepository = tenantContext.GetTenantRepository();
            var graphQlUserContext = (GraphQlUserContext)context.UserContext;

            var queryRtId = context.Parent.GetArgument<OctoObjectId>(Statics.RtIdArg);
            var inputObjects = context.GetArgument<List<RtSimpleQueryRowDto>>(Statics.EntitiesArg);

            var rtQuery = await PersistedQueryLookup.GetActiveAsync<RtSimpleRtQuery>(tenantRepository, sessionAccessor.Session, queryRtId);
            if (rtQuery == null)
            {
                throw AssetRepositoryException.QueryNotFound(queryRtId);
            }

            // The row ckTypeId is not validated against the query's type, so every row type is checked here: a type
            // whose method replaces the generic create is created through that method only (same refusal as the
            // generic creates, one shared check). Refused before anything is mapped or written.
            foreach (var rowCkTypeId in inputObjects.Select(r => r.CkTypeId).Distinct())
            {
                var replacedByMethod = GenericCreateReplacedByMethodGraphQlError.TryCreate(ckCacheService,
                    graphQlUserContext.TenantId, rowCkTypeId);
                if (replacedByMethod != null)
                {
                    context.Errors.Add(replacedByMethod);
                    return null;
                }
            }

            QueryMapperEngine queryMapperEngine = new QueryMapperEngine();
            var queryMapper = await queryMapperEngine.CreateQueryMapperAsync(ckCacheService, graphQlUserContext,
                rtQuery, tenantRepository, inputObjects, sessionAccessor);


            var entityUpdateInfos = new List<EntityUpdateInfo<RtEntity>>();
            var associationUpdateInfoList = new List<AssociationUpdateInfo>();

            var mappingResult = new MappingResult();

            foreach (var queryRowDto in inputObjects)
            {
                var rtEntity = await tenantRepository.CreateTransientRtEntityByRtCkIdAsync(queryRowDto.CkTypeId);

                await queryMapper.MapAsync(rtEntity, queryRowDto, associationUpdateInfoList, MappingMode.Insert,
                    mappingResult);

                entityUpdateInfos.Add(EntityUpdateInfo<RtEntity>.CreateInsert(rtEntity));
            }

            // If there were errors during navigation property resolution, we do not create any entities.
            if (mappingResult.Errors.Any())
            {
                throw NavigationPropertyException.MatchFailed(mappingResult);
            }

            // AB#6171: the file system rules live on the entity mutations; query rows cannot write files.
            Services.Files.FileSystemMutationGuard.EnsureNotInQueryMutation(
                entityUpdateInfos.Select(e => e.CkTypeId), associationUpdateInfoList);
            // AB#8042: query rows cannot write identity associations either.
            IdentityOwnedWriteGuard.EnsureAssociationsWritable(associationUpdateInfoList);
            // deploy-deciding communication types need CommunicationManagement or TenantManagement.
            await EnsureCommunicationWritesAllowedAsync(context, ckCacheService, tenantRepository,
                sessionAccessor.Session,
                CommunicationWriteRoleGuard.TargetsOf(entityUpdateInfos, associationUpdateInfoList));

            OperationResult operationResult = new();
            await tenantRepository.ApplyChangesAsync(sessionAccessor.Session, entityUpdateInfos,
                associationUpdateInfoList, operationResult);
            ResolveConnectionContextExtensions.ValidateOperationResult(operationResult);

            return await GetRtQueryRowResultSet(sessionAccessor.Session, ckCacheService, tenantRepository,
                entityUpdateInfos, queryRtId);
        }
        catch (Exception e)
        {
            return context.HandleException(e);
        }
    }


    private async Task<object?> ResolveDelete(IResolveFieldContext<object?> context)
    {
        try
        {
            var tenantContext = Helpers.GetTenantContext(context.UserContext);
            var tenantRepository = tenantContext.GetTenantRepository();

            var sessionAccessor = context.GetSessionAccessor();

            var inputObjects = context.GetArgument<List<RtEntityIdDto>>(Statics.EntitiesArg);

            var entityUpdateInfos = new List<EntityUpdateInfo<RtEntity>>();
            foreach (var rtEntityId in inputObjects)
            {
                entityUpdateInfos.Add(
                    EntityUpdateInfo<RtEntity>.CreateDelete(new RtEntityId(rtEntityId.CkTypeId, rtEntityId.RtId)));
            }

            // AB#6171: deleting files and folders goes through runtimeEntities.delete (recursive, erases bytes).
            Services.Files.FileSystemMutationGuard.EnsureNotInQueryMutation(
                entityUpdateInfos.Select(e => e.CkTypeId), []);
            // deploy-deciding communication types need CommunicationManagement or TenantManagement.
            await EnsureCommunicationWritesAllowedAsync(context, context.GetCkCacheService(), tenantRepository,
                sessionAccessor.Session, CommunicationWriteRoleGuard.TargetsOf(entityUpdateInfos, []));

            OperationResult operationResult = new();
            await tenantRepository.ApplyChangesAsync(sessionAccessor.Session, entityUpdateInfos, operationResult);
            ResolveConnectionContextExtensions.ValidateOperationResult(operationResult);

            return true;
        }
        catch (Exception e)
        {
            return context.HandleException(e);
        }
    }

    private async Task<object?> ResolveUpdate(IResolveFieldContext<object?> context)
    {
        try
        {
            var ckCacheService = context.GetCkCacheService();
            var sessionAccessor = context.GetSessionAccessor();

            if (context.Parent == null)
            {
                throw AssetRepositoryException.ParentUnavailable();
            }

            var tenantContext = Helpers.GetTenantContext(context.UserContext);
            var tenantRepository = tenantContext.GetTenantRepository();
            var graphQlUserContext = (GraphQlUserContext)context.UserContext;

            var queryRtId = context.Parent.GetArgument<OctoObjectId>(Statics.RtIdArg);
            var inputObjects = context.GetArgument<List<MutationDto<RtSimpleQueryRowDto>>>(Statics.EntitiesArg);

            var rtQuery = await PersistedQueryLookup.GetActiveAsync<RtSimpleRtQuery>(tenantRepository, sessionAccessor.Session, queryRtId);
            if (rtQuery == null)
            {
                throw AssetRepositoryException.QueryNotFound(queryRtId);
            }

            var mappingResult = new MappingResult();

            QueryMapperEngine queryMapperEngine = new QueryMapperEngine();
            var queryMapper = await queryMapperEngine.CreateQueryMapperAsync(ckCacheService, graphQlUserContext,
                rtQuery, tenantRepository, inputObjects.Select(i => i.Item).ToList(), sessionAccessor);


            var entityUpdateInfos = new List<EntityUpdateInfo<RtEntity>>();
            var associationUpdateInfoList = new List<AssociationUpdateInfo>();
            foreach (var mutationDto in inputObjects)
            {
                var rtEntityId = new RtEntityId(mutationDto.Item.CkTypeId, mutationDto.RtId);
                var document = new RtEntity
                {
                    RtId = mutationDto.RtId,
                    CkTypeId = mutationDto.Item.CkTypeId
                };

                // AB#8322: a cell writes one member of a record; start from the stored record so that the other
                // members - also the MethodOnly / Hidden / ReadOnly ones the caller cannot write - keep their values.
                await CopyStoredRecordsAsync(ckCacheService, graphQlUserContext.TenantId, tenantRepository,
                    sessionAccessor.Session, rtEntityId, document, mutationDto.Item);

                await queryMapper.MapAsync(document, mutationDto.Item, associationUpdateInfoList, MappingMode.Update,
                    mappingResult);

                if (document.Attributes.Any())
                {
                    entityUpdateInfos.Add(EntityUpdateInfo<RtEntity>.CreateUpdate(rtEntityId, document));
                }
            }

            // If there were errors during navigation property resolution, we do not update any entities.
            if (mappingResult.Errors.Any())
            {
                throw NavigationPropertyException.MatchFailed(mappingResult);
            }

            // AB#6171: the file system rules live on the entity mutations; query rows cannot write files.
            Services.Files.FileSystemMutationGuard.EnsureNotInQueryMutation(
                inputObjects.Select(i => i.Item.CkTypeId), associationUpdateInfoList);
            // AB#8042: query rows cannot write identity associations either.
            IdentityOwnedWriteGuard.EnsureAssociationsWritable(associationUpdateInfoList);
            // deploy-deciding communication types need CommunicationManagement or TenantManagement.
            await EnsureCommunicationWritesAllowedAsync(context, ckCacheService, tenantRepository,
                sessionAccessor.Session,
                CommunicationWriteRoleGuard.TargetsOf(entityUpdateInfos, associationUpdateInfoList));

            OperationResult operationResult = new();
            await tenantRepository.ApplyChangesAsync(sessionAccessor.Session, entityUpdateInfos,
                associationUpdateInfoList,
                operationResult);
            ResolveConnectionContextExtensions.ValidateOperationResult(operationResult);

            return await GetRtQueryRowResultSet(sessionAccessor.Session, ckCacheService, tenantRepository,
                entityUpdateInfos, queryRtId);
        }
        catch (Exception e)
        {
            return context.HandleException(e);
        }
    }

    /// <summary>
    ///     AB#8322: copies the stored values of the record attributes whose members the row writes into the update document
    ///     (<see cref="QueryRowRecordMerge" />). Reads the stored entity only when a cell writes a record member.
    /// </summary>
    private static async Task CopyStoredRecordsAsync(ICkCacheService ckCacheService, string tenantId,
        ITenantRepository repository, IOctoSession session, RtEntityId rtEntityId, RtEntity document,
        RtSimpleQueryRowDto row)
    {
        if (row.Cells == null || !ckCacheService.TryGetRtCkType(tenantId, rtEntityId.CkTypeId, out var ckTypeGraph))
        {
            return;
        }

        var recordAttributes =
            QueryRowRecordMerge.RecordAttributesWithMemberPaths(ckTypeGraph, row.Cells.Select(c => c.AttributePath));
        if (recordAttributes.Count == 0)
        {
            return;
        }

        var stored = await repository.GetRtEntityByRtIdAsync(session, rtEntityId);
        QueryRowRecordMerge.CopyStoredRecords(ckCacheService, tenantId, ckTypeGraph, document, stored,
            recordAttributes);
    }
}