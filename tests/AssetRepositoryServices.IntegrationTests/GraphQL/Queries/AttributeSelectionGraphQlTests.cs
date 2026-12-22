using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.GraphQL.Queries;

/// <summary>
///     A GraphQL query of runtime entities reads only the attributes its selection set asks for. Every case
///     runs twice - with the attribute selection and with the mapper switched off
///     (<see cref="AttributeSelectionMapper.DisabledForTest" />, the read without a selection) - and the two answers must be
///     identical. The selection the mapper derived is recorded per connection
///     (<see cref="AttributeSelectionMapper.ObserverForTest" />), and the bytes MongoDB returned for the runtime entity
///     collections are taken from the database profiler.
/// </summary>
/// <remarks>
///     The four vehicles of the sample data (two cars, two trucks) get a <c>description</c> of
///     <see cref="LargeValueLength" /> characters, so a read that does not leave it out is easy to see.
/// </remarks>
[Collection(AttributeSelectionCollection.Name)]
public partial class AttributeSelectionGraphQlTests
{
    private const int LargeValueLength = 300_000;
    private const string CarCkTypeId = "AssetRepositoryIntegrationTest/Car";

    private static readonly string[] VehicleRtIds =
    [
        "67000004dddd4444eeee0001", "67000004dddd4444eeee0002", "67000004dddd4444eeee0003",
        "67000004dddd4444eeee0004"
    ];

    private static readonly SemaphoreSlim SeedLock = new(1, 1);
    private static string? _seededDatabase;

    private readonly GraphQlTestFixture _fixture;

    public AttributeSelectionGraphQlTests(GraphQlTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
    }

    [Fact]
    public async Task TypedQuery_WithRtIdAndOneAttribute_ReadsLessThanOneKilobytePerEntity()
    {
        const string query = """
            { runtime { assetRepositoryIntegrationTestCar { items { rtId name } } } }
            """;

        var projected = await RunAsync(query, projected: true);
        var unprojected = await RunAsync(query, projected: false);

        projected.Selections.Should().ContainSingle()
            .Which.Should().Be(("assetRepositoryIntegrationTestCar", "Name"));
        projected.Json.Should().Be(unprojected.Json);
        var cars = JObject.Parse(projected.Json).SelectToken("data.runtime.assetRepositoryIntegrationTestCar.items")!;
        cars.Should().HaveCount(2);

        projected.EntityReads.Should().NotBeEmpty("the profiler records the read of the cars");
        projected.Returned.Should().Be(2);
        (projected.ResponseBytes / projected.Returned).Should().BeLessThan(1024,
            "each car is read without its large description");
        unprojected.ResponseBytes.Should().BeGreaterThan(2 * LargeValueLength,
            "without the selection both large descriptions are read");
    }

    [Fact]
    public async Task ASelectedLargeAttribute_IsStillRead()
    {
        const string query = """
            { runtime { assetRepositoryIntegrationTestCar { items { rtId description } } } }
            """;

        var projected = await RunAsync(query, projected: true);
        var unprojected = await RunAsync(query, projected: false);

        projected.Selections.Should().Equal(("assetRepositoryIntegrationTestCar", "Description"));
        projected.Json.Should().Be(unprojected.Json);
        projected.ResponseBytes.Should().BeGreaterThan(2 * LargeValueLength);
    }

