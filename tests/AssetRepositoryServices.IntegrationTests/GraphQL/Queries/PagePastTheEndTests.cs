using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.GraphQL.Queries;

/// <summary>
///     AB#10753: a client pages the nested association connections of a list with one <c>after</c> cursor shared by
///     every parent. A parent with fewer associations than the cursor gets an empty page - no item, its own
///     <c>totalCount</c>, neither a previous nor a next page - instead of a null connection with <c>INCOMPLETE_SLICE</c>;
///     a parent with more associations gets the items after the cursor. Every nested association form is covered: the
///     typed navigation, the generic <c>associations</c> of a typed entity, the generic <c>targets</c>, the indirect
///     forms and the generic <c>definitions</c>. The top-level connections (CkQuery, runtime entities, the rows of
///     persisted and transient queries) keep answering a page past the end with <c>INCOMPLETE_SLICE</c>, the signal the
///     list views reset to page 1 on. Runs against the real schema and database.
/// </summary>
[Collection(PersistentQueryCollection.Name)]
public class PagePastTheEndTests
{
    private const string ReadingCkTypeId = "AssetRepositoryIntegrationTest/VehicleReading";
    private const string CarCkTypeId = "AssetRepositoryIntegrationTest/Car";
    private const string MeteringPointCkTypeId = "AssetRepositoryIntegrationTest/MeteringPoint";
    private const int First = 2;

    private readonly GraphQlTestFixture _fixture;

    public PagePastTheEndTests(GraphQlTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
    }

    public static TheoryData<string> Forms() =>
    [
        "TypedNavigation", "GenericOfTypedEntity", "GenericTargets", "IndirectOfTypedEntity", "IndirectGenericTargets",
        "Definitions"
    ];

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task SharedCursor_PastTheEndOfASmallerParent_GivesItAnEmptyPage_AndTheLargerParentsTheirItems(
        string form)
    {
        var totals = (await QueryAsync(form, "", "totalCount"))
            .ToDictionary(p => p.Key, p => (int)p.Value["totalCount"]!);
        var largest = totals.Values.Max();
        largest.Should().BeGreaterThan(1, $"{form}: the test data needs a parent with several associations");
        totals.Values.Should().Contain(0, $"{form}: the test data has a parent without associations");
        // Cursor 0: the larger parent gets the items after it, the parent without associations an empty page.
        // Cursors at and past the largest total: the page is past the end of a parent with associations
        // (total > 0 and <= the cursor), which failed with INCOMPLETE_SLICE before AB#10753.
        foreach (var afterOffset in new[] { 0, largest, largest + 2 })
        {

            var paging = $"first: {First}, after: \"{ConnectionUtils.OffsetToCursor(afterOffset)}\"";
            var pages = await QueryAsync(form, paging,
                "totalCount pageInfo { hasNextPage hasPreviousPage startCursor endCursor } items { __typename }");

            pages.Keys.Should().BeEquivalentTo(totals.Keys);
            foreach (var (rtId, page) in pages)
            {
                var total = totals[rtId];
                var because = $"{form}({paging}) of {rtId} with {total} associations";
                page.Type.Should().Be(JTokenType.Object, because);
                ((int)page["totalCount"]!).Should().Be(total, because);

                var expectedItems = Math.Clamp(total - afterOffset - 1, 0, First);
                ((JArray)page["items"]!).Should().HaveCount(expectedItems, because);
                var pageInfo = page["pageInfo"]!;
                if (expectedItems == 0)
                {
                    ((bool)pageInfo["hasNextPage"]!).Should().BeFalse(because);
                    ((bool)pageInfo["hasPreviousPage"]!).Should().BeFalse(because);
                    pageInfo["startCursor"]!.Type.Should().Be(JTokenType.Null, because);
                    pageInfo["endCursor"]!.Type.Should().Be(JTokenType.Null, because);
                }
                else
                {
                    ((string?)pageInfo["startCursor"]).Should().Be(ConnectionUtils.OffsetToCursor(afterOffset + 1),
                        because);
                    ((bool)pageInfo["hasPreviousPage"]!).Should().BeTrue(because);
                    ((bool)pageInfo["hasNextPage"]!).Should().Be(total > afterOffset + 1 + First, because);
                }
            }
        }
    }

    public static TheoryData<string> TopLevelForms() => ["CkTypes", "CkModels", "RuntimeEntities", "TransientRows", "PersistedRows"];

    [Theory]
    [MemberData(nameof(TopLevelForms))]
    public async Task TopLevelPage_PastTheEnd_StillAnswersIncompleteSlice(string form)
    {
        // The documented out-of-range signal of the top-level connections (CkQuery, the runtime entities of
        // RuntimeModelQuery, the rows of RtQueryDtoType): list views reset to page 1 on INCOMPLETE_SLICE
        // (AB#4689, AB#8801, AB#8804). AB#10753 changes only the nested connections.
        await WithTopLevelQueryAsync(form, async queryOf =>
        {
            var (totalResult, totalAnswer) = await QueryConnectionAsync(queryOf("first: 1", "totalCount"));
            totalResult.Errors.Should().BeNullOrEmpty(totalAnswer.ToString());
            var total = (int)totalAnswer.SelectToken("$..page.totalCount")!;
            total.Should().BeGreaterThan(0, $"{form}: the test data has items");

            var paging = $"first: 2, after: \"{ConnectionUtils.OffsetToCursor(total + 3)}\"";
            var (result, answer) = await QueryConnectionAsync(queryOf(paging, "totalCount items { __typename }"));

            result.Errors.Should().NotBeNullOrEmpty($"{form}({paging}) of {total} items");
            answer.ToString().Should().Contain("INCOMPLETE_SLICE", $"{form}({paging}) of {total} items");
        });
    }

