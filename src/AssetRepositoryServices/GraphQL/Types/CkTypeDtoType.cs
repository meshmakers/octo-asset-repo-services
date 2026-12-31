using AssetRepositoryServices.Resources;
using GraphQL.Builders;
using GraphQL.Types;
using Meshmakers.Common.Shared;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Enums;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Scalars;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.Entities;
using CkTypeAttributeDto = Meshmakers.Octo.Communication.Contracts.DataTransferObjects.CkTypeAttributeDto;
using CkTypeDto = Meshmakers.Octo.Communication.Contracts.DataTransferObjects.CkTypeDto;

using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Meta;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types;

// ReSharper disable once ClassNeverInstantiated.Global
internal sealed class CkTypeDtoType : ObjectGraphType<CkTypeDto>
{
    private const int DefaultNavigationMaxDepth = 1;

    public CkTypeDtoType()
    {
        Name = "CkType";
        Description = AssetTexts.Graphql_Type_Description;

        Field(x => x.CkTypeId, typeof(NonNullGraphType<CkIdGraph<CkTypeId>>))
            .Description(AssetTexts.Graphql_Type_CkTypeId_Description);
        Field(x => x.RtCkTypeId, typeof(NonNullGraphType<RtCkIdGraph<CkTypeId>>))
            .Description(AssetTexts.Graphql_Type_RtCkTypeId_Description);
        Field(x => x.IsAbstract).Description(AssetTexts.Graphql_Type_IsAbstract_Description);
        Field(x => x.IsFinal).Description(AssetTexts.Graphql_Type_IsFinal_Description);

        // CK v2 meta introspection (F1.5-S3, AB#5922), resolved from the CK cache graph.
        Field<NonNullGraphType<StringGraphType>>("visibility")
            .Description("CK v2: Public (default) or Internal (not referencable from other models).")
            .Resolve(ctx => (CkMetaGraphLookup.Type(ctx, ctx.Source.CkTypeId)?.Visibility ?? CkVisibilityDto.Public)
                .ToString());
        Field<NonNullGraphType<StringGraphType>>("derivable")
            .Description("CK v2: Any (any model may derive; the v1 behaviour) or Model (only the declaring model).")
            .Resolve(ctx => (CkMetaGraphLookup.Type(ctx, ctx.Source.CkTypeId)?.Derivable ?? CkDerivableDto.Any)
                .ToString());
        Field<NonNullGraphType<ListGraphType<NonNullGraphType<CkInterfaceDtoType>>>>("declaredInterfaces")
            .Description("CK v2: the interfaces this type declares to implement.")
            .Resolve(ctx => CkMetaGraphLookup.Interfaces(ctx,
                CkMetaGraphLookup.Type(ctx, ctx.Source.CkTypeId)?.DeclaredImplements ?? []));
        Field<NonNullGraphType<ListGraphType<NonNullGraphType<CkInterfaceDtoType>>>>("interfaces")
            .Description("CK v2: all interfaces this type implements - declared, inherited from base types and " +
                         "extended by implemented interfaces.")
            .Resolve(ctx => CkMetaGraphLookup.Interfaces(ctx,
                CkMetaGraphLookup.Type(ctx, ctx.Source.CkTypeId)?.AllImplementedInterfaces ?? []));
        Field<NonNullGraphType<ListGraphType<NonNullGraphType<CkMethodDtoType>>>>("methods")
            .Description("CK v2: method definitions of this type, own and inherited (see declaringCkTypeId).")
            .Resolve(ctx => (CkMetaGraphLookup.Type(ctx, ctx.Source.CkTypeId)?.AllMethods.Values ?? [])
                .OrderBy(m => m.Definition.MethodId, StringComparer.Ordinal)
                .Select(CkMethodDefinitionView.From));
        Field(x => x.Description, true).Description(AssetTexts.Graphql_Type_Description_Description);
        Field<StringGraphType>("ownerAttributePath")
            .Description("Effective owner attribute path for owned-only data permissions (AB#4978), " +
                         "e.g. 'AssigneeId' or 'Owner.UserId' - the nearest declared path along the " +
                         "base-type chain, resolved from the runtime type graph. Null means ownership " +
                         "is the server-stamped rtCreatedBy.")
            .Resolve(ctx =>
            {
                // Resolve from the type graph so the value is always the effective (inherited) one,
                // independent of whether the DTO was built from the graph or a raw model listing.
                var ckCacheService = ctx.GetCkCacheService();
                var graphQlContext = (GraphQlUserContext)ctx.UserContext;
                if (ckCacheService.TryGetCkType(graphQlContext.TenantId, ctx.Source.CkTypeId, out var graph) &&
                    graph != null)
                {
                    return graph.OwnerAttributePath;
                }

                return ctx.Source.OwnerAttributePath;
            });

        Field<ListGraphType<NonNullGraphType<CkDeclaredIndexDtoType>>>("declaredIndexes")
            .Description("The indexes this type declares itself, each with its state in the database (applied, failed, " +
                         "missing). Indexes of base types are listed at the base type. Read from the database on every " +
                         "request. Null when the model of the type is not available.")
            .Resolve(ctx => CkDeclaredIndexDtoType.Load(ctx, ctx.Source.CkTypeId));

        Connection<CkTypeAttributeDtoType>("attributes")
            .Argument<StringGraphType>(Statics.AttributeNameContainsFilterArg,
                AssetTexts.Graphql_Type_Filter_AttributeNameContainsFilter_Description)
            .Argument<ListGraphType<StringGraphType>>(Statics.AttributeNamesFilterArg,
                AssetTexts.Graphql_Type_Filter_Attributes_Description)
            .Resolve(ResolveAttributes);

        Field<CkTypeAssociationDirectionDtoType>("associations")
            .Returns<CkTypeAssociationDirectionDto>()
            .Resolve(ctx=> new CkTypeAssociationDirectionDto { CkTypeId = ctx.Source.CkTypeId });

        Connection<CkTypeQueryColumnDtoType>("availableQueryColumns")
            .Argument<StringGraphType>(Statics.AttributePathContainsFilterArg,
                AssetTexts.Graphql_Type_Filter_AttributePathContainsFilter_Description)
            .Argument<ListGraphType<StringGraphType>>(Statics.AttributePathsFilterArg,
                AssetTexts.Graphql_Type_Filter_AttributePaths_Description)
            .Argument<AttributeValueTypesDtoType>(Statics.AttributeValueTypeFilterArg,
                AssetTexts.Graphql_Type_Filter_AttributeValueType_Description)
            .Argument<StringGraphType>(Statics.SearchTermArg,
                AssetTexts.Graphql_Type_Filter_SearchTerm_Description)
            .Argument<BooleanGraphType>(Statics.IncludeNavigationPropertiesArg,
                "When false, navigation properties are excluded. Default: true.")
            .Argument<IntGraphType>(Statics.MaxDepthArg,
                "Limits the depth of navigation property traversal. Default: 1.")
            .Argument<BooleanGraphType>("includeManyNavigations",
                "When true, value navigation columns across inbound and N-multiplicity associations " +
                "are included (first-match semantics). Default: false — the fan-out multiplies the " +
                "column count on densely connected models.")
            .Resolve(ResolveAvailableQueryColumns);

        Connection<CkTypeDtoType>("derivedTypes")
            .Description(AssetTexts.Graphql_Type_DerivedTypes_Description)
            .Argument<BooleanGraphType>(Statics.IgnoreAbstractTypesArg,
                AssetTexts.Graphql_Type_Filter_IgnoreAbstractTypes_Description)
            .Resolve(ctx =>
                {
                    var ckCacheService = ctx.GetCkCacheService();
                    var graphQlContext = (GraphQlUserContext)ctx.UserContext;

                    if (!ctx.TryGetArgument(Statics.IgnoreAbstractTypesArg,
                            out bool? ignoreAbstractTypes))
                    {
                        ignoreAbstractTypes = false;
                    }

                    var result = ckCacheService.GetCkType(graphQlContext.TenantId, ctx.Source.CkTypeId).DerivedTypes
                        .Select(k => ckCacheService.GetCkType(graphQlContext.TenantId, k.InheritorCkTypeId))
                        .Where(t => !t.IsAbstract || !ignoreAbstractTypes.Value);
                    return ConnectionUtils.ToOctoConnection(result.Select(CreateCkTypeDto), ctx);
                }
            );

        Connection<CkTypeDtoType>("directAndIndirectDerivedTypes")
            .Description(AssetTexts.Graphql_Type_DirectAndIndirectDerivedTypes_Description)
            .Argument<BooleanGraphType>(Statics.IgnoreAbstractTypesArg,
                AssetTexts.Graphql_Type_Filter_IgnoreAbstractTypes_Description)
            .Argument<BooleanGraphType>(Statics.IncludeSelfArgs,
                AssetTexts.Graphql_Type_Filter_IncludeSelfArgs_Description)
            .Resolve(ctx =>
                {
                    var ckCacheService = ctx.GetCkCacheService();
                    var graphQlContext = (GraphQlUserContext)ctx.UserContext;

                    if (!ctx.TryGetArgument(Statics.IgnoreAbstractTypesArg,
                            out bool? ignoreAbstractTypes))
                    {
                        ignoreAbstractTypes = false;
                    }

                    if (!ctx.TryGetArgument(Statics.IncludeSelfArgs,
                            out bool? includeSelf))
                    {
                        includeSelf = false;
                    }

                    var result = ckCacheService.GetCkType(graphQlContext.TenantId, ctx.Source.CkTypeId)
                        .GetAllDerivedTypes(includeSelf.Value)
                        .Select(derivedCkTypeId => ckCacheService.GetCkType(graphQlContext.TenantId, derivedCkTypeId))
                        .Where(t => !t.IsAbstract || !ignoreAbstractTypes.Value);
                    return ConnectionUtils.ToOctoConnection(result.Select(CreateCkTypeDto), ctx);
                }
            );

        Field<CkTypeDtoType>("baseType")
            .Description(AssetTexts.Graphql_Type_BaseType_Description)
            .Resolve(ctx =>
            {
                var ckCacheService = ctx.GetCkCacheService();
                var graphQlContext = (GraphQlUserContext)ctx.UserContext;

                var result = ckCacheService.GetCkType(graphQlContext.TenantId, ctx.Source.CkTypeId).DerivedFromCkTypeId;
                if (result == null)
                {
                    return null;
                }

                return CreateCkTypeDto(ckCacheService.GetCkType(graphQlContext.TenantId, result));
            });
    }

