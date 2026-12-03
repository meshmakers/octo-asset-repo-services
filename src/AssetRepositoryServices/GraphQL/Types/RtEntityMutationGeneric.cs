using AssetRepositoryServices.Resources;
using GraphQL;
using GraphQL.Types;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Methods;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Enums;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.Files;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Inputs;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types;

internal sealed class RtEntityMutationGeneric : RtMutationBase
{
    public RtEntityMutationGeneric()
    {
        Name = "RtEntityMutations";

        // Create mutation - use Type to let GraphQL.NET resolve the type from the schema
        var createArgument =
            new QueryArgument(typeof(NonNullGraphType<ListGraphType<RtEntityDtoGenericInputType>>))
                { Name = Statics.EntitiesArg, Description = AssetTexts.Graphql_Arguments_Entities_Description };
        this.FieldAsyncByType("create",
            AssetTexts.Graphql_RtEntityMutationGeneric_CreateOperation_Description,
            typeof(ListGraphType<RtEntityGenericDtoType>),
            new QueryArguments(createArgument), ResolveCreate);

        // Update mutation - use Type to let GraphQL.NET resolve the type from the schema
        var updateArgument =
            new QueryArgument(typeof(NonNullGraphType<ListGraphType<RtEntityDtoGenericUpdateType>>))
                { Name = Statics.EntitiesArg, Description = AssetTexts.Graphql_Arguments_Entities_Description };
        this.FieldAsyncByType("update",
            AssetTexts.Graphql_RtEntityMutationGeneric_UpdateOperation_Description,
            typeof(ListGraphType<RtEntityGenericDtoType>),
            new QueryArguments(updateArgument), ResolveUpdate);

        // Delete mutation
        var deleteArgument =
            new QueryArgument(typeof(NonNullGraphType<ListGraphType<RtEntityIdType>>))
                { Name = Statics.EntitiesArg, Description = AssetTexts.Graphql_Arguments_Entities_Description };
        var strategyArgument =
            new QueryArgument(typeof(DeleteOptionsDtoType))
            {
                Name = Statics.OptionsArg, DefaultValue = DeleteStrategies.Archive,
                Description = AssetTexts.Graphql_Arguments_Options_Description
            };
        this.FieldAsync("delete",
            AssetTexts.Graphql_RtEntityMutationGeneric_DeleteOperation_Description,
            new BooleanGraphType(),
            new QueryArguments(deleteArgument, strategyArgument), ResolveDelete);
    }

