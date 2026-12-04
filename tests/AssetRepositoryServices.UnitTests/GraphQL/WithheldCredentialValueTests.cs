using FakeItEasy;
using FluentAssertions;
using GraphQL.Types;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Configuration.DependencyInjection.Options;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Caches;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Microsoft.Extensions.Options;
using Xunit;

namespace AssetRepositoryServices.UnitTests.GraphQL;

/// <summary>
///     Option B of the identity read hardening: the stored client and API resource secret values (<c>System.Identity/Value</c> in the records
///     <c>Secret</c> and <c>UserToken</c>) never leave the asset repository, whatever the caller's roles: not in the typed
///     schema, not in the generic projection, not as a filter, sort or column path (an oracle for the hash). The
///     metadata (type, description, expiration) stays readable, the input types keep the field (writes are unchanged),
///     and an unrelated attribute named <c>Value</c> stays readable and queryable.
/// </summary>
public class WithheldCredentialValueTests
{
    private const string TenantId = "unit-tenant";
    private const string IdentityModel = "System.Identity-3.10.0";

    private static readonly IOptions<OctoAssetRepositoryServicesOptions> Options =
        Microsoft.Extensions.Options.Options.Create(new OctoAssetRepositoryServicesOptions());

    private static readonly CkId<CkRecordId> SecretRecordId = new($"{IdentityModel}/Secret");
    private static readonly RtCkId<CkTypeId> ClientTypeId = new("System.Identity/Client");
    private static readonly RtCkId<CkTypeId> ConfigurationTypeId = new("System/Configuration");

    private readonly ICkCacheService _cache = A.Fake<ICkCacheService>();
    private readonly CkRecordGraph _secretRecord = SecretRecord();
    private readonly CkTypeGraph _client;
    private readonly CkTypeGraph _configuration;

    public WithheldCredentialValueTests()
    {
        _client = Type($"{IdentityModel}/Client", Attr(IdentityModel, "ClientId"),
            Attr(IdentityModel, "Secrets", AttributeValueTypesDto.RecordArray, SecretRecordId, "ClientSecrets"));
        _configuration = Type("System-2.10.0/Configuration", Attr("System-2.10.0", "Name"), Attr("System-2.10.0", "Value"));

        A.CallTo(() => _cache.IsTenantLoaded(TenantId)).Returns(true);
        A.CallTo(() => _cache.GetCkTypes(TenantId)).Returns([_client, _configuration]);
        A.CallTo(() => _cache.GetCkRecords(TenantId)).Returns([_secretRecord]);
        CkRecordGraph? record = _secretRecord;
        A.CallTo(() => _cache.TryGetCkRecord(TenantId, A<CkId<CkRecordId>>._, out record)).Returns(true)
            .AssignsOutAndRefParameters(_secretRecord);
        A.CallTo(() => _cache.TryGetRtCkRecord(TenantId, A<RtCkId<CkRecordId>>._, out record)).Returns(true)
            .AssignsOutAndRefParameters(_secretRecord);
        CkTypeGraph? client = _client;
        A.CallTo(() => _cache.TryGetRtCkType(TenantId, ClientTypeId, out client)).Returns(true)
            .AssignsOutAndRefParameters(_client);
        CkTypeGraph? configuration = _configuration;
        A.CallTo(() => _cache.TryGetRtCkType(TenantId, ConfigurationTypeId, out configuration)).Returns(true)
            .AssignsOutAndRefParameters(_configuration);
    }

    [Fact]
    public void TypedSchema_LeavesTheValueOutOfTheOutputTypes_KeepsTheMetadataAndTheInput()
    {
        var graphTypes = A.Fake<IGraphTypesCache>();
        var recordOutput = new ObjectGraphType<RtRecordDto>();
        var recordInput = new InputObjectGraphType<RtRecordDto>();
        foreach (var member in _secretRecord.AllAttributes.Values)
        {
            OctoBuilder<RtRecordDto>.Create(recordOutput, Options).Attribute(graphTypes, member, isInputType: false);
            OctoBuilder<RtRecordDto>.Create(recordInput, Options).Attribute(graphTypes, member, isInputType: true);
        }

        recordOutput.HasField("Value").Should().BeFalse("the stored secret hash never appears in an output type");
        recordOutput.HasField("Type").Should().BeTrue();
        recordOutput.HasField("Description").Should().BeTrue();
        recordOutput.HasField("ExpirationDateTime").Should().BeTrue();
        recordInput.HasField("Value").Should().BeTrue("writes are unchanged; only reads are projected");
    }

    [Fact]
    public void AnUnrelatedValueAttribute_StaysInTheSchema()
    {
        var output = new ObjectGraphType<RtEntityDto>();
        foreach (var attribute in _configuration.AllAttributes.Values)
        {
            OctoBuilder<RtEntityDto>.Create(output, Options).Attribute(A.Fake<IGraphTypesCache>(), attribute, isInputType: false);
        }

        output.HasField("Value").Should().BeTrue();
    }