    private object ResolveAvailableQueryColumns(IResolveConnectionContext<CkTypeDto> arg)
    {
        var ckCacheService = arg.GetCkCacheService();
        var graphQlContext = (GraphQlUserContext)arg.UserContext;

        arg.TryGetArgument(Statics.AttributePathsFilterArg,
            out IEnumerable<string>? filterAttributePaths);
        arg.TryGetArgument(Statics.AttributePathContainsFilterArg,
            out string? attributePathContainsFilter);
        arg.TryGetArgument(Statics.AttributeValueTypeFilterArg,
            out AttributeValueTypesDto? attributeValueTypeFilter);
        arg.TryGetArgument(Statics.SearchTermArg,
            out string? searchTerm);
        arg.TryGetArgument(Statics.IncludeNavigationPropertiesArg,
            out bool? includeNavigationProperties);
        arg.TryGetArgument(Statics.MaxDepthArg,
            out int? maxDepth);
        arg.TryGetArgument("includeManyNavigations",
            out bool? includeManyNavigations);

        var options = new CkTypeQueryColumnOptions
        {
            IgnoreNavigationProperties = includeNavigationProperties.HasValue && !includeNavigationProperties.Value,
            // No explicit depth means ONE navigation level, not unbounded traversal — on a densely
            // connected model (self-association on a root type + derived-type fan-out) unbounded
            // expansion is combinatorial and trips the engine's MaxColumns fail-fast cap, leaving
            // the column picker with no columns at all. Deeper traversal must be requested
            // explicitly via maxDepth.
            MaxDepth = maxDepth ?? DefaultNavigationMaxDepth,
            IncludeManyNavigations = includeManyNavigations ?? false
        };

