using FluentAssertions;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.GraphQL.Queries;

/// <summary>
///     The fields of one query object (<c>rows</c>, <c>aggregations</c>, aliases of them) each read with
///     their own query options. Before the fix they shared one mutable options object, so whichever field resolved
///     first left its aggregation specs, attribute selection or field filters in the options of the next one.
/// </summary>
/// <remarks>
///     GraphQL.NET starts sibling field resolvers in selection order, and each resolver builds its options
///     synchronously before its first await - so the order of the fields in the request is the order in which the
///     fields used to write into the shared options. Every case runs in both orders and compares each field with a
///     request that asks for that field alone: the same answer, and per MongoDB read the same command and projection
///     (taken from the database profiler) - which also proves that the number of reads per request is unchanged.
/// </remarks>
public partial class AttributeSelectionGraphQlTests
{
    private const string TransientRows = """
        rows { totalCount items { ... on RtSimpleQueryRow { rtId cells { items { attributePath value } } } } }
        """;

    // The large description is aggregated: a rows read that inherits this aggregation keeps the description in its
    // projection (the engine keeps every aggregation root) and reads 300 KB per car.
    private const string DescriptionAggregations = """
        aggregations(aggregations: { countAttributePaths: ["description"], maxValueAttributePaths: ["year"] }) {
          items { count countStatistics { attributePath value } maxStatistics { attributePath value } } }
        """;

    public static TheoryData<string> FieldOrders() => new() { "rows first", "aggregations first" };

    [Theory]
    [MemberData(nameof(FieldOrders))]
    public async Task TransientQuery_RowsAndAggregations_InEitherOrder_ReadAsEachFieldAlone(string order)
    {
        static string Query(string fields) => $$"""
            { runtime { transientQuery { simple(ckId: "AssetRepositoryIntegrationTest/Car",
                columnPaths: ["name", "licensePlate"]) { items { {{fields}} } } } } }
            """;

        await AssertSiblingFieldsReadAsAloneAsync(order, Query, "data.runtime.transientQuery.simple.items[0]", null);
    }

    [Theory]
    [MemberData(nameof(FieldOrders))]
    public async Task PersistedQuery_RowsAndAggregations_InEitherOrder_ReadAsEachFieldAlone(string order)
    {
        var queryRtId = await CreatePersistedCarQueryAsync("sibling fields probe");

        string Query(string fields) => $$"""
            { runtime { runtimeQuery(rtId: "{{queryRtId}}") { items { {{fields}} } } } }
            """;

        // Each request also reads the query definition once; only the reads of the cars are compared.
        await AssertSiblingFieldsReadAsAloneAsync(order, Query, "data.runtime.runtimeQuery.items[0]", queryRtId);
    }

    [Fact]
    public async Task PersistedQuery_AliasedRows_DoNotShareTheirFieldFilters()
    {
        var queryRtId = await CreatePersistedCarQueryAsync("aliased rows probe");
        var query = $$"""
            { runtime { runtimeQuery(rtId: "{{queryRtId}}") { items {
                none: rows(fieldFilter: [{ attributePath: "year", operator: LESS_THAN, comparisonValue: 0 }]) { totalCount }
                all: rows { totalCount } } } } }
            """;

        var run = await RunAsync(query, projected: true);

        run.Json.Should().NotContain("\"errors\"");
        var items = JObject.Parse(run.Json).SelectToken("data.runtime.runtimeQuery.items[0]")!;
        items.SelectToken("none.totalCount")!.Value<int>().Should().Be(0);
        items.SelectToken("all.totalCount")!.Value<int>().Should().Be(2,
            "the filter of the aliased sibling must not reach these rows");
    }

    /// <summary>
    ///     All fixtures share one MongoDB server, and an OctoMesh instance that attaches or deletes a tenant reads the
    ///     tenant registry of every database on its server. Such a read of a fixture that runs in parallel is no read of
    ///     the query, whichever of the three recorded requests it falls into.
    /// </summary>
    [Theory]
    [InlineData("both")]
    [InlineData("rows alone")]
    [InlineData("aggregations alone")]
    public async Task AReadOfAnotherInstance_WhileRecording_IsNoReadOfTheQuery(string recordedRequest)
    {
        static string Query(string fields) => $$"""
            { runtime { transientQuery { simple(ckId: "AssetRepositoryIntegrationTest/Car",
                columnPaths: ["name", "licensePlate"]) { items { {{fields}} } } } } }
            """;

        await AssertSiblingFieldsReadAsAloneAsync("rows first", Query, "data.runtime.transientQuery.simple.items[0]",
            null, recordedRequest);
    }