    [Fact]
    public void GenericProjection_DropsTheValue_KeepsTheMetadata()
    {
        var entity = new RtEntity(ClientTypeId, OctoObjectId.GenerateNewId(), new Dictionary<string, object?>
        {
            ["ClientId"] = "c1",
            ["ClientSecrets"] = new List<object>
            {
                new RtRecord(SecretRecordId.ToRtCkId(), new Dictionary<string, object?>
                {
                    ["Value"] = "stored-hash", ["Type"] = "SharedSecret", ["Description"] = "d"
                })
            }
        });

        foreach (var filter in new[] { null, new[] { "clientSecrets", "value", "type", "description" } })
        {
            var result = RtEntityGenericDtoType.CreateAttributeDtos(_cache, null, null, TenantId, entity, ClientTypeId,
                filter, false);

            var secrets = result.Single(a => a.AttributeName == "clientSecrets");
            var record = ((IEnumerable<object?>)secrets.Value!).Cast<RtRecordDto>().Single();
            record.Attributes!.Select(a => a.AttributeName).Should().NotContain("value").And.Contain("type");
            record.Attributes!.Select(a => a.Value?.ToString()).Should().NotContain("stored-hash");
        }
    }

    [Fact]
    public void GenericProjection_OfARecordTheCacheDoesNotKnow_DropsAnIdentityValue()
    {
        CkRecordGraph? none = null;
        A.CallTo(() => _cache.TryGetRtCkRecord(TenantId, A<RtCkId<CkRecordId>>._, out none)).Returns(false);
        var record = new RtRecord(new RtCkId<CkRecordId>("System.Identity-3.11.0/Secret"),
            new Dictionary<string, object?> { ["Value"] = "stored-hash", ["Type"] = "SharedSecret" });

        var dto = RtRecordDtoType.CreateRtRecordDtoWithAttributes(_cache, null, TenantId, record, false, null, null);

        dto.Attributes!.Select(a => a.AttributeName).Should().NotContain("value").And.Contain("type");
    }

    [Theory]
    [InlineData("System.Identity/Secret", "value", true)]
    [InlineData("System.Identity-3.10.0/Secret", "Value", true)]
    [InlineData("System.Identity@3/UserToken", "value", true)]
    [InlineData("System.Identity/Secret", "type", false)]
    [InlineData("System.IdentityExtra/Secret", "value", false)]
    [InlineData("System/Configuration", "value", false)]
    public void UnknownRecordMember_IsWithheldOnlyForAnIdentityValue(string recordId, string name, bool withheld)
    {
        AccessQueryGuard.IsWithheldMemberOfUnknownRecord(new RtCkId<CkRecordId>(recordId), name).Should().Be(withheld);
    }

    [Theory]
    [InlineData("clientSecrets.value", true)]
    [InlineData("ClientSecrets.Value", true)]
    [InlineData("clientSecrets[0].value", true)]
    [InlineData("clientSecrets.type", false)]
    [InlineData("clientSecrets", true)]
    [InlineData("clientSecrets[0]", true)]
    [InlineData("clientId", false)]
    public void PathOnTheClient_RefusesOnlyTheValue(string path, bool hidden)
    {
        AccessQueryGuard.IsHiddenPath(_cache, TenantId, _client, path).Should().Be(hidden);
    }

    [Theory]
    [InlineData("owner->clientSecrets.value", true)]
    [InlineData("owner.systemIdentityClient->clientSecrets.value", true)]
    [InlineData("owner->clientSecrets.type", false)]
    [InlineData("owner->clientSecrets", true)]
    [InlineData("nav.systemIdentityClient[clientSecrets.value=AQ]->clientId", true)]
    [InlineData("nav.systemIdentityClient[clientSecrets=AQ]->clientId", true)]
    [InlineData("nav.systemIdentityClient[clientId=x]->clientId", false)]
    [InlineData("owner->value", false)]
    [InlineData("settings->configuration.value", false)]
    public void NavigationPath_IsMatchedAsContainerAndMember_NotByTheCommonName(string path, bool hidden)
    {
        AccessQueryGuard.IsHiddenPath(_cache, TenantId, null, path).Should().Be(hidden);
        AccessQueryGuard.GetHiddenAttributeNames(_cache, TenantId).Should().NotContain("Value");
    }

    [Theory]
    [InlineData(FieldFilterOperator.Like)]
    [InlineData(FieldFilterOperator.Equals)]
    [InlineData(FieldFilterOperator.IsNotNull)]
    public void FilterOnTheValue_IsRefused(FieldFilterOperator op)
    {
        var options = RtEntityQueryOptions.Create().FieldFilter("clientSecrets.value", op, "a");

        var act = () => AccessQueryGuard.EnsureQueryOptionsAllowed(_cache, TenantId, ClientTypeId, options);

        act.Should().Throw<HiddenAttributeAccessException>().Which.Code.Should().Be("ATTRIBUTE_NOT_QUERYABLE");
    }

