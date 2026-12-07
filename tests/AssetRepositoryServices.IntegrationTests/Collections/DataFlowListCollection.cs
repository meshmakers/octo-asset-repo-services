using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;

/// <summary>
///     The Refinery Studio data flow list over the real System.Communication model with a data flow of 1000 pipelines
///     (<see cref="DataFlowListFixture" />). The tests only read the data.
/// </summary>
[CollectionDefinition(Name)]
public class DataFlowListCollection : ICollectionFixture<DataFlowListFixture>
{
    public const string Name = "DataFlowList";
}
