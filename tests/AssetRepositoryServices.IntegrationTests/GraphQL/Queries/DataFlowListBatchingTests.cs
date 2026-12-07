using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.GraphQL.Queries;

/// <summary>
///     The nested connections of the Refinery Studio data flow list cost a number of MongoDB commands that does not grow
///     with the number of pipelines (origins): <c>executedBy</c> (unsorted), <c>statisticsForPipeline(first: 1)</c> and
///     <c>executedPipeline(first: 20, sortOrder)</c>, each with <c>ckTypeIds</c> as the Studio sends them. Every one of
///     these fields sets <c>ckTypeIds</c> (one also <c>sortOrder</c>); while the DataLoader key hashed those lists by
///     reference, every pipeline got a batch loader of its own, so a data flow of 1000 pipelines sent thousands of
///     commands in one request and filled the MongoDB driver's wait queue.
/// </summary>
/// <remarks>
///     Data: <see cref="DataFlowListFixture" />. Commands are counted with <see cref="MongoRequestScope" />, never timed.
/// </remarks>
[Collection(DataFlowListCollection.Name)]
public class DataFlowListBatchingTests
{
    private const string ExecutedBy = """
        executedBy(ckTypeIds: ["System.Communication/Adapter"]) {
          items { ... on SystemCommunicationAdapter { rtId lifecycleMode lifecycleState } } }
        """;

    private const string StatisticsForPipeline = """
        statisticsForPipeline(ckTypeIds: ["System.Communication/PipelineStatistics"], first: 1) {
          items { ... on SystemCommunicationPipelineStatistics { rtId lastHourSuccessCount
            hourlyBuckets { hourStartAt successCount failureCount durationCount } } } }
        """;

    private const string ExecutedPipeline = """
        executedPipeline(ckTypeIds: ["System.Communication/PipelineExecution"], first: 20,
            sortOrder: [{ attributePath: "startedAt", sortOrder: DESCENDING }]) {
          items { ... on SystemCommunicationPipelineExecution { rtId startedAt status durationMs } } }
        """;

    private static readonly IReadOnlyDictionary<string, string> FieldShapes = new Dictionary<string, string>
    {
        [nameof(ExecutedBy)] = ExecutedBy,
        [nameof(StatisticsForPipeline)] = StatisticsForPipeline,
        [nameof(ExecutedPipeline)] = ExecutedPipeline
    };

    // The pipeline part of the Studio list query (getSystemCommunicationDataFlows.graphql).
    private const string PipelineSelection = $$"""
        rtId ckTypeId name description deploymentState statusMessage enabled isDebuggingEnabled
        {{ExecutedBy}}
        {{StatisticsForPipeline}}
        {{ExecutedPipeline}}
        """;

    private readonly DataFlowListFixture _fixture;

    public DataFlowListBatchingTests(DataFlowListFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
    }

    public static TheoryData<string> Shapes() => [nameof(ExecutedBy), nameof(StatisticsForPipeline), nameof(ExecutedPipeline)];

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task ANestedFieldOfThePipelines_CostsTheSameCommands_ForTwoOrEightPipelines(string shape)
    {
        var small = await ExecuteAsync($$"""
            { runtime { systemCommunicationPipeline(first: 2) { items { rtId {{FieldShapes[shape]}} } } } }
            """);
        var large = await ExecuteAsync($$"""
            { runtime { systemCommunicationPipeline(first: 8) { items { rtId {{FieldShapes[shape]}} } } } }
            """);

        small.Answer.SelectTokens("$.data.runtime.systemCommunicationPipeline.items[*]").Should().HaveCount(2);
        large.Answer.SelectTokens("$.data.runtime.systemCommunicationPipeline.items[*]").Should().HaveCount(8);
        large.Answer.SelectTokens("$.data.runtime.systemCommunicationPipeline.items[*]")
            .Should().OnlyContain(p => p.SelectToken("$..items[0]") != null, $"every pipeline has a {shape} target");
        small.Commands.Should().BeGreaterThan(0, "the command monitoring of the request scope is active");
        large.Commands.Should().Be(small.Commands, $"{shape} is one batch for all pipelines of the page");
    }

    [Fact]
    public async Task TheStudioListQuery_OverADataFlowOf1000Pipelines_CostsNoCommandPerPipeline()
    {
        var large = await ExecuteAsync(StudioListQuery(DataFlowListFixture.LargeFlowRtId));
        var small = await ExecuteAsync(StudioListQuery(DataFlowListFixture.SmallFlowRtId));

        Pipelines(large.Answer).Should().HaveCount(DataFlowListFixture.LargeFlowPipelineCount);
        Pipelines(small.Answer).Should().HaveCount(DataFlowListFixture.SmallFlowPipelineCount);
        _fixture.OutputHelper?.WriteLine(
            $"commands: 1000 pipelines {large.Commands}, {DataFlowListFixture.SmallFlowPipelineCount} pipelines {small.Commands}");
        // One batch per read for 1000 pipelines as for 3, but not exactly the same count: a read whose result exceeds
        // the driver's first cursor batch (101 documents, then up to 16 MB per batch) continues with getMore, which
        // the scope counts as well. The getMores grow with the number of documents a read returns, not with the
        // number of pipelines, and stay at a few per read (the children page and the three nested connections; the
        // fixed driver batch size cannot be pinned from here). A per-pipeline regression adds one command per
        // pipeline and field - about 1000 to 3000 here - so this bound of +8 still fails on it. The exact equality
        // per field shape is asserted for 2 vs 8 pipelines above, where no read exceeds the first batch.
        const int reads = 4;
        const int getMoresPerRead = 2;
        large.Commands.Should().BeLessThanOrEqualTo(small.Commands + reads * getMoresPerRead,
            "every nested connection of the list is one batch for all pipelines of the page");
    }

