using System.Security.Claims;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.CkModelCatalog;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.GraphQL.CkV2;

/// <summary>
///     The states of the declared indexes through GraphQL (<c>declaredIndexes</c> of a CK type), the REST list and the
///     counts of the library status, against a real database.
/// </summary>
[Collection(GraphQlCollection.Name)]
public class CkDeclaredIndexesTests
{
    private const string Model = "IndexStateModel";
    private const string Type = "Item";
    private const string DuplicateValue = "Confidential-4711";

    private const string Selection =
        "name indexType fields isUnique state errorText recordedAt collectionCount " +
        "affectedCollections { collectionName indexName state errorText recordedAt }";

    private readonly GraphQlTestFixture _fixture;

    public CkDeclaredIndexesTests(GraphQlTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
    }

    /// <summary>
    ///     A unique index over two attributes on data with duplicates: the import succeeds, every surface shows the index
    ///     as failed with the error and without the duplicate value. After the data is cleaned and the import repeated
    ///     every surface shows it applied.
    /// </summary>
    [Fact]
    public async Task UniqueIndexOnDuplicates_IsShownAsFailed_AndAsAppliedAfterTheRepeatedImport()
    {
        await WithTenantAsync(async tenant =>
        {
            await tenant.ImportCkModelAsync(CompiledModel("1.0.0", withIndex: false));
            await InsertAsync(tenant);
            var second = await InsertAsync(tenant);
            await tenant.ImportCkModelAsync(CompiledModel("2.0.0", withIndex: true));

            // The caller has no role: neither he nor any other caller gets the value.
            var json = await QueryAsync(tenant, $"items {{ declaredIndexes {{ {Selection} }} }}", CallerWithoutRoles());
            json.Should().NotContain(DuplicateValue);
            var failed = JObject.Parse(json).SelectToken("data.constructionKit.types.items[0].declaredIndexes[0]")!;
            failed["state"]!.Value<string>().Should().Be("FAILED");
            failed["indexType"]!.Value<string>().Should().Be("UNIQUE");
            failed["isUnique"]!.Value<bool>().Should().BeTrue();
            failed["fields"]!.Values<string>().Should().Equal("FirstField", "SecondField");
            failed["name"]!.Value<string>().Should().NotBeNullOrEmpty();
            failed["errorText"]!.Value<string>().Should().Contain("E11000 duplicate key").And.EndWith("(value removed)");
            failed["recordedAt"]!.Value<string>().Should().NotBeNullOrEmpty();
            failed["collectionCount"]!.Value<int>().Should().Be(1);
            failed.SelectToken("affectedCollections[0].state")!.Value<string>().Should().Be("FAILED");

            var ct = TestContext.Current.CancellationToken;
            var service = new CkIndexStateService(_fixture.GetSystemContext(), NullLogger<CkIndexStateService>.Instance);
            var list = await service.GetIndexStatesAsync(tenant.TenantId, Model, null,
                [CkDeclaredIndexState.Failed, CkDeclaredIndexState.Missing], ct);
            (list.EvaluatedTypeCount, list.FailedCount, list.MissingCount, list.UnknownCount).Should().Be((1, 1, 0, 0));
            var item = list.Items.Should().ContainSingle().Subject;
            (item.CkModelId, item.CkTypeId, item.IndexType, item.State).Should()
                .Be(($"{Model}-2.0.0", $"{Model}/{Type}", "unique", "failed"));
            JObject.FromObject(list).ToString().Should().NotContain(DuplicateValue);
            (await CountsAsync(service, tenant, "2.0.0", ct)).Should().Be((1, 0));

            await Collection(tenant).UpdateOneAsync(new BsonDocument("_id", new ObjectId(second.ToString())),
                new BsonDocument("$set", new BsonDocument("attributes.firstField", "Other")), cancellationToken: ct);
            await tenant.ImportCkModelAsync(CompiledModel("3.0.0", withIndex: true));

            var applied = JObject.Parse(await QueryAsync(tenant, $"items {{ declaredIndexes {{ {Selection} }} }}"))
                .SelectToken("data.constructionKit.types.items[0].declaredIndexes[0]")!;
            applied["state"]!.Value<string>().Should().Be("APPLIED");
            applied["errorText"]!.Type.Should().Be(JTokenType.Null);
            applied["affectedCollections"]!.Should().BeEmpty();
            (await CountsAsync(service, tenant, "3.0.0", ct)).Should().Be((0, 0));

            // Dropped behind the back of the engine: missing, although applied is still recorded.
            await Collection(tenant).Indexes.DropOneAsync(applied["name"]!.Value<string>(), ct);
            var missing = JObject.Parse(await QueryAsync(tenant, "items { declaredIndexes { state recordedAt } }"))
                .SelectToken("data.constructionKit.types.items[0].declaredIndexes[0]")!;
            missing["state"]!.Value<string>().Should().Be("MISSING");
            missing["recordedAt"]!.Type.Should().Be(JTokenType.Null);
            (await CountsAsync(service, tenant, "3.0.0", ct)).Should().Be((0, 1));
        });
    }