        // CK v2 (AB#5668): hidden attributes are never offered as query columns.
        var resultList =
            AccessQueryGuard.WithoutHiddenColumns(ckCacheService, graphQlContext.TenantId,
                    arg.Source.CkTypeId.ToRtCkId(),
                    ckCacheService.GetCkTypeQueryColumnPaths(graphQlContext.TenantId, arg.Source.CkTypeId, options))
                .Select(CreateCkTypeQueryColumnDto).ToList();

        if (filterAttributePaths != null)
        {
            resultList = resultList.Where(a =>
                filterAttributePaths.Select(f => f.ToLower()).Contains(a.AttributePath.ToLower())).ToList();
        }

        if (!string.IsNullOrWhiteSpace(attributePathContainsFilter))
        {
            resultList =
                resultList.Where(a => a.AttributePath.ToLower().Contains(attributePathContainsFilter.ToLower()))
                    .ToList();
        }

        if (attributeValueTypeFilter.HasValue)
        {
            resultList = resultList.Where(a => a.AttributeValueType == attributeValueTypeFilter.Value).ToList();
        }

        if (!string.IsNullOrWhiteSpace(searchTerm))
        {
            var lowerTerm = searchTerm.ToLower();
            resultList = resultList.Where(a =>
                a.AttributePath.ToLower().Contains(lowerTerm) ||
                (a.Description != null && a.Description.ToLower().Contains(lowerTerm))).ToList();
        }

