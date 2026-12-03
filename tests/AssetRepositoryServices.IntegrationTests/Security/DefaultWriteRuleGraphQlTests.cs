using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using GraphQL;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Security;

/// <summary>Own fixture instance: the default writer rule in Enforce must not reach the other GraphQL classes.</summary>
[CollectionDefinition(Name)]
public class DefaultWriteEnforceCollection : ICollectionFixture<DefaultWriteEnforceGraphQlTestFixture>
{
    public const string Name = "DefaultWriteEnforce";
}

/// <summary>
///     The default writer rule end to end in the asset repository: the caller's own security context reaches the engine on every GraphQL
///     write path, and the engine's default writer rule (Enforce, no data policy) refuses a principal without a writer role
///     with message 178 and persists nothing. Abuse cases of the bug: 2 (edit an existing entity), 3/4 (create one), 5 (a
///     client with an unrelated role), 6 (delete one), plus an association change and the typed mutation. A client with a
///     writer role (<c>CommunicationManagement</c>) writes everything. REST ImportRt (abuse case 7) is covered by
///     <c>ImportRtAuthorizationTests</c>; the per-type matrix (System.Communication, System.UI, System.Bot, System.Ai) by the
///     engine's <c>DefaultWriteGuardTests</c>.
/// </summary>
[Collection(DefaultWriteEnforceCollection.Name)]
public class DefaultWriteRuleGraphQlTests
{
    private const string CustomerCkTypeId = "AssetRepositoryIntegrationTest/Customer";
    private const string FacilityCkTypeId = "AssetRepositoryIntegrationTest/OperatingFacility";
    private const string RefusedMessageNumber = "178";

    private const string CreateMutation = """
        mutation ($entities: [RtEntityInput!]!) {
          runtime { runtimeEntities { create(entities: $entities) { rtId } } }
        }
        """;

    private const string UpdateMutation = """
        mutation ($entities: [RtEntityUpdate!]!) {
          runtime { runtimeEntities { update(entities: $entities) { rtId } } }
        }
        """;

    private const string DeleteMutation = """
        mutation ($entities: [RtEntityId!]!) {
          runtime { runtimeEntities { delete(entities: $entities) } }
        }
        """;

    private static readonly ClaimsPrincipal RoleLess = DefaultWriteEnforceGraphQlTestFixture.Client("roleless-client");

    private static readonly ClaimsPrincipal UnrelatedRoles =
        DefaultWriteEnforceGraphQlTestFixture.Client("unrelated-client", "FilesRead", "DashboardManagement");

    private static readonly ClaimsPrincipal Writer =
        DefaultWriteEnforceGraphQlTestFixture.Client("writer-client", "CommunicationManagement");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly DefaultWriteEnforceGraphQlTestFixture _fixture;

    public DefaultWriteRuleGraphQlTests(DefaultWriteEnforceGraphQlTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
    }

    public static TheoryData<string> RefusedCallers => ["role-less", "unrelated-roles"];

    private static ClaimsPrincipal CallerOf(string caller) => caller == "role-less" ? RoleLess : UnrelatedRoles;

    // ---- Abuse cases 3, 4, 5: create ----

    [Theory]
    [MemberData(nameof(RefusedCallers))]
    public async Task GenericCreate_WithoutWriterRole_IsRefusedWith178_AndNothingIsPersisted(string caller)
    {
        var name = $"DefaultWrite_create_{caller}_{Guid.NewGuid():N}";

        var result = await _fixture.ExecuteGraphQlAsync(CreateMutation, CustomerVariables(name), CallerOf(caller));

        AssertRefused(result);
        (await ExistsAsync(CustomerCkTypeId, name)).Should().BeFalse("a refused write persists nothing");
    }

    [Theory]
    [MemberData(nameof(RefusedCallers))]
    public async Task TypedCreate_WithoutWriterRole_IsRefusedWith178_AndNothingIsPersisted(string caller)
    {
        var name = $"DefaultWrite_typed_{caller}_{Guid.NewGuid():N}";

        var result = await _fixture.ExecuteGraphQlAsync(TypedCreate(name), user: CallerOf(caller));

        AssertRefused(result);
        (await ExistsAsync(CustomerCkTypeId, name)).Should().BeFalse("a refused write persists nothing");
    }

