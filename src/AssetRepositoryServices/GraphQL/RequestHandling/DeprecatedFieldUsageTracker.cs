using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using GraphQL;
using GraphQL.Execution;
using GraphQL.Types;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.RequestHandling;

/// <summary>
///     Collects, per GraphQL execution, the executed selections of deprecated fields. Written by the
///     resolvers <see cref="DeprecatedFieldSchemaVisitor" /> wraps around deprecated fields, read once per request by
///     <see cref="DeprecatedFieldUsageListener" />, which counts them with their outcome.
/// </summary>
/// <remarks>
///     The state hangs off the execution context in a <see cref="ConditionalWeakTable{TKey,TValue}" />: a request that
///     executes no deprecated field allocates nothing and writes nothing (not even into the user context), and state of
///     an execution that never reaches the listener is collected with its context.
/// </remarks>
internal sealed class DeprecatedFieldUsageTracker
{
    private readonly ConditionalWeakTable<IExecutionContext, Selections> _executions = new();

    /// <summary>The label of a field: <c>&lt;parent type name&gt;.&lt;field name&gt;</c> as in the schema.</summary>
    internal static string FieldLabel(IGraphType parentType, FieldType field) => parentType.Name + "." + field.Name;

    /// <summary>Records one resolver call of a deprecated field; a selection resolved once per list item counts once.</summary>
    public void Record(IResolveFieldContext context, string fieldLabel)
    {
        var selections = _executions.GetValue(context.ExecutionContext, static _ => new Selections());
        selections.TryAdd(SelectionKey(context.ResponsePath), fieldLabel);
    }

    /// <summary>Removes and returns the selections recorded for the execution, or <c>null</c> when there were none.</summary>
    public IReadOnlyDictionary<string, string>? Take(IExecutionContext context)
    {
        if (!_executions.TryGetValue(context, out var selections))
        {
            return null;
        }

        _executions.Remove(context);
        return selections;
    }

    /// <summary>
    ///     The response path without list indices (<c>streamData.items.oldField</c>): one key per selection, the same
    ///     for every list item; aliases are part of it, so two aliased selections of one field are two keys, while
    ///     repeated selections GraphQL merges into one execution are one key.
    /// </summary>
    internal static string SelectionKey(IEnumerable<object> responsePath)
    {
        var builder = new StringBuilder();
        foreach (var segment in responsePath)
        {
            if (segment is int)
            {
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append('.');
            }

            builder.Append(segment);
        }

        return builder.ToString();
    }

    /// <summary>Selection key → field label of one execution.</summary>
    private sealed class Selections : ConcurrentDictionary<string, string>
    {
        public Selections() : base(StringComparer.Ordinal)
        {
        }
    }
}
