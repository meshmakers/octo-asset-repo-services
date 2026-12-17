using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;

/// <summary>
///     The aggregation bound tests change the RuntimeQueryGuard options of their host and switch the MongoDB
///     profiler of their database on, so they get a fixture (and database) of their own.
/// </summary>
[CollectionDefinition(Name)]
public class AggregationBoundCollection : ICollectionFixture<GraphQlTestFixture>
{
    public const string Name = "AggregationBound";
}
