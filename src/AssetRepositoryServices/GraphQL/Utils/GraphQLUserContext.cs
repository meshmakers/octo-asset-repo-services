using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;

internal class GraphQlUserContext(ClaimsPrincipal? user, ITenantContext tenantContext) : Dictionary<string, object?>
{
    public ClaimsPrincipal? User { get; } = user;

    public string TenantId => TenantContext.TenantId;
    public ITenantContext TenantContext { get; } = tenantContext;

    private readonly ConditionalWeakTable<object, ConcurrentDictionary<string, NestedNavigationGuardDecision>>
        _nestedNavigationGuardDecisions = new();

    /// <summary>
    ///     The unbounded-query guard's decisions on nested navigations of one execution, keyed by mode, response path
    ///     (without list indices) and the facts of the decision, so a navigation resolved once per parent entity is
    ///     logged and counted once per execution. AB#9775: the store of an execution is held weakly by the execution
    ///     object (<see cref="RuntimeQueryGuard.ExecutionScope" />) and released with it, so a user context that lives
    ///     for a whole websocket connection keeps no decisions of finished executions.
    /// </summary>
    internal ConcurrentDictionary<string, NestedNavigationGuardDecision> NestedNavigationGuardDecisionsOf(
        object execution) =>
        _nestedNavigationGuardDecisions.GetValue(execution, _ => new ConcurrentDictionary<string,
            NestedNavigationGuardDecision>(StringComparer.Ordinal));

    /// <summary>The number of executions whose decisions are still held (tests of the bound).</summary>
    internal int NestedNavigationGuardExecutionCount => _nestedNavigationGuardDecisions.Count();
}