    /// <summary>A list of all types answers the field for every type; a type without a declared index has an empty list.</summary>
    [Fact]
    public async Task ListOfTypes_AnswersTheFieldForEveryType()
    {
        var result = await _fixture.ExecuteGraphQlAsync(
            "{ constructionKit { types(first: 500) { items { rtCkTypeId { fullName } declaredIndexes { name state } } } } }");
        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().BeNullOrEmpty(json);

        var types = JObject.Parse(json).SelectTokens("data.constructionKit.types.items[*]").ToList();
        types.Should().NotBeEmpty().And.OnlyContain(t => t["declaredIndexes"]!.Type == JTokenType.Array);
        types.Should().Contain(t => t["declaredIndexes"]!.Any()).And.Contain(t => !t["declaredIndexes"]!.Any());
    }

    private static async Task<(int?, int?)> CountsAsync(CkIndexStateService service, ITenantContext tenant,
        string version, CancellationToken cancellationToken)
    {
        var row = new CkModelLibraryStatusItemDto
        {
            Name = Model, InstalledVersion = version, ModelState = nameof(ModelState.Available)
        };
        await service.AddIndexCountsAsync(tenant.TenantId, new CkModelLibraryStatusResponseDto { Items = [row] },
            cancellationToken);
        return (row.FailedIndexCount, row.MissingIndexCount);
    }

    private static ClaimsPrincipal CallerWithoutRoles() =>
        new(new ClaimsIdentity([new Claim("sub", "reader")], "IntegrationTests"));

    private async Task<string> QueryAsync(ITenantContext tenant, string selection, ClaimsPrincipal? user = null)
    {
        var result = await _fixture.ExecuteGraphQlAsync(
            $$"""{ constructionKit { types(rtCkId: "{{Model}}/{{Type}}") { {{selection}} } } }""", user: user,
            configure: o => o.UserContext = new GraphQlUserContext(user, tenant));
        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().BeNullOrEmpty(json);
        return json;
    }

    private static CkCompiledModelRoot CompiledModel(string version, bool withIndex)
    {
        var modelVersion = $"{Model}-{version}";
        string[] fields = ["FirstField", "SecondField"];
        return new CkCompiledModelRoot
        {
            ModelId = new CkModelId(modelVersion),
            Dependencies = [SystemCkIds.CkModelId],
            Attributes = fields.Select(f => new CkAttributeDto
            {
                AttributeId = new CkAttributeId(f), ValueType = AttributeValueTypesDto.String
            }).ToList(),
            Types =
            [
                new CkCompiledTypeDto
                {
                    TypeId = new CkTypeId(Type),
                    DerivedFromCkTypeId = SystemCkIds.CkEntityTypeId,
                    IsCollectionRoot = true,
                    Attributes = fields.Select(f => new CkTypeAttributeDto
                    {
                        CkAttributeId = new CkId<CkAttributeId>($"{modelVersion}/{f}"), AttributeName = f
                    }).ToList(),
                    Indexes = withIndex
                        ?
                        [
                            new CkTypeIndexDto
                            {
                                IndexType = IndexTypeDto.Unique,
                                Fields = [new CkIndexFieldsDto { AttributePaths = [.. fields] }]
                            }
                        ]
                        : []
                }
            ]
        };
    }

    private static async Task<OctoObjectId> InsertAsync(ITenantContext tenant)
    {
        var repository = tenant.GetTenantRepository();
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var entity = await repository.CreateTransientRtEntityAsync(new CkId<CkTypeId>($"{Model}/{Type}"));
        entity.SetAttributeValue("FirstField", AttributeValueTypesDto.String, DuplicateValue);
        entity.SetAttributeValue("SecondField", AttributeValueTypesDto.String, DuplicateValue);
        await repository.InsertOneRtEntityAsync(session, entity);
        await session.CommitTransactionAsync();
        return entity.RtId;
    }

    private IMongoCollection<BsonDocument> Collection(ITenantContext tenant) =>
        new MongoClient(_fixture.GetConnectionString()).GetDatabase(tenant.DatabaseName)
            .GetCollection<BsonDocument>($"RtEntity_{Model}{Type}");

    private async Task WithTenantAsync(Func<ITenantContext, Task> test)
    {
        var systemContext = _fixture.GetSystemContext();
        var tenantId = $"idx-{Guid.NewGuid():N}"[..13];
        using (var session = await systemContext.GetAdminSessionAsync())
        {
            session.StartTransaction();
            await systemContext.CreateChildTenantAsync(session, tenantId, tenantId);
            await session.CommitTransactionAsync();
        }

        try
        {
            await test(await systemContext.FindTenantContextAsync(tenantId));
        }
        finally
        {
            using var session = await systemContext.GetAdminSessionAsync();
            session.StartTransaction();
            await systemContext.DropChildTenantAsync(session, tenantId);
            await session.CommitTransactionAsync();
        }
    }
}
