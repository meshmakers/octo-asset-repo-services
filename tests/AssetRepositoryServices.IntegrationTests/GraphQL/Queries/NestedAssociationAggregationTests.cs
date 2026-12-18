using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.GraphQL.Queries;

/// <summary>
///     AB#11257: <c>aggregation</c> and <c>fieldAggregations</c> of a nested association connection return the value of
///     each parent's page on the typed navigations. The generic connections
///     (<c>associations(...)</c>, <c>targets(...)</c>) have neither field in the schema. The bounds are covered by
///     <see cref="RuntimeAggregationBoundGraphQlTests" />.
/// </summary>
/// <remarks>Car …0001 has the readings 45678.5 and 75, car …0002 has none.</remarks>
[Collection(PersistentQueryCollection.Name)]
public sealed class NestedAssociationAggregationTests
{
    private const string Reading = "AssetRepositoryIntegrationTest/VehicleReading";
    private const string Car = "AssetRepositoryIntegrationTest/Car";
    private const string CarWithReadings = "67000004dddd4444eeee0001";
    private const string CarWithoutReadings = "67000004dddd4444eeee0002";

    private const string Statistics = """
        aggregations: { countAttributePaths: ["readingValue"], minValueAttributePaths: ["readingValue"],
          maxValueAttributePaths: ["readingValue"], avgAttributePaths: ["readingValue"],
          sumAttributePaths: ["readingValue"] }
        """;

    private const string Values = """
        totalCount aggregation { count countStatistics { value } minStatistics { value } maxStatistics { value }
          avgStatistics { value } sumStatistics { value } }
        """;

    private readonly GraphQlTestFixture _fixture;

    public NestedAssociationAggregationTests(GraphQlTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
    }

    [Fact]
    public async Task Aggregation_ReturnsTheValuesOfEachParent()
    {
        var cars = await QueryCarsAsync($"first: 10, {Statistics}", Values, $", rtId: \"{CarWithReadings}\"");

        var aggregation = cars[CarWithReadings]["aggregation"]!;
        aggregation["count"]!.Value<int>().Should().Be(2);
        Value(aggregation, "countStatistics").Should().Be(2);
        Value(aggregation, "minStatistics").Should().Be(75);
        Value(aggregation, "maxStatistics").Should().Be(45678.5);
        Value(aggregation, "avgStatistics").Should().Be(22876.75);
        Value(aggregation, "sumStatistics").Should().Be(45753.5);
    }

    [Fact]
    public async Task Aggregation_OfAParentWithoutTargets_CountsZero()
    {
        // One parent without targets must not fail the aggregation of the others.
        var cars = await QueryCarsAsync($"first: 10, {Statistics}", Values);

        cars[CarWithReadings].SelectToken("aggregation.count")!.Value<int>().Should().Be(2);
        var empty = cars[CarWithoutReadings]["aggregation"]!;
        empty["count"]!.Value<int>().Should().Be(0);
        Value(empty, "countStatistics").Should().Be(0);
        Value(empty, "sumStatistics").Should().Be(0);
        foreach (var statistics in new[] { "minStatistics", "maxStatistics", "avgStatistics" })
        {
            empty.SelectToken($"{statistics}[0].value")!.Type.Should().Be(JTokenType.Null, statistics);
        }
    }

    [Fact]
    public async Task FieldAggregations_ReturnTheGroupsOfEachParent()
    {
        var cars = await QueryCarsAsync(
            """first: 10, aggregations: { groupBy: { groupByAttributePaths: ["name"], sumAttributePaths: ["readingValue"] } }""",
            "fieldAggregations { keys count sumStatistics { value } }");

        cars[CarWithReadings]["fieldAggregations"]!
            .Select(g => (g["keys"]![0]!.Value<string>(), g["count"]!.Value<int>(), Value(g, "sumStatistics")))
            .Should().BeEquivalentTo([("Mileage Reading BMW", 1, 45678.5), ("Fuel Level Reading BMW", 1, 75d)]);
        cars[CarWithoutReadings]["fieldAggregations"]!.Should().BeEmpty();
    }

    [Fact]
    public async Task Aggregation_CoversTheLoadedPage_AsOnATopLevelConnection()
    {
        var cars = await QueryCarsAsync($"first: 1, {Statistics}", Values, $", rtId: \"{CarWithReadings}\"");

        cars[CarWithReadings]["totalCount"]!.Value<int>().Should().Be(2);
        cars[CarWithReadings].SelectToken("aggregation.count")!.Value<int>().Should().Be(1);
    }

    [Fact]
    public async Task Aggregation_AppliesTheFilterOfTheConnection()
    {
        var cars = await QueryCarsAsync(
            $$"""first: 10, fieldFilter: [{ attributePath: "readingValue", operator: LESS_THAN, comparisonValue: 100 }], {{Statistics}}""",
            Values, $", rtId: \"{CarWithReadings}\"");

        cars[CarWithReadings].SelectToken("aggregation.count")!.Value<int>().Should().Be(1);
        Value(cars[CarWithReadings]["aggregation"]!, "sumStatistics").Should().Be(75);
    }

    [Fact]
    public async Task OutboundNavigation_ReturnsTheAggregation()
    {
        var items = await ItemsAsync($$"""
            { runtime { assetRepositoryIntegrationTestVehicleReading(first: 50) { items { rtId
                nested: parent(ckTypeIds: ["{{Car}}"], first: 10, aggregations: { sumAttributePaths: ["year"] }) {
                  aggregation { count sumStatistics { value } } } } } } }
            """);

        // Readings …0001 and …0002 belong to the car of 2022, …0003 and …0004 to trucks.
        var ofCar = items["67000005eeee5555ffff0001"]["aggregation"]!;
        ofCar["count"]!.Value<int>().Should().Be(1);
        Value(ofCar, "sumStatistics").Should().Be(2022);
        items["67000005eeee5555ffff0003"].SelectToken("aggregation.count")!.Value<int>().Should().Be(0);
    }

    private static double Value(JToken aggregation, string statistics) =>
        aggregation.SelectToken($"{statistics}[0].value")!.Value<double>();

    private Task<IReadOnlyDictionary<string, JToken>> QueryCarsAsync(string arguments, string selection,
        string carArguments = "") =>
        ItemsAsync($$"""
            { runtime { assetRepositoryIntegrationTestCar(first: 50{{carArguments}}) { items { rtId
                nested: children(ckTypeIds: ["{{Reading}}"], {{arguments}}) { {{selection}} } } } } }
            """);

    private async Task<IReadOnlyDictionary<string, JToken>> ItemsAsync(string query)
    {
        var result = await _fixture.ExecuteGraphQlAsync(query);
        var answer = JObject.Parse(_fixture.SerializeGraphQl(result));
        result.Errors.Should().BeNullOrEmpty(answer.ToString());
        return answer.SelectTokens("$..items[?(@.rtId)]")
            .ToDictionary(item => (string)item["rtId"]!, item => item.SelectToken("$..nested")!);
    }
}