    public static TheoryData<string, string, string[]> SelectionShapes() => new()
    {
        {
            "aliases",
            """{ runtime { assetRepositoryIntegrationTestCar { items { rtId a: name b: licensePlate c: name } } } }""",
            ["assetRepositoryIntegrationTestCar=LicensePlate,Name"]
        },
        {
            "named fragments",
            """
            query { runtime { assetRepositoryIntegrationTestCar { edges { node { ...CarName } } } } }
            fragment CarName on AssetRepositoryIntegrationTestCar { name ...CarYear }
            fragment CarYear on AssetRepositoryIntegrationTestCar { year }
            """,
            ["assetRepositoryIntegrationTestCar=Name,Year"]
        },
        {
            "inline fragments on derived types",
            """
            { runtime { assetRepositoryIntegrationTestCustomer { items { rtId
                ownsVehicles(first: 10, ckTypeIds: ["AssetRepositoryIntegrationTest/Vehicle"]) { items {
                  ... on AssetRepositoryIntegrationTestCar { rtId numberOfDoors }
                  ... on AssetRepositoryIntegrationTestTruck { rtId loadCapacity } } } } } } }
            """,
            ["assetRepositoryIntegrationTestCustomer=", "ownsVehicles=LoadCapacity,NumberOfDoors"]
        },
        {
            "fragment on the interface of the base type",
            """
            { runtime { assetRepositoryIntegrationTestCustomer { items { rtId firstName
                ownsVehicles(first: 10, ckTypeIds: ["AssetRepositoryIntegrationTest/Vehicle"]) { items {
                  ... on AssetRepositoryIntegrationTestVehicleInterface { name licensePlate } } } } } } }
            """,
            ["assetRepositoryIntegrationTestCustomer=FirstName", "ownsVehicles=LicensePlate,Name"]
        },
        {
            "typed navigation",
            """
            { runtime { assetRepositoryIntegrationTestCar { items { name
                vehicleOwnedBy(ckTypeIds: ["AssetRepositoryIntegrationTest/Customer"]) { totalCount items {
                  ... on AssetRepositoryIntegrationTestCustomer { rtId lastName } } } } } } }
            """,
            ["assetRepositoryIntegrationTestCar=Name", "vehicleOwnedBy=LastName"]
        },
        {
            "generic attributes with names",
            """
            { runtime { runtimeEntities(ckId: "AssetRepositoryIntegrationTest/Car") { items { rtId
                attributes(attributeNames: ["name", "year"]) { items { attributeName value } } } } } }
            """,
            ["runtimeEntities=name,year"]
        },
        {
            "generic navigation targets",
            """
            { runtime { runtimeEntities(ckId: "AssetRepositoryIntegrationTest/Customer") { items { rtId
                associations { targets(roleId: "AssetRepositoryIntegrationTest/VehicleOwnership", direction: INBOUND,
                    ckId: "AssetRepositoryIntegrationTest/Vehicle") { items { rtId
                      attributes(attributeNames: ["licensePlate"]) { items { attributeName value } } } } } } } } }
            """,
            ["runtimeEntities=", "targets=licensePlate"]
        },
        {
            "generic navigation of a typed entity, direct and indirect",
            """
            { runtime { assetRepositoryIntegrationTestCar { items { rtId
                direct: associations(roleId: "System/ParentChild", direction: OUTBOUND,
                    ckId: "AssetRepositoryIntegrationTest/OperatingFacility") { items { rtId
                      attributes(attributeNames: ["name"]) { items { attributeName value } } } }
                indirect: associations(roleId: "System/ParentChild", direction: OUTBOUND, includeIndirect: true,
                    ckId: "AssetRepositoryIntegrationTest/OperatingFacility") { totalCount items { rtId
                      attributes(attributeNames: ["name"]) { items { attributeName value } } } } } } } }
            """,
            ["assetRepositoryIntegrationTestCar=", "direct=name", "indirect=name"]
        },
        {
            "generic attributes without names (fail open)",
            """
            { runtime { runtimeEntities(ckId: "AssetRepositoryIntegrationTest/Car") { items { rtId
                attributes { items { attributeName value } } } } } }
            """,
            ["runtimeEntities=<all>"]
        }
    };

