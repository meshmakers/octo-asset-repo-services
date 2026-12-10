using System.Text.Json;
using FluentAssertions;
using GraphQL;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.GraphQL.Mutations;

/// <summary>
///     An association of the generic create and update mutations names its role by the navigation name of the
///     association role. Any other name is refused with a model validation error that names it and the navigation
///     names the type offers, and nothing is written.
/// </summary>
[Collection(GraphQlMutatingCollection.Name)]
public class RtEntityGenericUnknownAssociationRoleTests
{
    private const string CustomerCkTypeId = "AssetRepositoryIntegrationTest/Customer";
    private const string OperatingFacilityCkTypeId = "AssetRepositoryIntegrationTest/OperatingFacility";
    private const string OwnershipRoleId = "AssetRepositoryIntegrationTest/Ownership";
    private const string ModelValidationErrorCode = "ASSET1004";

    private const string CreateMutation = @"
        mutation ($entities: [RtEntityInput!]!) {
            runtime { runtimeEntities { create(entities: $entities) { rtId ckTypeId } } }
        }";

    private const string UpdateMutation = @"
        mutation ($entities: [RtEntityUpdate!]!) {
            runtime { runtimeEntities { update(entities: $entities) { rtId } } }
        }";

    private readonly GraphQlTestFixture _fixture;

    public RtEntityGenericUnknownAssociationRoleTests(GraphQlTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
    }

    [Fact]
    public async Task Create_WithRoleIdInsteadOfNavigationName_FailsNamingTheRoleAndWritesNothing()
    {
        var customerRtId = await CreateCustomerAsync("UnknownRole_Create_Customer");
        var facilityWellKnownName = "UnknownRole_Create_Facility";

        var result = await _fixture.ExecuteGraphQlAsync(CreateMutation, JsonSerializer.Serialize(new
        {
            entities = new[]
            {
                FacilityInput(facilityWellKnownName, "Facility with unknown role",
                    OwnershipAssociation(OwnershipRoleId, customerRtId))
            }
        }));

        AssertUnknownRoleError(result, OwnershipRoleId);
        var facilityNames = await ReadFacilityNamesOwnedByAsync(customerRtId);
        facilityNames.Should().BeEmpty("a refused create must not write the entity nor its association");
        (await FacilityExistsAsync(facilityWellKnownName)).Should().BeFalse();
    }

    [Fact]
    public async Task Update_WithUnknownRoleName_FailsAndLeavesTheEntityUnchanged()
    {
        var customerRtId = await CreateCustomerAsync("UnknownRole_Update_Customer");
        var facilityRtId = await CreateFacilityAsync("UnknownRole_Update_Facility", "Original name");

        var result = await _fixture.ExecuteGraphQlAsync(UpdateMutation, JsonSerializer.Serialize(new
        {
            entities = new[]
            {
                new
                {
                    rtId = facilityRtId,
                    item = FacilityInput(null, "Changed name", OwnershipAssociation("NotARole", customerRtId))
                }
            }
        }));

        AssertUnknownRoleError(result, "NotARole");
        (await ReadFacilityNamesOwnedByAsync(customerRtId)).Should().BeEmpty();
        var storedName = await _fixture.ReadRawAttributeValueFromMongoDb(facilityRtId, "name",
            "AssetRepositoryIntegrationTestAsset");
        storedName.AsString.Should().Be("Original name");
    }

    [Fact]
    public async Task Create_WithCamelCaseNavigationName_CreatesTheAssociation()
    {
        var customerRtId = await CreateCustomerAsync("KnownRole_Create_Customer");

        var result = await _fixture.ExecuteGraphQlAsync(CreateMutation, JsonSerializer.Serialize(new
        {
            entities = new[]
            {
                FacilityInput("KnownRole_Create_Facility", "Facility with navigation name",
                    OwnershipAssociation("ownedBy", customerRtId))
            }
        }));

        result.Errors.Should().BeNullOrEmpty();
        (await ReadFacilityNamesOwnedByAsync(customerRtId)).Should().Equal("Facility with navigation name");
        (await FacilityExistsAsync("KnownRole_Create_Facility")).Should().BeTrue();
    }

    private static void AssertUnknownRoleError(ExecutionResult result, string unknownRoleName)
    {
        result.Errors.Should().NotBeNullOrEmpty("an association with an unknown role must not be dropped silently");
        var error = result.Errors!.First();
        error.Code.Should().Be(ModelValidationErrorCode);
        error.Message.Should().Contain($"'{unknownRoleName}'")
            .And.Contain(OperatingFacilityCkTypeId)
            .And.Contain("OwnedBy");
    }