    private async ValueTask<object?> ResolveCreate(IResolveFieldContext<object?> arg)
    {
        var ckCacheService = arg.GetCkCacheService();
        var sessionAccessor = arg.GetSessionAccessor();

        var tenantContext = Helpers.GetTenantContext(arg.UserContext);
        var tenantRepository = tenantContext.GetTenantRepository();
        var graphQlUserContext = (GraphQlUserContext)arg.UserContext;

        var inputObjects = arg.GetArgument<List<RtEntityDto>>(Statics.EntitiesArg);

        if (inputObjects.Count == 0)
        {
            return new List<RtEntityDto>();
        }

        // Validate all entities have the same CkTypeId
        var firstCkTypeId = inputObjects[0].CkTypeId;
        if (inputObjects.Any(e => !e.CkTypeId.Equals(firstCkTypeId)))
        {
            arg.Errors.Add(new ExecutionError("All entities must have the same CkTypeId.")
                { Code = Statics.GraphQlInvalidArguments });
            return null;
        }

        // AB#7025: a type whose method replaces the generic create is created through that method only.
        var replacedByMethod = GenericCreateReplacedByMethodGraphQlError.TryCreate(ckCacheService,
            graphQlUserContext.TenantId, firstCkTypeId);
        if (replacedByMethod != null)
        {
            arg.Errors.Add(replacedByMethod);
            return null;
        }

        try
        {
            var entityUpdateInfos = new List<EntityUpdateInfo<RtEntity>>();
            var associationUpdateInfoList = new List<AssociationUpdateInfo>();
            foreach (var rtEntityDto in inputObjects)
            {
                var rtEntity = await tenantRepository.CreateTransientRtEntityByRtCkIdAsync(rtEntityDto.CkTypeId);
                await RtEntityFromInputObjectAsync(ckCacheService, graphQlUserContext.TenantId, rtEntity, rtEntityDto,
                    associationUpdateInfoList, isCreate: true);
                entityUpdateInfos.Add(EntityUpdateInfo<RtEntity>.CreateInsert(rtEntity));
            }

            // AB#6171: file system rules for System.Files entities (root role, unique names per folder).
            if (FileSystemMutationGuard.Applies(firstCkTypeId, associationUpdateInfoList))
            {
                await arg.GetFileSystemMutationGuard().BeforeCreateAsync(tenantRepository, sessionAccessor.Session,
                    Helpers.GetSecurityContext(arg.UserContext), entityUpdateInfos, associationUpdateInfoList);
            }

            var deleteAssociations =
                associationUpdateInfoList.Where(x => x.ModOption == AssociationModOptionsDto.Delete);
            if (deleteAssociations.Any())
            {
                arg.Errors.Add(new ExecutionError("Delete operations during creation are not supported.")
                    { Code = Statics.GraphQlDeleteOperationsNotSupported });
                return null;
            }

            OperationResult operationResult = new();
            // AB#6171: a data-permission denial on files and folders answers FORBIDDEN (no rtIds named).
            await ApplyChangesAsync(arg, ckCacheService, tenantRepository, sessionAccessor.Session, entityUpdateInfos,
                associationUpdateInfoList, operationResult, FileSystemMutationGuard.Applies(firstCkTypeId, associationUpdateInfoList));

            return await GetResultSet(sessionAccessor.Session, tenantRepository, entityUpdateInfos);
        }
        catch (Exception e)
        {
            return arg.HandleException(e);
        }
    }

    private async ValueTask<object?> ResolveUpdate(IResolveFieldContext<object?> arg)
    {
        var ckCacheService = arg.GetCkCacheService();
        var sessionAccessor = arg.GetSessionAccessor();

        var tenantContext = Helpers.GetTenantContext(arg.UserContext);
        var tenantRepository = tenantContext.GetTenantRepository();
        var graphQlUserContext = (GraphQlUserContext)arg.UserContext;

        var inputObjects = arg.GetArgument<List<MutationDto<RtEntityDto>>>(Statics.EntitiesArg);

        if (inputObjects.Count == 0)
        {
            return new List<RtEntityDto>();
        }

        // Validate all entities have the same CkTypeId
        var firstCkTypeId = inputObjects[0].Item.CkTypeId;
        if (inputObjects.Any(e => !e.Item.CkTypeId.Equals(firstCkTypeId)))
        {
            arg.Errors.Add(new ExecutionError("All entities must have the same CkTypeId.")
                { Code = Statics.GraphQlInvalidArguments });
            return null;
        }

        try
        {
            var entityUpdateInfos = new List<EntityUpdateInfo<RtEntity>>();
            var associationUpdateInfoList = new List<AssociationUpdateInfo>();
            foreach (var mutationDto in inputObjects)
            {
                var ckTypeId = mutationDto.Item.CkTypeId;
                var rtEntityId = new RtEntityId(ckTypeId, mutationDto.RtId);
                var document = new RtEntity
                {
                    RtId = mutationDto.RtId,
                    CkTypeId = ckTypeId
                };

                await RtEntityFromInputObjectAsync(ckCacheService, graphQlUserContext.TenantId, document,
                    mutationDto.Item, associationUpdateInfoList, isCreate: false);
                // AB#8055: keep the stored values of record members the caller may not write.
                await PreserveProtectedRecordMembersAsync(ckCacheService, graphQlUserContext.TenantId, tenantRepository,
                    sessionAccessor.Session, rtEntityId, document);
                var clearSecretAttributes = MapClearSecretAttributes(ckCacheService, graphQlUserContext.TenantId,
                    ckTypeId, mutationDto.ClearSecretAttributes);
                var entityUpdateInfo = CreateUpdateInfo(rtEntityId, document, clearSecretAttributes);
                if (entityUpdateInfo != null)
                {
                    entityUpdateInfos.Add(entityUpdateInfo);
                }
            }

            // AB#6171: file system rules for System.Files entities (rename, move, protected roots).
            if (FileSystemMutationGuard.Applies(firstCkTypeId, associationUpdateInfoList))
            {
                await arg.GetFileSystemMutationGuard().BeforeUpdateAsync(tenantRepository, sessionAccessor.Session,
                    Helpers.GetSecurityContext(arg.UserContext), entityUpdateInfos, associationUpdateInfoList);
            }

            OperationResult operationResult = new();
            // AB#6171: a data-permission denial on files and folders answers FORBIDDEN (no rtIds named).
            await ApplyChangesAsync(arg, ckCacheService, tenantRepository, sessionAccessor.Session, entityUpdateInfos,
                associationUpdateInfoList, operationResult, FileSystemMutationGuard.Applies(firstCkTypeId, associationUpdateInfoList));

            return await GetResultSet(sessionAccessor.Session, tenantRepository, entityUpdateInfos);
        }
        catch (Exception e)
        {
            return arg.HandleException(e);
        }
    }