    [Theory]
    [MemberData(nameof(SelectionShapes))]
    public async Task ASelectionShape_SelectsTheUnionOfItsAttributes_WithTheSameResult(string shape, string query,
        string[] expectedSelections)
    {
        var projected = await RunAsync(query, projected: true);
        var unprojected = await RunAsync(query, projected: false);

        projected.Json.Should().Be(unprojected.Json, shape);
        projected.Json.Should().NotContain("\"errors\"", shape);
        projected.Selections.Select(s => $"{s.Connection}={s.Attributes}").Distinct()
            .Should().BeEquivalentTo(expectedSelections, shape);
        if (!expectedSelections.Any(e => e.Contains("<all>", StringComparison.Ordinal)) &&
            unprojected.ResponseBytes > LargeValueLength)
        {
            projected.ResponseBytes.Should().BeLessThan(LargeValueLength,
                $"{shape}: no selection names the large description");
        }
    }

    [Fact]
    public async Task TransientQueryRows_ReadOnlyTheirColumns_WithTheSameRowsCellsAndTotal()
    {
        const string query = """
            { runtime { transientQuery { simple(ckId: "AssetRepositoryIntegrationTest/Car",
                columnPaths: ["rtWellKnownName", "name", "licensePlate"],
                fieldFilter: [{ attributePath: "year", operator: GREATER_THAN, comparisonValue: 2000 }],
                sortOrder: [{ attributePath: "year", sortOrder: DESCENDING }]) {
              items { rows { totalCount items { ... on RtSimpleQueryRow { rtId cells { items { attributePath value } } } } } } } } } }
            """;

        var projected = await RunAsync(query, projected: true);
        var unprojected = await RunAsync(query, projected: false);

        projected.Json.Should().Be(unprojected.Json);
        projected.Json.Should().NotContain("\"errors\"");
        var rows = JObject.Parse(projected.Json).SelectToken("data.runtime.transientQuery.simple.items[0].rows")!;
        rows["totalCount"]!.Value<int>().Should().Be(2);
        projected.Selections.Should().Equal(("rows", "licensePlate,name,rtWellKnownName"));
        projected.ResponseBytes.Should().BeLessThan(LargeValueLength);
        unprojected.ResponseBytes.Should().BeGreaterThan(2 * LargeValueLength);
    }

    [Fact]
    public async Task GroupingAggregationRows_ReadTheirColumnsAndGroupBy_WithTheSameGroups()
    {
        const string query = """
            { runtime { transientQuery { groupingAggregation(ckId: "AssetRepositoryIntegrationTest/Car",
                groupByColumnPaths: ["year"], columnPaths: [{ attributePath: "numberOfDoors", aggregationType: SUM }]) {
              items { rows { totalCount items { cells { items { attributePath value } } } } } } } } }
            """;

        var projected = await RunAsync(query, projected: true);
        var unprojected = await RunAsync(query, projected: false);

        projected.Json.Should().Be(unprojected.Json);
        projected.Json.Should().NotContain("\"errors\"");
        projected.Selections.Should().Equal(("rows", "numberOfDoors,year"));
        projected.ResponseBytes.Should().BeLessThan(LargeValueLength);
        unprojected.ResponseBytes.Should().BeGreaterThan(2 * LargeValueLength);
    }

