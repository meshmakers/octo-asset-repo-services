using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using GraphQL;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.Files;
using Meshmakers.Octo.Backend.AssetRepositoryServices.TenantApi.v1.Controllers;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Security;

/// <summary>Own fixture instance: the default reader rule in Enforce must not reach the other GraphQL classes.</summary>
[CollectionDefinition(Name)]
public class DefaultReadEnforceCollection : ICollectionFixture<DefaultReadEnforceGraphQlTestFixture>
{
    public const string Name = "DefaultReadEnforce";
}

/// <summary>
///     AB#10501 / AB#11227: the default reader rule end to end in the asset repository (Enforce, no data policy). On every
///     GraphQL read path - the typed query, the generic query and the entity subscription - a role-less client and a client
///     with only unrelated roles read nothing (0 rows; the subscription is refused with FORBIDDEN), a client with a role of
///     the reader set (<c>TenantReader</c>) reads every row. The caller's own security context reaches the engine filter,
///     and the file system baseline resolver passes the rule through.
/// </summary>
[Collection(DefaultReadEnforceCollection.Name)]
public class DefaultReadRuleGraphQlTests
{
    private const string CustomerCkTypeId = "AssetRepositoryIntegrationTest/Customer";

    private const string CreateMutation = """
        mutation ($entities: [RtEntityInput!]!) {
          runtime { runtimeEntities { create(entities: $entities) { rtId } } }
        }
        """;

    private static readonly ClaimsPrincipal RoleLess = DefaultWriteEnforceGraphQlTestFixture.Client("roleless-reader");

    private static readonly ClaimsPrincipal UnrelatedRoles =
        DefaultWriteEnforceGraphQlTestFixture.Client("unrelated-reader", "FilesRead", "AgentSessionReporter");

    private static readonly ClaimsPrincipal Reader = DefaultWriteEnforceGraphQlTestFixture.Client("reader-client",
        "TenantReader", DefaultReadEnforceGraphQlTestFixture.TestModelReaderRole);

    /// <summary>Reads the System types (stored queries) but not the test model's entities.</summary>
    private static readonly ClaimsPrincipal SystemOnlyReader =
        DefaultWriteEnforceGraphQlTestFixture.Client("system-only-reader", "TenantReader");

    private readonly DefaultReadEnforceGraphQlTestFixture _fixture;

    public DefaultReadRuleGraphQlTests(DefaultReadEnforceGraphQlTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
    }

    public static TheoryData<string> RefusedCallers => ["role-less", "unrelated-roles"];

    private static ClaimsPrincipal CallerOf(string caller) => caller == "role-less" ? RoleLess : UnrelatedRoles;