    [Fact]
    public void SortAndColumnOnTheValue_AreRefused_TheMetadataIsAllowed()
    {
        var sort = () => AccessQueryGuard.EnsureQueryOptionsAllowed(_cache, TenantId, ClientTypeId,
            RtEntityQueryOptions.Create().SortOrder("clientSecrets.value", SortOrders.Ascending));
        var column = () => AccessQueryGuard.EnsureColumnPathsAllowed(_cache, TenantId, ClientTypeId,
            ["clientId", "clientSecrets.value"]);
        var metadata = () => AccessQueryGuard.EnsureQueryOptionsAllowed(_cache, TenantId, ClientTypeId,
            RtEntityQueryOptions.Create().FieldFilter("clientSecrets.type", FieldFilterOperator.Equals, "SharedSecret"));
        var unrelated = () => AccessQueryGuard.EnsureQueryOptionsAllowed(_cache, TenantId, ConfigurationTypeId,
            RtEntityQueryOptions.Create().FieldFilter("value", FieldFilterOperator.Like, "a"));

        sort.Should().Throw<HiddenAttributeAccessException>();
        column.Should().Throw<HiddenAttributeAccessException>();
        metadata.Should().NotThrow();
        unrelated.Should().NotThrow();
    }


    /// <summary>
    ///     A group-by, sort, column or aggregation on the whole record would return or compare the stored value with it:
    ///     a path that ends on a record that holds a withheld value is refused for every operation.
    /// </summary>
    [Fact]
    public void WholeRecordPaths_AreRefused_ForSortAndColumns()
    {
        var sort = () => AccessQueryGuard.EnsureQueryOptionsAllowed(_cache, TenantId, ClientTypeId,
            RtEntityQueryOptions.Create().SortOrder("clientSecrets", SortOrders.Ascending));
        var column = () => AccessQueryGuard.EnsureColumnPathsAllowed(_cache, TenantId, ClientTypeId, ["clientSecrets"]);
        var filter = () => AccessQueryGuard.EnsureQueryOptionsAllowed(_cache, TenantId, ClientTypeId,
            RtEntityQueryOptions.Create().FieldFilter("clientSecrets", FieldFilterOperator.IsNotNull, "x"));

        sort.Should().Throw<HiddenAttributeAccessException>();
        column.Should().Throw<HiddenAttributeAccessException>();
        filter.Should().Throw<HiddenAttributeAccessException>();
    }

    [Fact]
    public void IsHidden_CoversTheWithheldValue()
    {
        AccessQueryGuard.IsHidden(_secretRecord.AllAttributesByName["Value"]).Should().BeTrue();
        AccessQueryGuard.IsHidden(_secretRecord.AllAttributesByName["Type"]).Should().BeFalse();
    }

    private static CkTypeAttributeGraph Attr(string model, string attributeId,
        AttributeValueTypesDto valueType = AttributeValueTypesDto.String, CkId<CkRecordId>? record = null,
        string? name = null)
    {
        return new CkTypeAttributeGraph(new CkId<CkAttributeId>($"{model}/{attributeId}"), name ?? attributeId, null,
            valueType, record, null, null, null, null, true, null);
    }

    private static CkRecordGraph SecretRecord()
    {
        var members = new[]
        {
            Attr(IdentityModel, "Description"), Attr(IdentityModel, "ExpirationDateTime", AttributeValueTypesDto.DateTime),
            Attr(IdentityModel, "Value"), Attr(IdentityModel, "SecretType", name: "Type")
        };
        return new CkRecordGraph(SecretRecordId, false, true, [], null, [], [],
            members.ToDictionary(m => m.CkAttributeId, m => m), "secret");
    }

    private static CkTypeGraph Type(string id, params CkTypeAttributeGraph[] attributes) => new(
        new CkId<CkTypeId>(id),
        isAbstract: false,
        isFinal: false,
        isCollectionRoot: false,
        baseTypes: Array.Empty<CkGraphTypeInheritance>(),
        derivedFromCkTypeId: null,
        definingCollectionRootCkTypeId: null,
        derivedTypes: Array.Empty<CkGraphTypeInheritance>(),
        definedAttributes: Array.Empty<Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects.CkTypeAttributeDto>(),
        allAttributes: attributes.ToDictionary(a => a.CkAttributeId, a => a),
        indexes: Array.Empty<CkTypeIndexDto>(),
        associations: new CkGraphDirectedAssociations(Array.Empty<Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects.CkTypeAssociationDto>()),
        description: "test",
        enableChangeStreamPreAndPostImages: false);
}