    [Fact]
    public async Task PersistedQueryRows_ReadOnlyTheirColumns_WithTheSameRowsCellsAndTotal()
    {
        await EnsureSeededAsync();
        var create = await _fixture.ExecuteGraphQlAsync("""
            mutation { runtime { systemSimpleRtQuerys { create(entities: [{
                name: "projection columns probe", queryCkTypeId: "AssetRepositoryIntegrationTest/Car",
                columns: ["name", "year"] }]) { rtId } } } }
            """);
        create.Errors.Should().BeNullOrEmpty();
        var queryRtId = JObject.Parse(_fixture.SerializeGraphQl(create))
            .SelectToken("data.runtime.systemSimpleRtQuerys.create[0].rtId")!.Value<string>();

        var query = $$"""
            { runtime { runtimeQuery(rtId: "{{queryRtId}}") { items { rows { totalCount items {
                ... on RtSimpleQueryRow { rtId cells { items { attributePath value } } } } } } } } }
            """;
        var countOnly = $$"""
            { runtime { runtimeQuery(rtId: "{{queryRtId}}") { items { rows { totalCount } } } } }
            """;

        var projected = await RunAsync(query, projected: true);
        var unprojected = await RunAsync(query, projected: false);
        var projectedCount = await RunAsync(countOnly, projected: true);
        var unprojectedCount = await RunAsync(countOnly, projected: false);

        projected.Json.Should().Be(unprojected.Json);
        projected.Json.Should().NotContain("\"errors\"");
        projected.Selections.Should().Equal(("rows", "name,year"));
        projected.ResponseBytes.Should().BeLessThan(LargeValueLength);
        unprojected.ResponseBytes.Should().BeGreaterThan(2 * LargeValueLength);
        projectedCount.Json.Should().Be(unprojectedCount.Json);
        JObject.Parse(projectedCount.Json).SelectToken("data.runtime.runtimeQuery.items[0].rows.totalCount")!
            .Value<int>().Should().Be(2);
    }

    private const string OwnerLastNamePath = "vehicleOwnedBy.assetRepositoryIntegrationTestCustomer->lastName";
    private const string OwnerCountPath = "vehicleOwnedBy.assetRepositoryIntegrationTestCustomer::totalCount";
    private const string ProductCode = "projection-record-probe";

    /// <summary>
    ///     Query rows whose column, filter or sort paths are not plain root attributes of the queried type: a value
    ///     navigation, an association meta path (<c>::</c>), a nested record path. The rows must equal the unprojected
    ///     ones, and the mapper must not select (fail open).
    /// </summary>
    public static TheoryData<string, string, string[]> NonPlainTransientRows() => new()
    {
        {
            "navigation column",
            $$"""
            { runtime { transientQuery { simple(ckId: "AssetRepositoryIntegrationTest/Car",
                columnPaths: ["name", "{{OwnerLastNamePath}}"],
                sortOrder: [{ attributePath: "year", sortOrder: ASCENDING }]) {
              items { rows { totalCount items { ... on RtSimpleQueryRow { rtId cells { items { attributePath value } } } } } } } } } }
            """,
            ["Mustermann"]
        },
        {
            "association meta column",
            $$"""
            { runtime { transientQuery { simple(ckId: "AssetRepositoryIntegrationTest/Car",
                columnPaths: ["name", "{{OwnerCountPath}}"],
                sortOrder: [{ attributePath: "year", sortOrder: ASCENDING }]) {
              items { rows { totalCount items { ... on RtSimpleQueryRow { rtId cells { items { attributePath value } } } } } } } } } }
            """,
            ["::totalCount\",\"value\":1"]
        },
        {
            "navigation filter",
            $$"""
            { runtime { transientQuery { simple(ckId: "AssetRepositoryIntegrationTest/Car",
                columnPaths: ["name"],
                fieldFilter: [{ attributePath: "{{OwnerLastNamePath}}", operator: NOT_EQUALS, comparisonValue: "none" }],
                sortOrder: [{ attributePath: "year", sortOrder: ASCENDING }]) {
              items { rows { totalCount items { ... on RtSimpleQueryRow { rtId cells { items { attributePath value } } } } } } } } } }
            """,
            []
        },
        {
            "nested record column",
            $$"""
            { runtime { transientQuery { simple(ckId: "AssetRepositoryIntegrationTest/Product",
                columnPaths: ["productName", "manufacturerContact.name", "manufacturerContact.address.street"],
                fieldFilter: [{ attributePath: "productCode", operator: EQUALS, comparisonValue: "{{ProductCode}}" }]) {
              items { rows { totalCount items { ... on RtSimpleQueryRow { rtId cells { items { attributePath value } } } } } } } } } }
            """,
            ["Probe Contact", "Probe Street 1"]
        }
    };

