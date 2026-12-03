using System.Diagnostics.Metrics;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.Observability;

/// <summary>
///     OpenTelemetry counter of the communication write guard (AB#10464, <c>GraphQL/Utils/CommunicationWriteRoleGuard</c>):
///     one count per generic GraphQL mutation that writes a deploy-deciding System.Communication type without
///     <c>CommunicationManagement</c> or <c>TenantManagement</c>.
///     <para>
///         <b>Fault-only, bounded labels.</b> Only refusals and would-be refusals are counted. Labels: <c>outcome</c>
///         (<c>would_deny</c> in LogOnly, <c>denied</c> in Enforce), <c>operation</c> (<c>create</c>, <c>update</c>,
///         <c>delete</c>, <c>association</c>) and <c>principal_kind</c> (<c>user</c>, <c>service</c>). Never tenant,
///         subject, client id, type or entity values: the subject and client of a caller are in the warning log line.
///     </para>
///     Registered through the same meter as <see cref="CkModelObservabilityMetrics" />.
/// </summary>
internal static class CommunicationWriteGuardMetrics
{
    /// <summary>Counter name. Contract with dashboards and alerts; must not change.</summary>
    public const string DecisionsMetricName = "octo.communication_write.decisions";

    /// <summary>LogOnly: the write went ahead, Enforce would have refused it.</summary>
    public const string OutcomeWouldDeny = "would_deny";

    /// <summary>Enforce: the write was refused.</summary>
    public const string OutcomeDenied = "denied";

    private static readonly Meter Meter = new(CkModelObservabilityMetrics.MeterName, "1.0.0");

    private static readonly Counter<long> Decisions = Meter.CreateCounter<long>(
        DecisionsMetricName,
        unit: "{decision}",
        description:
        "Generic GraphQL writes of deploy-deciding System.Communication types by callers without CommunicationManagement or TenantManagement (AB#10464).");

    /// <summary>Counts one decision.</summary>
    public static void Record(string outcome, string operation, string principalKind) =>
        Decisions.Add(1,
            new KeyValuePair<string, object?>("outcome", outcome),
            new KeyValuePair<string, object?>("operation", operation),
            new KeyValuePair<string, object?>("principal_kind", principalKind));
}