    // ---- Abuse case 2: update of an existing entity ----

    [Theory]
    [MemberData(nameof(RefusedCallers))]
    public async Task Update_WithoutWriterRole_IsRefusedWith178_AndTheEntityIsUnchanged(string caller)
    {
        var rtId = await CreateCustomerAsWriterAsync($"DefaultWrite_update_{caller}");

        var result = await _fixture.ExecuteGraphQlAsync(UpdateMutation, UpdateVariables(rtId, "Hacked"),
            CallerOf(caller));

        AssertRefused(result);
        (await FirstNameAsync(rtId)).Should().Be("Original");
    }

    // ---- Abuse case 6: delete ----

    [Theory]
    [MemberData(nameof(RefusedCallers))]
    public async Task Delete_WithoutWriterRole_IsRefusedWith178_AndTheEntityStays(string caller)
    {
        var rtId = await CreateCustomerAsWriterAsync($"DefaultWrite_delete_{caller}");

        var result = await _fixture.ExecuteGraphQlAsync(DeleteMutation, DeleteVariables(rtId), CallerOf(caller));

        AssertRefused(result);
        (await RtStateAsync(rtId)).Should().Be(0, "the entity is neither archived nor removed");
    }

    // ---- Association change ----

    [Theory]
    [MemberData(nameof(RefusedCallers))]
    public async Task CreateWithAssociation_WithoutWriterRole_IsRefusedWith178_AndNoEdgeIsWritten(string caller)
    {
        var customer = await CreateCustomerAsWriterAsync($"DefaultWrite_assoc_{caller}");
        var name = $"DefaultWrite_facility_{caller}_{Guid.NewGuid():N}";

        var result = await _fixture.ExecuteGraphQlAsync(CreateMutation, FacilityVariables(name, customer),
            CallerOf(caller));

        AssertRefused(result);
        (await ExistsAsync(FacilityCkTypeId, name)).Should().BeFalse("a refused write persists nothing");
    }

    [Theory]
    [MemberData(nameof(RefusedCallers))]
    public async Task UpdateThatOnlyAddsAnAssociation_WithoutWriterRole_IsRefusedWith178_AndNoEdgeIsWritten(
        string caller)
    {
        var customer = await CreateCustomerAsWriterAsync($"DefaultWrite_edge_{caller}");
        var facility = await CreateFacilityAsWriterAsync($"DefaultWrite_edge_facility_{caller}");

        var result = await _fixture.ExecuteGraphQlAsync(UpdateMutation, AddOwnerVariables(facility, customer),
            CallerOf(caller));

        AssertRefused(result);
        (await OwnedFacilitiesAsync(customer)).Should().BeEmpty("a refused association change writes no edge");
    }

    // ---- The writer set keeps writing ----

    [Fact]
    public async Task WriterRole_CreatesUpdatesAssociatesAndDeletes()
    {
        var rtId = await CreateCustomerAsWriterAsync("DefaultWrite_writer");

        var update = await _fixture.ExecuteGraphQlAsync(UpdateMutation, UpdateVariables(rtId, "Edited"), Writer);
        update.Errors.Should().BeNullOrEmpty(_fixture.SerializeGraphQl(update));
        (await FirstNameAsync(rtId)).Should().Be("Edited");

        var facilityName = $"DefaultWrite_writer_facility_{Guid.NewGuid():N}";
        var facility = await _fixture.ExecuteGraphQlAsync(CreateMutation, FacilityVariables(facilityName, rtId),
            Writer);
        facility.Errors.Should().BeNullOrEmpty(_fixture.SerializeGraphQl(facility));
        (await ExistsAsync(FacilityCkTypeId, facilityName)).Should().BeTrue();

        var typedName = $"DefaultWrite_writer_typed_{Guid.NewGuid():N}";
        var typed = await _fixture.ExecuteGraphQlAsync(TypedCreate(typedName), user: Writer);
        typed.Errors.Should().BeNullOrEmpty(_fixture.SerializeGraphQl(typed));
        (await ExistsAsync(CustomerCkTypeId, typedName)).Should().BeTrue();

        // Ownership allows one facility per customer (inbound multiplicity One): the association-only update uses a
        // customer of its own.
        var edgeCustomer = await CreateCustomerAsWriterAsync("DefaultWrite_writer_edge_customer");
        var lonelyFacility = await CreateFacilityAsWriterAsync("DefaultWrite_writer_edge");
        var edge = await _fixture.ExecuteGraphQlAsync(UpdateMutation, AddOwnerVariables(lonelyFacility, edgeCustomer),
            Writer);
        edge.Errors.Should().BeNullOrEmpty(_fixture.SerializeGraphQl(edge));
        (await OwnedFacilitiesAsync(edgeCustomer)).Should().Contain(lonelyFacility);

        var delete = await _fixture.ExecuteGraphQlAsync(DeleteMutation, DeleteVariables(rtId), Writer);
        delete.Errors.Should().BeNullOrEmpty(_fixture.SerializeGraphQl(delete));
        (await RtStateAsync(rtId)).Should().Be(1, "the default delete strategy archives");
    }

