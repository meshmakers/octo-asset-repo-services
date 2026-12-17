using System.Diagnostics.Metrics;
using System.Text.RegularExpressions;
using FluentAssertions;
using GraphQL;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Configuration;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Observability;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.GraphQL.Queries;

/// <summary>
///     The aggregation bounds <c>RuntimeQueryGuard:MaxAggregationEntityCount</c> and
///     <c>RuntimeQueryGuard:MaxGroups</c> at the GraphQL API, per mode and per entry point (transient and stored
///     aggregation queries, top-level entity connections, nested association connections - their value is not exposed
///     yet). Enforce refuses with
///     <c>ASSET1009</c>, Warn runs and counts, Off is unchanged. The entity cap is proven with the MongoDB profiler: the
///     refused aggregation reads at most the limit + 1 documents.
/// </summary>
/// <remarks>
///     The sample data holds 10 metering points, 8 of them active (operating status: 7 OK, 1 maintenance; queries read only the active ones), 2 cars and 4 vehicle readings
///     (car <c>…0001</c> has 2 of them).
/// </remarks>
[Collection(AggregationBoundCollection.Name)]
public sealed class RuntimeAggregationBoundGraphQlTests : IDisposable
{
    private const string MeteringPointCkTypeId = "AssetRepositoryIntegrationTest/MeteringPoint";
    private const int MeteringPointCount = 8;

    // MeteringPoint derives from Asset, the collection root, so its documents live in Asset's collection.
    private const string MeteringPointCollection = "RtEntity_AssetRepositoryIntegrationTestAsset";
    private const string ReadingCkTypeId = "AssetRepositoryIntegrationTest/VehicleReading";
    private const string ReadingCollection = "RtEntity_AssetRepositoryIntegrationTestVehicleReading";
    private const int ReadingCount = 4;

    private readonly GraphQlTestFixture _fixture;
    private readonly ITestOutputHelper _output;
    private readonly RuntimeQueryGuardOptions _options;
    private readonly RuntimeQueryGuardMode _previousMode;
    private readonly int _previousMaxGroups;
    private readonly int _previousMaxEntities;
    private readonly int _previousMaxPageSize;
    private readonly MeterListener _listener = new();
    private readonly List<Dictionary<string, object?>> _measurements = [];

