using GraphQL.Execution;
using GraphQL.Validation;
using GraphQLParser.AST;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Observability;
using Meshmakers.Octo.Services.RestDeprecation;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.RequestHandling;

/// <summary>
///     Counts the executed selections of deprecated fields of a request in <c>octo.graphql.deprecated.calls</c>,
///     once the result is complete, so the <c>outcome</c> label sees the field errors.
/// </summary>
/// <remarks>
///     One increment per selection: a selection resolved once per list item counts once, two aliased selections count
///     twice. <c>outcome</c> is <c>error</c> when an error of the result has the selection's path or a path below it
///     (list indices ignored) — GraphQL answers HTTP 200 for field errors, so this is the equivalent of the REST
///     counter's <c>status_class</c>. A request that fails validation never executes a resolver and is not counted.
///     Docs: <c>docs/graphql-deprecation.md</c>.
/// </remarks>
internal sealed class DeprecatedFieldUsageListener(
    DeprecatedFieldUsageTracker tracker,
    GraphQlDeprecationMetrics metrics) : IDocumentExecutionListener
{
    public Task AfterValidationAsync(IExecutionContext context, IValidationResult validationResult) =>
        Task.CompletedTask;

    public Task BeforeExecutionAsync(IExecutionContext context) => Task.CompletedTask;

    public Task AfterExecutionAsync(IExecutionContext context)
    {
        var selections = tracker.Take(context);
        if (selections is null || selections.Count == 0)
        {
            return Task.CompletedTask;
        }

        var operationType = OperationTypeLabel(context.Operation.Operation);

        // The same principal the other asset-repo meters read (RuntimeQueryGuard); the label rules are shared with
        // octo.rest.deprecated.calls (octo-common-services DeprecatedCallClientId).
        var user = (context.UserContext as GraphQlUserContext)?.User ?? context.User;
        var clientId = DeprecatedCallClientId.Label(user);

        var errorKeys = ErrorKeys(context);
        foreach (var (selectionKey, field) in selections)
        {
            metrics.RecordCall(field, operationType, clientId, HasError(errorKeys, selectionKey));
        }

        return Task.CompletedTask;
    }

    internal static string OperationTypeLabel(OperationType operationType) => operationType switch
    {
        OperationType.Mutation => "mutation",
        OperationType.Subscription => "subscription",
        _ => "query"
    };

    private static List<string>? ErrorKeys(IExecutionContext context)
    {
        if (context.Errors.Count == 0)
        {
            return null;
        }

        List<string>? keys = null;
        foreach (var error in context.Errors)
        {
            if (error.Path is { } path)
            {
                (keys ??= []).Add(DeprecatedFieldUsageTracker.SelectionKey(path));
            }
        }

        return keys;
    }

    private static bool HasError(List<string>? errorKeys, string selectionKey)
    {
        if (errorKeys is null)
        {
            return false;
        }

        foreach (var errorKey in errorKeys)
        {
            if (errorKey.Length == selectionKey.Length
                    ? string.Equals(errorKey, selectionKey, StringComparison.Ordinal)
                    : errorKey.Length > selectionKey.Length &&
                      errorKey[selectionKey.Length] == '.' &&
                      errorKey.StartsWith(selectionKey, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
