using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.GraphQL.Queries;

/// <summary>
///     The <c>rows</c> of a persisted and of a transient simple query, and the generic <c>definitions</c> navigation,
///     answer a selection of <c>totalCount</c>, <c>pageInfo</c> and/or <c>__typename</c> without items from a
///     server-side count: no row and no association record is loaded, with and without <c>first</c>, and
///     <c>totalCount</c> and <c>pageInfo</c> equal the ones of the item selection for the same paging arguments. Only the
///     tenant repository is wrapped, to record which read reaches it.
/// </summary>
[Collection(PersistentQueryCollection.Name)]
public class RowsCountOnlyPageInfoTests
{
    private const string MeteringPointCkTypeId = "AssetRepositoryIntegrationTest/MeteringPoint";
    private const string FacilityCkTypeId = "AssetRepositoryIntegrationTest/OperatingFacility";
    private const string PageInfo = "pageInfo { hasNextPage hasPreviousPage startCursor endCursor }";

    private const string RowsCount = nameof(ITenantRepository.CountRtEntitiesGraphByTypeAsync);
    private const string RowsLoad = nameof(ITenantRepository.GetRtEntitiesGraphByTypeAsync);

    private readonly GraphQlTestFixture _fixture;

    public RowsCountOnlyPageInfoTests(GraphQlTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
    }

    private static readonly string[] Pagings =
    [
        "", "first: 3", "first: 1000", $"first: 3, after: \"{ConnectionUtils.OffsetToCursor(2)}\"",
        $"after: \"{ConnectionUtils.OffsetToCursor(0)}\""
    ];