    private async Task<(global::GraphQL.ExecutionResult Result, JObject Answer)> QueryConnectionAsync(string query)
    {
        var result = await _fixture.ExecuteGraphQlAsync(query);
        return (result, JObject.Parse(_fixture.SerializeGraphQl(result)));
    }

    /// <summary>
    ///     Runs <paramref name="test" /> with a function that builds the query of one top-level form for the given paging
    ///     arguments and selection; the connection is aliased <c>page</c>. The persisted query is created and deleted here.
    /// </summary>
    private async Task WithTopLevelQueryAsync(string form, Func<Func<string, string, string>, Task> test)
    {
        switch (form)
        {
            case "CkTypes":
                await test((paging, selection) => $"{{ constructionKit {{ page: types({paging}) {{ {selection} }} }} }}");
                return;
            case "CkModels":
                await test((paging, selection) => $"{{ constructionKit {{ page: models({paging}) {{ {selection} }} }} }}");
                return;
            case "RuntimeEntities":
                await test((paging, selection) =>
                    $$"""{ runtime { page: runtimeEntities(ckId: "{{CarCkTypeId}}", {{paging}}) { {{selection}} } } }""");
                return;
            case "TransientRows":
                await test((paging, selection) => $$"""
                    { runtime { transientQuery { simple(ckId: "{{MeteringPointCkTypeId}}", columnPaths: ["meterReading"]) {
                        items { page: rows({{paging}}) { {{selection}} } } } } } }
                    """);
                return;
            case "PersistedRows":
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(form), form, null);
        }

        var create = await _fixture.ExecuteGraphQlAsync($$"""
            mutation { runtime { systemSimpleRtQuerys { create(entities: [{ name: "PagePastTheEnd",
                queryCkTypeId: "{{MeteringPointCkTypeId}}", columns: ["meterReading"] }]) { rtId } } } }
            """);
        create.Errors.Should().BeNullOrEmpty(_fixture.SerializeGraphQl(create));
        var queryRtId = JObject.Parse(_fixture.SerializeGraphQl(create))
            .SelectToken("data.runtime.systemSimpleRtQuerys.create[0].rtId")!.Value<string>();
        try
        {
            await test((paging, selection) => $$"""
                { runtime { runtimeQuery(rtId: "{{queryRtId}}") { items { page: rows({{paging}}) { {{selection}} } } } } }
                """);
        }
        finally
        {
            await _fixture.ExecuteGraphQlAsync($$"""
                mutation { runtime { systemSimpleRtQuerys { delete(rtIds: ["{{queryRtId}}"]) { deletedCount } } } }
                """);
        }
    }

    /// <summary>The nested connection per car, keyed by the car's rtId; the query must answer without errors.</summary>
    private async Task<IReadOnlyDictionary<string, JToken>> QueryAsync(string form, string paging, string selection)
    {
        var withComma = paging.Length == 0 ? "" : ", " + paging;
        var query = form switch
        {
            "TypedNavigation" => $$"""
                { runtime { assetRepositoryIntegrationTestCar(first: 50) { items { rtId
                    nested: children(ckTypeIds: ["{{ReadingCkTypeId}}"]{{withComma}}) { {{selection}} } } } } }
                """,
            "GenericOfTypedEntity" => $$"""
                { runtime { assetRepositoryIntegrationTestCar(first: 50) { items { rtId
                    nested: associations(roleId: "System/ParentChild", direction: INBOUND, ckId: "{{ReadingCkTypeId}}"{{withComma}}) { {{selection}} } } } } }
                """,
            "GenericTargets" => $$"""
                { runtime { runtimeEntities(ckId: "{{CarCkTypeId}}", first: 50) { items { rtId
                    associations { nested: targets(roleId: "System/ParentChild", direction: INBOUND, ckId: "{{ReadingCkTypeId}}"{{withComma}}) { {{selection}} } } } } } }
                """,
            "IndirectOfTypedEntity" => $$"""
                { runtime { assetRepositoryIntegrationTestCar(first: 50) { items { rtId
                    nested: associations(roleId: "System/ParentChild", direction: INBOUND, ckId: "{{ReadingCkTypeId}}", includeIndirect: true{{withComma}}) { {{selection}} } } } } }
                """,
            "IndirectGenericTargets" => $$"""
                { runtime { runtimeEntities(ckId: "{{CarCkTypeId}}", first: 50) { items { rtId
                    associations { nested: targets(roleId: "System/ParentChild", direction: INBOUND, ckId: "{{ReadingCkTypeId}}", includeIndirect: true{{withComma}}) { {{selection}} } } } } } }
                """,
            "Definitions" => $$"""
                { runtime { runtimeEntities(ckId: "{{CarCkTypeId}}", first: 50) { items { rtId
                    associations { nested: definitions(roleId: "System/ParentChild", direction: INBOUND, relatedRtCkId: "{{ReadingCkTypeId}}"{{withComma}}) { {{selection}} } } } } } }
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(form), form, null)
        };

        var result = await _fixture.ExecuteGraphQlAsync(query);
        var answer = JObject.Parse(_fixture.SerializeGraphQl(result));
        result.Errors.Should().BeNullOrEmpty(answer.ToString());
        return answer.SelectTokens("$..items[?(@.rtId)]")
            .ToDictionary(car => (string)car["rtId"]!, car => car.SelectToken("$..nested")!);
    }
}
