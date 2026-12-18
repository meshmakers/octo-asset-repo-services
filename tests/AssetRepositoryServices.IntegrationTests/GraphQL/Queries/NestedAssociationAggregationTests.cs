using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.GraphQL.Queries;

/// <summary>
///     AB#11257: <c>aggregation</c> and <c>fieldAggregations</c> of a nested association connection return the value of
///     each parent's page, for every nested form. The bounds are covered by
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

    public static TheoryData<string> Forms() =>
        ["TypedNavigation", "GenericOfTypedEntity", "GenericTargets", "IndirectOfTypedEntity", "IndirectGenericTargets"];

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task Aggregation_ReturnsTheValuesOfEachParent(string form)
    {
        var cars = await QueryCarsAsync(form, $"first: 10, {Statistics}", Values);

        var aggregation = cars[CarWithReadings]["aggregation"]!;
        aggregation["count"]!.Value<int>().Should().Be(2, form);
        Value(aggregation, "countStatistics").Should().Be(2, form);
        Value(aggregation, "minStatistics").Should().Be(75, form);
        Value(aggregation, "maxStatistics").Should().Be(45678.5, form);
        Value(aggregation, "avgStatistics").Should().Be(22876.75, form);
        Value(aggregation, "sumStatistics").Should().Be(45753.5, form);
        cars[CarWithoutReadings].SelectToken("aggregation.count")!.Value<int>().Should().Be(0, form);
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task FieldAggregations_ReturnTheGroupsOfEachParent(string form)
    {
        var cars = await QueryCarsAsync(form,
            """first: 10, aggregations: { groupBy: { groupByAttributePaths: ["name"], sumAttributePaths: ["readingValue"] } }""",
            "fieldAggregations { keys count sumStatistics { value } }");

        cars[CarWithReadings]["fieldAggregations"]!
            .Select(g => (g["keys"]![0]!.Value<string>(), g["count"]!.Value<int>(), Value(g, "sumStatistics")))
            .Should().BeEquivalentTo([("Mileage Reading BMW", 1, 45678.5), ("Fuel Level Reading BMW", 1, 75d)], form);
        cars[CarWithoutReadings]["fieldAggregations"]!.Should().BeEmpty(form);
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task Aggregation_CoversTheLoadedPage_AsOnATopLevelConnection(string form)
    {
        var cars = await QueryCarsAsync(form, $"first: 1, {Statistics}", Values);

        cars[CarWithReadings]["totalCount"]!.Value<int>().Should().Be(2, form);
        cars[CarWithReadings].SelectToken("aggregation.count")!.Value<int>().Should().Be(1, form);
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task Aggregation_AppliesTheFilterOfTheConnection(string form)
    {
        var cars = await QueryCarsAsync(form,
            $$"""first: 10, fieldFilter: [{ attributePath: "readingValue", operator: LESS_THAN, comparisonValue: 100 }], {{Statistics}}""",
            Values);

        cars[CarWithReadings].SelectToken("aggregation.count")!.Value<int>().Should().Be(1, form);
        Value(cars[CarWithReadings]["aggregation"]!, "sumStatistics").Should().Be(75, form);
    }

    [Theory]
    [InlineData("parent(ckTypeIds: [\"" + Car + "\"], first: 10, aggregations: { maxValueAttributePaths: [\"year\"] })")]
    [InlineData("associations(roleId: \"System/ParentChild\", direction: OUTBOUND, ckId: \"" + Car +
                "\", first: 10, aggregations: { maxValueAttributePaths: [\"year\"] })")]
    public async Task OutboundNavigation_ReturnsTheAggregation(string navigation)
    {
        var items = await ItemsAsync($$"""
            { runtime { assetRepositoryIntegrationTestVehicleReading(first: 50) { items { rtId
                nested: {{navigation}} { aggregation { count maxStatistics { value } } } } } } }
            """);

        // Readings …0001 and …0002 belong to the car of 2022, …0003 and …0004 to trucks.
        var ofCar = items["67000005eeee5555ffff0001"]["aggregation"]!;
        ofCar["count"]!.Value<int>().Should().Be(1);
        Value(ofCar, "maxStatistics").Should().Be(2022);
        items["67000005eeee5555ffff0003"].SelectToken("aggregation.count")!.Value<int>().Should().Be(0);
    }

    private static double Value(JToken aggregation, string statistics) =>
        aggregation.SelectToken($"{statistics}[0].value")!.Value<double>();

    private Task<IReadOnlyDictionary<string, JToken>> QueryCarsAsync(string form, string arguments, string selection)
    {
        const string typed = "assetRepositoryIntegrationTestCar(first: 50)";
        const string generic = $"runtimeEntities(ckId: \"{Car}\", first: 50)";
        const string inbound = $"roleId: \"System/ParentChild\", direction: INBOUND, ckId: \"{Reading}\"";
        var (root, nested) = form switch
        {
            "TypedNavigation" => (typed, $"nested: children(ckTypeIds: [\"{Reading}\"], {arguments}) {{ {selection} }}"),
            "GenericOfTypedEntity" => (typed, $"nested: associations({inbound}, {arguments}) {{ {selection} }}"),
            "GenericTargets" => (generic,
                $"associations {{ nested: targets({inbound}, {arguments}) {{ {selection} }} }}"),
            "IndirectOfTypedEntity" => (typed,
                $"nested: associations({inbound}, includeIndirect: true, {arguments}) {{ {selection} }}"),
            "IndirectGenericTargets" => (generic,
                $"associations {{ nested: targets({inbound}, includeIndirect: true, {arguments}) {{ {selection} }} }}"),
            _ => throw new ArgumentOutOfRangeException(nameof(form), form, null)
        };

        return ItemsAsync($"{{ runtime {{ {root} {{ items {{ rtId {nested} }} }} }} }}");
    }

    private async Task<IReadOnlyDictionary<string, JToken>> ItemsAsync(string query)
    {
        var result = await _fixture.ExecuteGraphQlAsync(query);
        var answer = JObject.Parse(_fixture.SerializeGraphQl(result));
        result.Errors.Should().BeNullOrEmpty(answer.ToString());
        return answer.SelectTokens("$..items[?(@.rtId)]")
            .ToDictionary(item => (string)item["rtId"]!, item => item.SelectToken("$..nested")!);
    }
}
