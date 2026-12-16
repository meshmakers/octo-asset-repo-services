using FluentAssertions;
using global::GraphQL;
using global::GraphQL.Types;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Xunit;

namespace AssetRepositoryServices.UnitTests.GraphQL;

/// <summary>
///     AB#10604: the mapping of a connection's selection set to the attribute selection of the engine, on a small
///     schema of its own: two object types (Car, Truck) behind an interface (Vehicle) and a union (CarOrTruck), with
///     typed attribute fields that carry their CK attribute as <see cref="Statics.AttributeGraphType" /> metadata, the
///     system field <c>rtId</c>, a navigation and a field the mapper does not know.
/// </summary>
public class AttributeSelectionMapperTests
{
    private const string NotResolved = "<fail open>";

    [Fact]
    public async Task TypedQuery_WithRtIdAndOneAttribute_SelectsExactlyThatAttribute()
    {
        var selection = await SelectAsync("{ cars { items { rtId name } } }");

        selection.Should().Equal("Name");
    }

    [Fact]
    public async Task GetQueryOptions_CarriesTheSelection_AndNoSelectionAsLongAsTheMapperIsNotAsked()
    {
        var options = await OptionsAsync("{ cars { items { rtId name } } }");

        options.SelectedAttributes.Should().Equal("Name");
        RtEntityQueryOptions.Create().SelectedAttributes.Should().BeNull("without the mapper every attribute is read");
    }

    [Fact]
    public async Task OnlySystemFields_SelectNoAttribute()
    {
        var selection = await SelectAsync("{ cars { totalCount pageInfo { hasNextPage } items { rtId __typename } } }");

        selection.Should().BeEmpty();
    }

    [Fact]
    public async Task Aliases_SelectTheUnionOfTheirAttributes()
    {
        var selection = await SelectAsync("{ cars { items { a: name b: doors c: name } } }");

        selection.Should().Equal("Name", "NumberOfDoors");
    }

    [Fact]
    public async Task EdgesNodeAndNodes_AreWalkedLikeItems()
    {
        var selection = await SelectAsync("{ cars { edges { cursor node { name } } nodes { doors } } }");

        selection.Should().Equal("Name", "NumberOfDoors");
    }

    [Fact]
    public async Task NamedFragments_SelectTheirAttributes_AlsoNested()
    {
        var selection = await SelectAsync("""
            { cars { items { ...A } } }
            fragment A on Car { name ...B }
            fragment B on Car { doors }
            """);

        selection.Should().Equal("Name", "NumberOfDoors");
    }

    [Fact]
    public async Task InlineFragmentsOnTheTypesOfAUnion_SelectTheUnionOfTheirAttributes()
    {
        var selection = await SelectAsync("""
            { vehicles { items { ... on Car { doors } ... on Truck { load } ... on Vehicle { name } } } }
            """);

        selection.Should().Equal("LoadCapacity", "Name", "NumberOfDoors");
    }

    [Fact]
    public async Task AFragmentOnOneTypeOfTheUnion_DoesNotSelectTheAttributesOfTheOther()
    {
        var selection = await SelectAsync("{ vehicles { items { __typename ... on Truck { load } } } }");

        selection.Should().Equal("LoadCapacity");
    }

    [Fact]
    public async Task ANavigation_SelectsNothingOfTheOrigin()
    {
        var selection = await SelectAsync("{ cars { items { name owner { totalCount } } } }");

        selection.Should().Equal("Name");
    }

    [Fact]
    public async Task ASkippedField_StillSelectsItsAttribute()
    {
        var selection = await SelectAsync("{ cars { items { name doors @skip(if: true) } } }");

        selection.Should().Equal("Name", "NumberOfDoors");
    }

    [Theory]
    [InlineData("{ cars { items { name computed } } }")]
    [InlineData("{ cars { items { ... on Car { computed } } } }")]
    [InlineData("{ cars { unknownConnectionField items { name } } }")]
    [InlineData("{ vehicles { items { ... on Truck { computed } } } }")]
    public async Task AFieldTheMapperDoesNotKnow_FailsOpen(string query)
    {
        var selection = await SelectAsync(query);

        selection.Should().Equal(NotResolved);
    }

    [Fact]
    public async Task DisabledForTest_LeavesTheOptionsUnprojected()
    {
        AttributeSelectionMapper.DisabledForTest.Value = true;
        try
        {
            var options = await OptionsAsync("{ cars { items { name } } }");

            options.SelectedAttributes.Should().BeNull();
        }
        finally
        {
            AttributeSelectionMapper.DisabledForTest.Value = false;
        }
    }

