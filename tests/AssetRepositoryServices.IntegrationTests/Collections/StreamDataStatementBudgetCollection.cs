using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;

using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;

/// <summary>
///     Test classes that run the stream data stack under a one-second statement budget (AB#6283). A collection of its own: the budget is a property of the fixture's services and would make the other stream data tests depend on the speed of the machine. It runs alone, after the parallel collections:
///     under the load of the other collections a slice of the recompute outlasts the budget, and the sweep it leaves undone
///     is what the recompute test would then count.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public class StreamDataStatementBudgetCollection : ICollectionFixture<StatementBudgetStreamDataFixture>
{
    public const string Name = "StreamDataStatementBudget";
}
