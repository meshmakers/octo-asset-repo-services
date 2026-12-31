using GraphQL;
using GraphQL.DataLoader;
using GraphQL.Types;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Scalars;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.Entities;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Meta;

/// <summary><c>enum CkDeclaredIndexState</c>.</summary>
internal sealed class CkDeclaredIndexStateDtoType : EnumerationGraphType<CkDeclaredIndexState>
{
    public CkDeclaredIndexStateDtoType()
    {
        Name = "CkDeclaredIndexState";
        Description = "Whether the database holds an index a construction kit type declares.";
    }
}

/// <summary><c>enum CkIndexType</c>.</summary>
internal sealed class CkIndexTypeDtoType : EnumerationGraphType<IndexTypes>
{
    public CkIndexTypeDtoType()
    {
        Name = "CkIndexType";
        Description = "Kind of an index a construction kit type declares.";
    }
}

/// <summary><c>type CkDeclaredIndexCollection</c>: state of a declared index in one collection.</summary>
internal sealed class CkDeclaredIndexCollectionDtoType : ObjectGraphType<CkDeclaredIndexCollection>
{
    public CkDeclaredIndexCollectionDtoType()
    {
        Name = "CkDeclaredIndexCollection";
        Description = "State of a declared index in one collection.";

        Field(x => x.CollectionName).Description("The database collection.");
        Field(x => x.IndexName).Description("Name of the index, or the name it gets when it is built.");
        Field(x => x.State, typeof(CkDeclaredIndexStateDtoType))
            .Description("The state; null when the indexes of the collection could not be read.");
        Field(x => x.ErrorText, true).Description("Error of the last failed build, without entity values.");
        Field(x => x.RecordedAt, typeof(UtcDateTimeGraphType)).Description("When the state was recorded.");
    }
}

/// <summary><c>type CkDeclaredIndex</c>: an index a type declares, with its state.</summary>
internal sealed class CkDeclaredIndexDtoType : ObjectGraphType<CkDeclaredIndex>
{
    public CkDeclaredIndexDtoType()
    {
        Name = "CkDeclaredIndex";
        Description = "An index a construction kit type declares, compared with the indexes the database holds.";

        Field(x => x.Name, true)
            .Description("Name of the index in the database, or the name it gets when it is built. Null when no " +
                         "collection stores the type.");
        Field(x => x.IndexType, typeof(NonNullGraphType<CkIndexTypeDtoType>)).Description("Kind of the index.");
        Field(x => x.Fields, typeof(NonNullGraphType<ListGraphType<NonNullGraphType<StringGraphType>>>))
            .Description("The attribute paths as the model declares them.");
        Field(x => x.IsUnique).Description("Whether the index prevents duplicates.");
        Field(x => x.State, typeof(CkDeclaredIndexStateDtoType))
            .Description("The worst state over all collections that need the index: failed, missing, applied. Missing: " +
                         "the model declares it and the database does not hold it, also when no state was ever " +
                         "recorded. Null when it cannot be told: no collection stores the type, or the indexes of a " +
                         "collection could not be read.");
        Field(x => x.ErrorText, true)
            .Description("Error of the last failed build, without the entity values it names. For display only - do " +
                         "not parse. An applied index has one when its rebuild into the current shape failed.");
        Field(x => x.RecordedAt, typeof(UtcDateTimeGraphType))
            .Description("When the state was recorded; null for a missing index.");
        Field(x => x.CollectionCount).Description("Number of collections that need the index.");
        Field(x => x.AffectedCollections,
                typeof(NonNullGraphType<ListGraphType<NonNullGraphType<CkDeclaredIndexCollectionDtoType>>>))
            .Description("The collections where the index is not applied.");
    }

    /// <summary>
    ///     The declared indexes of a type; null for a type whose model is not <c>Available</c>. The types of one request
    ///     level are read together, so a list of types costs one engine call and not one per type.
    /// </summary>
    internal static IDataLoaderResult<IReadOnlyList<CkDeclaredIndex>?> Load(IResolveFieldContext context,
        CkId<CkTypeId> ckTypeId)
    {
        var dataLoaderContext = context.RequestServices?.GetRequiredService<IDataLoaderContextAccessor>().Context ??
                                throw AssetRepositoryException.DataLoaderContextUnavailable();
        var tenantContext = ((GraphQlUserContext)context.UserContext).TenantContext;

        var loader = dataLoaderContext.GetOrAddBatchLoader<CkId<CkTypeId>, IReadOnlyList<CkDeclaredIndex>?>(
            "CkTypeDeclaredIndexes", async (ckTypeIds, cancellationToken) =>
            {
                var types = await tenantContext.GetIndexStatesAsync(
                    new CkIndexStateFilter { CkTypeIds = ckTypeIds.ToList() }, cancellationToken);
                return types.ToDictionary(t => t.CkTypeId, IReadOnlyList<CkDeclaredIndex>? (t) => t.Indexes);
            });
        return loader.LoadAsync(ckTypeId);
    }
}
