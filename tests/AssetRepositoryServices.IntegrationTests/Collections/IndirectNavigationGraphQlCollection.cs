using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;

/// <summary>
///     One <see cref="IndirectNavigationGraphQlTestFixture" /> for the indirect navigations on a model at major version 2.
/// </summary>
[CollectionDefinition(Name)]
public class IndirectNavigationGraphQlCollection : ICollectionFixture<IndirectNavigationGraphQlTestFixture>
{
    public const string Name = "IndirectNavigationGraphQl";
}