    [Theory]
    [MemberData(nameof(NonPlainTransientRows))]
    public async Task TransientQueryRows_WithANonPlainPath_FailOpen_WithTheSameRowsCellsAndTotal(string shape,
        string query, string[] expectedValues)
    {
        await EnsureRecordProductAsync();

        var projected = await RunAsync(query, projected: true);
        var unprojected = await RunAsync(query, projected: false);

        projected.Json.Should().Be(unprojected.Json, shape);
        projected.Json.Should().NotContain("\"errors\"", shape);
        JObject.Parse(projected.Json).SelectToken("data.runtime.transientQuery.simple.items[0].rows.totalCount")!
            .Value<int>().Should().BeGreaterThan(0, shape);
        foreach (var value in expectedValues)
        {
            projected.Json.Should().Contain(value, shape);
        }

        projected.Selections.Should().Equal([("rows", "<all>")], shape);
    }

    [Fact]
    public async Task PersistedQueryRows_WithNavigationAndMetaColumns_FailOpen_WithTheSameRowsCellsAndTotal()
    {
        await EnsureSeededAsync();
        var create = await _fixture.ExecuteGraphQlAsync($$"""
            mutation { runtime { systemSimpleRtQuerys { create(entities: [{
                name: "projection navigation probe", queryCkTypeId: "AssetRepositoryIntegrationTest/Car",
                columns: ["name", "{{OwnerLastNamePath}}", "{{OwnerCountPath}}"] }]) { rtId } } } }
            """);
        create.Errors.Should().BeNullOrEmpty();
        var queryRtId = JObject.Parse(_fixture.SerializeGraphQl(create))
            .SelectToken("data.runtime.systemSimpleRtQuerys.create[0].rtId")!.Value<string>();

        var query = $$"""
            { runtime { runtimeQuery(rtId: "{{queryRtId}}") { items { rows { totalCount items {
                ... on RtSimpleQueryRow { rtId cells { items { attributePath value } } } } } } } } }
            """;

        var projected = await RunAsync(query, projected: true);
        var unprojected = await RunAsync(query, projected: false);

        projected.Json.Should().Be(unprojected.Json);
        projected.Json.Should().NotContain("\"errors\"");
        projected.Json.Should().Contain("Mustermann");
        JObject.Parse(projected.Json).SelectToken("data.runtime.runtimeQuery.items[0].rows.totalCount")!
            .Value<int>().Should().Be(2);
        projected.Selections.Should().Equal(("rows", "<all>"));
    }

    [Fact]
    public async Task PersistedQueryRows_WithANestedRecordColumn_FailOpen_WithTheSameRowsCellsAndTotal()
    {
        await EnsureRecordProductAsync();
        var create = await _fixture.ExecuteGraphQlAsync("""
            mutation { runtime { systemSimpleRtQuerys { create(entities: [{
                name: "projection record probe", queryCkTypeId: "AssetRepositoryIntegrationTest/Product",
                columns: ["productName", "manufacturerContact.name", "manufacturerContact.address.street"] }]) { rtId } } } }
            """);
        create.Errors.Should().BeNullOrEmpty();
        var queryRtId = JObject.Parse(_fixture.SerializeGraphQl(create))
            .SelectToken("data.runtime.systemSimpleRtQuerys.create[0].rtId")!.Value<string>();

        var query = $$"""
            { runtime { runtimeQuery(rtId: "{{queryRtId}}") { items { rows { totalCount items {
                ... on RtSimpleQueryRow { rtId cells { items { attributePath value } } } } } } } } }
            """;

        var projected = await RunAsync(query, projected: true);
        var unprojected = await RunAsync(query, projected: false);

        projected.Json.Should().Be(unprojected.Json);
        projected.Json.Should().NotContain("\"errors\"");
        projected.Json.Should().Contain("Probe Street 1");
        projected.Selections.Should().Equal(("rows", "<all>"));
    }

    private static readonly SemaphoreSlim ProductLock = new(1, 1);
    private static string? _productDatabase;

