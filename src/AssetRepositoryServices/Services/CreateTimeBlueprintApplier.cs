using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Engine.BlueprintCatalogs;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.Services;

/// <summary>
///     Options of the blueprint a tenant create applies (<c>POST tenants?blueprintId=</c>, octo-cli <c>Create -b</c>),
///     configuration section <c>TenantCreateBlueprint</c>.
/// </summary>
public sealed class CreateTimeBlueprintOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "TenantCreateBlueprint";

    /// <summary>The base blueprints waited for when <see cref="BaseBlueprintNames" /> is not configured.</summary>
    public static readonly IReadOnlyList<string> DefaultBaseBlueprintNames = ["System.Identity.Bootstrap"];

    /// <summary>
    ///     The base blueprints the platform's services install into every new tenant, by name (any version), that must be
    ///     installed before the requested blueprint is applied. Empty (not configured): <see cref="DefaultBaseBlueprintNames" />,
    ///     the identity seed (roles, groups), which the identity service applies after it is told about the new tenant; a
    ///     blueprint that assigns those roles needs it. Configured names replace the default (the list starts empty, so the
    ///     configuration binder does not add to a preset).
    /// </summary>
    public List<string> BaseBlueprintNames { get; set; } = [];

    /// <summary>The names the create waits for: the configured ones, else <see cref="DefaultBaseBlueprintNames" />.</summary>
    public IReadOnlyList<string> EffectiveBaseBlueprintNames =>
        BaseBlueprintNames.Count > 0 ? BaseBlueprintNames : DefaultBaseBlueprintNames;

    /// <summary>
    ///     How long the create waits for the base blueprints. Together with the apply the request has to stay below the
    ///     ingress timeout (60 s on the shared clusters), so the default is 30 s; when they are not installed by then the
    ///     create removes the tenant again and answers 503.
    /// </summary>
    public TimeSpan BaseBlueprintWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The delay between two reads of the installed blueprints.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);
}

/// <summary>
///     The blueprint step of a tenant create: a blueprint that a create applies inside its own transaction runs
///     before the identity service has set the new tenant up (identity hears of the tenant only after the commit), so the
///     role assignments of e.g. System.Ai.Starter had no roles to point at. The create therefore commits the tenant
///     first, waits until the platform's base blueprints are installed and only then applies the requested blueprint -
///     the order the MCP starter path follows with separate calls.
/// </summary>
public interface ICreateTimeBlueprintApplier
{
    /// <summary>True when the blueprint exists in one of the registered catalogs.</summary>
    Task<bool> ExistsAsync(BlueprintId blueprintId);

    /// <summary>
    ///     Waits (bounded by <see cref="CreateTimeBlueprintOptions.BaseBlueprintWait" />) until every base blueprint is
    ///     installed in the tenant. Returns the names still missing; empty when the tenant is ready.
    /// </summary>
    Task<IReadOnlyList<string>> WaitForBaseBlueprintsAsync(string tenantId, CancellationToken cancellationToken);

    /// <summary>Applies the blueprint to the tenant (no runtime query time limit, as every blueprint run).</summary>
    Task<BlueprintApplicationResult> ApplyAsync(string tenantId, BlueprintId blueprintId,
        CancellationToken cancellationToken);
}

/// <inheritdoc />
public sealed class CreateTimeBlueprintApplier(
    IBlueprintService blueprintService,
    IBlueprintCatalogManager catalogManager,
    ITenantBlueprintInstallations installations,
    IOptions<CreateTimeBlueprintOptions> options,
    ILogger<CreateTimeBlueprintApplier> logger,
    TimeProvider? timeProvider = null) : ICreateTimeBlueprintApplier
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    /// <inheritdoc />
    public Task<bool> ExistsAsync(BlueprintId blueprintId) => catalogManager.IsExistingAsync(blueprintId);

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> WaitForBaseBlueprintsAsync(string tenantId,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var deadline = _clock.GetUtcNow() + settings.BaseBlueprintWait;
        var started = _clock.GetUtcNow();
        while (true)
        {
            var missing = await MissingAsync(tenantId, settings.EffectiveBaseBlueprintNames, cancellationToken);
            if (missing.Count == 0)
            {
                logger.LogInformation(
                    "Base blueprints {BaseBlueprints} of new tenant '{TenantId}' are installed after {Seconds:F1} s",
                    string.Join(", ", settings.EffectiveBaseBlueprintNames), tenantId,
                    (_clock.GetUtcNow() - started).TotalSeconds);
                return missing;
            }

            if (_clock.GetUtcNow() >= deadline)
            {
                logger.LogWarning(
                    "Base blueprints {Missing} of new tenant '{TenantId}' are not installed after {Seconds} s",
                    string.Join(", ", missing), tenantId, settings.BaseBlueprintWait.TotalSeconds);
                return missing;
            }

            await Task.Delay(settings.PollInterval, _clock, cancellationToken);
        }
    }

    /// <inheritdoc />
    public async Task<BlueprintApplicationResult> ApplyAsync(string tenantId, BlueprintId blueprintId,
        CancellationToken cancellationToken)
    {
        // A blueprint install reads and writes whole types: no runtime query time limit (batch path).
        using var noQueryTimeLimit = RuntimeQueryTimeLimit.Disable();
        return await blueprintService.ApplyBlueprintAsync(tenantId, blueprintId, false, cancellationToken);
    }

    private async Task<List<string>> MissingAsync(string tenantId, IEnumerable<string> names,
        CancellationToken cancellationToken)
    {
        var missing = new List<string>();
        foreach (var name in names)
        {
            if (await installations.GetByBlueprintNameAsync(tenantId, name, cancellationToken) == null)
            {
                missing.Add(name);
            }
        }

        return missing;
    }
}
