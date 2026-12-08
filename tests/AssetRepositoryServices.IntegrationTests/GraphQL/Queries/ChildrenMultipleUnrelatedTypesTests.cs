using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.GraphQL.Queries;

/// <summary>
/// <c>children(ckTypeIds: [...])</c> over several unrelated child types. The host's inbound navigation is one group
/// with two origin types (Alpha, Beta) that share no base type below Entity: a request naming both must return the
/// children of both, not only those of the type the association group lists first.
/// </summary>
[Collection(GraphQlCollection.Name)]
public class ChildrenMultipleUnrelatedTypesTests
{
    private const string Model = "AssetRepositoryIntegrationTest";
    private readonly GraphQlTestFixture _fixture;

    public ChildrenMultipleUnrelatedTypesTests(GraphQlTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
    }

    [Fact]
    public async Task Children_WithTwoUnrelatedTypes_ReturnsChildrenOfBothTypes()
    {
        var names = await QueryChildrenAsync($"\"{Model}/MultiChildAlpha\", \"{Model}/MultiChildBeta\"");

        // Alpha is a base type: its derived AlphaSpecial is included.
        names.Should().BeEquivalentTo("MultiChildAlpha01", "MultiChildAlphaSpecial01", "MultiChildBeta01");
    }

    [Fact]
    public async Task Children_WithReversedOrder_ReturnsChildrenOfBothTypes()
    {
        var names = await QueryChildrenAsync($"\"{Model}/MultiChildBeta\", \"{Model}/MultiChildAlpha\"");

        names.Should().BeEquivalentTo("MultiChildAlpha01", "MultiChildAlphaSpecial01", "MultiChildBeta01");
    }

    [Fact]
    public async Task Children_WithConcreteDerivedTypeAndUnrelatedType_ExcludesTheTypeNotRequested()
    {
        var names = await QueryChildrenAsync($"\"{Model}/MultiChildAlphaSpecial\", \"{Model}/MultiChildBeta\"");

        names.Should().BeEquivalentTo("MultiChildAlphaSpecial01", "MultiChildBeta01");
    }

    [Fact]
    public async Task Children_WithSingleType_ReturnsOnlyThatTypeAndItsDerivedTypes()
    {
        var names = await QueryChildrenAsync($"\"{Model}/MultiChildAlpha\"");

        names.Should().BeEquivalentTo("MultiChildAlpha01", "MultiChildAlphaSpecial01");
    }

    private async Task<List<string>> QueryChildrenAsync(string ckTypeIds)
    {
        var query = $@"
            query {{
              runtime {{
                assetRepositoryIntegrationTestMultiChildHost(
                  fieldFilter: [{{ attributePath: ""rtWellKnownName"", comparisonValue: ""MultiChildHost01"", operator: EQUALS }}]
                ) {{
                  items {{
                    children(first: 10, ckTypeIds: [{ckTypeIds}]) {{
                      totalCount
                      items {{
                        __typename
                        ... on AssetRepositoryIntegrationTestMultiChildAlpha {{ rtWellKnownName }}
                        ... on AssetRepositoryIntegrationTestMultiChildAlphaSpecial {{ rtWellKnownName }}
                        ... on AssetRepositoryIntegrationTestMultiChildBeta {{ rtWellKnownName }}
                      }}
                    }}
                  }}
                }}
              }}
            }}";

        var result = await _fixture.ExecuteGraphQlAsync(query);

        result.Should().NotBeNull();
        result.Errors.Should().BeNullOrEmpty(
            $"Errors: {string.Join(", ", result.Errors?.Select(e => e.Message) ?? [])}");
        var json = _fixture.SerializeGraphQl(result);
        _fixture.OutputHelper?.WriteLine($"Result JSON: {json}");

        var answer = JObject.Parse(json);
        var hosts = answer.SelectToken("data.runtime.assetRepositoryIntegrationTestMultiChildHost.items") as JArray;
        hosts.Should().HaveCount(1);
        var items = hosts![0].SelectToken("children.items") as JArray;
        items.Should().NotBeNull();
        ((long?)hosts[0].SelectToken("children.totalCount")).Should().Be(items!.Count);
        return items.Select(i => i["rtWellKnownName"]!.Value<string>()!).ToList();
    }
}
