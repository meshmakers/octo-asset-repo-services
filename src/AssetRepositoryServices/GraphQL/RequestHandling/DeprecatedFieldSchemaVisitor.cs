using GraphQL;
using GraphQL.Resolvers;
using GraphQL.Types;
using GraphQL.Utilities;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.RequestHandling;

/// <summary>
///     Wraps the resolver of every deprecated field of a schema (a <see cref="FieldType.DeprecationReason" />, i.e.
///     <c>@deprecated</c> in SDL and introspection) so its executions are recorded for
///     <c>octo.graphql.deprecated.calls</c>.
/// </summary>
/// <remarks>
///     Applied to every schema built from the container, also the per-tenant schemas of <see cref="TenantDocumentExecutor" />
///     with their CK-generated types, so fields marked in <c>StreamDataMutation</c>, through the <c>deprecationReason</c>
///     parameter of the <c>Helpers</c> field helpers or on generated types count the same way. Only deprecated fields
///     are wrapped: every other field keeps its resolver, so requests without deprecated fields pay nothing. The
///     introspection types (<c>__Schema</c>, <c>__Type</c>, …) are skipped. Docs: <c>docs/graphql-deprecation.md</c>.
/// </remarks>
internal sealed class DeprecatedFieldSchemaVisitor(DeprecatedFieldUsageTracker tracker) : BaseSchemaNodeVisitor
{
    public override void VisitObjectFieldDefinition(FieldType field, IObjectGraphType type, ISchema schema)
    {
        if (string.IsNullOrEmpty(field.DeprecationReason) || type.Name.StartsWith("__", StringComparison.Ordinal))
        {
            return;
        }

        var label = DeprecatedFieldUsageTracker.FieldLabel(type, field);

        if (field.StreamResolver != null)
        {
            if (field.StreamResolver is not RecordingStreamResolver)
            {
                field.StreamResolver = new RecordingStreamResolver(field.StreamResolver, tracker, label);
            }

            return;
        }

        if (field.Resolver is RecordingResolver)
        {
            return;
        }

        // A field without its own resolver reads the source property; keep that behaviour behind the wrapper.
        field.Resolver = new RecordingResolver(field.Resolver ?? NameFieldResolver.Instance, tracker, label);
    }

    private sealed class RecordingResolver(IFieldResolver inner, DeprecatedFieldUsageTracker tracker, string label)
        : IFieldResolver
    {
        public ValueTask<object?> ResolveAsync(IResolveFieldContext context)
        {
            tracker.Record(context, label);
            return inner.ResolveAsync(context);
        }
    }

    private sealed class RecordingStreamResolver(
        ISourceStreamResolver inner,
        DeprecatedFieldUsageTracker tracker,
        string label) : ISourceStreamResolver
    {
        public ValueTask<IObservable<object?>> ResolveAsync(IResolveFieldContext context)
        {
            tracker.Record(context, label);
            return inner.ResolveAsync(context);
        }
    }
}
