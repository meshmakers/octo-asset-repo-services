using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.GraphQL.ByInterface;

/// <summary>
///     AB#10604: <c>runtime.byInterface</c> reads the union of the attributes its fragments select - on the CK
///     interface and on the implementing types - and answers exactly as without the selection.
/// </summary>
[Collection(ByInterfaceCollection.Name)]
public class ByInterfaceAttributeSelectionTests
{
    private const string RankedId = "AssetRepositoryIntegrationTest/Ranked-1";

    private readonly ByInterfaceGraphQlTestFixture _fixture;

    public ByInterfaceAttributeSelectionTests(ByInterfaceGraphQlTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
    }

    [Theory]
    [InlineData("items { __typename ... on AssetRepositoryIntegrationTestRanked { name rank } }", "Name,Rank")]
    [InlineData("items { ... on AssetRepositoryIntegrationTestRanked { rank } }", "Rank")]
    [InlineData("totalCount items { ... on AssetRepositoryIntegrationTestRanked { name } " +
                "... on AssetRepositoryIntegrationTestInterfaceQueryBChild { extraChild } " +
                "... on AssetRepositoryIntegrationTestInterfaceQueryA { extraA } }", "ExtraA,ExtraChild,Name")]
    [InlineData("items { __typename }", "")]
    public async Task AnInterfaceQuery_SelectsTheUnionOfItsFragments_WithTheSameResult(string selection,
        string expected)
    {
        var query = $$"""
            { runtime { byInterface(ckInterfaceId: "{{RankedId}}", take: 20,
                sortOrder: [{ attributePath: "rank", sortOrder: ASCENDING }]) { {{selection}} } } }
            """;

        var (projectedJson, selections) = await RunAsync(query, projected: true);
        var (unprojectedJson, _) = await RunAsync(query, projected: false);

        projectedJson.Should().Be(unprojectedJson);
        projectedJson.Should().NotContain("\"errors\"");
        selections.Should().Equal(expected);
    }

    private async Task<(string Json, List<string> Selections)> RunAsync(string query, bool projected)
    {
        var selections = new List<string>();
        AttributeSelectionMapper.DisabledForTest.Value = !projected;
        AttributeSelectionMapper.ObserverForTest.Value = (_, attributes) =>
            selections.Add(attributes == null ? "<all>" : string.Join(",", attributes));
        try
        {
            var result = await _fixture.ExecuteGraphQlAsync(query, user: ByInterfaceGraphQlTestFixture.PrivilegedUser);
            return (_fixture.SerializeGraphQl(result), selections);
        }
        finally
        {
            AttributeSelectionMapper.DisabledForTest.Value = false;
            AttributeSelectionMapper.ObserverForTest.Value = null;
        }
    }
}
