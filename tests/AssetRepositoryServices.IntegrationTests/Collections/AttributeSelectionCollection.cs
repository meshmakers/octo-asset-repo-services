using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;

/// <summary>
///     AB#10604: the attribute selection tests write a large <c>description</c> into the vehicles of the sample data and
///     switch the MongoDB profiler of their database on, so they get a fixture (and database) of their own.
/// </summary>
[CollectionDefinition(Name)]
public class AttributeSelectionCollection : ICollectionFixture<GraphQlTestFixture>
{
    public const string Name = "AttributeSelection";
}
