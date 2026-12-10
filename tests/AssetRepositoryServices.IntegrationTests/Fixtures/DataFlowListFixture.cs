using System.Globalization;
using System.Text;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;

/// <summary>
///     The GraphQL host with the real <c>System.Communication</c> model (<see cref="CommunicationWriteGuardFixture" />)
///     and the data of the Refinery Studio data flow list: a large data flow of <see cref="LargeFlowPipelineCount" />
///     pipelines and a small one of <see cref="SmallFlowPipelineCount" />. Every pipeline is executed by its own
///     adapter, has one statistics entity and between one and <see cref="MaxExecutionsPerPipeline" /> executions with
///     distinct start times (so a page of 20 sorted by <c>startedAt</c> cuts and orders them). The data is imported once
///     as a runtime model; the tests only read it.
/// </summary>
public sealed class DataFlowListFixture : CommunicationWriteGuardFixture
{
    public const int LargeFlowPipelineCount = 1000;
    public const int SmallFlowPipelineCount = 3;
    public const int MaxExecutionsPerPipeline = 25;

    public const string LargeFlowRtId = "6a0000000000000000000001";
    public const string SmallFlowRtId = "6a0000000000000000000002";

    private static readonly DateTime BaseTime = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>The rtIds of the pipelines of the large flow, in creation order.</summary>
    public IReadOnlyList<string> LargeFlowPipelineRtIds { get; private set; } = [];

    /// <summary>The rtIds of the pipelines of the small flow, in creation order.</summary>
    public IReadOnlyList<string> SmallFlowPipelineRtIds { get; private set; } = [];

    /// <summary>The number of executions of each pipeline.</summary>
    public IReadOnlyDictionary<string, int> ExecutionCounts { get; private set; } = new Dictionary<string, int>();

    /// <summary>
    ///     Executions of pipeline <paramref name="index" />: most have a few, every 50th has more than a page of 20.
    /// </summary>
    private static int ExecutionCountOf(int index) => index % 50 == 0 ? MaxExecutionsPerPipeline : index % 7 + 1;

    /// <summary>
    ///     The tests count the MongoDB commands of a request. The explain probe of a slow command runs inside that request
    ///     and only once per query shape, so on a loaded machine it would add a command to whichever request first runs
    ///     slower than the slow query threshold.
    /// </summary>
    public DataFlowListFixture()
    {
        Services.PostConfigure<OctoSystemConfiguration>(configuration => configuration.SlowQueryExplainEnabled = false);
    }

    protected override async Task InitializeServicesAsync()
    {
        await base.InitializeServicesAsync();

        var counter = 0;
        string NextRtId() => "6b" + (++counter).ToString("x22", CultureInfo.InvariantCulture);

        var yaml = new StringBuilder();
        yaml.AppendLine("$schema: https://schemas.meshmakers.cloud/runtime-model.schema.json");
        yaml.AppendLine("dependencies:");
        yaml.AppendLine("  - System.Communication");
        yaml.AppendLine("entities:");

        var executionCounts = new Dictionary<string, int>();
        var pipelineIndex = 0;

        List<string> AppendFlow(string flowRtId, string name, int pipelineCount)
        {
            AppendEntity(yaml, flowRtId, "System.Communication/DataFlow", [("System/Name", name)], []);
            var pipelines = new List<string>();
            for (var i = 0; i < pipelineCount; i++, pipelineIndex++)
            {
                var adapterRtId = NextRtId();
                var pipelineRtId = NextRtId();
                pipelines.Add(pipelineRtId);

                AppendEntity(yaml, adapterRtId, "System.Communication/Adapter",
                    [("System/Name", $"adapter-{pipelineIndex:D4}")], []);
                AppendEntity(yaml, pipelineRtId, "System.Communication/Pipeline",
                    [("System/Name", $"pipeline-{pipelineIndex:D4}")],
                    [
                        ("System/ParentChild", flowRtId, "System.Communication/DataFlow"),
                        ("System.Communication/Executes", adapterRtId, "System.Communication/Adapter")
                    ]);
                AppendEntity(yaml, NextRtId(), "System.Communication/PipelineStatistics",
                    [("System.Communication/LastHourSuccessCount", pipelineIndex.ToString(CultureInfo.InvariantCulture))],
                    [("System.Communication/StatisticsForPipeline", pipelineRtId, "System.Communication/Pipeline")]);

                var executions = ExecutionCountOf(pipelineIndex);
                executionCounts[pipelineRtId] = executions;
                for (var e = 0; e < executions; e++)
                {
                    // Start times are distinct per pipeline and not in creation order, so the sort shows.
                    var startedAt = BaseTime.AddMinutes((e * 37 + pipelineIndex) % 1000 + e * 0.001);
                    AppendEntity(yaml, NextRtId(), "System.Communication/PipelineExecution",
                        [
                            ("System.Communication/ExecutionId", $"exec-{pipelineIndex:D4}-{e:D2}"),
                            ("System.Communication/StartedAt", startedAt.ToString("O", CultureInfo.InvariantCulture)),
                            ("System.Communication/DurationMs", (e * 10 + 1).ToString(CultureInfo.InvariantCulture))
                        ],
                        [("System.Communication/ExecutedPipeline", pipelineRtId, "System.Communication/Pipeline")]);
                }
            }

            return pipelines;
        }

        LargeFlowPipelineRtIds = AppendFlow(LargeFlowRtId, "large-flow", LargeFlowPipelineCount);
        SmallFlowPipelineRtIds = AppendFlow(SmallFlowRtId, "small-flow", SmallFlowPipelineCount);
        ExecutionCounts = executionCounts;

        var path = Path.Combine(Path.GetTempPath(), $"data-flow-list-{Guid.NewGuid():N}.yaml");
        await File.WriteAllTextAsync(path, yaml.ToString());
        try
        {
            var importRtModelCommand = GetService<IImportRtModelCommand>();
            await importRtModelCommand.ImportAsync(GetSystemContext().GetSystemTenantRepository(), path,
                ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Insert);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void AppendEntity(StringBuilder yaml, string rtId, string ckTypeId,
        IReadOnlyList<(string Id, string Value)> attributes,
        IReadOnlyList<(string RoleId, string TargetRtId, string TargetCkTypeId)> associations)
    {
        yaml.AppendLine($"  - rtId: {rtId}");
        yaml.AppendLine($"    ckTypeId: {ckTypeId}");
        if (attributes.Count > 0)
        {
            yaml.AppendLine("    attributes:");
            foreach (var (id, value) in attributes)
            {
                yaml.AppendLine($"      - id: {id}");
                yaml.AppendLine($"        value: {value}");
            }
        }

        if (associations.Count > 0)
        {
            yaml.AppendLine("    associations:");
            foreach (var (roleId, targetRtId, targetCkTypeId) in associations)
            {
                yaml.AppendLine($"      - roleId: {roleId}");
                yaml.AppendLine($"        targetRtId: {targetRtId}");
                yaml.AppendLine($"        targetCkTypeId: {targetCkTypeId}");
            }
        }
    }
}