    /// <summary>One product with a nested record (contact with address) for the record path cases.</summary>
    private async Task EnsureRecordProductAsync()
    {
        await EnsureSeededAsync();
        await ProductLock.WaitAsync();
        try
        {
            if (_productDatabase == _fixture.SystemDatabaseName)
            {
                return;
            }

            var variables = JsonSerializer.Serialize(new
            {
                entities = new[]
                {
                    new
                    {
                        ckTypeId = "AssetRepositoryIntegrationTest/Product",
                        attributes = new object[]
                        {
                            new { attributeName = "productName", value = "Record probe" },
                            new { attributeName = "productCode", value = ProductCode },
                            new
                            {
                                attributeName = "manufacturerContact",
                                value = new
                                {
                                    name = "Probe Contact",
                                    address = new
                                    {
                                        street = "Probe Street 1", zipcode = "4020", cityTown = "Linz"
                                    }
                                }
                            }
                        }
                    }
                }
            });
            var create = await _fixture.ExecuteGraphQlAsync("""
                mutation ($entities: [RtEntityInput!]!) {
                  runtime { runtimeEntities { create(entities: $entities) { rtId } } } }
                """, variables);
            create.Errors.Should().BeNullOrEmpty();
            _productDatabase = _fixture.SystemDatabaseName;
        }
        finally
        {
            ProductLock.Release();
        }
    }

    [Fact]
    public async Task ASelectedSecret_ReturnsTheSameSecretState()
    {
        await EnsureSeededAsync();
        var variables = JsonSerializer.Serialize(new
        {
            entities = new[] { new { name = "projection-secret-probe", password = "pw-" + Guid.NewGuid().ToString("N") } }
        });
        var create = await _fixture.ExecuteGraphQlAsync("""
            mutation ($entities: [AssetRepositoryIntegrationTestServiceCredentialInput!]!) {
              runtime { assetRepositoryIntegrationTestServiceCredentials { create(entities: $entities) { rtId } } } }
            """, variables);
        create.Errors.Should().BeNullOrEmpty();
        var rtId = JObject.Parse(_fixture.SerializeGraphQl(create))
            .SelectToken("data.runtime.assetRepositoryIntegrationTestServiceCredentials.create[0].rtId")!
            .Value<string>();

        var query = $$"""
            { runtime { assetRepositoryIntegrationTestServiceCredential(rtId: "{{rtId}}") { items {
                rtId name password { isSet keyMissing setAt } apiKey { isSet } } } } }
            """;

        var projected = await RunAsync(query, projected: true);
        var unprojected = await RunAsync(query, projected: false);

        projected.Json.Should().Be(unprojected.Json);
        projected.Selections.Should().Equal(("assetRepositoryIntegrationTestServiceCredential", "ApiKey,Name,Password"));
        var item = JObject.Parse(projected.Json)
            .SelectToken("data.runtime.assetRepositoryIntegrationTestServiceCredential.items[0]")!;
        item.SelectToken("password.isSet")!.Value<bool>().Should().BeTrue();
        item.SelectToken("apiKey.isSet")!.Value<bool>().Should().BeFalse();
    }

