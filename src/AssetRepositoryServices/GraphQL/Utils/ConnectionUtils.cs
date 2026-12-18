using GraphQL.Builders;
using GraphQL.Types.Relay.DataObjects;
using Meshmakers.Common.Shared;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;

internal static class ConnectionUtils
{
    private const string Prefix = "arrayconnection";

    /// <summary>
    ///     The connection of a selection of <c>totalCount</c> and/or <c>pageInfo</c> alone: no edges (the page the
    ///     paging arguments describe is deliberately not loaded), the total and the <c>pageInfo</c> the item path
    ///     reports for the same arguments - see <see cref="PageInfoOfUnloadedPage" />.
    /// </summary>
    public static OctoConnection<TSource> ToCountOnlyOctoConnection<TSource, TParent>(
        IResolveConnectionContext<TParent> context, long totalCount)
    {
        var total = (int)Math.Min(totalCount, int.MaxValue);

        // The page the item path would have loaded: from the 'after' offset (0 without a total, as the item
        // resolvers pass it), at most 'first' items, never beyond the total.
        var pageStart = total > 0 ? context.GetOffset().GetValueOrDefault(0) : 0;
        var pageSize = Math.Max(0, total - pageStart);
        if (context.First is { } first)
        {
            pageSize = Math.Min(pageSize, first);
        }

        return new OctoConnection<TSource>
        {
            Edges = new List<Edge<TSource>>(),
            TotalCount = total,
            PageInfo = PageInfoOfUnloadedPage(total, pageStart, pageSize, context.First, context.After, context.Last,
                context.Before)
        };
    }

    /// <summary>
    ///     The <c>pageInfo</c> of a page of <paramref name="pageSize" /> items from <paramref name="pageStart" /> that is
    ///     not loaded: the same arithmetic as <see cref="ArraySliceMetrics{TSource}" /> applies to a loaded slice of that
    ///     size, and the cursors are the offsets the edges would carry (<see cref="OffsetToCursor" />). An empty edge
    ///     range has no cursors and neither a previous nor a next page.
    /// </summary>
    internal static PageInfo PageInfoOfUnloadedPage(int totalCount, int pageStart, int pageSize, int? first,
        string? after, int? last, string? before)
    {
        var range = RelayPagination.CalculateEdgeRange(totalCount, first, after, last, before);
        var pageEnd = pageStart + pageSize - 1;
        var startOffset = Math.Max(range.StartOffset, pageStart);
        var endOffset = Math.Max(startOffset - 1, Math.Min(range.EndOffset, pageEnd));
        var isEmpty = endOffset < startOffset;

        return new PageInfo
        {
            StartCursor = isEmpty ? null : OffsetToCursor(startOffset),
            EndCursor = isEmpty ? null : OffsetToCursor(endOffset),
            HasPreviousPage = !isEmpty && startOffset > 0,
            HasNextPage = !isEmpty && endOffset < totalCount - 1
        };
    }

    public static OctoConnection<TSource> ToOctoConnection<TSource, TParent>(
        IEnumerable<TSource> items,
        IResolveConnectionContext<TParent> context,
        AggregationResult? aggregationResult = null,
        IEnumerable<FieldAggregationResult>? fieldAggregationResults = null,
        bool strictCheck = true
    )
    {
        var list = items.ToList();
        return ToOctoConnection(list, context, 0, list.Count, aggregationResult, fieldAggregationResults, strictCheck);
    }

    public static OctoConnection<TSource> ToOctoConnection<TSource, TParent>(
        IEnumerable<TSource> slice,
        IResolveConnectionContext<TParent> context,
        int sliceStartIndex,
        int totalCount,
        AggregationResult? aggregationResult = null,
        IEnumerable<FieldAggregationResult>? fieldAggregationResults = null,
        bool strictCheck = true
    )
    {
        var sliceList = slice as IList<TSource> ?? slice.ToList();

        var metrics = ArraySliceMetrics.Create(
            sliceList,
            context,
            sliceStartIndex,
            totalCount,
            strictCheck
        );

        var edges = metrics.Slice.Select((item, i) => new Edge<TSource>
            {
                Node = item,
                Cursor = OffsetToCursor(metrics.StartOffset + i)
            })
            .ToList();

        var firstEdge = edges.FirstOrDefault();
        var lastEdge = edges.LastOrDefault();

        return new OctoConnection<TSource>
        {
            Aggregation = aggregationResult,
            FieldAggregations = fieldAggregationResults,
            Edges = edges,
            TotalCount = totalCount,
            PageInfo = new PageInfo
            {
                StartCursor = firstEdge?.Cursor,
                EndCursor = lastEdge?.Cursor,
                HasPreviousPage = metrics.HasPrevious,
                HasNextPage = metrics.HasNext
            }
        };
    }

