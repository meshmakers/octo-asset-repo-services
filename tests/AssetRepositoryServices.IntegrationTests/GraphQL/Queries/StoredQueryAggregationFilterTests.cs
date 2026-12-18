using System.Text.RegularExpressions;
using FluentAssertions;
using GraphQL;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.GraphQL.Queries;

/// <summary>
///     The <c>aggregations</c> field of a stored query (<c>runtimeQuery(rtId) { items { aggregations } }</c>)
///     covers exactly the entities the stored query selects - the same set as its <c>rows</c> - and loads only those.
/// </summary>
/// <remarks>
///     The sample data holds 8 active metering points (one in maintenance) with different meter readings, so every
///     filter below yields another count and sum than the whole type (8 entities, sum 337950); 4 vehicles, 3 of them
///     with readings.
/// </remarks>
[Collection(PersistentQueryCollection.Name)]
public sealed class StoredQueryAggregationFilterTests
{
    private const string MeteringPoint = "AssetRepositoryIntegrationTest/MeteringPoint";
    private const string Vehicle = "AssetRepositoryIntegrationTest/Vehicle";
    private const string ColumnTypeProbe = "AssetRepositoryIntegrationTest/ColumnTypeProbe";
    private const string FacilityName = "parent.assetRepositoryIntegrationTestOperatingFacility->name";
    private const string Readings = "children.assetRepositoryIntegrationTestVehicleReading";
    private const string MeteringPointCollection = "RtEntity_AssetRepositoryIntegrationTestAsset";
    private const int AllCount = 8;
    private const long AllSum = 337950;

    private readonly GraphQlTestFixture _fixture;
    private readonly ITestOutputHelper _output;

    public StoredQueryAggregationFilterTests(GraphQlTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
        _output = output;
    }

    [Theory]
    [InlineData("operatingStatus", "EQUALS", "2", 1, 42150)]
    [InlineData("operatingStatus", "NOT_EQUALS", "2", 7, 295800)]
    [InlineData("meterReading", "LESS_THAN", "12456", 2, 13501)]
    [InlineData("meterReading", "LESS_EQUAL_THAN", "12456", 3, 25957)]
    [InlineData("meterReading", "GREATER_THAN", "42150", 2, 202467)]
    [InlineData("meterReading", "GREATER_EQUAL_THAN", "42150", 3, 244617)]
    [InlineData("meteringPointNumber", "IN", "[\"AT0010001234567890\",\"AT0020001234567891\"]", 2, 58134)]
    [InlineData("meteringPointNumber", "NOT_IN", "[\"AT0010001234567890\",\"AT0020001234567891\"]", 6, 279816)]
    [InlineData("meteringPointNumber", "LIKE", "AT0010*", 5, 311993)]
    [InlineData("meteringPointNumber", "MATCH_REG_EX", "^AT00[34]0", 2, 13501)]
    [InlineData("meterReading", "LESS_THAN", "0", 0, 0)]
    public async Task SimpleQuery_AggregationsCoverTheEntitiesOfTheStoredFilter(string path, string op, string value,
        int expectedCount, long expectedSum)
    {
        await using var query = await CreateAsync("SimpleRtQuery", MeteringPoint, """["name"]""",
            Filter(path, op, value));

        var item = await RunAsync(query, $"rows {{ totalCount }} {Aggregations}");

        item.SelectToken("rows.totalCount")!.Value<int>().Should().Be(expectedCount, "the rows are the reference");
        AssertCountAndSum(item, expectedCount, expectedSum);
    }

    [Theory]
    [InlineData("ANY_EQ", "red", 2)]
    [InlineData("ANY_LIKE", "re*", 3)]
    public async Task SimpleQuery_ArrayOperators_SelectTheSameEntitiesAsTheRows(string op, string value,
        int expectedCount)
    {
        var rtIds = new List<string>();
        try
        {
            foreach (var tags in new[] { """["red", "blue"]""", """["red"]""", """["rest"]""", """["blue"]""" })
            {
                rtIds.Add(await CreateEntityAsync("assetRepositoryIntegrationTestColumnTypeProbes",
                    $"probeStringArray: {tags}"));
            }

            await using var query = await CreateAsync("SimpleRtQuery", ColumnTypeProbe, """["probeString"]""",
                Filter("probeStringArray", op, value));

            var item = await RunAsync(query, """
                rows { totalCount }
                aggregations(aggregations: { countAttributePaths: ["probeStringArray"] }) { items { count } }
                """);

            item.SelectToken("rows.totalCount")!.Value<int>().Should().Be(expectedCount);
            item.SelectToken("aggregations.items[0].count")!.Value<int>().Should().Be(expectedCount);
        }
        finally
        {
            foreach (var rtId in rtIds)
            {
                await DeleteAsync(rtId, ColumnTypeProbe);
            }
        }
    }