    private static async Task<IReadOnlyList<string>> SelectAsync(string query)
    {
        IReadOnlyList<string>? selection = null;
        var called = false;
        await ExecuteAsync(query, context =>
        {
            called = true;
            selection = AttributeSelectionMapper.GetRequestedAttributes(context);
        });
        called.Should().BeTrue("the connection resolver runs");
        return selection ?? [NotResolved];
    }

    private static async Task<RtEntityQueryOptions> OptionsAsync(string query)
    {
        RtEntityQueryOptions? options = null;
        await ExecuteAsync(query,
            context => options = context.SelectRequestedAttributes(RtEntityQueryOptions.Create()));
        return options!;
    }

    private static async Task ExecuteAsync(string query, Action<IResolveFieldContext> onConnection)
    {
        var schema = TestSchema.Create(onConnection);
        var result = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = query;
        });
        result.Errors.Should().BeNullOrEmpty();
    }

    private static class TestSchema
    {
        internal static ISchema Create(Action<IResolveFieldContext> onConnection)
        {
            var vehicle = new InterfaceGraphType { Name = "Vehicle" };
            vehicle.Field<StringGraphType>("name").Metadata(Statics.AttributeGraphType, Attribute("Name"));

            var owner = new ObjectGraphType { Name = "OwnerConnection" };
            owner.Field<IntGraphType>("totalCount").Resolve(_ => 0);

            var car = Entity("Car", vehicle, owner);
            car.Field<IntGraphType>("doors").Metadata(Statics.AttributeGraphType, Attribute("NumberOfDoors"))
                .Resolve(_ => null);
            var truck = Entity("Truck", vehicle, owner);
            truck.Field<FloatGraphType>("load").Metadata(Statics.AttributeGraphType, Attribute("LoadCapacity"))
                .Resolve(_ => null);

            var union = new UnionGraphType { Name = "CarOrTruck", ResolveType = _ => null };
            union.AddPossibleType(car);
            union.AddPossibleType(truck);

            var query = new ObjectGraphType { Name = "Query" };
            query.Field("cars", Connection("CarConnection", car)).Resolve(context =>
            {
                onConnection(context);
                return new object();
            });
            query.Field("vehicles", Connection("VehicleConnection", union)).Resolve(context =>
            {
                onConnection(context);
                return new object();
            });

            var schema = new Schema { Query = query };
            schema.RegisterType(truck);
            schema.RegisterType(vehicle);
            schema.Initialize();
            return schema;
        }

        private static ObjectGraphType Entity(string name, InterfaceGraphType vehicle, IGraphType ownerConnection)
        {
            var type = new ObjectGraphType { Name = name, IsTypeOf = _ => false };
            type.Field<StringGraphType>("rtId").Resolve(_ => null);
            type.Field<StringGraphType>("name").Metadata(Statics.AttributeGraphType, Attribute("Name"))
                .Resolve(_ => null);
            type.Field<StringGraphType>("computed").Resolve(_ => null);
            type.Field("owner", ownerConnection).Metadata(Statics.OriginCkId, "Test/Owner").Resolve(_ => null);
            type.AddResolvedInterface(vehicle);
            vehicle.AddPossibleType(type);
            return type;
        }

        private static ObjectGraphType Connection(string name, IGraphType itemType)
        {
            var pageInfo = new ObjectGraphType { Name = name + "PageInfo" };
            pageInfo.Field<BooleanGraphType>("hasNextPage").Resolve(_ => false);

            var edge = new ObjectGraphType { Name = name + "Edge" };
            edge.Field<StringGraphType>("cursor").Resolve(_ => null);
            edge.Field("node", itemType).Resolve(_ => null);

            var connection = new ObjectGraphType { Name = name };
            connection.Field<IntGraphType>("totalCount").Resolve(_ => 0);
            connection.Field("pageInfo", pageInfo).Resolve(_ => new object());
            connection.Field("unknownConnectionField", new StringGraphType()).Resolve(_ => null);
            connection.Field("items", new ListGraphType(itemType)).Resolve(_ => Array.Empty<object>());
            connection.Field("nodes", new ListGraphType(itemType)).Resolve(_ => Array.Empty<object>());
            connection.Field("edges", new ListGraphType(edge)).Resolve(_ => Array.Empty<object>());
            return connection;
        }

        private static CkTypeAttributeGraph Attribute(string name) =>
            new(new CkId<CkAttributeId>("Test/" + name), name, null, AttributeValueTypesDto.String, null, null, null,
                null, null, true, null);
    }
}