    /// <summary>
    ///     The connection of one parent's page of a nested association connection (navigations, generic
    ///     <c>targets</c> and <c>definitions</c>). A list pages these connections with one <c>after</c> cursor shared by
    ///     every parent, so a parent with fewer items than the cursor is asked for a page past its end; the repository
    ///     returns no item for it. That page is empty - no edges, the parent's <paramref name="totalCount" />, no cursors,
    ///     neither a previous nor a next page, as for a parent without items and as the count-only form answers - instead
    ///     of failing the slice check (<c>INCOMPLETE_SLICE</c>), which would null the connection of that parent.
    ///     Everything else is <see cref="ToOctoConnection{TSource,TParent}(IEnumerable{TSource},IResolveConnectionContext{TParent},int,int,AggregationResult?,IEnumerable{FieldAggregationResult}?,bool)" />:
    ///     a slice that misses items inside the total still fails. Top-level connections keep <c>INCOMPLETE_SLICE</c> for
    ///     a page out of range; list views reset to page 1 on it.
    /// </summary>
    /// <param name="slice">The items the repository returned for the page.</param>
    /// <param name="context">The connection context with the paging arguments.</param>
    /// <param name="pageStart">The offset the page was loaded from (the <c>after</c> offset, 0 without it).</param>
    /// <param name="totalCount">The parent's total.</param>
    /// <param name="aggregationResult">The aggregation of the parent's page, null when none was asked for.</param>
    /// <param name="fieldAggregationResults">The groups of the parent's page, null when none were asked for.</param>
    public static OctoConnection<TSource> ToNestedOctoConnection<TSource, TParent>(
        IEnumerable<TSource> slice,
        IResolveConnectionContext<TParent> context,
        int pageStart,
        int totalCount,
        AggregationResult? aggregationResult = null,
        IEnumerable<FieldAggregationResult>? fieldAggregationResults = null)
    {
        var sliceList = slice as IList<TSource> ?? slice.ToList();
        if (sliceList.Count == 0 && pageStart >= totalCount)
        {
            return new OctoConnection<TSource>
            {
                Aggregation = aggregationResult,
                FieldAggregations = fieldAggregationResults,
                Edges = new List<Edge<TSource>>(),
                TotalCount = totalCount,
                PageInfo = new PageInfo
                {
                    StartCursor = null,
                    EndCursor = null,
                    HasPreviousPage = false,
                    HasNextPage = false
                }
            };
        }

        return ToOctoConnection(sliceList, context, totalCount > 0 ? pageStart : 0, totalCount,
            aggregationResult, fieldAggregationResults);
    }

    public static Connection<TSource> ToConnection<TSource, TParent>(
        IEnumerable<TSource> items,
        IResolveConnectionContext<TParent> context,
        bool strictCheck = true
    )
    {
        var list = items.ToList();
        return ToConnection(list, context, 0, list.Count, strictCheck);
    }

    public static Connection<TSource> ToConnection<TSource, TParent>(
        IEnumerable<TSource> slice,
        IResolveConnectionContext<TParent> context,
        int sliceStartIndex,
        int totalCount,
        bool strictCheck = true
    )
    {
        var sliceList = slice as IList<TSource> ?? slice.ToList();

        var metrics = ArraySliceMetrics.Create(
            sliceList,
            context,
            sliceStartIndex,
            totalCount,
            strictCheck
        );

        var edges = metrics.Slice.Select((item, i) => new Edge<TSource>
            {
                Node = item,
                Cursor = OffsetToCursor(metrics.StartOffset + i)
            })
            .ToList();

        var firstEdge = edges.FirstOrDefault();
        var lastEdge = edges.LastOrDefault();

        return new Connection<TSource>
        {
            Edges = edges,
            TotalCount = totalCount,
            PageInfo = new PageInfo
            {
                StartCursor = firstEdge?.Cursor,
                EndCursor = lastEdge?.Cursor,
                HasPreviousPage = metrics.HasPrevious,
                HasNextPage = metrics.HasNext
            }
        };
    }

    public static string? CursorForObjectInConnection<T>(
        IEnumerable<T> slice,
        T item
    )
    {
        var idx = slice.ToList().IndexOf(item);

        return idx == -1 ? null : OffsetToCursor(idx);
    }

    public static int CursorToOffset(string cursor)
    {
        return int.Parse(cursor.DecodeBase64().Substring(Prefix.Length + 1)
        );
    }

    public static string OffsetToCursor(int offset)
    {
        return $"{Prefix}:{offset}".EncodeBase64();
    }

    public static int OffsetOrDefault(string? cursor, int defaultOffset)
    {
        if (cursor == null)
        {
            return defaultOffset;
        }

        try
        {
            return CursorToOffset(cursor);
        }
        catch
        {
            return defaultOffset;
        }
    }

    /// <summary>
    ///     AB#8896: the total of a page result that always covers the returned page. The engine counts the matching
    ///     entities in a read of its own after the page (no <c>$facet</c> snapshot any more), so entities deleted in
    ///     between can report a total below <paramref name="offset" /> + <paramref name="pageItemCount" />; the
    ///     connection would then drop edges or fail its slice check. Without a count the engine reports exactly that
    ///     lower bound, so the value is unchanged there.
    /// </summary>
    public static int TotalCoveringThePage(long reportedTotal, int offset, int pageItemCount)
    {
        var pageEnd = pageItemCount == 0 ? 0 : (long)offset + pageItemCount;
        return (int)Math.Min(Math.Max(reportedTotal, pageEnd), int.MaxValue);
    }
}