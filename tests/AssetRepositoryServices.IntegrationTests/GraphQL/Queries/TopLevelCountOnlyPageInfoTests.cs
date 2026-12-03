using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.GraphQL.Queries;

/// <summary>
///     A top-level entity connection (<c>runtime.&lt;CkType&gt;</c>, <c>runtime.runtimeEntities</c>) that selects
///     <c>totalCount</c> and/or <c>pageInfo</c> and no items is answered by the server-side count
///     (<c>CountRtEntitiesByTypeAsync</c>), which loads no document - with and without <c>first</c> - and its
///     <c>pageInfo</c> equals the one of the item selection for the same paging arguments. Only the tenant repository is
///     wrapped, to record which read reaches it.
/// </summary>
[Collection(PersistentQueryCollection.Name)]
public class TopLevelCountOnlyPageInfoTests
{
    private const string CustomerCkTypeId = "AssetRepositoryIntegrationTest/Customer";
    private const string PageInfo = "pageInfo { hasNextPage hasPreviousPage startCursor endCursor }";

    private readonly GraphQlTestFixture _fixture;

    public TopLevelCountOnlyPageInfoTests(GraphQlTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
    }

    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (var form in new[] { "Typed", "Generic" })
        {
            data.Add(form, "");
            data.Add(form, "first: 1");
            data.Add(form, "first: 2");
            data.Add(form, $"first: 1, after: \"{ConnectionUtils.OffsetToCursor(0)}\"");
            data.Add(form, $"after: \"{ConnectionUtils.OffsetToCursor(0)}\"");
            data.Add(form, "first: 1000");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task PageInfoWithoutItems_IsCountedOnTheServer_AndEqualsThePageInfoOfTheItemSelection(string form,
        string paging)
    {
        foreach (var selection in new[] { PageInfo, "totalCount " + PageInfo })
        {
            var countOnly = await ExecuteAsync(form, paging, selection);
            var withItems = await ExecuteAsync(form, paging, selection + " items { rtId }");

            countOnly.Calls.Should().Equal([nameof(ITenantRepository.CountRtEntitiesByTypeAsync)],
                $"{form}({paging}) {{ {selection} }} loads no entity");
            withItems.Calls.Should().Contain(nameof(ITenantRepository.GetRtEntitiesByTypeAsync));
            countOnly.PageInfo.ToString(Formatting.None).Should()
                .Be(withItems.PageInfo.ToString(Formatting.None), $"{form}({paging}) {{ {selection} }}");
        }
    }

    /// <summary>
    ///     A selection of <c>__typename</c> alone needs no entity either: it takes the count path instead of loading
    ///     every entity of the type, which the query guard would not see (it treats a selection without items as
    ///     bounded).
    /// </summary>
    [Theory]
    [InlineData("Typed")]
    [InlineData("Generic")]
    public async Task TypeNameAlone_LoadsNoEntity(string form)
    {
        var typeNameOnly = await ExecuteAsync(form, "", "__typename");

        typeNameOnly.Calls.Should().Equal([nameof(ITenantRepository.CountRtEntitiesByTypeAsync)],
            $"{form} {{ __typename }} loads no entity");
    }

    /// <summary>
    ///     The key lookup (<c>rtIds</c>) of a top-level connection takes the count-only form as well: a selection of
    ///     <c>totalCount</c>, <c>pageInfo</c> or <c>__typename</c> alone asks the repository for take 0, which counts
    ///     the matching keys on the server and loads no document - also for more keys than the query guard's limit,
    ///     which the guard treats as bounded because no items are selected. <c>totalCount</c> and <c>pageInfo</c>
    ///     equal the ones of the item selection for the same paging arguments.
    /// </summary>
    [Theory]
    [InlineData("Typed", "")]
    [InlineData("Typed", "first: 1")]
    [InlineData("Generic", "")]
    [InlineData("Generic", "first: 1")]
    public async Task KeyLookupWithoutItems_ManyKeys_LoadsNoEntity_AndEqualsTheItemSelection(string form,
        string paging)
    {
        var existing = (await ExecuteConnectionAsync("Typed", "", "items { rtId }"))
            .Connection["items"]!.Select(item => (string)item["rtId"]!).ToList();
        existing.Should().HaveCountGreaterThan(1, "the data set needs several customers");
        // More keys than the query guard's default limit (1000); the unknown ones match nothing.
        var keys = existing
            .Concat(Enumerable.Range(0, 1500).Select(_ => OctoObjectId.GenerateNewId().ToString())).ToList();
        var rtIds = "rtIds: [" + string.Join(", ", keys.Select(key => $"\"{key}\"")) + "]";
        var arguments = paging.Length == 0 ? rtIds : rtIds + ", " + paging;

        foreach (var selection in new[] { "totalCount", PageInfo, "totalCount " + PageInfo, "__typename" })
        {
            var countOnly = await ExecuteConnectionAsync(form, arguments, selection);

            countOnly.Calls.Should().Equal([$"{nameof(ITenantRepository.GetRtEntitiesByIdAsync)}(take: 0)"],
                $"{form}(rtIds: [{keys.Count} keys]{(paging.Length == 0 ? "" : ", " + paging)}) {{ {selection} }} loads no entity");

            if (selection == "__typename")
            {
                continue;
            }

            var withItems = await ExecuteConnectionAsync(form, arguments, selection + " items { rtId }");
            withItems.Calls.Should().NotContain($"{nameof(ITenantRepository.GetRtEntitiesByIdAsync)}(take: 0)");
            countOnly.Connection["totalCount"]?.ToString(Formatting.None).Should()
                .Be(withItems.Connection["totalCount"]?.ToString(Formatting.None), $"{form}({paging}) {{ {selection} }}");
            countOnly.Connection["pageInfo"]?.ToString(Formatting.None).Should()
                .Be(withItems.Connection["pageInfo"]?.ToString(Formatting.None), $"{form}({paging}) {{ {selection} }}");
        }

        var total = await ExecuteConnectionAsync(form, arguments, "totalCount");
        ((int)total.Connection["totalCount"]!).Should().Be(existing.Count, "only the existing keys match");
    }

    [Fact]
    public async Task PageInfoOfOnePage_HasANextPage()
    {
        // The data set has more than one customer, so the comparison above is not one of empty pages only.
        var countOnly = await ExecuteAsync("Typed", "first: 1", PageInfo);

        ((bool)countOnly.PageInfo["hasNextPage"]!).Should().BeTrue();
    }

    private async Task<(IReadOnlyList<string> Calls, JToken PageInfo)> ExecuteAsync(string form, string paging,
        string selection)
    {
        var (calls, connection) = await ExecuteConnectionAsync(form, paging, selection);
        return (calls, connection["pageInfo"]!);
    }

    /// <summary>Runs the connection with the given arguments (paging, keys); returns the calls and the connection.</summary>
    private async Task<(IReadOnlyList<string> Calls, JToken Connection)> ExecuteConnectionAsync(string form,
        string paging, string selection)
    {
        var arguments = paging.Length == 0 ? "" : $"({paging})";
        var genericArguments = paging.Length == 0 ? "" : ", " + paging;
        var query = form switch
        {
            "Typed" => $$"""{ runtime { connection: assetRepositoryIntegrationTestCustomer{{arguments}} { {{selection}} } } }""",
            "Generic" =>
                $$"""{ runtime { connection: runtimeEntities(ckId: "{{CustomerCkTypeId}}"{{genericArguments}}) { {{selection}} } } }""",
            _ => throw new ArgumentOutOfRangeException(nameof(form), form, null)
        };

        var calls = new ConcurrentQueue<string>();
        var result = await _fixture.ExecuteGraphQlAsync(query, configure: options =>
        {
            var userContext = (GraphQlUserContext)options.UserContext;
            options.UserContext = new GraphQlUserContext(userContext.User,
                RecordingTenantContext.Wrap(userContext.TenantContext, calls));
        });

        var answer = JObject.Parse(_fixture.SerializeGraphQl(result));
        result.Errors.Should().BeNullOrEmpty(answer.ToString());
        return (calls.ToList(), answer.SelectToken("$..connection")!);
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

    /// <summary>Forwards every call to the real repository and records the name of every entity read by type.</summary>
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
            if (targetMethod!.Name is nameof(ITenantRepository.GetRtEntitiesByTypeAsync)
                or nameof(ITenantRepository.CountRtEntitiesByTypeAsync))
            {
                _calls.Enqueue(targetMethod.Name);
            }
            else if (targetMethod.Name == nameof(ITenantRepository.GetRtEntitiesByIdAsync))
            {
                // The key lookup: its last parameter is take; 0 is the repository's count-only form.
                _calls.Enqueue($"{targetMethod.Name}(take: {args![^1]?.ToString() ?? "null"})");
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