    public static TheoryData<string, string> RowsCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var form in new[] { "Persisted", "Transient" })
        {
            foreach (var paging in Pagings)
            {
                data.Add(form, paging);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(RowsCases))]
    public async Task RowsWithoutItems_AreCountedOnTheServer_AndEqualTheItemSelection(string form, string paging)
    {
        await WithQueryAsync(form, async rowsOf =>
        {
            foreach (var selection in new[] { PageInfo, "totalCount " + PageInfo, "__typename", "totalCount" })
            {
                var countOnly = await ExecuteAsync(rowsOf(paging, selection));
                countOnly.Calls.Should().Equal([RowsCount], $"{form} rows({paging}) {{ {selection} }} load no row");

                if (selection == "__typename")
                {
                    continue;
                }

                var withItems = await ExecuteAsync(rowsOf(paging,
                    selection + " items { ... on RtSimpleQueryRow { rtId } }"));
                withItems.Calls.Should().Contain(RowsLoad);
                Connection(countOnly.Answer).ToString(Formatting.None).Should().Be(
                    Connection(withItems.Answer).Except("items").ToString(Formatting.None),
                    $"{form} rows({paging}) {{ {selection} }}");
            }
        });
    }

    [Fact]
    public async Task RowsPageInfoOfOnePage_HasANextPage()
    {
        // The data set has more than three metering points, so the comparison above covers a page with a next page.
        await WithQueryAsync("Persisted", async rowsOf =>
        {
            var countOnly = await ExecuteAsync(rowsOf("first: 3", PageInfo));
            ((bool)Connection(countOnly.Answer)["pageInfo"]!["hasNextPage"]!).Should().BeTrue();
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData("first: 1")]
    [InlineData("first: 1, after: \"YXJyYXljb25uZWN0aW9uOjA=\"")]
    public async Task DefinitionsWithoutItems_LoadNoAssociationRecord_AndEqualTheItemSelection(string paging)
    {
        var arguments = paging.Length == 0 ? "direction: INBOUND" : "direction: INBOUND, " + paging;
        string Query(string selection) => $$"""
            { runtime { runtimeEntities(ckId: "{{FacilityCkTypeId}}", first: 10) { items { rtId
                associations { definitions({{arguments}}) { {{selection}} } } } } } }
            """;

        foreach (var selection in new[] { PageInfo, "totalCount " + PageInfo, "__typename" })
        {
            var countOnly = await ExecuteAsync(Query(selection));
            countOnly.Calls.Should().OnlyContain(c => c == "GetRtAssociationsAsync(take: 0)",
                $"definitions({paging}) {{ {selection} }} loads no association record");
            countOnly.Calls.Should().NotBeEmpty();

            if (selection == "__typename")
            {
                continue;
            }

            var withItems = await ExecuteAsync(Query(selection + " items { ckAssociationRoleId }"));
            withItems.Calls.Should().NotContain("GetRtAssociationsAsync(take: 0)");
            var countOnlyPages = countOnly.Answer.SelectTokens("$..definitions").ToList();
            var itemPages = withItems.Answer.SelectTokens("$..definitions").Select(p => ((JObject)p).Except("items"))
                .ToList();
            countOnlyPages.Select(p => p.ToString(Formatting.None)).Should()
                .Equal(itemPages.Select(p => p.ToString(Formatting.None)), $"definitions({paging}) {{ {selection} }}");
            itemPages.Should().Contain(p => p["totalCount"] == null || (int)p["totalCount"]! > 1,
                "a facility with several metering points makes the comparison meaningful");
        }
    }

    private static JObject Connection(JObject answer) => (JObject)answer.SelectToken("$..rows")!;

    /// <summary>
    ///     Runs <paramref name="test" /> with a function that builds the rows query of a persisted (created and deleted
    ///     here) or of a transient simple query over the metering points.
    /// </summary>
    private async Task WithQueryAsync(string form, Func<Func<string, string, string>, Task> test)
    {
        if (form == "Transient")
        {
            await test((paging, selection) => $$"""
                { runtime { transientQuery { simple(ckId: "{{MeteringPointCkTypeId}}", columnPaths: ["meterReading"]) {
                    items { rows{{Arguments(paging)}} { {{selection}} } } } } } }
                """);
            return;
        }

        var create = await _fixture.ExecuteGraphQlAsync($$"""
            mutation { runtime { systemSimpleRtQuerys { create(entities: [{ name: "RowsCountOnly",
                queryCkTypeId: "{{MeteringPointCkTypeId}}", columns: ["meterReading"] }]) { rtId } } } }
            """);
        create.Errors.Should().BeNullOrEmpty(_fixture.SerializeGraphQl(create));
        var queryRtId = JObject.Parse(_fixture.SerializeGraphQl(create))
            .SelectToken("data.runtime.systemSimpleRtQuerys.create[0].rtId")!.Value<string>();
        try
        {
            await test((paging, selection) => $$"""
                { runtime { runtimeQuery(rtId: "{{queryRtId}}") { items { rows{{Arguments(paging)}} { {{selection}} } } } } }
                """);
        }
        finally
        {
            await _fixture.ExecuteGraphQlAsync($$"""
                mutation { runtime { systemSimpleRtQuerys { delete(rtIds: ["{{queryRtId}}"]) { deletedCount } } } }
                """);
        }
    }

    private static string Arguments(string paging) => paging.Length == 0 ? "" : $"({paging})";

    private async Task<(IReadOnlyList<string> Calls, JObject Answer)> ExecuteAsync(string query)
    {
        var calls = new ConcurrentQueue<string>();
        var result = await _fixture.ExecuteGraphQlAsync(query, configure: options =>
        {
            var userContext = (GraphQlUserContext)options.UserContext;
            options.UserContext = new GraphQlUserContext(userContext.User,
                RecordingTenantContext.Wrap(userContext.TenantContext, calls));
        });

        var answer = JObject.Parse(_fixture.SerializeGraphQl(result));
        result.Errors.Should().BeNullOrEmpty(answer.ToString());
        return (calls.ToList(), answer);
    }

    /// <summary>Forwards every call; <c>GetTenantRepository</c> returns the real repository in a recorder.</summary>
    public class RecordingTenantContext : DispatchProxy
    {
        private ITenantContext _target = null!;
        private ConcurrentQueue<string> _calls = null!;

        internal static ITenantContext Wrap(ITenantContext target, ConcurrentQueue<string> calls)
        {
            var proxy = Create<ITenantContext, RecordingTenantContext>();
            var recording = (RecordingTenantContext)(object)proxy;
            recording._target = target;
            recording._calls = calls;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var result = Unwrap(() => targetMethod!.Invoke(_target, args));
            return targetMethod!.Name == nameof(ITenantContext.GetTenantRepository) && result is ITenantRepository repository
                ? RecordingTenantRepository.Wrap(repository, _calls)
                : result;
        }
    }

    /// <summary>Forwards every call and records the row reads and the association-record reads (with their take).</summary>
    public class RecordingTenantRepository : DispatchProxy
    {
        private ITenantRepository _target = null!;
        private ConcurrentQueue<string> _calls = null!;

        internal static ITenantRepository Wrap(ITenantRepository target, ConcurrentQueue<string> calls)
        {
            var proxy = Create<ITenantRepository, RecordingTenantRepository>();
            var recording = (RecordingTenantRepository)(object)proxy;
            recording._target = target;
            recording._calls = calls;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name is RowsLoad or RowsCount)
            {
                _calls.Enqueue(targetMethod.Name);
            }
            else if (targetMethod.Name == nameof(ITenantRepository.GetRtAssociationsAsync) &&
                     args?.LastOrDefault() is RtAssociationExtendedQueryOptions options)
            {
                _calls.Enqueue($"{targetMethod.Name}(take: {options.Take?.ToString() ?? "null"})");
            }

            return Unwrap(() => targetMethod.Invoke(_target, args));
        }
    }

    private static object? Unwrap(Func<object?> call)
    {
        try
        {
            return call();
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }
}

internal static class JObjectExtensions
{
    /// <summary>A copy of the object without the given property.</summary>
    public static JObject Except(this JObject source, string property)
    {
        var copy = (JObject)source.DeepClone();
        copy.Remove(property);
        return copy;
    }
}