    private static object FacilityInput(string? wellKnownName, string name, object association)
    {
        return new
        {
            ckTypeId = OperatingFacilityCkTypeId,
            rtWellKnownName = wellKnownName,
            attributes = new[]
            {
                new { attributeName = "name", value = name },
                new { attributeName = "description", value = "Facility" }
            },
            associations = new[] { association }
        };
    }

    private static object OwnershipAssociation(string roleName, string customerRtId)
    {
        return new
        {
            roleName,
            targets = new[]
            {
                new { target = new { rtId = customerRtId, ckTypeId = CustomerCkTypeId }, modOption = "CREATE" }
            }
        };
    }

    private async Task<string> CreateCustomerAsync(string wellKnownName)
    {
        var variables = JsonSerializer.Serialize(new
        {
            entities = new[]
            {
                new
                {
                    ckTypeId = CustomerCkTypeId,
                    rtWellKnownName = wellKnownName,
                    attributes = new[]
                    {
                        new { attributeName = "firstName", value = "Unknown" },
                        new { attributeName = "lastName", value = "Role" },
                        new { attributeName = "street", value = "Street" },
                        new { attributeName = "postalCode", value = "12345" },
                        new { attributeName = "city", value = "City" },
                        new { attributeName = "country", value = "Austria" }
                    }
                }
            }
        });
        return await CreateAndReadRtIdAsync(variables);
    }

    private async Task<string> CreateFacilityAsync(string wellKnownName, string name)
    {
        var variables = JsonSerializer.Serialize(new
        {
            entities = new[]
            {
                new
                {
                    ckTypeId = OperatingFacilityCkTypeId,
                    rtWellKnownName = wellKnownName,
                    attributes = new[]
                    {
                        new { attributeName = "name", value = name },
                        new { attributeName = "description", value = "Facility" }
                    }
                }
            }
        });
        return await CreateAndReadRtIdAsync(variables);
    }

    private async Task<string> CreateAndReadRtIdAsync(string variables)
    {
        var result = await _fixture.ExecuteGraphQlAsync(CreateMutation, variables);
        result.Errors.Should().BeNullOrEmpty();
        var answer = JObject.Parse(_fixture.SerializeGraphQl(result));
        var rtId = answer.SelectToken("data.runtime.runtimeEntities.create[0].rtId")?.Value<string>();
        rtId.Should().NotBeNullOrEmpty();
        return rtId!;
    }

    private async Task<List<string>> ReadFacilityNamesOwnedByAsync(string customerRtId)
    {
        var query = $@"
            query {{
                runtime {{
                    assetRepositoryIntegrationTestCustomer(rtIds: [""{customerRtId}""]) {{
                        items {{
                            owns(first: 10, ckTypeIds: [""{OperatingFacilityCkTypeId}""]) {{
                                items {{ ... on AssetRepositoryIntegrationTestOperatingFacility {{ name }} }}
                            }}
                        }}
                    }}
                }}
            }}";
        var result = await _fixture.ExecuteGraphQlAsync(query, "{}");
        result.Errors.Should().BeNullOrEmpty();
        var answer = JObject.Parse(_fixture.SerializeGraphQl(result));
        return answer
            .SelectTokens("data.runtime.assetRepositoryIntegrationTestCustomer.items[0].owns.items[*].name")
            .Select(token => token.Value<string>()!)
            .ToList();
    }

    private async Task<bool> FacilityExistsAsync(string wellKnownName)
    {
        var query = $@"
            query {{
                runtime {{
                    assetRepositoryIntegrationTestOperatingFacility(
                        fieldFilter: [{{ attributePath: ""rtWellKnownName"", operator: EQUALS, comparisonValue: ""{wellKnownName}"" }}]) {{
                        items {{ rtWellKnownName }}
                    }}
                }}
            }}";
        var result = await _fixture.ExecuteGraphQlAsync(query, "{}");
        result.Errors.Should().BeNullOrEmpty();
        var answer = JObject.Parse(_fixture.SerializeGraphQl(result));
        return answer
            .SelectTokens("data.runtime.assetRepositoryIntegrationTestOperatingFacility.items[*].rtWellKnownName")
            .Any(token => token.Value<string>() == wellKnownName);
    }
}
