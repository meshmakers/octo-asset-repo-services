using System.Text.Json;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.GraphQL.Queries;

/// <summary>
///     The indirect navigations (<c>includeIndirect: true</c>) of a typed entity (<c>associations</c>) and of a generic
///     entity (<c>associations { targets }</c>) on a CK model at major version 2, inbound and outbound: they answer the
///     same items and the same <c>totalCount</c> as a recursive walk of the direct navigation, also with
///     <c>first</c>/<c>after</c> paging and in the count-only form. The tree is created through GraphQL.
/// </summary>
[Collection(IndirectNavigationGraphQlCollection.Name)]
public class IndirectNavigationMajorVersionTests
{
    private const string TreeItem = IndirectNavigationGraphQlTestFixture.TreeItemCkTypeId;
    private const string TreeRoot = IndirectNavigationGraphQlTestFixture.TreeRootCkTypeId;
    private const string TreeNode = IndirectNavigationGraphQlTestFixture.TreeNodeCkTypeId;
    private const string Role = "System/ParentChild";

    private readonly IndirectNavigationGraphQlTestFixture _fixture;

    public IndirectNavigationMajorVersionTests(IndirectNavigationGraphQlTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
    }

    public static TheoryData<string, string> FormsAndDirections => new()
    {
        { "Typed", "INBOUND" },
        { "Typed", "OUTBOUND" },
        { "Generic", "INBOUND" },
        { "Generic", "OUTBOUND" }
    };

    [Theory]
    [MemberData(nameof(FormsAndDirections))]
    public async Task IndirectNavigation_EqualsTheRecursiveDirectWalk(string form, string direction)
    {
        var origin = await CreateTreeAndPickOriginAsync(direction);

        var walked = await WalkDirectAsync(origin, direction);
        walked.Should().HaveCount(direction == "INBOUND" ? 6 : 2, "the walk must see the tree it was built for");

        var answer = await QueryAsync(form, origin, direction, TreeNode, "", "totalCount items { rtId }");
        answer.Value<long>("totalCount").Should().Be(walked.Count);
        RtIds(answer).Should().BeEquivalentTo(walked);
    }

    [Theory]
    [MemberData(nameof(FormsAndDirections))]
    public async Task IndirectNavigation_PagesWithFirstAndAfter(string form, string direction)
    {
        var origin = await CreateTreeAndPickOriginAsync(direction);
        var walked = await WalkDirectAsync(origin, direction);
        walked.Should().HaveCount(direction == "INBOUND" ? 6 : 2, "the walk must see the tree it was built for");

        var firstPage = await QueryAsync(form, origin, direction, TreeNode, "first: 1", "totalCount items { rtId }");
        var secondPage = await QueryAsync(form, origin, direction, TreeNode,
            $"first: 4, after: \"{ConnectionUtils.OffsetToCursor(0)}\"", "totalCount items { rtId }");

        firstPage.Value<long>("totalCount").Should().Be(walked.Count);
        secondPage.Value<long>("totalCount").Should().Be(walked.Count);
        RtIds(firstPage).Should().ContainSingle().And.BeSubsetOf(walked);
        RtIds(secondPage).Should().HaveCount(Math.Min(4, walked.Count - 1)).And.BeSubsetOf(walked);
    }

    [Theory]
    [MemberData(nameof(FormsAndDirections))]
    public async Task IndirectNavigation_CountOnly_AnswersTheTotal(string form, string direction)
    {
        var origin = await CreateTreeAndPickOriginAsync(direction);
        var walked = await WalkDirectAsync(origin, direction);
        walked.Should().HaveCount(direction == "INBOUND" ? 6 : 2, "the walk must see the tree it was built for");

        var countOnly = await QueryAsync(form, origin, direction, TreeNode, "", "totalCount");
        var firstZero = await QueryAsync(form, origin, direction, TreeNode, "first: 0", "totalCount");

        countOnly.Value<long>("totalCount").Should().Be(walked.Count);
        firstZero.Value<long>("totalCount").Should().Be(walked.Count);
    }