        return ConnectionUtils.ToOctoConnection(resultList.OrderBy(a => a.AttributePath), arg);
    }

    private object ResolveAttributes(IResolveConnectionContext<CkTypeDto> ctx)
    {
        var ckCacheService = ctx.GetCkCacheService();
        var graphQlContext = (GraphQlUserContext)ctx.UserContext;

        ctx.TryGetArgument(Statics.AttributeNamesFilterArg,
            out IEnumerable<string>? filterAttributeNames);
        ctx.TryGetArgument(Statics.AttributeNameContainsFilterArg,
            out string? attributeNameContainsFilter);

        var ckTypeGraph = ckCacheService.GetCkType(graphQlContext.TenantId, ctx.Source.CkTypeId);

        var resultList = ckTypeGraph.AllAttributes.Values.ToList();
        if (filterAttributeNames != null)
        {
            resultList = resultList.Where(a =>
                filterAttributeNames.Contains(a.AttributeName.ToCamelCase())).ToList();
        }

        if (!string.IsNullOrWhiteSpace(attributeNameContainsFilter))
        {
            resultList =
                resultList.Where(a => a.AttributeName.ToLower().Contains(attributeNameContainsFilter))
                    .ToList();
        }


        // AB#5191: the compiled graph keeps only the RESOLVED ownership per assignment, so the declared
        // per-assignment overrides are read back from the declaring scopes - this type first, then its base
        // types, because the connection returns inherited assignments too.
        var declaringScopes = new List<CkTypeWithAttributesGraph> { ckTypeGraph };
        foreach (var baseType in ckTypeGraph.BaseTypes.OrderBy(b => b.BaseTypeDepthIndex))
        {
            if (ckCacheService.TryGetCkType(graphQlContext.TenantId, baseType.BaseCkTypeId, out var baseTypeGraph))
            {
                declaringScopes.Add(baseTypeGraph);
            }
        }