    [Theory]
    [InlineData("rows { totalCount }")]
    [InlineData(VehicleCount)]
    public async Task MatchOperator_TakesNoStoredValue_AndIsRefusedByBothFields(string field)
    {
        // MATCH needs a sub-filter; a stored filter holds a text, so neither field may ignore it and return everything.
        await using var query = await CreateAsync("SimpleRtQuery", ColumnTypeProbe, """["probeString"]""",
            Filter("probeStringArray", "MATCH", "red"));

        var result = await ExecuteAsync(query, field.Replace("\"name\"", "\"probeString\""));

        result.Errors.Should().NotBeNullOrEmpty(_fixture.SerializeGraphQl(result));
    }

    [Theory]
    [InlineData("rows { totalCount }")]
    [InlineData(VehicleCount)]
    public async Task StoredFilterOnASecret_IsRefusedByBothFields(string field)
    {
        await using var query = await CreateAsync("SimpleRtQuery", "AssetRepositoryIntegrationTest/ServiceCredential",
            """["name"]""", Filter("apiKey", "EQUALS", "guess"));

        var result = await ExecuteAsync(query, field);

        result.Errors.Should().ContainSingle(_fixture.SerializeGraphQl(result))
            .Which.Code.Should().Be("SecretAttributeNotQueryable");
    }

    [Fact]
    public async Task SimpleQuery_SeveralStoredFilters_AreCombined()
    {
        await using var query = await CreateAsync("SimpleRtQuery", MeteringPoint, """["name"]""",
            Filter("operatingStatus", "EQUALS", "1") + Filter("meterReading", "GREATER_THAN", "40000"));

        var item = await RunAsync(query, $"rows {{ totalCount }} {Aggregations}");

        item.SelectToken("rows.totalCount")!.Value<int>().Should().Be(2);
        AssertCountAndSum(item, 2, 202467);
    }

    [Theory]
    [InlineData("SimpleRtQuery", """["name"]""", "")]
    [InlineData("AggregationRtQuery", """[{ attributePath: "meterReading", aggregationType: SUM }]""", "")]
    [InlineData("GroupingAggregationRtQuery", """[{ attributePath: "meterReading", aggregationType: SUM }]""",
        """groupingColumns: ["operatingStatus"]""")]
    public async Task EveryStoredQueryType_AggregationsApplyTheStoredFilter_AndWithoutFilterCoverTheType(
        string queryType, string columns, string extra)
    {
        await using var filtered = await CreateAsync(queryType, MeteringPoint, columns,
            Filter("meterReading", "GREATER_THAN", "40000"), extra);
        await using var unfiltered = await CreateAsync(queryType, MeteringPoint, columns, "", extra);

        AssertCountAndSum(await RunAsync(filtered, Aggregations), 3, 244617);
        AssertCountAndSum(await RunAsync(unfiltered, Aggregations), AllCount, AllSum);
    }

