using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;

/// <summary>
///     GraphQL host with a tree in a CK model at major version 2. The generated model <c>IndirectTreeGql-2.0.0</c> has
///     one collection root, the abstract <c>TreeItem</c> (Name), with the root type <c>TreeRoot</c> and the node type
///     <c>TreeNode</c>, whose <c>System/ParentChild</c> association points to a <c>TreeItem</c>. Stored associations
///     carry the type id without the model version (<c>IndirectTreeGql/TreeNode</c>), the versioned CK id carries it
///     (<c>IndirectTreeGql-2/TreeNode</c>): the indirect navigations must answer the same as on a model at major
///     version 1.
/// </summary>
// ReSharper disable once ClassNeverInstantiated.Global
public class IndirectNavigationGraphQlTestFixture : GraphQlTestFixture
{
    public const string TreeItemCkTypeId = "IndirectTreeGql/TreeItem";
    public const string TreeRootCkTypeId = "IndirectTreeGql/TreeRoot";
    public const string TreeNodeCkTypeId = "IndirectTreeGql/TreeNode";

    private const string ModelName = "IndirectTreeGql";

    protected override async Task InitializeServicesAsync()
    {
        await base.InitializeServicesAsync();

        var systemContext = GetSystemContext();
        await systemContext.ImportCkModelAsync(TreeModel(await GetInstalledSystemIdAsync()));
    }

    private async Task<CkModelId> GetInstalledSystemIdAsync()
    {
        var systemContext = GetSystemContext();
        var catalogService = GetService<ICatalogService>();
        foreach (var version in (await catalogService.ListVersionsAsync("System")).OrderByDescending(v => v.ModelId))
        {
            if (await systemContext.IsCkModelExistingAsync(version.ModelId))
            {
                return version.ModelId;
            }
        }

        throw new InvalidOperationException("No installed System model found.");
    }

    private static CkCompiledModelRoot TreeModel(CkModelId system)
    {
        var id = new CkModelId($"{ModelName}-2.0.0");
        var treeItem = new CkId<CkTypeId>(id, new CkTypeId("TreeItem-1"));
        return new CkCompiledModelRoot
        {
            ModelId = id,
            Description = "Tree of a model at major version 2 for the indirect navigations",
            Dependencies = [system],
            Attributes =
            [
                new CkAttributeDto { AttributeId = new CkAttributeId("Name-1"), ValueType = AttributeValueTypesDto.String }
            ],
            Types =
            [
                new CkCompiledTypeDto
                {
                    TypeId = new CkTypeId("TreeItem-1"), IsCollectionRoot = true, IsAbstract = true,
                    DerivedFromCkTypeId = new CkId<CkTypeId>(system, new CkTypeId("Entity-1")),
                    Attributes =
                    [
                        new CkTypeAttributeDto
                        {
                            CkAttributeId = new CkId<CkAttributeId>(id, new CkAttributeId("Name-1")),
                            AttributeName = "Name"
                        }
                    ]
                },
                new CkCompiledTypeDto { TypeId = new CkTypeId("TreeRoot-1"), DerivedFromCkTypeId = treeItem },
                new CkCompiledTypeDto
                {
                    TypeId = new CkTypeId("TreeNode-1"), DerivedFromCkTypeId = treeItem,
                    Associations =
                    [
                        new CkTypeAssociationDto
                        {
                            CkRoleId = new CkId<CkAssociationRoleId>(system, new CkAssociationRoleId("ParentChild-1")),
                            TargetCkTypeId = treeItem
                        }
                    ]
                }
            ]
        };
    }
}
