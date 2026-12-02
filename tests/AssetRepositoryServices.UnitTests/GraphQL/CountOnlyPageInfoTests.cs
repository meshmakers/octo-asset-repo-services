using FakeItEasy;
using FluentAssertions;
using global::GraphQL.Builders;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Xunit;

namespace AssetRepositoryServices.UnitTests.GraphQL;

/// <summary>
///     A nested association connection that selects <c>pageInfo</c> without items is answered from the total
///     alone (<see cref="ConnectionUtils.ToCountOnlyOctoConnection{TSource, TParent}" />). Its <c>pageInfo</c> must be the
///     one the item path reports for the same paging arguments: the item resolvers load at most <c>first</c> items from
///     the <c>after</c> offset and build the connection with <c>ConnectionUtils.ToOctoConnection</c> over that slice.
///     Every combination of total, <c>first</c>, <c>after</c>, <c>last</c> and <c>before</c> below is compared.
/// </summary>
public class CountOnlyPageInfoTests
{
    private static readonly int?[] Firsts = [null, 1, 2, 3, 10];
    private static readonly int?[] Lasts = [null, 1, 2];
    private static readonly int?[] CursorOffsets = [null, 0, 1, 3, 7];

    [Fact]
    public void PageInfo_OfTheCountOnlyConnection_EqualsThePageInfoOfTheItemPath()
    {
        var compared = 0;
        var withNextPage = 0;
        var withPreviousPage = 0;
        for (var total = 0; total <= 6; total++)
        {
            foreach (var first in Firsts)
            foreach (var afterOffset in CursorOffsets)
            foreach (var last in Lasts)
            foreach (var beforeOffset in CursorOffsets)
            {
                if (afterOffset != null && first == null)
                {
                    // The item path refuses an offset without a page size (PagingNeeded); nothing to compare.
                    continue;
                }

                var context = Context(first, Cursor(afterOffset), last, Cursor(beforeOffset));
                var itemPageInfo = ItemPathPageInfo(context, total);
                if (itemPageInfo == null)
                {
                    continue;
                }

                var countOnly = ConnectionUtils.ToCountOnlyOctoConnection<string, object>(context, total);

                var because = $"total {total}, first {first}, after {afterOffset}, last {last}, before {beforeOffset}";
                countOnly.Edges.Should().BeEmpty(because);
                countOnly.TotalCount.Should().Be(total, because);
                countOnly.PageInfo.Should().BeEquivalentTo(itemPageInfo, because);
                compared++;
                withNextPage += itemPageInfo.HasNextPage ? 1 : 0;
                withPreviousPage += itemPageInfo.HasPreviousPage ? 1 : 0;
            }
        }

        // The comparison covers pages with and without a next and a previous page.
        compared.Should().BeGreaterThan(500);
        withNextPage.Should().BeGreaterThan(0);
        withPreviousPage.Should().BeGreaterThan(0);
    }

    [Fact]
    public void PageInfo_OfAFirstPageOfALargerTotal_HasANextPageAndOffsetCursors()
    {
        var pageInfo = ConnectionUtils.ToCountOnlyOctoConnection<string, object>(Context(2, null, null, null), 5)
            .PageInfo!;

        pageInfo.HasNextPage.Should().BeTrue();
        pageInfo.HasPreviousPage.Should().BeFalse();
        pageInfo.StartCursor.Should().Be(ConnectionUtils.OffsetToCursor(0));
        pageInfo.EndCursor.Should().Be(ConnectionUtils.OffsetToCursor(1));
    }

    [Fact]
    public void PageInfo_OfAnEmptyAssociation_HasNoCursorsAndNoPages()
    {
        var pageInfo = ConnectionUtils.ToCountOnlyOctoConnection<string, object>(Context(10, null, null, null), 0)
            .PageInfo!;

        pageInfo.HasNextPage.Should().BeFalse();
        pageInfo.HasPreviousPage.Should().BeFalse();
        pageInfo.StartCursor.Should().BeNull();
        pageInfo.EndCursor.Should().BeNull();
    }

    /// <summary>
    ///     The pageInfo of the item path: the page the repository returns for <c>skip</c> = the <c>after</c> offset and
    ///     <c>take</c> = <c>first</c> (all remaining items without <c>first</c>), built as the nested resolvers build it.
    ///     Null when the item path itself refuses the arguments (its slice does not cover the requested range).
    /// </summary>
    private static global::GraphQL.Types.Relay.DataObjects.PageInfo? ItemPathPageInfo(
        IResolveConnectionContext<object> context, int total)
    {
        var offset = context.GetOffset();
        var skip = offset.GetValueOrDefault(0);
        var take = context.First ?? int.MaxValue;
        var page = Enumerable.Range(0, total).Skip(skip).Take(take).Select(i => $"item{i}").ToList();
        try
        {
            return ConnectionUtils.ToOctoConnection(page, context, total > 0 ? skip : 0, total).PageInfo;
        }
        catch (IncompleteSliceException)
        {
            return null;
        }
    }

    private static string? Cursor(int? offset) => offset == null ? null : ConnectionUtils.OffsetToCursor(offset.Value);

    private static IResolveConnectionContext<object> Context(int? first, string? after, int? last, string? before)
    {
        var context = A.Fake<IResolveConnectionContext<object>>();
        A.CallTo(() => context.First).Returns(first);
        A.CallTo(() => context.After).Returns(after);
        A.CallTo(() => context.Last).Returns(last);
        A.CallTo(() => context.Before).Returns(before);
        return context;
    }
}