        var declaredOwnershipOverrides = CkOwnershipUtils.CollectDeclaredOwnershipOverrides(declaringScopes);

        return ConnectionUtils.ToOctoConnection(
            resultList.Select(a => CreateCkTypeAttributeDto(a, declaredOwnershipOverrides, ckCacheService,
                graphQlContext.TenantId)), ctx);
    }

    internal static CkTypeDto CreateCkTypeDto(CkTypeGraph ckTypeGraph)
    {
        var ckTypeDto = new CkTypeDto
        {
            CkTypeId = ckTypeGraph.CkTypeId,
            RtCkTypeId = ckTypeGraph.CkTypeId.ToRtCkId(),
            Description = ckTypeGraph.Description,
            IsFinal = ckTypeGraph.IsFinal,
            IsAbstract = ckTypeGraph.IsAbstract,
            OwnerAttributePath = ckTypeGraph.OwnerAttributePath
        };
        return ckTypeDto;
    }

    internal static CkTypeDto CreateCkTypeDto(CkType ckEntity)
    {
        var ckTypeDto = new CkTypeDto
        {
            CkTypeId = ckEntity.CkTypeId,
            RtCkTypeId = ckEntity.CkTypeId.ToRtCkId(),
            Description = ckEntity.Description,
            IsFinal = ckEntity.IsFinal,
            IsAbstract = ckEntity.IsAbstract,
            OwnerAttributePath = ckEntity.OwnerAttributePath
        };
        return ckTypeDto;
    }

    private static CkTypeAttributeDto CreateCkTypeAttributeDto(CkTypeAttributeGraph ckTypeAttributeGraph,
        IReadOnlyDictionary<CkId<CkAttributeId>, AttributeOwnershipDto> declaredOwnershipOverrides,
        ICkCacheService ckCacheService, string tenantId)
    {
        var ownershipOverride = CkOwnershipUtils.GetDeclaredOwnershipOverride(declaredOwnershipOverrides,
            ckTypeAttributeGraph.CkAttributeId);

        // Without an override the assignment's effective ownership IS the definition's, so the definition
        // only has to be looked up in the rare overridden case.
        var definitionOwnership = ownershipOverride == null
            ? ckTypeAttributeGraph.Ownership
            : ckCacheService.GetCkAttribute(tenantId, ckTypeAttributeGraph.CkAttributeId).Ownership;

        var ckTypeAttributeDto = new OwnershipAwareCkTypeAttributeDto
        {
            Ownership = ckTypeAttributeGraph.Ownership,
            OwnershipOverride = ownershipOverride,
            Access = ckTypeAttributeGraph.Access,
            CkAttributeId = ckTypeAttributeGraph.CkAttributeId,
            AttributeName = ckTypeAttributeGraph.AttributeName.ToCamelCase(),
            AttributeValueType = ckTypeAttributeGraph.ValueType,
            AutoIncrementReference = ckTypeAttributeGraph.AutoIncrementReference,
            AutoCompleteValues = ckTypeAttributeGraph.AutoCompleteValues,
            IsOptional = ckTypeAttributeGraph.IsOptional,
            Attribute = CkAttributeDtoType.CreateCkAttributeDto(ckTypeAttributeGraph, definitionOwnership)
        };
        return ckTypeAttributeDto;
    }

    private CkTypeQueryColumnDto CreateCkTypeQueryColumnDto(CkTypeQueryColumn ckTypeQueryColumn)
    {
        var ckTypeQueryColumnDto = new CkTypeQueryColumnDto
        {
            AttributePath = ckTypeQueryColumn.Path,
            AttributeValueType = ckTypeQueryColumn.ValueType,
            Description = ckTypeQueryColumn.Description
        };
        return ckTypeQueryColumnDto;
    }
}