    // The registry read of another instance: a find without filter and projection, over a client of its own.
    private async Task ReadTenantRegistryAsAnotherInstanceAsync()
    {
        var settings = MongoClientSettings.FromConnectionString(_fixture.GetConnectionString());
        settings.ApplicationName = $"OctoMesh-anotherinstance-{Guid.NewGuid()}";
        using var client = new MongoClient(settings);
        await client.GetDatabase(_fixture.SystemDatabaseName).GetCollection<BsonDocument>("RtEntity_SystemTenant")
            .Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
    }

    private async Task AssertSiblingFieldsReadAsAloneAsync(string order, Func<string, string> query, string itemPath,
        string? definitionRtId, string? foreignReadDuring = null)
    {
        Func<Task>? ForeignRead(string request) =>
            request == foreignReadDuring ? ReadTenantRegistryAsAnotherInstanceAsync : null;

        var fields = order == "rows first"
            ? TransientRows + "\n" + DescriptionAggregations
            : DescriptionAggregations + "\n" + TransientRows;

        var both = await RunAsync(query(fields), projected: true, ForeignRead("both"));
        var rowsAlone = await RunAsync(query(TransientRows), projected: true, ForeignRead("rows alone"));
        var aggregationsAlone = await RunAsync(query(DescriptionAggregations), projected: true,
            ForeignRead("aggregations alone"));

        both.Json.Should().NotContain("\"errors\"", order);
        rowsAlone.Json.Should().NotContain("\"errors\"", order);
        aggregationsAlone.Json.Should().NotContain("\"errors\"", order);

        var bothItem = JObject.Parse(both.Json).SelectToken(itemPath)!;
        var rowsItem = JObject.Parse(rowsAlone.Json).SelectToken(itemPath)!;
        var aggregationsItem = JObject.Parse(aggregationsAlone.Json).SelectToken(itemPath)!;
        bothItem["rows"]!.ToString().Should().Be(rowsItem["rows"]!.ToString(), order);
        bothItem["aggregations"]!.ToString().Should().Be(aggregationsItem["aggregations"]!.ToString(), order);
        rowsItem.SelectToken("rows.totalCount")!.Value<int>().Should().Be(2);

        // Per read the command and its projection: the reads of the combined request are exactly the reads of
        // the two fields alone - no attribute of the aggregation in the rows read, no extra or missing read.
        ReadShapes(both, definitionRtId).Should().BeEquivalentTo(
            ReadShapes(rowsAlone, definitionRtId).Concat(ReadShapes(aggregationsAlone, definitionRtId)), order);
        rowsAlone.ResponseBytes.Should().BeLessThan(LargeValueLength, "the rows alone leave out the large description");
    }

    private async Task<string> CreatePersistedCarQueryAsync(string name)
    {
        await EnsureSeededAsync();
        var create = await _fixture.ExecuteGraphQlAsync($$"""
            mutation { runtime { systemSimpleRtQuerys { create(entities: [{
                name: "{{name}}", queryCkTypeId: "AssetRepositoryIntegrationTest/Car",
                columns: ["name", "licensePlate"] }]) { rtId } } } }
            """);
        create.Errors.Should().BeNullOrEmpty();
        return JObject.Parse(_fixture.SerializeGraphQl(create))
            .SelectToken("data.runtime.systemSimpleRtQuerys.create[0].rtId")!.Value<string>()!;
    }

    /// <summary>
    ///     One line per profiled read of a runtime entity collection: the command name and the projected fields
    ///     (<c>find</c> projection, or the <c>$project</c> stages of an aggregation pipeline). The read of a
    ///     persisted query's definition (<paramref name="definitionRtId" />) is left out.
    /// </summary>
    private static IReadOnlyList<string> ReadShapes(Run run, string? definitionRtId) => run.EntityReads
        .Where(entry => definitionRtId == null ||
                        !entry["command"].ToString()!.Contains(definitionRtId, StringComparison.Ordinal))
        .Select(entry =>
    {
        var command = entry["command"].AsBsonDocument;
        var name = command.GetElement(0).Name;
        var projections = new List<string>();
        if (command.TryGetValue("projection", out var projection) && projection.IsBsonDocument)
        {
            projections.Add(Fields(projection.AsBsonDocument));
        }

        if (command.TryGetValue("pipeline", out var pipeline) && pipeline.IsBsonArray)
        {
            projections.AddRange(pipeline.AsBsonArray.OfType<BsonDocument>()
                .Where(stage => stage.Contains("$project"))
                .Select(stage => Fields(stage["$project"].AsBsonDocument)));
        }

        return $"{name}: {string.Join(" | ", projections)}";
    }).ToList();

    // Name and value of every projected field: the engine projects by exclusion (attribute: 0) as well as by inclusion.
    private static string Fields(BsonDocument projection) =>
        string.Join(",", projection.Elements.Select(e => $"{e.Name}={e.Value}").OrderBy(f => f, StringComparer.Ordinal));
}
