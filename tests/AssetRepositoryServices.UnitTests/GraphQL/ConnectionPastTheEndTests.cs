using FakeItEasy;
using FluentAssertions;
using global::GraphQL.Builders;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Xunit;

namespace AssetRepositoryServices.UnitTests.GraphQL;

/// <summary>
///     AB#10753: a list pages the nested association connections of its items with one <c>after</c> cursor shared by
///     every parent, so a parent with fewer items than the cursor is asked for a page past its end. That nested page is
///     empty - its total, no cursors, neither a previous nor a next page - instead of <c>INCOMPLETE_SLICE</c>
///     (<see cref="ConnectionUtils.ToNestedOctoConnection{TSource,TParent}" />). A top-level page past the end still
///     fails with <c>INCOMPLETE_SLICE</c> (the list views reset to page 1 on it), and a slice that misses items inside
///     the total fails in both.
/// </summary>
public class ConnectionPastTheEndTests
{
    public static TheoryData<int, int, int> PastTheEnd()
    {
        // total, first, after offset (the cursor's offset; the page starts one later)
        var data = new TheoryData<int, int, int>();
        for (var total = 0; total <= 4; total++)
        for (var afterOffset = Math.Max(total - 1, 0); afterOffset <= total + 3; afterOffset++)
        {
            data.Add(total, 3, afterOffset);
            data.Add(total, 1, afterOffset);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(PastTheEnd))]
    public void NestedPage_PastTheEndOfASmallerParent_IsAnEmptyPageWithItsTotal(int total, int first, int afterOffset)
    {
        var context = Context(first, ConnectionUtils.OffsetToCursor(afterOffset));

        var connection =
            ConnectionUtils.ToNestedOctoConnection(new List<string>(), context, context.GetOffset()!.Value, total);

        AssertEmptyPage(connection, total);
    }

    [Theory]
    [MemberData(nameof(PastTheEnd))]
    public void NestedPage_PastTheEnd_EqualsTheCountOnlyPage(int total, int first, int afterOffset)
    {
        // The selection of totalCount/pageInfo without items answers the same page from the total alone.
        var context = Context(first, ConnectionUtils.OffsetToCursor(afterOffset));

        var items = ConnectionUtils.ToNestedOctoConnection(new List<string>(), context, context.GetOffset()!.Value,
            total);
        var countOnly = ConnectionUtils.ToCountOnlyOctoConnection<string, object>(context, total);

        items.TotalCount.Should().Be(countOnly.TotalCount);
        items.PageInfo.Should().BeEquivalentTo(countOnly.PageInfo);
    }

    [Fact]
    public void NestedPage_OfALargerParent_WithTheSameCursor_IsUnchanged()
    {
        // The parent with 24 associations of the bug's repro: cursor 2 (offset 3), first 3 -> items 3..5.
        var context = Context(3, ConnectionUtils.OffsetToCursor(2));
        var slice = new List<string> { "item3", "item4", "item5" };

        var nested = ConnectionUtils.ToNestedOctoConnection(slice, context, 3, 24);
        var topLevel = ConnectionUtils.ToOctoConnection(slice, context, 3, 24);

        nested.TotalCount.Should().Be(24);
        nested.Edges!.Select(e => e.Node).Should().Equal("item3", "item4", "item5");
        nested.Edges!.Select(e => e.Cursor).Should().Equal(ConnectionUtils.OffsetToCursor(3),
            ConnectionUtils.OffsetToCursor(4), ConnectionUtils.OffsetToCursor(5));
        nested.PageInfo!.HasNextPage.Should().BeTrue();
        nested.PageInfo.HasPreviousPage.Should().BeTrue();
        nested.Should().BeEquivalentTo(topLevel);
    }

    [Fact]
    public void NestedPage_WithoutACursor_IsUnchanged()
    {
        var context = Context(2, null);
        var slice = new List<string> { "item0", "item1" };

        var nested = ConnectionUtils.ToNestedOctoConnection(slice, context, 0, 5);

        nested.Should().BeEquivalentTo(ConnectionUtils.ToOctoConnection(slice, context, 0, 5));
        nested.PageInfo!.HasNextPage.Should().BeTrue();
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    [InlineData(2, 5)]
    public void TopLevelPage_PastTheEnd_StillFailsWithIncompleteSlice(int total, int afterOffset)
    {
        // The documented out-of-range signal of the top-level connections (CkQuery, runtimeEntities, rows, stream
        // data rows): list views reset to page 1 on INCOMPLETE_SLICE (AB#4689, AB#8801, AB#8804).
        var context = Context(3, ConnectionUtils.OffsetToCursor(afterOffset));

        var act = () => ConnectionUtils.ToOctoConnection(new List<string>(), context, context.GetOffset()!.Value,
            total);

        act.Should().Throw<IncompleteSliceException>();
    }

    [Fact]
    public void NestedSlice_WithAGapInsideTheTotal_StillFailsTheSliceCheck()
    {
        // Cursor 1 (page from offset 2), 10 items, first 3: an empty slice from offset 2 is a real gap.
        var context = Context(3, ConnectionUtils.OffsetToCursor(1));

        var act = () => ConnectionUtils.ToNestedOctoConnection(new List<string>(), context, 2, 10);

        act.Should().Throw<IncompleteSliceException>();
    }

    [Fact]
    public void NestedSlice_ThatMissesItemsOfThePage_StillFailsTheSliceCheck()
    {
        // No cursor, 5 items, first 3: a slice without items does not cover the page [0, 2].
        var context = Context(3, null);

        var act = () => ConnectionUtils.ToNestedOctoConnection(new List<string>(), context, 0, 5);

        act.Should().Throw<IncompleteSliceException>();
    }

    [Fact]
    public void NestedSlice_ThatStartsAfterThePage_StillFailsTheSliceCheck()
    {
        // Cursor 0 (page from offset 1), 5 items, first 2: a slice of one item from offset 2 misses item 1.
        var context = Context(2, ConnectionUtils.OffsetToCursor(0));

        var act = () => ConnectionUtils.ToNestedOctoConnection(new List<string> { "item2" }, context, 2, 5);

        act.Should().Throw<IncompleteSliceException>();
    }

    private static void AssertEmptyPage(OctoConnection<string> connection, int total)
    {
        connection.Edges.Should().BeEmpty();
        connection.TotalCount.Should().Be(total);
        connection.PageInfo!.HasNextPage.Should().BeFalse();
        connection.PageInfo.HasPreviousPage.Should().BeFalse();
        connection.PageInfo.StartCursor.Should().BeNull();
        connection.PageInfo.EndCursor.Should().BeNull();
    }

    private static IResolveConnectionContext<object> Context(int? first, string? after)
    {
        var context = A.Fake<IResolveConnectionContext<object>>();
        A.CallTo(() => context.First).Returns(first);
        A.CallTo(() => context.After).Returns(after);
        A.CallTo(() => context.Last).Returns(null);
        A.CallTo(() => context.Before).Returns(null);
        return context;
    }
}