    [Fact]
    public async Task StoredFilterWithoutAMatch_HasNoMinimumMaximumAndAverage()
    {
        var noMatch = Filter("meterReading", "LESS_THAN", "0");
        await using var simple = await CreateAsync("SimpleRtQuery", MeteringPoint, """["name"]""", noMatch);
        await using var aggregation = await CreateAsync("AggregationRtQuery", MeteringPoint, """
            [{ attributePath: "meterReading", aggregationType: MINIMUM },
             { attributePath: "meterReading", aggregationType: MAXIMUM },
             { attributePath: "meterReading", aggregationType: AVERAGE }]
            """, noMatch);

        var item = await RunAsync(simple, """
            aggregations(aggregations: { minValueAttributePaths: ["meterReading"],
                maxValueAttributePaths: ["meterReading"], avgAttributePaths: ["meterReading"] }) {
              items { count minStatistics { value } maxStatistics { value } avgStatistics { value } } }
            """);
        var rows = await RunAsync(aggregation, "rows { items { cells { items { attributePath value } } } }");

        item.SelectToken("aggregations.items[0].count")!.Value<int>().Should().Be(0);
        item.SelectTokens("aggregations.items[0].*[0].value").Should().HaveCount(3)
            .And.OnlyContain(v => v.Type == JTokenType.Null);
        rows.SelectTokens("rows.items[0].cells.items[*].value").Should().HaveCount(3)
            .And.OnlyContain(v => v.Type == JTokenType.Null);
    }

    [Fact]
    public async Task GroupBy_GroupsOnlyTheEntitiesOfTheStoredFilter()
    {
        // Over 40000: two OK (45678, 156789) and the one in maintenance (42150). The whole type has 7 OK.
        await using var query = await CreateAsync("SimpleRtQuery", MeteringPoint, """["name"]""",
            Filter("meterReading", "GREATER_THAN", "40000"));

        var item = await RunAsync(query, """
            aggregations(aggregations: { groupBy: { groupByAttributePaths: ["operatingStatus"],
                sumAttributePaths: ["meterReading"] } }) {
              items { count groupBy { keys count sumStatistics { value } } } }
            """);

        var groups = item.SelectToken("aggregations.items[0].groupBy")!
            .Select(g => (g["count"]!.Value<int>(), g.SelectToken("sumStatistics[0].value")!.Value<long>()));
        groups.Should().BeEquivalentTo([(2, 202467L), (1, 42150L)]);
    }

    [Fact]
    public async Task NavigationFilter_SelectsTheSameEntitiesAsTheRows()
    {
        // One of the four vehicles stands at this facility.
        await using var query = await CreateAsync("SimpleRtQuery", Vehicle, """["name"]""",
            Filter(FacilityName, "EQUALS", "Bürogebäude Gewerbepark 7"));

        var item = await RunAsync(query, $"rows {{ totalCount }} {VehicleCount}");

        item.SelectToken("rows.totalCount")!.Value<int>().Should().Be(1);
        item.SelectToken("aggregations.items[0].count")!.Value<int>().Should().Be(1);
    }

    [Theory]
    [InlineData("")]
    [InlineData("first: 10, ")]
    public async Task NavigationFilterWithoutAMatch_CountsZero_AlsoWhenPaged(string paging)
    {
        await using var query = await CreateAsync("SimpleRtQuery", Vehicle, """["name"]""",
            Filter(FacilityName, "EQUALS", "No such facility"));

        var item = await RunAsync(query, $$"""
            rows({{paging}}after: null) { totalCount }
            aggregations({{paging}}aggregations: { countAttributePaths: ["year"],
                sumAttributePaths: ["year"], minValueAttributePaths: ["year"],
                groupBy: { groupByAttributePaths: ["name"] } }) {
              items { count countStatistics { value } sumStatistics { value } minStatistics { value }
                groupBy { count } } }
            """);

        item.SelectToken("rows.totalCount")!.Value<int>().Should().Be(0);
        AssertCountAndSum(item, 0, 0);
        item.SelectToken("aggregations.items[0].minStatistics[0].value")!.Type.Should().Be(JTokenType.Null);
        item.SelectToken("aggregations.items[0].groupBy")!.Should().BeEmpty();
    }

    [Theory]
    [InlineData("totalCount", "GREATER_EQUAL_THAN", "2")]
    [InlineData("totalCount", "EQUALS", "0")]
    [InlineData("exists", "EQUALS", "true")]
    [InlineData("exists", "EQUALS", "false")]
    public async Task AssociationMetaFilter_SelectsTheSameEntitiesAsTheRows(string meta, string op, string value)
    {
        // Compared with the rows only, without a number: both fields must treat a stored '::' filter alike.
        await using var query = await CreateAsync("SimpleRtQuery", Vehicle, """["name"]""",
            Filter($"{Readings}::{meta}", op, value));

        var item = await RunAsync(query, $"rows {{ totalCount }} {VehicleCount}");

        item.SelectToken("aggregations.items[0].count")!.Value<int>().Should()
            .Be(item.SelectToken("rows.totalCount")!.Value<int>());
    }