    private async Task<string> CreateFacilityAsWriterAsync(string prefix)
    {
        var result = await _fixture.ExecuteGraphQlAsync(CreateMutation, JsonSerializer.Serialize(new
        {
            entities = new[]
            {
                new
                {
                    ckTypeId = FacilityCkTypeId,
                    rtWellKnownName = $"{prefix}_{Guid.NewGuid():N}",
                    attributes = new[]
                    {
                        new { attributeName = "name", value = "Facility" },
                        new { attributeName = "description", value = "default writer rule" }
                    }
                }
            }
        }), Writer);
        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().BeNullOrEmpty(json);
        return JObject.Parse(json).SelectToken("data.runtime.runtimeEntities.create[0].rtId")!.Value<string>()!;
    }

    private static string AddOwnerVariables(string facilityRtId, string customerRtId) => JsonSerializer.Serialize(new
    {
        entities = new[]
        {
            new
            {
                rtId = facilityRtId,
                item = new
                {
                    ckTypeId = FacilityCkTypeId,
                    // attributes is a required field of RtEntityUpdate: an association-only update sends none.
                    attributes = Array.Empty<object>(),
                    associations = new[]
                    {
                        new
                        {
                            roleName = "OwnedBy",
                            targets = new[]
                            {
                                new
                                {
                                    target = new { rtId = customerRtId, ckTypeId = CustomerCkTypeId },
                                    modOption = "CREATE"
                                }
                            }
                        }
                    }
                }
            }
        }
    });

    private async Task<IReadOnlyList<string>> OwnedFacilitiesAsync(string customerRtId)
    {
        // Read back as the writer through the inverse role of OwnedBy.
        var result = await _fixture.ExecuteGraphQlAsync($$"""
            query { runtime { assetRepositoryIntegrationTestCustomer(rtIds: ["{{customerRtId}}"]) { items {
              owns(first: 10, ckTypeIds: ["{{FacilityCkTypeId}}"]) {
                items { ... on AssetRepositoryIntegrationTestOperatingFacility { rtId } }
              }
            } } } }
            """, user: Writer);
        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().BeNullOrEmpty(json);
        return JObject.Parse(json).SelectTokens("data.runtime.assetRepositoryIntegrationTestCustomer.items[*].owns.items[*].rtId")
            .Select(t => t.Value<string>()!).ToList();
    }

    private void AssertRefused(ExecutionResult result)
    {
        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().NotBeNullOrEmpty(json);
        var details = JObject.Parse(json).SelectTokens("$..extensions.OctoDetails[*].message")
            .Select(t => t.Value<string>()).ToList();
        details.Should().Contain(d => d!.StartsWith(RefusedMessageNumber + ":"),
            "the engine refuses the write with the stable message 178: " + json);
        // The caller's own context reached the engine: the refusal names a client, never the system.
        details.Should().Contain(d => d!.Contains("principal 'Client'"), json);
    }