    /// <summary>
    ///     root - a - a1 - a1x, root - a - a2, root - b - b1 (one TreeRoot, six TreeNodes). Inbound starts at the root
    ///     (six node descendants), outbound at the deep leaf a1x (two node ancestors; the root is a TreeRoot).
    /// </summary>
    private async Task<(string RtId, string CkTypeId)> CreateTreeAndPickOriginAsync(string direction)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var root = (await CreateAsync(TreeRoot, null, $"root-{suffix}"))[0];
        var level1 = await CreateAsync(TreeNode, (root, TreeRoot), $"a-{suffix}", $"b-{suffix}");
        var level2A = await CreateAsync(TreeNode, (level1[0], TreeNode), $"a1-{suffix}", $"a2-{suffix}");
        await CreateAsync(TreeNode, (level1[1], TreeNode), $"b1-{suffix}");
        var deepLeaf = (await CreateAsync(TreeNode, (level2A[0], TreeNode), $"a1x-{suffix}"))[0];
        return direction == "INBOUND" ? (root, TreeRoot) : (deepLeaf, TreeNode);
    }

    private async Task<List<string>> CreateAsync(string ckTypeId, (string RtId, string CkTypeId)? parent,
        params string[] names)
    {
        var entities = names.Select(name => new
        {
            ckTypeId,
            attributes = parent == null
                ? new object[] { new { attributeName = "name", value = name } }
                : new object[]
                {
                    new { attributeName = "name", value = name },
                    new
                    {
                        attributeName = "parent",
                        value = new object[]
                        {
                            new { target = new { rtId = parent.Value.RtId, ckTypeId = parent.Value.CkTypeId } }
                        }
                    }
                }
        }).ToArray();

        var result = await _fixture.ExecuteGraphQlAsync("""
            mutation ($entities: [RtEntityInput!]!) {
              runtime { runtimeEntities { create(entities: $entities) { rtId } } }
            }
            """, JsonSerializer.Serialize(new { entities }));
        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().BeNullOrEmpty(json);
        return JObject.Parse(json).SelectToken("data.runtime.runtimeEntities.create")!
            .Select(t => t.Value<string>("rtId")!).ToList();
    }

    /// <summary>
    ///     Follows the direct navigation (includeIndirect: false) level by level over every tree item and keeps the
    ///     TreeNodes.
    /// </summary>
    private async Task<List<string>> WalkDirectAsync((string RtId, string CkTypeId) origin, string direction)
    {
        var found = new List<string>();
        var frontier = new Queue<(string RtId, string CkTypeId)>([origin]);
        var visited = new HashSet<string> { origin.RtId };
        while (frontier.Count > 0)
        {
            var node = frontier.Dequeue();
            var answer = await QueryAsync("Generic", node, direction, TreeItem, "", "items { rtId ckTypeId }",
                indirect: false);
            foreach (var item in answer["items"]!)
            {
                var rtId = item.Value<string>("rtId")!;
                var ckTypeId = item.Value<string>("ckTypeId")!;
                if (!visited.Add(rtId))
                {
                    continue;
                }

                if (ckTypeId == TreeNode)
                {
                    found.Add(rtId);
                }

                frontier.Enqueue((rtId, ckTypeId));
            }
        }

        return found;
    }

    private async Task<JToken> QueryAsync(string form, (string RtId, string CkTypeId) origin, string direction,
        string targetCkTypeId, string paging, string selection, bool indirect = true)
    {
        var arguments = $"roleId: \"{Role}\", direction: {direction}, ckId: \"{targetCkTypeId}\", " +
                        $"includeIndirect: {(indirect ? "true" : "false")}" +
                        (paging.Length > 0 ? ", " + paging : "");
        var typedField = origin.CkTypeId == TreeRoot ? "indirectTreeGqlTreeRoot" : "indirectTreeGqlTreeNode";
        var (query, path) = form switch
        {
            "Typed" => ($$"""
                { runtime { {{typedField}}(rtIds: ["{{origin.RtId}}"]) { items {
                    nav: associations({{arguments}}) { {{selection}} } } } } }
                """, $"data.runtime.{typedField}.items[0].nav"),
            "Generic" => ($$"""
                { runtime { runtimeEntities(ckId: "{{origin.CkTypeId}}", rtIds: ["{{origin.RtId}}"]) { items {
                    associations { nav: targets({{arguments}}) { {{selection}} } } } } } }
                """, "data.runtime.runtimeEntities.items[0].associations.nav"),
            _ => throw new ArgumentOutOfRangeException(nameof(form), form, null)
        };

        var result = await _fixture.ExecuteGraphQlAsync(query);
        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().BeNullOrEmpty(json);
        var token = JObject.Parse(json).SelectToken(path);
        token.Should().NotBeNull(json);
        return token!;
    }

    private static List<string> RtIds(JToken connection) =>
        connection["items"]?.Select(i => i.Value<string>("rtId")!).ToList() ?? [];
}