    [Fact]
    public async Task TheStudioListQuery_OverADataFlowOf1000Pipelines_AnswersEveryPipelineAsTheSameQueryForThatPipelineAlone()
    {
        var batch = await ExecuteAsync(StudioListQuery(DataFlowListFixture.LargeFlowRtId));

        var children = batch.Answer.SelectToken("$.data.runtime.systemCommunicationDataFlow.items[0].children")!;
        children["pageInfo"]!["hasNextPage"]!.Value<bool>().Should().BeFalse();
        var pipelines = Pipelines(batch.Answer).ToDictionary(p => (string)p["rtId"]!);
        pipelines.Keys.Should().BeEquivalentTo(_fixture.LargeFlowPipelineRtIds);

        foreach (var (rtId, pipeline) in pipelines)
        {
            var executions = pipeline.SelectTokens("$.executedPipeline.items[*]").ToList();
            executions.Should().HaveCount(Math.Min(20, _fixture.ExecutionCounts[rtId]), rtId);
            executions.Select(e => e["startedAt"]!.Value<DateTime>()).Should().BeInDescendingOrder(rtId);
            pipeline.SelectTokens("$.executedBy.items[*]").Should().HaveCount(1, rtId);
            pipeline.SelectTokens("$.statisticsForPipeline.items[*]").Should().HaveCount(1, rtId);
        }

        // Every 50th pipeline has more executions than the page; the others a few. Compare a spread of both.
        var sample = _fixture.LargeFlowPipelineRtIds.Where((_, i) => i % 50 == 0 || i % 97 == 1);
        foreach (var rtId in sample)
        {
            var alone = await ExecuteAsync($$"""
                { runtime { systemCommunicationPipeline(rtIds: ["{{rtId}}"]) { items { {{PipelineSelection}} } } } }
                """);
            var single = alone.Answer.SelectToken("$.data.runtime.systemCommunicationPipeline.items[0]")!;

            single.ToString(Formatting.None).Should().Be(pipelines[rtId].ToString(Formatting.None), rtId);
        }
    }

    [Fact]
    public async Task TheStudioListQuery_PagesThePipelinesOfALargeDataFlowWithCursors_AsTheWholePage()
    {
        var whole = Pipelines((await ExecuteAsync(StudioListQuery(DataFlowListFixture.LargeFlowRtId))).Answer)
            .Select(p => p.ToString(Formatting.None)).ToList();

        var first = await ExecuteAsync(StudioListQuery(DataFlowListFixture.LargeFlowRtId, childrenFirst: 600));
        var firstChildren = first.Answer.SelectToken("$.data.runtime.systemCommunicationDataFlow.items[0].children")!;
        firstChildren["pageInfo"]!["hasNextPage"]!.Value<bool>().Should().BeTrue();
        var cursor = (string)firstChildren["pageInfo"]!["endCursor"]!;

        var second = await ExecuteAsync(StudioListQuery(DataFlowListFixture.LargeFlowRtId, childrenFirst: 600,
            childrenAfter: cursor));
        var secondChildren = second.Answer.SelectToken("$.data.runtime.systemCommunicationDataFlow.items[0].children")!;
        secondChildren["pageInfo"]!["hasNextPage"]!.Value<bool>().Should().BeFalse();

        var paged = Pipelines(first.Answer).Concat(Pipelines(second.Answer))
            .Select(p => p.ToString(Formatting.None)).ToList();
        paged.Should().Equal(whole, "two pages through the cursor give the same pipelines in the same order");
    }

    private static IEnumerable<JToken> Pipelines(JObject answer) =>
        answer.SelectTokens("$.data.runtime.systemCommunicationDataFlow.items[0].children.items[*]");

    private static string StudioListQuery(string flowRtId, int childrenFirst = 1000, string? childrenAfter = null)
    {
        var after = childrenAfter == null ? "" : $", after: \"{childrenAfter}\"";
        return $$"""
            { runtime { systemCommunicationDataFlow(first: 1, rtIds: ["{{flowRtId}}"]) {
                totalCount pageInfo { hasNextPage endCursor }
                items { rtId ckTypeId name description
                  children(ckTypeIds: ["System.Communication/Pipeline"], first: {{childrenFirst}}{{after}}) {
                    pageInfo { hasNextPage endCursor }
                    items { ... on SystemCommunicationPipeline { {{PipelineSelection}} } } } } } } }
            """;
    }

    private async Task<(int Commands, JObject Answer)> ExecuteAsync(string query)
    {
        int commands;
        global::GraphQL.ExecutionResult result;
        using (MongoRequestScope.Begin(out var stats))
        {
            result = await _fixture.ExecuteGraphQlAsync(query);
            commands = stats.CommandCount;
        }

        var answer = JObject.Parse(_fixture.SerializeGraphQl(result));
        result.Errors.Should().BeNullOrEmpty(answer.ToString().Length > 4000 ? answer.ToString()[..4000] : answer.ToString());
        return (commands, answer);
    }
}