    private async Task<string> CreateCustomerAsWriterAsync(string prefix)
    {
        var result = await _fixture.ExecuteGraphQlAsync(CreateMutation,
            CustomerVariables($"{prefix}_{Guid.NewGuid():N}"), Writer);
        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().BeNullOrEmpty(json);
        return JObject.Parse(json).SelectToken("data.runtime.runtimeEntities.create[0].rtId")!.Value<string>()!;
    }

    private static string TypedCreate(string name) => $$"""
        mutation { runtime { assetRepositoryIntegrationTestCustomers {
          create(entities: [{ rtWellKnownName: "{{name}}", firstName: "Typed", lastName: "Customer",
            street: "Test Street 1", postalCode: "12345", city: "Test City", country: "Austria" }]) { rtId }
        } } }
        """;

    private static string CustomerVariables(string name) => JsonSerializer.Serialize(new
    {
        entities = new[]
        {
            new
            {
                ckTypeId = CustomerCkTypeId,
                rtWellKnownName = name,
                attributes = new[]
                {
                    new { attributeName = "firstName", value = "Original" },
                    new { attributeName = "lastName", value = "Customer" },
                    new { attributeName = "street", value = "Test Street 1" },
                    new { attributeName = "postalCode", value = "12345" },
                    new { attributeName = "city", value = "Test City" },
                    new { attributeName = "country", value = "Austria" }
                }
            }
        }
    });

    private static string FacilityVariables(string name, string customerRtId) => JsonSerializer.Serialize(new
    {
        entities = new[]
        {
            new
            {
                ckTypeId = FacilityCkTypeId,
                rtWellKnownName = name,
                attributes = new[]
                {
                    new { attributeName = "name", value = "Facility" },
                    new { attributeName = "description", value = "default writer rule" }
                },
                associations = new[]
                {
                    new
                    {
                        roleName = "OwnedBy",
                        targets = new[]
                        {
                            new
                            {
                                target = new { rtId = customerRtId, ckTypeId = CustomerCkTypeId },
                                modOption = "CREATE"
                            }
                        }
                    }
                }
            }
        }
    });

    private static string UpdateVariables(string rtId, string firstName) => JsonSerializer.Serialize(new
    {
        entities = new[]
        {
            new
            {
                rtId,
                item = new
                {
                    ckTypeId = CustomerCkTypeId,
                    attributes = new[] { new { attributeName = "firstName", value = firstName } }
                }
            }
        }
    });

    private static string DeleteVariables(string rtId) =>
        JsonSerializer.Serialize(new { entities = new[] { new { rtId, ckTypeId = CustomerCkTypeId } } });

    // An entity is stored in the collection of its root type: OperatingFacility derives from Asset, so a facility lives in
    // RtEntity_AssetRepositoryIntegrationTestAsset (a lookup in a collection of its own would find nothing and make every
    // "nothing is persisted" assertion on facilities vacuous).
    private const string FacilityRootCkTypeId = "AssetRepositoryIntegrationTest/Asset";

    private IMongoCollection<BsonDocument> Collection(string ckTypeId) =>
        new MongoClient(_fixture.GetConnectionString()).GetDatabase(_fixture.SystemDatabaseName)
            .GetCollection<BsonDocument>(
                $"RtEntity_{(ckTypeId == FacilityCkTypeId ? FacilityRootCkTypeId : ckTypeId).Replace("/", string.Empty)}");

    private async Task<bool> ExistsAsync(string ckTypeId, string wellKnownName) =>
        await Collection(ckTypeId).Find(new BsonDocument("rtWellKnownName", wellKnownName)).AnyAsync(Ct);

    private async Task<BsonDocument> CustomerAsync(string rtId) =>
        await Collection(CustomerCkTypeId).Find(new BsonDocument("_id", ObjectId.Parse(rtId))).FirstAsync(Ct);

    private async Task<string> FirstNameAsync(string rtId) =>
        (await _fixture.ReadRawAttributeValueFromMongoDb(rtId, "firstName", "AssetRepositoryIntegrationTestCustomer")).AsString;

    private async Task<int> RtStateAsync(string rtId)
    {
        var document = await CustomerAsync(rtId);
        return document.TryGetValue("rtState", out var state) ? state.ToInt32() : 0;
    }
}
