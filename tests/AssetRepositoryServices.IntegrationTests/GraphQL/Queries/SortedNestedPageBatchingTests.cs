using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.GraphQL.Queries;

/// <summary>
///     AB#10285: a nested connection page with <c>sortOrder</c> (or a <c>fieldFilter</c>) costs the same number of
///     MongoDB commands for a batch of 2 and of 8 parent entities, like the page without them. The DataLoader key of the
///     navigation used <c>RtEntityQueryOptions.GetHashCode()</c>, which hashes the sort and filter lists by reference, so
///     every parent got a batch loader of its own (one round trip per origin). The pages themselves are unchanged: each
///     parent's page in the batch equals the page of the same navigation queried for that parent alone.
/// </summary>
/// <remarks>
///     Sample data: ten metering points, each the child (System/ParentChild) of one of five operating facilities, two
///     per facility. The command count runs over the metering points (up to eight origins, each with its facility as
///     target); the page comparison over the facilities (two children each, so the sort order shows).
/// </remarks>
[Collection(PersistentQueryCollection.Name)]
public class SortedNestedPageBatchingTests
{
    private const string MeteringPointCkTypeId = "AssetRepositoryIntegrationTest/MeteringPoint";
    private const string FacilityCkTypeId = "AssetRepositoryIntegrationTest/OperatingFacility";

    private readonly GraphQlTestFixture _fixture;

    public SortedNestedPageBatchingTests(GraphQlTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
    }

    private static readonly string[] Forms = ["GenericOfTypedEntity", "GenericTargets"];

    public static TheoryData<string, string> CommandCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var form in Forms)
        {
            data.Add(form, "");
            data.Add(form, "sortOrder: [{ attributePath: \"name\", sortOrder: DESCENDING }]");
            data.Add(form,
                "sortOrder: [{ attributePath: \"name\", sortOrder: ASCENDING }, { attributePath: \"rtId\", sortOrder: ASCENDING }]");
            data.Add(form, "fieldFilter: [{ attributePath: \"name\", operator: NOT_EQUALS, comparisonValue: \"x\" }]");
        }

        return data;
    }

    public static TheoryData<string, string> PageCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var form in Forms)
        {
            data.Add(form, "");
            data.Add(form, "sortOrder: [{ attributePath: \"meterReading\", sortOrder: DESCENDING }]");
            data.Add(form, "sortOrder: [{ attributePath: \"meterReading\", sortOrder: ASCENDING }], first: 1");
            data.Add(form, "fieldFilter: [{ attributePath: \"meterReading\", operator: GREATER_THAN, comparisonValue: -1 }]");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CommandCases))]
    public async Task ANestedPage_CostsTheSameCommands_ForTwoOrEightOrigins(string form, string options)
    {
        // Each metering point pages its parent facility (outbound).
        var navigation = Navigation("OUTBOUND", FacilityCkTypeId, options);

        var small = await ExecuteAsync(form, MeteringPointCkTypeId, "first: 2", navigation);
        var large = await ExecuteAsync(form, MeteringPointCkTypeId, "first: 8", navigation);

        small.Pages.Should().HaveCount(2);
        large.Pages.Should().HaveCount(8, "the sample data has ten metering points");
        large.Pages.Values.Should().OnlyContain(p => p["totalCount"]!.Value<int>() == 1, "each has one facility");
        small.Commands.Should().BeGreaterThan(0, "the command monitoring of the request scope is active");
        large.Commands.Should().Be(small.Commands, $"{form}({options}) is one batch for all origins");
    }

    [Theory]
    [MemberData(nameof(PageCases))]
    public async Task EachPageOfTheBatch_EqualsThePageOfThatOriginAlone(string form, string options)
    {
        // Each facility pages its metering points (inbound).
        var navigation = Navigation("INBOUND", MeteringPointCkTypeId, options);

        var batch = await ExecuteAsync(form, FacilityCkTypeId, "first: 10", navigation);

        batch.Pages.Should().HaveCountGreaterThanOrEqualTo(4);
        batch.Pages.Values.Should().Contain(p => p["totalCount"]!.Value<int>() > 1,
            "an origin with more than one target makes the sort order visible");
        foreach (var (rtId, page) in batch.Pages)
        {
            var alone = await ExecuteAsync(form, FacilityCkTypeId, $"rtId: \"{rtId}\"", navigation);

            alone.Pages[rtId].ToString(Formatting.None).Should().Be(page.ToString(Formatting.None),
                $"{form}({options}) for {rtId}");
        }
    }

    private static string Navigation(string direction, string targetCkTypeId, string options)
    {
        var paging = options.Contains("first:", StringComparison.Ordinal) ? "" : ", first: 2";
        return $"roleId: \"System/ParentChild\", direction: {direction}, ckId: \"{targetCkTypeId}\"{paging}" +
               (options.Length == 0 ? "" : ", " + options);
    }

    private async Task<(int Commands, IReadOnlyDictionary<string, JToken> Pages)> ExecuteAsync(string form,
        string originCkTypeId, string originArguments, string navigation)
    {
        const string page = "totalCount pageInfo { hasNextPage endCursor } items { rtId }";
        var typedField = originCkTypeId == FacilityCkTypeId
            ? "assetRepositoryIntegrationTestOperatingFacility"
            : "assetRepositoryIntegrationTestMeteringPoint";
        var query = form switch
        {
            "GenericOfTypedEntity" => $$"""
                { runtime { {{typedField}}({{originArguments}}) { items { rtId
                    nested: associations({{navigation}}) { {{page}} } } } } }
                """,
            "GenericTargets" => $$"""
                { runtime { runtimeEntities(ckId: "{{originCkTypeId}}", {{originArguments}}) { items { rtId
                    associations { nested: targets({{navigation}}) { {{page}} } } } } } }
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(form), form, null)
        };

        int commands;
        global::GraphQL.ExecutionResult result;
        using (MongoRequestScope.Begin(out var stats))
        {
            result = await _fixture.ExecuteGraphQlAsync(query);
            commands = stats.CommandCount;
        }

        var answer = JObject.Parse(_fixture.SerializeGraphQl(result));
        result.Errors.Should().BeNullOrEmpty(answer.ToString());
        var pages = answer.SelectTokens("$..items[?(@.rtId)]")
            .Where(entity => entity.SelectToken("$..nested") != null)
            .ToDictionary(entity => (string)entity["rtId"]!, entity => entity.SelectToken("$..nested")!);
        return (commands, pages);
    }
}