    [Fact]
    public async Task ColumnOverAnNAssociation_KeepsTheEntitiesWithoutAssociation_LikeTheRows()
    {
        // The rows keep the vehicle without readings (a null cell); the aggregation must count it too.
        await using var query = await CreateAsync("SimpleRtQuery", Vehicle,
            $"""["name", "{Readings}->readingValue"]""", "");

        var item = await RunAsync(query, $"rows {{ totalCount }} {VehicleCount}");

        item.SelectToken("rows.totalCount")!.Value<int>().Should().Be(4);
        item.SelectToken("aggregations.items[0].count")!.Value<int>().Should().Be(4);
    }

    [Theory]
    [InlineData("FILTER", 2)]
    [InlineData("INCLUDE", 4)]
    public async Task StoredNavigationFilterMode_IsApplied(string mode, int expectedCount)
    {
        // Two of the four readings belong to a car, two to a truck: FILTER drops the truck readings.
        await using var query = await CreateAsync("SimpleRtQuery", "AssetRepositoryIntegrationTest/VehicleReading",
            """["name", "parent.assetRepositoryIntegrationTestCar->name"]""", "", $"navigationFilterMode: {mode}");

        var item = await RunAsync(query, $"rows {{ totalCount }} {VehicleCount}");

        item.SelectToken("rows.totalCount")!.Value<int>().Should().Be(expectedCount);
        item.SelectToken("aggregations.items[0].count")!.Value<int>().Should().Be(expectedCount);
    }

    [Fact]
    public async Task RuntimeFilterOfTheRows_IsCombinedWithTheStoredFilter_AndDoesNotReachTheAggregations()
    {
        await using var query = await CreateAsync("SimpleRtQuery", MeteringPoint, """["name"]""",
            Filter("meterReading", "GREATER_THAN", "40000"));

        var item = await RunAsync(query, $$"""
            rows(fieldFilter: [{ attributePath: "operatingStatus", operator: EQUALS, comparisonValue: 2 }]) { totalCount }
            {{Aggregations}}
            """);

        item.SelectToken("rows.totalCount")!.Value<int>().Should().Be(1, "stored and runtime filter are combined");
        AssertCountAndSum(item, 3, 244617);
    }

    [Theory]
    [InlineData("AggregationRtQuery", "", "42150")]
    [InlineData("GroupingAggregationRtQuery", """groupingColumns: ["operatingStatus"]""", "42150")]
    public async Task AggregatingRows_CombineStoredAndRuntimeFilter(string queryType, string extra, string expectedSum)
    {
        await using var query = await CreateAsync(queryType, MeteringPoint,
            """[{ attributePath: "meterReading", aggregationType: SUM }]""",
            Filter("meterReading", "GREATER_THAN", "40000"), extra);

        var item = await RunAsync(query, """
            rows(fieldFilter: [{ attributePath: "operatingStatus", operator: EQUALS, comparisonValue: 2 }]) {
              totalCount items { cells { items { attributePath value } } } }
            """);

        item.SelectToken("rows.totalCount")!.Value<int>().Should().Be(1);
        item.SelectTokens("rows.items[0].cells.items[*].value").Select(v => v.ToString()).Should()
            .Contain(expectedSum);
    }

    [Fact]
    public async Task Aggregations_LoadOnlyTheEntitiesOfTheStoredFilter()
    {
        await using var filtered = await CreateAsync("SimpleRtQuery", MeteringPoint, """["name"]""",
            Filter("meterReading", "GREATER_THAN", "40000"));
        await using var unfiltered = await CreateAsync("SimpleRtQuery", MeteringPoint, """["name"]""", "");

        // The pair case proves that the profiler sees the load of the whole type.
        (await LoadedMeteringPointsAsync(unfiltered)).Should().Be(AllCount);
        (await LoadedMeteringPointsAsync(filtered)).Should().Be(3);
    }

    private const string Aggregations = """
        aggregations(aggregations: { countAttributePaths: ["meterReading"], sumAttributePaths: ["meterReading"] }) {
          items { count countStatistics { value } sumStatistics { value } } }
        """;