    private async ValueTask<object?> ResolveDelete(IResolveFieldContext<object?> arg)
    {
        var tenantContext = Helpers.GetTenantContext(arg.UserContext);
        var tenantRepository = tenantContext.GetTenantRepository();
        var sessionAccessor = arg.GetSessionAccessor();

        var inputObjects = arg.GetArgument<List<RtEntityIdDto>>(Statics.EntitiesArg);
        arg.TryGetArgument(Statics.OptionsArg, DeleteStrategies.Archive, out var deleteStrategy);

        try
        {
            var requested = inputObjects
                .Select(dto => new RtEntityId(dto.CkTypeId, dto.RtId))
                .ToList();

            // deleting a deploy-deciding communication entity needs CommunicationManagement or TenantManagement.
            await EnsureCommunicationWritesAllowedAsync(arg, arg.GetCkCacheService(), tenantRepository,
                sessionAccessor.Session,
                requested.Select(id => new CommunicationWriteTarget(id.CkTypeId, CommunicationWriteOperation.Delete,
                    ExactType: false, id.RtId)));

            // AB#6171: deleting a file system root or folder deletes everything below it, and file system
            // entries are always erased so their GridFS bytes go with them. The cascade runs in the caller's
            // session: an entry the caller may not delete fails the whole mutation (no orphans).
            IReadOnlyList<RtEntityId> fileSystemIds = [];
            if (FileSystemMutationGuard.Applies(requested))
            {
                var guard = arg.GetFileSystemMutationGuard();
                // AB#6467: a caller without the delete grant is refused before the cascade is expanded.
                await guard.EnsureCanDeleteAsync(tenantRepository, Helpers.GetSecurityContext(arg.UserContext),
                    requested);
                fileSystemIds = await guard.ExpandDeleteAsync(tenantRepository, requested);
            }
            var otherIds = requested.Where(id => !FileSystemService.IsFileSystemType(id.CkTypeId)).ToList();

            OperationResult operationResult = new();
            if (otherIds.Count > 0)
            {
                await tenantRepository.ApplyChangesAsync(sessionAccessor.Session,
                    otherIds.Select(EntityUpdateInfo<RtEntity>.CreateDelete).ToList(),
                    new DeleteOptions { Strategy = deleteStrategy },
                    operationResult);
                ResolveConnectionContextExtensions.ValidateOperationResult(operationResult);
            }

            if (fileSystemIds.Count > 0)
            {
                await FileSystemService.TranslateForbiddenAsync(async () =>
                {
                    await tenantRepository.ApplyChangesAsync(sessionAccessor.Session,
                        fileSystemIds.Select(EntityUpdateInfo<RtEntity>.CreateDelete).ToList(),
                        DeleteOptions.Erase,
                        operationResult);
                    FileSystemService.ThrowIfFailed(operationResult);
                }, "You may not delete every entry below the selected folder; nothing was deleted.");
            }

            return true;
        }
        catch (Exception e)
        {
            return arg.HandleException(e);
        }
    }
}