    /// <summary>
    ///     Executes <paramref name="query" /> with the profiler on. <paramref name="whileRecording" /> runs inside the
    ///     recording, before the query.
    /// </summary>
    private async Task<Run> RunAsync(string query, bool projected, Func<Task>? whileRecording = null)
    {
        await EnsureSeededAsync();

        var selections = new List<(string Connection, string Attributes)>();
        AttributeSelectionMapper.DisabledForTest.Value = !projected;
        AttributeSelectionMapper.ObserverForTest.Value = (path, attributes) =>
        {
            lock (selections)
            {
                selections.Add((ConnectionName(path),
                    attributes == null ? "<all>" : string.Join(",", attributes)));
            }
        };

        var database = Database();
        await database.RunCommandAsync<BsonDocument>(new BsonDocument("profile", 0));
        await database.DropCollectionAsync("system.profile");
        await database.RunCommandAsync<BsonDocument>(new BsonDocument("profile", 2));
        string json;
        try
        {
            if (whileRecording != null)
            {
                await whileRecording();
            }

            var result = await _fixture.ExecuteGraphQlAsync(query);
            json = _fixture.SerializeGraphQl(result);
        }
        finally
        {
            await database.RunCommandAsync<BsonDocument>(new BsonDocument("profile", 0));
            AttributeSelectionMapper.DisabledForTest.Value = false;
            AttributeSelectionMapper.ObserverForTest.Value = null;
        }

        var entityPrefix = database.DatabaseNamespace.DatabaseName + ".RtEntity_";
        var entries = await database.GetCollection<BsonDocument>("system.profile")
            .Find(Builders<BsonDocument>.Filter.Regex("ns", new BsonRegularExpression("^" +
                Regex.Escape(entityPrefix))))
            .ToListAsync();
        // The profiler records the whole database, and the fixtures that run in parallel on the same MongoDB server read
        // it too. The engine names its clients "OctoMesh-<database>-...", and the database name is unique per fixture.
        var ownClients = $"OctoMesh-{_fixture.SystemDatabaseName}-";
        var recorded = entries.Where(e => e.Contains("responseLength"))
            .ToLookup(e => e.GetValue("appName", "").AsString.StartsWith(ownClients, StringComparison.Ordinal));
        var reads = recorded[true].ToList();
        reads.Should().NotBeEmpty($"every query of these tests reads entities through a client named {ownClients}*");
        if (whileRecording != null)
        {
            recorded[false].Should().NotBeEmpty("the read of the other instance falls into the recording");
        }

        _fixture.OutputHelper?.WriteLine(
            $"projected={projected}: {reads.Count} reads, {reads.Sum(r => r["responseLength"].ToInt64())} bytes");

        return new Run(json, selections, reads,
            reads.Sum(r => r["responseLength"].ToInt64()),
            reads.Sum(r => r.GetValue("nreturned", 0).ToInt64()));
    }

    // "runtime.assetRepositoryIntegrationTestCustomer.items.0.ownsVehicles" -> "ownsVehicles"; the root connection
    // keeps its field name below "runtime".
    private static string ConnectionName(string path) =>
        path.Split('.').Last(segment => !int.TryParse(segment, out _));

    private IMongoDatabase Database() =>
        new MongoClient(_fixture.GetConnectionString()).GetDatabase(_fixture.SystemDatabaseName);

    private async Task EnsureSeededAsync()
    {
        await SeedLock.WaitAsync();
        try
        {
            if (_seededDatabase == _fixture.SystemDatabaseName)
            {
                return;
            }

            var database = Database();
            var large = new BsonString(new string('x', LargeValueLength));
            var collections = await (await database.ListCollectionNamesAsync()).ToListAsync();
            var updated = 0;
            foreach (var collectionName in collections.Where(c => c.StartsWith("RtEntity_", StringComparison.Ordinal)))
            {
                var collection = database.GetCollection<BsonDocument>(collectionName);
                var result = await collection.UpdateManyAsync(
                    Builders<BsonDocument>.Filter.In("_id", VehicleRtIds.Select(ObjectId.Parse)),
                    Builders<BsonDocument>.Update.Set("attributes.description", large));
                updated += (int)result.ModifiedCount;
            }

            updated.Should().Be(VehicleRtIds.Length, "every vehicle of the sample data gets the large description");
            _seededDatabase = _fixture.SystemDatabaseName;
        }
        finally
        {
            SeedLock.Release();
        }
    }

    private sealed record Run(
        string Json,
        IReadOnlyList<(string Connection, string Attributes)> Selections,
        IReadOnlyList<BsonDocument> EntityReads,
        long ResponseBytes,
        long Returned);
}