    private const string VehicleCount =
        """aggregations(aggregations: { countAttributePaths: ["name"] }) { items { count } }""";

    private static void AssertCountAndSum(JToken item, int expectedCount, long expectedSum)
    {
        var aggregation = item.SelectToken("aggregations.items[0]")!;
        aggregation["count"]!.Value<int>().Should().Be(expectedCount);
        (aggregation.SelectToken("countStatistics[0].value")?.Value<long?>() ?? 0).Should().Be(expectedCount);
        (aggregation.SelectToken("sumStatistics[0].value")?.Value<long?>() ?? 0).Should().Be(expectedSum);
    }

    private static string Filter(string path, string op, string value) =>
        $"{{ attributePath: \"{path}\", operator: {op}, comparisonValue: {JValue.CreateString(value).ToString(Newtonsoft.Json.Formatting.None)} }} ";

    private async Task<StoredQuery> CreateAsync(string queryType, string ckTypeId, string columns, string filters,
        string extra = "")
    {
        var rtId = await CreateEntityAsync($"system{queryType}s", $"""
            name: "StoredAggregation-{Guid.NewGuid():N}", queryCkTypeId: "{ckTypeId}", columns: {columns},
            fieldFilter: [{filters}] {extra}
            """);
        return new StoredQuery(rtId, () => DeleteAsync(rtId, $"System/{queryType}"));
    }

    private async Task<string> CreateEntityAsync(string mutationField, string fields)
    {
        var result = await _fixture.ExecuteGraphQlAsync(
            $$"""mutation { runtime { {{mutationField}} { create(entities: [{ {{fields}} }]) { rtId } } } }""");
        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().BeNullOrEmpty(json);
        return JObject.Parse(json).SelectToken($"data.runtime.{mutationField}.create[0].rtId")!.Value<string>()!;
    }

    private async Task DeleteAsync(string rtId, string ckTypeId)
    {
        var result = await _fixture.ExecuteGraphQlAsync($$"""
            mutation { runtime { runtimeEntities {
              delete(entities: [{ rtId: "{{rtId}}", ckTypeId: "{{ckTypeId}}" }]) } } }
            """);
        result.Errors.Should().BeNullOrEmpty();
    }

    private Task<ExecutionResult> ExecuteAsync(StoredQuery query, string fields) => _fixture.ExecuteGraphQlAsync(
        $$"""{ runtime { runtimeQuery(rtId: "{{query.RtId}}") { items { {{fields}} } } } }""");

    private async Task<JToken> RunAsync(StoredQuery query, string fields)
    {
        var result = await ExecuteAsync(query, fields);
        var json = _fixture.SerializeGraphQl(result);
        _output.WriteLine(json);
        result.Errors.Should().BeNullOrEmpty(json);
        return JObject.Parse(json).SelectToken("data.runtime.runtimeQuery.items[0]")!;
    }

    /// <summary>The metering point documents an <c>aggregations</c> read returns, from the MongoDB profiler.</summary>
    private async Task<long> LoadedMeteringPointsAsync(StoredQuery query)
    {
        var database = new MongoClient(_fixture.GetConnectionString()).GetDatabase(_fixture.SystemDatabaseName);
        await database.RunCommandAsync<BsonDocument>(new BsonDocument("profile", 0));
        await database.DropCollectionAsync("system.profile");
        await database.RunCommandAsync<BsonDocument>(new BsonDocument("profile", 2));
        try
        {
            await RunAsync(query, Aggregations);
        }
        finally
        {
            await database.RunCommandAsync<BsonDocument>(new BsonDocument("profile", 0));
        }

        var ns = database.DatabaseNamespace.DatabaseName + "." + MeteringPointCollection;
        var entries = await database.GetCollection<BsonDocument>("system.profile")
            .Find(Builders<BsonDocument>.Filter.Regex("ns", new BsonRegularExpression("^" + Regex.Escape(ns) + "$")))
            .ToListAsync();
        return entries.Sum(e => e.GetValue("nreturned", 0).ToInt64());
    }

    private sealed record StoredQuery(string RtId, Func<Task> Delete) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await Delete();
    }
}