    [Theory]
    [MemberData(nameof(RefusedCallers))]
    public async Task GenericQuery_WithoutReaderRole_ReadsNoRow(string caller)
    {
        var rtId = await CreateCustomerAsync($"DefaultRead_generic_{caller}");

        (await GenericRowsAsync(rtId, Reader)).Should().Be(1, "the reader sees the row (test is not vacuous)");
        (await GenericRowsAsync(rtId, CallerOf(caller))).Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(RefusedCallers))]
    public async Task TypedQuery_WithoutReaderRole_ReadsNoRow(string caller)
    {
        var rtId = await CreateCustomerAsync($"DefaultRead_typed_{caller}");

        (await TypedRowsAsync(rtId, Reader)).Should().Be(1, "the reader sees the row (test is not vacuous)");
        (await TypedRowsAsync(rtId, CallerOf(caller))).Should().Be(0);
    }

    [Fact]
    public async Task ReaderRole_ReadsEveryRow_OnBothQueryPaths()
    {
        var first = await CreateCustomerAsync("DefaultRead_reader_a");
        var second = await CreateCustomerAsync("DefaultRead_reader_b");

        (await GenericRowsAsync(first, Reader, second)).Should().Be(2);
        (await TypedRowsAsync(first, Reader, second)).Should().Be(2);
    }

    [Theory]
    [MemberData(nameof(RefusedCallers))]
    public async Task Subscription_WithoutReaderRole_IsRefused(string caller)
    {
        var result = await _fixture.ExecuteGraphQlAsync(Subscription, user: CallerOf(caller));

        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().NotBeNullOrEmpty(json);
        json.Should().Contain("Access denied").And.Contain("FORBIDDEN");
    }

    [Fact]
    public async Task Subscription_WithReaderRole_IsAccepted()
    {
        var result = await _fixture.ExecuteGraphQlAsync(Subscription, user: Reader);

        result.Errors.Should().BeNullOrEmpty(_fixture.SerializeGraphQl(result));
    }

    /// <summary>
    ///     AB#11227: the default writer rule (AuditOnly here) lets a role-less client write what the default reader rule hides
    ///     from it. The record-member preservation of an update reads the stored entity raw: the point read by id applies the
    ///     caller's read filter and would return nothing, and the stored Hidden and ReadOnly members would be lost.
    /// </summary>
    [Fact]
    public async Task UpdateWithoutReaderRole_KeepsTheStoredProtectedRecordMembers()
    {
        const string recordThing = "AssetRepositoryIntegrationTest/RecordAccessThing";
        const string collectionSuffix = "AssetRepositoryIntegrationTestRecordAccessThing";
        var create = await _fixture.ExecuteGraphQlAsync("""
            mutation { runtime { assetRepositoryIntegrationTestRecordAccessThings {
              create(entities: [{ name: "ab11227-preserve", detail: { label: "label-1", ref: "dummy-ref-11227" } }]) { rtId } } } }
            """, user: Reader);
        var createJson = _fixture.SerializeGraphQl(create);
        create.Errors.Should().BeNullOrEmpty(createJson);
        var rtId = JObject.Parse(createJson)
            .SelectToken("data.runtime.assetRepositoryIntegrationTestRecordAccessThings.create[0].rtId")!
            .Value<string>()!;
        await _fixture.SetRawAttributeValueInMongoDb(rtId, "detail.attributes.note",
            new MongoDB.Bson.BsonString("dummy-hidden-note-11227"), collectionSuffix);

        (await GenericRowsOfAsync(recordThing, rtId, RoleLess)).Should()
            .Be(0, "the role-less client cannot read the entity (test is not vacuous)");

        var variables = JsonSerializer.Serialize(new
        {
            entities = new[]
            {
                new
                {
                    rtId,
                    item = new
                    {
                        ckTypeId = recordThing,
                        attributes = new[] { new { attributeName = "detail", value = (object)new { label = "label-2" } } }
                    }
                }
            }
        });
        var update = await _fixture.ExecuteGraphQlAsync("""
            mutation ($entities: [RtEntityUpdate!]!) {
              runtime { runtimeEntities { update(entities: $entities) { rtId } } }
            }
            """, variables, RoleLess);
        update.Errors.Should().BeNullOrEmpty(_fixture.SerializeGraphQl(update));

        var detail = (await _fixture.ReadRawAttributeValueFromMongoDb(rtId, "detail", collectionSuffix)).AsBsonDocument;
        var attributes = detail["attributes"].AsBsonDocument;
        attributes["label"].AsString.Should().Be("label-2");
        attributes["ref"].AsString.Should().Be("dummy-ref-11227");
        attributes["note"].AsString.Should().Be("dummy-hidden-note-11227");
    }

    /// <summary>
    ///     AB#11227: the query-row update copies the stored records whose members its cells write
    ///     (<c>CopyStoredRecordsAsync</c>). It reads the stored entity raw: a caller who may run the stored query and write
    ///     the entity but not read it would otherwise start from an empty record and drop the stored Hidden and ReadOnly
    ///     members.
    /// </summary>
    [Fact]
    public async Task QueryRowUpdateWithoutReadingTheEntity_KeepsTheStoredProtectedRecordMembers()
    {
        const string recordThing = "AssetRepositoryIntegrationTest/RecordAccessThing";
        const string collectionSuffix = "AssetRepositoryIntegrationTestRecordAccessThing";
        var create = await _fixture.ExecuteGraphQlAsync("""
            mutation { runtime { assetRepositoryIntegrationTestRecordAccessThings {
              create(entities: [{ name: "ab11227-query-row", detail: { label: "label-1", ref: "dummy-ref-11227-row" } }]) { rtId } } } }
            """, user: Reader);
        var createJson = _fixture.SerializeGraphQl(create);
        create.Errors.Should().BeNullOrEmpty(createJson);
        var rtId = JObject.Parse(createJson)
            .SelectToken("data.runtime.assetRepositoryIntegrationTestRecordAccessThings.create[0].rtId")!
            .Value<string>()!;
        await _fixture.SetRawAttributeValueInMongoDb(rtId, "detail.attributes.note",
            new MongoDB.Bson.BsonString("dummy-hidden-note-11227-row"), collectionSuffix);

        var query = await _fixture.ExecuteGraphQlAsync($$"""
            mutation { runtime { systemSimpleRtQuerys {
              create(entities: [{ name: "ab11227-rows", queryCkTypeId: "{{recordThing}}", columns: ["name", "detail.label"] }]) { rtId }
            } } }
            """, user: Reader);
        var queryJson = _fixture.SerializeGraphQl(query);
        query.Errors.Should().BeNullOrEmpty(queryJson);
        var queryRtId = JObject.Parse(queryJson).SelectToken("data.runtime.systemSimpleRtQuerys.create[0].rtId")!
            .Value<string>()!;

        (await GenericRowsOfAsync(recordThing, rtId, SystemOnlyReader)).Should()
            .Be(0, "the caller cannot read the entity (test is not vacuous)");

        var variables = JsonSerializer.Serialize(new
        {
            queryRtId,
            entities = new[]
            {
                new
                {
                    rtId,
                    item = new
                    {
                        ckTypeId = recordThing,
                        cells = new[] { new { attributePath = "detail.label", value = "label-2" } }
                    }
                }
            }
        });
        var update = await _fixture.ExecuteGraphQlAsync("""
            mutation ($queryRtId: OctoObjectId!, $entities: [RtQueryRowUpdate!]!) {
              runtime { runtimeQuery(rtId: $queryRtId) { update(entities: $entities) { ckTypeId } } }
            }
            """, variables, SystemOnlyReader);
        update.Errors.Should().BeNullOrEmpty(_fixture.SerializeGraphQl(update));

        var detail = (await _fixture.ReadRawAttributeValueFromMongoDb(rtId, "detail", collectionSuffix)).AsBsonDocument;
        var attributes = detail["attributes"].AsBsonDocument;
        attributes["label"].AsString.Should().Be("label-2");
        attributes["ref"].AsString.Should().Be("dummy-ref-11227-row");
        attributes["note"].AsString.Should().Be("dummy-hidden-note-11227-row");
    }

    /// <summary>
    ///     AB#11227: <c>documentAuditTrail</c> judged the caller with the data policies only. It now reads the document with
    ///     the caller's own session, so the default reader rule hides the trail of a document the caller cannot read.
    /// </summary>
    [Theory]
    [MemberData(nameof(RefusedCallers))]
    public async Task DocumentAuditTrail_WithoutReaderRole_IsEmpty(string caller)
    {
        var rtId = await CreateCustomerAsync($"DefaultRead_trail_{caller}");
        await StoreAuditEntryAsync(rtId);

        (await AuditTrailAsync(rtId, Reader)).Should().Be(1, "the reader gets the trail (test is not vacuous)");
        (await AuditTrailAsync(rtId, CallerOf(caller))).Should().Be(0);
    }

    /// <summary>
    ///     AB#11227: the large binary download judged the owning entity's type with the data policies only and let every
    ///     caller through in a tenant without policies. The caller's read filter now decides too: a binary whose owner
    ///     type the default reader rule hides is not found.
    /// </summary>
    [Theory]
    [MemberData(nameof(RefusedCallers))]
    public async Task LargeBinaryDownload_WithoutReaderRole_IsNotFound(string caller)
    {
        var binaryId = await CreateCaseFileWithDocumentAsync();

        var reader = await BinariesController(Reader).Get(binaryId);
        reader.Should().BeOfType<FileStreamResult>("the reader downloads the document (test is not vacuous)");
        await ((FileStreamResult)reader).FileStream.DisposeAsync();

        var refused = await BinariesController(CallerOf(caller)).Get(binaryId);
        refused.Should().BeOfType<NotFoundObjectResult>();
    }

    private async Task StoreAuditEntryAsync(string documentRtId)
    {
        var collection = new MongoClient(_fixture.GetConnectionString()).GetDatabase(_fixture.SystemDatabaseName)
            .GetCollection<BsonDocument>("RtEntity_SystemDocumentAuditEntry");
        var timestamp = DateTime.UtcNow;
        await collection.InsertOneAsync(new BsonDocument
        {
            ["_id"] = ObjectId.GenerateNewId(),
            ["ckTypeId"] = "System/DocumentAuditEntry",
            ["rtCreationDateTime"] = timestamp,
            ["rtChangedDateTime"] = timestamp,
            ["attributes"] = new BsonDocument
            {
                ["documentRtId"] = documentRtId,
                ["documentCkTypeId"] = CustomerCkTypeId,
                ["action"] = 0,
                ["timestamp"] = timestamp,
                ["subjectId"] = "reader-client",
                ["documentNumber"] = "AB11227-1"
            }
        });
    }

    private async Task<int> AuditTrailAsync(string rtId, ClaimsPrincipal caller)
    {
        var result = await _fixture.ExecuteGraphQlAsync($$"""
            query { runtime { documentAuditTrail(rtId: "{{rtId}}") { documentRtId } } }
            """, user: caller);
        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().BeNullOrEmpty(json);
        return JObject.Parse(json).SelectToken("data.runtime.documentAuditTrail")!.Count();
    }

    private async Task<string> CreateCaseFileWithDocumentAsync()
    {
        const string field = "assetRepositoryIntegrationTestSharedCaseFiles";
        var entity = new { name = $"case-{Guid.NewGuid():N}", document = new byte[] { 0x25, 0x50, 0x44, 0x46 } };
        var created = await _fixture.ExecuteGraphQlAsync($$"""
            mutation ($entities: [AssetRepositoryIntegrationTestSharedCaseFileInput!]!) { runtime { {{field}} {
              create(entities: $entities) { rtId document { binaryId } }
            } } }
            """, JsonSerializer.Serialize(new { entities = new[] { entity } }), user: Reader);
        var json = _fixture.SerializeGraphQl(created);
        created.Errors.Should().BeNullOrEmpty(json);
        return JObject.Parse(json).SelectToken($"data.runtime.{field}.create[0].document.binaryId")!.Value<string>()!;
    }

    private LargeBinariesController BinariesController(ClaimsPrincipal user)
    {
        var http = new DefaultHttpContext { User = user, RequestServices = _fixture.Provider! };
        http.Request.RouteValues["tenantId"] = _fixture.GetSystemContext().TenantId;
        return new LargeBinariesController(_fixture.GetService<IOctoService>(),
            _fixture.GetService<IDataPermissionResolver>(),
            _fixture.GetService<IDataSecurityFilterFactory>(),
            _fixture.GetService<Meshmakers.Octo.ConstructionKit.Contracts.Services.ICkCacheService>(),
            Options.Create(new FilesOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<LargeBinariesController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }

    private async Task<int> GenericRowsOfAsync(string ckTypeId, string rtId, ClaimsPrincipal caller)
    {
        var result = await _fixture.ExecuteGraphQlAsync($$"""
            query { runtime { runtimeEntities(ckId: "{{ckTypeId}}", rtIds: ["{{rtId}}"]) { items { rtId } } } }
            """, user: caller);
        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().BeNullOrEmpty(json);
        return JObject.Parse(json).SelectToken("data.runtime.runtimeEntities.items")!.Count();
    }

    private const string Subscription = """
        subscription { assetRepositoryIntegrationTestCustomerEvents(updateTypes: [INSERT]) { items { updateState } } }
        """;

    private async Task<int> GenericRowsAsync(string rtId, ClaimsPrincipal caller, string? secondRtId = null)
    {
        var ids = secondRtId == null ? $"\"{rtId}\"" : $"\"{rtId}\", \"{secondRtId}\"";
        var result = await _fixture.ExecuteGraphQlAsync($$"""
            query { runtime { runtimeEntities(ckId: "{{CustomerCkTypeId}}", rtIds: [{{ids}}]) { items { rtId } } } }
            """, user: caller);
        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().BeNullOrEmpty(json);
        return JObject.Parse(json).SelectToken("data.runtime.runtimeEntities.items")!.Count();
    }

    private async Task<int> TypedRowsAsync(string rtId, ClaimsPrincipal caller, string? secondRtId = null)
    {
        var ids = secondRtId == null ? $"\"{rtId}\"" : $"\"{rtId}\", \"{secondRtId}\"";
        var result = await _fixture.ExecuteGraphQlAsync($$"""
            query { runtime { assetRepositoryIntegrationTestCustomer(rtIds: [{{ids}}]) { items { rtId } } } }
            """, user: caller);
        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().BeNullOrEmpty(json);
        return JObject.Parse(json).SelectToken("data.runtime.assetRepositoryIntegrationTestCustomer.items")!.Count();
    }

    private async Task<string> CreateCustomerAsync(string prefix)
    {
        var variables = JsonSerializer.Serialize(new
        {
            entities = new[]
            {
                new
                {
                    ckTypeId = CustomerCkTypeId,
                    rtWellKnownName = $"{prefix}_{Guid.NewGuid():N}",
                    attributes = new[]
                    {
                        new { attributeName = "firstName", value = "Read" },
                        new { attributeName = "lastName", value = "Customer" },
                        new { attributeName = "street", value = "Test Street 1" },
                        new { attributeName = "postalCode", value = "12345" },
                        new { attributeName = "city", value = "Test City" },
                        new { attributeName = "country", value = "Austria" }
                    }
                }
            }
        });
        var result = await _fixture.ExecuteGraphQlAsync(CreateMutation, variables, Reader);
        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().BeNullOrEmpty(json);
        return JObject.Parse(json).SelectToken("data.runtime.runtimeEntities.create[0].rtId")!.Value<string>()!;
    }
}
