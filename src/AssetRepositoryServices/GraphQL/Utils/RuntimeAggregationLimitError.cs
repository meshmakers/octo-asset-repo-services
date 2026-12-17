using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using GraphQL;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Methods;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;

/// <summary>
///     AB#8917: the coded error of an aggregation the engine refused above its bound
///     (<see cref="RuntimeAggregationLimitExceededException" />, <c>RuntimeQueryGuard:Mode=Enforce</c>): GraphQL code
///     <see cref="Statics.GraphQlAggregationLimitExceeded" /> (<c>ASSET1009</c>) with <c>errorId</c> and
///     <c>parameters</c> (<c>ckTypeId</c>, <c>limitKind</c>, <c>limit</c>, <c>setting</c>). The warning with the same facts
///     is written by the guard (<see cref="RuntimeQueryGuard.CreateAggregationLimits" />); this line adds the error id.
/// </summary>
internal static class RuntimeAggregationLimitError
{
    /// <summary>Extension key of the error id.</summary>
    public const string ErrorIdKey = "errorId";

    /// <summary>
    ///     Finds a <see cref="RuntimeAggregationLimitExceededException" /> in <paramref name="exception" /> or its inner
    ///     exceptions.
    /// </summary>
    public static bool TryFind(Exception? exception,
        [NotNullWhen(true)] out RuntimeAggregationLimitExceededException? exceeded)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is RuntimeAggregationLimitExceededException found)
            {
                exceeded = found;
                return true;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (TryFind(inner, out exceeded))
                    {
                        return true;
                    }
                }
            }
        }

        exceeded = null;
        return false;
    }

    /// <summary>The GraphQL error of <paramref name="exceeded" />, logged once with its error id.</summary>
    public static ExecutionError CreateGraphQlError(RuntimeAggregationLimitExceededException exceeded, ILogger? logger)
    {
        var errorId = Guid.NewGuid().ToString("N");
        logger?.LogInformation(
            "Runtime-entity aggregation refused on CK type {CkTypeId}: {LimitKind} limit {Limit}, error id {ErrorId} (AB#8917)",
            exceeded.CkTypeId, exceeded.Kind, exceeded.Limit, errorId);
        return new ExecutionError(
            string.Format(CultureInfo.InvariantCulture, "{0} Error id {1}.", exceeded.Message, errorId), exceeded)
        {
            Code = Statics.GraphQlAggregationLimitExceeded,
            Extensions = new Dictionary<string, object?>
            {
                [CkMethodGraphQlError.CodeKey] = Statics.GraphQlAggregationLimitExceeded,
                [ErrorIdKey] = errorId,
                [CkMethodGraphQlError.ParametersKey] = new Dictionary<string, object?>
                {
                    ["ckTypeId"] = exceeded.CkTypeId,
                    ["limitKind"] = exceeded.Kind.ToString(),
                    ["limit"] = exceeded.Limit,
                    ["setting"] = SettingOf(exceeded.Kind)
                }
            }
        };
    }

    /// <summary>The configuration key of the bound of <paramref name="kind" />.</summary>
    internal static string SettingOf(RuntimeAggregationLimitKind kind) => kind == RuntimeAggregationLimitKind.Groups
        ? "RuntimeQueryGuard:MaxGroups"
        : "RuntimeQueryGuard:MaxAggregationEntityCount";
}
