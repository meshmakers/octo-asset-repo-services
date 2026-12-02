using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.Observability;

/// <summary>
///     The meter of the GraphQL deprecation counter: <c>octo.graphql.deprecated.calls</c>, the remaining
///     executions of deprecated GraphQL fields and mutations per field and client. A field may be removed once no
///     first-party client shows up in it, as <c>octo.rest.deprecated.calls</c> does for REST (octo-common-services).
/// </summary>
/// <remarks>
///     <b>Labels, and what they never contain.</b> <c>field</c> is <c>&lt;parent type name&gt;.&lt;field name&gt;</c>
///     from the schema, never an alias, argument or variable. <c>operation_type</c> is <c>query</c>, <c>mutation</c> or
///     <c>subscription</c>. <c>client_id</c> follows the rules of the REST counter, from the same code
///     (<c>DeprecatedCallClientId</c> in octo-common-services). <c>outcome</c> is <c>ok</c> or <c>error</c>. Never a
///     tenant id, user name, <c>sub</c>, argument or token. The <c>field</c> values are bounded: tenant schemas are
///     generated from CK models, so after <see cref="MaxFields" /> distinct values per process further ones are
///     <see cref="Other" />. Docs: <c>docs/graphql-deprecation.md</c>.
/// </remarks>
internal sealed class GraphQlDeprecationMetrics
{
    /// <summary>Name of the meter; exported by <c>Program.cs</c> (<c>ConfigureOpenTelemetryMeterProvider</c>).</summary>
    public const string MeterName = "Meshmakers.Octo.GraphQlDeprecation";

    /// <summary>Name of the counter (Prometheus/Dash0: <c>octo_graphql_deprecated_calls_total</c>).</summary>
    public const string CallsName = "octo.graphql.deprecated.calls";

    public const string FieldTag = "field";
    public const string OperationTypeTag = "operation_type";
    public const string ClientIdTag = "client_id";
    public const string OutcomeTag = "outcome";

    public const string OutcomeOk = "ok";
    public const string OutcomeError = "error";

    /// <summary>Label value of a field beyond the cap.</summary>
    public const string Other = "other";

    /// <summary>Upper bound of distinct <c>field</c> label values per process.</summary>
    public const int MaxFields = 1000;

    private readonly Counter<long> _calls;
    private readonly ConcurrentDictionary<string, byte> _knownFields = new(StringComparer.Ordinal);

    public GraphQlDeprecationMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(new MeterOptions(MeterName) { Version = "1.0.0" });
        _calls = meter.CreateCounter<long>(
            CallsName,
            unit: "{call}",
            description: "Executed selections of deprecated GraphQL fields and mutations by field (type.field), " +
                         "operation type, client id and outcome.");
    }

    /// <summary>Counts one executed selection of a deprecated field.</summary>
    public void RecordCall(string field, string operationType, string clientId, bool hasError) =>
        _calls.Add(1,
            new KeyValuePair<string, object?>(FieldTag, FieldLabel(field)),
            new KeyValuePair<string, object?>(OperationTypeTag, operationType),
            new KeyValuePair<string, object?>(ClientIdTag, clientId),
            new KeyValuePair<string, object?>(OutcomeTag, hasError ? OutcomeError : OutcomeOk));

    /// <summary>The field as itself while fewer than <see cref="MaxFields" /> distinct values were seen, else <c>other</c>.</summary>
    internal string FieldLabel(string field)
    {
        if (_knownFields.ContainsKey(field))
        {
            return field;
        }

        // not atomic against a burst; the bound holds up to the number of racing threads, which is fine for a safety valve
        if (_knownFields.Count >= MaxFields)
        {
            return Other;
        }

        _knownFields.TryAdd(field, 0);
        return field;
    }
}
