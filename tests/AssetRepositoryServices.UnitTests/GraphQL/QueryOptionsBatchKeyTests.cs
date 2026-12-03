using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Xunit;

namespace AssetRepositoryServices.UnitTests.GraphQL;

/// <summary>
///     The batch key of the query options of a nested navigation is equal for equal content - every resolver
///     call builds its own options, and the navigations of all parents with the same arguments must share one batch
///     loader - and different for different content, so no navigation is ever answered with another one's arguments.
/// </summary>
public class QueryOptionsBatchKeyTests
{
    private static readonly OctoObjectId IdA = OctoObjectId.Parse("6a000000000000000000ab01");
    private static readonly OctoObjectId IdB = OctoObjectId.Parse("6a000000000000000000ab02");

    private static readonly string[] ShapeNames =
    [
        "Plain", "Sorted", "SortedTwice", "FieldFilterString", "FieldFilterNumber", "FieldFilterId", "CkTypeIdIn",
        "IncludeArchived", "TextSearch", "Aggregation", "SortedAndFiltered"
    ];

    public static TheoryData<string> Shapes() => new(ShapeNames);

    [Theory]
    [MemberData(nameof(Shapes))]
    public void EqualContent_GivesTheSameKey_ForSeparatelyBuiltOptions(string shape)
    {
        var first = QueryOptionsBatchKey.Create(Build(shape));
        var second = QueryOptionsBatchKey.Create(Build(shape));

        first.Should().Be(second);
        first.Should().NotStartWith("unbatched:", "the shapes the GraphQL resolvers build are batched");
    }

    [Fact]
    public void EveryShape_HasItsOwnKey()
    {
        var keys = ShapeNames.Select(shape => QueryOptionsBatchKey.Create(Build(shape))).ToList();

        keys.Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData("Name", SortOrders.Ascending, "Name", SortOrders.Descending)]
    [InlineData("Name", SortOrders.Ascending, "Code", SortOrders.Ascending)]
    public void DifferentSortOrders_GiveDifferentKeys(string pathA, SortOrders orderA, string pathB, SortOrders orderB)
    {
        QueryOptionsBatchKey.Create(RtEntityQueryOptions.Create().SortOrder(pathA, orderA))
            .Should().NotBe(QueryOptionsBatchKey.Create(RtEntityQueryOptions.Create().SortOrder(pathB, orderB)));
    }

    [Fact]
    public void DifferentFilterValues_OperatorsAndIds_GiveDifferentKeys()
    {
        var keys = new[]
        {
            RtEntityQueryOptions.Create().FieldFilter("Name", FieldFilterOperator.Equals, "a"),
            RtEntityQueryOptions.Create().FieldFilter("Name", FieldFilterOperator.Equals, "b"),
            RtEntityQueryOptions.Create().FieldFilter("Name", FieldFilterOperator.NotEquals, "a"),
            RtEntityQueryOptions.Create().FieldFilter("Name", FieldFilterOperator.Equals, 1),
            RtEntityQueryOptions.Create().FieldFilter("Name", FieldFilterOperator.Equals, 1L),
            RtEntityQueryOptions.Create().FieldFilter("rtId", FieldFilterOperator.Equals, IdA),
            RtEntityQueryOptions.Create().FieldFilter("rtId", FieldFilterOperator.Equals, IdB),
            RtEntityQueryOptions.Create().FieldFilter("ckTypeId", FieldFilterOperator.In,
                new[] { new RtCkId<CkTypeId>("Test/Car") }),
            RtEntityQueryOptions.Create().FieldFilter("ckTypeId", FieldFilterOperator.In,
                new[] { new RtCkId<CkTypeId>("Test/Truck") })
        }.Select(QueryOptionsBatchKey.Create).ToList();

        keys.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void DatesAMillisecondOrAKindApart_GiveDifferentKeys()
    {
        var at = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
        var keys = new object[]
            {
                at, at.AddMilliseconds(1), DateTime.SpecifyKind(at, DateTimeKind.Unspecified),
                new DateTimeOffset(at), new DateTimeOffset(at).AddMilliseconds(1)
            }
            .Select(value => QueryOptionsBatchKey.Create(
                RtEntityQueryOptions.Create().FieldFilter("Time", FieldFilterOperator.GreaterThan, value)))
            .ToList();

        keys.Should().OnlyHaveUniqueItems();
        QueryOptionsBatchKey.Create(RtEntityQueryOptions.Create().FieldFilter("Time", FieldFilterOperator.GreaterThan,
                at.AddMilliseconds(1)))
            .Should().Be(keys[1]);
    }

    [Fact]
    public void AStringValue_CannotForgeTheTextOfAnotherFilter()
    {
        var forged = RtEntityQueryOptions.Create().FieldFilter("Name", FieldFilterOperator.Equals, "a\";x=\"b");
        var plain = RtEntityQueryOptions.Create().FieldFilter("Name", FieldFilterOperator.Equals, "a");

        QueryOptionsBatchKey.Create(forged).Should().NotBe(QueryOptionsBatchKey.Create(plain));
        QueryOptionsBatchKey.Create(forged).Should().Be(QueryOptionsBatchKey.Create(
            RtEntityQueryOptions.Create().FieldFilter("Name", FieldFilterOperator.Equals, "a\";x=\"b")));
    }

    [Fact]
    public void AValueOfAForeignType_IsNeverBatched()
    {
        // A dictionary (or any type the key cannot write completely) makes the key unique per call: no batching for
        // that navigation, but never a shared loader for two different arguments.
        var options = RtEntityQueryOptions.Create()
            .FieldFilter("Name", FieldFilterOperator.Equals, new Dictionary<string, object> { ["a"] = 1 });

        var first = QueryOptionsBatchKey.Create(options);
        var second = QueryOptionsBatchKey.Create(options);

        first.Should().StartWith("unbatched:");
        first.Should().NotBe(second);
    }

    private static RtEntityQueryOptions Build(string shape) => shape switch
    {
        "Plain" => RtEntityQueryOptions.Create(),
        "Sorted" => RtEntityQueryOptions.Create().SortOrder("Name", SortOrders.Ascending),
        "SortedTwice" => RtEntityQueryOptions.Create().SortOrder("Name", SortOrders.Ascending)
            .SortOrder("rtId", SortOrders.Descending),
        "FieldFilterString" => RtEntityQueryOptions.Create().FieldFilter("Name", FieldFilterOperator.Like, "*a*"),
        "FieldFilterNumber" => RtEntityQueryOptions.Create().FieldFilter("Count", FieldFilterOperator.GreaterThan, 3),
        "FieldFilterId" => RtEntityQueryOptions.Create().FieldFilter("rtId", FieldFilterOperator.Equals, IdA),
        "CkTypeIdIn" => RtEntityQueryOptions.Create().FieldFilter("ckTypeId", FieldFilterOperator.In,
            new[] { new RtCkId<CkTypeId>("Test/Car"), new RtCkId<CkTypeId>("Test/Truck") }),
        "IncludeArchived" => RtEntityQueryOptions.Create().Global(true),
        "TextSearch" => RtEntityQueryOptions.Create().TextSearch("needle"),
        "Aggregation" => AggregationOptions(),
        "SortedAndFiltered" => RtEntityQueryOptions.Create().SortOrder("Name", SortOrders.Descending)
            .FieldFilter("Name", FieldFilterOperator.NotEquals, "x"),
        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null)
    };

    private static RtEntityQueryOptions AggregationOptions()
    {
        var options = RtEntityQueryOptions.Create();
        options.AggregateResult().CountAttributePaths("Name");
        return options;
    }
}