    public RuntimeAggregationBoundGraphQlTests(GraphQlTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
        _fixture.OutputHelper = output;

        _options = fixture.Provider!.GetRequiredService<IOptionsMonitor<RuntimeQueryGuardOptions>>().CurrentValue;
        _previousMode = _options.Mode;
        _previousMaxGroups = _options.MaxGroups;
        _previousMaxEntities = _options.MaxAggregationEntityCount;
        _previousMaxPageSize = _options.MaxPageSize;

        var meterFactory = fixture.Provider!.GetRequiredService<IMeterFactory>();
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, meterFactory) &&
                instrument.Name == RuntimeQueryGuardMetrics.AggregationAboveLimitMetricName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            lock (_measurements)
            {
                _measurements.Add(tags.ToArray().ToDictionary(t => t.Key, t => t.Value));
            }
        });
        _listener.Start();
    }

    public enum EntryPoint
    {
        TransientGrouping,
        PersistedGrouping,
        EntityConnectionGrouping
    }

    public static TheoryData<RuntimeQueryGuardMode, EntryPoint> GroupMatrix()
    {
        var data = new TheoryData<RuntimeQueryGuardMode, EntryPoint>();
        foreach (var mode in Enum.GetValues<RuntimeQueryGuardMode>())
        foreach (var entryPoint in Enum.GetValues<EntryPoint>())
        {
            data.Add(mode, entryPoint);
        }

        return data;
    }

    public void Dispose()
    {
        _listener.Dispose();
        _options.Mode = _previousMode;
        _options.MaxGroups = _previousMaxGroups;
        _options.MaxAggregationEntityCount = _previousMaxEntities;
        _options.MaxPageSize = _previousMaxPageSize;
    }

    [Fact]
    public void Options_HaveTheDocumentedDefaults()
    {
        var options = _fixture.Provider!.GetRequiredService<IOptions<RuntimeQueryGuardOptions>>().Value;

        options.MaxGroups.Should().Be(1000);
        options.MaxAggregationEntityCount.Should().Be(10000);
    }

    [Theory]
    [MemberData(nameof(GroupMatrix))]
    public async Task GroupsAboveMaxGroups_FollowTheMode(RuntimeQueryGuardMode mode, EntryPoint entryPoint)
    {
        // Grouped by the metering point number: 8 groups, above MaxGroups 3.
        _options.Mode = mode;
        _options.MaxGroups = 3;
        var (query, cleanup) = await GroupingQueryAsync(entryPoint, "meteringPointNumber");
        try
        {
            var result = await _fixture.ExecuteGraphQlAsync(query);
            var json = _fixture.SerializeGraphQl(result);
            _output.WriteLine(json);

            if (mode == RuntimeQueryGuardMode.Enforce)
            {
                AssertAggregationLimitError(result, "Groups", 3, "RuntimeQueryGuard:MaxGroups");
            }
            else
            {
                result.Errors.Should().BeNullOrEmpty($"the grouping runs in mode {mode}");
                GroupCount(json, entryPoint).Should().Be(MeteringPointCount);
            }

            var counted = Measurements("groups");
            if (mode == RuntimeQueryGuardMode.Off)
            {
                counted.Should().BeEmpty("Off neither logs nor counts");
            }
            else
            {
                counted.Should().ContainSingle().Which.Should()
                    .Contain(RuntimeQueryGuardMetrics.ModeLabel, mode == RuntimeQueryGuardMode.Enforce ? "enforce" : "warn")
                    .And.Contain(RuntimeQueryGuardMetrics.CkTypeLabel, MeteringPointCkTypeId);
            }
        }
        finally
        {
            await cleanup();
        }
    }

    [Theory]
    [InlineData(EntryPoint.TransientGrouping)]
    [InlineData(EntryPoint.PersistedGrouping)]
    [InlineData(EntryPoint.EntityConnectionGrouping)]
    public async Task GroupsWithinTheLimits_AreTheSameAsWithoutBound(EntryPoint entryPoint)
    {
        // Results below the limits: the same groups, values and totalCount with Enforce as with Off.
        var (query, cleanup) = await GroupingQueryAsync(entryPoint, "operatingStatus");
        try
        {
            _options.Mode = RuntimeQueryGuardMode.Off;
            var unbounded = _fixture.SerializeGraphQl(await _fixture.ExecuteGraphQlAsync(query));

            _options.Mode = RuntimeQueryGuardMode.Enforce;
            _options.MaxGroups = 2;
            _options.MaxAggregationEntityCount = MeteringPointCount;
            var bounded = _fixture.SerializeGraphQl(await _fixture.ExecuteGraphQlAsync(query));
            _output.WriteLine(bounded);

            bounded.Should().NotContain("\"errors\"");
            bounded.Should().Be(unbounded);
            GroupCount(bounded, entryPoint).Should().Be(2, "operating status OK and maintenance");
            Measurements("groups").Should().BeEmpty();
            Measurements("entities").Should().BeEmpty();
        }
        finally
        {
            await cleanup();
        }
    }

    [Theory]
    [InlineData(RuntimeQueryGuardMode.Off)]
    [InlineData(RuntimeQueryGuardMode.Warn)]
    [InlineData(RuntimeQueryGuardMode.Enforce)]
    public async Task ScalarAggregationAboveMaxEntities_FollowsTheModeAndLoadsAtMostTheLimitPlusOne(
        RuntimeQueryGuardMode mode)
    {
        _options.Mode = mode;
        _options.MaxAggregationEntityCount = 3;
        var query = $$"""
            { runtime { transientQuery { aggregation(ckId: "{{MeteringPointCkTypeId}}",
                columnPaths: [{ attributePath: "meterReading", aggregationType: COUNT }]) {
              items { rows { items { cells { items { attributePath value } } } } } } } } }
            """;

        var (result, loaded) = await ProfiledAsync(query);
        _output.WriteLine($"mode {mode}: loaded {loaded} metering point documents");

        if (mode == RuntimeQueryGuardMode.Enforce)
        {
            AssertAggregationLimitError(result, "Entities", 3, "RuntimeQueryGuard:MaxAggregationEntityCount");
            loaded.Should().BeInRange(1, 4,
                "the refused load reads metering points and stops after the limit + 1 documents");
        }
        else
        {
            result.Errors.Should().BeNullOrEmpty();
            _fixture.SerializeGraphQl(result).Should().Contain($"\"value\":{MeteringPointCount}");
            loaded.Should().Be(MeteringPointCount, $"mode {mode} aggregates over every entity");
        }

        var counted = Measurements("entities");
        if (mode == RuntimeQueryGuardMode.Off)
        {
            counted.Should().BeEmpty();
        }
        else
        {
            counted.Should().ContainSingle().Which.Should()
                .Contain(RuntimeQueryGuardMetrics.ModeLabel, mode == RuntimeQueryGuardMode.Enforce ? "enforce" : "warn");
        }
    }

    [Theory]
    [InlineData(EntryPoint.TransientGrouping)]
    [InlineData(EntryPoint.PersistedGrouping)]
    public async Task GroupRows_PageWithFirstAndAfter_UnderTheBound(EntryPoint entryPoint)
    {
        // 8 groups (one per metering point number), all within the bounds: rows(first: 3) and the next page with
        // 'after' return different groups, and totalCount is the number of groups on every page.
        _options.Mode = RuntimeQueryGuardMode.Enforce;
        _options.MaxGroups = MeteringPointCount;
        _options.MaxAggregationEntityCount = MeteringPointCount;
        var (query, cleanup) = await GroupingQueryAsync(entryPoint, "meteringPointNumber");
        try
        {
            string Page(string after) => query.Replace("rows { totalCount items",
                $"rows(first: 3{after}) {{ totalCount pageInfo {{ endCursor hasNextPage }} items");

            var first = JObject.Parse(_fixture.SerializeGraphQl(await _fixture.ExecuteGraphQlAsync(Page(""))));
            var rows = RowsToken(first, entryPoint);
            _output.WriteLine(rows.ToString());
            var cursor = rows.SelectToken("pageInfo.endCursor")!.Value<string>();
            var second = JObject.Parse(_fixture.SerializeGraphQl(
                await _fixture.ExecuteGraphQlAsync(Page($", after: \"{cursor}\""))));
            var nextRows = RowsToken(second, entryPoint);
            _output.WriteLine(nextRows.ToString());

            first.SelectToken("errors").Should().BeNull();
            second.SelectToken("errors").Should().BeNull();
            rows["totalCount"]!.Value<int>().Should().Be(MeteringPointCount);
            nextRows["totalCount"]!.Value<int>().Should().Be(MeteringPointCount);
            rows.SelectToken("pageInfo.hasNextPage")!.Value<bool>().Should().BeTrue();
            var firstKeys = GroupKeys(rows);
            var nextKeys = GroupKeys(nextRows);
            firstKeys.Should().HaveCount(3);
            nextKeys.Should().HaveCount(3);
            nextKeys.Should().NotIntersectWith(firstKeys, "the second page starts after the first one");
        }
        finally
        {
            await cleanup();
        }
    }

    private static JToken RowsToken(JObject root, EntryPoint entryPoint) => entryPoint == EntryPoint.TransientGrouping
        ? root.SelectToken("data.runtime.transientQuery.groupingAggregation.items[0].rows")!
        : root.SelectToken("data.runtime.runtimeQuery.items[0].rows")!;

    private static List<string> GroupKeys(JToken rows) => rows["items"]!
        .Select(item => item.SelectToken("cells.items")!
            .First(cell => string.Equals(cell["attributePath"]!.Value<string>(), "meteringPointNumber",
                StringComparison.OrdinalIgnoreCase))["value"]!.ToString())
        .ToList();

    [Fact]
    public async Task TopLevelEntityConnectionAggregationAboveMaxEntities_IsRefusedFromABoundedLoad()
    {
        // The aggregation of an entity connection is computed from the loaded page; the page is bounded by
        // 'first' and the aggregation by MaxAggregationEntityCount. 'first' (5) lies between the limit (3) and the
        // number of matches (8). The page load reads at most first + 1 documents (one more to tell whether a next
        // page exists): 6, while a load bounded by nothing reads all 8 (pair case below).
        const int pageSize = 5;
        const int limit = 3;
        _options.Mode = RuntimeQueryGuardMode.Enforce;
        _options.MaxAggregationEntityCount = limit;
        var query = PagedCountQuery(pageSize);

        var (result, loaded) = await ProfiledAsync(query);

        AssertAggregationLimitError(result, "Entities", limit, "RuntimeQueryGuard:MaxAggregationEntityCount");
        loaded.Should().BeInRange(1, pageSize + 1, "the page load is bounded by 'first' (+1 for the next-page check)");
        Measurements("entities").Should().ContainSingle();

        // The page itself is capped by the same guard: MaxPageSize. Pair case with the same query, 'first' (10) above
        // the 8 matches: Off with the default MaxPageSize loads all 8 (the profiler sees an unbounded set), Enforce
        // with MaxPageSize 5 refuses 'first' with ASSET1007 and loads at most MaxPageSize + 1 documents. So the
        // load of an entity-connection aggregation never exceeds what the guard allows, and Enforce refuses the
        // aggregation (ASSET1009) only after loading the page.
        const int maxPageSize = 5;
        var wideQuery = PagedCountQuery(MeteringPointCount + 2);
        _options.Mode = RuntimeQueryGuardMode.Off;
        var (unbounded, loadedUnbounded) = await ProfiledAsync(wideQuery);
        unbounded.Errors.Should().BeNullOrEmpty();
        loadedUnbounded.Should().Be(MeteringPointCount);

        _options.Mode = RuntimeQueryGuardMode.Enforce;
        _options.MaxPageSize = maxPageSize;
        var (refusedWide, loadedWide) = await ProfiledAsync(wideQuery);
        refusedWide.Errors.Should().ContainSingle().Which.Code.Should().Be("ASSET1007");
        loadedWide.Should().BeLessThanOrEqualTo(maxPageSize + 1, "MaxPageSize caps the page the aggregation reads");
        _options.MaxPageSize = _previousMaxPageSize;

        _options.Mode = RuntimeQueryGuardMode.Enforce;
        _options.MaxAggregationEntityCount = MeteringPointCount;
        var within = await _fixture.ExecuteGraphQlAsync(query);
        within.Errors.Should().BeNullOrEmpty();
        _fixture.SerializeGraphQl(within).Should().Contain($"\"count\":{pageSize}",
            "below the limit the aggregation covers the loaded page");
        return;

        static string PagedCountQuery(int first) =>
            "{ runtime { assetRepositoryIntegrationTestMeteringPoint(first: " + first +
            ", aggregations: { countAttributePaths: [\"meterReading\"] }) { aggregation { count } } } }";
    }

    [Theory]
    [InlineData(RuntimeQueryGuardMode.Off)]
    [InlineData(RuntimeQueryGuardMode.Warn)]
    [InlineData(RuntimeQueryGuardMode.Enforce)]
    public async Task NestedAssociationConnectionAggregation_IsBoundedButItsValueIsNotExposed(
        RuntimeQueryGuardMode mode)
    {
        // The nested association connection computes its aggregation inside the request's RuntimeAggregationBound
        // scope (Enforce refuses with ASSET1009, Warn counts), but does not pass the value on
        // (ConnectionUtils.ToNestedOctoConnection), so 'aggregation' is null where it runs: a known gap.
        // When that is fixed, the null assertion fails here and the test must assert the value instead - the bound
        // assertions stay. Car …0001 has two readings, above MaxAggregationEntityCount 1.
        _options.Mode = mode;
        _options.MaxAggregationEntityCount = 1;
        var query = $$"""
            { runtime { assetRepositoryIntegrationTestCar(first: 10) { items { rtId
                children(ckTypeIds: ["{{ReadingCkTypeId}}"], first: 10,
                  aggregations: { countAttributePaths: ["readingValue"] }) { aggregation { count } } } } } }
            """;

        var (result, loaded) = await ProfiledAsync(query, ReadingCollection);
        _output.WriteLine($"mode {mode}: loaded {loaded} reading documents");

        loaded.Should().BeLessThanOrEqualTo(ReadingCount,
            "the nested connection reads at most the readings of its pages, never an unbounded set");
        if (mode == RuntimeQueryGuardMode.Enforce)
        {
            result.Errors.Should().NotBeNullOrEmpty().And.OnlyContain(e => e.Code == "ASSET1009");
            var parameters = Parameters(result.Errors!.First());
            parameters["ckTypeId"].Should().Be(ReadingCkTypeId);
            parameters["limitKind"].Should().Be("Entities");
            parameters["limit"].Should().Be(1);
            Measurements("entities").Should().NotBeEmpty().And
                .OnlyContain(m => Equals(m[RuntimeQueryGuardMetrics.ModeLabel], "enforce"));
            return;
        }

        result.Errors.Should().BeNullOrEmpty();
        var cars = JObject.Parse(_fixture.SerializeGraphQl(result))
            .SelectToken("data.runtime.assetRepositoryIntegrationTestCar.items")!.ToList();
        cars.Should().NotBeEmpty();
        cars.Select(c => c.SelectToken("children.aggregation"))
            .Should().OnlyContain(a => a == null || a.Type == JTokenType.Null,
                "the nested aggregation value is not exposed yet");
        if (mode == RuntimeQueryGuardMode.Off)
        {
            Measurements("entities").Should().BeEmpty();
        }
        else
        {
            Measurements("entities").Should().NotBeEmpty().And
                .OnlyContain(m => Equals(m[RuntimeQueryGuardMetrics.CkTypeLabel], ReadingCkTypeId));
        }
    }

    [Fact]
    public async Task ParallelRequests_EachUseTheirOwnScope()
    {
        // One request above the bound (every metering point) and one below (the one in maintenance), many at once:
        // each is decided on its own entities, no scope is left on the caller afterwards.
        _options.Mode = RuntimeQueryGuardMode.Enforce;
        _options.MaxAggregationEntityCount = 3;
        var above = $$"""
            { runtime { transientQuery { aggregation(ckId: "{{MeteringPointCkTypeId}}",
                columnPaths: [{ attributePath: "meterReading", aggregationType: COUNT }]) {
              items { rows { items { cells { items { value } } } } } } } } }
            """;
        var below = $$"""
            { runtime { transientQuery { aggregation(ckId: "{{MeteringPointCkTypeId}}",
                columnPaths: [{ attributePath: "meterReading", aggregationType: COUNT }],
                fieldFilter: [{ attributePath: "operatingStatus", comparisonValue: 2, operator: EQUALS }]) {
              items { rows { items { cells { items { value } } } } } } } } }
            """;

        var tasks = Enumerable.Range(0, 8)
            .Select(i => Task.Run(() => _fixture.ExecuteGraphQlAsync(i % 2 == 0 ? above : below)))
            .ToArray();
        var results = await Task.WhenAll(tasks);

        for (var i = 0; i < results.Length; i++)
        {
            if (i % 2 == 0)
            {
                results[i].Errors.Should().ContainSingle().Which.Code.Should().Be("ASSET1009");
            }
            else
            {
                results[i].Errors.Should().BeNullOrEmpty($"request {i} aggregates one entity");
                _fixture.SerializeGraphQl(results[i]).Should().Contain("\"value\":1");
            }
        }

        Measurements("entities").Should().HaveCount(4);
    }

    [Theory]
    [InlineData(@"aggregations: { countAttributePaths: [""password""] }", "password")]
    [InlineData(@"aggregations: { groupBy: { groupByAttributePaths: [""apiKey""] } }", "apiKey")]
    public async Task SecretAttributes_AreStillNotAggregatableUnderTheBound(string arguments, string expectedPath)
    {
        // The Secret check of Query.AddFieldAggregation comes first, also with the bound in place.
        _options.Mode = RuntimeQueryGuardMode.Enforce;
        _options.MaxGroups = 1;
        _options.MaxAggregationEntityCount = 1;

        var result = await _fixture.ExecuteGraphQlAsync(
            $$"""{ runtime { assetRepositoryIntegrationTestServiceCredential({{arguments}}, first: 10) { items { rtId } } } }""");

        result.Errors.Should().NotBeNullOrEmpty();
        var error = result.Errors!.First();
        error.Code.Should().Be("SecretAttributeNotQueryable", error.Message);
        error.Extensions!["attributePath"]!.ToString().Should().Be(expectedPath);
    }

    private static void AssertAggregationLimitError(ExecutionResult result, string limitKind, int limit, string setting)
    {
        var error = result.Errors.Should().ContainSingle().Which;
        error.Code.Should().Be("ASSET1009");
        error.Message.Should().Contain(MeteringPointCkTypeId).And.Contain(limit.ToString());
        error.Extensions.Should().ContainKey("errorId");
        var parameters = Parameters(error);
        parameters["ckTypeId"].Should().Be(MeteringPointCkTypeId);
        parameters["limitKind"].Should().Be(limitKind);
        parameters["limit"].Should().Be(limit);
        parameters["setting"].Should().Be(setting);
    }

    private static IDictionary<string, object?> Parameters(ExecutionError error) =>
        (IDictionary<string, object?>)error.Extensions!["parameters"]!;

    private List<Dictionary<string, object?>> Measurements(string limitKind)
    {
        lock (_measurements)
        {
            return _measurements.Where(m => Equals(m[RuntimeQueryGuardMetrics.LimitKindLabel], limitKind)).ToList();
        }
    }

    private static int GroupCount(string json, EntryPoint entryPoint)
    {
        var root = JObject.Parse(json);
        return entryPoint switch
        {
            EntryPoint.EntityConnectionGrouping => root
                .SelectToken("data.runtime.assetRepositoryIntegrationTestMeteringPoint.fieldAggregations")!.Count(),
            EntryPoint.TransientGrouping => root
                .SelectToken("data.runtime.transientQuery.groupingAggregation.items[0].rows.totalCount")!.Value<int>(),
            _ => root.SelectToken("data.runtime.runtimeQuery.items[0].rows.totalCount")!.Value<int>()
        };
    }

    private async Task<(string Query, Func<Task> Cleanup)> GroupingQueryAsync(EntryPoint entryPoint, string groupBy)
    {
        switch (entryPoint)
        {
            case EntryPoint.TransientGrouping:
                return ($$"""
                    { runtime { transientQuery { groupingAggregation(ckId: "{{MeteringPointCkTypeId}}",
                        groupByColumnPaths: ["{{groupBy}}"], columnPaths: [{ attributePath: "meterReading", aggregationType: SUM }]) {
                      items { rows { totalCount items { cells { items { attributePath value } } } } } } } } }
                    """, NoCleanup);
            case EntryPoint.EntityConnectionGrouping:
                return ($$"""
                    { runtime { assetRepositoryIntegrationTestMeteringPoint(first: 10,
                        aggregations: { groupBy: { groupByAttributePaths: ["{{groupBy}}"] } }) {
                      fieldAggregations { keys count } } } }
                    """, NoCleanup);
            case EntryPoint.PersistedGrouping:
                var create = await _fixture.ExecuteGraphQlAsync($$"""
                    mutation { runtime { systemGroupingAggregationRtQuerys { create(entities: [{
                      name: "AggregationBoundGrouping-{{groupBy}}-{{Guid.NewGuid():N}}"
                      queryCkTypeId: "{{MeteringPointCkTypeId}}"
                      groupingColumns: ["{{groupBy}}"]
                      columns: [{ attributePath: "meterReading", aggregationType: SUM }]
                    }]) { rtId } } } }
                    """);
                create.Errors.Should().BeNullOrEmpty();
                var rtId = JObject.Parse(_fixture.SerializeGraphQl(create))
                    .SelectToken("data.runtime.systemGroupingAggregationRtQuerys.create[0].rtId")!.Value<string>()!;
                return ($$"""
                    { runtime { runtimeQuery(rtId: "{{rtId}}") {
                      items { rows { totalCount items { cells { items { attributePath value } } } } } } } }
                    """, () => DeleteAsync(rtId, "System/GroupingAggregationRtQuery"));
            default:
                throw new ArgumentOutOfRangeException(nameof(entryPoint), entryPoint, null);
        }
    }

    private static Task NoCleanup() => Task.CompletedTask;

    private async Task DeleteAsync(string rtId, string ckTypeId)
    {
        var result = await _fixture.ExecuteGraphQlAsync($$"""
            mutation { runtime { runtimeEntities {
              delete(entities: [{ rtId: "{{rtId}}", ckTypeId: "{{ckTypeId}}" }]) } } }
            """);
        result.Errors.Should().BeNullOrEmpty();
    }

    /// <summary>
    ///     Runs <paramref name="query" /> with the MongoDB profiler on and returns the documents read from
    ///     <paramref name="collection" /> (sum of <c>nreturned</c> of its profiled commands and getMores).
    /// </summary>
    private async Task<(ExecutionResult Result, long Loaded)> ProfiledAsync(string query,
        string collection = MeteringPointCollection)
    {
        var database = new MongoClient(_fixture.GetConnectionString()).GetDatabase(_fixture.SystemDatabaseName);
        await database.RunCommandAsync<BsonDocument>(new BsonDocument("profile", 0));
        await database.DropCollectionAsync("system.profile");
        await database.RunCommandAsync<BsonDocument>(new BsonDocument("profile", 2));
        ExecutionResult result;
        try
        {
            result = await _fixture.ExecuteGraphQlAsync(query);
        }
        finally
        {
            await database.RunCommandAsync<BsonDocument>(new BsonDocument("profile", 0));
        }

        var databasePrefix = database.DatabaseNamespace.DatabaseName + ".";
        var entries = await database.GetCollection<BsonDocument>("system.profile")
            .Find(Builders<BsonDocument>.Filter.Regex("ns",
                new BsonRegularExpression("^" + Regex.Escape(databasePrefix + "RtEntity_"))))
            .ToListAsync();
        foreach (var group in entries.GroupBy(e => e.GetValue("ns", "").AsString))
        {
            _output.WriteLine(
                $"profiled {group.Key}: {group.Count()} op(s), nreturned {group.Sum(e => e.GetValue("nreturned", 0).ToInt64())}");
        }

        var loaded = entries.Where(e => e.GetValue("ns", "").AsString == databasePrefix + collection)
            .Sum(e => e.GetValue("nreturned", 0).ToInt64());
        return (result, loaded);
    }
}
